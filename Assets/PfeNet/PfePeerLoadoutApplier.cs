using System;
using System.Collections.Generic;
using PFE.Sim.Replication;
using PFE.Systems.RPG;
using UnityEngine;

namespace PFE.Net
{
    /// <summary>
    /// The host's consumer of announced peer loadouts: turns "here is my character" into a simulated
    /// body with that character's stats, perks and ammo.
    ///
    /// <para><b>What it replaces.</b> Until this existed the host built every peer body with
    /// <c>new UnitStats()</c> — 100 hp, no armour, no perks — because nothing had ever told it
    /// otherwise. Three comments recorded the consequences as owed: the mount could not spend the
    /// peer's ammo, container opens skipped perk rolls, and a drop was "the client's word". All three
    /// read from the same object this class now owns: the per-slot mirror plus a real
    /// <c>CharacterStats</c>.</para>
    ///
    /// <para><b>Ordering.</b> The mirror is replaced <i>before</i> the body is touched, so a body that
    /// cannot be resolved (a slot the peer has not spawned yet) still leaves the host with a correct
    /// inventory. That is deliberate: the inventory answers drop validation, which can happen before
    /// the body exists, while the stats only matter once there is something to damage.</para>
    /// </summary>
    public sealed class PfePeerLoadoutApplier : ISimPeerLoadoutSink
    {
        private readonly Func<byte, PfeRemoteBody> _bodyBySlot;
        private readonly Dictionary<byte, PfePeerInventoryMirror> _mirrors =
            new Dictionary<byte, PfePeerInventoryMirror>();

        /// <summary>The last accepted announcement per slot, kept so a body that is built AFTER its
        /// loadout arrived can still be armed and dressed. Before this, the sheet was applied once and
        /// thrown away: <see cref="MissingBodyCount"/> documented "the body arrives later" as benign,
        /// while nothing ever came back to it — the body then ran on default stats and drew the local
        /// player's colours for the rest of the session.</summary>
        private readonly Dictionary<byte, SimPeerLoadout> _lastLoadout =
            new Dictionary<byte, SimPeerLoadout>();

        public PfePeerLoadoutApplier(Func<byte, PfeRemoteBody> bodyBySlot)
        {
            _bodyBySlot = bodyBySlot;
        }

        /// <summary>Loadouts accepted and mirrored. Zero with joined peers = the host never heard one.</summary>
        public int AppliedCount { get; private set; }

        /// <summary>Announcements whose slot had no simulated body yet. The mirror still applied, so a
        /// non-zero value here is "the body arrives later", not "the loadout was lost".</summary>
        public int MissingBodyCount { get; private set; }

        /// <summary>Sheets applied to a body's <c>CharacterStats</c>.</summary>
        public int SheetAppliedCount { get; private set; }

        /// <summary>Sheets the RPG model itself refused (failed validation). Should stay zero: the
        /// wire reader already rejects the same impossible values.</summary>
        public int RefusedSheetCount { get; private set; }

        /// <summary>Bodies re-armed with the peer's ammo and stat sources.</summary>
        public int EconomyAttachedCount { get; private set; }

        /// <summary>The mirror for a slot, created on first use. Never null, so a drop can be validated
        /// before the peer has announced anything (it will simply have nothing).</summary>
        public PfePeerInventoryMirror MirrorFor(byte slot)
        {
            if (!_mirrors.TryGetValue(slot, out PfePeerInventoryMirror mirror))
            {
                mirror = new PfePeerInventoryMirror();
                _mirrors[slot] = mirror;
            }

            return mirror;
        }

        /// <summary>Validate a peer's drop against what they own, spending it on success.</summary>
        public bool TryConsumeDrop(byte slot, string itemId, bool isWeapon, int quantity)
        {
            PfePeerInventoryMirror mirror = MirrorFor(slot);
            if (mirror.TryConsume(itemId, isWeapon, quantity))
            {
                return true;
            }

            mirror.NoteRefusedDrop();
            return false;
        }

        /// <summary>Credit a granted pickup to the peer who won it — the host already despawned the
        /// floor drop, so the mirror is the only record that they now hold it.</summary>
        public void CreditGrant(byte slot, string itemId, bool isWeapon, int quantity)
        {
            MirrorFor(slot).Credit(itemId, isWeapon, quantity);
        }

