using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace RemotePlayEnhanced
{
    /// <summary>
    /// Makes building and gathering take a fraction of a second instead of a
    /// hold or a long wait. Off by default; independent of the free mode.
    /// </summary>
    internal static class FastActionsFeature
    {
        internal const string Id = "instant-actions";

        /// <summary>How long a hold-to-interact should take while enabled.</summary>
        private const float HoldSeconds = 0.2f;

        /// <summary>Build time in game minutes; the vanilla default is minutes-scale.</summary>
        private const float BuildMinutes = 0.01f;

        internal static bool Active { get; private set; }
        internal static string Reason { get; private set; }

        private static FieldInfo _interactionsField;
        private static FieldInfo _holdTimeField;
        private static FieldInfo _holdProgressField;
        private static FieldInfo _holdBegunField;
        private static FieldInfo _previousHoldField;
        private static FieldInfo _playersField;
        private static FieldInfo _maxDurationField;
        private static bool _resolvedLogged;
        private static FieldInfo _buildDurationField;
        private static PropertyInfo _buildDurationProperty;
        private static object _savedBuildDuration;
        private static bool _applied;
        private static int _appliedCount;
        private static bool _buildPatched;
        private static Harmony _harmony;
        private static int _lastTick;

        internal static bool Enabled()
        {
            return Active
                   && (Plugin.Settings == null || Plugin.Settings.FastActions.Value);
        }

        private static MethodInfo Resolve(string name)
        {
            return typeof(FastActionsFeature).GetMethod(
                name, BindingFlags.Static | BindingFlags.NonPublic);
        }

        internal static void Install()
        {
            Active = false;
            Reason = null;

            if (Plugin.Settings != null && !Plugin.Settings.FastActions.Value)
            {
                Reason = "disabled in config";
                // Still resolve the fields so enabling it at runtime works.
            }

            try
            {
                Type interaction = AccessTools.TypeByName("Interaction");
                _interactionsField = interaction == null
                    ? null
                    : AccessTools.Field(interaction, "interactions");
                _holdTimeField = interaction == null
                    ? null
                    : interaction.GetField(
                        "holdTime", BindingFlags.NonPublic | BindingFlags.Instance);
                _holdProgressField = interaction == null
                    ? null
                    : interaction.GetField("HoldProgress", BindingFlags.Public | BindingFlags.Instance);
                _holdBegunField = interaction == null
                    ? null
                    : interaction.GetField("HoldBegun", BindingFlags.Public | BindingFlags.Instance);
                _previousHoldField = interaction == null
                    ? null
                    : interaction.GetField(
                        "previousHoldValue", BindingFlags.NonPublic | BindingFlags.Instance);

                // How long the hold lasts lives on the player, not the interaction.
                Type playerFarming = AccessTools.TypeByName("PlayerFarming");
                _playersField = playerFarming == null
                    ? null
                    : AccessTools.Field(playerFarming, "players");
                _maxDurationField = playerFarming == null
                    ? null
                    : playerFarming.GetField(
                        "maxDuration", BindingFlags.NonPublic | BindingFlags.Instance);

                if (!_resolvedLogged)
                {
                    _resolvedLogged = true;
                    Plugin.Log.LogInfo(
                        "FastActions: resolved interactions=" + (_interactionsField != null ? "yes" : "no")
                        + " progress=" + (_holdProgressField != null ? "yes" : "no")
                        + " begun=" + (_holdBegunField != null ? "yes" : "no")
                        + " hold=" + (_holdTimeField != null ? "yes" : "no")
                        + " maxDuration=" + (_maxDurationField != null ? "yes" : "no")
                        + " buildField=" + (_buildDurationField != null ? "yes" : "no")
                        + " buildProperty=" + (_buildDurationProperty != null ? "yes" : "no"));
                }

                Type structuresData = AccessTools.TypeByName("StructuresData");
                _buildDurationField = structuresData == null
                    ? null
                    : AccessTools.Field(structuresData, "BuildDurationGameMinutes");
                _buildDurationProperty = structuresData == null
                    ? null
                    : AccessTools.Property(structuresData, "BuildDurationGameMinutes");

                // Patch the getter when it is a property: the value is asked for
                // per placement, so overriding the answer is enough and nothing
                // has to be restored afterwards.
                if (_buildDurationProperty != null)
                {
                    MethodInfo getter = _buildDurationProperty.GetGetMethod(true);
                    if (getter != null)
                    {
                        try
                        {
                            _harmony = new Harmony(Plugin.Guid + ".fast-actions");
                            _harmony.Patch(
                                getter,
                                postfix: new HarmonyMethod(Resolve("BuildTimePostfix")));
                            _buildPatched = true;
                        }
                        catch (Exception e)
                        {
                            Plugin.Log.LogWarning(
                                "FastActions: could not patch build duration: " + e.Message);
                        }
                    }
                }

                if (_interactionsField == null && _buildDurationField == null
                    && !_buildPatched)
                {
                    Reason = "interaction and build timings not found";
                    return;
                }

                Active = true;
                Reason = "builds and gathering finish almost instantly";
            }
            catch (Exception e)
            {
                Reason = "reflection failed: " + e.GetType().Name + ": " + e.Message;
                Plugin.Log.LogWarning("FastActions: " + Reason);
            }
        }

        internal static void Tick()
        {
            if (!Active)
                return;

            int now = Environment.TickCount;
            int elapsed = unchecked(now - _lastTick);
            if (elapsed >= 0 && elapsed < 250)
                return;
            _lastTick = now;

            bool enabled = Enabled();
            if (enabled)
            {
                Apply();
                return;
            }

            if (_applied)
                Restore();
        }

        private static void Apply()
        {
            try
            {
                if (_buildDurationField != null)
                {
                    object current = _buildDurationField.GetValue(null);
                    if (_savedBuildDuration == null)
                        _savedBuildDuration = current;

                    SetNumeric(_buildDurationField, null, BuildMinutes);
                }

                if (_interactionsField != null)
                {
                    IList interactions = _interactionsField.GetValue(null) as IList;
                    if (interactions != null)
                    {
                        for (int i = 0; i < interactions.Count; i++)
                        {
                            object instance = interactions[i];
                            if (instance == null)
                                continue;

                            if (_holdTimeField != null)
                                SetNumeric(_holdTimeField, instance, HoldSeconds);

                            // HoldProgress is the bar the game fills while the
                            // button is held and the value it tests to finish the
                            // interaction, so completing it here is what makes a
                            // chop or a gather immediate.
                            if (_holdBegunField != null && _holdProgressField != null)
                            {
                                object begun = _holdBegunField.GetValue(instance);
                                if (begun is bool holding && holding)
                                {
                                    SetNumeric(_holdProgressField, instance, 1f);
                                    SetNumeric(_previousHoldField, instance, 1f);
                                }
                            }
                        }
                    }
                }

                if (_maxDurationField != null && _playersField != null)
                {
                    IList players = _playersField.GetValue(null) as IList;
                    if (players != null)
                    {
                        for (int i = 0; i < players.Count; i++)
                        {
                            if (players[i] != null)
                                SetNumeric(_maxDurationField, players[i], HoldSeconds);
                        }
                    }
                }

                _applied = true;

                if (_appliedCount++ == 0)
                {
                    Plugin.Log.LogInfo(
                        "FastActions: applied (interactions=" + InteractionCount()
                        + ", build=" + BuildValue() + ")");
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("FastActions: could not apply: " + e.Message);
            }
        }

        private static void Restore()
        {
            try
            {
                if (_buildDurationField != null && _savedBuildDuration != null)
                {
                    _buildDurationField.SetValue(null, _savedBuildDuration);
                    _savedBuildDuration = null;
                }
            }
            catch (Exception)
            {
                // Leaving the build time low is harmless next time it is enabled.
            }

            _applied = false;
        }

        /// <summary>
        /// Answers the build-time question with a fraction of a minute while the
        /// setting is on. Nothing is stored, so switching it off is immediate.
        /// </summary>
        private static void BuildTimePostfix(ref float __result)
        {
            if (!Enabled())
                return;

            __result = BuildMinutes;
        }

        private static void BuildTimePostfix(ref int __result)
        {
            if (!Enabled())
                return;

            __result = 0;
        }

        private static int InteractionCount()
        {
            try
            {
                IList interactions = _interactionsField == null
                    ? null
                    : _interactionsField.GetValue(null) as IList;
                return interactions?.Count ?? 0;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        private static string BuildValue()
        {
            try
            {
                if (_buildDurationField != null)
                    return Convert.ToString(_buildDurationField.GetValue(null));

                if (_buildDurationProperty != null)
                {
                    MethodInfo getter = _buildDurationProperty.GetGetMethod(true);
                    return getter == null ? "?" : Convert.ToString(getter.Invoke(null, null));
                }
            }
            catch (Exception)
            {
                // Fall through to the "unknown" answer.
            }

            return "n/a";
        }

        private static void SetNumeric(FieldInfo field, object instance, float value)
        {
            try
            {
                object converted = field.FieldType == typeof(double)
                    ? (object)(double)value
                    : value;
                field.SetValue(instance, converted);
            }
            catch (Exception)
            {
                // A field that is not numeric simply stays untouched.
            }
        }

        internal static void Shutdown()
        {
            if (_applied)
                Restore();

            if (_harmony != null)
            {
                _harmony.UnpatchAll(_harmony.Id);
                _harmony = null;
            }

            Active = false;
            _savedBuildDuration = null;
        }
    }
}
