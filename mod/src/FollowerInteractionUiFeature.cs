using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace RemotePlayEnhanced
{
    /// <summary>
    /// Turns the global full-screen follower-interaction panel into a local
    /// floating panel for the player who started the interaction.
    ///
    /// Vanilla UIFollowerInteraction.Show sets Time.timeScale = 0 and moves the
    /// shared camera. In co-op that freezes and covers every player. The panel
    /// is instead kept near the interacting player and clamped to that
    /// player's split-screen viewport; game time keeps running.
    /// </summary>
    internal static class FollowerInteractionUiFeature
    {
        internal const string Id = "local-follower-interaction";

        internal static bool Active { get; private set; }
        internal static string Reason { get; private set; }

        private static Type _uiType;
        private static Type _interactionType;
        private static Type _summaryType;
        private static Type _wheelType;
        private static Type _conversationType;
        private static Type _dialogueType;
        private static Type _letterBoxType;
        private static Type _uiMenuBaseType;
        private static FieldInfo _containerField;
        private static FieldInfo _canvasField;
        private static FieldInfo _summaryCanvasField;
        private static FieldInfo _wheelContainerField;
        private static FieldInfo _wheelCanvasField;
        private static FieldInfo _conversationWheelField;
        private static FieldInfo _conversationSpeechField;
        private static FieldInfo _dialogueInstanceField;
        private static FieldInfo _dialogueControlCameraField;
        private static FieldInfo _dialogueIsPlayingField;
        private static FieldInfo _dialogueSpeechField;
        private static FieldInfo _dialogueIsBarkField;
        private static Type _speechBubbleType;
        private static FieldInfo _speechBubbleRT;
        private static FieldInfo _speechTarget;
        private static FieldInfo _speechOffset;
        private static FieldInfo _speechCanvas;
        private static MethodInfo _cameraConversationMode;
        private static MethodInfo _letterBoxHide;
        private static FieldInfo _letterBoxIsPlaying;
        private static FieldInfo _cameraConversation;
        private static FieldInfo _managerConversation;
        private static FieldInfo _managerInstance;
        private static Type _dialogueWheelType;
        private static int _lastDebug;
        private static int _lastSuppressLog;
        private static FieldInfo _biomeDepthField;
        private static FieldInfo _effectEnabledField;
        private static PropertyInfo _effectEnabledProperty;
        private static object _depthSettings;
        private static bool _depthOriginalEnabled;
        private static bool _depthSaved;
        private static FieldInfo _cameraIsMovingField;
        private static FieldInfo _coopActive;
        private static FieldInfo _playerInstance;
        private static FieldInfo _playersCount;
        private static FieldInfo _interactionPlayer;
        private static MethodInfo _getGameManager;
        private static MethodInfo _setCameraOffset;
        private static Harmony _harmony;

        private static MonoBehaviour _instance;
        private static Transform _container;
        private static Vector3 _originalPosition;
        private static Vector3 _originalScale;
        private static bool _saved;
        private static bool _positioned;

        private static MonoBehaviour _summaryInstance;
        private static Canvas _summaryCanvasComponent;
        private static GameObject _summaryCanvas;
        private static Vector3 _summaryOriginalPosition;
        private static Vector3 _summaryOriginalScale;
        private static bool _summarySaved;
        private static bool _summaryOpen;

        private static MonoBehaviour _wheelInstance;
        private static Transform _wheelContainer;
        private static Canvas _wheelCanvas;
        private static Vector3 _wheelOriginalPosition;
        private static Vector3 _wheelOriginalScale;
        private static bool _wheelSaved;
        private static bool _wheelOpen;

        private static MonoBehaviour _conversationInstance;
        private static GameObject _conversationWheel;
        private static Canvas _conversationCanvas;
        private static Vector3 _conversationOriginalPosition;
        private static Vector3 _conversationOriginalScale;
        private static bool _conversationSaved;
        private static bool _conversationOpen;

        private static GameObject _dialogueRootObject;
        private static Transform _dialogueRoot;
        private static Component _dialogueSpeech;
        private static Canvas _dialogueCanvas;
        private static Vector3 _dialogueOriginalPosition;
        private static Vector3 _dialogueOriginalScale;
        private static bool _dialogueSaved;
        private static bool _dialogueOpen;
        private static bool _dialogueInitialized;

        internal static bool SummaryOpen
        {
            get { return _summaryOpen || _wheelOpen || _conversationOpen || _dialogueOpen; }
        }

        internal static bool LocalUiOpen { get { return SummaryOpen; } }

        internal static void Install()
        {
            Active = false;
            Reason = null;
            _instance = null;
            _container = null;
            _saved = false;
            _positioned = false;
            _summaryInstance = null;
            _summaryCanvas = null;
            _summaryCanvasComponent = null;
            _summarySaved = false;
            _summaryOpen = false;
            _wheelInstance = null;
            _wheelContainer = null;
            _wheelCanvas = null;
            _wheelSaved = false;
            _wheelOpen = false;
            _conversationInstance = null;
            _conversationWheel = null;
            _conversationCanvas = null;
            _conversationSaved = false;
            _conversationOpen = false;
            _dialogueRootObject = null;
            _dialogueRoot = null;
            _dialogueCanvas = null;
            _dialogueSaved = false;
            _dialogueOpen = false;
            _dialogueInitialized = false;

            try
            {
                _uiType = AccessTools.TypeByName("UIFollowerInteraction");
                if (_uiType == null)
                {
                    Reason = "UIFollowerInteraction type not found";
                    return;
                }

                _containerField = AccessTools.Field(_uiType, "Container");
                _canvasField = AccessTools.Field(_uiType, "canvas");
                if (_containerField == null)
                {
                    Reason = "UIFollowerInteraction.Container not found";
                    return;
                }

                Type coopManager = AccessTools.TypeByName("CoopManager");
                if (coopManager != null)
                    _coopActive = AccessTools.Field(coopManager, "CoopActive");

                Type playerFarming = AccessTools.TypeByName("PlayerFarming");
                if (playerFarming != null)
                {
                    _playerInstance = AccessTools.Field(playerFarming, "Instance");
                    _playersCount = AccessTools.Field(playerFarming, "playersCount");
                }

                _interactionType = AccessTools.TypeByName("interaction_FollowerInteraction");
                if (_interactionType != null)
                    _interactionPlayer = AccessTools.Field(_interactionType, "playerFarming");

                MethodInfo show = AccessTools.Method(_uiType, "Show");
                MethodInfo close = AccessTools.Method(_uiType, "Close");
                if (show == null || close == null)
                {
                    Reason = "UIFollowerInteraction Show/Close not found";
                    return;
                }

                MethodInfo showPostfix = typeof(FollowerInteractionUiFeature).GetMethod(
                    "ShowPostfix", BindingFlags.Static | BindingFlags.NonPublic);
                MethodInfo closePrefix = typeof(FollowerInteractionUiFeature).GetMethod(
                    "ClosePrefix", BindingFlags.Static | BindingFlags.NonPublic);

                _harmony = new Harmony(Plugin.Guid + ".follower-ui");
                _harmony.Patch(show, postfix: new HarmonyMethod(showPostfix));
                _harmony.Patch(close, prefix: new HarmonyMethod(closePrefix));

                _uiMenuBaseType = AccessTools.TypeByName("Lamb.UI.UIMenuBase");
                if (_uiMenuBaseType != null)
                    _summaryCanvasField = AccessTools.Field(_uiMenuBaseType, "_canvas");

                _summaryType = AccessTools.TypeByName(
                    "Lamb.UI.UIFollowerSummaryMenuController");
                Type uiManager = AccessTools.TypeByName("Lamb.UI.UIManager");
                MethodInfo showSummary = uiManager == null
                    ? null
                    : AccessTools.Method(uiManager, "ShowFollowerSummaryMenu");
                if (showSummary != null && _summaryType != null)
                {
                    MethodInfo summaryPostfix = typeof(FollowerInteractionUiFeature).GetMethod(
                        "SummaryPostfix", BindingFlags.Static | BindingFlags.NonPublic);
                    _harmony.Patch(showSummary, postfix: new HarmonyMethod(summaryPostfix));

                    MethodInfo onHide = AccessTools.Method(_summaryType, "OnHideCompleted");
                    if (onHide != null)
                    {
                        MethodInfo summaryClosed = typeof(FollowerInteractionUiFeature).GetMethod(
                            "SummaryClosed", BindingFlags.Static | BindingFlags.NonPublic);
                        _harmony.Patch(onHide, prefix: new HarmonyMethod(summaryClosed));
                    }
                }

                _wheelType = AccessTools.TypeByName("UIFollowerInteractionWheel");
                if (_wheelType != null)
                {
                    _wheelContainerField = AccessTools.Field(_wheelType, "Container");
                    _wheelCanvasField = AccessTools.Field(_wheelType, "canvas");
                    MethodInfo wheelPlay = AccessTools.Method(_wheelType, "Play");
                    MethodInfo wheelDisable = AccessTools.Method(_wheelType, "OnDisable");
                    if (wheelPlay != null)
                    {
                        MethodInfo wheelPostfix = typeof(FollowerInteractionUiFeature).GetMethod(
                            "WheelPostfix", BindingFlags.Static | BindingFlags.NonPublic);
                        _harmony.Patch(wheelPlay, postfix: new HarmonyMethod(wheelPostfix));
                    }
                    if (wheelDisable != null)
                    {
                        MethodInfo wheelClosed = typeof(FollowerInteractionUiFeature).GetMethod(
                            "WheelClosed", BindingFlags.Static | BindingFlags.NonPublic);
                        _harmony.Patch(wheelDisable, prefix: new HarmonyMethod(wheelClosed));
                    }
                }

                _conversationType = AccessTools.TypeByName("ConversationManager");
                if (_conversationType != null)
                {
                    _conversationWheelField = AccessTools.Field(_conversationType, "OptionWheel");
                    _conversationSpeechField = AccessTools.Field(_conversationType, "SpeechBubble");

                    MethodInfo newConversation = AccessTools.Method(
                        _conversationType, "NewConversation");
                    MethodInfo endConversation = AccessTools.Method(
                        _conversationType, "EndConversation");
                    if (newConversation != null)
                    {
                        MethodInfo conversationPostfix = typeof(FollowerInteractionUiFeature).GetMethod(
                            "ConversationPostfix", BindingFlags.Static | BindingFlags.NonPublic);
                        _harmony.Patch(
                            newConversation,
                            postfix: new HarmonyMethod(conversationPostfix));
                    }
                    if (endConversation != null)
                    {
                        MethodInfo conversationClosed = typeof(FollowerInteractionUiFeature).GetMethod(
                            "ConversationClosed", BindingFlags.Static | BindingFlags.NonPublic);
                        _harmony.Patch(
                            endConversation,
                            prefix: new HarmonyMethod(conversationClosed));
                    }
                }

                Type gameManager = AccessTools.TypeByName("GameManager");
                if (gameManager != null)
                {
                    _getGameManager = AccessTools.Method(gameManager, "GetInstance");
                    _setCameraOffset = AccessTools.Method(
                        gameManager, "CameraSetOffset", new[] { typeof(Vector3) });
                    _cameraConversationMode = AccessTools.Method(
                        gameManager, "CameraSetConversationMode", new[] { typeof(bool) });
                }

                Type cameraFollow = AccessTools.TypeByName("CameraFollowTarget");
                if (cameraFollow != null)
                {
                    _cameraIsMovingField = AccessTools.Field(
                        cameraFollow, "<IsMoving>k__BackingField");
                    _cameraConversation = AccessTools.Field(
                        cameraFollow, "IN_CONVERSATION");
                }

                if (_conversationType != null)
                {
                    _managerConversation = AccessTools.Field(
                        _conversationType, "IN_CONVERSATION");
                    _managerInstance = AccessTools.Field(
                        _conversationType, "instance");
                }

                _dialogueWheelType = AccessTools.TypeByName("MMTools.DialogueWheel");

                Type biome = AccessTools.TypeByName("BiomeConstants");
                if (biome != null)
                {
                    _biomeDepthField = AccessTools.Field(biome, "depthoffield");
                    if (_biomeDepthField != null)
                    {
                        Type settingsType = _biomeDepthField.FieldType;
                        _effectEnabledField = AccessTools.Field(settingsType, "enabled");
                        if (_effectEnabledField == null)
                        {
                            _effectEnabledProperty = AccessTools.Property(
                                settingsType, "enabled");
                        }
                    }
                }

                MethodInfo setTimeScale = AccessTools.Method(
                    typeof(Time), "set_timeScale");
                if (setTimeScale != null)
                {
                    MethodInfo scalePrefix = typeof(FollowerInteractionUiFeature).GetMethod(
                        "TimeScalePrefix", BindingFlags.Static | BindingFlags.NonPublic);
                    try
                    {
                        _harmony.Patch(
                            setTimeScale,
                            prefix: new HarmonyMethod(scalePrefix));
                    }
                    catch (Exception e)
                    {
                        Plugin.Log.LogWarning(
                            "FollowerUI: could not patch Time.timeScale: " + e.Message);
                    }
                }

                _speechBubbleType = AccessTools.TypeByName("MMTools.SpeechBubble");
                if (_speechBubbleType != null)
                {
                    _speechBubbleRT = AccessTools.Field(_speechBubbleType, "BubbleRT");
                    _speechTarget = AccessTools.Field(_speechBubbleType, "_targetTransform");
                    _speechOffset = AccessTools.Field(_speechBubbleType, "_offset");
                    _speechCanvas = AccessTools.Field(_speechBubbleType, "canvas");

                    MethodInfo bubbleLate = AccessTools.Method(_speechBubbleType, "LateUpdate");
                    if (bubbleLate != null)
                    {
                        MethodInfo bubblePostfix = typeof(FollowerInteractionUiFeature).GetMethod(
                            "SpeechBubblePostfix", BindingFlags.Static | BindingFlags.NonPublic);
                        _harmony.Patch(
                            bubbleLate,
                            postfix: new HarmonyMethod(bubblePostfix));
                    }
                }

                _letterBoxType = AccessTools.TypeByName("LetterBox");
                if (_letterBoxType != null)
                {
                    _letterBoxIsPlaying = AccessTools.Field(_letterBoxType, "IsPlaying");
                    _letterBoxHide = AccessTools.Method(
                        _letterBoxType, "Hide", new[] { typeof(bool) });
                    MethodInfo letterBoxShow = AccessTools.Method(
                        _letterBoxType, "Show", new[] { typeof(bool) });
                    if (letterBoxShow != null)
                    {
                        MethodInfo letterBoxPrefix = typeof(FollowerInteractionUiFeature).GetMethod(
                            "LetterBoxShowPrefix", BindingFlags.Static | BindingFlags.NonPublic);
                        _harmony.Patch(letterBoxShow, prefix: new HarmonyMethod(letterBoxPrefix));
                    }
                }

                if (_cameraConversationMode != null)
                {
                    MethodInfo conversationPrefix = typeof(FollowerInteractionUiFeature).GetMethod(
                        "ConversationModePrefix", BindingFlags.Static | BindingFlags.NonPublic);
                    if (conversationPrefix != null)
                    {
                        _harmony.Patch(
                            _cameraConversationMode,
                            prefix: new HarmonyMethod(conversationPrefix));
                    }
                }

                _dialogueType = AccessTools.TypeByName("MMTools.MMConversation");
                if (_dialogueType != null)
                {
                    _dialogueInstanceField = AccessTools.Field(_dialogueType, "Instance");
                    _dialogueControlCameraField = AccessTools.Field(_dialogueType, "ControlCamera");
                    _dialogueIsPlayingField = AccessTools.Field(_dialogueType, "isPlaying");
                    _dialogueSpeechField = AccessTools.Field(_dialogueType, "SpeechBubble");
                    _dialogueIsBarkField = AccessTools.Field(_dialogueType, "isBark");
                    MethodInfo playDialogue = AccessTools.Method(_dialogueType, "Play");
                    if (playDialogue != null)
                    {
                        Plugin.Log.LogInfo("FollowerUI: MMConversation.Play patched.");
                        MethodInfo dialoguePrefix = typeof(FollowerInteractionUiFeature).GetMethod(
                            "DialoguePrefix", BindingFlags.Static | BindingFlags.NonPublic);
                        MethodInfo dialoguePostfix = typeof(FollowerInteractionUiFeature).GetMethod(
                            "DialoguePostfix", BindingFlags.Static | BindingFlags.NonPublic);
                        _harmony.Patch(
                            playDialogue,
                            prefix: new HarmonyMethod(dialoguePrefix),
                            postfix: new HarmonyMethod(dialoguePostfix));
                    }

                    MethodInfo cameraWait = AccessTools.Method(
                        _dialogueType, "WaitForCameraToStop");
                    if (cameraWait != null)
                    {
                        MethodInfo waitPrefix = typeof(FollowerInteractionUiFeature).GetMethod(
                            "CameraWaitPrefix", BindingFlags.Static | BindingFlags.NonPublic);
                        _harmony.Patch(cameraWait, prefix: new HarmonyMethod(waitPrefix));
                    }

                    MethodInfo closeDialogue = AccessTools.Method(_dialogueType, "Close");
                    MethodInfo closeImmediately = AccessTools.Method(
                        _dialogueType, "CloseImmediately");
                    MethodInfo dialogueClosed = typeof(FollowerInteractionUiFeature).GetMethod(
                        "DialogueClosed", BindingFlags.Static | BindingFlags.NonPublic);
                    if (closeDialogue != null)
                        _harmony.Patch(closeDialogue, prefix: new HarmonyMethod(dialogueClosed));
                    if (closeImmediately != null)
                        _harmony.Patch(closeImmediately, prefix: new HarmonyMethod(dialogueClosed));
                }

                Active = true;
                Reason = "follower interaction is local to the interacting player";
            }
            catch (Exception e)
            {
                Active = false;
                Reason = "reflection failed: " + e.GetType().Name + ": " + e.Message;
                Plugin.Log.LogWarning("FollowerUI: " + Reason);
            }
        }

        private static void ShowPostfix(MonoBehaviour __instance)
        {
            Plugin.Log.LogInfo("FollowerUI: UIFollowerInteraction.Show hit.");
            if (!Active || !CoopActive())
                return;

            try
            {
                _instance = __instance;
                _container = _containerField.GetValue(__instance) as Transform;
                if (_container == null)
                {
                    Plugin.Log.LogWarning("FollowerUI: Container is missing.");
                    return;
                }

                _originalPosition = _container.localPosition;
                _originalScale = _container.localScale;
                _saved = true;
                _positioned = true;

                // Other players must keep moving while one player is talking.
                Time.timeScale = 1f;

                Plugin.Log.LogInfo(
                    "FollowerUI: local interaction panel for "
                    + PlayerName() + ".");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("FollowerUI show failed: " + e.Message);
            }
        }

        private static void SummaryPostfix(object __result)
        {
            Plugin.Log.LogInfo("FollowerUI: ShowFollowerSummaryMenu hit.");
            if (!Active || !CoopActive())
                return;

            MonoBehaviour instance = __result as MonoBehaviour;
            if (instance == null)
                return;

            try
            {
                _summaryInstance = instance;
                _summaryOpen = true;
                Time.timeScale = 1f;
                ResetCameraOffset();

                _summaryCanvasComponent = _summaryCanvasField == null
                    ? null
                    : _summaryCanvasField.GetValue(instance) as Canvas;
                _summaryCanvas = _summaryCanvasComponent != null
                    ? _summaryCanvasComponent.gameObject
                    : instance.gameObject;

                Transform transform = _summaryCanvas.transform;
                _summaryOriginalPosition = transform.localPosition;
                _summaryOriginalScale = transform.localScale;
                _summarySaved = true;

                Plugin.Log.LogInfo(
                    "FollowerUI: local follower summary for " + PlayerName() + ".");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("FollowerUI summary failed: " + e.Message);
            }
        }

        private static bool LetterBoxShowPrefix()
        {
            return !(Active && CoopActive()
                     && !DialogueNoFreezeFeature.Scripted);
        }

        private static bool ConversationModePrefix(ref bool __0)
        {
            if (Active && CoopActive()
                && !DialogueNoFreezeFeature.Scripted)
                __0 = false;
            return true;
        }

        private static bool TimeScalePrefix(ref float __0)
        {
            if (Active && _dialogueOpen && !IsBark())
                __0 = 1f;
            return true;
        }

        private static void DialoguePrefix()
        {
            if (IsBark())
                return;

            Plugin.Log.LogInfo(
                "FollowerUI: dialogue prefix; active=" + Active
                + " coop=" + CoopActive());
            if (Active && CoopActive())
                _dialogueOpen = true;
        }

        private static bool CameraWaitPrefix(Action __0, ref IEnumerator __result)
        {
            if (!Active || !CoopActive() || !_dialogueOpen)
                return true;

            __result = ImmediateCameraWait(__0);
            return false;
        }

        private static IEnumerator ImmediateCameraWait(Action callback)
        {
            yield return null;
            if (callback != null)
                callback();
        }

        private static void DialoguePostfix()
        {
            Plugin.Log.LogInfo(
                "FollowerUI: dialogue postfix; active=" + Active
                + " coop=" + CoopActive());
            EnsureLocalDialogue();
        }

        private static void EnsureLocalDialogue()
        {
            if (!Active || !CoopActive() || _dialogueInitialized)
                return;

            try
            {
                _dialogueOpen = true;
                _dialogueOpen = true;
                Time.timeScale = 1f;
                if (_dialogueControlCameraField != null)
                    _dialogueControlCameraField.SetValue(null, false);

                SetConversationMode(false);
                ResetCameraOffset();
                HideLetterbox();
                DisableDepthOfField();
                ForceCameraStopped();

                _dialogueRootObject = _dialogueInstanceField == null
                    ? null
                    : _dialogueInstanceField.GetValue(null) as GameObject;
                _dialogueRoot = _dialogueRootObject == null
                    ? null
                    : _dialogueRootObject.transform;
                _dialogueCanvas = _dialogueRootObject == null
                    ? null
                    : _dialogueRootObject.GetComponentInParent<Canvas>();
                _dialogueSpeech = _dialogueRootObject == null || _dialogueSpeechField == null
                    ? null
                    : _dialogueSpeechField.GetValue(
                        _dialogueRootObject.GetComponent(_dialogueType)) as Component;

                if (_dialogueRoot != null)
                {
                    _dialogueOriginalPosition = _dialogueRoot.localPosition;
                    _dialogueOriginalScale = _dialogueRoot.localScale;
                    _dialogueSaved = true;
                }

                _dialogueInitialized = true;
                Plugin.Log.LogInfo(
                    "FollowerUI: local dialogue for " + PlayerName() + ".");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("FollowerUI dialogue failed: " + e.Message);
            }
        }

        private static void DialogueClosed()
        {
            Plugin.Log.LogInfo("FollowerUI: dialogue closed.");
            EndLocalDialogue();
        }

        private static void EndLocalDialogue()
        {
            if (!_dialogueOpen)
                return;

            try
            {
                if (_dialogueRoot != null && _dialogueSaved)
                {
                    _dialogueRoot.localPosition = _dialogueOriginalPosition;
                    _dialogueRoot.localScale = _dialogueOriginalScale;
                }
            }
            catch (Exception)
            {
                // The dialogue root may already be inactive.
            }

            _dialogueOpen = false;
            _dialogueInitialized = false;
            _dialogueSaved = false;
            _dialogueRoot = null;
            _dialogueRootObject = null;
            _dialogueCanvas = null;
            _dialogueSpeech = null;
            RestoreDepthOfField();
        }

        private static void ForceCameraStopped()
        {
            if (_cameraIsMovingField == null)
                return;

            try
            {
                _cameraIsMovingField.SetValue(
                    _cameraIsMovingField.IsStatic ? null : CameraFollowInstance(),
                    false);
            }
            catch (Exception)
            {
                // The camera may not exist yet.
            }
        }

        private static object CameraFollowInstance()
        {
            if (_getGameManager == null)
                return null;

            try
            {
                object manager = _getGameManager.Invoke(null, null);
                if (manager == null)
                    return null;

                PropertyInfo property = manager.GetType().GetProperty("CamFollowTarget");
                return property == null ? null : property.GetValue(manager, null);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void DisableDepthOfField()
        {
            if (_biomeDepthField == null
                || (_effectEnabledField == null && _effectEnabledProperty == null))
                return;

            try
            {
                object settings = _depthSettings;
                if (settings == null)
                {
                    Type cameraFollow = AccessTools.TypeByName("CameraFollowTarget");
                if (cameraFollow != null)
                {
                    _cameraIsMovingField = AccessTools.Field(
                        cameraFollow, "<IsMoving>k__BackingField");
                    _cameraConversation = AccessTools.Field(
                        cameraFollow, "IN_CONVERSATION");
                }

                if (_conversationType != null)
                {
                    _managerConversation = AccessTools.Field(
                        _conversationType, "IN_CONVERSATION");
                    _managerInstance = AccessTools.Field(
                        _conversationType, "instance");
                }

                _dialogueWheelType = AccessTools.TypeByName("MMTools.DialogueWheel");

                Type biome = AccessTools.TypeByName("BiomeConstants");
                    UnityEngine.Object instance = biome == null
                        ? null
                        : UnityEngine.Object.FindObjectOfType(biome);
                    if (instance == null)
                        return;

                    settings = _biomeDepthField.GetValue(instance);
                    if (settings == null)
                        return;

                    _depthSettings = settings;
                    _depthOriginalEnabled = _effectEnabledField != null
                        ? (bool)_effectEnabledField.GetValue(settings)
                        : (bool)_effectEnabledProperty.GetValue(settings, null);
                    _depthSaved = true;
                }

                if (_effectEnabledField != null)
                    _effectEnabledField.SetValue(settings, false);
                else
                    _effectEnabledProperty.SetValue(settings, false, null);
            }
            catch (Exception)
            {
                // Post-processing is optional; never break the conversation.
            }
        }

        private static void RestoreDepthOfField()
        {
            if (!_depthSaved
                || _depthSettings == null
                || (_effectEnabledField == null && _effectEnabledProperty == null))
                return;

            try
            {
                if (_effectEnabledField != null)
                    _effectEnabledField.SetValue(_depthSettings, _depthOriginalEnabled);
                else if (_effectEnabledProperty != null)
                    _effectEnabledProperty.SetValue(
                        _depthSettings, _depthOriginalEnabled, null);
            }
            catch (Exception)
            {
                // The room may have been destroyed.
            }

            _depthSettings = null;
            _depthSaved = false;
        }

        private static void SetConversationMode(bool value)
        {
            if (_getGameManager == null || _cameraConversationMode == null)
                return;

            try
            {
                object manager = _getGameManager.Invoke(null, null);
                if (manager != null)
                    _cameraConversationMode.Invoke(manager, new object[] { value });
            }
            catch (Exception)
            {
                // Camera mode is best-effort.
            }
        }

        private static void HideLetterbox()
        {
            if (_letterBoxHide == null)
                return;

            try
            {
                _letterBoxHide.Invoke(null, new object[] { false });
            }
            catch (Exception)
            {
                // Letterbox may not exist in this scene.
            }
        }

        private static void ConversationPostfix(MonoBehaviour __instance)
        {
            Plugin.Log.LogInfo("FollowerUI: ConversationManager.NewConversation hit.");
            if (!Active || !CoopActive())
                return;

            try
            {
                _conversationInstance = __instance;
                _conversationOpen = true;
                Time.timeScale = 1f;
                ResetCameraOffset();

                _conversationWheel = _conversationWheelField == null
                    ? null
                    : _conversationWheelField.GetValue(__instance) as GameObject;
                _conversationCanvas = _conversationWheel == null
                    ? null
                    : _conversationWheel.GetComponentInParent<Canvas>();

                if (_conversationWheel != null)
                {
                    _conversationOriginalPosition = _conversationWheel.transform.localPosition;
                    _conversationOriginalScale = _conversationWheel.transform.localScale;
                    _conversationSaved = true;
                }

                Plugin.Log.LogInfo(
                    "FollowerUI: local conversation for " + PlayerName() + ".");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("FollowerUI conversation failed: " + e.Message);
            }
        }

        private static void ConversationClosed()
        {
            if (!_conversationOpen)
                return;

            try
            {
                if (_conversationWheel != null && _conversationSaved)
                {
                    _conversationWheel.transform.localPosition = _conversationOriginalPosition;
                    _conversationWheel.transform.localScale = _conversationOriginalScale;
                }
            }
            catch (Exception)
            {
                // EndConversation can run while the UI is being destroyed.
            }

            _conversationOpen = false;
            _dialogueRootObject = null;
            _dialogueRoot = null;
            _dialogueCanvas = null;
            _dialogueSaved = false;
            _dialogueOpen = false;
            _dialogueInitialized = false;
            _conversationSaved = false;
            _conversationInstance = null;
            _conversationWheel = null;
            _conversationCanvas = null;
        }

        private static void WheelPostfix(MonoBehaviour __instance)
        {
            Plugin.Log.LogInfo("FollowerUI: UIFollowerInteractionWheel.Play hit.");
            if (!Active || !CoopActive())
                return;

            try
            {
                _wheelInstance = __instance;
                _wheelContainer = _wheelContainerField == null
                    ? null
                    : _wheelContainerField.GetValue(__instance) as Transform;
                _wheelCanvas = _wheelCanvasField == null
                    ? null
                    : _wheelCanvasField.GetValue(__instance) as Canvas;
                if (_wheelContainer == null)
                {
                    Plugin.Log.LogWarning("FollowerUI: wheel Container is missing.");
                    return;
                }

                _wheelOriginalPosition = _wheelContainer.localPosition;
                _wheelOriginalScale = _wheelContainer.localScale;
                _wheelSaved = true;
                _wheelOpen = true;
                Time.timeScale = 1f;
                ResetCameraOffset();

                Plugin.Log.LogInfo(
                    "FollowerUI: local interaction wheel for " + PlayerName() + ".");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("FollowerUI wheel failed: " + e.Message);
            }
        }

        private static void WheelClosed()
        {
            if (!_wheelOpen)
                return;

            try
            {
                if (_wheelContainer != null && _wheelSaved)
                {
                    _wheelContainer.localPosition = _wheelOriginalPosition;
                    _wheelContainer.localScale = _wheelOriginalScale;
                }
            }
            catch (Exception)
            {
                // The wheel may already be hidden or destroyed.
            }

            _wheelOpen = false;
            _conversationInstance = null;
            _conversationWheel = null;
            _conversationCanvas = null;
            _conversationSaved = false;
            _conversationOpen = false;
            _dialogueRootObject = null;
            _dialogueRoot = null;
            _dialogueCanvas = null;
            _dialogueSaved = false;
            _dialogueOpen = false;
            _dialogueInitialized = false;
            _wheelSaved = false;
            _wheelInstance = null;
            _wheelContainer = null;
            _wheelCanvas = null;
        }

        private static void SummaryClosed()
        {
            if (!_summaryOpen)
                return;

            try
            {
                if (_summaryCanvas != null && _summarySaved)
                {
                    _summaryCanvas.transform.localPosition = _summaryOriginalPosition;
                    _summaryCanvas.transform.localScale = _summaryOriginalScale;
                }
            }
            catch (Exception)
            {
                // The object may already be destroyed; closing must not throw.
            }

            _summaryOpen = false;
            _summarySaved = false;
            _summaryInstance = null;
            _summaryCanvas = null;
            _summaryCanvasComponent = null;
        }

        private static void ResetCameraOffset()
        {
            if (_getGameManager == null || _setCameraOffset == null)
                return;

            try
            {
                object manager = _getGameManager.Invoke(null, null);
                if (manager != null)
                    _setCameraOffset.Invoke(manager, new object[] { Vector3.zero });
            }
            catch (Exception)
            {
                // Camera offset is cosmetic; never let it break the menu.
            }
        }

        private static void ClosePrefix()
        {
            if (!_positioned)
                return;

            try
            {
                if (_container != null && _saved)
                {
                    _container.localPosition = _originalPosition;
                    _container.localScale = _originalScale;
                }
            }
            catch (Exception)
            {
                // Closing must never throw.
            }

            _positioned = false;
            _saved = false;
            _instance = null;
            _container = null;
        }

        internal static void Tick()
        {
            if (!Active)
                return;

            DebugSnapshot();

            if (CoopActive() && IsConversationActive() && !IsBark())
            {
                if (_dialogueOpen && !IsBark() && Time.timeScale == 0f)
                    Time.timeScale = 1f;

                DisableDepthOfField();
                ForceCameraStopped();
                HideLetterbox();
                SetConversationMode(false);
                ResetCameraOffset();

                int now = Environment.TickCount;
                int elapsed = unchecked(now - _lastSuppressLog);
                if (elapsed > 5000 || elapsed < 0)
                {
                    _lastSuppressLog = now;
                    Plugin.Log.LogInfo(
                        "FollowerUI: suppressing conversation camera/letterbox.");
                }
            }

            try
            {
                bool playing = _dialogueIsPlayingField != null
                               && _dialogueIsPlayingField.GetValue(null) is bool
                               && (bool)_dialogueIsPlayingField.GetValue(null);
                if (playing && !IsBark() && !_dialogueInitialized)
                {
                    Plugin.Log.LogInfo(
                        "FollowerUI: isPlaying fallback; active=" + Active
                        + " coop=" + CoopActive());
                    EnsureLocalDialogue();
                }
                else if (!playing && _dialogueOpen && !IsBark())
                {
                    Plugin.Log.LogInfo("FollowerUI: isPlaying ended dialogue.");
                    EndLocalDialogue();
                }
            }
            catch (Exception)
            {
                // The dialogue fields may disappear during scene changes.
            }

            if (_dialogueOpen)
            {
                DisableDepthOfField();
                ForceCameraStopped();
                if (_dialogueRoot != null)
                    Place(_dialogueRoot, _dialogueOriginalScale, _dialogueCanvas);
                if (_dialogueSpeech != null)
                    PlacePositionOnly(_dialogueSpeech.transform, _dialogueCanvas);
                if (_dialogueRoot != null)
                    return;
            }

            if (_conversationOpen && _conversationWheel != null)
            {
                Place(
                    _conversationWheel.transform,
                    _conversationOriginalScale,
                    _conversationCanvas,
                    0.85f);
                return;
            }

            if (_wheelOpen && _wheelContainer != null)
            {
                Place(_wheelContainer, _wheelOriginalScale, _wheelCanvas, 0.85f);
                return;
            }

            if (_summaryOpen && _summaryCanvas != null)
            {
                Place(_summaryCanvas.transform, _summaryOriginalScale, _summaryCanvasComponent);
                return;
            }

            if (!_positioned || _instance == null || _container == null)
                return;

            Canvas canvas = _canvasField == null
                ? null
                : _canvasField.GetValue(_instance) as Canvas;
            Place(_container, _originalScale, canvas);
        }

        private static void Place(
            Transform container,
            Vector3 originalScale,
            Canvas canvas = null,
            float scaleFactor = 0.62f)
        {
            if (container == null)
                return;

            try
            {
                Component player = Player();
                if (player == null)
                    return;

                Camera camera = SplitScreenFeature.CameraForPlayer(player);
                if (camera == null)
                    camera = Camera.main;
                if (camera == null)
                    return;

                Vector3 world = player.transform.position + Vector3.up * 2.2f;
                Vector3 screen = camera.WorldToScreenPoint(world);

                Rect viewport = camera.pixelRect;
                if (!viewport.Contains(screen)
                    && screen.x >= 0f && screen.x <= viewport.width
                    && screen.y >= 0f && screen.y <= viewport.height)
                {
                    // Some Unity variants report viewport-local pixels.
                    screen.x += viewport.x;
                    screen.y += viewport.y;
                }

                float margin = 48f;
                screen.x = Mathf.Clamp(screen.x, viewport.x + margin, viewport.xMax - margin);
                screen.y = Mathf.Clamp(screen.y + 90f, viewport.y + margin, viewport.yMax - margin);

                if (canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay)
                {
                    Camera uiCamera = canvas.worldCamera;
                    if (uiCamera != null)
                    {
                        float depth = Mathf.Max(1f, canvas.planeDistance);
                        container.position = uiCamera.ScreenToWorldPoint(
                            new Vector3(screen.x, screen.y, depth));
                    }
                }
                else
                {
                    container.position = new Vector3(screen.x, screen.y, 0f);
                }

                Vector3 scale = originalScale * scaleFactor;
                if (scale.sqrMagnitude > 0.0001f)
                    container.localScale = scale;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("FollowerUI tick failed: " + e.Message);
                _positioned = false;
            }
        }

        private static bool IsBark()
        {
            try
            {
                return _dialogueIsBarkField != null
                       && _dialogueIsBarkField.GetValue(null) is bool
                       && (bool)_dialogueIsBarkField.GetValue(null);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static int PlayersCount()
        {
            try
            {
                if (_playersCount != null
                    && _playersCount.GetValue(null) is int count)
                    return count;
            }
            catch (Exception)
            {
                // Diagnostics only.
            }

            return -1;
        }

        private static bool ManagerConversation()
        {
            if (_managerConversation == null || _managerInstance == null)
                return false;

            try
            {
                object manager = _managerInstance.GetValue(null);
                return manager != null
                       && _managerConversation.GetValue(manager) is bool
                       && (bool)_managerConversation.GetValue(manager);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool IsConversationActive()
        {
            try
            {
                if (_dialogueIsPlayingField != null
                    && _dialogueIsPlayingField.GetValue(null) is bool
                    && (bool)_dialogueIsPlayingField.GetValue(null))
                    return true;
                if (_letterBoxIsPlaying != null
                    && _letterBoxIsPlaying.GetValue(null) is bool
                    && (bool)_letterBoxIsPlaying.GetValue(null))
                    return true;
                if (ManagerConversation())
                    return true;
                object follow = CameraFollowInstance();
                return _cameraConversation != null && follow != null
                       && _cameraConversation.GetValue(follow) is bool
                       && (bool)_cameraConversation.GetValue(follow);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void DebugSnapshot()
        {
            int now = Environment.TickCount;
            int elapsed = unchecked(now - _lastDebug);
            if (elapsed < 2000 && elapsed > -2000)
                return;

            try
            {
                bool letter = _letterBoxIsPlaying != null
                              && _letterBoxIsPlaying.GetValue(null) is bool
                              && (bool)_letterBoxIsPlaying.GetValue(null);
                bool mm = _dialogueIsPlayingField != null
                          && _dialogueIsPlayingField.GetValue(null) is bool
                          && (bool)_dialogueIsPlayingField.GetValue(null);
                bool manager = ManagerConversation();
                object follow = CameraFollowInstance();
                bool cameraConv = _cameraConversation != null && follow != null
                                  && _cameraConversation.GetValue(follow) is bool
                                  && (bool)_cameraConversation.GetValue(follow);

                if (!letter && !mm && !manager && !cameraConv)
                    return;

                _lastDebug = now;
                Plugin.Log.LogInfo(
                    "FollowerUI debug: letter=" + letter
                    + " mm=" + mm
                    + " manager=" + manager
                    + " cameraConv=" + cameraConv
                    + " coop=" + CoopActive()
                    + " players=" + PlayersCount()
                    + " scale=" + Time.timeScale);

                LogPresent(_uiType);
                LogPresent(_wheelType);
                LogPresent(_summaryType);
                LogPresent(_conversationType);
                LogPresent(_dialogueType);
                LogPresent(_dialogueWheelType);
            }
            catch (Exception e)
            {
                Plugin.Log.LogInfo("FollowerUI debug failed: " + e.Message);
                _lastDebug = now;
            }
        }

        private static void LogPresent(Type type)
        {
            if (type == null)
                return;

            try
            {
                UnityEngine.Object found = UnityEngine.Object.FindObjectOfType(type);
                if (found == null)
                    return;

                Plugin.Log.LogInfo(
                    "FollowerUI debug object: " + type.FullName
                    + " name=" + found.name
                    + " active=" + ((Component)found).gameObject.activeInHierarchy);
            }
            catch (Exception)
            {
                // Diagnostics only.
            }
        }

        private static void SpeechBubblePostfix(MonoBehaviour __instance)
        {
            if (!Active || !_dialogueOpen || IsBark())
                return;

            try
            {
                RectTransform bubble = _speechBubbleRT == null
                    ? null
                    : _speechBubbleRT.GetValue(__instance) as RectTransform;
                if (bubble == null)
                    return;

                Component player = Player();
                if (player == null)
                    return;

                Camera camera = SplitScreenFeature.CameraForPlayer(player);
                if (camera == null)
                    camera = Camera.main;
                if (camera == null)
                    return;

                Transform target = _speechTarget == null
                    ? null
                    : _speechTarget.GetValue(__instance) as Transform;
                Vector3 world = target == null
                    ? player.transform.position + Vector3.up * 2.2f
                    : target.position;
                if (_speechOffset != null
                    && _speechOffset.GetValue(__instance) is Vector3 offset)
                    world += offset;

                Vector3 screen = ToScreenInViewport(camera, world);
                Rect viewport = camera.pixelRect;
                float margin = 48f + bubble.rect.width * 0.5f;
                screen.x = Mathf.Clamp(screen.x, viewport.x + margin, viewport.xMax - margin);
                screen.y = Mathf.Clamp(screen.y, viewport.y + margin, viewport.yMax - margin);

                Canvas canvas = _speechCanvas == null
                    ? null
                    : _speechCanvas.GetValue(__instance) as Canvas;
                RectTransform parent = bubble.parent as RectTransform;
                Vector2 local;
                if (parent != null
                    && RectTransformUtility.ScreenPointToLocalPointInRectangle(
                        parent,
                        screen,
                        canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay
                            ? canvas.worldCamera
                            : null,
                        out local))
                {
                    bubble.anchoredPosition = local;
                }
            }
            catch (Exception)
            {
                // Bubble placement is cosmetic.
            }
        }

        private static Vector3 ToScreenInViewport(Camera camera, Vector3 world)
        {
            Vector3 screen = camera.WorldToScreenPoint(world);
            Rect viewport = camera.pixelRect;
            if (!viewport.Contains(screen)
                && screen.x >= 0f && screen.x <= viewport.width
                && screen.y >= 0f && screen.y <= viewport.height)
            {
                screen.x += viewport.x;
                screen.y += viewport.y;
            }

            return screen;
        }

        private static void PlacePositionOnly(Transform transform, Canvas canvas)
        {
            if (transform == null)
                return;

            try
            {
                Component player = Player();
                if (player == null)
                    return;

                Camera camera = SplitScreenFeature.CameraForPlayer(player);
                if (camera == null)
                    camera = Camera.main;
                if (camera == null)
                    return;

                Vector3 screen = camera.WorldToScreenPoint(
                    player.transform.position + Vector3.up * 2.2f);
                Rect viewport = camera.pixelRect;
                if (!viewport.Contains(screen)
                    && screen.x >= 0f && screen.x <= viewport.width
                    && screen.y >= 0f && screen.y <= viewport.height)
                {
                    screen.x += viewport.x;
                    screen.y += viewport.y;
                }

                float margin = 48f;
                screen.x = Mathf.Clamp(screen.x, viewport.x + margin, viewport.xMax - margin);
                screen.y = Mathf.Clamp(screen.y + 90f, viewport.y + margin, viewport.yMax - margin);

                if (canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay)
                {
                    Camera uiCamera = canvas.worldCamera;
                    if (uiCamera != null)
                    {
                        transform.position = uiCamera.ScreenToWorldPoint(
                            new Vector3(screen.x, screen.y, Mathf.Max(1f, canvas.planeDistance)));
                        return;
                    }
                }

                transform.position = new Vector3(screen.x, screen.y, 0f);
            }
            catch (Exception)
            {
                // UI placement is cosmetic.
            }
        }

        private static Component Player()
        {
            if (_playerInstance != null)
            {
                Component main = _playerInstance.GetValue(null) as Component;
                if (main != null)
                    return main;
            }

            if (_interactionType != null && _interactionPlayer != null)
            {
                UnityEngine.Object interaction = UnityEngine.Object.FindObjectOfType(_interactionType);
                if (interaction != null)
                    return _interactionPlayer.GetValue(interaction) as Component;
            }

            return null;
        }

        private static string PlayerName()
        {
            Component player = Player();
            return player == null ? "unknown player" : player.gameObject.name;
        }

        private static bool CoopActive()
        {
            try
            {
                if (_coopActive != null
                    && _coopActive.GetValue(null) is bool
                    && (bool)_coopActive.GetValue(null))
                    return true;
            }
            catch (Exception)
            {
                // Fall back to the player count below.
            }

            try
            {
                if (_playersCount != null)
                {
                    object value = _playersCount.GetValue(null);
                    if (value is int && (int)value > 1)
                        return true;
                }
            }
            catch (Exception)
            {
                // Treat as solo if the field cannot be read.
            }

            return false;
        }
    }
}
