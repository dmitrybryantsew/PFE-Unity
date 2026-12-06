using System.Collections.Generic;
using PFE.Character;
using PFE.Entities.Player;
using PFE.Sim.Replication;
using PFE.Systems.Inventory;
using PFE.Systems.RPG;
using PFE.Systems.Weapons;
using UnityEngine;

namespace PFE.Net
{
    /// <summary>
    /// Builds the wire form of a local player's character — the payload the host simulates the peer
    /// body from.
    ///
    /// <para><b>One builder, two readers.</b> The same function serves the join announcement and every
    /// later re-announcement, so "what the host knows about me" cannot differ depending on when it was
    /// sent. Anything the host needs must be reachable from a <see cref="PlayerController"/>; if it is
    /// not, it does not belong in the loadout yet.</para>
    ///
    /// <para><b>Why it reads the save rows instead of the live objects.</b> <c>RPGSaveData</c> and
    /// <c>GameInventorySaveData</c> are the two shapes that already survive a save/load round trip, so
    /// a loadout built from them is exactly "the character as it would be saved" — which is the
    /// strongest statement the client can make about itself, and the one the host can rebuild with the
    /// same code the loader uses.</para>
    /// </summary>
    public static class PfePeerLoadoutBuilder
    {
        /// <summary>
        /// Build the payload, or return false when this player cannot describe itself (no controller,
        /// no stats, or an impossible sheet). A refusal is silent here and counted by the caller: the
        /// host must never receive a loadout that its own reader would reject.
        /// </summary>
        public static bool TryBuild(PlayerController player, uint revision, out SimPeerLoadout loadout)
        {
            loadout = default;

            if (player == null)
            {
                return false;
            }

            CharacterStats stats = player.CharacterStats;
            RPGSaveData rpg = stats != null ? RPGSaveData.FromCharacterStats(stats) : null;

            float maxHp = rpg != null && rpg.maxHp > 0f
                ? rpg.maxHp
                : (player.Stats != null ? player.Stats.MaxHp.Value : 0f);

            // The reader refuses these three, so refuse them here: a sheet with no level or no health
            // is a bug on this side of the wire, and letting it travel would turn it into a host-side
            // "malformed peer" counter that blames the link. A rig with no CharacterStats still gets a
            // valid (minimal) sheet rather than no announcement at all.
            if (maxHp <= 0f)
            {
                return false;
            }

            float maxMana = rpg != null && rpg.maxMana > 0f
                ? rpg.maxMana
                : (player.Stats != null && player.Stats.MaxMana.Value > 0f ? player.Stats.MaxMana.Value : 1f);

            float organMaxHp = rpg != null && rpg.organMaxHp > 0f ? rpg.organMaxHp : maxHp;

            GameInventorySaveData inv = ResolveInventory(player)?.CreateSaveData();

            loadout = new SimPeerLoadout
            {
                Revision = revision,
                Level = rpg != null && rpg.level > 0 ? rpg.level : 1,
                Xp = rpg?.xp ?? 0,
                MaxHp = maxHp,
                MaxMana = maxMana,
                OrganMaxHp = organMaxHp,
                HeadHp = rpg?.headHp ?? 0f,
                TorsHp = rpg?.torsHp ?? 0f,
                LegsHp = rpg?.legsHp ?? 0f,
                BloodHp = rpg?.bloodHp ?? 0f,
                ManaHp = rpg?.manaHp ?? 0f,
                Skills = ToSkills(rpg),
                Perks = ToPerks(rpg),
                Items = ToItems(inv),
                Weapons = ToWeapons(inv),
                Armors = ToArmors(inv),
                EquippedWeaponId = inv?.currentWeaponId ?? string.Empty,
                EquippedArmorId = inv?.currentArmorId ?? string.Empty,
                DisplayName = ToDisplayName(player),
                Appearance = ToAppearance(player),
            };

            return true;
        }

        /// <summary>
        /// The peer's name as a bounded label. Truncated here rather than refused: the reader rejects
        /// an over-long name (it is a length prefix into an allocation), and a peer must not lose their
        /// whole character sheet — stats, perks, ammo — because their name was one character too long.
        /// The sender clamps, the reader refuses; the two together mean only a broken sender can
        /// produce the refusal.
        /// </summary>
        private static string ToDisplayName(PlayerController player)
        {
            CharacterProfile character = player != null ? player.Character : null;
            if (character == null)
            {
                // No identity established: an empty label, not the fallback pony's name. The host
                // renders "peer N" for an unnamed body, which is honest; calling a nameless rig
                // "Littlepip" would attribute a character the player never chose.
                return string.Empty;
            }

            string name = character.DisplayNameOrFallback();
            if (string.IsNullOrEmpty(name)) return string.Empty;
            return name.Length > SimPeerLoadout.MaxDisplayNameLength
                ? name.Substring(0, SimPeerLoadout.MaxDisplayNameLength)
                : name;
        }

        /// <summary>
        /// The body the other machine has to draw. Read from the character, falling back to the rig's
        /// own assembler and then to the shipped default, so a peer with no identity still travels as a
        /// visible pony rather than as five black channels (an all-zero payload is an invisible body,
        /// which reads as "the remote player is a bug" rather than "they never picked a character").
        /// </summary>
        private static SimPeerAppearance ToAppearance(PlayerController player)
        {
            CharacterAppearance appearance = player != null && player.Character != null
                ? player.Character.Appearance
                : null;

            if (appearance == null && player != null)
            {
                CharacterQuadAssembler assembler = player.GetComponent<CharacterQuadAssembler>();
                appearance = assembler != null ? assembler.Appearance : null;
            }

            appearance ??= CharacterAppearance.CreateDefault();

            return PfePeerAppearanceCodec.ToWire(appearance);
        }

