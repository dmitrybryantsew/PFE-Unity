using System.Collections.Generic;
using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Systems.Inventory;

namespace PFE.Tests.EditMode.Systems.Inventory
{
    /// <summary>
    /// Pins the vault page's pure transfer rules — <see cref="PipVaultLogic"/> — line for line against
    /// <c>PipPageVault.as</c>.
    ///
    /// <para><b>Why a fixture per rule and not one per method.</b> Each rule is a small branch pile —
    /// the clamp's two bounds, the checkAmmo respect gate, the dump whitelist — and a branch that is
    /// never observed going red is a branch that is not there. Every case below names the Oracle line
    /// it stands on, so a diff against <c>PipPageVault.as</c> stays a reading exercise.</para>
    ///
    /// <para><b>These run offline.</b> The probes are plain structs; no definition, no bag, no scene —
    /// the whole rule runs against the shipped assembly from a shell.</para>
    /// </summary>
    [TestFixture]
    public class PipVaultLogicTests
    {
        // ── ClampedDelta — the chKol port (PipPageVault.as:170-188) ──────────

        [Test]
        public void ClampedDelta_RequestingMoreThanCarried_MovesOnlyCarried()
        {
            // :179-181 — `if(param2 > kol) param2 = kol;`
            Assert.AreEqual(12, PipVaultLogic.ClampedDelta(carried: 12, stored: 3, requestedStored: 50));
        }

        [Test]
        public void ClampedDelta_RequestingBelowZero_MovesOnlyStored()
        {
            // :183-185 — `if(param2 < -vault) param2 = -vault;`
            Assert.AreEqual(-3, PipVaultLogic.ClampedDelta(carried: 12, stored: 3, requestedStored: -10));
        }

        [Test]
        public void ClampedDelta_RequestingWithinRange_MovesExactlyTheAsk()
        {
            Assert.AreEqual(5, PipVaultLogic.ClampedDelta(carried: 12, stored: 3, requestedStored: 8));
            Assert.AreEqual(-2, PipVaultLogic.ClampedDelta(carried: 12, stored: 3, requestedStored: 1));
        }

        [Test]
        public void ClampedDelta_RequestingTheCurrentValue_MovesNothing()
        {
            Assert.AreEqual(0, PipVaultLogic.ClampedDelta(carried: 12, stored: 3, requestedStored: 3));
        }

        [Test]
        public void ClampedDelta_AllIn_AllOut_AreTheOracleClickPair()
        {
            // itemClick passes int.MAX_VALUE, itemRightClick passes 0 (:225-243).
            Assert.AreEqual(12, PipVaultLogic.ClampedDelta(carried: 12, stored: 3, requestedStored: int.MaxValue));
            Assert.AreEqual(-3, PipVaultLogic.ClampedDelta(carried: 12, stored: 3, requestedStored: 0));
        }

        // ── ResolveMatchId — checkAmmo's @base resolution (:246-254) ─────────

        [Test]
        public void ResolveMatchId_AmmoWithBase_MatchesByBase()
        {
            // :250-253 — `tip == "a" && @base.length()` switches the match to the base id.
            Assert.AreEqual("w10", PipVaultLogic.ResolveMatchId("a", "w10_p", "w10", hasBase: true));
        }

        [Test]
        public void ResolveMatchId_AmmoWithoutBase_MatchesByOwnId()
        {
            Assert.AreEqual("w10_p", PipVaultLogic.ResolveMatchId("a", "w10_p", "", hasBase: false));
        }

        [Test]
        public void ResolveMatchId_NonAmmo_MatchesByOwnIdEvenWithBase()
        {
            // The base switch is gated on tip == "a" — an explosive with @base keeps its own id.
            Assert.AreEqual("grenade", PipVaultLogic.ResolveMatchId("e", "grenade", "w10", hasBase: true));
        }

        // ── IsAmmoForCarriedWeapon — checkAmmo (:246-272) ────────────────────

        private static readonly IReadOnlyList<PipVaultWeaponProbe> NoWeapons =
            new List<PipVaultWeaponProbe>();

        [Test]
        public void CheckAmmo_NoWeapons_NeverMatches()
        {
            Assert.IsFalse(PipVaultLogic.IsAmmoForCarriedWeapon("w10", NoWeapons));
        }

        [Test]
        public void CheckAmmo_AmmoBaseMatch_KeepsTheRound()
        {
            // :264-266 — `_loc2_ == _loc3_.ammoBase`.
            var probes = new List<PipVaultWeaponProbe>
            {
                new PipVaultWeaponProbe("pistol", (int)WeaponType.Guns, "w10", (int)WeaponRespect.Active),
            };
            Assert.IsTrue(PipVaultLogic.IsAmmoForCarriedWeapon("w10", probes));
        }

        [Test]
        public void CheckAmmo_ThrownWeaponIdMatch_KeepsTheRound()
        {
            // :260-262 — `tip == 4 && _loc2_ == weapon.id`: a thrown weapon's round IS its id.
            var probes = new List<PipVaultWeaponProbe>
            {
                new PipVaultWeaponProbe("grenade", (int)WeaponType.Thrown, "", (int)WeaponRespect.Active),
            };
            Assert.IsTrue(PipVaultLogic.IsAmmoForCarriedWeapon("grenade", probes));
        }

        [Test]
        public void CheckAmmo_ThrownMatch_AlsoMatchesByAmmoBase()
        {
            // The oracle's two tests are independent: the ammoBase line (:264-266) has no `tip != 4`
            // gate, so a thrown weapon whose row carries an ammoBase keeps that base's rounds too.
            var probes = new List<PipVaultWeaponProbe>
            {
                new PipVaultWeaponProbe("grenade", (int)WeaponType.Thrown, "w10", (int)WeaponRespect.Active),
            };
            Assert.IsTrue(PipVaultLogic.IsAmmoForCarriedWeapon("w10", probes));
        }

