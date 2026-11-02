using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace RemotePlayEnhanced
{
    /// <summary>
    /// "Everything is free": no purchase costs anything while the setting is on.
    ///
    /// Two halves, because the game splits the job:
    ///
    /// 1. Affordability. The game already has one switch for this, its own cheat
    ///    console field `CheatConsole.BuildingsFree`. Every relevant check reads
    ///    it first and returns true: the build menu, both upgrade systems, crown
    ///    abilities, the upgrade shop, the refinery, the kitchen meal menu, the
    ///    indulgence shop and the biome doors. Setting that field uses the
    ///    developers' own "free" path instead of guessing at each cost check.
    /// 2. Payment. A successful purchase still deducts, so every negative
    ///    `Inventory.ChangeItemQuantity` becomes a no-op while the setting is on.
    ///    That makes resources genuinely spent-free rather than merely affordable.
    ///
    /// The previous value of the cheat field is captured when the setting turns on
    /// and restored when it turns off, so the mod does not fight the game's own
    /// cheat console.
    /// </summary>
    internal static class FreeEverythingFeature
    {
        internal const string Id = "everything-is-free";

        internal static bool Active { get; private set; }
        internal static string Reason { get; private set; }

        private static Harmony _harmony;
        private static FieldInfo _buildingsFreeField;
        private static bool _applied;
        private static bool _baseline;
        private static int _patched;
        private static bool _affordPatched;
        private static bool _quantityPatched;
        private static bool _pointsPatched;
        private static PropertyInfo _abilityPointsProperty;
        private static PropertyInfo _disciplePointsProperty;
        private static PropertyInfo _dataManagerInstance;
        private static FieldInfo _upgradeTreeTierField;
        private static FieldInfo _templeLevelField;
        private static Type _nodeType;
        private static FieldInfo _requiresUpgradeField;
        private static PropertyInfo _nodeUpgradeProperty;
        private static PropertyInfo _unlockedUpgradesProperty;
        private static bool _nodesPatched;
        private static bool _tierKept;
        private static MethodInfo _unlockAbility;
        private static MethodInfo _getUnlocked;
        private static int _lastTreePass;
        private static int _treeUnlocked;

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

                _harmony = new Harmony(Plugin.Guid + ".free-everything");

                // Every overload, because the short one just forwards to the long
                // one and either may be the one a caller uses.
                foreach (MethodInfo method in inventory.GetMethods(
                             BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                {
                    if (method.Name != "ChangeItemQuantity")
                        continue;

                    try
                    {
                        _harmony.Patch(
                            method,
                            prefix: new HarmonyMethod(Resolve("SpendPrefix")));
                        _patched++;
                    }
                    catch (Exception e)
                    {
                        Plugin.Log.LogWarning(
                            "FreeEverything: could not patch " + method + ": " + e.Message);
                    }
                }

                // The tree's availability, its tier gating and where the cursor
                // rests all come from these counters. Faking the reads (a postfix
                // on the getters) left the altar's own accounting at zero, which is
                // what made unlocks snap the selection back and held tier 2 shut.
                // Real points are stocked instead, so the game's maths stays
                // consistent and everything else behaves as it normally would.
                Type upgradeSystem = AccessTools.TypeByName("UpgradeSystem");
                _abilityPointsProperty = upgradeSystem == null
                    ? null
                    : AccessTools.Property(upgradeSystem, "AbilityPoints");
                _disciplePointsProperty = upgradeSystem == null
                    ? null
                    : AccessTools.Property(upgradeSystem, "DisciplePoints");
                // The tier gate is a field on the save data, not a property, so it
                // cannot be intercepted: it is raised instead. Nodes compare their
                // own NodeTier against it, which is what keeps tier 2 shut even
                // with points to spare - the tier unlock animation can play while
                // the counter it depends on never satisfies the check.
                Type dataManager = AccessTools.TypeByName("DataManager");
                _dataManagerInstance = dataManager == null
                    ? null
                    : AccessTools.Property(dataManager, "Instance");
                _upgradeTreeTierField = dataManager == null
                    ? null
                    : AccessTools.Field(dataManager, "CurrentUpgradeTreeTier");

                // The centre line (CULT II, CULT III, ...) is not an upgrade node
                // at all: UICultUpgradeProgressNode.Config compares its level
                // against DataManager.TempleLevel, so the line stays locked however
                // many points or tiers are open. Raising the temple level opens it.
                _templeLevelField = dataManager == null
                    ? null
                    : AccessTools.Field(dataManager, "TempleLevel");

                // Nodes gate themselves on the chain of upgrades that must come
                // before them, so with only the tiers opened the deeper cult
                // upgrades stay shut. Availability is forced while the setting is
                // on, and clicking a node first unlocks everything above it so the
                // chain stays coherent afterwards.
                _nodeType = AccessTools.TypeByName("Lamb.UI.UpgradeTreeNode");
                if (_nodeType != null)
                {
                    _requiresUpgradeField = _nodeType.GetField(
                        "requiresUpgrade",
                        BindingFlags.NonPublic | BindingFlags.Instance);
                    _nodeUpgradeProperty = AccessTools.Property(_nodeType, "Upgrade");

                    MethodInfo isAvailable = AccessTools.Method(_nodeType, "IsAvailable");
                    MethodInfo onClicked = AccessTools.Method(_nodeType, "OnButtonClicked");

                    if (isAvailable != null)
                    {
                        try
                        {
                            _harmony.Patch(
                                isAvailable,
                                prefix: new HarmonyMethod(Resolve("NodeAvailablePrefix")));
                            _nodesPatched = true;
                        }
                        catch (Exception e)
                        {
                            Plugin.Log.LogWarning(
                                "FreeEverything: could not patch node availability: " + e.Message);
                        }
                    }

                    if (onClicked != null)
                    {
                        try
                        {
                            _harmony.Patch(
                                onClicked,
                                prefix: new HarmonyMethod(Resolve("UnlockAncestorsPrefix")));
                            _nodesPatched = true;
                        }
                        catch (Exception e)
                        {
                            Plugin.Log.LogWarning(
                                "FreeEverything: could not patch node click: " + e.Message);
                        }
                    }
                }

                // UpdateTier writes the tier back from the player's progress, so a
                // raised tier is overwritten the moment the menu refreshes - which is
                // why "requires tier 2" persisted with the tier already set to 5.
                // Skipping the recalculation leaves the raised value in place.
                string[] treeTypes =
                {
                    "Lamb.UI.UIUpgradeTreeMenuController",
                    "Lamb.UI.UIUpgradeTreeMenuBase`1",
                };

                foreach (string name in treeTypes)
                {
                    MethodInfo updateTier = AccessTools.Method(AccessTools.TypeByName(name), "UpdateTier");
                    if (updateTier == null)
                        continue;

                    try
                    {
                        _harmony.Patch(
                            updateTier,
                            prefix: new HarmonyMethod(Resolve("KeepTierPrefix")));
                        _tierKept = true;
                    }
                    catch (Exception e)
                    {
                        Plugin.Log.LogWarning(
                            "FreeEverything: could not keep tier on " + name + ": " + e.Message);
                    }
                }

                // The tree's own purchase is DoUnlock -> UnlockAbility(type, false).
                // Everything above it is presentation gating: tiers, prerequisites,
                // the card's enabled state. Calling the same unlock the purchase
                // calls makes a node unlocked without any of those agreeing first,
                // which is what "unlock anything, any time" needs.
                if (upgradeSystem != null)
                {
                    _unlockAbility = upgradeSystem.GetMethod(
                        "UnlockAbility",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    _getUnlocked = AccessTools.Method(upgradeSystem, "GetUnlocked");
                }

                _unlockedUpgradesProperty = upgradeSystem == null
                    ? null
                    : AccessTools.Property(upgradeSystem, "UnlockedUpgrades");

                _pointsPatched = (_abilityPointsProperty != null
                                  && _abilityPointsProperty.CanWrite)
                                 || (_disciplePointsProperty != null
                                     && _disciplePointsProperty.CanWrite);

                // The single choke point for every price in the game: buildings,
                // upgrades, crown abilities and shops all end up asking an ItemCost
                // whether it can be afforded, and the tooltip colour comes from the
                // same call.
                Type itemCost = AccessTools.TypeByName("ItemCost");
                MethodInfo canAfford = itemCost == null
                    ? null
                    : AccessTools.Method(itemCost, "CanAfford");
                if (canAfford != null)
                {
                    try
                    {
                        _harmony.Patch(
                            canAfford,
                            prefix: new HarmonyMethod(Resolve("AffordPrefix")));
                        _affordPatched = true;
                    }
                    catch (Exception e)
                    {
                        Plugin.Log.LogWarning(
                            "FreeEverything: could not patch ItemCost.CanAfford: "
                            + e.GetType().Name + ": " + e.Message);
                    }
                }

                // Some paths read the quantity straight from the inventory instead
                // of asking an ItemCost, so the count itself answers generously too.
                Type inventoryStatic = AccessTools.TypeByName("Inventory");
                if (inventoryStatic != null)
                {
                    foreach (MethodInfo quantity in inventoryStatic.GetMethods(
                                 BindingFlags.Public | BindingFlags.Static))
                    {
                        if (quantity.Name != "GetItemQuantity"
                            || quantity.ReturnType != typeof(int)
                            || quantity.GetParameters().Length != 1)
                        {
                            continue;
                        }

                        try
                        {
                            _harmony.Patch(
                                quantity,
                                postfix: new HarmonyMethod(Resolve("QuantityPostfix")));
                            _quantityPatched = true;
                        }
                        catch (Exception e)
                        {
                            Plugin.Log.LogWarning(
                                "FreeEverything: could not patch " + quantity + ": "
                                + e.Message);
                        }
                    }
                }

                if (_patched == 0)
                {
                    Reason = "Inventory.ChangeItemQuantity not found";
                    _harmony = null;
                    return;
                }

                Active = true;
                Reason = (_affordPatched ? "every cost is affordable" : "spending is free")
                    + (_quantityPatched ? ", stock reads as plentiful" : "")
                    + (_pointsPatched ? ", upgrade points kept stocked" : "")
                    + (_upgradeTreeTierField != null ? ", upgrade tiers open" : "")
                    + (_nodesPatched ? ", upgrade nodes unlock freely" : "")
                    + (_templeLevelField != null ? ", temple level maxed" : "")
                    + (_tierKept ? ", tier recalculation held" : "")
                    + (_unlockAbility != null ? ", tree nodes unlocked directly" : "")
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

        private static MethodInfo Resolve(string name)
        {
            return typeof(FreeEverythingFeature).GetMethod(
                name, BindingFlags.Static | BindingFlags.NonPublic);
        }

        internal static bool Enabled()
        {
            return Active
                   && (Plugin.Settings == null
                       || Plugin.Settings.FreeEverything.Value);
        }

        /// <summary>
        /// Every cost check in the game runs through an ItemCost, so answering
        /// "yes" here covers buildings, upgrades, crown abilities and shop stock
        /// in one place -- and the red "cannot afford" tooltip goes with it.
        /// </summary>
        /// <summary>
        /// Reads of the stock answer with at least a few hundred while the setting
        /// is on, so any check that counts items directly (rather than asking an
        /// ItemCost) still lets the purchase through. Nothing is deducted: the
        /// spend prefix drops negative changes.
        /// </summary>
        private static void QuantityPostfix(ref int __result)
        {
            if (!Enabled())
                return;

            if (__result < 999)
                __result = 999;
        }

        /// <summary>
        /// Zeroes the value of every cost entry the upgrade tree asks for, in
        /// place: the node keeps its cost lines, so the altar still treats it as a
        /// real upgrade, but none of them ask for anything.
        /// </summary>
        private static bool AffordPrefix(ref bool __result)
        {
            if (!Enabled())
                return true;

            __result = true;
            return false;
        }

        /// <summary>
        /// Drops the quantity from every negative inventory change, which is how
        /// the game pays for anything.
        /// </summary>
        private static void SpendPrefix(object[] __args)
        {
            if (!Enabled())
                return;

            for (int i = 0; i < __args.Length; i++)
            {
                if (__args[i] is int && (int)__args[i] < 0)
                    __args[i] = 0;
            }
        }

        /// <summary>Points kept in the upgrade counters while the setting is on.</summary>
        private const int StockedPoints = 999;

        /// <summary>Highest upgrade tier index the tree has; opening all of them.</summary>
        private const int HighestTier = 5;

        /// <summary>Temple level the centre cult line ends at (CULT I .. CULT VI).</summary>
        private const int HighestTempleLevel = 6;

        /// <summary>
        /// Every node answers "available" while the setting is on, so a cult
        /// upgrade sitting behind other locked upgrades can be bought directly.
        /// </summary>
        /// <summary>
        /// Keeps the raised tier in place: the menu recomputes it from progress on
        /// every refresh, so without this the value is reset and any requirement
        /// phrased as "needs tier N" fails again.
        /// </summary>
        private static bool KeepTierPrefix()
        {
            return !Enabled();
        }

        private static bool NodeAvailablePrefix(ref bool __result)
        {
            if (!Enabled())
                return true;

            __result = true;
            return false;
        }

        /// <summary>
        /// Before a node is bought, everything it depends on is added to the
        /// unlocked list, all the way up the chain. Unlocking a deep node therefore
        /// leaves the tree consistent instead of with a hole above it.
        /// </summary>
        private static void UnlockAncestorsPrefix(object __instance)
        {
            if (!Enabled() || __instance == null)
                return;

            try
            {
                Component node = __instance as Component;
                if (node == null || _requiresUpgradeField == null || _unlockedUpgradesProperty == null)
                    return;

                // One scan per click, not per frame: the map only has to span the
                // tree that is on screen.
                UnityEngine.Object[] all = UnityEngine.Object.FindObjectsOfType(_nodeType);
                var byUpgrade = new System.Collections.Generic.Dictionary<object, Component>();

                for (int i = 0; i < all.Length; i++)
                {
                    Component candidate = all[i] as Component;
                    if (candidate == null || _nodeUpgradeProperty == null)
                        continue;

                    object upgrade = _nodeUpgradeProperty.GetValue(candidate, null);
                    if (upgrade != null && !byUpgrade.ContainsKey(upgrade))
                        byUpgrade.Add(upgrade, candidate);
                }

                object required = _requiresUpgradeField.GetValue(node);
                int guard = 0;

                while (required != null && guard++ < 32)
                {
                    AddUnlocked(required);

                    Component parent;
                    required = byUpgrade.TryGetValue(required, out parent) && parent != null
                        ? _requiresUpgradeField.GetValue(parent)
                        : null;
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("FreeEverything: could not unlock ancestors: " + e.Message);
            }
        }

        private static void AddUnlocked(object upgrade)
        {
            try
            {
                object collection = _unlockedUpgradesProperty.GetValue(null, null);
                var list = collection as IList;

                if (list == null)
                    return;

                if (!list.Contains(upgrade))
                    list.Add(upgrade);
            }
            catch (Exception)
            {
                // The node still opens by itself; only the chain is left alone.
            }
        }

        /// <summary>
        /// Unlocks every node the open tree contains, ancestors included: each one
        /// goes through UpgradeSystem.UnlockAbility, the same call the game's own
        /// purchase uses. Runs once a second while the tree is on screen, and does
        /// nothing when no tree is open.
        /// </summary>
        private static void UnlockTreeNodes()
        {
            if (_nodeType == null || _unlockAbility == null || _nodeUpgradeProperty == null)
                return;

            int now = Environment.TickCount;
            int elapsed = unchecked(now - _lastTreePass);
            if (elapsed >= 0 && elapsed < 1000)
                return;
            _lastTreePass = now;

            try
            {
                UnityEngine.Object[] nodes = UnityEngine.Object.FindObjectsOfType(_nodeType);
                if (nodes == null || nodes.Length == 0)
                    return;

                int unlocked = 0;

                for (int i = 0; i < nodes.Length; i++)
                {
                    Component node = nodes[i] as Component;
                    if (node == null)
                        continue;

                    object upgrade = _nodeUpgradeProperty.GetValue(node, null);
                    if (upgrade == null || IsUnlocked(upgrade))
                        continue;

                    _unlockAbility.Invoke(null, new object[] { upgrade, false });
                    unlocked++;
                }

                if (unlocked > 0)
                {
                    _treeUnlocked += unlocked;
                    Plugin.Log.LogInfo(
                        "FreeEverything: unlocked " + unlocked + " tree node(s); "
                        + _treeUnlocked + " so far");
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("FreeEverything: tree unlock failed: " + e.Message);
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
        /// Tops the counters back up. Unlocking spends points normally; this just
        /// makes sure there are always some, without hiding the real value from the
        /// game's own bookkeeping.
        /// </summary>
        private static void StockPoints()
        {
            Stock(_abilityPointsProperty);
            Stock(_disciplePointsProperty);
            StockTier();
            StockTempleLevel();
        }

        /// <summary>
        /// Raises the temple level, which is what the centre cult line compares
        /// against. CULT II, CULT III and friends then read as unlocked and can be
        /// bought like any other upgrade.
        /// </summary>
        private static void StockTempleLevel()
        {
            if (_templeLevelField == null || _dataManagerInstance == null)
                return;

            try
            {
                object instance = _dataManagerInstance.GetValue(null, null);
                if (instance == null)
                    return;

                object current = _templeLevelField.GetValue(instance);
                if (current is int level && level >= HighestTempleLevel)
                    return;

                _templeLevelField.SetValue(instance, HighestTempleLevel);
            }
            catch (Exception)
            {
                // The save data may not exist yet; next tick will try again.
            }
        }

        /// <summary>
        /// Opens every tier. The value is a plain counter the nodes compare against,
        /// so raising it is enough for the whole tree to be offered; unlocking a
        /// node still goes through the game's own purchase path.
        /// </summary>
        private static void StockTier()
        {
            if (_upgradeTreeTierField == null || _dataManagerInstance == null)
                return;

            try
            {
                object instance = _dataManagerInstance.GetValue(null, null);
                if (instance == null)
                    return;

                object current = _upgradeTreeTierField.GetValue(instance);
                if (current is int tier && tier >= HighestTier)
                    return;

                _upgradeTreeTierField.SetValue(instance, HighestTier);
            }
            catch (Exception)
            {
                // The save data may not exist yet; next tick will try again.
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

        internal static void Tick()
        {
            if (!Active)
                return;

            if (Enabled())
            {
                UnlockTreeNodes();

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

        private static bool ReadBuildingsFree()
        {
            if (_buildingsFreeField == null)
                return false;

            try
            {
                object value = _buildingsFreeField.GetValue(null);
                return value is bool && (bool)value;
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
    }
}
