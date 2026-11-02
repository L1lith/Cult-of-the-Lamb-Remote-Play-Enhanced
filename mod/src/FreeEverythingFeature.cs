using System;
using System.Reflection;
using HarmonyLib;

namespace RemotePlayEnhanced
{
    /// <summary>
    /// "Everything is free": nothing costs anything while the setting is on.
    ///
    /// Deliberately limited to the economy. Earlier versions also reached into the
    /// upgrade tree - overriding node states, writing tier counters, injecting
    /// structure history, unlocking prerequisites - and every one of those either
    /// made the menu reconfigure itself continuously (the cursor jumping to the top
    /// with the selection sound hammering) or started world sequences that could not
    /// finish (the temple softlock). A stable tree and an externally forced tree are
    /// mutually exclusive, and stability wins.
    ///
    /// Three levers, all about cost:
    ///
    /// 1. Paying. A purchase ends in a negative `Inventory.ChangeItemQuantity`. It is
    ///    allowed through and refunded immediately, so the transaction is real to
    ///    anything watching it - construction, upgrades - while nothing is lost.
    ///    Zeroing the deduction instead is what stalled those sequences.
    /// 2. Affordability. `ItemCost.CanAfford` and the stock count answer yes, and the
    ///    game's own `CheatConsole.BuildingsFree` flag is held on.
    /// 3. Upgrade points, topped up for real so the altar's own maths stays correct.
    ///
    /// Cult upgrades are still bought through the altar exactly as the game intends;
    /// the cheat only removes their price. `CheatConsole.BuildingsFree` already makes
    /// `CultUpgradeData.UserCanAffordUpgrade` return true, and the refund in lever 1
    /// makes the real transaction harmless. Nothing in the temple or the upgrade tree
    /// is written, so the world sequence that completes an upgrade is the game's own.
    /// </summary>
    internal static class FreeEverythingFeature
    {
        internal const string Id = "everything-is-free";

        /// <summary>Points kept in the upgrade counters while the setting is on.</summary>
        private const int StockedPoints = 999;

        /// <summary>How often the counters are topped up, in milliseconds.</summary>
        private const int RestockMs = 500;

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
                Type inventory = AccessTools.TypeByName("Inventory");
                if (inventory == null)
                {
                    Reason = "Inventory not found";
                    return;
                }

                Type cheatConsole = AccessTools.TypeByName("CheatConsole");
                _buildingsFreeField = cheatConsole == null
                    ? null
                    : AccessTools.Field(cheatConsole, "BuildingsFree");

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

                Active = true;
                Reason = (_affordPatched ? "every cost is affordable" : "spending is free")
                         + (_quantityPatched ? ", stock reads as plentiful" : "")
                         + (_pointsPatched ? ", upgrade points kept stocked" : "")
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
        /// Reads of the stock answer with plenty while the setting is on, so any
        /// check that counts items directly still lets the purchase through.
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
        /// Suppressing the deduction is what stalled construction and temple
        /// upgrades: those sequences watch the transaction, so an invisible one never
        /// completes. Refunding keeps it visible and costs the player nothing.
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
