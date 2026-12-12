using NUnit.Framework;
using PFE.Systems.Map;

namespace PFE.Tests.EditMode.Sim.Map
{
    /// <summary>
    /// Pins AS3's electric floor — the field fold (<c>Location.electroCheck</c>,
    /// <c>Location.as:2887-2898</c>) and the shock gate (<c>UnitPlayer.as:1553-1570</c>).
    ///
    /// <para><b>Why pure.</b> The fold is a maximum over a handful of numbers and the gate is four
    /// booleans; the rest of the feature is a player standing on a metal tile. A fixture that built one
    /// would throw <c>SecurityException</c> offline, which is why the <c>electro</c> room's hazard could
    /// be absent with every existing test green.</para>
    /// </summary>
    [TestFixture]
    public sealed class ElectroFieldRuleTests
    {
        /// <summary>
        /// A <b>closed</b> plate contributes its own charge; an <b>open</b> one contributes nothing.
        ///
        /// <para><b>This is the polarity that gets inverted.</b> <c>!_loc1_.inter.open</c> means the
        /// floor is live while the panel is <i>shut</i> — so pressing a panel is what turns the room
        /// off, and the port's <c>ElectroCheck</c> banner prints <c>electroOff</c> when the field reads
        /// zero. A port that read <c>open</c> instead of <c>!open</c> would make the <c>electro</c> room
        /// lethal exactly after you solved it.</para>
        /// </summary>
        [Test]
        public void Contribution_ComesFromClosedPlatesOnly()
        {
            Assert.AreEqual(100f, ElectroFieldRule.Contribution(false, 100f));
            Assert.AreEqual(0f, ElectroFieldRule.Contribution(true, 100f), "an OPEN plate must contribute nothing");
        }

        /// <summary>
        /// A plate with no charge contributes nothing whether it is open or shut.
        /// </summary>
        [Test]
        public void Contribution_IgnoresUnchargedPlates()
        {
            Assert.AreEqual(0f, ElectroFieldRule.Contribution(false, 0f));
            Assert.AreEqual(0f, ElectroFieldRule.Contribution(false, -50f), "a negative charge is not a field");
        }

        /// <summary>
        /// The fold is a <b>maximum</b>, not a sum: two closed 100s leave the room at 100.
        ///
        /// <para>A sum would make a room with three panels three times as lethal as one with a single
        /// panel, which no authored room intends — the panels are redundant switches, not a stack.</para>
        /// </summary>
        [Test]
        public void Stronger_IsAMaximumNotASum()
        {
            float field = 0f;
            field = ElectroFieldRule.Stronger(field, ElectroFieldRule.Contribution(false, 100f));
            field = ElectroFieldRule.Stronger(field, ElectroFieldRule.Contribution(false, 100f));

            Assert.AreEqual(100f, field, "two identical plates stacked");
        }

        /// <summary>
        /// A stronger plate replaces a weaker one regardless of order, and a weaker one never lowers the
        /// reading.
        /// </summary>
        [Test]
        public void Stronger_KeepsTheLargestRegardlessOfOrder()
        {
            float rising = 0f;
            rising = ElectroFieldRule.Stronger(rising, 40f);
            rising = ElectroFieldRule.Stronger(rising, 100f);
            Assert.AreEqual(100f, rising);

            float falling = 0f;
            falling = ElectroFieldRule.Stronger(falling, 100f);
            falling = ElectroFieldRule.Stronger(falling, 40f);
            Assert.AreEqual(100f, falling, "a weaker plate lowered the room's field");
        }

        /// <summary>
        /// The gate: no field, no shock — however conductive the floor.
        /// </summary>
        [Test]
        public void Shocks_NeedsALiveField()
        {
            Assert.IsFalse(ElectroFieldRule.Shocks(true, true, 0f, 0));
            Assert.IsTrue(ElectroFieldRule.Shocks(true, false, 100f, 0));
        }

        /// <summary>
        /// The gate: a running cooldown refuses the shock, and a zero cooldown allows it.
        /// </summary>
        [Test]
        public void Shocks_IsRefusedWhileTheCooldownRuns()
        {
            Assert.IsFalse(ElectroFieldRule.Shocks(true, false, 100f, 1));
            Assert.IsTrue(ElectroFieldRule.Shocks(true, false, 100f, 0));
        }

        /// <summary>
        /// The gate: either grounding arm is enough — metal under the feet <i>or</i> standing in water.
        /// </summary>
        [Test]
        public void Shocks_AcceptsEitherGroundingArm()
        {
            Assert.IsTrue(ElectroFieldRule.Shocks(true, false, 100f, 0), "metal floor did not conduct");
            Assert.IsTrue(ElectroFieldRule.Shocks(false, true, 100f, 0), "water did not conduct");
            Assert.IsFalse(ElectroFieldRule.Shocks(false, false, 100f, 0),
                "a body in mid-air over a live field was shocked — this is what makes the room crossable");
        }

        /// <summary>
        /// The cooldown decrements and clamps at zero, and the two lengths are the oracle's own pair.
        ///
        /// <para><b>20 and 45 are different numbers for different jobs.</b> Twenty is the gap between
        /// shocks (<c>:1560</c>); forty-five is the grace on entering a live room (<c>:673</c>). Using
        /// either for both would either remove the grace or halve the shock rate.</para>
        /// </summary>
        [Test]
        public void Tick_CountsDownAndClamps()
        {
            Assert.AreEqual(19, ElectroFieldRule.Tick(20));
            Assert.AreEqual(1, ElectroFieldRule.Tick(2));
            Assert.AreEqual(0, ElectroFieldRule.Tick(1));
            Assert.AreEqual(0, ElectroFieldRule.Tick(0), "the cooldown went negative");
        }

        /// <summary>
        /// The three constants the data and the oracle agree on.
        /// </summary>
        [Test]
        public void Constants_AreTheOraclesOwn()
        {
            Assert.AreEqual(20, ElectroFieldRule.ShockCooldownTicks, "UnitPlayer.as:1560 arms 20");
            Assert.AreEqual(45, ElectroFieldRule.EntryGraceTicks, "UnitPlayer.as:673 arms 45");
            Assert.AreEqual(1, ElectroFieldRule.ConductingMaterial, "Tile.mat 1 is metal");
        }

        /// <summary>
        /// A twenty-tick cooldown produces one shock per twenty ticks — the cadence the player feels.
        ///
        /// <para><b>Asserted as a count, not as a formula.</b> A port that armed the cooldown after the
        /// damage instead of before it would still pass a single-shock test and would shock on tick 21
        /// instead of tick 20 the second time.</para>
        /// </summary>
        [Test]
        public void Shocks_FireOncePerCooldownWindow()
        {
            int cooldown = 0;
            int shocks = 0;

            for (int tick = 0; tick < 100; tick++)
            {
                cooldown = ElectroFieldRule.Tick(cooldown);

                if (!ElectroFieldRule.Shocks(true, false, 100f, cooldown))
                {
                    continue;
                }

                shocks++;
                cooldown = ElectroFieldRule.ShockCooldownTicks;
            }

            Assert.AreEqual(5, shocks, "100 ticks at a 20-tick cooldown must shock exactly five times");
        }
    }
}
