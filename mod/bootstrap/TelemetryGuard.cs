using System;
using System.Reflection;

namespace Doorstop
{
    /// <summary>
    /// Disables Unity's crash-report and analytics upload paths as early as
    /// possible. Local logs and local crash artifacts are left alone.
    /// </summary>
    internal static class TelemetryGuard
    {
        private static bool _crashDisabled;
        private static bool _analyticsDisabled;

        internal static void Disable(Action<string> log)
        {
            if (!_crashDisabled)
                _crashDisabled = DisableCrashReporting(log);
            if (!_analyticsDisabled)
                _analyticsDisabled = DisableAnalytics(log);
        }

        private static bool DisableCrashReporting(Action<string> log)
        {
            const string handler =
                "UnityEngine.CrashReportHandler.CrashReportHandler, UnityEngine.CrashReportingModule";

            bool changed = false;
            changed |= Set(handler, "enableCaptureExceptions", false, log);
            changed |= Set(handler, "logBufferSize", 0, log);
            return changed;
        }

        private static bool DisableAnalytics(Action<string> log)
        {
            const string analytics =
                "UnityEngine.Analytics.Analytics, UnityEngine.UnityAnalyticsModule";
            const string common =
                "UnityEngine.Analytics.AnalyticsCommon, UnityEngine.UnityAnalyticsCommonModule";

            bool changed = false;
            changed |= Set(analytics, "enabled", false, log);
            changed |= Set(analytics, "initializeOnStartup", false, log);
            changed |= Set(analytics, "deviceStatsEnabled", false, log);
            changed |= Set(analytics, "limitUserTracking", true, log);
            changed |= Set(common, "ugsAnalyticsEnabled", false, log);
            return changed;
        }

        private static bool Set(
            string assemblyQualifiedType,
            string propertyName,
            object value,
            Action<string> log)
        {
            try
            {
                Type type = Type.GetType(assemblyQualifiedType, false);
                if (type == null)
                    return false;

                PropertyInfo property = type.GetProperty(
                    propertyName, BindingFlags.Public | BindingFlags.Static);
                if (property == null || !property.CanWrite)
                    return false;

                object converted = value;
                if (value != null && !property.PropertyType.IsInstanceOfType(value))
                    converted = Convert.ChangeType(value, property.PropertyType);

                property.SetValue(null, converted, null);
                log("Telemetry: " + type.Name + "." + propertyName + " = "
                    + (converted ?? "null"));
                return true;
            }
            catch (Exception e)
            {
                log("Telemetry: could not set " + propertyName + ": " + e.Message);
                return false;
            }
        }
    }
}
