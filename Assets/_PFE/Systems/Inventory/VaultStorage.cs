using System;
using System.Collections.Generic;
using PFE.Data.Definitions;

namespace PFE.Systems.Inventory
{
    /// <summary>
    /// The read side of the Oracle's <c>checkAmmo</c> (<c>PipPageVault.as:246-272</c>) in plain data.
    ///
    /// <para><b>Why a struct and not <see cref="GameWeaponInstance"/>.</b> The rule branches on four
    /// fields — <c>id</c>, <c>tip</c>, <c>ammoBase</c>, <c>respect</c> — and a fixture cannot build a
    /// <c>GameWeaponInstance</c> without a definition asset. The probe is those four fields, so the dump
    /// rule runs offline against hand-made weapons exactly as it does against the live bag. The live
    /// reader fills one probe per carried weapon through <see cref="FromInstance"/>.</para>
    ///
    /// <para><b>Field names are the Oracle's.</b> AS3's test is
    /// <c>(_loc3_.tip == 4 &amp;&amp; _loc2_ == _loc3_.id) || _loc2_ == _loc3_.ammoBase</c> over weapons
    /// with <c>respect == 0 || respect == 2</c> — <see cref="Tip"/> keeps AS3's integer tip
    /// (<see cref="WeaponType.Thrown"/> is 4), and <see cref="Respect"/> keeps the raw int so the
    /// Active(0)/Favorited(2) gate is a plain comparison.</para>
    /// </summary>
    public readonly struct PipVaultWeaponProbe
    {
        public PipVaultWeaponProbe(string weaponId, int tip, string ammoBase, int respect)
        {
            WeaponId = weaponId ?? string.Empty;
            Tip = tip;
            AmmoBase = ammoBase ?? string.Empty;
            Respect = respect;
        }

        /// <summary>AS3 <c>Weapon.id</c> — the weapon row's own id.</summary>
        public string WeaponId { get; }

        /// <summary>AS3 <c>Weapon.tip</c> — <see cref="WeaponType"/> as an int; 4 is Thrown.</summary>
        public int Tip { get; }

        /// <summary>AS3 <c>Weapon.ammoBase</c> — the base round this weapon feeds on.</summary>
        public string AmmoBase { get; }

        /// <summary>AS3 <c>Weapon.respect</c> — only 0 (Active) and 2 (Favorited) keep ammo in the bag.</summary>
        public int Respect { get; }

        /// <summary>
        /// The probe for one live weapon instance. A missing weapon row yields an empty id and tip 0,
        /// which can never match a real round — the Oracle's <c>_loc3_ != null</c> guard, carried.
        /// </summary>
        public static PipVaultWeaponProbe FromInstance(GameWeaponInstance weapon)
        {
            if (weapon == null) return new PipVaultWeaponProbe(string.Empty, 0, string.Empty, 0);

            WeaponDefinition row = weapon.WeaponDefinition;
            return new PipVaultWeaponProbe(
                weapon.ItemId,
                row != null ? (int)row.weaponType : 0,
                row != null ? row.ammoType ?? string.Empty : string.Empty,
                (int)weapon.Respect);
        }
    }

