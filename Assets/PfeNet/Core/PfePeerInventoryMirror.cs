using System.Collections.Generic;
using PFE.Sim.Replication;
using PFE.Systems.Inventory;
using PFE.Systems.Weapons;

namespace PFE.Net
{
    /// <summary>
    /// The host's copy of what one peer owns: a working mirror of that peer's inventory, kept from the
    /// loadout they announce and from the loot events the host itself arbitrates.
    ///
    /// <para><b>Why the host needs this at all.</b> Three source comments recorded the same gap: a
    /// drop is "the client's word" because there is nothing to check it against, the weapon mount
    /// "cannot honestly spend the peer's ammo" because the ammo is on another machine, and container
    /// opens skip perk rolls for the same reason. All three are the same missing object — a host-side
    /// inventory. This is it.</para>
    ///
    /// <para><b>What it is not.</b> Not a <c>GameInventory</c>: no mass, no favourite slots, no
    /// instance identity, and no claim to be authoritative about anything the host has not seen a
    /// message for. It is a <i>cache of announcements plus host-side deltas</i>, which is the strongest
    /// thing the host can honestly hold while characters live on the clients. It answers exactly two
    /// questions — "does this peer have N of X" and "how many rounds of Y are left" — and a design that
    /// makes it answer more will drift from the client's real inventory the first time a system
    /// changes items without telling the wire.</para>
    ///
    /// <para><b>Threading.</b> Touch it from the sim/render thread only, like every other net state
    /// here; it holds plain dictionaries and does no locking.</para>
    /// </summary>
    public sealed class PfePeerInventoryMirror : IAmmoSource, IWeaponInstanceSource
    {
        private readonly Dictionary<string, int> _items = new Dictionary<string, int>();
        private readonly Dictionary<string, int> _weapons = new Dictionary<string, int>();
        private readonly Dictionary<string, int> _armors = new Dictionary<string, int>();

        /// <summary>
        /// The per-instance numbers of each announced weapon — its tier and its wear. Keyed by the same
        /// id as <see cref="_weapons"/>, and kept apart from it on purpose: the quantity bag answers
        /// "how many", which is a spendable count, while these two answer "which gun", which is what
        /// <c>WeaponVariantStats.Effective</c> and <c>WeaponWearMath.Breaking</c> read.
        ///
        /// <para><b>They arrive on the wire already and used to be dropped.</b>
        /// <c>PfePeerLoadoutBuilder.ToWeapons</c> has written <c>Variant</c> and <c>Condition</c> into
        /// <c>SimPeerItemStack</c> since the loadout kind landed, and <see cref="Fill"/> kept only the
        /// summed quantity — so the host armed every peer with the base tier at full durability while
        /// the peer was carrying a worn tier-1 gun. Spread, pellet count, recoil frames and the
        /// breaking multiplier all follow those two numbers, which is why the divergence showed up as
        /// "my bullets go somewhere else" rather than as an inventory problem.</para>
        /// </summary>
        private readonly Dictionary<string, WeaponInstance> _weaponInstances =
            new Dictionary<string, WeaponInstance>();

        /// <summary>One announced weapon instance. A private struct so the two numbers travel together
        /// and a future third field cannot be added to only one of the two lookups.</summary>
        private struct WeaponInstance
        {
            public int Variant;
            public float Condition;
        }

        /// <summary>The revision of the announcement this mirror was built from. 0 = never announced.</summary>
        public uint Revision { get; private set; }

        /// <summary>Distinct item ids held (not the sum of quantities).</summary>
        public int ItemKindCount => _items.Count;
        public int WeaponKindCount => _weapons.Count;
        public int ArmorKindCount => _armors.Count;

        /// <summary>Announcements applied. The readback that separates "the peer never sent one" from
        /// "the host received it and dropped it".</summary>
        public int AppliedAnnouncements { get; private set; }

        /// <summary>Drops refused because the peer did not have the item. Each one is an item that
        /// would previously have been conjured onto the floor.</summary>
        public int RefusedDrops { get; private set; }

        /// <summary>
        /// Rebuild from a full announcement. A replace, not a merge: the announcement is the peer's
        /// whole inventory, and merging would keep the ghosts of items they have since used.
        /// </summary>
        public void Replace(in SimPeerLoadout loadout)
        {
            _items.Clear();
            _weapons.Clear();
            _armors.Clear();
            _weaponInstances.Clear();

            Fill(_items, loadout.Items);
            Fill(_weapons, loadout.Weapons);
            Fill(_armors, loadout.Armors);
            FillWeaponInstances(loadout.Weapons);

            Revision = loadout.Revision;
            AppliedAnnouncements++;
        }

        private static void Fill(Dictionary<string, int> into, SimPeerItemStack[] rows)
        {
            if (rows == null) return;
            for (int i = 0; i < rows.Length; i++)
            {
                SimPeerItemStack row = rows[i];
                if (string.IsNullOrEmpty(row.Id) || row.Quantity <= 0) continue;

                // Duplicate ids are summed rather than overwritten: the client's save can legitimately
                // carry the same id twice (a weapon at two conditions), and the host only ever needs
                // the total it may spend.
                into.TryGetValue(row.Id, out int existing);
                into[row.Id] = existing + row.Quantity;
            }
        }

