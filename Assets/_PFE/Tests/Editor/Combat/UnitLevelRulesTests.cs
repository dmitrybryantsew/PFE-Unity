using System;
using NUnit.Framework;
using PFE.Core.Ids;
using PFE.Entities.Units;
using PFE.Systems.Combat;

namespace PFE.Tests.Editor.Combat
{
    /// <summary>
    /// AS3 <c>Unit.setLevel</c> (<c>Unit.as:1598-1622</c>) and the <c>Location.createObj</c> call that
    /// feeds it (<c>Location.as:1189-1204</c>), pinned as arithmetic.
    ///
    /// <para><b>Why this exists at all.</b> The port computed <c>RoomDifficulty.enemyLevel</c> correctly
    /// for months — the weapon roll and trap damage read it — while nothing consumed it for the unit
    /// itself, so a level-20 room held level-0 bodies. That is the failure this file guards: every
    /// literal below is a number the game reads but never prints, so a wrong factor is invisible until
    /// someone diffs a deep room against the oracle.</para>
    ///
    /// <para><b>What is deliberately not asserted here.</b> The application order (level before hero)
    /// is a call-site property, not arithmetic — <c>UnitLevelWiringLintTests</c> pins it. The one
    /// statement with no port destination, <c>weaponSkill *= 1 + 0.035·L</c>, is asserted as a
    /// <i>scale</i> here and documented as unapplied at its consumer.</para>
    /// </summary>
    [TestFixture]
    public class UnitLevelRulesTests
    {
        const float Eps = 1e-5f;

        // ── The table (Unit.as:1605-1622) ───────────────────────────────────────────────────────

        [Test]
        public void LevelZero_IsTheIdentityForEveryScale()
        {
            Assert.AreEqual(1f, UnitLevelRules.HpScale(0), Eps);
            Assert.AreEqual(1f, UnitLevelRules.DamageScale(0), Eps);
            Assert.AreEqual(1f, UnitLevelRules.RadiationScale(0), Eps);
            Assert.AreEqual(1f, UnitLevelRules.ArmourScale(0), Eps);
            Assert.AreEqual(1f, UnitLevelRules.SkinScale(0), Eps);
            Assert.AreEqual(1f, UnitLevelRules.ArmourHpScale(0), Eps);
            Assert.AreEqual(1f, UnitLevelRules.WeaponDamageScale(0), Eps);
            Assert.AreEqual(1f, UnitLevelRules.WeaponSkillScale(0), Eps);
            Assert.AreEqual(1f, UnitLevelRules.WallDamageScale(0), Eps);
            Assert.AreEqual(0f, UnitLevelRules.CritFlat(0), Eps, "critCh is assigned, so level 0 is 0");
            Assert.AreEqual(0f, UnitLevelRules.ObservationBonus(0), Eps);
        }

        [Test]
        public void NegativeLevel_IsClampedToZero()
        {
            // AS3's first statement is `if(this.level < 0) this.level = 0` (:1601-1604).
            Assert.AreEqual(1f, UnitLevelRules.HpScale(-5), Eps);
            Assert.AreEqual(0f, UnitLevelRules.CritFlat(-5), Eps);
            Assert.AreEqual(0f, UnitLevelRules.ObservationBonus(-5), Eps);
        }

        [Test]
        public void HpScale_GrowsElevenPercentPerLevel()
        {
            // `hp = maxhp = hp * (1 + level * 0.11)` (:1605).
            Assert.AreEqual(1.11f, UnitLevelRules.HpScale(1), Eps);
            Assert.AreEqual(2.10f, UnitLevelRules.HpScale(10), Eps);
            Assert.AreEqual(3.20f, UnitLevelRules.HpScale(20), Eps);
        }

        [Test]
        public void DamageScale_GrowsSevenPercentPerLevel()
        {
            Assert.AreEqual(1.70f, UnitLevelRules.DamageScale(10), Eps);
        }

        [Test]
        public void ArmourPool_GrowsTenPercent_NotTheElevenOfHealth()
        {
            // The whole reason the two factors are separate accessors: (:1612) vs (:1605).
            Assert.AreEqual(2.00f, UnitLevelRules.ArmourHpScale(10), Eps);
            Assert.AreEqual(2.10f, UnitLevelRules.HpScale(10), Eps,
                "deriving the pool from the levelled HP would overstate protection");
        }

        [Test]
        public void ArmourAndSkin_GrowFivePercentPerLevel()
        {
            Assert.AreEqual(1.50f, UnitLevelRules.ArmourScale(10), Eps);
            Assert.AreEqual(1.50f, UnitLevelRules.SkinScale(10), Eps);
        }

        [Test]
        public void Crit_IsAFlatAssignment_NotAMultiplier()
        {
            // `critCh = level * 0.01` (:1608).
            Assert.AreEqual(0.07f, UnitLevelRules.CritFlat(7), Eps);
        }