    /// <summary>
    /// The pure transfer rules of the Oracle's vault page (<c>fe/inter/PipPageVault.as</c>) —
    /// <c>chKol</c>'s clamp, <c>checkAmmo</c>, and <c>sbrosHlam</c>'s keep/skip predicates — as
    /// functions of their arguments.
    ///
    /// <para><b>Why these three and not the whole page.</b> These are the branches worth pinning:
    /// the clamp decides how much of a stack actually moves, <c>checkAmmo</c> decides what the junk
    /// dump must leave in the bag, and the keep predicate is the dump's whitelist. Everything else in
    /// the page is row plumbing. Each rule names the Oracle line it stands on so a diff against
    /// <c>PipPageVault.as</c> stays a reading exercise rather than a translation.</para>
    /// </summary>
    public static class PipVaultLogic
    {
        /// <summary>
        /// The clamp half of <c>chKol</c> (<c>PipPageVault.as:170-188</c>): the caller asks for a new
        /// vault value, and the Oracle turns that into a delta bounded by what the bag holds on the
        /// up side and what the vault already holds on the down side —
        /// <c>param2 -= vault; if(param2 &gt; kol) param2 = kol; if(param2 &lt; -vault) param2 = -vault;
        /// vault += param2; kol -= param2;</c>.
        ///
        /// <para><b>The returned delta is applied to the vault and negated onto the bag.</b> Asking for
        /// more than the bag has moves everything carried; asking below zero moves everything stored;
        /// asking for the current value moves nothing. The callers (<c>VaultStorage.PutItems</c> /
        /// <c>TakeItems</c>) own the application so the arithmetic and the write stay adjacent.</para>
        /// </summary>
        /// <param name="carried">AS3 <c>kol</c> — what the bag currently holds.</param>
        /// <param name="stored">AS3 <c>vault</c> — what the vault currently holds.</param>
        /// <param name="requestedStored">The new vault value the row asks for (a stepper value, 0, or
        /// <c>int.MaxValue</c> for "all in").</param>
        public static int ClampedDelta(int carried, int stored, int requestedStored)
        {
            int delta = requestedStored - stored;

            // PipPageVault.as:179-181 — `if(param2 > _loc4_.kol) param2 = _loc4_.kol;`
            if (delta > carried) delta = carried;

            // PipPageVault.as:183-185 — `if(param2 < -_loc4_.vault) param2 = -_loc4_.vault;`
            if (delta < -stored) delta = -stored;

            return delta;
        }

        /// <summary>
        /// AS3 <c>checkAmmo</c>'s id resolution (<c>PipPageVault.as:246-254</c>): an ammo row
        /// (<c>tip == "a"</c>) with a <c>@base</c> attribute is matched by its base, everything else by
        /// its own id. AS3 tests <c>@base.length()</c> — presence, not value — which is
        /// <paramref name="hasBase"/> here; the empty-but-present case is the row's own problem and is
        /// preserved rather than second-guessed.
        /// </summary>
        public static string ResolveMatchId(string rawTip, string itemId, string baseId, bool hasBase)
        {
            if (rawTip == ItemTypeId.Ammo && hasBase) return baseId ?? string.Empty;
            return itemId ?? string.Empty;
        }

        /// <summary>
        /// The Oracle's <c>checkAmmo</c> (<c>PipPageVault.as:246-272</c>), probe for probe: a round
        /// stays in the bag when <b>any</b> carried weapon with <c>respect == 0 || respect == 2</c>
        /// either is a thrown weapon (<c>tip == 4</c>) whose id IS the round's match id, or feeds on
        /// that match id as its <c>ammoBase</c>.
        /// </summary>
        /// <param name="matchId">The already-resolved match id — see <see cref="ResolveMatchId"/>.</param>
        public static bool IsAmmoForCarriedWeapon(string matchId, IReadOnlyList<PipVaultWeaponProbe> weapons)
        {
            if (string.IsNullOrEmpty(matchId) || weapons == null) return false;

            for (int i = 0; i < weapons.Count; i++)
            {
                PipVaultWeaponProbe probe = weapons[i];

                // PipPageVault.as:258 — `if(_loc3_.respect == 0 || _loc3_.respect == 2)`. Hidden (1)
                // and scheme-only (3) weapons do not hold their ammo in the bag.
                if (probe.Respect != (int)WeaponRespect.Active && probe.Respect != (int)WeaponRespect.Favorited)
                {
                    continue;
                }

                // PipPageVault.as:260-262 — a thrown weapon's own id is its round.
                if (probe.Tip == (int)WeaponType.Thrown && matchId == probe.WeaponId) return true;

                // PipPageVault.as:264-266 — `if(_loc2_ == _loc3_.ammoBase) return true;`
                if (matchId == probe.AmmoBase) return true;
            }

            return false;
        }

