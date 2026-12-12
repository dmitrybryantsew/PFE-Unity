using NUnit.Framework;
using PFE.Sim.RPG;

namespace PFE.Tests.EditMode.Systems.RPG
{
    /// <summary>
    /// Pins <see cref="BreathRules.Step"/> against AS3 <c>UnitPlayer.control()</c>'s <c>isPlav</c>
    /// block, <c>UnitPlayer.as:1362-1389</c>:
    /// <code>
    /// if(isPlav)
    /// {
    ///    isFly = false;
    ///    if(this.h2o &gt; 0) this.h2o -= this.pers.h2oPlav;
    ///    else this.damage(maxhp / 500, D_INSIDE, null, true);
    /// }
    /// else if(this.h2o &lt; 1000)
    /// {
    ///    this.h2o += 10;
    ///    if(this.h2o &gt; 1000) this.h2o = 1000;
    /// }
    /// </code>
    ///
    /// <para><b>The bug being guarded.</b> <c>potion_swim</c> is three stats
    /// (<c>AllData.as:6174-6178</c>), and the port read none of them: there was no <c>h2o</c> meter at
    /// all, <c>h2oPlav</c> was written into a field nothing consulted, <c>ddyPlav</c> had no
    /// <c>case</c> in <c>ApplyNamedStat</c> so the write was dropped with a warning, and
    /// <c>speedPlavMult</c> reached no locomotion line. So the potion was not merely weak — it did
    /// nothing whatsoever. This fixture pins the meter half; the two multipliers are pinned by the
    /// locomotion's own value-level checks.</para>
    /// </summary>
    public class BreathRulesTests
    {
        /// <summary><c>maxhp</c> of a mid-game littlepip, chosen so <c>maxhp / 500</c> is exact.</summary>
        private const float MaxHp = 500f;

        /// <summary>The drowning wound for <see cref="MaxHp"/>: 500 / 500 = 1 hp per frame.</summary>
        private const float Wound = 1f;

        /// <summary>
        /// The drain rate. <c>h2oPlav</c> is 1 by default (<c>Pers.as:909</c>), so a full lung lasts
        /// exactly <c>MaxBreath</c> frames — 1000 at 30 Hz is 33.3 s, which is the number the potion's
        /// 300-second duration is meant to remove.
        /// </summary>
        [Test]
        public void SubmergedFrameDrainsExactlyH2oPlav()
        {
            float next = BreathRules.Step(BreathRules.MaxBreath, true, 1f, MaxHp, out float damage);

            Assert.AreEqual(BreathRules.MaxBreath - 1f, next, 1e-5f);
            Assert.AreEqual(0f, damage, "A frame with air left does no damage.");
        }

        /// <summary>
        /// <c>potion_swim</c>'s whole payload: <c>h2oPlav ×0</c> means the lung never moves, so the
        /// drowning branch can never be reached. This is the assertion that fails if someone
        /// "optimises" the multiply into a subtraction or clamps the drain at a floor.
        /// </summary>
        [Test]
        public void PotionSwimNeverDrains()
        {
            float breath = BreathRules.MaxBreath;
            for (int i = 0; i < 5000; i++)
            {
                breath = BreathRules.Step(breath, true, 0f, MaxHp, out float damage);
                Assert.AreEqual(0f, damage, "h2oPlav = 0 must never drown.");
            }

            Assert.AreEqual(BreathRules.MaxBreath, breath, 1e-5f);
        }

        /// <summary>
        /// At zero the oracle stops decrementing and starts damaging — <b>every frame</b>, not once.
        /// <c>maxhp / 500</c> is <b>0.2 %</b> of a 500 hp bar per frame (1 hp), i.e. 6 % per second at
        /// 30 Hz — so a full-lung player drowns in about 17 seconds, and a wounded one much sooner.
        /// </summary>
        [Test]
        public void EmptyLungDrownsEveryFrame()
        {
            float breath = BreathRules.Step(0f, true, 1f, MaxHp, out float damage);
            Assert.AreEqual(0f, breath, "The meter does not go below zero on the drowning branch.");
            Assert.AreEqual(Wound, damage, 1e-5f);

            // And it keeps doing it, frame after frame — a one-shot would let a player sit at the
            // bottom of a lake at 0 hp.
            float again = BreathRules.Step(breath, true, 1f, MaxHp, out float second);
            Assert.AreEqual(0f, again, 1e-5f);
            Assert.AreEqual(Wound, second, 1e-5f);

            // The divisor is the thing to pin: 500/500 = 1 hp per frame, which is 1/500 of the bar.
            // Writing this as 0.02 would be the 2 %-per-frame reading, which is ten times the
            // oracle's wound and would drown a player in under two seconds.
            Assert.AreEqual(0.002f, Wound / MaxHp, 1e-6f, "maxhp / 500 is 0.2 % of the bar per frame.");
            Assert.AreEqual(6f, Wound / MaxHp * 30f * 100f, 1e-4f, "…which is 6 % per second at 30 Hz.");
        }

