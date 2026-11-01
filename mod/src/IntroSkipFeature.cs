using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace RemotePlayEnhanced
{
    /// <summary>
    /// Skips the startup splash chain (Spine logo, Devolver video and the
    /// controller-recommended screen) automatically.
    ///
    /// It deliberately does not touch MainMenuController: that controller owns
    /// the normal "Press Any Button to Start" gate and its input coroutines.
    /// Stopping it there left the menu visible but unable to advance.
    /// </summary>
    internal static class IntroSkipFeature
    {
        internal const string Id = "intro-skip";

        internal static bool Active { get; private set; }
        internal static string Reason { get; private set; }

        private static Type _loadMainMenuType;
        private static MethodInfo _enableMainMenu;
        private static FieldInfo _spineField;
        private static FieldInfo _controllerRecommendedField;
        private static MethodInfo _forceStopVideo;
        private static MethodInfo _transitionPlay;

        private static MonoBehaviour _instance;
        private static bool _skipped;
        private static float _firstSeen;
        private static int _lastScan;

        internal static void Install()
        {
            Active = false;
            Reason = null;
            _instance = null;
            _skipped = false;
            _firstSeen = 0f;
            _lastScan = 0;

            try
            {
                _loadMainMenuType = AccessTools.TypeByName("LoadMainMenu");
                if (_loadMainMenuType == null)
                {
                    Reason = "LoadMainMenu type not found";
                    return;
                }

                _enableMainMenu = AccessTools.Method(_loadMainMenuType, "EnableMainMenu");
                _spineField = AccessTools.Field(_loadMainMenuType, "spine");
                _controllerRecommendedField = AccessTools.Field(
                    _loadMainMenuType, "ControllerRecommended");

                Type videoPlayer = AccessTools.TypeByName("MMTools.MMVideoPlayer");
                if (videoPlayer != null)
                    _forceStopVideo = AccessTools.Method(videoPlayer, "ForceStopVideo");

                Type transition = AccessTools.TypeByName("MMTools.MMTransition");
                if (transition != null)
                {
                    foreach (MethodInfo candidate in transition.GetMethods(
                                 BindingFlags.Public | BindingFlags.Static))
                    {
                        if (candidate.Name == "Play"
                            && candidate.GetParameters().Length == 7)
                        {
                            _transitionPlay = candidate;
                            break;
                        }
                    }
                }

                Active = _transitionPlay != null || _enableMainMenu != null;
                Reason = Active
                    ? "startup splash skipped automatically"
                    : "intro skip targets not found";
            }
            catch (Exception e)
            {
                Active = false;
                Reason = "reflection failed: " + e.GetType().Name + ": " + e.Message;
                Plugin.Log.LogWarning("IntroSkip: " + Reason);
            }
        }

        internal static void Tick()
        {
            if (!Active || _skipped)
                return;

            if (_instance == null)
            {
                // FindObjectOfType walks the scene; at frame rate that is a stall,
                // and this runs until the menu controller exists.
                int now = Environment.TickCount;
                int sinceScan = unchecked(now - _lastScan);
                if (sinceScan >= 0 && sinceScan < 250)
                    return;
                _lastScan = now;

                _instance = UnityEngine.Object.FindObjectOfType(_loadMainMenuType)
                    as MonoBehaviour;
                if (_instance == null)
                    return;

                _firstSeen = Time.realtimeSinceStartup;
            }

            // Let the splash run long enough for LocalizationManager.SetupFonts
            // and the menu assets to initialise. Skipping at 0.75 s left the
            // first loaded base without its follower until a room reload.
            if (Time.realtimeSinceStartup - _firstSeen < 3f)
                return;

            Skip(_instance);
        }

        private static void Skip(MonoBehaviour instance)
        {
            _skipped = true;

            try
            {
                instance.StopAllCoroutines();

                if (_spineField != null)
                {
                    var spine = _spineField.GetValue(instance) as Component;
                    if (spine != null)
                        spine.gameObject.SetActive(false);
                }

                if (_controllerRecommendedField != null)
                {
                    var recommended = _controllerRecommendedField.GetValue(instance) as GameObject;
                    if (recommended != null)
                        recommended.SetActive(false);
                }

                if (_forceStopVideo != null)
                {
                    try
                    {
                        _forceStopVideo.Invoke(null, null);
                    }
                    catch (Exception e)
                    {
                        Plugin.Log.LogWarning("IntroSkip: could not stop the video: " + e.Message);
                    }
                }

                if (PlayMainMenuTransition())
                {
                    Plugin.Log.LogInfo("IntroSkip: skipped the startup splash chain.");
                    return;
                }

                if (_enableMainMenu == null)
                {
                    Plugin.Log.LogWarning("IntroSkip: no menu transition available.");
                    return;
                }

                var routine = _enableMainMenu.Invoke(instance, null) as IEnumerator;
                if (routine == null)
                {
                    Plugin.Log.LogWarning("IntroSkip: EnableMainMenu returned no routine.");
                    return;
                }

                instance.StartCoroutine(routine);
                Plugin.Log.LogInfo("IntroSkip: skipped the startup splash chain.");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("IntroSkip failed: " + e);
            }
        }

        private static bool PlayMainMenuTransition()
        {
            if (_transitionPlay == null)
                return false;

            try
            {
                ParameterInfo[] parameters = _transitionPlay.GetParameters();
                var args = new object[parameters.Length];

                // The game calls this as:
                // Play(0, 0, "Main Menu", 1f, "", null, null)
                for (int i = 0; i < args.Length; i++)
                {
                    Type type = parameters[i].ParameterType;
                    args[i] = type.IsEnum
                        ? Enum.ToObject(type, 0)
                        : (type == typeof(string)
                            ? string.Empty
                            : (type.IsValueType
                                ? Activator.CreateInstance(type)
                                : null));
                }

                args[2] = "Main Menu";
                args[3] = 1f;

                _transitionPlay.Invoke(null, args);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("IntroSkip transition failed: " + e.Message);
                return false;
            }
        }
    }
}