        /// <summary>
        /// The three tips <c>sbrosHlam</c> runs through <c>checkAmmo</c> before dumping
        /// (<c>PipPageVault.as:286-291</c>): ammo (<c>"a"</c>), explosives (<c>"e"</c>) and weapon
        /// components (<c>"compw"</c>). Everything else dumps unconditionally.
        /// </summary>
        public static bool NeedsAmmoCheck(string rawTip)
        {
            return rawTip == ItemTypeId.Ammo
                   || rawTip == ItemTypeId.Expl
                   || rawTip == ItemTypeId.Compw;
        }

        /// <summary>
        /// The equipped-gear guard. AS3 never lists weapons or armour on the vault page, so it has
        /// no line for stashing what is worn; the port refuses — stashing the equipped gun or plate
        /// would leave <c>CurrentWeaponId</c>/<c>CurrentArmorId</c> pointing at a row that left the
        /// bag, and the loadout and the bag would disagree about what is worn. Kept as a named pure
        /// rule so the guard runs (and mutants die) offline; <see cref="VaultStorage"/> calls it at
        /// both put sites.
        /// </summary>
        public static bool IsEquippedGear(string id, string equippedWeaponId, string equippedArmorId)
        {
            if (string.IsNullOrEmpty(id)) return false;
            return id == equippedWeaponId || id == equippedArmorId;
        }

        /// <summary>
        /// <c>sbrosHlam</c>'s whitelist (<c>PipPageVault.as:281</c>): food, books, spheras and
        /// valuables always stay in the bag, and so does anything whose row carries <c>@keep &gt; 0</c>.
        /// </summary>
        ///
        /// <para><b>The <c>@keep</c> flag is a named gap.</b> The port's <see cref="ItemDefinition"/>
        /// does not import <c>@keep</c>, so the live reader passes <c>false</c> and the whitelist works
        /// off the four tips alone — the same shape the Oracle takes for a row with no <c>@keep</c>.</para>
        public static bool KeepsInBagOnDump(string rawTip, bool keep)
        {
            if (keep) return true;
            return rawTip == ItemTypeId.Food
                   || rawTip == ItemTypeId.Book
                   || rawTip == "sphera"
                   || rawTip == "valuables";
        }
    }

    /// <summary>
    /// The camp's storage box — the thing the PipBuck's page 9 transfers into and out of.
    ///
    /// <para><b>What the Oracle stores here, and what it does not.</b> AS3's vault is a per-item count:
    /// <c>inv.items[id].vault</c> rides the SAME item row as the carried count (<c>Invent.as:81</c>),
    /// so stackables stay in the player's bag model and the port keeps them there —
    /// <see cref="GameItemInstance.VaultQuantity"/> is persisted inside the inventory save and is read
    /// by the workbench and <c>checkKol</c> semantics already. This class holds only what that model
    /// cannot: the <b>weapon and armour instances</b> the goal's transfer page also moves. An instance
    /// carries its condition, level, loaded round and respect, so a stashed plasma rifle comes back
    /// exactly as battered — the "preserve runtime condition" half of the work item.</para>
    ///
    /// <para><b>One box per world.</b> The vault object in AS3 is a piece of camp furniture
    /// (<c>AllData.as:5022</c>, <c>allact='vault'</c>), not a per-player bag, so the storage is a
    /// single instance owned by <c>SaveManager</c> and saved on <c>WorldSaveData</c> — see
    /// <c>VaultSaveCodec</c>. The per-player half (stackable counts) rides each player's own
    /// inventory snapshot, which is also where the Oracle keeps it.</para>
    ///
    /// <para><b>Equipped gear is refused, not silently unequipped.</b> AS3 never lists weapons or
    /// armour on the vault page at all, so there is no oracle line for stashing the equipped item;
    /// the goal allows either guard, and refusing keeps the hand and the plate consistent with what
    /// the player sees — a stash that also unequips would be two mutations wearing one click.</para>
    /// </summary>
    public sealed class VaultStorage
    {
        private readonly Dictionary<string, GameWeaponInstance> _weapons =
            new Dictionary<string, GameWeaponInstance>(StringComparer.Ordinal);

