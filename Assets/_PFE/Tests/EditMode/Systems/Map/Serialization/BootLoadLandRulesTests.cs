using NUnit.Framework;
using PFE.Systems.Map.Serialization;

namespace PFE.Tests.EditMode.Systems.Map.Serialization
{
    /// <summary>
    /// Pins the two decisions a load makes before it touches the map: which land boot must build, and
    /// whether an in-game load can happen in place.
    ///
    /// <para><b>Why both are rules and not call-site code.</b> Each is one comparison, each fails
    /// silently, and each used to be missing. A wrong land rebuild produces a save restored into a map
    /// whose layout was drawn for a different stage — the player stands in a room that is not the one
    /// the save names — and the only evidence is a warning nobody reads. A wrong route writes another
    /// land's coordinates into the live grid. Neither can be checked by a compiler and neither needs a
    /// scene, so both are asserted here.</para>
    /// </summary>
    [TestFixture]
    public class BootLoadLandRulesTests
    {
        private static SaveMetadata Save(string landId, int stage = 0, bool visited = false, int level = 1)
        {
            return new SaveMetadata
            {
                saveId = "slot_1",
                landId = landId,
                landStage = stage,
                landVisited = visited,
                playerLevel = level,
            };
        }

        // ── Which land boot builds ────────────────────────────────────────────

        /// <summary>
        /// A save written before the campaign block existed records no land, and there is nothing to
        /// build. Falling back to the default world is the only truthful answer — and it keeps the
        /// pre-campaign load path working exactly as it did.
        /// </summary>
        [Test]
        public void Resolve_WithNoLand_KeepsTheDefaultBootWorld()
        {
            BootLandPlan plan = BootLoadLandRules.Resolve(Save(string.Empty));

            Assert.That(plan.UseSavedLand, Is.False);
            Assert.That(plan.LandId, Is.Empty);
            Assert.That(plan, Is.EqualTo(BootLandPlan.None));
        }

        [Test]
        public void Resolve_WithNoMetadata_KeepsTheDefaultBootWorld()
        {
            Assert.That(BootLoadLandRules.Resolve(null).UseSavedLand, Is.False);
        }

        /// <summary>
        /// The land and the stage travel together: a procedural land's layout is
        /// <c>WorldRng.ForLand(seed, landId, stage)</c>, so rebuilding at stage 0 produces a different
        /// map from the one the save's room coordinates refer to.
        /// </summary>
        [Test]
        public void Resolve_CarriesTheLandAndItsStage()
        {
            BootLandPlan plan = BootLoadLandRules.Resolve(Save("random_plant", stage: 4, level: 12));

            Assert.That(plan.UseSavedLand, Is.True);
            Assert.That(plan.LandId, Is.EqualTo("random_plant"));
            Assert.That(plan.LandStage, Is.EqualTo(4));
            Assert.That(plan.PlayerLevel, Is.EqualTo(12));
        }

        [Test]
        public void Resolve_ClampsANegativeStageToZero()
        {
            BootLandPlan plan = BootLoadLandRules.Resolve(Save("nio", stage: -3));

            Assert.That(plan.LandStage, Is.Zero, "A negative stage would be passed to the layout planner.");
        }

        /// <summary>
        /// A save exists inside the land, so the player has been there. Taking the first-visit branch
        /// would generate a fresh layout under the save's rooms.
        /// </summary>
        [Test]
        public void Resolve_TreatsTheSavedLandAsVisited()
        {
            Assert.That(BootLoadLandRules.Resolve(Save("nio", visited: false)).Visited, Is.True,
                "A land the player saved in was reported as never visited.");
        }

        [Test]
        public void Resolve_FallsBackToLevelOneForANonPositiveLevel()
        {
            Assert.That(BootLoadLandRules.Resolve(Save("nio", level: 0)).PlayerLevel, Is.EqualTo(1));
            Assert.That(BootLoadLandRules.Resolve(Save("nio", level: -5)).PlayerLevel, Is.EqualTo(1));
        }

        [Test]
        public void Resolve_ToStringNamesTheLandAndStage()
        {
            string text = BootLoadLandRules.Resolve(Save("random_plant", stage: 2, level: 7)).ToString();

            Assert.That(text, Does.Contain("random_plant"));
            Assert.That(text, Does.Contain("stage 2"));
            Assert.That(BootLandPlan.None.ToString(), Does.Contain("default"));
        }

        // ── In place or reload ────────────────────────────────────────────────

        [Test]
        public void Route_SameLand_LoadsInPlace()
        {
            Assert.That(BootLoadLandRules.Route("random_plant", "random_plant"),
                Is.EqualTo(SaveLoadRoute.InPlace));
        }

        /// <summary>
        /// Land ids come from XML and from a save header, so their case can differ without being a
        /// different land — and a reload for a case difference would be an infinite scene loop.
        /// </summary>
        [Test]
        public void Route_SameLandInADifferentCase_LoadsInPlace()
        {
            Assert.That(BootLoadLandRules.Route("Random_Plant", "random_plant"),
                Is.EqualTo(SaveLoadRoute.InPlace));
        }

        [Test]
        public void Route_DifferentLand_NeedsASceneReload()
        {
            Assert.That(BootLoadLandRules.Route("nio", "random_plant"),
                Is.EqualTo(SaveLoadRoute.SceneReload));
        }

        /// <summary>
        /// Unknown is not "different". A pre-campaign save, or a world with no campaign, gives the port
        /// nothing to compare — and forcing a reload there would turn a working in-place restore into a
        /// loop of scene loads.
        /// </summary>
        [TestCase("", "random_plant")]
        [TestCase("nio", "")]
        [TestCase("", "")]
        [TestCase(null, "nio")]
        [TestCase("nio", null)]
        public void Route_UnknownOnEitherSide_LoadsInPlace(string saveLand, string liveLand)
        {
            Assert.That(BootLoadLandRules.Route(saveLand, liveLand),
                Is.EqualTo(SaveLoadRoute.InPlace));
        }
    }
}