        [Test]
        public void CheckAmmo_RespectGate_HiddenAndSchemeOnly_DoNotKeep()
        {
            // :258 — only respect 0 and 2 feed from the bag.
            var probes = new List<PipVaultWeaponProbe>
            {
                new PipVaultWeaponProbe("a", (int)WeaponType.Guns, "w10", (int)WeaponRespect.Hidden),
                new PipVaultWeaponProbe("b", (int)WeaponType.Guns, "w10", (int)WeaponRespect.SchemeOnly),
            };
            Assert.IsFalse(PipVaultLogic.IsAmmoForCarriedWeapon("w10", probes));
        }

        [Test]
        public void CheckAmmo_RespectGate_OneCarrierAmongOthers_IsEnough()
        {
            // The loop returns true on ANY match — a favorited carrier (respect 2) keeps the round
            // even while a hidden copy of another weapon does not.
            var probes = new List<PipVaultWeaponProbe>
            {
                new PipVaultWeaponProbe("hidden", (int)WeaponType.Guns, "w9", (int)WeaponRespect.Hidden),
                new PipVaultWeaponProbe("fav", (int)WeaponType.Guns, "w10", (int)WeaponRespect.Favorited),
            };
            Assert.IsTrue(PipVaultLogic.IsAmmoForCarriedWeapon("w10", probes));
        }

        [Test]
        public void CheckAmmo_NullWeapons_NeverMatches()
        {
            Assert.IsFalse(PipVaultLogic.IsAmmoForCarriedWeapon("w10", null));
            Assert.IsFalse(PipVaultLogic.IsAmmoForCarriedWeapon(null,
                new List<PipVaultWeaponProbe>
                {
                    new PipVaultWeaponProbe("pistol", (int)WeaponType.Guns, "w10", (int)WeaponRespect.Active),
                }));
        }

        // ── NeedsAmmoCheck — sbrosHlam's gated tips (:286-291) ───────────────

        [Test]
        public void NeedsAmmoCheck_OnlyAmmoExplosivesAndWeaponComponents()
        {
            Assert.IsTrue(PipVaultLogic.NeedsAmmoCheck("a"));
            Assert.IsTrue(PipVaultLogic.NeedsAmmoCheck("e"));
            Assert.IsTrue(PipVaultLogic.NeedsAmmoCheck("compw"));

            Assert.IsFalse(PipVaultLogic.NeedsAmmoCheck("food"));
            Assert.IsFalse(PipVaultLogic.NeedsAmmoCheck("valuables"));
            Assert.IsFalse(PipVaultLogic.NeedsAmmoCheck(""));
            Assert.IsFalse(PipVaultLogic.NeedsAmmoCheck(null));
        }

        // ── KeepsInBagOnDump — sbrosHlam's whitelist (:281) ──────────────────

        [Test]
        public void DumpWhitelist_FoodBooksSpherasValuables_AlwaysStay()
        {
            Assert.IsTrue(PipVaultLogic.KeepsInBagOnDump("food", keep: false));
            Assert.IsTrue(PipVaultLogic.KeepsInBagOnDump("book", keep: false));
            Assert.IsTrue(PipVaultLogic.KeepsInBagOnDump("sphera", keep: false));
            Assert.IsTrue(PipVaultLogic.KeepsInBagOnDump("valuables", keep: false));
        }

        [Test]
        public void DumpWhitelist_KeepFlag_StaysToo()
        {
            // :96-99 — `@keep > 0` marks the row; the port's reader cannot supply it yet (named gap),
            // but the rule must honour it the day an importer carries it.
            Assert.IsTrue(PipVaultLogic.KeepsInBagOnDump("compa", keep: true));
        }

        [Test]
        public void DumpWhitelist_EverythingElse_Dumps()
        {
            Assert.IsFalse(PipVaultLogic.KeepsInBagOnDump("compa", keep: false));
            Assert.IsFalse(PipVaultLogic.KeepsInBagOnDump("med", keep: false));
            Assert.IsFalse(PipVaultLogic.KeepsInBagOnDump("him", keep: false));
        }

        // ── IsEquippedGear — the stash guard's decision half ─────────────────

        [Test]
        public void IsEquippedGear_TheEquippedWeapon_Refuses()
        {
            Assert.IsTrue(PipVaultLogic.IsEquippedGear("pistol10", "pistol10", ""));
        }

        [Test]
        public void IsEquippedGear_TheEquippedArmor_Refuses()
        {
            Assert.IsTrue(PipVaultLogic.IsEquippedGear("battlesaddle", "", "battlesaddle"));
        }

        [Test]
        public void IsEquippedGear_AnyOtherId_Passes()
        {
            Assert.IsFalse(PipVaultLogic.IsEquippedGear("pistol10", "other", "battlesaddle"));
            Assert.IsFalse(PipVaultLogic.IsEquippedGear("pistol10", "", ""));
        }

        [Test]
        public void IsEquippedGear_EmptyId_Passes()
        {
            // The guard must not fire on an empty id — a null row is "nothing to stash", which the
            // existence checks refuse, not the equipped guard.
            Assert.IsFalse(PipVaultLogic.IsEquippedGear(null, "pistol10", ""));
            Assert.IsFalse(PipVaultLogic.IsEquippedGear("", "pistol10", ""));
        }

        [Test]
        public void IsEquippedGear_SameIdOnBothHands_Refuses()
        {
            // A weapon id and an armour id cannot collide in the shipped data, but the rule is an
            // OR: matching either equipped id refuses.
            Assert.IsTrue(PipVaultLogic.IsEquippedGear("x", "x", "x"));
        }
    }
}
