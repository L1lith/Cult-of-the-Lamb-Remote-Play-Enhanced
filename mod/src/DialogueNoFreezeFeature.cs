using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace RemotePlayEnhanced
{
    /// <summary>
    /// Conversations only freeze the player who started them. The other players
    /// keep moving, but the initiator is held inactive so they cannot walk,
    /// interact with something else, or start a second conversation while the
    /// current one is open.
    ///
    /// Vanilla freezes through two paths:
    ///   GameManager.OnConversationNew  -> PlayerFarming.SetInactive on every player
    ///   CoopManager.OnConversationNew  -> SetStateForAllPlayers(Inactive, ...)
    /// Both receive the same "shouldPlayerBeInactive" flag as their first
    /// argument. For ordinary conversations the flag is cleared so vanilla does
    /// not freeze everyone, and FollowerInteractionUiFeature puts only the
    /// conversation's owner into the inactive state.
    ///
    /// Scripted conversations are detected from the conversation itself: a
    /// letterbox already on screen, or any line that requests a camera zoom.
    /// Those keep their original all-player lock.
    ///
    /// Auto-exit follows the conversation owner. Because the owner is inactive
    /// it is a safety net rather than the normal way to end a conversation.
    /// </summary>
    internal static class DialogueNoFreezeFeature
    {
        internal const string Id = "dialogue-no-freeze";

        internal static bool Active { get; private set; }
        internal static string Reason { get; private set; }
        internal static bool IsCoopActive { get { return CoopActive(); } }
        internal static bool Scripted { get { return _scripted; } }

        private static Harmony _harmony;

        private static Type _playerFarmingType;
        private static FieldInfo _playerInstance;
        private static FieldInfo _coopActive;

        private static Type _conversationType;
        private static FieldInfo _conversationIsPlaying;
        private static FieldInfo _conversationIsBark;
        private static FieldInfo _conversationInstance;
        private static FieldInfo _conversationSpeaker;
        private static FieldInfo _currentConversation;
        private static FieldInfo _entriesField;
        private static FieldInfo _setZoomField;
        private static FieldInfo _letterBoxIsPlaying;
        private static MethodInfo _close;

        private static bool _scripted;
        private static bool _wasPlaying;
        private static bool _exitRequested;
        private static bool _loggedFailure;
        private static Vector3 _fallbackAnchor;
        private static Vector3? _anchor;
        private static int _lastCheck;

        internal static void Install(bool cotlmpPresent)
        {
            Active = false;
            Reason = null;
            _scripted = false;
            _wasPlaying = false;
            _exitRequested = false;

            if (cotlmpPresent)
            {
                Reason = "COTLMP installed; dialogue patches disabled";
                return;
            }

            if (Plugin.Settings != null && !Plugin.Settings.EnableDialogueFree.Value)
            {
                Reason = "disabled in config";
                return;
            }

            try
            {
                _playerFarmingType = AccessTools.TypeByName("PlayerFarming");
                if (_playerFarmingType == null)
                {
                    Reason = "PlayerFarming type not found";
                    return;
                }
                _playerInstance = AccessTools.Field(_playerFarmingType, "Instance");

                Type coopManager = AccessTools.TypeByName("CoopManager");
                if (coopManager != null)
                    _coopActive = AccessTools.Field(coopManager, "CoopActive");

                _conversationType = FindType("MMTools.MMConversation", "MMConversation");
                if (_conversationType == null)
                {
                    Reason = "MMConversation type not found";
                    return;
                }

                _conversationIsPlaying = AccessTools.Field(_conversationType, "isPlaying");
                _conversationIsBark = AccessTools.Field(_conversationType, "isBark");
                _conversationInstance = AccessTools.Field(_conversationType, "mmConversation");
                _conversationSpeaker = AccessTools.Field(_conversationType, "SpeakerSpine");
                _currentConversation = AccessTools.Field(_conversationType, "CURRENT_CONVERSATION");
                _close = AccessTools.Method(
                    _conversationType, "Close",
                    new[] { typeof(bool), typeof(Action), typeof(bool) });

                Type conversationObject = FindType("MMTools.ConversationObject", "ConversationObject");
                if (conversationObject != null)
                    _entriesField = AccessTools.Field(conversationObject, "Entries");

                Type conversationEntry = FindType("MMTools.ConversationEntry", "ConversationEntry");
                if (conversationEntry != null)
                    _setZoomField = AccessTools.Field(conversationEntry, "SetZoom");

                Type letterBox = AccessTools.TypeByName("LetterBox");
                if (letterBox != null)
                    _letterBoxIsPlaying = AccessTools.Field(letterBox, "IsPlaying");

                _harmony = new Harmony(Plugin.Guid + ".dialogue");

                int newPatches = 0;
                newPatches += PatchConversationNew("GameManager");
                newPatches += PatchConversationNew("CoopManager");

                MethodInfo setAllStates = AccessTools.Method(
                    _playerFarmingType, "SetStateForAllPlayers");
                if (setAllStates != null)
                {
                    MethodInfo statePrefix = typeof(DialogueNoFreezeFeature).GetMethod(
                        "SetStateForAllPlayersPrefix",
                        BindingFlags.Static | BindingFlags.NonPublic);
                    _harmony.Patch(
                        setAllStates,
                        prefix: new HarmonyMethod(statePrefix));
                    newPatches += 1;
                }

                // Do not patch the end methods. Their bool argument is what
                // restores every player with SetStateForAllPlayers(0, 0, null);
                // clearing it leaves the player stuck in the interaction state.

                if (newPatches == 0)
                {
                    Reason = "conversation freeze methods not found";
                    Unpatch();
                    return;
                }

                bool autoExit = _close != null
                                && _conversationIsPlaying != null
                                && _conversationInstance != null;

                if (newPatches < 2)
                {
                    Active = false;
                    Reason = "only " + newPatches + "/2 freeze paths patched";
                    return;
                }

                Active = true;
                Reason = "co-op movement unlocked; auto-exit "
                         + (autoExit ? "enabled" : "unavailable");
                Plugin.Log.LogInfo("Dialogue: " + Reason);
            }
            catch (Exception e)
            {
                Active = false;
                Reason = "reflection failed: " + e.GetType().Name + ": " + e.Message;
                Plugin.Log.LogWarning("Dialogue: " + Reason);
            }
        }

        private static Type FindType(string fullName, string simpleName)
        {
            return AccessTools.TypeByName(fullName) ?? AccessTools.TypeByName(simpleName);
        }

        private static int PatchConversationNew(string typeName)
        {
            Type type = AccessTools.TypeByName(typeName);
            if (type == null)
                return 0;

            MethodInfo target = AccessTools.Method(
                type, "OnConversationNew",
                new[] { typeof(bool), typeof(bool), typeof(bool), _playerFarmingType });
            return Patch(target, "ConversationNewPrefix");
        }

        private static bool SetStateForAllPlayersPrefix(int __0)
        {
            if (!Active || !Enabled() || !CoopActive())
                return true;

            // Scripted scenes and letterboxed cutscenes are the only places
            // vanilla may freeze everyone. Dialogues and local menus handle
            // their own freeze (dialogue: both players; local menu: owner only),
            // and a global freeze here used to leave the other player stuck in
            // Inactive after the local UI ended.
            if (__0 == 13)
            {
                if (_scripted || FollowerInteractionUiFeature.IsCutsceneFreezeActive)
                    return true;
                if (!FollowerInteractionUiFeature.IsPlayerOwnedInteractionContextActive)
                    return true;
                return false;
            }

            // State 0 is the conversation-end restore. Release our dialogue
            // handle (which aborts any in-flight walk and clears the deferred
            // InactiveOnArrival callback) and then let the vanilla all-player
            // restore run so no bystander can remain stuck Inactive.
            if (__0 == 0)
            {
                if (FollowerInteractionUiFeature.DialogueEndedThisFrame
                    || FollowerInteractionUiFeature.DialogueOwner != null)
                {
                    FollowerInteractionUiFeature.ReleaseDialogueOwner();
                }
                return true;
            }

            return true;
        }

        private static int Patch(MethodInfo target, string prefixName)
        {
            if (target == null)
                return 0;

            MethodInfo prefix = typeof(DialogueNoFreezeFeature).GetMethod(
                prefixName, BindingFlags.Static | BindingFlags.NonPublic);
            if (prefix == null)
                return 0;

            try
            {
                _harmony.Patch(target, prefix: new HarmonyMethod(prefix));
                return 1;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning(
                    "Dialogue: could not patch " + target.DeclaringType.Name + "." + target.Name
                    + ": " + e.Message);
                return 0;
            }
        }

        /// <summary>
        /// Harmony passes <c>__0</c> as the first original argument (the game's
        /// "should the player be inactive" flag) and <c>__3</c> as the fourth
        /// (the PlayerFarming that started the conversation).
        /// </summary>
        private static void ConversationNewPrefix(ref bool __0, object __3)
        {
            if (!Active || !Enabled() || !CoopActive())
                return;

            if (IsBark())
                return;

            bool scripted = IsScripted();
            _scripted = scripted;

            if (!DialogueRules.SuppressFreeze(true, scripted))
            {
                // If a conversation hold was taken during the interaction's
                // attention wait, let a scripted scene behave exactly like
                // vanilla (full-screen letterbox, all players inactive).
                FollowerInteractionUiFeature.ReleaseInteractionHolds();
                return;
            }

            // Vanilla would put every player to sleep. Clear that flag and put
            // only the player who started the conversation into the inactive
            // state, so the others can keep playing.
            __0 = false;

            if (FollowerInteractionUiFeature.IsConversationPlaying)
            {
                // MMConversation.Play passes null here, and the three-argument
                // GameManager overload substitutes PlayerFarming.Instance (the
                // host) before reaching this method. Ask the UI feature for the
                // player that actually owns the interaction.
                Component owner = FollowerInteractionUiFeature.ResolveUiOwner(__3 as Component);
                if (owner != null)
                    FollowerInteractionUiFeature.OwnDialogue(owner);
            }
            else
            {
                // A follower-command wheel or similar interaction is starting.
                // Do not lock a guessed player here: the interaction sets the
                // navigator owner immediately before opening its menu, and a
                // second player interacting during the walk-up delay could
                // otherwise steal the lock. Just suppress the conversation
                // camera and letterbox for this frame; the menu hook takes the
                // lock when the UI actually opens.
                FollowerInteractionUiFeature.BeginLocalInteractionSuppression();
            }
        }

        internal static void Tick(ModConfig settings)
        {
            if (!Active || settings == null || !settings.EnableDialogueFree.Value)
                return;

            if (!CoopActive())
            {
                _wasPlaying = false;
                _exitRequested = false;
                _scripted = false;
                return;
            }

            if (_conversationIsPlaying == null)
                return;

            bool playing = IsTrue(_conversationIsPlaying.GetValue(null));
            if (playing && !_wasPlaying)
            {
                _exitRequested = false;
                _anchor = null;
                _fallbackAnchor = PlayerPosition();
                _lastCheck = 0;
            }
            _wasPlaying = playing;

            if (!playing)
            {
                _exitRequested = false;
                _scripted = false;
                return;
            }

            if (_exitRequested || _scripted || IsBark())
                return;

            int now = Environment.TickCount;
            int elapsed = unchecked(now - _lastCheck);
            if (elapsed < 250 && elapsed > -250)
                return;
            _lastCheck = now;

            if (_close == null || _conversationInstance == null)
                return;

            object conversation = _conversationInstance.GetValue(null);
            if (conversation == null)
                return;

            if (_anchor == null)
            {
                Component speaker = _conversationSpeaker == null
                    ? null
                    : _conversationSpeaker.GetValue(conversation) as Component;
                if (speaker != null)
                {
                    Component player = Player();
                    if (player != null && speaker.gameObject != player.gameObject)
                        _anchor = speaker.transform.position;
                }
            }

            Vector3 anchor = _anchor.HasValue ? _anchor.Value : _fallbackAnchor;
            Vector3 position = PlayerPosition();
            float distance = Vector3.Distance(position, anchor);

            if (!DialogueRules.ShouldExit(
                    true, _scripted, false, distance, settings.DialogueExitRadius.Value))
                return;

            try
            {
                _close.Invoke(conversation, new object[] { false, null, false });
                _exitRequested = true;
                Plugin.Log.LogInfo("Dialogue: player walked away; conversation closed.");
            }
            catch (TargetInvocationException e)
            {
                LogOnce(e.InnerException ?? e);
            }
            catch (Exception e)
            {
                LogOnce(e);
            }
        }

        internal static void Shutdown()
        {
            Unpatch();
            Active = false;
            _scripted = false;
            _wasPlaying = false;
            _exitRequested = false;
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

        private static bool Enabled()
        {
            return Plugin.Settings != null && Plugin.Settings.EnableDialogueFree.Value;
        }

        private static bool CoopActive()
        {
            return _coopActive != null
                   && IsTrue(_coopActive.GetValue(null));
        }

        private static bool IsBark()
        {
            return _conversationIsBark != null
                   && IsTrue(_conversationIsBark.GetValue(null));
        }

        private static bool IsScripted()
        {
            if (FollowerInteractionUiFeature.SimpleConversationLocalActive)
                return false;

            if (_letterBoxIsPlaying != null && IsTrue(_letterBoxIsPlaying.GetValue(null)))
                return true;

            if (_currentConversation == null || _entriesField == null || _setZoomField == null)
                return false;

            object conversation = _currentConversation.GetValue(null);
            if (conversation == null)
                return false;

            IList entries = _entriesField.GetValue(conversation) as IList;
            if (entries == null)
                return false;

            for (int i = 0; i < entries.Count; i++)
            {
                object entry = entries[i];
                if (entry != null && IsTrue(_setZoomField.GetValue(entry)))
                    return true;
            }

            return false;
        }

        private static Component Player()
        {
            // The conversation belongs to its initiator, not necessarily to the
            // host. Auto-exit and its anchor must therefore follow the owner.
            Component owner = FollowerInteractionUiFeature.DialogueOwner;
            if (owner != null)
                return owner;

            return _playerInstance == null
                ? null
                : _playerInstance.GetValue(null) as Component;
        }

        private static Vector3 PlayerPosition()
        {
            Component player = Player();
            return player == null ? Vector3.zero : player.transform.position;
        }

        private static bool IsTrue(object value)
        {
            return value is bool && (bool)value;
        }

        private static void LogOnce(Exception e)
        {
            if (_loggedFailure)
                return;

            _loggedFailure = true;
            Plugin.Log.LogWarning("Dialogue auto-exit failed: " + e);
        }
    }
}
