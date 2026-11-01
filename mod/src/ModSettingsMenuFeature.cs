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
        private const int LabelEnforceMs = 250;

        private static readonly string[] TabNames =
        {
            "CO-OP", "CAMERA", "DIALOGUE", "TITHES",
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
            internal Action Run;
        }

        private static Harmony _harmony;
        private static bool _open;
        private static int _tab;
        private static int _lastEnforce;

        private static GameObject _injectedButton;
        private static Component _injectedText;
        private static string _injectedLabel;
        private static Component _settingsButton;
        private static readonly List<GameObject> RowButtons = new List<GameObject>(16);
        private static readonly List<string> OriginalTexts = new List<string>(16);
        private static int _rowCursor;

        private static bool _loggedFailure;
        private static bool _loggedNoRows;
        private static bool _loggedPage;
        private static readonly List<Row> Rows = new List<Row>(14);

        private static FieldInfo _settingsButtonField;
        private static Type _buttonType;
        private static PropertyInfo _onClickProperty;
        private static Type _tmpTextType;
        private static PropertyInfo _tmpTextProperty;
        private static PropertyInfo _eventSystemCurrent;
        private static MethodInfo _setSelectedGameObject;
        private static MethodInfo _selectMethod;
        private static Type _navigatorType;
        private static Type _mmSelectableType;
        private static MethodInfo _changeSelection;
        private static Component _navigator;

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
                Type menuType = FindType("Lamb.UI.PauseMenu.UIPauseMenuController");
                _buttonType = FindType("UnityEngine.UI.Button");
                _tmpTextType = FindType("TMPro.TMP_Text");
                _settingsButtonField = FindField(menuType, "_settingsButton");

                if (menuType == null || _buttonType == null || _tmpTextType == null
                    || _settingsButtonField == null)
                {
                    Reason = "pause menu buttons or TMP text not found";
                    return;
                }

                _onClickProperty = FindProperty(_buttonType, "onClick");
                _tmpTextProperty = FindProperty(_tmpTextType, "text");

                MethodInfo onEnable = FindMethod(menuType, "OnEnable");
                MethodInfo onCancel = FindMethod(menuType, "OnCancelButtonInput");
                if (onEnable == null || onCancel == null)
                {
                    Reason = "pause menu entry points not found";
                    return;
                }

                // Optional helpers: the entry button must appear even if none of
                // these resolve, so every one of them is allowed to fail.
                Type selectable = FindType("UnityEngine.UI.Selectable");
                _selectMethod = SafeMethod(selectable, "Select", Type.EmptyTypes);

                _navigatorType = FindType("src.UINavigator.UINavigatorNew");
                _mmSelectableType = FindType("src.UINavigator.IMMSelectable");
                _changeSelection = SafeMethod(_navigatorType, "ChangeSelection", null);

                Type eventSystem = FindType("UnityEngine.EventSystems.EventSystem");
                _eventSystemCurrent = FindProperty(eventSystem, "current");
                _setSelectedGameObject = SafeMethod(
                    eventSystem, "SetSelectedGameObject", new[] { typeof(GameObject) });

                _harmony = new Harmony(Plugin.Guid + ".in-game-settings");

                Patch(onEnable, "OnEnablePostfix", true);
                Patch(onCancel, "OnCancelPrefix", false);

                // The menu's buttons do not use Button.onClick at all: their
                // actions are bound to MMSelectable.OnConfirm, fired through
                // TryPerformConfirmAction, and MMButton seals its own override.
                string[] selectableNames =
                {
                    "Lamb.UI.MMSelectable",
                    "Lamb.UI.MMButton",
                    "Lamb.UI.MMSelectable_Toggle",
                    "Lamb.UI.MMSelectable_Slider",
                    "Lamb.UI.MMSelectable_Dropdown",
                    "Lamb.UI.MMSelectable_HorizontalSelector",
                };

                int confirmPatched = 0;
                foreach (string name in selectableNames)
                {
                    MethodInfo confirm = SafeMethod(
                        FindType(name), "TryPerformConfirmAction", null);
                    if (confirm != null && Patch(confirm, "ConfirmPrefix", false))
                        confirmPatched++;
                }

                Type menuBase = FindType("Lamb.UI.UIMenuBase");
                Patch(SafeMethod(menuBase, "Hide", null), "HidePostfix", true);

                Active = true;
                Reason = "mod settings entry in the pause menu";
                Plugin.Log.LogInfo(
                    "InGameSettings: " + Reason
                    + "; confirms=" + confirmPatched
                    + " navigator=" + (_navigatorType != null ? "yes" : "no")
                    + " select=" + (_selectMethod != null ? "yes" : "no"));
            }
            catch (Exception e)
            {
                Active = false;
                Reason = "reflection failed: " + e.GetType().Name + ": " + e.Message;
                Plugin.Log.LogWarning("InGameSettings: " + Reason);
            }
        }

        private static Type FindType(string name)
        {
            try
            {
                return AccessTools.TypeByName(name);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static FieldInfo FindField(Type type, string name)
        {
            try
            {
                return type == null ? null : AccessTools.Field(type, name);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static PropertyInfo FindProperty(Type type, string name)
        {
            try
            {
                return type == null ? null : AccessTools.Property(type, name);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static MethodInfo FindMethod(Type type, string name)
        {
            try
            {
                return type == null || name == null ? null : AccessTools.Method(type, name);
            }
            catch (Exception)
            {
                // Ambiguous overloads land here; callers use SafeMethod instead.
                return null;
            }
        }

        /// <summary>
        /// Exact-signature lookup that never throws. Passing Type.EmptyTypes
        /// selects the parameterless overload, which is the only way to resolve
        /// Selectable.Select (it has two).
        /// </summary>
        private static MethodInfo SafeMethod(Type type, string name, Type[] args)
        {
            if (type == null || name == null)
                return null;

            try
            {
                return args == null
                    ? AccessTools.Method(type, name)
                    : AccessTools.Method(type, name, args);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool Patch(MethodInfo method, string name, bool postfix)
        {
            if (method == null || _harmony == null)
                return false;

            try
            {
                HarmonyMethod patch = new HarmonyMethod(Resolve(name));
                _harmony.Patch(
                    method,
                    prefix: postfix ? null : patch,
                    postfix: postfix ? patch : null);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning(
                    "InGameSettings: could not patch " + method.Name + ": "
                    + e.GetType().Name + ": " + e.Message);
                return false;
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

        /// <summary>
        /// The page borrows the pause menu's real buttons, so their own onClick
        /// handlers have to be skipped while it is up. Press() is the funnel both
        /// pointer clicks and gamepad/keyboard submit go through: a button that
        /// belongs to the page runs the row action instead, and anything else is
        /// swallowed so no vanilla action can fire behind the page.
        /// </summary>
        /// <summary>
        /// Runs instead of the button's own confirm while the page is up: a row
        /// runs its action, anything else is swallowed. This is the only call the
        /// vanilla handlers are bound to, so nothing can leak through.
        /// </summary>
        private static bool ConfirmPrefix(object __instance)
        {
            if (!Active || !_open)
                return true;

            Component selectable = __instance as Component;
            if (selectable == null)
                return true;

            for (int i = 0; i < Rows.Count; i++)
            {
                if (Rows[i].GameObject != selectable.gameObject)
                    continue;

                try
                {
                    if (Rows[i].Run != null)
                        Rows[i].Run();
                    RefreshLabels();
                }
                catch (Exception e)
                {
                    LogOnce(e);
                }

                return false;
            }

            return false;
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
                if (column == null || !CollectRows(column.gameObject))
                {
                    ResetState();
                    return;
                }

                _open = true;
                _tab = 0;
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
            RestoreRows();

            Select(_settingsButton == null ? null : _settingsButton.gameObject);
        }

        private static void ResetState()
        {
            _open = false;
            RestoreRows();
        }

        private static void BuildPage()
        {
            if (RowButtons.Count == 0)
                return;

            HideRows();

            AddRow(() => "PAGE: " + TabNames[_tab] + "   -   press to change", CycleTab);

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
                default:
                    BuildTithePage();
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

            Select(Rows[0].GameObject);
        }

        private static void BuildCoopPage()
        {
            AddToggle("Auto hot-join", Plugin.Settings.EnableAutoHotJoin);
            AddToggle("Dynamic split screen", Plugin.Settings.EnableSplitScreen);
            AddToggle("Dialogue no-freeze", Plugin.Settings.EnableDialogueFree);
            AddToggle("Bulk tithes", Plugin.Settings.EnableBulkTithes);
            AddToggle("Co-op land purchases", Plugin.Settings.EnableCoopLandPurchase);
            AddToggle("Everything is free", Plugin.Settings.FreeEverything);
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
            if (_rowCursor >= RowButtons.Count)
            {
                if (!_loggedNoRows)
                {
                    _loggedNoRows = true;
                    Plugin.Log.LogWarning(
                        "InGameSettings: this pause menu has only " + RowButtons.Count
                        + " buttons; the tab is truncated.");
                }
                return;
            }

            GameObject row = RowButtons[_rowCursor++];
            if (row == null)
                return;

            row.SetActive(true);

            Component text = FindText(row);
            SetText(text, label());

            Rows.Add(new Row
            {
                GameObject = row,
                Text = text,
                Label = label,
                Run = action,
            });
        }

        /// <summary>
        /// Reset the page to a clean slate: hide every button so AddRow can hand
        /// them out from the top.
        /// </summary>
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
        /// The pause menu's own buttons in sibling order, with their labels kept so
        /// the menu can be handed back exactly as it was. Using the real buttons is
        /// what gives the page the menu's layout, highlight animation and
        /// navigation -- there is no clone to mis-position and no cursor to trap.
        /// </summary>
        private static bool CollectRows(GameObject column)
        {
            Rows.Clear();
            RowButtons.Clear();
            OriginalTexts.Clear();
            _rowCursor = 0;

            if (_buttonType == null)
                return false;

            Component[] buttons = column.GetComponentsInChildren(_buttonType, true);
            for (int i = 0; i < buttons.Length; i++)
            {
                Component button = buttons[i];
                if (button == null)
                    continue;

                RowButtons.Add(button.gameObject);
                OriginalTexts.Add(ReadText(FindText(button.gameObject)));
            }

            if (RowButtons.Count < 3)
            {
                Plugin.Log.LogWarning(
                    "InGameSettings: only " + RowButtons.Count
                    + " buttons in the pause menu; the page needs at least 3.");
                RowButtons.Clear();
                OriginalTexts.Clear();
                return false;
            }

            return true;
        }

        /// <summary>
        /// Put the pause menu back: every button visible again with its own label.
        /// Nothing else about them is ever touched, so the vanilla handlers still
        /// work and no page state survives.
        /// </summary>
        private static void RestoreRows()
        {
            for (int i = 0; i < RowButtons.Count; i++)
            {
                GameObject row = RowButtons[i];
                if (row == null)
                    continue;

                if (i < OriginalTexts.Count)
                    SetText(FindText(row), OriginalTexts[i]);
                row.SetActive(true);
            }

            Rows.Clear();
            RowButtons.Clear();
            OriginalTexts.Clear();
            _rowCursor = 0;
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

        private static Component FindText(GameObject go)
        {
            if (go == null || _tmpTextType == null)
                return null;

            Component[] texts = go.GetComponentsInChildren(_tmpTextType, true);
            return texts.Length == 0 ? null : texts[0];
        }

        private static string ReadText(Component text)
        {
            if (text == null || _tmpTextProperty == null)
                return string.Empty;

            try
            {
                return _tmpTextProperty.GetValue(text, null) as string ?? string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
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
            if (go == null)
                return;

            // The pause menu's own navigator owns the cursor: hand it the row and
            // it will do the rest, including the highlight.
            if (SelectThroughNavigator(go))
                return;

            try
            {
                Component button = _buttonType == null ? null : go.GetComponent(_buttonType);
                if (button != null && _selectMethod != null)
                {
                    _selectMethod.Invoke(button, null);
                    return;
                }
            }
            catch (Exception)
            {
                // Fall through to the EventSystem.
            }

            if (_setSelectedGameObject == null || _eventSystemCurrent == null)
                return;

            try
            {
                object eventSystem = _eventSystemCurrent.GetValue(null, null);
                if (eventSystem != null)
                    _setSelectedGameObject.Invoke(eventSystem, new object[] { go });
            }
            catch (Exception)
            {
                // Selection is a convenience; the mouse still works.
            }
        }

        private static bool SelectThroughNavigator(GameObject go)
        {
            if (_changeSelection == null || _mmSelectableType == null)
                return false;

            try
            {
                Component mm = go.GetComponent(_mmSelectableType);
                if (mm == null)
                    return false;

                Component navigator = Navigator();
                if (navigator == null)
                    return false;

                _changeSelection.Invoke(navigator, new object[] { mm });
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static Component Navigator()
        {
            if (_navigatorType == null)
                return null;

            if (_navigator != null && _navigator)
                return _navigator;

            try
            {
                _navigator = UnityEngine.Object.FindObjectOfType(_navigatorType) as Component;
            }
            catch (Exception)
            {
                _navigator = null;
            }

            return _navigator;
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
