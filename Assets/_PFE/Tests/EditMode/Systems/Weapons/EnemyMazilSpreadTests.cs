using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Systems.Combat;
using PFE.Systems.Weapons;

namespace PFE.Tests.EditMode.Systems.Weapons
{
    [TestFixture]
    public class EnemyMazilSpreadTests
    {
        private const float Tolerance = 1e-6f;

        private static float ExpectedDeviation(float mazil, float deviation = 10f, float random01 = 1f)
            => (random01 - 0.5f)
             * (deviation / 1.01f + mazil)
             * WeaponSpreadMath.OraclePi / 180f;

        private static float DeviationFromMazil(float mazil, float random01 = 1f)
        {
            var source = new EnemyWeaponStatSource(() => mazil);
            return WeaponSpreadMath.Deviation(
                random01:              random01,
                deviation:             10f,
                breaking:              0f,
                skillConfidence:       1f,
                weaponSkillMultiplier: 1f,
                mazil:                 source.MazilAdd);
        }

        [Test]
        public void ArmedShooter_BaseRaider_UsesFiveWhileHoldingAndSixteenOtherwise()
        {
            Assert.AreEqual(16f, EnemyMazilRules.ArmedShooter("raider", false, 3, 2, false));
            Assert.AreEqual(16f, EnemyMazilRules.ArmedShooter("raider", false, 6, 2, false));
            Assert.AreEqual(5f,  EnemyMazilRules.ArmedShooter("raider", false, 4, 2, false));
            Assert.AreEqual(16f, EnemyMazilRules.ArmedShooter("slaver", false, 3, 2, false));
            Assert.AreEqual(5f,  EnemyMazilRules.ArmedShooter("zebra", false, 4, 2, false));
        }

        [Test]
        public void ArmedShooter_Sniper_DoesNotOverwriteTheZeroDefault()
        {
            Assert.AreEqual(0f, EnemyMazilRules.ArmedShooter("raider", true, 3, 2, false));
            Assert.AreEqual(0f, EnemyMazilRules.ArmedShooter("raider", true, 4, 2, false));
            Assert.AreEqual(0f, EnemyMazilRules.ArmedShooter("encl", true, 3, 2, false));
        }

        [Test]
        public void ArmedShooter_LevitationRaisesRaiderToTwentyFive_AndBeatsSniper()
        {
            Assert.AreEqual(25f, EnemyMazilRules.ArmedShooter("raider", false, 4, 2, true));
            Assert.AreEqual(25f, EnemyMazilRules.ArmedShooter("raider", false, 3, 2, true));
            Assert.AreEqual(25f, EnemyMazilRules.ArmedShooter("zebra", true, 3, 2, true));
        }

        [Test]
        public void ArmedShooter_OverrideFamilies_DoNotApplyTheLevitationValue()
        {
            Assert.AreEqual(16f, EnemyMazilRules.ArmedShooter("encl", false, 3, 2, true));
            Assert.AreEqual(5f,  EnemyMazilRules.ArmedShooter("merc", false, 4, 1, true));
            Assert.AreEqual(16f, EnemyMazilRules.ArmedShooter("ranger", false, 3, 3, true));
        }

        [Test]
        public void ArmedShooter_OverrideFamilies_AssignMazilForEveryAttackerType()
        {
            Assert.AreEqual(16f, EnemyMazilRules.ArmedShooter("encl", false, 3, 3, false));
            Assert.AreEqual(5f,  EnemyMazilRules.ArmedShooter("merc", false, 4, 1, false));
            Assert.AreEqual(16f, EnemyMazilRules.ArmedShooter("ranger", false, 3, 0, false));
        }

        [Test]
        public void ArmedShooter_BaseRaider_LeavesMazilZeroOnMeleeAndThrownArms()
        {
            Assert.AreEqual(0f, EnemyMazilRules.ArmedShooter("raider", false, 3, 1, false));
            Assert.AreEqual(0f, EnemyMazilRules.ArmedShooter("raider", false, 3, 3, false));
            Assert.AreEqual(0f, EnemyMazilRules.ArmedShooter("slaver", false, 4, 0, false));
        }

