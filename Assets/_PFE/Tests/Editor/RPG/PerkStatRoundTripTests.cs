using NUnit.Framework;
using PFE.Systems.RPG;
using PFE.Systems.RPG.Data;
using UnityEngine;

namespace PFE.Tests.Editor.RPG
{
    /// <summary>
    /// The end-to-end round trip for the perk payload fields: grant a real perk, let
    /// <c>RecalculateStats</c> derive the field, save, reload, and check the field is still right — then
    /// drop the perk and check it goes back.
    /// </summary>
    /// <remarks>
    /// <para><b>Why this is not covered by <c>RPGSaveLoadTests</c>.</b> That fixture injects an
    /// <i>empty</i> <c>SkillDefinitionDatabase</c>, so no perk it can grant has any modifier to apply.
    /// The question this one asks is different and larger: the thirteen payload fields are <b>derived</b>
    /// — they are not in <c>RPGSaveData</c> at all — so a save/load is correct only if
    /// <c>RecalculateStats</c> re-derives them from the saved perk ranks. A missing
    /// <c>ResetToDefaults</c> line or a broken <c>case</c> arm would make the field read the previous
    /// character's value, or a default, after a load.</para>
    ///
    /// <para><b>The drop half is the control.</b> Asserting only "the perk sets 0" would pass with a
    /// field that is never reset — and a never-reset field means a player who loses <c>bigsize</c> keeps
    /// the heavy-weapon immunity forever. That is the <c>autoExpl</c> failure mode the reset block names
    /// in its own comment.</para>
    /// </remarks>
    [TestFixture]
    public class PerkStatRoundTripTests
    {
        private GameObject _host;
        private CharacterStats _stats;

        [SetUp]
        public void SetUp()
        {
            var curve = ScriptableObject.CreateInstance<LevelCurve>();
            curve.baseHp = 100;
            curve.hpPerLevel = 15;
            curve.baseOrganHp = 200;
            curve.organHpPerLevel = 40;
            curve.skillPointsPerLevel = 5;

            _host = new GameObject("PerkStatRoundTrip");
            _stats = _host.AddComponent<CharacterStats>();
            _stats.Initialize(curve);

            Assert.That(_stats.SkillDatabase, Is.Not.Null,
                "The real perk database must load, or this fixture would test an empty table.");
        }

        [TearDown]
        public void TearDown()
        {
            if (_host != null) Object.DestroyImmediate(_host);
        }

        /// <summary>
        /// <c>bigsize</c> writes two fields from one perk row, and both must land after a recalc. The
        /// values are the row's own <c>v1</c>s (<c>bigGunsSlow</c> 0, <c>drotMult</c> 2).
        /// </summary>
        [Test]
        public void GrantingBigSize_DerivesBothOfItsPayloadFields()
        {
            Assert.That(_stats.bigGunsSlow, Is.EqualTo(1), "Precondition: the v0 default.");
            Assert.That(_stats.drotMult, Is.EqualTo(1f).Within(1e-4f));

            _stats.AddPerk("bigsize");
            _stats.RecalculateStats();

            Assert.That(_stats.bigGunsSlow, Is.EqualTo(0),
                "bigsize's bigGunsSlow v1='0' must reach the field — this is what removes the " +
                "heavy-weapon run penalty.");
            Assert.That(_stats.drotMult, Is.EqualTo(2f).Within(1e-4f),
                "…and its drotMult v1='2' must reach the weapon-rotation multiplier.");
        }

        /// <summary>
        /// Dropping the perk must restore the defaults. This is the half that catches a missing
        /// <c>ResetToDefaults</c> line, and it is the reason the reset block exists at all.
        /// </summary>
        [Test]
        public void DroppingBigSize_RestoresTheDefaults()
        {
            _stats.AddPerk("bigsize");
            _stats.RecalculateStats();
            Assert.That(_stats.bigGunsSlow, Is.EqualTo(0), "Precondition: the perk landed.");

            _stats.RemovePerk("bigsize");
            _stats.RecalculateStats();

            Assert.That(_stats.bigGunsSlow, Is.EqualTo(1), "the pre-perk value must come back.");
            Assert.That(_stats.drotMult, Is.EqualTo(1f).Within(1e-4f),
                "…and so must drotMult, or a dropped perk would leave the player tracking at 2×.");
        }

        /// <summary>
        /// <b>The save round trip.</b> The fields are not in <c>RPGSaveData</c>; they are re-derived from
        /// the saved perk ranks. So the assertion is on the <i>derived</i> value after a load, which is
        /// the only thing a player would notice.
        /// </summary>
        [Test]
        public void SavingAndLoading_ReDerivesThePerkPayload()
        {
            _stats.AddPerk("bigsize");
            _stats.AddPerk("metabol");
            _stats.AddPerk("lightstep");
            _stats.RecalculateStats();

            Assert.That(_stats.bigGunsSlow, Is.EqualTo(0), "Precondition");
            Assert.That(_stats.metaMult, Is.EqualTo(2.5f).Within(1e-4f), "Precondition");
            Assert.That(_stats.activateTrap, Is.EqualTo(1), "Precondition: lightstep's v1='1'.");

            RPGSaveData saved = RPGSaveData.FromCharacterStats(_stats);
            Assert.That(saved, Is.Not.Null, "the save must be producible");

            // A second, fresh character — a real load, not the same instance reading itself back.
            var otherHost = new GameObject("PerkStatRoundTrip_Loaded");
            try
            {
                var curve = ScriptableObject.CreateInstance<LevelCurve>();
                curve.baseHp = 100;
                curve.hpPerLevel = 15;
                curve.baseOrganHp = 200;
                curve.organHpPerLevel = 40;

                var loaded = otherHost.AddComponent<CharacterStats>();
                loaded.Initialize(curve);

                Assert.That(loaded.bigGunsSlow, Is.EqualTo(1), "Precondition: fresh defaults.");
                Assert.That(loaded.activateTrap, Is.EqualTo(2), "Precondition: Pers.as:893 resets it to 2.");

                loaded.ApplyRpgSaveData(saved);

                Assert.That(loaded.GetPerkRank("bigsize"), Is.EqualTo(1), "the perk ranks must load");
                Assert.That(loaded.bigGunsSlow, Is.EqualTo(0),
                    "…and RecalculateStats must re-derive the payload from them.");
                Assert.That(loaded.drotMult, Is.EqualTo(2f).Within(1e-4f));
                Assert.That(loaded.metaMult, Is.EqualTo(2.5f).Within(1e-4f));
                Assert.That(loaded.activateTrap, Is.EqualTo(1),
                    "the thirteenth field must survive a load as well as the other twelve.");
            }
            finally
            {
                Object.DestroyImmediate(otherHost);
            }
        }

        /// <summary>
        /// The thirteenth field's own default, asserted on a fresh instance: <c>Pers.as:893</c> writes
        /// <b>2</b> on every <c>setParameters</c>, so a character that owns a <c>Pers</c> starts at 2
        /// regardless of what its unit row authored. Getting this to 0 would make the player immune to
        /// every trap in the game from the first frame.
        /// </summary>
        [Test]
        public void ANewCharacter_TripsEveryTrap()
        {
            Assert.That(_stats.activateTrap, Is.EqualTo(2));
        }
    }
}
