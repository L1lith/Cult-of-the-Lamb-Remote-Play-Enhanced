using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace RemotePlayEnhanced
{
    /// <summary>
    /// Skips the startup splash chain (Spine logo, Devolver video and the
    /// controller-recommended screen) as soon as any keyboard, mouse or
    /// joystick button is pressed.
    ///
    /// LoadMainMenu normally finishes RunSplashScreens and then starts its own
    /// private EnableMainMenu coroutine. This feature stops the splash
    /// coroutine, hides its visuals, stops the video and starts that same
    /// transition, so the main menu appears immediately.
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

        private static Type _mainMenuType;
        private static MethodInfo _startInput;
        private static MethodInfo _transitionPlay;

        private static MonoBehaviour _instance;
        private static MonoBehaviour _mainMenuInstance;
        private static bool _skipped;
        private static bool _mainMenuSkipped;
        private static bool _skipRequested;
        private static float _skipRequestExpires;
        private static float _chainSkipUntil;

        private static bool _rewiredChecked;
        private static object _rewiredControllers;
        private static MethodInfo _rewiredAnyButtonDown;

        internal static void Install()
        {
            Active = false;
            Reason = null;
            _instance = null;
            _skipped = false;
            _skipRequested = false;

            try
            {
                _loadMainMenuType = AccessTools.TypeByName("LoadMainMenu");
                if (_loadMainMenuType != null)
                {
                    _enableMainMenu = AccessTools.Method(_loadMainMenuType, "EnableMainMenu");
                    _spineField = AccessTools.Field(_loadMainMenuType, "spine");
                    _controllerRecommendedField = AccessTools.Field(
                        _loadMainMenuType, "ControllerRecommended");
                }

                _mainMenuType = AccessTools.TypeByName(
                    "Lamb.UI.MainMenu.MainMenuController");
                if (_mainMenuType != null)
                    _startInput = AccessTools.Method(_mainMenuType, "StartInput");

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

                Active = (_transitionPlay != null)
                         || (_enableMainMenu != null && _startInput != null)
                         || (_enableMainMenu != null)
                         || (_startInput != null);
                Reason = Active
                    ? "any button skips the startup splash and menu intro"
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
            if (!Active)
                return;

            bool pressed = AnyButtonDown();

            if (_instance == null && !_skipped && _loadMainMenuType != null)
            {
                _instance = UnityEngine.Object.FindObjectOfType(_loadMainMenuType)
                    as MonoBehaviour;
            }

            if (_instance != null && !_skipped)
            {
                bool requested = _skipRequested
                                 && Time.realtimeSinceStartup <= _skipRequestExpires;
                if (requested || pressed)
                {
                    Skip(_instance);
                    return;
                }
            }

            if (_mainMenuInstance == null && !_mainMenuSkipped && _mainMenuType != null)
            {
                _mainMenuInstance = UnityEngine.Object.FindObjectOfType(_mainMenuType)
                    as MonoBehaviour;
            }

            if (_mainMenuInstance != null && !_mainMenuSkipped)
            {
                bool chainSkip = Time.realtimeSinceStartup <= _chainSkipUntil;
                if (chainSkip || pressed)
                    SkipMainMenu(_mainMenuInstance);
                return;
            }

            if (_instance == null && _mainMenuInstance == null && pressed)
            {
                // Remember a press made before either intro object is active.
                _skipRequested = true;
                _skipRequestExpires = Time.realtimeSinceStartup + 15f;
            }
        }

        private static void Skip(MonoBehaviour instance)
        {
            _skipped = true;
            _skipRequested = false;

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
                    _chainSkipUntil = Time.realtimeSinceStartup + 15f;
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
                _chainSkipUntil = Time.realtimeSinceStartup + 15f;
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

        private static void SkipMainMenu(MonoBehaviour instance)
        {
            try
            {
                instance.StopAllCoroutines();

                if (_forceStopVideo != null)
                {
                    try
                    {
                        _forceStopVideo.Invoke(null, null);
                    }
                    catch (Exception)
                    {
                        // The video may already have finished.
                    }
                }

                _startInput.Invoke(instance, null);
                _mainMenuSkipped = true;
                Plugin.Log.LogInfo("IntroSkip: skipped the main-menu intro.");
            }
            catch (Exception e)
            {
                // StartInput can run before _uiMainMenu is assigned; retry on
                // the next frame rather than giving up.
                Plugin.Log.LogWarning("IntroSkip main menu failed: " + e.Message);
            }
        }

        private static bool AnyButtonDown()
        {
            if (Input.anyKeyDown)
                return true;

            for (int i = 0; i < 20; i++)
            {
                if (Input.GetKeyDown((KeyCode)((int)KeyCode.JoystickButton0 + i)))
                    return true;
            }

            // The game uses Rewired, and a controller button may not appear in
            // Unity's legacy Input.anyKeyDown on every platform.
            if (!_rewiredChecked)
            {
                _rewiredChecked = true;
                try
                {
                    Type reInput = AccessTools.TypeByName("Rewired.ReInput");
                    PropertyInfo controllers = reInput?.GetProperty(
                        "controllers", BindingFlags.Public | BindingFlags.Static);
                    _rewiredControllers = controllers?.GetValue(null, null);
                    if (_rewiredControllers != null)
                    {
                        _rewiredAnyButtonDown = _rewiredControllers.GetType().GetMethod(
                            "GetAnyButtonDown", Type.EmptyTypes);
                    }
                }
                catch (Exception)
                {
                    _rewiredControllers = null;
                }
            }

            if (_rewiredAnyButtonDown != null)
            {
                try
                {
                    return (bool)_rewiredAnyButtonDown.Invoke(_rewiredControllers, null);
                }
                catch (Exception)
                {
                    _rewiredAnyButtonDown = null;
                }
            }

            return false;
        }
    }
}