        [Test]
        public void ObservationBonus_IsCappedAtFifteen()
        {
            // `observ += min(param1 * 0.6, 15) * (0.9 + random * 0.2)` (:1613). The random term is
            // part of the oracle; the port applies the deterministic centre, recorded at the call site.
            Assert.AreEqual(6f, UnitLevelRules.ObservationBonus(10), Eps);
            Assert.AreEqual(15f, UnitLevelRules.ObservationBonus(25), Eps, "25 * 0.6 is exactly the cap");
            Assert.AreEqual(15f, UnitLevelRules.ObservationBonus(30), Eps);
        }

        [Test]
        public void WeaponScales_DifferByTipArm()
        {
            // `currentWeapon.damage *= 1 + level * 0.07` (:1616) vs `weaponSkill *= 1 + 0.035·L` (:1620).
            Assert.AreEqual(1.70f, UnitLevelRules.WeaponDamageScale(10), Eps);
            Assert.AreEqual(1.35f, UnitLevelRules.WeaponSkillScale(10), Eps);
            Assert.AreEqual(2.00f, UnitLevelRules.RadiationScale(10), Eps);
            Assert.AreEqual(1.40f, UnitLevelRules.WallDamageScale(10), Eps);
        }

        // ── The level itself (Location.as:1189-1204) ────────────────────────────────────────────

        [Test]
        public void Boss_IsNeverJittered()
        {
            // `if(_loc11_ == 0 && _loc9_.boss == false)` — the boss guard is half of the condition.
            ulong hash = EntityId.ComputeFnv1a64("r_03_07:boss:001");

            Assert.AreEqual(10, UnitLevelRules.LevelFor(10f, isBoss: true, jitterAllowed: true, hash));
            Assert.AreEqual(25, UnitLevelRules.LevelFor(25f, isBoss: true, jitterAllowed: true, hash));
        }

        [Test]
        public void PromotedSpawn_IsNotJittered()
        {
            // The other half: `_loc11_ != 0` means the room's hero roll promoted this spawn, and the
            // oracle then uses the room's level verbatim.
            ulong hash = EntityId.ComputeFnv1a64("r_03_07:enemy_raider:004");

            Assert.AreEqual(10, UnitLevelRules.LevelFor(10f, isBoss: false, jitterAllowed: false, hash));
        }

        [Test]
        public void Jitter_StaysInsideTheSeventyToHundredTenPercentBand()
        {
            // `_loc14_ * (1.1 - Math.random() * 0.4)` → [0.7, 1.1) of the room level, then Math.round.
            for (int i = 0; i < 256; i++)
            {
                ulong hash = EntityId.ComputeFnv1a64("room:enemy:" + i.ToString("D3"));
                int level = UnitLevelRules.LevelFor(10f, isBoss: false, jitterAllowed: true, hash);

                Assert.That(level, Is.InRange(7, 11),
                    $"hash {i} produced level {level}; the band for room level 10 is 7..11");
            }
        }

        [Test]
        public void Jitter_IsDeterministic_ForTheSameId()
        {
            ulong hash = EntityId.ComputeFnv1a64("r_12_04:enemy_zombie:007");

            int first = UnitLevelRules.LevelFor(20f, isBoss: false, jitterAllowed: true, hash);
            int second = UnitLevelRules.LevelFor(20f, isBoss: false, jitterAllowed: true, hash);

            Assert.AreEqual(first, second,
                "a hash-derived jitter is what makes the level derivable on every machine and replay");
        }

        [Test]
        public void Jitter_ActuallyVariesAcrossIds()
        {
            // A jitter that always answered the same number would pass every other fixture here, and
            // this is not hypothetical: the first version of `Jitter01` took the raw top 24 bits of the
            // FNV-1a hash, and FNV-1a's last step is `(h ^ lastByte) * prime` where `prime` is ~2^40, so
            // ids differing only in their final character differ by a value with a ZERO high word. These
            // 64 ids are that shape on purpose - they are how the spawner names things.
            var levels = new System.Collections.Generic.HashSet<int>();
            var draws = new System.Collections.Generic.HashSet<float>();

            for (int i = 0; i < 64; i++)
            {
                ulong hash = EntityId.ComputeFnv1a64("r_00_00:enemy:" + i.ToString("D3"));
                draws.Add(UnitLevelRules.Jitter01(hash));
                levels.Add(UnitLevelRules.LevelFor(20f, isBoss: false, jitterAllowed: true, hash));
            }

            Assert.AreEqual(64, draws.Count,
                "every id must draw a distinct number - the avalanche is missing and the ids collapse");
            Assert.GreaterOrEqual(levels.Count, 4,
                "64 ids produced " + levels.Count + " distinct levels; the jitter is not varying");
        }

