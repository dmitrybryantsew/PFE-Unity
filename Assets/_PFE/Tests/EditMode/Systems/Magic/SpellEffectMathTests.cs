using NUnit.Framework;
using PFE.Systems.Effects;
using PFE.Systems.Magic;

namespace PFE.Tests.EditMode.Systems.Magic
{
    /// <summary>
    /// The arithmetic of the four late effects — <see cref="SpellEffectMath"/> — and the inhibitor's two
    /// rules (<see cref="InhibitorAuraMath"/>).
    ///
    /// <para><b>Why these live in a fixture rather than behind a live cast.</b> The effects themselves
    /// need a <c>UnitController</c>, a <c>RoomInstance</c> and a tile grid, none of which an EditMode
    /// fixture can build without a scene. Everything that is a <i>number</i> was therefore put in a
    /// pure class, and this is where the numbers are pinned. A live round-trip would not catch a wrong
    /// constant — both sides of the comparison would move together.</para>
    /// </summary>
    [TestFixture]
    public class SpellEffectMathTests
    {
        // ── sp_kdash (Spell.as:335-369) ───────────────────────────────────────────────────────────

        [Test]
        public void KdashSpeed_AtPowerOne_IsExactlyDam()
        {
            // `dam * (1 + (power - 1) * 0.5)` collapses at power 1. sp_kdash's dam is 20.
            Assert.AreEqual(20f, SpellEffectMath.KdashSpeed(20f, 1f), 0.0001f);
        }

        [Test]
        public void KdashSpeed_ScalesByHalfTheExcess_NotTheWholePower()
        {
            // power 3 -> 20 * (1 + 2*0.5) = 40, NOT 60. The half is the oracle's own.
            Assert.AreEqual(40f, SpellEffectMath.KdashSpeed(20f, 3f), 0.0001f);
            Assert.AreEqual(30f, SpellEffectMath.KdashSpeed(20f, 2f), 0.0001f);
        }

        [Test]
        public void KdashFrames_AtExactlyTheCrossingBoundary_KeepsTheInitial15()
        {
            // The guard is `speed > distance / 15`, so speed == distance/15 is NOT `>` and the frame
            // count stays at the initial 15. Pinned on the boundary because the exclusivity is the
            // whole reason the number 15 appears twice in the oracle and means different things.
            Assert.AreEqual(15, SpellEffectMath.KdashFrames(20f, 300f));
        }

        [Test]
        public void KdashFrames_Stretches_WhenTheDashWouldCrossInUnderFifteen()
        {
            // speed 21 over 300 px: 300/21 = 14.29 -> round 14 -> +1 = 15. Still 15, which is why a
            // fixture that only checked "fast dash -> 15" would not distinguish the two branches.
            Assert.AreEqual(15, SpellEffectMath.KdashFrames(21f, 300f));

            // speed 20 over 290 px: 14.5 -> round 15 -> +1 = 16. This is the only band that exceeds
            // the initial value: d/s must land in (13.5, 15) for the stretch to be visible.
            Assert.AreEqual(16, SpellEffectMath.KdashFrames(20f, 290f));
        }

        [Test]
        public void KdashFrames_NeverGoesBelowSeven()
        {
            // speed 1000 over 40 px: round(0.04) + 1 = 1, floored to 7.
            Assert.AreEqual(7, SpellEffectMath.KdashFrames(1000f, 40f));
        }

        [Test]
        public void KdashFrames_RoundsHalfAwayFromZero()
        {
            // 650/100 = 6.5 exactly -> round 7 -> +1 = 8. `Math.Round`'s default is banker's rounding
            // and would answer 6, giving 7 — and 7 is also the floor, so the two mistakes would look
            // alike. Hence an even quotient above the floor.
            Assert.AreEqual(8, SpellEffectMath.KdashFrames(100f, 650f));
        }

        [Test]
        public void KdashDropThrough_CoversAllButTheLastThreeFrames()
        {
            // `throu = … || this.kdash_t > 3` (`UnitPlayer.as:2640`): a strict `> 3`, so the window is
            // the dash minus its last three frames — those three are for landing on the shelf you just
            // dashed onto, which is why they must NOT drop through.
            Assert.AreEqual(12, SpellEffectMath.KdashDropThroughFrames(15));
            Assert.AreEqual(4, SpellEffectMath.KdashDropThroughFrames(7));
            Assert.AreEqual(1, SpellEffectMath.KdashDropThroughFrames(4));
        }

