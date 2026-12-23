namespace RemotePlayEnhanced
{
    /// <summary>
    /// Pure follower level-up policy. Kept free of Unity and reflection so the
    /// eligibility, reward and doctrine-stone decisions can be unit-tested.
    /// </summary>
    internal static class FollowerLevelUpRules
    {
        internal const int TraitMutated = 90;
        internal const int TraitBornToTheRot = 123;

        internal const int ItemBlackGold = 20;
        internal const int ItemDoctrineStone = 116;
        internal const int ItemMagmaStone = 172;

        internal const int ObjectiveDisciple = 36;
        internal const int ObjectiveLoyaltyCollectReward = 65;

        internal const int BlockedCursedState = 392;
        internal const int VariableFirstDoctrineStone = 116;

        internal const int RegularRewardCount = 20;
        internal const int RotRewardMin = 5;
        internal const int RotRewardMaxExclusive = 10;
        internal const int DoctrineStoneSpacing = 3;
        internal const int DoctrineCurrentCountLimit = 3;

        /// <summary>
        /// Mirrors the eligibility rules in FollowerBrain.AddAdoration, but does
        /// not require the follower GameObject to be active or a player nearby.
        /// </summary>
        internal static bool ShouldAutoLevel(
            bool featureActive,
            bool isRecruit,
            bool isSnowman,
            bool hasMutatedTrait,
            bool isDead,
            float adoration,
            float maxAdoration)
        {
            return featureActive
                   && !isRecruit
                   && !isSnowman
                   && !hasMutatedTrait
                   && !isDead
                   && maxAdoration > 0f
                   && adoration >= maxAdoration;
        }

        internal static bool ShouldUseSoulReward(bool hasUnlockAvailable, bool deathCatBeaten)
        {
            return hasUnlockAvailable || deathCatBeaten;
        }

        internal static bool ShouldAwardDoctrineStone(
            bool cursedStateBlocked,
            bool stillDoctrineStoneAvailable,
            bool firstDoctrineStoneUnlocked,
            int spacedDoctrineStones)
        {
            return !cursedStateBlocked
                   && stillDoctrineStoneAvailable
                   && firstDoctrineStoneUnlocked
                   && spacedDoctrineStones > 0
                   && spacedDoctrineStones % DoctrineStoneSpacing == 0;
        }

        /// <summary>
        /// Reproduces Interaction_DoctrineStone.Collect's counter update: the
        /// piece counter wraps after the third piece and records a completed
        /// doctrine stone when it overflows.
        /// </summary>
        internal static int NextDoctrineCurrentCount(int current, out bool completed)
        {
            completed = false;
            int next = current + 1;
            if (next > DoctrineCurrentCountLimit)
            {
                next = 1;
                completed = true;
            }
            return next;
        }
    }
}