        private readonly Dictionary<string, GameArmorInstance> _armors =
            new Dictionary<string, GameArmorInstance>(StringComparer.Ordinal);

        /// <summary>Every weapon instance currently in the box, keyed by weapon id.</summary>
        public IReadOnlyDictionary<string, GameWeaponInstance> Weapons => _weapons;

        /// <summary>Every armour instance currently in the box, keyed by armour id.</summary>
        public IReadOnlyDictionary<string, GameArmorInstance> Armors => _armors;

        /// <summary>Whether the box holds nothing — the <c>VaultSaveCodec.IsEmpty</c> answer.</summary>
        public bool IsEmpty => _weapons.Count == 0 && _armors.Count == 0;

        /// <summary>
        /// Moves a weapon instance from the bag into the box — the row-click "put" the Oracle makes a
        /// <c>kol</c>/<c>vault</c> split, but a weapon has no stack, so the whole instance moves.
        ///
        /// <para><b>Refusals, each a different silent-loss shape if ignored:</b> no bag, an empty id,
        /// the id not in the bag, the weapon already in the box, or the weapon is the equipped one
        /// (<see cref="GameInventory.CurrentWeaponId"/>). Nothing is extracted on a refusal, so the
        /// bag and the hand keep agreeing.</para>
        /// </summary>
        public bool PutWeapon(GameInventory bag, string weaponId)
        {
            if (bag == null || string.IsNullOrEmpty(weaponId)) return false;

            // The equipped guard: AS3 has no such line because its vault page never lists weapons, so
            // stashing the equipped gun would leave CurrentWeaponId pointing at a row that left the
            // bag — the loadout and the bag would disagree about what is in the hand.
            if (PipVaultLogic.IsEquippedGear(weaponId, bag.CurrentWeaponId, bag.CurrentArmorId)) return false;

            if (_weapons.ContainsKey(weaponId)) return false;

            GameWeaponInstance weapon = bag.ExtractWeapon(weaponId);
            if (weapon == null) return false;

            _weapons[weaponId] = weapon;
            return true;
        }

        /// <summary>
        /// Moves a weapon instance from the box back into the bag. Refuses when the bag already holds
        /// the id — two live instances of one weapon is a state the Oracle cannot produce, and the
        /// second one would be invisible to every reader keyed by id.
        /// </summary>
        public bool TakeWeapon(GameInventory bag, string weaponId)
        {
            if (bag == null || string.IsNullOrEmpty(weaponId)) return false;
            if (!_weapons.TryGetValue(weaponId, out GameWeaponInstance weapon) || weapon == null) return false;
            if (bag.GetWeapon(weaponId) != null) return false;

            _weapons.Remove(weaponId);
            return bag.InsertWeapon(weapon);
        }

        /// <summary>The armour half of <see cref="PutWeapon"/> — same guards, plate instead of gun.</summary>
        public bool PutArmor(GameInventory bag, string armorId)
        {
            if (bag == null || string.IsNullOrEmpty(armorId)) return false;

            if (PipVaultLogic.IsEquippedGear(armorId, bag.CurrentWeaponId, bag.CurrentArmorId)) return false;

            if (_armors.ContainsKey(armorId)) return false;

            GameArmorInstance armor = bag.ExtractArmor(armorId);
            if (armor == null) return false;

            _armors[armorId] = armor;
            return true;
        }

        /// <summary>The armour half of <see cref="TakeWeapon"/>.</summary>
        public bool TakeArmor(GameInventory bag, string armorId)
        {
            if (bag == null || string.IsNullOrEmpty(armorId)) return false;
            if (!_armors.TryGetValue(armorId, out GameArmorInstance armor) || armor == null) return false;
            if (bag.GetArmor(armorId) != null) return false;

            _armors.Remove(armorId);
            return bag.InsertArmor(armor);
        }

