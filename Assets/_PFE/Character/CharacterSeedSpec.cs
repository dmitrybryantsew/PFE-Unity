using System;
using System.Collections.Generic;
using System.Text;

namespace PFE.Character
{
    /// <summary>
    /// One skill row in a seed: <c>Pers.skillLevels[id]</c>.
    /// </summary>
    public sealed class SkillSeed
    {
        public string Id;
        public int Level;

        public SkillSeed(string id, int level)
        {
            Id = id;
            Level = level;
        }
    }

    /// <summary>
    /// One bag row in a seed: an item id and how many of it the character starts holding.
    /// </summary>
    public sealed class ItemSeed
    {
        public string Id;
        public int Quantity;

        public ItemSeed(string id, int quantity)
        {
            Id = id;
            Quantity = quantity;
        }
    }

    /// <summary>
    /// Everything about a character <b>except</b> their name and body: the progression inputs a fresh
    /// save would otherwise make the player earn.
    ///
    /// <para><b>Why this is separate from <see cref="CharacterProfile"/>.</b> A profile is identity and
    /// is persisted with the save; a seed is a <i>starting condition</i> that is applied exactly once,
    /// when a new body spawns. Folding them together would mean a loaded save re-applies its own
    /// starting inventory on every load — the same class of bug as a land change resetting a loaded
    /// character, which is the one thing <c>ApplyCharacter</c>'s first-writer-wins rule exists to
    /// prevent.</para>
    ///
    /// <para><b>Deliberately free of UnityEngine.</b> Everything here is arithmetic over primitives, so
    /// the offline fixture can execute the real built-in presets rather than a hand-copied table. The
    /// Unity-facing half — turning a spec into a live <c>CharacterStats</c> and <c>GameInventory</c> —
    /// is <c>CharacterSeedApplier</c>.</para>
    ///
    /// <para><b>Inputs, not outputs.</b> The spec carries level and skills, never max HP or damage.
    /// Those are derived by the same <c>CharacterStats.RecalculateStats</c> the rest of the game uses,
    /// so a seed cannot disagree with the rules about what level 17 means.</para>
    /// </summary>
    public sealed class CharacterSeedSpec
    {
        /// <summary>Starting level, 1..100 (<c>RPGSaveData.Validate</c>'s own range).</summary>
        public int Level = 1;

        /// <summary>Starting XP. Progress toward the next level; the level itself is <see cref="Level"/>.</summary>
        public int Xp;

        /// <summary>Unspent skill points.</summary>
        public int SkillPoints;

        /// <summary>
        /// Unspent perk points. Applied <b>after</b> the skills, because <c>SetSkillLevel("knowl", n)</c>
        /// grants bonus perk points as a side effect — setting the points first would let the seed's
        /// authored number drift upward by however many knowl tiers the character has.
        /// </summary>
        public int PerkPoints;

        /// <summary>Caps, written through <c>GameInventory.Money</c> (the <c>money</c> item row).</summary>
        public int Caps;

        /// <summary>The equipped weapon's id, resolved against the weapon table.</summary>
        public string WeaponId = string.Empty;

        /// <summary>The ammo item id the weapon feeds on (<c>anti</c> takes <c>p50mg</c>, <c>plar</c> takes <c>energ</c>).</summary>
        public string AmmoId = string.Empty;

        /// <summary>Rounds of <see cref="AmmoId"/> to place in the bag, on top of the loaded magazine.</summary>
        public int AmmoQuantity;

        public readonly List<SkillSeed> Skills = new List<SkillSeed>();

        public readonly List<ItemSeed> Items = new List<ItemSeed>();

        /// <summary>
        /// Whether this seed can be applied without producing a character the RPG model would reject.
        ///
        /// <para><b>Refuses rather than clamps.</b> A clamp turns an authoring mistake into a character
        /// that silently differs from the preset the menu advertised, which is exactly the kind of
        /// "it loaded, so it must be right" evidence this project has been burned by. The caller logs
        /// the reason and refuses the whole seed.</para>
        /// </summary>
        public bool Validate(out string error)
        {
            if (Level < 1 || Level > 100)
            {
                error = "level " + Level + " is outside 1..100";
                return false;
            }

            if (Xp < 0 || SkillPoints < 0 || PerkPoints < 0 || Caps < 0 || AmmoQuantity < 0)
            {
                error = "a negative count (xp/skill points/perk points/caps/ammo)";
                return false;
            }

            if (string.IsNullOrWhiteSpace(WeaponId))
            {
                error = "no weapon id";
                return false;
            }

            var skillIds = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < Skills.Count; i++)
            {
                SkillSeed skill = Skills[i];
                if (skill == null || string.IsNullOrWhiteSpace(skill.Id))
                {
                    error = "skill row " + i + " has no id";
                    return false;
                }

                if (skill.Level < 0 || skill.Level > 100)
                {
                    error = "skill '" + skill.Id + "' level " + skill.Level + " is outside 0..100";
                    return false;
                }

                if (!skillIds.Add(skill.Id))
                {
                    error = "skill '" + skill.Id + "' appears twice";
                    return false;
                }
            }