        /// <summary>
        /// A nearly empty lung goes <b>negative</b> on the last submerged frame rather than clamping
        /// to zero, because AS3 does <c>h2o -= h2oPlav</c> unconditionally inside <c>h2o &gt; 0</c>.
        /// The next frame is then the drowning one. Clamping here would drown the player a frame
        /// early at every crossing.
        /// </summary>
        [Test]
        public void LastSubmergedFrameMayGoNegative()
        {
            float next = BreathRules.Step(0.5f, true, 1f, MaxHp, out float damage);

            Assert.AreEqual(-0.5f, next, 1e-5f);
            Assert.AreEqual(0f, damage, "The frame that empties the lung is not the frame that wounds.");
        }

        /// <summary>
        /// Surfaced, the lung refills by exactly 10 per frame and stops at the ceiling. The clamp is
        /// the oracle's own (<c>:1385-1388</c>), not a tidiness.
        /// </summary>
        [Test]
        public void SurfacedRefillsTenPerFrameAndClamps()
        {
            Assert.AreEqual(10f, BreathRules.Step(0f, false, 1f, MaxHp, out float d1), 1e-5f);
            Assert.AreEqual(0f, d1);

            Assert.AreEqual(BreathRules.MaxBreath,
                BreathRules.Step(BreathRules.MaxBreath - 4f, false, 1f, MaxHp, out float d2), 1e-5f);
            Assert.AreEqual(0f, d2);

            // `else if(this.h2o < 1000)` — a full lung is untouched, not topped up past the ceiling.
            Assert.AreEqual(BreathRules.MaxBreath,
                BreathRules.Step(BreathRules.MaxBreath, false, 1f, MaxHp, out float d3), 1e-5f);
            Assert.AreEqual(0f, d3);
        }

        /// <summary>
        /// The submerged test is <c>isPlav</c> — the 75 % sample — and nothing else. A player bobbing
        /// at the surface (<c>inWater</c> but not <c>isPlav</c>) must be refilling, which is the whole
        /// reason <c>checkWater</c> samples two depths (<c>Unit.as:2632-2656</c>).
        /// </summary>
        [Test]
        public void OnlyTheDeepSampleDrains()
        {
            // Not submerged: refill, even though the caller might think "in water".
            Assert.AreEqual(20f, BreathRules.Step(10f, false, 1f, MaxHp, out float shallow), 1e-5f);
            Assert.AreEqual(0f, shallow);

            // Submerged: drain.
            Assert.AreEqual(9f, BreathRules.Step(10f, true, 1f, MaxHp, out float deep), 1e-5f);
            Assert.AreEqual(0f, deep);
        }

        /// <summary>
        /// Water cancels flight (<c>UnitPlayer.as:1364</c>, <c>isFly = false</c> on the first line of
        /// the submerged branch). Pinned here because the predicate is the only place the pairing is
        /// written down — a <c>potion_fly</c> drinker who enters deep water loses the flight.
        /// </summary>
        [Test]
        public void WaterCancelsFlight()
        {
            Assert.IsTrue(BreathRules.CancelsFlight(true));
            Assert.IsFalse(BreathRules.CancelsFlight(false));
        }

        /// <summary>
        /// The HUD fraction clamps at both ends: a drowning lung is negative and a bar cannot draw a
        /// negative width, while the refill overshoot is already clamped in <see cref="BreathRules.Step"/>.
        /// </summary>
        [Test]
        public void FractionIsClamped()
        {
            Assert.AreEqual(0f, BreathRules.Fraction(-40f), 1e-5f);
            Assert.AreEqual(1f, BreathRules.Fraction(BreathRules.MaxBreath + 40f), 1e-5f);
            Assert.AreEqual(0.5f, BreathRules.Fraction(BreathRules.MaxBreath * 0.5f), 1e-5f);
        }
    }
}