        /// <summary>
        /// Stashes <paramref name="quantity"/> units of a stackable — the port of <c>chKol</c>'s
        /// up direction (<c>PipPageVault.as:170-208</c>). The delta is clamped to what the bag holds
        /// (AS3's <c>if(param2 &gt; kol) param2 = kol</c>), so "put 500" of a 12-round stack moves 12.
        /// Returns how many actually moved.
        /// </summary>
        public int PutItems(GameInventory bag, string itemId, int quantity)
        {
            if (bag == null || string.IsNullOrEmpty(itemId) || quantity <= 0) return 0;

            GameItemInstance item = bag.GetItem(itemId);
            if (item == null) return 0;

            // The request is "stored + quantity" saturated: the Oracle's click passes
            // int.MAX_VALUE, and an unsaturated addition would overflow into a negative request
            // and clamp the delta the wrong way. ClampedDelta's up clamp then caps the move at the
            // carried count, exactly as chKol does.
            int requested = item.VaultQuantity > int.MaxValue - quantity
                ? int.MaxValue
                : item.VaultQuantity + quantity;
            int delta = PipVaultLogic.ClampedDelta(item.Quantity, item.VaultQuantity, requested);
            if (delta <= 0) return 0;

            item.VaultQuantity += delta;
            item.Quantity -= delta;
            bag.CalculateMass();
            return delta;
        }

        /// <summary>
        /// Pulls <paramref name="quantity"/> units out of the vault half of a stack — <c>chKol</c>'s
        /// down direction. The delta is clamped to what the vault holds (AS3's
        /// <c>if(param2 &lt; -vault) param2 = -vault</c>), so "take 500" of a 12-round stash moves 12.
        /// Returns how many actually moved.
        /// </summary>
        public int TakeItems(GameInventory bag, string itemId, int quantity)
        {
            if (bag == null || string.IsNullOrEmpty(itemId) || quantity <= 0) return 0;

            GameItemInstance item = bag.GetItem(itemId);
            if (item == null) return 0;

            // Saturated mirror of PutItems: "all" requests 0, and the down clamp inside
            // ClampedDelta caps the move at the stored count.
            int requested = quantity > item.VaultQuantity
                ? 0
                : item.VaultQuantity - quantity;
            int delta = PipVaultLogic.ClampedDelta(item.Quantity, item.VaultQuantity, requested);
            if (delta >= 0) return 0;

            item.VaultQuantity += delta;
            item.Quantity -= delta;
            bag.CalculateMass();
            return -delta;
        }

        /// <summary>
        /// <c>sbrosHlam</c>'s per-row action (<c>PipPageVault.as:293-296</c>): move the WHOLE carried
        /// stack into the vault. The row-level keep/ammo predicates live in <see cref="PipVaultLogic"/>;
        /// this is the unconditional move the dump applies to a row it decided to dump.
        /// </summary>
        public int DumpItems(GameInventory bag, string itemId)
        {
            GameItemInstance item = bag != null ? bag.GetItem(itemId) : null;
            if (item == null) return 0;
            return PutItems(bag, itemId, item.Quantity);
        }

        /// <summary>Drops every instance — the restore path's first step and the new-game reset.</summary>
        public void Clear()
        {
            _weapons.Clear();
            _armors.Clear();
        }

        /// <summary>
        /// Stores an instance directly — the <see cref="VaultSaveCodec.Restore"/> path, which must not
        /// go through the bag's equipped/existence guards because there may be no bag on the boot path.
        /// </summary>
        public bool AddWeaponDirect(GameWeaponInstance weapon)
        {
            if (weapon == null) return false;
            string id = weapon.ItemId;
            if (string.IsNullOrEmpty(id) || _weapons.ContainsKey(id)) return false;
            _weapons[id] = weapon;
            return true;
        }

        /// <summary>The armour half of <see cref="AddWeaponDirect"/>.</summary>
        public bool AddArmorDirect(GameArmorInstance armor)
        {
            if (armor == null) return false;
            string id = armor.Definition != null ? armor.Definition.itemId : string.Empty;
            if (string.IsNullOrEmpty(id) || _armors.ContainsKey(id)) return false;
            _armors[id] = armor;
            return true;
        }
    }
}
