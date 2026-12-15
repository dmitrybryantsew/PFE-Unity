using System;

namespace PFE.Systems.Campaign
{
    /// <summary>What happens when a co-op player goes down.</summary>
    public enum CoopDownedOutcome
    {
        /// <summary>One player is down and a teammate may still reach them inside the window.</summary>
        BleedOut = 0,

        /// <summary>Everyone is down at once and permadeath is off: no bleedout, the party returns to
        /// the last checkpoint or base with every character intact.</summary>
        PartyRespawn = 1,

        /// <summary>Everyone is down at once and permadeath is on: the co-op run is lost.</summary>
        PartyWipe = 2,

        /// <summary>This player is out permanently — permadeath, and either the Debt is already on them
        /// or the bleedout ran out. They rebuild at two thirds of their level; the run continues for
        /// everyone else.</summary>
        Reroll = 3,

        /// <summary>One player's bleedout ran out with permadeath off: the ordinary single-player death,
        /// back at the last checkpoint or Base Camp with the character intact.</summary>
        CheckpointRespawn = 4,
    }

    /// <summary>Where a co-op player's body is in the death model.</summary>
    public enum CoopDownedPhase
    {
        /// <summary>On their feet.</summary>
        Alive = 0,

        /// <summary>On the floor at <see cref="CoopDeathRules.DownedHp"/>, with the bleedout running and
        /// a teammate able to pick them up.</summary>
        Downed = 1,

        /// <summary>The bleedout was decided and the ordinary death sequence is being announced. Not
        /// downed, not yet a corpse — the one frame between the two, and the reason a second zero cannot
        /// re-enter the downed branch.</summary>
        Resolving = 2,
    }

    /// <summary>
    /// The co-op death model: downed, bleedout, revive, Debt, and the 2/3 reroll — every number and
    /// every branch, with no Unity in it.
    ///
    /// <para><b>Why this is a separate pure class.</b> The same reason as <c>AutoPumpRules</c> and
    /// <c>LevelCurveRules</c>: the oracle has no co-op death model at all, so there is no legacy text
    /// to copy and every constant here is a design decision that will need tuning. Keeping them in one
    /// testable place means a playtest changes a number, not a state machine — and the state machine in
    /// <c>PlayerController</c> is then small enough to read.</para>
    ///
    /// <para><b>The two modes, which the first draft of this feature got backwards:</b></para>
    /// <list type="bullet">
    /// <item><b>Default co-op</b> — nobody ever loses a character. Downed → 10 s bleedout → revive on E;
    /// if the bleedout expires the player returns at the last checkpoint or base. Everyone down at once
    /// skips the bleedout and the whole party returns together.</item>
    /// <item><b>Permadeath co-op</b> (<c>WeLiveOnce</c>) — a revive leaves <b>Debt</b>. While Debt is
    /// active there is no revive, so a second downing is permanent and the player rebuilds at two thirds
    /// of their level. Everyone down at once ends the run.</item>
    /// </list>
    /// </summary>
    public static class CoopDeathRules
    {
        /// <summary>
        /// Ten seconds, in sim ticks. The sim runs at 30 Hz — the movement constants are authored as
        /// px per 30 Hz frame (<c>TilePhysicsStepMath</c>), and <c>GameOverFlowLogic.DeathFrames</c> is
        /// 300 for the same reason — so ten seconds is 300, not 600.
        /// </summary>
        public const int BleedoutTicks = 300;

        /// <summary>Fraction of max HP a revived player comes back with. Enough to move, not enough to
        /// fight — the Debt is what makes the difference dangerous.</summary>
        public const float ReviveHpFraction = 0.25f;

        /// <summary>
        /// The health a downed body is held at while it waits.
        ///
        /// <para><b>One, not zero.</b> The unit's own liveness test is <c>hp &gt; 0</c>
        /// (<c>UnitStats.IsDead</c>), and <c>RaiseDeath</c> uses that to decide whether a death was real
        /// — a body held at zero would be a corpse, its once-only latch would stay closed, and the
        /// bleedout could never resolve into anything. One point is also what the ticker clamps back to,
        /// so no drain path (radiation, drowning, a wound) can finish a downed player off.</para>
        /// </summary>
        public const float DownedHp = 1f;

