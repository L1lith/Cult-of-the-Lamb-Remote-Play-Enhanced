using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace RemotePlayEnhanced
{
    /// <summary>
    /// The game's PlayerFarming and conversation code call GameManager's camera
    /// zoom methods every frame. While the split director owns the cameras that
    /// fights the viewport drive and makes the screen jitter. Suppress those
    /// calls only while split screen or a local dialogue is active.
    /// </summary>
    internal static class CameraGuardFeature
    {
        internal const string Id = "split-camera-guard";

        internal static bool Active { get; private set; }
        internal static string Reason { get; private set; }

        private static Harmony _harmony;
        private static int _patched;

        internal static void Install()
        {
            Active = false;
            Reason = null;
            _patched = 0;

            try
            {
                Type gameManager = AccessTools.TypeByName("GameManager");
                if (gameManager == null)
                {
                    Reason = "GameManager type not found";
                    return;
                }

                Type cameraFollow = AccessTools.TypeByName("CameraFollowTarget");
                MethodInfo cameraLate = cameraFollow == null
                    ? null
                    : AccessTools.Method(cameraFollow, "LateUpdate");
                if (cameraLate != null)
                {
                    MethodInfo cameraPrefix = typeof(CameraGuardFeature).GetMethod(
                        "CameraFollowPrefix", BindingFlags.Static | BindingFlags.NonPublic);
                    _harmony = new Harmony(Plugin.Guid + ".camera-guard");
                    _harmony.Patch(cameraLate, prefix: new HarmonyMethod(cameraPrefix));
                    _patched++;
                }
                else
                {
                    _harmony = new Harmony(Plugin.Guid + ".camera-guard");
                }

                foreach (MethodInfo method in gameManager.GetMethods(
                             BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    string name = method.Name;
                    if (name != "CameraSetZoom"
                        && name != "CameraResetTargetZoom"
                        && name != "CameraSetTargetZoom")
                        continue;

                    MethodInfo prefix = typeof(CameraGuardFeature).GetMethod(
                        "Prefix", BindingFlags.Static | BindingFlags.NonPublic);
                    _harmony.Patch(method, prefix: new HarmonyMethod(prefix));
                    _patched++;
                }

                // Dialogue camera framing and depth of field must stay local
                // to the player who started the dialogue.
                MethodInfo setOffset = AccessTools.Method(
                    gameManager, "CameraSetOffset", new[] { typeof(Vector3) });
                if (setOffset != null)
                {
                    _harmony.Patch(
                        setOffset,
                        prefix: new HarmonyMethod(typeof(CameraGuardFeature).GetMethod(
                            "OffsetPrefix", BindingFlags.Static | BindingFlags.NonPublic)));
                    _patched++;
                }

                MethodInfo setConversationMode = AccessTools.Method(
                    gameManager, "CameraSetConversationMode", new[] { typeof(bool) });
                if (setConversationMode != null)
                {
                    _harmony.Patch(
                        setConversationMode,
                        prefix: new HarmonyMethod(typeof(CameraGuardFeature).GetMethod(
                            "ConversationModePrefix",
                            BindingFlags.Static | BindingFlags.NonPublic)));
                    _patched++;
                }

                Type biome = AccessTools.TypeByName("BiomeConstants");
                MethodInfo depthOfField = biome == null
                    ? null
                    : AccessTools.Method(biome, "DepthOfFieldTween");
                if (depthOfField != null)
                {
                    _harmony.Patch(
                        depthOfField,
                        prefix: new HarmonyMethod(typeof(CameraGuardFeature).GetMethod(
                            "DepthOfFieldPrefix",
                            BindingFlags.Static | BindingFlags.NonPublic)));
                    _patched++;
                }

                if (_patched == 0)
                {
                    Reason = "camera zoom methods not found";
                    return;
                }

                Active = true;
                Reason = "game camera zoom, dialogue framing and depth of field paused";
                Plugin.Log.LogInfo("CameraGuard: " + Reason + " (" + _patched + " methods)");
            }
            catch (Exception e)
            {
                Active = false;
                Reason = "reflection failed: " + e.GetType().Name + ": " + e.Message;
                Plugin.Log.LogWarning("CameraGuard: " + Reason);
            }
        }

        private static bool Prefix()
        {
            return !Suppressed();
        }

        private static bool CameraFollowPrefix()
        {
            return !Suppressed();
        }

        private static bool OffsetPrefix(Vector3 __0)
        {
            if (!LocalUiSuppressed())
                return true;
            // Let explicit resets through; suppress only nonzero framing.
            return __0.sqrMagnitude <= 0.0001f;
        }

        private static bool ConversationModePrefix(bool __0)
        {
            if (__0 && LocalConversationSuppressed())
                return false;
            return true;
        }

        private static bool DepthOfFieldPrefix()
        {
            // The split cameras are clones of the main Camera component only;
            // they do not carry the main camera's post-processing layer. Any
            // depth of field enabled on the main camera therefore blurs only
            // one pane, so keep the effect off for the whole co-op session.
            return !(Active
                     && (FollowerInteractionUiFeature.CoopActiveForEffects
                         || LocalUiSuppressed()));
        }

        private static bool LocalUiSuppressed()
        {
            return Active
                   && (FollowerInteractionUiFeature.SummaryOpen
                       || FollowerInteractionUiFeature.SuppressingInteractionCamera());
        }

        private static bool LocalConversationSuppressed()
        {
            return LocalUiSuppressed() && !DialogueNoFreezeFeature.Scripted;
        }

        private static bool Suppressed()
        {
            return Active
                   && (SplitScreenFeature.IsSplitActive
                       || FollowerInteractionUiFeature.SummaryOpen);
        }
    }

    /// <summary>
    /// BaseBiomeAreaCulling only tracks Camera.main. In split screen that
    /// deactivates areas visible to the other player, which also disables their
    /// interactions.
    ///
    /// The earlier version re-scanned the whole scene with FindObjectsOfType
    /// every second and re-activated every area, which cost a visible hitch on
    /// the base map. Instead this stops the culler's Update while more than one
    /// viewport is in use and loads the areas once, when the hold begins; the
    /// culler is then handed control back untouched.
    /// </summary>
    internal static class CullingFeature
    {
        internal const string Id = "split-area-culling";

        internal static bool Active { get; private set; }
        internal static string Reason { get; private set; }

        private static Harmony _harmony;
        private static Type _cullingType;
        private static FieldInfo _areaList;
        private static FieldInfo _disabled;
        private static UnityEngine.Object[] _cullers = new UnityEngine.Object[0];
        private static bool _held;
        private static bool _loggedHold;
        private static bool _loggedFailure;

        internal static void Install()
        {
            Active = false;
            Reason = null;
            _held = false;
            _cullers = new UnityEngine.Object[0];

            try
            {
                _cullingType = AccessTools.TypeByName("BaseBiomeAreaCulling");
                if (_cullingType == null)
                {
                    Reason = "BaseBiomeAreaCulling not found";
                    return;
                }

                _areaList = AccessTools.Field(_cullingType, "_areaList");
                _disabled = AccessTools.Field(_cullingType, "disabled");
                if (_areaList == null || _disabled == null)
                {
                    Reason = "culling fields not found";
                    return;
                }

                MethodInfo update = AccessTools.Method(_cullingType, "Update");
                if (update == null)
                {
                    Reason = "BaseBiomeAreaCulling.Update not found";
                    return;
                }

                _harmony = new Harmony(Plugin.Guid + ".culling");
                _harmony.Patch(
                    update,
                    prefix: new HarmonyMethod(typeof(CullingFeature).GetMethod(
                        "UpdatePrefix", BindingFlags.Static | BindingFlags.NonPublic)));

                Active = true;
                Reason = "off-screen areas stay loaded during split screen";
            }
            catch (Exception e)
            {
                Active = false;
                Reason = "reflection failed: " + e.GetType().Name + ": " + e.Message;
                Plugin.Log.LogWarning("Culling: " + Reason);
            }
        }

        /// <summary>
        /// While several viewports are live, the single-camera culler must not run
        /// at all: it only knows Camera.main and would unload what the other
        /// players can see.
        /// </summary>
        private static bool UpdatePrefix()
        {
            return !Active || !Needed();
        }

        internal static void Tick()
        {
            if (!Active)
                return;

            bool needed = Needed();
            if (needed == _held)
            {
                // The culler may finish its async Start after split mode began.
                if (needed && _cullers.Length == 0
                    && Time.frameCount % 120 == 0)
                    ForceLoadAll();
                return;
            }

            _held = needed;
            if (needed)
                ForceLoadAll();
            else
                ReleaseCullers();
        }

        private static bool Needed()
        {
            return SplitScreenFeature.IsSplitActive
                   || SplitScreenFeature.CinematicHold
                   || FollowerInteractionUiFeature.SummaryOpen;
        }

        /// <summary>
        /// One pass when the hold begins. The instances are cached per scene so
        /// this never becomes a per-second scene scan.
        /// </summary>
        private static void ForceLoadAll()
        {
            try
            {
                UnityEngine.Object[] cullers = Cullers();
                for (int i = 0; i < cullers.Length; i++)
                {
                    object culler = cullers[i];
                    _disabled.SetValue(culler, true);

                    IEnumerable areas = _areaList.GetValue(culler) as IEnumerable;
                    if (areas == null)
                        continue;

                    foreach (object area in areas)
                    {
                        FieldInfo reference = area.GetType().GetField("reference");
                        GameObject go = reference == null
                            ? null
                            : reference.GetValue(area) as GameObject;
                        if (go != null && !go.activeSelf)
                            go.SetActive(true);
                    }
                }

                if (!_loggedHold)
                {
                    _loggedHold = true;
                    Plugin.Log.LogInfo(
                        "Culling: areas held loaded for split view (" + cullers.Length
                        + " cullers).");
                }
            }
            catch (Exception e)
            {
                if (!_loggedFailure)
                {
                    _loggedFailure = true;
                    Plugin.Log.LogWarning("Culling: " + e.Message);
                }
            }
        }

        private static void ReleaseCullers()
        {
            try
            {
                UnityEngine.Object[] cullers = _cullers;
                for (int i = 0; i < cullers.Length; i++)
                {
                    if (cullers[i] != null)
                        _disabled.SetValue(cullers[i], false);
                }
            }
            catch (Exception)
            {
                // Scene change; the culler reinitialises on its own.
            }
        }

        /// <summary>
        /// Cached instances. A scene change destroys them, which shows up as null
        /// entries, so that is the only time the scene is scanned again.
        /// </summary>
        private static UnityEngine.Object[] Cullers()
        {
            for (int i = 0; i < _cullers.Length; i++)
            {
                if (_cullers[i] != null)
                    continue;
                _cullers = new UnityEngine.Object[0];
                break;
            }

            if (_cullers.Length == 0)
                _cullers = UnityEngine.Object.FindObjectsOfType(_cullingType);

            return _cullers;
        }
    }

    /// <summary>
    /// The game's Spine LOD system uses only Camera.main's frustum. In split
    /// screen the other panes have their own cameras, so characters, trees and
    /// effects in those panes were marked invisible and had their skeleton
    /// animation updates stopped (a chopped tree vanished and the swing
    /// animation stopped firing its hit events). Treat a skeleton as visible
    /// while any player's camera sees its bounds. CameraDistanceAlpha also
    /// fades against Camera.main.x; use the nearest active pane camera instead.
    /// </summary>
    internal static class SpineLodFeature
    {
        internal const string Id = "split-spine-visibility";

        internal static bool Active { get; private set; }
        internal static string Reason { get; private set; }

        private static Harmony _harmony;
        private static FieldInfo _ignoreCulling;
        private static FieldInfo _minimumQuality;
        private static FieldInfo _skeletonUpdater;
        private static FieldInfo _currentQuality;
        private static PropertyInfo _spriteColorProperty;
        private static bool _loggedFailure;

        internal static void Install()
        {
            Active = false;
            Reason = null;

            try
            {
                Type lodManager = AccessTools.TypeByName("SkeletonAnimationLODManager");
                Type manualUpdater = AccessTools.TypeByName("ManualSkeletonUpdater");
                Type qualityType = manualUpdater == null
                    ? null
                    : manualUpdater.GetNestedType("AnimationQuality");
                if (lodManager == null)
                {
                    Reason = "SkeletonAnimationLODManager not found";
                    return;
                }

                _ignoreCulling = AccessTools.Field(lodManager, "IgnoreCulling");
                _minimumQuality = AccessTools.Field(lodManager, "MinimumQuality");
                _skeletonUpdater = AccessTools.Field(lodManager, "skeletonUpdater");
                _currentQuality = AccessTools.Field(lodManager, "currentQuality");

                _harmony = new Harmony(Plugin.Guid + ".spinelod");
                int patches = 0;

                MethodInfo visibility = AccessTools.Method(
                    lodManager, "OnVisibilityChange", new[] { typeof(bool) });
                if (Patch(visibility, "VisibilityPrefix"))
                    patches += 1;

                MethodInfo quality = qualityType == null
                    ? null
                    : AccessTools.Method(
                        lodManager, "ChangeAnimationQualityIfNeeded", new[] { qualityType });
                if (Patch(quality, "QualityPrefix"))
                    patches += 1;

                Type distanceAlpha = AccessTools.TypeByName("CameraDistanceAlpha");
                MethodInfo distanceUpdate = distanceAlpha == null
                    ? null
                    : AccessTools.Method(distanceAlpha, "Update");
                if (Patch(distanceUpdate, "CameraDistanceAlphaPrefix"))
                    patches += 1;

                if (patches == 0)
                {
                    Reason = "no Spine visibility hooks found";
                    _harmony = null;
                    return;
                }

                Active = true;
                Reason = "Spine animation and distance fading are pane-aware ("
                         + patches + " patches)";
                Plugin.Log.LogInfo("SpineLOD: " + Reason);
            }
            catch (Exception e)
            {
                Active = false;
                Reason = "reflection failed: " + e.GetType().Name + ": " + e.Message;
                Plugin.Log.LogWarning("SpineLOD: " + Reason);
                _harmony = null;
            }
        }

        private static bool Patch(MethodInfo target, string prefixName)
        {
            if (target == null || _harmony == null)
                return false;
            try
            {
                MethodInfo prefix = typeof(SpineLodFeature).GetMethod(
                    prefixName, BindingFlags.Static | BindingFlags.NonPublic);
                if (prefix == null)
                    return false;
                _harmony.Patch(target, prefix: new HarmonyMethod(prefix));
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning(
                    "SpineLOD: could not patch " + target.DeclaringType.Name + "."
                    + target.Name + ": " + e.Message);
                return false;
            }
        }

        private static Bounds BoundsFor(object instance)
        {
            Component component = instance as Component;
            if (component == null)
                return new Bounds(Vector3.zero, Vector3.zero);

            Renderer renderer = component.GetComponent<Renderer>();
            if (renderer != null)
                return renderer.bounds;

            return new Bounds(component.transform.position, new Vector3(1f, 1f, 0.1f));
        }

        private static void VisibilityPrefix(object __instance, ref bool __0)
        {
            if (!Active || __0 || !SplitScreenFeature.Active
                || !SplitScreenFeature.IsSplitActive)
                return;

            if (__instance == null)
                return;

            Bounds bounds = BoundsFor(__instance);
            if (SplitScreenFeature.IsWorldBoundsVisibleInAnyPane(bounds))
                __0 = true;
        }

        private static bool QualityPrefix(object __instance, object __0)
        {
            if (!Active || !SplitScreenFeature.Active
                || !SplitScreenFeature.IsSplitActive)
                return true;

            int requested;
            try
            {
                requested = Convert.ToInt32(__0);
            }
            catch (Exception)
            {
                return true;
            }

            // Only the "off" quality is rewritten; High/Normal/Low come from
            // the game's distance heuristic and still work in split view.
            if (requested >= 0)
                return true;
            if (__instance == null)
                return true;

            try
            {
                if (_ignoreCulling != null
                    && _ignoreCulling.GetValue(__instance) is bool ignored && ignored)
                    return true;
                if (_minimumQuality != null
                    && _minimumQuality.GetValue(__instance) is bool minimum && minimum)
                    return true;

                Bounds bounds = BoundsFor(__instance);
                if (!SplitScreenFeature.IsWorldBoundsVisibleInAnyPane(bounds))
                    return true;

                object updater = _skeletonUpdater == null
                    ? null
                    : _skeletonUpdater.GetValue(__instance);
                if (updater == null)
                    return true;

                int current = _currentQuality == null
                    ? -2
                    : Convert.ToInt32(_currentQuality.GetValue(__instance));
                if (current != 4)
                {
                    MethodInfo normal = AccessTools.Method(
                        updater.GetType(), "QualityToNormal");
                    if (normal != null)
                        normal.Invoke(updater, null);
                    if (_currentQuality != null)
                        _currentQuality.SetValue(
                            __instance,
                            Enum.ToObject(_currentQuality.FieldType, 4));
                }

                // Suppress the game's switch to QualityToOff; a skeleton in any
                // pane must keep rendering and advancing its animation.
                return false;
            }
            catch (Exception e)
            {
                LogOnce(e);
                return true;
            }
        }

        private static bool CameraDistanceAlphaPrefix(object __instance)
        {
            if (!Active || !SplitScreenFeature.Active
                || !SplitScreenFeature.IsSplitActive)
                return true;

            try
            {
                Component component = __instance as Component;
                if (component == null)
                    return true;

                Type type = component.GetType();
                FieldInfo renderersField = AccessTools.Field(type, "Renderers");
                FieldInfo multiplierField = AccessTools.Field(type, "Multiplier");
                IList renderers = renderersField == null
                    ? null
                    : renderersField.GetValue(component) as IList;
                if (renderers == null)
                    return true;

                float multiplier = multiplierField == null
                    ? 1f
                    : Convert.ToSingle(multiplierField.GetValue(component));

                for (int i = 0; i < renderers.Count; i++)
                {
                    Component renderer = renderers[i] as Component;
                    if (renderer == null)
                        continue;

                    PropertyInfo colorProperty = _spriteColorProperty;
                    if (colorProperty == null
                        || colorProperty.DeclaringType != renderer.GetType())
                    {
                        colorProperty = AccessTools.Property(renderer.GetType(), "color");
                        _spriteColorProperty = colorProperty;
                    }
                    if (colorProperty == null)
                        continue;

                    float distance = SplitScreenFeature.NearestActiveCameraHorizontalDistance(
                        renderer.transform.position.x);
                    Color color = (Color)colorProperty.GetValue(renderer, null);
                    color.a = Mathf.Lerp(0f, 1f, distance * multiplier);
                    colorProperty.SetValue(renderer, color, null);
                }

                return false;
            }
            catch (Exception e)
            {
                LogOnce(e);
                return true;
            }
        }

        private static void LogOnce(Exception e)
        {
            if (_loggedFailure)
                return;
            _loggedFailure = true;
            Plugin.Log.LogWarning("SpineLOD: " + e);
        }
    }
}
