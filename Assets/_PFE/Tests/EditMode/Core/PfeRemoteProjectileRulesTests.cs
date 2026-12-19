using NUnit.Framework;
using PFE.Net;
using PFE.Sim.State;

namespace PFE.Tests.EditMode.Core
{
    [TestFixture]
    public sealed class PfeRemoteProjectileRulesTests
    {
        [Test]
        public void ShouldStampImpactDecal_ProjectileStampsOnImpactOrDetonation()
        {
            Assert.IsTrue(PfeRemoteProjectileRules.ShouldStampImpactDecal(
                SimTransientKind.Projectile, isImpacting: true, hasDetonated: false, alreadyStamped: false),
                "The impact latch is the host's arrival event for a round.");
            Assert.IsTrue(PfeRemoteProjectileRules.ShouldStampImpactDecal(
                SimTransientKind.Projectile, isImpacting: false, hasDetonated: true, alreadyStamped: false),
                "An AoE detonation is also an arrival for a round.");
            Assert.IsFalse(PfeRemoteProjectileRules.ShouldStampImpactDecal(
                SimTransientKind.Projectile, isImpacting: false, hasDetonated: false, alreadyStamped: false),
                "A round in flight has not arrived and must not scatter marks along the path.");
        }

        [Test]
        public void ShouldStampImpactDecal_ThrownAndMineStampOnDetonationOnly()
        {
            Assert.IsFalse(PfeRemoteProjectileRules.ShouldStampImpactDecal(
                SimTransientKind.ThrownObject, isImpacting: true, hasDetonated: false, alreadyStamped: false),
                "A thrown object has no impact frames; IsImpacting alone is not its arrival.");
            Assert.IsTrue(PfeRemoteProjectileRules.ShouldStampImpactDecal(
                SimTransientKind.ThrownObject, isImpacting: false, hasDetonated: true, alreadyStamped: false));

            Assert.IsFalse(PfeRemoteProjectileRules.ShouldStampImpactDecal(
                SimTransientKind.Mine, isImpacting: true, hasDetonated: false, alreadyStamped: false),
                "MineObject.CaptureSimState leaves IsImpacting false by contract.");
            Assert.IsTrue(PfeRemoteProjectileRules.ShouldStampImpactDecal(
                SimTransientKind.Mine, isImpacting: false, hasDetonated: true, alreadyStamped: false));
        }

        [Test]
        public void ShouldStampImpactDecal_IsOneShotAndIgnoresUnknownKinds()
        {
            Assert.IsFalse(PfeRemoteProjectileRules.ShouldStampImpactDecal(
                SimTransientKind.Projectile, isImpacting: true, hasDetonated: true, alreadyStamped: true),
                "The latch repeats for the life of the record; the view's one-shot must stop a stripe.");
            Assert.IsFalse(PfeRemoteProjectileRules.ShouldStampImpactDecal(
                SimTransientKind.ThrownObject, isImpacting: false, hasDetonated: true, alreadyStamped: true));
            Assert.IsFalse(PfeRemoteProjectileRules.ShouldStampImpactDecal(
                (byte)(SimTransientKind.Max + 1), isImpacting: true, hasDetonated: true, alreadyStamped: false),
                "A kind from a newer build stamps nothing.");
        }

        [Test]
        public void DecalFrameRoll_IsStableAndStrictlyInUnitInterval()
        {
            ulong[] hashes =
            {
                0UL,
                1UL,
                2UL,
                ulong.MaxValue,
                ulong.MaxValue - 1UL,
                0x9E3779B97F4A7C15UL,
                0x123456789ABCDEF0UL,
            };

            for (int i = 0; i < hashes.Length; i++)
            {
                float first = PfeRemoteProjectileRules.DecalFrameRoll(hashes[i]);
                float second = PfeRemoteProjectileRules.DecalFrameRoll(hashes[i]);

                Assert.AreEqual(first, second,
                    "Every client derives the same frame from the entity hash.");
                Assert.That(first, Is.GreaterThanOrEqualTo(0f));
                Assert.That(first, Is.LessThan(1f),
                    "The float pick must never round up to 1 for the largest hash.");
            }
        }

        [Test]
        public void DecalFrameRoll_AvalanchesConsecutiveRuntimeIds()
        {
            float previous = PfeRemoteProjectileRules.DecalFrameRoll(0UL);
            int changes = 0;
            for (ulong i = 1UL; i <= 16UL; i++)
            {
                float roll = PfeRemoteProjectileRules.DecalFrameRoll(i);
                if (roll != previous) changes++;
                previous = roll;
            }

            Assert.That(changes, Is.GreaterThanOrEqualTo(14),
                "Consecutive rounds must not walk through consecutive frames.");
        }
    }
}