        [Test]
        public void ArmedShooter_Necros_IsAlwaysZero()
        {
            Assert.AreEqual(0f, EnemyMazilRules.ArmedShooter("necros", false, 3, 2, false));
            Assert.AreEqual(0f, EnemyMazilRules.ArmedShooter("necros", false, 4, 2, true));
        }

        [Test]
        public void BossRaider_SetsTenInFiringState_AndLatchesIt()
        {
            float mazil = EnemyMazilRules.BossRaider(1, 0f);
            Assert.AreEqual(0f, mazil);

            mazil = EnemyMazilRules.BossRaider(3, mazil);
            Assert.AreEqual(10f, mazil);

            mazil = EnemyMazilRules.BossRaider(4, mazil);
            Assert.AreEqual(10f, mazil);
            mazil = EnemyMazilRules.BossRaider(5, mazil);
            Assert.AreEqual(10f, mazil);
        }

        [Test]
        public void EnemyWeaponStatSource_ForwardsTheLiveProvider()
        {
            float mazil = 0f;
            var source = new EnemyWeaponStatSource(() => mazil);
            Assert.AreEqual(0f, source.MazilAdd);
            mazil = 16f;
            Assert.AreEqual(16f, source.MazilAdd);

            Assert.AreEqual(0f, new EnemyWeaponStatSource().MazilAdd);
        }

        [Test]
        public void EnemyWeaponStatSource_ForwardsTheLivePrecMultContProvider()
        {
            float precMultCont = 1f;
            var source = new EnemyWeaponStatSource(precMultCont: () => precMultCont);

            Assert.AreEqual(1f, source.PrecMultCont);
            precMultCont = 0.4f;
            Assert.AreEqual(0.4f, source.PrecMultCont, Tolerance,
                "an enemy under blindness must answer the live Unit.precMultCont (0.4), not a constant 1");

            Assert.AreEqual(1f, new EnemyWeaponStatSource().PrecMultCont, Tolerance,
                "no provider is the AS3 declaration default of 1 (Unit.as:328)");
        }

        [Test]
        public void EnemyPrecMultCont_FlowsThroughDamageContextFromWeapon()
        {
            float precMultCont = 0.4f;
            var source = new EnemyWeaponStatSource(precMultCont: () => precMultCont);

            var gun = new WeaponSpec
            {
                weaponId = "test_enemy_gun",
                weaponType = WeaponType.Guns,
                baseDamage = 12f,
                rapid = 8f,
                weaponLevel = 0,
                skillLevel = 2,
                damageType = DamageType.PhysicalBullet,
            };

            DamageContext gunShot = DamageContext.FromWeapon(
                gun, precisionMultiplier: 1f, ownerStats: source);
            Assert.AreEqual(0.4f, gunShot.PrecisionMultiplier, 0.0001f,
                "EnemyWeaponStatSource.PrecMultCont must reach DamageContext.FromWeapon's resultPrec " +
                "composition (Weapon.as:1634).");

            precMultCont = 0.8f; // contusion
            DamageContext contused = DamageContext.FromWeapon(
                gun, precisionMultiplier: 1f, ownerStats: source);
            Assert.AreEqual(0.8f, contused.PrecisionMultiplier, 0.0001f,
                "the provider is live: a status change must be picked up without rebuilding the source.");

            var spell = new WeaponSpec
            {
                weaponId = "test_enemy_spell",
                weaponType = WeaponType.Magic,
                baseDamage = 12f,
                rapid = 8f,
                weaponLevel = 0,
                skillLevel = 6,
                damageType = DamageType.Astral,
            };
            DamageContext spellShot = DamageContext.FromWeapon(
                spell, precisionMultiplier: 1f, ownerStats: source);
            Assert.AreEqual(1f, spellShot.PrecisionMultiplier, 0.0001f,
                "WMagic.resultPrec omits owner.precMultCont (WMagic.as:105-108).");
        }

