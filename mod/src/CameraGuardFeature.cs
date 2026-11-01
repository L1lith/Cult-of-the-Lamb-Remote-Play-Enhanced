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

                if (_patched == 0)
                {
                    Reason = "camera zoom methods not found";
                    return;
                }

                Active = true;
                Reason = "game camera zoom paused during split screen";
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
                return;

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
}
