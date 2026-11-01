using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Events;

namespace RemotePlayEnhanced
{
    /// <summary>
    /// A "MOD SETTINGS" entry in the pause menu, directly below the vanilla
    /// Settings button, that opens a small tabbed page for the mod's own
    /// options.
    ///
    /// The game's menus are prefabs: the settings screen is a fixed set of five
    /// page controllers, so adding a sixth tab there would mean cloning and
    /// rewiring a whole page. Instead the button and the page are clones of the
    /// pause menu's own button column, which keeps the font, spacing, sounds and
    /// selectable setup identical to the vanilla menu without touching it.
    ///
    /// The page is four tabs (Co-op, Camera, Dialogue, Tithes), a tab row that
    /// cycles on confirm, one row per option and a Back row. Option changes are
    /// written to config.cfg immediately. If any target is missing the feature
    /// reports unavailable and leaves the pause menu untouched.
    /// </summary>
    internal static class ModSettingsMenuFeature
    {
        internal const string Id = "in-game-settings";

        internal static bool Active { get; private set; }
        internal static string Reason { get; private set; }

        private const string ButtonName = "RPE_ModSettingsButton";
        private const string PanelName = "RPE_ModSettingsPanel";
        private const int LabelEnforceMs = 250;

        private static readonly string[] TabNames =
        {
            "CO-OP", "CAMERA", "DIALOGUE", "TITHES", "CHEATS",
        };

        private static readonly float[] MergePresets = { 4f, 6f, 8f, 10f, 12f, 14f, 16f };
        private static readonly float[] SplitPresets = { 6f, 8f, 10f, 12f, 14f, 18f, 22f };
        private static readonly int[] TransitionPresets = { 100, 150, 250, 350, 500, 750 };
        private static readonly int[] DwellPresets = { 0, 250, 500, 750, 1000, 1500 };
        private static readonly float[] PaddingPresets = { 0f, 0.5f, 1f, 1.5f, 2f, 3f, 4f };
        private static readonly float[] MaxSizePresets = { 10f, 12f, 16f, 20f, 24f, 32f };
        private static readonly float[] ExitRadiusPresets = { 3f, 4f, 6f, 8f, 10f, 14f };
        private static readonly float[] TitheRadiusPresets = { 4f, 6f, 8f, 10f, 12f, 16f };
        private static readonly float[] TitheCooldownPresets = { 0.5f, 1f, 2f, 3f, 5f, 10f };
        private static readonly KeyCode[] KeyPresets =
        {
            KeyCode.T, KeyCode.Y, KeyCode.G, KeyCode.H, KeyCode.F1, KeyCode.F2, KeyCode.F3,
        };

        private sealed class Row
        {
            internal GameObject GameObject;
            internal Component Text;
            internal Func<string> Label;
        }

        private static Harmony _harmony;
        private static bool _open;
        private static int _tab;
        private static int _lastEnforce;

        private static GameObject _injectedButton;
        private static Component _injectedText;
        private static string _injectedLabel;
        private static Component _settingsButton;
        private static GameObject _panel;
        private static GameObject _vanillaColumn;
        private static readonly List<GameObject> RowButtons = new List<GameObject>(16);
        private static int _rowCursor;

        private static bool _loggedFailure;
        private static bool _loggedNoRows;
        private static bool _loggedPage;
        private static PropertyInfo _interactableProperty;
        private static FieldInfo _navModeField;
        private static FieldInfo _navUpField;
        private static FieldInfo _navDownField;
        private static FieldInfo _navLeftField;
        private static FieldInfo _navRightField;
        private static readonly List<KeyValuePair<Component, bool>> DisabledSelectables =
            new List<KeyValuePair<Component, bool>>(24);
        private static readonly List<Row> Rows = new List<Row>(14);

        private static FieldInfo _settingsButtonField;
        private static Type _buttonType;
        private static PropertyInfo _onClickProperty;
        private static Type _selectableType;
        private static PropertyInfo _navigationProperty;
        private static Type _tmpTextType;
        private static PropertyInfo _tmpTextProperty;
        private static PropertyInfo _eventSystemCurrent;
        private static MethodInfo _setSelectedGameObject;

