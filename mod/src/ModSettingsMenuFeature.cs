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
        private const float RowHeight = 58f;
        private const float RowGap = 6f;

        private static readonly Color NormalColor = new Color(0.10f, 0.09f, 0.08f, 0.55f);
        private static readonly Color HighlightColor = new Color(0.62f, 0.14f, 0.13f, 0.92f);
        private static readonly Color PressedColor = new Color(0.85f, 0.22f, 0.20f, 1f);
        private static readonly Color TextColor = new Color(0.96f, 0.93f, 0.87f, 1f);

        private static PropertyInfo _navigationProperty;
        private static PropertyInfo _currentSelectedProperty;
        private static GameObject _panel;
        private static GameObject _vanillaColumn;
        private static Type _rectType;
        private static Type _imageType;
        private static Type _tmpType;
        private static Type _colorBlockType;
        private static Type _transitionType;
        private static Type _navigationModeType;
        private static PropertyInfo _buttonColorsProperty;
        private static PropertyInfo _buttonTargetProperty;
        private static PropertyInfo _buttonTransitionProperty;
        private static PropertyInfo _tmpFontProperty;
        private static PropertyInfo _tmpAlignmentProperty;
        private static Component _fontSource;

        private static bool _loggedFailure;
        private static bool _loggedPage;
        private static readonly List<Row> Rows = new List<Row>(14);

        private static FieldInfo _settingsButtonField;
        private static Type _buttonType;
        private static PropertyInfo _onClickProperty;
        private static Type _tmpTextType;
        private static PropertyInfo _tmpTextProperty;
        private static PropertyInfo _eventSystemCurrent;
        private static MethodInfo _setSelectedGameObject;

        internal static void Install()
        {
            Active = false;
            Reason = null;

            try
            {
                Type menuType = FindType("Lamb.UI.PauseMenu.UIPauseMenuController");
                if (menuType == null)
                {
                    Reason = "UIPauseMenuController not found";
                    return;
                }

                _settingsButtonField = FindField(menuType, "_settingsButton");
                _buttonType = FindType("UnityEngine.UI.Button");
                _tmpTextType = FindType("TMPro.TMP_Text");
                if (_settingsButtonField == null || _buttonType == null || _tmpTextType == null)
                {
                    Reason = "pause menu buttons or TMP text not found";
                    return;
                }

                _onClickProperty = FindProperty(_buttonType, "onClick");
                _tmpTextProperty = FindProperty(_tmpTextType, "text");

                Type eventSystem = FindType("UnityEngine.EventSystems.EventSystem");
                if (eventSystem != null)
                {
                    _eventSystemCurrent = FindProperty(eventSystem, "current");
                    _currentSelectedProperty = FindProperty(
                        eventSystem, "currentSelectedGameObject");
                    _setSelectedGameObject = FindMethod(
                        eventSystem, "SetSelectedGameObject", typeof(GameObject));
                }

                if (_onClickProperty == null || _tmpTextProperty == null)
                {
                    Reason = "pause menu text/button hooks not found";
                    return;
                }

                MethodInfo onEnable = FindMethod(menuType, "OnEnable");
                MethodInfo onCancel = FindMethod(menuType, "OnCancelButtonInput");
                if (onEnable == null || onCancel == null)
                {
                    Reason = "pause menu entry points not found";
                    return;
                }

                // Everything the page is drawn from. Any of these may be missing on
                // a different build; the entry button still has to appear, so none
                // of them is allowed to abort the install.
                _rectType = FindType("UnityEngine.RectTransform");
                _imageType = FindType("UnityEngine.UI.Image");
                _tmpType = FindType("TMPro.TextMeshProUGUI") ?? FindType("TMPro.TMP_Text");
                _colorBlockType = FindType("UnityEngine.UI.ColorBlock");
                Type selectable = FindType("UnityEngine.UI.Selectable");
                _transitionType = selectable == null
                    ? null
                    : selectable.GetNestedType("Transition");
                Type navigation = FindType("UnityEngine.UI.Navigation");
                _navigationModeType = navigation == null
                    ? null
                    : navigation.GetNestedType("Mode");
                _navigationProperty = FindProperty(selectable, "navigation");
                _buttonColorsProperty = FindProperty(_buttonType, "colors");
                _buttonTargetProperty = FindProperty(_buttonType, "targetGraphic");
                _buttonTransitionProperty = FindProperty(_buttonType, "transition");
                _tmpFontProperty = FindProperty(_tmpType, "font");
                _tmpAlignmentProperty = FindProperty(_tmpType, "alignment");

                _harmony = new Harmony(Plugin.Guid + ".in-game-settings");

                Patch(onEnable, "OnEnablePostfix", true);
                Patch(onCancel, "OnCancelPrefix", false);

                Type menuBase = FindType("Lamb.UI.UIMenuBase");
                Patch(FindMethod(menuBase, "Hide"), "HidePostfix", true);

                Active = true;
                Reason = "mod settings entry in the pause menu";
                Plugin.Log.LogInfo(
                    "InGameSettings: " + Reason
                    + "; ui rect=" + (_rectType != null ? "yes" : "no")
                    + " image=" + (_imageType != null ? "yes" : "no")
                    + " tmp=" + (_tmpType != null ? "yes" : "no")
                    + " colorBlock=" + (_colorBlockType != null ? "yes" : "no"));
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

        private static MethodInfo FindMethod(Type type, string name, params Type[] args)
        {
            try
            {
                if (type == null)
                    return null;
                return args == null || args.Length == 0
                    ? AccessTools.Method(type, name)
                    : AccessTools.Method(type, name, args);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void Patch(MethodInfo method, string name, bool postfix)
        {
            if (method == null || _harmony == null)
                return;

            try
            {
                HarmonyMethod patch = new HarmonyMethod(Resolve(name));
                _harmony.Patch(
                    method,
                    prefix: postfix ? null : patch,
                    postfix: postfix ? patch : null);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning(
                    "InGameSettings: could not patch " + method.Name + ": "
                    + e.GetType().Name + ": " + e.Message);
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

                Component canvas = column.GetComponentInParent(
                    AccessTools.TypeByName("UnityEngine.Canvas"));
                if (canvas == null)
                {
                    Plugin.Log.LogWarning("InGameSettings: no canvas above the pause menu.");
                    return;
                }

                if (_rectType == null || _imageType == null || _tmpType == null)
                {
                    Plugin.Log.LogWarning(
                        "InGameSettings: UGUI/TMP types not found; leaving the menu alone.");
                    return;
                }

                _fontSource = FindText(_settingsButton.gameObject);
                if (_fontSource == null || _tmpType == null)
                {
                    Plugin.Log.LogWarning("InGameSettings: no text component to copy a font from.");
                    return;
                }

                _vanillaColumn = column.gameObject;
                _panel = BuildPanel(canvas.transform);
                if (_panel == null)
                {
                    _vanillaColumn = null;
                    return;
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

        private static GameObject BuildPanel(Transform canvas)
        {
            GameObject panel = new GameObject("RPE_ModSettingsPanel", _rectType);
            RectTransform rect = (RectTransform)panel.transform;
            rect.SetParent(canvas, false);
            rect.anchorMin = new Vector2(0f, 0.5f);
            rect.anchorMax = new Vector2(0f, 0.5f);
            rect.pivot = new Vector2(0f, 0.5f);
            rect.anchoredPosition = new Vector2(70f, 30f);
            rect.sizeDelta = new Vector2(620f, 600f);
            // A nested canvas with override sorting keeps the page above the
            // pause menu's own content, whatever canvas it draws on.
            Component canvasComponent = panel.AddComponent(
                AccessTools.TypeByName("UnityEngine.Canvas"));
            SetMember(canvasComponent, "overrideSorting", true);
            SetMember(canvasComponent, "sortingOrder", 32760);

            panel.SetActive(true);
            return panel;
        }

        private static void ClosePanel()
        {
            if (!_open)
                return;

            _open = false;
            HideRows();

            if (_panel != null)
                UnityEngine.Object.Destroy(_panel);
            _panel = null;

            if (_vanillaColumn != null)
                _vanillaColumn.SetActive(true);
            _vanillaColumn = null;

            Select(_settingsButton == null ? null : _settingsButton.gameObject);
        }

        private static void ResetState()
        {
            _open = false;
            HideRows();

            if (_panel != null)
                UnityEngine.Object.Destroy(_panel);
            _panel = null;

            if (_vanillaColumn != null)
                _vanillaColumn.SetActive(true);
            _vanillaColumn = null;
        }

        private static void BuildPage()
        {
            if (_panel == null)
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
                Plugin.Log.LogWarning(
                    "InGameSettings: the page built no rows; restoring the menu.");
                ClosePanel();
                return;
            }

            ChainRows();

            if (!_loggedPage)
            {
                _loggedPage = true;
                Plugin.Log.LogInfo(
                    "InGameSettings: page built " + Rows.Count + " rows from scratch.");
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

            int index = Rows.Count;

            GameObject row = new GameObject(
                "RPE_Row_" + index, _rectType, _imageType, _buttonType);
            RectTransform rect = (RectTransform)row.transform;
            rect.SetParent(_panel.transform, false);
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(1f, 1f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.sizeDelta = new Vector2(0f, RowHeight - RowGap);
            rect.anchoredPosition = new Vector2(0f, -(index * RowHeight) - RowGap * 0.5f);

            Component image = row.GetComponent(_imageType);
            SetColor(image, NormalColor);
            SetMember(image, "raycastTarget", false);

            Component text = BuildText(row.transform, label());
            Rows.Add(new Row
            {
                GameObject = row,
                Text = text,
                Label = label,
                Run = action,
            });

            Component button = row.GetComponent(_buttonType);
            ConfigureButton(button, image, index, action);
            row.SetActive(true);
        }

        private static Component BuildText(Transform parent, string value)
        {
            GameObject go = new GameObject("Text", _rectType, _tmpType);
            RectTransform rect = (RectTransform)go.transform;
            rect.SetParent(parent, false);
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = new Vector2(18f, 0f);
            rect.offsetMax = new Vector2(-18f, 0f);

            Component text = go.GetComponent(_tmpType);
            SetText(text, value);
            SetMember(text, "fontSize", 26f);
            SetMember(text, "raycastTarget", false);
            SetMember(text, "enableWordWrapping", false);
            SetMember(text, "color", TextColor);
            ApplyFont(text);
            ApplyAlignment(text);
            go.SetActive(true);
            return text;
        }

        private static void ConfigureButton(
            Component button, Component image, int index, Action action)
        {
            if (button == null)
                return;

            SetMember(button, "targetGraphic", image);
            if (_buttonTransitionProperty != null && _transitionType != null)
                SetMember(button, "transition", Enum.ToObject(_transitionType, 1)); // ColorTint

            if (_buttonColorsProperty != null && _colorBlockType != null)
            {
                object colors = Activator.CreateInstance(_colorBlockType);
                SetField(colors, "normalColor", NormalColor);
                SetField(colors, "highlightedColor", HighlightColor);
                SetField(colors, "pressedColor", PressedColor);
                SetField(colors, "selectedColor", HighlightColor);
                SetField(colors, "disabledColor", NormalColor);
                SetField(colors, "colorMultiplier", 1f);
                SetField(colors, "fadeDuration", 0.05f);
                _buttonColorsProperty.SetValue(button, colors, null);
            }

            WireClick(button, new RowClick { Run = action });
        }

        /// <summary>
        /// One object per row so the click delegate carries its own action. A
        /// plain Action cannot be bound to a UnityEvent without capturing.
        /// </summary>
        private sealed class RowClick
        {
            internal Action Run;

            internal void Invoke()
            {
                try
                {
                    if (Run != null)
                        Run();
                }
                catch (Exception e)
                {
                    LogOnce(e);
                }

                RefreshLabels();
            }
        }

        private static void WireClick(Component button, RowClick click)
        {
            if (_onClickProperty == null)
                return;

            try
            {
                object onClick = _onClickProperty.GetValue(button, null);
                if (onClick == null)
                    return;

                Type actionType = AccessTools.TypeByName("UnityEngine.Events.UnityAction");
                if (actionType == null)
                    return;

                MethodInfo add = onClick.GetType().GetMethod("AddListener");
                if (add == null)
                    return;

                Delegate handler = Delegate.CreateDelegate(
                    actionType,
                    click,
                    typeof(RowClick).GetMethod(
                        "Invoke", BindingFlags.Instance | BindingFlags.NonPublic));
                add.Invoke(onClick, new object[] { handler });
            }
            catch (Exception e)
            {
                LogOnce(e);
            }
        }

        /// <summary>
        /// Our own rows only, so an explicit up/down loop is safe here.
        /// </summary>
        private static void ChainRows()
        {
            if (Rows.Count == 0)
                return;

            for (int i = 0; i < Rows.Count; i++)
            {
                Component button = Rows[i].GameObject.GetComponent(_buttonType);
                if (button == null)
                    continue;

                try
                {
                    object nav = Activator.CreateInstance(
                        _navigationProperty.PropertyType);
                    if (_navigationModeType != null)
                    {
                        SetField(nav, "mode", Enum.ToObject(_navigationModeType, 4)); // Explicit
                    }

                    SetField(nav, "selectOnUp", SelectableAt(i == 0 ? Rows.Count - 1 : i - 1));
                    SetField(nav, "selectOnDown", SelectableAt(i == Rows.Count - 1 ? 0 : i + 1));
                    SetField(nav, "selectOnLeft", null);
                    SetField(nav, "selectOnRight", null);
                    _navigationProperty.SetValue(button, nav, null);
                }
                catch (Exception e)
                {
                    LogOnce(e);
                }
            }
        }

        private static Component SelectableAt(int index)
        {
            if (index < 0 || index >= Rows.Count)
                return null;

            GameObject row = Rows[index].GameObject;
            return row == null ? null : row.GetComponent(_buttonType);
        }

        /// <summary>
        /// Reset the page to a clean slate: every row is destroyed.
        /// </summary>
        private static void HideRows()
        {
            for (int i = 0; i < Rows.Count; i++)
            {
                if (Rows[i].GameObject != null)
                {
                    Rows[i].GameObject.SetActive(false);
                    UnityEngine.Object.Destroy(Rows[i].GameObject);
                }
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

        // ------------------------------------------------------- ui plumbing

        private static void SetMember(Component target, string name, object value)
        {
            if (target == null)
                return;

            try
            {
                PropertyInfo property = target.GetType().GetProperty(name);
                if (property != null && property.CanWrite)
                    property.SetValue(target, value, null);
            }
            catch (Exception)
            {
                // Optional presentation detail; skip it and keep drawing.
            }
        }

        private static void SetField(object target, string name, object value)
        {
            if (target == null)
                return;

            try
            {
                FieldInfo field = target.GetType().GetField(name);
                if (field != null)
                    field.SetValue(target, value);
            }
            catch (Exception)
            {
                // Optional presentation detail.
            }
        }

        private static void SetColor(Component graphic, Color color)
        {
            SetMember(graphic, "color", color);
        }

        private static void ApplyFont(Component text)
        {
            if (text == null || _fontSource == null)
                return;

            try
            {
                if (_tmpFontProperty != null)
                {
                    object font = _tmpFontProperty.GetValue(_fontSource, null);
                    if (font != null)
                        _tmpFontProperty.SetValue(text, font, null);
                }

                PropertyInfo sharedMaterial = _fontSource.GetType()
                    .GetProperty("fontSharedMaterial");
                object material = sharedMaterial == null
                    ? null
                    : sharedMaterial.GetValue(_fontSource, null);
                if (material != null)
                {
                    PropertyInfo target = text.GetType().GetProperty("fontSharedMaterial");
                    if (target != null && target.CanWrite)
                        target.SetValue(text, material, null);
                }
            }
            catch (Exception)
            {
                // TMP falls back to its default material.
            }
        }

        private static void ApplyAlignment(Component text)
        {
            if (text == null || _tmpAlignmentProperty == null)
                return;

            try
            {
                object value = Enum.Parse(
                    _tmpAlignmentProperty.PropertyType, "MidlineLeft");
                _tmpAlignmentProperty.SetValue(text, value, null);
            }
            catch (Exception)
            {
                // Left-aligned by default on most TMP versions.
            }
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
            {
                RefreshLabels();
                EnsureSelection();
            }
        }

        /// <summary>
        /// The pause menu's own navigator keeps a current selectable and may pull
        /// the cursor back to one of its (now hidden) buttons. If the selection
        /// has left the page, put it back on the first row.
        /// </summary>
        private static void EnsureSelection()
        {
            if (_currentSelectedProperty == null || _eventSystemCurrent == null
                || Rows.Count == 0)
            {
                return;
            }

            try
            {
                object system = _eventSystemCurrent.GetValue(null, null);
                if (system == null)
                    return;

                object current = _currentSelectedProperty.GetValue(system, null);
                for (int i = 0; i < Rows.Count; i++)
                {
                    if (Rows[i].GameObject == current as GameObject)
                        return;
                }

                Select(Rows[0].GameObject);
            }
            catch (Exception)
            {
                // Selection is cosmetic; never let it break the page.
            }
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
