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
        private static FieldInfo _buildDurationField;
        private static object _savedBuildDuration;
        private static bool _applied;
        private static int _lastTick;

        internal static bool Enabled()
        {
            return Active
                   && (Plugin.Settings == null || Plugin.Settings.FastActions.Value);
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

                Type structuresData = AccessTools.TypeByName("StructuresData");
                _buildDurationField = structuresData == null
                    ? null
                    : AccessTools.Field(structuresData, "BuildDurationGameMinutes");

                if (_interactionsField == null && _buildDurationField == null)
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

                if (_holdTimeField != null && _interactionsField != null)
                {
                    IList interactions = _interactionsField.GetValue(null) as IList;
                    if (interactions != null)
                    {
                        for (int i = 0; i < interactions.Count; i++)
                        {
                            object instance = interactions[i];
                            if (instance == null)
                                continue;

                            SetNumeric(_holdTimeField, instance, HoldSeconds);
                        }
                    }
                }

                _applied = true;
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

            Active = false;
            _savedBuildDuration = null;
        }
    }
}