        internal static void Install()
        {
            Active = false;
            Reason = null;
            _open = false;

            if (Plugin.Settings != null && !Plugin.Settings.EnableInGameSettings.Value)
            {
                Reason = "disabled in config";
                return;
            }

            try
            {
                Type menuType = AccessTools.TypeByName("Lamb.UI.PauseMenu.UIPauseMenuController");
                if (menuType == null)
                {
                    Reason = "UIPauseMenuController not found";
                    return;
                }

                _settingsButtonField = AccessTools.Field(menuType, "_settingsButton");
                if (_settingsButtonField == null)
                {
                    Reason = "pause menu settings button not found";
                    return;
                }

                _buttonType = AccessTools.TypeByName("UnityEngine.UI.Button");
                _selectableType = AccessTools.TypeByName("UnityEngine.UI.Selectable");
                if (_buttonType == null || _selectableType == null)
                {
                    Reason = "UnityEngine.UI not found";
                    return;
                }

                _onClickProperty = AccessTools.Property(_buttonType, "onClick");
                _navigationProperty = AccessTools.Property(_selectableType, "navigation");
                _interactableProperty = AccessTools.Property(_selectableType, "interactable");

                _tmpTextType = AccessTools.TypeByName("TMPro.TMP_Text");
                if (_tmpTextType != null)
                    _tmpTextProperty = AccessTools.Property(_tmpTextType, "text");

                Type eventSystem = AccessTools.TypeByName("UnityEngine.EventSystems.EventSystem");
                if (eventSystem != null)
                {
                    _eventSystemCurrent = AccessTools.Property(eventSystem, "current");
                    _setSelectedGameObject = AccessTools.Method(
                        eventSystem, "SetSelectedGameObject", new[] { typeof(GameObject) });
                }

                if (_tmpTextType == null || _onClickProperty == null)
                {
                    Reason = "pause menu text/button hooks not found";
                    return;
                }

                MethodInfo onEnable = AccessTools.Method(menuType, "OnEnable");
                MethodInfo onCancel = AccessTools.Method(menuType, "OnCancelButtonInput");
                if (onEnable == null || onCancel == null)
                {
                    Reason = "pause menu entry points not found";
                    return;
                }

                _harmony = new Harmony(Plugin.Guid + ".in-game-settings");

                _harmony.Patch(
                    onEnable,
                    postfix: new HarmonyMethod(Resolve("OnEnablePostfix")));
                _harmony.Patch(
                    onCancel,
                    prefix: new HarmonyMethod(Resolve("OnCancelPrefix")));

                Type menuBase = AccessTools.TypeByName("Lamb.UI.UIMenuBase");
                MethodInfo hide = menuBase == null ? null : AccessTools.Method(menuBase, "Hide");
                if (hide != null)
                {
                    _harmony.Patch(
                        hide,
                        postfix: new HarmonyMethod(Resolve("HidePostfix")));
                }

                Active = true;
                Reason = "mod settings entry in the pause menu";
                Plugin.Log.LogInfo("InGameSettings: " + Reason);
            }
            catch (Exception e)
            {
                Active = false;
                Reason = "reflection failed: " + e.GetType().Name + ": " + e.Message;
                Plugin.Log.LogWarning("InGameSettings: " + Reason);
            }
        }

        private static MethodInfo Resolve(string name)
        {
            return typeof(ModSettingsMenuFeature).GetMethod(
                name, BindingFlags.Static | BindingFlags.NonPublic);
        }

        // ---------------------------------------------------------------- hooks

        private static void OnEnablePostfix(object __instance)
        {
            if (!Active)
                return;

            try
            {
                Inject(__instance as Component);
            }
            catch (Exception e)
            {
                LogOnce(e);
            }
        }

        private static bool OnCancelPrefix()
        {
            if (!Active || !_open)
                return true;

            ClosePanel();
            return false;
        }

        private static void HidePostfix()
        {
            if (_open || _panel != null)
                ResetState();
        }

        // --------------------------------------------------------- injection

