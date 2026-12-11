using NUnit.Framework;
using PFE.Sim.Physics;

namespace PFE.Tests.EditMode.Systems.Physics
{
    /// <summary>
    /// Pins <see cref="HeavyWeaponSpeedMath"/> against AS3 <c>UnitPlayer.as:2488-2490</c>:
    /// <code>
    /// if(maxSpeed &gt; walkSpeed &amp;&amp; currentWeapon &amp;&amp; currentWeapon.massa &gt;= 0.1
    ///    &amp;&amp; this.pers.bigGunsSlow &gt; 0)
    /// {
    ///    maxSpeed *= 1 - currentWeapon.massa * this.pers.bigGunsSlow;
    /// }
    /// </code>
    ///
    /// <para><b>The bug being guarded.</b> <c>bigGunsSlow</c> is written by the <c>bigsize</c> perk
    /// (<c>&lt;sk id='bigGunsSlow' v0='1' v1='0'/&gt;</c>) and by nothing else, and <b>no consumer read
    /// it</b>. The perk was purchasable and completely inert: a heavy weapon slowed a
    /// <c>bigsize</c> player down exactly as much as anyone else. Same failure class as
    /// <c>impl_regen</c>'s dead <c>regenFew</c> — a field with a writer and no reader.</para>
    ///
    /// <para><b>Why every assertion here sits on a boundary.</b> Three of the oracle's four conditions
    /// are comparisons, and a mutant that loosens any one of them (<c>&gt;</c> → <c>&gt;=</c>,
    /// <c>&gt;=</c> → <c>&gt;</c>, <c>&gt;</c> → <c>&gt;=</c>) behaves <i>identically</i> for every value
    /// in the middle of the range. A test that only checks "a heavy gun at 10 slows you" passes under
    /// all three mutants. The only thing that catches them is a value placed exactly <i>on</i> the
    /// comparison — which is what <see cref="ExactlyAtWalkSpeedIsNotPenalised"/>,
    /// <see cref="ExactlyAtTheMinimumMassIsPenalised"/> and <see cref="AZeroBigGunsSlowIsNotPenalised"/>
    /// do, each with a neighbour on the other side so the pair cannot both pass by accident.</para>
    /// </summary>
    public class HeavyWeaponSpeedMathTests
    {
        /// <summary>A run speed and the walk speed it is compared against.</summary>
        private const float RunSpeed = 200f;
        private const float WalkSpeed = 100f;

        /// <summary>
        /// <c>&lt;phis massa='15'&gt;</c> — the port divides by 50 (<c>Weapon.as:715-721</c>), so a
        /// heavy weapon's <c>massa</c> is <c>0.3</c>. 15 is the value <c>minigun</c>-class rows author.
        /// </summary>
        private const float HeavyMass = 0.3f;

        /// <summary>
        /// The perk's off state. <c>bigsize</c>'s <c>v1='0'</c> is exactly this, so every "the perk
        /// works" assertion below multiplies by it.
        /// </summary>
        private const float BigGunsSlowOff = 0f;

        /// <summary>The default <c>Pers.bigGunsSlow</c> — full penalty (<c>v0='1'</c>).</summary>
        private const float BigGunsSlowOn = 1f;

        /// <summary>
        /// The arithmetic, with no perk: <c>200 * (1 - 0.3 * 1)</c> = 140. Written as a literal rather
        /// than recomputed, so a changed formula cannot silently agree with itself.
        /// </summary>
        [Test]
        public void AHeavyWeaponSlowsARunByItsMass()
        {
            Assert.AreEqual(140f,
                HeavyWeaponSpeedMath.Apply(RunSpeed, WalkSpeed, HeavyMass, BigGunsSlowOn), 1e-4f);
        }

        /// <summary>
        /// The perk's whole payload: <c>bigsize</c> sets <c>bigGunsSlow</c> to 0, and the penalty
        /// disappears. This is the assertion the dead-field bug would have failed — before the
        /// consumer existed, both sides of this test were 200.
        /// </summary>
        [Test]
        public void TheBigSizePerkRemovesThePenalty()
        {
            Assert.AreEqual(200f,
                HeavyWeaponSpeedMath.Apply(RunSpeed, WalkSpeed, HeavyMass, BigGunsSlowOff), 1e-4f);

            // The paired control: the same call with the perk's value off. Without it, a rule that
            // simply never penalised anything would pass the assertion above.
            Assert.AreEqual(140f,
                HeavyWeaponSpeedMath.Apply(RunSpeed, WalkSpeed, HeavyMass, BigGunsSlowOn), 1e-4f);
        }