        [Test]
        public void KdashDropThrough_IsEmptyAtThreeFramesOrFewer()
        {
            // The boundary is the whole point of the strict compare: 3 is not > 3.
            Assert.AreEqual(0, SpellEffectMath.KdashDropThroughFrames(3));
            Assert.AreEqual(0, SpellEffectMath.KdashDropThroughFrames(1));
            Assert.AreEqual(0, SpellEffectMath.KdashDropThroughFrames(0),
                "and it must not go negative, which would arm an already-expired timer");
        }

        [Test]
        public void ClampIncrement_LeavesAShortVectorAlone()        {
            float x = 3f, y = 4f; // length 5
            SpellEffectMath.ClampIncrement(ref x, ref y, 10f);
            Assert.AreEqual(3f, x, 0.0001f);
            Assert.AreEqual(4f, y, 0.0001f);
        }

        [Test]
        public void ClampIncrement_ClampsTheLengthKeepingTheDirection()
        {
            float x = 30f, y = 40f; // length 50, clamped to 10 -> (6, 8)
            SpellEffectMath.ClampIncrement(ref x, ref y, 10f);
            Assert.AreEqual(6f, x, 0.0001f);
            Assert.AreEqual(8f, y, 0.0001f);
        }

        [Test]
        public void ClampIncrement_AtTheOrigin_IsANoOp()
        {
            // The oracle's guard is the squared test itself, so no branch ever divides by zero.
            float x = 0f, y = 0f;
            Assert.DoesNotThrow(() => SpellEffectMath.ClampIncrement(ref x, ref y, 10f));
            Assert.AreEqual(0f, x, 0.0001f);
            Assert.AreEqual(0f, y, 0.0001f);
        }

        [Test]
        public void ClampIncrement_WithANonPositiveSpeed_IsANoOp()
        {
            float x = 30f, y = 40f;
            SpellEffectMath.ClampIncrement(ref x, ref y, 0f);
            Assert.AreEqual(30f, x, 0.0001f, "speed 0 must not divide by zero");
        }

        // ── sp_mwall (Spell.as:299-308) ──────────────────────────────────────────────────────────

        [Test]
        public void MagicWallHp_IsHpTimesPower()
        {
            // sp_mwall's row is hp 200.
            Assert.AreEqual(300f, SpellEffectMath.MagicWallHp(200f, 1.5f), 0.0001f);
            Assert.AreEqual(200f, SpellEffectMath.MagicWallHp(200f, 1f), 0.0001f);
        }

        [Test]
        public void MagicWallDrop_IsSixtyPixels()
        {
            // `createUnit("mwall", cx, cy + 60, true)` — one and a half cells below the aim.
            Assert.AreEqual(60f, SpellEffectMath.MagicWallDropPixels, 0.0001f);
        }

        // ── sp_gwall (Spell.as:441-466) ──────────────────────────────────────────────────────────

        [Test]
        public void GhostWallTicks_IsDamTimesPowerRounded()
        {
            // sp_gwall's row is dam 10.
            Assert.AreEqual(10, SpellEffectMath.GhostWallTicks(10f, 1f));
            Assert.AreEqual(15, SpellEffectMath.GhostWallTicks(10f, 1.5f));
        }

        [Test]
        public void GhostWallTicks_RoundsHalfAwayFromZero()
        {
            // 5 * 0.5 = 2.5 exactly -> 3. Banker's rounding would answer 2, and this is the one input
            // on the path where the two rules disagree, so the value is chosen for that and not for
            // realism (no spell row has dam 5 at power 0.5).
            Assert.AreEqual(3, SpellEffectMath.GhostWallTicks(5f, 0.5f));
        }

        [Test]
        public void GhostWallRowOffsets_AreAboveThenCentreThenBelow_InPortRows()
        {
            // AS3 probes cy-40, cy, cy+40 with y DOWN, so the first probe is the tile ABOVE. The port's
            // rows run up from the floor, so "above" is +1. Pinned as a sequence, because the order is
            // what decides which probe wins `est` when more than one lands.
            CollectionAssert.AreEqual(new[] { 1, 0, -1 }, SpellEffectMath.GhostWallRowOffsets);
        }

        [Test]
        public void CanStampGhostWall_RefusesEachConditionOnItsOwn()
        {
            Assert.IsTrue(SpellEffectMath.CanStampGhostWall(false, false, false, false, false),
                "an empty cell may take a wall");

            Assert.IsFalse(SpellEffectMath.CanStampGhostWall(true, false, false, false, false),
                "phis > 0 — a solid tile, which includes an existing ghost wall");
            Assert.IsFalse(SpellEffectMath.CanStampGhostWall(false, true, false, false, false),
                "stair != 0 — a ladder is not a wall's cell");
            Assert.IsFalse(SpellEffectMath.CanStampGhostWall(false, false, true, false, false),
                "water != 0");
            Assert.IsFalse(SpellEffectMath.CanStampGhostWall(false, false, false, true, false),
                "door — the door owns its cells");
            Assert.IsFalse(SpellEffectMath.CanStampGhostWall(false, false, false, false, true),
                "a unit already stands there");
        }

