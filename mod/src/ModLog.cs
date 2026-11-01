using System;
using System.IO;
using UnityEngine;

namespace RemotePlayEnhanced
{
    /// <summary>
    /// Standalone logger: writes next to the mod and mirrors to the Unity log.
    /// The method names deliberately match the old log surface so feature code
    /// did not need to change.
    ///
    /// The first version opened, appended and closed the file for every line, so
    /// anything that logged per frame (a broken state check, a retry loop) turned
    /// into a file round-trip per frame and a visible stutter. The writer stays
    /// open now, and an identical message repeating inside a short window is
    /// collapsed into a count.
    /// </summary>
    internal sealed class ModLog
    {
        /// <summary>Identical messages closer than this are counted, not written.</summary>
        private const double RepeatWindowMs = 1000;

        private readonly string _path;
        private StreamWriter _writer;
        private string _lastMessage;
        private DateTime _lastAt;
        private int _repeats;

        internal ModLog(string path)
        {
            _path = path;
        }

        internal void LogInfo(string message)
        {
            Write("INFO", message);
        }

        internal void LogWarning(string message)
        {
            Write("WARN", message);
        }

        internal void LogError(string message)
        {
            Write("ERROR", message);
        }

        internal void Shutdown()
        {
            try
            {
                if (_writer != null)
                    _writer.Dispose();
            }
            catch (Exception)
            {
                // Shutting down; nothing useful left to do.
            }
            _writer = null;
        }

        private void Write(string level, string message)
        {
            if (message == null)
                message = string.Empty;

            try
            {
                if (Suppressed(message))
                    return;

                Emit(level, message);
            }
            catch (Exception)
            {
                // Logging must never break the mod.
            }
        }

        /// <summary>
        /// True while the same message keeps repeating. The first one is written,
        /// then a single count line when the repeat stops, so a per-frame loop
        /// costs one write per second instead of one per frame.
        /// </summary>
        private bool Suppressed(string message)
        {
            DateTime now = DateTime.UtcNow;

            if (message == _lastMessage
                && (now - _lastAt).TotalMilliseconds < RepeatWindowMs)
            {
                _repeats++;
                _lastAt = now;
                return true;
            }

            if (_repeats > 0)
            {
                Emit("INFO", "previous message repeated " + _repeats + " more time(s)");
                _repeats = 0;
            }

            _lastMessage = message;
            _lastAt = now;
            return false;
        }

        private void Emit(string level, string message)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                          + " [" + level + "] " + message;

            try
            {
                if (_writer == null)
                    _writer = new StreamWriter(_path, true) { AutoFlush = true };
                _writer.WriteLine(line);
            }
            catch (Exception)
            {
                // A rotated or locked log must not break anything: drop the handle
                // so the next line opens a fresh one.
                Shutdown();
            }

            try
            {
                Debug.Log("[RemotePlayEnhanced] " + message);
            }
            catch (Exception)
            {
                // Unity may not be ready during early bootstrap.
            }
        }
    }
}
