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
    /// Adds a MOD SETTINGS entry below the pause menu's Settings button. The
    /// page reuses the pause menu's own button column: its buttons are hidden
    /// while the page is open and clones of the Settings button are inserted as
    /// rows, so position, font, colours, layout group, CanvasGroup fading and
    /// controller navigation match the rest of the menu.
    ///
    /// Rows are ordinary native buttons: confirmation goes through
    /// MMButton.TryPerformConfirmAction, so mouse and controller both work and
    /// the vanilla confirm sound and vibration are preserved.
    /// </summary>
    internal static class ModSettingsMenuFeature
    {
        internal const string Id = "in-game-settings";

        internal static bool Active { get; private set; }
        internal static string Reason { get; private set; }

        private const string ButtonName = "RPE_ModSettingsButton";
        private const string InjectedLabel = "MOD SETTINGS";

        private static readonly string[] TabNames =
        {
            "Co-op", "Camera", "Dialogue", "Tithes", "Cheats",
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

        private static GameObject _injectedButton;
        private static Component _injectedText;
        private static Component _menuComponent;
        private static Component _settingsButton;
        private static Transform _column;
        private static bool _columnHasLayout;
        private static readonly List<GameObject> HiddenColumnButtons =
            new List<GameObject>(16);
        private static readonly List<Row> Rows = new List<Row>(12);

        private static Vector2 _rowAnchorMin;
        private static Vector2 _rowAnchorMax;
        private static Vector2 _rowPivot;
        private static Vector2 _rowSizeDelta;
        private static Vector3 _rowScale;
        private static Vector2 _rowRectCenter;
        private static float _rowCenterX;
        private static float _rowTopY;
        private static float _rowBaseStep;
        private static float _rowCurrentStep;
        private static float _columnBottomY;

        private static Type _menuType;
        private static Type _buttonType;
        private static Type _mmButtonType;
        private static Type _selectableType;
        private static Type _tmpTextType;
        private static Type _layoutGroupType;
        private static Type _navigatorType;
        private static Type _mmSelectableType;
        private static FieldInfo _settingsButtonField;
        private static FieldInfo _navigatorCurrentField;
        private static PropertyInfo _onClickProperty;
        private static PropertyInfo _tmpTextProperty;
        private static PropertyInfo _navigationProperty;
        private static PropertyInfo _eventSystemCurrent;
        private static MethodInfo _selectMethod;
        private static MethodInfo _changeSelectionMethod;
        private static MethodInfo _navigateToMethod;
        private static MethodInfo _forceNavigationAction;
        private static MethodInfo _setSelectedGameObject;
        private static MethodInfo _layoutRebuildMethod;
        private static Component _navigator;

        private static bool _loggedPage;
        private static bool _loggedFailure;
        private static bool _loggedFocus;
        private static bool _navigatorReported;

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
                _menuType = FindType("Lamb.UI.PauseMenu.UIPauseMenuController");
                _buttonType = FindType("UnityEngine.UI.Button");
                _mmButtonType = FindType("MMButton") ?? FindType("Lamb.UI.MMButton");
                _selectableType = FindType("UnityEngine.UI.Selectable");
                _tmpTextType = FindType("TMPro.TMP_Text");
                _settingsButtonField = FindField(_menuType, "_settingsButton");

                if (_menuType == null || _buttonType == null || _mmButtonType == null
                    || _selectableType == null || _tmpTextType == null
                    || _settingsButtonField == null)
                {
                    Reason = "pause menu buttons or TMP text not found";
                    return;
                }

                _onClickProperty = FindProperty(_buttonType, "onClick");
                _tmpTextProperty = FindProperty(_tmpTextType, "text");
                _navigationProperty = FindProperty(_selectableType, "navigation");
                _selectMethod = SafeMethod(_selectableType, "Select", Type.EmptyTypes);

                if (_onClickProperty == null || _tmpTextProperty == null
                    || _navigationProperty == null || _selectMethod == null)
                {
                    Reason = "button reflection incomplete";
                    return;
                }

                Type menuBase = FindType("Lamb.UI.UIMenuBase");
                MethodInfo onEnable = FindMethod(_menuType, "OnEnable");
                MethodInfo onCancel = FindMethod(_menuType, "OnCancelButtonInput");
                MethodInfo hide = SafeMethod(menuBase, "Hide", new[] { typeof(bool) });
                if (onEnable == null || onCancel == null || hide == null)
                {
                    Reason = "pause menu lifecycle not found";
                    return;
                }

                _navigatorType = FindType("src.UINavigator.UINavigatorNew");
                _mmSelectableType = FindType("src.UINavigator.IMMSelectable");
                if (_navigatorType != null)
                {
                    _navigatorCurrentField = FindField(_navigatorType, "_currentSelectable");
                    if (_mmSelectableType != null)
                    {
                        _changeSelectionMethod = SafeMethod(
                            _navigatorType, "ChangeSelection", new[] { _mmSelectableType });
                        _navigateToMethod = SafeMethod(
                            _navigatorType, "NavigateTo", new[] { _mmSelectableType });
                    }
                    _forceNavigationAction = SafeMethod(
                        _navigatorType, "ForcePerformNavigationAction", Type.EmptyTypes);
                }

                Type eventSystem = FindType("UnityEngine.EventSystems.EventSystem");
                _eventSystemCurrent = FindProperty(eventSystem, "current");
                _setSelectedGameObject = SafeMethod(
                    eventSystem, "SetSelectedGameObject", new[] { typeof(GameObject) });

                _layoutGroupType = FindType("UnityEngine.UI.LayoutGroup");
                Type layoutRebuilder = FindType("UnityEngine.UI.LayoutRebuilder");
                _layoutRebuildMethod = SafeMethod(
                    layoutRebuilder, "ForceRebuildLayoutImmediate", new[] { typeof(RectTransform) });

                _harmony = new Harmony(Plugin.Guid + ".in-game-settings");
                Patch(onEnable, "OnEnablePostfix", true);
                Patch(onCancel, "OnCancelPrefix", false);
                Patch(hide, "HidePostfix", true);

                Active = true;
                Reason = "mod settings entry in the pause menu";
                Plugin.Log.LogInfo(
                    "InGameSettings: " + Reason
                    + "; mmButton=yes navigator=" + (_navigatorType != null ? "yes" : "no"));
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
                return null;
            }
        }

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

        private static void HidePostfix(object __instance)
        {
            Component menu = __instance as Component;
            if (menu != null && _menuComponent != null && menu != _menuComponent)
                return;
            if (_open || Rows.Count > 0 || HiddenColumnButtons.Count > 0)
                ResetState();
        }

        // --------------------------------------------------------------- entry

        private static void Inject(Component menu)
        {
            if (menu == null)
                return;

            if (_open)
                ResetState();

            Component settings = _settingsButtonField.GetValue(menu) as Component;
            if (settings == null)
                return;

            Transform column = settings.transform.parent;
            if (column == null)
                return;

            _menuComponent = menu;
            _settingsButton = settings;
            _column = column;

            // The button already exists when the pause menu is re-enabled.
            Transform existing = column.Find(ButtonName);
            if (existing != null)
            {
                _injectedButton = existing.gameObject;
                _injectedText = FindText(_injectedButton);
                PrepareButton(_injectedButton);
                SetText(_injectedText, InjectedLabel);
                Wire(_injectedButton, Open);
                existing.gameObject.SetActive(true);
                return;
            }

            GameObject clone = UnityEngine.Object.Instantiate(
                settings.gameObject, column, false);
            clone.name = ButtonName;

            _injectedButton = clone;
            _injectedText = FindText(clone);
            PrepareButton(clone);
            SetText(_injectedText, InjectedLabel);
            Wire(clone, Open);
            clone.SetActive(settings.gameObject.activeSelf);

            PositionInjectedButton(clone, settings);
        }

        private static void PrepareButton(GameObject go)
        {
            if (go == null)
                return;

            Component button = _mmButtonType == null ? null : go.GetComponent(_mmButtonType);
            if (button == null && _buttonType != null)
                button = go.GetComponent(_buttonType);
            if (button == null)
                return;

            // Vanilla pause buttons leave playerFarming null, so UINavigatorNew
            // reads UI input from AllowInputOnlyFromPlayer (the player who
            // opened the pause menu). Pinning it to PlayerFarming.Instance
            // breaks controller input for every other player.
            SetMember(button, "playerFarming", null);
            SetMember(button, "Confirmable", true);
            SetMember(button, "interactable", true);
        }

        private static void PositionInjectedButton(GameObject clone, Component settings)
        {
            if (clone == null || settings == null)
                return;

            Transform column = settings.transform.parent;
            if (column == null)
                return;

            int insertAt = settings.transform.GetSiblingIndex() + 1;

            if (HasActiveLayoutGroup(column))
            {
                clone.transform.SetSiblingIndex(insertAt);
                TryRebuildLayout(column as RectTransform);
                RepairColumnNavigation(column);
                return;
            }

            float step = EstimateStep(
                column,
                settings.transform as RectTransform,
                settings.transform.localPosition.y);
            clone.transform.SetSiblingIndex(insertAt);

            Vector3 settingsLocal = settings.transform.localPosition;
            clone.transform.localPosition = settingsLocal + new Vector3(0f, -step, 0f);

            for (int i = 0; i < column.childCount; i++)
            {
                Transform child = column.GetChild(i);
                if (child == null || child == clone.transform || child == settings.transform)
                    continue;
                if (!IsButtonTransform(child))
                    continue;
                if (child.localPosition.y < settingsLocal.y - 0.5f)
                    child.localPosition += new Vector3(0f, -step, 0f);
            }

            RepairColumnNavigation(column);
        }

        private static float EstimateStep(
            Transform column,
            RectTransform settingsRect,
            float settingsY)
        {
            float fallback = 70f;
            if (settingsRect != null)
            {
                float height = Mathf.Abs(settingsRect.rect.height * settingsRect.localScale.y);
                if (height <= 1f)
                    height = Mathf.Abs(settingsRect.sizeDelta.y * settingsRect.localScale.y);
                if (height > 1f)
                    fallback = height * 1.12f;
            }

            if (column == null)
                return fallback;

            float bestBelow = float.MaxValue;
            float bestAbove = float.MaxValue;
            for (int i = 0; i < column.childCount; i++)
            {
                Transform child = column.GetChild(i);
                if (child == null || !IsButtonTransform(child)
                    || !child.gameObject.activeInHierarchy)
                    continue;

                float y = child.localPosition.y;
                if (y < settingsY - 0.5f)
                {
                    float d = settingsY - y;
                    if (d > 1f && d < bestBelow)
                        bestBelow = d;
                }
                else if (y > settingsY + 0.5f)
                {
                    float d = y - settingsY;
                    if (d > 1f && d < bestAbove)
                        bestAbove = d;
                }
            }

            if (bestBelow != float.MaxValue)
                return Mathf.Max(bestBelow, 1f);
            if (bestAbove != float.MaxValue)
                return Mathf.Max(bestAbove, 1f);
            return fallback;
        }

        private static void RepairColumnNavigation(Transform column)
        {
            if (column == null || _navigationProperty == null || _mmSelectableType == null)
                return;

            List<Component> nodes = new List<Component>(8);
            List<float> ys = new List<float>(8);
            for (int i = 0; i < column.childCount; i++)
            {
                Transform child = column.GetChild(i);
                if (child == null || !child.gameObject.activeInHierarchy)
                    continue;

                Component selectable = child.GetComponent(_mmSelectableType) as Component;
                if (selectable == null && _mmButtonType != null)
                    selectable = child.GetComponent(_mmButtonType) as Component;
                if (selectable == null)
                    continue;

                RectTransform cr = child as RectTransform;
                Vector3 world = cr == null
                    ? child.position
                    : cr.TransformPoint(cr.rect.center);
                Vector3 local = column.InverseTransformPoint(world);

                nodes.Add(selectable);
                ys.Add(local.y);
            }

            if (nodes.Count < 2)
                return;

            // Keep the pairs sorted together, top to bottom.
            for (int i = 1; i < nodes.Count; i++)
            {
                Component node = nodes[i];
                float y = ys[i];
                int j = i - 1;
                while (j >= 0 && ys[j] < y)
                {
                    ys[j + 1] = ys[j];
                    nodes[j + 1] = nodes[j];
                    j--;
                }
                ys[j + 1] = y;
                nodes[j + 1] = node;
            }

            try
            {
                for (int i = 0; i < nodes.Count; i++)
                {
                    object nav = _navigationProperty.GetValue(nodes[i], null);
                    PropertyInfo modeProperty = nav.GetType().GetProperty("mode");
                    object modeValue = modeProperty == null
                        ? null
                        : modeProperty.GetValue(nav, null);
                    if (modeValue == null)
                    {
                        FieldInfo modeField = nav.GetType().GetField(
                            "mode",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (modeField != null)
                            modeValue = modeField.GetValue(nav);
                    }
                    if (modeValue == null || Convert.ToInt32(modeValue) != 4)
                        continue; // Automatic navigation works from the RectTransforms.

                    SetField(nav, "selectOnUp", i > 0 ? nodes[i - 1] : null);
                    SetField(nav, "selectOnDown", i + 1 < nodes.Count ? nodes[i + 1] : null);
                    _navigationProperty.SetValue(nodes[i], nav, null);
                }
            }
            catch (Exception)
            {
                // Automatic navigation still works from the RectTransforms.
            }
        }

        // ------------------------------------------------------------- the page

        private static void Open()
        {
            try
            {
                if (_open || _settingsButton == null)
                    return;

                Transform column = _settingsButton.transform.parent;
                RectTransform columnRect = column as RectTransform;
                RectTransform settingsRect = _settingsButton.transform as RectTransform;
                if (column == null || columnRect == null || settingsRect == null)
                    return;

                if (!CaptureRowLayout(columnRect, settingsRect))
                    return;

                _column = column;
                _columnHasLayout = HasActiveLayoutGroup(column);
                _open = true;
                _tab = 0;

                HideColumnButtons();
                BuildPage();
            }
            catch (Exception e)
            {
                LogOnce(e);
                ResetState();
            }
        }

        private static bool CaptureRowLayout(RectTransform columnRect, RectTransform settingsRect)
        {
            _rowAnchorMin = settingsRect.anchorMin;
            _rowAnchorMax = settingsRect.anchorMax;
            _rowPivot = settingsRect.pivot;
            _rowSizeDelta = settingsRect.sizeDelta;
            _rowScale = settingsRect.localScale;
            _rowRectCenter = settingsRect.rect.center;

            Vector2 settingsCenter = LocalCenter(columnRect, settingsRect);
            _rowCenterX = settingsCenter.x;
            _columnBottomY = columnRect.rect.yMin;

            List<float> ys = new List<float>(16);
            for (int i = 0; i < columnRect.childCount; i++)
            {
                Transform child = columnRect.GetChild(i);
                if (child == null || !child.gameObject.activeInHierarchy
                    || !IsButtonTransform(child))
                    continue;
                RectTransform cr = child as RectTransform;
                if (cr == null)
                    continue;
                ys.Add(LocalCenter(columnRect, cr).y);
            }

            if (ys.Count == 0)
            {
                _rowTopY = settingsCenter.y;
                _rowBaseStep = FallbackStep(settingsRect);
                _rowCurrentStep = _rowBaseStep;
                return true;
            }

            ys.Sort();
            _rowTopY = ys[ys.Count - 1];

            List<float> gaps = new List<float>(8);
            for (int i = 1; i < ys.Count; i++)
            {
                float gap = ys[i] - ys[i - 1];
                if (gap > 1f)
                    gaps.Add(gap);
            }

            if (gaps.Count > 0)
            {
                gaps.Sort();
                _rowBaseStep = gaps[gaps.Count / 2];
            }
            else
            {
                _rowBaseStep = FallbackStep(settingsRect);
            }

            _rowCurrentStep = _rowBaseStep;
            return true;
        }

        private static float FallbackStep(RectTransform settingsRect)
        {
            float height = Mathf.Abs(settingsRect.rect.height * settingsRect.localScale.y);
            if (height <= 1f)
                height = Mathf.Abs(settingsRect.sizeDelta.y * settingsRect.localScale.y);
            if (height <= 1f)
                height = 60f;
            return height * 1.12f;
        }

        private static void HideColumnButtons()
        {
            HiddenColumnButtons.Clear();
            if (_column == null)
                return;

            Transform[] all = _column.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (t == null || t == _column || !IsButtonTransform(t))
                    continue;
                if (!t.gameObject.activeSelf)
                    continue;
                t.gameObject.SetActive(false);
                HiddenColumnButtons.Add(t.gameObject);
            }
        }

        private static void RestoreColumnButtons()
        {
            for (int i = 0; i < HiddenColumnButtons.Count; i++)
            {
                GameObject go = HiddenColumnButtons[i];
                if (go != null)
                    go.SetActive(true);
            }
            HiddenColumnButtons.Clear();

            if (_column != null)
                TryRebuildLayout(_column as RectTransform);
        }

        private static void BuildPage()
        {
            if (!_open || _column == null)
                return;

            HideRows();

            int total = 2 + OptionCountForTab(_tab); // category + options + Back
            ComputeRowStep(total);

            AddRow(
                () => "Category: " + TabNames[_tab],
                () =>
                {
                    _tab = (_tab + 1) % TabNames.Length;
                    BuildPage();
                });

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

            AddRow(() => "Back", ClosePanel);
            ChainRows();

            if (_columnHasLayout)
                TryRebuildLayout(_column as RectTransform);

            if (Rows.Count > 0)
            {
                int focusIndex = Rows.Count > 1 ? 1 : 0;
                Focus(Rows[focusIndex].GameObject);
            }

            if (!_loggedPage)
            {
                _loggedPage = true;
                Plugin.Log.LogInfo(
                    "InGameSettings: page built with " + Rows.Count
                    + " rows (layoutGroup=" + _columnHasLayout + ").");
            }
        }

        private static int OptionCountForTab(int tab)
        {
            switch (tab)
            {
                case 0: return 6; // 5 toggles + reset
                case 1: return 6;
                case 2: return 1;
                case 3: return 3;
                default: return 2;
            }
        }

        private static void ComputeRowStep(int totalRows)
        {
            float step = _rowBaseStep;
            if (totalRows > 1)
            {
                float available = _rowTopY - _columnBottomY;
                if (available > 1f)
                {
                    float fit = available / (totalRows - 1);
                    if (fit > 1f && fit < step)
                        step = fit;
                }
            }
            _rowCurrentStep = step;
        }

        private static void BuildCoopPage()
        {
            AddToggle("Auto hot-join", Plugin.Settings.EnableAutoHotJoin);
            AddToggle("Dynamic split screen", Plugin.Settings.EnableSplitScreen);
            AddToggle("Dialogue no-freeze", Plugin.Settings.EnableDialogueFree);
            AddToggle("Bulk tithes", Plugin.Settings.EnableBulkTithes);
            AddToggle("Co-op land purchases", Plugin.Settings.EnableCoopLandPurchase);
            AddRow(() => "Reset all to defaults", ResetToDefaults);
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

        private static void BuildCheatsPage()
        {
            AddToggle("Everything is free", Plugin.Settings.FreeEverything);
            AddToggle("Instant build and harvest", Plugin.Settings.FastActions);
        }

        // --------------------------------------------------------- row plumbing

        private static void AddToggle(string name, Setting<bool> setting)
        {
            AddRow(
                () => name + ": " + (setting.Value ? "On" : "Off"),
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
                live.FastActions.Value = defaults.FastActions.Value;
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
            if (_column == null)
                return;

            int index = Rows.Count;
            GameObject row = MakeButton("RPE_Row_" + index, action);

            if (!_columnHasLayout)
            {
                RectTransform rect = (RectTransform)row.transform;
                float centerY = _rowTopY - index * _rowCurrentStep;
                Vector3 offset = new Vector3(
                    _rowRectCenter.x * _rowScale.x,
                    _rowRectCenter.y * _rowScale.y,
                    0f);
                rect.localPosition = new Vector3(
                    _rowCenterX - offset.x,
                    centerY - offset.y,
                    0f);
            }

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

        private static GameObject MakeButton(string name, Action action)
        {
            GameObject go = UnityEngine.Object.Instantiate(
                _settingsButton.gameObject, _column, false);
            go.name = name;
            go.SetActive(true);

            RectTransform rect = (RectTransform)go.transform;
            rect.anchorMin = _rowAnchorMin;
            rect.anchorMax = _rowAnchorMax;
            rect.pivot = _rowPivot;
            rect.sizeDelta = _rowSizeDelta;
            rect.localScale = _rowScale;

            PrepareButton(go);
            Wire(go, () =>
            {
                if (action != null)
                    action();
            });
            return go;
        }

        private static Component ButtonOf(GameObject go)
        {
            if (go == null)
                return null;
            if (_mmButtonType != null)
            {
                Component mm = go.GetComponent(_mmButtonType);
                if (mm != null)
                    return mm;
            }
            return _buttonType == null ? null : go.GetComponent(_buttonType);
        }

        private static void ChainRows()
        {
            for (int i = 0; i < Rows.Count; i++)
            {
                Component up = i > 0 ? ButtonOf(Rows[i - 1].GameObject) : null;
                Component down = i + 1 < Rows.Count
                    ? ButtonOf(Rows[i + 1].GameObject)
                    : null;
                Link(ButtonOf(Rows[i].GameObject), null, down, null, up);
            }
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
                PropertyInfo modeProperty = nav.GetType().GetProperty("mode");
                if (modeProperty != null)
                {
                    modeProperty.SetValue(
                        nav, Enum.ToObject(modeProperty.PropertyType, 4), null); // Explicit
                }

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
                GameObject go = Rows[i].GameObject;
                if (go == null)
                    continue;
                go.SetActive(false);
                UnityEngine.Object.Destroy(go);
            }
            Rows.Clear();
        }

        private static void RefreshLabels()
        {
            for (int i = 0; i < Rows.Count; i++)
            {
                Row row = Rows[i];
                if (row == null || row.GameObject == null || row.Label == null)
                    continue;
                SetText(row.Text, row.Label());
            }
        }

        private static void ClosePanel()
        {
            if (!_open)
                return;

            _open = false;
            HideRows();
            RestoreColumnButtons();

            GameObject focus = _injectedButton != null
                ? _injectedButton
                : (_settingsButton == null ? null : _settingsButton.gameObject);
            Focus(focus);
        }

        private static void ResetState()
        {
            _open = false;
            HideRows();
            RestoreColumnButtons();
            _column = null;
            _columnHasLayout = false;
        }

        // -------------------------------------------------------------- helpers

        private static bool HasActiveLayoutGroup(Transform t)
        {
            if (t == null || _layoutGroupType == null)
                return false;

            try
            {
                Component[] components = t.GetComponents(_layoutGroupType);
                for (int i = 0; i < components.Length; i++)
                {
                    Behaviour behaviour = components[i] as Behaviour;
                    if (behaviour != null && behaviour.enabled)
                        return true;
                }
            }
            catch (Exception)
            {
                // No layout group.
            }
            return false;
        }

        private static void TryRebuildLayout(RectTransform rect)
        {
            if (rect == null || _layoutRebuildMethod == null)
                return;

            try
            {
                _layoutRebuildMethod.Invoke(null, new object[] { rect });
            }
            catch (Exception)
            {
                // Layout runs at the end of the frame.
            }
        }

        private static bool IsButtonTransform(Transform t)
        {
            if (t == null)
                return false;
            if (_mmButtonType != null && t.GetComponent(_mmButtonType) != null)
                return true;
            return _buttonType != null && t.GetComponent(_buttonType) != null;
        }

        private static Vector2 LocalCenter(RectTransform parent, RectTransform child)
        {
            if (parent == null || child == null)
                return Vector2.zero;
            Vector3 world = child.TransformPoint(child.rect.center);
            Vector3 local = parent.InverseTransformPoint(world);
            return new Vector2(local.x, local.y);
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
            if (go == null || action == null || _buttonType == null || _onClickProperty == null)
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

        private static void Focus(GameObject go)
        {
            if (go == null)
                return;

            Component nav = Navigator();
            Component mm = SelectableOf(go);
            bool navigated = false;

            if (nav != null && mm != null)
            {
                try
                {
                    object current = _navigatorCurrentField == null
                        ? null
                        : _navigatorCurrentField.GetValue(nav);

                    UnityEngine.Object currentUnity = current as UnityEngine.Object;
                    bool currentAlive = current != null
                                        && (ReferenceEquals(currentUnity, null)
                                            || currentUnity != null);

                    if (currentAlive && _changeSelectionMethod != null
                        && !ReferenceEquals(current, mm))
                    {
                        // ChangeSelection fires OnSelectionChanged (highlight),
                        // sets the navigation hold delay and calls NavigateTo,
                        // which selects the button through the EventSystem.
                        _changeSelectionMethod.Invoke(nav, new object[] { mm });
                        object updated = _navigatorCurrentField == null
                            ? null
                            : _navigatorCurrentField.GetValue(nav);
                        if (ReferenceEquals(updated, mm))
                        {
                            navigated = true;
                            LogFocus(go);
                        }
                    }

                    if (!navigated && _navigatorCurrentField != null)
                    {
                        object now = _navigatorCurrentField.GetValue(nav);
                        if (!ReferenceEquals(now, mm))
                        {
                            if (_forceNavigationAction != null)
                                _forceNavigationAction.Invoke(nav, null);
                            if (_navigateToMethod != null)
                            {
                                _navigateToMethod.Invoke(nav, new object[] { mm });
                                navigated = true;
                                LogFocus(go);
                            }
                            else
                            {
                                _navigatorCurrentField.SetValue(nav, mm);
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    if (!_loggedFocus)
                    {
                        _loggedFocus = true;
                        Plugin.Log.LogWarning(
                            "InGameSettings: focus failed: "
                            + e.GetType().Name + ": " + e.Message);
                    }
                }
            }

            if (navigated)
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

        private static void LogFocus(GameObject go)
        {
            if (_loggedFocus)
                return;
            _loggedFocus = true;
            Plugin.Log.LogInfo(
                "InGameSettings: focus handed to the navigator on "
                + (go == null ? "null" : go.name));
        }

        private static Component SelectableOf(GameObject go)
        {
            if (go == null)
                return null;

            if (_mmSelectableType != null)
            {
                Component direct = go.GetComponent(_mmSelectableType);
                if (direct != null)
                    return direct;
            }

            if (_mmButtonType != null)
            {
                Component button = go.GetComponent(_mmButtonType);
                if (button != null
                    && (_mmSelectableType == null
                        || _mmSelectableType.IsInstanceOfType(button)))
                    return button;
            }

            return _buttonType == null ? null : go.GetComponent(_buttonType);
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
                    // Leave it null.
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

        internal static void Tick()
        {
            if (!Active)
                return;

            // Re-apply labels every frame while open: a cloned TMP component can
            // be re-localised by its own Start/OnEnable on the frame it was made.
            if (_injectedButton != null && _injectedText != null)
            {
                if (LabelOf(_injectedText) != InjectedLabel)
                    SetText(_injectedText, InjectedLabel);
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
                    // Best-effort.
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
                Type type = target.GetType();
                PropertyInfo property = type.GetProperty(name);
                if (property != null && property.CanWrite)
                {
                    property.SetValue(target, value, null);
                    return;
                }

                FieldInfo field = type.GetField(
                    name,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (field != null)
                    field.SetValue(target, value);
            }
            catch (Exception)
            {
                // Presentation only.
            }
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
