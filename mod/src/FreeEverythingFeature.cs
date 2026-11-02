using System;
using System.Collections;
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
        private static bool _upgradesPatched;
        private static bool _costPatched;
        private static bool _pointsPatched;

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

                Type upgradeSystem = AccessTools.TypeByName("UpgradeSystem");

                // The tree is gated on the point counters themselves: the altar
                // hides "view upgrades" and the tree draws zero-point text in red
                // when AbilityPoints is 0, whatever the nodes cost. Reporting
                // plenty of points is what makes an upgrade look available.
                if (upgradeSystem != null)
                {
                    foreach (string points in new[] { "AbilityPoints", "DisciplePoints" })
                    {
                        PropertyInfo property = AccessTools.Property(upgradeSystem, points);
                        MethodInfo getter = property == null ? null : property.GetGetMethod(true);
                        if (getter == null || getter.ReturnType != typeof(int))
                            continue;

                        try
                        {
                            _harmony.Patch(
                                getter,
                                postfix: new HarmonyMethod(Resolve("PointsPostfix")));
                            _pointsPatched = true;
                        }
                        catch (Exception e)
                        {
                            Plugin.Log.LogWarning(
                                "FreeEverything: could not patch " + points + ": " + e.Message);
                        }
                    }
                }

                // The divine inspiration tree never asks an ItemCost anything: the
                // altar asks UpgradeSystem whether a node can be afforded, and it
                // decides whether there is anything to show from the cost list. So
                // the answers are forced, and each cost entry is zeroed in place
                // rather than removed - a node with no costs at all is treated as
                // nothing to offer, which is why the tree looked empty.
                if (upgradeSystem != null)
                {
                    string[] checks =
                    {
                        "UserCanAffordUpgrade", "CanAffordRatauAbility", "CanAffordDoctrine",
                    };

                    foreach (string check in checks)
                    {
                        MethodInfo method = AccessTools.Method(upgradeSystem, check);
                        if (method == null || method.ReturnType != typeof(bool))
                            continue;

                        try
                        {
                            _harmony.Patch(
                                method,
                                prefix: new HarmonyMethod(Resolve("AffordPrefix")));
                            _upgradesPatched = true;
                        }
                        catch (Exception e)
                        {
                            Plugin.Log.LogWarning(
                                "FreeEverything: could not patch " + check + ": " + e.Message);
                        }
                    }

                    MethodInfo getCost = AccessTools.Method(upgradeSystem, "GetCost");
                    if (getCost != null)
                    {
                        try
                        {
                            _harmony.Patch(
                                getCost,
                                postfix: new HarmonyMethod(Resolve("CostPostfix")));
                            _costPatched = true;
                        }
                        catch (Exception e)
                        {
                            Plugin.Log.LogWarning(
                                "FreeEverything: could not patch GetCost: " + e.Message);
                        }
                    }
                }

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
                    + (_upgradesPatched ? ", upgrade checks answer yes" : "")
                    + (_costPatched ? ", upgrade costs read as zero" : "")
                    + (_pointsPatched ? ", upgrade points read as plentiful" : "")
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
        /// <summary>
        /// The tree's "is anything available" answer and its red/grey text both
        /// come from these counters, so they report a healthy stock while the
        /// setting is on. The real value is untouched on disk: only reads lie.
        /// </summary>
        private static void PointsPostfix(ref int __result)
        {
            if (!Enabled())
                return;

            if (__result < 999)
                __result = 999;
        }

        private static void CostPostfix(ref object __result)
        {
            if (!Enabled())
                return;

            IList costs = __result as IList;
            if (costs == null)
                return;

            for (int i = 0; i < costs.Count; i++)
            {
                object entry = costs[i];
                if (entry == null)
                    continue;

                try
                {
                    FieldInfo value = entry.GetType().GetField("CostValue");
                    if (value == null)
                        continue;

                    if (value.FieldType == typeof(int))
                        value.SetValue(entry, 0);
                    else if (value.FieldType == typeof(float))
                        value.SetValue(entry, 0f);

                    // ItemCost is a struct: write the boxed copy back into the list.
                    costs[i] = entry;
                }
                catch (Exception)
                {
                    // Leave this entry alone.
                }
            }
        }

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

        internal static void Tick()
        {
            if (!Active)
                return;

            if (Enabled())
            {
                if (!_applied)
                {
                    _applied = true;
                    _baseline = ReadBuildingsFree();
                    Plugin.Log.LogInfo(
                        "FreeEverything: on (cheat field was " + _baseline + ")");
                }

                WriteBuildingsFree(true);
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
