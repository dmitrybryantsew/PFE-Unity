using System;
using System.Globalization;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Systems.Combat;
using PFE.Systems.Interaction;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Physics;
using PFE.Systems.RPG;
using PFE.Systems.Weapons;
using PFE.Systems.Weapons.Controllers;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    [RequireComponent(typeof(TrapBrain))]
    public class TrapController : EnemyController, IHoldInteractable, IInteractableName
    {
        public const string ControllerId = "UnitTurret";
        public const string ControllerAlias = "turret";

        /// <summary>AS3 <c>UnitTrap</c> disarm hold duration (<c>UnitTrap.as:42</c>).</summary>
        public const int BearTrapDisarmHoldFrames = 30;

        /// <summary>AS3 <c>UnitTrap</c> rearm hold duration (<c>UnitTrap.as:102</c>).</summary>
        public const int BearTrapRearmHoldFrames = 60;

        /// <summary>AS3 <c>UnitTrap</c> disarm repair requirement (<c>UnitTrap.as:44</c>).</summary>
        public const int BearTrapDisarmRepairLevel = 1;

        /// <summary>AS3 <c>UnitTrap</c> rearm repair requirement (<c>UnitTrap.as:101</c>).</summary>
        public const int BearTrapRearmRepairLevel = 3;

        public new TrapBrain Brain => _brain as TrapBrain;

        /// <summary>
        /// AS3 <c>UnitTransmitter.fixed</c> as set by <c>putLoc()</c> for a ceiling/wall mount and by
        /// <c>new UnitTransmitter("box")</c> for a shelf box (<c>UnitTransmitter.as:38-67</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Why the body must be pinned.</b> A <c>transm</c> row in <c>rooms_canter</c> is
        /// authored wherever a vent or a wall bracket is, not on the floor. Without this flag the motor
        /// applies gravity on the first step and the transmitter — a 20 HP, 30x20 body with no legs —
        /// drops to the ground, which also moves it out of the 400 px band the room was built around.
        /// The oracle's <c>fixed</c> is exactly this gate: <c>TilePhysicsController</c> reads
        /// <see cref="UnitController.IsFixed"/> and skips the position write.</para>
        ///
        /// <para><b>Written by <see cref="ApplyTransmitterPlacement"/>, not by the data.</b> The
        /// answer is a function of the tiles around the spawn point, so the only place that can know
        /// it is the placement seam that can probe them. <c>transmitter.asset</c> keeps
        /// <c>isFixed: 0</c> because AS3's own row does not author the flag either.</para>
        /// </remarks>
        public bool Pinned { get; set; }

        /// <summary><see cref="Pinned"/> OR the definition's own <c>fix</c>.</summary>
        public override bool IsFixed => Pinned || base.IsFixed;

        /// <summary>
        /// The <c>putLoc</c> branch this transmitter resolved to — <see cref="TransmitterMountKind.Free"/>
        /// until <see cref="ApplyTransmitterPlacement"/> runs, and for every non-transmitter trap.
        /// </summary>
        public TransmitterMountKind TransmitterMount { get; private set; } = TransmitterMountKind.Free;

        /// <summary>
        /// The weapon id this damager equipped, or <c>null</c> when it is not a <c>UnitDamager</c> or a
        /// tip-3 charge (which has no weapon at all).
        /// </summary>
        private string _damagerWeaponId;

        /// <summary>The burst budget — AS3 <c>UnitDamager.kolammo</c> and <c>och</c>.</summary>
        private int _damagerKolAmmo;
        private int _damagerOch;

        /// <summary>The live mount for <see cref="_damagerWeaponId"/>, or null.</summary>
        public EnemyWeaponMount DamagerWeaponMount =>
            _damagerWeaponId != null ? GetWeaponMount(_damagerWeaponId) : null;

        /// <summary>The weapon a damager equipped — for the F2 readout and for fixtures.</summary>
        public string DamagerWeaponId => _damagerWeaponId;

        /// <summary>AS3 <c>UnitDamager.kolammo</c> — rounds left in the burst.</summary>
        public int DamagerKolAmmo => _damagerKolAmmo;

        /// <summary>AS3 <c>UnitDamager.och</c> — the burst length.</summary>
        public int DamagerOch => _damagerOch;

        /// <summary>The burst a freshly woken damager starts with — see
        /// <see cref="ITrapModuleHost.BeginDamagerBurst"/>.</summary>
        public void GetDamagerBurst(out int kolAmmo, out int och)
        {
            kolAmmo = _damagerKolAmmo;
            och = _damagerOch;
        }

        // ── IHoldInteractable & IInteractableName (AS3 UnitTrap / UnitTrigger / UnitDamager) ──

        public string DisplayName => ResolveDisplayName(
            Definition != null ? Definition.id : null,
            Definition != null ? Definition.displayName : name,
            PFE.UI.Common.PfeTextTableProvider.Shared);

        public static string ResolveDisplayName(
            string unitId,
            string fallback,
            PFE.UI.PipBuck.PipTextTable text)
        {
            if (string.IsNullOrEmpty(unitId)) return fallback ?? string.Empty;
            if (text == null || text.IsEmpty)
            {
                return !string.IsNullOrEmpty(fallback) ? fallback : unitId;
            }

            return text.Text("u", unitId);
        }

        public string ActionText
        {
            get
            {
                TrapBrain brain = Brain;
                if (brain == null) return string.Empty;

                switch (brain.Kind)
                {
                    case TrapKind.BearTrap:
                        return brain.IsArmed ? "Disarm" : "Rearm";
                    case TrapKind.Trigger:
                    case TrapKind.Damager:
                        return "Disarm";
                    default:
                        return string.Empty;
                }
            }
        }

        public int HoldFrames
        {
            get
            {
                TrapBrain brain = Brain;
                if (brain == null) return 0;

                switch (brain.Kind)
                {
                    case TrapKind.BearTrap:
                        return brain.IsArmed ? BearTrapDisarmHoldFrames : BearTrapRearmHoldFrames;
                    case TrapKind.Trigger:
                    case TrapKind.Damager:
                        return BearTrapDisarmHoldFrames;
                    default:
                        return 0;
                }
            }
        }

        Vector3 IHoldInteractable.WorldPosition => transform.position;

        public bool CanInteract(GameObject user)
        {
            if (user == null || !IsAlive) return false;

            TrapBrain brain = Brain;
            if (brain == null) return false;

            switch (brain.Kind)
            {
                case TrapKind.BearTrap:
                    return true;
                case TrapKind.Trigger:
                    return !brain.IsTriggerDisarmed;
                case TrapKind.Damager:
                    return brain.DamagerStatus != DamagerTrapModule.StatusDisarmed;
                default:
                    return false;
            }
        }

        public void Interact(GameObject user)
        {
            if (!CanInteract(user)) return;

            TrapBrain brain = Brain;
            if (brain == null) return;

            switch (brain.Kind)
            {
                case TrapKind.BearTrap:
                {
                    int requiredRepair = brain.IsArmed ? BearTrapDisarmRepairLevel : BearTrapRearmRepairLevel;
                    if (!HasRequiredRepairSkill(user, requiredRepair))
                    {
                        Debug.Log($"[TrapController] '{name}' requires Repair {requiredRepair} to {(brain.IsArmed ? "disarm" : "rearm")}.");
                        return;
                    }

                    if (brain.IsArmed)
                    {
                        brain.DisarmBearTrap();
                    }
                    else
                    {
                        brain.RearmBearTrapForPlayer();
                    }
                    break;
                }
                case TrapKind.Trigger:
                    brain.DisarmTrigger();
                    break;
                case TrapKind.Damager:
                    brain.DisarmDamager();
                    break;
            }
        }

        private static bool HasRequiredRepairSkill(GameObject user, int requiredLevel)
        {
            if (requiredLevel <= 0 || user == null) return true;

            CharacterStats stats = user.GetComponent<CharacterStats>() ?? user.GetComponentInParent<CharacterStats>();
            if (stats == null) return true;

            int repairLevel = Math.Max(stats.repair, stats.GetSkillTier("repair"));
            return repairLevel >= requiredLevel;
        }

        /// <summary>
        /// Apply the placement and, for a damager, build its weapon — AS3's constructor order:
        /// <c>tr</c> first (<c>UnitDamager.as:68-82</c>), then <c>setWeapon()</c> (<c>:84</c>), then
        /// <c>kolammo</c>/<c>och</c> from the placement (<c>:85-95</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Why this is not in the brain.</b> The mount is a controller-level object: it is
        /// created through <c>EnemyController.EquipWeapon</c> and advanced by <c>TickWeapons</c>, both of
        /// which live below the brain. The module only decides <i>when</i> to pull the trigger.</para>
        ///
        /// <para><b>The order matters and is the oracle's.</b> <c>setWeapon</c> runs <i>before</i> the
        /// placement's <c>kolammo</c>/<c>och</c> are read, and the tip-1 arm then overwrites both from
        /// the weapon itself (<c>:167-176</c>) — so a <c>damshot</c> placement cannot widen its own
        /// burst, while a <c>damgren</c> one can. Reading the attributes first would invert that.</para>
        /// </remarks>
        public override void ApplyPlacement(UnitInstance placement)
        {
            base.ApplyPlacement(placement);

            if (Brain == null) return;

            if (Brain.Kind == TrapKind.BearTrap)
            {
                // AS3 `UnitTrap.as:29-34`: a previously rearmed bear trap loads as F_PLAYER; a fresh
                // room bear trap with no authored fraction stays Neutral (Unit.as:454) so it catches
                // both the player and raiders/monsters/robots.
                string rearmAttr = placement != null ? placement.GetAttribute("rearm", string.Empty) : string.Empty;
                bool isRearmed = string.Equals(rearmAttr, "1", StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(rearmAttr, "true", StringComparison.OrdinalIgnoreCase);
                if (isRearmed)
                {
                    SetRuntimeFaction(FactionType.Player);
                }
                else if (placement == null || !placement.fraction.HasValue)
                {
                    SetRuntimeFaction(FactionType.Neutral);
                }

                return;
            }

            if (Brain.Kind == TrapKind.Damager)
            {
                EquipDamagerWeapon(placement);
                return;
            }

            if (Brain.Kind == TrapKind.Transmitter)
            {
                // AS3's constructor/`putLoc` pair. `putLoc` is the last thing that runs before the
                // unit is pushed into `loc.units`, so it belongs on the placement seam and not on
                // the module — the module only ever sees the resolved mount.
                ApplyTransmitterPlacement(placement);
            }
        }

        /// <summary>
        /// <c>UnitTransmitter.putLoc()</c> (<c>UnitTransmitter.as:38-67</c>) — decide the mount from
        /// the tiles around the spawn point, then move, turn and pin the body.
        /// </summary>
        /// <remarks>
        /// <para><b>Only when <c>cep &lt; 0</c>, which is why the box branch comes first.</b>
        /// <c>new UnitTransmitter("box")</c> sets <c>cep = 0</c> in the constructor
        /// (<c>:32-36</c>), so the oracle skips the tile ladder entirely; the box spawn carries that
        /// fact as a <c>transm="box"</c> placement attribute and lands in
        /// <see cref="TransmitterMountPlacement.ShelfBox"/>.</para>
        ///
        /// <para><b>The probes are four <c>getAbsTile</c> calls and their order is the oracle's.</b>
        /// Ground at <c>+10</c> (AS3 y-down, so 10 px <i>below</i> the feet) short-circuits the whole
        /// method; then ceiling at <c>-50</c>, then the left wall at <c>(-40, -10)</c>, then the
        /// right. Each of the last three sets <c>fixed</c>, moves the body and draws frame 2.</para>
        /// </remarks>
        private void ApplyTransmitterPlacement(UnitInstance placement)
        {
            string marker = placement != null
                ? placement.GetAttribute(TransmitterRules.ShelfBoxAttribute, string.Empty)
                : string.Empty;

            if (string.Equals(marker, TransmitterRules.BoxMountMarker, StringComparison.OrdinalIgnoreCase))
            {
                ApplyTransmitterMount(TransmitterMountPlacement.ShelfBox);
                return;
            }

            RoomInstance room = Room;
            if (room == null) return;

            Vector2 feetPixels = RoomLocalFeetPixels();
            float spriteWidth = SpriteSizePixels.x > 0f ? SpriteSizePixels.x : 30f;

            // AS3's `param3 + 10` / `param3 - 50` / `(param2 ± 40, param3 - 10)` are y-down; the
            // port's room-local space is y-up, so "below" subtracts and "above" adds.
            bool groundEmpty = !room.IsWallAtRoomLocalPixels(
                feetPixels + new Vector2(0f, -TransmitterRules.GroundProbeBelowPixels));
            if (!groundEmpty)
            {
                // `putLoc`'s gate fails: the transmitter is standing on something and every branch
                // below is skipped. Frame 1, no rotation, and — as in AS3 — no `fixed`.
                ApplyTransmitterMount(TransmitterMountPlacement.FreeStanding);
                return;
            }

            bool ceilingSolid = room.IsWallAtRoomLocalPixels(
                feetPixels + new Vector2(0f, TransmitterRules.CeilingProbeAbovePixels));
            bool leftWallSolid = room.IsWallAtRoomLocalPixels(
                feetPixels + new Vector2(-TransmitterRules.WallProbePixels,
                                          TransmitterRules.WallProbeAbovePixels));
            bool rightWallSolid = room.IsWallAtRoomLocalPixels(
                feetPixels + new Vector2(TransmitterRules.WallProbePixels,
                                          TransmitterRules.WallProbeAbovePixels));

            ApplyTransmitterMount(TransmitterRules.ResolveMount(
                groundEmpty, ceilingSolid, leftWallSolid, rightWallSolid, spriteWidth));
        }

        /// <summary>
        /// Apply one resolved <c>putLoc</c> branch: nudge the body, draw the mounted frame, rotate or
        /// mirror it, and pin it.
        /// </summary>
        /// <remarks>
        /// <b>The rotation sign differs from AS3's.</b> Flash's positive rotation is clockwise; Unity's
        /// positive z is counter-clockwise, so <c>vis.osn.rotation = 90</c> is <c>-90</c> here. The
        /// transmitter's ceiling art is asymmetric, so getting this backwards is visible.
        /// </remarks>
        private void ApplyTransmitterMount(TransmitterMountPlacement mount)
        {
            TransmitterMount = mount.Kind;
            Pinned = mount.IsFixed;
            if (!mount.IsMounted) return;

            if (mount.OffsetPixels != Vector2.zero)
            {
                transform.position += WorldCoordinates.PixelToUnity(mount.OffsetPixels);
            }

            ApplySpriteSheetFrame(mount.VisualFrameIndex);

            if (!Mathf.Approximately(mount.RotationDegrees, 0f))
            {
                UnitAnimator animator = GetComponentInChildren<UnitAnimator>(true);
                animator?.SetVisualRotationDegrees(mount.RotationDegrees);
            }

            if (mount.MirrorVisual && _visualRenderer != null)
            {
                _visualRenderer.flipX = true;
            }
        }

        /// <summary>
        /// This body's feet in <b>room-local pixels</b> — the space AS3's <c>X</c>/<c>Y</c> and
        /// <c>getAbsTile</c> share.
        /// </summary>
        private Vector2 RoomLocalFeetPixels()
        {
            Vector2 worldPixels = (Vector2)transform.position * TileQueryConstants.UnitToPixel;
            Vector2 origin = TileQuery != null
                ? TileQuery.OriginPixel
                : WorldCoordinates.RoomOriginPixel(Room);
            return worldPixels - origin;
        }

        /// <summary>
        /// AS3 <c>UnitDamager.setWeapon</c> (<c>UnitDamager.as:104-180</c>) plus the constructor's
        /// ammo reads.
        /// </summary>
        private void EquipDamagerWeapon(UnitInstance placement)
        {
            int tip = Definition != null ? Definition.damagerTip : DamagerTrapRules.DefaultTip;

            string tr = placement != null ? placement.GetAttribute("tr", "0") : "0";
            if (string.IsNullOrEmpty(tr)) tr = "0";

            string weaponId = DamagerTrapRules.ResolveWeaponId(tip, tr, RollShooterWeapon());
            if (weaponId == null) return;

            EnemyWeaponMount mount = EquipWeapon(weaponId);
            if (mount == null)
            {
                // `if(currentWeapon == null) currentWeapon = Weapon.create(this,"lshot")`
                // (UnitDamager.as:160-163) — a row naming a weapon that does not exist still shoots.
                mount = EquipWeapon("lshot");
                if (mount == null) return;
                weaponId = "lshot";
            }

            _damagerWeaponId = weaponId;

            if (tip == DamagerTrapRules.TipThrower)
            {
                // `this.kolammo = this.och = 3` (:144) — unless the placement authored its own.
                _damagerKolAmmo = ReadIntAttribute(placement, "kolammo", DamagerTrapRules.ThrowerBurst);
                _damagerOch = ReadIntAttribute(placement, "och", DamagerTrapRules.ThrowerBurst);
                return;
            }

            // Tip 1: the burst comes from the WEAPON, not the placement (:167-176).
            //
            // `kolammo = currentWeapon.holder` is `WeaponDefinition.magazineSize` (the importer maps
            // `holder` onto it). `och = currentWeapon.satsQue` is NOT imported — the AS3 field is derived
            // from the weapon's `<sats cons>` block, which the port reads only for its cost. The magazine
            // size is the stand-in: `och` is compared against `noch`, a shot counter, so
            // `och = magazineSize` means "fire the magazine, then go dormant", and `kolammo <= 0`
            // disarms it in the same tick. The alternative — the declaration default of 1 — would give
            // a five-round `lshot` exactly one shot per wake, which is the "the wall gun fires once and
            // stops" shape this fix exists to remove.
            WeaponDefinition def = mount.Definition;
            int magazine = def != null && def.magazineSize > 0 ? def.magazineSize : 1;
            DamagerTrapRules.ResolveShooterBurst(
                weaponHolder: magazine,
                weaponSatsQue: magazine,
                out _damagerKolAmmo,
                out _damagerOch);
        }

        /// <summary>The 1..5 roll <c>setWeapon</c> makes when <c>tr == "0"</c>
        /// (<c>UnitDamager.as:108-111</c>).</summary>
        private static int RollShooterWeapon() => UnityEngine.Random.Range(1, 6);

        private static int ReadIntAttribute(UnitInstance placement, string key, int fallback)
        {
            if (placement == null) return fallback;

            string raw = placement.GetAttribute(key, string.Empty);
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
                ? value
                : fallback;
        }

        /// <summary>
        /// Move this unit to a <b>room-local pixel</b> position — the port's stand-in for AS3
        /// <c>Unit.teleport(x, y, 1)</c> (<c>Unit.as:2804-2826</c>) that the turret's <c>port</c>
        /// command and the <c>tele</c> particle use. Zeroes velocity, clears levitation and clears
        /// groundedness, matching the oracle's <c>levit = 0; isLaz = 0</c>.
        /// </summary>
        public void TeleportToRoomLocalPixels(Vector2 roomLocalPixels)
        {
            PFE.Core.HostWriteGuard.Check(PFE.Core.SimAuthority.Authoritative);

            Vector2 origin = TileQuery != null
                ? TileQuery.OriginPixel
                : WorldCoordinates.RoomOriginPixel(Room);
            Vector2 worldPixels = roomLocalPixels + origin;

            TilePhysicsController motor = GetComponent<TilePhysicsController>();
            if (motor != null)
            {
                motor.TeleportTo(worldPixels.x, worldPixels.y);
            }
            else
            {
                transform.position = WorldCoordinates.PixelToUnity(worldPixels);
            }

            SetVelocityPixelsPerFrame(Vector2.zero);
            SetGrounded(false);
            if (IsLevitated)
            {
                SetLevitated(false);
            }
        }

        /// <summary>
        /// AS3 <c>UnitDamager.command("dam")</c> (<c>UnitDamager.as:374-380</c>) — <c>activate()</c>,
        /// and nothing else.
        ///
        /// <para><b>This is the verb the detonator's script uses.</b>
        /// <c>rooms_begin/room_1_4</c> hangs <c>&lt;scr targ="trExpl1" act="dam"/&gt;</c> on the
        /// <c>detonator</c> box; pressing it runs that action, which resolves <c>trExpl1</c> through the
        /// unit half of the <c>@targ</c> table and lands here. Without this override the command reached
        /// <see cref="UnitController.Command"/>, matched nothing, returned <c>false</c>, and the script
        /// runner logged "no object or unit matches that uid" — the fuse was connected to a dead end.</para>
        ///
        /// <para><b>Gated on <see cref="TrapBrain.Kind"/> because one controller now serves the whole
        /// trap family.</b> The deleted <c>DamagerController</c> answered the verb as a class fact; the
        /// id-keyed kind is the same fact, and gating keeps a turret — or a bear trap — that a script
        /// mistakenly addresses <c>dam</c> to on the ordinary "no such verb" path, exactly as before.</para>
        ///
        /// <para><b>Falls through to the base for every other verb.</b> AS3's override does not call
        /// <c>super</c>, so <c>activate</c>/<c>fraction</c> are inert on a damager there. Keeping them
        /// live is a deliberate superset: no shipped data addresses either verb at a damager, and
        /// silently swallowing them would make a future script fail with no diagnostic.</para>
        /// </summary>
        public override bool Command(string verb, string value)
        {
            if (Brain != null
                && Brain.Kind == TrapKind.Damager
                && verb != null
                && string.Equals(verb.Trim(), "dam", StringComparison.OrdinalIgnoreCase))
            {
                return Brain.ActivateDamager();
            }

            return base.Command(verb, value);
        }

        protected override void Awake()
        {
            base.Awake();
            if (_brain == null)
            {
                _brain = GetComponent<TrapBrain>();
            }
        }

        /// <summary>
        /// Hide any held weapon visual owned by a damager trap on death — AS3 <c>Unit.remVisual()</c> /
        /// <c>initBurn()</c> (<c>Unit.as:2916-2934, 4469-4481</c>) removes every <c>childObjs</c> weapon
        /// display object when the unit is exterminated or starts dissolving. Also forwards death to
        /// <see cref="TrapBrain.OnControllerDeath"/> for AS3 <c>UnitTrigger.die()</c> and
        /// <c>UnitDamager.dropLoot()</c>.
        /// </summary>
        protected override void OnDeath()
        {
            Brain?.OnControllerDeath();
            DamagerWeaponMount?.SetHeldVisualVisible(false);

            base.OnDeath();

            // `UnitTransmitter.expl()` (`UnitTransmitter.as:69-72`) — `newPart("metal", 4)`. The
            // oracle's `Unit.die()` only calls `expl()` on the non-dissolving exterminate arm, so a
            // transmitter that burns away leaves no debris; `IsCorpseRemoved` is that arm. Read after
            // `base.OnDeath()`, which is what decides the corpse arm.
            if (Brain != null && Brain.Kind == TrapKind.Transmitter && IsCorpseRemoved)
            {
                Vector2 centrePixels = (Vector2)transform.position * TileQueryConstants.UnitToPixel
                                       + new Vector2(0f, SpriteSizePixels.y * 0.5f);
                for (int i = 0; i < TransmitterRules.MetalPartsOnDeath; i++)
                {
                    EmitParticle("metal", centrePixels);
                }
            }
        }
    }

    /// <summary>
    /// The turret mount — AS3 <c>UnitTurret</c>. Six mounts share one controller and are told apart by
    /// their definition id, which <c>UnitTurret.as:94</c> stamps as <c>"turret" + turrettip</c>.
    ///
    /// <para><b>What this class owns: the weapon.</b> The oracle's constructor builds it directly —
    /// <c>currentWeapon = new Weapon(this, "turret" + this.tr)</c> (`UnitTurret.as:126-127</c>) — with
    /// <c>tr</c> taken from the saved object, then the placed <c>&lt;obj&gt;</c> node, then a
    /// difficulty band (`:46-65</c>): 1-3 below <c>locDifLevel</c> 10, 1-5 below 15, 1-7 at or above
    /// it. There is no candidate table and no chance roll — the id is <c>"turret" + tr</c>, full stop,
    /// which is why <see cref="UnitWeaponSelector"/> is deliberately not used here the way
    /// <see cref="ArmedShooterController"/> uses it.</para>
    ///
    /// <para>The brain fires it: <c>TrapBrain.TickTurret</c> aims and holds the trigger, and
    /// <c>EnemyBrain.TickWeapons</c> advances the mount at the end of the tick.</para>
    /// </summary>
    [RequireComponent(typeof(TrapBrain))]
    public class TurretController : TrapController, IDirectionalShieldProvider
    {
        public new const string ControllerId = "UnitTurret";
        public new const string ControllerAlias = "turret";

        /// <summary>The id this mount resolved to equip, or null when the placement carries no
        /// <c>tr</c> and no difficulty band was available. Equipped once.</summary>
        private string _turretWeaponId;

        /// <summary>The live mount for <see cref="_turretWeaponId"/>, or null when nothing was equipped
        /// (no weapon services, or a definition-less test spawn).</summary>
        public EnemyWeaponMount TurretWeaponMount =>
            _turretWeaponId != null ? GetWeaponMount(_turretWeaponId) : null;

        /// <summary>
        /// AS3 <c>UnitTurret</c>'s constructor (<c>:121-125</c>): <c>if(turrettip == 5) { invulner = true; }</c>.
        /// The boss mount cannot be hurt at all.
        /// </summary>
        public override bool IsInvulnerable =>
            base.IsInvulnerable
            || TurretMountMath.TipOfDefinitionId(Definition != null ? Definition.id : null) == 5;

        protected override float ArmourPoolLevelScale(int level) =>
            TurretMountMath.LevelArmourHpScale(level);

        protected override float ArmourRatingLevelScale(int level) =>
            TurretMountMath.LevelArmourScale(level);

        /// <summary>
        /// AS3 <c>UnitTurret.setLevel</c> (<c>UnitTurret.as:271-286</c>) — replaces
        /// <c>Unit.setLevel</c> without calling super, so every factor is the turret's own: HP and
        /// armour pool × (1 + 0.2·L), armour/marmor/skin × (1 + 0.1·L), crit +0.01·L, observation
        /// <c>min(L, 20) · (0.8..1.2)</c>, weapon damage × (1 + 0.12·L).
        /// </summary>
        protected override void ApplySpawnLevel()
        {
            if (!BeginSpawnLevel())
            {
                return;
            }

            if (_stats == null)
            {
                return;
            }

            // This override does not call super, so damWall stays the row's unscaled value.
            SetSpawnWallDamage(_stats.wallDamage);

            if (_unitStats == null || SpawnLevelValue <= 0)
            {
                return;
            }

            int level = SpawnLevelValue;

            float hp = BaseMaxHpValue * TurretMountMath.LevelHpScale(level);
            _unitStats.MaxHp.Value = hp;
            _unitStats.CurrentHp.Value = hp;
            _unitStats.critChanceBonus = TurretMountMath.LevelCritFlat(level);
            _unitStats.skinResistance = _stats.skinThickness * TurretMountMath.LevelSkinScale(level);
            SetLevelObservationBonus(
                TurretMountMath.LevelObservationBonus(level, UnityEngine.Random.value));
        }

        /// <summary>
        /// AS3 <c>currentWeapon.damage *= 1 + level * 0.12</c> (<c>UnitTurret.as:285</c>) — the
        /// turret's weapon factor is the same for every weapon it can equip (there is no tip==0
        /// split on the turret override).
        /// </summary>
        protected override float LevelWeaponDamageScale(WeaponDefinition def) =>
            TurretMountMath.LevelWeaponDamageScale(UnitLevel);

        protected override void Awake()
        {
            base.Awake();
            if (Brain != null) Brain.Kind = TrapKind.Turret;
        }

        /// <summary>
        /// AS3 <c>UnitTurret.damage()</c> (<c>UnitTurret.as:493-523</c>): the armoured turret
        /// (<c>turret3</c>, <c>turrettip == 3</c>) raises a transient frontal shield
        /// (<c>shithp = 1000</c>, <c>shitArmor = 25</c>) that is bypassed (<c>shitArmor = 0</c>) on
        /// flanking/rear hits and cleared right after <c>super.damage()</c> returns.
        /// </summary>
        bool IDirectionalShieldProvider.TryGetHitShield(
            in PendingDamage hit, out float shieldHp, out float shieldArmor, out bool persistShieldDrain)
        {
            string unitId = Definition != null ? Definition.id : null;
            if (TurretMountMath.TipOfDefinitionId(unitId) != 3)
            {
                shieldHp = 0f;
                shieldArmor = 0f;
                persistShieldDrain = true;
                return false;
            }

            bool isMelee = hit.Context.Weapon != null && hit.Context.Weapon.weaponType == WeaponType.Melee;
            float turretXPx = transform.position.x * PFE.Systems.Map.TileQuery.TileQueryConstants.UnitToPixel;
            bool hasAttackerX = false;
            float attackerXPx = 0f;
            if (isMelee && ViewRegistry != null && hit.Context.OwnerId.IsValid)
            {
                UnitController attacker = ViewRegistry.FindByEntityId(hit.Context.OwnerId);
                if (attacker != null)
                {
                    hasAttackerX = true;
                    attackerXPx = attacker.transform.position.x * PFE.Systems.Map.TileQuery.TileQueryConstants.UnitToPixel;
                }
            }

            shieldHp = TurretMountMath.ArmoredTurretShieldHp;
            shieldArmor = TurretMountMath.ResolveArmoredTurretShieldArmor(
                facingSign: FacingDirection,
                hasBullet: hit.HasBullet,
                isMeleeWeapon: isMelee,
                turretXPx: turretXPx,
                hasAttackerX: hasAttackerX,
                attackerXPx: attackerXPx,
                incomingDirX: hit.Context.KnockbackDir.x);
            persistShieldDrain = false;
            return true;
        }

        /// <summary>
        /// AS3 <c>UnitTurret.hack(param1)</c> (<c>UnitTurret.as:385-414</c>) — the mount is the only
        /// unit in the game that answers a <c>hack_robot</c> terminal.
        ///
        /// <para><c>0</c> shuts it down (<c>sleep = true</c>, barrel parked at <c>π/2</c>,
        /// <c>findCel = false</c>); <c>1</c> and <c>2</c> both hand it to the player
        /// (<c>fraction = F_PLAYER</c>) — <c>1</c> additionally pays the turret's XP once, resets the
        /// AI ladder to Watch and drops the target. Every non-zero arm zeroes <c>xp</c>.</para>
        /// </summary>
        public override void Hack(int mode = 0)
        {
            EnemyWeaponMount mount = TurretWeaponMount;
            RangedWeaponController ranged = mount != null ? mount.Controller as RangedWeaponController : null;

            int awardXp = mode == 1 && Faction != FactionType.Player && XpReward > 0 ? XpReward : 0;

            base.Hack(mode);

            // UnitTurret.as:396 / :409 — hack(1) and hack(2) both write `this.reprog = true`.
            // hack(0) only sleeps the mount and leaves `reprog` untouched (UnitTurret.as:385-393).
            if (mode != 0)
            {
                IsReprogrammed = true;
            }

            TrapBrain trap = Brain;
            if (trap != null)
            {
                switch (mode)
                {
                    case 0:
                        trap.IsArmed = false;
                        trap.Disabled = true;
                        break;

                    case 1:
                    case 2:
                    default:
                        trap.Disabled = false;
                        trap.IsArmed = true;
                        SetRuntimeFaction(FactionType.Player);
                        break;
                }
            }
            else if (mode != 0)
            {
                SetRuntimeFaction(FactionType.Player);
            }

            if (mode == 0)
            {
                mount?.SetFiring(false);
                if (ranged != null)
                {
                    ranged.ForceRot = TurretMountMath.HackParkedRot;
                    ranged.Drot = TurretSweepMath.HiddenDrot;
                }

                Brain?.OnHacked(0);
                return;
            }

            // `if(fraction != F_PLAYER && xp > 0 && loc) loc.takeXP(xp, X, Y, true); … xp = 0;`
            if (awardXp > 0)
            {
                AwardXpToPlayer();
            }
            SetXpReward(0);

            Brain?.OnHacked(mode);
        }

        /// <summary>
        /// AS3 <c>UnitTurret.otryv()</c> (<c>UnitTurret.as:443-463</c>) — the turret override of
        /// <c>Unit.otryv()</c>, delegated to the brain which owns the mount tip and the effects.
        /// </summary>
        public override void Otryv()
        {
            if (Brain != null)
            {
                Brain.DetachFromMount();
                return;
            }

            base.Otryv();
        }

        /// <summary>
        /// AS3 <c>UnitTurret.command("shoot")</c> → <c>currentWeapon.attack()</c>
        /// (<c>UnitTurret.as:470-473</c>) — the trigger a room script can pull.
        ///
        /// <para><b>The two shipped callers</b> are <c>buttons1</c>'s <c>knop1</c> and
        /// <c>talisman</c>'s trigger area, both of which name their turret by the authored
        /// <c>uid</c> (<c>buttons1_a2</c>, <c>talisman_a2</c>) so the action lands here through
        /// <c>ScriptRunner</c>'s <c>@targ</c> lookup → <c>RoomUnitSpawner.UnitCommand</c> →
        /// <c>UnitController.Command</c>.</para>
        ///
        /// <para><b>Gated on <see cref="TrapBrain.Kind"/> for the reason
        /// <see cref="TrapController.Command"/> documents.</b> One controller serves the whole trap
        /// family; a bear trap or a damager a script addresses <c>shoot</c> to must fall through to the
        /// base and be reported, not fire.</para>
        ///
        /// <para><b>Host-authoritative.</b> The base <c>UnitController.Command</c> opens with
        /// <c>HostWriteGuard.Check</c>; this override returns before reaching it, so the guard is
        /// repeated here. A client that ran this would latch a trigger on a mirrored mount that the
        /// host never fired — the shot would exist only on that peer.</para>
        /// </summary>
        public override bool Command(string verb, string value)
        {
            if (Brain != null
                && Brain.Kind == TrapKind.Turret
                && verb != null)
            {
                string v = verb.Trim();

                if (string.Equals(v, "shoot", StringComparison.OrdinalIgnoreCase))
                {
                    PFE.Core.HostWriteGuard.Check(PFE.Core.SimAuthority.Authoritative);
                    return Brain.ShootTurret();
                }

                if (string.Equals(v, "alarma", StringComparison.OrdinalIgnoreCase))
                {
                    PFE.Core.HostWriteGuard.Check(PFE.Core.SimAuthority.Authoritative);
                    Alarma();
                    return true;
                }

                if (string.Equals(v, "hack", StringComparison.OrdinalIgnoreCase))
                {
                    PFE.Core.HostWriteGuard.Check(PFE.Core.SimAuthority.Authoritative);
                    Hack(0);
                    return true;
                }

                if (string.Equals(v, "port", StringComparison.OrdinalIgnoreCase))
                {
                    PFE.Core.HostWriteGuard.Check(PFE.Core.SimAuthority.Authoritative);
                    TryPortCommand(value);
                    return true;
                }
            }

            return base.Command(verb, value);
        }

        /// <summary>
        /// AS3 <c>UnitTurret.command("port", "x:y")</c> (<c>UnitTurret.as:481-489</c>):
        /// <c>teleport((int(x) + 0.5) * tileX, (int(y) + 1) * tileY, 1); aiState = 2; aiTCh = 60;</c>.
        /// </summary>
        void TryPortCommand(string value)
        {
            if (!AreaPortRules.TryParsePort(value, out int tileX, out int tileY)) return;

            RoomInstance room = Room;
            int roomHeight = room != null ? room.height : WorldConstants.ROOM_HEIGHT;
            int border = room != null ? room.borderOffset : 0;
            Vector2 destination = TurretMountMath.PortDestinationRoomLocalPixels(
                tileX, tileY, roomHeight, border);

            TeleportToRoomLocalPixels(destination);
            Brain?.SetTurretLadderState(TurretAIStateMath.Spotted, 60);
        }

        /// <summary>
        /// AS3 <c>UnitTurret</c>'s constructor order: the weapon is built inside the constructor,
        /// which is before <c>putLoc</c> and therefore before the placement's own attributes are read
        /// for anything else. The port's equivalent moment is <see cref="Initialize"/> (where
        /// <c>Stats</c> first exists), so the id is resolved from the placement as soon as the
        /// placement arrives and the mount is built at both seams.
        /// </summary>
        public override void Initialize(UnitDefinition definition, UnitStats stats)
        {
            base.Initialize(definition, stats);
            TryEquipTurretWeapon();
        }

        /// <summary>
        /// Read the placement — AS3's <c>setPos</c> reaching back for the node the constructor was
        /// handed. This is the last act of the spawner, so both <c>Stats</c> and the weapon services
        /// are already in place.
        /// </summary>
        public override void ApplyPlacement(UnitInstance placement)
        {
            base.ApplyPlacement(placement);
            if (placement == null) return;
            _turretWeaponId = ResolveTurretWeaponId(placement, LocationDifficulty);
            TryEquipTurretWeapon();
        }

        /// <summary>The late-arrival seam: weapon services handed over after Initialize.</summary>
        protected override void OnWeaponServicesReady() => TryEquipTurretWeapon();

        private void TryEquipTurretWeapon()
        {
            if (string.IsNullOrEmpty(_turretWeaponId)) return;
            if (Stats == null || !HasWeaponServices) return;
            EquipWeapon(_turretWeaponId);
            BindTurretParts();
        }

        /// <summary>
        /// The weapon <c>tr</c> — <c>UnitTurret.as:46-65</c>'s value, which <c>animate()</c> then feeds
        /// to <c>vis.osn.puha.gotoAndStop(this.tr)</c> as a <em>frame number</em> (<c>:298</c>). The id
        /// is <c>"turret" + tr</c>, so the frame is the id's tail.
        /// </summary>
        public int Tr
        {
            get
            {
                if (string.IsNullOrEmpty(_turretWeaponId)) return 1;
                return int.TryParse(_turretWeaponId.Substring(TurretMountMath.IdPrefix.Length),
                                    NumberStyles.Integer, CultureInfo.InvariantCulture, out int tr)
                    ? tr
                    : 1;
            }
        }

        /// <summary>
        /// Hand the presenter the live aim and AI state.
        ///
        /// <para><b>Two binds, because the art and the weapon arrive at different times.</b>
        /// <see cref="TurretPartPresenter.Attach"/> runs in the spawner's sprite pass, which is before
        /// this controller exists; the weapon is equipped here, once <c>Stats</c> and the weapon services
        /// are both present. A single bind would have to be in whichever of the two is later, and that
        /// is not knowable from either side — so the art half is built early and the state half is
        /// attached when it exists.</para>
        /// </summary>
        private void BindTurretParts()
        {
            EnemyWeaponMount mount = TurretWeaponMount;
            if (mount == null) return;

            // The weapon half of putLoc — aRot/forceRot/drot/fixRot. Set from here because this is the
            // one seam both arrival orders pass through: the mount may be built by Initialize (before
            // the placement) or by OnWeaponServicesReady (after it), and this runs on both.
            if (Brain is TrapBrain trap)
            {
                trap.ApplySweepToWeapon(mount);
            }

            // ── AS3 `currentWeapon.auto = true` — UnitTurret.as:130 ────────────────────────────────
            //
            // The oracle's constructor writes this immediately after `new Weapon(this, "turret"+tr)`
            // (:126) and `rot = forceRot` (:129), and it is NOT redundant with the row: a weapon's
            // default is `auto = rapid <= 6` (Weapon.as:856), so four of the eight turret rows —
            // turret2 (10), turret4 (30), turret7 (25), turret3 (40), AllData.as:1810-1856 — come out
            // SEMI-automatic. A semi-automatic weapon under a trigger that is held every frame locks
            // itself out: `attack()` takes `if(!param1 && !auto && t_auto > 0) { t_auto = 3; ++pow;
            // return; }` (:1296-1302) while `step()` is what decays t_auto to 2 (:1225-1227), so the
            // counter is refreshed above its own floor on every frame and never reaches 0.
            //
            // That is the reported "some turrets fire once or twice and then stare at me": exactly
            // the four slow mounts, and exactly one shot each (measured — 24 fixtures in
            // .workbuddy-ai/tools/agentverify/turretfire). The four fast mounts were never affected
            // because rapid <= 6 already made them automatic, which is why the symptom looked
            // arbitrary.
            //
            // Set on the INSTANCE, not in the assets: `auto` is a per-mount override in the oracle,
            // and the importer rewrites `autoMode` from the row's `@auto` attribute on every import,
            // so a data-side fix would be silently reverted by the next `Run Full Import`.
            mount.MarkAutomaticTrigger();

            // The position half of putLoc — UnitTurret.setWeaponPos (UnitTurret.as:422-441).
            //
            // Read from TurretParts.Placements, the same table the gun sprite is positioned from, so
            // the barrel is drawn and fired from one point. `LocalPixels` flips the oracle's y-down
            // Flash sign into the port's y-up room space; nothing else is transformed.
            string unitId = Definition != null ? Definition.id : null;
            if (TurretParts.TryGetPlacements(unitId, out Vector2 gunFlash, out _))
            {
                mount.HoldOffsetPixels = TurretParts.LocalPixels(gunFlash);
            }

            TurretPartPresenter parts = GetComponentInChildren<TurretPartPresenter>(true);
            if (parts == null) return;

            parts.Bind(mount.Controller != null ? mount.Controller.State : null, Brain, Tr);
        }

        private const int TurretMetalPartsOnDeath = 4;

        /// <summary>
        /// AS3 <c>UnitTurret.expl()</c> (<c>UnitTurret.as:416-420</c>) and <c>Unit.remVisual()</c> /
        /// <c>initBurn()</c> (<c>Unit.as:2916-2934, 4469-4481</c>): hide the mount's weapon visuals,
        /// emit the non-dissolving metal + miniexpl burst, and immediately sync
        /// <see cref="TurretPartPresenter"/> with the body renderer so the barrel and state lamp vanish
        /// on the death tick instead of remaining floating in mid-air.
        /// </summary>
        protected override void OnDeath()
        {
            TurretWeaponMount?.SetHeldVisualVisible(false);

            base.OnDeath();

            // AS3 `Unit.die()` (`Unit.as:4324-4368`) only calls `expl()` on the non-dissolving
            // `expl(); exterminate()` arm (`IsCorpseRemoved`), never when elemental damage takes the
            // `initBurn` dissolve arm (`CorpseState.Dissolving`). `Unit.newPart()` (`Unit.as:2961-2967`)
            // emits at `(X, Y - scY / 2)` in AS3 y-down space, which is `(x, y + height * 0.5)` in Unity
            // y-up pixels.
            if (IsCorpseRemoved)
            {
                Vector2 centrePixels =
                    (Vector2)transform.position * PFE.Systems.Map.TileQuery.TileQueryConstants.UnitToPixel
                    + new Vector2(0f, SpriteSizePixels.y * 0.5f);
                for (int i = 0; i < TurretMetalPartsOnDeath; i++)
                {
                    EmitParticle("metal", centrePixels);
                }

                EmitParticle("miniexpl", centrePixels);
            }

            TurretPartPresenter parts = GetComponentInChildren<TurretPartPresenter>(true);
            if (parts != null)
            {
                parts.SyncFromBody();
            }
        }

        /// <summary>
        /// AS3 <c>UnitTurret.as:46-65</c> — the <c>tr</c> that picks the weapon row, then
        /// <c>:126-127</c>'s <c>new Weapon(this, "turret" + this.tr)</c>. The arithmetic lives in
        /// <see cref="TurretMountMath"/> so the band roll is assertable offline.
        /// </summary>
        internal static string ResolveTurretWeaponId(UnitInstance placement, float locationDifficulty)
        {
            string authored = placement != null ? placement.GetAttribute("tr", null) : null;
            return TurretMountMath.WeaponId(
                TurretMountMath.Tr(authored, locationDifficulty, () => UnityEngine.Random.value));
        }
    }

}