        private static void Inject(Component menu)
        {
            if (menu == null)
                return;

            Component settings = _settingsButtonField.GetValue(menu) as Component;
            if (settings == null)
                return;

            Transform column = settings.transform.parent;
            if (column == null)
                return;

            _settingsButton = settings;
            _injectedLabel = "MOD SETTINGS";

            // The button can already exist: the menu was re-enabled, or the
            // template it was copied from carried a clone. Runtime listeners do
            // not survive a copy, so re-wire the entry every time.
            Transform existing = column.Find(ButtonName);
            if (existing != null)
            {
                _injectedButton = existing.gameObject;
                _injectedText = FindText(_injectedButton);
                SetText(_injectedText, _injectedLabel);
                Wire(_injectedButton, Open);
                return;
            }

            GameObject clone = UnityEngine.Object.Instantiate(settings.gameObject, column, false);
            clone.name = ButtonName;
            clone.transform.SetSiblingIndex(settings.transform.GetSiblingIndex() + 1);

            _injectedButton = clone;
            _injectedText = FindText(clone);
            _injectedLabel = "MOD SETTINGS";
            SetText(_injectedText, _injectedLabel);

            Wire(clone, Open);

            clone.SetActive(settings.gameObject.activeSelf);
        }

        // ------------------------------------------------------------ the page

        private static void Open()
        {
            try
            {
                if (_open)
                    return;

                if (_settingsButton == null)
                    return;

                Transform column = _settingsButton.transform.parent;
                if (column == null)
                    return;

                // The clone must be a *sibling* of the vanilla column, not a child:
                // the column is hidden while the page is up, and a child would go
                // with it. That mistake is what made the page look empty.
                Transform holder = column.parent;
                if (holder == null)
                {
                    Plugin.Log.LogWarning(
                        "InGameSettings: the settings column has no parent to host the page.");
                    return;
                }

                _vanillaColumn = column.gameObject;

                GameObject panel = UnityEngine.Object.Instantiate(_vanillaColumn, holder, false);
                panel.name = PanelName;
                panel.transform.SetSiblingIndex(column.GetSiblingIndex() + 1);

                _panel = panel;
                CollectRows(panel);

                if (RowButtons.Count == 0)
                {
                    // Nothing to label; leave the vanilla menu alone.
                    UnityEngine.Object.Destroy(panel);
                    ResetState();
                    return;
                }

                _open = true;
                _tab = 0;
                _vanillaColumn.SetActive(false);

                DisableOtherSelectables();
                BuildPage();
            }
            catch (Exception e)
            {
                LogOnce(e);
                ResetState();
            }
        }

        private static void ClosePanel()
        {
            if (!_open)
                return;

            _open = false;
            HideRows();
            RestoreSelectables();

            if (_panel != null)
                UnityEngine.Object.Destroy(_panel);
            _panel = null;
            RowButtons.Clear();
            _rowCursor = 0;

            if (_vanillaColumn != null)
                _vanillaColumn.SetActive(true);
            _vanillaColumn = null;

            Select(_settingsButton == null ? null : _settingsButton.gameObject);
        }

        private static void ResetState()
        {
            _open = false;
            HideRows();
            RestoreSelectables();

            if (_panel != null)
                UnityEngine.Object.Destroy(_panel);
            _panel = null;
            RowButtons.Clear();
            _rowCursor = 0;

            if (_vanillaColumn != null)
                _vanillaColumn.SetActive(true);
            _vanillaColumn = null;
        }

        private static void BuildPage()
        {
            if (_panel == null || RowButtons.Count == 0)
                return;

            HideRows();

            AddRow(() => "TAB  " + TabNames[_tab] + "   (confirm: next tab)", CycleTab);

            switch (_tab)
            {
                case 0:
                    BuildCoopPage();
                    break;
                case 1:
                    BuildCameraPage();
                    break;
                case 2:
                    BuildDialoguePage();
                    break;
                case 3:
                    BuildTithePage();
                    break;
                default:
                    BuildCheatsPage();
                    break;
            }

            AddRow(() => "BACK", ClosePanel);

            if (Rows.Count == 0)
            {
                // Nothing was labelled: put the vanilla menu back rather than
                // leave an empty page on screen.
                Plugin.Log.LogWarning(
                    "InGameSettings: the page built no rows; restoring the menu.");
                ClosePanel();
                return;
            }

            if (!_loggedPage)
            {
                _loggedPage = true;
                Plugin.Log.LogInfo(
                    "InGameSettings: page open with " + RowButtons.Count
                    + " cloned rows; showing " + Rows.Count + ".");
            }

            ChainRows();
            Select(Rows[0].GameObject);
        }