        /// <summary>
        /// The player's own inventory, by the same precedence the save path uses — the player's
        /// <see cref="PlayerInventory"/> first, because its <c>Inventory</c> is the instance the
        /// commands actually mutate. A rig without one still produces a valid (empty) loadout rather
        /// than no loadout at all.
        /// </summary>
        private static GameInventory ResolveInventory(PlayerController player)
        {
            PlayerInventory own = player.GetComponent<PlayerInventory>();
            if (own != null && own.Inventory != null)
            {
                return own.Inventory;
            }

            PlayerWeaponLoadout loadout = player.GetComponent<PlayerWeaponLoadout>();
            return loadout != null ? loadout.AmmoSource as GameInventory : null;
        }

        private static SimPeerSkill[] ToSkills(RPGSaveData rpg)
        {
            if (rpg?.skills == null || rpg.skills.Count == 0) return new SimPeerSkill[0];

            var rows = new List<SimPeerSkill>(rpg.skills.Count);
            for (int i = 0; i < rpg.skills.Count; i++)
            {
                RPGSaveData.SkillSaveData skill = rpg.skills[i];
                if (skill == null || string.IsNullOrEmpty(skill.skillId)) continue;
                if (rows.Count >= SimPeerLoadout.MaxSkills) break;
                rows.Add(new SimPeerSkill { Id = skill.skillId, Level = skill.level });
            }

            return rows.ToArray();
        }

        private static SimPeerPerk[] ToPerks(RPGSaveData rpg)
        {
            if (rpg?.perks == null || rpg.perks.Count == 0) return new SimPeerPerk[0];

            var rows = new List<SimPeerPerk>(rpg.perks.Count);
            for (int i = 0; i < rpg.perks.Count; i++)
            {
                RPGSaveData.PerkSaveData perk = rpg.perks[i];
                if (perk == null || string.IsNullOrEmpty(perk.perkId)) continue;
                if (rows.Count >= SimPeerLoadout.MaxPerks) break;
                rows.Add(new SimPeerPerk { Id = perk.perkId, Rank = perk.rank });
            }

            return rows.ToArray();
        }

        private static SimPeerItemStack[] ToItems(GameInventorySaveData inv)
        {
            if (inv?.items == null || inv.items.Count == 0) return new SimPeerItemStack[0];

            var rows = new List<SimPeerItemStack>(inv.items.Count);
            for (int i = 0; i < inv.items.Count; i++)
            {
                GameItemSaveData item = inv.items[i];
                if (item == null || string.IsNullOrEmpty(item.itemId) || item.quantity <= 0) continue;
                if (rows.Count >= SimPeerLoadout.MaxStacks) break;

                rows.Add(new SimPeerItemStack
                {
                    Id = item.itemId,
                    Quantity = ClampQuantity(item.quantity),
                    Variant = item.variant,
                    Condition = item.condition,
                });
            }

            return rows.ToArray();
        }

        private static SimPeerItemStack[] ToWeapons(GameInventorySaveData inv)
        {
            if (inv?.weapons == null || inv.weapons.Count == 0) return new SimPeerItemStack[0];

            var rows = new List<SimPeerItemStack>(inv.weapons.Count);
            for (int i = 0; i < inv.weapons.Count; i++)
            {
                GameWeaponSaveData weapon = inv.weapons[i];
                if (weapon == null || string.IsNullOrEmpty(weapon.weaponId)) continue;
                if (rows.Count >= SimPeerLoadout.MaxStacks) break;

                // A weapon's quantity on the wire is its magazine, not a stack count: the host's mount
                // has to know the gun is loaded, and "1 weapon" says nothing about that. The reserve
                // stays in Items under the ammo id, where IAmmoSource reads it.
                rows.Add(new SimPeerItemStack
                {
                    Id = weapon.weaponId,
                    Quantity = ClampQuantity(weapon.currentAmmo > 0 ? weapon.currentAmmo : 1),
                    Variant = weapon.variant,
                    Condition = weapon.currentHealth,
                });
            }

            return rows.ToArray();
        }

        private static SimPeerItemStack[] ToArmors(GameInventorySaveData inv)
        {
            if (inv?.armors == null || inv.armors.Count == 0) return new SimPeerItemStack[0];

            var rows = new List<SimPeerItemStack>(inv.armors.Count);
            for (int i = 0; i < inv.armors.Count; i++)
            {
                GameArmorSaveData armor = inv.armors[i];
                if (armor == null || string.IsNullOrEmpty(armor.armorId)) continue;
                if (rows.Count >= SimPeerLoadout.MaxStacks) break;

                rows.Add(new SimPeerItemStack
                {
                    Id = armor.armorId,
                    Quantity = 1,
                    Variant = armor.level,
                    Condition = armor.currentHealth,
                });
            }

            return rows.ToArray();
        }

        /// <summary>
        /// Clamp to what the reader accepts. A quantity of zero is already filtered; an absurd one is
        /// clamped rather than dropped, because dropping it would silently lose an item the player
        /// really holds and the reader would never say so.
        /// </summary>
        private static int ClampQuantity(int quantity)
        {
            if (quantity <= 0) return 1;
            return quantity > SimPeerLoadout.MaxStackQuantity ? SimPeerLoadout.MaxStackQuantity : quantity;
        }
    }
}