        public void OnPeerLoadout(uint peerId, byte slot, in SimPeerLoadout loadout)
        {
            // Mirror first — see the ordering note on the class.
            MirrorFor(slot).Replace(in loadout);
            AppliedCount++;

            _lastLoadout[slot] = loadout;

            PfeRemoteBody body = _bodyBySlot?.Invoke(slot);
            if (body == null || body.Unit == null)
            {
                MissingBodyCount++;
                return;
            }

            ApplyToBody(body, slot, in loadout);

            Debug.Log(
                $"[PfeNet] peer {peerId} slot {slot} loadout r{loadout.Revision}: " +
                $"level {loadout.Level}, hp {loadout.MaxHp:0}, " +
                $"{(loadout.Perks?.Length ?? 0)} perks, " +
                $"{(loadout.Items?.Length ?? 0)} item kinds, ammo mirror armed, " +
                $"as '{loadout.DisplayName}'");
        }

        /// <summary>
        /// Re-apply the last announcement to a slot's body. Called when a body is built for a slot
        /// whose loadout already arrived — the late-body case <see cref="MissingBodyCount"/> counts.
        /// A no-op for a slot that has never announced anything.
        /// </summary>
        /// <returns>True when a stored loadout was applied.</returns>
        public bool ReapplyForSlot(byte slot)
        {
            if (!_lastLoadout.TryGetValue(slot, out SimPeerLoadout loadout))
            {
                return false;
            }

            PfeRemoteBody body = _bodyBySlot?.Invoke(slot);
            if (body == null || body.Unit == null)
            {
                return false;
            }

            ApplyToBody(body, slot, in loadout);
            ReappliedCount++;
            return true;
        }

        /// <summary>Loadouts that reached a body built after them. Non-zero is the late-body path
        /// working, not a fault.</summary>
        public int ReappliedCount { get; private set; }

        /// <summary>The per-body half of an announcement: dress the body, then arm its sheet and its
        /// ammo mirror. Split out of <see cref="OnPeerLoadout"/> so the late-body path cannot drift
        /// from the live one.</summary>
        private void ApplyToBody(PfeRemoteBody body, byte slot, in SimPeerLoadout loadout)
        {
            // The body before the sheet: a peer whose sheet the RPG model refuses should still be
            // drawn as themselves rather than as the local player, and the appearance has no
            // dependency on the stats path at all.
            body.ApplyAppearance(in loadout.Appearance, loadout.DisplayName);

            var sheet = body.EnsureCharacterSheet();
            if (sheet == null)
            {
                MissingBodyCount++;
                return;
            }

            RPGSaveData rpg = ToRpgSaveData(in loadout);
            if (!sheet.LoadSaveData(rpg))
            {
                RefusedSheetCount++;
                return;
            }

            SheetAppliedCount++;

            // The same sheet is the weapon's stat source AND its mana source: CharacterStats implements
            // both, and handing over two different objects would let the mount's damage multipliers and
            // its mana pool describe different characters.
            //
            // The mirror is handed over twice for the same reason. It is the peer's inventory (ammo to
            // spend) and the only record of WHICH gun they hold — its tier and its wear, which the
            // announcement already carried and the host used to drop. Both facts live on one object, so
            // a body either has both or neither.
            PfePeerInventoryMirror mirror = MirrorFor(slot);
            body.AttachWeaponEconomy(mirror, sheet, sheet, mirror);
            EconomyAttachedCount++;
            body.NoteLoadoutApplied();
        }

        /// <summary>
        /// Rebuild the RPG save row from the wire form. Clamped rather than trusted: the reader has
        /// already refused the impossible values, and a skill level outside the range its own validator
        /// accepts would make the whole sheet fail with an error log instead of applying.
        /// </summary>
        private static RPGSaveData ToRpgSaveData(in SimPeerLoadout loadout)
        {
            var rpg = new RPGSaveData
            {
                level = Mathf.Clamp(loadout.Level, 1, 100),
                xp = Mathf.Max(0, loadout.Xp),
                maxHp = loadout.MaxHp,
                maxMana = loadout.MaxMana,
                organMaxHp = loadout.OrganMaxHp,
                headHp = loadout.HeadHp,
                torsHp = loadout.TorsHp,
                legsHp = loadout.LegsHp,
                bloodHp = loadout.BloodHp,
                manaHp = loadout.ManaHp,
            };

            if (loadout.Skills != null)
            {
                for (int i = 0; i < loadout.Skills.Length; i++)
                {
                    SimPeerSkill skill = loadout.Skills[i];
                    rpg.skills.Add(new RPGSaveData.SkillSaveData(skill.Id, Mathf.Clamp(skill.Level, 0, 100)));
                }
            }

            if (loadout.Perks != null)
            {
                for (int i = 0; i < loadout.Perks.Length; i++)
                {
                    SimPeerPerk perk = loadout.Perks[i];
                    rpg.perks.Add(new RPGSaveData.PerkSaveData(perk.Id, Mathf.Max(0, perk.Rank)));
                }
            }

            return rpg;
        }
    }
}
