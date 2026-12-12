using NUnit.Framework;
using PFE.Net;
using PFE.Sim.Replication;

namespace PFE.Tests.EditMode.Core
{
    /// <summary>
    /// The host's copy of a peer's inventory: what makes a drop checkable and ammo spendable.
    ///
    /// <para><b>Why this is worth a fixture.</b> Three separate source comments recorded the same
    /// missing object — a drop was "the client's word", the mount could not spend the peer's ammo, and
    /// container rolls skipped perks. All three now read this mirror, so a bug here is not a cosmetic
    /// counter: it either lets a peer conjure items or refuses a legitimate drop, and both look like
    /// "multiplayer is haunted" from the player's side.</para>
    /// </summary>
    [TestFixture]
    public sealed class PfePeerInventoryMirrorTests
    {
        private static SimPeerLoadout LoadoutWith(int ammo, int stimpaks, int weapons = 1)
        {
            return new SimPeerLoadout
            {
                Revision = 3,
                Level = 5,
                MaxHp = 120f,
                MaxMana = 100f,
                OrganMaxHp = 120f,
                Items = new[]
                {
                    new SimPeerItemStack { Id = "10mm", Quantity = ammo, Condition = 1f },
                    new SimPeerItemStack { Id = "stimpak", Quantity = stimpaks, Condition = 1f },
                },
                Weapons = new[]
                {
                    new SimPeerItemStack { Id = "pistol10mm", Quantity = weapons, Condition = 90f },
                },
                Armors = new[]
                {
                    new SimPeerItemStack { Id = "leather_armor", Quantity = 1, Condition = 50f },
                },
            };
        }

        [Test]
        public void Replace_RebuildsRatherThanMerging()
        {
            var mirror = new PfePeerInventoryMirror();
            mirror.Replace(LoadoutWith(ammo: 100, stimpaks: 5));

            Assert.AreEqual(100, mirror.GetAmmoCount("10mm"));
            Assert.AreEqual(5, mirror.GetAmmoCount("stimpak"));

            // The peer used their stimpaks and sent a new sheet. A merge would keep the ghosts and the
            // host would happily grant drops of items that no longer exist.
            mirror.Replace(LoadoutWith(ammo: 40, stimpaks: 0));

            Assert.AreEqual(40, mirror.GetAmmoCount("10mm"));
            Assert.AreEqual(0, mirror.GetAmmoCount("stimpak"));
            Assert.AreEqual(3u, mirror.Revision, "the mirror must remember which announcement it holds");
            Assert.AreEqual(2, mirror.AppliedAnnouncements);
        }

        [Test]
        public void ConsumeAmmo_SpendsOnlyWhatIsHeld()
        {
            var mirror = new PfePeerInventoryMirror();
            mirror.Replace(LoadoutWith(ammo: 10, stimpaks: 1));

            // Returns the number REMOVED, not the number left: the mount has to know how many rounds it
            // actually got before it can decide whether the shot is possible.
            Assert.AreEqual(4, mirror.ConsumeAmmo("10mm", 4));
            Assert.AreEqual(6, mirror.GetAmmoCount("10mm"));

            // Asking for more than is left yields the remainder, not the request: the mount must see
            // how many rounds it actually got.
            Assert.AreEqual(6, mirror.ConsumeAmmo("10mm", 50));
            Assert.AreEqual(0, mirror.GetAmmoCount("10mm"));

            // And an empty bag refuses silently rather than going negative.
            Assert.AreEqual(0, mirror.ConsumeAmmo("10mm", 1));
            Assert.AreEqual(0, mirror.GetAmmoCount("10mm"));
        }

