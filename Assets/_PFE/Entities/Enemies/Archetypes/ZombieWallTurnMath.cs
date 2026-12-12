namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The zombie's <b>wall reaction</b> — AS3 <c>UnitZombie.control()</c>'s <c>turnX</c> block
    /// (<c>:901-921</c>) and its <c>aiNapr</c> direction latch (<c>:844-857</c>), as arithmetic that
    /// can be executed offline.
    ///
    /// <para><b>Why the zombie needs a model of its own and the raider's does not fit.</b> Both families
    /// inherit <c>turnX</c>/<c>aiTTurn</c> from <c>Unit</c> (<c>Unit.as:300</c>, <c>:352</c>) and both
    /// consume them in their chase, but the <i>jump gate</i> between the two penalties is written
    /// differently:</para>
    /// <code>
    /// // UnitRaider.as:1391-1394 — refuse on ANY of four conditions, else jump
    /// if(isrnd(0.1) || turnY > 0 || celDY > 100 || !this.checkJump()) aiTTurn -= 10; else _loc2_ = 1;
    ///
    /// // UnitZombie.as:904-914 — a 3 % instant penalty, then a 50 % jump that ALSO needs headroom
    /// if(isrnd(0.03) || turnY > 0)                                 aiTTurn -= 10;
    /// else if(isrnd(0.5) &amp;&amp; this.checkJump())                       _loc2_ = 1;
    /// else                                                         aiTTurn -= 10;
    /// </code>
    /// <para>So a zombie presses into a wall for two or three ticks and then commits, where a raider
    /// gives up on the first refusal. Folding the two into one predicate would make one of them
    /// wrong, and <c>ArmedShooterStateMath.ShouldJumpAtWall</c> already exists for the raider's
    /// shape — this is the other one.</para>
    ///
    /// <para><b><c>turnY</c> is dead in this family.</b> The oracle writes it in exactly two places,
    /// both of them the <i>clear</i> (<c>turnX = turnY = 0</c>, <c>:921</c>) — no zombie code path ever
    /// sets it. It is therefore not a parameter here: a condition no input can falsify is a mutation
    /// survivor, not a guard.</para>
    /// </summary>
    public static class ZombieWallTurnMath
    {
        /// <summary>
        /// <c>aiTTurn</c>'s declared value — <c>Unit.as:352</c>, <c>internal var aiTTurn:int = 10</c>.
        /// The same literal the raider starts from, because both inherit the field rather than
        /// declaring one.
        /// </summary>
        public const int InitialPatienceTicks = 10;

        /// <summary>
        /// <c>aiTTurn -= 10</c> (<c>UnitZombie.as:906</c> and <c>:914</c>) — the price of a tick spent
        /// pressing into the wall without jumping. Two of them take the timer below zero and force the
        /// turn, which is what makes a blocked zombie go around rather than bounce in place.
        /// </summary>
        public const int TurnPenalty = 10;

        /// <summary>
        /// <c>isrnd(0.03)</c> (<c>:904</c>) — the instant-penalty arm. Rare on purpose: it exists so a
        /// zombie that cannot jump eventually stops trying even if the 50 % roll keeps passing.
        /// </summary>
        public const float InstantPenaltyChance = 0.03f;

        /// <summary><c>isrnd(0.5)</c> (<c>:907</c>) — the chance of trying a hop out of the corner.</summary>
        public const float JumpChance = 0.5f;

        /// <summary><c>Math.floor(Math.random() * 20) + 5</c> (<c>:919</c>) — 5..24 ticks of patience.</summary>
        public const int PatienceMinTicks = 5;

        /// <summary>The span of that roll; callers draw an int in <c>[0, PatienceRollRange)</c>.</summary>
        public const int PatienceRollRange = 20;

        /// <summary><c>aiNapr</c> is re-asserted at <c>aiTCh % 15 == 1</c> (<c>:846</c>).</summary>
        public const int DirectionLatchPeriodTicks = 15;

        /// <summary><c>isrnd(0.8)</c> (<c>:848</c>) — the latch only moves four times in five.</summary>
        public const float DirectionLatchChance = 0.8f;

        /// <summary>
        /// <c>celDX &gt; 100</c> / <c>celDX &lt; -100</c> (<c>:850-855</c>) — the latch refuses to move
        /// while the target is within a hundred pixels, which is what keeps a zombie from shivering
        /// left-right on top of the player.
        /// </summary>
        public const float DirectionLatchMinDistancePx = 100f;

        /// <summary>
        /// <c>aiTTurn = Math.floor(Math.random() * 20) + 5</c> — 5..24 ticks.
        /// </summary>
        /// <param name="roll">An int in <c>[0, <see cref="PatienceRollRange"/>)</c>.</param>
        public static int PatienceTicks(int roll)
        {
            // Hand-rolled rather than `Mathf.Clamp`: this file is linked into the offline wall, and
            // `UnityEngine` is an ECall surface there. A three-line clamp is cheaper than a dependency
            // that decides whether the fixture can run at all.
            if (roll < 0) roll = 0;
            if (roll > PatienceRollRange - 1) roll = PatienceRollRange - 1;

            return PatienceMinTicks + roll;
        }

        /// <summary>
        /// One tick of the <c>turnX</c> block: <c>--aiTTurn</c> plus the penalty, unless the tick spent
        /// it on a hop.
        ///
        /// <para><b>The jump is the <i>only</i> arm that costs one tick rather than eleven.</b> Both
        /// non-jump arms — the 3 % instant penalty and the fall-through after a refused jump — subtract
        /// ten as well, so "did I jump" is the whole state the timer needs from the branch above.</para>
        /// </summary>
        public static int Advance(int patienceTicks, bool tookJump)
        {
            int next = patienceTicks - 1;

            if (!tookJump) next -= TurnPenalty;

            return next;
        }

        /// <summary>
        /// <c>if(aiTTurn &lt; 0 &amp;&amp; stay)</c> (<c>:916</c>) — has the patience run out while the
        /// unit is still on the ground? A unit mid-air does not turn; it keeps its momentum.
        /// </summary>
        public static bool ShouldTurnAtWall(int patienceTicks, bool grounded)
        {
            return patienceTicks < 0 && grounded;
        }

        /// <summary>
        /// Whether this tick re-asserts the chase direction from the target's position —
        /// <c>if(aiTCh % 15 == 1) if(isrnd(0.8)) if(celDX &gt; 100) …</c> (<c>:844-857</c>).
        ///
        /// <para><b>The cadence is a phase test, not a timer.</b> <c>aiTCh</c> is a countdown re-armed
        /// to a random value whenever a state ends, so its phase is arbitrary — which is why the port
        /// drives this from the global tick index (the same substitution <c>UpdateJump</c> already makes
        /// for <c>aiTCh % 2 == 1</c>) instead of carrying a second counter that would have to be reset
        /// from the same three places the oracle resets <c>aiTCh</c>.</para>
        /// </summary>
        /// <param name="tickIndex">The brain's tick index.</param>
        /// <param name="roll"><c>isrnd</c>'s draw, in <c>[0,1)</c>.</param>
        /// <param name="deltaXPx"><c>celDX</c> — the signed distance to the goal, in pixels.</param>
        public static bool ShouldReassertDirection(int tickIndex, float roll, float deltaXPx)
        {
            if (tickIndex % DirectionLatchPeriodTicks != 1) return false;
            if (roll >= DirectionLatchChance) return false;

            float absDx = deltaXPx < 0f ? -deltaXPx : deltaXPx;
            return absDx > DirectionLatchMinDistancePx;
        }
    }
}