        private static void BuildCoopPage()
        {
            AddToggle("Auto hot-join", Plugin.Settings.EnableAutoHotJoin);
            AddToggle("Dynamic split screen", Plugin.Settings.EnableSplitScreen);
            AddToggle("Dialogue no-freeze", Plugin.Settings.EnableDialogueFree);
            AddToggle("Bulk tithes", Plugin.Settings.EnableBulkTithes);
            AddToggle("Co-op land purchases", Plugin.Settings.EnableCoopLandPurchase);
            AddRow(() => "RESET ALL TO DEFAULTS", ResetToDefaults);
        }

        private static void BuildCameraPage()
        {
            AddFloatCycle("Merge distance", Plugin.Settings.MergeDistance, MergePresets);
            AddFloatCycle("Split distance", Plugin.Settings.SplitDistance, SplitPresets);
            AddIntCycle("Transition (ms)", Plugin.Settings.CameraTransitionMs, TransitionPresets);
            AddIntCycle("Layout dwell (ms)", Plugin.Settings.CameraStateDwellMs, DwellPresets);
            AddFloatCycle("Viewport padding", Plugin.Settings.CameraPadding, PaddingPresets);
            AddFloatCycle("Max split size", Plugin.Settings.MaxSplitSize, MaxSizePresets);
        }

        private static void BuildDialoguePage()
        {
            AddFloatCycle("Exit radius", Plugin.Settings.DialogueExitRadius, ExitRadiusPresets);
        }

        private static void BuildCheatsPage()
        {
            AddToggle("Everything is free", Plugin.Settings.FreeEverything);
        }

        private static void BuildTithePage()
        {
            AddFloatCycle("Tithe radius", Plugin.Settings.TitheRadius, TitheRadiusPresets);
            AddFloatCycle("Cooldown (s)", Plugin.Settings.TitheCooldownSeconds, TitheCooldownPresets);
            AddKeyCycle("Collect key", Plugin.Settings.BulkTitheKey);
        }

        // --------------------------------------------------------- row plumbing

        private static void AddToggle(string name, Setting<bool> setting)
        {
            AddRow(
                () => name + ": " + (setting.Value ? "ON" : "OFF"),
                () =>
                {
                    setting.Value = !setting.Value;
                    Persist(name + " = " + (setting.Value ? "on" : "off"));
                });
        }

        private static void AddFloatCycle(string name, Setting<float> setting, float[] presets)
        {
            AddRow(
                () => name + ": " + setting.Value.ToString("0.##"),
                () =>
                {
                    setting.Value = NextFloat(setting.Value, presets);
                    Persist(name + " = " + setting.Value.ToString("0.##"));
                });
        }

        private static void AddIntCycle(string name, Setting<int> setting, int[] presets)
        {
            AddRow(
                () => name + ": " + setting.Value,
                () =>
                {
                    setting.Value = NextInt(setting.Value, presets);
                    Persist(name + " = " + setting.Value);
                });
        }

        private static void AddKeyCycle(string name, Setting<KeyBinding> setting)
        {
            AddRow(
                () => name + ": " + setting.Value,
                () =>
                {
                    KeyBinding current = setting.Value;
                    int index = Array.IndexOf(KeyPresets, current.Key);
                    KeyCode next = KeyPresets[(index + 1) % KeyPresets.Length];
                    setting.Value = new KeyBinding
                    {
                        Key = next,
                        Modifiers = new KeyCode[0],
                    };
                    Persist(name + " = " + next);
                });
        }