        [Test]
        public void EnemyWeaponStatSource_OtherChannelsKeepTheNoOwnerDefaults()
        {
            var source = new EnemyWeaponStatSource();

            Assert.AreEqual(1f, source.ReloadMult);
            Assert.AreEqual(1f, source.RecoilMult);
            Assert.AreEqual(1f, source.JammedMult);
            Assert.AreEqual(0f, source.Recyc);
            Assert.IsFalse(source.AlicornForm);
            Assert.AreEqual(1f, source.MeleeDamMult);
            Assert.AreEqual(1f, source.MeleeSpdMult);
            Assert.AreEqual(1f, source.PunchDamMult);
            Assert.AreEqual(PFE.Systems.Weapons.MeleeSpringMath.MeleeRDefaultPx, source.MeleeR);
            Assert.AreEqual(PFE.Systems.Weapons.MeleeSpringMath.MeleeRunDefaultPx, source.MeleeRun);
            Assert.AreEqual(0f, source.CritInvis);
            Assert.AreEqual(0f, source.Desintegr);
            Assert.AreEqual(1f, source.AllPrecMult);
            Assert.AreEqual(1f, source.PrecisionMultiplier);
            Assert.AreEqual(1f, source.PrecMultCont);
            Assert.AreEqual(1f, source.WeaponSkillMultiplier(2));
            Assert.AreEqual(HitAvoidance.UnknownOwnerSkillLevel, source.OwnerWeaponSkillLevel(2));
            Assert.AreEqual(1f, source.AllDamMult);
            Assert.AreEqual(1f, source.GunsDamMult);
            Assert.AreEqual(1f, source.SpellsDamMult);
            Assert.AreEqual(0f, source.CritCh);
            Assert.AreEqual(2f, source.CritDamMult);
            Assert.AreEqual(1f, source.WeaponPerkStat("pyro", "Dam", 1f));
            Assert.AreEqual(0.25f, source.WeaponPerkStat("rifle", "Critch", 0.25f));
        }

        [Test]
        public void EnemyMazil_ReachesWeaponSpreadMath_Deviation()
        {
            Assert.AreEqual(ExpectedDeviation(5f),  DeviationFromMazil(5f), Tolerance);
            Assert.AreEqual(ExpectedDeviation(16f), DeviationFromMazil(16f), Tolerance);
            Assert.AreEqual(ExpectedDeviation(25f), DeviationFromMazil(25f), Tolerance);
            Assert.AreEqual(ExpectedDeviation(10f), DeviationFromMazil(10f), Tolerance);

            float without = DeviationFromMazil(0f);
            float with    = DeviationFromMazil(16f);
            Assert.AreEqual(0.5f * 16f * WeaponSpreadMath.OraclePi / 180f, with - without, Tolerance);
        }

        [Test]
        public void ArmedShooterRule_FlowsThroughTheEnemyStatSourceIntoDeviation()
        {
            float raider = EnemyMazilRules.ArmedShooter("raider", false, 3, 2, false);
            Assert.AreEqual(ExpectedDeviation(raider), DeviationFromMazil(raider), Tolerance);

            float holding = EnemyMazilRules.ArmedShooter("raider", false, 4, 2, false);
            Assert.AreEqual(ExpectedDeviation(holding), DeviationFromMazil(holding), Tolerance);

            float levitated = EnemyMazilRules.ArmedShooter("raider", false, 3, 2, true);
            Assert.AreEqual(ExpectedDeviation(levitated), DeviationFromMazil(levitated), Tolerance);

            float sniper = EnemyMazilRules.ArmedShooter("raider", true, 3, 2, false);
            Assert.AreEqual(ExpectedDeviation(0f), DeviationFromMazil(sniper), Tolerance);
        }
    }
}
