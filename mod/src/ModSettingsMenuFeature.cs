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

        private static readonly string[] TabNames = { "CO-OP", "CAMERA", "DIALOGUE", "TITHES" };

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
        private static GameObject _rowTemplate;
        private static bool _hasLayoutGroup;
        private static Vector3 _rowWorldOrigin;
        private static float _rowWorldStep;

        private static bool _loggedFailure;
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
        private static Type _layoutGroupType;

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
                _layoutGroupType = AccessTools.TypeByName("UnityEngine.UI.LayoutGroup");
                if (_buttonType == null || _selectableType == null)
                {
                    Reason = "UnityEngine.UI not found";
                    return;
                }

                _onClickProperty = AccessTools.Property(_buttonType, "onClick");
                _navigationProperty = AccessTools.Property(_selectableType, "navigation");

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

                _vanillaColumn = column.gameObject;

                GameObject panel = UnityEngine.Object.Instantiate(_vanillaColumn, column, false);
                panel.name = PanelName;
                panel.transform.SetSiblingIndex(column.GetSiblingIndex() + 1);

                GameObject template = FindRowObject(panel);
                if (template == null)
                {
                    UnityEngine.Object.Destroy(panel);
                    ResetState();
                    return;
                }

                template.SetActive(false);
                _panel = panel;
                _rowTemplate = template;

                // Remember how the vanilla column spaced its buttons. If it uses
                // a layout group the clone keeps working on its own; if it places
                // buttons absolutely, rows are stepped from these values instead
                // of piling up in one spot.
                MeasureRows(panel, template);

                // Drop the cloned vanilla rows; the template and its ancestors
                // survive, since a row can sit inside a wrapper.
                for (int i = panel.transform.childCount - 1; i >= 0; i--)
                {
                    Transform child = panel.transform.GetChild(i);
                    if (IsSelfOrAncestorOf(child, template.transform))
                        continue;
                    child.gameObject.SetActive(false);
                    UnityEngine.Object.Destroy(child.gameObject);
                }

                _open = true;
                _tab = 0;
                _vanillaColumn.SetActive(false);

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
            ClearRows();

            if (_panel != null)
                UnityEngine.Object.Destroy(_panel);
            _panel = null;
            _rowTemplate = null;

            if (_vanillaColumn != null)
                _vanillaColumn.SetActive(true);
            _vanillaColumn = null;

            Select(_settingsButton == null ? null : _settingsButton.gameObject);
        }

        private static void ResetState()
        {
            _open = false;
            ClearRows();

            if (_panel != null)
                UnityEngine.Object.Destroy(_panel);
            _panel = null;
            _rowTemplate = null;

            if (_vanillaColumn != null)
                _vanillaColumn.SetActive(true);
            _vanillaColumn = null;
        }

        private static void BuildPage()
        {
            if (_panel == null || _rowTemplate == null)
                return;

            ClearRows();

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
                default:
                    BuildTithePage();
                    break;
            }

            AddRow(() => "BACK", ClosePanel);

            if (Rows.Count > 0)
                Select(Rows[0].GameObject);
        }

        private static void BuildCoopPage()
        {
            AddToggle("Auto hot-join", Plugin.Settings.EnableAutoHotJoin);
            AddToggle("Dynamic split screen", Plugin.Settings.EnableSplitScreen);
            AddToggle("Dialogue no-freeze", Plugin.Settings.EnableDialogueFree);
            AddToggle("Bulk tithes", Plugin.Settings.EnableBulkTithes);
            AddToggle("Co-op land purchases", Plugin.Settings.EnableCoopLandPurchase);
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

        private static void AddRow(Func<string> label, Action action)
        {
            if (_rowTemplate == null || _panel == null)
                return;

            GameObject row = UnityEngine.Object.Instantiate(
                _rowTemplate, _panel.transform, false);
            row.name = "RPE_Row_" + Rows.Count;
            row.SetActive(true);

            if (!_hasLayoutGroup)
            {
                row.transform.position = _rowWorldOrigin
                                         + new Vector3(0f, _rowWorldStep * Rows.Count, 0f);
            }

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

        private static void ClearRows()
        {
            for (int i = 0; i < Rows.Count; i++)
            {
                if (Rows[i].GameObject == null)
                    continue;
                Rows[i].GameObject.SetActive(false);
                UnityEngine.Object.Destroy(Rows[i].GameObject);
            }
            Rows.Clear();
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

        /// <summary>
        /// One-shot measurement of how the vanilla column spaces its buttons, used
        /// only when the column has no layout group.
        /// </summary>
        private static void MeasureRows(GameObject panel, GameObject template)
        {
            _hasLayoutGroup = _layoutGroupType != null
                              && panel.GetComponent(_layoutGroupType) != null;

            _rowWorldOrigin = template.transform.position;
            _rowWorldStep = 0f;

            if (_buttonType == null)
                return;

            Component[] buttons = panel.GetComponentsInChildren(_buttonType, true);
            if (buttons.Length > 1)
            {
                float step = buttons[1].transform.position.y - buttons[0].transform.position.y;
                if (Mathf.Abs(step) > 1f)
                    _rowWorldStep = step;
            }

            if (Mathf.Abs(_rowWorldStep) < 1f)
            {
                RectTransform rect = template.GetComponent<RectTransform>();
                float height = rect == null ? 40f : rect.rect.height;
                _rowWorldStep = -(height > 1f ? height : 40f) - 8f;
            }
        }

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

        private static bool IsSelfOrAncestorOf(Transform candidate, Transform target)
        {
            Transform current = target;
            while (current != null)
            {
                if (current == candidate)
                    return true;
                current = current.parent;
            }
            return false;
        }

        private static GameObject FindRowObject(GameObject root)
        {
            if (root == null || _buttonType == null)
                return null;

            for (int i = 0; i < root.transform.childCount; i++)
            {
                GameObject child = root.transform.GetChild(i).gameObject;
                if (child.GetComponent(_buttonType) != null)
                    return child;
            }

            // Fall back to any descendant.
            Component[] buttons = root.GetComponentsInChildren(_buttonType, true);
            return buttons.Length == 0 ? null : buttons[0].gameObject;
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