        /// <summary>
        /// The installer app no longer edits the config, so the menu carries the
        /// "back to defaults" path too.
        /// </summary>
        private static void ResetToDefaults()
        {
            try
            {
                ModConfig defaults = ModConfig.Defaults();
                ModConfig live = Plugin.Settings;

                live.EnableAutoHotJoin.Value = defaults.EnableAutoHotJoin.Value;
                live.EnableSplitScreen.Value = defaults.EnableSplitScreen.Value;
                live.EnableDialogueFree.Value = defaults.EnableDialogueFree.Value;
                live.EnableBulkTithes.Value = defaults.EnableBulkTithes.Value;
                live.EnableCoopLandPurchase.Value = defaults.EnableCoopLandPurchase.Value;
                live.EnableInGameSettings.Value = defaults.EnableInGameSettings.Value;
                live.FreeEverything.Value = defaults.FreeEverything.Value;
                live.MergeDistance.Value = defaults.MergeDistance.Value;
                live.SplitDistance.Value = defaults.SplitDistance.Value;
                live.CameraTransitionMs.Value = defaults.CameraTransitionMs.Value;
                live.CameraStateDwellMs.Value = defaults.CameraStateDwellMs.Value;
                live.CameraPadding.Value = defaults.CameraPadding.Value;
                live.MaxSplitSize.Value = defaults.MaxSplitSize.Value;
                live.DialogueExitRadius.Value = defaults.DialogueExitRadius.Value;
                live.TitheRadius.Value = defaults.TitheRadius.Value;
                live.BulkTitheKey.Value = defaults.BulkTitheKey.Value;
                live.TitheCooldownSeconds.Value = defaults.TitheCooldownSeconds.Value;

                Persist("all settings reset to defaults");
            }
            catch (Exception e)
            {
                LogOnce(e);
            }
        }

        private static void AddRow(Func<string> label, Action action)
        {
            if (_panel == null)
                return;

            if (_rowCursor >= RowButtons.Count)
            {
                if (!_loggedNoRows)
                {
                    _loggedNoRows = true;
                    Plugin.Log.LogWarning(
                        "InGameSettings: this pause menu has only " + RowButtons.Count
                        + " rows; the tab is truncated.");
                }
                return;
            }

            GameObject row = RowButtons[_rowCursor++];
            if (row == null)
                return;

            row.SetActive(true);

            Component text = FindText(row);
            SetText(text, label());
            MakeAutomatic(row);
            Wire(row, () =>
            {
                action();
                RefreshLabels();
            });

            Rows.Add(new Row
            {
                GameObject = row,
                Text = text,
                Label = label,
            });
        }

        /// <summary>
        /// Reset the page: every cloned button goes inactive, then AddRow hands
        /// them out again from the top. The buttons themselves are never cloned
        /// or destroyed, so their layout, size and navigation stay exactly as the
        /// vanilla pause menu built them.
        /// </summary>
        /// <summary>
        /// The page is a vertical list and nothing else may take the cursor. The
        /// cloned buttons inherit the pause menu's own navigation, which points
        /// at the side column (Discord and friends), so every row gets an
        /// explicit up/down chain and no left/right neighbour. That is what
        /// stopped the selection drifting off to the right.
        /// </summary>
        private static void ChainRows()
        {
            if (_navigationProperty == null || _selectableType == null || Rows.Count == 0)
                return;

            if (_navModeField == null)
            {
                Type navType = _navigationProperty.PropertyType;
                _navModeField = navType.GetField("mode");
                _navUpField = navType.GetField("selectOnUp");
                _navDownField = navType.GetField("selectOnDown");
                _navLeftField = navType.GetField("selectOnLeft");
                _navRightField = navType.GetField("selectOnRight");
            }

            if (_navModeField == null)
                return;

            try
            {
                for (int i = 0; i < Rows.Count; i++)
                {
                    Component selectable = SelectableAt(i);
                    if (selectable == null)
                        continue;

                    object nav = _navigationProperty.GetValue(selectable, null);
                    _navModeField.SetValue(
                        nav, Enum.ToObject(_navModeField.FieldType, 4)); // Explicit

                    int up = i == 0 ? Rows.Count - 1 : i - 1;
                    int down = i == Rows.Count - 1 ? 0 : i + 1;
                    if (_navUpField != null)
                        _navUpField.SetValue(nav, SelectableAt(up));
                    if (_navDownField != null)
                        _navDownField.SetValue(nav, SelectableAt(down));
                    if (_navLeftField != null)
                        _navLeftField.SetValue(nav, null);
                    if (_navRightField != null)
                        _navRightField.SetValue(nav, null);

                    _navigationProperty.SetValue(selectable, nav, null);
                }
            }
            catch (Exception e)
            {
                LogOnce(e);
            }
        }

