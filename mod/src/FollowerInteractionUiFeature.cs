using System;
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
        private static FieldInfo _containerField;
        private static FieldInfo _canvasField;
        private static FieldInfo _coopActive;
        private static FieldInfo _playerInstance;
        private static FieldInfo _interactionPlayer;
        private static Harmony _harmony;

        private static MonoBehaviour _instance;
        private static Transform _container;
        private static Vector3 _originalPosition;
        private static Vector3 _originalScale;
        private static bool _saved;
        private static bool _positioned;

        internal static void Install()
        {
            Active = false;
            Reason = null;
            _instance = null;
            _container = null;
            _saved = false;
            _positioned = false;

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
                    _playerInstance = AccessTools.Field(playerFarming, "Instance");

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
            if (!Active || !_positioned || _instance == null || _container == null)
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
                float margin = 48f;
                screen.x = Mathf.Clamp(screen.x, viewport.x + margin, viewport.xMax - margin);
                screen.y = Mathf.Clamp(screen.y + 90f, viewport.y + margin, viewport.yMax - margin);

                Canvas canvas = _canvasField == null
                    ? null
                    : _canvasField.GetValue(_instance) as Canvas;

                if (canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay)
                {
                    Camera uiCamera = canvas.worldCamera;
                    if (uiCamera != null)
                    {
                        float depth = Mathf.Max(1f, canvas.planeDistance);
                        _container.position = uiCamera.ScreenToWorldPoint(
                            new Vector3(screen.x, screen.y, depth));
                    }
                }
                else
                {
                    _container.position = new Vector3(screen.x, screen.y, 0f);
                }

                Vector3 scale = _originalScale * 0.62f;
                if (scale.sqrMagnitude > 0.0001f)
                    _container.localScale = scale;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("FollowerUI tick failed: " + e.Message);
                _positioned = false;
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
            return _coopActive != null
                   && _coopActive.GetValue(null) is bool
                   && (bool)_coopActive.GetValue(null);
        }
    }
}
