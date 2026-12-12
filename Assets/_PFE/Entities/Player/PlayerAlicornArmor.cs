using PFE.Entities.Pets;
using PFE.Entities.Units;
using PFE.Sim.RPG;
using PFE.Systems.Audio;
using PFE.Systems.Inventory;
using PFE.Systems.Map.Scripting;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Particles;
using PFE.Systems.RPG;
using PFE.Systems.Weapons;
using UnityEngine;

namespace PFE.Entities.Player
{
    /// <summary>
    /// The Alicorn Armor — AS3 <c>UnitPlayer.alicornOn()</c> / <c>alicornOff()</c>
    /// (<c>UnitPlayer.as:3964-4002</c>), driven by the campaign's <c>alicorn</c> script command
    /// (<c>Script.as:510-519</c>).
    ///
    /// <para><b>The armour is granted exactly once, and until this component existed it was never
    /// granted at all.</b> <c>stablePi4</c> — the last script of the campaign, run at the Stable Pi
    /// entrance — carries <c>&lt;s act="alicorn" val="1"/&gt;</c> as its fifth action, and the port's
    /// script vocabulary listed <c>alicorn</c> as <i>reported</i>: the runner logged the name and did
    /// nothing. The player then read the <c>alicornArmor</c> dialog page describing flight, ×5 damage
    /// and five built-in weapons, and walked into the final battle with none of them.</para>
    ///
    /// <para><b>Why the sequence lives in one method rather than at each call site.</b> The oracle's
    /// <c>alicornOn</c> is a nine-step teardown-and-rebuild, and the order is load-bearing: the armour
    /// is removed <i>before</i> the stat recompute (or the recompute would still see it), the effects
    /// are ended <i>before</i> the heal (or a poison would re-bite), and the recompute is last (it is
    /// what reads the flag the first line set). <c>attach()</c> re-runs the same function with
    /// <c>param1 = false</c> when a save is loaded mid-sequence (<c>UnitPlayer.as:488-497</c>), which
    /// is why turning it on is allowed to be idempotent.</para>
    ///
    /// <para><b>The restrictions are not here.</b> "No consumables", "no pet", "no defensive spells",
    /// "no S.A.T.S.", "death is final" and "no overload" are gates inside the subsystems that already
    /// own those decisions — each one takes an <c>alicorn</c> flag and each one has been passing
    /// <c>false</c> because nothing could produce <c>true</c>. This component produces it, through
    /// <see cref="PlayerController.IsAlicornForm"/>, which every provider reads live.</para>
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class PlayerAlicornArmor : MonoBehaviour, IAlicornArmorHost
    {
        private PlayerController _player;
        private CharacterStats _stats;
        private UnitStats _unitStats;
        private PlayerInventory _inventory;
        private PetCompanion _pet;
        private PlayerWeaponLoadout _loadout;
        private ISoundService _sound;
        private PlayerCharacterVisual _visual;

        /// <summary>How many times the armour has been switched on. For tests and the debug overlay.</summary>
        public int SwitchesOn { get; private set; }

        /// <summary>How many times it has been switched off. For tests.</summary>
        public int SwitchesOff { get; private set; }

        /// <summary>Weapons the armour tried to grant and the inventory refused. Should be empty.</summary>
        public int RefusedWeapons { get; private set; }

        /// <summary>Whether the armour is currently on — AS3 <c>World.w.alicorn</c>.</summary>
        public bool IsOn => _player != null && _player.IsAlicornForm;

        /// <summary>
        /// Wire the collaborators. Called from <see cref="PlayerController.Awake"/>, which is the
        /// only moment all of them exist: the controller builds <c>CharacterStats</c>, <c>UnitStats</c>,
        /// the inventory, the loadout and the companion itself, and Unity does not order
        /// <c>Construct</c> against that.
        ///
        /// <para><b>Why the sound service arrives here rather than being resolved inside.</b> It is the
        /// same <c>ISoundService</c> the controller already receives as a required VContainer
        /// dependency (<c>PlayerController</c>'s constructor), so passing it down is one argument and no
        /// second resolution path. Null is legal — a bare-Awake rig has no container, and the armour's
        /// sting is then simply silent.</para>
        /// </summary>
        public void Construct(
            PlayerController player,
            CharacterStats stats,
            UnitStats unitStats,
            PlayerInventory inventory,
            PetCompanion pet,
            PlayerWeaponLoadout loadout,
            ISoundService sound = null)
        {
            _player = player;
            _stats = stats;
            _unitStats = unitStats;
            _inventory = inventory;
            _pet = pet;
            _loadout = loadout;
            _sound = sound;
        }

        /// <summary>
        /// The rig that draws the armour, resolved on first use rather than in
        /// <see cref="Construct"/>.
        ///
        /// <para><b>Why lazy.</b> <c>Construct</c> runs early in <c>PlayerController.Awake</c>, before
        /// the controller resolves its own <c>_characterVisual</c> — and the rig can be built by
        /// <c>PlayerRigBuilder</c> after that. Caching the answer at <c>Construct</c> time would pin a
        /// null for the rest of the run, and the symptom would be the armour's art silently missing
        /// with no error anywhere. Resolving at the moment the armour is granted is both later and
        /// exactly when the rig is guaranteed to exist.</para>
        /// </summary>
        private PlayerCharacterVisual Visual
        {
            get
            {
                if (_visual == null && _player != null)
                {
                    _visual = _player.GetComponentInChildren<PlayerCharacterVisual>(true);
                }

                return _visual;
            }
        }

        /// <summary>
        /// Restore the armour from a save — <c>attach()</c>'s re-run of <c>alicornOn()</c>
        /// (<c>UnitPlayer.as:488-497</c>), reduced to the one half a load needs.
        ///
        /// <para><b>Why this is not <see cref="TurnOn"/>.</b> <c>TurnOn</c> is a
        /// teardown-and-rebuild, and every result of its teardown is <i>already in the save data</i>:
        /// the armour slot is empty in the saved gear, the five built-in weapons are in the saved
        /// inventory, the pet is already recalled, the addictions were cleared and <c>rad</c> is 0.
        /// Re-running it on load would therefore re-grant five weapons over the restored ones (losing
        /// their ammo), <c>HealAll</c> the player to full, and <c>Effects.Clear()</c> the timed effects
        /// the same load had just restored — three silent buffs, and the effect one is not even
        /// recoverable because <c>RestoreEffects</c> runs before this.</para>
        ///
        /// <para><b>What is left is the flag, and the recompute follows it.</b>
        /// <c>CharacterStats.ApplyRpgSaveData</c> ends in <c>RecalculateStats()</c>
        /// (<c>CharacterStats.cs:4934</c>), so setting the flag before the RPG block is loaded is what
        /// makes that one recompute apply the alicorn row. <c>SaveManager.RestorePlayerState</c> is the
        /// caller and documents the position.</para>
        /// </summary>
        public void RestoreOnLoad()
        {
            if (_player == null)
            {
                Debug.LogWarning("[PlayerAlicornArmor] The saved armour state cannot be restored: " +
                                 "this component was never constructed (no PlayerController).");
                return;
            }

            _player.SetAlicornForm(true);
            SwitchesOn++;

            // The saved slot was already empty, so no `ArmourId` notification will fire on load and
            // the armour layer would stay off. This is the one visual half `RestoreOnLoad` must repeat.
            Visual?.SetAlicornArmour(true);
        }

        /// <summary><see cref="IAlicornArmorHost.SetAlicorn"/> — the script command's entry point.</summary>
        public void SetAlicorn(bool on)
        {
            if (_player == null)
            {
                Debug.LogWarning("[PlayerAlicornArmor] The armour cannot be switched: this component " +
                                 "was never constructed (no PlayerController).");
                return;
            }

            if (on) TurnOn();
            else TurnOff();
        }

        /// <summary>
        /// <c>alicornOn(param1 = true)</c> (<c>UnitPlayer.as:3964-3990</c>), in the oracle's order:
        /// <code>
        /// World.w.alicorn = true;
        /// if(this.armorEffect) this.armorEffect.unsetEff(true,false,true);
        /// this.changeArmor("",true);
        /// this.invent.addWeapon("a_melee"); … "a_magic";
        /// this.uncallPet();
        /// this.clearAddictions();
        /// this.endAllEffect();
        /// this.pers.healAll();
        /// this.rad = cut = poison = 0;
        /// this.pers.setParameters();
        /// newPart("redray",40); Snd.ps("al_armor",X,Y);
        /// this.refreshVis();
        /// </code>
        ///
        /// <para><b>Everything but the last line is reproduced.</b> <c>refreshVis</c>
        /// (<c>UnitPlayer.as:4941-4950</c>) re-stands the character's AS3 timeline —
        /// <c>vis.osn.gotoAndStop("nope")</c> then <c>gotoAndStop(currentFrameLabel)</c> — and re-tints
        /// the two levitation filters with <c>World.w.app.cMagic</c>. The port has no timeline to
        /// re-stand (the rig is built from parts, not from a movie clip), and the teleport filter tint
        /// belongs to the telekinesis view, which owns its own colour. It is a no-op here rather than a
        /// missing feature: nothing the armour changed is waiting for a redraw.</para>
        ///
        /// <para><b>The flag goes first.</b> <c>pers.setParameters()</c> branches on
        /// <c>World.w.alicorn</c>, so a recompute that ran before the write would apply the ordinary
        /// armour/skill block and the alicorn row would never be read. The whole stat block — ×5
        /// damage, ×5 max hp, ×2 accuracy, +80 % speed, ×2.5 healing, −25 % spell cost, flight,
        /// shield armour, run-forever and the mana-regen floor — arrives from the <c>alicorn</c>
        /// effect row at that point, not from constants here.</para>
        /// </summary>
        private void TurnOn()
        {
            _player.SetAlicornForm(true);

            // `Obj.as:81` — the sprite's armour id becomes "ali" *before* the slot is emptied, so the
            // armour layer is never stripped for a frame. Set here rather than after `UnequipArmour`
            // for exactly that reason: the unequip notifies the visual synchronously.
            Visual?.SetAlicornArmour(true);

            // `changeArmor("", true)` — the armour slot empties. Forced, so the `t_battle` gate the
            // oracle applies to a *voluntary* change does not block the scripted one.
            _unitStats?.UnequipArmour();

            GrantBuiltInWeapons();

            // `uncallPet()` — a companion cannot come along. `UncallPet(false)` is the same call the
            // oracle makes: the pet is not remembered for a later recall (`retPet` stays empty).
            _pet?.UncallPet();

            // `clearAddictions()` then `endAllEffect()`. Order matters in the oracle: the addictions
            // are dropped first, so an effect that expires into a comedown has nothing to seed.
            _stats?.ClearAddictions();
            _unitStats?.Effects.Clear();

            // `pers.healAll()` — organs, hp and the mana organ back to full.
            _stats?.HealAll();

            // `rad = cut = poison = 0` (`UnitPlayer.as:3982`). `ClearStatus` is the cut/poison half;
            // radiation lives on its own state object and must NOT go through `Clear()`, which also
            // arms the spawn grace (`noRad`, 90 frames) — the oracle only zeroes the number.
            _player.ClearStatus();
            _player.Radiation?.ZeroForAlicorn();

            // `pers.setParameters()` — the recompute that reads the flag and applies the armour.
            _stats?.RecalculateStats();

            SwitchesOn++;

            PlayPresentation();
        }

        /// <summary>
        /// The last two lines of <c>alicornOn</c> — <c>newPart("redray", 40)</c> and
        /// <c>Snd.ps("al_armor", X, Y)</c> (<c>UnitPlayer.as:3985-3986</c>).
        ///
        /// <para><b>This half used to be skipped on a false premise.</b> The note here claimed the port
        /// had no <c>redray</c> particle row and no <c>al_armor</c> sample. Both exist: the row is in
        /// <c>ParticleDefinitions.asset</c> (<c>Vis: visualRedRay</c>) and the id is in
        /// <c>SoundCatalog.asset</c> with a real clip, so the armour's arrival was silently invisible
        /// and silent for no reason.</para>
        ///
        /// <para><b>The position is the body's centre, not the feet.</b> <c>newPart</c> emits at
        /// <c>X, Y - scY/2</c> (<c>Unit.as:2961-2967</c>), the same mid-body offset
        /// <c>BossController.OnFinalDeath</c> uses for <c>necrblast</c>. <c>EmitParticle</c> takes
        /// <i>world pixels</i> and converts to Unity units itself, so the multiplication by
        /// <c>UnitToPixel</c> belongs here — the sound service, by contrast, takes a Unity world
        /// position and is handed <c>transform.position</c> unconverted.</para>
        ///
        /// <para><b>Both halves are null-safe and neither can throw.</b> A bare test rig has no
        /// emitter (the player only gets one from <c>PlayerRigBuilder</c>) and no audio service, and
        /// the campaign must not stop at the last cutscene because of it.</para>
        /// </summary>
        private void PlayPresentation()
        {
            if (_player == null) return;

            Vector2 feet = (Vector2)_player.transform.position * TileQueryConstants.UnitToPixel;
            float scY = _player.SpriteSizePixels.y;
            if (scY <= 0f && _player.Definition != null)
            {
                scY = _player.Definition.Height * TileQueryConstants.UnitToPixel;
            }

            _player.EmitParticle(
                AlicornArmorRules.RedRayParticleId,
                feet + new Vector2(0f, scY * 0.5f),
                new ParticleSpec { Kol = AlicornArmorRules.RedRayCount });

            _sound?.Play(AlicornArmorRules.ArmorSoundId, _player.transform.position);
        }

        /// <summary>
        /// <c>alicornOff()</c> (<c>UnitPlayer.as:3991-3999</c>): clear the flag, stop flying, disarm,
        /// recompute. Only the debug console reaches it in the shipped game
        /// (<c>Consol.as:516-526</c>), so the missing disarm is a console-only divergence: the port
        /// has no holster state and <c>PlayerWeaponLoadout.Equip(null)</c> refuses by design, so the
        /// weapon in hand stays. The stat block is undone by the recompute, which no longer sees the
        /// flag.
        /// </summary>
        private void TurnOff()
        {
            _player.SetAlicornForm(false);
            _player.SetFlying(false);

            // `Obj.as`'s precedence falls through to `Appear.ggArmorId` once the flag is clear — and
            // that slot was emptied when the armour went on, so the honest result is "no armour".
            Visual?.SetAlicornArmour(false);

            if (_loadout != null && _loadout.Current != null)
            {
                Debug.Log("[PlayerAlicornArmor] `alicornOff` would disarm (`changeWeapon(" +
                          "\"not\")`); the port has no holster state, so the weapon in hand stays. " +
                          "It is inert once the armour is off.");
            }

            _stats?.RecalculateStats();
            SwitchesOff++;
        }

        /// <summary>
        /// <c>this.invent.addWeapon(...)</c> ×5 (<c>UnitPlayer.as:3974-3978</c>). Each goes through
        /// the inventory's one mutation seam, which is also what makes the Weapons page and the
        /// favourite/ammo plumbing see them. A refusal is counted rather than thrown: a content
        /// registry without <c>a_melee</c> is a data defect, and the campaign must not stop at the
        /// last cutscene because of it.
        /// </summary>
        private void GrantBuiltInWeapons()
        {
            if (_inventory == null)
            {
                RefusedWeapons += AlicornArmorRules.WeaponIds.Length;
                return;
            }

            for (int i = 0; i < AlicornArmorRules.WeaponIds.Length; i++)
            {
                string id = AlicornArmorRules.WeaponIds[i];
                InventoryCommandResult result = _inventory.Submit(InventoryCommand.AddWeapon(id));
                if (!result.Applied)
                {
                    RefusedWeapons++;
                    Debug.LogError($"[PlayerAlicornArmor] Built-in weapon '{id}' was refused: " +
                                   $"{result.Reason}. The armour's Weapons page will be short one row.");
                }
            }
        }
    }
}