        private static Component SelectableAt(int index)
        {
            if (index < 0 || index >= Rows.Count)
                return null;

            GameObject row = Rows[index].GameObject;
            return row == null ? null : row.GetComponent(_selectableType);
        }

        /// <summary>
        /// Nothing outside the page stays clickable or reachable while it is up:
        /// the pause menu's other buttons (Discord, the social column) are
        /// switched off and their state is restored on close.
        /// </summary>
        private static void DisableOtherSelectables()
        {
            if (_selectableType == null || _interactableProperty == null || _panel == null)
                return;

            if (DisabledSelectables.Count > 0)
                return;

            try
            {
                Component canvas = _panel.GetComponentInParent(typeof(Canvas));
                Transform root = canvas == null
                    ? _panel.transform.parent
                    : canvas.transform;
                if (root == null)
                    return;

                Component[] all = root.GetComponentsInChildren(_selectableType, true);
                for (int i = 0; i < all.Length; i++)
                {
                    Component selectable = all[i];
                    if (selectable == null || selectable.transform.IsChildOf(_panel.transform))
                        continue;

                    bool interactable = _interactableProperty.GetValue(selectable, null) is bool on
                                        && on;
                    DisabledSelectables.Add(
                        new KeyValuePair<Component, bool>(selectable, interactable));
                    if (interactable)
                        _interactableProperty.SetValue(selectable, false, null);
                }
            }
            catch (Exception e)
            {
                LogOnce(e);
            }
        }

        private static void RestoreSelectables()
        {
            if (_interactableProperty == null)
            {
                DisabledSelectables.Clear();
                return;
            }

            for (int i = 0; i < DisabledSelectables.Count; i++)
            {
                Component selectable = DisabledSelectables[i].Key;
                if (selectable == null)
                    continue;

                try
                {
                    _interactableProperty.SetValue(
                        selectable, DisabledSelectables[i].Value, null);
                }
                catch (Exception)
                {
                    // The menu may be shutting down; nothing to restore.
                }
            }

            DisabledSelectables.Clear();
        }

        private static void HideRows()
        {
            Rows.Clear();
            _rowCursor = 0;

            for (int i = 0; i < RowButtons.Count; i++)
            {
                if (RowButtons[i] != null)
                    RowButtons[i].SetActive(false);
            }
        }

        /// <summary>
        /// The pause menu's own buttons, in sibling order. A button can sit
        /// directly under the column or inside a wrapper; both are used.
        /// </summary>
        private static void CollectRows(GameObject panel)
        {
            RowButtons.Clear();

            if (_buttonType == null)
                return;

            for (int i = 0; i < panel.transform.childCount; i++)
            {
                GameObject child = panel.transform.GetChild(i).gameObject;
                if (child.GetComponent(_buttonType) != null)
                {
                    RowButtons.Add(child);
                    continue;
                }

                Component inner = child.GetComponentInChildren(_buttonType, true);
                if (inner != null)
                    RowButtons.Add(inner.gameObject);
            }
        }

        private static void RefreshLabels()
        {
            for (int i = 0; i < Rows.Count; i++)
            {
                Row row = Rows[i];
                if (row.GameObject == null || row.Label == null)
                    continue;
                SetText(row.Text, row.Label());
            }
        }

        private static void CycleTab()
        {
            _tab = (_tab + 1) % TabNames.Length;
            BuildPage();
        }

        // -------------------------------------------------------------- helpers

        private static float NextFloat(float current, float[] presets)
        {
            for (int i = 0; i < presets.Length; i++)
            {
                if (presets[i] > current + 0.001f)
                    return presets[i];
            }
            return presets[0];
        }

