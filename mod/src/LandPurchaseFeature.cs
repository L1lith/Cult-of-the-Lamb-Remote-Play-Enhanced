using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace RemotePlayEnhanced
{
    /// <summary>
    /// Co-op-safe land purchases.
    ///
    /// The vanilla unlock is a scripted sequence, not a menu:
    ///   Interaction_PurchaseLand.OnInteract  -> state 49, Interactable off
    ///   GiveResources                        -> OnConversationNew(1, 1, null)
    ///                                           (every player set inactive)
    ///   UnlockSequenceIE                     -> camera to the new land, fade to
    ///                                           black, teleport every player to
    ///                                           the plot, built conversation
    /// GameManager.OnConversationNew's first flag is what puts *all* players into
    /// the inactive state, so in co-op three people lose control for the whole
    /// sequence, and with the split director the scripted camera only owns one
    /// pane because the conversation does not look scripted to it.
    ///
    /// This feature scopes the cinematic instead of replacing it:
    ///   * the buying player is set inactive, exactly like vanilla,
    ///   * every other player keeps control; only their view joins the reveal,
    ///   * the split director merges for the sequence so the game camera has the
    ///     whole screen and no clones follow the other players into the fade,
    ///   * a second interaction cannot start a rival sequence,
    ///   * if the sequence dies before its conversation closes (missing asset,
    ///     scene change), a watchdog puts the players back on their feet.
    /// </summary>
    internal static class LandPurchaseFeature
    {
        internal const string Id = "coop-land-purchase";

        internal static bool Active { get; private set; }
        internal static string Reason { get; private set; }

        /// <summary>State Interaction_PurchaseLand sets on the buying player.</summary>
        private const int BuyingState = 49;

        /// <summary>PlayerFarming.Inactive: no input, no movement.</summary>
        private const int InactiveState = 13;

        /// <summary>The whole sequence is well under this; a stuck flag is worse.</summary>
        private const float SequenceTimeoutSeconds = 60f;

        /// <summary>Let the built conversation restore the players before stepping in.</summary>
        private const float RestoreGraceSeconds = 3f;

        /// <summary>How long to wait for a conversation to release them itself.</summary>
        private const float RestoreGiveUpSeconds = 30f;

        private static Harmony _harmony;
        private static bool _running;
        private static float _startedAt;
        private static float _restoreAt = -1f;
        private static float _restoreDeadline;
        private static Component _buyer;
        private static int _sequenceCount;
        private static bool _loggedHold;
        private static bool _loggedFailure;

        private static FieldInfo _playersField;
        private static FieldInfo _playerInstanceField;
        private static PropertyInfo _buyerStateProperty;
        private static PropertyInfo _currentStateProperty;
        private static MethodInfo _setInactive;
        private static MethodInfo _setStateForAllPlayers;
        private static FieldInfo _conversationIsPlaying;

        internal static void Install(bool cotlmpPresent)
        {
            Active = false;
            Reason = null;
            _running = false;
            _restoreAt = -1f;

            if (cotlmpPresent)
            {
                Reason = "COTLMP installed; land purchase patches disabled";
                return;
            }

            if (Plugin.Settings != null && !Plugin.Settings.EnableCoopLandPurchase.Value)
            {
                Reason = "disabled in config";
                return;
            }

            try
            {
                Type purchaseType = AccessTools.TypeByName("Interaction_PurchaseLand");
                if (purchaseType == null)
                {
                    Reason = "Interaction_PurchaseLand not found";
                    return;
                }

                Type playerFarmingType = AccessTools.TypeByName("PlayerFarming");
                if (playerFarmingType == null)
                {
                    Reason = "PlayerFarming type not found";
                    return;
                }

                _playersField = AccessTools.Field(playerFarmingType, "players");
                _playerInstanceField = AccessTools.Field(playerFarmingType, "Instance");
                _buyerStateProperty = AccessTools.Property(playerFarmingType, "state");
                _setInactive = AccessTools.Method(playerFarmingType, "SetInactive");
                _setStateForAllPlayers = AccessTools.Method(
                    playerFarmingType,
                    "SetStateForAllPlayers",
                    new[] { typeof(int), typeof(bool), playerFarmingType });

                if (_buyerStateProperty != null)
                    _currentStateProperty = AccessTools.Property(
                        _buyerStateProperty.PropertyType, "CURRENT_STATE");

                Type conversationType = FindType("MMTools.MMConversation", "MMConversation");
                if (conversationType != null)
                    _conversationIsPlaying = AccessTools.Field(conversationType, "isPlaying");

                Type gameManager = AccessTools.TypeByName("GameManager");
                MethodInfo conversationNew = gameManager == null
                    ? null
                    : AccessTools.Method(
                        gameManager,
                        "OnConversationNew",
                        new[] { typeof(bool), typeof(bool), typeof(bool), playerFarmingType });

                _harmony = new Harmony(Plugin.Guid + ".land-purchase");

                // The interaction hook starts the sequence and the conversation
                // hook scopes the freeze; without either the feature does nothing
                // useful, so they are required. The coroutine end and the state
                // guard are conveniences: the watchdog covers a missing end hook.
                int interactPatched = Patch(
                    AccessTools.Method(purchaseType, "OnInteract"),
                    "OnInteractPrefix",
                    "OnInteractPostfix");
                int freezePatched = Patch(conversationNew, "ConversationNewPrefix", null);
                int patches = interactPatched + freezePatched;
                patches += Patch(FindUnlockSequence(purchaseType), null, "UnlockFinishedPostfix");
                patches += Patch(_setStateForAllPlayers, "SetStateForAllPlayersPrefix", null);

                if (interactPatched == 0 || freezePatched == 0)
                {
                    Reason = "land purchase interact/freeze hooks not found";
                    Unpatch();
                    return;
                }

                Active = true;
                Reason = "land unlock keeps the other players in control "
                         + "(" + patches + " patches)";
                Plugin.Log.LogInfo("LandPurchase: " + Reason);
            }
            catch (Exception e)
            {
                Active = false;
                Reason = "reflection failed: " + e.GetType().Name + ": " + e.Message;
                Plugin.Log.LogWarning("LandPurchase: " + Reason);
            }
        }

        private static Type FindType(string fullName, string simpleName)
        {
            return AccessTools.TypeByName(fullName) ?? AccessTools.TypeByName(simpleName);
        }

        /// <summary>
        /// The unlock is a coroutine, so its body lives in the compiler-generated
        /// nested type "&lt;UnlockSequenceIE&gt;d__N". The numeric suffix changes
        /// between game builds; the prefix does not.
        /// </summary>
        private static MethodInfo FindUnlockSequence(Type purchaseType)
        {
            Type[] nested = purchaseType.GetNestedTypes(
                BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < nested.Length; i++)
            {
                if (nested[i].Name.IndexOf(
                        "<UnlockSequenceIE>", StringComparison.Ordinal) != 0)
                    continue;
                return AccessTools.Method(nested[i], "MoveNext");
            }
            return null;
        }

        private static int Patch(MethodInfo target, string prefixName, string postfixName)
        {
            if (target == null)
                return 0;

            try
            {
                HarmonyMethod prefix = prefixName == null
                    ? null
                    : new HarmonyMethod(Resolve(prefixName));
                HarmonyMethod postfix = postfixName == null
                    ? null
                    : new HarmonyMethod(Resolve(postfixName));

                _harmony.Patch(target, prefix: prefix, postfix: postfix);
                return 1;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning(
                    "LandPurchase: could not patch " + target.DeclaringType.Name + "."
                    + target.Name + ": " + e.Message);
                return 0;
            }
        }

        private static MethodInfo Resolve(string name)
        {
            return typeof(LandPurchaseFeature).GetMethod(
                name, BindingFlags.Static | BindingFlags.NonPublic);
        }

        /// <summary>
        /// A running sequence owns the camera, the fade and a global teleport, so a
        /// second purchase would interleave two of them.
        /// </summary>
        private static bool OnInteractPrefix()
        {
            if (!Enabled() || !_running)
                return true;

            Plugin.Log.LogInfo(
                "LandPurchase: ignored a purchase while the unlock sequence is running.");
            return false;
        }

        /// <summary>
        /// OnInteract only reaches state 49 when the player can afford the land;
        /// the "cannot afford" branch shakes the indicator and returns.
        /// </summary>
        private static void OnInteractPostfix(object[] __args)
        {
            if (!Enabled() || _running)
                return;

            object stateMachine = __args != null && __args.Length > 0 ? __args[0] : null;
            if (stateMachine == null || CurrentState(stateMachine) != BuyingState)
                return;

            StartSequence(BuyerFor(stateMachine));
        }

        private static void UnlockFinishedPostfix(ref bool __result)
        {
            if (!_running || __result)
                return;

            EndSequence("finished");
        }

        private static void StartSequence(Component buyer)
        {
            _running = true;
            _startedAt = Time.realtimeSinceStartup;
            _restoreAt = -1f;
            _buyer = buyer;
            _loggedHold = false;
            _sequenceCount++;

            SplitScreenFeature.CinematicHold = true;

            Plugin.Log.LogInfo(
                "LandPurchase: unlock sequence started for " + Describe(buyer)
                + " (#" + _sequenceCount + "); split view held merged.");
        }

        private static void EndSequence(string how)
        {
            _running = false;
            _buyer = null;
            _restoreAt = Time.realtimeSinceStartup + RestoreGraceSeconds;
            _restoreDeadline = Time.realtimeSinceStartup + RestoreGiveUpSeconds;
            SplitScreenFeature.CinematicHold = false;

            float elapsed = Time.realtimeSinceStartup - _startedAt;
            Plugin.Log.LogInfo(
                "LandPurchase: sequence " + how + " after " + elapsed.ToString("F1")
                + "s; split view released.");
        }

        internal static void Tick()
        {
            if (!Active)
                return;

            if (_running)
            {
                float elapsed = Time.realtimeSinceStartup - _startedAt;
                if (elapsed >= SequenceTimeoutSeconds)
                    EndSequence("timed out");
                return;
            }

            if (_restoreAt < 0f || Time.realtimeSinceStartup < _restoreAt)
                return;

            // A real conversation may have started right after the purchase; its
            // own end restores the players, so wait for it instead of fighting it
            // — but not forever, or a conversation that never re-releases the
            // players would leave them stuck.
            if (ConversationPlaying() && Time.realtimeSinceStartup < _restoreDeadline)
            {
                _restoreAt = Time.realtimeSinceStartup + RestoreGraceSeconds;
                return;
            }

            _restoreAt = -1f;

            if (!AnyPlayerLocked())
                return;

            RestorePlayers("players still locked after the unlock sequence");
        }

        private static void RestorePlayers(string why)
        {
            if (_setStateForAllPlayers == null)
                return;

            try
            {
                _setStateForAllPlayers.Invoke(null, new object[] { 0, false, null });
                Plugin.Log.LogWarning("LandPurchase: released the players: " + why + ".");
            }
            catch (Exception e)
            {
                LogOnce(e);
            }
        }

        /// <summary>
        /// GameManager.OnConversationNew's first flag is the "set every player
        /// inactive" switch. Clear it for the unlock and lock only the buyer, so
        /// the other players keep playing through the reveal.
        ///
        /// Only non-letterboxed starts are touched: a letterbox means a real
        /// cinematic, which may belong to another player's ritual and must keep
        /// its vanilla lock. The land reveal itself passes showLetterBox = false.
        /// </summary>
        [HarmonyPriority(Priority.First)]
        private static void ConversationNewPrefix(ref bool __0, bool __2)
        {
            if (!Enabled() || !_running || !__0 || __2)
                return;

            __0 = false;
            FreezeBuyer();

            if (_loggedHold)
                return;

            _loggedHold = true;
            Plugin.Log.LogInfo(
                "LandPurchase: unlock conversation keeps the other players in control.");
        }

        /// <summary>
        /// The freeze also arrives as SetStateForAllPlayers(13). Block that one
        /// state while a sequence runs; the buyer is locked explicitly instead.
        /// </summary>
        private static bool SetStateForAllPlayersPrefix(object[] __args)
        {
            if (!Enabled() || !_running || __args == null || __args.Length == 0)
                return true;

            return !(__args[0] is int) || (int)__args[0] != InactiveState;
        }

        /// <summary>
        /// The in-game menu can switch this off while the game is running, so
        /// the hooks consult the setting instead of only the install result.
        /// </summary>
        private static bool Enabled()
        {
            return Active
                   && (Plugin.Settings == null
                       || Plugin.Settings.EnableCoopLandPurchase.Value);
        }

        private static void FreezeBuyer()
        {
            if (_buyer == null)
                _buyer = PlayerInstance();

            if (_buyer == null || _setInactive == null)
                return;

            try
            {
                _setInactive.Invoke(_buyer, null);
            }
            catch (Exception e)
            {
                LogOnce(e);
            }
        }

        /// <summary>
        /// The interacting player's state machine is the OnInteract argument.
        /// Match it against the player list rather than trusting the main-player
        /// swap, which a prefab can disable.
        /// </summary>
        private static Component BuyerFor(object stateMachine)
        {
            IList players = Players();
            if (players != null && _buyerStateProperty != null)
            {
                for (int i = 0; i < players.Count; i++)
                {
                    Component player = players[i] as Component;
                    if (player == null)
                        continue;

                    object state = _buyerStateProperty.GetValue(player, null);
                    if (ReferenceEquals(state, stateMachine))
                        return player;
                }
            }

            return PlayerInstance();
        }

        private static int CurrentState(object stateMachine)
        {
            if (stateMachine == null || _currentStateProperty == null)
                return -1;

            try
            {
                object value = _currentStateProperty.GetValue(stateMachine, null);
                return value is int ? (int)value : -1;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        private static bool AnyPlayerLocked()
        {
            IList players = Players();
            if (players == null || _buyerStateProperty == null || _currentStateProperty == null)
                return false;

            for (int i = 0; i < players.Count; i++)
            {
                Component player = players[i] as Component;
                if (player == null)
                    continue;

                object state = _buyerStateProperty.GetValue(player, null);
                if (state == null)
                    continue;

                int current = CurrentState(state);
                if (current == InactiveState || current == BuyingState)
                    return true;
            }

            return false;
        }

        private static bool ConversationPlaying()
        {
            if (_conversationIsPlaying == null)
                return false;

            try
            {
                object value = _conversationIsPlaying.GetValue(null);
                return value is bool && (bool)value;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static IList Players()
        {
            return _playersField == null ? null : _playersField.GetValue(null) as IList;
        }

        private static Component PlayerInstance()
        {
            return _playerInstanceField == null
                ? null
                : _playerInstanceField.GetValue(null) as Component;
        }

        internal static void Shutdown()
        {
            _running = false;
            _buyer = null;
            _restoreAt = -1f;
            SplitScreenFeature.CinematicHold = false;
            Unpatch();
            Active = false;
        }

        private static void Unpatch()
        {
            if (_harmony == null)
                return;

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

        private static string Describe(Component buyer)
        {
            return buyer == null ? "an unknown player" : buyer.name;
        }

        private static void LogOnce(Exception e)
        {
            if (_loggedFailure)
                return;

            _loggedFailure = true;
            Plugin.Log.LogWarning("LandPurchase: " + e.GetType().Name + ": " + e.Message);
        }
    }
}
