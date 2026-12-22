using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace RemotePlayEnhanced
{
    /// <summary>
    /// Keeps world interactions working for every split-screen player, and makes
    /// the Divine Inspiration shrine collect its souls even while the free-mode
    /// cheat is active.
    ///
    /// The game's interaction lookup rejects any player that
    /// PlayerFarming.IsPlayerWithinScreenView considers off-screen. That method
    /// tests the position against CameraManager.CameraRef (the host camera), so
    /// in split screen a guest standing next to an object could not interact
    /// until the host's camera happened to include them. While split view is
    /// active this hook tests against the player's own pane camera instead.
    ///
    /// The shrine's primary action opens the upgrade tree whenever the player has
    /// unspent ability points; the old free-mode build also kept writing 999
    /// ability points, so holding primary to collect souls was impossible. With
    /// FreeEverything on, the shrine's primary action is put back on the soul
    /// state, while the secondary action still opens the upgrade tree.
    /// </summary>
    internal static class InteractionAccessFeature
    {
        internal const string Id = "interaction-access";

        internal static bool Active { get; private set; }
        internal static string Reason { get; private set; }

        private static Harmony _harmony;
        private static int _patches;
        private static bool _loggedFailure;

        private static FieldInfo _playersField;
        private static MethodInfo _getHeldMethod;
        private static MethodInfo _getUpMethod;
        private static MethodInfo _getDownMethod;

        private static MethodInfo _shrineBrainGetter;
        private static MethodInfo _soulCountGetter;
        private static MethodInfo _abilityPointsGetter;
        private static bool _zeroOnInteract;
        private static bool _zeroOnLabel;
        private static bool _zeroOnSecondaryLabel;
        private static int _zeroFrame;
        private static int _shrineDiagFrame = -1000;
        private static int _shrineGrantFrame = -1000;

        internal static void Install()
        {
            Active = false;
            Reason = null;
            _patches = 0;

            try
            {
                Type playerFarming = AccessTools.TypeByName("PlayerFarming");
                if (playerFarming == null)
                {
                    Reason = "PlayerFarming not found";
                    return;
                }

                _harmony = new Harmony(Plugin.Guid + ".interaction-access");

                MethodInfo screenView = AccessTools.Method(
                    playerFarming,
                    "IsPlayerWithinScreenView",
                    new[] { typeof(Vector3).MakeByRefType() });
                if (Patch(screenView, "ScreenViewPrefix", false))
                    _patches += 1;

                Type interactor = AccessTools.TypeByName("Interactor");
                MethodInfo modifier = interactor == null
                    ? null
                    : AccessTools.Method(interactor, "GetActivationDistanceModifier");
                if (Patch(modifier, "ActivationModifierPrefix", false))
                    _patches += 1;

                InstallCoopInput(playerFarming);
                InstallShrineSoulFirst();
                if (_patches == 0)
                {
                    Reason = "no interaction hooks found";
                    _harmony = null;
                    return;
                }

                Active = true;
                Reason = "split-screen interaction view"
                          + (_shrineBrainGetter != null ? ", shrine soul collection" : "");
                Plugin.Log.LogInfo("InteractionAccess: " + Reason + " (" + _patches + " patches)");
            }
            catch (Exception e)
            {
                Active = false;
                Reason = "reflection failed: " + e.GetType().Name + ": " + e.Message;
                Plugin.Log.LogWarning("InteractionAccess: " + Reason);
                _harmony = null;
            }
        }

        private static void InstallCoopInput(Type playerFarming)
        {
            Type inputType = AccessTools.TypeByName("RewiredGameplayInputSource");
            if (inputType == null)
                return;

            _playersField = AccessTools.Field(playerFarming, "players");
            _getHeldMethod = AccessTools.Method(
                inputType, "GetInteractButtonHeld", new[] { playerFarming });
            _getUpMethod = AccessTools.Method(
                inputType, "GetInteractButtonUp", new[] { playerFarming });
            _getDownMethod = AccessTools.Method(
                inputType, "GetInteractButtonDown", new[] { playerFarming });

            int added = 0;
            if (Patch(_getHeldMethod, "InteractHeldNullPrefix", false))
                added += 1;
            if (Patch(_getUpMethod, "InteractUpNullPrefix", false))
                added += 1;
            if (Patch(_getDownMethod, "InteractDownNullPrefix", false))
                added += 1;
            _patches += added;
        }

        private static void InstallShrineSoulFirst()
        {
            Type shrine = AccessTools.TypeByName("BuildingShrine");
            Type structureBrain = AccessTools.TypeByName("StructureBrain");
            Type upgradeSystem = AccessTools.TypeByName("UpgradeSystem");
            if (shrine == null || structureBrain == null || upgradeSystem == null)
                return;

            _shrineBrainGetter = AccessTools.PropertyGetter(shrine, "StructureBrain")
                                 ?? AccessTools.Method(shrine, "get_StructureBrain");
            _soulCountGetter = AccessTools.PropertyGetter(structureBrain, "SoulCount");
            if (_shrineBrainGetter == null || _soulCountGetter == null)
                return;

            int added = 0;
            if (Patch(AccessTools.Method(shrine, "OnInteract"), "ShrineOnInteractPrefix", false,
                "ShrineOnInteractPostfix"))
                added += 1;
            if (Patch(AccessTools.Method(shrine, "GetLabel"), "ShrineLabelPrefix", false,
                "ShrineLabelPostfix"))
                added += 1;
            if (Patch(AccessTools.Method(shrine, "GetSecondaryLabel"),
                "ShrineSecondaryLabelPrefix", false, "ShrineSecondaryLabelPostfix"))
                added += 1;
            _abilityPointsGetter = AccessTools.PropertyGetter(upgradeSystem, "AbilityPoints");
            if (Patch(_abilityPointsGetter, "AbilityPointsPrefix", false))
                added += 1;
            if (Patch(AccessTools.Method(shrine, "GivePlayerSoul"), null, false,
                "ShrineGiveSoulPostfix"))
                added += 1;

            if (added == 0)
            {
                _shrineBrainGetter = null;
                _soulCountGetter = null;
            }
            else
            {
                _patches += added;
            }
        }

        private static bool Patch(
            MethodInfo method,
            string prefix,
            bool postfixOnly,
            string postfix = null)
        {
            if (method == null || _harmony == null)
                return false;

            try
            {
                HarmonyMethod pre = postfixOnly || string.IsNullOrEmpty(prefix)
                    ? null
                    : new HarmonyMethod(Resolve(prefix));
                HarmonyMethod post = string.IsNullOrEmpty(postfix)
                    ? null
                    : new HarmonyMethod(Resolve(postfix));

                if (pre == null && post == null)
                    return false;

                _harmony.Patch(method, prefix: pre, postfix: post);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning(
                    "InteractionAccess: could not patch " + method.Name + ": "
                    + e.GetType().Name + ": " + e.Message);
                return false;
            }
        }

        private static MethodInfo Resolve(string name)
        {
            return typeof(InteractionAccessFeature).GetMethod(
                name, BindingFlags.Static | BindingFlags.NonPublic);
        }

        // ------------------------------------------------------- interaction view

        private static bool ScreenViewPrefix(object __instance, ref Vector3 __0, ref bool __result)
        {
            if (!Active || !SplitScreenFeature.IsSplitActive)
                return true;

            Component player = __instance as Component;
            if (player == null)
                return true;

            Vector3 screenPoint;
            bool visible = SplitScreenFeature.IsWorldPointVisibleInAnyView(
                player.transform.position, out screenPoint, player);
            __0 = screenPoint;
            __result = visible;
            return false;
        }

        private static bool ActivationModifierPrefix(ref float __result)
        {
            if (!Active)
                return true;

            // Vanilla subtracts 0.25 from interaction range whenever two players
            // are present. Interaction range should not depend on the other
            // player's location or count.
            __result = 0f;
            return false;
        }

        // ------------------------------------------------------- coop input

        /// <summary>
        /// Many hold-style interactions call GetInteractButtonHeld/Up(null),
        /// which the input layer resolves to Player 1. In split screen the
        /// hold belongs to whichever player initiated the interaction, so a
        /// null player means "any player" for held/down and "no player still
        /// holding" for up.
        /// </summary>
        private static bool InteractHeldNullPrefix(object __instance, object __0, ref bool __result)
        {
            if (!Active || __0 != null)
                return true;
            Component minigameOwner = FollowerInteractionUiFeature.MinigameInputOwner;
            if (minigameOwner != null
                && TryPlayerButton(__instance, _getHeldMethod, minigameOwner, out bool held))
            {
                __result = held;
                return false;
            }
            if (!TryAnyPlayerButton(__instance, _getHeldMethod, out bool any))
                return true;
            __result = any;
            return false;
        }

        private static bool InteractUpNullPrefix(object __instance, object __0, ref bool __result)
        {
            if (!Active || __0 != null)
                return true;
            Component minigameOwner = FollowerInteractionUiFeature.MinigameInputOwner;
            if (minigameOwner != null
                && TryPlayerButton(__instance, _getHeldMethod, minigameOwner, out bool held))
            {
                __result = !held;
                return false;
            }
            if (!TryAnyPlayerButton(__instance, _getHeldMethod, out bool any))
                return true;
            __result = !any;
            return false;
        }

        private static bool InteractDownNullPrefix(object __instance, object __0, ref bool __result)
        {
            if (!Active || __0 != null)
                return true;
            Component minigameOwner = FollowerInteractionUiFeature.MinigameInputOwner;
            if (minigameOwner != null
                && TryPlayerButton(__instance, _getDownMethod, minigameOwner, out bool down))
            {
                __result = down;
                return false;
            }
            if (!TryAnyPlayerButton(__instance, _getDownMethod, out bool any))
                return true;
            __result = any;
            return false;
        }

        private static bool TryPlayerButton(
            object inputSource,
            MethodInfo query,
            Component player,
            out bool pressed)
        {
            pressed = false;
            if (inputSource == null || query == null || player == null)
                return false;
            try
            {
                object result = query.Invoke(inputSource, new object[] { player });
                if (!(result is bool value))
                    return false;
                pressed = value;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryAnyPlayerButton(
            object inputSource,
            MethodInfo query,
            out bool any)
        {
            any = false;
            if (inputSource == null || query == null || _playersField == null)
                return false;

            try
            {
                System.Collections.IList players =
                    _playersField.GetValue(null) as System.Collections.IList;
                if (players == null || players.Count == 0)
                    return false;

                for (int i = 0; i < players.Count; i++)
                {
                    object player = players[i];
                    if (player == null)
                        continue;
                    object result = query.Invoke(inputSource, new object[] { player });
                    if (result is bool pressed && pressed)
                    {
                        any = true;
                        return true;
                    }
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // -------------------------------------------------------- shrine souls

        private static bool SoullessShrine(Component shrine)
        {
            if (!Active)
                return false;

            if (shrine == null || _shrineBrainGetter == null || _soulCountGetter == null)
                return false;

            try
            {
                object brain = _shrineBrainGetter.Invoke(shrine, null);
                if (brain == null)
                    return false;

                object count = _soulCountGetter.Invoke(brain, null);
                return count is int souls && souls > 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool ShrineOnInteractPrefix(object __instance)
        {
            Component shrine = __instance as Component;
            int souls = ReadShrineSouls(shrine);
            Plugin.Log.LogInfo(
                "InteractionAccess: shrine interact souls=" + souls
                + " abilityPoints=" + ReadAbilityPoints()
                + " soulMode=" + (souls > 0) + ".");
            if (SoullessShrine(shrine))
            {
                _zeroOnInteract = true;
                _zeroFrame = Time.frameCount;
            }
            return true;
        }

        private static void ShrineOnInteractPostfix()
        {
            _zeroOnInteract = false;
        }

        private static bool ShrineLabelPrefix(object __instance)
        {
            Component shrine = __instance as Component;
            if (Time.frameCount - _shrineDiagFrame > 180)
            {
                _shrineDiagFrame = Time.frameCount;
                int souls = ReadShrineSouls(shrine);
                Plugin.Log.LogInfo(
                    "InteractionAccess: shrine label souls=" + souls
                    + " abilityPoints=" + ReadAbilityPoints()
                    + " soulMode=" + (souls > 0) + ".");
            }
            if (SoullessShrine(shrine))
            {
                _zeroOnLabel = true;
                _zeroFrame = Time.frameCount;
            }
            return true;
        }

        private static void ShrineGiveSoulPostfix()
        {
            if (Time.frameCount == _shrineGrantFrame)
                return;
            _shrineGrantFrame = Time.frameCount;
            Plugin.Log.LogInfo(
                "InteractionAccess: shrine granted divine inspiration; abilityPoints="
                + ReadAbilityPoints() + ".");
        }

        private static int ReadShrineSouls(Component shrine)
        {
            if (shrine == null || _shrineBrainGetter == null || _soulCountGetter == null)
                return -1;
            try
            {
                object brain = _shrineBrainGetter.Invoke(shrine, null);
                if (brain == null)
                    return -1;
                object count = _soulCountGetter.Invoke(brain, null);
                return count is int souls ? souls : -1;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        private static int ReadAbilityPoints()
        {
            if (_abilityPointsGetter == null)
                return -1;
            try
            {
                object points = _abilityPointsGetter.Invoke(null, null);
                return points is int value ? value : -1;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        private static void ShrineLabelPostfix()
        {
            _zeroOnLabel = false;
        }

        private static bool ShrineSecondaryLabelPrefix(object __instance)
        {
            if (SoullessShrine(__instance as Component))
            {
                _zeroOnSecondaryLabel = true;
                _zeroFrame = Time.frameCount;
            }
            return true;
        }

        private static void ShrineSecondaryLabelPostfix()
        {
            _zeroOnSecondaryLabel = false;
        }

        private static bool AbilityPointsPrefix(ref int __result)
        {
            if (!_zeroOnInteract && !_zeroOnLabel && !_zeroOnSecondaryLabel)
                return true;

            if (Time.frameCount != _zeroFrame)
            {
                // Never let a skipped postfix keep the real counter masked.
                _zeroOnInteract = false;
                _zeroOnLabel = false;
                _zeroOnSecondaryLabel = false;
                return true;
            }

            // Let the shrine take its vanilla "no unspent points" path so its
            // primary action holds to collect souls and its secondary action
            // remains the ability tree. The real counter is untouched.
            __result = 0;
            return false;
        }

        internal static void Shutdown()
        {
            _zeroOnInteract = false;
            _zeroOnLabel = false;
            _zeroOnSecondaryLabel = false;

            if (_harmony != null)
            {
                try
                {
                    _harmony.UnpatchAll(_harmony.Id);
                }
                catch (Exception)
                {
                    // Best-effort.
                }
                _harmony = null;
            }

            Active = false;
        }

        private static void LogOnce(Exception e)
        {
            if (_loggedFailure)
                return;
            _loggedFailure = true;
            Plugin.Log.LogWarning(
                "InteractionAccess: " + e.GetType().Name + ": " + e.Message);
        }
    }
}
