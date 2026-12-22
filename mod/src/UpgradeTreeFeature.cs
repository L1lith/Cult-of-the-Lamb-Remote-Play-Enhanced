using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace RemotePlayEnhanced
{
    /// <summary>
    /// Makes the Divine Inspiration upgrade tree unlock smoothly in co-op:
    ///
    /// - Clicking a downstream node unlocks the whole prerequisite chain in one
    ///   step when the player has enough unspent ability points, instead of
    ///   forcing one confirmation per node.
    /// - Central (main cult / Temple) nodes become available as soon as their
    ///   tier threshold is met, even if the saved tier counter is behind.
    /// - With the free-everything cheat on, every node in the tree is visible and
    ///   selectable; clicking any node unlocks it together with all of its
    ///   prerequisites, without needing ability points. Intermediate central
    ///   upgrades are unlocked silently so only the final Temple upgrade runs
    ///   its world cutscene.
    /// </summary>
    internal static class UpgradeTreeFeature
    {
        internal const string Id = "upgrade-tree";

        internal static bool Active { get; private set; }
        internal static string Reason { get; private set; }

        // UpgradeSystem.Type has a real value at 0 (Combat_ExtraHeart1), so
        // missing/invalid upgrade ids use -1 internally.
        private const int NoUpgrade = -1;

        private static Harmony _harmony;
        private static int _patches;
        private static bool _loggedFailure;

        private static Type _controllerType;
        private static Type _dlcControllerType;
        private static Type _baseType;
        private static Type _nodeType;
        private static Type _configType;
        private static Type _tierConfigType;
        private static Type _tierType;
        private static Type _nodeStateType;
        private static Type _upgradeType;
        private static Type _upgradeSystemType;
        private static Type _biomeType;
        private static Type _dataManagerType;

        private static FieldInfo _treeNodesField;
        private static FieldInfo _configurationField;
        private static FieldInfo _tierLocksField;
        private static FieldInfo _allUpgradesField;
        private static FieldInfo _allRequiresField;
        private static FieldInfo _tierConfigsField;
        private static FieldInfo _historyField;
        private static FieldInfo _snowIncrementField;

        private static PropertyInfo _nodeUpgradeProperty;
        private static PropertyInfo _nodeTierProperty;
        private static PropertyInfo _nodeStateProperty;
        private static PropertyInfo _nodePrereqProperty;
        private static PropertyInfo _nodeRequiresUpgradeProperty;
        private static PropertyInfo _nodeRequiresBuiltProperty;
        private static PropertyInfo _nodeButtonProperty;

        private static PropertyInfo _tierConfigTierProperty;
        private static PropertyInfo _tierConfigRequiresCentralProperty;
        private static PropertyInfo _tierConfigCentralProperty;
        private static PropertyInfo _tierConfigRequiredProperty;
        private static PropertyInfo _selectableInteractableProperty;

        private static MethodInfo _nodeConfigureMethod;
        private static MethodInfo _nodeIsAvailableMethod;
        private static MethodInfo _nodeOnEnableMethod;
        private static MethodInfo _nodeForceStateMethod;
        private static MethodInfo _nodeUpdateLayersMethod;
        private static MethodInfo _menuConfigureMethod;
        private static MethodInfo _menuTreeTierMethod;
        private static MethodInfo _menuUpdateTierMethod;
        private static MethodInfo _menuPerformUnlockMethod;
        private static MethodInfo _menuOnNodeSelectedMethod;
        private static MethodInfo _menuOnShowStartedMethod;
        private static MethodInfo _menuOnHideStartedMethod;
        private static MethodInfo _menuOnUnlockCompletedMethod;

        private static MethodInfo _configGetConfigForTier;
        private static MethodInfo _configNumRequired;
        private static MethodInfo _configNumUnlocked;
        private static MethodInfo _configGetTierFromUpgrade;

        private static MethodInfo _upgradeUnlockAbility;
        private static MethodInfo _upgradeGetUnlocked;
        private static MethodInfo _upgradeGetPoints;
        private static MethodInfo _upgradeSetPoints;

        private static Component _activeMenu;
        private static bool _unlockInProgress;
        private static int _unlockFrame;
        private static HashSet<int> _suppressedCentral = new HashSet<int>();
        private static int _scheduledCentral = -1;
        private static int _scheduledCentralTier = -1;
        private static bool _loggedCheat;
        private static bool _loggedChain;

        internal static void Install()
        {
            Active = false;
            Reason = null;
            _patches = 0;
            _activeMenu = null;
            _unlockInProgress = false;

            try
            {
                _controllerType = AccessTools.TypeByName("Lamb.UI.UIUpgradeTreeMenuController");
                _dlcControllerType = AccessTools.TypeByName("Lamb.UI.UIDLCUpgradeTreeMenuController");
                _nodeType = AccessTools.TypeByName("Lamb.UI.UpgradeTreeNode");
                _configType = AccessTools.TypeByName("Lamb.UI.Assets.UpgradeTreeConfiguration");
                _upgradeSystemType = AccessTools.TypeByName("UpgradeSystem");
                _biomeType = AccessTools.TypeByName("BiomeBaseManager");
                _dataManagerType = AccessTools.TypeByName("DataManager");

                if (_controllerType == null || _nodeType == null || _configType == null
                    || _upgradeSystemType == null)
                {
                    Reason = "upgrade tree types not found";
                    return;
                }

                _baseType = _controllerType.BaseType;
                _tierType = _nodeType.GetNestedType("TreeTier");
                _nodeStateType = _nodeType.GetNestedType("NodeState");
                _upgradeType = _upgradeSystemType.GetNestedType("Type");
                _tierConfigType = _configType.GetNestedType("TreeTierConfig");

                if (_baseType == null || _tierType == null || _nodeStateType == null
                    || _upgradeType == null || _tierConfigType == null)
                {
                    Reason = "upgrade tree nested types not found";
                    return;
                }

                _treeNodesField = AccessTools.Field(_baseType, "_treeNodes");
                _configurationField = AccessTools.Field(_baseType, "_configuration");
                _tierLocksField = AccessTools.Field(_baseType, "_tierLocks");
                _allUpgradesField = AccessTools.Field(_configType, "_allUpgrades");
                _allRequiresField = AccessTools.Field(_configType, "_allUpgradesRequiringUpgrade");
                _tierConfigsField = AccessTools.Field(_configType, "_tierConfigurations");
                if (_dataManagerType != null)
                {
                    _historyField = AccessTools.Field(_dataManagerType, "HistoryOfStructures");
                    _snowIncrementField = AccessTools.Field(_dataManagerType, "DLCUpgradeTreeSnowIncrement");
                }

                _nodeUpgradeProperty = AccessTools.Property(_nodeType, "Upgrade");
                _nodeTierProperty = AccessTools.Property(_nodeType, "NodeTier");
                _nodeStateProperty = AccessTools.Property(_nodeType, "State");
                _nodePrereqProperty = AccessTools.Property(_nodeType, "PrerequisiteNodes");
                _nodeRequiresUpgradeProperty = AccessTools.Property(_nodeType, "RequiresUpgrade");
                _nodeRequiresBuiltProperty = AccessTools.Property(_nodeType, "RequiresBuiltStructure");
                _nodeButtonProperty = AccessTools.Property(_nodeType, "Button");

                _tierConfigTierProperty = AccessTools.Property(_tierConfigType, "Tier");
                _tierConfigRequiresCentralProperty = AccessTools.Property(
                    _tierConfigType, "RequiresCentralTier");
                _tierConfigCentralProperty = AccessTools.Property(_tierConfigType, "CentralNode");
                _tierConfigRequiredProperty = AccessTools.Property(
                    _tierConfigType, "NumRequiredToUnlock");
                Type selectable = AccessTools.TypeByName("UnityEngine.UI.Selectable");
                _selectableInteractableProperty = selectable == null
                    ? null
                    : AccessTools.Property(selectable, "interactable");

                _nodeConfigureMethod = AccessTools.Method(
                    _nodeType, "Configure", new[] { _tierType, typeof(bool) });
                _nodeIsAvailableMethod = AccessTools.Method(_nodeType, "IsAvailable");
                _nodeOnEnableMethod = AccessTools.Method(_nodeType, "OnEnable");
                _nodeForceStateMethod = AccessTools.Method(
                    _nodeType, "ForceState", new[] { _nodeStateType });
                _nodeUpdateLayersMethod = AccessTools.Method(_nodeType, "UpdateAnimationLayerStates");

                _menuConfigureMethod = AccessTools.Method(_baseType, "Configure", Type.EmptyTypes);
                _menuTreeTierMethod = AccessTools.Method(_baseType, "TreeTier", Type.EmptyTypes);
                _menuUpdateTierMethod = AccessTools.Method(
                    _baseType, "UpdateTier", new[] { _tierType });
                _menuPerformUnlockMethod = AccessTools.Method(
                    _baseType, "PerformUnlock", new[] { _nodeType });
                _menuOnNodeSelectedMethod = AccessTools.Method(
                    _baseType, "OnNodeSelected", new[] { _nodeType });
                _menuOnShowStartedMethod = AccessTools.Method(
                    _baseType, "OnShowStarted", Type.EmptyTypes);
                _menuOnHideStartedMethod = AccessTools.Method(
                    _baseType, "OnHideStarted", Type.EmptyTypes);
                _menuOnUnlockCompletedMethod = AccessTools.Method(
                    _baseType, "OnUnlockAnimationCompleted", Type.EmptyTypes);

                _configGetConfigForTier = AccessTools.Method(
                    _configType, "GetConfigForTier", new[] { _tierType });
                _configNumRequired = AccessTools.Method(
                    _configType, "NumRequiredNodesForTier", new[] { _tierType });
                _configNumUnlocked = AccessTools.Method(
                    _configType, "NumUnlockedUpgrades", Type.EmptyTypes);
                _configGetTierFromUpgrade = AccessTools.Method(
                    _configType, "GetTierFromUpgrade", new[] { _upgradeType });

                _upgradeUnlockAbility = AccessTools.Method(
                    _upgradeSystemType, "UnlockAbility", new[] { _upgradeType, typeof(bool) });
                _upgradeGetUnlocked = AccessTools.Method(
                    _upgradeSystemType, "GetUnlocked", new[] { _upgradeType });
                _upgradeGetPoints = AccessTools.PropertyGetter(_upgradeSystemType, "AbilityPoints");
                _upgradeSetPoints = AccessTools.PropertySetter(_upgradeSystemType, "AbilityPoints");

                if (_treeNodesField == null || _configurationField == null
                    || _menuConfigureMethod == null || _menuPerformUnlockMethod == null
                    || _menuOnNodeSelectedMethod == null || _nodeConfigureMethod == null
                    || _upgradeUnlockAbility == null || _upgradeGetUnlocked == null)
                {
                    Reason = "upgrade tree members incomplete";
                    return;
                }

                _harmony = new Harmony(Plugin.Guid + ".upgrade-tree");
                Patch(_nodeConfigureMethod, null, "NodeConfigurePostfix");
                Patch(_nodeIsAvailableMethod, "NodeIsAvailablePrefix", null);
                Patch(_nodeOnEnableMethod, "NodeOnEnablePrefix", null);
                Patch(_menuOnNodeSelectedMethod, "OnNodeSelectedPrefix", null);
                Patch(_menuOnShowStartedMethod, "MenuShowStartedPrefix", null);
                Patch(_menuOnHideStartedMethod, "MenuHideStartedPrefix", null);
                Patch(_menuOnUnlockCompletedMethod, null, "UnlockAnimationCompletedPostfix");

                if (_dlcControllerType != null)
                {
                    Patch(AccessTools.Method(
                        _dlcControllerType, "OnNodeSelected", new[] { _nodeType }),
                        "OnNodeSelectedPrefix", null);
                    Patch(AccessTools.Method(
                        _dlcControllerType, "OnShowStarted", Type.EmptyTypes),
                        "MenuShowStartedPrefix", null);
                    Patch(AccessTools.Method(
                        _dlcControllerType, "OnHideStarted", Type.EmptyTypes),
                        "MenuHideStartedPrefix", null);
                }

                if (_biomeType != null)
                {
                    MethodInfo upgradeBase = AccessTools.Method(
                        _biomeType, "UpgradeBase", new[] { _upgradeType });
                    Patch(upgradeBase, "UpgradeBasePrefix", null);
                }

                if (_patches == 0)
                {
                    Reason = "no upgrade tree hooks could be installed";
                    _harmony = null;
                    return;
                }

                Active = true;
                Reason = "chain unlocks, central tier refresh and free-mode tree";
                Plugin.Log.LogInfo("UpgradeTree: " + Reason + " (" + _patches + " patches)");
            }
            catch (Exception e)
            {
                Active = false;
                Reason = "reflection failed: " + e.GetType().Name + ": " + e.Message;
                Plugin.Log.LogWarning("UpgradeTree: " + Reason);
                _harmony = null;
            }
        }

        private static bool Patch(MethodInfo method, string prefix, string postfix)
        {
            if (method == null || _harmony == null)
                return false;

            try
            {
                HarmonyMethod pre = string.IsNullOrEmpty(prefix)
                    ? null
                    : new HarmonyMethod(Resolve(prefix));
                HarmonyMethod post = string.IsNullOrEmpty(postfix)
                    ? null
                    : new HarmonyMethod(Resolve(postfix));
                if (pre == null && post == null)
                    return false;

                _harmony.Patch(method, prefix: pre, postfix: post);
                _patches += 1;
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning(
                    "UpgradeTree: could not patch " + method.Name + ": "
                    + e.GetType().Name + ": " + e.Message);
                return false;
            }
        }

        private static MethodInfo Resolve(string name)
        {
            return typeof(UpgradeTreeFeature).GetMethod(
                name, BindingFlags.Static | BindingFlags.NonPublic);
        }

        // ------------------------------------------------------------- node hooks

        private static bool NodeIsAvailablePrefix(ref bool __result)
        {
            if (!Active || !FreeEverythingFeature.Enabled())
                return true;

            __result = true;
            return false;
        }

        private static bool NodeOnEnablePrefix()
        {
            if (!Active || !FreeEverythingFeature.Enabled())
                return true;

            // Every node stays active and selectable in free-mode; the Configure
            // postfix restores its visible available/unlocked state.
            return false;
        }

        private static void NodeConfigurePostfix(object __instance)
        {
            if (!Active)
                return;

            Component node = __instance as Component;
            if (node == null)
                return;

            if (FreeEverythingFeature.Enabled())
            {
                int upgrade = NodeUpgrade(node);
                SetNodeVisual(node, IsUnlockedType(upgrade) ? 4 : 3, true);
                return;
            }

            try
            {
                ElevateCentralNode(node, null, 0, false);
            }
            catch (Exception)
            {
                // Node visibility is cosmetic; never break tree construction.
            }
        }

        // ------------------------------------------------------------ menu hooks

        private static void MenuShowStartedPrefix(object __instance)
        {
            if (!Active)
                return;

            _activeMenu = __instance as Component;
            _unlockInProgress = false;
            _unlockFrame = 0;
            _loggedChain = false;
            _suppressedCentral.Clear();
            _scheduledCentral = -1;
            _scheduledCentralTier = -1;

            if (_activeMenu == null)
                return;

            try
            {
                ResetCursorLock(_activeMenu);
                if (FreeEverythingFeature.Enabled())
                {
                    EnsureAllNodesCheat(_activeMenu);
                    if (!_loggedCheat)
                    {
                        _loggedCheat = true;
                        Plugin.Log.LogInfo("UpgradeTree: free-mode unlocked tree view active.");
                    }
                }
                else
                {
                    EnsureCentralAvailability(_activeMenu);
                }
            }
            catch (Exception)
            {
                // Never block the menu from opening.
            }
        }

        private static void ResetCursorLock(Component menu)
        {
            if (menu == null)
                return;

            try
            {
                FieldInfo cursorField = null;
                Type search = menu.GetType();
                while (search != null && cursorField == null)
                {
                    cursorField = search.GetField(
                        "_cursor",
                        BindingFlags.Instance | BindingFlags.Public
                        | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    search = search.BaseType;
                }
                object cursor = cursorField == null ? null : cursorField.GetValue(menu);
                if (cursor == null)
                    return;

                Type cursorType = cursor.GetType();
                FieldInfo lockField = cursorType.GetField(
                    "LockPosition",
                    BindingFlags.Instance | BindingFlags.Public
                    | BindingFlags.NonPublic);
                if (lockField != null && lockField.FieldType == typeof(bool))
                    lockField.SetValue(cursor, false);

                PropertyInfo enabledProperty = null;
                Type behaviourSearch = cursorType;
                while (behaviourSearch != null && enabledProperty == null)
                {
                    enabledProperty = behaviourSearch.GetProperty(
                        "enabled",
                        BindingFlags.Instance | BindingFlags.Public
                        | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                    behaviourSearch = behaviourSearch.BaseType;
                }
                if (enabledProperty != null && enabledProperty.CanWrite
                    && enabledProperty.PropertyType == typeof(bool))
                    enabledProperty.SetValue(cursor, true, null);
            }
            catch (Exception)
            {
                // Cursor state is cosmetic; never block the menu.
            }
        }

        private static void MenuHideStartedPrefix(object __instance)
        {
            if (!Active)
                return;

            Component menu = __instance as Component;
            if (menu != null && ReferenceEquals(menu, _activeMenu))
            {
                _activeMenu = null;
                _unlockInProgress = false;
                _unlockFrame = 0;
            }
        }

        private static void UnlockAnimationCompletedPostfix()
        {
            if (!Active)
                return;

            _unlockInProgress = false;
            _unlockFrame = 0;

            if (_activeMenu == null)
                return;

            if (FreeEverythingFeature.Enabled())
                EnsureAllNodesCheat(_activeMenu);
            else
                EnsureCentralAvailability(_activeMenu);
        }

        private static bool UpgradeBasePrefix(object __0)
        {
            if (!Active)
                return true;

            int type = ToInt(__0);
            if (_suppressedCentral.Remove(type))
            {
                Plugin.Log.LogInfo(
                    "UpgradeTree: skipped intermediate central cutscene "
                    + type + "; the final Temple upgrade will run it.");
                return false;
            }

            if (_scheduledCentral == type)
            {
                _scheduledCentral = -1;
                _scheduledCentralTier = -1;
            }

            return true;
        }

        // ------------------------------------------------------- click handling

        private static bool OnNodeSelectedPrefix(MonoBehaviour __instance, object __0)
        {
            if (!Active)
                return true;

            Component menu = __instance;
            Component node = __0 as Component;
            if (menu == null || node == null)
                return true;

            if (_activeMenu == null)
                _activeMenu = menu;

            if (_unlockInProgress && Time.frameCount - _unlockFrame < 900)
                return false;
            _unlockInProgress = false;

            int targetUpgrade = NodeUpgrade(node);
            if (targetUpgrade < 0)
                return true;

            bool cheat = FreeEverythingFeature.Enabled();
            bool alreadyUnlocked = IsUnlockedType(targetUpgrade);
            int targetState = NodeState(node);
            Plugin.Log.LogInfo(
                "UpgradeTree: selected node " + targetUpgrade
                + " state=" + targetState + " free=" + cheat
                + " unlocked=" + alreadyUnlocked + ".");
            if (!cheat)
                return true; // cheats off: let the game enforce vanilla rules/costs
            if (alreadyUnlocked)
                return false;

            Snapshot snap = BuildSnapshot(menu);
            if (snap == null)
                return true;

            List<int> preTypes;
            int cost;
            bool handled = BuildChain(snap, node, targetUpgrade, cheat, out preTypes, out cost);
            if (!handled)
            {
                Plugin.Log.LogInfo(
                    "UpgradeTree: no unlock chain built for " + targetUpgrade + ".");
                return true;
            }

            if (!cheat)
            {
                if (targetState == 3 && preTypes.Count == 0)
                    return true; // vanilla hold-to-confirm for a directly available node

                int points = CurrentPoints();
                if (points < cost)
                    return true;
            }

            if (!ExecuteUnlockChain(menu, node, targetUpgrade, preTypes, cost, cheat, snap))
                return true;

            return false;
        }

        // ------------------------------------------------------------- tick

        internal static void Tick()
        {
            if (!Active)
                return;

            if (_unlockInProgress && Time.frameCount - _unlockFrame > 1200)
            {
                _unlockInProgress = false;
                _unlockFrame = 0;
            }

            if (_activeMenu == null)
                return;

            if (!_activeMenu.gameObject.activeInHierarchy)
            {
                _activeMenu = null;
                return;
            }

            try
            {
                if (FreeEverythingFeature.Enabled())
                    EnsureAllNodesCheat(_activeMenu);
                else
                    EnsureCentralAvailability(_activeMenu);
            }
            catch (Exception)
            {
                // Keep the game running; each frame retries.
            }
        }

        // --------------------------------------------------- visibility / states

        private static void EnsureAllNodesCheat(Component menu)
        {
            IList nodes = _treeNodesField == null ? null : _treeNodesField.GetValue(menu) as IList;
            if (nodes != null)
            {
                for (int i = 0; i < nodes.Count; i++)
                {
                    Component node = nodes[i] as Component;
                    if (node == null)
                        continue;

                    int upgrade = NodeUpgrade(node);
                    int desired = IsUnlockedType(upgrade) ? 4 : 3;
                    SetNodeVisual(node, desired, true);
                }
            }

            if (_tierLocksField != null)
            {
                IList locks = _tierLocksField.GetValue(menu) as IList;
                if (locks != null)
                {
                    for (int i = 0; i < locks.Count; i++)
                    {
                        Component icon = locks[i] as Component;
                        if (icon != null && icon.gameObject.activeSelf)
                            icon.gameObject.SetActive(false);
                    }
                }
            }
        }

        private static void EnsureCentralAvailability(Component menu)
        {
            object config = _configurationField.GetValue(menu);
            IList nodes = _treeNodesField.GetValue(menu) as IList;
            if (config == null || nodes == null)
                return;

            int currentTier = CurrentTier(menu);
            for (int i = 0; i < nodes.Count; i++)
            {
                Component node = nodes[i] as Component;
                if (node == null)
                    continue;
                ElevateCentralNode(node, config, currentTier, true);
            }
        }

        private static void ElevateCentralNode(
            Component node,
            object config,
            int currentTier,
            bool hasConfig)
        {
            if (node == null)
                return;

            int upgrade = NodeUpgrade(node);
            if (upgrade < 0 || IsUnlockedType(upgrade))
                return;

            Component menu = _activeMenu;
            if (!hasConfig || config == null)
            {
                if (menu == null && _controllerType != null)
                    menu = node.GetComponentInParent(_controllerType) as Component;
                if (menu == null)
                    return;
                config = _configurationField.GetValue(menu);
                if (config == null)
                    return;
                currentTier = CurrentTier(menu);
            }

            int tier = NodeTier(node);
            object tierConfig = GetTierConfig(config, tier);
            if (tierConfig == null)
                return;

            if (!GetBool(_tierConfigRequiresCentralProperty, tierConfig, false))
                return;
            if (ToInt(_tierConfigCentralProperty.GetValue(tierConfig, null)) != upgrade)
                return;

            if (_nodeRequiresUpgradeProperty != null)
            {
                int requires = ToInt(_nodeRequiresUpgradeProperty.GetValue(node, null));
                if (requires != 0 && !IsUnlockedType(requires))
                    return;
            }
            if (_nodeRequiresBuiltProperty != null && _historyField != null)
            {
                int built = ToInt(_nodeRequiresBuiltProperty.GetValue(node, null));
                if (built != 0 && !HistoryContains(built))
                    return;
            }

            int required = NumRequiredNodesForTier(config, tier);
            int unlocked = NumUnlockedUpgrades(config);
            if (unlocked < required)
                return;
            if (!PrerequisitesSatisfied(node))
                return;

            int state = NodeState(node);
            if (state == 3 || state == 4)
                return;

            SetNodeVisual(node, 3, true);
        }

        private static bool PrerequisitesSatisfied(Component node)
        {
            Array prereqs = _nodePrereqProperty == null
                ? null
                : _nodePrereqProperty.GetValue(node, null) as Array;
            if (prereqs == null || prereqs.Length == 0)
                return true;

            for (int i = 0; i < prereqs.Length; i++)
            {
                Component p = prereqs.GetValue(i) as Component;
                if (p == null)
                    continue;
                if (NodeState(p) == 4 || IsUnlockedType(NodeUpgrade(p)))
                    return true;
            }
            return false;
        }

        private static void SetNodeVisual(Component node, int desiredState, bool activate)
        {
            if (node == null)
                return;

            try
            {
                int state = NodeState(node);
                if (state != desiredState && _nodeForceStateMethod != null)
                {
                    _nodeForceStateMethod.Invoke(
                        node,
                        new object[] { Enum.ToObject(_nodeStateType, desiredState) });
                }

                if (activate && !node.gameObject.activeSelf)
                    node.gameObject.SetActive(true);

                if (_nodeUpdateLayersMethod != null && state != desiredState)
                    _nodeUpdateLayersMethod.Invoke(node, null);

                Component button = _nodeButtonProperty == null
                    ? null
                    : _nodeButtonProperty.GetValue(node, null) as Component;
                if (button != null && _selectableInteractableProperty != null)
                {
                    object current = _selectableInteractableProperty.GetValue(button, null);
                    if (!(current is bool enabled && enabled))
                        _selectableInteractableProperty.SetValue(button, true, null);
                }
            }
            catch (Exception)
            {
                // Visual only.
            }
        }

        // ------------------------------------------------------ chain building

        private sealed class Snapshot
        {
            internal Component Menu;
            internal object Config;
            internal IList Nodes;
            internal Dictionary<int, Component> NodeByUpgrade = new Dictionary<int, Component>();
            internal Dictionary<int, int> TierByUpgrade = new Dictionary<int, int>();
            internal Dictionary<int, List<int>> HardPrereqs = new Dictionary<int, List<int>>();
            internal Dictionary<int, List<int>> DirectPrereqs = new Dictionary<int, List<int>>();
            internal Dictionary<int, List<int>> ConfigParents = new Dictionary<int, List<int>>();
            internal Dictionary<int, int> RequiresUpgrade = new Dictionary<int, int>();
            internal List<object> TierConfigs = new List<object>();
            internal List<int> AllUpgrades = new List<int>();
        }

        private static Snapshot BuildSnapshot(Component menu)
        {
            if (menu == null)
                return null;

            Snapshot snap = new Snapshot { Menu = menu };
            snap.Config = _configurationField.GetValue(menu);
            snap.Nodes = _treeNodesField.GetValue(menu) as IList;
            if (snap.Config == null || snap.Nodes == null)
                return null;

            for (int i = 0; i < snap.Nodes.Count; i++)
            {
                Component node = snap.Nodes[i] as Component;
                if (node == null)
                    continue;

                int upgrade = NodeUpgrade(node);
                if (upgrade < 0)
                    continue;

                snap.NodeByUpgrade[upgrade] = node;
                snap.TierByUpgrade[upgrade] = NodeTier(node);
                snap.HardPrereqs[upgrade] = new List<int>();
                snap.DirectPrereqs[upgrade] = DirectPrerequisiteList(node);

                int req = _nodeRequiresUpgradeProperty == null
                    ? 0
                    : ToInt(_nodeRequiresUpgradeProperty.GetValue(node, null));
                if (req != 0)
                    snap.RequiresUpgrade[upgrade] = req;
            }

            if (_allUpgradesField != null)
            {
                IList all = _allUpgradesField.GetValue(snap.Config) as IList;
                if (all != null)
                {
                    for (int i = 0; i < all.Count; i++)
                    {
                        snap.AllUpgrades.Add(ToInt(all[i]));
                    }
                }
            }

            if (_allRequiresField != null)
            {
                IList requires = _allRequiresField.GetValue(snap.Config) as IList;
                if (requires != null)
                {
                    for (int i = 0; i < requires.Count; i++)
                    {
                        object entry = requires[i];
                        if (entry == null)
                            continue;

                        Type entryType = entry.GetType();
                        FieldInfo parentField = entryType.GetField("Upgrade");
                        FieldInfo childrenField = entryType.GetField("Children");
                        if (parentField == null || childrenField == null)
                            continue;

                        int parent = ToInt(parentField.GetValue(entry));
                        IList children = childrenField.GetValue(entry) as IList;
                        if (children == null)
                            continue;

                        for (int c = 0; c < children.Count; c++)
                        {
                            int child = ToInt(children[c]);
                            if (!snap.ConfigParents.TryGetValue(child, out List<int> parents))
                            {
                                parents = new List<int>();
                                snap.ConfigParents[child] = parents;
                            }
                            if (!parents.Contains(parent))
                                parents.Add(parent);
                            if (!snap.HardPrereqs.ContainsKey(parent))
                                snap.HardPrereqs[parent] = new List<int>();
                        }
                    }
                }
            }

            if (_tierConfigsField != null)
            {
                IList tiers = _tierConfigsField.GetValue(snap.Config) as IList;
                if (tiers != null)
                {
                    for (int i = 0; i < tiers.Count; i++)
                    {
                        if (tiers[i] != null)
                            snap.TierConfigs.Add(tiers[i]);
                    }
                }
            }

            return snap;
        }

        private static List<int> DirectPrerequisiteList(Component node)
        {
            List<int> list = new List<int>();
            if (node == null)
                return list;

            Array prereqs = _nodePrereqProperty == null
                ? null
                : _nodePrereqProperty.GetValue(node, null) as Array;
            if (prereqs != null)
            {
                for (int i = 0; i < prereqs.Length; i++)
                {
                    Component p = prereqs.GetValue(i) as Component;
                    if (p == null)
                        continue;
                    int t = NodeUpgrade(p);
                    if (t >= 0 && !list.Contains(t))
                        list.Add(t);
                }
            }

            return list;
        }

        private static void AddHardPrereq(Snapshot snap, int child, int parent)
        {
            if (!snap.HardPrereqs.TryGetValue(child, out List<int> list))
            {
                list = new List<int>();
                snap.HardPrereqs[child] = list;
            }
            if (!list.Contains(parent))
                list.Add(parent);
            if (!snap.HardPrereqs.ContainsKey(parent))
                snap.HardPrereqs[parent] = new List<int>();
        }

        /// <summary>
        /// The game treats a node's prerequisite nodes as alternatives (any one
        /// unlocked makes it available). Pick the cheapest one that is not
        /// unlocked yet, preferring one already in the chain.
        /// </summary>
        private static int ChoosePrerequisite(
            Snapshot snap,
            List<int> options,
            HashSet<int> closure)
        {
            for (int i = 0; i < options.Count; i++)
            {
                if (IsUnlockedType(options[i]))
                    return NoUpgrade;
            }

            for (int i = 0; i < options.Count; i++)
            {
                if (options[i] >= 0 && closure.Contains(options[i]))
                    return options[i];
            }

            int best = NoUpgrade;
            int bestTier = int.MaxValue;
            for (int i = 0; i < options.Count; i++)
            {
                int option = options[i];
                if (option < 0)
                    continue;
                int tier = TierOfUpgrade(snap, option);
                if (tier < bestTier || (tier == bestTier && (best < 0 || option < best)))
                {
                    best = option;
                    bestTier = tier;
                }
            }
            return best;
        }

        private static bool BuildChain(
            Snapshot snap,
            Component targetNode,
            int targetUpgrade,
            bool cheat,
            out List<int> preTypes,
            out int cost)
        {
            preTypes = new List<int>();
            cost = 0;

            HashSet<int> closure = new HashSet<int>();
            Queue<int> queue = new Queue<int>();

            void AddType(int type)
            {
                if (type < 0 || IsUnlockedType(type))
                    return;
                if (closure.Add(type))
                    queue.Enqueue(type);
            }

            void ExpandQueue()
            {
                while (queue.Count > 0)
                {
                    int u = queue.Dequeue();

                    if (snap.RequiresUpgrade.TryGetValue(u, out int required)
                        && required != 0 && !IsUnlockedType(required))
                    {
                        AddType(required);
                        AddHardPrereq(snap, u, required);
                    }

                    List<int> options = null;
                    if (!snap.DirectPrereqs.TryGetValue(u, out options)
                        || options.Count == 0)
                    {
                        snap.ConfigParents.TryGetValue(u, out options);
                    }

                    if (options != null && options.Count > 0)
                    {
                        int chosen = ChoosePrerequisite(snap, options, closure);
                        if (chosen >= 0)
                        {
                            AddType(chosen);
                            AddHardPrereq(snap, u, chosen);
                        }
                    }
                }
            }

            AddType(targetUpgrade);
            ExpandQueue();

            int targetTier = NodeTier(targetNode);
            int maxTier = targetTier;
            foreach (int u in closure)
            {
                if (snap.TierByUpgrade.TryGetValue(u, out int tier) && tier > maxTier)
                    maxTier = tier;
            }

            int currentTier = CurrentTier(snap.Menu);
            Dictionary<int, int> requiredCounts = new Dictionary<int, int>();
            HashSet<int> centralTypes = new HashSet<int>();
            int previousCentral = NoUpgrade;

            for (int t = currentTier + 1; t <= maxTier; t++)
            {
                object tierConfig = GetTierConfig(snap.Config, t);
                if (tierConfig == null)
                    continue;

                requiredCounts[t] = NumRequiredNodesForTier(snap.Config, t);

                int central = GetBool(_tierConfigRequiresCentralProperty, tierConfig, false)
                    ? ToInt(_tierConfigCentralProperty.GetValue(tierConfig, null))
                    : NoUpgrade;
                bool centralLocked = central >= 0 && !IsUnlockedType(central);

                if (centralLocked)
                {
                    centralTypes.Add(central);
                    if (previousCentral >= 0 && previousCentral != central)
                        AddHardPrereq(snap, central, previousCentral);
                    AddType(central);
                }

                if (central >= 0)
                    previousCentral = central;
            }

            int targetCentralTier = CentralTierOf(snap, targetUpgrade);
            if (targetCentralTier >= 0 && targetCentralTier <= currentTier)
                requiredCounts[targetCentralTier] =
                    NumRequiredNodesForTier(snap.Config, targetCentralTier);

            ExpandQueue();

            // Expand closure tiers again if any central prerequisite pulled in
            // nodes from an even higher tier (normally never happens).
            foreach (int u in closure)
            {
                if (snap.TierByUpgrade.TryGetValue(u, out int tier) && tier > maxTier)
                    maxTier = tier;
            }

            List<int> pre = new List<int>();
            foreach (int u in closure)
            {
                if (u != targetUpgrade)
                    pre.Add(u);
            }

            if (!cheat)
            {
                // Fill the tier count thresholds with currently available side
                // nodes so a central upgrade can be unlocked in the same click.
                if (requiredCounts.Count > 0)
                {
                    int maxRequired = 0;
                    foreach (int value in requiredCounts.Values)
                    {
                        if (value > maxRequired)
                            maxRequired = value;
                    }

                    int unlocked = NumUnlockedUpgrades(snap.Config);
                    int countablePre = 0;
                    for (int i = 0; i < pre.Count; i++)
                    {
                        if (TierOfUpgrade(snap, pre[i]) <= currentTier)
                            countablePre += 1;
                    }

                    while (maxRequired > 0
                           && unlocked + countablePre < maxRequired)
                    {
                        int filler = PickAvailableFiller(snap, closure, targetUpgrade);
                        if (filler < 0)
                            return false;
                        closure.Add(filler);
                        pre.Add(filler);
                        countablePre += 1;
                    }
                }

                // Verify every node in the chain can legally be unlocked without
                // the cheat (built-structure and DLC snow requirements).
                for (int i = 0; i < pre.Count; i++)
                {
                    if (!CanUnlockNormal(snap, pre[i]))
                        return false;
                }
                if (!CanUnlockNormal(snap, targetUpgrade))
                    return false;
            }

            // Order prerequisites before their dependants, and central upgrades
            // by ascending tier.
            preTypes = OrderPrerequisites(snap, pre, centralTypes);

            cost = preTypes.Count + 1;
            return true;
        }

        private static int PickAvailableFiller(
            Snapshot snap,
            HashSet<int> closure,
            int targetUpgrade)
        {
            int best = NoUpgrade;
            int bestTier = int.MaxValue;

            foreach (KeyValuePair<int, Component> pair in snap.NodeByUpgrade)
            {
                int upgrade = pair.Key;
                if (upgrade == targetUpgrade || closure.Contains(upgrade) || IsUnlockedType(upgrade))
                    continue;
                if (CentralTierOf(snap, upgrade) >= 0)
                    continue;

                Component node = pair.Value;
                if (node == null || NodeState(node) != 3)
                    continue;
                if (!CanUnlockNormal(snap, upgrade))
                    continue;

                int tier = snap.TierByUpgrade.TryGetValue(upgrade, out int t) ? t : 0;
                if (tier < bestTier || (tier == bestTier && (best < 0 || upgrade < best)))
                {
                    best = upgrade;
                    bestTier = tier;
                }
            }

            return best;
        }

        private static List<int> OrderPrerequisites(
            Snapshot snap,
            List<int> pre,
            HashSet<int> centralTypes)
        {
            List<int> ordered = new List<int>();
            List<int> remaining = new List<int>(pre);

            while (remaining.Count > 0)
            {
                int pickIndex = -1;
                for (int i = 0; i < remaining.Count; i++)
                {
                    int u = remaining[i];
                    if (DependenciesReady(snap, u, remaining, ordered))
                    {
                        // Prefer side nodes first, then central nodes by ascending
                        // tier, so count thresholds are met before a central unlock.
                        if (pickIndex < 0)
                        {
                            pickIndex = i;
                        }
                        else
                        {
                            int best = remaining[pickIndex];
                            bool uCentral = centralTypes.Contains(u);
                            bool bestCentral = centralTypes.Contains(best);
                            if (uCentral != bestCentral)
                            {
                                if (!uCentral)
                                    pickIndex = i;
                            }
                            else if (TierOfUpgrade(snap, u) < TierOfUpgrade(snap, best))
                            {
                                pickIndex = i;
                            }
                        }
                    }
                }

                if (pickIndex < 0)
                    pickIndex = 0;

                int chosen = remaining[pickIndex];
                remaining.RemoveAt(pickIndex);
                ordered.Add(chosen);
            }

            return ordered;
        }

        private static bool DependenciesReady(
            Snapshot snap,
            int upgrade,
            List<int> remaining,
            List<int> ordered)
        {
            if (snap.HardPrereqs.TryGetValue(upgrade, out List<int> prereqs))
            {
                for (int i = 0; i < prereqs.Count; i++)
                {
                    int dep = prereqs[i];
                    if (IsUnlockedType(dep) || ordered.Contains(dep))
                        continue;
                    if (remaining.Contains(dep))
                        return false;
                }
            }
            return true;
        }

        private static bool CanUnlockNormal(Snapshot snap, int upgrade)
        {
            if (IsUnlockedType(upgrade))
                return true;

            Component node;
            if (!snap.NodeByUpgrade.TryGetValue(upgrade, out node) || node == null)
                return true;

            if (_historyField != null && _nodeRequiresBuiltProperty != null)
            {
                int built = ToInt(_nodeRequiresBuiltProperty.GetValue(node, null));
                if (built != 0 && !HistoryContains(built))
                    return false;
            }

            if ((upgrade == 312 || upgrade == 313) && _snowIncrementField != null)
            {
                int snow = HistorySnowIncrement();
                if (upgrade == 312 && snow < 1)
                    return false;
                if (upgrade == 313 && snow < 2)
                    return false;
            }

            return true;
        }

        private static bool HistoryContains(int structureType)
        {
            if (_historyField == null || _dataManagerType == null)
                return true;

            try
            {
                UnityEngine.Object manager = UnityEngine.Object.FindObjectOfType(_dataManagerType);
                if (manager == null)
                    return true;
                IList history = _historyField.GetValue(manager) as IList;
                if (history == null)
                    return true;

                for (int i = 0; i < history.Count; i++)
                {
                    if (ToInt(history[i]) == structureType)
                        return true;
                }
                return false;
            }
            catch (Exception)
            {
                return true;
            }
        }

        private static int HistorySnowIncrement()
        {
            if (_snowIncrementField == null || _dataManagerType == null)
                return 0;

            try
            {
                UnityEngine.Object manager = UnityEngine.Object.FindObjectOfType(_dataManagerType);
                if (manager == null)
                    return 0;
                return ToInt(_snowIncrementField.GetValue(manager));
            }
            catch (Exception)
            {
                return 0;
            }
        }

        // ------------------------------------------------------- chain execution

        private static bool ExecuteUnlockChain(
            Component menu,
            Component targetNode,
            int targetUpgrade,
            List<int> preTypes,
            int cost,
            bool cheat,
            Snapshot snap)
        {
            try
            {
                if (!cheat)
                {
                    int points = CurrentPoints();
                    if (points < cost)
                        return false;

                    int preCount = preTypes.Count;
                    if (preCount > 0 && _upgradeSetPoints != null)
                    {
                        int remaining = Mathf.Max(0, points - preCount);
                        _upgradeSetPoints.Invoke(null, new object[] { remaining });
                    }
                }

                // Central upgrades in the chain: only the highest tier one runs
                // its world cutscene; lower ones are unlocked silently so two
                // Temple upgrade routines can never run at the same time.
                int highestCentral = NoUpgrade;
                int highestCentralTier = -1;
                for (int i = 0; i < preTypes.Count; i++)
                {
                    int tier = CentralTierOf(snap, preTypes[i]);
                    if (tier >= 0 && tier > highestCentralTier)
                    {
                        highestCentralTier = tier;
                        highestCentral = preTypes[i];
                    }
                }
                int targetCentralTier = CentralTierOf(snap, targetUpgrade);
                if (targetCentralTier >= 0 && targetCentralTier >= highestCentralTier)
                {
                    highestCentralTier = targetCentralTier;
                    highestCentral = targetUpgrade;
                }

                if (highestCentral >= 0)
                    ScheduleCentralCutscene(highestCentral, highestCentralTier);

                for (int i = 0; i < preTypes.Count; i++)
                {
                    int type = preTypes[i];
                    if (IsUnlockedType(type))
                        continue;

                    if (CentralTierOf(snap, type) >= 0 && type != highestCentral)
                        _suppressedCentral.Add(type);

                    InvokeUnlock(type);
                }

                // Advance the saved tier for any central prerequisites we just
                // unlocked before refreshing and animating the target.
                SyncTier(menu, snap);

                if (_menuConfigureMethod != null)
                    _menuConfigureMethod.Invoke(menu, null);

                _unlockInProgress = true;
                _unlockFrame = Time.frameCount;

                int pointsBeforeFreeUnlock = cheat ? CurrentPoints() : 0;
                if (_menuPerformUnlockMethod != null)
                    _menuPerformUnlockMethod.Invoke(menu, new object[] { targetNode });
                if (cheat && _upgradeSetPoints != null)
                {
                    // PerformUnlock -> DoUnlock always decrements AbilityPoints.
                    // Free mode unlocks cost nothing, so put the counter back.
                    _upgradeSetPoints.Invoke(null, new object[] { pointsBeforeFreeUnlock });
                }

                if (!_loggedChain)
                {
                    _loggedChain = true;
                    Plugin.Log.LogInfo(
                        "UpgradeTree: chain unlocked " + (preTypes.Count + 1)
                        + " node(s) for " + targetUpgrade
                        + (cheat ? " (free-mode)." : " (" + cost + " points)."));
                }

                return true;
            }
            catch (Exception e)
            {
                _unlockInProgress = false;
                _unlockFrame = 0;
                LogOnce(e);
                return false;
            }
        }

        private static void ScheduleCentralCutscene(int centralType, int tier)
        {
            if (centralType < 0)
                return;

            if (_scheduledCentral != -1 && _scheduledCentral != centralType)
            {
                if (_scheduledCentralTier <= tier)
                    _suppressedCentral.Add(_scheduledCentral);
                else
                {
                    _suppressedCentral.Add(centralType);
                    return;
                }
            }

            _suppressedCentral.Remove(centralType);
            _scheduledCentral = centralType;
            _scheduledCentralTier = tier;
        }

        private static int CentralTierOf(Snapshot snap, int upgrade)
        {
            if (snap == null || upgrade < 0)
                return -1;

            int tier = TierOfUpgrade(snap, upgrade);
            object tierConfig = GetTierConfig(snap.Config, tier);
            if (tierConfig == null)
                return -1;
            if (!GetBool(_tierConfigRequiresCentralProperty, tierConfig, false))
                return -1;
            int central = ToInt(_tierConfigCentralProperty.GetValue(tierConfig, null));
            return central == upgrade ? tier : -1;
        }

        private static int TierOfUpgrade(Snapshot snap, int upgrade)
        {
            if (snap == null || upgrade < 0)
                return 0;
            if (snap.TierByUpgrade.TryGetValue(upgrade, out int tier))
                return tier;
            if (snap.Config != null && _configGetTierFromUpgrade != null)
            {
                try
                {
                    return ToInt(_configGetTierFromUpgrade.Invoke(
                        snap.Config,
                        new object[] { Enum.ToObject(_upgradeType, upgrade) }));
                }
                catch (Exception)
                {
                    return 0;
                }
            }
            return 0;
        }

        private static void SyncTier(Component menu, Snapshot snap)
        {
            if (menu == null || snap == null || snap.Config == null)
                return;

            int current = CurrentTier(menu);
            int unlocked = NumUnlockedUpgrades(snap.Config);
            int newTier = current;

            for (int t = current + 1; t <= 5; t++)
            {
                object tierConfig = GetTierConfig(snap.Config, t);
                if (tierConfig == null)
                    break;

                if (GetBool(_tierConfigRequiresCentralProperty, tierConfig, false))
                {
                    int central = ToInt(_tierConfigCentralProperty.GetValue(tierConfig, null));
                    if (central >= 0 && IsUnlockedType(central))
                        newTier = t;
                    else
                        break;
                }
                else
                {
                    if (unlocked >= NumRequiredNodesForTier(snap.Config, t))
                        newTier = t;
                    else
                        break;
                }
            }

            if (newTier > current)
            {
                MethodInfo update = RuntimeMethod(
                    menu, "UpdateTier", new[] { _tierType }, _menuUpdateTierMethod);
                if (update != null)
                {
                    update.Invoke(
                        menu,
                        new object[] { Enum.ToObject(_tierType, newTier) });
                }
            }
        }

        private static void InvokeUnlock(int upgrade)
        {
            if (_upgradeUnlockAbility == null || upgrade < 0)
                return;

            _upgradeUnlockAbility.Invoke(
                null,
                new object[] { Enum.ToObject(_upgradeType, upgrade), false });
        }

        // --------------------------------------------------------------- helpers

        private static MethodInfo RuntimeMethod(
            Component target,
            string name,
            Type[] args,
            MethodInfo fallback)
        {
            if (target != null)
            {
                Type type = target.GetType();
                while (type != null)
                {
                    try
                    {
                        MethodInfo found = type.GetMethod(
                            name,
                            BindingFlags.Public | BindingFlags.NonPublic
                            | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                            null,
                            args,
                            null);
                        if (found != null)
                            return found;
                    }
                    catch (Exception)
                    {
                        // Try the base type.
                    }
                    type = type.BaseType;
                }
            }
            return fallback;
        }

        private static int CurrentTier(Component menu)
        {
            if (menu == null)
                return 0;

            try
            {
                MethodInfo method = RuntimeMethod(
                    menu, "TreeTier", Type.EmptyTypes, _menuTreeTierMethod);
                if (method == null)
                    return 0;
                return ToInt(method.Invoke(menu, null));
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static object GetTierConfig(object config, int tier)
        {
            if (config == null || _configGetConfigForTier == null)
                return null;

            try
            {
                return _configGetConfigForTier.Invoke(
                    config,
                    new object[] { Enum.ToObject(_tierType, tier) });
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static int NumRequiredNodesForTier(object config, int tier)
        {
            if (config == null || _configNumRequired == null)
                return 0;

            try
            {
                return ToInt(_configNumRequired.Invoke(
                    config,
                    new object[] { Enum.ToObject(_tierType, tier) }));
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static int NumUnlockedUpgrades(object config)
        {
            if (config == null || _configNumUnlocked == null)
                return 0;

            try
            {
                return ToInt(_configNumUnlocked.Invoke(config, null));
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static int CurrentPoints()
        {
            if (_upgradeGetPoints == null)
                return 0;

            try
            {
                return ToInt(_upgradeGetPoints.Invoke(null, null));
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static bool IsUnlockedType(int upgrade)
        {
            if (upgrade < 0 || _upgradeGetUnlocked == null)
                return false;

            try
            {
                object result = _upgradeGetUnlocked.Invoke(
                    null,
                    new object[] { Enum.ToObject(_upgradeType, upgrade) });
                return result is bool flag && flag;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static int NodeUpgrade(Component node)
        {
            if (node == null || _nodeUpgradeProperty == null)
                return NoUpgrade;

            try
            {
                return ToInt(_nodeUpgradeProperty.GetValue(node, null));
            }
            catch (Exception)
            {
                return NoUpgrade;
            }
        }

        private static int NodeTier(Component node)
        {
            if (node == null || _nodeTierProperty == null)
                return 0;

            try
            {
                return ToInt(_nodeTierProperty.GetValue(node, null));
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static int NodeState(Component node)
        {
            if (node == null || _nodeStateProperty == null)
                return 0;

            try
            {
                return ToInt(_nodeStateProperty.GetValue(node, null));
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static bool GetBool(PropertyInfo property, object target, bool fallback)
        {
            if (property == null || target == null)
                return fallback;

            try
            {
                object value = property.GetValue(target, null);
                return value is bool flag ? flag : fallback;
            }
            catch (Exception)
            {
                return fallback;
            }
        }

        private static int ToInt(object value)
        {
            if (value == null)
                return 0;
            if (value is int i)
                return i;

            try
            {
                return Convert.ToInt32(value);
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static void LogOnce(Exception e)
        {
            if (_loggedFailure)
                return;
            _loggedFailure = true;
            Exception inner = e is TargetInvocationException && e.InnerException != null
                ? e.InnerException
                : e;
            Plugin.Log.LogWarning(
                "UpgradeTree: " + inner.GetType().Name + ": " + inner.Message);
        }

        internal static void Shutdown()
        {
            _activeMenu = null;
            _suppressedCentral.Clear();
            _scheduledCentral = -1;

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
    }
}
