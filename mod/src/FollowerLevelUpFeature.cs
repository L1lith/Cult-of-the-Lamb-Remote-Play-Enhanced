using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace RemotePlayEnhanced
{
    /// <summary>
    /// Makes follower level-ups complete as soon as adoration reaches the cap,
    /// regardless of where the XP came from or whether a player is nearby.
    ///
    /// Vanilla FollowerBrain.AddAdoration only accumulates adoration. When it
    /// reaches MAX_ADORATION, the real state change and rewards live in
    /// interaction_FollowerInteraction.LevelUpRoutine, which requires a player
    /// interaction. Food, the confession booth, sermons and faith enforcement
    /// therefore fill the bar but leave the follower stuck until someone talks
    /// to it. Follower.LevelUpRoutine (started by AddAdorationIE) only plays an
    /// animation and does not change XPLevel, reset adoration or grant rewards.
    ///
    /// This feature patches FollowerBrain.AddAdoration and applies the same
    /// state transition and rewards directly, without requiring an active
    /// follower object or a nearby player. A low-frequency sweep also settles
    /// followers that were already sitting at a full bar before this feature
    /// was installed.
    /// </summary>
    internal static class FollowerLevelUpFeature
    {
        internal const string Id = "follower-auto-levelup";

        internal static bool Active { get; private set; }
        internal static string Reason { get; private set; }

        private static Harmony _harmony;

        private static Type _brainType;
        private static Type _statsType;
        private static Type _followerInfoType;
        private static Type _followerType;
        private static Type _followerManagerType;
        private static Type _dataManagerType;
        private static Type _inventoryType;
        private static Type _traitType;
        private static Type _variablesType;
        private static Type _playerType;
        private static Type _gameManagerType;

        private static FieldInfo _directInfoField;
        private static FieldInfo _statsField;
        private static FieldInfo _allBrainsField;
        private static FieldInfo _adorationField;
        private static FieldInfo _xpLevelField;
        private static FieldInfo _cursedStateField;
        private static FieldInfo _isSnowmanField;
        private static FieldInfo _followerIdField;

        private static MethodInfo _hasTraitMethod;
        private static MethodInfo _findFollowerMethod;
        private static MethodInfo _maxAdorationGetter;
        private static FieldInfo _maxAdorationField;

        private static MethodInfo _dataManagerInstanceGetter;
        private static FieldInfo _dataManagerInstanceField;
        private static FieldInfo _followersRecruitField;
        private static FieldInfo _followersDeadField;
        private static FieldInfo _deathCatBeatenField;
        private static FieldInfo _spaceOutDoctrineStonesField;
        private static FieldInfo _doctrineStoneTotalCountField;
        private static FieldInfo _doctrineCurrentCountField;
        private static FieldInfo _completedDoctrineStonesField;
        private static MethodInfo _getVariableMethod;

        private static MethodInfo _inventoryAddItemMethod;
        private static MethodInfo _tryGetStillDoctrineStoneMethod;
        private static MethodInfo _hasUnlockAvailableMethod;
        private static MethodInfo _completeCustomObjectiveMethod;

        private static FieldInfo _playerInstanceField;
        private static FieldInfo _playersField;
        private static MethodInfo _getSoulMethod;
        private static FieldInfo _onGetSoulField;
        private static MethodInfo _playerDoctrineStoneGetter;
        private static MethodInfo _playerDoctrineStonePlayMethod;

        private static FieldInfo _followerInteractionField;
        private static FieldInfo _interactionFollowerField;
        private static FieldInfo _onGivenRewardsField;
        private static MethodInfo _adorationUiGetter;
        private static MethodInfo _adorationUiSetObjectsMethod;

        private static MethodInfo _getGameManagerMethod;
        private static FieldInfo _inMenuField;

        private static readonly Dictionary<int, float> ManualLevelUpUntil =
            new Dictionary<int, float>();
        private static bool _processing;
        private static int _nextSweepFrame;
        private static bool _loggedLevelFailure;
        private static bool _loggedRewardFailure;

        internal static void Install()
        {
            Active = false;
            Reason = null;
            _processing = false;
            _nextSweepFrame = 0;

            try
            {
                _brainType = AccessTools.TypeByName("FollowerBrain");
                _statsType = AccessTools.TypeByName("FollowerBrainStats");
                _followerInfoType = AccessTools.TypeByName("FollowerInfo");
                _followerType = AccessTools.TypeByName("Follower");
                _followerManagerType = AccessTools.TypeByName("FollowerManager");
                _dataManagerType = AccessTools.TypeByName("DataManager");
                _inventoryType = AccessTools.TypeByName("Inventory");
                _playerType = AccessTools.TypeByName("PlayerFarming");
                _gameManagerType = AccessTools.TypeByName("GameManager");

                if (_brainType == null
                    || _statsType == null
                    || _followerInfoType == null
                    || _followerType == null
                    || _followerManagerType == null
                    || _dataManagerType == null)
                {
                    Reason = "follower level-up members not found";
                    return;
                }

                _traitType = FindNestedType("FollowerTrait", "TraitType");
                _variablesType = FindNestedType("DataManager", "Variables");

                _directInfoField = AccessTools.Field(_brainType, "_directInfoAccess");
                _statsField = AccessTools.Field(_brainType, "Stats");
                _allBrainsField = AccessTools.Field(_brainType, "AllBrains");

                _adorationField = AccessTools.Field(_followerInfoType, "Adoration");
                _xpLevelField = AccessTools.Field(_followerInfoType, "XPLevel");
                _cursedStateField = AccessTools.Field(_followerInfoType, "CursedState");
                _isSnowmanField = AccessTools.Field(_followerInfoType, "IsSnowman");
                _followerIdField = AccessTools.Field(_followerInfoType, "ID");

                _hasTraitMethod = _traitType == null
                    ? null
                    : AccessTools.Method(_brainType, "HasTrait", new[] { _traitType });
                _findFollowerMethod = AccessTools.Method(
                    _followerManagerType, "FindFollowerByID", new[] { typeof(int) });
                _maxAdorationGetter = AccessTools.PropertyGetter(_statsType, "MAX_ADORATION");
                _maxAdorationField = AccessTools.Field(_followerInfoType, "MAX_ADORATION");

                _dataManagerInstanceGetter = AccessTools.PropertyGetter(_dataManagerType, "Instance");
                _dataManagerInstanceField = AccessTools.Field(_dataManagerType, "Instance");
                _followersRecruitField = AccessTools.Field(_dataManagerType, "Followers_Recruit");
                _followersDeadField = AccessTools.Field(_dataManagerType, "Followers_Dead");
                _deathCatBeatenField = AccessTools.Field(_dataManagerType, "DeathCatBeaten");
                _spaceOutDoctrineStonesField = AccessTools.Field(
                    _dataManagerType, "SpaceOutDoctrineStones");
                _doctrineStoneTotalCountField = AccessTools.Field(
                    _dataManagerType, "DoctrineStoneTotalCount");
                _doctrineCurrentCountField = AccessTools.Field(
                    _dataManagerType, "DoctrineCurrentCount");
                _completedDoctrineStonesField = AccessTools.Field(
                    _dataManagerType, "CompletedDoctrineStones");

                if (_variablesType != null)
                {
                    _getVariableMethod = AccessTools.Method(
                        _dataManagerType, "GetVariable", new[] { _variablesType });
                }

                _inventoryType = AccessTools.TypeByName("Inventory");
                if (_inventoryType != null)
                {
                    _inventoryAddItemMethod = AccessTools.Method(
                        _inventoryType, "AddItem",
                        new[] { typeof(int), typeof(int), typeof(bool) });
                }

                Type doctrineSystem = AccessTools.TypeByName("DoctrineUpgradeSystem");
                if (doctrineSystem != null)
                {
                    _tryGetStillDoctrineStoneMethod = AccessTools.Method(
                        doctrineSystem, "TryGetStillDoctrineStone");
                }

                if (_gameManagerType != null)
                {
                    _hasUnlockAvailableMethod = AccessTools.Method(
                        _gameManagerType, "HasUnlockAvailable");
                    _getGameManagerMethod = AccessTools.Method(
                        _gameManagerType, "GetInstance");
                    _inMenuField = AccessTools.Field(_gameManagerType, "InMenu");
                }

                ResolveObjectiveMethod();

                if (_playerType != null)
                {
                    _playerInstanceField = AccessTools.Field(_playerType, "Instance");
                    _playersField = AccessTools.Field(_playerType, "players");
                    _getSoulMethod = AccessTools.Method(
                        _playerType, "GetSoul", new[] { typeof(int) });
                    _onGetSoulField = AccessTools.Field(_playerType, "OnGetSoul");
                    _playerDoctrineStoneGetter = AccessTools.PropertyGetter(
                        _playerType, "PlayerDoctrineStone");
                    Type playerDoctrineStone = AccessTools.TypeByName("PlayerDoctrineStone");
                    if (playerDoctrineStone != null)
                    {
                        _playerDoctrineStonePlayMethod = AccessTools.Method(
                            playerDoctrineStone, "Play");
                    }
                }

                ResolveFollowerUiMembers();

                if (_directInfoField == null
                    || _statsField == null
                    || _adorationField == null
                    || _xpLevelField == null
                    || _isSnowmanField == null
                    || _followerIdField == null
                    || _hasTraitMethod == null
                    || _findFollowerMethod == null
                    || _maxAdorationGetter == null && _maxAdorationField == null)
                {
                    Reason = "follower level-up members incomplete";
                    return;
                }

                Type actionType = FindNestedType("FollowerBrain", "AdorationActions");
                MethodInfo addAdoration = actionType == null
                    ? null
                    : AccessTools.Method(
                        _brainType, "AddAdoration",
                        new[] { _followerType, actionType, typeof(Action) });
                if (addAdoration == null)
                {
                    Reason = "FollowerBrain.AddAdoration not found";
                    return;
                }

                _harmony = new Harmony(Plugin.Guid + ".follower-levelup");
                MethodInfo postfix = typeof(FollowerLevelUpFeature).GetMethod(
                    "AddAdorationPostfix",
                    BindingFlags.Static | BindingFlags.NonPublic);
                _harmony.Patch(addAdoration, postfix: new HarmonyMethod(postfix));
                InstallManualLevelUpGuards();

                Active = true;
                Reason = "automatic follower level-ups"
                         + (_inventoryAddItemMethod != null ? ", rewards" : " (without items)")
                         + (_completeCustomObjectiveMethod != null ? ", objectives" : "");
                Plugin.Log.LogInfo("FollowerLevelUp: " + Reason);
            }
            catch (Exception e)
            {
                Active = false;
                Reason = "reflection failed: " + e.GetType().Name + ": " + e.Message;
                Plugin.Log.LogWarning("FollowerLevelUp: " + Reason);
                _harmony = null;
            }
        }

        private static void ResolveObjectiveMethod()
        {
            Type objectiveManager = AccessTools.TypeByName("ObjectiveManager");
            Type customTypes = FindNestedType("Objectives", "CustomQuestTypes");
            if (objectiveManager == null || customTypes == null)
                return;

            _completeCustomObjectiveMethod = AccessTools.Method(
                objectiveManager, "CompleteCustomObjective",
                new[] { customTypes, typeof(int) });
        }

        private static void ResolveFollowerUiMembers()
        {
            _followerInteractionField = AccessTools.Field(
                _followerType, "Interaction_FollowerInteraction");
            _adorationUiGetter = AccessTools.PropertyGetter(_followerType, "AdorationUI");

            Type interaction = AccessTools.TypeByName("interaction_FollowerInteraction");
            if (interaction != null)
            {
                _interactionFollowerField = AccessTools.Field(interaction, "follower");
                _onGivenRewardsField = AccessTools.Field(interaction, "OnGivenRewards");
            }

            Type adorationUi = AccessTools.TypeByName("FollowerAdorationUI");
            if (adorationUi != null)
                _adorationUiSetObjectsMethod = AccessTools.Method(adorationUi, "SetObjects");
        }

        private static void InstallManualLevelUpGuards()
        {
            if (_harmony == null || _interactionFollowerField == null)
                return;

            try
            {
                Type interaction = AccessTools.TypeByName("interaction_FollowerInteraction");
                if (interaction == null)
                    return;

                MethodInfo prefix = typeof(FollowerLevelUpFeature).GetMethod(
                    "ManualLevelUpPrefix",
                    BindingFlags.Static | BindingFlags.NonPublic);
                if (prefix == null)
                    return;

                Type taskType = AccessTools.TypeByName("FollowerTaskType");
                MethodInfo routine = taskType == null
                    ? null
                    : AccessTools.Method(
                        interaction, "LevelUpRoutine",
                        new[]
                        {
                            taskType, typeof(Action), typeof(bool), typeof(bool),
                            typeof(bool)
                        });
                if (routine != null)
                    _harmony.Patch(routine, prefix: new HarmonyMethod(prefix));

                MethodInfo temple = _playerType == null
                    ? null
                    : AccessTools.Method(
                        interaction, "LevelUpRoutineTemple", new[] { _playerType });
                if (temple != null)
                    _harmony.Patch(temple, prefix: new HarmonyMethod(prefix));
            }
            catch (Exception e)
            {
                if (Plugin.Log != null)
                {
                    Plugin.Log.LogWarning(
                        "FollowerLevelUp: could not guard manual level-up routines: "
                        + e.GetType().Name + ": " + e.Message);
                }
            }
        }

        /// <summary>
        /// Marks the follower while the vanilla player-facing level-up routine
        /// is running so the automatic sweep cannot process the same pending
        /// bar a second time.
        /// </summary>
        private static void ManualLevelUpPrefix(object __instance)
        {
            if (!Active || __instance == null || _interactionFollowerField == null)
                return;

            try
            {
                Component follower = _interactionFollowerField.GetValue(__instance) as Component;
                if (follower != null)
                    ManualLevelUpUntil[follower.GetInstanceID()] = Time.unscaledTime + 8f;
            }
            catch
            {
                // Guard is best-effort; the state reset still prevents repeats.
            }
        }

        private static bool IsManualLevelUpActive(Component follower)
        {
            if (follower == null)
                return false;

            int key = follower.GetInstanceID();
            float until;
            if (!ManualLevelUpUntil.TryGetValue(key, out until))
                return false;
            if (Time.unscaledTime < until)
                return true;

            ManualLevelUpUntil.Remove(key);
            return false;
        }

        private static Type FindNestedType(string typeName, string nestedName)
        {
            Type parent = AccessTools.TypeByName(typeName);
            if (parent != null)
            {
                Type nested = parent.GetNestedType(
                    nestedName, BindingFlags.Public | BindingFlags.NonPublic);
                if (nested != null)
                    return nested;
            }
            return AccessTools.TypeByName(typeName + "/" + nestedName);
        }

        /// <summary>Called after every FollowerBrain.AddAdoration source.</summary>
        private static void AddAdorationPostfix(object __instance)
        {
            if (!Active || __instance == null)
                return;

            try
            {
                ProcessBrain(__instance);
            }
            catch (Exception e)
            {
                LogLevelFailure(e);
            }
        }

        /// <summary>
        /// Catches followers that were already sitting at a full adoration bar
        /// before the mod loaded, or that reached it through a path that did not
        /// call AddAdoration while this feature was active.
        /// </summary>
        internal static void Tick()
        {
            if (!Active || _processing)
                return;

            if (Time.frameCount < _nextSweepFrame)
                return;

            _nextSweepFrame = Time.frameCount + 20;

            IList brains = _allBrainsField == null
                ? null
                : _allBrainsField.GetValue(null) as IList;
            if (brains == null || brains.Count == 0)
                return;

            for (int i = 0; i < brains.Count; i++)
            {
                object brain = brains[i];
                if (brain == null)
                    continue;

                try
                {
                    ProcessBrain(brain);
                }
                catch (Exception e)
                {
                    LogLevelFailure(e);
                }
            }
        }

        private static void ProcessBrain(object brain)
        {
            if (!Active || _processing || brain == null)
                return;

            object info = _directInfoField.GetValue(brain);
            if (info == null)
                return;

            float maxAdoration = GetMaxAdoration(brain);
            float adoration = Convert.ToSingle(_adorationField.GetValue(info));
            if (maxAdoration <= 0f || adoration < maxAdoration)
                return;

            object dataManager = GetDataManager();
            bool isRecruit = ListContains(_followersRecruitField, dataManager, info);
            bool isDead = ListContains(_followersDeadField, dataManager, info);
            bool isSnowman = _isSnowmanField != null
                             && Convert.ToBoolean(_isSnowmanField.GetValue(info));
            bool mutated = HasTrait(brain, FollowerLevelUpRules.TraitMutated);

            if (!FollowerLevelUpRules.ShouldAutoLevel(
                    Active, isRecruit, isSnowman, mutated, isDead, adoration, maxAdoration))
                return;

            int oldLevel = Convert.ToInt32(_xpLevelField.GetValue(info));
            int newLevel = oldLevel + 1;
            int followerId = Convert.ToInt32(_followerIdField.GetValue(info));
            Component follower = FindFollower(followerId);
            if (IsManualLevelUpActive(follower))
                return;

            _processing = true;
            try
            {
                // Commit the state first: the old full bar must not be seen
                // again by a re-entrant AddAdoration call or by the next sweep.
                _adorationField.SetValue(info, 0f);
                _xpLevelField.SetValue(info, newLevel);

                NotifyRewards(follower);
                GrantRewards(brain, info, follower, newLevel);

                if (Plugin.Log != null)
                {
                    Plugin.Log.LogInfo(
                        "FollowerLevelUp: follower #" + followerId
                        + " reached level " + newLevel + " automatically.");
                }
            }
            finally
            {
                _processing = false;
            }
        }

        private static float GetMaxAdoration(object brain)
        {
            try
            {
                if (_maxAdorationGetter != null && _statsField != null)
                {
                    object stats = _statsField.GetValue(brain);
                    if (stats != null)
                        return Convert.ToSingle(_maxAdorationGetter.Invoke(stats, null));
                }

                if (_maxAdorationField != null)
                    return Convert.ToSingle(_maxAdorationField.GetValue(null));
            }
            catch (Exception e)
            {
                LogLevelFailure(e);
            }

            return 0f;
        }

        private static bool HasTrait(object brain, int traitId)
        {
            if (_hasTraitMethod == null || _traitType == null)
                return false;

            try
            {
                object trait = Enum.ToObject(_traitType, traitId);
                return Convert.ToBoolean(
                    _hasTraitMethod.Invoke(brain, new[] { trait }));
            }
            catch (Exception e)
            {
                LogRewardFailure(e);
                return false;
            }
        }

        private static object GetDataManager()
        {
            try
            {
                if (_dataManagerInstanceGetter != null)
                    return _dataManagerInstanceGetter.Invoke(null, null);
                if (_dataManagerInstanceField != null)
                    return _dataManagerInstanceField.GetValue(null);
            }
            catch
            {
                // DataManager may not exist yet during startup.
            }

            return null;
        }

        private static bool ListContains(FieldInfo field, object owner, object item)
        {
            if (field == null || owner == null || item == null)
                return false;

            try
            {
                IList list = field.GetValue(owner) as IList;
                return list != null && list.Contains(item);
            }
            catch (Exception e)
            {
                LogRewardFailure(e);
                return false;
            }
        }

        private static Component FindFollower(int followerId)
        {
            try
            {
                if (_findFollowerMethod != null)
                    return _findFollowerMethod.Invoke(null, new object[] { followerId }) as Component;
            }
            catch (Exception e)
            {
                LogRewardFailure(e);
            }

            return null;
        }

        private static void NotifyRewards(Component follower)
        {
            if (follower == null)
                return;

            try
            {
                object interaction = _followerInteractionField == null
                    ? null
                    : _followerInteractionField.GetValue(follower);
                if (interaction != null && _onGivenRewardsField != null)
                {
                    Action callback = _onGivenRewardsField.GetValue(interaction) as Action;
                    if (callback != null)
                        callback();
                }
            }
            catch (Exception e)
            {
                LogRewardFailure(e);
            }

            try
            {
                object ui = _adorationUiGetter == null
                    ? null
                    : _adorationUiGetter.Invoke(follower, null);
                if (ui != null && _adorationUiSetObjectsMethod != null)
                    _adorationUiSetObjectsMethod.Invoke(ui, null);
            }
            catch (Exception e)
            {
                LogRewardFailure(e);
            }
        }

        private static void GrantRewards(
            object brain, object info, Component follower, int newLevel)
        {
            try
            {
                if (HasTrait(brain, FollowerLevelUpRules.TraitBornToTheRot))
                {
                    int count = UnityEngine.Random.Range(
                        FollowerLevelUpRules.RotRewardMin,
                        FollowerLevelUpRules.RotRewardMaxExclusive);
                    for (int i = 0; i < count; i++)
                        AddInventoryItem(FollowerLevelUpRules.ItemMagmaStone, 1);
                }
                else if (FollowerLevelUpRules.ShouldUseSoulReward(
                             IsUnlockAvailable(), IsDeathCatBeaten()))
                {
                    GrantSouls(FollowerLevelUpRules.RegularRewardCount);
                }
                else
                {
                    for (int i = 0; i < FollowerLevelUpRules.RegularRewardCount; i++)
                        AddInventoryItem(FollowerLevelUpRules.ItemBlackGold, 1);
                }
            }
            catch (Exception e)
            {
                LogRewardFailure(e);
            }

            try
            {
                GrantDoctrineStone(info);
            }
            catch (Exception e)
            {
                LogRewardFailure(e);
            }

            try
            {
                CompleteObjective(FollowerLevelUpRules.ObjectiveDisciple);
                CompleteObjective(FollowerLevelUpRules.ObjectiveLoyaltyCollectReward);
            }
            catch (Exception e)
            {
                LogRewardFailure(e);
            }
        }

        private static void AddInventoryItem(int itemType, int quantity)
        {
            if (_inventoryAddItemMethod == null)
                return;

            _inventoryAddItemMethod.Invoke(
                null, new object[] { itemType, quantity, false });
        }

        private static void GrantSouls(int count)
        {
            Component player = FindAnyPlayer();
            if (player != null && _getSoulMethod != null)
            {
                for (int i = 0; i < count; i++)
                    _getSoulMethod.Invoke(player, new object[] { 1 });
                return;
            }

            // No player object is spawned (for example during a scene
            // transition): still fire the global soul event so reward side
            // effects are not lost.
            if (_onGetSoulField == null)
                return;

            Delegate callback = _onGetSoulField.GetValue(null) as Delegate;
            if (callback == null)
                return;

            for (int i = 0; i < count; i++)
                callback.DynamicInvoke(1);
        }

        private static Component FindAnyPlayer()
        {
            try
            {
                if (_playersField != null)
                {
                    IList players = _playersField.GetValue(null) as IList;
                    if (players != null)
                    {
                        for (int i = 0; i < players.Count; i++)
                        {
                            Component player = players[i] as Component;
                            if (player != null)
                                return player;
                        }
                    }
                }

                if (_playerInstanceField != null)
                    return _playerInstanceField.GetValue(null) as Component;
            }
            catch (Exception e)
            {
                LogRewardFailure(e);
            }

            return null;
        }

        private static bool IsUnlockAvailable()
        {
            if (_hasUnlockAvailableMethod == null)
                return false;

            try
            {
                return Convert.ToBoolean(_hasUnlockAvailableMethod.Invoke(null, null));
            }
            catch (Exception e)
            {
                LogRewardFailure(e);
                return false;
            }
        }

        private static bool IsDeathCatBeaten()
        {
            object dataManager = GetDataManager();
            if (dataManager == null || _deathCatBeatenField == null)
                return false;

            try
            {
                return Convert.ToBoolean(_deathCatBeatenField.GetValue(dataManager));
            }
            catch (Exception e)
            {
                LogRewardFailure(e);
                return false;
            }
        }

        private static void GrantDoctrineStone(object info)
        {
            object dataManager = GetDataManager();
            if (dataManager == null || _spaceOutDoctrineStonesField == null)
                return;

            bool cursedBlocked = false;
            if (_cursedStateField != null)
            {
                cursedBlocked = Convert.ToInt32(_cursedStateField.GetValue(info))
                                == FollowerLevelUpRules.BlockedCursedState;
            }

            bool stillAvailable = false;
            if (_tryGetStillDoctrineStoneMethod != null)
            {
                stillAvailable = Convert.ToBoolean(
                    _tryGetStillDoctrineStoneMethod.Invoke(null, null));
            }

            bool firstDoctrineStoneUnlocked = false;
            if (_getVariableMethod != null && _variablesType != null)
            {
                object variable = Enum.ToObject(
                    _variablesType, FollowerLevelUpRules.VariableFirstDoctrineStone);
                firstDoctrineStoneUnlocked = Convert.ToBoolean(
                    _getVariableMethod.Invoke(dataManager, new[] { variable }));
            }

            // Match the vanilla conditional increment: the spacing counter only
            // advances when the doctrine-stone gates are open.
            if (cursedBlocked || !stillAvailable || !firstDoctrineStoneUnlocked)
                return;

            int spaced = Convert.ToInt32(
                _spaceOutDoctrineStonesField.GetValue(dataManager)) + 1;
            _spaceOutDoctrineStonesField.SetValue(dataManager, spaced);

            if (!FollowerLevelUpRules.ShouldAwardDoctrineStone(
                    cursedBlocked, stillAvailable, firstDoctrineStoneUnlocked, spaced))
                return;

            if (_doctrineStoneTotalCountField != null)
            {
                int total = Convert.ToInt32(
                    _doctrineStoneTotalCountField.GetValue(dataManager)) + 1;
                _doctrineStoneTotalCountField.SetValue(dataManager, total);
            }

            if (_doctrineCurrentCountField != null)
            {
                int current = Convert.ToInt32(
                    _doctrineCurrentCountField.GetValue(dataManager));
                bool completed;
                int next = FollowerLevelUpRules.NextDoctrineCurrentCount(
                    current, out completed);
                _doctrineCurrentCountField.SetValue(dataManager, next);

                if (completed && _completedDoctrineStonesField != null)
                {
                    int completedCount = Convert.ToInt32(
                        _completedDoctrineStonesField.GetValue(dataManager)) + 1;
                    _completedDoctrineStonesField.SetValue(dataManager, completedCount);
                }
            }

            // Present the reward through the player's doctrine-stone collect
            // sequence when a player exists. It does not need to be near the
            // follower; if a menu is open the saved counter is still granted.
            if (IsInMenu())
                return;

            Component player = FindAnyPlayer();
            if (player == null
                || _playerDoctrineStoneGetter == null
                || _playerDoctrineStonePlayMethod == null)
                return;

            object doctrineStone = _playerDoctrineStoneGetter.Invoke(player, null);
            if (doctrineStone != null)
                _playerDoctrineStonePlayMethod.Invoke(doctrineStone, null);
        }

        private static bool IsInMenu()
        {
            if (_inMenuField == null || _getGameManagerMethod == null)
                return false;

            try
            {
                object manager = _getGameManagerMethod.Invoke(null, null);
                if (manager == null)
                    return false;
                return Convert.ToBoolean(_inMenuField.GetValue(manager));
            }
            catch
            {
                return false;
            }
        }

        private static void CompleteObjective(int customQuestType)
        {
            if (_completeCustomObjectiveMethod == null)
                return;

            ParameterInfo[] parameters = _completeCustomObjectiveMethod.GetParameters();
            if (parameters.Length != 2)
                return;

            Type enumType = parameters[0].ParameterType;
            object value = enumType.IsEnum
                ? Enum.ToObject(enumType, customQuestType)
                : (object)customQuestType;
            _completeCustomObjectiveMethod.Invoke(null, new[] { value, (object)(-1) });
        }

        private static void LogLevelFailure(Exception e)
        {
            if (_loggedLevelFailure || Plugin.Log == null)
                return;

            _loggedLevelFailure = true;
            Plugin.Log.LogWarning(
                "FollowerLevelUp: automatic level-up failed: "
                + e.GetType().Name + ": " + e.Message);
        }

        private static void LogRewardFailure(Exception e)
        {
            if (_loggedRewardFailure || Plugin.Log == null)
                return;

            _loggedRewardFailure = true;
            Plugin.Log.LogWarning(
                "FollowerLevelUp: reward step failed: "
                + e.GetType().Name + ": " + e.Message);
        }
    }
}
