using System;
using System.Reflection;
using UnityEngine;
using HarmonyLib;

namespace RemotePlayEnhanced
{
    /// <summary>
    /// "Everything is free": nothing costs anything while the setting is on.
    ///
    /// Four levers, because the game splits the job:
    ///
    /// 1. Paying. A purchase ends in a negative `Inventory.ChangeItemQuantity`;
    ///    those become no-ops, so resources are genuinely not spent.
    /// 2. Affordability. `ItemCost.CanAfford` and the stock count answer yes (which
    ///    also clears the red colour), and the game's own `CheatConsole.BuildingsFree`
    ///    flag is held on while the setting is active.
    /// 3. Upgrade points. `AbilityPoints` / `DisciplePoints` are topped up for real,
    ///    so the altar's own maths (spent totals, tier progression) stays consistent.
    ///    Faking the reads instead desynchronised that maths, which made the cursor
    ///    snap back and stalled the tiers.
    /// 4. Upgrade requirements. A node refuses on two things the points cannot
    ///    answer: "Requires: Temple" (`UpgradeSystem.PlayerHasRequiredBuildings`) and
    ///    a prerequisite that is still locked (`UpgradeTreeNode.IsAvailable`). Both
    ///    are answered yes while the setting is on.
    ///
    /// Nothing else is written. Forcing `TempleLevel` looked like the shortcut to the
    /// centre cult line, but it starts a temple upgrade the world cannot finish, and
    /// that is what softlocked the game. The level is left alone; the requirement is
    /// answered instead.
    /// </summary>
    internal static class FreeEverythingFeature
    {
        internal const string Id = "everything-is-free";

        /// <summary>Points kept in the upgrade counters while the setting is on.</summary>
        private const int StockedPoints = 999;

        /// <summary>How often the counters are topped up, in milliseconds.</summary>
        private const int RestockMs = 250;

        /// <summary>Top temple level (CULT VI).</summary>
        private const int HighestTempleLevel = 6;

        /// <summary>Highest upgrade tier index the tree has; opening all of them.</summary>
        private const int HighestTier = 5;

        internal static bool Active { get; private set; }
        internal static string Reason { get; private set; }

        private static Harmony _harmony;
        private static FieldInfo _buildingsFreeField;
        private static PropertyInfo _abilityPointsProperty;
        private static PropertyInfo _disciplePointsProperty;
        private static int _patched;
        private static bool _affordPatched;
        private static bool _quantityPatched;
        private static bool _pointsPatched;
        private static bool _requirementsPatched;
        private static bool _nodesPatched;
        private static bool _historyPatched;
        private static FieldInfo _requiresStructureField;
        private static PropertyInfo _requiresStructureProperty;
        private static FieldInfo _historyField;
        private static PropertyInfo _dataManagerInstance;
        private static FieldInfo[] _treeTierFields = new FieldInfo[0];
        private static FieldInfo _templeLevelField;
        private static FieldInfo _stateField;
        private static object _availableState;
        private static FieldInfo _requiresField;
        private static PropertyInfo _nodeUpgradeProperty;
        private static PropertyInfo _unlockedUpgradesProperty;
        private static MethodInfo _unlockAbility;
        private static MethodInfo _getUnlocked;
        private static bool _statePatched;
        private static bool _pathPatched;
        private static bool _requirementsDumped;
        private static object _pendingUpgrade;
        private static int _pendingSince;
        private static MethodInfo _setStateForAll;
        private static bool _unstickLogged;
        private static bool _templeLogged;
        private static bool _tierLogged;
        private static bool _applied;
        private static bool _refunding;
        private static bool _baseline;
        private static int _lastRestock;

        internal static bool Enabled()
        {
            return Active
                   && (Plugin.Settings == null
                       || Plugin.Settings.FreeEverything.Value);
        }

