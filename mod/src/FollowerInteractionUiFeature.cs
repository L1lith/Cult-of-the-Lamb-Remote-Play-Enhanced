using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace RemotePlayEnhanced
{
    /// <summary>
    /// Makes player-specific UI local to the player who opened it.
    ///
    /// There are two parts:
    ///   1. Input ownership. The game has one UINavigatorNew for every player.
    ///      While a player owns a dialogue, interaction wheel, summary or panel,
    ///      UINavigatorNew.AllowInputOnlyFromPlayer is pinned to that player and
    ///      other players cannot steal it or start a second UI.
    ///   2. Rendering ownership. A dedicated UI Canvas is rendered through the
    ///      owning player's split-screen camera instead of the whole window. The
    ///      canvas hierarchy is moved to an otherwise unused layer, and only the
    ///      owning camera renders that layer. While views are merged the canvas is
    ///      restored to its vanilla render mode, so single-view play is unchanged.
    ///
    /// The dialogue sheet (MMConversation), follower command wheel and follower
    /// summary are UIMenuBase / standalone canvases and use the camera hand-off.
    /// Legacy in-scene panels without their own Canvas fall back to being centred
    /// and scaled inside the owner's viewport.
    /// </summary>
    internal static class FollowerInteractionUiFeature
    {
        internal const string Id = "local-follower-interaction";

        /// <summary>Layer 3 is the unnamed Unity built-in layer (unused in this game).</summary>
        internal const int PlayerUiLayer = 3;

        internal static bool Active { get; private set; }
        internal static string Reason { get; private set; }

        private enum UiKind
        {
            Dialogue,
            InteractionHold,
            Menu,
            LegacyPanel,
            LegacyWheel,
            LegacyConversation
        }

        private sealed class UiHandle
        {
            internal UiKind Kind;
            internal Component Owner;
            internal UnityEngine.Object Object;
            internal Canvas Canvas;
            internal bool DedicatedCanvas;
            internal bool FreezeOwner;
            internal bool AllowTimeScale;
            internal bool KeepSplitAlive;
            internal bool SawUi;
            internal int CreatedFrame;
            internal int LastCanvasDiscoveryFrame = -1000;

            internal RectTransform PlacementRect;
            internal Vector2 OriginalAnchoredPosition;
            internal Vector3 OriginalScale;
            internal bool PlacementSaved;
            internal bool PlacementApplied;
        }

        private sealed class InputBlockLatch
        {
            internal Component Owner;
            internal int MenuUntilFrame;
            internal int DialogueUntilFrame;
        }

        private sealed class CanvasState
        {
            internal Canvas Canvas;
            internal bool Localized;
            internal RenderMode OriginalMode;
            internal Camera OriginalCamera;
            internal float OriginalPlaneDistance;
            internal Component Scaler;
            internal float ScalerOriginalMatch;
            internal bool ScalerSaved;
            internal int LastLayerScanFrame = -1000;
            internal readonly Dictionary<GameObject, int> LayerOriginal =
                new Dictionary<GameObject, int>();

            // Overlay-canvas pane wrapper. The menu keeps its authored overlay
            // layout and CanvasScaler; all children live under one RectTransform
            // that is scaled and positioned into the owner's split pane.
            internal bool PaneWrapped;
            internal bool PaneLocalized;
            internal bool WantsBackdrop;
            internal bool WantPaneLocalize;
            internal RectTransform PaneRoot;
            internal RectTransform PaneBackdrop;
            internal bool PaneForcedOverlay;
            internal bool PaneMaskAdded;

            // Handle Object this canvas belongs to. A single menu/dialogue can
            // render across more than one root Canvas (for example the upgrade
            // tree header and tree viewport); every canvas in the owner set is
            // localised and restored together.
            internal UnityEngine.Object OwnerObject;
        }

        private static readonly List<UiHandle> Handles = new List<UiHandle>(4);
        private static readonly List<CanvasState> CanvasStates = new List<CanvasState>(4);

        private static Harmony _harmony;
        private static Component _lockOwner;
        private static Component _dialogueOwner;
        private static int _dialogueEndedFrame = -1000;
        private static bool _allowOwnerChange;
        private static bool _externalMenuOpening;
        private static bool _canvasIsolationActive;
        private static bool _startingLocalDialogue;
        private static int _startingDialogueFrame = -1000;
        private static Component _simpleConversationOwner;
        private static int _simpleConversationFrame = -1000;
        private static bool _simpleConversationLocal;
        private static Component _recentInteractorOwner;
        private static int _recentInteractorFrame = -1000;

        private static Type _gameplayInputType;
        private static FieldInfo _playerControllerPlayerField;
        private static readonly List<InputBlockLatch> _inputLatches =
            new List<InputBlockLatch>(4);
        private static int _globalInputBlockUntilFrame = -1000;
        private static int _lastTimeScaleFixLog;
        private static FieldInfo _delayedInteractorField;

        private static Component _pendingDialogueOwner;
        private static int _pendingDialogueOwnerFrame = -1000;
        private static Component _pendingMenuOwner;
        private static int _pendingMenuOwnerFrame = -1000;
        private static Component _blockedOwner;
        private static int _blockedOwnerFrame = -1000;
        private static int _suppressInteractionCameraUntilFrame = -1000;
        private static int _suppressPlayerResetUntilFrame = -1000;
        private static Component _lastInteractionOwner;
        private static int _lastInteractionOwnerFrame = -1000;
        private static UnityEngine.Object _lastInteractionObject;
        private static Component _recentUiOwner;
        private static int _recentUiOwnerFrame = -1000;

        private static Type _playerFarmingType;
        private static Type _stateMachineType;
        private static Type _navigatorType;
        private static Type _selectableType;
        private static Type _uiManagerType;
        private static Type _uiMenuBaseType;
        private static Type[] _upgradeTreeCanvasTypes;
        private static Type _dialogueType;
        private static Type _letterBoxType;
        private static Type _speechBubbleType;
        private static Type _interactionType;
        private static Type _interactorType;
        private static Type _followerInteractionType;
        private static Type _simpleConversationType;
        private static Type _legacyPanelType;
        private static Type _legacyWheelType;
        private static Type _conversationManagerType;
        private static Type _cameraFollowType;
        private static Type _gameManagerType;

        private static FieldInfo _playerInstanceField;
        private static FieldInfo _playersField;
        private static FieldInfo _playersCountField;
        private static FieldInfo _coopActiveField;
        private static MethodInfo _setInactiveMethod;
        private static PropertyInfo _playerStateProperty;
        private static PropertyInfo _currentStateProperty;
        private static FieldInfo _goToAndStoppingField;
        private static MethodInfo _abortGoToMethod;
        private static MethodInfo _clearInactiveLeftoverMethod;
        private static FieldInfo _isLambField;
        private static int _sessionEndedFrame = -1000;
        private static int _lastGateLog;

        private static FieldInfo _navigatorOwnerField;
        private static PropertyInfo _navigatorOwnerProperty;
        private static FieldInfo _navigatorTempAnyField;
        private static PropertyInfo _navigatorTempAnyProperty;
        private static FieldInfo _navigatorSelectableField;
        private static PropertyInfo _selectablePlayerProperty;
        private static Component _navigator;

        private static FieldInfo _inMenuField;
        private static MethodInfo _getGameManager;
        private static MethodInfo _setCameraOffset;
        private static MethodInfo _cameraConversationMode;

        private static FieldInfo _cameraIsMovingField;
        private static FieldInfo _cameraConversationField;

        private static Type _biomeType;
        private static FieldInfo _biomeInstanceField;
        private static FieldInfo _biomeDepthField;
        private static FieldInfo _depthEnabledField;
        private static PropertyInfo _depthEnabledProperty;
        private static FieldInfo _depthEnabledValueField;
        private static PropertyInfo _depthEnabledValueProperty;
        private static UnityEngine.Object _biomeInstance;
        private static object _depthSettings;
        private static bool _depthOriginalEnabled;
        private static bool _depthSaved;
        private static int _depthNextScanFrame = -1000;

        private static Type _canvasScalerType;
        private static PropertyInfo _scalerModeProperty;
        private static FieldInfo _scalerModeField;
        private static PropertyInfo _scalerMatchProperty;
        private static FieldInfo _scalerMatchField;
        private static PropertyInfo _scalerRefProperty;
        private static FieldInfo _scalerRefField;
        private static MethodInfo _scalerHandle;

        private static Type _uiImageType;
        private static PropertyInfo _imageColorProperty;
        private static PropertyInfo _imageRaycastTargetProperty;
        private static Type _rectMask2DType;

        private static Type _generalInputType;
        private static MethodInfo _getGeneralMethod;
        private static MethodInfo _inputIsControllerMethod;

        private static MethodInfo _goopFadeOutMethod;
        private static MethodInfo _goopFadeInMethod;

        private static int _upgradeDiagFrame = -1000;
        private static Type _maskableType;
        private static PropertyInfo _maskableProperty;
        private static MethodInfo _recalculateClippingMethod;
        private static MethodInfo _setClipRectMethod;
        private static FieldInfo _lineRootField;
        private static PropertyInfo _branchFillProperty;
        private static PropertyInfo _branchColorProperty;
        private static FieldInfo _branchPointsField;
        private static FieldInfo _branchFillStyleField;

        private static PropertyInfo _uiManagerIsPausedProperty;
        private static Component _uiManagerInstance;

        private static FieldInfo _uiMenuCanvasField;
        private static FieldInfo _uiMenuActiveMenusField;
        private static MethodInfo _uiMenuBaseHide;

        private static FieldInfo _dialogueInstanceField;
        private static FieldInfo _dialogueSpeechField;
        private static FieldInfo _dialogueControlCameraField;
        private static FieldInfo _dialogueIsPlayingField;
        private static FieldInfo _dialogueIsBarkField;
        private static FieldInfo _dialogueCurrentConversationField;
        private static MethodInfo _dialogueCloseMethod;
        private static MethodInfo _inputManagerUiGetter;
        private static MethodInfo _uiCancelDownMethod;
        private static Type _canvasGroupType;
        private static PropertyInfo _canvasGroupAlphaProperty;
        private static FieldInfo _entriesField;
        private static FieldInfo _setZoomField;

        private static FieldInfo _letterBoxIsPlayingField;
        private static MethodInfo _letterBoxHide;

        private static FieldInfo _speechRTField;
        private static FieldInfo _speechBubbleRTField;
        private static FieldInfo _speechCanvasRectField;
        private static FieldInfo _speechTargetField;
        private static FieldInfo _speechMeshRendererField;
        private static FieldInfo _speechRendererBoundsOffsetField;
        private static FieldInfo _speechOffsetField;
        private static FieldInfo _speechCanvasField;
        private static FieldInfo _speechScreenOffsetField;
        private static PropertyInfo _speechForceOffsetProperty;
        private static MethodInfo _speechKeepOnScreenMethod;

        private static FieldInfo _interactionPlayerField;
        private static FieldInfo _interactionStateField;
        private static FieldInfo _interactorPlayerField;
        private static FieldInfo _followerInteractionWheelField;

        private static FieldInfo _legacyPanelContainerField;
        private static FieldInfo _legacyPanelCanvasField;

        private static FieldInfo _legacyWheelContainerField;
        private static FieldInfo _legacyWheelCanvasField;

        private static FieldInfo _conversationOptionWheelField;
        private static FieldInfo _conversationInConversationField;

        private static int _patched;
        private static int _lastSuppressLog;
        private static int _lastOwnerWarnFrame;

        internal static bool SummaryOpen
        {
            get
            {
                if (!Active)
                    return false;
                if (SuppressingInteractionCamera())
                    return true;
                if ((_startingLocalDialogue || _simpleConversationLocal)
                    && !IsScriptedConversation())
                    return true;
                for (int i = 0; i < Handles.Count; i++)
                {
                    if (Handles[i].KeepSplitAlive)
                        return true;
                }
                return false;
            }
        }

        internal static bool SuppressingInteractionCamera()
        {
            return Time.frameCount <= _suppressInteractionCameraUntilFrame;
        }

        internal static bool SimpleConversationLocalActive
        {
            get { return _simpleConversationLocal; }
        }

        internal static bool LocalDialogueStartingThisFrame
        {
            get
            {
                return _simpleConversationLocal
                       && Time.frameCount - _startingDialogueFrame <= 2;
            }
        }

        internal static bool IsPlayerOwnedInteractionContextActive
        {
            get
            {
                if (!Active)
                    return false;
                if (Handles.Count > 0 || LocalDialogueStartingThisFrame)
                    return true;
                int frame = Time.frameCount;
                if (_recentInteractorOwner != null
                    && frame - _recentInteractorFrame <= 60)
                    return true;
                if (_lastInteractionOwner != null
                    && frame - _lastInteractionOwnerFrame <= 60)
                    return true;
                return false;
            }
        }

        /// <summary>
        /// Player whose timing minigame (cooking) currently owns gameplay
        /// input. Null-players queries from the minigame are routed to only
        /// this player, and this player's interact input bypasses the UI gate.
        /// </summary>
        internal static Component MinigameInputOwner
        {
            get
            {
                if (!Active)
                    return null;
                for (int i = 0; i < Handles.Count; i++)
                {
                    UiHandle handle = Handles[i];
                    if (handle == null || handle.Kind != UiKind.Menu
                        || handle.Object == null || !IsValidPlayer(handle.Owner))
                        continue;
                    if (Contains(handle.Object.GetType().Name, "CookingMinigame"))
                        return handle.Owner;
                }
                return null;
            }
        }

        private static bool IsMinigameInputOwner(Component player)
        {
            Component owner = MinigameInputOwner;
            return owner != null && ReferenceEquals(owner, player);
        }

        private static void ClearSimpleConversationLocal()
        {
            _simpleConversationLocal = false;
            _simpleConversationOwner = null;
            _simpleConversationFrame = -1000;
        }

        private static bool IsLetterBoxPlaying()
        {
            if (_letterBoxIsPlayingField == null)
                return false;
            try
            {
                return _letterBoxIsPlayingField.GetValue(null) is bool playing && playing;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// True just after a follower interaction closed: the game's
        /// OnConversationEnd would otherwise reset every player's state, which
        /// would interrupt the other players who are still playing.
        /// </summary>
        internal static bool SuppressPlayerStateReset()
        {
            return Time.frameCount <= _suppressPlayerResetUntilFrame;
        }

        /// <summary>
        /// Called for an interaction that is about to open a player UI (such as
        /// the follower command wheel). The follower interaction opens the wheel
        /// a frame or two after OnConversationNew and sets the navigator owner
        /// immediately before the menu appears, so no player lock is taken yet.
        /// Only the conversation camera and letterbox are suppressed in the gap.
        /// </summary>
        internal static void BeginLocalInteractionSuppression()
        {
            if (!Active)
                return;
            _suppressInteractionCameraUntilFrame = Time.frameCount + 2;
        }

        internal static bool LocalUiOpen
        {
            get { return Active && Handles.Count > 0; }
        }

        /// <summary>True while a player-owned menu (not a dialogue) is open.</summary>
        internal static bool HasActiveLocalMenu()
        {
            if (!Active)
                return false;
            for (int i = 0; i < Handles.Count; i++)
            {
                if (Handles[i].Kind == UiKind.Menu)
                    return true;
            }
            return false;
        }

        /// <summary>True when one of the active handles deliberately froze a player.</summary>
        internal static bool HasFrozenPlayer
        {
            get
            {
                if (!Active)
                    return false;
                for (int i = 0; i < Handles.Count; i++)
                {
                    if (Handles[i].FreezeOwner)
                        return true;
                }
                return false;
            }
        }

        internal static Component DialogueOwner
        {
            get { return _dialogueOwner; }
        }

        internal static bool DialogueActive
        {
            get
            {
                for (int i = 0; i < Handles.Count; i++)
                {
                    if (Handles[i].Kind == UiKind.Dialogue)
                        return true;
                }
                return false;
            }
        }

        internal static bool DialogueEndedThisFrame
        {
            get { return Time.frameCount - _dialogueEndedFrame <= 1; }
        }

        internal static bool SuppressAllPlayerResetThisFrame
        {
            get { return DialogueEndedThisFrame; }
        }

        internal static bool IsConversationPlaying
        {
            get { return IsPlayingRaw(); }
        }

        internal static bool IsActiveOwner(Component player)
        {
            return _lockOwner != null && player != null && ReferenceEquals(player, _lockOwner);
        }

        internal static void Install()
        {
            Active = false;
            Reason = null;
            Handles.Clear();
            CanvasStates.Clear();
            _harmony = null;
            _lockOwner = null;
            _dialogueOwner = null;
            _dialogueEndedFrame = -1000;
            _allowOwnerChange = false;
            _externalMenuOpening = false;
            _canvasIsolationActive = false;
            _startingLocalDialogue = false;
            _startingDialogueFrame = -1000;
            _pendingDialogueOwner = null;
            _pendingDialogueOwnerFrame = -1000;
            _pendingMenuOwner = null;
            _pendingMenuOwnerFrame = -1000;
            _blockedOwner = null;
            _blockedOwnerFrame = -1000;
            _suppressInteractionCameraUntilFrame = -1000;
            _suppressPlayerResetUntilFrame = -1000;
            _lastInteractionOwner = null;
            _lastInteractionOwnerFrame = -1000;
            _lastInteractionObject = null;
            _recentUiOwner = null;
            _recentUiOwnerFrame = -1000;
            _navigator = null;
            _uiManagerInstance = null;
            _patched = 0;
            _lastSuppressLog = 0;
            _lastOwnerWarnFrame = 0;

            try
            {
                _playerFarmingType = AccessTools.TypeByName("PlayerFarming");
                if (_playerFarmingType == null)
                {
                    Reason = "PlayerFarming type not found";
                    return;
                }

                _playerInstanceField = AccessTools.Field(_playerFarmingType, "Instance");
                _playersField = AccessTools.Field(_playerFarmingType, "players");
                _playersCountField = AccessTools.Field(_playerFarmingType, "playersCount");
                _setInactiveMethod = AccessTools.Method(_playerFarmingType, "SetInactive");
                _goToAndStoppingField = AccessTools.Field(_playerFarmingType, "GoToAndStopping");
                _abortGoToMethod = AccessTools.Method(
                    _playerFarmingType, "AbortGoTo", new[] { typeof(bool) });
                _clearInactiveLeftoverMethod = AccessTools.Method(
                    _playerFarmingType, "ClearInactiveLeftover");
                _isLambField = AccessTools.Field(_playerFarmingType, "isLamb");
                _playerStateProperty = AccessTools.Property(_playerFarmingType, "state");

                _stateMachineType = AccessTools.TypeByName("StateMachine");
                if (_stateMachineType != null && _playerStateProperty != null)
                {
                    _currentStateProperty = AccessTools.Property(
                        _stateMachineType, "CURRENT_STATE");
                }

                Type coopManager = AccessTools.TypeByName("CoopManager");
                if (coopManager != null)
                    _coopActiveField = AccessTools.Field(coopManager, "CoopActive");

                _navigatorType = AccessTools.TypeByName("src.UINavigator.UINavigatorNew");
                if (_navigatorType == null)
                {
                    Reason = "UINavigatorNew type not found";
                    return;
                }

                _navigatorOwnerField = AccessTools.Field(
                    _navigatorType, "_allowInputOnlyFromPlayer");
                _navigatorOwnerProperty = AccessTools.Property(
                    _navigatorType, "AllowInputOnlyFromPlayer");
                _navigatorTempAnyField = AccessTools.Field(
                    _navigatorType, "_temporarilyAllowInputOnlyFromAnyPlayer");
                _navigatorTempAnyProperty = AccessTools.Property(
                    _navigatorType, "TemporarilyAllowInputOnlyFromAnyPlayer");
                _navigatorSelectableField = AccessTools.Field(
                    _navigatorType, "_currentSelectable");

                _selectableType = AccessTools.TypeByName("src.UINavigator.IMMSelectable");
                if (_selectableType != null)
                    _selectablePlayerProperty = AccessTools.Property(_selectableType, "playerFarming");

                _gameManagerType = AccessTools.TypeByName("GameManager");
                if (_gameManagerType != null)
                {
                    _inMenuField = AccessTools.Field(_gameManagerType, "InMenu");
                    _getGameManager = AccessTools.Method(_gameManagerType, "GetInstance");
                    _setCameraOffset = AccessTools.Method(
                        _gameManagerType, "CameraSetOffset", new[] { typeof(Vector3) });
                    _cameraConversationMode = AccessTools.Method(
                        _gameManagerType, "CameraSetConversationMode", new[] { typeof(bool) });
                }

                _cameraFollowType = AccessTools.TypeByName("CameraFollowTarget");
                if (_cameraFollowType != null)
                {
                    _cameraIsMovingField = AccessTools.Field(
                        _cameraFollowType, "<IsMoving>k__BackingField");
                    _cameraConversationField = AccessTools.Field(
                        _cameraFollowType, "IN_CONVERSATION");
                }

                _biomeType = AccessTools.TypeByName("BiomeConstants");
                if (_biomeType != null)
                {
                    _biomeInstanceField = AccessTools.Field(_biomeType, "Instance");
                    _biomeDepthField = AccessTools.Field(_biomeType, "depthoffield");
                    _goopFadeOutMethod = AccessTools.Method(
                        _biomeType, "GoopFadeOut",
                        new[] { typeof(float), typeof(float), typeof(bool) });
                    _goopFadeInMethod = AccessTools.Method(
                        _biomeType, "GoopFadeIn",
                        new[] { typeof(float), typeof(float), typeof(bool) });
                    if (_biomeDepthField != null)
                    {
                        Type settingsType = _biomeDepthField.FieldType;
                        Type search = settingsType;
                        while (search != null && _depthEnabledField == null)
                        {
                            _depthEnabledField = search.GetField(
                                "enabled",
                                BindingFlags.Public | BindingFlags.NonPublic
                                | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                            search = search.BaseType;
                        }
                        if (_depthEnabledField == null)
                        {
                            _depthEnabledProperty = AccessTools.Property(
                                settingsType, "enabled");
                        }

                        // PostProcessEffectSettings.enabled is a BoolParameter,
                        // not a bool. The actual toggle is its `value` field on
                        // ParameterOverride<T>.
                        Type enabledType = _depthEnabledField != null
                            ? _depthEnabledField.FieldType
                            : _depthEnabledProperty == null
                                ? null
                                : _depthEnabledProperty.PropertyType;
                        Type enabledSearch = enabledType;
                        while (enabledSearch != null && _depthEnabledValueField == null)
                        {
                            _depthEnabledValueField = enabledSearch.GetField(
                                "value",
                                BindingFlags.Public | BindingFlags.NonPublic
                                | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                            enabledSearch = enabledSearch.BaseType;
                        }
                        if (_depthEnabledValueField == null && enabledType != null)
                            _depthEnabledValueProperty = AccessTools.Property(
                                enabledType, "value");
                    }
                }

                _uiImageType = AccessTools.TypeByName("UnityEngine.UI.Image");
                if (_uiImageType != null)
                {
                    _imageColorProperty = AccessTools.Property(_uiImageType, "color");
                    _imageRaycastTargetProperty = AccessTools.Property(
                        _uiImageType, "raycastTarget");
                }
                _rectMask2DType = AccessTools.TypeByName("UnityEngine.UI.RectMask2D");

                Type inputManagerType = AccessTools.TypeByName("InputManager");
                _getGeneralMethod = inputManagerType == null
                    ? null
                    : AccessTools.Method(inputManagerType, "get_General");
                _generalInputType = AccessTools.TypeByName("GeneralInputSource");
                if (_generalInputType != null && _playerFarmingType != null)
                {
                    _inputIsControllerMethod = AccessTools.Method(
                        _generalInputType, "InputIsController",
                        new[] { _playerFarmingType });
                }

                _maskableType = AccessTools.TypeByName("UnityEngine.UI.MaskableGraphic");
                if (_maskableType != null)
                {
                    _maskableProperty = AccessTools.Property(_maskableType, "maskable");
                    _recalculateClippingMethod = AccessTools.Method(
                        _maskableType, "RecalculateClipping");
                    _setClipRectMethod = AccessTools.Method(
                        _maskableType, "SetClipRect",
                        new[] { typeof(Rect), typeof(bool) });
                }

                Type lineType = AccessTools.TypeByName("Lamb.UI.MMUILineRenderer");
                if (lineType != null)
                {
                    _lineRootField = AccessTools.Field(lineType, "_root");
                    Type branchType = lineType.GetNestedType(
                        "Branch", BindingFlags.Public | BindingFlags.NonPublic);
                    if (branchType != null)
                    {
                        _branchFillProperty = AccessTools.Property(branchType, "Fill");
                        _branchColorProperty = AccessTools.Property(branchType, "Color");
                        _branchPointsField = AccessTools.Field(branchType, "Points");
                        _branchFillStyleField = AccessTools.Field(branchType, "FillStyle");
                    }
                }

                _canvasScalerType = AccessTools.TypeByName("UnityEngine.UI.CanvasScaler");
                if (_canvasScalerType != null)
                {
                    _scalerModeProperty = AccessTools.Property(_canvasScalerType, "uiScaleMode");
                    if (_scalerModeProperty == null)
                        _scalerModeField = AccessTools.Field(_canvasScalerType, "m_UiScaleMode");
                    _scalerMatchProperty = AccessTools.Property(
                        _canvasScalerType, "matchWidthOrHeight");
                    if (_scalerMatchProperty == null)
                        _scalerMatchField = AccessTools.Field(
                            _canvasScalerType, "m_MatchWidthOrHeight");
                    _scalerRefProperty = AccessTools.Property(
                        _canvasScalerType, "referenceResolution");
                    if (_scalerRefProperty == null)
                        _scalerRefField = AccessTools.Field(
                            _canvasScalerType, "m_ReferenceResolution");
                    _scalerHandle = AccessTools.Method(_canvasScalerType, "Handle");
                }

                _uiManagerType = AccessTools.TypeByName("Lamb.UI.UIManager");
                if (_uiManagerType != null)
                    _uiManagerIsPausedProperty = AccessTools.Property(_uiManagerType, "IsPaused");

                _uiMenuBaseType = AccessTools.TypeByName("Lamb.UI.UIMenuBase");
                if (_uiMenuBaseType != null)
                {
                    _uiMenuCanvasField = AccessTools.Field(_uiMenuBaseType, "_canvas");
                    _uiMenuActiveMenusField = AccessTools.Field(_uiMenuBaseType, "ActiveMenus");
                    _uiMenuBaseHide = AccessTools.Method(
                        _uiMenuBaseType, "Hide", new[] { typeof(bool) });
                    if (_uiMenuBaseHide == null)
                        _uiMenuBaseHide = AccessTools.Method(_uiMenuBaseType, "Hide");
                }

                var upgradeCanvasTypes = new List<Type>();
                string[] upgradeTypeNames =
                {
                    "Lamb.UI.UpgradeTreeNode",
                    "Lamb.UI.NodeConnectionLine",
                    "Lamb.UI.TierLockIcon",
                    "Lamb.UI.UpgradeTreeComputeShaderController",
                    "Lamb.UI.UpgradeTreeEffectPlane",
                    "Lamb.UI.UpgradeMenuCursor",
                    "Lamb.UI.UIUpgradeTreeMenuController",
                    "Lamb.UI.UIDLCUpgradeTreeMenuController",
                    "Lamb.UI.MMUILineRenderer"
                };
                for (int i = 0; i < upgradeTypeNames.Length; i++)
                {
                    Type upgradeType = AccessTools.TypeByName(upgradeTypeNames[i]);
                    if (upgradeType != null && !upgradeCanvasTypes.Contains(upgradeType))
                        upgradeCanvasTypes.Add(upgradeType);
                }
                _upgradeTreeCanvasTypes = upgradeCanvasTypes.ToArray();

                _interactionType = AccessTools.TypeByName("Interaction");
                _interactionStateField = _interactionType == null
                    ? null
                    : AccessTools.Field(_interactionType, "state");
                _interactorType = AccessTools.TypeByName("Interactor");
                if (_interactorType != null)
                    _interactorPlayerField = AccessTools.Field(_interactorType, "playerFarming");

                _followerInteractionType = AccessTools.TypeByName("interaction_FollowerInteraction");
                if (_followerInteractionType != null)
                {
                    _interactionPlayerField = AccessTools.Field(
                        _interactionType ?? _followerInteractionType, "_playerFarming");
                    _followerInteractionWheelField = AccessTools.Field(
                        _followerInteractionType,
                        "followerInteractionWheelInstance");
                }
                else if (_interactionType != null)
                {
                    _interactionPlayerField = AccessTools.Field(_interactionType, "_playerFarming");
                }

                _simpleConversationType = AccessTools.TypeByName("Interaction_SimpleConversation");
                _legacyPanelType = AccessTools.TypeByName("UIFollowerInteraction");
                if (_legacyPanelType != null)
                {
                    _legacyPanelContainerField = AccessTools.Field(_legacyPanelType, "Container");
                    _legacyPanelCanvasField = AccessTools.Field(_legacyPanelType, "canvas");
                }

                _legacyWheelType = AccessTools.TypeByName("UIFollowerInteractionWheel");
                if (_legacyWheelType != null)
                {
                    _legacyWheelContainerField = AccessTools.Field(_legacyWheelType, "Container");
                    _legacyWheelCanvasField = AccessTools.Field(_legacyWheelType, "canvas");
                }

                _conversationManagerType = AccessTools.TypeByName("ConversationManager");
                if (_conversationManagerType != null)
                {
                    _conversationOptionWheelField = AccessTools.Field(
                        _conversationManagerType, "OptionWheel");
                    _conversationInConversationField = AccessTools.Field(
                        _conversationManagerType, "IN_CONVERSATION");
                }

                _dialogueType = AccessTools.TypeByName("MMTools.MMConversation")
                                ?? AccessTools.TypeByName("MMConversation");
                if (_dialogueType != null)
                {
                    _dialogueInstanceField = AccessTools.Field(_dialogueType, "Instance");
                    _dialogueSpeechField = AccessTools.Field(_dialogueType, "SpeechBubble");
                    _dialogueControlCameraField = AccessTools.Field(_dialogueType, "ControlCamera");
                    _dialogueIsPlayingField = AccessTools.Field(_dialogueType, "isPlaying");
                    _dialogueIsBarkField = AccessTools.Field(_dialogueType, "isBark");
                    _dialogueCurrentConversationField = AccessTools.Field(
                        _dialogueType, "CURRENT_CONVERSATION");
                    _dialogueCloseMethod = AccessTools.Method(
                        _dialogueType, "Close",
                        new[] { typeof(bool), typeof(Action), typeof(bool) });
                }

                Type inputManager = AccessTools.TypeByName("InputManager");
                Type uiInput = AccessTools.TypeByName("RewiredUIInputSource");
                Type playerFarming = AccessTools.TypeByName("PlayerFarming");
                if (inputManager != null && uiInput != null && playerFarming != null)
                {
                    _inputManagerUiGetter = AccessTools.Method(inputManager, "get_UI");
                    _uiCancelDownMethod = AccessTools.Method(
                        uiInput, "GetCancelButtonDown", new[] { playerFarming });
                }

                _canvasGroupType = AccessTools.TypeByName("UnityEngine.CanvasGroup");
                if (_canvasGroupType != null)
                    _canvasGroupAlphaProperty = AccessTools.Property(
                        _canvasGroupType, "alpha");

                Type conversationObject = AccessTools.TypeByName("MMTools.ConversationObject")
                                          ?? AccessTools.TypeByName("ConversationObject");
                if (conversationObject != null)
                    _entriesField = AccessTools.Field(conversationObject, "Entries");

                Type conversationEntry = AccessTools.TypeByName("MMTools.ConversationEntry")
                                         ?? AccessTools.TypeByName("ConversationEntry");
                if (conversationEntry != null)
                    _setZoomField = AccessTools.Field(conversationEntry, "SetZoom");

                _letterBoxType = AccessTools.TypeByName("LetterBox");
                if (_letterBoxType != null)
                {
                    _letterBoxIsPlayingField = AccessTools.Field(_letterBoxType, "IsPlaying");
                    _letterBoxHide = AccessTools.Method(_letterBoxType, "Hide", new[] { typeof(bool) });
                }

                _speechBubbleType = AccessTools.TypeByName("MMTools.SpeechBubble")
                                    ?? AccessTools.TypeByName("SpeechBubble");
                if (_speechBubbleType != null)
                {
                    _speechRTField = AccessTools.Field(_speechBubbleType, "RT");
                    _speechBubbleRTField = AccessTools.Field(_speechBubbleType, "BubbleRT");
                    _speechCanvasRectField = AccessTools.Field(_speechBubbleType, "CanvasRect");
                    _speechTargetField = AccessTools.Field(_speechBubbleType, "_targetTransform");
                    _speechMeshRendererField = AccessTools.Field(
                        _speechBubbleType, "_targetMeshRenderer");
                    _speechRendererBoundsOffsetField = AccessTools.Field(
                        _speechBubbleType, "_rendererBoundsOffset");
                    _speechOffsetField = AccessTools.Field(_speechBubbleType, "_offset");
                    _speechCanvasField = AccessTools.Field(_speechBubbleType, "canvas");
                    _speechScreenOffsetField = AccessTools.Field(_speechBubbleType, "ScreenOffset");
                    _speechForceOffsetProperty = AccessTools.Property(_speechBubbleType, "ForceOffset");
                    _speechKeepOnScreenMethod = AccessTools.Method(
                        _speechBubbleType, "KeepFullyOnScreen");
                }

                _harmony = new Harmony(Plugin.Guid + ".follower-ui");
                InstallPatches();
            }
            catch (Exception e)
            {
                Active = false;
                Reason = "reflection failed: " + e.GetType().Name + ": " + e.Message;
                Plugin.Log.LogWarning("FollowerUI: " + Reason);
                return;
            }

            if (_patched == 0)
            {
                Active = false;
                Reason = "no UI hooks could be installed";
                return;
            }

            Active = true;
            Reason = "player UI is local to its owner (" + _patched + " patches)";
        }

        private static void InstallPatches()
        {
            if (_harmony == null)
                return;

            // Input ownership.
            Patch(AccessTools.PropertySetter(_navigatorType, "AllowInputOnlyFromPlayer"),
                "SetInputOwnerPrefix", null);
            Patch(AccessTools.PropertySetter(
                    _navigatorType, "TemporarilyAllowInputOnlyFromAnyPlayer"),
                "TempInputAnyPrefix", null);
            Patch(AccessTools.Method(_navigatorType, "Update"),
                "NavigatorUpdatePrefix", "NavigatorUpdatePostfix");

            if (_interactorType != null && _interactionType != null)
            {
                Patch(AccessTools.Method(_interactorType, "Interact", new[] { _interactionType }),
                    "InteractorInteractPrefix", null);
            }

            if (_followerInteractionType != null)
            {
                Patch(AccessTools.Method(
                        _followerInteractionType, "Close",
                        new[] { typeof(bool), typeof(bool), typeof(bool) }),
                    "FollowerInteractionClosePrefix", null);
                Patch(AccessTools.Method(
                        _followerInteractionType, "CloseAndSpeak",
                        new[] { typeof(string), typeof(Action), typeof(bool) }),
                    "CloseAndSpeakPrefix", null);

                MethodInfo selectTask = _stateMachineType == null
                    ? AccessTools.Method(_followerInteractionType, "SelectTask")
                    : AccessTools.Method(
                        _followerInteractionType, "SelectTask",
                        new[] { _stateMachineType, typeof(bool), typeof(bool) });
                Patch(selectTask, "FollowerSelectTaskPrefix", null);

                Patch(AccessTools.Method(
                        _followerInteractionType, "WaitForRoutine",
                        new[] { typeof(Coroutine), typeof(Action) }),
                    "FollowerWaitForRoutinePrefix", null);

                MethodInfo interact = AccessTools.Method(
                    _followerInteractionType, "OnInteract",
                    _stateMachineType == null ? null : new[] { _stateMachineType });
                if (interact == null)
                    interact = AccessTools.Method(_followerInteractionType, "OnInteract");
                Patch(interact, "FollowerInteractionOnInteractPrefix", null);
            }

            if (_simpleConversationType != null)
            {
                MethodInfo interact = AccessTools.Method(
                    _simpleConversationType, "OnInteract",
                    _stateMachineType == null ? null : new[] { _stateMachineType });
                if (interact == null)
                    interact = AccessTools.Method(_simpleConversationType, "OnInteract");
                Patch(interact, "SimpleConversationOnInteractPrefix", null);
            }

            if (_interactionType != null)
            {
                Patch(AccessTools.Method(_interactionType, "OnInteract"),
                    "InteractionOnInteractPrefix", "InteractionOnInteractPostfix");

                MethodInfo secondary = _stateMachineType == null
                    ? AccessTools.Method(_interactionType, "OnSecondaryInteract")
                    : AccessTools.Method(
                        _interactionType, "OnSecondaryInteract",
                        new[] { _stateMachineType });
                if (secondary != null)
                    Patch(secondary, null, "InteractionOnSecondaryPostfix");

                InstallDerivedInteractionGuards();
            }

            // Dialogue sheet.
            if (_dialogueType != null)
            {
                MethodInfo play = AccessTools.Method(_dialogueType, "Play");
                Patch(play, "DialoguePrefix", "DialoguePostfix");

                MethodInfo doClose = AccessTools.Method(
                    _dialogueType, "DoClose",
                    new[] { typeof(bool), typeof(Action), typeof(bool) });
                if (doClose == null)
                    doClose = AccessTools.Method(_dialogueType, "DoClose");
                Patch(doClose, "DialogueDoClosePrefix", null);

                MethodInfo cameraWait = AccessTools.Method(_dialogueType, "WaitForCameraToStop");
                Patch(cameraWait, "CameraWaitPrefix", null);

                // Fallback in case a build path bypasses DoClose.
                MethodInfo close = AccessTools.Method(_dialogueType, "Close");
                MethodInfo closeNow = AccessTools.Method(_dialogueType, "CloseImmediately");
                Patch(close, "DialogueClosePrefix", null);
                Patch(closeNow, "DialogueClosePrefix", null);
            }

            if (_speechBubbleType != null)
            {
                Patch(AccessTools.Method(_speechBubbleType, "LateUpdate"), null,
                    "SpeechBubblePostfix");
            }

            // Menu canvases (follower wheel, summary and other interaction menus).
            if (_uiMenuBaseType != null)
            {
                Patch(AccessTools.Method(_uiMenuBaseType, "Show", new[] { typeof(bool) }),
                    null, "MenuShowPostfix");
            }

            // Legacy panels and helpers.
            if (_legacyPanelType != null)
            {
                Patch(AccessTools.Method(_legacyPanelType, "Show"), null, "LegacyPanelShowPostfix");
                Patch(AccessTools.Method(_legacyPanelType, "Close"), "LegacyPanelClosePrefix", null);
            }

            if (_legacyWheelType != null)
            {
                Patch(AccessTools.Method(_legacyWheelType, "Play"), null, "LegacyWheelPlayPostfix");
                Patch(AccessTools.Method(_legacyWheelType, "OnDisable"),
                    "LegacyWheelClosePrefix", null);
            }

            if (_conversationManagerType != null)
            {
                Patch(AccessTools.Method(_conversationManagerType, "NewConversation"),
                    null, "ConversationManagerNewPostfix");
                Patch(AccessTools.Method(_conversationManagerType, "EndConversation"),
                    "ConversationManagerEndPrefix", null);
            }

            // Stop the conversation camera, letterbox and depth of field from
            // taking over while a local dialogue is active.
            if (_letterBoxType != null)
            {
                Patch(AccessTools.Method(_letterBoxType, "Show", new[] { typeof(bool) }),
                    "LetterBoxShowPrefix", null);
            }

            if (_cameraConversationMode != null)
                Patch(_cameraConversationMode, "ConversationModePrefix", null);

            // Time.timeScale is an internal call; Harmony prefixes on it break
            // the native setter on this build. Local UI forces 1 natively from
            // Tick/SetTimeScaleOneIfAllowed instead, and PauseMenuState does the
            // same for 0.

            // Global pause/details menus are allowed to take the navigator even
            // while a local dialogue is open underneath.
            Type uiManager = AccessTools.TypeByName("Lamb.UI.UIManager");
            if (uiManager != null)
            {
                try
                {
                    Type playerFarming = _playerFarmingType;
                    MethodInfo pause = uiManager.GetMethod(
                        "ShowPauseMenu",
                        BindingFlags.Public | BindingFlags.Instance,
                        null,
                        new[] { playerFarming },
                        null);
                    if (pause != null)
                        _harmony.Patch(
                            pause,
                            prefix: new HarmonyMethod(ResolvePatch("ExternalMenuPrefix")),
                            postfix: new HarmonyMethod(ResolvePatch("ExternalMenuPostfix")));

                    MethodInfo details = uiManager.GetMethod(
                        "ShowDetailsMenu",
                        BindingFlags.Public | BindingFlags.Instance,
                        null,
                        new[] { playerFarming },
                        null);
                    if (details != null)
                        _harmony.Patch(
                            details,
                            prefix: new HarmonyMethod(ResolvePatch("ExternalMenuPrefix")),
                            postfix: new HarmonyMethod(ResolvePatch("ExternalMenuPostfix")));
                }
                catch (Exception e)
                {
                    Plugin.Log.LogWarning(
                        "FollowerUI: could not patch external menus: " + e.Message);
                }
            }

            // The upgrade tree plays a full-screen goop fade when opening and
            // closing. In split co-op that wipe covers the other player's pane,
            // so suppress it while a local menu owns its own pane.
            if (_goopFadeOutMethod != null)
                Patch(_goopFadeOutMethod, "LocalGoopFadePrefix", null);
            if (_goopFadeInMethod != null)
                Patch(_goopFadeInMethod, "LocalGoopFadePrefix", null);

            InstallCookingMinigameHooks();
            InstallInputGate();
        }

        private static void InstallCookingMinigameHooks()
        {
            Type cooking = AccessTools.TypeByName("UICookingMinigameOverlayController");
            if (cooking == null)
                return;
            MethodInfo initialise = AccessTools.Method(cooking, "Initialise");
            if (initialise != null)
                Patch(initialise, null, "CookingMinigameInitialisePostfix");
            MethodInfo disable = AccessTools.Method(cooking, "OnDisable");
            if (disable != null)
                Patch(disable, null, "CookingMinigameDisablePostfix");
        }

        private static void CookingMinigameInitialisePostfix(object __instance, object __1)
        {
            if (!Active || !CoopActive())
                return;

            Component minigame = __instance as Component;
            if (minigame == null)
                return;

            RemoveHandlesByObject(minigame);

            Component owner = InteractionOwner(__1);
            if (!IsValidPlayer(owner))
                owner = ResolveUiOwnerForMenu();
            if (!IsValidPlayer(owner))
                return;

            Canvas canvas = FindDedicatedCanvas(minigame, null);
            bool dedicated = canvas != null;
            if (canvas == null)
            {
                try
                {
                    Canvas[] canvases = minigame.GetComponentsInChildren<Canvas>(true);
                    for (int i = 0; i < canvases.Length; i++)
                    {
                        Canvas candidate = canvases[i];
                        if (candidate != null && candidate.isRootCanvas
                            && candidate.transform is RectTransform
                            && IsDedicatedCanvas(candidate, minigame.gameObject))
                        {
                            canvas = candidate;
                            dedicated = true;
                            break;
                        }
                    }
                }
                catch (Exception)
                {
                    // Fall through to the ancestor check.
                }
            }
            if (canvas == null)
            {
                Canvas ancestor = FindRootCanvasAncestor(minigame.transform);
                if (ancestor != null && IsDedicatedCanvas(ancestor, minigame.gameObject))
                {
                    canvas = ancestor;
                    dedicated = true;
                }
            }

            UiHandle handle = new UiHandle
            {
                Kind = UiKind.Menu,
                Owner = owner,
                Object = minigame,
                Canvas = canvas,
                DedicatedCanvas = dedicated,
                FreezeOwner = true,
                AllowTimeScale = true,
                KeepSplitAlive = true,
                CreatedFrame = Time.frameCount
            };

            _suppressInteractionCameraUntilFrame = -1000;
            AddHandle(handle);

            if (canvas != null && dedicated)
            {
                WrapOwnedCanvases(handle.Object, minigame.transform, canvas, false);
                if (SplitScreenFeature.Active)
                {
                    Camera ownerCamera = SplitScreenFeature.CameraForPlayer(owner);
                    if (ownerCamera == null)
                        ownerCamera = Camera.main;
                    if (ownerCamera != null && !IsExternalMenuOpen()
                        && !HasBlockingGlobalMenu())
                    {
                        LocalizeOwnedCanvases(handle.Object, ownerCamera);
                    }
                }
            }

            Plugin.Log.LogInfo(
                "FollowerUI: local cooking minigame for " + NameOf(owner)
                + (canvas == null
                    ? " (no dedicated canvas)"
                    : " (canvas " + canvas.name + ")"));
        }

        private static void CookingMinigameDisablePostfix(object __instance)
        {
            if (!Active)
                return;
            Component minigame = __instance as Component;
            if (minigame != null)
                RemoveHandlesByObject(minigame);
        }

        private static void InstallDerivedInteractionGuards()
        {
            if (_interactionType == null || _stateMachineType == null || _harmony == null)
                return;

            try
            {
                Type[] types;
                try
                {
                    types = _interactionType.Assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException loadError)
                {
                    types = loadError.Types;
                }

                MethodInfo prefixMethod = ResolvePatch("InteractionOnInteractGatePrefix");
                if (prefixMethod == null)
                    return;

                int count = 0;
                Type[] stateMachineArg = new[] { _stateMachineType };
                for (int i = 0; i < types.Length; i++)
                {
                    Type type = types[i];
                    if (type == null || type == _interactionType || type.IsAbstract
                        || !_interactionType.IsAssignableFrom(type))
                        continue;

                    MethodInfo onInteract;
                    try
                    {
                        onInteract = type.GetMethod(
                            "OnInteract",
                            BindingFlags.Instance | BindingFlags.Public
                            | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                            null, stateMachineArg, null);
                    }
                    catch (Exception)
                    {
                        continue;
                    }
                    if (onInteract == null || onInteract.IsAbstract)
                        continue;

                    try
                    {
                        HarmonyMethod prefix = new HarmonyMethod(prefixMethod);
                        prefix.priority = Priority.First;
                        _harmony.Patch(onInteract, prefix: prefix);
                        count += 1;
                    }
                    catch (Exception)
                    {
                        // Skip interaction types Harmony cannot wrap.
                    }
                }

                if (count > 0)
                {
                    _patched += count;
                    Plugin.Log.LogInfo(
                        "FollowerUI: interaction execution guard installed on "
                        + count + " interaction override(s).");
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning(
                    "FollowerUI: could not install interaction override guards: "
                    + e.GetType().Name + ": " + e.Message);
            }
        }

        private static MethodInfo ResolvePatch(string name)
        {
            return typeof(FollowerInteractionUiFeature).GetMethod(
                name, BindingFlags.Static | BindingFlags.NonPublic);
        }

        private static void Patch(
            MethodInfo target,
            string prefixName,
            string postfixName)
        {
            if (target == null || _harmony == null)
                return;

            MethodInfo prefix = prefixName == null ? null : ResolvePatch(prefixName);
            MethodInfo postfix = postfixName == null ? null : ResolvePatch(postfixName);
            if (prefix == null && postfix == null)
                return;

            try
            {
                _harmony.Patch(
                    target,
                    prefix: prefix == null ? null : new HarmonyMethod(prefix),
                    postfix: postfix == null ? null : new HarmonyMethod(postfix));
                _patched++;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning(
                    "FollowerUI: could not patch " + target.DeclaringType.Name + "."
                    + target.Name + ": " + e.Message);
            }
        }

        // ------------------------------------------------------------------
        // Gameplay input gate while menus/dialogues own the screen
        // ------------------------------------------------------------------

        private static void InstallInputGate()
        {
            try
            {
                _gameplayInputType = AccessTools.TypeByName("RewiredGameplayInputSource");
                Type playerController = AccessTools.TypeByName("PlayerController");
                _playerControllerPlayerField = playerController == null
                    ? null
                    : AccessTools.Field(playerController, "playerFarming");

                if (_gameplayInputType != null)
                {
                    MethodInfo[] methods = _gameplayInputType.GetMethods(
                        BindingFlags.Public | BindingFlags.Instance
                        | BindingFlags.DeclaredOnly);
                    for (int i = 0; i < methods.Length; i++)
                    {
                        MethodInfo method = methods[i];
                        if (method == null || !method.Name.StartsWith("Get"))
                            continue;
                        ParameterInfo[] parameters = method.GetParameters();
                        if (parameters.Length != 1
                            || parameters[0].ParameterType.Name != "PlayerFarming")
                            continue;

                        // Pause/Menu buttons drive the menu system itself and
                        // must keep working while a menu is open.
                        if (method.Name == "GetPauseButtonDown"
                            || method.Name == "GetMenuButtonDown"
                            || method.Name == "GetMenuButtonHeld")
                            continue;

                        if (method.ReturnType == typeof(float))
                            PatchInput(method, "InputFloatPrefix");
                        else if (method.ReturnType == typeof(bool))
                        {
                            if (method.Name == "GetAdvanceDialogueButtonDown")
                                PatchInput(method, "InputAdvancePrefix");
                            else if (method.Name.EndsWith("ButtonUp"))
                                PatchInput(method, "InputButtonUpPrefix");
                            else
                                PatchInput(method, "InputButtonPrefix");
                        }
                    }
                }

                if (_interactorType != null)
                {
                    PatchInput(AccessTools.Method(_interactorType, "Update"),
                        "InputInteractorPrefix");

                    // Co-op Interactor.Interact defers Interaction.OnInteract by
                    // 0.05s. Guard that callback too so the press cannot fire
                    // after a menu has opened in the meantime.
                    Type[] nested = _interactorType.GetNestedTypes(
                        BindingFlags.Public | BindingFlags.NonPublic);
                    for (int i = 0; i < nested.Length; i++)
                    {
                        MethodInfo delayed = nested[i].GetMethod(
                            "<Interact>b__0",
                            BindingFlags.Public | BindingFlags.NonPublic
                            | BindingFlags.Instance);
                        if (delayed == null)
                            continue;
                        _delayedInteractorField = nested[i].GetField(
                            "<>4__this",
                            BindingFlags.Public | BindingFlags.NonPublic
                            | BindingFlags.Instance);
                        PatchInput(delayed, "DelayedInteractionProxyPrefix");
                        break;
                    }
                }

                Plugin.Log.LogInfo(
                    "FollowerUI: gameplay input gate installed for menu ownership.");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning(
                    "FollowerUI: could not install gameplay input gate: " + e.Message);
            }
        }

        private static void PatchInput(MethodInfo target, string prefixName)
        {
            if (target == null || _harmony == null)
                return;

            MethodInfo prefix = ResolvePatch(prefixName);
            if (prefix == null)
                return;

            try
            {
                HarmonyMethod patch = new HarmonyMethod(prefix);
                patch.priority = Priority.First;
                _harmony.Patch(target, prefix: patch);
                _patched++;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning(
                    "FollowerUI: could not patch input " + target.Name
                    + ": " + e.Message);
            }
        }

        internal static void ArmGlobalInputBlock()
        {
            if (!Active || !CoopActive())
                return;
            _globalInputBlockUntilFrame = Time.frameCount + 2;
        }

        private static bool InputFloatPrefix(object __instance, object __0, ref float __result)
        {
            if (ShouldBlockGameplayInput(__0 as Component, false))
            {
                __result = 0f;
                return false;
            }
            return true;
        }

        private static bool InputButtonPrefix(
            object __instance, object __0, ref bool __result, MethodBase __originalMethod)
        {
            Component player = __0 as Component;
            bool interactQuery = __originalMethod != null
                                 && __originalMethod.Name.StartsWith("GetInteractButton");
            if (interactQuery && MinigameInputOwner != null
                && (player == null || IsMinigameInputOwner(player)))
                return true;

            if (ShouldBlockGameplayInput(player, false))
            {
                __result = false;
                return false;
            }
            return true;
        }

        private static bool InputButtonUpPrefix(
            object __instance, object __0, ref bool __result, MethodBase __originalMethod)
        {
            Component player = __0 as Component;
            bool interactQuery = __originalMethod != null
                                 && __originalMethod.Name.StartsWith("GetInteractButton");
            if (interactQuery && MinigameInputOwner != null
                && (player == null || IsMinigameInputOwner(player)))
                return true;

            if (ShouldBlockGameplayInput(player, false))
            {
                // Report the button as released so holds in progress end.
                __result = true;
                return false;
            }
            return true;
        }

        private static bool InputAdvancePrefix(object __instance, object __0, ref bool __result)
        {
            if (ShouldBlockGameplayInput(__0 as Component, true))
            {
                __result = false;
                return false;
            }
            return true;
        }

        private static bool InputControllerPrefix(object __instance)
        {
            if (!Active || !CoopActive())
                return true;

            Component controller = __instance as Component;
            if (controller == null)
                return true;

            Component player = null;
            try
            {
                if (_playerControllerPlayerField != null)
                    player = _playerControllerPlayerField.GetValue(controller) as Component;
                if (player == null && _playerFarmingType != null)
                    player = controller.GetComponent(_playerFarmingType) as Component;
            }
            catch (Exception)
            {
                return true;
            }

            return !ShouldBlockGameplayInput(player, false);
        }

        private static bool InputInteractorPrefix(object __instance)
        {
            if (!Active || !CoopActive())
                return true;

            Component interactor = __instance as Component;
            if (interactor == null || _interactorPlayerField == null)
                return true;

            Component player = null;
            try
            {
                player = _interactorPlayerField.GetValue(interactor) as Component;
            }
            catch (Exception)
            {
                return true;
            }

            return !ShouldBlockGameplayInput(player, false);
        }

        private static bool DelayedInteractionProxyPrefix(object __instance)
        {
            if (!Active || !CoopActive())
                return true;

            if (!(IsGlobalInputBlockLive()
                  || Time.frameCount <= _globalInputBlockUntilFrame
                  || IsCutsceneFreezeActive
                  || HasDialogueHandle()
                  || HasMenuHandleFor(null)))
                return true;

            Component player = null;
            try
            {
                if (_delayedInteractorField != null && _interactorPlayerField != null)
                {
                    object interactor = _delayedInteractorField.GetValue(__instance);
                    if (interactor != null)
                        player = _interactorPlayerField.GetValue(interactor) as Component;
                }
            }
            catch (Exception)
            {
                // Diagnostics only.
            }

            LogGateBlock("deferred interaction callback from " + NameOf(player));
            return false;
        }

        private static bool ShouldBlockGameplayInput(Component player, bool forAdvance)
        {
            if (!Active || !CoopActive())
                return false;

            int frame = Time.frameCount;
            if (IsGlobalInputBlockLive() || frame <= _globalInputBlockUntilFrame)
                return true;

            // Scripted scenes, letterboxed cutscenes and cinematic camera holds
            // freeze both players; dialogue-advance still has to reach the
            // conversation so it can finish.
            if (IsCutsceneFreezeActive)
                return !forAdvance;

            if (player == null)
                return false; // Null-player queries remain "any player".

            // While an ordinary dialogue is up both players are frozen. Only the
            // player who owns it may advance the text.
            bool dialogue = HasDialogueHandle();
            if (dialogue)
            {
                if (forAdvance)
                    return !IsDialogueOwner(player);
                return true;
            }

            if (IsPlayerBlockedByLocalUiLive(player, forAdvance))
                return true;

            InputBlockLatch latch = FindInputLatch(player);
            if (latch == null)
                return false;

            if (forAdvance)
                return frame <= latch.MenuUntilFrame;
            return frame <= latch.MenuUntilFrame
                   || frame <= latch.DialogueUntilFrame;
        }

        internal static bool IsCutsceneFreezeActive
        {
            get
            {
                if (!Active)
                    return false;
                if (DialogueNoFreezeFeature.Scripted)
                    return true;
                if (IsLetterBoxPlaying())
                    return true;
                if (SplitScreenFeature.CinematicHold)
                    return true;
                return false;
            }
        }

        private static bool IsDialogueOwner(Component player)
        {
            if (player == null)
                return false;
            for (int i = 0; i < Handles.Count; i++)
            {
                UiHandle handle = Handles[i];
                if (handle != null && handle.Kind == UiKind.Dialogue
                    && handle.Owner != null
                    && ReferenceEquals(handle.Owner, player))
                    return true;
            }
            return false;
        }

        private static bool HasNonHoldLocalUi()
        {
            for (int i = 0; i < Handles.Count; i++)
            {
                UiHandle handle = Handles[i];
                if (handle != null && handle.Kind != UiKind.InteractionHold)
                    return true;
            }
            return false;
        }

        private static bool HasMenuHandleFor(Component player)
        {
            for (int i = 0; i < Handles.Count; i++)
            {
                UiHandle handle = Handles[i];
                if (handle == null || handle.Owner == null)
                    continue;
                if (handle.Kind == UiKind.InteractionHold
                    || handle.Kind == UiKind.Dialogue)
                    continue;
                if (player == null || ReferenceEquals(handle.Owner, player))
                    return true;
            }
            return false;
        }

        private static void LogGateBlock(string what)
        {
            int now = Environment.TickCount;
            int since = unchecked(now - _lastGateLog);
            if (since >= 0 && since < 1000)
                return;
            _lastGateLog = now;
            Plugin.Log.LogInfo(
                "FollowerUI: blocked " + what + " (pause=" + PauseMenuState.IsOpen
                + ", menus=" + (IsGlobalInputBlockLive() ? "global" : "local-or-none")
                + ").");
        }

        private static bool IsGlobalInputBlockLive()
        {
            if (PauseMenuState.IsOpen || UiManagerPaused() || _externalMenuOpening)
                return true;

            try
            {
                if (_uiMenuActiveMenusField != null)
                {
                    IList menus =
                        _uiMenuActiveMenusField.GetValue(null) as IList;
                    if (menus != null && menus.Count > 0)
                    {
                        for (int i = 0; i < menus.Count; i++)
                        {
                            UnityEngine.Object menu = menus[i] as UnityEngine.Object;
                            if (menu == null)
                                continue;
                            if (IsOwnedLocalMenu(menu))
                                continue;
                            return true;
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Fall through to the remaining checks.
            }

            if (IsGameMenu() && !LocalMenuOwnsGameInMenuFlag() && Handles.Count == 0)
                return true;
            return false;
        }

        private static bool IsPlayerBlockedByLocalUiLive(Component player, bool forAdvance)
        {
            if (player == null)
                return false;

            bool hasDialogue = HasDialogueHandleFor(player);
            for (int i = 0; i < Handles.Count; i++)
            {
                UiHandle handle = Handles[i];
                if (handle == null || handle.Owner == null
                    || !ReferenceEquals(handle.Owner, player))
                    continue;

                if (forAdvance)
                {
                    if (handle.Kind == UiKind.Dialogue)
                        continue;
                    if (handle.Kind == UiKind.InteractionHold && hasDialogue)
                        continue;
                    return true;
                }
                return true;
            }
            return false;
        }

        private static bool HasDialogueHandleFor(Component player)
        {
            for (int i = 0; i < Handles.Count; i++)
            {
                UiHandle handle = Handles[i];
                if (handle != null && handle.Kind == UiKind.Dialogue
                    && handle.Owner != null
                    && ReferenceEquals(handle.Owner, player))
                    return true;
            }
            return false;
        }

        private static InputBlockLatch FindInputLatch(Component owner)
        {
            if (owner == null)
                return null;
            for (int i = 0; i < _inputLatches.Count; i++)
            {
                InputBlockLatch latch = _inputLatches[i];
                if (latch != null && latch.Owner != null
                    && ReferenceEquals(latch.Owner, owner))
                    return latch;
            }
            return null;
        }

        private static void ArmInputLatch(Component owner, int untilFrame, bool dialogue)
        {
            if (owner == null)
                return;

            InputBlockLatch latch = FindInputLatch(owner);
            if (latch == null)
            {
                latch = new InputBlockLatch { Owner = owner };
                _inputLatches.Add(latch);
            }

            if (dialogue)
            {
                if (untilFrame > latch.DialogueUntilFrame)
                    latch.DialogueUntilFrame = untilFrame;
            }
            else
            {
                if (untilFrame > latch.MenuUntilFrame)
                    latch.MenuUntilFrame = untilFrame;
            }
        }

        private static void UpdateInputGateLatches()
        {
            if (!Active || !CoopActive())
                return;

            int frame = Time.frameCount;
            if (IsGlobalInputBlockLive() && frame + 2 > _globalInputBlockUntilFrame)
                _globalInputBlockUntilFrame = frame + 2;

            for (int i = 0; i < Handles.Count; i++)
            {
                UiHandle handle = Handles[i];
                if (handle == null || handle.Owner == null)
                    continue;

                if (handle.Kind == UiKind.Dialogue)
                {
                    ArmInputLatch(handle.Owner, frame + 2, true);
                }
                else if (handle.Kind == UiKind.InteractionHold)
                {
                    ArmInputLatch(
                        handle.Owner, frame + 2,
                        HasDialogueHandleFor(handle.Owner));
                }
                else
                {
                    ArmInputLatch(handle.Owner, frame + 2, false);
                }
            }

            for (int i = _inputLatches.Count - 1; i >= 0; i--)
            {
                InputBlockLatch latch = _inputLatches[i];
                if (latch == null || latch.Owner == null)
                {
                    _inputLatches.RemoveAt(i);
                    continue;
                }
                if (frame > latch.MenuUntilFrame + 120
                    && frame > latch.DialogueUntilFrame + 120)
                    _inputLatches.RemoveAt(i);
            }
        }

        private static void KeepCoopWorldRunningForLocalUi()
        {
            if (!Active || !CoopActive() || Handles.Count == 0)
                return;
            if (PauseMenuState.IsOpen || UiManagerPaused() || _externalMenuOpening)
                return;
            if (HasBlockingGlobalMenu())
                return;
            if (DialogueNoFreezeFeature.Scripted)
                return;
            if (Mathf.Abs(Time.timeScale - 1f) > 0.0001f)
            {
                Time.timeScale = 1f;
                int now = Environment.TickCount;
                int since = unchecked(now - _lastTimeScaleFixLog);
                if (since < 0 || since >= 5000)
                {
                    _lastTimeScaleFixLog = now;
                    Plugin.Log.LogInfo(
                        "FollowerUI: kept game time running while local UI is open.");
                }
            }
        }

        private static bool HasLocalMenuHandle()
        {
            if (!Active)
                return false;
            for (int i = 0; i < Handles.Count; i++)
            {
                UiKind kind = Handles[i].Kind;
                if (kind == UiKind.Menu || kind == UiKind.LegacyPanel
                    || kind == UiKind.LegacyWheel || kind == UiKind.LegacyConversation)
                    return true;
            }
            return false;
        }

        private static bool HasLocalMenuInActiveMenus()
        {
            if (!Active || _uiMenuActiveMenusField == null)
                return false;
            try
            {
                IList menus = _uiMenuActiveMenusField.GetValue(null) as IList;
                if (menus == null)
                    return false;
                for (int i = 0; i < menus.Count; i++)
                {
                    UnityEngine.Object menu = menus[i] as UnityEngine.Object;
                    if (menu == null)
                        continue;
                    if (IsOwnedLocalMenu(menu))
                        return true;
                    MonoBehaviour behaviour = menu as MonoBehaviour;
                    if (behaviour == null)
                        continue;
                    if (!IsGlobalMenu(behaviour))
                        return true;
                }
            }
            catch (Exception)
            {
                // Best effort.
            }
            return false;
        }

        private static bool LocalGoopFadePrefix()
        {
            if (!Active || !CoopActive())
                return true;
            if (PauseMenuState.IsOpen || UiManagerPaused() || _externalMenuOpening
                || IsCutsceneFreezeActive)
                return true;
            // OnShowStarted runs before MenuShowPostfix adds the handle, so the
            // menu is only in ActiveMenus at that point. Check that first.
            if (HasLocalMenuHandle() || HasLocalMenuInActiveMenus())
                return false;
            return true;
        }

        private static bool AnyPlayerUsesKeyboardMouse()
        {
            if (_getGeneralMethod == null || _inputIsControllerMethod == null
                || _playersField == null)
                return false;

            try
            {
                object general = _getGeneralMethod.Invoke(null, null);
                if (general == null)
                    return false;

                IList players = _playersField.GetValue(null) as IList;
                if (players == null)
                    return false;

                for (int i = 0; i < players.Count; i++)
                {
                    Component player = players[i] as Component;
                    if (!IsValidPlayer(player))
                        continue;
                    object result = _inputIsControllerMethod.Invoke(
                        general, new object[] { player });
                    if (result is bool controller && !controller)
                        return true;
                }
            }
            catch (Exception)
            {
                // Best effort.
            }
            return false;
        }

        /// <summary>
        /// UIMenuBase.Show disables mouse input and hides the OS cursor using
        /// only the menu owner's controller type. In split co-op the other
        /// player may be on keyboard and mouse, so keep the cursor visible while
        /// the local menu is up (the virtual upgrade cursor still drives the
        /// menu itself).
        /// </summary>
        private static void PreserveCursorForLocalUi()
        {
            if (!Active || !CoopActive())
                return;
            if (!HasLocalMenuHandle()
                && Time.frameCount - _sessionEndedFrame > 2)
                return;
            if (PauseMenuState.IsOpen || IsExternalMenuOpen()
                || HasBlockingGlobalMenu() || IsCutsceneFreezeActive)
                return;
            if (!AnyPlayerUsesKeyboardMouse())
                return;
            if (!UnityEngine.Cursor.visible)
                UnityEngine.Cursor.visible = true;
        }

        // ------------------------------------------------------------------
        // Input ownership
        // ------------------------------------------------------------------

        private static Component Navigator()
        {
            if (_navigator != null)
                return _navigator;

            if (_navigatorType == null)
                return null;

            _navigator = UnityEngine.Object.FindObjectOfType(_navigatorType) as Component;
            return _navigator;
        }

        private static Component ReadNavigatorOwnerRaw()
        {
            Component nav = Navigator();
            if (nav == null)
                return null;

            try
            {
                if (_navigatorOwnerField != null)
                    return _navigatorOwnerField.GetValue(nav) as Component;
                if (_navigatorOwnerProperty != null)
                    return _navigatorOwnerProperty.GetValue(nav, null) as Component;
            }
            catch (Exception)
            {
                // Reflection failure means no owner can be enforced.
            }
            return null;
        }

        private static void SetNavigatorOwnerRaw(Component owner)
        {
            Component nav = Navigator();
            if (nav == null)
                return;

            try
            {
                if (_navigatorOwnerField != null)
                {
                    _navigatorOwnerField.SetValue(nav, owner);
                    return;
                }
                if (_navigatorOwnerProperty != null)
                    _navigatorOwnerProperty.SetValue(nav, owner, null);
            }
            catch (Exception e)
            {
                LogOwnerWarning("could not write navigator owner: " + e.Message);
            }
        }

        private static void SetNavigatorOwnerPublic(Component owner)
        {
            Component nav = Navigator();
            if (nav == null)
                return;

            try
            {
                if (_navigatorOwnerProperty != null)
                {
                    _navigatorOwnerProperty.SetValue(nav, owner, null);
                    return;
                }
                SetNavigatorOwnerRaw(owner);
            }
            catch (Exception e)
            {
                LogOwnerWarning("could not set navigator owner: " + e.Message);
            }
        }

        private static void ForceNavigatorFields(Component nav, Component owner)
        {
            if (nav == null)
                return;

            try
            {
                if (_navigatorOwnerField != null)
                {
                    if ((_navigatorOwnerField.GetValue(nav) as Component) != owner)
                        _navigatorOwnerField.SetValue(nav, owner);
                }

                if (_navigatorTempAnyField != null)
                {
                    object value = _navigatorTempAnyField.GetValue(nav);
                    if (value is bool && (bool)value)
                        _navigatorTempAnyField.SetValue(nav, false);
                }
                else if (_navigatorTempAnyProperty != null)
                {
                    object value = _navigatorTempAnyProperty.GetValue(nav, null);
                    if (value is bool && (bool)value)
                        _navigatorTempAnyProperty.SetValue(nav, false, null);
                }
            }
            catch (Exception e)
            {
                LogOwnerWarning("could not enforce navigator input: " + e.Message);
            }
        }

        private static void FixSelectableOwner(Component nav, Component owner)
        {
            if (nav == null || _navigatorSelectableField == null
                || _selectablePlayerProperty == null)
                return;

            try
            {
                object selectable = _navigatorSelectableField.GetValue(nav);
                if (selectable == null)
                    return;

                object current = _selectablePlayerProperty.GetValue(selectable, null);
                if (ReferenceEquals(current, owner))
                    return;

                // UINavigatorNew.Update prefers CurrentSelectable.playerFarming
                // over AllowInputOnlyFromPlayer. If a menu item carries a stale
                // owner, pin it back to the player who owns this UI.
                _selectablePlayerProperty.SetValue(selectable, owner, null);
            }
            catch (Exception)
            {
                // Some selectables do not implement the setter; the navigator
                // owner fallback still applies when the getter is null.
            }
        }

        private static bool SetInputOwnerPrefix(object __0)
        {
            if (!Active)
                return true;

            if (_allowOwnerChange || _externalMenuOpening || IsExternalMenuOpen()
                || HasBlockingGlobalMenu())
                return true;

            Component locked = _lockOwner;
            if (locked == null)
                return true;

            Component incoming = __0 as Component;
            if (incoming != null && ReferenceEquals(incoming, locked))
                return true;

            // Remember a player whose UI tried to take over in the same frame so
            // its late Show() can be closed instead of appearing for the owner.
            if (IsValidPlayer(incoming))
            {
                _blockedOwner = incoming;
                _blockedOwnerFrame = Time.frameCount;
            }

            // A local UI owns the navigator. Other players, disconnects and
            // ending handlers must not steal or clear it; the release path uses
            // _allowOwnerChange to clear it deliberately.
            ForceNavigatorFields(Navigator(), locked);
            return false;
        }

        private static bool TempInputAnyPrefix(bool __0)
        {
            if (__0 && Active && _lockOwner != null && !_allowOwnerChange
                && !IsExternalMenuOpen() && !HasBlockingGlobalMenu())
                return false;
            return true;
        }

        private static void NavigatorUpdatePrefix(MonoBehaviour __instance)
        {
            if (!Active || _lockOwner == null || Handles.Count == 0)
                return;

            if (IsExternalMenuOpen() || HasBlockingGlobalMenu())
                return;

            ForceNavigatorFields(__instance, _lockOwner);
            FixSelectableOwner(__instance, _lockOwner);
        }

        private static void NavigatorUpdatePostfix()
        {
            // UINavigatorNew.Update hides the cursor because the menu owner is
            // on a controller. Restore it immediately when another co-op player
            // is on keyboard and mouse.
            PreserveCursorForLocalUi();
        }

        private static bool InteractorInteractPrefix(MonoBehaviour __instance, object __0)
        {
            if (!Active)
                return true;

            PruneInvalidHandles();

            Component player = _interactorPlayerField == null
                ? null
                : _interactorPlayerField.GetValue(__instance) as Component;
            if (IsValidPlayer(player))
            {
                _recentInteractorOwner = player;
                _recentInteractorFrame = Time.frameCount;
            }

            // Block interactions at the call site too: co-op interactions are
            // deferred by 0.05s inside Interactor.Interact, so a press made just
            // as a menu opens must not survive into the menu.
            if (player != null && ShouldBlockGameplayInput(player, false))
            {
                LogGateBlock("interaction start from " + NameOf(player));
                return false;
            }

            if (_lockOwner == null || Handles.Count == 0)
                return true;

            // One shared navigation stack cannot host two simultaneous player
            // interactions. The player who owns the current UI keeps it; other
            // players can still move, fight and dodge.
            LogOwnerWarningIfNeeded(
                "blocked interaction from "
                + NameOf(player) + " while " + NameOf(_lockOwner) + " owns the UI");
            return false;
        }

        private static bool FollowerInteractionOnInteractPrefix(
            MonoBehaviour __instance, object __0)
        {
            if (!Active)
                return true;

            PruneInvalidHandles();
            if (_lockOwner == null || Handles.Count == 0)
                return true;

            Component player = PlayerFromStateMachine(__0);
            if (player != null && !ReferenceEquals(player, _lockOwner))
                return false;

            // Same player re-triggering an interaction while their own UI is
            // open would replace the active UI.
            return player == null;
        }

        private static bool SimpleConversationOnInteractPrefix(
            MonoBehaviour __instance, object __0)
        {
            if (!Active)
                return true;

            PruneInvalidHandles();
            Component player = PlayerFromStateMachine(__0);
            if (_lockOwner != null && Handles.Count > 0
                && player != null && !ReferenceEquals(player, _lockOwner))
                return false;

            bool playerInitiated = IsValidPlayer(player)
                && !IsLetterBoxPlaying()
                && ((_recentInteractorOwner != null
                     && ReferenceEquals(_recentInteractorOwner, player)
                     && Time.frameCount - _recentInteractorFrame <= 45)
                    || (_lockOwner != null && Handles.Count > 0
                        && ReferenceEquals(_lockOwner, player)));
            if (CoopActive() && playerInitiated)
            {
                _simpleConversationOwner = player;
                _simpleConversationFrame = Time.frameCount;
            }

            if (_lockOwner == null || Handles.Count == 0)
                return true;
            return player == null;
        }

        private static bool InteractionExecutionBlocked(Component player)
        {
            if (!Active)
                return false;
            if (IsGlobalInputBlockLive()
                || Time.frameCount <= _globalInputBlockUntilFrame
                || HasDialogueHandle()
                || HasMenuHandleFor(null))
                return true;

            if (_lockOwner != null && Handles.Count > 0 && player != null
                && !ReferenceEquals(player, _lockOwner))
                return true;
            return false;
        }

        private static bool InteractionOnInteractPrefix(MonoBehaviour __instance, object __0)
        {
            if (!Active)
                return true;

            PruneInvalidHandles();

            Component player = PlayerFromStateMachine(__0);
            if (player == null)
                player = InteractionOwner(__instance);

            // This runs when the base Interaction.OnInteract body executes
            // (including the delayed co-op callback). Re-check the input gate
            // so a press made just before a menu opened cannot fire it.
            if (InteractionExecutionBlocked(player))
            {
                LogGateBlock(
                    "interaction " + __instance.GetType().Name
                    + " from " + NameOf(player));
                return false;
            }

            string typeName = __instance.GetType().Name;
            if (Contains(typeName, "Teleporter"))
            {
                Plugin.Log.LogInfo(
                    "FollowerUI: " + typeName + " interaction starting for "
                    + NameOf(player) + ".");
            }

            return true;
        }

        /// <summary>
        /// Guards each concrete Interaction override as well. Blocking only the
        /// base Interaction.OnInteract still let derived bodies continue after
        /// the base call returned (for example Interaction_BaseTeleporter still
        /// called GoToAndStop, which then stalled CoopManager's spawn wait).
        /// </summary>
        private static bool InteractionOnInteractGatePrefix(
            MonoBehaviour __instance, object __0)
        {
            if (!Active)
                return true;

            PruneInvalidHandles();

            Component player = PlayerFromStateMachine(__0);
            if (player == null)
                player = InteractionOwner(__instance);

            if (InteractionExecutionBlocked(player))
            {
                LogGateBlock(
                    "interaction override " + __instance.GetType().Name
                    + " from " + NameOf(player));
                return false;
            }
            return true;
        }

        private static void InteractionOnInteractPostfix(MonoBehaviour __instance)
        {
            if (!Active || _interactionPlayerField == null)
                return;

            try
            {
                Component player = _interactionPlayerField.GetValue(__instance) as Component;
                if (IsValidPlayer(player))
                {
                    _lastInteractionOwner = player;
                    _lastInteractionOwnerFrame = Time.frameCount;
                    _lastInteractionObject = __instance;
                }
            }
            catch (Exception)
            {
                // Diagnostics only.
            }
        }

        private static void InteractionOnSecondaryPostfix(MonoBehaviour __instance)
        {
            if (!Active || _interactionStateField == null)
                return;

            try
            {
                Component player = PlayerFromStateMachine(
                    _interactionStateField.GetValue(__instance));
                if (IsValidPlayer(player))
                {
                    _lastInteractionOwner = player;
                    _lastInteractionOwnerFrame = Time.frameCount;
                    _lastInteractionObject = __instance;
                }
            }
            catch (Exception)
            {
                // Diagnostics only.
            }
        }

        private static void FollowerSelectTaskPrefix(MonoBehaviour __instance, object __0)
        {
            if (!Active)
                return;

            // SelectTask opens its wheel after a coroutine without re-setting
            // the navigator owner, so remember this interaction's initiator.
            Component owner = InteractionOwner(__instance);
            if (!IsValidPlayer(owner))
                owner = PlayerFromStateMachine(__0);
            if (IsValidPlayer(owner))
            {
                _pendingMenuOwner = owner;
                _pendingMenuOwnerFrame = Time.frameCount;
                HoldInteractionOwner(owner);
                _suppressInteractionCameraUntilFrame = -1;
            }
        }

        private static void FollowerWaitForRoutinePrefix(MonoBehaviour __instance)
        {
            if (!Active)
                return;

            // The normal follower interaction calls OnConversationNew, then
            // waits for the follower's attention routine before Show(). Taking
            // the owner from the interaction itself avoids racing with another
            // player's interaction while that coroutine runs.
            Component owner = InteractionOwner(__instance);
            if (!IsValidPlayer(owner))
                return;

            _pendingMenuOwner = owner;
            _pendingMenuOwnerFrame = Time.frameCount;
            HoldInteractionOwner(owner);
            _suppressInteractionCameraUntilFrame = -1;
        }

        private static void FollowerInteractionClosePrefix(MonoBehaviour __instance)
        {
            if (!Active)
                return;

            EndInteractionHolds();
            _pendingMenuOwner = null;
            _suppressPlayerResetUntilFrame = Time.frameCount + 2;
            // Remember the owner in case the very next call is CloseAndSpeak and
            // the game clears the navigator on the way through.
            Component owner = InteractionOwner(__instance);
            if (owner == null)
                owner = ReadNavigatorOwnerRaw();
            if (IsValidPlayer(owner))
            {
                _lastInteractionOwner = owner;
                _lastInteractionOwnerFrame = Time.frameCount;
            }
        }

        private static void CloseAndSpeakPrefix(MonoBehaviour __instance)
        {
            if (!Active)
                return;

            Component owner = InteractionOwner(__instance);
            if (owner == null)
                owner = ReadNavigatorOwnerRaw();
            if (!IsValidPlayer(owner))
                return;

            _pendingDialogueOwner = owner;
            _pendingDialogueOwnerFrame = Time.frameCount;
            _lastInteractionOwner = owner;
            _lastInteractionOwnerFrame = Time.frameCount;
            _suppressPlayerResetUntilFrame = Time.frameCount + 2;
        }

        private static Component InteractionOwner(object interaction)
        {
            Component component = interaction as Component;
            if (component == null)
                return null;

            try
            {
                if (_interactionPlayerField != null)
                    return _interactionPlayerField.GetValue(component) as Component;

                PropertyInfo property = component.GetType().GetProperty(
                    "playerFarming",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return property == null ? null : property.GetValue(component, null) as Component;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static Component PlayerFromStateMachine(object stateMachine)
        {
            Component sm = stateMachine as Component;
            if (sm == null || _playerFarmingType == null)
                return null;
            try
            {
                return sm.GetComponent(_playerFarmingType) as Component;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // ------------------------------------------------------------------
        // Dialogue lifecycle
        // ------------------------------------------------------------------

        private static void DialoguePrefix()
        {
            if (!Active || !CoopActive())
                return;

            _pendingMenuOwner = null;
            _pendingMenuOwnerFrame = -1000;

            bool simple = _simpleConversationOwner != null
                          && Time.frameCount - _simpleConversationFrame <= 2
                          && IsValidPlayer(_simpleConversationOwner);
            bool pendingContext = _pendingDialogueOwner != null
                                  && Time.frameCount - _pendingDialogueOwnerFrame <= 2
                                  && IsValidPlayer(_pendingDialogueOwner);
            bool lockContext = _lockOwner != null && Handles.Count > 0
                               && IsValidPlayer(_lockOwner);
            bool recentInteractor = _recentInteractorOwner != null
                                    && Time.frameCount - _recentInteractorFrame <= 60
                                    && IsValidPlayer(_recentInteractorOwner);

            // Dialogue scenes started by a player (NPC talks, follower
            // conversations, shop callbacks) stay local to the owner's pane.
            // Scripted story scenes have no fresh interaction context and keep
            // their vanilla camera/letterbox handling.
            bool playerLocal = !IsLetterBoxPlaying()
                               && (simple || pendingContext || lockContext
                                   || recentInteractor);
            _simpleConversationLocal = playerLocal;

            Component owner = simple
                ? _simpleConversationOwner
                : pendingContext
                    ? _pendingDialogueOwner
                    : lockContext
                        ? _lockOwner
                        : recentInteractor
                            ? _recentInteractorOwner
                            : ResolveUiOwner(null);
            if (owner != null)
            {
                _pendingDialogueOwner = owner;
                _pendingDialogueOwnerFrame = Time.frameCount;
            }

            // The Play body calls OnConversationNew -> CameraSetConversationMode
            // and LetterBox.Show before the postfix can run. Suppress those for
            // an ordinary co-op conversation from this point.
            _startingLocalDialogue = true;
            _startingDialogueFrame = Time.frameCount;
        }

        private static void DialoguePostfix()
        {
            if (!Active)
                return;

            bool wasStarting = _startingLocalDialogue;
            _startingLocalDialogue = false;

            if (!CoopActive())
                return;

            if (IsBarkRaw())
                return;

            Component owner = ResolveUiOwner(null);
            if (!IsValidPlayer(owner))
            {
                if (wasStarting)
                    ReleaseDialogueHandles();
                return;
            }

            if (IsScriptedConversation())
            {
                // Scripted scenes keep the vanilla behaviour: full screen,
                // all-player lock and the game's own input handling.
                if (wasStarting)
                {
                    Plugin.Log.LogInfo(
                        "FollowerUI: dialogue kept vanilla (scripted, letterbox="
                        + IsLetterBoxPlaying() + ", local=" + _simpleConversationLocal + ").");
                }
                ReleaseDialogueHandles();
                ReleaseInteractionHolds();
                _pendingDialogueOwner = null;
                _pendingDialogueOwnerFrame = -1000;
                return;
            }

            _pendingDialogueOwner = owner;
            _pendingDialogueOwnerFrame = Time.frameCount;

            GameObject root = _dialogueInstanceField == null
                ? null
                : _dialogueInstanceField.GetValue(null) as GameObject;
            Canvas canvas = FindDedicatedCanvas(root, null);
            bool dedicated = canvas != null;
            if (!dedicated && root != null)
            {
                // Prefer a shared parent canvas only as a manual-placement
                // fallback; it cannot be switched to ScreenSpaceCamera.
                canvas = root.GetComponentInParent<Canvas>();
            }

            bool freeze = DialogueNoFreezeFeature.Active
                          && (Plugin.Settings == null || Plugin.Settings.EnableDialogueFree.Value);
            bool allowTimeScale = freeze;

            // Localisation and keeping the split alive only apply to the
            // no-freeze path. With the feature disabled, the game's own
            // conversation lock, letterbox and merged cinematic camera stay in
            // charge (input ownership is still pinned to the owner).
            BeginDialogueHandle(owner, root, canvas, dedicated, freeze, allowTimeScale, freeze);
            if (dedicated && root != null)
            {
                // Keep the conversation canvas as a ScreenSpaceOverlay canvas
                // and scale its content into the owner's pane. Switching the
                // canvas to ScreenSpaceCamera left the dialogue invisible in
                // split view, which stranded the owner in the dialogue state.
                UiHandle dialogueHandle = FindDialogueHandle(owner);
                UnityEngine.Object handleObject = dialogueHandle == null
                    ? (UnityEngine.Object)root
                    : dialogueHandle.Object;
                WrapOwnedCanvases(handleObject, root.transform, canvas, false);
            }
            if (!dedicated && root != null)
            {
                UiHandle handle = FindDialogueHandle(owner);
                if (handle != null)
                    handle.PlacementRect = root.transform as RectTransform;
            }

            if (freeze)
            {
                TrySetControlCamera(false);
                ResetCameraOffset();
                SetConversationMode(false);
                HideLetterbox();
                DisableDepthOfField();
            }

            Plugin.Log.LogInfo(
                "FollowerUI: local dialogue for " + NameOf(owner)
                + (canvas == null ? " (no dedicated canvas)" : " (canvas " + canvas.name + ")")
                + ", freeze=" + freeze + ".");
        }

        private static void DialogueClosePrefix(MonoBehaviour __instance)
        {
            if (!Active)
                return;
            ClearSimpleConversationLocal();
            if (IsBarkRaw())
                return;
            ReleaseDialogueHandles();
        }

        private static void DialogueDoClosePrefix(MonoBehaviour __instance)
        {
            if (!Active)
                return;
            ClearSimpleConversationLocal();
            if (IsBarkRaw())
                return;
            ReleaseDialogueHandles();
        }

        private static bool CameraWaitPrefix(Action __0, ref IEnumerator __result)
        {
            if (!Active || !HasActiveTimeScaleHandle() || IsScriptedConversation())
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

        private static bool LetterBoxShowPrefix()
        {
            bool local = HasActiveTimeScaleHandle() || SuppressingInteractionCamera()
                         || _startingLocalDialogue || _simpleConversationLocal;
            return !(Active && local && !IsScriptedConversation());
        }

        private static bool ConversationModePrefix(ref bool __0)
        {
            bool local = HasActiveTimeScaleHandle() || SuppressingInteractionCamera()
                         || _startingLocalDialogue || _simpleConversationLocal;
            if (Active && local && !IsScriptedConversation())
                __0 = false;
            return true;
        }

        // ------------------------------------------------------------------
        // Menu / legacy hooks
        // ------------------------------------------------------------------

        private static bool IsLocalFollowerMenu(string typeName)
        {
            if (string.IsNullOrEmpty(typeName))
                return false;
            bool follower = Contains(typeName, "Follower");
            if (!follower)
                return false;
            if (Contains(typeName, "Indoctrination") || Contains(typeName, "Upgrade")
                || Contains(typeName, "Recruit") || Contains(typeName, "Ritual"))
                return false;
            return Contains(typeName, "Wheel") || Contains(typeName, "Summary")
                   || Contains(typeName, "Interaction");
        }

        private static void MenuShowPostfix(MonoBehaviour __instance)
        {
            if (!Active || !CoopActive())
                return;

            string typeName = __instance.GetType().Name;

            // Only global system/pause menus and menus that pause through
            // UIManager.IsPaused/GameManager.InMenu stay full-screen. Player-opened
            // game menus (the upgrade tree, cooking/kitchen, shops, ...) belong to
            // the player who opened them and are localised to their split pane.
            PruneInvalidHandles();

            if (IsGlobalMenu(__instance) || HasBlockingGlobalMenu(__instance))
            {
                ArmGlobalInputBlock();
                Plugin.Log.LogInfo(
                    "FollowerUI: global menu " + __instance.GetType().Name + ".");
                return;
            }

            Canvas canvas = null;
            try
            {
                if (_uiMenuCanvasField != null)
                    canvas = _uiMenuCanvasField.GetValue(__instance) as Canvas;
            }
            catch (Exception)
            {
                canvas = null;
            }

            if (canvas == null)
                canvas = __instance.GetComponent<Canvas>();
            if (canvas == null)
                canvas = __instance.GetComponentInChildren<Canvas>(true);
            if (canvas == null)
                canvas = __instance.GetComponentInParent<Canvas>();

            bool followerMenu = IsLocalFollowerMenu(typeName);
            bool commandWheel = Contains(typeName, "InteractionWheel")
                                || Contains(typeName, "WheelOverlay");

            Component pendingOwner = null;
            if (followerMenu
                && _pendingMenuOwner != null
                && Time.frameCount - _pendingMenuOwnerFrame <= 1200
                && IsValidPlayer(_pendingMenuOwner))
            {
                // SelectTask-style interactions don't re-set the navigator owner
                // right before Show; keep the initiator captured at SelectTask.
                pendingOwner = _pendingMenuOwner;
                _pendingMenuOwner = null;
                _pendingMenuOwnerFrame = -1000;
            }

            // A second player's interaction reached Show while another local UI
            // was open. The setter guard kept the navigator on the existing
            // owner (and recorded the blocked player); close the second UI rather
            // than displaying it on the first player's screen.
            Component rejected = null;
            if (commandWheel && _lockOwner != null)
            {
                if (pendingOwner != null && !ReferenceEquals(pendingOwner, _lockOwner))
                    rejected = pendingOwner;
                else if (pendingOwner == null
                         && _blockedOwner != null
                         && Time.frameCount - _blockedOwnerFrame <= 1
                         && !ReferenceEquals(_blockedOwner, _lockOwner)
                         && IsValidPlayer(_blockedOwner))
                    rejected = _blockedOwner;
            }
            if (rejected != null)
            {
                _blockedOwner = null;
                _blockedOwnerFrame = -1000;
                LogOwnerWarningIfNeeded(
                    "closed menu for " + NameOf(rejected) + " while "
                    + NameOf(_lockOwner) + " owns the UI");
                DismissMenu(__instance);
                return;
            }

            Component owner = pendingOwner;
            if (!IsValidPlayer(owner))
                owner = ResolveUiOwnerForMenu();
            if (!IsValidPlayer(owner))
                return;

            bool freeUi = DialogueNoFreezeFeature.Active
                          && (Plugin.Settings == null
                              || Plugin.Settings.EnableDialogueFree.Value);

            bool dedicated = IsDedicatedCanvas(canvas, __instance.gameObject);
            bool gameMenu = !followerMenu && !commandWheel;

            // Full-screen game menus (upgrade tree, build, kitchen, ...) keep
            // their original ScreenSpaceOverlay canvas, layout and CanvasScaler.
            // Their contents are wrapped under one RectTransform and scaled into
            // the owner's pane, so game code that reads RectTransforms/anchors
            // sees the exact coordinates it authored.
            bool usePaneWrapper = false;
            if (gameMenu)
            {
                if (dedicated)
                {
                    usePaneWrapper = true;
                }
                else if (canvas != null)
                {
                    CanvasState existingState = FindCanvasState(canvas);
                    if (existingState != null && existingState.PaneWrapped)
                    {
                        // A page/child of an already wrapped canvas (build-menu
                        // categories, for example) shares its parent's wrapper.
                        usePaneWrapper = true;
                        dedicated = true;
                        canvas = existingState.Canvas;
                    }
                }
            }

            bool wantsBackdrop = usePaneWrapper && !IsTransientOverlayName(typeName);

            UiHandle handle = new UiHandle
            {
                Kind = UiKind.Menu,
                Owner = owner,
                Object = __instance,
                Canvas = canvas,
                DedicatedCanvas = dedicated,
                FreezeOwner = followerMenu && freeUi,
                AllowTimeScale = followerMenu && freeUi,
                KeepSplitAlive = !IsExternalMenuOpen() && (!followerMenu || freeUi),
                CreatedFrame = Time.frameCount,
                PlacementRect = dedicated
                    ? null
                    : __instance.transform as RectTransform
            };

            _suppressInteractionCameraUntilFrame = -1000;
            AddHandle(handle);

            if (usePaneWrapper && canvas != null)
            {
                WrapOwnedCanvases(handle.Object, __instance.transform, canvas, wantsBackdrop);
                WrapFieldCanvases(handle.Object, __instance);
                if (Contains(typeName, "Upgrade"))
                    WrapUpgradeTreeCanvases(handle.Object);
                if (SplitScreenFeature.IsSplitActive && SplitScreenFeature.Active)
                {
                    Component paneOwner = _lockOwner ?? owner;
                    Camera ownerCamera = SplitScreenFeature.CameraForPlayer(paneOwner);
                    if (ownerCamera == null)
                        ownerCamera = Camera.main;
                    if (ownerCamera != null && !IsExternalMenuOpen()
                        && !HasBlockingGlobalMenu())
                    {
                        LocalizeOwnedCanvases(handle.Object, ownerCamera);
                    }
                }
            }

            Plugin.Log.LogInfo(
                "FollowerUI: local menu " + typeName + " for " + NameOf(owner)
                + (dedicated
                    ? " (canvas " + (canvas == null ? "?" : canvas.name)
                      + (usePaneWrapper ? ", pane" : "") + ")"
                    : " (overlay fallback)") + ".");
        }

        private static bool IsTransientOverlayName(string typeName)
        {
            if (string.IsNullOrEmpty(typeName))
                return false;
            return Contains(typeName, "Overlay") || Contains(typeName, "Window")
                   || Contains(typeName, "Confirmation") || Contains(typeName, "Confirm")
                   || Contains(typeName, "Popup") || Contains(typeName, "PopUp");
        }

        private static void DismissMenu(MonoBehaviour menu)
        {
            if (menu == null)
                return;

            try
            {
                if (_uiMenuBaseHide != null)
                {
                    _uiMenuBaseHide.Invoke(menu, new object[] { true });
                    return;
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("FollowerUI: could not hide rejected menu: " + e.Message);
            }

            try
            {
                menu.gameObject.SetActive(false);
            }
            catch (Exception)
            {
                // Menu may already be gone.
            }
        }

        private static void LegacyPanelShowPostfix(MonoBehaviour __instance)
        {
            if (!Active || !CoopActive())
                return;

            PruneInvalidHandles();
            Component owner = ResolveUiOwnerForMenu();
            if (!IsValidPlayer(owner))
                return;

            Transform container = _legacyPanelContainerField == null
                ? null
                : _legacyPanelContainerField.GetValue(__instance) as Transform;
            Canvas canvas = _legacyPanelCanvasField == null
                ? null
                : _legacyPanelCanvasField.GetValue(__instance) as Canvas;
            if (canvas == null && container != null)
                canvas = container.GetComponentInParent<Canvas>();

            bool dedicated = IsDedicatedCanvas(canvas, __instance.gameObject);
            bool freeUi = DialogueNoFreezeFeature.Active
                          && (Plugin.Settings == null
                              || Plugin.Settings.EnableDialogueFree.Value);
            UiHandle handle = new UiHandle
            {
                Kind = UiKind.LegacyPanel,
                Owner = owner,
                Object = __instance,
                Canvas = canonicalCanvas(canvas),
                DedicatedCanvas = dedicated,
                FreezeOwner = freeUi,
                AllowTimeScale = freeUi,
                KeepSplitAlive = true,
                CreatedFrame = Time.frameCount,
                PlacementRect = container as RectTransform
            };

            AddHandle(handle);
            if (freeUi)
                SetTimeScaleOneIfAllowed();
        }

        private static void LegacyPanelClosePrefix(MonoBehaviour __instance)
        {
            if (!Active)
                return;
            RemoveHandlesByObject(__instance);
        }

        private static void LegacyWheelPlayPostfix(MonoBehaviour __instance)
        {
            if (!Active || !CoopActive())
                return;

            PruneInvalidHandles();
            Component owner = ResolveUiOwnerForMenu();
            if (!IsValidPlayer(owner))
                return;

            Transform container = _legacyWheelContainerField == null
                ? null
                : _legacyWheelContainerField.GetValue(__instance) as Transform;
            Canvas canvas = container == null ? null : container.GetComponentInParent<Canvas>();
            bool dedicated = IsDedicatedCanvas(canvas, __instance.gameObject);
            bool freeUi = DialogueNoFreezeFeature.Active
                          && (Plugin.Settings == null
                              || Plugin.Settings.EnableDialogueFree.Value);

            UiHandle handle = new UiHandle
            {
                Kind = UiKind.LegacyWheel,
                Owner = owner,
                Object = __instance,
                Canvas = canonicalCanvas(canvas),
                DedicatedCanvas = dedicated,
                FreezeOwner = freeUi,
                AllowTimeScale = freeUi,
                KeepSplitAlive = true,
                CreatedFrame = Time.frameCount,
                PlacementRect = container as RectTransform
            };

            AddHandle(handle);
        }

        private static void LegacyWheelClosePrefix(MonoBehaviour __instance)
        {
            if (!Active)
                return;
            RemoveHandlesByObject(__instance);
        }

        private static void ConversationManagerNewPostfix(MonoBehaviour __instance)
        {
            if (!Active || !CoopActive())
                return;

            PruneInvalidHandles();
            Component owner = ResolveUiOwnerForMenu();
            if (!IsValidPlayer(owner))
                return;

            GameObject wheel = _conversationOptionWheelField == null
                ? null
                : _conversationOptionWheelField.GetValue(__instance) as GameObject;
            Transform container = wheel == null ? null : wheel.transform;
            Canvas canvas = container == null ? null : container.GetComponentInParent<Canvas>();
            bool dedicated = IsDedicatedCanvas(canvas, __instance.gameObject);
            bool freeUi = DialogueNoFreezeFeature.Active
                          && (Plugin.Settings == null
                              || Plugin.Settings.EnableDialogueFree.Value);

            UiHandle handle = new UiHandle
            {
                Kind = UiKind.LegacyConversation,
                Owner = owner,
                Object = __instance,
                Canvas = canonicalCanvas(canvas),
                DedicatedCanvas = dedicated,
                FreezeOwner = freeUi,
                AllowTimeScale = freeUi,
                KeepSplitAlive = freeUi,
                CreatedFrame = Time.frameCount,
                PlacementRect = container as RectTransform
            };

            AddHandle(handle);
            if (freeUi)
                SetTimeScaleOneIfAllowed();
        }

        private static void ConversationManagerEndPrefix(MonoBehaviour __instance)
        {
            if (!Active)
                return;
            RemoveHandlesByObject(__instance);
        }

        // ------------------------------------------------------------------
        // Handle and lock management
        // ------------------------------------------------------------------

        private static void BeginDialogueHandle(
            Component owner,
            GameObject root,
            Canvas canvas,
            bool dedicatedCanvas,
            bool freeze,
            bool allowTimeScale,
            bool keepSplitAlive)
        {
            UiHandle existing = FindDialogueHandle(owner);

            if (existing != null)
            {
                existing.Object = root;
                existing.Canvas = canvas;
                existing.DedicatedCanvas = dedicatedCanvas;
                existing.FreezeOwner = freeze;
                existing.AllowTimeScale = allowTimeScale;
                existing.KeepSplitAlive = keepSplitAlive;
                existing.CreatedFrame = Time.frameCount;
                _dialogueOwner = owner;
                if (freeze)
                    SetPlayerState(owner, 13);
                MarkHoldsSawUi(owner);
                if (dedicatedCanvas)
                    AddCanvasState(canvas);
                return;
            }

            UiHandle handle = new UiHandle
            {
                Kind = UiKind.Dialogue,
                Owner = owner,
                Object = root,
                Canvas = canvas,
                DedicatedCanvas = dedicatedCanvas,
                FreezeOwner = freeze,
                AllowTimeScale = allowTimeScale,
                KeepSplitAlive = keepSplitAlive,
                CreatedFrame = Time.frameCount
            };

            AddHandle(handle);
            _dialogueOwner = owner;
            if (freeze)
                SetPlayerState(owner, 13);
        }

        private static UiHandle FindDialogueHandle(Component owner)
        {
            for (int i = 0; i < Handles.Count; i++)
            {
                if (Handles[i].Kind == UiKind.Dialogue
                    && ReferenceEquals(Handles[i].Owner, owner))
                    return Handles[i];
            }
            return null;
        }

        private static void AddHandle(UiHandle handle)
        {
            if (handle == null || handle.Owner == null)
                return;

            _recentUiOwner = handle.Owner;
            _recentUiOwnerFrame = Time.frameCount;

            if (_lockOwner != null && !ReferenceEquals(_lockOwner, handle.Owner))
            {
                Plugin.Log.LogInfo(
                    "FollowerUI: UI owner switched from " + NameOf(_lockOwner)
                    + " to " + NameOf(handle.Owner) + ".");
                ReleaseAllHandles(false);
            }

            // Update an existing handle of the same kind/object rather than
            // duplicating it.
            for (int i = 0; i < Handles.Count; i++)
            {
                UiHandle current = Handles[i];
                if (current.Kind == handle.Kind
                    && ReferenceEquals(current.Object, handle.Object)
                    && ReferenceEquals(current.Owner, handle.Owner))
                {
                    current.Canvas = handle.Canvas;
                    current.DedicatedCanvas = handle.DedicatedCanvas;
                    current.FreezeOwner |= handle.FreezeOwner;
                    current.AllowTimeScale |= handle.AllowTimeScale;
                    current.KeepSplitAlive |= handle.KeepSplitAlive;
                    current.PlacementRect = handle.PlacementRect;
                    if (current.Canvas != null && current.DedicatedCanvas)
                        AddCanvasState(current.Canvas);
                    if (current.FreezeOwner)
                        SetPlayerState(current.Owner, 13);
                    return;
                }
            }

            if (handle.Kind == UiKind.InteractionHold)
            {
                for (int i = 0; i < Handles.Count; i++)
                {
                    if (Handles[i].Kind == UiKind.InteractionHold
                        && ReferenceEquals(Handles[i].Owner, handle.Owner))
                    {
                        Handles[i].CreatedFrame = Time.frameCount;
                        return;
                    }
                }
            }

            bool first = Handles.Count == 0;
            Handles.Add(handle);

            if (first)
            {
                _lockOwner = handle.Owner;
                // A menu handle being added is itself in UIMenuBase.ActiveMenus;
                // ignore it here so its owner can actually take the navigator.
                UnityEngine.Object selfMenu = handle.Kind == UiKind.Menu
                    ? handle.Object
                    : null;
                if (!_externalMenuOpening && !IsExternalMenuOpen()
                    && !HasBlockingGlobalMenu(selfMenu))
                    SetNavigatorOwnerPublic(_lockOwner);
                Plugin.Log.LogInfo(
                    "FollowerUI: input locked to " + NameOf(_lockOwner) + ".");
            }

            if (handle.Kind != UiKind.InteractionHold)
                MarkHoldsSawUi(handle.Owner);

            if (handle.Canvas != null && handle.DedicatedCanvas)
                AddCanvasState(handle.Canvas);

            if (handle.FreezeOwner)
                SetPlayerState(handle.Owner, 13);
        }

        internal static void HoldInteractionOwner(Component owner)
        {
            if (!Active || !IsValidPlayer(owner) || !CoopActive())
                return;

            PruneInvalidHandles();
            bool freeUi = DialogueNoFreezeFeature.Active
                          && (Plugin.Settings == null
                              || Plugin.Settings.EnableDialogueFree.Value);
            if (!freeUi)
                return;

            UiHandle handle = new UiHandle
            {
                Kind = UiKind.InteractionHold,
                Owner = owner,
                FreezeOwner = true,
                AllowTimeScale = true,
                KeepSplitAlive = true,
                CreatedFrame = Time.frameCount
            };
            AddHandle(handle);
        }

        internal static void ReleaseInteractionHolds()
        {
            if (!Active)
                return;
            EndInteractionHolds();
        }

        internal static void OwnDialogue(Component owner)
        {
            if (!Active || !IsValidPlayer(owner))
                return;

            _pendingMenuOwner = null;
            _pendingMenuOwnerFrame = -1000;
            _pendingDialogueOwner = owner;
            _pendingDialogueOwnerFrame = Time.frameCount;

            if (!CoopActive())
                return;

            if (IsPlayingRaw())
            {
                // MMConversation.Play is in progress. The Play postfix will
                // attach the canvas; create a placeholder now so the owner is
                // already protected during the call.
                bool freeUi = DialogueNoFreezeFeature.Active
                              && (Plugin.Settings == null
                                  || Plugin.Settings.EnableDialogueFree.Value);
                BeginDialogueHandle(owner, null, null, false, freeUi, freeUi, freeUi);
                return;
            }

            // A conversation-style interaction (usually the follower command
            // wheel) is starting. The interaction sets the navigator owner right
            // before opening its menu; do not lock a guessed owner here.
            BeginLocalInteractionSuppression();
        }

        internal static void ReleaseDialogueOwner()
        {
            ReleaseDialogueHandles();
        }

        private static void ReleaseDialogueHandles()
        {
            bool removed = false;
            for (int i = Handles.Count - 1; i >= 0; i--)
            {
                if (Handles[i].Kind != UiKind.Dialogue)
                    continue;
                UiHandle handle = Handles[i];
                Handles.RemoveAt(i);
                removed = true;
                FinishHandleRemoval(handle);
            }

            if (removed)
            {
                _dialogueEndedFrame = Time.frameCount;
                _pendingDialogueOwner = null;
                ClearSimpleConversationLocal();
                if (_dialogueOwner != null && !HasOwnerHandle(_dialogueOwner))
                    _dialogueOwner = null;
                FinishSessionIfEmpty();
            }
        }

        private static void EndInteractionHolds()
        {
            bool removed = false;
            for (int i = Handles.Count - 1; i >= 0; i--)
            {
                if (Handles[i].Kind != UiKind.InteractionHold)
                    continue;
                UiHandle handle = Handles[i];
                Handles.RemoveAt(i);
                removed = true;
                FinishHandleRemoval(handle);
            }

            if (removed)
                FinishSessionIfEmpty();
        }

        private static void RemoveHandlesByObject(UnityEngine.Object obj)
        {
            if (obj == null)
                return;

            bool removed = false;
            for (int i = Handles.Count - 1; i >= 0; i--)
            {
                if (!ReferenceEquals(Handles[i].Object, obj))
                    continue;
                UiHandle handle = Handles[i];
                Handles.RemoveAt(i);
                removed = true;
                FinishHandleRemoval(handle);
            }

            if (removed)
                FinishSessionIfEmpty();
        }

        private static void FinishHandleRemoval(UiHandle handle)
        {
            if (handle == null)
                return;

            if (handle.Kind == UiKind.Dialogue)
            {
                _dialogueEndedFrame = Time.frameCount;
                if (ReferenceEquals(_dialogueOwner, handle.Owner))
                    _dialogueOwner = null;
            }

            if (handle.PlacementApplied)
                RestorePlacement(handle);

            if (handle.FreezeOwner && !AnyHandleFreezes(handle.Owner))
            {
                RestorePlayerFromUi(handle.Owner, "handle closed");
                if (handle.Kind == UiKind.Dialogue || handle.Kind == UiKind.InteractionHold)
                    _dialogueEndedFrame = Time.frameCount;
            }

            // The press that closes a local menu/dialogue must not fall
            // through to the player's gameplay input.
            if (handle.Owner != null && Active)
            {
                bool dialogue = handle.Kind == UiKind.Dialogue
                                || (handle.Kind == UiKind.InteractionHold
                                    && HasDialogueHandleFor(handle.Owner));
                ArmInputLatch(handle.Owner, Time.frameCount + 2, dialogue);
            }

            // Keep _pendingDialogueOwner here: CloseAndSpeak calls Close (which
            // ends the interaction hold) immediately before Play. The pending
            // owner is still needed by the Play prefix; staleness is handled by
            // its frame stamp instead.
        }

        private static bool AnyHandleFreezes(Component owner)
        {
            for (int i = 0; i < Handles.Count; i++)
            {
                if (Handles[i].FreezeOwner && ReferenceEquals(Handles[i].Owner, owner))
                    return true;
            }
            return false;
        }

        private static bool HasOwnerHandle(Component owner)
        {
            for (int i = 0; i < Handles.Count; i++)
            {
                if (Handles[i].Owner != null
                    && ReferenceEquals(Handles[i].Owner, owner))
                    return true;
            }
            return false;
        }

        private static void FinishSessionIfEmpty()
        {
            PruneEmptyCanvasStates();

            if (Handles.Count > 0)
            {
                if (_lockOwner == null)
                    _lockOwner = Handles[0].Owner;
                return;
            }

            RestoreAllCanvases();
            RestoreDepthOfField();
            SplitScreenFeature.SetLocalUiOwner(null);
            _canvasIsolationActive = false;

            Component previous = _lockOwner;
            _lockOwner = null;
            _sessionEndedFrame = Time.frameCount;

            if (previous != null && !IsExternalMenuOpen() && !HasBlockingGlobalMenu())
            {
                Component current = ReadNavigatorOwnerRaw();
                if (current == null || ReferenceEquals(current, previous))
                {
                    _allowOwnerChange = true;
                    try
                    {
                        SetNavigatorOwnerPublic(null);
                    }
                    finally
                    {
                        _allowOwnerChange = false;
                    }
                }
            }

            Plugin.Log.LogInfo(
                "FollowerUI: released local UI"
                + (previous == null ? "" : " for " + NameOf(previous)) + ".");
        }

        private static void ReleaseAllHandles(bool clearNavigator)
        {
            for (int i = Handles.Count - 1; i >= 0; i--)
            {
                UiHandle handle = Handles[i];
                Handles.RemoveAt(i);
                FinishHandleRemoval(handle);
            }

            RestoreAllCanvases();
            RestoreDepthOfField();
            SplitScreenFeature.SetLocalUiOwner(null);
            _canvasIsolationActive = false;
            _dialogueOwner = null;
            _pendingDialogueOwner = null;

            Component previous = _lockOwner;
            _lockOwner = null;

            if (clearNavigator && previous != null && !IsExternalMenuOpen()
                && !HasBlockingGlobalMenu())
            {
                Component current = ReadNavigatorOwnerRaw();
                if (current == null || ReferenceEquals(current, previous))
                {
                    _allowOwnerChange = true;
                    try
                    {
                        SetNavigatorOwnerPublic(null);
                    }
                    finally
                    {
                        _allowOwnerChange = false;
                    }
                }
            }
        }

        private static void PruneInvalidHandles()
        {
            bool removed = false;
            for (int i = Handles.Count - 1; i >= 0; i--)
            {
                UiHandle handle = Handles[i];
                bool valid = IsHandleValid(handle);
                if (valid)
                    continue;

                Handles.RemoveAt(i);
                removed = true;
                FinishHandleRemoval(handle);
            }

            if (removed)
                FinishSessionIfEmpty();
        }

        private static bool IsHandleValid(UiHandle handle)
        {
            if (handle == null || !IsValidPlayer(handle.Owner))
                return false;
            if (handle.Owner.gameObject == null
                || !handle.Owner.gameObject.activeInHierarchy)
                return false;

            switch (handle.Kind)
            {
                case UiKind.Dialogue:
                    if (!IsPlayingRaw() || IsBarkRaw())
                        return false;
                    return true;

                case UiKind.InteractionHold:
                    return true;

                case UiKind.LegacyConversation:
                    if (handle.Object == null)
                        return false;
                    if (_conversationInConversationField != null)
                    {
                        try
                        {
                            object active = _conversationInConversationField.GetValue(handle.Object);
                            if (!(active is bool) || !(bool)active)
                                return false;
                        }
                        catch (Exception)
                        {
                            // Fall back to the object's active state.
                        }
                    }
                    goto case UiKind.Menu;

                case UiKind.Menu:
                case UiKind.LegacyPanel:
                case UiKind.LegacyWheel:
                    if (handle.Object == null)
                        return false;
                    Component component = handle.Object as Component;
                    if (component != null)
                        return component.gameObject.activeInHierarchy;
                    GameObject go = handle.Object as GameObject;
                    if (go != null)
                        return go.activeInHierarchy;
                    return false;

                default:
                    return false;
            }
        }

        private static void MarkHoldsSawUi(Component owner)
        {
            for (int i = 0; i < Handles.Count; i++)
            {
                if (Handles[i].Kind == UiKind.InteractionHold
                    && ReferenceEquals(Handles[i].Owner, owner))
                {
                    Handles[i].SawUi = true;
                }
            }
        }

        private static void TickInteractionHolds()
        {
            bool removed = false;
            for (int i = Handles.Count - 1; i >= 0; i--)
            {
                UiHandle handle = Handles[i];
                if (handle.Kind != UiKind.InteractionHold)
                    continue;

                bool otherUi = false;
                for (int j = 0; j < Handles.Count; j++)
                {
                    if (j != i && Handles[j].Kind != UiKind.InteractionHold
                        && ReferenceEquals(Handles[j].Owner, handle.Owner))
                    {
                        otherUi = true;
                        break;
                    }
                }

                if (otherUi)
                {
                    handle.SawUi = true;
                    continue;
                }

                // After the UI that followed the interaction has closed, the
                // hold has done its job. If no UI ever opened, time out.
                bool stale = handle.SawUi
                             || Time.frameCount - handle.CreatedFrame > 600;
                if (!stale)
                    continue;

                Handles.RemoveAt(i);
                FinishHandleRemoval(handle);
                removed = true;
            }

            if (removed && Handles.Count == 0)
                FinishSessionIfEmpty();
        }

        // ------------------------------------------------------------------
        // Per-frame update
        // ------------------------------------------------------------------

        internal static void Tick()
        {
            if (!Active)
                return;

            UpdateDepthOfFieldSuppression();
            PruneInvalidHandles();
            TickInteractionHolds();
            UpdateInputGateLatches();
            RestoreBystanderPlayers();
            if (Handles.Count == 0)
            {
                PruneEmptyCanvasStates();
                if (_lockOwner != null || _canvasIsolationActive
                    || AnyCanvasStateNeedsRestore())
                    FinishSessionIfEmpty();
                return;
            }

            if (IsExternalMenuOpen() || HasBlockingGlobalMenu())
            {
                // Let global menus drive the navigator while they are up.
                UpdateCanvasForCurrentMode();
                UpdateLegacyPlacements();
                return;
            }

            KeepCoopWorldRunningForLocalUi();

            Component owner = _lockOwner;
            if (!IsValidPlayer(owner))
            {
                ReleaseAllHandles(true);
                return;
            }

            // Reassert ownership; setter guard normally keeps it in place, and
            // this repairs it if a scene object wrote the field directly.
            ForceNavigatorFields(Navigator(), owner);
            _recentUiOwner = owner;
            _recentUiOwnerFrame = Time.frameCount;

            bool dialogue = HasDialogueHandle();
            if (dialogue)
            {
                _dialogueOwner = owner;
                if (!IsScriptedConversation())
                {
                    EnsureLocalDialogueVisible(owner);
                    TryCloseLocalDialogueWithCancel(owner);
                }
                if (HasActiveTimeScaleHandle() && !IsScriptedConversation())
                {
                    if (Mathf.Abs(Time.timeScale - 1f) > 0.0001f)
                        Time.timeScale = 1f;
                    ResetCameraOffset();
                    SetConversationMode(false);
                    HideLetterbox();
                    TrySetControlCamera(false);
                }
            }

            UpdateDepthOfFieldSuppression();

            UpdateCanvasForCurrentMode();
            PreserveCursorForLocalUi();
            UpdateLegacyPlacements();
            MaybeLogDebugSnapshot();
        }

        private static void UpdateCanvasForCurrentMode()
        {
            Component owner = _lockOwner;
            bool split = SplitScreenFeature.IsSplitActive
                         && SplitScreenFeature.Active;
            Camera ownerCamera = null;
            bool anyLocalized = false;

            if (split && IsValidPlayer(owner))
            {
                ownerCamera = SplitScreenFeature.CameraForPlayer(owner);
                if (ownerCamera == null)
                    ownerCamera = Camera.main;
            }

            bool allowLocal = split && ownerCamera != null
                              && !IsExternalMenuOpen() && !HasBlockingGlobalMenu();

            // Game menus can create/show their tree/viewport canvas a few frames
            // after Show returns. Re-scan active menu handles periodically so
            // late companion canvases are wrapped as well.
            for (int i = 0; i < Handles.Count; i++)
            {
                UiHandle handle = Handles[i];
                if (handle == null || handle.Object == null || handle.Canvas == null)
                    continue;
                if (Time.frameCount - handle.LastCanvasDiscoveryFrame < 10)
                    continue;
                handle.LastCanvasDiscoveryFrame = Time.frameCount;

                if (handle.Kind == UiKind.Menu)
                {
                    Component menu = handle.Object as Component;
                    if (menu != null)
                    {
                        WrapOwnedCanvases(
                            handle.Object, menu.transform, handle.Canvas, false);
                        WrapFieldCanvases(handle.Object, menu);
                        if (Contains(menu.GetType().Name, "Upgrade"))
                            WrapUpgradeTreeCanvases(handle.Object);
                    }
                }
                else if (handle.Kind == UiKind.Dialogue)
                {
                    GameObject rootObject = handle.Object as GameObject;
                    if (rootObject != null)
                        WrapOwnedCanvases(
                            handle.Object, rootObject.transform, handle.Canvas, false);
                }
            }

            for (int i = 0; i < CanvasStates.Count; i++)
                CanvasStates[i].WantPaneLocalize = false;

            for (int i = 0; i < Handles.Count; i++)
            {
                UiHandle handle = Handles[i];
                if (handle.Canvas == null)
                    continue;

                CanvasState state = FindCanvasState(handle.Canvas);
                if (state == null)
                    continue;

                if (state.PaneWrapped)
                {
                    if (allowLocal)
                        state.WantPaneLocalize = true;
                }
                else if (handle.DedicatedCanvas)
                {
                    if (allowLocal)
                    {
                        if (LocalizeCanvas(state, ownerCamera))
                            anyLocalized = true;
                    }
                    else
                    {
                        RestoreCanvas(state);
                    }
                }
            }

            // Extra root canvases owned by the same menu/dialogue (such as the
            // upgrade tree viewport separate from its header canvas).
            for (int i = 0; i < CanvasStates.Count; i++)
            {
                CanvasState state = CanvasStates[i];
                if (!state.PaneWrapped || state.OwnerObject == null)
                    continue;
                if (allowLocal && IsOwnerObjectActiveHandle(state.OwnerObject))
                    state.WantPaneLocalize = true;
            }

            for (int i = 0; i < CanvasStates.Count; i++)
            {
                CanvasState state = CanvasStates[i];
                if (!state.PaneWrapped)
                    continue;

                if (state.WantPaneLocalize)
                {
                    if (LocalizePaneWrapper(state, ownerCamera))
                        anyLocalized = true;
                }
                else
                {
                    RestorePaneWrapper(state);
                }

                state.WantPaneLocalize = false;
            }

            // Restore canvases no longer referenced by any handle.
            for (int i = CanvasStates.Count - 1; i >= 0; i--)
            {
                CanvasState state = CanvasStates[i];
                if (state.Canvas == null)
                {
                    CanvasStates.RemoveAt(i);
                    continue;
                }

                if (!IsStateUsedByHandle(state))
                {
                    RestoreCanvas(state);
                    CanvasStates.RemoveAt(i);
                }
            }

            bool shouldIsolate = anyLocalized && split && ownerCamera != null;
            if (shouldIsolate)
                SplitScreenFeature.SetLocalUiOwner(owner);
            else if (_canvasIsolationActive)
                SplitScreenFeature.SetLocalUiOwner(null);

            _canvasIsolationActive = shouldIsolate;
        }

        private static void UpdateLegacyPlacements()
        {
            if (!SplitScreenFeature.IsSplitActive)
            {
                for (int i = 0; i < Handles.Count; i++)
                    if (Handles[i].PlacementApplied)
                        RestorePlacement(Handles[i]);
                return;
            }

            Component owner = _lockOwner;
            if (!IsValidPlayer(owner))
                return;

            Camera cam = SplitScreenFeature.CameraForPlayer(owner);
            if (cam == null)
                cam = Camera.main;
            if (cam == null)
                return;

            for (int i = 0; i < Handles.Count; i++)
            {
                UiHandle handle = Handles[i];
                if (handle.DedicatedCanvas || handle.PlacementRect == null)
                    continue;
                if (handle.Canvas == null)
                    continue;

                PlaceCentered(handle, cam);
            }
        }

        private static void PlaceCentered(UiHandle handle, Camera camera)
        {
            RectTransform rt = handle.PlacementRect;
            Canvas canvas = handle.Canvas;
            if (rt == null || canvas == null || camera == null)
                return;

            RectTransform canvasRect = canvas.transform as RectTransform;
            if (canvasRect == null)
                return;

            if (!handle.PlacementSaved)
            {
                handle.OriginalAnchoredPosition = rt.anchoredPosition;
                handle.OriginalScale = rt.localScale;
                handle.PlacementSaved = true;
            }

            Camera uiCamera = canvas.renderMode == RenderMode.ScreenSpaceOverlay
                ? null
                : canvas.worldCamera;

            Rect pixels = camera.pixelRect;
            Vector2[] corners =
            {
                new Vector2(pixels.xMin, pixels.yMin),
                new Vector2(pixels.xMax, pixels.yMin),
                new Vector2(pixels.xMax, pixels.yMax),
                new Vector2(pixels.xMin, pixels.yMax)
            };

            Vector2 min = new Vector2(float.MaxValue, float.MaxValue);
            Vector2 max = new Vector2(float.MinValue, float.MinValue);
            for (int i = 0; i < corners.Length; i++)
            {
                Vector2 local;
                if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(
                        canvasRect, corners[i], uiCamera, out local))
                    return;
                if (local.x < min.x) min.x = local.x;
                if (local.y < min.y) min.y = local.y;
                if (local.x > max.x) max.x = local.x;
                if (local.y > max.y) max.y = local.y;
            }

            Vector2 center = (min + max) * 0.5f;

            float viewportWidth = Mathf.Abs(max.x - min.x);
            float viewportHeight = Mathf.Abs(max.y - min.y);
            Vector2 size = rt.rect.size;
            float fit = 1f;
            if (size.x > 1f)
                fit = Mathf.Min(fit, viewportWidth * 0.85f / size.x);
            if (size.y > 1f)
                fit = Mathf.Min(fit, viewportHeight * 0.85f / size.y);
            fit = Mathf.Clamp(fit, 0.1f, 1f);

            rt.localScale = handle.OriginalScale * fit;

            // Place the visual centre, not just the pivot. World positioning
            // also works for stretched full-screen RectTransforms.
            Vector3 desired = canvasRect.TransformPoint(
                new Vector3(center.x, center.y, 0f));
            Vector3 offset = rt.TransformVector((Vector3)rt.rect.center);
            rt.position = desired - offset;
            handle.PlacementApplied = true;
        }

        private static Vector2 AnchorReference(RectTransform rt, RectTransform parent)
        {
            if (rt == null || parent == null)
                return Vector2.zero;

            Rect pr = parent.rect;
            return new Vector2(
                pr.xMin + rt.anchorMin.x * pr.width,
                pr.yMin + rt.anchorMin.y * pr.height);
        }

        private static void RestorePlacement(UiHandle handle)
        {
            if (handle == null || !handle.PlacementSaved)
                return;

            try
            {
                if (handle.PlacementRect != null)
                {
                    handle.PlacementRect.anchoredPosition = handle.OriginalAnchoredPosition;
                    handle.PlacementRect.localScale = handle.OriginalScale;
                }
            }
            catch (Exception)
            {
                // UI may have been destroyed with the scene.
            }

            handle.PlacementApplied = false;
            handle.PlacementSaved = false;
        }

        // ------------------------------------------------------------------
        // Canvas localization
        // ------------------------------------------------------------------

        private static Canvas findCanvasOnSelfOrChild(GameObject root)
        {
            if (root == null)
                return null;

            Canvas canvas = root.GetComponent<Canvas>();
            if (canvas != null)
                return canvas;
            return root.GetComponentInChildren<Canvas>(true);
        }

        private static Canvas canonicalCanvas(Canvas canvas)
        {
            // Do not climb to rootCanvas: a menu prefab can own a nested Canvas
            // under a shared parent canvas, and climbing would silently retarget
            // the shared canvas (the whole HUD).
            return canvas;
        }

        private static Canvas FindDedicatedCanvas(
            UnityEngine.Object uiObject,
            Canvas hint)
        {
            GameObject go = null;
            if (uiObject is Component component)
                go = component.gameObject;
            else if (uiObject is GameObject gameObject)
                go = gameObject;

            if (go == null)
                return null;

            Canvas own = findCanvasOnSelfOrChild(go);
            if (own != null && IsDedicatedCanvas(own, go))
                return own;

            if (hint != null && IsDedicatedCanvas(hint, go))
                return hint;

            return null;
        }

        private static bool IsDedicatedCanvas(Canvas canvas, GameObject ownerRoot)
        {
            if (canvas == null || ownerRoot == null)
                return false;

            // A nested canvas inherits its render mode from the root canvas, so
            // only a root canvas belonging to this prefab instance can be
            // switched to ScreenSpaceCamera safely.
            if (!canvas.isRootCanvas)
                return false;

            return canvas.gameObject == ownerRoot
                   || canvas.transform.IsChildOf(ownerRoot.transform);
        }

        private static CanvasState FindCanvasState(Canvas canvas)
        {
            if (canvas == null)
                return null;
            Canvas root = canonicalCanvas(canvas);
            for (int i = 0; i < CanvasStates.Count; i++)
            {
                if (ReferenceEquals(CanvasStates[i].Canvas, root))
                    return CanvasStates[i];
            }
            return null;
        }

        private static void AddCanvasState(Canvas canvas)
        {
            if (canvas == null)
                return;

            Canvas root = canonicalCanvas(canvas);
            if (FindCanvasState(root) != null)
                return;

            CanvasStates.Add(new CanvasState
            {
                Canvas = root,
                LastLayerScanFrame = -1000
            });
        }

        private static bool IsCanvasUsedByHandle(Canvas canvas)
        {
            Canvas target = canonicalCanvas(canvas);
            for (int i = 0; i < Handles.Count; i++)
            {
                if (Handles[i].Canvas == null || !Handles[i].DedicatedCanvas)
                    continue;
                if (ReferenceEquals(canonicalCanvas(Handles[i].Canvas), target))
                    return true;
            }
            return false;
        }

        private static bool IsOwnerObjectActiveHandle(UnityEngine.Object ownerObject)
        {
            if (ownerObject == null)
                return false;
            for (int i = 0; i < Handles.Count; i++)
            {
                if (Handles[i].Object != null
                    && ReferenceEquals(Handles[i].Object, ownerObject))
                    return true;
            }
            return false;
        }

        private static bool IsStateUsedByHandle(CanvasState state)
        {
            if (state == null)
                return false;
            if (state.Canvas != null && IsCanvasUsedByHandle(state.Canvas))
                return true;
            return state.OwnerObject != null
                   && IsOwnerObjectActiveHandle(state.OwnerObject);
        }

        private static Transform CommonAncestor(Transform a, Transform b)
        {
            if (a == null)
                return b;
            if (b == null)
                return a;

            int depthA = 0;
            int depthB = 0;
            for (Transform t = a; t != null; t = t.parent)
                depthA += 1;
            for (Transform t = b; t != null; t = t.parent)
                depthB += 1;
            while (depthA > depthB && a != null)
            {
                a = a.parent;
                depthA -= 1;
            }
            while (depthB > depthA && b != null)
            {
                b = b.parent;
                depthB -= 1;
            }
            while (a != null && b != null && !ReferenceEquals(a, b))
            {
                a = a.parent;
                b = b.parent;
            }
            return a;
        }

        /// <summary>
        /// Finds the highest Canvas ancestor without relying on active state.
        /// GetComponentInParent skips inactive objects, and the upgrade tree's
        /// companion canvas can still be inactive when the menu first opens.
        /// </summary>
        private static Canvas FindRootCanvasAncestor(Transform transform)
        {
            Canvas found = null;
            for (Transform current = transform; current != null; current = current.parent)
            {
                Canvas canvas = current.GetComponent<Canvas>();
                if (canvas == null)
                    continue;
                found = canvas;
                if (canvas.isRootCanvas)
                    return canvas;
            }
            return found;
        }

        /// <summary>
        /// Wraps every root Canvas that belongs to this menu/dialogue instance.
        /// Some COTL menus (notably the upgrade tree) split their UI across more
        /// than one root Canvas; wrapping only the header canvas left the tree
        /// viewport full-screen and misaligned the cursor from its nodes.
        /// </summary>
        private static void WrapOwnedCanvases(
            UnityEngine.Object handleObject,
            Transform rootTransform,
            Canvas primaryCanvas,
            bool wantsBackdrop)
        {
            if (primaryCanvas != null)
            {
                AddCanvasState(primaryCanvas);
                CanvasState primary = FindCanvasState(primaryCanvas);
                if (primary != null)
                {
                    if (primary.OwnerObject == null
                        || !IsOwnerObjectActiveHandle(primary.OwnerObject))
                        primary.OwnerObject = handleObject;
                    EnsurePaneWrapper(primary, wantsBackdrop);
                }
            }

            if (rootTransform == null)
                return;

            Transform scope = CommonAncestor(
                rootTransform,
                primaryCanvas == null ? null : primaryCanvas.transform);
            if (scope == null)
                scope = rootTransform;

            try
            {
                Canvas[] canvases = scope.GetComponentsInChildren<Canvas>(true);
                for (int i = 0; i < canvases.Length; i++)
                {
                    Canvas canvas = canvases[i];
                    if (canvas == null || ReferenceEquals(canvas, primaryCanvas))
                        continue;
                    if (!canvas.isRootCanvas || !(canvas.transform is RectTransform))
                        continue;

                    AddCanvasState(canvas);
                    CanvasState state = FindCanvasState(canvas);
                    if (state == null)
                        continue;
                    if (state.OwnerObject == null
                        || !IsOwnerObjectActiveHandle(state.OwnerObject))
                        state.OwnerObject = handleObject;
                    bool wasWrapped = state.PaneWrapped;
                    if (EnsurePaneWrapper(state, false) && !wasWrapped)
                    {
                        Plugin.Log.LogInfo(
                            "FollowerUI: pane-wrapped companion canvas "
                            + canvas.name + ".");
                    }
                }
            }
            catch (Exception e)
            {
                LogOwnerWarning("could not collect menu canvases: " + e.Message);
            }
        }

        private static CanvasState WrapCanvasForOwner(
            UnityEngine.Object handleObject, Canvas canvas, string label)
        {
            if (canvas == null || !(canvas.transform is RectTransform))
                return null;

            AddCanvasState(canvas);
            CanvasState state = FindCanvasState(canvas);
            if (state == null)
                return null;
            if (state.OwnerObject == null
                || !IsOwnerObjectActiveHandle(state.OwnerObject))
                state.OwnerObject = handleObject;

            bool wasWrapped = state.PaneWrapped;
            if (EnsurePaneWrapper(state, false) && !wasWrapped)
            {
                Plugin.Log.LogInfo(
                    "FollowerUI: pane-wrapped " + label + " canvas "
                    + CanvasPath(canvas) + " ("
                    + canvas.renderMode + ").");
            }
            return state;
        }

        private static string CanvasPath(Canvas canvas)
        {
            if (canvas == null)
                return "?";
            string path = canvas.name;
            Transform parent = canvas.transform.parent;
            int depth = 0;
            while (parent != null && depth < 4)
            {
                path = parent.name + "/" + path;
                parent = parent.parent;
                depth += 1;
            }
            return path;
        }

        /// <summary>
        /// Some upgrade-tree sub-layers are created/reparented under the root
        /// canvas after it was wrapped. Move any stray top-level transform that
        /// holds a tree component under the pane wrapper so it inherits the
        /// same scale and clip rect as the rest of the menu.
        /// </summary>
        private static void EnsureUnderPaneWrapper(CanvasState state, Transform target)
        {
            if (state == null || state.PaneRoot == null || state.Canvas == null
                || target == null)
                return;

            try
            {
                Transform root = state.PaneRoot;
                Transform canvasTransform = state.Canvas.transform;
                if (ReferenceEquals(target, root) || target.IsChildOf(root))
                    return;

                Transform top = target;
                while (top.parent != null
                       && !ReferenceEquals(top.parent, canvasTransform))
                    top = top.parent;

                if (!ReferenceEquals(top.parent, canvasTransform))
                    return;
                if (ReferenceEquals(top, root) || ReferenceEquals(top, state.PaneBackdrop))
                    return;

                top.SetParent(root, false);
                Plugin.Log.LogInfo(
                    "FollowerUI: moved stray menu layer '" + top.name
                    + "' under the pane wrapper.");
            }
            catch (Exception)
            {
                // Best effort.
            }
        }

        private static void WrapFieldCanvases(
            UnityEngine.Object handleObject, Component instance)
        {
            if (instance == null)
                return;

            string[] fields =
            {
                "_treeContainer", "_nodeContainer", "_connectionContainer",
                "_tierLockContainer", "_rootViewport", "_cursor", "_scrollRect",
                "_computeShaderController", "_nodeNameRectTransform",
                "_pointsContainer", "_goopFade"
            };
            Type type = instance.GetType();
            for (int i = 0; i < fields.Length; i++)
            {
                FieldInfo field = null;
                Type search = type;
                while (search != null && field == null)
                {
                    field = search.GetField(
                        fields[i],
                        BindingFlags.Instance | BindingFlags.Public
                        | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    search = search.BaseType;
                }
                if (field == null)
                    continue;

                try
                {
                    Component component = field.GetValue(instance) as Component;
                    if (component == null)
                        continue;

                    Canvas canvas = FindRootCanvasAncestor(component.transform);
                    if (canvas == null || !(canvas.transform is RectTransform))
                        continue;

                    CanvasState state = WrapCanvasForOwner(
                        handleObject, canvas, "field");
                    EnsureUnderPaneWrapper(state, component.transform);
                }
                catch (Exception e)
                {
                    if (Time.frameCount - _upgradeDiagFrame > 120)
                    {
                        _upgradeDiagFrame = Time.frameCount;
                        Plugin.Log.LogWarning(
                            "FollowerUI: field canvas lookup for " + fields[i]
                            + " failed: " + e.GetType().Name + ": " + e.Message);
                    }
                }
            }
        }

        private static void WrapUpgradeTreeCanvases(UnityEngine.Object handleObject)
        {
            if (_upgradeTreeCanvasTypes == null || _upgradeTreeCanvasTypes.Length == 0)
                return;

            int totalFound = 0;
            HashSet<string> canvasNames = new HashSet<string>();
            List<string> lineDiag = new List<string>();
            bool shouldLogDiag = Time.frameCount - _upgradeDiagFrame > 120;
            for (int t = 0; t < _upgradeTreeCanvasTypes.Length; t++)
            {
                Type componentType = _upgradeTreeCanvasTypes[t];
                try
                {
                    UnityEngine.Object[] found =
                        UnityEngine.Object.FindObjectsOfType(componentType);
                    totalFound += found.Length;
                    for (int i = 0; i < found.Length; i++)
                    {
                        Component component = found[i] as Component;
                        if (component == null || !component.gameObject.activeInHierarchy)
                            continue;

                        // Connection lines use raw BranchPoint vertices far
                        // outside their 100x100 RectTransform, so RectMask2D's
                        // rect-overlap cull test hid the whole renderer even
                        // though its geometry is inside the pane. Enlarge the
                        // graphic rect (without moving its pivot/mesh) so the
                        // mask keeps clipping the fragments to the pane instead
                        // of culling the entire line layer.
                        if (componentType.Name == "MMUILineRenderer"
                            && _maskableType != null
                            && _maskableType.IsInstanceOfType(component))
                        {
                            try
                            {
                                if (_maskableProperty != null && _maskableProperty.CanWrite)
                                    _maskableProperty.SetValue(component, true, null);

                                RectTransform lineRect = component.transform as RectTransform;
                                if (lineRect != null)
                                {
                                    Vector2 size = lineRect.sizeDelta;
                                    if (size.x < 4096f || size.y < 4096f)
                                    {
                                        lineRect.sizeDelta = new Vector2(
                                            Mathf.Max(size.x, 4096f),
                                            Mathf.Max(size.y, 4096f));
                                    }
                                }

                                if (_recalculateClippingMethod != null)
                                    _recalculateClippingMethod.Invoke(component, null);

                                CanvasRenderer canvasRenderer =
                                    component.GetComponent<CanvasRenderer>();
                                if (canvasRenderer != null)
                                    canvasRenderer.cull = false;
                            }
                            catch (Exception)
                            {
                                // Optional.
                            }

                            if (shouldLogDiag && lineDiag.Count < 3)
                                lineDiag.Add(DescribeLineRenderer(component));
                        }

                        Canvas canvas = FindRootCanvasAncestor(component.transform);
                        if (canvas == null || !(canvas.transform is RectTransform))
                            continue;

                        CanvasState state = WrapCanvasForOwner(
                            handleObject, canvas, "upgrade tree");
                        EnsureUnderPaneWrapper(state, component.transform);
                        if (shouldLogDiag)
                            canvasNames.Add(CanvasPath(canvas) + "[" + canvas.renderMode + "]");
                    }
                }
                catch (Exception e)
                {
                    if (shouldLogDiag)
                    {
                        Plugin.Log.LogWarning(
                            "FollowerUI: upgrade canvas scan " + componentType.Name
                            + " failed: " + e.GetType().Name + ": " + e.Message);
                    }
                }
            }

            // Catch any companion background/effect root canvas whose name ties
            // it to the upgrade tree even if it has no tree component on it.
            try
            {
                Canvas[] allCanvases = UnityEngine.Object.FindObjectsOfType<Canvas>();
                for (int i = 0; i < allCanvases.Length; i++)
                {
                    Canvas canvas = allCanvases[i];
                    if (canvas == null || !canvas.isRootCanvas
                        || !canvas.gameObject.activeInHierarchy)
                        continue;
                    if (Contains(canvas.name, "Upgrade"))
                    {
                        CanvasState state = WrapCanvasForOwner(
                            handleObject, canvas, "upgrade tree");
                        EnsureUnderPaneWrapper(state, canvas.transform);
                        if (shouldLogDiag)
                            canvasNames.Add("root:" + CanvasPath(canvas)
                                            + "[" + canvas.renderMode + "]");
                    }
                }
            }
            catch (Exception)
            {
                // Best effort.
            }

            if (shouldLogDiag && totalFound > 0)
            {
                _upgradeDiagFrame = Time.frameCount;
                string list = "";
                foreach (string name in canvasNames)
                {
                    if (list.Length > 0)
                        list += "; ";
                    list += name;
                }
                Plugin.Log.LogInfo(
                    "FollowerUI: upgrade canvas scan found " + totalFound
                    + " component(s) on " + canvasNames.Count + " canvas(es): "
                    + list);
                if (lineDiag.Count > 0)
                {
                    string lines = "";
                    for (int i = 0; i < lineDiag.Count; i++)
                    {
                        if (lines.Length > 0)
                            lines += " | ";
                        lines += lineDiag[i];
                    }
                    Plugin.Log.LogInfo("FollowerUI: upgrade lines probe: " + lines);
                }
            }
        }

        private static string DescribeLineRenderer(Component component)
        {
            if (component == null)
                return "null";
            try
            {
                object root = _lineRootField == null
                    ? null
                    : _lineRootField.GetValue(component);
                string fill = "?";
                string color = "?";
                string points = "?";
                string style = "?";
                if (root != null)
                {
                    if (_branchFillProperty != null)
                    {
                        object v = _branchFillProperty.GetValue(root, null);
                        if (v is float f)
                            fill = f.ToString("0.00");
                    }
                    if (_branchColorProperty != null)
                    {
                        object v = _branchColorProperty.GetValue(root, null);
                        if (v is Color c)
                            color = c.r.ToString("0.0") + "/" + c.g.ToString("0.0")
                                    + "/" + c.b.ToString("0.0") + "/" + c.a.ToString("0.0");
                    }
                    if (_branchPointsField != null)
                    {
                        object v = _branchPointsField.GetValue(root);
                        System.Collections.IList list = v as System.Collections.IList;
                        if (list != null)
                            points = list.Count.ToString();
                    }
                    if (_branchFillStyleField != null)
                        style = Convert.ToString(_branchFillStyleField.GetValue(root));
                }

                bool maskable = false;
                if (_maskableProperty != null && _maskableProperty.CanRead)
                {
                    object m = _maskableProperty.GetValue(component, null);
                    if (m is bool b)
                        maskable = b;
                }

                CanvasRenderer cr = component.GetComponent<CanvasRenderer>();
                string cull = cr == null ? "?" : cr.cull.ToString();
                Behaviour behaviour = component as Behaviour;
                string enabled = behaviour == null ? "?" : behaviour.enabled.ToString();
                RectTransform rt = component.transform as RectTransform;
                string rect = rt == null
                    ? "?"
                    : ("pos=" + rt.position.ToString("0")
                       + " size=" + rt.rect.width.ToString("0") + "x"
                       + rt.rect.height.ToString("0")
                       + " scale=" + rt.lossyScale.x.ToString("0.00"));
                return component.name + "{maskable=" + maskable + ",cull=" + cull
                       + ",enabled=" + enabled + ",fill=" + fill + ",color=" + color
                       + ",pts=" + points + ",style=" + style + "," + rect + "}";
            }
            catch (Exception e)
            {
                return component.name + "{error=" + e.GetType().Name + "}";
            }
        }

        private static void LocalizeOwnedCanvases(
            UnityEngine.Object handleObject, Camera camera)
        {
            if (handleObject == null || camera == null)
                return;
            for (int i = 0; i < CanvasStates.Count; i++)
            {
                CanvasState state = CanvasStates[i];
                if (state == null || !state.PaneWrapped)
                    continue;
                if (state.OwnerObject != null
                    && (ReferenceEquals(state.OwnerObject, handleObject)
                        || IsOwnerObjectActiveHandle(state.OwnerObject)))
                    LocalizePaneWrapper(state, camera);
            }
        }

        // ------------------------------------------------------------------
        // Overlay pane wrapper (full-screen game menus)
        // ------------------------------------------------------------------

        private static void EnsurePaneBackdrop(CanvasState state)
        {
            if (state == null || state.PaneBackdrop != null || state.Canvas == null
                || _uiImageType == null)
                return;

            try
            {
                GameObject bg = new GameObject("RPE Pane Backdrop", typeof(RectTransform));
                bg.layer = state.Canvas.gameObject.layer;
                bg.transform.SetParent(state.Canvas.transform, false);

                RectTransform rt = bg.transform as RectTransform;
                rt.anchorMin = Vector2.zero;
                rt.anchorMax = Vector2.zero;
                rt.pivot = Vector2.zero;
                rt.sizeDelta = Vector2.zero;
                rt.anchoredPosition = Vector2.zero;
                rt.localScale = Vector3.one;

                if (bg.GetComponent<CanvasRenderer>() == null)
                    bg.AddComponent<CanvasRenderer>();
                Component image = bg.AddComponent(_uiImageType) as Component;
                if (image != null)
                {
                    if (_imageColorProperty != null && _imageColorProperty.CanWrite)
                        _imageColorProperty.SetValue(image, new Color(0f, 0f, 0f, 1f), null);
                    if (_imageRaycastTargetProperty != null
                        && _imageRaycastTargetProperty.CanWrite)
                        _imageRaycastTargetProperty.SetValue(image, false, null);
                }

                bg.SetActive(false);
                state.PaneBackdrop = rt;
            }
            catch (Exception)
            {
                state.PaneBackdrop = null;
            }
        }

        private static bool EnsurePaneWrapper(CanvasState state, bool wantsBackdrop)
        {
            if (state == null || state.Canvas == null)
                return false;

            try
            {
                Canvas canvas = state.Canvas;
                RenderMode mode = canvas.renderMode;
                if (mode != RenderMode.ScreenSpaceOverlay
                    && mode != RenderMode.ScreenSpaceCamera)
                    return false;

                if (state.PaneRoot != null)
                {
                    if (wantsBackdrop)
                    {
                        state.WantsBackdrop = true;
                        EnsurePaneBackdrop(state);
                    }
                    return true;
                }

                // A ScreenSpaceCamera root canvas is rendered per camera and
                // cannot be aligned into one player's viewport reliably. Treat
                // it as an overlay canvas (restored on release) so the pane
                // wrapper owns its screen-space placement.
                if (mode == RenderMode.ScreenSpaceCamera)
                {
                    state.OriginalMode = mode;
                    state.OriginalCamera = canvas.worldCamera;
                    state.OriginalPlaneDistance = canvas.planeDistance;
                    state.PaneForcedOverlay = true;
                    canvas.worldCamera = null;
                    canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                }

                RectTransform canvasRect = canvas.transform as RectTransform;
                if (canvasRect == null)
                    return false;

                GameObject go = new GameObject("RPE Pane Root", typeof(RectTransform));
                go.layer = canvas.gameObject.layer;
                go.transform.SetParent(canvas.transform, false);

                RectTransform root = go.transform as RectTransform;
                root.anchorMin = Vector2.zero;
                root.anchorMax = Vector2.zero;
                root.pivot = Vector2.zero;
                Rect cr = canvasRect.rect;
                root.sizeDelta = new Vector2(cr.width, cr.height);
                root.anchoredPosition = Vector2.zero;
                root.localScale = Vector3.one;

                if (_rectMask2DType != null && !state.PaneMaskAdded)
                {
                    if (go.GetComponent(_rectMask2DType) == null)
                        go.AddComponent(_rectMask2DType);
                    state.PaneMaskAdded = true;
                }

                state.PaneRoot = root;
                state.PaneWrapped = true;
                state.PaneLocalized = false;
                state.WantsBackdrop = wantsBackdrop;

                if (wantsBackdrop)
                    EnsurePaneBackdrop(state);

                ReparentCanvasChildren(state);
                root.SetAsLastSibling();
                if (state.PaneBackdrop != null)
                    state.PaneBackdrop.SetSiblingIndex(0);
                return true;
            }
            catch (Exception e)
            {
                LogOwnerWarning("could not wrap menu canvas: " + e.Message);
                state.PaneRoot = null;
                state.PaneWrapped = false;
                return false;
            }
        }

        private static void ReparentCanvasChildren(CanvasState state)
        {
            if (state == null || state.PaneRoot == null || state.Canvas == null)
                return;

            try
            {
                Transform canvasTransform = state.Canvas.transform;
                Transform root = state.PaneRoot;
                Transform backdrop = state.PaneBackdrop;

                bool stray = false;
                for (int i = 0; i < canvasTransform.childCount; i++)
                {
                    Transform child = canvasTransform.GetChild(i);
                    if (child == root || child == backdrop)
                        continue;
                    stray = true;
                    break;
                }
                if (!stray)
                    return;

                List<Transform> children = new List<Transform>();
                for (int i = 0; i < canvasTransform.childCount; i++)
                {
                    Transform child = canvasTransform.GetChild(i);
                    if (child == root || child == backdrop)
                        continue;
                    children.Add(child);
                }

                for (int i = 0; i < children.Count; i++)
                {
                    if (children[i] != null)
                    {
                        children[i].SetParent(root, false);
                        children[i].SetAsLastSibling();
                    }
                }
            }
            catch (Exception)
            {
                // Layout repair is best-effort.
            }
        }

        private static bool LocalizePaneWrapper(CanvasState state, Camera camera)
        {
            if (state == null || !state.PaneWrapped || state.PaneRoot == null
                || camera == null || state.Canvas == null)
                return false;

            try
            {
                RectTransform canvasRect = state.Canvas.transform as RectTransform;
                if (canvasRect == null)
                    return false;

                if (state.WantsBackdrop)
                {
                    EnsurePaneBackdrop(state);
                    if (state.PaneBackdrop != null && !state.PaneBackdrop.gameObject.activeSelf)
                        state.PaneBackdrop.gameObject.SetActive(true);
                }

                ReparentCanvasChildren(state);

                Rect pixels = camera.pixelRect;
                if (pixels.width <= 0.5f || pixels.height <= 0.5f)
                    return false;

                Camera uiCamera = state.Canvas.renderMode == RenderMode.ScreenSpaceOverlay
                    ? null
                    : state.Canvas.worldCamera;

                Vector2[] corners =
                {
                    new Vector2(pixels.xMin, pixels.yMin),
                    new Vector2(pixels.xMax, pixels.yMin),
                    new Vector2(pixels.xMax, pixels.yMax),
                    new Vector2(pixels.xMin, pixels.yMax)
                };

                Vector2 min = new Vector2(float.MaxValue, float.MaxValue);
                Vector2 max = new Vector2(float.MinValue, float.MinValue);
                for (int i = 0; i < corners.Length; i++)
                {
                    Vector2 local;
                    if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(
                            canvasRect, corners[i], uiCamera, out local))
                        return false;
                    if (local.x < min.x) min.x = local.x;
                    if (local.y < min.y) min.y = local.y;
                    if (local.x > max.x) max.x = local.x;
                    if (local.y > max.y) max.y = local.y;
                }

                Vector2 paneSize = new Vector2(
                    Mathf.Abs(max.x - min.x), Mathf.Abs(max.y - min.y));
                if (paneSize.x < 1f || paneSize.y < 1f)
                    return false;

                Vector2 paneCenter = (min + max) * 0.5f;
                Rect cr = canvasRect.rect;
                Vector2 contentSize = new Vector2(
                    Mathf.Max(1f, cr.width), Mathf.Max(1f, cr.height));
                Vector2 crMin = new Vector2(cr.xMin, cr.yMin);

                float fit = Mathf.Min(
                    paneSize.x / contentSize.x,
                    paneSize.y / contentSize.y);
                fit = Mathf.Clamp(fit, 0.05f, 1f);

                RectTransform root = state.PaneRoot;
                Vector2 origin = paneCenter - contentSize * (0.5f * fit);
                Vector2 targetPos = origin - crMin;
                Vector3 targetScale = new Vector3(fit, fit, 1f);

                if (Vector2.Distance(root.sizeDelta, contentSize) > 0.01f)
                    root.sizeDelta = contentSize;
                if (Vector2.Distance(root.anchoredPosition, targetPos) > 0.01f)
                    root.anchoredPosition = targetPos;
                if (Vector3.Distance(root.localScale, targetScale) > 0.0001f)
                    root.localScale = targetScale;

                if (state.PaneBackdrop != null)
                {
                    RectTransform bg = state.PaneBackdrop;
                    bg.anchorMin = Vector2.zero;
                    bg.anchorMax = Vector2.zero;
                    bg.pivot = Vector2.zero;
                    Vector2 bgPos = min - crMin;
                    if (Vector2.Distance(bg.sizeDelta, paneSize) > 0.01f)
                        bg.sizeDelta = paneSize;
                    if (Vector2.Distance(bg.anchoredPosition, bgPos) > 0.01f)
                        bg.anchoredPosition = bgPos;
                    if (Vector3.Distance(bg.localScale, Vector3.one) > 0.0001f)
                        bg.localScale = Vector3.one;
                }

                Transform canvasTransform = state.Canvas.transform;
                if (root.GetSiblingIndex() != canvasTransform.childCount - 1)
                    root.SetAsLastSibling();
                if (state.PaneBackdrop != null
                    && state.PaneBackdrop.GetSiblingIndex() != 0)
                    state.PaneBackdrop.SetSiblingIndex(0);

                state.PaneLocalized = true;
                return true;
            }
            catch (Exception e)
            {
                LogOwnerWarning("could not localize menu pane: " + e.Message);
                return false;
            }
        }

        private static void RestorePaneWrapper(CanvasState state)
        {
            if (state == null || !state.PaneWrapped)
                return;

            try
            {
                if (state.PaneBackdrop != null && state.PaneBackdrop.gameObject.activeSelf)
                    state.PaneBackdrop.gameObject.SetActive(false);

                RectTransform root = state.PaneRoot;
                if (root != null && state.Canvas != null)
                {
                    RectTransform canvasRect = state.Canvas.transform as RectTransform;
                    if (canvasRect != null)
                    {
                        Rect cr = canvasRect.rect;
                        Vector2 size = new Vector2(cr.width, cr.height);
                        bool changed = state.PaneLocalized;
                        if (Vector2.Distance(root.sizeDelta, size) > 0.01f)
                        {
                            root.sizeDelta = size;
                            changed = true;
                        }
                        if (Vector2.Distance(root.anchoredPosition, Vector2.zero) > 0.01f)
                        {
                            root.anchoredPosition = Vector2.zero;
                            changed = true;
                        }
                        if (Vector3.Distance(root.localScale, Vector3.one) > 0.0001f)
                        {
                            root.localScale = Vector3.one;
                            changed = true;
                        }
                        if (changed)
                        {
                            root.anchorMin = Vector2.zero;
                            root.anchorMax = Vector2.zero;
                            root.pivot = Vector2.zero;
                        }
                    }
                }
            }
            catch (Exception)
            {
                // The canvas may already be destroyed with its menu.
            }

            if (state.PaneForcedOverlay && state.Canvas != null)
            {
                try
                {
                    state.Canvas.worldCamera = state.OriginalCamera;
                    state.Canvas.planeDistance = state.OriginalPlaneDistance;
                    state.Canvas.renderMode = state.OriginalMode;
                }
                catch (Exception)
                {
                    // Best effort.
                }
                state.PaneForcedOverlay = false;
            }

            state.PaneLocalized = false;
        }

        private static bool LocalizeCanvas(CanvasState state, Camera camera)
        {
            Canvas canvas = state.Canvas;
            if (canvas == null || camera == null || state.PaneWrapped)
                return false;

            if (!state.Localized)
            {
                RenderMode mode = canvas.renderMode;
                if (mode != RenderMode.ScreenSpaceOverlay
                    && mode != RenderMode.ScreenSpaceCamera)
                    return false;

                state.OriginalMode = mode;
                state.OriginalCamera = canvas.worldCamera;
                state.OriginalPlaneDistance = canvas.planeDistance;
                state.Localized = true;
            }

            if (!ReferenceEquals(canvas.worldCamera, camera))
                canvas.worldCamera = camera;

            float plane = PlaneDistance(camera);
            if (Mathf.Abs(canvas.planeDistance - plane) > 0.01f)
                canvas.planeDistance = plane;

            // Set camera and plane distance before switching render mode so the
            // canvas never exists as ScreenSpaceCamera with a null camera.
            if (canvas.renderMode != RenderMode.ScreenSpaceCamera)
                canvas.renderMode = RenderMode.ScreenSpaceCamera;

            UpdateCanvasScaler(state, camera);
            ApplyUiLayers(state, false);
            return true;
        }

        private static void RestoreCanvas(CanvasState state)
        {
            if (state == null)
                return;

            if (state.PaneWrapped)
            {
                RestorePaneWrapper(state);
                return;
            }

            Canvas canvas = state.Canvas;
            if (canvas != null && state.Localized)
            {
                try
                {
                    if (state.OriginalMode == RenderMode.ScreenSpaceOverlay)
                    {
                        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                        canvas.worldCamera = state.OriginalCamera;
                        canvas.planeDistance = state.OriginalPlaneDistance;
                    }
                    else
                    {
                        canvas.worldCamera = state.OriginalCamera;
                        canvas.planeDistance = state.OriginalPlaneDistance;
                        canvas.renderMode = state.OriginalMode;
                    }
                }
                catch (Exception)
                {
                    // The canvas may already be destroyed with its scene.
                }
            }

            RestoreCanvasScaler(state);
            RestoreUiLayers(state);
            state.Localized = false;
        }

        private static bool TryReadScalerMode(Component scaler, out int mode)
        {
            mode = 0;
            if (scaler == null)
                return false;
            try
            {
                object value = _scalerModeProperty != null
                    ? _scalerModeProperty.GetValue(scaler, null)
                    : _scalerModeField == null ? null : _scalerModeField.GetValue(scaler);
                if (value == null)
                    return false;
                mode = Convert.ToInt32(value);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryReadScalerMatch(Component scaler, out float match)
        {
            match = 0f;
            if (scaler == null)
                return false;
            try
            {
                object value = _scalerMatchProperty != null
                    ? _scalerMatchProperty.GetValue(scaler, null)
                    : _scalerMatchField == null ? null : _scalerMatchField.GetValue(scaler);
                if (value == null)
                    return false;
                match = Convert.ToSingle(value);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void SetScalerMatch(Component scaler, float match)
        {
            if (scaler == null)
                return;
            try
            {
                if (_scalerMatchProperty != null)
                    _scalerMatchProperty.SetValue(scaler, match, null);
                else if (_scalerMatchField != null)
                    _scalerMatchField.SetValue(scaler, match);
            }
            catch (Exception)
            {
                // The prefab may not use a CanvasScaler.
            }
        }

        private static bool TryReadScalerReference(Component scaler, out Vector2 resolution)
        {
            resolution = new Vector2(1920f, 1080f);
            if (scaler == null)
                return false;
            try
            {
                object value = _scalerRefProperty != null
                    ? _scalerRefProperty.GetValue(scaler, null)
                    : _scalerRefField == null ? null : _scalerRefField.GetValue(scaler);
                if (!(value is Vector2))
                    return false;
                resolution = (Vector2)value;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void InvokeScalerHandle(Component scaler)
        {
            if (scaler == null || _scalerHandle == null)
                return;
            try
            {
                _scalerHandle.Invoke(scaler, null);
            }
            catch (Exception)
            {
                // CanvasScaler updates again next frame.
            }
        }

        private static void UpdateCanvasScaler(CanvasState state, Camera camera)
        {
            if (_canvasScalerType == null || state == null || state.Canvas == null
                || camera == null)
                return;

            if (state.Scaler == null)
            {
                try
                {
                    state.Scaler = state.Canvas.GetComponent(_canvasScalerType);
                }
                catch (Exception)
                {
                    state.Scaler = null;
                }
            }
            if (state.Scaler == null)
                return;

            int mode;
            if (!TryReadScalerMode(state.Scaler, out mode) || mode != 1)
            {
                RestoreCanvasScaler(state);
                return;
            }

            if (!state.ScalerSaved)
            {
                float original;
                if (!TryReadScalerMatch(state.Scaler, out original))
                    return;
                state.ScalerOriginalMatch = original;
                state.ScalerSaved = true;
            }

            Vector2 reference;
            if (!TryReadScalerReference(state.Scaler, out reference)
                || reference.y <= 0.001f || reference.x <= 0.001f)
                return;

            // Choose the CanvasScaler match that contains the UI inside this
            // player's pane. A vertical split is width-limited (match width);
            // a horizontal split is height-limited (match height). This keeps
            // fixed-size dialogue/menu panels from overflowing either layout.
            Rect pixels = camera.pixelRect;
            float paneAspect = pixels.width / Mathf.Max(1f, pixels.height);
            float referenceAspect = reference.x / reference.y;
            float desired = paneAspect < referenceAspect ? 0f : 1f;

            float current;
            if (!TryReadScalerMatch(state.Scaler, out current))
                return;
            if (Mathf.Abs(current - desired) > 0.001f)
            {
                SetScalerMatch(state.Scaler, desired);
                InvokeScalerHandle(state.Scaler);
            }
        }

        private static void RestoreCanvasScaler(CanvasState state)
        {
            if (state == null || !state.ScalerSaved)
                return;

            if (state.Scaler != null)
            {
                SetScalerMatch(state.Scaler, state.ScalerOriginalMatch);
                InvokeScalerHandle(state.Scaler);
            }

            state.ScalerSaved = false;
        }

        private static float PlaneDistance(Camera camera)
        {
            if (camera == null)
                return 1f;

            float near = camera.nearClipPlane;
            float far = camera.farClipPlane;
            float plane = Mathf.Max(1f, near + 0.1f);
            if (far > near + 0.2f)
                plane = Mathf.Min(plane, far - 0.1f);
            return Mathf.Max(plane, near + 0.05f);
        }

        private static void ApplyUiLayers(CanvasState state, bool force)
        {
            if (state == null || state.Canvas == null)
                return;

            int now = Time.frameCount;
            if (!force && now - state.LastLayerScanFrame < 3)
                return;
            state.LastLayerScanFrame = now;

            try
            {
                Transform root = state.Canvas.transform;
                Transform[] transforms = root.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < transforms.Length; i++)
                {
                    Transform t = transforms[i];
                    if (t == null)
                        continue;
                    GameObject go = t.gameObject;
                    if (!state.LayerOriginal.ContainsKey(go))
                        state.LayerOriginal[go] = go.layer;
                    if (go.layer != PlayerUiLayer)
                        go.layer = PlayerUiLayer;
                }
            }
            catch (Exception e)
            {
                LogOwnerWarning("could not move UI to the player-UI layer: " + e.Message);
            }
        }

        private static void RestoreUiLayers(CanvasState state)
        {
            if (state == null)
                return;

            try
            {
                foreach (KeyValuePair<GameObject, int> pair in state.LayerOriginal)
                {
                    if (pair.Key != null)
                        pair.Key.layer = pair.Value;
                }
            }
            catch (Exception)
            {
                // Scene teardown; nothing left to restore.
            }

            state.LayerOriginal.Clear();
            state.LastLayerScanFrame = -1000;
        }

        private static void RestoreAllCanvases()
        {
            for (int i = CanvasStates.Count - 1; i >= 0; i--)
            {
                CanvasState state = CanvasStates[i];
                if (state.Canvas == null)
                {
                    CanvasStates.RemoveAt(i);
                    continue;
                }

                if (state.PaneWrapped)
                {
                    // Keep the wrapper attached so a reused menu canvas stays
                    // structurally intact, and just park it full-screen.
                    RestorePaneWrapper(state);
                    continue;
                }

                RestoreCanvas(state);
                CanvasStates.RemoveAt(i);
            }
        }

        private static bool AnyCanvasStateNeedsRestore()
        {
            for (int i = 0; i < CanvasStates.Count; i++)
            {
                CanvasState state = CanvasStates[i];
                if (state.Canvas == null)
                    continue;
                if (state.PaneWrapped)
                {
                    if (state.PaneLocalized || state.WantPaneLocalize)
                        return true;
                }
                else if (state.Localized)
                {
                    return true;
                }
            }
            return false;
        }

        private static void PruneEmptyCanvasStates()
        {
            for (int i = CanvasStates.Count - 1; i >= 0; i--)
            {
                if (CanvasStates[i].Canvas == null)
                    CanvasStates.RemoveAt(i);
            }
        }

        private static bool IsCanvasLocalized(Canvas canvas)
        {
            CanvasState state = FindCanvasState(canvas);
            return state != null && (state.Localized || state.PaneLocalized);
        }

        // ------------------------------------------------------------------
        // Speech bubble positioning inside the owner's viewport
        // ------------------------------------------------------------------

        private static void SpeechBubblePostfix(MonoBehaviour __instance)
        {
            if (!Active || !HasDialogueHandle() || IsBarkRaw())
                return;

            Component owner = _dialogueOwner;
            if (!IsValidPlayer(owner))
                return;

            Canvas canvas = _speechCanvasField == null
                ? null
                : _speechCanvasField.GetValue(__instance) as Canvas;
            if (canvas == null)
                return;

            Camera camera = SplitScreenFeature.CameraForPlayer(owner);
            if (camera == null)
                camera = Camera.main;
            if (camera == null)
                return;

            try
            {
                Transform target = _speechTargetField == null
                    ? null
                    : _speechTargetField.GetValue(__instance) as Transform;
                RectTransform rt = _speechRTField == null
                    ? null
                    : _speechRTField.GetValue(__instance) as RectTransform;
                RectTransform canvasRect = _speechCanvasRectField == null
                    ? null
                    : _speechCanvasRectField.GetValue(__instance) as RectTransform;
                if (target == null || rt == null || canvasRect == null)
                    return;

                // MMConversation.ShowNextLine uses PlayerFarming.Instance for
                // "SpeakerIsPlayer" lines. Keep the bubble over the player who
                // actually owns this conversation.
                Component targetPlayer = target.GetComponent(_playerFarmingType) as Component;
                if (targetPlayer == null && target.parent != null)
                    targetPlayer = target.GetComponentInParent(_playerFarmingType) as Component;
                if (targetPlayer != null && !ReferenceEquals(targetPlayer, owner))
                    target = owner.transform;

                Vector3 world = target.position;

                MeshRenderer meshRenderer = _speechMeshRendererField == null
                    ? null
                    : _speechMeshRendererField.GetValue(__instance) as MeshRenderer;
                if (meshRenderer != null && _speechRendererBoundsOffsetField != null)
                    world += (Vector3)_speechRendererBoundsOffsetField.GetValue(__instance);

                if (_speechOffsetField != null)
                    world += (Vector3)_speechOffsetField.GetValue(__instance);

                Vector2 targetLocal;
                Vector2 viewMin;
                Vector2 viewMax;

                // Viewport space is relative to the owning camera's viewport,
                // so it is 0..1 inside that player's split pane regardless of
                // the camera's rect (left/right or top/bottom).
                Vector3 viewport = camera.WorldToViewportPoint(world);
                float vx = Mathf.Clamp01(viewport.x);
                float vy = Mathf.Clamp01(viewport.y);
                Rect pixels = camera.pixelRect;

                CanvasState bubbleState = FindCanvasState(canvas);
                if (bubbleState == null && canvas.rootCanvas != null)
                    bubbleState = FindCanvasState(canvas.rootCanvas);
                bool localized = bubbleState != null && bubbleState.Localized;

                if (localized)
                {
                    // A camera-localised canvas fills the owning camera's
                    // viewport. Its whole rect is the player's screen area.
                    Rect r = canvasRect.rect;
                    targetLocal = new Vector2(
                        r.xMin + vx * r.width, r.yMin + vy * r.height);
                    viewMin = new Vector2(r.xMin, r.yMin);
                    viewMax = new Vector2(r.xMax, r.yMax);
                }
                else
                {
                    // Shared canvas: map the owning camera's pixel rectangle and
                    // the target into the canvas's local space. Use a null
                    // camera for an overlay canvas even if an event camera is set.
                    Camera uiCamera = canvas.renderMode == RenderMode.ScreenSpaceOverlay
                        ? null
                        : canvas.worldCamera;
                    Vector2 screen = new Vector2(
                        pixels.xMin + vx * pixels.width,
                        pixels.yMin + vy * pixels.height);
                    if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(
                            canvasRect, screen, uiCamera, out targetLocal))
                        return;

                    Vector2[] corners =
                    {
                        new Vector2(pixels.xMin, pixels.yMin),
                        new Vector2(pixels.xMax, pixels.yMin),
                        new Vector2(pixels.xMax, pixels.yMax),
                        new Vector2(pixels.xMin, pixels.yMax)
                    };

                    viewMin = new Vector2(float.MaxValue, float.MaxValue);
                    viewMax = new Vector2(float.MinValue, float.MinValue);
                    for (int i = 0; i < corners.Length; i++)
                    {
                        Vector2 local;
                        if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(
                                canvasRect, corners[i], uiCamera, out local))
                            return;
                        if (local.x < viewMin.x) viewMin.x = local.x;
                        if (local.y < viewMin.y) viewMin.y = local.y;
                        if (local.x > viewMax.x) viewMax.x = local.x;
                        if (local.y > viewMax.y) viewMax.y = local.y;
                    }
                }

                RectTransform bubbleRect = _speechBubbleRTField == null
                    ? null
                    : _speechBubbleRTField.GetValue(__instance) as RectTransform;
                float halfW = bubbleRect == null ? 0f : bubbleRect.rect.width * 0.5f;
                float halfH = bubbleRect == null ? 0f : bubbleRect.rect.height * 0.5f;

                targetLocal.y += halfH;

                float screenOffset = _speechScreenOffsetField == null
                    ? 0f
                    : (float)_speechScreenOffsetField.GetValue(__instance);
                bool forceOffset = false;
                if (_speechForceOffsetProperty != null)
                {
                    object value = _speechForceOffsetProperty.GetValue(__instance, null);
                    forceOffset = value is bool && (bool)value;
                }
                if (meshRenderer == null || forceOffset)
                    targetLocal.y += screenOffset;

                // Keep the bubble inside the owning player's viewport.
                float minX = viewMin.x + halfW + 45f;
                float maxX = viewMax.x - halfW - 45f;
                if (minX > maxX)
                {
                    float centreX = (viewMin.x + viewMax.x) * 0.5f;
                    minX = maxX = centreX;
                }
                float minY = viewMin.y + halfH + 90f;
                float maxY = viewMax.y - halfH - 90f;
                if (minY > maxY)
                {
                    float centreY = (viewMin.y + viewMax.y) * 0.5f;
                    minY = maxY = centreY;
                }

                targetLocal.x = Mathf.Clamp(targetLocal.x, minX, maxX);
                targetLocal.y = Mathf.Clamp(targetLocal.y, minY, maxY);

                // Position in world space so stretched anchors or nested
                // containers cannot distort the mapping.
                rt.position = canvasRect.TransformPoint(
                    new Vector3(targetLocal.x, targetLocal.y, 0f));
            }
            catch (Exception)
            {
                // Bubble placement is cosmetic.
            }
        }

        // ------------------------------------------------------------------
        // Owner resolution, camera helpers and state
        // ------------------------------------------------------------------

        internal static Component ResolveUiOwner(Component fallback)
        {
            PruneInvalidHandles();

            if (_lockOwner != null && Handles.Count > 0 && IsValidPlayer(_lockOwner))
                return _lockOwner;

            if (_pendingDialogueOwner != null
                && Time.frameCount - _pendingDialogueOwnerFrame <= 2
                && IsValidPlayer(_pendingDialogueOwner))
            {
                return _pendingDialogueOwner;
            }

            // The interaction that started a local dialogue ran in the last
            // few frames; prefer it over a stale navigator owner.
            if (_recentInteractorOwner != null
                && Time.frameCount - _recentInteractorFrame <= 45
                && IsValidPlayer(_recentInteractorOwner))
            {
                return _recentInteractorOwner;
            }

            Component navigatorOwner = ReadNavigatorOwnerRaw();
            if (IsValidPlayer(navigatorOwner))
                return navigatorOwner;

            if (_lastInteractionOwner != null
                && Time.frameCount - _lastInteractionOwnerFrame <= 30
                && IsValidPlayer(_lastInteractionOwner))
            {
                return _lastInteractionOwner;
            }

            // Command wheels can trigger a conversation after a short coroutine
            // or animation delay, once the menu handle is already gone. Keep the
            // most recent player who owned local UI as the fallback for that.
            if (_recentUiOwner != null
                && Time.frameCount - _recentUiOwnerFrame <= 600
                && IsValidPlayer(_recentUiOwner))
            {
                return _recentUiOwner;
            }

            if (IsValidPlayer(fallback))
                return fallback;

            if (!CoopActive())
                return MainPlayer();

            return null;
        }

        private static Component ResolveUiOwnerForMenu()
        {
            if (_lockOwner != null && Handles.Count > 0 && IsValidPlayer(_lockOwner))
                return _lockOwner;

            // The interaction that is opening this menu ran in this frame; its
            // initiator is authoritative even if the navigator owner was
            // momentarily written by the other player.
            if (_lastInteractionOwner != null
                && Time.frameCount - _lastInteractionOwnerFrame <= 2
                && IsValidPlayer(_lastInteractionOwner))
            {
                return _lastInteractionOwner;
            }

            Component navigatorOwner = ReadNavigatorOwnerRaw();
            if (IsValidPlayer(navigatorOwner))
                return navigatorOwner;

            if (_lastInteractionOwner != null
                && Time.frameCount - _lastInteractionOwnerFrame <= 120
                && IsValidPlayer(_lastInteractionOwner))
            {
                return _lastInteractionOwner;
            }

            if (_recentUiOwner != null
                && Time.frameCount - _recentUiOwnerFrame <= 600
                && IsValidPlayer(_recentUiOwner))
            {
                return _recentUiOwner;
            }

            return null;
        }

        private static bool IsGlobalMenu(MonoBehaviour menu)
        {
            if (menu == null)
                return true;

            string name = menu.GetType().Name;
            if (SplitScreenFeature.CinematicHold || UiManagerPaused() || _externalMenuOpening)
                return true;

            // Indoctrination sets GameManager.InMenu itself before Show, but it is
            // still a player-owned menu and follows the same pane rules.
            if (IsGameMenu() && !Contains(name, "Indoctrination"))
                return true;

            // Only system-level overlays stay full-screen. Upgrade trees, cooking
            // menus, confirmations and the like are owned by their opener's pane.
            if (Contains(name, "Pause") || Contains(name, "MainMenu")
                || Contains(name, "Settings") || Contains(name, "ModSettings")
                || Contains(name, "Credits") || Contains(name, "Error"))
                return true;

            return false;
        }

        private static bool LocalMenuOwnsGameInMenuFlag()
        {
            if (!Active)
                return false;
            for (int i = 0; i < Handles.Count; i++)
            {
                UiHandle handle = Handles[i];
                if (handle.Kind != UiKind.Menu || handle.Object == null)
                    continue;
                Component component = handle.Object as Component;
                if (component == null)
                    continue;
                if (Contains(component.GetType().Name, "Indoctrination"))
                    return true;
            }
            return false;
        }

        private static bool IsExternalMenuOpen()
        {
            if (PauseMenuState.IsOpen || UiManagerPaused() || _externalMenuOpening)
                return true;
            if (IsGameMenu() && !LocalMenuOwnsGameInMenuFlag())
                return true;
            return false;
        }

        private static bool IsOwnedLocalMenu(UnityEngine.Object menu)
        {
            if (menu == null)
                return false;
            for (int i = 0; i < Handles.Count; i++)
            {
                if (Handles[i].Kind == UiKind.Menu
                    && Handles[i].Object != null
                    && ReferenceEquals(Handles[i].Object, menu))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// True while a full-screen UIMenuBase (upgrade tree, confirmation,
        /// etc.) is in ActiveMenus and is not one of our local follower menus.
        /// Some of these menus never set GameManager.InMenu, so the split
        /// director and canvas isolation need this separate check.
        /// </summary>
        internal static bool HasBlockingGlobalMenu(UnityEngine.Object ignore = null)
        {
            if (!Active || _uiMenuBaseType == null || _uiMenuActiveMenusField == null)
                return false;

            try
            {
                System.Collections.IList menus =
                    _uiMenuActiveMenusField.GetValue(null) as System.Collections.IList;
                if (menus == null || menus.Count == 0)
                    return false;

                for (int i = 0; i < menus.Count; i++)
                {
                    UnityEngine.Object menu = menus[i] as UnityEngine.Object;
                    if (menu == null)
                        continue;
                    if (ignore != null && ReferenceEquals(menu, ignore))
                        continue;
                    if (IsOwnedLocalMenu(menu))
                        continue;

                    string name = menu.GetType().Name;
                    // Pause menu keeps the existing split-while-paused behaviour;
                    // PauseMenuState already drives it as an external menu.
                    if (Contains(name, "Pause"))
                        continue;
                    return true;
                }
            }
            catch (Exception)
            {
                // Treat an unreadable menu list as no blocking menu.
            }
            return false;
        }

        private static bool IsGameMenu()
        {
            if (_inMenuField == null)
                return false;
            try
            {
                object value = _inMenuField.GetValue(null);
                return value is bool && (bool)value;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool UiManagerPaused()
        {
            if (_uiManagerType == null || _uiManagerIsPausedProperty == null)
                return false;

            try
            {
                if (_uiManagerInstance == null)
                {
                    _uiManagerInstance = UnityEngine.Object.FindObjectOfType(_uiManagerType)
                                         as Component;
                }
                if (_uiManagerInstance == null)
                    return false;

                object value = _uiManagerIsPausedProperty.GetValue(_uiManagerInstance, null);
                return value is bool && (bool)value;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void ExternalMenuPrefix()
        {
            _externalMenuOpening = true;
            ArmGlobalInputBlock();
        }

        private static void ExternalMenuPostfix()
        {
            _externalMenuOpening = false;
        }

        private static bool CoopActive()
        {
            try
            {
                if (_coopActiveField != null
                    && _coopActiveField.GetValue(null) is bool
                    && (bool)_coopActiveField.GetValue(null))
                    return true;
            }
            catch (Exception)
            {
                // Fall back to the player count.
            }

            try
            {
                if (_playersCountField != null
                    && _playersCountField.GetValue(null) is int
                    && (int)_playersCountField.GetValue(null) > 1)
                    return true;
            }
            catch (Exception)
            {
                // Treat as solo if unreadable.
            }

            return false;
        }

        private static bool IsValidPlayer(Component component)
        {
            if (component == null || _playerFarmingType == null)
                return false;
            if (!_playerFarmingType.IsInstanceOfType(component))
                return false;

            // A disconnected guest can remain as a component briefly after being
            // removed from the active players list. Do not keep owning the UI.
            if (_playersField != null)
            {
                try
                {
                    IList players = _playersField.GetValue(null) as IList;
                    if (players != null && players.Count > 0)
                    {
                        bool found = false;
                        for (int i = 0; i < players.Count; i++)
                        {
                            if (ReferenceEquals(players[i], component))
                            {
                                found = true;
                                break;
                            }
                        }
                        if (!found)
                            return false;
                    }
                }
                catch (Exception)
                {
                    // Fall back to the type check.
                }
            }

            return true;
        }

        private static Component MainPlayer()
        {
            if (_playerInstanceField == null)
                return null;
            try
            {
                return _playerInstanceField.GetValue(null) as Component;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string NameOf(Component component)
        {
            if (component == null)
                return "no player";
            string name = component.gameObject != null
                ? component.name
                : "destroyed player";
            try
            {
                if (_playersField != null)
                {
                    IList players = _playersField.GetValue(null) as IList;
                    if (players != null)
                    {
                        for (int i = 0; i < players.Count; i++)
                        {
                            if (ReferenceEquals(players[i] as Component, component))
                            {
                                name += " [slot " + i + "]";
                                break;
                            }
                        }
                    }
                }
                if (_isLambField != null
                    && _isLambField.GetValue(component) is bool lamb)
                    name += lamb ? " (lamb)" : " (goat)";
            }
            catch (Exception)
            {
                // Name is diagnostic only.
            }
            return name;
        }

        private static bool Contains(string value, string needle)
        {
            return value != null
                   && value.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool HasDialogueHandle()
        {
            for (int i = 0; i < Handles.Count; i++)
                if (Handles[i].Kind == UiKind.Dialogue)
                    return true;
            return false;
        }

        private static bool HasActiveDialogueLikeHandle()
        {
            for (int i = 0; i < Handles.Count; i++)
            {
                UiKind kind = Handles[i].Kind;
                if (kind == UiKind.Dialogue
                    || kind == UiKind.InteractionHold
                    || kind == UiKind.LegacyPanel
                    || kind == UiKind.LegacyWheel
                    || kind == UiKind.LegacyConversation)
                    return true;
            }
            return false;
        }

        private static bool HasActiveTimeScaleHandle()
        {
            for (int i = 0; i < Handles.Count; i++)
                if (Handles[i].AllowTimeScale)
                    return true;
            return false;
        }

        private static bool IsPlayingRaw()
        {
            if (_dialogueIsPlayingField == null)
                return false;
            try
            {
                object value = _dialogueIsPlayingField.GetValue(null);
                return value is bool && (bool)value;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool IsBarkRaw()
        {
            if (_dialogueIsBarkField == null)
                return false;
            try
            {
                object value = _dialogueIsBarkField.GetValue(null);
                return value is bool && (bool)value;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool IsScriptedConversation()
        {
            if (_simpleConversationLocal)
                return false;

            if (DialogueNoFreezeFeature.Active && DialogueNoFreezeFeature.Scripted)
                return true;

            try
            {
                if (_letterBoxIsPlayingField != null
                    && _letterBoxIsPlayingField.GetValue(null) is bool
                    && (bool)_letterBoxIsPlayingField.GetValue(null))
                {
                    return true;
                }

                if (_dialogueCurrentConversationField == null
                    || _entriesField == null || _setZoomField == null)
                    return false;

                object conversation = _dialogueCurrentConversationField.GetValue(null);
                if (conversation == null)
                    return false;

                IList entries = _entriesField.GetValue(conversation) as IList;
                if (entries == null)
                    return false;

                for (int i = 0; i < entries.Count; i++)
                {
                    object entry = entries[i];
                    if (entry == null)
                        continue;
                    object zoom = _setZoomField.GetValue(entry);
                    if (zoom is bool && (bool)zoom)
                        return true;
                }
            }
            catch (Exception)
            {
                // Treat as ordinary on failure.
            }

            return false;
        }

        private static bool IsTrue(object value)
        {
            return value is bool && (bool)value;
        }

        private static void SetPlayerState(Component player, int state)
        {
            if (!IsValidPlayer(player))
                return;

            try
            {
                if (state == 13 && _setInactiveMethod != null)
                {
                    _setInactiveMethod.Invoke(player, null);
                    return;
                }

                if (_playerStateProperty == null || _currentStateProperty == null)
                    return;

                object machine = _playerStateProperty.GetValue(player, null);
                if (machine == null)
                    return;

                _currentStateProperty.SetValue(
                    machine,
                    Enum.ToObject(_currentStateProperty.PropertyType, state),
                    null);
            }
            catch (Exception e)
            {
                LogOwnerWarning("could not set player state " + state + ": " + e.Message);
            }
        }

        private static int GetPlayerStateCode(Component player)
        {
            if (!IsValidPlayer(player) || _playerStateProperty == null
                || _currentStateProperty == null)
                return -1;
            try
            {
                object machine = _playerStateProperty.GetValue(player, null);
                if (machine == null)
                    return -1;
                object value = _currentStateProperty.GetValue(machine, null);
                return value == null ? -1 : Convert.ToInt32(value);
            }
            catch (Exception)
            {
                return -1;
            }
        }

        private static bool IsPlayerGoing(Component player)
        {
            if (player == null || _goToAndStoppingField == null)
                return false;
            try
            {
                return _goToAndStoppingField.GetValue(player) is bool going && going;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Restores a player after a local UI or dialogue closes. SetInactive()
        /// on a walking player only registers an arrival callback, so a plain
        /// state write leaves the walk and its callback alive; that later set
        /// the player back to Inactive (and disabled the co-op button). Clear
        /// both the path and the deferred callback before returning to Idle.
        /// </summary>
        private static void RestorePlayerFromUi(Component player, string reason)
        {
            if (!IsValidPlayer(player))
                return;

            bool going = IsPlayerGoing(player);
            int before = GetPlayerStateCode(player);

            try
            {
                if (going && _abortGoToMethod != null)
                    _abortGoToMethod.Invoke(player, new object[] { true });
                if (_clearInactiveLeftoverMethod != null)
                    _clearInactiveLeftoverMethod.Invoke(player, null);
            }
            catch (Exception e)
            {
                LogOwnerWarning(
                    "could not clear interaction state for " + NameOf(player)
                    + ": " + e.Message);
            }

            SetPlayerState(player, 0);

            if (going || (before != 0 && before != -1))
            {
                Plugin.Log.LogInfo(
                    "FollowerUI: restored " + NameOf(player) + " to idle (" + reason
                    + ", state=" + before + ", walking=" + going + ").");
            }
        }

        private static void RestoreBystanderPlayers()
        {
            if (!Active || !CoopActive())
                return;
            if (IsExternalMenuOpen() || HasBlockingGlobalMenu()
                || IsCutsceneFreezeActive)
                return;

            bool relevant = HasDialogueHandle()
                            || Time.frameCount - _dialogueEndedFrame <= 3
                            || Time.frameCount - _sessionEndedFrame <= 3;
            if (!relevant || _playersField == null)
                return;

            try
            {
                IList players = _playersField.GetValue(null) as IList;
                if (players == null)
                    return;
                for (int i = 0; i < players.Count; i++)
                {
                    Component player = players[i] as Component;
                    if (!IsValidPlayer(player))
                        continue;
                    if (ReferenceEquals(player, _lockOwner) || AnyHandleFreezes(player))
                        continue;
                    int state = GetPlayerStateCode(player);
                    bool going = IsPlayerGoing(player);
                    // Only recover genuinely stale inactive states. A player
                    // who just started walking (for example into a cooking
                    // callback right after a menu closes) must keep their
                    // GoToAndStop intact.
                    if (state == 13 || state == 49)
                    {
                        Plugin.Log.LogInfo(
                            "FollowerUI: cleared stale state " + state
                            + " (walking=" + going + ") from non-owner "
                            + NameOf(player) + ".");
                        RestorePlayerFromUi(player, "bystander recovery");
                    }
                }
            }
            catch (Exception)
            {
                // Best effort.
            }
        }

        private static void SetTimeScaleOneIfAllowed()
        {
            if (!PauseMenuState.IsOpen && !IsExternalMenuOpen()
                && !HasBlockingGlobalMenu())
                Time.timeScale = 1f;
        }

        private static void TrySetControlCamera(bool value)
        {
            if (_dialogueControlCameraField == null)
                return;
            try
            {
                _dialogueControlCameraField.SetValue(null, value);
            }
            catch (Exception)
            {
                // Best effort.
            }
        }

        private static void EnsureLocalDialogueVisible(Component owner)
        {
            if (_dialogueInstanceField == null || _dialogueType == null)
                return;

            UiHandle handle = FindDialogueHandle(owner);
            if (handle == null || Time.frameCount - handle.CreatedFrame < 45)
                return;

            try
            {
                GameObject root = _dialogueInstanceField.GetValue(null) as GameObject;
                if (root == null)
                    return;

                if (_canvasGroupType != null && _canvasGroupAlphaProperty != null
                    && _canvasGroupAlphaProperty.CanRead && _canvasGroupAlphaProperty.CanWrite)
                {
                    Component group = root.GetComponent(_canvasGroupType);
                    if (group != null)
                    {
                        object alpha = _canvasGroupAlphaProperty.GetValue(group, null);
                        if (alpha is float value && value < 0.99f)
                            _canvasGroupAlphaProperty.SetValue(group, 1f, null);
                    }
                }

                Component conversation = root.GetComponent(_dialogueType);
                if (conversation != null && _dialogueSpeechField != null)
                {
                    Component speech = _dialogueSpeechField.GetValue(conversation) as Component;
                    if (speech != null && !speech.gameObject.activeSelf)
                        speech.gameObject.SetActive(true);
                }
            }
            catch (Exception)
            {
                // Dialogue visibility repair is best-effort.
            }
        }

        private static void TryCloseLocalDialogueWithCancel(Component owner)
        {
            if (_dialogueCloseMethod == null || _inputManagerUiGetter == null
                || _uiCancelDownMethod == null || _dialogueInstanceField == null)
                return;

            UiHandle handle = FindDialogueHandle(owner);
            if (handle == null || Time.frameCount - handle.CreatedFrame < 10)
                return;

            try
            {
                object ui = _inputManagerUiGetter.Invoke(null, null);
                if (ui == null)
                    return;
                object pressed = _uiCancelDownMethod.Invoke(ui, new object[] { owner });
                if (!(pressed is bool down) || !down)
                    return;

                GameObject root = _dialogueInstanceField.GetValue(null) as GameObject;
                Component conversation = root == null ? null : root.GetComponent(_dialogueType);
                if (conversation == null)
                    return;

                _dialogueCloseMethod.Invoke(
                    conversation, new object[] { false, null, false });
                Plugin.Log.LogInfo("FollowerUI: local dialogue closed with Cancel.");
            }
            catch (Exception)
            {
                // Cancel fallback is best-effort.
            }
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
                // Camera offset is cosmetic.
            }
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
                // Camera mode is best effort.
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

        internal static bool CoopActiveForEffects
        {
            get { return Active && CoopActive(); }
        }

        private static void UpdateDepthOfFieldSuppression()
        {
            if (!Active)
                return;

            bool suppress = CoopActive()
                            || SuppressingInteractionCamera()
                            || (SummaryOpen && !IsScriptedConversation());
            if (suppress)
                SuppressDepthOfFieldCore();
            else
                RestoreDepthOfFieldCore();
        }

        private static void DisableDepthOfField()
        {
            SuppressDepthOfFieldCore();
        }

        private static void RestoreDepthOfField()
        {
            // In co-op the depth-of-field effect is kept off for the whole
            // session: the cloned split cameras do not carry a post-processing
            // layer, so an active DOF on the main camera blurs only one pane
            // (and can stay stuck at conversation values).
            if (Active && (CoopActive() || SummaryOpen || SuppressingInteractionCamera()))
                return;
            RestoreDepthOfFieldCore();
        }

        private static bool EnsureDepthSettings()
        {
            if (_biomeType == null || _biomeDepthField == null
                || (_depthEnabledField == null && _depthEnabledProperty == null)
                || (_depthEnabledValueField == null && _depthEnabledValueProperty == null))
                return false;

            try
            {
                if (_biomeInstance == null)
                {
                    if (_biomeInstanceField != null)
                        _biomeInstance = _biomeInstanceField.GetValue(null) as UnityEngine.Object;

                    if (_biomeInstance == null)
                    {
                        if (Time.frameCount < _depthNextScanFrame)
                            return false;
                        _depthNextScanFrame = Time.frameCount + 10;
                        _biomeInstance = UnityEngine.Object.FindObjectOfType(_biomeType);
                    }
                }
                if (_biomeInstance == null)
                    return false;

                object settings = _biomeDepthField.GetValue(_biomeInstance);
                if (settings == null)
                    return false;

                object enabledParam = _depthEnabledField != null
                    ? _depthEnabledField.GetValue(settings)
                    : _depthEnabledProperty.GetValue(settings, null);
                if (enabledParam == null)
                    return false;

                _depthSettings = enabledParam;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool ReadDepthEnabled()
        {
            if (_depthSettings == null)
                return false;
            try
            {
                object value = _depthEnabledValueField != null
                    ? _depthEnabledValueField.GetValue(_depthSettings)
                    : _depthEnabledValueProperty.GetValue(_depthSettings, null);
                return value is bool flag && flag;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void WriteDepthEnabled(bool enabled)
        {
            if (_depthSettings == null)
                return;
            try
            {
                if (_depthEnabledValueField != null)
                    _depthEnabledValueField.SetValue(_depthSettings, enabled);
                else
                    _depthEnabledValueProperty.SetValue(_depthSettings, enabled, null);
            }
            catch (Exception)
            {
                // Post-processing is optional.
            }
        }

        private static void SuppressDepthOfFieldCore()
        {
            if (!EnsureDepthSettings())
                return;

            if (!_depthSaved)
            {
                _depthOriginalEnabled = ReadDepthEnabled();
                _depthSaved = true;
            }
            WriteDepthEnabled(false);
        }

        private static void RestoreDepthOfFieldCore()
        {
            if (!_depthSaved || _depthSettings == null)
                return;

            WriteDepthEnabled(_depthOriginalEnabled);
            _depthSettings = null;
            _depthSaved = false;
        }

        private static void MaybeLogDebugSnapshot()
        {
            if (_lockOwner == null || Handles.Count == 0)
                return;

            int now = Environment.TickCount;
            int elapsed = unchecked(now - _lastSuppressLog);
            if (elapsed >= 0 && elapsed < 5000)
                return;
            _lastSuppressLog = now;

            Plugin.Log.LogInfo(
                "FollowerUI: owner=" + NameOf(_lockOwner)
                + " handles=" + Handles.Count
                + " split=" + SplitScreenFeature.IsSplitActive
                + " canvasLocalized=" + _canvasIsolationActive
                + " timeScale=" + Time.timeScale);
        }

        private static void LogOwnerWarning(string message)
        {
            int now = Environment.TickCount;
            int elapsed = unchecked(now - _lastOwnerWarnFrame);
            if (elapsed >= 0 && elapsed < 2000)
                return;
            _lastOwnerWarnFrame = now;
            Plugin.Log.LogWarning("FollowerUI: " + message);
        }

        private static void LogOwnerWarningIfNeeded(string message)
        {
            LogOwnerWarning(message);
        }
    }
}
