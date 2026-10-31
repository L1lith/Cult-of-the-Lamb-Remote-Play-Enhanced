using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace RemotePlayEnhanced
{
    /// <summary>
    /// Keeps Unity crash reporting and analytics from uploading anything.
    /// Local Player.log, bootstrap.log and RemotePlayEnhanced.log are untouched.
    ///
    /// There is no GameAnalytics, Sentry or Bugsnag SDK in this build. The
    /// surfaces are Unity Crash Reporting, legacy UnityEngine.Analytics and
    /// Unity Gaming Services Analytics/Telemetry.
    /// </summary>
    internal static class TelemetryFeature
    {
        internal const string Id = "telemetry-disabled";

        internal static bool Active { get; private set; }
        internal static string Reason { get; private set; }

        private static Harmony _harmony;
        private static bool _patchesInstalled;
        private static bool _settingsDisabled;
        private static int _patchedCount;
        private static float _lastReassert;

        private static readonly string[] SendMethodNames =
        {
            "SendEvent",
            "SendCustomEvent",
            "SendCustomEventName",
            "QueueEvent",
            "SendUserInfoEvent",
            "FlushEvents",
            "FlushArchivedEvents",
            "SendEventWithLimit",
            "RecordEvent",
            "Flush",
            "FlushBufferToService",
            "SendDiagnostic",
            "SendGaugeMetric",
            "SendHistogramMetric",
            "SendSumMetric",
        };

        private static readonly string[] SendTypeNames =
        {
            "UnityEngine.Analytics.Analytics",
            "Unity.Services.Analytics.AnalyticsServiceInstance",
            "Unity.Services.Analytics.Internal.Dispatcher",
            "Unity.Services.Core.Telemetry.Internal.Diagnostics",
            "Unity.Services.Core.Telemetry.Internal.Metrics",
        };

        internal static void Install()
        {
            Active = false;
            Reason = null;
            _patchesInstalled = false;
            _patchedCount = 0;

            _settingsDisabled = DisableSettings();
            Active = _settingsDisabled;
            Reason = _settingsDisabled
                ? "crash and analytics uploads disabled"
                : "Unity telemetry APIs not found";
        }

        internal static void InstallPatches()
        {
            if (_patchesInstalled)
                return;

            try
            {
                _harmony = new Harmony(
                    "com.l1lith.cotl.remoteplayenhanced.telemetry");
                MethodInfo prefix = typeof(TelemetryFeature).GetMethod(
                    "Prefix", BindingFlags.Static | BindingFlags.NonPublic);

                if (prefix == null)
                {
                    Reason = "telemetry prefix method missing";
                    return;
                }

                var patch = new HarmonyMethod(prefix);
                for (int t = 0; t < SendTypeNames.Length; t++)
                {
                    Type type = AccessTools.TypeByName(SendTypeNames[t]);
                    if (type == null)
                        continue;

                    MethodInfo[] methods = type.GetMethods(
                        BindingFlags.Public | BindingFlags.NonPublic
                        | BindingFlags.Static | BindingFlags.Instance);

                    for (int i = 0; i < methods.Length; i++)
                    {
                        MethodInfo method = methods[i];
                        if (!Contains(SendMethodNames, method.Name) || method.IsAbstract)
                            continue;

                        try
                        {
                            _harmony.Patch(method, prefix: patch);
                            _patchedCount++;
                        }
                        catch (Exception e)
                        {
                            Plugin.Log.LogWarning(
                                "Telemetry: could not patch " + type.Name + "."
                                + method.Name + ": " + e.Message);
                        }
                    }
                }

                _patchesInstalled = true;
                Reason = _patchedCount > 0
                    ? "crash and analytics uploads disabled (" + _patchedCount
                      + " senders no-oped)"
                    : "crash and analytics settings disabled";
                Plugin.Log.LogInfo("Telemetry: " + Reason);
            }
            catch (Exception e)
            {
                Reason = "telemetry patch failed: " + e.GetType().Name;
                Plugin.Log.LogWarning("Telemetry: " + e);
            }
        }

        internal static void Tick()
        {
            if (Time.realtimeSinceStartup - _lastReassert < 5f)
                return;

            _lastReassert = Time.realtimeSinceStartup;
            if (DisableSettings())
            {
                _settingsDisabled = true;
                Active = true;
            }
        }

        private static bool Prefix()
        {
            return false;
        }

        private static bool DisableSettings()
        {
            const string crash =
                "UnityEngine.CrashReportHandler.CrashReportHandler, UnityEngine.CrashReportingModule";
            const string analytics =
                "UnityEngine.Analytics.Analytics, UnityEngine.UnityAnalyticsModule";
            const string common =
                "UnityEngine.Analytics.AnalyticsCommon, UnityEngine.UnityAnalyticsCommonModule";

            bool changed = false;
            changed |= Set(crash, "enableCaptureExceptions", false);
            changed |= Set(crash, "logBufferSize", 0);
            changed |= Set(analytics, "enabled", false);
            changed |= Set(analytics, "initializeOnStartup", false);
            changed |= Set(analytics, "deviceStatsEnabled", false);
            changed |= Set(analytics, "limitUserTracking", true);
            changed |= Set(common, "ugsAnalyticsEnabled", false);
            return changed;
        }

        private static bool Set(
            string assemblyQualifiedType,
            string propertyName,
            object value)
        {
            try
            {
                Type type = Type.GetType(assemblyQualifiedType, false);
                PropertyInfo property = type?.GetProperty(
                    propertyName, BindingFlags.Public | BindingFlags.Static);
                if (property == null || !property.CanWrite)
                    return false;

                object converted = value;
                if (value != null && !property.PropertyType.IsInstanceOfType(value))
                    converted = Convert.ChangeType(value, property.PropertyType);

                property.SetValue(null, converted, null);
                return true;
            }
            catch (Exception)
            {
                // A missing or renamed property only leaves a redundant upload
                // path; never let privacy hardening crash the game.
                return false;
            }
        }

        private static bool Contains(string[] names, string value)
        {
            for (int i = 0; i < names.Length; i++)
            {
                if (names[i] == value)
                    return true;
            }

            return false;
        }
    }
}
