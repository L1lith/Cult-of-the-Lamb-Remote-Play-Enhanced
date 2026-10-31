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
    /// interactions. While split, force all cullable areas loaded and stop the
    /// culler from deactivating them again.
    /// </summary>
    internal static class CullingFeature
    {
        internal const string Id = "split-area-culling";

        internal static bool Active { get; private set; }
        internal static string Reason { get; private set; }

        private static Type _cullingType;
        private static FieldInfo _areaList;
        private static FieldInfo _disabled;
        private static int _lastTick;
        private static bool _forced;

        internal static void Install()
        {
            Active = false;
            Reason = null;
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

                Active = true;
                Reason = "culled areas loaded during split screen";
            }
            catch (Exception e)
            {
                Active = false;
                Reason = "reflection failed: " + e.GetType().Name + ": " + e.Message;
            }
        }

        internal static void Tick()
        {
            if (!Active)
                return;

            bool needed = SplitScreenFeature.IsSplitActive
                          || FollowerInteractionUiFeature.SummaryOpen;
            if (!needed)
            {
                if (_forced)
                    Restore();
                return;
            }

            int now = Environment.TickCount;
            int elapsed = unchecked(now - _lastTick);
            if (elapsed < 1000 && elapsed > -1000)
                return;
            _lastTick = now;
            _forced = true;

            try
            {
                UnityEngine.Object[] cullers = UnityEngine.Object.FindObjectsOfType(_cullingType);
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
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Culling: " + e.Message);
                Active = false;
            }
        }

        private static void Restore()
        {
            _forced = false;
            try
            {
                UnityEngine.Object[] cullers = UnityEngine.Object.FindObjectsOfType(_cullingType);
                for (int i = 0; i < cullers.Length; i++)
                    _disabled.SetValue(cullers[i], false);
            }
            catch (Exception)
            {
                // Scene change; culling will reinitialize.
            }
        }
    }
}
