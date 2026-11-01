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
        private const float PanelWidth = 820f;
        private const float RowHeight = 58f;
        private const float TabHeight = 44f;
        private const float TabGap = 8f;
        private const float Padding = 14f;

        private static readonly Color NormalColor = new Color(0.10f, 0.09f, 0.08f, 0.55f);
        private static readonly Color HighlightColor = new Color(0.62f, 0.14f, 0.13f, 0.92f);
        private static readonly Color PressedColor = new Color(0.85f, 0.22f, 0.20f, 1f);
        private static readonly Color TextColor = new Color(0.96f, 0.93f, 0.87f, 1f);

        private static PropertyInfo _navigationProperty;
        private static MethodInfo _selectMethod;
        private static Type _navigatorType;
        private static Type _mmSelectableType;
        private static MethodInfo _changeSelection;
        private static Component _navigator;
        private static Type _playerFarmingType;
        private static PropertyInfo _playerFarmingInstance;
        private static object _localPlayer;
        private static int _lastSelected;
        private static PropertyInfo _currentSelectedProperty;
        private static GameObject _panel;
        private static readonly List<Component> TabButtons = new List<Component>(8);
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
        private static bool _loggedFocus;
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
                _selectMethod = FindMethod(_buttonType, "Select");

                // The pause menu moves its cursor with its own navigator, which
                // keeps a current selectable and asks it FindSelectableOnDown/Up.
                // Nothing outside that loop is reachable, so the page has to hand
                // its rows to the navigator instead of only telling the EventSystem.
                _navigatorType = FindType("src.UINavigator.UINavigatorNew");
                _mmSelectableType = FindType("src.UINavigator.IMMSelectable");
                _playerFarmingType = FindType("PlayerFarming");
                _playerFarmingInstance = _playerFarmingType == null
                    ? null
                    : FindProperty(_playerFarmingType, "Instance");
                _changeSelection = _navigatorType == null
                    ? null
                    : FindMethod(_navigatorType, "ChangeSelection");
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
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(0f, 1f);
            rect.pivot = new Vector2(0f, 1f);
            rect.anchoredPosition = new Vector2(60f, -60f);
            rect.sizeDelta = new Vector2(PanelWidth, 520f);

            Component canvasComponent = panel.AddComponent(FindType("UnityEngine.Canvas"));
            SetMember(canvasComponent, "overrideSorting", true);
            SetMember(canvasComponent, "sortingOrder", 32760);

            // A nested canvas needs its own raycaster or the mouse cannot click
            // anything drawn inside it.
            Type raycaster = FindType("UnityEngine.UI.GraphicRaycaster");
            if (raycaster != null)
                panel.AddComponent(raycaster);

            // A dark plate behind the rows so the page reads as part of the menu
            // rather than floating text over the world.
            GameObject backdrop = new GameObject("Backdrop", _rectType, _imageType);
            RectTransform backRect = (RectTransform)backdrop.transform;
            backRect.SetParent(panel.transform, false);
            backRect.anchorMin = Vector2.zero;
            backRect.anchorMax = Vector2.one;
            backRect.offsetMin = Vector2.zero;
            backRect.offsetMax = Vector2.zero;
            Component backImage = backdrop.GetComponent(_imageType);
            SetColor(backImage, new Color(0.05f, 0.04f, 0.04f, 0.72f));
            SetMember(backImage, "raycastTarget", false);
            backdrop.SetActive(true);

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
            BuildTabs();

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
            ResizePanel();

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
                    "InGameSettings: page built " + Rows.Count + " rows from scratch; focus"
                    + " navigator=" + (Navigator() != null ? "yes" : "no")
                    + " mm=" + (_mmSelectableType != null ? "yes" : "no")
                    + " player=" + (LocalPlayer() != null ? "yes" : "no")
                    + " changeSelection=" + (_changeSelection != null ? "yes" : "no"));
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
            GameObject row = CloneVanillaButton("RPE_Row_" + index, action);

            RectTransform rect = (RectTransform)row.transform;
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(1f, 1f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.offsetMin = new Vector2(Padding, 0f);
            rect.offsetMax = new Vector2(-Padding, 0f);
            rect.sizeDelta = new Vector2(rect.sizeDelta.x, RowHeight - 6f);
            rect.anchoredPosition = new Vector2(
                0f, -(Padding + TabHeight + TabGap + index * RowHeight));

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
        /// Each row is a copy of the pause menu's own settings button, so sprite,
        /// outline, font and press animation are the game's, not an approximation.
        /// Instantiate does not copy runtime listeners and Wire clears the list, so
        /// a clone can only ever run our action.
        /// </summary>
        private static GameObject CloneVanillaButton(string name, Action action)
        {
            GameObject go = UnityEngine.Object.Instantiate(
                _settingsButton.gameObject, _panel.transform, false);
            go.name = name;
            go.SetActive(true);

            Wire(go, () =>
            {
                try
                {
                    action();
                }
                catch (Exception e)
                {
                    LogOnce(e);
                }

                RefreshLabels();
            });

            // The menu's navigator only feeds input to a selectable that knows
            // which player owns it; a clone has no player, which is why the pad
            // did nothing while the mouse worked.
            if (_mmSelectableType != null)
            {
                try
                {
                    Component mm = go.GetComponent(_mmSelectableType);
                    object player = LocalPlayer();
                    if (mm != null && player != null)
                        SetMember(mm, "playerFarming", player);
                }
                catch (Exception)
                {
                    // Controller input stays with the vanilla rows.
                }
            }

            return go;
        }

        private static void BuildTabs()
        {
            int count = TabNames.Length;
            float width = (PanelWidth - Padding * 2f - TabGap * (count - 1)) / count;

            for (int i = 0; i < count; i++)
            {
                int tab = i;
                GameObject button = CloneVanillaButton("RPE_Tab_" + i, () =>
                {
                    _tab = tab;
                    BuildPage();
                    Select(Rows.Count > 0 ? Rows[0].GameObject : null);
                });

                RectTransform rect = (RectTransform)button.transform;
                rect.anchorMin = new Vector2(0f, 1f);
                rect.anchorMax = new Vector2(0f, 1f);
                rect.pivot = new Vector2(0f, 1f);
                rect.sizeDelta = new Vector2(width, TabHeight);
                rect.anchoredPosition = new Vector2(
                    Padding + i * (width + TabGap), -Padding);

                bool current = i == _tab;
                Component tabText = FindText(button);
                SetText(tabText, current ? "[ " + TabNames[i] + " ]" : TabNames[i]);
                SetMember(tabText, "fontSize", 24f);
                SetMember(tabText, "enableWordWrapping", false);

                TabButtons.Add(button.GetComponent(_buttonType));
            }
        }

        private static void ResizePanel()
        {
            if (_panel == null)
                return;

            float height = Padding * 2f + TabHeight + TabGap
                           + Rows.Count * RowHeight + 8f;
            RectTransform rect = (RectTransform)_panel.transform;
            rect.sizeDelta = new Vector2(PanelWidth, height);
        }

        /// <summary>
        /// Navigation we own end to end: left/right walks the tab strip, down
        /// enters the list, and up from the first row returns to the current tab.
        /// </summary>
        private static void ChainRows()
        {
            int tabs = TabButtons.Count;
            for (int i = 0; i < tabs; i++)
            {
                Link(
                    TabButtons[i],
                    TabButtons[(i - 1 + tabs) % tabs],
                    Rows.Count > 0 ? Rows[0].GameObject.GetComponent(_buttonType) : null,
                    TabButtons[(i + 1) % tabs],
                    null);
            }

            for (int i = 0; i < Rows.Count; i++)
            {
                Component up = i == 0
                    ? TabAt(_tab)
                    : Rows[i - 1].GameObject.GetComponent(_buttonType);
                Component down = i == Rows.Count - 1
                    ? Rows[0].GameObject.GetComponent(_buttonType)
                    : Rows[i + 1].GameObject.GetComponent(_buttonType);

                Link(Rows[i].GameObject.GetComponent(_buttonType), null, down, null, up);
            }
        }

        private static Component TabAt(int index)
        {
            return index < 0 || index >= TabButtons.Count ? null : TabButtons[index];
        }

        private static void Link(
            Component selectable,
            Component left,
            Component down,
            Component right,
            Component up)
        {
            if (selectable == null || _navigationProperty == null)
                return;

            try
            {
                object nav = Activator.CreateInstance(_navigationProperty.PropertyType);

                // A fresh Navigation struct has mode == None (0), which switches
                // navigation off entirely -- that is why only the first row could
                // ever be selected. Set the mode through the field's own enum type
                // so a failed type lookup cannot leave it disabled.
                FieldInfo mode = nav.GetType().GetField("mode");
                if (mode != null)
                    mode.SetValue(nav, Enum.ToObject(mode.FieldType, 4)); // Explicit

                SetField(nav, "selectOnUp", up);
                SetField(nav, "selectOnDown", down);
                SetField(nav, "selectOnLeft", left);
                SetField(nav, "selectOnRight", right);
                _navigationProperty.SetValue(selectable, nav, null);
            }
            catch (Exception e)
            {
                LogOnce(e);
            }
        }

        /// <summary>
        /// Reset the page to a clean slate: rows and tabs are destroyed.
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

            for (int i = 0; i < TabButtons.Count; i++)
            {
                Component tab = TabButtons[i];
                if (tab == null)
                    continue;
                tab.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(tab.gameObject);
            }
            TabButtons.Clear();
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
            if (go == null)
                return;

            // Prefer the game's own navigator: it owns the cursor in this menu.
            if (SelectThroughNavigator(go))
                return;

            for (int i = 0; i < Rows.Count; i++)
            {
                if (Rows[i].GameObject == go)
                {
                    _lastSelected = i;
                    break;
                }
            }

            // Selectable.Select() goes through the EventSystem itself and cannot
            // miss because an overload signature changed.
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
                // Fall back to the explicit EventSystem call below.
            }

            if (_setSelectedGameObject == null || _eventSystemCurrent == null)
                return;

            try
            {
                object system = _eventSystemCurrent.GetValue(null, null);
                if (system != null)
                    _setSelectedGameObject.Invoke(system, new object[] { go });
            }
            catch (Exception)
            {
                // Selection is a convenience.
            }
        }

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
        /// The pause menu's own navigator may pull the cursor back to one of its
        /// buttons. If the selection has left the page, put it back on a row.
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
                GameObject selected = current as GameObject;

                for (int i = 0; i < Rows.Count; i++)
                {
                    if (Rows[i].GameObject == selected)
                        return;
                }

                for (int i = 0; i < TabButtons.Count; i++)
                {
                    if (TabButtons[i] != null && TabButtons[i].gameObject == selected)
                        return;
                }

                int index = Math.Min(_lastSelected, Rows.Count - 1);
                Select(Rows[index].GameObject);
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

                if (!_loggedFocus)
                {
                    _loggedFocus = true;
                    Plugin.Log.LogInfo(
                        "InGameSettings: focus handed to the navigator on " + go.name);
                }

                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static object LocalPlayer()
        {
            if (_localPlayer is Component existing && existing)
                return _localPlayer;

            try
            {
                _localPlayer = _playerFarmingInstance == null
                    ? null
                    : _playerFarmingInstance.GetValue(null, null);
            }
            catch (Exception)
            {
                _localPlayer = null;
            }

            if (_localPlayer == null && _playerFarmingType != null)
            {
                // In co-op the static Instance can be null for a moment; the
                // roster is the reliable source.
                try
                {
                    FieldInfo players = FindField(_playerFarmingType, "players");
                    System.Collections.IList list =
                        players == null ? null : players.GetValue(null) as System.Collections.IList;
                    if (list != null && list.Count > 0)
                        _localPlayer = list[0];
                }
                catch (Exception)
                {
                    // Leave it null.
                }
            }

            return _localPlayer;
        }

        private static Component Navigator()
        {
            if (_navigatorType == null)
                return null;

            // UnityEngine.Object == null covers a destroyed instance.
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
