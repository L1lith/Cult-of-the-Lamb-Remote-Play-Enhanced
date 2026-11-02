using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;

namespace RemotePlayEnhanced
{
    /// <summary>
    /// Keeps the cheat toggles per save slot.
    ///
    /// Cheats are deliberately not global: enabling them in one save must not carry
    /// into another. The slot comes from the game's own `SaveAndLoad.SAVE_SLOT`, and
    /// each slot gets a section in `cheats.cfg` beside the mod, so the settings follow
    /// the save rather than the installation.
    ///
    /// The file is written by hand rather than with the config writer, which only
    /// knows the fixed sections of `config.cfg`.
    /// </summary>
    internal static class CheatProfiles
    {
        private const string FileName = "cheats.cfg";

        private static readonly Dictionary<string, Dictionary<string, string>> Slots =
            new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

        private static FieldInfo _saveSlotField;
        private static int _lastSlot = int.MinValue;
        private static bool _resolved;

        private static string FilePath
        {
            get { return Path.Combine(Plugin.ModDirectory, FileName); }
        }

        internal static int CurrentSlot()
        {
            if (!_resolved)
            {
                _resolved = true;
                Type saveAndLoad = AccessTools.TypeByName("SaveAndLoad");
                _saveSlotField = saveAndLoad == null
                    ? null
                    : AccessTools.Field(saveAndLoad, "SAVE_SLOT");
            }

            if (_saveSlotField == null)
                return -1;

            try
            {
                object value = _saveSlotField.GetValue(null);
                return value == null ? -1 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return -1;
            }
        }

        /// <summary>
        /// Applies the stored cheats for the current slot when the slot changes, so
        /// loading a different save swaps its profile in automatically.
        /// </summary>
        internal static void Tick()
        {
            if (Plugin.Settings == null)
                return;

            int slot = CurrentSlot();
            if (slot == _lastSlot)
                return;

            _lastSlot = slot;
            Apply(slot);
        }

        internal static void Apply(int slot)
        {
            if (slot < 0 || Plugin.Settings == null)
                return;

            Read();

            if (!Slots.ContainsKey(SlotKey(slot)))
            {
                // A save with no profile yet: cheats start off, and the player is
                // told once rather than silently inheriting another save's state.
                Plugin.Settings.FreeEverything.Value = false;
                Plugin.Settings.FastActions.Value = false;
                Plugin.Log.LogInfo("CheatProfiles: slot " + slot + " has no profile; cheats off");
                return;
            }

            Dictionary<string, string> values = Slots[SlotKey(slot)];

            Plugin.Settings.FreeEverything.Value = ReadBool(values, "FreeEverything");
            Plugin.Settings.FastActions.Value = ReadBool(values, "FastActions");

            Plugin.Log.LogInfo(
                "CheatProfiles: slot " + slot + " -> free="
                + Plugin.Settings.FreeEverything.Value
                + " fast=" + Plugin.Settings.FastActions.Value);
        }

        /// <summary>Writes the current cheats into the current slot's section.</summary>
        internal static void Save()
        {
            if (Plugin.Settings == null)
                return;

            int slot = CurrentSlot();
            if (slot < 0)
                return;

            string key = SlotKey(slot);
            if (!Slots.TryGetValue(key, out Dictionary<string, string> values))
            {
                values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                Slots[key] = values;
            }

            values["FreeEverything"] = Bool(Plugin.Settings.FreeEverything.Value);
            values["FastActions"] = Bool(Plugin.Settings.FastActions.Value);

            Write();
            _lastSlot = slot;
        }

        private static string SlotKey(int slot)
        {
            return slot.ToString(CultureInfo.InvariantCulture);
        }

        private static bool ReadBool(Dictionary<string, string> values, string key)
        {
            string raw;
            if (!values.TryGetValue(key, out raw))
                return false;

            return raw.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        private static string Bool(bool value)
        {
            return value ? "true" : "false";
        }

        private static void Read()
        {
            Slots.Clear();

            try
            {
                if (!File.Exists(FilePath))
                    return;

                string section = null;

                foreach (string rawLine in File.ReadAllLines(FilePath))
                {
                    string line = rawLine.Trim().TrimStart('\uFEFF');
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";"))
                        continue;

                    if (line.StartsWith("[") && line.EndsWith("]"))
                    {
                        section = line.Substring(1, line.Length - 2).Trim();
                        if (!Slots.ContainsKey(section))
                            Slots[section] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                        continue;
                    }

                    int equals = line.IndexOf('=');
                    if (equals < 0 || section == null)
                        continue;

                    string key = line.Substring(0, equals).Trim();
                    string value = line.Substring(equals + 1).Trim();

                    if (key.Length > 0)
                        Slots[section][key] = value;
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("CheatProfiles: could not read: " + e.Message);
            }
        }

        private static void Write()
        {
            try
            {
                var text = new StringBuilder();
                text.AppendLine("## Remote Play Enhanced cheat settings, per save slot.");
                text.AppendLine("## One section per slot: [1] is save slot 1.");
                text.AppendLine();

                foreach (KeyValuePair<string, Dictionary<string, string>> slot in Slots)
                {
                    text.Append('[').Append(slot.Key).AppendLine("]");
                    text.Append("FreeEverything = ").AppendLine(
                        slot.Value.TryGetValue("FreeEverything", out string free) ? free : "false");
                    text.Append("FastActions = ").AppendLine(
                        slot.Value.TryGetValue("FastActions", out string fast) ? fast : "false");
                    text.AppendLine();
                }

                Directory.CreateDirectory(Plugin.ModDirectory);
                File.WriteAllText(FilePath, text.ToString(), new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("CheatProfiles: could not write: " + e.Message);
            }
        }
    }
}
