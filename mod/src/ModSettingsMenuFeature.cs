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
        private static readonly List<string> OriginalTexts = new List<string>(16);

        private static bool _loggedFailure;
        private const float PanelWidth = 820f;
        private const float RowHeight = 58f;
        private const float TabHeight = 44f;
        private const float TabGap = 8f;
        private const float Padding = 16f;

        private static GameObject _panel;
        private static GameObject _vanillaColumn;
        private static Type _rectType;
        private static Type _imageType;
        private static Type _tmpType;
        private static Type _mmButtonType;
        private static Type _colorBlockType;
        private static Type _transitionType;
        private static Type _navigationModeType;
        private static PropertyInfo _navigationProperty;
        private static Type _playerFarmingType;
        private static PropertyInfo _playerFarmingInstance;
        private static object _localPlayer;
        private static Component _styleImage;
        private static Component _styleText;
        private static object _styleColors;
        private static bool _confirmPatched;
        private static readonly List<Component> TabButtons = new List<Component>(6);
        private static readonly List<Action> TabActions = new List<Action>(6);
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
        private static bool _navigatorReported;
        private static bool _loggedFocus;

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

                // Rows are our own components: an Image for the plate, the game's
                // MMButton for native navigation/confirm, and a TMP label. Only the
                // look is copied from the menu, never its behaviour.
                _rectType = FindType("UnityEngine.RectTransform");
                _imageType = FindType("UnityEngine.UI.Image");
                _tmpType = FindType("TMPro.TextMeshProUGUI") ?? FindType("TMPro.TMP_Text");
                _mmButtonType = FindType("MMButton") ?? FindType("Lamb.UI.MMButton");
                _colorBlockType = FindType("UnityEngine.UI.ColorBlock");
                Type selectableType = FindType("UnityEngine.UI.Selectable");
                _transitionType = selectableType == null
                    ? null
                    : selectableType.GetNestedType("Transition");
                Type navigationType = FindType("UnityEngine.UI.Navigation");
                _navigationModeType = navigationType == null
                    ? null
                    : navigationType.GetNestedType("Mode");
                _navigationProperty = FindProperty(selectableType, "navigation");
                _selectMethod = SafeMethod(selectableType, "Select", Type.EmptyTypes);

                _navigatorType = FindType("src.UINavigator.UINavigatorNew");
                _mmSelectableType = FindType("src.UINavigator.IMMSelectable");
                _changeSelection = SafeMethod(_navigatorType, "ChangeSelection", null);
                _playerFarmingType = FindType("PlayerFarming");
                _playerFarmingInstance = FindProperty(_playerFarmingType, "Instance");

                Type menuBase = FindType("Lamb.UI.UIMenuBase");
                Patch(SafeMethod(menuBase, "Hide", null), "HidePostfix", true);

                Active = true;
                Reason = "mod settings entry in the pause menu";
                Plugin.Log.LogInfo(
                    "InGameSettings: " + Reason
                    + "; mmButton=" + (_mmButtonType != null ? "yes" : "no")
                    + " navigator=" + (_navigatorType != null ? "yes" : "no"));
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
        /// <summary>
        /// Guards the buttons' own confirm. Patched against the *live* component
        /// type rather than a name: MMButton's confirm is its own sealed override,
        /// and its OnConfirm field is not reachable by name.
        /// </summary>
        private static void EnsureConfirmPatched(Component settingsButton)
        {
            if (_confirmPatched || _harmony == null || settingsButton == null)
                return;

            _confirmPatched = true;

            Type type = settingsButton.GetType();
            while (type != null)
            {
                MethodInfo confirm;
                try
                {
                    confirm = type.GetMethod(
                        "TryPerformConfirmAction",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                }
                catch (Exception)
                {
                    confirm = null;
                }

                if (confirm != null && Patch(confirm, "ConfirmPrefix", false))
                {
                    Plugin.Log.LogInfo("InGameSettings: confirm intercepted on " + type.Name);
                    return;
                }

                type = type.BaseType;
            }

            Plugin.Log.LogWarning(
                "InGameSettings: could not intercept confirm; rows will not respond.");
        }

        /// <summary>
        /// Runs instead of a button's own confirm while the page is up: a row or
        /// tab runs its action and nothing else can fire. Our rows are copies with
        /// no handlers of their own, so this is what makes them work -- for the
        /// cursor and for the controller alike.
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

            for (int i = 0; i < TabButtons.Count; i++)
            {
                Component tab = TabButtons[i];
                if (tab == null || tab.gameObject != selectable.gameObject)
                    continue;

                try
                {
                    if (i < TabActions.Count && TabActions[i] != null)
                        TabActions[i]();
                }
                catch (Exception e)
                {
                    LogOnce(e);
                }

                return false;
            }

            return false;
        }

        private static void HidePostfix()
        {
            if (_open)
                ResetState();
        }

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
            EnsureConfirmPatched(settings);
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
                if (_open || _settingsButton == null)
                    return;

                if (_rectType == null || _imageType == null || _tmpType == null
                    || _mmButtonType == null)
                {
                    Plugin.Log.LogWarning(
                        "InGameSettings: UI types missing; leaving the menu alone.");
                    return;
                }

                Component canvas = _settingsButton.GetComponentInParent(FindType("UnityEngine.Canvas"));
                if (canvas == null)
                {
                    Plugin.Log.LogWarning("InGameSettings: no canvas above the pause menu.");
                    return;
                }

                // Style donors: the menu's own button graphics and label.
                _styleImage = _settingsButton.GetComponent(_imageType);
                _styleText = FindText(_settingsButton.gameObject);
                PropertyInfo colorProperty = FindProperty(_mmButtonType, "colors");
                _styleColors = colorProperty == null
                    ? null
                    : colorProperty.GetValue(_settingsButton, null);
                if (_styleText == null)
                {
                    Plugin.Log.LogWarning("InGameSettings: no label to copy a font from.");
                    return;
                }

                _panel = BuildPanel(canvas.transform);
                if (_panel == null)
                    return;

                _open = true;
                _tab = 0;

                // The page replaces the menu's own button list while it is up.
                Transform column = _settingsButton.transform.parent;
                _vanillaColumn = column == null ? null : column.gameObject;
                if (_vanillaColumn != null)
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
            rect.anchoredPosition = new Vector2(70f, -70f);
            rect.sizeDelta = new Vector2(PanelWidth, 560f);

            // A nested canvas with override sorting draws the page above the
            // menu and gives its own raycaster something to work with.
            Component canvasComponent = panel.AddComponent(FindType("UnityEngine.Canvas"));
            SetMember(canvasComponent, "overrideSorting", true);
            SetMember(canvasComponent, "sortingOrder", 32760);

            Type raycaster = FindType("UnityEngine.UI.GraphicRaycaster");
            if (raycaster != null)
                panel.AddComponent(raycaster);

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
                // Nothing was labelled: put the vanilla menu back rather than
                // leave an empty page on screen.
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
                    "InGameSettings: page built " + Rows.Count + " rows and "
                    + TabButtons.Count + " tabs.");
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
            AddToggle("Instant build and harvest", Plugin.Settings.FastActions);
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
            GameObject row = MakeButton("RPE_Row_" + index, action);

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

        private static void BuildTabs()
        {
            int count = TabNames.Length;
            float width = (PanelWidth - Padding * 2f - TabGap * (count - 1)) / count;

            for (int i = 0; i < count; i++)
            {
                int tab = i;
                Action tabAction = () =>
                {
                    _tab = tab;
                    BuildPage();
                };

                GameObject button = MakeButton("RPE_Tab_" + i, tabAction);
                TabActions.Add(tabAction);

                RectTransform rect = (RectTransform)button.transform;
                rect.anchorMin = new Vector2(0f, 1f);
                rect.anchorMax = new Vector2(0f, 1f);
                rect.pivot = new Vector2(0f, 1f);
                rect.sizeDelta = new Vector2(width, TabHeight);
                rect.anchoredPosition = new Vector2(
                    Padding + i * (width + TabGap), -Padding);

                Component tabText = FindText(button);
                SetText(tabText, i == _tab ? "[ " + TabNames[i] + " ]" : TabNames[i]);
                SetMember(tabText, "fontSize", 22f);
                SetMember(tabText, "enableWordWrapping", false);

                TabButtons.Add(button.GetComponent(_mmButtonType));
            }
        }

        /// <summary>
        /// One row is a copy of the menu's own button, so the sprite, outline,
        /// font, colour block and press animation are exactly the game's. What is
        /// *not* copied is behaviour: Instantiate drops runtime listeners, and
        /// confirmation is subscribed to MMButton.OnConfirm, so a row can only run
        /// the action it is given here.
        /// </summary>
        private static GameObject MakeButton(string name, Action action)
        {
            GameObject go = UnityEngine.Object.Instantiate(
                _settingsButton.gameObject, _panel.transform, false);
            go.name = name;
            go.SetActive(true);

            RectTransform rect = (RectTransform)go.transform;
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(1f, 1f);

            Component button = go.GetComponent(_mmButtonType)
                               ?? go.GetComponent(_buttonType);
            if (button != null)
            {
                object player = LocalPlayer();
                if (player != null)
                    SetMember(button, "playerFarming", player);
                SetMember(button, "Confirmable", true);
                SetMember(button, "interactable", true);
            }

            return go;
        }

        private static void CopyMember(Component from, Component to, string name)
        {
            if (from == null || to == null)
                return;

            try
            {
                PropertyInfo source = from.GetType().GetProperty(name);
                PropertyInfo target = to.GetType().GetProperty(name);
                if (source == null || target == null || !target.CanWrite)
                    return;

                target.SetValue(to, source.GetValue(from, null), null);
            }
            catch (Exception)
            {
                // Presentation only.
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
        /// enters the list, up from the first row returns to the current tab.
        /// </summary>
        private static void ChainRows()
        {
            int tabs = TabButtons.Count;
            for (int i = 0; i < tabs; i++)
            {
                Link(
                    TabButtons[i],
                    TabButtons[(i - 1 + tabs) % tabs],
                    RowButtonAt(0),
                    TabButtons[(i + 1) % tabs],
                    null);
            }

            for (int i = 0; i < Rows.Count; i++)
            {
                Component up = i == 0 ? TabAt(_tab) : RowButtonAt(i - 1);
                Component down = RowButtonAt(i == Rows.Count - 1 ? 0 : i + 1);
                Link(RowButtonAt(i), null, down, null, up);
            }
        }

        private static Component RowButtonAt(int index)
        {
            if (index < 0 || index >= Rows.Count)
                return null;

            GameObject row = Rows[index].GameObject;
            return row == null ? null : row.GetComponent(_mmButtonType);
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
            TabActions.Clear();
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
                string path = Path.Combine(Plugin.ModDirectory, "config.cfg");
                Plugin.Settings.Save(path);
                CheatProfiles.Save();
                Plugin.Log.LogInfo("InGameSettings: " + what + " (saved " + path + ")");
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

            // Tell the navigator first so it does not snap the cursor back to a
            // hidden menu button, then make sure the EventSystem agrees -- the pad
            // moves whatever the EventSystem has selected.
            ForceNavigatorCurrent(go);
            SelectThroughNavigator(go);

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

                if (!_loggedFocus)
                {
                    _loggedFocus = true;
                    Plugin.Log.LogInfo(
                        "InGameSettings: focus handed to the navigator on " + go.name);
                }

                return true;
            }
            catch (Exception e)
            {
                if (!_loggedFocus)
                {
                    _loggedFocus = true;
                    Plugin.Log.LogWarning(
                        "InGameSettings: ChangeSelection failed: "
                        + e.GetType().Name + ": " + e.Message);
                }

                return false;
            }
        }

        /// <summary>
        /// The navigator keeps its own current selectable and would otherwise snap
        /// the cursor back to the hidden menu buttons every frame. Writing that
        /// field directly is the last resort when ChangeSelection was not usable.
        /// </summary>
        private static void ForceNavigatorCurrent(GameObject go)
        {
            Component navigator = Navigator();
            if (navigator == null)
                return;

            try
            {
                FieldInfo current = navigator.GetType().GetField(
                    "_currentSelectable",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (current == null)
                    return;

                object mm = _mmSelectableType == null ? null : go.GetComponent(_mmSelectableType);
                if (mm == null)
                    return;

                current.SetValue(navigator, mm);
            }
            catch (Exception)
            {
                // Reported by the ChangeSelection path.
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

            if (_navigator == null)
            {
                // The navigator can live on an inactive or DontDestroyOnLoad object,
                // which FindObjectOfType will not return.
                try
                {
                    UnityEngine.Object[] all =
                        UnityEngine.Resources.FindObjectsOfTypeAll(_navigatorType);
                    for (int i = 0; i < all.Length; i++)
                    {
                        Component candidate = all[i] as Component;
                        if (candidate != null)
                        {
                            _navigator = candidate;
                            break;
                        }
                    }
                }
                catch (Exception)
                {
                    // Leave it null and report below.
                }
            }

            if (!_navigatorReported)
            {
                _navigatorReported = true;
                Plugin.Log.LogInfo(
                    "InGameSettings: navigator instance "
                    + (_navigator != null ? "found (" + _navigator.name + ")" : "NOT found"));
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
                // Presentation only.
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
                // Presentation only.
            }
        }

        private static object LocalPlayer()
        {
            if (_localPlayer is Component existing && existing)
                return _localPlayer;

            _localPlayer = null;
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
