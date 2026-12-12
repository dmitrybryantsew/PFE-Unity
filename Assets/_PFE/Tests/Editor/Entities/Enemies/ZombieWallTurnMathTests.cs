using System;
using NUnit.Framework;
using PFE.Entities.Enemies.Archetypes;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Entities.Enemies
{
    /// <summary>
    /// The zombie's wall reaction — <c>UnitZombie.as:901-921</c> (the <c>turnX</c> block) and
    /// <c>:844-857</c> (the <c>aiNapr</c> direction latch).
    ///
    /// <para><b>The report this closes.</b> "Ghouls get stuck in a wall and stay; they only change
    /// direction after damaging the player who walks into them." Two causes, both ported here: the
    /// archetype's <c>HandleLedgeAhead</c> override implemented only the overhang and returned before
    /// the base's wall branch, so a zombie whose facing ran into geometry pushed at it for ever; and
    /// the base chase re-derived its direction from the live delta every tick, so any turn that did
    /// happen was undone on the next one. The player's contact was the only thing left that could flip
    /// the sign.</para>
    ///
    /// <para><b>Why the arithmetic is separate from the brain.</b> <c>ZombieBrain</c> needs a
    /// <c>GameObject</c>, a room and a motor; a fixture that touches one dies with
    /// <c>SecurityException: ECall</c> before its first assertion. <c>ZombieWallTurnWiringLintTests</c>
    /// pins that the brain still calls in here.</para>
    /// </summary>
    [TestFixture]
    public sealed class ZombieWallTurnMathTests
    {
        /// <summary>
        /// <c>aiTTurn</c>'s declared value (<c>Unit.as:352</c>) — <b>10</b>. Two non-jumping ticks take it
        /// to -12 and force the turn, which is the whole pacing of the reaction.
        /// </summary>
        [Test]
        public void ThePatienceStartsAtTen()
        {
            Assert.AreEqual(10, ZombieWallTurnMath.InitialPatienceTicks,
                "Unit.as:352 — `internal var aiTTurn:int = 10`. A different start changes how many " +
                "ticks a blocked zombie grinds before it goes around, which is exactly what was reported.");
        }

        /// <summary>
        /// <c>aiTTurn = Math.floor(Math.random() * 20) + 5</c> — 5..24 ticks.
        /// </summary>
        [Test]
        public void ThePatienceRollSpansFiveToTwentyFour()
        {
            Assert.AreEqual(5, ZombieWallTurnMath.PatienceTicks(0));
            Assert.AreEqual(24, ZombieWallTurnMath.PatienceTicks(19),
                "The roll's top is 19 (Math.random() is exclusive of 1), giving 24.");

            Assert.AreEqual(5, ZombieWallTurnMath.PatienceTicks(-3),
                "A caller that hands in a negative roll must not shorten the patience below the oracle's floor.");
            Assert.AreEqual(24, ZombieWallTurnMath.PatienceTicks(999),
                "…and an out-of-range roll must not exceed the ceiling.");
        }

        /// <summary>
        /// <c>--aiTTurn</c> then <c>aiTTurn -= 10</c> on <b>both</b> non-jump arms, and <i>only</i> the
        /// decrement on a jump.
        ///
        /// <para>The asymmetry is the oracle's (<c>UnitZombie.as:904-914</c>): the 3 % instant penalty and
        /// the fall-through after a refused jump are the same arm written twice, so "did it jump" is the
        /// whole state the timer needs.</para>
        /// </summary>
        [Test]
        public void AJumpCostsOneTick_AnythingElseCostsEleven()
        {
            Assert.AreEqual(9, ZombieWallTurnMath.Advance(10, tookJump: true),
                "A hop buys the zombie a tick of patience, not eleven — otherwise a unit with headroom " +
                "would never commit to the turn and would bounce in place.");

            Assert.AreEqual(-1, ZombieWallTurnMath.Advance(10, tookJump: false),
                "Two refused ticks (10 -> -1) take the timer below zero, which is what forces the turn.");

            Assert.AreEqual(-11, ZombieWallTurnMath.Advance(0, tookJump: false),
                "The penalty is 10 on top of the decrement, not instead of it.");
        }

        /// <summary>
        /// <c>if(aiTTurn &lt; 0 &amp;&amp; stay)</c> — strictly below zero, and only on the ground.
        /// </summary>
        [Test]
        public void TheTurnCommitsOnlyBelowZeroAndOnTheGround()
        {
            Assert.IsFalse(ZombieWallTurnMath.ShouldTurnAtWall(0, true),
                "`aiTTurn < 0`, not `<= 0`: at exactly zero the oracle keeps pressing.");

            Assert.IsTrue(ZombieWallTurnMath.ShouldTurnAtWall(-1, true));

            Assert.IsFalse(ZombieWallTurnMath.ShouldTurnAtWall(-1, false),
                "`stay` — a unit mid-air keeps its momentum rather than turning in the air.");
        }

        /// <summary>
        /// The <c>aiNapr</c> latch: <c>aiTCh % 15 == 1</c> <b>and</b> <c>isrnd(0.8)</c> <b>and</b>
        /// <c>|celDX| &gt; 100</c>. Each of the three, on its own, is what stops the direction from being
        /// a per-tick derivation.
        /// </summary>
        [Test]
        public void TheDirectionLatchNeedsThePhaseTheRollAndTheDistance()
        {
            Assert.IsTrue(ZombieWallTurnMath.ShouldReassertDirection(1, 0.5f, 150f),
                "Tick 1 satisfies `aiTCh % 15 == 1`, the roll passes, and the target is 150 px away.");

            Assert.IsFalse(ZombieWallTurnMath.ShouldReassertDirection(2, 0.5f, 150f),
                "Wrong phase. Without the cadence a committed turn is undone on the very next tick — the " +
                "original symptom.");

            Assert.IsTrue(ZombieWallTurnMath.ShouldReassertDirection(16, 0.5f, 150f),
                "16 % 15 == 1, so the phase recurs every fifteen ticks — one tick per 15, not one per tick.");

            Assert.IsFalse(ZombieWallTurnMath.ShouldReassertDirection(17, 0.5f, 150f),
                "…and the tick after it is off-phase again.");

            Assert.IsFalse(ZombieWallTurnMath.ShouldReassertDirection(1, 0.8f, 150f),
                "`isrnd(0.8)` is exclusive at 0.8: the latch must NOT move on that roll.");

            Assert.IsTrue(ZombieWallTurnMath.ShouldReassertDirection(1, 0.79f, 150f));

            Assert.IsFalse(ZombieWallTurnMath.ShouldReassertDirection(1, 0.5f, 100f),
                "`celDX > 100` is strict — at exactly 100 the dead band still holds, which is what stops " +
                "a zombie standing on the player from shivering left and right.");

            Assert.IsTrue(ZombieWallTurnMath.ShouldReassertDirection(1, 0.5f, -101f),
                "The band is symmetric: `celDX < -100` is the same test on the other side.");
        }

        /// <summary>
        /// Pinned as literals, because every one of them is a number a "tidy" refactor can move without
        /// any other fixture noticing.
        /// </summary>
        [Test]
        public void TheOracleLiteralsArePinned()
        {
            Assert.AreEqual(0.03f, ZombieWallTurnMath.InstantPenaltyChance, 1e-6f,
                "UnitZombie.as:904 — `isrnd(0.03)`. The raider's is 0.1; using that here makes a zombie " +
                "give up on the first tick instead of the third.");

            Assert.AreEqual(0.5f, ZombieWallTurnMath.JumpChance, 1e-6f, "UnitZombie.as:907 — `isrnd(0.5)`.");

            Assert.AreEqual(15, ZombieWallTurnMath.DirectionLatchPeriodTicks, "UnitZombie.as:846.");
            Assert.AreEqual(0.8f, ZombieWallTurnMath.DirectionLatchChance, 1e-6f, "UnitZombie.as:848.");
            Assert.AreEqual(100f, ZombieWallTurnMath.DirectionLatchMinDistancePx, 1e-6f, "UnitZombie.as:850.");
            Assert.AreEqual(10, ZombieWallTurnMath.TurnPenalty, "UnitZombie.as:906 / :914.");
        }
    }

    /// <summary>
    /// The wiring: the brain must reach the wall arm at all, and the base chase must move on the facing
    /// it is left with.
    /// </summary>
    [TestFixture]
    public sealed class ZombieWallTurnWiringLintTests
    {
        private const string ZombiePath = "Entities/Enemies/Archetypes/ZombieBrain.cs";
        private const string BasePath   = "Entities/Enemies/Core/EnemyBrain.cs";

        /// <summary>
        /// The patrol arm must react to a wall, not only to a lip. This is the branch the override
        /// dropped: the base has it, and a zombie that overrides the hook without re-adding it pushes at
        /// geometry for ever.
        /// </summary>
        [Test]
        public void ThePatrolArmStillTurnsAtAWall()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(ZombiePath), "private void HandlePatrolLedge(int facing)");

            Assert.That(body, Does.Contain("_motor.State.WallRight"),
                "The patrol must read the motor's wall flags — that is the port's stand-in for AS3's " +
                "`turnX`, set by the physics pass (Unit.as:2149/:2226) and consumed by the patrol " +
                "(UnitZombie.as:830-835).");

            Assert.That(body, Does.Contain("TurnAroundAtLip(facing)"),
                "The wall arm commits the same turn the lip arm does.");
        }

        /// <summary>
        /// The chase arm must run the oracle's whole ladder: the patience timer, the commit, and the
        /// jump that is <i>not</i> charged the penalty.
        /// </summary>
        [Test]
        public void TheChaseArmRunsThePatienceLadder()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(ZombiePath), "private void HandleChaseWall(int facing)");

            Assert.That(body, Does.Contain("_motor.State.WallLeft"),
                "`turnX` comes from the motor's per-step wall flag on the chase path too.");

            Assert.That(body, Does.Contain("ZombieWallTurnMath.Advance("),
                "The timer must be advanced by the shared rule, not by an inline `-= 10` that could " +
                "disagree with the fixture.");

            Assert.That(body, Does.Contain("ZombieWallTurnMath.ShouldTurnAtWall("),
                "The commit is gated on `aiTTurn < 0 && stay`.");

            Assert.That(body, Does.Contain("HasJumpHeadroom()"),
                "`checkJump()` gates the hop — a zombie with no headroom must take the penalty instead.");
        }

        /// <summary>
        /// The chase direction must come from the latch, not from the live delta. A per-tick
        /// re-derivation is what made every turn pointless.
        /// </summary>
        [Test]
        public void TheChaseDirectionIsLatched()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(ZombiePath),
                "protected override int ResolveChaseDirection(float deltaXPx, int tickIndex)");

            Assert.That(body, Does.Contain("ZombieWallTurnMath.ShouldReassertDirection("),
                "`aiNapr` may only be re-asserted on the oracle's cadence.");

            Assert.That(body, Does.Contain("_chaseDirection"),
                "The latch must be a field on the brain; a local would be re-derived every tick.");
        }

        /// <summary>
        /// The base chase must resolve its direction through the seam and then move on the
        /// <b>facing</b> the hook left behind — otherwise a turn committed inside
        /// <c>HandleLedgeAhead</c> is one tick late at best, and invisible at worst.
        /// </summary>
        [Test]
        public void TheBaseChaseMovesOnTheFacingTheHookLeft()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(BasePath), "protected virtual void TickCombatChase(int tickIndex)");

            Assert.That(body, Does.Contain("ResolveChaseDirection(diffX, tickIndex)"),
                "The base must ask the seam, or no archetype can latch its direction.");

            int hook  = body.IndexOf("HandleLedgeAhead(tickIndex)", StringComparison.Ordinal);
            int move  = body.IndexOf("MoveHorizontal(_blackboard.FacingDirection * _chaseSpeed)", StringComparison.Ordinal);

            Assert.GreaterOrEqual(hook, 0, "The chase no longer calls the ledge hook; this lint is stale.");
            Assert.GreaterOrEqual(move, 0,
                "The chase must move on the blackboard facing. `MoveHorizontal(chaseDir * …)` used the " +
                "value captured BEFORE the hook, so a turn performed there could not take effect.");
            Assert.Less(hook, move, "The hook runs before the move — that ordering is the oracle's.");
        }
    }

    /// <summary>
    /// <c>Projectile.SimTick</c> must park the round at the art's leading edge on <b>both</b> impact
    /// paths. The collision was never wrong; only the drawn centre was.
    /// </summary>
    [TestFixture]
    public sealed class ProjectileImpactParkWiringLintTests
    {
        private const string Path = "Entities/Weapons/Projectile.cs";

        [Test]
        public void BothImpactPathsParkTheArt()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(Path), "public void SimTick(int tickIndex)");

            Assert.That(body, Does.Contain("ParkAtContactPx(contactPx)"),
                "The tile-impact path must park the round, or half the tracer stays inside the wall.");

            Assert.That(body, Does.Contain("ParkAtContactPx(unitHitPx)"),
                "AS3's bullet stops on a unit's box edge exactly as on a wall face; the same overhang is " +
                "visible there.");

            Assert.That(body, Does.Not.Contain("= contactPx * TileQueryConstants.PixelToUnit"),
                "The un-parked assignment is the defect: it puts the round's CENTRE on the wall face.");
        }
    }
}