        /// <summary>
        /// Keep the tier and wear of each announced weapon. <b>First row wins</b>, and that is the
        /// deliberate half: the quantity bag sums duplicates because a second copy is spendable, but
        /// there is exactly one gun in hand, and the client's own save orders its weapon list with the
        /// equipped one first (<c>GameInventorySaveData.weapons</c> is written in inventory order). A
        /// last-wins rule would silently arm the host with a spare in the bag instead.
        /// </summary>
        private void FillWeaponInstances(SimPeerItemStack[] rows)
        {
            if (rows == null) return;
            for (int i = 0; i < rows.Length; i++)
            {
                SimPeerItemStack row = rows[i];
                if (string.IsNullOrEmpty(row.Id) || row.Quantity <= 0) continue;
                if (_weaponInstances.ContainsKey(row.Id)) continue;

                _weaponInstances[row.Id] = new WeaponInstance
                {
                    Variant = row.Variant < 0 ? 0 : row.Variant,
                    // A negative condition is not "very worn", it is a malformed row: the reader
                    // already refuses non-finite values, and 0 is the documented "nothing announced".
                    Condition = row.Condition > 0f ? row.Condition : 0f,
                };
            }
        }

        // ── IWeaponInstanceSource: which gun, and how worn ──────────────────────────────────

        /// <inheritdoc/>
        public bool TryGetWeaponInstance(string weaponId, out int variant, out float condition)
        {
            variant = 0;
            condition = 0f;

            if (string.IsNullOrEmpty(weaponId)) return false;
            if (!_weaponInstances.TryGetValue(weaponId, out WeaponInstance instance)) return false;

            variant = instance.Variant;
            condition = instance.Condition;
            return true;
        }

        // ── IAmmoSource: the mount spends the peer's rounds ─────────────────────────────────────

        /// <inheritdoc/>
        public int GetAmmoCount(string ammoType)
        {
            if (string.IsNullOrEmpty(ammoType)) return 0;
            return _items.TryGetValue(ammoType, out int quantity) ? quantity : 0;
        }

        /// <inheritdoc/>
        public int ConsumeAmmo(string ammoType, int amount)
        {
            if (string.IsNullOrEmpty(ammoType) || amount <= 0) return 0;
            if (!_items.TryGetValue(ammoType, out int have) || have <= 0) return 0;

            int spent = amount < have ? amount : have;
            int left = have - spent;
            if (left > 0) _items[ammoType] = left;
            else _items.Remove(ammoType);

            return spent;
        }

        // ── Validation of host-arbitrated loot ─────────────────────────────────────────────────

        /// <summary>
        /// Whether the peer holds at least <paramref name="quantity"/> of an id. A null or empty id is
        /// never held — a drop with no item id is malformed, not a request for zero of something.
        /// </summary>
        public bool Has(string itemId, bool isWeapon, int quantity)
        {
            if (string.IsNullOrEmpty(itemId) || quantity <= 0) return false;
            return TryFindBag(itemId, isWeapon, out Dictionary<string, int> bag, out int have)
                && have >= quantity;
        }

        /// <summary>
        /// Spend <paramref name="quantity"/> of an id, or refuse and change nothing.
        ///
        /// <para><b>All-or-nothing on purpose.</b> A partial consume would let a peer drop five of an
        /// item they own two of, spawning three items out of nothing — the exact duplication the check
        /// exists to stop. The caller either gets a validated drop or a counted refusal.</para>
        /// </summary>
        public bool TryConsume(string itemId, bool isWeapon, int quantity)
        {
            if (!TryFindBag(itemId, isWeapon, out Dictionary<string, int> bag, out int have)
                || quantity <= 0 || have < quantity)
            {
                return false;
            }

            int left = have - quantity;
            if (left > 0) bag[itemId] = left;
            else bag.Remove(itemId);

            return true;
        }

        /// <summary>
        /// Credit an item the host itself granted. Called after a successful grant send, because the
        /// host has already despawned the floor drop at that point: not crediting it would leave the
        /// mirror believing the peer never picked it up, and their next drop of that item would be
        /// refused.
        /// </summary>
        public void Credit(string itemId, bool isWeapon, int quantity)
        {
            if (string.IsNullOrEmpty(itemId) || quantity <= 0) return;

            Dictionary<string, int> bag = isWeapon ? _weapons : _items;
            bag.TryGetValue(itemId, out int have);
            bag[itemId] = have + quantity;
        }

        /// <summary>Count a refused drop. Separate from <see cref="TryConsume"/> so the refusal is
        /// counted at the one place that decides it, and the reason stays visible on the overlay.</summary>
        public void NoteRefusedDrop() => RefusedDrops++;

        /// <summary>
        /// Locate the bag an id lives in. Armour is a third bag in the client's inventory but the drop
        /// message only distinguishes weapon from everything else, so a non-weapon lookup checks items
        /// first and armour second — otherwise an armour piece could never be dropped at all, and the
        /// check would refuse a legitimate action rather than a duplication.
        /// </summary>
        private bool TryFindBag(string itemId, bool isWeapon, out Dictionary<string, int> bag, out int have)
        {
            bag = null;
            have = 0;

            if (string.IsNullOrEmpty(itemId)) return false;

            if (isWeapon)
            {
                bag = _weapons;
                return bag.TryGetValue(itemId, out have);
            }

            if (_items.TryGetValue(itemId, out have))
            {
                bag = _items;
                return true;
            }

            if (_armors.TryGetValue(itemId, out have))
            {
                bag = _armors;
                return true;
            }

            return false;
        }
    }
}
