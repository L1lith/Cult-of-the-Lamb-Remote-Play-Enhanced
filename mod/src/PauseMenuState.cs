using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace RemotePlayEnhanced
{
    /// <summary>
    /// Keeps the players still while the escape/pause menu is up.
    ///
    /// Vanilla relies on its own input gating for that, which the co-op patches
    /// work around in several places (dialogue no-freeze, the local follower UI,
    /// the forced time scale). The result in co-op is that a guest can keep
    /// walking behind the pause menu. This feature makes it explicit: while the
    /// pause menu instance is active, `PlayerFarming.Update` is skipped for every
    /// player, and the follower-UI patch is told not to force `Time.timeScale`
    /// back to 1.
    ///
    /// The state is read from the live instance every call, never from a flag, so
    /// a menu that was destroyed or hidden by another path cannot leave the
    /// players frozen.
    /// </summary>
    internal static class PauseMenuState
    {
        internal const string Id = "pause-holds-players";

        internal static bool Active { get; private set; }
        internal static string Reason { get; private set; }

        /// <summary>True while the pause menu exists and its GameObject is active.</summary>
        internal static bool IsOpen
        {
            get { return _menu != null && _menu.gameObject.activeInHierarchy; }
        }

        private static Harmony _harmony;
        private static Component _menu;
        private static Type _menuType;
        private static bool _timeHeld;
        private static float _savedTimeScale = 1f;
        private static int _lastHoldLog;
        private static int _playerSkips;
        private static int _patchFailures;
        private static MethodInfo _setStateForAllPlayers;
        private static bool _playersFrozen;
        private static FieldInfo _playersField;
        private static PropertyInfo _controllerProperty;
        private static Type _rigidbodyType;
        private static FieldInfo _speedField;
        private static FieldInfo _xDirField;
        private static FieldInfo _yDirField;
        private static FieldInfo _forceDirField;
        private static readonly System.Collections.Generic.List<Transform> HeldTransforms =
            new System.Collections.Generic.List<Transform>(8);
        private static readonly System.Collections.Generic.List<Vector3> HeldPositions =
            new System.Collections.Generic.List<Vector3>(8);
        private static int _motionHits;
        private static float _openedAt;

        internal static void Install()
        {
            Active = false;
            Reason = null;
            _menu = null;
            _patchFailures = 0;

            try
            {
                _menuType = AccessTools.TypeByName("Lamb.UI.PauseMenu.UIPauseMenuController");
                if (_menuType == null)
                {
                    Reason = "UIPauseMenuController not found";
                    return;
                }

                Type playerFarming = AccessTools.TypeByName("PlayerFarming");
                MethodInfo update = playerFarming == null
                    ? null
                    : AccessTools.Method(playerFarming, "Update");

                // PlayerFarming.Update does not move anybody: walking, dodging and
                // lunging live in PlayerController, and the interact button is
                // polled by Interactor. All three read gameplay input themselves,
                // so all three have to stand still.
                Type controller = AccessTools.TypeByName("PlayerController");
                MethodInfo controllerUpdate = controller == null
                    ? null
                    : AccessTools.Method(controller, "Update");

                Type interactor = AccessTools.TypeByName("Interactor");
                MethodInfo interactorUpdate = interactor == null
                    ? null
                    : AccessTools.Method(interactor, "Update");

                MethodInfo lateUpdate = playerFarming == null
                    ? null
                    : AccessTools.Method(playerFarming, "LateUpdate");

                MethodInfo onEnable = AccessTools.Method(_menuType, "OnEnable");
                MethodInfo onHide = AccessTools.Method(_menuType, "OnHideStarted");
                if (onEnable == null)
                {
                    Reason = "pause menu lifecycle not found";
                    return;
                }

                MethodInfo setTimeScale = AccessTools.Method(
                    typeof(Time), "set_timeScale");

                if (playerFarming != null)
                {
                    // Match by name and arity: the parameter list differs between
                    // builds, and the exact-signature lookup silently missed.
                    foreach (MethodInfo candidate in playerFarming.GetMethods(
                                 BindingFlags.Public | BindingFlags.Static))
                    {
                        if (candidate.Name == "SetStateForAllPlayers"
                            && candidate.GetParameters().Length == 3)
                        {
                            _setStateForAllPlayers = candidate;
                            break;
                        }
                    }

                    _playersField = AccessTools.Field(playerFarming, "players");
                    _controllerProperty = AccessTools.Property(
                        playerFarming, "playerController");
                }

                // Residual motion: the controller keeps a direction and a speed, and
                // a physics body keeps its velocity, so skipping Update alone leaves
                // the player gliding on with whatever was already applied.
                _rigidbodyType = AccessTools.TypeByName("UnityEngine.Rigidbody2D");
                if (controller != null)
                {
                    _speedField = AccessTools.Field(controller, "speed");
                    _xDirField = AccessTools.Field(controller, "xDir");
                    _yDirField = AccessTools.Field(controller, "yDir");
                    _forceDirField = AccessTools.Field(controller, "forceDir");
                }

                _harmony = new Harmony(Plugin.Guid + ".pause-state");

                // Every patch stands on its own. Harmony throws
                // InvalidProgramException for engine methods it cannot wrap
                // (Time.deltaTime is one), and letting that escape used to switch
                // the whole feature off with it.
                TryPatch(update, "PlayerUpdatePrefix", false);
                TryPatch(controllerUpdate, "PlayerUpdatePrefix", false);
                TryPatch(interactorUpdate, "PlayerUpdatePrefix", false);
                TryPatch(lateUpdate, "PlayerUpdatePrefix", false);
                TryPatch(onEnable, "MenuEnabledPostfix", true);
                TryPatch(onHide, "MenuHiddenPostfix", true);
                TryPatch(setTimeScale, "TimeScalePrefix", false);

                Active = true;
                Reason = "players hold still while the pause menu is open";
                Plugin.Log.LogInfo(
                    "PauseState: " + Reason
                    + "; patches update=" + PatchCount(update)
                    + " controller=" + PatchCount(controllerUpdate)
                    + " interactor=" + PatchCount(interactorUpdate)
                    + " timeScale=" + PatchCount(setTimeScale)
                    + " failures=" + _patchFailures
                    + " state=" + (_setStateForAllPlayers != null ? "yes" : "no"));
            }
            catch (Exception e)
            {
                Active = false;
                Reason = "reflection failed: " + e.GetType().Name + ": " + e.Message;
                Plugin.Log.LogWarning("PauseState: " + Reason);
            }
        }

        private static MethodInfo Resolve(string name)
        {
            return typeof(PauseMenuState).GetMethod(
                name, BindingFlags.Static | BindingFlags.NonPublic);
        }

        private static bool PlayerUpdatePrefix()
        {
            if (Active && IsOpen)
            {
                _playerSkips++;
                return false;
            }
            return true;
        }

        /// <summary>
        /// Runs before any other writer of Time.timeScale (see HarmonyPriority on
        /// the method). While the pause menu is up, every write becomes 0.
        /// </summary>
        [HarmonyPriority(Priority.First)]
        private static void TimeScalePrefix(ref float __0)
        {
            if (Active && IsOpen)
                __0 = 0f;
        }

        private static void MenuEnabledPostfix(object __instance)
        {
            if (!Active)
                return;

            Component menu = __instance as Component;
            if (menu != null && _menuType.IsAssignableFrom(menu.GetType()))
            {
                _menu = menu;
                _openedAt = Time.unscaledTime;
            }
        }

        private static void MenuHiddenPostfix(object __instance)
        {
            if (!Active)
                return;

            if (__instance as Component == _menu)
                _menu = null;
        }

        /// <summary>
        /// Called once per frame. Holds the world at a standstill while the menu
        /// is up: game time is pinned to 0 (movement, followers, production and
        /// anything else on scaled time stop) and the previous value is restored
        /// as soon as the menu is gone, including when it was destroyed without
        /// firing OnHideStarted.
        /// </summary>
        internal static void Tick()
        {
            if (!Active)
                return;

            bool open = IsOpen;

            if (open)
            {
                if (!_timeHeld)
                {
                    _timeHeld = true;
                    _savedTimeScale = Time.timeScale;
                }

                FreezePlayers(true);
                HoldPlayersStill();
                LogHold();
                return;
            }

            if (!_timeHeld)
                return;

            _timeHeld = false;
            Time.timeScale = _savedTimeScale <= 0f ? 1f : _savedTimeScale;
            FreezePlayers(false);
            HeldTransforms.Clear();
            HeldPositions.Clear();
        }

        /// <summary>
        /// The game's own "no input" state, the same one conversations use. This
        /// holds the players even if the Update patch or the time scale does not
        /// behave, and it is restored on close.
        /// </summary>
        private static void FreezePlayers(bool freeze)
        {
            if (_setStateForAllPlayers == null)
                return;

            if (freeze == _playersFrozen)
                return;

            try
            {
                _setStateForAllPlayers.Invoke(null, new object[] { freeze ? 13 : 0, false, null });
                _playersFrozen = freeze;
            }
            catch (Exception)
            {
                // Best effort: the update patch still covers the common case.
            }
        }

        /// <summary>
        /// Patch one method and treat a failure as that patch only: Harmony throws
        /// InvalidProgramException for engine methods it cannot wrap, and letting
        /// that escape used to switch off every other pause patch with it.
        /// </summary>
        private static void TryPatch(MethodInfo method, string prefixName, bool postfix)
        {
            if (method == null)
            {
                _patchFailures++;
                return;
            }

            try
            {
                HarmonyMethod patch = new HarmonyMethod(Resolve(prefixName));
                _harmony.Patch(
                    method,
                    prefix: postfix ? null : patch,
                    postfix: postfix ? patch : null);
            }
            catch (Exception e)
            {
                _patchFailures++;
                Plugin.Log.LogWarning(
                    "PauseState: could not patch " + method.Name + ": "
                    + e.GetType().Name + ": " + e.Message);
            }
        }

        private static int PatchCount(MethodInfo method)
        {
            try
            {
                Patches info = Harmony.GetPatchInfo(method);
                return info == null || info.Prefixes == null ? 0 : info.Prefixes.Count;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        /// <summary>
        /// Kill the motion that was already in flight when the menu opened. The
        /// controller's direction and speed are what keep dragging the character,
        /// and a Rigidbody2D would keep its velocity through the skip.
        /// </summary>
        /// <summary>
        /// Put every player back where they were when the menu opened, every frame.
        /// Zeroing speeds was not enough: whatever applies the movement can set it
        /// again after us, so the position itself is pinned instead.
        /// </summary>
        private static void HoldPlayersStill()
        {
            if (_playersField == null)
                return;

            try
            {
                IList players = _playersField.GetValue(null) as IList;
                if (players == null)
                    return;

                if (HeldTransforms.Count != players.Count)
                {
                    HeldTransforms.Clear();
                    HeldPositions.Clear();
                    for (int i = 0; i < players.Count; i++)
                    {
                        Component player = players[i] as Component;
                        if (player == null)
                            continue;
                        HeldTransforms.Add(player.transform);
                        HeldPositions.Add(player.transform.position);
                    }
                }

                for (int i = 0; i < HeldTransforms.Count; i++)
                {
                    Transform held = HeldTransforms[i];
                    if (held == null)
                        continue;
                    if (held.position != HeldPositions[i])
                    {
                        held.position = HeldPositions[i];
                        _motionHits++;
                    }
                }
            }
            catch (Exception)
            {
                // Best effort; the input patches still cover the common case.
            }
        }

        private static void StopMotion()
        {
            if (_playersField == null || _controllerProperty == null)
                return;

            try
            {
                IList players = _playersField.GetValue(null) as IList;
                if (players == null)
                    return;

                for (int i = 0; i < players.Count; i++)
                {
                    object player = players[i];
                    if (player == null)
                        continue;

                    object controller = _controllerProperty.GetValue(player, null);
                    if (controller == null)
                        continue;

                    Zero(_speedField, controller, 0f);
                    Zero(_xDirField, controller, 0f);
                    Zero(_yDirField, controller, 0f);
                    Zero(_forceDirField, controller, Vector2.zero);

                    Component behaviour = controller as Component;
                    if (behaviour == null || _rigidbodyType == null)
                        continue;

                    Component body = behaviour.GetComponent(_rigidbodyType);
                    if (body != null)
                        SetMember(body, "velocity", Vector2.zero);
                }
            }
            catch (Exception)
            {
                // Best effort: the input patches already cover the common case.
            }
        }

        private static void Zero(FieldInfo field, object target, object value)
        {
            if (field == null)
                return;

            try
            {
                field.SetValue(target, value);
            }
            catch (Exception)
            {
                // Wrong shape for this build; leave it alone.
            }
        }

        private static void SetMember(Component target, string name, object value)
        {
            if (target == null)
                return;

            try
            {
                PropertyInfo property = target.GetType().GetProperty(name);
                if (property != null && property.CanWrite)
                    property.SetValue(target, value, null);
            }
            catch (Exception)
            {
                // Optional.
            }
        }

        private static void LogHold()
        {
            int now = Environment.TickCount;
            int since = unchecked(now - _lastHoldLog);
            if (since >= 0 && since < 3000)
                return;

            _lastHoldLog = now;

            // Report both sides of the write: if "after" is still 1 the engine is
            // ignoring every managed write to the scale, which is what the earlier
            // logs kept hiding behind a single value.
            float before = Time.timeScale;
            if (before != 0f)
                Time.timeScale = 0f;
            float after = Time.timeScale;

            Plugin.Log.LogInfo(
                "PauseState: holding the game; scale before=" + before
                + " after=" + after
                + " skips=" + _playerSkips
                + " frozen=" + _playersFrozen
                + " held=" + _motionHits);
        }

        internal static void Shutdown()
        {
            FreezePlayers(false);
            _menu = null;

            if (_timeHeld)
            {
                _timeHeld = false;
                try
                {
                    Time.timeScale = _savedTimeScale <= 0f ? 1f : _savedTimeScale;
                }
                catch (Exception)
                {
                    // Shutting down; nothing useful left to do.
                }
            }

            if (_harmony != null)
            {
                try
                {
                    _harmony.UnpatchAll(_harmony.Id);
                }
                catch (Exception)
                {
                    // Unpatching during shutdown is best-effort.
                }
                _harmony = null;
            }

            Active = false;
        }
    }
}