        /// <summary>AS3 has no equivalent; this is the design's "health * 3" debt.</summary>
        public const float DebtDamageMultiplier = 3f;

        /// <summary>
        /// A non-boss hit credits at most this fraction of the whole debt, so clearing it takes at least
        /// ten hits from ordinary enemies. Bosses are uncapped, which is what makes a boss fight the
        /// fastest way out of Debt.
        /// </summary>
        public const float DebtPerHitFraction = 0.1f;

        /// <summary>Doctor price is <c>maxHp * level</c> caps.</summary>
        public const float DebtDoctorCostMultiplier = 1f;

        /// <summary>Reroll keeps two thirds of the level.</summary>
        public const int RerollLevelNumerator = 2;
        public const int RerollLevelDenominator = 3;

        /// <summary>Gear converts to two thirds of its cap value.</summary>
        public const int RerollCapsNumerator = 2;
        public const int RerollCapsDenominator = 3;

        /// <summary>
        /// Whether this run has a second player. A count of one is an ordinary single-player run and
        /// must keep the existing death paths untouched — that is the whole reason this is a parameter
        /// rather than a session lookup.
        /// </summary>
        public static bool IsCoop(int playerCount) => playerCount > 1;

        /// <summary>
        /// Which arm a player takes at the moment their health reaches zero.
        ///
        /// <para><b>Order matters, and it is three tests deep.</b></para>
        /// <list type="number">
        /// <item><description>"Everyone is down" is checked <b>first</b>, because it overrides the
        /// bleedout in both modes — the rule is that a simultaneous wipe is decided immediately, not by
        /// ten seconds of watching two timers run out.</description></item>
        /// <item><description>Then the Debt gate: in permadeath, a player who was already revived once
        /// carries a Debt, and a second downing with a Debt on them is permanent. This is what stops
        /// permadeath co-op from being ordinary co-op with a scarier name.</description></item>
        /// <item><description>Everything else bleeds out.</description></item>
        /// </list>
        /// </summary>
        public static CoopDownedOutcome ResolveDowned(bool permadeath, bool debtActive, bool allPlayersDowned)
        {
            if (allPlayersDowned) return permadeath ? CoopDownedOutcome.PartyWipe : CoopDownedOutcome.PartyRespawn;
            if (permadeath && debtActive) return CoopDownedOutcome.Reroll;
            return CoopDownedOutcome.BleedOut;
        }

        /// <summary>
        /// What happens when a solo downed player's bleedout runs out with nobody reaching them.
        ///
        /// <para>Without permadeath this is the ordinary single-player death: the MAS rescue sequence
        /// puts them back at the last checkpoint (or Base Camp), character intact. With permadeath it is
        /// the reroll — the bleedout is the last chance, and it was missed.</para>
        /// </summary>
        public static CoopDownedOutcome ResolveBleedoutExpiry(bool permadeath)
        {
            return permadeath ? CoopDownedOutcome.Reroll : CoopDownedOutcome.CheckpointRespawn;
        }

        /// <summary>
        /// Whether a body may be picked up right now.
        ///
        /// <para><b>One rule for every rescuer.</b> The local host player (<c>PlayerController.TryRevive</c>)
        /// and a peer's simulated body (<c>PfeRemotePlayerUnit.TryRevive</c>) must answer this
        /// identically, or a client can pick up a teammate the host will refuse — the disagreement
        /// reads as a broken E key. Only a downed body is revivable, and in permadeath a character
        /// still carrying the Debt is not: a second downing with Debt is permanent.</para>
        /// </summary>
        public static bool CanRevive(CoopDownedPhase phase, bool hasDebt)
        {
            return phase == CoopDownedPhase.Downed && !hasDebt;
        }