        [Test]
        public void ConsumeAmmo_IgnoresAnUnknownOrEmptyType()
        {
            var mirror = new PfePeerInventoryMirror();
            mirror.Replace(LoadoutWith(ammo: 5, stimpaks: 1));

            Assert.AreEqual(0, mirror.ConsumeAmmo(null, 1));
            Assert.AreEqual(0, mirror.ConsumeAmmo(string.Empty, 1));
            Assert.AreEqual(0, mirror.ConsumeAmmo("fusion_cell", 1));
            Assert.AreEqual(0, mirror.ConsumeAmmo("10mm", 0));
            Assert.AreEqual(0, mirror.ConsumeAmmo("10mm", -3));
            Assert.AreEqual(5, mirror.GetAmmoCount("10mm"), "a refused spend must not touch the bag");
        }

        [Test]
        public void TryConsume_IsAllOrNothing()
        {
            var mirror = new PfePeerInventoryMirror();
            mirror.Replace(LoadoutWith(ammo: 100, stimpaks: 2));

            Assert.IsFalse(mirror.TryConsume("stimpak", isWeapon: false, quantity: 5),
                "dropping five of an item you own two of is the duplication this check exists for");
            Assert.AreEqual(2, mirror.GetAmmoCount("stimpak"), "a refused drop must not partially spend");

            Assert.IsTrue(mirror.TryConsume("stimpak", isWeapon: false, quantity: 2));
            Assert.AreEqual(0, mirror.GetAmmoCount("stimpak"));
        }

        [Test]
        public void TryConsume_SeparatesWeaponsFromItems()
        {
            var mirror = new PfePeerInventoryMirror();
            mirror.Replace(LoadoutWith(ammo: 10, stimpaks: 1));

            // The same id in the wrong bag is not ownership: a peer cannot drop a weapon they only hold
            // as an item row, or the host would spawn a gun out of a repair kit.
            Assert.IsFalse(mirror.TryConsume("pistol10mm", isWeapon: false, quantity: 1));
            Assert.IsTrue(mirror.TryConsume("pistol10mm", isWeapon: true, quantity: 1));
        }

        [Test]
        public void TryConsume_FindsArmourByTheNonWeaponLookup()
        {
            var mirror = new PfePeerInventoryMirror();
            mirror.Replace(LoadoutWith(ammo: 1, stimpaks: 1));

            // The drop message only says "weapon or not", so armour has to be reachable through the
            // non-weapon path or it could never be dropped at all.
            Assert.IsTrue(mirror.TryConsume("leather_armor", isWeapon: false, quantity: 1));
            Assert.IsFalse(mirror.TryConsume("leather_armor", isWeapon: false, quantity: 1),
                "one piece was held and one was spent");
        }

        [Test]
        public void Credit_AddsToTheBagTheItemBelongsTo()
        {
            var mirror = new PfePeerInventoryMirror();
            mirror.Replace(LoadoutWith(ammo: 10, stimpaks: 0));

            // A granted pickup: the host already despawned the floor drop, so without the credit the
            // peer's next drop of the same item would look like a duplication.
            mirror.Credit("stimpak", isWeapon: false, quantity: 3);
            mirror.Credit("10mm", isWeapon: false, quantity: 50);
            mirror.Credit("shotgun", isWeapon: true, quantity: 1);

            Assert.AreEqual(3, mirror.GetAmmoCount("stimpak"));
            Assert.AreEqual(60, mirror.GetAmmoCount("10mm"));
            Assert.IsTrue(mirror.TryConsume("shotgun", isWeapon: true, quantity: 1));
        }

        [Test]
        public void Credit_IgnoresAnEmptyIdOrNonPositiveQuantity()
        {
            var mirror = new PfePeerInventoryMirror();
            mirror.Replace(LoadoutWith(ammo: 1, stimpaks: 1));

            mirror.Credit(null, isWeapon: false, quantity: 5);
            mirror.Credit(string.Empty, isWeapon: false, quantity: 5);
            mirror.Credit("10mm", isWeapon: false, quantity: 0);
            mirror.Credit("10mm", isWeapon: false, quantity: -5);

            Assert.AreEqual(1, mirror.GetAmmoCount("10mm"), "no phantom credit");
        }

