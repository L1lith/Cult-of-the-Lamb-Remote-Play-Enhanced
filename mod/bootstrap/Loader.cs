using System;
using System.IO;
using System.Reflection;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Doorstop
{
    /// <summary>
    /// Doorstop entry point. Doorstop 4.5 calls <see cref="Entrypoint.Start"/>;
    /// Doorstop 3 calls <see cref="Main"/>. Unity then calls the
    /// runtime-initialize method once the engine is ready.
    /// </summary>
    public static class Loader
    {
        private static string _modDirectory;
        private static string _logPath;
        private static bool _componentAdded;
        private static bool _sceneHookInstalled;

        public static void Main(string[] args)
        {
            _modDirectory = ResolveModDirectory();
            _logPath = Path.Combine(_modDirectory, "bootstrap.log");
            Log("Doorstop entered; mod directory " + _modDirectory);

            AppDomain.CurrentDomain.AssemblyResolve += ResolveAssembly;
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;

            // Do not touch Unity objects here. Doorstop calls this before
            // Unity's GameObject system exists; the hook is installed from
            // BeforeSceneLoad or once Assembly-CSharp has loaded.
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void BeforeSceneLoad()
        {
            Log("BeforeSceneLoad reached");
            TelemetryGuard.Disable(Log);
            TryInstallSceneHook();

            // Load the mod assembly early so its references are available when
            // the component is created. Do not touch game types yet.
            try
            {
                Assembly.LoadFrom(Path.Combine(_modDirectory, "RemotePlayEnhanced.dll"));
                Log("Mod assembly preloaded");
            }
            catch (Exception e)
            {
                Log("Mod preload failed: " + e);
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void AfterSceneLoad()
        {
            Log("AfterSceneLoad reached");
            TelemetryGuard.Disable(Log);
            TryInstallSceneHook();
            StartMod();
        }

        private static void TryInstallSceneHook()
        {
            if (_sceneHookInstalled)
                return;

            try
            {
                SceneManager.sceneLoaded += OnSceneLoaded;
                _sceneHookInstalled = true;
                Log("Scene load hook installed");
            }
            catch (Exception e)
            {
                Log("Scene hook failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            Log("Scene loaded: " + scene.name);
            TelemetryGuard.Disable(Log);
            StartMod();
        }

        private static void StartMod()
        {
            if (_componentAdded)
                return;

            try
            {
                Log("Loading mod assembly");
                Assembly mod = Assembly.LoadFrom(
                    Path.Combine(_modDirectory, "RemotePlayEnhanced.dll"));
                Log("Mod assembly loaded");

                Type plugin = mod.GetType("RemotePlayEnhanced.Plugin", true);
                Log("Plugin type resolved");

                GameObject host = new GameObject("RemotePlayEnhanced");
                Log("Host created");
                UnityEngine.Object.DontDestroyOnLoad(host);
                host.AddComponent(plugin);
                _componentAdded = true;
                Log("Mod component added");
            }
            catch (Exception e)
            {
                Log("Mod start failed: " + e);
            }
        }

        private static void OnAssemblyLoad(object sender, AssemblyLoadEventArgs args)
        {
            if (_componentAdded)
                return;

            try
            {
                if (args.LoadedAssembly.GetName().Name == "Assembly-CSharp")
                {
                    Log("Assembly-CSharp loaded; waiting for a scene");
                    TryInstallSceneHook();
                }
            }
            catch (Exception e)
            {
                Log("Assembly load handler failed: " + e);
            }
        }

        private static Assembly ResolveAssembly(object sender, ResolveEventArgs args)
        {
            try
            {
                string name = new AssemblyName(args.Name).Name;
                if (string.IsNullOrEmpty(name))
                    return null;

                string candidate = Path.Combine(_modDirectory, name + ".dll");
                if (File.Exists(candidate))
                    return Assembly.LoadFrom(candidate);
            }
            catch (Exception e)
            {
                Log("Assembly resolve failed for " + args.Name + ": " + e.Message);
            }

            return null;
        }

        private static string ResolveModDirectory()
        {
            try
            {
                string invoked = Environment.GetEnvironmentVariable("DOORSTOP_INVOKE_DLL_PATH");
                if (!string.IsNullOrEmpty(invoked))
                {
                    string full = Path.GetFullPath(invoked);
                    if (File.Exists(full))
                        return Path.GetDirectoryName(full);
                }

                string process = Environment.GetEnvironmentVariable("DOORSTOP_PROCESS_PATH");
                if (!string.IsNullOrEmpty(process))
                    return Path.Combine(Path.GetDirectoryName(process), "RemotePlayEnhanced");

                string location = Assembly.GetExecutingAssembly().Location;
                if (!string.IsNullOrEmpty(location))
                    return Path.GetDirectoryName(location);
            }
            catch (Exception)
            {
                // Fall through.
            }

            return Directory.GetCurrentDirectory();
        }

        internal static void Log(string message)
        {
            try
            {
                File.AppendAllText(
                    _logPath,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message
                    + Environment.NewLine);
            }
            catch (Exception)
            {
                // Bootstrap logging must never throw.
            }
        }
    }

    /// <summary>
    /// Doorstop 4 entry point; Doorstop 3 still uses Loader.Main.
    /// </summary>
    public static class Entrypoint
    {
        public static void Start()
        {
            Loader.Main(new string[0]);
        }
    }
}