        // ── sp_invulner (Spell.as:468-483) ───────────────────────────────────────────────────────

        [Test]
        public void BloodShieldPayable_IsInclusiveAtTheBoundary()
        {
            // `bloodHP <= dam * 3` refuses. sp_invulner's dam is 50, so the gate is 150.
            Assert.IsFalse(SpellEffectMath.BloodShieldPayable(150f, 50f), "exactly 3x is refused");
            Assert.IsFalse(SpellEffectMath.BloodShieldPayable(149f, 50f));
            Assert.IsTrue(SpellEffectMath.BloodShieldPayable(151f, 50f));
        }
    }

    /// <summary>
    /// The inhibitor's exclusion set and its two constants. <c>cast_slow</c> hands the effect to the
    /// <i>caster</i> (<c>Spell.as:420-426</c>), so what these pin is who a pulse reaches, not what it
    /// does to its owner.
    /// </summary>
    [TestFixture]
    public class InhibitorAuraMathTests
    {
        [Test]
        public void ShouldSlow_AcceptsAnEnemyInsideTheRadius()
        {
            Assert.IsTrue(InhibitorAuraMath.ShouldSlow(
                sameRoom: true, isSelf: false, alive: true, otherFaction: true,
                eligible: true, squaredDistance: 100f, radius: 200f));
        }

        [Test]
        public void ShouldSlow_RejectsEachConditionOnItsOwn()
        {
            // One argument broken at a time, so a mutation that drops a single clause cannot hide
            // behind another clause already being false.
            Assert.IsFalse(InhibitorAuraMath.ShouldSlow(false, false, true, true, true, 100f, 200f),
                "another room");
            Assert.IsFalse(InhibitorAuraMath.ShouldSlow(true, true, true, true, true, 100f, 200f),
                "the caster itself — `u != this`");
            Assert.IsFalse(InhibitorAuraMath.ShouldSlow(true, false, false, true, true, 100f, 200f),
                "a corpse — `sost != 4`");
            Assert.IsFalse(InhibitorAuraMath.ShouldSlow(true, false, true, false, true, 100f, 200f),
                "same faction — an ALLY is skipped, so this is an enemy-only aura");
            Assert.IsFalse(InhibitorAuraMath.ShouldSlow(true, false, true, true, false, 100f, 200f),
                "disabled/trigDis");
        }

        [Test]
        public void ShouldSlow_IsStrictAtTheRadius()
        {
            // `u.rasst2 < val * val` — a unit at exactly val is NOT slowed.
            Assert.IsTrue(InhibitorAuraMath.ShouldSlow(true, false, true, true, true, 39999f, 200f));
            Assert.IsFalse(InhibitorAuraMath.ShouldSlow(true, false, true, true, true, 40000f, 200f),
                "exactly val^2 is outside");
        }

        [Test]
        public void ShouldSlow_WithNoRadius_SlowsNobody()
        {
            // A spell row with no `rad` gives val 0; `d^2 < 0` is false anyway, but a NaN radius must
            // not slip through the comparison.
            Assert.IsFalse(InhibitorAuraMath.ShouldSlow(true, false, true, true, true, 0f, 0f));
            Assert.IsFalse(InhibitorAuraMath.ShouldSlow(true, false, true, true, true, 0f, float.NaN));
        }

        [Test]
        public void SlowFrames_IsForty_AndLongerThanThePulseInterval()
        {
            // 40 frames of slow, re-armed every 30 frames by `secEffect`. If the slow were shorter than
            // the pulse the slowdown would visibly stutter, so the relationship is part of the value.
            Assert.AreEqual(40, InhibitorAuraMath.SlowFrames);
            Assert.Greater(InhibitorAuraMath.SlowFrames, 30, "must outlast one pulse interval");
        }

        [Test]
        public void SlowMultiplier_IsThreeQuarters()
        {
            Assert.AreEqual(0.75f, InhibitorAuraMath.SlowMultiplier, 0.0001f);
        }

        [Test]
        public void Decay_StopsAtZero()
        {
            Assert.AreEqual(39, InhibitorAuraMath.Decay(40));
            Assert.AreEqual(0, InhibitorAuraMath.Decay(1));
            Assert.AreEqual(0, InhibitorAuraMath.Decay(0), "never negative");
        }
    }
}
