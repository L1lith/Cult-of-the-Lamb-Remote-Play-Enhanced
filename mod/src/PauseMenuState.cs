using System;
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
        private static int _deltaHits;
        private static MethodInfo _setStateForAllPlayers;
        private static bool _playersFrozen;
        private static float _openedAt;

        internal static void Install()
        {
            Active = false;
            Reason = null;
            _menu = null;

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
                // PlayerFarming.Update does not move anybody: the walk, dodge and
                // lunge all live in PlayerController, which reads gameplay input
                // itself. Both have to stand still.
                Type controller = AccessTools.TypeByName("PlayerController");
                MethodInfo controllerUpdate = controller == null
                    ? null
                    : AccessTools.Method(controller, "Update");

                // Interact prompts are polled by the Interactor component, so the
                // action button needs its own stop as well.
                Type interactor = AccessTools.TypeByName("Interactor");
                MethodInfo interactorUpdate = interactor == null
                    ? null
                    : AccessTools.Method(interactor, "Update");

                MethodInfo onEnable = AccessTools.Method(_menuType, "OnEnable");
                MethodInfo onHide = AccessTools.Method(_menuType, "OnHideStarted");
                if (update == null || onEnable == null)
                {
                    Reason = "pause menu or player update not found";
                    return;
                }

                // Pinning the property is what makes the hold stick: several game
                // systems write Time.timeScale straight after the mod's Update, so
                // setting it once per frame was simply overwritten again.
                MethodInfo setTimeScale = AccessTools.Method(
                    typeof(Time), "set_timeScale");
                MethodInfo getDeltaTime = AccessTools.Method(
                    typeof(Time), "get_deltaTime");

                _harmony = new Harmony(Plugin.Guid + ".pause-state");
                _harmony.Patch(
                    update,
                    prefix: new HarmonyMethod(Resolve("PlayerUpdatePrefix")));
                if (controllerUpdate != null)
                {
                    _harmony.Patch(
                        controllerUpdate,
                        prefix: new HarmonyMethod(Resolve("PlayerUpdatePrefix")));
                }
                if (interactorUpdate != null)
                {
                    _harmony.Patch(
                        interactorUpdate,
                        prefix: new HarmonyMethod(Resolve("PlayerUpdatePrefix")));
                }

                MethodInfo playerFarmingType = AccessTools.Method(
                    playerFarming, "SetStateForAllPlayers",
                    new[]
                    {
                        typeof(int), typeof(bool),
                        playerFarming,
                    });
                _setStateForAllPlayers = playerFarmingType;
                _harmony.Patch(
                    onEnable,
                    postfix: new HarmonyMethod(Resolve("MenuEnabledPostfix")));
                if (onHide != null)
                {
                    _harmony.Patch(
                        onHide,
                        postfix: new HarmonyMethod(Resolve("MenuHiddenPostfix")));
                }
                if (setTimeScale != null)
                {
                    _harmony.Patch(
                        setTimeScale,
                        prefix: new HarmonyMethod(Resolve("TimeScalePrefix")));
                }
                if (getDeltaTime != null)
                {
                    // Frame time is the lever that cannot be argued with: even if
                    // the engine ignores the scale, everything that steps by
                    // Time.deltaTime stands still. It waits a moment so the menu's
                    // own open animation still plays.
                    _harmony.Patch(
                        getDeltaTime,
                        postfix: new HarmonyMethod(Resolve("DeltaTimePostfix")));
                }

                Active = true;
                Reason = "players hold still while the pause menu is open";
                Plugin.Log.LogInfo(
                    "PauseState: " + Reason
                    + "; patches update=" + PatchCount(update)
                    + " controller=" + PatchCount(controllerUpdate)
                    + " interactor=" + PatchCount(interactorUpdate)
                    + " timeScale=" + PatchCount(setTimeScale)
                    + " delta=" + PatchCount(getDeltaTime)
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

                if (Time.timeScale != 0f)
                    Time.timeScale = 0f;

                FreezePlayers(true);
                LogHold();
                return;
            }

            if (!_timeHeld)
                return;

            _timeHeld = false;
            Time.timeScale = _savedTimeScale <= 0f ? 1f : _savedTimeScale;
            FreezePlayers(false);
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
        /// Zero frame time once the menu has finished opening. Everything that
        /// advances by Time.deltaTime -- movement, followers, timers, tweens --
        /// stops; the menu itself has already animated in by then.
        /// </summary>
        private static void DeltaTimePostfix(ref float __result)
        {
            if (!Active || !IsOpen)
                return;

            // 0.35 s is long enough for the pause menu's open animation and short
            // enough that a player cannot act behind it.
            if (Time.unscaledTime - _openedAt < 0.35f)
                return;

            _deltaHits++;
            __result = 0f;
        }

        private static void LogHold()
        {
            int now = Environment.TickCount;
            int since = unchecked(now - _lastHoldLog);
            if (since >= 0 && since < 3000)
                return;

            _lastHoldLog = now;
            Plugin.Log.LogInfo(
                "PauseState: holding the game; timeScale=" + Time.timeScale
                + " skips=" + _playerSkips
                + " deltas=" + _deltaHits
                + " frozen=" + _playersFrozen);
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