        private static int NextInt(int current, int[] presets)
        {
            for (int i = 0; i < presets.Length; i++)
            {
                if (presets[i] > current)
                    return presets[i];
            }
            return presets[0];
        }

        private static void Persist(string what)
        {
            try
            {
                Plugin.Settings.Save(Path.Combine(Plugin.ModDirectory, "config.cfg"));
                Plugin.Log.LogInfo("InGameSettings: " + what);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("InGameSettings: could not save config: " + e.Message);
            }
        }

        private static void Wire(GameObject go, UnityAction action)
        {
            if (go == null || _buttonType == null || _onClickProperty == null)
                return;

            Component button = go.GetComponent(_buttonType);
            if (button == null)
                return;

            UnityEvent onClick = _onClickProperty.GetValue(button, null) as UnityEvent;
            if (onClick == null)
                return;

            onClick.RemoveAllListeners();
            onClick.AddListener(action);
        }

        /// <summary>
        /// Cloned rows keep their serialised navigation links, which point at the
        /// vanilla column. Automatic navigation keeps the d-pad inside our page.
        /// </summary>
        private static void MakeAutomatic(GameObject go)
        {
            if (go == null || _selectableType == null || _navigationProperty == null)
                return;

            try
            {
                Component selectable = go.GetComponent(_selectableType);
                if (selectable == null)
                    return;

                Type navigationType = _navigationProperty.PropertyType;
                object navigation = Activator.CreateInstance(navigationType);
                FieldInfo mode = navigationType.GetField("mode");
                if (mode != null)
                {
                    mode.SetValue(
                        navigation,
                        Enum.Parse(mode.FieldType, "Automatic"));
                }
                _navigationProperty.SetValue(selectable, navigation, null);
            }
            catch (Exception)
            {
                // Navigation stays as cloned; selection still works by mouse.
            }
        }

        private static Component FindText(GameObject go)
        {
            if (go == null || _tmpTextType == null)
                return null;

            Component[] texts = go.GetComponentsInChildren(_tmpTextType, true);
            return texts.Length == 0 ? null : texts[0];
        }

        private static void SetText(Component text, string value)
        {
            if (text == null || _tmpTextProperty == null || value == null)
                return;

            try
            {
                _tmpTextProperty.SetValue(text, value, null);
            }
            catch (Exception)
            {
                // Wrong TMP flavour; the label stays vanilla.
            }
        }

        private static string LabelOf(Component text)
        {
            if (text == null || _tmpTextProperty == null)
                return null;

            try
            {
                return _tmpTextProperty.GetValue(text, null) as string;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void Select(GameObject go)
        {
            if (go == null || _setSelectedGameObject == null || _eventSystemCurrent == null)
                return;

            try
            {
                object eventSystem = _eventSystemCurrent.GetValue(null, null);
                if (eventSystem == null)
                    return;
                _setSelectedGameObject.Invoke(eventSystem, new object[] { go });
            }
            catch (Exception)
            {
                // Selection is a convenience; the mouse still works.
            }
        }

        /// <summary>
        /// The clone's own Start may re-localise the label a frame later, so the
        /// labels are re-applied while the page is open. This is a few string
        /// compares, not a scene scan.
        /// </summary>
        internal static void Tick()
        {
            if (!Active || (_injectedButton == null && !_open))
                return;

            int now = Environment.TickCount;
            int elapsed = unchecked(now - _lastEnforce);
            if (elapsed >= 0 && elapsed < LabelEnforceMs)
                return;
            _lastEnforce = now;

            if (_injectedButton != null && _injectedText != null)
            {
                if (LabelOf(_injectedText) != _injectedLabel)
                    SetText(_injectedText, _injectedLabel);
            }

            if (_open)
                RefreshLabels();
        }

        internal static void Shutdown()
        {
            ResetState();
            _injectedButton = null;
            _injectedText = null;
            _settingsButton = null;

            if (_harmony != null)
            {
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

            Active = false;
        }

        private static void LogOnce(Exception e)
        {
            if (_loggedFailure)
                return;

            _loggedFailure = true;
            Plugin.Log.LogWarning(
                "InGameSettings: " + e.GetType().Name + ": " + e.Message);
        }
    }
}