        [Test]
        public void RefusedDrops_AreCounted()
        {
            var mirror = new PfePeerInventoryMirror();
            mirror.Replace(LoadoutWith(ammo: 1, stimpaks: 0));

            mirror.NoteRefusedDrop();
            mirror.NoteRefusedDrop();

            Assert.AreEqual(2, mirror.RefusedDrops,
                "a refusal nobody counts is indistinguishable from a drop the host never saw");
        }

        [Test]
        public void AnUnannouncedMirrorHoldsNothing()
        {
            // The host validates a drop only when the mirror has been announced (Revision != 0). This
            // pins the state that check reads, so "no announcement" can never look like "empty bag".
            var mirror = new PfePeerInventoryMirror();

            Assert.AreEqual(0u, mirror.Revision);
            Assert.AreEqual(0, mirror.GetAmmoCount("10mm"));
            Assert.IsFalse(mirror.Has("10mm", isWeapon: false, quantity: 1));
        }

        [Test]
        public void DuplicateIdsAreSummed()
        {
            var mirror = new PfePeerInventoryMirror();
            mirror.Replace(new SimPeerLoadout
            {
                Revision = 1,
                Level = 1,
                MaxHp = 1f,
                MaxMana = 1f,
                OrganMaxHp = 1f,
                Items = new[]
                {
                    new SimPeerItemStack { Id = "10mm", Quantity = 30, Condition = 1f },
                    new SimPeerItemStack { Id = "10mm", Quantity = 12, Condition = 1f },
                },
            });

            // The client's save can carry the same id twice (two conditions of one gun's ammo), and the
            // host only ever needs the total it may spend.
            Assert.AreEqual(42, mirror.GetAmmoCount("10mm"));
        }

        // ── Which gun, and how worn ───────────────────────────────────────────────────────────
        //
        // `PfePeerLoadoutBuilder.ToWeapons` has always written the weapon's tier and its durability
        // into `SimPeerItemStack.Variant`/`Condition`, and this mirror used to keep only the summed
        // quantity. The host therefore armed every peer with the BASE tier at FULL durability while
        // the peer carried the tier it had picked up and the wear it had earned — and both numbers
        // feed the spread: the tier overrides `deviation`/`projectilesPerShot`/`recoilFrames`, and the
        // wear is `WeaponWearMath.Breaking`, the 0..1 fraction that scales spread by up to 3x.

        private static SimPeerLoadout LoadoutWithWeapon(string weaponId, int variant, float condition)
        {
            return new SimPeerLoadout
            {
                Revision = 4,
                Level = 5,
                MaxHp = 120f,
                MaxMana = 100f,
                OrganMaxHp = 120f,
                Items = new SimPeerItemStack[0],
                Weapons = new[]
                {
                    new SimPeerItemStack
                    {
                        Id = weaponId,
                        Quantity = 12,
                        Variant = variant,
                        Condition = condition,
                    },
                },
                Armors = new SimPeerItemStack[0],
            };
        }

        [Test]
        public void Replace_KeepsTheWeaponsTierAndWear()
        {
            var mirror = new PfePeerInventoryMirror();
            mirror.Replace(LoadoutWithWeapon("pistol10mm", variant: 1, condition: 73f));

            Assert.IsTrue(mirror.TryGetWeaponInstance("pistol10mm", out int variant, out float condition),
                "the announced instance must survive the mirror, or the host arms a different gun");
            Assert.AreEqual(1, variant, "a tier-1 gun must not be mounted as the base row");
            Assert.AreEqual(73f, condition, "the wear is the spread multiplier's input");
        }

