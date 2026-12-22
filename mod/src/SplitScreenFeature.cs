using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace RemotePlayEnhanced
{
    /// <summary>
    /// Milestone 4: dynamic split screen.
    ///
    /// The game keeps exactly one camera tagged MainCamera, which every
    /// Camera.main world/screen conversion depends on. We therefore leave the
    /// main camera in place and only change its viewport rect. Up to three
    /// additional untagged cameras render the other viewports.
    ///
    /// While split, the game's CameraFollowTarget is disabled and all cameras
    /// are driven from here. While merged, it is re-enabled and the original
    /// rect is restored, so vanilla camera behaviour is untouched.
    ///
    /// All game types are resolved by name; Unity types are referenced
    /// normally because UnityEngine.Modules supplies compile-time stubs.
    /// </summary>
    internal static class SplitScreenFeature
    {
        internal const string Id = "dynamic-split-screen";

        internal static bool Active { get; private set; }
        internal static bool IsSplitActive { get { return _splitActive; } }

        /// <summary>
        /// Set while a scripted sequence wants the whole screen and a camera the
        /// game itself drives (the land unlock). Holding the merge stops the
        /// director from re-splitting mid-cinematic, and Merge() tears down any
        /// live clones so they cannot follow the other players into it.
        /// </summary>
        internal static bool CinematicHold { get; set; }
        internal static bool IsGameMenu
        {
            get
            {
                try
                {
                    return _inMenuField != null
                           && _inMenuField.GetValue(null) is bool
                           && (bool)_inMenuField.GetValue(null);
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }
        internal static string Reason { get; private set; }

        private static FieldInfo _playersField;
        private static FieldInfo _cameraFollowInstance;
        private static FieldInfo _inConversationField;
        private static FieldInfo _inMenuField;
        private static MethodInfo _forceSnapTo;

        private static readonly List<Camera> Clones = new List<Camera>();
        private static Camera _main;
        private static Behaviour _cameraFollow;
        private static bool _cameraFollowWasEnabled;
        private static Rect _originalRect = new Rect(0f, 0f, 1f, 1f);
        private static bool _hasOriginalRect;
        private static bool _splitActive;
        private static bool _warnedNoCamera;

        /// <summary>
        /// Player-local UI canvases live on this layer while split. Only the
        /// owning player's camera renders it; all other viewports exclude it.
        /// </summary>
        private static Component _localUiPlayer;
        private static int _baseCullingMask;
        private static bool _hasBaseCullingMask;
        private static bool _uiIsolationApplied;

        private static Vector3 _cameraOffset;
        private static Vector3 _lastGoodCameraOffset;
        private static bool _hasLastGoodCameraOffset;
        private static float _singlePlayerSize;
        private static float _transitionSeconds = 0.25f;
        private static SplitScreenMath.Mode _mode = SplitScreenMath.Mode.Merged;
        private static float _timeInMode;
        private static float _lastSpreadLog;
        private static float _lastMergeLog;
        private static float _lastCameraDebug;
        private static FieldInfo _bossHudInstance;
        private static Type[] _bossAreaTypes;
        private static int _lastBossCheck;
        private static bool _bossArea;
        private static bool _bossLogged;
        private static bool _cinematicLogged;
        private static MethodInfo _getActiveScene;
        private static PropertyInfo _sceneHandleProperty;
        private static int _bossScene = int.MinValue;
        private static int _lastBossScan;

        /// <summary>Fallback scan rate when the scene API is unavailable.</summary>
        private const int BossScanFallbackMs = 10000;

        private static readonly List<SplitScreenMath.Vec2> Positions = new List<SplitScreenMath.Vec2>(4);
        private static readonly List<int> PositionPlayers = new List<int>(4);
        private static SplitScreenMath.Vec2[] _positionsArray = new SplitScreenMath.Vec2[0];
        private static SplitScreenMath.Plan _lastPlan;
        private static bool _hasPlan;

        private static int _frustumCacheFrame = -1000;
        private static readonly List<Plane[]> _frustumCache = new List<Plane[]>(4);

        internal static void Install(bool cotlmpPresent)
        {
            Active = false;
            Reason = null;

            if (cotlmpPresent)
            {
                Reason = "COTLMP installed; split screen disabled";
                return;
            }

            if (Plugin.Settings != null && !Plugin.Settings.EnableSplitScreen.Value)
            {
                Reason = "disabled in config";
                return;
            }

            try
            {
                Type playerFarming = AccessTools.TypeByName("PlayerFarming");
                if (playerFarming == null)
                {
                    Reason = "PlayerFarming type not found";
                    return;
                }

                _playersField = AccessTools.Field(playerFarming, "players");
                if (_playersField == null)
                {
                    Reason = "PlayerFarming.players not found";
                    return;
                }

                Type cameraFollow = AccessTools.TypeByName("CameraFollowTarget");
                if (cameraFollow != null)
                {
                    _cameraFollowInstance = AccessTools.Field(cameraFollow, "Instance");
                    _inConversationField = AccessTools.Field(cameraFollow, "IN_CONVERSATION");
                    _forceSnapTo = AccessTools.Method(cameraFollow, "ForceSnapTo");
                }

                Type bossHud = AccessTools.TypeByName("UIBossHUD");
                if (bossHud != null)
                    _bossHudInstance = AccessTools.Field(bossHud, "Instance");

                // Boss rooms are their own scenes, so the type scan below runs
                // once per scene instead of once per second. The scene handle is
                // resolved by name because the compile-time UnityEngine stubs do
                // not ship the SceneManagement module.
                Type sceneManager = AccessTools.TypeByName(
                    "UnityEngine.SceneManagement.SceneManager");
                if (sceneManager != null)
                {
                    _getActiveScene = AccessTools.Method(sceneManager, "GetActiveScene");
                    if (_getActiveScene != null)
                        _sceneHandleProperty = AccessTools.Property(
                            _getActiveScene.ReturnType, "handle");
                }

                string[] bossTypeNames =
                {
                    "MiniBossManager", "OtherMinibossManager", "BasicBossIntro",
                    "FinalBossIntroManager", "BossIntro", "DeathCatRoomManager",
                    "WolfBossPreRoomManager", "YngyaRoomManager"
                };
                var bossTypes = new System.Collections.Generic.List<Type>();
                for (int i = 0; i < bossTypeNames.Length; i++)
                {
                    Type bossType = AccessTools.TypeByName(bossTypeNames[i]);
                    if (bossType != null)
                        bossTypes.Add(bossType);
                }
                _bossAreaTypes = bossTypes.ToArray();

                Type gameManager = AccessTools.TypeByName("GameManager");
                if (gameManager != null)
                    _inMenuField = AccessTools.Field(gameManager, "InMenu");

                Active = true;
                Reason = cameraFollow == null
                    ? "CameraFollowTarget not found; split disabled"
                    : "camera director ready";

                if (cameraFollow == null)
                    Active = false;
            }
            catch (Exception e)
            {
                Active = false;
                Reason = "reflection failed: " + e.GetType().Name + ": " + e.Message;
                Plugin.Log.LogWarning("SplitScreen: " + Reason);
            }
        }

        /// <summary>
        /// Called from Plugin.LateUpdate, after gameplay movement and after the
        /// game's own camera logic would have run.
        /// </summary>
        internal static void Tick(ModConfig settings, float deltaTime)
        {
            if (!Active || settings == null)
                return;

            _transitionSeconds = Mathf.Max(0.05f, settings.CameraTransitionMs.Value / 1000f);

            if (!settings.EnableSplitScreen.Value)
            {
                Merge();
                return;
            }

            Camera main = Camera.main;
            if (main == null)
            {
                Merge();
                if (!_warnedNoCamera)
                {
                    _warnedNoCamera = true;
                    Plugin.Log.LogWarning("SplitScreen: no MainCamera yet; staying merged.");
                }
                return;
            }
            _warnedNoCamera = false;

            if (_main != main)
            {
                ForgetCameraState();
                _main = main;
                _baseCullingMask = main.cullingMask;
                _hasBaseCullingMask = true;
            }
            else if (!_splitActive && !_uiIsolationApplied)
            {
                // Keep the unisolated camera mask current while merged; the game
                // may change it for cutscenes or scene transitions.
                _baseCullingMask = main.cullingMask;
                _hasBaseCullingMask = true;
            }

            ReadPositions(_playersField.GetValue(null) as IList);
            // AllPositions/AllPlayersVisible used to read this array before the
            // split branch populated it, so the first merge check saw stale data
            // and could enter split only to merge again on the same frame.
            CopyPositions();

            if (IsBossArea())
            {
                _bossLogged = true;
                Merge();
                return;
            }
            if (_bossLogged)
            {
                _bossLogged = false;
                Plugin.Log.LogInfo("SplitScreen: left boss area; split enabled.");
            }

            if (CinematicHold)
            {
                if (!_cinematicLogged)
                {
                    _cinematicLogged = true;
                    Plugin.Log.LogInfo("SplitScreen: cinematic hold; staying merged.");
                }
                Merge();
                return;
            }
            if (_cinematicLogged)
            {
                _cinematicLogged = false;
                Plugin.Log.LogInfo("SplitScreen: cinematic hold released; split enabled.");
            }

            if (Positions.Count < 2)
            {
                if (Positions.Count == 1)
                    _singlePlayerSize = main.orthographicSize;
                LogMergeReason("only " + Positions.Count + " positioned players");
                Merge();
                return;
            }

            // Unowned full-screen UIMenuBase menus still take the whole screen.
            // Player-owned menus (upgrade tree, cooking, wheel, ...) are localised
            // to their owner's pane and keep the split alive.
            if (FollowerInteractionUiFeature.HasBlockingGlobalMenu())
            {
                LogMergeReason("global menu open");
                Merge();
                return;
            }

            // A local follower summary is not a global pause; keep split view
            // alive while one player is reading it.
            bool conversation = IsConversation();
            bool noFreeze = DialogueNoFreezeFeature.Active
                            && (settings.EnableDialogueFree == null
                                || settings.EnableDialogueFree.Value);
            bool localConversation = FollowerInteractionUiFeature.SummaryOpen
                                     || (conversation
                                         && noFreeze
                                         && DialogueNoFreezeFeature.IsCoopActive
                                         && !DialogueNoFreezeFeature.Scripted);
            if (conversation)
            {
                if (!localConversation)
                {
                    Merge();
                    return;
                }
            }
            else if (IsInMenu() && !FollowerInteractionUiFeature.HasActiveLocalMenu())
            {
                Merge();
                return;
            }

            if (_splitActive)
                EnsureCameraFollowDisabled();
            else
            {
                // Keep the saved rect current while merged (letterboxing and
                // scripted camera changes can alter it between splits).
                _originalRect = main.rect;
                _hasOriginalRect = true;
                CaptureGoodCameraOffset(main);

                // Common case: everyone is together. Skip the allocator.
                float splitThreshold = Mathf.Max(
                    settings.MergeDistance.Value + 0.01f, settings.SplitDistance.Value);
                if (localConversation)
                {
                    // A local dialogue/wheel shrinks the useful range around the
                    // player who owns it; use the same split radius as Solve so
                    // the fast path cannot disagree with the planner.
                    float dialogueRange = Mathf.Max(2f, main.orthographicSize * 0.35f);
                    splitThreshold = Mathf.Min(splitThreshold, dialogueRange);
                }

                float spread = CurrentSpread();
                if (_mode == SplitScreenMath.Mode.Merged
                    && spread < splitThreshold)
                {
                    if (Positions.Count >= 2
                        && Time.realtimeSinceStartup - _lastSpreadLog > 5f)
                    {
                        _lastSpreadLog = Time.realtimeSinceStartup;
                        Plugin.Log.LogInfo(
                            "SplitScreen: merged at spread " + spread.ToString("F1")
                            + " (split at " + splitThreshold.ToString("F1") + ")");
                    }
                    return;
                }
            }

            if (!_splitActive)
                BeginSplit(main);

            SplitScreenMath.Config config = BuildConfig(main, settings);
            config.ForceSplit = false;
            if (localConversation)
            {
                // Conversation zoom shrinks the visible area. Keep the other
                // player only within a small radius of the talker before
                // splitting, and use that same smaller range for hysteresis.
                float dialogueRange = Mathf.Max(2f, main.orthographicSize * 0.35f);
                config.MergeDistance = Mathf.Min(
                    config.MergeDistance, dialogueRange * 0.5f);
                config.SplitDistance = Mathf.Min(
                    config.SplitDistance, dialogueRange);
            }
            SplitScreenMath.Plan plan = SplitScreenMath.Solve(
                _positionsArray, _mode, _timeInMode, config);

            _lastPlan = plan;
            _hasPlan = true;
            Apply(plan, main, deltaTime);

            if (plan.Mode == _mode)
            {
                _timeInMode += Mathf.Max(0f, deltaTime);
            }
            else
            {
                _mode = plan.Mode;
                _timeInMode = 0f;
            }
        }

        internal static void Shutdown()
        {
            Merge();
            DestroyClones();
            _main = null;
            Active = false;
        }

        /// <summary>
        /// Marks which player owns the currently localised UI canvas. While
        /// split, that player's camera is the only one allowed to render
        /// <see cref="FollowerInteractionUiFeature.PlayerUiLayer"/>.
        /// </summary>
        internal static void SetLocalUiOwner(Component player)
        {
            if (ReferenceEquals(_localUiPlayer, player))
                return;

            _localUiPlayer = player;
            if (_splitActive && _main != null)
                ApplyCullingMasks();
        }

        private static void ReadPositions(IList players)
        {
            Positions.Clear();
            PositionPlayers.Clear();
            if (players == null)
                return;

            for (int i = 0; i < players.Count && Positions.Count < 4; i++)
            {
                Component player = players[i] as Component;
                if (player == null)
                    continue;
                // Keep the player who owns an open local UI in the layout even
                // if the game temporarily deactivates their object. Removed or
                // disconnected guests are skipped so they cannot create a
                // phantom split pane.
                if (!player.gameObject.activeInHierarchy
                    && !FollowerInteractionUiFeature.IsActiveOwner(player))
                    continue;

                Vector3 position = player.transform.position;
                Positions.Add(new SplitScreenMath.Vec2(position.x, position.y));
                PositionPlayers.Add(i);
            }
        }

        /// <summary>
        /// Camera whose viewport contains this player, or the main camera while
        /// merged. Used to place per-player UI inside the right split pane.
        /// </summary>
        internal static Camera CameraForPlayer(Component player)
        {
            if (player == null || _main == null || !_splitActive || !_hasPlan)
                return _main;

            IList players = _playersField == null
                ? null
                : _playersField.GetValue(null) as IList;
            if (players == null)
                return _main;

            int playerIndex = -1;
            for (int i = 0; i < players.Count; i++)
            {
                if (ReferenceEquals(players[i], player))
                {
                    playerIndex = i;
                    break;
                }
            }

            if (playerIndex < 0)
                return _main;

            int positionIndex = PositionPlayers.IndexOf(playerIndex);
            if (positionIndex < 0
                || _lastPlan.PlayerViewport == null
                || positionIndex >= _lastPlan.PlayerViewport.Length)
                return _main;

            int viewport = _lastPlan.PlayerViewport[positionIndex];
            if (viewport <= 0)
                return _main;

            int cloneIndex = viewport - 1;
            if (cloneIndex < Clones.Count && Clones[cloneIndex] != null)
                return Clones[cloneIndex];

            return _main;
        }

        /// <summary>
        /// True when a world point is visible in at least one active split pane.
        /// Used by interaction checks that used to test the host camera only.
        /// </summary>
        internal static bool IsWorldPointVisibleInAnyView(
            Vector3 world,
            out Vector3 screenPoint,
            Component preferredPlayer = null)
        {
            screenPoint = Vector3.zero;
            if (_main == null)
                return false;

            Camera preferred = preferredPlayer == null
                ? _main
                : CameraForPlayer(preferredPlayer);
            if (preferred == null)
                preferred = _main;

            Vector3 first = preferred.WorldToScreenPoint(world);
            screenPoint = first;
            if (IsOnScreen(first))
                return true;

            if (!ReferenceEquals(preferred, _main))
            {
                Vector3 mainPoint = _main.WorldToScreenPoint(world);
                if (IsOnScreen(mainPoint))
                {
                    screenPoint = mainPoint;
                    return true;
                }
            }

            for (int i = 0; i < Clones.Count; i++)
            {
                Camera clone = Clones[i];
                if (clone == null || ReferenceEquals(clone, preferred))
                    continue;

                Vector3 clonePoint = clone.WorldToScreenPoint(world);
                if (IsOnScreen(clonePoint))
                {
                    screenPoint = clonePoint;
                    return true;
                }
            }

            return false;
        }

        private static bool IsOnScreen(Vector3 point)
        {
            return point.z > 0f
                   && point.x > 0f && point.x < Screen.width
                   && point.y > 0f && point.y < Screen.height - 50f;
        }

        /// <summary>
        /// True when a renderer's bounds fall inside at least one active split
        /// pane camera. The game's Spine LOD manager tests bounds only against
        /// Camera.main, which hides and freezes animations in the other panes.
        /// </summary>
        internal static bool IsWorldBoundsVisibleInAnyPane(Bounds bounds)
        {
            if (!Active || !_splitActive)
                return true;
            if (_main == null)
                return false;

            if (Time.frameCount != _frustumCacheFrame)
            {
                _frustumCacheFrame = Time.frameCount;
                _frustumCache.Clear();
                if (_main != null && _main.enabled)
                    _frustumCache.Add(GeometryUtility.CalculateFrustumPlanes(_main));
                for (int i = 0; i < Clones.Count; i++)
                {
                    Camera clone = Clones[i];
                    if (clone != null && clone.enabled && clone.gameObject.activeInHierarchy)
                        _frustumCache.Add(GeometryUtility.CalculateFrustumPlanes(clone));
                }
            }

            Bounds expanded = bounds;
            expanded.Expand(1.5f);
            for (int i = 0; i < _frustumCache.Count; i++)
            {
                Plane[] planes = _frustumCache[i];
                if (planes != null && GeometryUtility.TestPlanesAABB(planes, expanded))
                    return true;
            }
            return false;
        }

        internal static float NearestActiveCameraHorizontalDistance(float worldX)
        {
            float best = float.MaxValue;
            if (_main != null && _main.enabled)
                best = Mathf.Abs(_main.transform.position.x - worldX);
            for (int i = 0; i < Clones.Count; i++)
            {
                Camera clone = Clones[i];
                if (clone == null || !clone.enabled || !clone.gameObject.activeInHierarchy)
                    continue;
                float distance = Mathf.Abs(clone.transform.position.x - worldX);
                if (distance < best)
                    best = distance;
            }
            return best == float.MaxValue ? 0f : best;
        }

        private static void CopyPositions()
        {
            if (_positionsArray.Length != Positions.Count)
                _positionsArray = new SplitScreenMath.Vec2[Positions.Count];

            for (int i = 0; i < Positions.Count; i++)
                _positionsArray[i] = Positions[i];
        }

        private static float CurrentSpread()
        {
            float best = 0f;
            for (int i = 0; i < Positions.Count; i++)
            {
                for (int j = i + 1; j < Positions.Count; j++)
                {
                    float dx = Positions[i].X - Positions[j].X;
                    float dy = Positions[i].Y - Positions[j].Y;
                    float distance = Mathf.Sqrt(dx * dx + dy * dy);
                    if (distance > best)
                        best = distance;
                }
            }
            return best;
        }

        private static void EnsureCameraFollowDisabled()
        {
            if (_cameraFollow == null && _cameraFollowInstance != null)
            {
                _cameraFollow = _cameraFollowInstance.GetValue(null) as Behaviour;
                if (_cameraFollow != null)
                    _cameraFollowWasEnabled = _cameraFollow.enabled;
            }

            // The game can re-enable the follower. Keep it off for every split
            // frame; otherwise it pans the shared camera between both players.
            if (_cameraFollow != null && _cameraFollow.enabled)
                _cameraFollow.enabled = false;
        }

        private static SplitScreenMath.Config BuildConfig(Camera main, ModConfig settings)
        {
            float baseline = _singlePlayerSize > 0.1f
                ? _singlePlayerSize
                : Mathf.Max(4f, main.orthographicSize * 0.75f);

            float merge = settings.MergeDistance.Value;
            float split = Mathf.Max(merge + 0.01f, settings.SplitDistance.Value);

            Rect baseRect = _hasOriginalRect ? _originalRect : new Rect(0f, 0f, 1f, 1f);
            float baseAspect = (baseRect.width * Screen.width)
                               / Mathf.Max(1f, baseRect.height * Screen.height);

            return new SplitScreenMath.Config
            {
                MergeDistance = merge,
                SplitDistance = split,
                Padding = Mathf.Max(0f, settings.CameraPadding.Value),
                MinSize = Mathf.Max(1f, baseline),
                MaxSize = Mathf.Max(baseline, settings.MaxSplitSize.Value),
                ScreenAspect = Mathf.Max(0.1f, baseAspect),
                DwellSeconds = Mathf.Max(0f, settings.CameraStateDwellMs.Value / 1000f)
            };
        }

        private static bool IsBossArea()
        {
            try
            {
                // The boss HUD is a cheap reflection read and covers the fight
                // itself, including a boss that spawns without a scene change.
                if (_bossHudInstance != null)
                {
                    object hud = _bossHudInstance.GetValue(null);
                    if (hud is Component hudComponent
                        && hudComponent != null
                        && hudComponent.gameObject.activeInHierarchy)
                        return true;
                }

                int now = Environment.TickCount;
                int elapsed = unchecked(now - _lastBossCheck);
                if (elapsed >= 0 && elapsed < 1000)
                    return _bossArea;
                _lastBossCheck = now;

                // The type scan is a full scene traversal per type, so it only
                // runs when the scene changed. Boss rooms are separate scenes.
                int scene = ActiveSceneHandle();
                if (scene != int.MinValue)
                {
                    if (scene == _bossScene)
                        return _bossArea;
                    _bossScene = scene;
                }
                else
                {
                    // No scene API: keep the fallback, but at a tenth of the rate.
                    int sinceScan = unchecked(now - _lastBossScan);
                    if (sinceScan >= 0 && sinceScan < BossScanFallbackMs)
                        return _bossArea;
                }

                _lastBossScan = now;
                _bossArea = HasBossManager();
                return _bossArea;
            }
            catch (Exception)
            {
                // If detection fails, keep normal split behavior.
            }

            return _bossArea;
        }

        private static bool HasBossManager()
        {
            if (_bossAreaTypes == null)
                return false;

            for (int i = 0; i < _bossAreaTypes.Length; i++)
            {
                Type type = _bossAreaTypes[i];
                if (type == null)
                    continue;
                if (UnityEngine.Object.FindObjectOfType(type) != null)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Handle of the active scene, or int.MinValue when the API is missing.
        /// Reflection keeps the mod compiling without the SceneManagement stubs.
        /// </summary>
        private static int ActiveSceneHandle()
        {
            if (_getActiveScene == null || _sceneHandleProperty == null)
                return int.MinValue;

            try
            {
                object scene = _getActiveScene.Invoke(null, null);
                object handle = _sceneHandleProperty.GetValue(scene, null);
                return handle is int ? (int)handle : int.MinValue;
            }
            catch (Exception)
            {
                return int.MinValue;
            }
        }

        private static bool AllPlayersVisible(Camera camera, float margin)
        {
            if (camera == null)
                return false;

            for (int i = 0; i < _positionsArray.Length; i++)
            {
                Vector3 viewport = camera.WorldToViewportPoint(
                    new Vector3(_positionsArray[i].X, _positionsArray[i].Y, 0f));
                if (viewport.z < 0f
                    || viewport.x < margin || viewport.x > 1f - margin
                    || viewport.y < margin || viewport.y > 1f - margin)
                    return false;
            }

            return true;
        }

        private static void BeginSplit(Camera main)
        {
            if (!_hasOriginalRect)
            {
                _originalRect = main.rect;
                _hasOriginalRect = true;
            }

            Vector3 centre = AveragePosition();
            Vector3 delta = main.transform.position
                            - new Vector3(centre.x, centre.y, 0f);

            // A conversation/cutscene can move the single main camera far away
            // or zoom it in while split view is merged. Reusing that displaced
            // transform as the split-camera offset would put every pane far
            // from the players, so prefer the last clean gameplay framing.
            bool suspicious = delta.z > -6f || Mathf.Abs(delta.y) > 14f;
            bool shifted = _hasLastGoodCameraOffset
                           && Mathf.Abs(delta.y - _lastGoodCameraOffset.y) > 3.5f;
            if (_hasLastGoodCameraOffset
                && (suspicious || shifted || IsConversation()
                    || FollowerInteractionUiFeature.SummaryOpen))
            {
                delta = _lastGoodCameraOffset;
            }
            else if (!_hasLastGoodCameraOffset && suspicious)
            {
                delta = new Vector3(0f, -8.5f, -10f);
            }

            if (FollowerInteractionUiFeature.SummaryOpen)
            {
                // During dialogue remove the horizontal conversation offset,
                // but preserve the camera's vertical framing offset. Removing
                // both axes put the camera above the player.
                _cameraOffset = new Vector3(0f, delta.y, delta.z);
            }
            else
            {
                _cameraOffset = delta;
            }
            if (_cameraOffset.sqrMagnitude < 0.01f)
                _cameraOffset = new Vector3(0f, 0f, -10f);

            _cameraFollow = _cameraFollowInstance == null
                ? null
                : _cameraFollowInstance.GetValue(null) as Behaviour;

            if (_cameraFollow != null)
            {
                _cameraFollowWasEnabled = _cameraFollow.enabled;
                _cameraFollow.enabled = false;
            }

            _splitActive = true;
            _mode = SplitScreenMath.Mode.Merged;
            _timeInMode = 0f;
            Plugin.Log.LogInfo("SplitScreen: entering split mode at spread " + CurrentSpread().ToString("F1") + ".");
        }

        private static void Apply(SplitScreenMath.Plan plan, Camera main, float deltaTime)
        {
            int viewportCount = plan.Viewports.Length;
            float blend = 1f - Mathf.Exp(-deltaTime * (3f / Mathf.Max(0.05f, _transitionSeconds)));

            for (int i = 0; i < viewportCount; i++)
            {
                Camera camera = i == 0 ? main : EnsureClone(i - 1, main);
                if (camera == null)
                    continue;

                bool wasEnabled = camera.enabled;
                if (i > 0)
                {
                    camera.transform.rotation = main.transform.rotation;
                    camera.clearFlags = main.clearFlags;
                    camera.backgroundColor = main.backgroundColor;
                    camera.depth = main.depth + 0.1f * i;
                }

                if (i > 0 && !wasEnabled)
                {
                    // Start a fresh clone at its target rect instead of
                    // interpolating from the 0.001 placeholder. This avoids a
                    // one-frame sliver viewport when a third/fourth pane opens.
                    Snap(camera, plan, i);
                }

                Drive(camera, plan, i, blend);
            }

            for (int i = viewportCount - 1; i < Clones.Count; i++)
            {
                if (Clones[i] != null)
                    Clones[i].enabled = false;
            }

            ApplyCullingMasks();

            // The math asks for a merged view: keep driving the main camera
            // until its rect is full again, then hand control back to the game.
            if (plan.Mode == SplitScreenMath.Mode.Merged
                && viewportCount == 1
                && RectClose(main.rect, ToScreenRect(plan.Viewports[0]), 0.01f))
            {
                Merge();
            }
        }

        private static void Snap(Camera camera, SplitScreenMath.Plan plan, int viewport)
        {
            if (camera == null)
                return;

            camera.enabled = true;
            camera.rect = ToScreenRect(plan.Viewports[viewport]);
            camera.orthographicSize = plan.Sizes[viewport];
            camera.transform.position =
                new Vector3(plan.Centers[viewport].X, plan.Centers[viewport].Y, 0f)
                + _cameraOffset;
        }

        private static void Drive(Camera camera, SplitScreenMath.Plan plan, int viewport, float blend)
        {
            camera.enabled = true;
            camera.rect = BlendRect(camera.rect, ToScreenRect(plan.Viewports[viewport]), blend);
            camera.orthographicSize = Mathf.Lerp(
                camera.orthographicSize, plan.Sizes[viewport], blend);

            Vector3 target = new Vector3(plan.Centers[viewport].X, plan.Centers[viewport].Y, 0f)
                             + _cameraOffset;
            camera.transform.position = Vector3.Lerp(camera.transform.position, target, blend);

            if (Time.realtimeSinceStartup - _lastCameraDebug > 2f)
            {
                _lastCameraDebug = Time.realtimeSinceStartup;
                Plugin.Log.LogInfo(
                    "SplitScreen debug: cam=" + camera.transform.position.ToString("F2")
                    + " center=" + plan.Centers[viewport].X.ToString("F2") + ","
                    + plan.Centers[viewport].Y.ToString("F2")
                    + " offset=" + _cameraOffset.ToString("F2")
                    + " size=" + camera.orthographicSize.ToString("F2")
                    + " rect=" + camera.rect.ToString("F3"));
            }
        }

        private static Camera EnsureClone(int index, Camera main)
        {
            while (Clones.Count <= index)
                Clones.Add(null);

            if (Clones[index] == null)
                Clones[index] = CreateClone(main);

            return Clones[index];
        }

        private static Camera CreateClone(Camera main)
        {
            var gameObject = new GameObject("RemotePlayEnhanced Split Camera " + (Clones.Count + 1));
            gameObject.tag = "Untagged";

            var camera = gameObject.AddComponent<Camera>();
            camera.CopyFrom(main);
            camera.targetTexture = null;
            camera.depth = main.depth + 0.1f * (Clones.Count + 1);
            camera.rect = new Rect(0f, 0f, 0.001f, 0.001f);
            camera.transform.position = main.transform.position;
            camera.transform.rotation = main.transform.rotation;
            if (_hasBaseCullingMask)
                camera.cullingMask = _baseCullingMask;
            camera.enabled = false;
            return camera;
        }

        /// <summary>
        /// Only the owning player's camera may see the localised UI layer.
        /// Every other viewport excludes it so a dialogue that belongs to one
        /// player never bleeds into another player's screen.
        /// </summary>
        private static void ApplyCullingMasks()
        {
            if (_main == null)
                return;

            bool isolate = _localUiPlayer != null && _hasBaseCullingMask;
            Camera ownerCamera = null;
            if (isolate)
            {
                ownerCamera = CameraForPlayer(_localUiPlayer);
                if (ownerCamera == null)
                    ownerCamera = _main;
            }

            int mainMask = MaskForCamera(_main, ownerCamera, isolate);
            if (_main.cullingMask != mainMask)
                _main.cullingMask = mainMask;

            for (int i = 0; i < Clones.Count; i++)
            {
                Camera clone = Clones[i];
                if (clone == null)
                    continue;
                int mask = MaskForCamera(clone, ownerCamera, isolate);
                if (clone.cullingMask != mask)
                    clone.cullingMask = mask;
            }

            _uiIsolationApplied = isolate;
        }

        private static int MaskForCamera(
            Camera camera,
            Camera ownerCamera,
            bool isolate)
        {
            int mask = _hasBaseCullingMask
                ? _baseCullingMask
                : (camera == null ? -1 : camera.cullingMask);
            if (!isolate)
                return mask;

            int bit = 1 << FollowerInteractionUiFeature.PlayerUiLayer;
            if (camera != null && ReferenceEquals(camera, ownerCamera))
                return mask | bit;
            return mask & ~bit;
        }

        private static void LogMergeReason(string reason)
        {
            if (!FollowerInteractionUiFeature.SummaryOpen
                && !DialogueNoFreezeFeature.IsCoopActive)
                return;

            float now = Time.realtimeSinceStartup;
            if (now - _lastMergeLog < 1f)
                return;
            _lastMergeLog = now;

            Plugin.Log.LogInfo("SplitScreen: merge reason: " + reason + ".");
        }

        private static void Merge()
        {
            if (!_splitActive)
            {
                _mode = SplitScreenMath.Mode.Merged;
                if (_main != null && _hasBaseCullingMask && _uiIsolationApplied)
                {
                    _main.cullingMask = _baseCullingMask;
                    _uiIsolationApplied = false;
                }
                return;
            }

            for (int i = 0; i < Clones.Count; i++)
            {
                if (Clones[i] != null)
                    Clones[i].enabled = false;
            }

            if (_main != null && _hasOriginalRect)
                _main.rect = _originalRect;

            if (_main != null && _hasBaseCullingMask)
                _main.cullingMask = _baseCullingMask;
            _uiIsolationApplied = false;

            // Hand the current position to the game's follower before it takes
            // over, so re-enabling does not snap the camera.
            if (_cameraFollow != null && _forceSnapTo != null && _main != null)
            {
                try
                {
                    _forceSnapTo.Invoke(_cameraFollow, new object[] { _main.transform.position });
                }
                catch (Exception)
                {
                    // A missing/renamed ForceSnapTo only costs a camera jump.
                }
            }

            if (_cameraFollow != null)
                _cameraFollow.enabled = _cameraFollowWasEnabled;

            _splitActive = false;
            _mode = SplitScreenMath.Mode.Merged;
            _timeInMode = 0f;
            Plugin.Log.LogInfo("SplitScreen: merged.");
        }

        private static void ForgetCameraState()
        {
            Merge();
            DestroyClones();
            _hasOriginalRect = false;
            _originalRect = new Rect(0f, 0f, 1f, 1f);
            _cameraFollow = null;
            _singlePlayerSize = 0f;
            _splitActive = false;
            _mode = SplitScreenMath.Mode.Merged;
            _timeInMode = 0f;
            _localUiPlayer = null;
            _hasBaseCullingMask = false;
            _uiIsolationApplied = false;
            _hasLastGoodCameraOffset = false;
            _lastGoodCameraOffset = Vector3.zero;
        }

        private static void CaptureGoodCameraOffset(Camera main)
        {
            if (main == null || _splitActive)
                return;
            if (IsConversation() || FollowerInteractionUiFeature.SummaryOpen)
                return;

            Vector3 centre = AveragePosition();
            Vector3 delta = main.transform.position
                            - new Vector3(centre.x, centre.y, 0f);

            // Normal gameplay cameras sit around z = -10 with a modest
            // vertical offset. Anything closer or wildly displaced is a
            // conversation/cutscene framing and must not become the baseline.
            if (delta.z > -6f || Mathf.Abs(delta.y) > 14f)
                return;

            _lastGoodCameraOffset = delta;
            _hasLastGoodCameraOffset = true;
        }

        private static void DestroyClones()
        {
            for (int i = 0; i < Clones.Count; i++)
            {
                if (Clones[i] != null)
                    UnityEngine.Object.Destroy(Clones[i].gameObject);
            }
            Clones.Clear();
        }

        private static Vector3 AveragePosition()
        {
            if (Positions.Count == 0)
                return Vector3.zero;

            float x = 0f, y = 0f;
            for (int i = 0; i < Positions.Count; i++)
            {
                x += Positions[i].X;
                y += Positions[i].Y;
            }
            return new Vector3(x / Positions.Count, y / Positions.Count, 0f);
        }

        private static bool IsConversation()
        {
            if (_inConversationField == null || _cameraFollowInstance == null)
                return false;

            object instance = _cameraFollowInstance.GetValue(null);
            if (instance == null)
                return false;

            object value = _inConversationField.GetValue(instance);
            return value is bool && (bool)value;
        }

        private static bool IsInMenu()
        {
            if (_inMenuField == null)
                return false;
            object value = _inMenuField.GetValue(null);
            return value is bool && (bool)value;
        }

        private static Rect ToScreenRect(SplitScreenMath.Viewport viewport)
        {
            Rect baseRect = _hasOriginalRect ? _originalRect : new Rect(0f, 0f, 1f, 1f);
            return new Rect(
                baseRect.x + viewport.X * baseRect.width,
                baseRect.y + viewport.Y * baseRect.height,
                viewport.W * baseRect.width,
                viewport.H * baseRect.height);
        }

        private static Rect BlendRect(Rect from, Rect to, float blend)
        {
            return new Rect(
                Mathf.Lerp(from.x, to.x, blend),
                Mathf.Lerp(from.y, to.y, blend),
                Mathf.Lerp(from.width, to.width, blend),
                Mathf.Lerp(from.height, to.height, blend));
        }

        private static bool RectClose(Rect a, Rect b, float epsilon)
        {
            return Mathf.Abs(a.x - b.x) <= epsilon
                   && Mathf.Abs(a.y - b.y) <= epsilon
                   && Mathf.Abs(a.width - b.width) <= epsilon
                   && Mathf.Abs(a.height - b.height) <= epsilon;
        }
    }
}