            var itemIds = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < Items.Count; i++)
            {
                ItemSeed item = Items[i];
                if (item == null || string.IsNullOrWhiteSpace(item.Id))
                {
                    error = "item row " + i + " has no id";
                    return false;
                }

                if (item.Quantity <= 0)
                {
                    error = "item '" + item.Id + "' has a non-positive quantity";
                    return false;
                }

                if (!itemIds.Add(item.Id))
                {
                    error = "item '" + item.Id + "' appears twice";
                    return false;
                }
            }

            // The ammo row is granted separately from the item list, so a duplicate would double the
            // rounds without anything in the preset saying so.
            if (!string.IsNullOrWhiteSpace(AmmoId) && AmmoQuantity > 0 && itemIds.Contains(AmmoId))
            {
                error = "ammo '" + AmmoId + "' is both the weapon's feed and an item row";
                return false;
            }

            error = null;
            return true;
        }

        /// <summary>How many item <b>units</b> the seed grants, across every row (caps excluded).</summary>
        public int TotalItemUnits()
        {
            int total = 0;
            for (int i = 0; i < Items.Count; i++)
            {
                if (Items[i] != null) total += Items[i].Quantity;
            }

            return total;
        }

        /// <summary>
        /// A one-line summary for the character picker. Built from the spec so the menu cannot advertise
        /// a level the character does not start at.
        /// </summary>
        public string Describe(string weaponLabel = null)
        {
            string weapon = string.IsNullOrWhiteSpace(weaponLabel) ? WeaponId : weaponLabel;
            int itemKinds = Items.Count + (AmmoQuantity > 0 ? 1 : 0);

            // "all skills N" is a claim, and it has to be true to be printed. The common level is -1
            // for a sheet whose skills differ (and for an empty one), so interpolating it directly
            // produced "all skills -1" — a line that reads as a corrupt preset when the preset is
            // merely varied. The empty case is separate from the mixed one: no skills is not a mix.
            string skills;
            int common = CommonSkillLevel();
            if (Skills.Count == 0)
            {
                skills = "no skills";
            }
            else if (common >= 0)
            {
                skills = "all skills " + common;
            }
            else
            {
                skills = Skills.Count + " skills (mixed)";
            }

            return "Lvl " + Level + " · " + skills + " · " + weapon + " · " + itemKinds +
                   " item kinds · " +
                   Caps.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " caps";
        }

        /// <summary>
        /// The level every skill shares, or -1 when they differ. Used by <see cref="Describe"/> so the
        /// line reads "all skills 20" only when that is literally true.
        /// </summary>
        public int CommonSkillLevel()
        {
            if (Skills.Count == 0) return -1;
            int first = Skills[0].Level;
            for (int i = 1; i < Skills.Count; i++)
            {
                if (Skills[i].Level != first) return -1;
            }

            return first;
        }

        public CharacterSeedSpec Clone()
        {
            var copy = new CharacterSeedSpec
            {
                Level = Level,
                Xp = Xp,
                SkillPoints = SkillPoints,
                PerkPoints = PerkPoints,
                Caps = Caps,
                WeaponId = WeaponId,
                AmmoId = AmmoId,
                AmmoQuantity = AmmoQuantity,
            };

            for (int i = 0; i < Skills.Count; i++)
            {
                copy.Skills.Add(new SkillSeed(Skills[i].Id, Skills[i].Level));
            }

            for (int i = 0; i < Items.Count; i++)
            {
                copy.Items.Add(new ItemSeed(Items[i].Id, Items[i].Quantity));
            }

            return copy;
        }
    }

    /// <summary>
    /// The two hand-authored test characters, as data.
    ///
    /// <para><b>Why in code and not in a JSON asset.</b> A preset that lives in a <c>Resources</c> file
    /// can only be checked inside Unity, so "Blackjack starts at level 17 with every skill at 20" would
    /// be a claim until somebody opened the editor. Here the exact same object the menu builds is the
    /// one the offline fixture asserts on. The cost is a recompile to change a test character, which is
    /// the right trade while the roster is two entries and both exist to be tested.</para>
    ///
    /// <para><b>The one thing these presets deliberately do not share.</b> The weapon: Blackjack carries
    /// the anti-materiel rifle (<c>anti</c>, 95 damage, <c>p50mg</c>), Glory the plasma rifle
    /// (<c>plar</c>, 44 damage, <c>energ</c>). That is what makes a two-machine session able to tell the
    /// two peers' shots apart in a log without reading a peer id.</para>
    /// </summary>
    public static class BuiltInCharacterSpecs
    {
        public const string BlackjackId = "blackjack";
        public const string GloryId = "glory";

        /// <summary>Both test characters: level 17, so they clear the deepest authored dungeon gate.</summary>
        public const int TestLevel = 17;

        /// <summary>Every skill at 20 — the cap for the 13 non-post skills (<c>CharacterStats.SetSkillLevel</c>).</summary>
        public const int TestSkillLevel = 20;

        /// <summary>Five unspent perk points, for the perk picker that lands next.</summary>
        public const int TestPerkPoints = 5;

        /// <summary>
        /// 50 000 caps. The brief said "50000k"; if that meant fifty million, this constant is the only
        /// place to change it.
        /// </summary>
        public const int TestCaps = 50_000;

        /// <summary>Fifty of every healing and buffing row, so a dungeon run never runs out mid-test.</summary>
        public const int TestItemQuantity = 50;

        /// <summary>Rounds in the bag for each test weapon.</summary>
        public const int TestAmmoQuantity = 500;

        /// <summary>
        /// Healing and condition-clearing rows. Ids are the shipped <c>Items/</c> asset names — the
        /// offline fixture fails if one stops existing, because a typo here would otherwise be a
        /// warning at runtime and a character who silently starts with 29 kinds instead of 30.
        /// </summary>
        public static readonly string[] HealingItemIds =
        {
            "medic", "firstaid", "hydra", "radx", "antiradin", "antidote",
            "bloodpak", "potHP", "potMP", "radcola", "tmed",
        };

        /// <summary>Every <c>potion_*</c> row: the temporary stat and resistance buffs.</summary>
        public static readonly string[] BuffItemIds =
        {
            "potion_might", "potion_speed", "potion_prec", "potion_mage", "potion_shadow",
            "potion_immun", "potion_stim", "potion_elements", "potion_crit", "potion_dexter",
            "potion_chance", "potion_infra", "potion_purif", "potion_rat", "potion_swim",
            "potion_fly", "potion_dskel", "potion_consc", "potion_pink",
        };

        /// <summary>All 16 skill ids, in <c>CharacterStats.AllSkillIds</c> order.</summary>
        public static readonly string[] SkillIds =
        {
            "tele", "melee", "smallguns", "energy", "explosives", "magic",
            "repair", "medic", "lockpick", "science", "sneak", "barter", "survival",
            "attack", "defense", "knowl",
        };

        /// <summary>Blackjack — the host's character: anti-materiel rifle, white coat.</summary>
        public static CharacterSeedSpec Blackjack()
        {
            return Build("anti", "p50mg", TestAmmoQuantity);
        }

        /// <summary>Glory — the client's character: plasma rifle, grey coat.</summary>
        public static CharacterSeedSpec Glory()
        {
            return Build("plar", "energ", TestAmmoQuantity);
        }

        /// <summary>
        /// The shared body of both presets. One builder rather than two literals so the level, skill
        /// level, perk points, caps and item quantity can never drift apart between them — the two
        /// characters differ in exactly the weapon, which is the point of having two.
        /// </summary>
        public static CharacterSeedSpec Build(string weaponId, string ammoId, int ammoQuantity)
        {
            var spec = new CharacterSeedSpec
            {
                Level = TestLevel,
                Xp = 0,
                SkillPoints = 0,
                PerkPoints = TestPerkPoints,
                Caps = TestCaps,
                WeaponId = weaponId,
                AmmoId = ammoId,
                AmmoQuantity = ammoQuantity,
            };

            for (int i = 0; i < SkillIds.Length; i++)
            {
                spec.Skills.Add(new SkillSeed(SkillIds[i], TestSkillLevel));
            }

            for (int i = 0; i < HealingItemIds.Length; i++)
            {
                spec.Items.Add(new ItemSeed(HealingItemIds[i], TestItemQuantity));
            }

            for (int i = 0; i < BuffItemIds.Length; i++)
            {
                spec.Items.Add(new ItemSeed(BuffItemIds[i], TestItemQuantity));
            }

            return spec;
        }

        /// <summary>Every item id either preset grants, for the existence check.</summary>
        public static IEnumerable<string> AllGrantedItemIds()
        {
            for (int i = 0; i < HealingItemIds.Length; i++) yield return HealingItemIds[i];
            for (int i = 0; i < BuffItemIds.Length; i++) yield return BuffItemIds[i];
        }

        /// <summary>A human label for a weapon id, for the picker's summary line.</summary>
        public static string WeaponLabel(string weaponId)
        {
            switch (weaponId)
            {
                case "anti": return "Anti-materiel rifle";
                case "plar": return "Plasma rifle";
                default: return string.IsNullOrWhiteSpace(weaponId) ? "unarmed" : weaponId;
            }
        }
    }
}