        /// <summary>
        /// <c>maxSpeed &gt; walkSpeed</c> is <b>strict</b>. At exactly walk speed the heavy gun costs
        /// nothing, which is why a player carrying a minigun can still walk at normal pace. A mutant
        /// that relaxed this to <c>&gt;=</c> would penalise the walk — visible only here.
        /// </summary>
        /// <remarks>
        /// One unit above the boundary and the penalty applies — and because the multiply is on the
        /// <i>whole</i> speed, 101 becomes 70.7, i.e. <b>below</b> the walk speed it just left. That
        /// discontinuity is the oracle's, not the port's: <c>maxSpeed *= 1 - massa * bigGunsSlow</c>
        /// has no floor at <c>walkSpeed</c>. Pinned so a future "smooth this out" edit is a deliberate
        /// choice rather than a silent divergence.
        /// </remarks>
        [Test]
        public void ExactlyAtWalkSpeedIsNotPenalised()
        {
            Assert.AreEqual(WalkSpeed,
                HeavyWeaponSpeedMath.Apply(WalkSpeed, WalkSpeed, HeavyMass, BigGunsSlowOn), 1e-4f);

            // The other side of the same comparison, so the pair pins the operator rather than the
            // branch. 101 * (1 - 0.3) = 70.7.
            Assert.AreEqual(70.7f,
                HeavyWeaponSpeedMath.Apply(WalkSpeed + 1f, WalkSpeed, HeavyMass, BigGunsSlowOn), 1e-4f);
        }

        /// <summary>
        /// <c>massa &gt;= 0.1</c> is <b>inclusive</b>: a weapon at exactly <c>0.1</c> (an authored
        /// <c>&lt;phis massa='5'&gt;</c>) IS penalised. A mutant that tightened this to <c>&gt;</c>
        /// would silently exempt every weapon in the 5..9 mass band, and no mid-range test would see it.
        /// </summary>
        [Test]
        public void ExactlyAtTheMinimumMassIsPenalised()
        {
            Assert.AreEqual(180f,
                HeavyWeaponSpeedMath.Apply(RunSpeed, WalkSpeed, 0.1f, BigGunsSlowOn), 1e-4f);

            // Just below the gate: free. The pair pins the inclusive comparison.
            Assert.AreEqual(200f,
                HeavyWeaponSpeedMath.Apply(RunSpeed, WalkSpeed, 0.09f, BigGunsSlowOn), 1e-4f);
        }

        /// <summary>
        /// A weapon that authored no <c>massa</c> reads 0 and never reaches the gate. Every one of the
        /// 44 rows that author <c>drot</c> also author <c>massa</c>, but the melee and thrown rows do
        /// not, and they must not be slowed.
        /// </summary>
        [Test]
        public void AMasslessWeaponIsFree()
        {
            Assert.AreEqual(200f,
                HeavyWeaponSpeedMath.Apply(RunSpeed, WalkSpeed, 0f, BigGunsSlowOn), 1e-4f);
        }

        /// <summary>
        /// <c>bigGunsSlow &gt; 0</c> is strict, so the guard and the multiply agree at the boundary:
        /// at 0 the multiply would also be a no-op (<c>1 - 0</c>), which is exactly why a mutant that
        /// deletes the guard is <i>equivalent</i> — and why the value that matters is the one just
        /// above it, where the penalty is real.
        /// </summary>
        [Test]
        public void AZeroBigGunsSlowIsNotPenalised()
        {
            Assert.AreEqual(200f,
                HeavyWeaponSpeedMath.Apply(RunSpeed, WalkSpeed, HeavyMass, 0f), 1e-4f);

            // 0.5 is the perk's value at rank 1 of a two-rank row, if one ever ships — the multiply is
            // linear in bigGunsSlow, so half the perk is half the penalty.
            Assert.AreEqual(170f,
                HeavyWeaponSpeedMath.Apply(RunSpeed, WalkSpeed, HeavyMass, 0.5f), 1e-4f);
        }

        /// <summary>
        /// A negative <c>bigGunsSlow</c> cannot come from the shipped data, but the oracle's guard
        /// would skip it and the port must too: a negative value in the multiply would <i>speed the
        /// player up</i>, which is the one direction a movement rule must never fail in.
        /// </summary>
        [Test]
        public void ANegativeBigGunsSlowCannotSpeedThePlayerUp()
        {
            Assert.AreEqual(200f,
                HeavyWeaponSpeedMath.Apply(RunSpeed, WalkSpeed, HeavyMass, -1f), 1e-4f);
        }

        /// <summary>
        /// A crouch or swim speed below walk speed is left alone even with the heaviest gun — the
        /// ladder has already decided, and the penalty is a <i>running</i> penalty.
        /// </summary>
        [Test]
        public void ASpeedBelowWalkSpeedIsLeftAlone()
        {
            Assert.AreEqual(40f,
                HeavyWeaponSpeedMath.Apply(40f, WalkSpeed, HeavyMass, BigGunsSlowOn), 1e-4f);
        }
    }
}