        [Test]
        public void TryGetWeaponInstance_IsFalseForAnIdThePeerNeverAnnounced()
        {
            var mirror = new PfePeerInventoryMirror();
            mirror.Replace(LoadoutWithWeapon("pistol10mm", variant: 0, condition: 90f));

            Assert.IsFalse(mirror.TryGetWeaponInstance("minigun", out int variant, out float condition),
                "an id the peer does not hold has no instance numbers to report");
            Assert.AreEqual(0, variant);
            Assert.AreEqual(0f, condition, "0 is the documented 'nothing announced', not 'broken'");
        }

        [Test]
        public void TryGetWeaponInstance_RefusesAnEmptyId()
        {
            var mirror = new PfePeerInventoryMirror();
            mirror.Replace(LoadoutWithWeapon("pistol10mm", variant: 0, condition: 90f));

            Assert.IsFalse(mirror.TryGetWeaponInstance(null, out _, out _));
            Assert.IsFalse(mirror.TryGetWeaponInstance(string.Empty, out _, out _));
        }

        [Test]
        public void Replace_DropsTheInstancesOfWeaponsThePeerNoLongerHolds()
        {
            var mirror = new PfePeerInventoryMirror();
            mirror.Replace(LoadoutWithWeapon("pistol10mm", variant: 1, condition: 40f));

            // The peer swapped guns. A merge would leave the old tier behind and the host would arm a
            // weapon the peer is not holding — the same "ghost of an item they have since used" the
            // quantity bag already avoids by replacing.
            mirror.Replace(LoadoutWithWeapon("rifle", variant: 0, condition: 100f));

            Assert.IsFalse(mirror.TryGetWeaponInstance("pistol10mm", out _, out _),
                "the previous announcement's weapon must not survive a replace");
            Assert.IsTrue(mirror.TryGetWeaponInstance("rifle", out int variant, out float condition));
            Assert.AreEqual(0, variant);
            Assert.AreEqual(100f, condition);
        }

        [Test]
        public void Replace_KeepsTheFirstRowOfADuplicatedWeaponId()
        {
            // Two copies of the same gun at different tiers. The quantity bag SUMS them because both
            // are spendable, but only one is in hand: the client writes its weapons in inventory
            // order, equipped first, so the first row is the gun being fired. Last-wins would arm the
            // host with the spare in the bag.
            var mirror = new PfePeerInventoryMirror();
            mirror.Replace(new SimPeerLoadout
            {
                Revision = 5,
                Level = 5,
                MaxHp = 120f,
                MaxMana = 100f,
                OrganMaxHp = 120f,
                Weapons = new[]
                {
                    new SimPeerItemStack { Id = "pistol10mm", Quantity = 12, Variant = 1, Condition = 30f },
                    new SimPeerItemStack { Id = "pistol10mm", Quantity = 12, Variant = 0, Condition = 100f },
                },
            });

            Assert.IsTrue(mirror.TryGetWeaponInstance("pistol10mm", out int variant, out float condition));
            Assert.AreEqual(1, variant, "the equipped (first) row wins");
            Assert.AreEqual(30f, condition);

            // And the two bags stay separate: a weapon's Quantity is its magazine, which is not reserve
            // ammo and must not be spendable as rounds. This is the control that the instance bag was
            // not quietly routed through the ammo bag.
            Assert.AreEqual(0, mirror.GetAmmoCount("pistol10mm"),
                "a weapon's Quantity is its magazine, not reserve ammo; reserve stays under the ammo id");
        }

        [Test]
        public void AWeaponWithNoAnnouncedWearReadsAsNoWear()
        {
            // A zero condition is what a malformed or older row degrades to. The mount must read it as
            // "nothing announced" and keep the definition's full durability, not as "broken".
            var mirror = new PfePeerInventoryMirror();
            mirror.Replace(LoadoutWithWeapon("pistol10mm", variant: 0, condition: 0f));

            Assert.IsTrue(mirror.TryGetWeaponInstance("pistol10mm", out _, out float condition));
            Assert.AreEqual(0f, condition);
        }
    }
}