        /// <summary>
        /// The health a revived body stands up with — <see cref="ReviveHpFraction"/> of max, but never
        /// below the <see cref="DownedHp"/> floor that distinguishes a live body from a corpse.
        ///
        /// <para><b>Why a shared function rather than the same three lines twice.</b> The local player
        /// and a remote peer body are two implementations of one rule; a fraction tuned in one and not
        /// the other would make reviving a friend easier than being revived by one. This is the single
        /// arithmetic both callers use.</para>
        /// </summary>
        public static float ReviveHealth(float maxHp)
        {
            if (maxHp <= 0f) return DownedHp;

            float floor = maxHp * ReviveHpFraction;
            return floor < DownedHp ? DownedHp : floor;
        }

        /// <summary>Total damage a Debt must absorb before it clears.</summary>
        public static float RequiredDebtDamage(float maxHp)
        {
            return maxHp <= 0f ? 0f : maxHp * DebtDamageMultiplier;
        }

        /// <summary>
        /// How much of one hit counts toward clearing the Debt.
        ///
        /// <para><b>Bosses are uncapped on purpose.</b> The cap exists so a player cannot clear the
        /// Debt by standing in one ordinary enemy's fire for a few seconds; a boss is the fight where
        /// being fragile should be survivable, so its hits pay the full amount.</para>
        /// </summary>
        public static float DebtCredit(float damage, float requiredTotal, bool fromBoss)
        {
            if (damage <= 0f || requiredTotal <= 0f) return 0f;
            if (fromBoss) return damage;

            float cap = requiredTotal * DebtPerHitFraction;
            return damage < cap ? damage : cap;
        }

        /// <summary>Whether a hit clears the Debt, given how much has already been credited.</summary>
        public static bool DebtCleared(float credited, float requiredTotal)
        {
            return requiredTotal <= 0f || credited >= requiredTotal;
        }

        /// <summary>Caps a doctor charges to clear the Debt outright.</summary>
        public static int DebtDoctorCost(float maxHp, int level)
        {
            if (maxHp <= 0f || level <= 0) return 0;
            return (int)Math.Round(maxHp * DebtDoctorCostMultiplier * level, MidpointRounding.AwayFromZero);
        }

        /// <summary>
        /// The level a permanently dead player rebuilds at: two thirds, floored, and never below 1.
        ///
        /// <para><b>Integer arithmetic, and honestly so.</b> <c>(int)(level * (2f / 3f))</c> agrees with
        /// this on every level the game can reach (checked 2…100: 6 → 4 both ways, 20 → 13 both ways), so
        /// this is <i>not</i> a rounding-bug fix and a fixture cannot tell the two apart. It is written as
        /// a ratio of two integers because that is what the rule is — and because a float rewrite is then
        /// an equivalent mutant rather than a silent behaviour change.</para>
        /// </summary>
        public static int RerollLevel(int level)
        {
            if (level <= 1) return 1;
            int scaled = level * RerollLevelNumerator / RerollLevelDenominator;
            return scaled < 1 ? 1 : scaled;
        }

        /// <summary>Caps granted in place of the lost gear: two thirds of its value.</summary>
        public static int RerollCaps(int caps)
        {
            if (caps <= 0) return 0;
            return caps * RerollCapsNumerator / RerollCapsDenominator;
        }

        /// <summary>
        /// Skill points a rerolled character is granted for its new level — the same curve the level-up
        /// uses, so a slow learner rebuilds on three points a level like they always did.
        /// </summary>
        public static int RerollSkillPoints(int newLevel, int skillPointsPerLevel)
        {
            if (newLevel <= 1 || skillPointsPerLevel <= 0) return 0;
            return (newLevel - 1) * skillPointsPerLevel;
        }

        /// <summary>Perk points a rerolled character is granted: one per level, matching the oracle's
        /// one-per-level <c>perkPoints</c> grant.</summary>
        public static int RerollPerkPoints(int newLevel)
        {
            return newLevel <= 1 ? 0 : newLevel - 1;
        }
    }
}