        [Test]
        public void Avalanche_IsPinnedToTheMurmurLiterals()
        {
            // Same rule as the rest of the port: a hash that has to agree across two machines and a
            // replay is pinned as literals, not as "some avalanche". Zero maps to zero, which is what
            // makes an id-less spawn land at the top of the band instead of becoming an error.
            Assert.AreEqual(0UL, UnitLevelRules.Avalanche(0UL));
            Assert.AreEqual(0xB456BCFC34C2CB2CUL, UnitLevelRules.Avalanche(1UL));
            Assert.AreEqual(0x3ABF2A20650683E7UL, UnitLevelRules.Avalanche(2UL));
            Assert.AreEqual(0xD24BD59F862A1DACUL, UnitLevelRules.Avalanche(0xDEADBEEFUL));
            Assert.AreEqual(0x64B5720B4B825F21UL, UnitLevelRules.Avalanche(ulong.MaxValue));
        }

        [Test]
        public void Jitter01_IsHalfOpenAndNeverReachesOne()
        {
            Assert.AreEqual(0f, UnitLevelRules.Jitter01(0UL), Eps);
            Assert.Less(UnitLevelRules.Jitter01(ulong.MaxValue), 1f);
            Assert.GreaterOrEqual(UnitLevelRules.Jitter01(ulong.MaxValue), 0f);
        }

        [Test]
        public void LevelFor_RoundsHalfUp_LikeFlash()
        {
            // AS3 Math.round is floor(x + 0.5), not .NET's round-half-to-even.
            Assert.AreEqual(6, UnitLevelRules.LevelFor(5.5f, isBoss: true, jitterAllowed: true, 1UL));
            Assert.AreEqual(5, UnitLevelRules.LevelFor(4.5f, isBoss: true, jitterAllowed: true, 1UL));
            Assert.AreEqual(5, UnitLevelRules.LevelFor(5.4f, isBoss: true, jitterAllowed: true, 1UL));
        }

        [Test]
        public void NegativeRoomLevel_ClampsToZero()
        {
            Assert.AreEqual(0, UnitLevelRules.LevelFor(-3f, isBoss: false, jitterAllowed: true, 1UL));
        }

        // ── The armour pool (UnitArmourMath.Build) ──────────────────────────────────────────────

        [Test]
        public void ArmourPool_ScalesCapacityAndRatingIndependently()
        {
            ArmourState pool = UnitArmourMath.Build(
                armour: 10, magicArmour: 0, authoredArmourHp: 0,
                hpAfterDifficulty: 100f, quality: 1f,
                capacityScale: UnitLevelRules.ArmourHpScale(10),
                ratingScale: UnitLevelRules.ArmourScale(10));

            Assert.AreEqual(200f, pool.integrity, Eps, "100 hp fallback × (1 + 10 * 0.1)");
            Assert.AreEqual(200f, pool.maxIntegrity, Eps);
            Assert.AreEqual(15f, pool.physicalRating, Eps, "10 rating × (1 + 10 * 0.05)");
        }

        [Test]
        public void ArmourPool_AuthoredArmHpIgnoresTheHealthFallback()
        {
            // `node.@armorhp` wins over `this.hp`; level scales whichever arm produced the capacity.
            ArmourState pool = UnitArmourMath.Build(
                armour: 5, magicArmour: 0, authoredArmourHp: 50,
                hpAfterDifficulty: 100f, quality: 1f,
                capacityScale: 2f, ratingScale: 1f);

            Assert.AreEqual(100f, pool.integrity, Eps, "50 authored × 2, not 100 hp × 2");
        }

        [Test]
        public void ArmourPool_LevelZeroIsUnchanged()
        {
            ArmourState pool = UnitArmourMath.Build(
                armour: 8, magicArmour: 3, authoredArmourHp: 0,
                hpAfterDifficulty: 120f, quality: 0.5f,
                capacityScale: UnitLevelRules.ArmourHpScale(0),
                ratingScale: UnitLevelRules.ArmourScale(0));

            Assert.AreEqual(120f, pool.integrity, Eps);
            Assert.AreEqual(8f, pool.physicalRating, Eps);
            Assert.AreEqual(3f, pool.energyRating, Eps);
            Assert.AreEqual(0.5f, pool.reliability, Eps);
        }

        [Test]
        public void ArmourPool_WithNoRating_IsStillNone()
        {
            ArmourState pool = UnitArmourMath.Build(
                armour: 0, magicArmour: 0, authoredArmourHp: 0,
                hpAfterDifficulty: 100f, quality: 1f,
                capacityScale: 2f, ratingScale: 2f);

            Assert.IsFalse(pool.IsEquipped, "a row with no rating has no pool at all (Unit.as:3578)");
        }
    }
}