        internal static void Install()
        {
            Active = false;
            Reason = null;
            _applied = false;
            _patched = 0;

            try
            {
                Type cheatConsole = AccessTools.TypeByName("CheatConsole");
                _buildingsFreeField = cheatConsole == null
                    ? null
                    : AccessTools.Field(cheatConsole, "BuildingsFree");

                Type inventory = AccessTools.TypeByName("Inventory");
                if (inventory == null)
                {
                    Reason = "Inventory not found";
                    return;
                }

                Type upgradeSystem = AccessTools.TypeByName("UpgradeSystem");
                _abilityPointsProperty = upgradeSystem == null
                    ? null
                    : AccessTools.Property(upgradeSystem, "AbilityPoints");
                _disciplePointsProperty = upgradeSystem == null
                    ? null
                    : AccessTools.Property(upgradeSystem, "DisciplePoints");

                _harmony = new Harmony(Plugin.Guid + ".free-everything");

                // 1. Paying: every overload, because the short one forwards to the
                //    long one and either may be the one a caller uses.
                foreach (MethodInfo method in inventory.GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                {
                    if (method.Name != "ChangeItemQuantity")
                        continue;

                    if (Patch(method, "SpendPostfix", true))
                        _patched++;
                }

                if (_patched == 0)
                {
                    Reason = "Inventory.ChangeItemQuantity not found";
                    _harmony = null;
                    return;
                }

                // 2. Affordability.
                Type itemCost = AccessTools.TypeByName("ItemCost");
                MethodInfo canAfford = itemCost == null
                    ? null
                    : AccessTools.Method(itemCost, "CanAfford");
                _affordPatched = Patch(canAfford, "AffordPrefix", false);

                foreach (MethodInfo quantity in inventory.GetMethods(
                             BindingFlags.Public | BindingFlags.Static))
                {
                    if (quantity.Name != "GetItemQuantity"
                        || quantity.ReturnType != typeof(int)
                        || quantity.GetParameters().Length != 1)
                    {
                        continue;
                    }

                    if (Patch(quantity, "QuantityPostfix", true))
                        _quantityPatched = true;
                }

                // 3. Upgrade counters.
                _pointsPatched = (_abilityPointsProperty != null
                                  && _abilityPointsProperty.CanWrite)
                                 || (_disciplePointsProperty != null
                                     && _disciplePointsProperty.CanWrite);

                // 4. Upgrade requirements: the building a node asks for, and a
                //    prerequisite node that is still locked.
                _requirementsPatched = Patch(
                    upgradeSystem == null
                        ? null
                        : AccessTools.Method(upgradeSystem, "PlayerHasRequiredBuildings"),
                    "AllowedPrefix",
                    false);

                Type nodeType = AccessTools.TypeByName("Lamb.UI.UpgradeTreeNode");

                // "Requires: Shelter" / "Requires: Temple" is not a point or tier
                // check. The node's own Configure tests
                //     _requiresBuiltStructure && !DataManager.HistoryOfStructures.Contains(...)
                // and sets itself Locked when that fails. So the requirement is
                // satisfied the way the game means it: the building goes into the
                // history the check reads, before the node configures itself. No
                // state is forced, so the node still behaves normally afterwards.
                if (nodeType != null)
                {
                    _requiresStructureField = nodeType.GetField(
                        "_requiresBuiltStructure",
                        BindingFlags.NonPublic | BindingFlags.Instance);
                    _requiresStructureProperty = AccessTools.Property(nodeType, "RequiresBuiltStructure");

                    Type manager = AccessTools.TypeByName("DataManager");
                    _historyField = manager == null
                        ? null
                        : AccessTools.Field(manager, "HistoryOfStructures");

                    _historyPatched = Patch(
                        AccessTools.Method(nodeType, "Configure"),
                        "ConfigurePrefix",
                        false);
                }

                _nodesPatched = Patch(
                    nodeType == null ? null : AccessTools.Method(nodeType, "IsAvailable"),
                    "NodeAvailablePrefix",
                    false);

                // Pausing and unpausing unsticks the cult upgrade, so the sequence
                // is waiting on the player being parked in a state. Our pause handler
                // resets every player to state 0 - the same reset is done here
                // automatically when an unlock stalls.
                Type playerFarming = AccessTools.TypeByName("PlayerFarming");
                if (playerFarming != null)
                {
                    MethodInfo[] methods = playerFarming.GetMethods(
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

                    for (int i = 0; i < methods.Length; i++)
                    {
                        if (methods[i].Name == "SetStateForAllPlayers"
                            && methods[i].GetParameters().Length == 3)
                        {
                            _setStateForAll = methods[i];
                            break;
                        }
                    }
                }

                if (nodeType != null)
                {
                    // 1. Let any node be opened. This is the only change that ever
                    //    made the unlock animation start, so it is the base of this
                    //    build rather than the thing to remove.
                    _stateField = nodeType.GetField(
                        "_state",
                        BindingFlags.NonPublic | BindingFlags.Instance);

                    if (_stateField != null)
                    {
                        Type stateType = _stateField.FieldType;
                        try
                        {
                            _availableState = Enum.Parse(stateType, "Available");
                        }
                        catch (Exception)
                        {
                            _availableState = Enum.ToObject(stateType, 2);
                        }

                        _statePatched = Patch(
                            FirstMethod(nodeType, "Configure"),
                            "ConfigurePostfix",
                            true);
                    }

                    // 2. Bring the path with it: clicking a node first unlocks
                    //    everything it depends on, so a deep node does not leave a
                    //    hole above it.
                    _requiresField = nodeType.GetField(
                        "requiresUpgrade",
                        BindingFlags.NonPublic | BindingFlags.Instance);
                    _nodeUpgradeProperty = AccessTools.Property(nodeType, "Upgrade");

                    _unlockAbility = upgradeSystem == null
                        ? null
                        : AccessTools.Method(upgradeSystem, "UnlockAbility");
                    _getUnlocked = upgradeSystem == null
                        ? null
                        : AccessTools.Method(upgradeSystem, "GetUnlocked");
                    _unlockedUpgradesProperty = upgradeSystem == null
                        ? null
                        : AccessTools.Property(upgradeSystem, "UnlockedUpgrades");

                    _pathPatched = Patch(
                        FirstMethod(nodeType, "OnButtonClicked"),
                        "UnlockPathPrefix",
                        false);
                }

                // The walls between rows are the tree tier: every node compares its
                // own NodeTier against DataManager.CurrentUpgradeTreeTier. That is a
                // field, so it cannot be intercepted - it is raised instead, and the
                // menu is stopped from recalculating it back down from progress.
                // The temple level is deliberately not touched: forcing that is what
                // started an unfinishable temple upgrade.
                Type dataManager = AccessTools.TypeByName("DataManager");
                _dataManagerInstance = dataManager == null
                    ? null
                    : AccessTools.Property(dataManager, "Instance");
                // Three separate tier counters, one per tab of the upgrade menu:
                // the cult/buildings tab, the DLC tab, and the player-upgrades tab
                // (which is where CULT II..VI live). Raising only the first left the
                // others reporting tier 1, so the card still said "Requires Tier 2".
                // The centre line (CULT II, CULT III ...) is not a tree node: the
                // progress nodes compare their level against DataManager.TempleLevel.
                // It was left alone because a jump to the top softlocked the temple -
                // but the softlock turned out to be the suppressed spend, so the level
                // is stepped up one stage at a time now that spending is visible again.
                _templeLevelField = dataManager == null
                    ? null
                    : AccessTools.Field(dataManager, "TempleLevel");

                if (dataManager != null)
                {
                    _treeTierFields = new[]
                    {
                        AccessTools.Field(dataManager, "CurrentUpgradeTreeTier"),
                        AccessTools.Field(dataManager, "CurrentPlayerUpgradeTreeTier"),
                        AccessTools.Field(dataManager, "DLCCurrentUpgradeTreeTier"),
                    };
                }

                Active = true;
                Reason = (_affordPatched ? "every cost is affordable" : "spending is free")
                         + (_quantityPatched ? ", stock reads as plentiful" : "")
                         + (_pointsPatched ? ", upgrade points kept stocked" : "")
                         + (_requirementsPatched ? ", upgrade requirements met" : "")
                         + (_nodesPatched ? ", locked prerequisites ignored" : "")
                         + (_historyPatched ? ", building requirements pre-filled" : "")
                         + (_statePatched ? ", locked nodes open on demand" : "")
                         + (_pathPatched ? ", upgrade paths unlocked together" : "")
                         + (CountTiers() > 0 ? ", upgrade tiers open (" + CountTiers() + ")" : "")
                         + (_templeLevelField != null ? ", temple level stepping" : "")
                         + (_buildingsFreeField != null ? ", marked free" : "");

                Plugin.Log.LogInfo("FreeEverything: " + Reason);
            }
            catch (Exception e)
            {
                Active = false;
                Reason = "reflection failed: " + e.GetType().Name + ": " + e.Message;
                Plugin.Log.LogWarning("FreeEverything: " + Reason);
                _harmony = null;
            }
        }

        internal static void Tick()
        {
            if (!Active)
                return;

            int now = Environment.TickCount;
            int elapsed = unchecked(now - _lastRestock);
            if (elapsed >= 0 && elapsed < RestockMs)
                return;
            _lastRestock = now;

            if (Enabled())
            {
                SettlePendingUnlock();

                if (!_applied)
                {
                    _applied = true;
                    _baseline = ReadBuildingsFree();
                    Plugin.Log.LogInfo(
                        "FreeEverything: on (cheat field was " + _baseline + ")");
                }

                WriteBuildingsFree(true);
                StockPoints();
                return;
            }

            if (!_applied)
                return;

            _applied = false;
            WriteBuildingsFree(_baseline);
            Plugin.Log.LogInfo("FreeEverything: off");
        }

        /// <summary>
        /// Tops the counters back up. Unlocking spends points normally; this only
        /// makes sure there are always some, without hiding the real value from the
        /// game's own bookkeeping.
        /// </summary>
        private static void StockPoints()
        {
            Stock(_abilityPointsProperty);
            Stock(_disciplePointsProperty);
            StockTier();
            StepTempleLevel();
        }

        /// <summary>
        /// Opens every row of the tree. The value is a plain counter the nodes
        /// compare against, so raising it is enough for the whole tree to be
        /// offered; buying a node still goes through the game's own purchase path.
        /// </summary>
        private static int CountTiers()
        {
            int count = 0;
            for (int i = 0; i < _treeTierFields.Length; i++)
            {
                if (_treeTierFields[i] != null)
                    count++;
            }

            return count;
        }

        /// <summary>
        /// Opens every row of every tab. Each tab has its own counter, and they are
        /// enum-typed (TreeTier), so the value is converted to the field's own type -
        /// writing a boxed int throws and used to fail silently.
        /// </summary>
        private static void StockTier()
        {
            if (_dataManagerInstance == null || _treeTierFields.Length == 0)
                return;

            object instance;

            try
            {
                instance = _dataManagerInstance.GetValue(null, null);
            }
            catch (Exception)
            {
                return;
            }

            if (instance == null)
                return;

            for (int i = 0; i < _treeTierFields.Length; i++)
            {
                FieldInfo field = _treeTierFields[i];
                if (field == null)
                    continue;

                try
                {
                    int current = ReadInt(field, instance);
                    if (current >= HighestTier)
                        continue;

                    Type fieldType = field.FieldType;
                    object value = fieldType.IsEnum
                        ? Enum.ToObject(fieldType, HighestTier)
                        : Convert.ChangeType(HighestTier, fieldType);

                    field.SetValue(instance, value);

                    if (!_tierLogged)
                    {
                        _tierLogged = true;
                        Plugin.Log.LogInfo(
                            "FreeEverything: " + field.Name + " " + current + " -> "
                            + HighestTier + " (" + fieldType.Name + ")");
                    }
                }
                catch (Exception e)
                {
                    if (!_tierLogged)
                    {
                        _tierLogged = true;
                        Plugin.Log.LogWarning(
                            "FreeEverything: could not raise " + field.Name + ": "
                            + e.GetType().Name + ": " + e.Message);
                    }
                }
            }
        }

        /// <summary>
        /// Raises the temple level by a single stage when it is below the top, rather
        /// than jumping to it. The temple's upgrade is a world sequence with its own
        /// animation; stepping lets each stage run and finish instead of asking for
        /// five upgrades at once.
        /// </summary>
        private static void StepTempleLevel()
        {
            if (_templeLevelField == null || _dataManagerInstance == null)
                return;

            try
            {
                object instance = _dataManagerInstance.GetValue(null, null);
                if (instance == null)
                    return;

                int current = ReadInt(_templeLevelField, instance);
                if (current >= HighestTempleLevel)
                    return;

                Type fieldType = _templeLevelField.FieldType;
                object value = fieldType.IsEnum
                    ? Enum.ToObject(fieldType, current + 1)
                    : Convert.ChangeType(current + 1, fieldType);

                _templeLevelField.SetValue(instance, value);

                if (!_templeLogged)
                {
                    _templeLogged = true;
                    Plugin.Log.LogInfo(
                        "FreeEverything: temple level " + current + " -> " + (current + 1)
                        + " (" + fieldType.Name + ")");
                }
            }
            catch (Exception e)
            {
                if (!_templeLogged)
                {
                    _templeLogged = true;
                    Plugin.Log.LogWarning(
                        "FreeEverything: could not step temple level: "
                        + e.GetType().Name + ": " + e.Message);
                }
            }
        }

        private static int ReadInt(FieldInfo field, object instance)
        {
            try
            {
                object current = field.GetValue(instance);
                return current == null ? 0 : Convert.ToInt32(current);
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static void Stock(PropertyInfo property)
        {
            if (property == null || !property.CanWrite || !property.CanRead)
                return;

            try
            {
                object current = property.GetValue(null, null);
                if (current is int points && points >= StockedPoints)
                    return;

                property.SetValue(null, StockedPoints, null);
            }
            catch (Exception)
            {
                // A counter that cannot be written simply stays as it is.
            }
        }

        private static bool ReadBuildingsFree()
        {
            if (_buildingsFreeField == null)
                return false;

            try
            {
                object value = _buildingsFreeField.GetValue(null);
                return value is bool flag && flag;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void WriteBuildingsFree(bool value)
        {
            if (_buildingsFreeField == null)
                return;

            try
            {
                if (_buildingsFreeField.GetValue(null) is bool current && current == value)
                    return;

                _buildingsFreeField.SetValue(null, value);
            }
            catch (Exception)
            {
                // The field is optional: spending is still free without it.
            }
        }

        /// <summary>
        /// Every cost check in the game runs through an ItemCost, so answering
        /// "yes" here covers buildings, upgrades, crown abilities and shop stock in
        /// one place -- and the red "cannot afford" tooltip goes with it.
        /// </summary>
        private static bool AffordPrefix(ref bool __result)
        {
            if (!Enabled())
                return true;

            __result = true;
            return false;
        }

        /// <summary>
        /// "Requires: Temple" and friends. Answering yes lets a cult upgrade whose
        /// building is not there be bought, without pretending the temple itself has
        /// already been upgraded.
        /// </summary>
        private static bool AllowedPrefix(ref bool __result)
        {
            if (!Enabled())
                return true;

            __result = true;
            return false;
        }

        /// <summary>
        /// Runs just before a node decides whether it is locked: if it wants a
        /// building the player has never made, that building is recorded first, so
        /// the node's own check passes. The node then configures itself normally.
        /// </summary>
        private static void ConfigurePrefix(object __instance)
        {
            if (!Enabled() || __instance == null)
                return;

            DumpRequirements(__instance);

            if (_requiresStructureField == null || _requiresStructureProperty == null
                || _historyField == null || _dataManagerInstance == null)
            {
                return;
            }

            try
            {
                if (!(_requiresStructureField.GetValue(__instance) is bool needed) || !needed)
                    return;

                object structure = _requiresStructureProperty.GetValue(__instance, null);
                if (structure == null)
                    return;

                object data = _dataManagerInstance.GetValue(null, null);
                if (data == null)
                    return;

                var history = _historyField.GetValue(data) as System.Collections.IList;
                if (history == null || history.Contains(structure))
                    return;

                history.Add(structure);
            }
            catch (Exception)
            {
                // The node simply stays locked; nothing else is affected.
            }
        }

        /// <summary>
        /// After the node has decided, a node that finished Locked is put back to
        /// Available, so the card can be opened and the unlock started.
        ///
        /// On its own this used to softlock, because the world sequence it starts
        /// waits for a material delivery that the old "free" patch had suppressed.
        /// Spending is now real and refunded (see SpendPostfix), so the sequence the
        /// unlock begins can actually finish.
        /// </summary>
        /// <summary>
        /// One line, once, describing what a node is gated on: its own tier, the
        /// prerequisite it wants, the structure it wants, and every counter the mod
        /// writes. The card's "Requires" line has outlived several plausible causes,
        /// so this prints the values instead of leaving them to be inferred.
        /// </summary>
        private static void DumpRequirements(object node)
        {
            if (_requirementsDumped || node == null)
                return;

            _requirementsDumped = true;

            try
            {
                Type type = node.GetType();
                string counters = string.Empty;

                for (int i = 0; i < _treeTierFields.Length; i++)
                {
                    FieldInfo field = _treeTierFields[i];
                    if (field != null)
                        counters += " " + field.Name + "=" + CounterText(field);
                }

                counters += " TempleLevel=" + CounterText(_templeLevelField);

                Plugin.Log.LogInfo(
                    "FreeEverything: node " + type.Name
                    + " nodeTier=" + (FieldText(node, type, "NodeTier") ?? "?")
                    + " requiresUpgrade=" + (FieldText(node, type, "requiresUpgrade") ?? "?")
                    + " requiresStructure=" + (PropertyText(node, type, "RequiresBuiltStructure") ?? "?")
                    + "; " + counters);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("FreeEverything: could not dump node: " + e.Message);
            }
        }

        private static string FieldText(object target, Type type, string name)
        {
            try
            {
                FieldInfo field = type.GetField(
                    name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return field == null ? null : Convert.ToString(field.GetValue(target));
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string PropertyText(object target, Type type, string name)
        {
            try
            {
                PropertyInfo property = type.GetProperty(
                    name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                return property == null ? null : Convert.ToString(property.GetValue(target, null));
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string CounterText(FieldInfo field)
        {
            if (field == null || _dataManagerInstance == null)
                return "?";

            try
            {
                object instance = _dataManagerInstance.GetValue(null, null);
                return instance == null ? "?" : Convert.ToString(field.GetValue(instance));
            }
            catch (Exception)
            {
                return "?";
            }
        }

        private static void ConfigurePostfix(object __instance)
        {
            if (!Enabled() || __instance == null || _stateField == null || _availableState == null)
                return;

            try
            {
                object state = _stateField.GetValue(__instance);
                if (state == null || state.ToString() != "Locked")
                    return;

                _stateField.SetValue(__instance, _availableState);
            }
            catch (Exception)
            {
                // The node stays locked; nothing else is affected.
            }
        }

        /// <summary>
        /// Before the card opens for a node, every upgrade above it in the tree is
        /// unlocked through the game's own UnlockAbility, ancestors first. Clicking a
        /// deep node therefore fills in its whole path instead of leaving the tree
        /// with holes.
        /// </summary>
        private static void UnlockPathPrefix(object __instance)
        {
            if (!Enabled() || __instance == null
                || _requiresField == null || _nodeUpgradeProperty == null
                || _unlockAbility == null || _unlockedUpgradesProperty == null)
            {
                return;
            }

            try
            {
                Component node = __instance as Component;
                if (node == null)
                    return;

                // One scan per click, not per frame.
                UnityEngine.Object[] all = UnityEngine.Object.FindObjectsOfType(
                    __instance.GetType());
                var byUpgrade = new System.Collections.Generic.Dictionary<object, Component>();

                for (int i = 0; i < all.Length; i++)
                {
                    Component candidate = all[i] as Component;
                    if (candidate == null)
                        continue;

                    object upgrade = _nodeUpgradeProperty.GetValue(candidate, null);
                    if (upgrade != null && !byUpgrade.ContainsKey(upgrade))
                        byUpgrade.Add(upgrade, candidate);
                }

                object clicked = _nodeUpgradeProperty.GetValue(node, null);
                if (clicked != null)
                {
                    _pendingUpgrade = clicked;
                    _pendingSince = Environment.TickCount;
                }

                object required = _requiresField.GetValue(node);
                int guard = 0;

                while (required != null && guard++ < 32)
                {
                    if (!IsUnlocked(required))
                    {
                        Plug__unlock(required);
                    }

                    Component parent;
                    required = byUpgrade.TryGetValue(required, out parent) && parent != null
                        ? _requiresField.GetValue(parent)
                        : null;
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("FreeEverything: could not unlock path: " + e.Message);
            }
        }

        /// <summary>
        /// The cult upgrade starts a world sequence that leaves the player parked in
        /// a state, so it never finishes and the upgrade is never recorded. Two
        /// seconds after a node is clicked: if the upgrade is still not unlocked it
        /// is recorded through the game's own UnlockAbility, then every player is
        /// reset to state 0 - exactly what pausing and unpausing was doing by hand.
        /// </summary>
        private static void SettlePendingUnlock()
        {
            if (_pendingUpgrade == null)
                return;

            int elapsed = unchecked(Environment.TickCount - _pendingSince);
            if (elapsed >= 0 && elapsed < 2000)
                return;

            object upgrade = _pendingUpgrade;
            _pendingUpgrade = null;

            bool wasUnlocked = IsUnlocked(upgrade);
            if (!wasUnlocked)
                Plug__unlock(upgrade);

            ResetPlayerStates();

            if (!_unstickLogged)
            {
                _unstickLogged = true;
                Plugin.Log.LogInfo(
                    "FreeEverything: settled a stalled unlock (registered="
                    + (!wasUnlocked) + ", players reset)");
            }
        }

        private static void ResetPlayerStates()
        {
            if (_setStateForAll == null)
                return;

            try
            {
                _setStateForAll.Invoke(null, new object[] { 0, false, null });
            }
            catch (Exception)
            {
                // The player simply stays as it is.
            }
        }

        private static void Plug__unlock(object upgrade)
        {
            try
            {
                _unlockAbility.Invoke(null, new object[] { upgrade, false });
            }
            catch (Exception)
            {
                // The node can still be opened by hand.
            }
        }

        private static bool IsUnlocked(object upgrade)
        {
            if (_getUnlocked == null)
                return false;

            try
            {
                object result = _getUnlocked.Invoke(null, new[] { upgrade });
                return result is bool unlocked && unlocked;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// A node whose prerequisite is still locked answers as available, so an
        /// upgrade behind other locked upgrades can be selected and bought.
        /// </summary>
        private static bool NodeAvailablePrefix(ref bool __result)
        {
            if (!Enabled())
                return true;

            __result = true;
            return false;
        }

        /// <summary>
        /// Reads of the stock answer with plenty while the setting is on, so any
        /// check that counts items directly still lets the purchase through.
        /// Nothing is deducted: the spend prefix drops negative changes.
        /// </summary>
        private static void QuantityPostfix(ref int __result)
        {
            if (!Enabled())
                return;

            if (__result < StockedPoints)
                __result = StockedPoints;
        }

        /// <summary>
        /// Lets a spend happen, then puts the items straight back.
        ///
        /// Zeroing the deduction (what this used to do) made the transaction
        /// invisible to the game, and world sequences that watch it - building a
        /// structure, upgrading the temple - never saw their delivery and waited
        /// forever. That is the softlock. Refunding instead keeps the transaction
        /// real, so those sequences advance normally, while the player is still left
        /// with everything they had.
        /// </summary>
        private static void SpendPostfix(
            object[] __args,
            MethodBase __originalMethod,
            object __instance)
        {
            if (!Enabled() || _refunding || __args == null || __originalMethod == null)
                return;

            int index = -1;

            for (int i = 0; i < __args.Length; i++)
            {
                if (__args[i] is int amount && amount < 0)
                {
                    index = i;
                    break;
                }
            }

            if (index < 0)
                return;

            object[] refund = (object[])__args.Clone();
            refund[index] = -(int)refund[index];

            _refunding = true;
            try
            {
                object target = __originalMethod.IsStatic ? null : __instance;
                __originalMethod.Invoke(target, refund);
            }
            catch (Exception)
            {
                // The purchase still stands; only the refund was lost.
            }
            finally
            {
                _refunding = false;
            }
        }

        internal static void Shutdown()
        {
            if (_applied)
            {
                _applied = false;
                WriteBuildingsFree(_baseline);
            }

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

        private static MethodInfo FirstMethod(Type type, string name)
        {
            if (type == null)
                return null;

            try
            {
                MethodInfo[] methods = type.GetMethods(
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                for (int i = 0; i < methods.Length; i++)
                {
                    if (methods[i].Name == name)
                        return methods[i];
                }
            }
            catch (Exception)
            {
                // Reported by Patch when it gets a null method.
            }

            return null;
        }

        private static bool Patch(MethodInfo method, string hook, bool postfix)
        {
            if (method == null || _harmony == null)
                return false;

            try
            {
                HarmonyMethod patch = new HarmonyMethod(Resolve(hook));
                _harmony.Patch(
                    method,
                    prefix: postfix ? null : patch,
                    postfix: postfix ? patch : null);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning(
                    "FreeEverything: could not patch " + method.Name + ": " + e.Message);
                return false;
            }
        }

        private static MethodInfo Resolve(string name)
        {
            return typeof(FreeEverythingFeature).GetMethod(
                name, BindingFlags.Static | BindingFlags.NonPublic);
        }
    }
}
