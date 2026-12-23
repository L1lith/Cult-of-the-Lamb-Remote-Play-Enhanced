using System;
using System.Collections;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace RemotePlayEnhanced
{
    /// <summary>
    /// Standalone mod entry point. Doorstop creates a GameObject with this
    /// component; no mod-loader framework is involved.
    ///
    /// Each feature installs independently. A missing reflection target logs a
    /// warning and disables only that feature.
    /// </summary>
    public class Plugin : MonoBehaviour
    {
        public const string Guid = "com.l1lith.cotl.remoteplayenhanced";
        public const string Name = "Remote Play Enhanced";
        public const string Version = "0.4.0";
        internal const string KnownUnityVersion = "2022.3.62f2";

        internal static ModLog Log;
        internal static ModConfig Settings;
        internal static bool CotlmpPresent;
        internal static string UnityVersion = "unknown";
        internal static string AssemblyVersion = "unknown";
        internal static bool KnownBuild;
        internal static string ModDirectory = ".";

        private static bool _tickFailureLogged;
        private static bool _awakeCompleted;
        private static bool _lastReportedResized;
        private static bool _firstUpdateLogged;
        private static bool _featuresInstalled;
        private static bool _installStarted;

        private void Awake()
        {
            if (_awakeCompleted)
                return;
            _awakeCompleted = true;

            ModDirectory = ResolveModDirectory();
            Log = new ModLog(Path.Combine(ModDirectory, "RemotePlayEnhanced.log"));
            Log.LogInfo(
                Name + " " + Version + " loading from " + ModDirectory
                + " (build " + BuildId() + ")");

            IntroSkipFeature.Install();
            TelemetryFeature.Install();

            string cotlmpPath;
            CotlmpPresent = DetectCotlmp(out cotlmpPath);
            if (CotlmpPresent)
            {
                Log.LogWarning("COTLMP detected at " + cotlmpPath);
                Log.LogWarning("Co-op patches will stay disabled while COTLMP is installed.");
            }

            try
            {
                Settings = ModConfig.Load(Path.Combine(ModDirectory, "config.cfg"));
            }
            catch (Exception e)
            {
                Log.LogError("Could not load config.cfg; using defaults: " + e);
                Settings = ModConfig.Defaults();
            }

            UnityVersion = Application.unityVersion ?? "unknown";
            AssemblyVersion = ResolveGameAssemblyVersion();
            KnownBuild = UnityVersion == KnownUnityVersion;
            if (!KnownBuild)
            {
                Log.LogWarning(
                    "Unknown Unity build " + UnityVersion + " (known good: "
                    + KnownUnityVersion + "); trying every target best-effort.");
            }

            Log.LogInfo("Plugin awake; waiting for gameplay before installing features");
        }

        private void Start()
        {
            Log.LogInfo("Plugin started");
            StartCoroutine(InstallWhenReady());
        }

        private IEnumerator InstallWhenReady()
        {
            if (_installStarted)
                yield break;
            _installStarted = true;

            float deadline = Time.realtimeSinceStartup + 20f;
            while (!IsGameReady() && Time.realtimeSinceStartup < deadline)
                yield return new WaitForSecondsRealtime(0.5f);

            if (!IsGameReady())
                Log.LogWarning("Game readiness timed out; installing features best-effort.");

            InstallFeatures();
        }

        private void InstallFeatures()
        {
            if (_featuresInstalled)
                return;

            FourPlayerFeature.Install(CotlmpPresent);
            SplitScreenFeature.Install(CotlmpPresent);
            DialogueNoFreezeFeature.Install(CotlmpPresent);
            BulkTitheFeature.Install(CotlmpPresent);
            LandPurchaseFeature.Install(CotlmpPresent);
            PauseMenuState.Install();
            FreeEverythingFeature.Install();
            FastActionsFeature.Install();
            ModSettingsMenuFeature.Install();
            FollowerInteractionUiFeature.Install();
            UpgradeTreeFeature.Install();
            InteractionAccessFeature.Install();
            FollowerLevelUpFeature.Install();
            CameraGuardFeature.Install();
            CullingFeature.Install();
            SpineLodFeature.Install();
            TelemetryFeature.InstallPatches();

            _featuresInstalled = true;
            WriteCapabilityReport();
            _lastReportedResized = FourPlayerFeature.Resized;
            Log.LogInfo("Feature installation complete");
        }

        private static bool IsGameReady()
        {
            try
            {
                if (Camera.main == null)
                    return false;

                Type playerFarming = AccessTools.TypeByName("PlayerFarming");
                if (playerFarming == null)
                    return false;

                FieldInfo playersField = AccessTools.Field(playerFarming, "players");
                if (playersField == null)
                    return false;

                var players = playersField.GetValue(null) as ICollection;
                return players != null && players.Count > 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void Update()
        {
            IntroSkipFeature.Tick();
            TelemetryFeature.Tick();

            if (Settings == null || !_featuresInstalled)
                return;

            if (!_firstUpdateLogged)
            {
                _firstUpdateLogged = true;
                Log.LogInfo("Update loop running");
            }

            try
            {
                PauseMenuState.Tick();
                FreeEverythingFeature.Tick();
                FastActionsFeature.Tick();
                CheatProfiles.Tick();

                // Nothing the mod does on a key press or on a timer may act while
                // the pause menu is up: the world is held at time scale 0 and the
                // player update is skipped, and the mod has to match that.
                bool paused = PauseMenuState.IsOpen;

                if (Settings.EnableAutoHotJoin.Value && !paused)
                    FourPlayerFeature.Tick();

                DialogueNoFreezeFeature.Tick(Settings);
                LandPurchaseFeature.Tick();
                ModSettingsMenuFeature.Tick();
                UpgradeTreeFeature.Tick();
                if (!paused)
                    FollowerLevelUpFeature.Tick();

                if (!paused
                    && Settings.EnableBulkTithes.Value
                    && Settings.BulkTitheKey.Value.IsDown())
                {
                    BulkTitheFeature.Activate(Settings);
                }

                if (FourPlayerFeature.Resized != _lastReportedResized)
                {
                    _lastReportedResized = FourPlayerFeature.Resized;
                    WriteCapabilityReport();
                }
            }
            catch (Exception e)
            {
                LogTickFailure(e);
            }
        }

        private void LateUpdate()
        {
            if (Settings == null || !_featuresInstalled)
                return;

            try
            {
                // A pause menu that closed during Update restores its held
                // time scale before the viewports and local UI tick this frame.
                PauseMenuState.Tick();
                // Drive the viewports first so UI localisation sees this frame's
                // camera rects, then place player-local UI inside its viewport.
                SplitScreenFeature.Tick(Settings, Time.deltaTime);
                FollowerInteractionUiFeature.Tick();
                CullingFeature.Tick();
                // Late pass keeps cloned TMP labels from being overwritten by
                // their own Start/OnEnable localisation before rendering.
                ModSettingsMenuFeature.Tick();
            }
            catch (Exception e)
            {
                LogTickFailure(e);
            }
        }

        private static void LogTickFailure(Exception e)
        {
            if (_tickFailureLogged)
                return;

            _tickFailureLogged = true;
            Log.LogError("Tick failed; the remaining features keep running: " + e);
        }

        private void OnDestroy()
        {
            SplitScreenFeature.Shutdown();
            DialogueNoFreezeFeature.Shutdown();
            BulkTitheFeature.Shutdown();
            LandPurchaseFeature.Shutdown();
            ModSettingsMenuFeature.Shutdown();
            PauseMenuState.Shutdown();
            FreeEverythingFeature.Shutdown();
            FastActionsFeature.Shutdown();
            UpgradeTreeFeature.Shutdown();
            InteractionAccessFeature.Shutdown();

            if (Log != null)
                Log.Shutdown();
        }

        /// <summary>
        /// Short module id of the loaded assembly. It makes a stale DLL obvious in
        /// the log, which matters because the desktop app deploys its own bundle.
        /// </summary>
        private static string BuildId()
        {
            try
            {
                Guid id = Assembly.GetExecutingAssembly().ManifestModule.ModuleVersionId;
                return id.ToString("N").Substring(0, 8);
            }
            catch (Exception)
            {
                return "unknown";
            }
        }

        private static string ResolveModDirectory()
        {
            try
            {
                string location = Assembly.GetExecutingAssembly().Location;
                string directory = Path.GetDirectoryName(location);
                if (!string.IsNullOrEmpty(directory))
                    return directory;
            }
            catch (Exception)
            {
                // Fall through to the process directory.
            }
            return Directory.GetCurrentDirectory();
        }

        private static void WriteCapabilityReport()
        {
            try
            {
                Directory.CreateDirectory(ModDirectory);
                string path = Path.Combine(ModDirectory, "capabilities.json");
                string report = CapabilityReport.Build(
                    FourPlayerFeature.MaxPlayers,
                    CotlmpPresent,
                    BuildFeatureStatuses(),
                    UnityVersion,
                    AssemblyVersion,
                    KnownBuild);

                File.WriteAllText(path, report, new UTF8Encoding(false));
                Log.LogInfo("Capability report written to " + path);
            }
            catch (Exception e)
            {
                Log.LogWarning("Could not write the capability report: " + e.Message);
            }
        }

        private static string ResolveGameAssemblyVersion()
        {
            try
            {
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (assembly.GetName().Name != "Assembly-CSharp")
                        continue;

                    Version version = assembly.GetName().Version;
                    return version != null ? version.ToString() : "unknown";
                }
            }
            catch (Exception)
            {
                // Never let diagnostics break startup.
            }

            return "unknown";
        }

        private static FeatureStatus[] BuildFeatureStatuses()
        {
            string fourPlayerState;
            if (CotlmpPresent)
                fourPlayerState = FeatureStatus.Unavailable;
            else if (FourPlayerFeature.Resized && FourPlayerFeature.HotJoinAvailable)
                fourPlayerState = FeatureStatus.Active;
            else if (FourPlayerFeature.HotJoinAvailable || FourPlayerFeature.Resized)
                fourPlayerState = FeatureStatus.Degraded;
            else
                fourPlayerState = FeatureStatus.Unavailable;

            string splitState;
            string splitReason;
            if (!Settings.EnableSplitScreen.Value)
            {
                splitState = FeatureStatus.Unavailable;
                splitReason = "disabled in config";
            }
            else if (SplitScreenFeature.Active)
            {
                splitState = FeatureStatus.Active;
                splitReason = SplitScreenFeature.Reason;
            }
            else
            {
                splitState = FeatureStatus.Unavailable;
                splitReason = SplitScreenFeature.Reason ?? "camera director unavailable";
            }

            string dialogueState;
            string dialogueReason;
            if (!Settings.EnableDialogueFree.Value)
            {
                dialogueState = FeatureStatus.Unavailable;
                dialogueReason = "disabled in config";
            }
            else if (DialogueNoFreezeFeature.Active)
            {
                dialogueState = FeatureStatus.Active;
                dialogueReason = DialogueNoFreezeFeature.Reason;
            }
            else
            {
                dialogueState = FeatureStatus.Unavailable;
                dialogueReason = DialogueNoFreezeFeature.Reason ?? "conversation patches unavailable";
            }

            return new[]
            {
                new FeatureStatus(FourPlayerFeature.Id, fourPlayerState, FourPlayerFeature.Reason),
                new FeatureStatus(
                    "per-player-hud",
                    FeatureStatus.Degraded,
                    "vanilla HUD has two heart groups; guests 3-4 share the second"),
                new FeatureStatus(SplitScreenFeature.Id, splitState, splitReason),
                new FeatureStatus(DialogueNoFreezeFeature.Id, dialogueState, dialogueReason),
                new FeatureStatus(
                    IntroSkipFeature.Id,
                    IntroSkipFeature.Active ? FeatureStatus.Active : FeatureStatus.Unavailable,
                    IntroSkipFeature.Reason ?? "intro skip unavailable"),
                new FeatureStatus(
                    TelemetryFeature.Id,
                    TelemetryFeature.Active ? FeatureStatus.Active : FeatureStatus.Unavailable,
                    TelemetryFeature.Reason ?? "telemetry disable unavailable"),
                new FeatureStatus(
                    FollowerInteractionUiFeature.Id,
                    FollowerInteractionUiFeature.Active
                        ? FeatureStatus.Active
                        : FeatureStatus.Unavailable,
                    FollowerInteractionUiFeature.Reason
                        ?? "local follower UI unavailable"),
                new FeatureStatus(
                    CameraGuardFeature.Id,
                    CameraGuardFeature.Active
                        ? FeatureStatus.Active
                        : FeatureStatus.Unavailable,
                    CameraGuardFeature.Reason ?? "camera guard unavailable"),
                new FeatureStatus(
                    CullingFeature.Id,
                    CullingFeature.Active
                        ? FeatureStatus.Active
                        : FeatureStatus.Unavailable,
                    CullingFeature.Reason ?? "area culling unavailable"),
                new FeatureStatus(
                    BulkTitheFeature.Id,
                    !Settings.EnableBulkTithes.Value
                        ? FeatureStatus.Unavailable
                        : (BulkTitheFeature.Active ? FeatureStatus.Active : FeatureStatus.Unavailable),
                    !Settings.EnableBulkTithes.Value
                        ? "disabled in config"
                        : (BulkTitheFeature.Reason ?? "tithe members unavailable")),
                new FeatureStatus(
                    LandPurchaseFeature.Id,
                    !Settings.EnableCoopLandPurchase.Value
                        ? FeatureStatus.Unavailable
                        : (LandPurchaseFeature.Active ? FeatureStatus.Active : FeatureStatus.Unavailable),
                    !Settings.EnableCoopLandPurchase.Value
                        ? "disabled in config"
                        : (LandPurchaseFeature.Reason ?? "land purchase patches unavailable")),
                new FeatureStatus(
                    FastActionsFeature.Id,
                    FastActionsFeature.Active
                        ? FeatureStatus.Active
                        : FeatureStatus.Unavailable,
                    FastActionsFeature.Reason ?? "instant actions unavailable"),
                new FeatureStatus(
                    FreeEverythingFeature.Id,
                    FreeEverythingFeature.Active
                        ? FeatureStatus.Active
                        : FeatureStatus.Unavailable,
                    FreeEverythingFeature.Reason ?? "free mode unavailable"),
                new FeatureStatus(
                    InteractionAccessFeature.Id,
                    InteractionAccessFeature.Active
                        ? FeatureStatus.Active
                        : FeatureStatus.Unavailable,
                    InteractionAccessFeature.Reason ?? "interaction access unavailable"),
                new FeatureStatus(
                    FollowerLevelUpFeature.Id,
                    FollowerLevelUpFeature.Active
                        ? FeatureStatus.Active
                        : FeatureStatus.Unavailable,
                    FollowerLevelUpFeature.Reason ?? "follower auto level-up unavailable"),
                new FeatureStatus(
                    UpgradeTreeFeature.Id,
                    UpgradeTreeFeature.Active
                        ? FeatureStatus.Active
                        : FeatureStatus.Unavailable,
                    UpgradeTreeFeature.Reason ?? "upgrade tree helpers unavailable"),
                new FeatureStatus(
                    PauseMenuState.Id,
                    PauseMenuState.Active
                        ? FeatureStatus.Active
                        : FeatureStatus.Unavailable,
                    PauseMenuState.Reason ?? "pause state unavailable"),
                new FeatureStatus(
                    ModSettingsMenuFeature.Id,
                    !Settings.EnableInGameSettings.Value
                        ? FeatureStatus.Unavailable
                        : (ModSettingsMenuFeature.Active ? FeatureStatus.Active : FeatureStatus.Unavailable),
                    !Settings.EnableInGameSettings.Value
                        ? "disabled in config"
                        : (ModSettingsMenuFeature.Reason ?? "pause menu entry unavailable"))
            };
        }

        private static bool DetectCotlmp(out string path)
        {
            string gameRoot = Path.GetFullPath(Path.Combine(ModDirectory, ".."));
            string bepinexPlugin = Path.Combine(
                gameRoot, "BepInEx", "plugins", "COTLMP");
            if (Directory.Exists(bepinexPlugin))
            {
                path = bepinexPlugin;
                return true;
            }

            path = Path.Combine(gameRoot, "COTLMP");
            return Directory.Exists(path);
        }
    }
}
