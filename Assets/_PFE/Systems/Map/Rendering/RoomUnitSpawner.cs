using System;
using System.Collections.Generic;
using System.Globalization;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Data.Definitions.Campaign;
using PFE.Entities.Enemies;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Enemies.Bosses;
using PFE.Entities.Pets;
using PFE.Entities.Units;
using PFE.Systems.Audio;
using PFE.Systems.Campaign;
using PFE.Systems.Combat;
using PFE.Systems.Map.Scripting;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Physics;
using PFE.Systems.Weapons;
using UnityEngine;
using VContainer;
using EntityId = PFE.Core.Ids.EntityId;
using PFE.Core.Ids;

namespace PFE.Systems.Map.Rendering
{
    /// <summary>
    /// Turns a room's <see cref="UnitInstance"/> records into live GameObjects.
    ///
    /// <para><b>Why this class had to exist.</b> <c>room.units</c> had consumers but no producer:
    /// <c>RoomPopulator</c> wrote the records and <c>RoomStateSnapshot</c> serialized them, and
    /// <b>nothing in the repo ever instantiated a <c>UnitController</c></b> — every reference was a
    /// <c>GetComponent&lt;UnitController&gt;()</c> in <c>Projectile</c>, <c>ThrownObject</c>,
    /// <c>TilePhysicsController</c> or a presenter. So authored enemies existed as data and were never
    /// drawn, which is why the camp's training dummies were invisible even once they were correctly
    /// classified.</para>
    ///
    /// <para>It follows <see cref="RoomObjectVisualManager"/>: one presenter GameObject per record,
    /// parented under the room, positioned in room-local pixel space, destroyed with the room.</para>
    /// </summary>
    public sealed class RoomUnitSpawner : IUnitCommandHost, IAreaUnitHost
    {
        /// <summary>Units that failed the identity gate at spawn, and whether the first one has been
        /// logged. A unit without an id is invisible to every peer for its whole life — the projector
        /// can only report it as <c>noId</c> climbing — so the failure is counted and named once
        /// rather than swallowed by the <c>if</c> that guards the stamp.</summary>
        private int _unstampedUnits;
        private bool _unstampWarned;

        /// <summary>How many spawned units never received an entity id. The session readback shows
        /// the same fact as <c>noId</c> on the projection line; this one is the spawner's own count.</summary>
        public int UnstampedUnitCount => _unstampedUnits;

        /// <summary>
        /// How many units lost their <b>deterministic</b> room-spawn id to a live holder and were given a
        /// host-minted runtime id instead (see <see cref="TryRecoverIdentity"/>).
        ///
        /// <para>Non-zero is not a healthy number — it means a stable id was taken, so a room re-entry
        /// that expects the same id for the same map slot will not get it. It is, however, a *far* better
        /// number than the alternative: the unit is replicated and addressable rather than invisible.
        /// The counter exists so the trade-off is visible instead of silent.</para>
        /// </summary>
        public int RecoveredUnitCount => _recoveredUnits;

        private int _recoveredUnits;
        private bool _recoveryWarned;

        /// <summary>
        /// Sorting-order band base for units on <see cref="MapSortingLayers.BackgroundPhysicalObjects"/>.
        ///
        /// <para>AS3 places every unit — including turrets (<c>UnitTurret</c> inherits <c>Unit.sloy</c>)
        /// — on <c>visObjs[2]</c> (<c>Unit.as:592</c>), strictly in front of every room box/locker on
        /// <c>visObjs[0..1]</c> (<c>Box.as:394-472</c>). In Unity both physical props and units share
        /// <see cref="MapSortingLayers.BackgroundPhysicalObjects"/>; props compute
        /// <c>visual.sortingOrder - row</c> (<c>&lt;= 1</c>), whereas bare <c>-row</c> caused turret
        /// bases (and units generally) to tie or lose to same-row/lower-row props while turret gun/lamp
        /// parts (<c>+1/+2</c>) rendered in front. Shifting units into a dedicated positive band keeps
        /// unit-vs-unit Y depth ordering intact while ensuring every unit body renders above room
        /// props.</para>
        /// </summary>
        public const int UnitSortingOrderBase = 200;

        /// <summary>
        /// Computes a unit's <c>SpriteRenderer.sortingOrder</c> on
        /// <see cref="MapSortingLayers.BackgroundPhysicalObjects"/> from its room-local Y coordinate in
        /// pixels (lower on screen draws in front, strictly above room props).
        /// </summary>
        public static int ComputeUnitSortingOrder(float yPixels)
        {
            return UnitSortingOrderBase - Mathf.FloorToInt(yPixels / Mathf.Max(1f, WorldConstants.TILE_SIZE));
        }

        /// <summary>
        /// The AS3 controller class → port type map. Keyed on the <c>cl=</c> attribute of the
        /// <b>definition</b> row, which is what AS3 reads: <c>Unit.as:702</c> reassigns its local
        /// <c>node</c> to <c>AllData.d.obj.(@id == id)[0]</c> and <c>:708</c> then reads
        /// <c>cn = node.@cl;</c> from that. The <i>placed</i> node (the one carrying <c>turn</c>) never
        /// carries <c>cl</c> — 0 of the 564 room assets under <c>Resources/Rooms</c> do.
        ///
        /// <para>One entry today, deliberately. The other ~44 <c>vis = new …</c> sites in the oracle's
        /// unit scripts are not ported, and inventing a family registry before a second brain exists
        /// would be guessing at its shape — the same mistake the ShotPlan and AI docs warn about.</para>
        /// </summary>
        static readonly Dictionary<string, Type> ControllerTypes =
            new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase)
            {
                // Training
                [TrainingDummyController.ControllerId] = typeof(TrainingDummyController),

                // Companions — AS3 `UnitPet` is one class for the phoenix, the owl and the moon
                // (`UnitPlayer.as:446-465`). The row ids themselves must NOT map here: `phoenix` already
                // resolves to the wild bird's `FlyerController`, which is a different class reading the
                // same row. A pet therefore carries `controllerId = "pet"`, which is what
                // `PetSpawner` writes. See `PetController.ControllerId`.
                [PetController.ControllerId] = typeof(PetController),

                // NPCs — the one row that is not a family. `<obj id='npc' cl='UnitNPC'/>`
                // (AllData.as:4926) is what every authored NPC placement resolves to, and `vendor` and
                // `doctor` are the same class with a different persona (AllData.as:4927-4928).
                [UnitNPCController.ControllerId] = typeof(UnitNPCController),
                ["vendor"] = typeof(UnitNPCController),
                ["doctor"] = typeof(UnitNPCController),

                // Captives — AS3 `UnitCaptive`, free interaction only (`UnitCaptive.as:108-136`).
                [UnitCaptiveController.ControllerId] = typeof(UnitCaptiveController),
                ["UnitCaptive"] = typeof(UnitCaptiveController),
                ["captive"] = typeof(UnitCaptiveController),

                // ── The archetype collapse ──────────────────────────────────────────────────────────
                //
                // Every family below routes to ONE controller per archetype. The per-class leaf
                // controllers (`RaiderController`, `DronController`, `BloatController`, …) are deleted;
                // the class facts they carried — brain Kind, placement-ai vocabulary, secondary weapon,
                // griffin arm, death-split — are resolved from the unit id by
                // `PFE.Entities.Enemies.UnitArchetypeRules` when the definition is assigned. The table
                // still carries every AS3 class id and alias so the 4-step fallback chain resolves the
                // same keys as before; they now land on the family's archetype controller.

                // Family 10 — ArmedShooter (AS3 UnitRaider + UnitSlaver/Zebra/Ranger/Encl/Merc/Necros;
                // the necros' distinct placement-ai vocabulary is id-keyed, and the merc's griffin arm
                // is gated on `UnitDefinition.armSprite`).
                [ArmedShooterController.ControllerId] = typeof(ArmedShooterController),
                [ArmedShooterController.ControllerAlias] = typeof(ArmedShooterController),
                ["UnitSlaver"] = typeof(ArmedShooterController),
                ["slaver"] = typeof(ArmedShooterController),
                ["UnitZebra"] = typeof(ArmedShooterController),
                ["zebra"] = typeof(ArmedShooterController),
                ["UnitRanger"] = typeof(ArmedShooterController),
                ["ranger"] = typeof(ArmedShooterController),
                ["UnitEncl"] = typeof(ArmedShooterController),
                ["encl"] = typeof(ArmedShooterController),
                ["UnitMerc"] = typeof(ArmedShooterController),
                ["merc"] = typeof(ArmedShooterController),
                ["UnitNecros"] = typeof(ArmedShooterController),
                ["necros"] = typeof(ArmedShooterController),

                // Family 11 — Undead. `spectre` is NOT a zombie: AS3 UnitSpectre extends Unit and the
                // roster guide forbids routing it to ZombieBrain, so it spawns as a brain-less plain
                // EnemyController (it stands, takes damage, dies). Its `collisionTip = 0` is id-keyed.
                [ZombieController.ControllerId] = typeof(ZombieController),
                [ZombieController.ControllerAlias] = typeof(ZombieController),
                ["UnitGhoul"] = typeof(ZombieController),
                ["ghoul"] = typeof(ZombieController),
                ["UnitDead"] = typeof(ZombieController),
                ["dead"] = typeof(ZombieController),
                ["UnitSpectre"] = typeof(EnemyController),
                ["spectre"] = typeof(EnemyController),

                // Family 12 — Alicorn / Magic
                [AlicornController.ControllerId] = typeof(AlicornController),
                [AlicornController.ControllerAlias] = typeof(AlicornController),

                // The boss alicorn's blades — AS3 `UnitScythe`. Registered on the UNIT id, not on a
                // `cl=` row, because that is how the oracle resolves it: `Unit.as:694` special-cases
                // `id == "scythe"` ahead of the XML lookup, so no `<obj cl='UnitScythe'/>` row exists
                // and `scythe.asset` carries an empty `controllerId`.
                [ScytheController.ControllerId] = typeof(ScytheController),

                // Family 13 — Robot (AS3 UnitAIRobot + Robobrain/Eqd/Dron/Protect/Gutsy/Sentinel/
                // SpriteBot/Vortex/Roller/Msp). The brain Kind, the `quiet`-only AI vocabulary and the
                // `robofire`/`robomlau` secondaries are all id-keyed; `eqd` lands here because its asset
                // has empty controllerId AND parentId, so the chain falls through to unitId "eqd" (F2).
                [RobotController.ControllerId] = typeof(RobotController),
                ["robot"] = typeof(RobotController),
                ["UnitRobobrain"] = typeof(RobotController),
                ["robobrain"] = typeof(RobotController),
                ["UnitEqd"] = typeof(RobotController),
                ["eqd"] = typeof(RobotController),
                ["UnitDron"] = typeof(RobotController),
                ["dron"] = typeof(RobotController),
                ["dront"] = typeof(RobotController),
                ["UnitProtect"] = typeof(RobotController),
                ["protect"] = typeof(RobotController),
                ["UnitGutsy"] = typeof(RobotController),
                ["gutsy"] = typeof(RobotController),
                ["UnitSentinel"] = typeof(RobotController),
                ["sentinel"] = typeof(RobotController),
                ["UnitSpriteBot"] = typeof(RobotController),
                ["spritebot"] = typeof(RobotController),
                ["UnitVortex"] = typeof(RobotController),
                ["vortex"] = typeof(RobotController),
                ["UnitRoller"] = typeof(RobotController),
                ["roller"] = typeof(RobotController),
                ["UnitMsp"] = typeof(RobotController),
                ["msp"] = typeof(RobotController),

                // Family 14 — Flyer (AS3 UnitBloat + UnitBat/UnitPhoenix/UnitBloatEmitter). The kind
                // — drift bloat, diving bat, one-hit phoenix, emitting nest — is id-keyed.
                [FlyerController.ControllerId] = typeof(FlyerController),
                [FlyerController.ControllerAlias] = typeof(FlyerController),
                ["UnitBat"] = typeof(FlyerController),
                ["bat"] = typeof(FlyerController),
                ["bloodwing"] = typeof(FlyerController),
                ["bloodwing2"] = typeof(FlyerController),
                ["UnitPhoenix"] = typeof(FlyerController),
                ["phoenix"] = typeof(FlyerController),
                ["UnitBloatEmitter"] = typeof(FlyerController),
                ["ebloat"] = typeof(FlyerController),

                // Family 15 — Climber. The ant nest is AS3 UnitAntEmitter (extends UnitBloatEmitter)
                // and keeps its own controller because its brain is the flyer's, not the climber's.
                [ClimberController.ControllerId] = typeof(ClimberController),
                [ClimberController.ControllerAlias] = typeof(ClimberController),
                ["UnitAntEmitter"] = typeof(AntEmitterController),
                ["eant"] = typeof(AntEmitterController),

                // Family 16 — Beast (AS3 UnitMonstrik + UnitHellhound/UnitSlime). The kind is id-keyed.
                [BeastController.ControllerId] = typeof(BeastController),
                [BeastController.ControllerAlias] = typeof(BeastController),
                ["rat"] = typeof(BeastController),
                ["molerat"] = typeof(BeastController),
                ["scorp"] = typeof(BeastController),
                ["scorp1"] = typeof(BeastController),
                ["scorp2"] = typeof(BeastController),
                ["scorp3"] = typeof(BeastController),
                ["tarakan"] = typeof(BeastController),
                ["UnitHellhound"] = typeof(BeastController),
                ["hellhound"] = typeof(BeastController),
                ["hellhound1"] = typeof(BeastController),
                ["UnitSlime"] = typeof(BeastController),
                ["slime"] = typeof(BeastController),
                ["cryoslime"] = typeof(BeastController),
                ["pinkslime"] = typeof(BeastController),

                // Family 17 — Aquatic
                [AquaticController.ControllerId] = typeof(AquaticController),
                [AquaticController.ControllerAlias] = typeof(AquaticController),
                ["fish"] = typeof(AquaticController),
                ["fish1"] = typeof(AquaticController),
                ["fish2"] = typeof(AquaticController),
                ["fish3"] = typeof(AquaticController),

                // Family 18 — Trap / Stationary. The turret keeps its own controller — the mount's
                // weapon, hack and sweep are a real behaviour cluster; the other six emplacements are
                // the TrapBrain kind resolved from the id, and the detonator's `dam` verb is answered
                // by TrapController for the damager kind alone.
                [TurretController.ControllerId] = typeof(TurretController),
                [TurretController.ControllerAlias] = typeof(TurretController),
                ["turret0"] = typeof(TurretController),
                ["turret1"] = typeof(TurretController),
                ["turret2"] = typeof(TurretController),
                ["turret3"] = typeof(TurretController),
                ["turret4"] = typeof(TurretController),
                ["turret5"] = typeof(TurretController),
                ["UnitTrap"] = typeof(TrapController),
                ["trap"] = typeof(TrapController),
                ["mtrap"] = typeof(TrapController),
                ["UnitTrigger"] = typeof(TrapController),
                ["trigcans"] = typeof(TrapController),
                ["trigridge"] = typeof(TrapController),
                ["trigplate"] = typeof(TrapController),
                ["triglaser"] = typeof(TrapController),
                ["trcans"] = typeof(TrapController),
                ["trlaser"] = typeof(TrapController),
                ["trplate"] = typeof(TrapController),
                ["trridge"] = typeof(TrapController),
                ["UnitDamager"] = typeof(TrapController),
                ["damgren"] = typeof(TrapController),
                ["damshot"] = typeof(TrapController),
                ["damexpl1"] = typeof(TrapController),
                ["expl1"] = typeof(TrapController),
                ["UnitMWall"] = typeof(TrapController),
                ["mwall"] = typeof(TrapController),
                ["UnitTransmitter"] = typeof(TrapController),
                ["transm"] = typeof(TrapController),
                ["transmitter"] = typeof(TrapController),
                ["UnitDestr"] = typeof(TrapController),
                ["destr1"] = typeof(TrapController),
                ["destr"] = typeof(TrapController),

                // Bosses
                [BossController.ControllerId] = typeof(BossController),
                [BossController.ControllerAlias] = typeof(BossController),
                [BossRaiderController.ControllerId] = typeof(BossRaiderController),
                [BossRaiderController.ControllerAlias] = typeof(BossRaiderController),
                ["bossraider"] = typeof(BossRaiderController),
                [BossEnclController.ControllerId] = typeof(BossEnclController),
                [BossEnclController.ControllerAlias] = typeof(BossEnclController),
                ["bossencl"] = typeof(BossEnclController),
                [BossNecrController.ControllerId] = typeof(BossNecrController),
                [BossNecrController.ControllerAlias] = typeof(BossNecrController),
                ["bossnecr"] = typeof(BossNecrController),
                [BossAlicornController.ControllerId] = typeof(BossAlicornController),
                [BossAlicornController.ControllerAlias] = typeof(BossAlicornController),
                ["bossalicorn"] = typeof(BossAlicornController),
                [BossDronController.ControllerId] = typeof(BossDronController),
                [BossDronController.ControllerAlias] = typeof(BossDronController),
                ["bossdron"] = typeof(BossDronController),
                ["megadron"] = typeof(BossDronController),
                [BossUltraController.ControllerId] = typeof(BossUltraController),
                [BossUltraController.ControllerAlias] = typeof(BossUltraController),
                ["bossultra"] = typeof(BossUltraController),
                ["ultra"] = typeof(BossUltraController),
                [ThunderHeadController.ControllerId] = typeof(ThunderHeadController),
                [ThunderHeadController.ControllerAlias] = typeof(ThunderHeadController),
                ["thunderhead"] = typeof(ThunderHeadController),
                [ThunderTurretController.ControllerId] = typeof(ThunderTurretController),
                [ThunderTurretController.ControllerAlias] = typeof(ThunderTurretController),
                ["ttur"] = typeof(ThunderTurretController),
            };

        readonly RoomInstance _room;
        readonly Transform _parent;
        readonly IUnitDefinitionProvider _definitions;
        readonly Dictionary<UnitInstance, GameObject> _spawned = new Dictionary<UnitInstance, GameObject>();
        readonly List<UnitInstance> _stale = new List<UnitInstance>();

        /// <summary>
        /// The room's tile query, shared by every unit this spawner builds and created lazily on the
        /// first spawn. Shared rather than per-unit because it is a stateless reader over
        /// <c>RoomInstance.tiles</c> — which it reads live, so one instance stays correct as tiles are
        /// destroyed — and because constructing one per unit would rebuild a
        /// <c>UnifiedTileQueryService</c> for each.
        /// </summary>
        ITileQueryService _tileQuery;

        /// <summary>
        /// The port's damage authority, handed to every unit this spawner builds.
        /// </summary>
        /// <remarks>
        /// <para><b>Why the spawner has to pass it and <c>[Inject]</c> cannot.</b> Units here are built
        /// with <c>AddComponent</c>, which VContainer never observes, so a <c>[Inject]</c> field on
        /// <c>UnitController</c> stays null for every spawned unit — the player is the only unit that
        /// gets it, because the player's GameObject is in the scene scope's
        /// <c>autoInjectGameObjects</c>. Without this seam a crate would damage an armoured enemy
        /// exactly as much as a bare one, and the only sign would be a warning in the log.</para>
        ///
        /// <para>Optional, and null is a legitimate state: the spawner is also constructed directly by
        /// tests, and a unit with no damage system falls back to raw HP damage with a loud warning. The
        /// alternative — making it required — would break every existing construction site to no
        /// benefit, since the fallback is observable.</para>
        /// </remarks>
        PFE.Systems.Combat.DamageSystem _damageSystem;

        /// <summary>
        /// The fixed-step simulation, handed to every unit this spawner builds so a motor-less NPC
        /// steps on <c>SimLoop</c> instead of Unity's <c>FixedUpdate</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>Same reason the damage system travels this way, and the same two entry points.</b>
        /// A unit is built with <c>AddComponent</c>, which VContainer never observes, so a
        /// <c>[Inject]</c> field on <c>UnitController</c> cannot reach it and the spawner is the only
        /// handover. The clock has one further reason to be optional: it arrives from
        /// <c>MapBridge</c> through <c>RoomVisualController</c>, and a spawner built directly by a test
        /// has no container at all — in which case every unit keeps the legacy <c>FixedUpdate</c>
        /// driver, which is exactly what the pre-migration tests exercise.</para>
        ///
        /// <para>Null is therefore a legitimate state, not a wiring failure. It is only a failure if
        /// <c>PfeDebugSettings.simTickUnits</c> is on and <c>MapBridge</c> had a clock to hand over —
        /// which is why the handover is gated at <c>MapBridge</c> rather than here.</para>
        /// </remarks>
        PFE.Core.SimClock _simClock;
        PFE.Core.SimLoop _simLoop;

        /// <summary>
        /// The loop whose <c>UnitWorld</c> holds every unit's live record — handed over
        /// <b>unconditionally</b>, unlike <see cref="_simLoop"/>, which is the fixed-step <i>drive</i>
        /// and stays gated on <c>SimTickUnits || UnitMotor</c>.
        ///
        /// <para><b>Why two fields and not one.</b> The snapshot projector reads records out of the
        /// world's dense slot array, so a unit that does not know the loop cannot be projected at all
        /// — it keeps its record in a private fallback and is invisible to every peer. On a default
        /// build both flags are false, so the drive is never attached, and before this field existed
        /// that also meant "no storage": play-test #9's host reported <c>live=7 sync=7 noId=0</c>
        /// beside <c>projUnits=1</c>. Binding the world is a storage fact; driving the units is a
        /// cadence fact. Only the first is unconditional.</para>
        /// </summary>
        PFE.Core.SimLoop _recordLoop;

        /// <summary>
        /// The resolver that turns an effect id into its template — handed to every unit this spawner
        /// builds, so AS3's <c>Unit.effects</c> (<c>Unit.as:494</c>) is not an empty array on a live
        /// NPC.
        /// </summary>
        /// <remarks>
        /// <para><b>Same seam as <see cref="_damageSystem"/>, and the same reason it must travel by
        /// hand.</b> A unit is built with <c>AddComponent</c>, which VContainer never observes, so
        /// <c>[Inject]</c> cannot reach it. The spawner is the only handover — and it needs a content
        /// registry to build the resolver, which arrives down the <c>MapBridge → RoomVisualController
        /// → spawner</c> chain.</para>
        ///
        /// <para><b>Null is a real state, and it is deliberately quiet.</b> A unit with no resolver
        /// keeps the resolver-less set: <c>AddEffect</c> refuses every id rather than materialising a
        /// phantom effect with no behaviour — the "plausible object that does nothing" this project
        /// keeps finding. That is the correct answer for a bare test spawn (which never has a registry),
        /// so this is <i>not</i> one of the noisy seams; a resolver that is present but resolves
        /// nothing is the observable failure, and the debug overlay reports it per unit.</para>
        /// </remarks>
        PFE.Systems.Effects.IEffectDefinitionResolver _effectResolver;

        /// <summary>
        /// The room's particle emitter, handed to every unit so its status effects can draw.
        /// </summary>
        /// <remarks>
        /// <b>The same handover shape as <see cref="_damageSystem"/>, and the same reason.</b> A unit is
        /// built with <c>AddComponent</c>, which VContainer never observes, so the emitter cannot reach
        /// it by <c>[Inject]</c> and the spawner is the only path. Null is legal — a bare test spawn, or
        /// a scene with no particle world — and leaves the unit's sink unset, which means its effects
        /// tick and deal damage but draw nothing. That is quiet by design: a headless unit is a normal
        /// state, not a fault.
        /// </remarks>
        PFE.Systems.Particles.Adapters.RoomParticleEmitter _particleEmitter;

        /// <summary>
        /// The fog read-back the noise ripple asks for, or null when this room has no mask. See
        /// <see cref="SetNoiseVisibilityProbe"/>; handed out alongside the emitter.
        /// </summary>
        System.Func<UnityEngine.Vector3, float?> _noiseVisibilityProbe;

        /// <summary>
        /// The NPC catalogue, handed to every <see cref="UnitNPCController"/> this spawner builds.
        /// </summary>
        /// <remarks>
        /// <para><b>Why an NPC unit needs a second catalogue at all.</b> Every NPC placement in the game
        /// shares one <c>&lt;unit id='npc'&gt;</c> row, so the unit definition cannot say which persona
        /// the instance is. That comes from the placement's <c>npc="calam"</c> attribute, and the persona
        /// row in <c>GameData.as:669</c> is what carries the art, the interaction type, the weapon and
        /// the dialogue table. <c>UnitNPC</c>'s constructor joins the two
        /// (<c>UnitNPC.as:79-91</c>); this is the port's half of that join.</para>
        ///
        /// <para><b>Same handover shape as <see cref="_damageSystem"/>, and the same reason.</b> A unit is
        /// built with <c>AddComponent</c>, which VContainer never observes, so <c>[Inject]</c> cannot
        /// reach it. Null is legal and falls back to the <c>Resources</c>-backed shared provider, so a
        /// spawner constructed directly by a test gets a provider that misses every id rather than a
        /// <c>NullReferenceException</c>.</para>
        /// </remarks>
        INpcDefinitionProvider _npcDefinitions;

        /// <summary>
        /// The session's view pool, when <c>PfeDebugSettings.PooledUnitViews</c> is on (Thread J).
        /// Null is the pre-pool behaviour: each spawn builds its <c>"Visual"</c> child inline and the
        /// child is destroyed with the unit. Non-null: the child is a pooled <see cref="UnitView"/>
        /// acquired at spawn and released — not destroyed — in <see cref="DestroyUnit"/> and
        /// <see cref="DestroyAll"/>, so a room re-entry reuses the renderer and animator instead of
        /// rebuilding them. The hierarchy is identical in both modes; only the construction differs.
        /// </summary>
        readonly UnitViewPool _viewPool;

        /// <summary>
        /// The pooled view behind each spawned record, so teardown can release it before the unit
        /// root goes. Only populated when <see cref="_viewPool"/> is present — an inline-built view
        /// dies with its unit and has nothing to release.
        /// </summary>
        readonly Dictionary<UnitInstance, UnitView> _spawnedViews =
            new Dictionary<UnitInstance, UnitView>();

        /// <summary>
        /// The room's object half of AS3's <c>land.uidObjs</c> table, forwarded to every
        /// <see cref="UnitNPCController"/> so a <b>dialogue</b> script's <c>@targ</c> resolves.
        /// </summary>
        /// <remarks>
        /// <para><b>A second handover, not the same one.</b> <see cref="UnitCommand"/> is this class's
        /// half of the table for the scripts the <i>room</i> runs (<c>surfStory</c>'s
        /// <c>@targ="surfCalam"</c>). A dialogue is a different script with a different context — AS3
        /// builds it as <c>new Script(node, World.w.land, owner, true)</c> (<c>NPC.as:322</c>) and it
        /// runs later, on an interaction — and it needs <i>both</i> halves, because its actions can name
        /// an object (<c>unlock targ="doorRBL1"</c>) as easily as a unit
        /// (<c>check targ="rblCalam"</c>).</para>
        ///
        /// <para><b>Retroactive, for the same reason <see cref="SetNpcDefinitions"/> is.</b> The live
        /// order is <c>RefreshAll()</c> first and <c>AreaTriggerSystem.SetUnitHost</c> after, because the
        /// host answers against spawned GameObjects — so by the time the hosts exist, every NPC in the
        /// room has already been built. A setter that only affected future spawns would leave the whole
        /// first room's dialogues target-less, which is silent from the outside.</para>
        /// </remarks>
        IScriptObjectHost _scriptObjects;

        /// <summary>The unit half of the same handover. See <see cref="_scriptObjects"/>.</summary>
        IUnitCommandHost _scriptUnits;

        /// <summary>
        /// Whether each spawned unit is also given a <see cref="TilePhysicsController"/> — its home on
        /// the hand-rolled AS3 motor (Stage C, path 6), gated by <c>PfeDebugSettings.UnitMotor</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>Why this class is the right place for the handover.</b> Path 6 (the legacy Kinematic
        /// <c>Rigidbody2D</c>) is the <i>only</i> integration path any spawned unit has ever had —
        /// nothing anywhere adds a motor to one — so the guide's "delete path 6" is unreachable until
        /// the units are given a home, and this is the single construction site. See
        /// <c>docs/Roadmap/LLP2D_IMPLEMENTATION_GUIDE.md</c> §0's 2026-10-02 banner (decision D2).</para>
        ///
        /// <para><b>Default off, and the old path stays intact.</b> The <c>Rigidbody2D</c> and
        /// <c>BoxCollider2D</c> are built in both modes; this only <i>adds</i> the motor. That is what
        /// makes it a one-flag A/B rather than a migration, and it is the rollback switch Stage D
        /// removes.</para>
        /// </remarks>
        bool _useTileMotor;

        /// <summary>
        /// The container, used to reach the services a spawned enemy needs that <c>[Inject]</c> cannot
        /// deliver — the projectile factory and the sound service.
        /// </summary>
        /// <remarks>
        /// <para><b>One field rather than four, and that is the point.</b> The weapon and audio
        /// services are all DI singletons the spawner has no other way to see, and threading each of
        /// them as its own constructor parameter would add four more entries to a signature that is
        /// already nine long — each one a thing a future caller can forget. Resolving them here, once,
        /// keeps the seam at one parameter.</para>
        ///
        /// <para>Null is legal and is what every test construction gets: a spawner with no container
        /// builds units with no weapon and no voice, which is exactly the pre-change behaviour and is
        /// reported per unit rather than silently.</para>
        /// </remarks>
        IObjectResolver _resolver;

        /// <summary>Whether <see cref="EnsureCombatServices"/> has run. One attempt, not one per unit.</summary>
        bool _combatServicesResolved;

        IProjectileFactory _projectileFactory;
        ISoundService      _soundService;
        IMusicService      _musicService;
        UnitViewRegistry   _unitViewRegistry;
        EliteEnemyRegistry _eliteRegistry;
        PfeDebugSettings   _debugSettings;
        PFE.Core.Rng.IRngService _rng;

        /// <summary>Unit ids already warned about, so a room full of them warns once each.</summary>
        readonly HashSet<string> _warnedMissingSprite = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> _warnedUnknownController = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// No RNG here on purpose. Facing is the only random input a placement has, and it is resolved
        /// once by <c>RoomPopulator</c> — which owns the spawn stream — and delivered on
        /// <see cref="UnitInstance.facingDirection"/>. A presenter that rolled its own dice would draw
        /// from a different stream than the one that generated the room, and the room would stop being
        /// reproducible from its seed.
        /// </summary>
        public RoomUnitSpawner(
            RoomInstance room,
            Transform parent,
            IUnitDefinitionProvider definitions = null,
            PFE.Systems.Combat.DamageSystem damageSystem = null,
            PFE.Core.SimClock simClock = null,
            PFE.Core.SimLoop simLoop = null,
            PFE.Systems.Effects.IEffectDefinitionResolver effectResolver = null,
            PFE.Systems.Particles.Adapters.RoomParticleEmitter particleEmitter = null,
            bool useTileMotor = false,
            IObjectResolver resolver = null,
            INpcDefinitionProvider npcDefinitions = null,
            UnitViewPool unitViewPool = null)
        {
            _room = room;
            _parent = parent;
            _definitions = definitions ?? ResourcesUnitDefinitionProvider.Shared;
            _damageSystem = damageSystem;
            _simClock = simClock;
            _simLoop = simLoop;
            _effectResolver = effectResolver;
            _particleEmitter = particleEmitter;
            _useTileMotor = useTileMotor;
            _resolver = resolver;
            _npcDefinitions = npcDefinitions;
            _viewPool = unitViewPool;
        }

        /// <summary>
        /// Hand the NPC catalogue to this spawner, including any NPCs it has already built.
        /// </summary>
        /// <remarks>
        /// <para><b>Retroactive, for the same reason <see cref="SetDamageSystem"/> is.</b> The normal
        /// order is a handover before the room exists, so the constructor argument covers it and this
        /// setter never fires. It exists for the other order, because a spawner that only affected
        /// future spawns would leave the first room's NPCs persona-less — no art, no interaction — while
        /// every later room worked, and that state is silent from the outside.</para>
        ///
        /// <para><b>Re-running <c>SetPlacement</c> is safe and deliberate.</b> It is idempotent: it
        /// re-reads the same placement and re-applies the same persona state, and the visibility and
        /// weapon ids it derives are the same ones. Re-doing it is what turns a provider-less NPC into a
        /// real one, which is the whole point of a retroactive setter.</para>
        /// </remarks>
        public void SetNpcDefinitions(INpcDefinitionProvider npcDefinitions)
        {
            _npcDefinitions = npcDefinitions;

            foreach (KeyValuePair<UnitInstance, GameObject> pair in _spawned)
            {
                if (pair.Value != null && pair.Value.TryGetComponent(out UnitNPCController npc))
                {
                    npc.SetNpcProvider(npcDefinitions);
                    npc.SetPlacement(_room != null && pair.Key != null ? pair.Key : null);
                }
            }
        }

        /// <summary>
        /// Hand the room's two script-lookup hosts to this spawner, including any NPCs it has already
        /// built — AS3's single <c>land.uidObjs</c> table, split by ownership in the port.
        /// </summary>
        /// <remarks>
        /// Both arguments are normally the room's <c>AreaTriggerSystem</c>, which implements
        /// <see cref="IScriptObjectHost"/>, <see cref="IUnitCommandHost"/> and
        /// <see cref="ILandScriptHost"/> — the same object <c>AreaTriggerSystem.Runner</c> passes to its
        /// own <c>CreateRunner</c>, so a room script and a dialogue script resolve <c>@targ</c>
        /// identically. Null is tolerated and is exactly the pre-change behaviour: a target-bearing
        /// dialogue action is reported once and skipped.
        /// </remarks>
        public void SetScriptHosts(IScriptObjectHost objects, IUnitCommandHost units)
        {
            _scriptObjects = objects;
            _scriptUnits = units;

            // The same instance serves all three roles (`AreaTriggerSystem` implements every host
            // interface), but it is asked for by name here because the death latch is the one thing on
            // it that needs the room's <see cref="PFE.Systems.Map.Scripting.ScriptRunner"/> rather than
            // a lookup. Null is legal: a spawner built without a scripting layer keeps the latch off.
            _deathScripts = objects as PFE.Systems.Map.Scripting.AreaTriggerSystem;

            // A host that is not the trigger system would leave every death script silently unstarted,
            // and "the boss died and nothing happened" is indistinguishable from "that boss has no
            // script". Say it once instead.
            if (objects != null && _deathScripts == null && !_warnedNoDeathHost)
            {
                _warnedNoDeathHost = true;
                Debug.LogWarning(
                    $"[RoomUnitSpawner] the script host is a {objects.GetType().Name}, not an " +
                    "AreaTriggerSystem, so no unit death script (`scrDie`) can be started. Units still " +
                    "die and drop loot; only the authored death scripts are skipped.");
            }

            foreach (KeyValuePair<UnitInstance, GameObject> pair in _spawned)
            {
                if (pair.Value != null && pair.Value.TryGetComponent(out UnitNPCController npc))
                {
                    npc.SetScriptHosts(_scriptObjects, _scriptUnits);
                }
            }
        }

        /// <summary>
        /// The scripting host that turns a unit's death into its authored script — AS3
        /// <c>Unit.die()</c>'s <c>runScript()</c> (<c>Unit.as:4392</c>, <c>:4483-4489</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Why the spawner and not the unit.</b> <c>UnitController</c> is built with
        /// <c>AddComponent</c>, so nothing injects it and it holds no reference to the room's scripting
        /// layer. This class is the only place that has both the live controller and the room, which is
        /// the same argument <see cref="CheckDeaths"/> makes for polling — except that a death script
        /// cannot be polled: a unit removed from <c>room.units</c> in the frame it dies disappears from
        /// <c>_spawned</c> before any scan sees it, and its script would silently not run.</para>
        ///
        /// <para><b>Subscribed per spawn, released per destroy.</b> The controller's
        /// <c>Died</c> event fires once per death it stays dead from, so the latch is the controller's,
        /// not a second one here.</para>
        /// </remarks>
        private PFE.Systems.Map.Scripting.AreaTriggerSystem _deathScripts;

        /// <summary>Guards the "the host is not a trigger system" warning against one line per room.</summary>
        private bool _warnedNoDeathHost;

        /// <summary>
        /// The record behind each subscribed controller — the reverse of <see cref="_spawned"/>.
        ///
        /// <para>A death script needs the <see cref="UnitInstance"/> (for its <c>scr</c> attribute and
        /// its <c>&lt;scr&gt;</c> children), and the event only carries the controller. Keyed on the
        /// controller rather than searched per death so a room of twenty units does not walk a list on
        /// every kill.</para>
        /// </summary>
        private readonly Dictionary<UnitController, UnitInstance> _deathOwners =
            new Dictionary<UnitController, UnitInstance>();

        void SubscribeDeath(UnitInstance unit, UnitController controller)
        {
            if (controller == null) return;

            // `-=` before `+=` so a respawned record cannot end up subscribed twice — `Spawn` is only
            // reached for a record that is not in `_spawned`, but a controller is reused across a
            // room rebuild in the editor's domain-reload-off mode.
            controller.Died -= OnUnitDied;
            controller.Died += OnUnitDied;
            controller.UnitAlarmScriptRequested -= OnUnitAlarmScriptRequested;
            controller.UnitAlarmScriptRequested += OnUnitAlarmScriptRequested;
            _deathOwners[controller] = unit;
        }

        void UnsubscribeDeath(UnitInstance unit)
        {
            if (unit == null) return;

            // Looked up first and removed after the walk: mutating a dictionary inside its own
            // enumeration is a habit that works until someone adds a line after the removal.
            UnitController owner = null;
            foreach (KeyValuePair<UnitController, UnitInstance> pair in _deathOwners)
            {
                if (!ReferenceEquals(pair.Value, unit)) continue;

                owner = pair.Key;
                break;
            }

            if (owner == null) return;

            owner.Died -= OnUnitDied;
            owner.UnitAlarmScriptRequested -= OnUnitAlarmScriptRequested;
            _deathOwners.Remove(owner);
        }

        /// <summary>
        /// The unit-side half of AS3 <c>Unit.as:1566-1586</c>'s <c>scrAlarm</c> — the brain's first
        /// sighting asks for the placement's authored alarm script and this forwards it to the room's
        /// scripting layer, the same owner split as <see cref="OnUnitDied"/>'s death script.
        /// </summary>
        void OnUnitAlarmScriptRequested(UnitController controller)
        {
            if (controller == null || _room == null) return;
            if (!_deathOwners.TryGetValue(controller, out UnitInstance unit)) return;

            _deathScripts?.OnUnitAlarm(_room, unit);
        }

        void OnUnitDied(UnitController controller)
        {
            if (controller == null || _room == null) return;
            if (!_deathOwners.TryGetValue(controller, out UnitInstance unit)) return;

            // ── The record learns the unit died ────────────────────────────────────────────────────
            //
            // Without these two lines a cleared room refilled itself. The record is the only thing that
            // outlives the view (`RoomVisualController.ClearVisuals` destroys every unit GameObject and
            // `RefreshAll` rebuilds one per record), so a record that still says "alive" is an enemy
            // that respawns every time the player walks back in — the exact report this work started
            // from. Nothing wrote `isDead` at death: the save loader was its only writer, and
            // `RoomInstance.Update`'s prune read a flag that gameplay never set.
            //
            // The flag is written HERE rather than at the prune site because this is the synchronous
            // half of a death (see the Died event's remarks) — the one place that sees every death the
            // unit stays dead from. `RoomInstance.Activate` then drops the record on re-entry, which is
            // AS3's `resetUnits()` timing.
            //
            // Deliberately NOT removing the record from `room.units` here: a prob room's wave counter
            // reads that list mid-fight, and a unit that vanishes the frame it dies would complete a
            // wave a beat early.
            unit.isDead = true;
            unit.currentHealth = 0f;
            unit.hasRuntimeHealth = true;

            _deathScripts?.OnUnitDestroyed(_room, unit);

            // AS3 `Unit.die()`'s tail — `incStat()` (:4394) and `runScript()`'s `questId` /
            // `kill_<weapon>` arms (:4489-4504). The death script above is the *room* half; this is the
            // *campaign* half, and it is why killing five `qid="antF1"` ants closes the `killAnthills`
            // sub instead of counting for nothing.
            //
            // `lastDamageWeaponId` is null and that is a named gap, not an oversight: AS3 sets
            // `dieWeap` from the bullet (`Bullet.as:776-780`) and the port has no such write. The
            // `kill_<weapon>` arm is inert until it does — see `OnUnitKilled`'s remarks for the second
            // missing producer (`Quest.deposit()`, which sets the `look_` latch the arm also needs).
            _deathScripts?.OnUnitKilled(_room, unit, lastDamageWeaponId: null,
                                        xpReward: controller.XpReward);
        }

        /// <summary>
        /// The unit half of AS3's single <c>land.uidObjs</c> lookup — <c>Script.as:218-236</c> resolves
        /// every <c>@targ</c> through one table that holds objects <i>and</i> units.
        /// </summary>
        /// <remarks>
        /// <para><b>Why the unit half lives here and the object half on <c>AreaTriggerSystem</c>.</b> The
        /// two vocabularies are owned by different layers: an object is a record on <c>room.objects</c>
        /// and a unit is a record on <c>room.units</c> whose <i>live</i> controller only this class
        /// holds. The caller (<c>ScriptRunner</c>) still tries both in one place, so the oracle's
        /// single-lookup behaviour stays observable from the script's side.</para>
        ///
        /// <para><b>A unit that is in the room but has no live GameObject is a miss, not a silent
        /// success.</b> Returning <c>true</c> for it would make the runner believe the command ran and
        /// suppress its "no object or unit matches" warning — which is precisely how the original
        /// <c>surfCalam</c> divergence stayed invisible.</para>
        ///
        /// <para><b>The room argument is checked, not ignored.</b> This spawner owns exactly one room's
        /// units, so a call for a different room must miss rather than answer with this room's units —
        /// two rooms are alive at once during any land transition.</para>
        /// </remarks>
        public bool UnitCommand(RoomInstance room, string uidOrCode, string command, string value)
        {
            if (room == null || !ReferenceEquals(room, _room) || string.IsNullOrEmpty(uidOrCode))
            {
                return false;
            }

            if (room.units == null)
            {
                return false;
            }

            for (int i = 0; i < room.units.Count; i++)
            {
                UnitInstance unit = room.units[i];
                if (unit == null || !IsNamed(unit, uidOrCode))
                {
                    continue;
                }

                if (!_spawned.TryGetValue(unit, out GameObject unitObject) || unitObject == null)
                {
                    return false;
                }

                if (!unitObject.TryGetComponent(out UnitController controller))
                {
                    return false;
                }

                return controller.Command(command, value);
            }

            return false;
        }

        /// <summary>
        /// Whether a placement answers to this uid or code — the two keys AS3's table is addressable by.
        /// </summary>
        /// <remarks>
        /// A blank key never matches: every unit placed by the random-enemy pass has an empty
        /// <c>uid</c>, and a <c>uid ?? code</c> chain that fell through on <c>""</c> would resolve a
        /// script's <c>@targ</c> to the first such unit in the room.
        /// </remarks>
        static bool IsNamed(UnitInstance unit, string uidOrCode)
        {
            if (!string.IsNullOrEmpty(unit.uid) &&
                string.Equals(unit.uid, uidOrCode, StringComparison.Ordinal))
            {
                return true;
            }

            return !string.IsNullOrEmpty(unit.code) &&
                   string.Equals(unit.code, uidOrCode, StringComparison.Ordinal);
        }

        // ── lightning emitters (Box.attMoln, Box.as:730-743) ─────────────────────────────────────

        /// <summary>
        /// AS3 <c>Box.attMoln</c> — a lightning plate discharged, and every unit whose body overlaps
        /// it takes <c>plate.molnDamage</c> as <c>D_SPARK</c>.
        ///
        /// <para><b>Why this lives on the spawner and not on the room.</b> <c>attMoln</c> walks
        /// <c>loc.units</c> and needs each one's <i>body</i>; a room holds <see cref="UnitInstance"/>
        /// records, which carry a spawn position and nothing that moves. This class is the only one
        /// that maps a record to its live <see cref="UnitController"/> (<c>_spawned</c>), which is the
        /// same reason <see cref="UnitCommand"/> and <see cref="HasUnitInArea"/> are here.</para>
        ///
        /// <para><b>The box is the oracle's full body AABB.</b> <c>_loc1_.X1..Y2</c> is
        /// <c>X ± sX/2</c> by <c>Y - scY .. Y</c> (<c>Unit.as:1872-1881</c>), which is exactly
        /// <see cref="UnitController.RoomLocalBoundsPixels"/> — <b>not</b> the small feet rect the
        /// ground probes use. A plate is a floor tile, so the two agree for a unit standing on it and
        /// disagree for one whose head is in it, which is the case the oracle charges for.</para>
        ///
        /// <para><b>Host only.</b> The caller gates on authority: a client stepping the same room
        /// advances the same counter (it is a pure function of ticks elapsed) but must not report
        /// damage, which is a write to authoritative health. It sees the result through
        /// <c>SimUnitState.Health</c>.</para>
        ///
        /// <para><b>Dead records are skipped, not pruned.</b> AS3 tests <c>sost == 4</c> and leaves the
        /// corpse in <c>loc.units</c>; <see cref="UnitInstance.IsDead"/> is the port's equivalent and
        /// the room owns the pruning decision.</para>
        /// </summary>
        /// <returns>How many bodies the bolt hit — for the F2 readout and for fixtures.</returns>
        public int ApplyMolnDischarge(RoomInstance room, ObjectInstance plate)
        {
            if (room == null || plate == null || !ReferenceEquals(room, _room) || room.units == null)
            {
                return 0;
            }

            if (plate.molnDamage <= 0f)
            {
                return 0;
            }

            Rect plateBounds = plate.GetApproximateBounds();
            int hits = 0;

            for (int i = 0; i < room.units.Count; i++)
            {
                UnitInstance record = room.units[i];
                if (record == null || record.IsDead)
                {
                    continue;
                }

                if (!_spawned.TryGetValue(record, out GameObject unitObject) || unitObject == null)
                {
                    continue;
                }

                if (!unitObject.TryGetComponent(out UnitController controller))
                {
                    continue;
                }

                Rect body = controller.RoomLocalBoundsPixels();
                if (!MolnRule.Overlaps(
                        plateBounds.xMin, plateBounds.xMax, plateBounds.yMin, plateBounds.yMax,
                        body.xMin, body.xMax, body.yMin, body.yMax))
                {
                    continue;
                }

                if (controller.ApplyBoxLightning(plate.molnDamage))
                {
                    hits++;
                }
            }

            return hits;
        }

        // ── area activators (Area.as:316-344) ────────────────────────────────────────────────────────

        /// <summary>
        /// <c>Area.step()</c>'s unit scan: is there a live unit with this <c>areaTestTip</c> inside the
        /// rectangle? (<c>Area.as:316-331</c>)
        /// </summary>
        public bool HasUnitInArea(
            RoomInstance room, string activatorTip,
            float minX, float maxX, float minY, float maxY)
        {
            return TryFindUnitInArea(room, activatorTip, minX, maxX, minY, maxY, out _, out _);
        }

        /// <summary>
        /// <c>Area.teleport(this.activator)</c> (<c>Area.as:420-428</c>) — move the first matching unit to
        /// the destination, in room-local pixels.
        /// </summary>
        /// <remarks>
        /// <para><b>Two writes, and both are needed.</b> The live controller is what the player sees and
        /// what physics steps; the <see cref="UnitInstance"/> record is what the room's save, its
        /// re-entry rebuild and every script that addresses the unit read. Moving only the first puts a
        /// boss on the far wall until the room is re-entered, and then back where she started — the same
        /// split that made corpses respawn before <c>RoomStateRules</c>.</para>
        ///
        /// <para><b>The motor is the only thing that can move a body safely.</b>
        /// <c>TilePhysicsController.TeleportTo</c> sets the collider's pixel position and clears
        /// <c>dx</c>/<c>dy</c>, so the next step does not collide against the old position and slide her
        /// back. Setting <c>transform.position</c> directly on a motor-driven unit would leave the motor's
        /// own <c>posX/posY</c> behind, which is why the motor-less branch is a separate arm and not a
        /// fallback that runs first.</para>
        /// </remarks>
        public bool TryTeleportFirstUnitInArea(
            RoomInstance room, string activatorTip,
            float minX, float maxX, float minY, float maxY,
            float destinationX, float destinationY, out string unitUid)
        {
            unitUid = string.Empty;

            if (!TryFindUnitInArea(room, activatorTip, minX, maxX, minY, maxY, out UnitInstance record, out UnitController controller))
            {
                return false;
            }

            Vector2 origin = WorldCoordinates.RoomOriginPixel(room);
            Vector2 worldPixels = new Vector2(destinationX + origin.x, destinationY + origin.y);

            TilePhysicsController motor = controller.GetComponent<TilePhysicsController>();
            if (motor != null)
            {
                motor.TeleportTo(worldPixels.x, worldPixels.y);
            }
            else
            {
                controller.transform.position = worldPixels * TileQueryConstants.PixelToUnit;
                controller.SetVelocityPixelsPerFrame(Vector2.zero);
            }

            record.position = new Vector2(destinationX, destinationY);
            unitUid = string.IsNullOrEmpty(record.uid) ? record.code ?? string.Empty : record.uid;
            return true;
        }

        /// <summary>
        /// The scan behind both public methods: first live unit whose <c>areaTestTip</c> matches and whose
        /// body overlaps the rectangle.
        /// </summary>
        /// <remarks>
        /// <para><b>Dead records are skipped, not pruned.</b> AS3 tests <c>sost &lt; 3</c>
        /// (<c>Area.as:322</c>) and leaves the corpse in <c>loc.units</c> until
        /// <c>resetUnits()</c>; <see cref="UnitInstance.IsDead"/> is the port's equivalent, and the room
        /// owns the pruning decision (<see cref="RoomStateRules.PruneDeadUnits"/>). Pruning here would
        /// make a room's wave counters complete a beat early.</para>
        /// </remarks>
        bool TryFindUnitInArea(
            RoomInstance room, string activatorTip,
            float minX, float maxX, float minY, float maxY,
            out UnitInstance foundRecord, out UnitController foundController)
        {
            foundRecord = null;
            foundController = null;

            if (room == null || room.units == null || string.IsNullOrEmpty(activatorTip))
            {
                return false;
            }

            for (int i = 0; i < room.units.Count; i++)
            {
                UnitInstance record = room.units[i];
                if (record == null || record.IsDead)
                {
                    continue;
                }

                if (!_spawned.TryGetValue(record, out GameObject unitObject) || unitObject == null)
                {
                    continue;
                }

                if (!unitObject.TryGetComponent(out UnitController controller))
                {
                    continue;
                }

                if (!string.Equals(controller.AreaTestTip, activatorTip, StringComparison.Ordinal))
                {
                    continue;
                }

                Rect bounds = controller.RoomLocalBoundsPixels();
                if (!AreaPortRules.Overlaps(minX, maxX, minY, maxY, bounds.xMin, bounds.xMax, bounds.yMin, bounds.yMax))
                {
                    continue;
                }

                foundRecord = record;
                foundController = controller;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Resolve the enemy combat services once, from the container.
        ///
        /// <para><b>Once, not once per unit.</b> <c>Resolve</c> is a dictionary lookup but the failure
        /// path is a thrown exception, and a room of twenty enemies should not run twenty of them.</para>
        ///
        /// <para><b>Each resolve is individually guarded.</b> A scene with no <c>SoundService</c>
        /// assigned (the container logs that itself) must still spawn armed enemies, and a scene whose
        /// container cannot supply a factory must still spawn enemies that make a noise on death. One
        /// missing registration must not take the other three down.</para>
        /// </summary>
        void EnsureCombatServices()
        {
            if (_combatServicesResolved) return;
            _combatServicesResolved = true;

            if (_resolver == null) return;

            try { _projectileFactory = _resolver.Resolve<IProjectileFactory>(); } catch { _projectileFactory = null; }
            try { _soundService      = _resolver.Resolve<ISoundService>(); }      catch { _soundService      = null; }
            try { _musicService      = _resolver.Resolve<IMusicService>(); }      catch { _musicService      = null; }
            // Thread E: the view/elite registries are container singletons now, resolved the same
            // try/catch way — a scene without the registration (or a fixture without a container) spawns
            // units that simply never appear in either list, which is the honest containerless answer.
            try { _unitViewRegistry  = _resolver.Resolve<UnitViewRegistry>(); }   catch { _unitViewRegistry  = null; }
            try { _eliteRegistry     = _resolver.Resolve<EliteEnemyRegistry>(); } catch { _eliteRegistry     = null; }
            try { _debugSettings     = _resolver.Resolve<PfeDebugSettings>(); }   catch { _debugSettings     = null; }
            try { _rng               = _resolver.Resolve<PFE.Core.Rng.IRngService>(); } catch { _rng         = null; }
        }

        /// <summary>
        /// Attach AS3 <c>Unit.sndMusic</c> combat music to an enemy (GFX-01). The unit's definition
        /// already carries <c>musicTrack</c>; bosses outrank ordinary enemies (AS3
        /// <c>Unit.setCel</c> gives them the high-priority claim), and a land with
        /// <c>postmusic='1'</c> suppresses combat music entirely (<c>!loc.postMusic</c>).
        /// </summary>
        void AttachCombatMusicEmitter(EnemyController enemy, UnitDefinition definition)
        {
            if (enemy == null || definition == null) return;
            if (string.IsNullOrEmpty(definition.musicTrack)) return;
            if (_room != null && _room.environment != null && _room.environment.postMusic) return;
            if (enemy.GetComponent<UnitCombatMusicEmitter>() != null) return;
            if (_musicService == null) return;

            int priority = EnemyController.CombatMusicPriorityFor(enemy is BossController);
            var emitter = enemy.gameObject.AddComponent<UnitCombatMusicEmitter>();
            emitter.Initialize(_musicService, definition.musicTrack, priority);
            enemy.SetCombatMusicEmitter(emitter);
        }

        /// <summary>
        /// Hand this spawner the container it reaches the weapon/audio services through, including any
        /// units it has already built.
        /// </summary>
        /// <remarks>
        /// <para><b>Retroactive, for the same reason <see cref="SetDamageSystem"/> is.</b> The normal
        /// order is a handover before the room exists — <c>MapBridge.Construct</c> runs, then
        /// <c>Start</c> builds the world — so the constructor argument covers it and this setter never
        /// fires. It exists for the other order, because a spawner that only armed future spawns would
        /// leave the first room's enemies mute and unarmed while every later room fought properly, and
        /// that state is silent from the outside.</para>
        ///
        /// <para><b>Re-resolving is safe and deliberate.</b> <see cref="EnsureCombatServices"/> is
        /// gated on <c>_combatServicesResolved</c>; clearing that flag makes the next call resolve
        /// again, which is what turns a null-container spawner into an armed one. A resolver handed
        /// over twice simply resolves the same singletons twice.</para>
        /// </remarks>
        public void SetCombatServices(IObjectResolver resolver)
        {
            _resolver = resolver;
            _combatServicesResolved = false;
            EnsureCombatServices();

            foreach (KeyValuePair<UnitInstance, GameObject> pair in _spawned)
            {
                if (pair.Value == null) continue;

                // Thread E: retroactive like SetWeaponServices below — a unit built before the resolver
                // arrived must land in the same registries as every later spawn.
                if (pair.Value.TryGetComponent(out UnitController unitController))
                {
                    unitController.AttachViewRegistries(_unitViewRegistry, _eliteRegistry);
                    unitController.SetSoundService(_soundService);
                }

                if (pair.Value.TryGetComponent(out EnemyController enemy))
                {
                    enemy.SetWeaponServices(
                        _projectileFactory, _resolver, _soundService, _debugSettings, _rng);
                    AttachCombatMusicEmitter(enemy, enemy.Definition);
                }
            }
        }

        public int SpawnedCount => _spawned.Count;

        /// <summary>
        /// The room-cleared decision for this room's prob, resolved per call by the caller —
        /// <c>RoomTransitionManager.ProbSessions</c>, which a land build replaces wholesale.
        ///
        /// <para><b>Why a provider and not the registry itself.</b> Holding the object would age: the
        /// next <c>SetProbContext</c> builds a new one and this spawner would keep answering about rooms
        /// that no longer exist. This is the same per-call read <c>AreaTriggerSystem.LandHost</c> makes
        /// for the same reason.</para>
        /// </summary>
        public Func<PFE.Systems.Map.Generation.ProbRoomSessions> ProbSessionsProvider { get; set; }

        /// <summary>
        /// The units already reported dead, so a death is counted once.
        ///
        /// <para><b>AS3's <c>die()</c> fires once per unit</b> (<c>Unit.as:4395-4402</c> is inside it),
        /// and the port's <c>UnitController.OnDeath</c> is reachable more than once for one unit — the
        /// class's own docs say so. A diff-based scan therefore needs its own latch, or one death would
        /// increment <c>killEn</c> twice and clear a room the player has not finished.</para>
        /// </summary>
        private readonly HashSet<UnitInstance> _reportedDeaths =
            new HashSet<UnitInstance>();

        /// <summary>
        /// AS3 <c>if(loc.prob) loc.prob.check()</c> inside <c>die()</c> (<c>Unit.as:4395-4402</c>) and
        /// <c>loc.prob.checkWave(true)</c> (<c>:4499</c>) — "a required unit just died".
        ///
        /// <para><b>Why a scan and not a death callback.</b> A unit is built with <c>AddComponent</c>, so
        /// VContainer never injects it and nothing in this port gives a spawned unit a reference back to
        /// its room — the spawner is the one place that holds both halves. The scan is the inverse of
        /// <see cref="RefreshAll"/>'s model: it reads the live controllers rather than the records, so a
        /// death is visible without a record being removed from <c>room.units</c>.</para>
        ///
        /// <para><b>Only for prob rooms.</b> A non-prob room has no session and costs one dictionary
        /// miss, which is the same cheap answer AS3's <c>if(loc.prob)</c> gives.</para>
        /// </summary>
        public void CheckDeaths()
        {
            if (_room == null || string.IsNullOrEmpty(_room.probId)) return;

            PFE.Systems.Map.Generation.ProbRoomSessions sessions = ProbSessionsProvider?.Invoke();
            if (sessions == null) return;

            PFE.Systems.Map.Generation.ProbRoomSession session = sessions.For(_room);
            if (session == null || session.State.closed) return;

            foreach (KeyValuePair<UnitInstance, GameObject> pair in _spawned)
            {
                UnitInstance record = pair.Key;
                if (record == null || _reportedDeaths.Contains(record)) continue;

                if (pair.Value == null || !pair.Value.TryGetComponent(out UnitController controller))
                {
                    continue;
                }

                if (controller.IsAlive) continue;

                _reportedDeaths.Add(record);

                // The same fact `OnUnitDied` writes, and the reason this scan still has to write it.
                // `Died` is raised from `UnitController.RaiseDeath`, which is the only path a *damage*
                // death takes — but `IsAlive` is just `CurrentHp > 0`, so anything that empties the pool
                // without going through the damage funnel (`UnitStats` written directly, a scripted
                // kill, a despawn-then-revive) leaves a controller that reads dead with no event behind
                // it. That is precisely the hole this scan was written for, so it has to close the record
                // too or a prob room's units would come back on the next entry.
                //
                // It is not a second authority: both writers write the same truth, and the scan runs
                // after the event for every death the event does fire on.
                record.isDead = true;
                record.currentHealth = 0f;
                record.hasRuntimeHealth = true;

                // The oracle's order (Unit.as:4497-4501): scrDie fires, then the wave counter, then the
                // check. The port has no scrDie driver, so this is the two steps that are ported.
                sessions.CheckWave(_room, true);
                sessions.Check(_room);

                if (session.State.closed) return;
            }
        }

        /// <summary>
        /// Hand the damage authority to this spawner, including any units it has already built.
        /// </summary>
        /// <remarks>
        /// <para><b>Retroactive on purpose.</b> A room is usually built before the handover arrives, so
        /// a setter that only affected future spawns would leave the first room's units unarmoured —
        /// the exact "correct-but-empty until someone wires it" state this port keeps hitting. The
        /// already-spawned GameObjects are reachable through <see cref="_spawned"/>, so they are
        /// updated too.</para>
        ///
        /// <para>Replacing the spawner instead would orphan every existing unit's GameObject and spawn a
        /// duplicate of each, which is why this is a setter and not a reconstruct.</para>
        /// </remarks>
        public void SetDamageSystem(PFE.Systems.Combat.DamageSystem damageSystem)
        {
            _damageSystem = damageSystem;

            if (damageSystem == null)
            {
                return;
            }

            foreach (KeyValuePair<UnitInstance, GameObject> pair in _spawned)
            {
                if (pair.Value != null && pair.Value.TryGetComponent(out UnitController controller))
                {
                    controller.SetDamageSystem(damageSystem);
                }
            }
        }

        /// <summary>
        /// Hand the particle emitter to this spawner, including any units it has already built.
        /// </summary>
        /// <remarks>
        /// <para><b>Retroactive, and here that is the <i>common</i> path rather than the exception.</b>
        /// <c>RoomVisualController.SetParticleAdapters</c> records that MapBridge hands the particle
        /// adapters down <i>after</i> the first room may already have been built — so unlike the damage
        /// system, the constructor argument will usually be null and this setter is what actually wires
        /// the first room's units. A spawner that only affected future spawns would leave every unit in
        /// the opening room unable to draw its effects, which reads as "effects are broken" rather than
        /// "the first room missed a handover".</para>
        ///
        /// <para><b>Null propagates rather than being ignored.</b> Unlike
        /// <see cref="SetDamageSystem"/>, passing null here is meaningful: it unsets the sink on every
        /// unit, which is the honest state for a teardown where the emitter is gone.</para>
        /// </remarks>
        public void SetParticleEmitter(PFE.Systems.Particles.Adapters.RoomParticleEmitter emitter)
        {
            _particleEmitter = emitter;

            foreach (KeyValuePair<UnitInstance, GameObject> pair in _spawned)
            {
                if (pair.Value != null && pair.Value.TryGetComponent(out UnitController controller))
                {
                    controller.SetParticleEmitter(emitter);
                }
            }
        }

        /// <summary>
        /// The fog read-back the noise ripple needs, handed to every unit in the room — the sibling of
        /// <see cref="SetParticleEmitter"/>, and installed from the same place for the same reason: a
        /// unit spawned before the handover would otherwise never ripple.
        ///
        /// <para>Unlike the emitter, <b>null is a normal value</b> rather than a teardown: a room with
        /// fog disabled has no mask, and the rule reads that as "visible" — so no ripple, which is what
        /// the oracle does there too. Passing null therefore propagates rather than being ignored.</para>
        /// </summary>
        public void SetNoiseVisibilityProbe(System.Func<UnityEngine.Vector3, float?> probe)
        {
            _noiseVisibilityProbe = probe;

            foreach (KeyValuePair<UnitInstance, GameObject> pair in _spawned)
            {
                if (pair.Value != null && pair.Value.TryGetComponent(out UnitController controller))
                {
                    controller.SetNoiseVisibilityProbe(probe);
                }
            }
        }

        /// <summary>
        /// Hand over the loop whose <c>UnitWorld</c> stores every unit's live record — for every unit
        /// this spawner has built and every one it will build. Unconditional, unlike
        /// <see cref="AttachSimulation"/>.
        ///
        /// <para><b>This is the difference between "seven enemies" and "one enemy on the wire".</b>
        /// The projector reads the world's slot array; a unit whose record lives in its own fallback
        /// is not in that array and is therefore not projected, silently. Play-test #9 measured it:
        /// <c>live=7 sync=7 noId=0</c> with <c>id=2 unattr=1 projUnits=1</c> — the two units the
        /// bridge attaches unconditionally (the local player, the peer body) were the only ones any
        /// peer ever saw, and the five NPCs were invisible for the whole session.</para>
        /// </summary>
        public void BindSimWorld(PFE.Core.SimLoop simLoop)
        {
            _recordLoop = simLoop;

            if (simLoop == null)
            {
                return;
            }

            foreach (KeyValuePair<UnitInstance, GameObject> pair in _spawned)
            {
                if (pair.Value != null && pair.Value.TryGetComponent(out UnitController controller))
                {
                    controller.BindSimWorld(simLoop);
                }
            }
        }

        /// <summary>
        /// Hand the fixed-step simulation to this spawner, including any units it has already built.
        /// </summary>
        /// <remarks>
        /// <para><b>Retroactive, for the same reason <see cref="SetDamageSystem"/> is.</b> The normal
        /// order is a handover <i>before</i> the room exists (<c>MapBridge.Construct</c> runs, then
        /// <c>Start</c> builds the world), so the constructor argument covers it and this setter never
        /// fires. It exists for the other order — a later handover, or a second room built by a spawner
        /// that was created before the clock arrived — because a setter that only affected future
        /// spawns would leave the first room's units on Unity's 50 Hz clock while the rest ran at 30,
        /// which is a difference nothing would report.</para>
        ///
        /// <para><b>Attaching twice is safe and is not a double-registration.</b>
        /// <c>SimLoop.Register</c> de-duplicates, and a unit that is already sim-driven simply keeps
        /// the same registration.</para>
        /// </remarks>
        public void AttachSimulation(PFE.Core.SimClock simClock, PFE.Core.SimLoop simLoop)
        {
            _simClock = simClock;
            _simLoop = simLoop;

            if (simClock == null || simLoop == null)
            {
                return;
            }

            foreach (KeyValuePair<UnitInstance, GameObject> pair in _spawned)
            {
                if (pair.Value != null && pair.Value.TryGetComponent(out UnitController controller))
                {
                    controller.AttachSimulation(simClock, simLoop);
                }
            }
        }

        /// <summary>
        /// Hand the effect-definition resolver to this spawner, including any units it has already
        /// built.
        /// </summary>
        /// <remarks>
        /// <para><b>Retroactive on purpose, for the same reason <see cref="SetDamageSystem"/> is.</b>
        /// The normal order is a handover before the room exists — <c>MapBridge.Construct</c> injects
        /// the registry and passes it down, then <c>Start</c> builds the world — so the constructor
        /// argument covers it. It exists for the other order, because a setter that only affected
        /// future spawns would leave the first room's units unable to resolve any effect id, and that
        /// state is silent from the outside: an enemy with a permanent burning effect simply never
        /// burns.</para>
        ///
        /// <para><b>Attaching twice is safe.</b> <c>EnsureEffects</c> rebuilds the unit's set, so the
        /// caller must hand the resolver over before any effect was added — which is what a spawner
        /// does, at <c>Initialize</c> time.</para>
        /// </remarks>
        public void SetEffectResolver(PFE.Systems.Effects.IEffectDefinitionResolver resolver)
        {
            _effectResolver = resolver;

            if (resolver == null)
            {
                return;
            }

            foreach (KeyValuePair<UnitInstance, GameObject> pair in _spawned)
            {
                if (pair.Value != null && pair.Value.TryGetComponent(out UnitController controller))
                {
                    controller.SetEffectResolver(resolver);
                }
            }
        }

        /// <summary>
        /// Spawn every unit the room has that is not already spawned, and destroy the ones it no longer
        /// has. Mirrors <c>RoomObjectVisualManager.SyncPresenters</c>, because a room's unit list is
        /// mutable (units die, save data is restored).
        /// </summary>
        /// <remarks>
        /// <b>The whole body runs under <see cref="SimAuthorityContext.EnterSimulation"/>
        /// (<see cref="SimLoopRole.Host"/>).</b> Phase D makes every unit record a pure function of the
        /// shared world seed, so a joined peer builds exactly the units the host does — each machine
        /// builds its own world (<c>docs/multiplayer/PHASE_DETERMINISM_TASK.md</c>). Applying a
        /// placement writes <c>[Authoritative]</c> state (hero tier, faction, the hp ceiling), and a
        /// client process's ambient context is <see cref="SimWriteContext.ClientPrediction"/>: left
        /// unscoped, <see cref="HostWriteGuard"/> reads the spawn as a client originating state and
        /// throws — which unwound <c>MapBridge</c>'s boot coroutine at the very first unit, leaving
        /// the peer's player unplaced, with no <c>RoomStreamingManager</c> and no NPCs (play-test
        /// 2026-11-15). This build is neither prediction nor a snapshot mirror; it is the deterministic
        /// construction the host process runs under ambient <see cref="SimWriteContext.HostSimulation"/>
        /// (the "load/Awake" class, see <c>SimAuthorityContext</c>). All callers are synchronous, so
        /// the scope cannot leak across a suspension; the guard stays live for every genuinely
        /// client-originated write everywhere else.
        /// </remarks>
        public void RefreshAll()
        {
            // See the remarks: the deterministic derived build is legal on any peer. HostWriteGuard
            // would otherwise read a client process's ambient ClientPrediction as "originating".
            using (SimAuthorityContext.EnterSimulation(SimLoopRole.Host))
            {
                if (_room?.units == null)
                {
                    DestroyAll();
                    return;
                }

                // AS3 `Location.reactivate` ends with `resetUnits()` (`Location.as:2243`) — corpses leave the
                // room's list when it is re-entered. `Initialize` calls this method on every room build, so
                // this is the port's reactivate moment; see RoomInstance.PruneDeadUnits for why the timing
                // is not "when the unit dies".
                //
                // It also means the loop below cannot meet a dead record, which is why it has no `IsDead`
                // test: the prune is the single owner of that decision, and a second guard here would be a
                // line no test could ever reach.
                _room.PruneDeadUnits();

                _stale.Clear();
                foreach (KeyValuePair<UnitInstance, GameObject> pair in _spawned)
                {
                    _stale.Add(pair.Key);
                }

                for (int i = 0; i < _room.units.Count; i++)
                {
                    UnitInstance unit = _room.units[i];
                    if (unit == null)
                    {
                        continue;
                    }

                    _stale.Remove(unit);

                    if (!_spawned.ContainsKey(unit))
                    {
                        _spawned[unit] = Spawn(unit);

                        // Phase 3.2 (F-05): register the RECORD, not the controller. RefreshAll destroys
                        // and rebuilds the view on every room entry, so controller-scoped registration
                        // would leave a stale entry after a transition. An empty `entityId` is answered
                        // inside the context with a host-assigned runtime id, so no live unit is
                        // anonymous to the replication layer.
                        RuntimeEntityIdContext.TryRegister(unit, unit.entityId);
                    }
                }

                for (int i = 0; i < _stale.Count; i++)
                {
                    DestroyUnit(_stale[i]);
                }

                _stale.Clear();
            }
        }

        /// <summary>
        /// The GameObject built for a unit record, or false when the record has not been spawned (yet).
        ///
        /// <para><b>Needed by callers that add a unit at runtime and then have to talk to it in the same
        /// frame.</b> The alarm's reinforcement is the first one: AS3's <c>enemySpawn</c> calls
        /// <c>_loc5_.alarma()</c> on the unit it just created (<c>Location.as:2990-2997</c>), and the
        /// port has no handle on the GameObject otherwise — <c>RefreshAll</c> builds it inside this
        /// class.</para>
        /// </summary>
        public bool TryGetSpawnedObject(UnitInstance unit, out GameObject spawned)
        {
            spawned = null;
            return unit != null && _spawned.TryGetValue(unit, out spawned) && spawned != null;
        }

        public void DestroyAll()
        {
            foreach (KeyValuePair<UnitInstance, GameObject> pair in _spawned)
            {
                // Before the GameObject goes — this is the room-teardown path, so every damaged unit in
                // the room is about to lose the only place its health exists. See WriteBackUnitState.
                WriteBackUnitState(pair.Key, pair.Value);
                RuntimeEntityIdContext.Unregister(pair.Key);
                ReleaseView(pair.Key);
                DestroyObject(pair.Value);
            }

            // The death subscriptions go with the controllers they were made on, or a torn-down room's
            // spawner keeps a callback alive on a destroyed component for the next room's lifetime.
            foreach (KeyValuePair<UnitController, UnitInstance> pair in _deathOwners)
            {
                if (pair.Key != null) pair.Key.Died -= OnUnitDied;
            }

            _deathOwners.Clear();
            _spawned.Clear();
            _spawnedViews.Clear();
            _stale.Clear();
        }

        GameObject Spawn(UnitInstance unit)
        {
            // ── A room-placed MINE is not a unit ─────────────────────────────────────────────────
            //
            // AS3's `<obj id='mine' cl='Mine' tip='unit'/>` (AllData.as:4989) makes `Location` route a
            // placed mine through `createUnit`, so the port's `RoomPopulator` correctly writes a
            // UnitInstance for it. But a mine's stats live in the WEAPON table (`Mine.as:108`), so
            // there is no `Resources/Units/mine.asset` to find — and the definition-less controller
            // this method used to build had no sprite, no stats and no behaviour. Every room mine in
            // the game was invisible, inert and undamageable.
            //
            // Handled before the definition lookup because there is nothing to look up: the id itself
            // is the answer. `RoomMineFactory` returns null for anything that is not a mine, so a
            // future mine-shaped unit id falls through to the ordinary path rather than being eaten.
            if (RoomMineFactory.IsMineId(unit.unitId))
            {
                PFE.Entities.Weapons.MineObject mine = RoomMineFactory.Create(
                    unit,
                    _parent,
                    PFE.Systems.Weapons.ProjectileSpawner.DefaultMinePrefab,
                    null,
                    _resolver,
                    ResolveTileQuery(),
                    _damageSystem,
                    _room != null && _room.difficulty != null ? _room.difficulty.tipEnemy : -1);

                if (mine != null)
                {
                    return mine.gameObject;
                }
            }

            _definitions.TryGetUnit(unit.unitId, out UnitDefinition definition);

            GameObject unitObject = new GameObject($"Unit_{unit.unitId}");
            if (_parent != null)
            {
                unitObject.transform.SetParent(_parent, false);
            }

            // Position first: a unit whose definition is missing still has to land where the room
            // authored it, so the failure is visible rather than at the origin.
            unitObject.transform.localPosition = WorldCoordinates.PixelToUnity(unit.position);

            // Order matters: UnitController.Awake does GetComponent<Collider2D>() and
            // GetComponent<Rigidbody2D>(), so both must exist before the controller is added.
            Rigidbody2D body = unitObject.AddComponent<Rigidbody2D>();
            body.bodyType = RigidbodyType2D.Kinematic;

            BoxCollider2D collider = unitObject.AddComponent<BoxCollider2D>();
            if (definition != null)
            {
                // AS3 Unit.as:1875-1876 -- `Y1 = Y - scY; Y2 = Y;`. The collision box sits ENTIRELY
                // ABOVE the origin, because the origin is the unit's feet. A box centred on the origin
                // puts half of it inside the floor tile the unit is standing on, which is what a
                // half-buried collider looks like from the physics side.
                collider.size = new Vector2(definition.Width, definition.Height);
                collider.offset = new Vector2(0f, definition.Height * 0.5f);
            }

            // The sprite lives on a CHILD, and that is load-bearing. The unit's own transform has to stay
            // on the feet — the collider above, UnitController's MovePosition and every ground/tile query
            // read it as the unit's position — while the sprite must be drawn 10px BELOW those feet
            // (AS3 `visBmp.y = -blitY + 10`). One transform cannot be both, so the visual moves and the
            // unit does not. UnitSpriteAnchor explains the pivot mismatch this compensates for.
            //
            // Thread J (UnitViewPool): the child is a UnitView in both modes — acquired from the pool
            // when one is attached (and released back on teardown), built inline otherwise. The
            // hierarchy is identical either way: a "Visual" child holding the renderer and the
            // animator, parent-posed by the unit root exactly as the inline build was.
            // Same depth convention as props: lower on screen draws in front, within a dedicated
            // unit band strictly above all room props on BackgroundPhysicalObjects (AS3 puts all
            // units on visObjs[2], Unit.as:592, above every Box on visObjs[0..1], Box.as:394-472).
            int sortingOrder = ComputeUnitSortingOrder(unit.position.y);
            UnitView view;
            if (_viewPool != null)
            {
                view = _viewPool.Acquire(definition, unit, unitObject.transform, sortingOrder);
            }
            else
            {
                var visualObject = new GameObject("Visual");
                visualObject.transform.SetParent(unitObject.transform, false);
                view = visualObject.AddComponent<UnitView>();
                view.Configure(definition, unit, sortingOrder);
            }

            SpriteRenderer renderer = view.BodyRenderer;

            // Naming the gap rather than rendering nothing silently is the point: an invisible enemy
            // that is really there is the hardest kind to diagnose. The collider is still built, so
            // the unit is targetable and damageable while its art is pending.
            if (view.RestingSpriteMissing && _warnedMissingSprite.Add(unit.unitId))
            {
                Debug.LogWarning(
                    $"[RoomUnitSpawner] Unit '{unit.unitId}' has no sprite on its UnitDefinition, so it " +
                    $"is spawned as a collider with no visual. Run PFE/Art/Import Unit Sprites to " +
                    $"populate it; if it stays empty after that, the unit has no <vis> art or its " +
                    $"`stay` cell lies outside its sheet (the importer lists both).");
            }

            // Tracked only when a pool is attached: an inline view dies with the unit root and has
            // nothing to release. See DestroyUnit.
            if (_viewPool != null)
            {
                _spawnedViews[unit] = view;
            }

            // ── The unit's home on the hand-rolled motor (Stage C, path 6) ──────────────────────
            //
            // Added BEFORE the UnitController, and that order is load-bearing: UnitController.Awake
            // does GetComponent<TilePhysicsController>() and derives its `_hasTilePhysics` predicate
            // from it, and Awake runs synchronously inside AddComponent. A motor added afterwards would
            // never be seen, `_hasTilePhysics` would stay false, and BOTH the motor and the unit's own
            // step would run every tick — the classic double-step.
            //
            // No `_room != null` guard: Spawn is only reachable from RefreshAll, which returns early
            // when `_room?.units` is null, so the room is guaranteed here. A guard would be dead code
            // whose comment claimed a failure mode that cannot occur.
            //
            // The Kinematic Rigidbody2D and BoxCollider2D built above are deliberately left in place in
            // both modes. Stage D deletes them; this flag is the rollback switch until then, and the
            // motor syncs `transform.position` itself so a Kinematic body that nothing else writes is
            // harmless.
            if (_useTileMotor)
            {
                var motor = unitObject.AddComponent<TilePhysicsController>();
                motor.MarkUnitOwned();

                if (definition != null)
                {
                    // PIXELS, not world units — and the conversion is the whole point of this line.
                    //
                    // UnitDefinition.Width/Height are world units (the field tooltip says so: "Width
                    // from 'sX' in AS3 (55px = 0.55 units)", Range(0.1f, 2f), and XMLConverter stores
                    // `sX / 100f`), which is what the BoxCollider2D above wants. ConfigureCollisionSize
                    // wants the opposite: its parameters are named widthPixels/heightPixels and the
                    // motor feeds them straight into TileCollisionMath.CheckTileCollisionAt, which
                    // divides by WorldConstants.TILE_SIZE to reach tile coordinates. Passing the world
                    // value raw made every motored unit's collision box 100x too small — 0.55 x 0.70 px
                    // for zombie0 instead of 55 x 70 — so the motor resolved tile collision against a
                    // point while the BoxCollider2D the F6 overlay draws was the right size. The two
                    // boxes must describe one body; UnitCollisionBoxMath is what makes them agree, and
                    // it is a named call rather than an inline `* 100f` so the conversion is testable.
                    motor.ConfigureCollisionSize(
                        UnitCollisionBoxMath.PixelsFromWorldUnits(definition.Width),
                        UnitCollisionBoxMath.PixelsFromWorldUnits(definition.Height));
                }

                // Room context first, then the position — the same order RepositionForRoom documents
                // (P0-2): every subsequent tick resolves tiles against currentRoom, so a stale room
                // means colliding against the old grid at the new coordinates.
                motor.SetRoom(_room);
                motor.SetUnityPosition(unitObject.transform.position);

                if (_simClock != null && _simLoop != null)
                {
                    motor.AttachSimulation(_simClock, _simLoop);
                }
            }

            string effectiveControllerId = !string.IsNullOrWhiteSpace(unit.controllerId)
                ? unit.controllerId
                : definition?.controllerId;
            if (string.IsNullOrWhiteSpace(effectiveControllerId) || !ControllerTypes.ContainsKey(effectiveControllerId))
            {
                if (!string.IsNullOrWhiteSpace(definition?.parentId) && ControllerTypes.ContainsKey(definition.parentId))
                {
                    effectiveControllerId = definition.parentId;
                }
                else
                {
                    string fallbackUnitId = unit.unitId ?? definition?.id;
                    if (!string.IsNullOrWhiteSpace(fallbackUnitId))
                    {
                        effectiveControllerId = fallbackUnitId;
                    }
                }
            }
            Type controllerType = ResolveControllerType(effectiveControllerId);
            var controller = (UnitController)unitObject.AddComponent(controllerType);

            // ── The renderer, for EVERY unit and not only for an NPC ─────────────────────────────
            //
            // This used to sit inside the `npc` branch below, so an enemy's `_visualRenderer` was null
            // for its whole life: `SetVisible` wrote to nothing, `ApplyVisualVisibility` found nothing,
            // and the corpse dissolve's fallback fade had nothing to fade. It is handed over here,
            // immediately after AddComponent and before Initialize, because `Initialize` is where a
            // subclass applies its own art and the seam's contract is that the renderer already exists.
            //
            // The NPC branch below calls it AGAIN on purpose — not redundancy, but ordering: an NPC's
            // persona is resolved in `SetPlacement`, and the visibility that call pushes has to land on a
            // renderer that is already there. Re-pushing afterwards costs one property write.
            controller.SetVisualRenderer(renderer);

            // ── The record's storage, before its identity ────────────────────────────────────────
            //
            // The projector reads unit records out of the shared UnitWorld slot array, and a unit
            // only lands there if it knows the loop. This must run BEFORE AssignEntityId below:
            // that call writes the hash into whichever record is live at that instant, so binding
            // afterwards would leave the world slot at hash 0 while the controller reported a valid
            // id — the exact "seven units, two on the wire" split play-test #9 measured.
            controller.BindSimWorld(_recordLoop);

            // ── Phase 3.3 (F-05 closure): the record's identity, stamped onto the view ─────────────
            //
            // RefreshAll registers the record on the line after this method returns, so registering
            // here is not a second registration: TryRegister is idempotent per record object and
            // returns the same id, box and lifetime. What it buys is availability *at construction* —
            // the controller has no way back to its record (`_spawned` is private and keyed the other
            // way round), so this is the only moment the pair can be handed over.
            //
            // Before `Initialize` on purpose. A subclass that starts simulating inside Initialize would
            // otherwise project EntityHash 0 for its first tick, and the snapshot projector would file
            // it under "anonymous" for exactly the tick a spawn is most likely to be captured.
            //
            // Two tiers, not one attempt. The deterministic room-spawn id is preferred because it is
            // stable across room re-entry; a refusal is then recovered with a host-minted runtime id
            // rather than left anonymous. Only a recovery that also fails leaves the unit unstamped,
            // and that path is counted, named and warned about instead of being swallowed.
            if (RuntimeEntityIdContext.TryRegister(unit, unit.entityId)
                && RuntimeEntityIdContext.TryDescribe(unit, out EntityId unitEntityId, out EntityLifetime unitLifetime))
            {
                controller.AssignEntityId(unitEntityId, unitLifetime);
            }
            else if (TryRecoverIdentity(unit, controller))
            {
                // Recovered. The unit is visible to every peer under a host-minted id; the loss of
                // its deterministic id is counted and named by the recovery itself.
            }
            else
            {
                // Silence here is expensive. A unit that fails this gate keeps EntityHash 0 for its
                // whole life: it is never indexed by the mirror, never collected by the projector, and
                // therefore invisible to every peer — while the panel shows only `noId` climbing and
                // the session looks like a projector fault. The common cause is a deterministic
                // room-spawn id already held by a *different* live record: RegisterCore refuses to
                // replace a holder that is not the same object, so a re-populated room can lose its
                // whole identity in one pass. Named once, counted always.
                _unstampedUnits++;
                if (!_unstampWarned)
                {
                    _unstampWarned = true;
                    Debug.LogWarning("[PFE] room unit '" + unit.unitId + "' (entityId '" + unit.entityId +
                        "') could not be registered and will be invisible to every peer. collisions=" +
                        RuntimeEntityIdContext.CollisionCount +
                        " tracked=" + RuntimeEntityIdContext.TrackedIdCount +
                        " derived=" + RuntimeEntityIdContext.DerivedIdCount);
                }
            }

            // ── Thread E: the view/elite registries, stamped like the id above ───────────────────
            //
            // AddComponent already ran OnEnable, before any handover could — so the controller could
            // not register itself and AttachViewRegistries does it retroactively for this active unit.
            // Before Initialize on purpose: an archetype that promotes in ApplyPlacement (ApplyHeroTier)
            // or targets in its first tick needs both registries already attached. A fixture spawner
            // with no resolver attaches nothing and the unit lives outside both lists.
            EnsureCombatServices();
            controller.AttachViewRegistries(_unitViewRegistry, _eliteRegistry);
            controller.SetSoundService(_soundService);

            // The interned definition id, from the same content id the definition lookup used. `unitType`
            // is `RoomPopulator`'s resolved content id (RoomPopulator.cs:511) and is what SimUnitState's
            // field documents; the runtime spawners (Flyer/Pet/BossSummon/Scythe) set `unitType = unitId`,
            // so the fallback is only for a record built without either — and it lands on 0, which the
            // projector counts rather than hiding.
            string definitionContentId = !string.IsNullOrEmpty(unit.unitType) ? unit.unitType : unit.unitId;
            controller.AssignDefinitionId(ContentInternContext.Units.GetKeyOrDefault(definitionContentId));

            // ...and the seam that turns an `npc` placement into a PERSONA. It has to run before the
            // weapon handover below, because the persona is what carries the weapon id
            // (`<npc id='calam' weap='sniper'/>`, GameData.as:669) and UnitNPC's own constructor
            // creates it on the line after it reads `xml.@npc` (UnitNPC.as:79-91 then :175-185).
            //
            // This is the join the port was missing entirely. An NPC's identity is split across two
            // documents — the unit row says the class is UnitNPC, the placement says which persona
            // (`npc="calam"`), and the persona carries the art, the interaction type, the weapon and the
            // dialogue table. Without it the unit has no sprite, cannot be talked to, and every one of
            // surfStory's five `@targ="surfCalam"` actions lands on a controller that does not
            // understand a single one of them.
            //
            // Same handover shape and the same reason as SetDamageSystem: AddComponent never goes
            // through VContainer, so `[Inject]` cannot reach a spawned unit and the spawner is the only
            // path. `SetRoom` travels with it because the `fly` verb's target is an AS3 tile and the
            // port's room-local Y is mirrored — the room's height is the anchor.
            if (controller is UnitNPCController npcController)
            {
                npcController.SetNpcProvider(_npcDefinitions);
                npcController.SetRoom(_room);

                // The land context a dialogue script is built with — AS3 `new Script(scr, World.w.land,
                // owner, true)`. Usually still null here (the hosts are handed over after RefreshAll, see
                // SetScriptHosts) and filled in retroactively; set here too so the order does not matter.
                npcController.SetScriptHosts(_scriptObjects, _scriptUnits);

                npcController.SetPlacement(unit);

                // The renderer, so the persona's own art can replace the shared `npc` row's (which is
                // null) and so `hide`/`show` have something to act on. Set after SetPlacement, so the
                // persona's initial hidden state is already resolved and the visibility it pushes lands
                // on a renderer that exists.
                npcController.SetVisualRenderer(renderer);
            }

            // ...and the seam that lets an NPC HOLD A WEAPON and MAKE A SOUND. Handed over here, before
            // Initialize, because an archetype equips its weapon in Initialize/OnDefinitionAssigned —
            // the first moment `Stats` is real. Same handover shape and the same reason as
            // SetDamageSystem below: AddComponent never goes through VContainer, so `[Inject]` on the
            // controller cannot reach a spawned unit.
            //
            // Without this the whole weapon stack was player-only: an enemy's `alilight` produced no
            // projectile, no muzzle flare and no report, and no enemy in the project made any sound at
            // all. Both were silent failures — the data was imported and catalogued the whole time.
            // AS3's per-placement `hpmult` (`Unit.as:623-630`, applied at `:1128`) — the authored
            // health multiplier on this `<obj>` row, e.g. the two `hpmult="20"` sniper rangers in
            // `RoomsSerial2.as:6234`. Computed once here because two consumers need the same number:
            // the ceiling below and the armour pool's authored arm inside `Initialize`.
            float healthMultiplier = ResolveHealthMultiplier(unit);

            if (controller is EnemyController enemyController)
            {
                EnsureCombatServices();

                // ── AS3 `Location.createObj`'s `setLevel(enemyLevel)` (Location.as:1191-1203) ──────
                //
                // BEFORE SetWeaponServices and Initialize, because two construction steps read it:
                // `EquipWeapon` stamps the `tip == 0` damage factor on each mount it builds, and
                // `SeedArmourFromDefinition` scales the pool and its rating. Handing it over after
                // Initialize would leave both at the un-levelled value while the body grew.
                //
                // The level is `RoomDifficulty.enemyLevel` — the same number SetLocationDifficulty
                // hands over for the weapon roll — jittered for an ordinary spawn. The jitter is
                // derived from the entity's stable id rather than from a random draw: AS3 uses Flash's
                // unseeded Math.random(), which two machines cannot agree on, and consuming the room's
                // seeded spawn stream would shift every pinned draw count in the layout fixtures.
                if (_room != null && _room.difficulty != null)
                {
                    int spawnLevel = UnitLevelRules.LevelFor(
                        _room.difficulty.enemyLevel,
                        isBoss: controller is BossController,
                        jitterAllowed: true,
                        entityHash: EntityId.ComputeFnv1a64(unit.entityId));

                    enemyController.SetSpawnLevel(spawnLevel, healthMultiplier);
                }

                enemyController.SetWeaponServices(
                    _projectileFactory, _resolver, _soundService, _debugSettings, _rng);

                // ...and AS3's `locDifLevel`, which the weapon roll in Initialize reads. It has to be
                // handed over HERE, before Initialize, because `Unit.getXmlWeapon(param1)` is called from
                // the unit's constructor (`UnitRaider.as:257-272`) and the port mirrors that by rolling
                // in Initialize. See EnemyController.SetLocationDifficulty for why the room's difficulty
                // cannot be reached any other way at this point in the build order.
                //
                // The value is `RoomPopulator.ResolveLocationDifficulty`'s: AS3's `locDifLevel` is
                // `Location.enemyLevel` (`Land.as:983`), not `baseDifficulty`. The two are equal today
                // (RoomGenerator writes both from `template.difficultyLevel`) but the oracle adds a
                // `globalDif` term to `enemyLevel` alone, so reading the field the oracle reads is what
                // keeps this correct when that term lands.
                if (_room != null && _room.difficulty != null)
                {
                    enemyController.SetLocationDifficulty(_room.difficulty.enemyLevel);

                    // ...and AS3's `Location.earMult`, which setLocDif halves on easy difficulty
                    // (`Location.as:32526`). The port derives it in LocationDifficultyPlanner from the
                    // same `globalDif` term the oracle uses, and this is the seam that hands the room's
                    // value to the listener — without it every enemy hears at the neutral 1 and the
                    // difficulty halving is a field nothing reads. See
                    // EnemyController.SetLocationEarMultiplier for why it reaches hearing but not the
                    // alarm radius.
                    enemyController.SetLocationEarMultiplier(_room.difficulty.earMult);
                }

                // ...and AS3's `Location.visMult` — the sight twin of the earMult above, and the term
                // that was missing entirely. `EnemySensors.LocationVisiMult` was declared, multiplied
                // into `EffectiveSightRangePixels`, and assigned nowhere, so every observer in the game
                // saw at the neutral 1 while the oracle multiplied by the room's own value. The surf
                // rooms author `vis='10'`, so their sight range was a tenth of the original's — which is
                // exactly why `surfCalam`, perched at tile (40,7) with the nearest raider at (37,21),
                // never acquired a target. See EnemyController.SetLocationVisibilityMultiplier.
                if (_room != null)
                {
                    enemyController.SetLocationVisibilityMultiplier(
                        _room.environment != null ? _room.environment.visibilityMultiplier : 1f);
                }

                AttachCombatMusicEmitter(enemyController, definition);
            }

            // The seam UnitController.Initialize documents as the missing one: without it the unit has
            // no health, no <vulner> table, and logs "no UnitStats assigned" on every hit.
            //
            // ── The difficulty SETTING's HP cut (AS3 Unit.as:1130-1141) ───────────────────────────
            //
            // The oracle writes `this.hp = this.maxhp = node.@hp * this.hpmult` and then, for a
            // NON-PLAYER unit on easy, scales maxhp down and re-syncs hp:
            //
            //     if(this.fraction != F_PLAYER && World.w.game.globalDif <= 1) {
            //        if(globalDif == 0) this.maxhp *= 0.4;
            //        if(globalDif == 1) this.maxhp *= 0.7;
            //        this.hp = this.maxhp;
            //     }
            //
            // This is the only non-player HP construction site in the port, which is why the multiplier
            // belongs here rather than in the damage pipeline: scaling at the sink would make every
            // subsequent hit recompute a number the oracle froze at construction, and a heal would
            // restore to the wrong ceiling.
            //
            // `this.fraction` at :1130 is the DEFINITION's fraction — `node0 = AllData.d.unit.(@id ==
            // mid)[0]` at :997, read at :1001-1003 — not the placement's. The two differ for the camp
            // turrets: their `<unit>` row carries no `fraction` at all, so the oracle's `this.fraction`
            // is 0 and a camp turret IS scaled, even though its `<obj>` placement says
            // `fraction="100"`. Reading the placement here (which is applied later, at ApplyPlacement
            // below) would quietly exempt them.
            //
            // The port does not model AS3's per-unit `hpmult`, so the multiplier is applied to
            // `definition.health` directly; the oracle's two-step (`*= 0.4` then `hp = maxhp`) and this
            // one-step are the same number, and UnitStats' constructor already seeds hp from maxhp.
            float maxHp = definition != null ? definition.health : 0f;
            if (definition != null)
            {
                int globalDif = GlobalDifficulty.Value;
                bool isPlayerFaction = definition.fraction == FactionType.Player;
                if (DifficultyRules.ScalesUnitHp(globalDif, isPlayerFaction))
                {
                    maxHp *= DifficultyRules.EnemyHpMultiplier(globalDif);
                }

                // `this.hp = this.maxhp = node.@hp * this.hpmult` (Unit.as:1128). After the difficulty
                // cut, because AS3 reads the authored value into `hp` and *then* cuts it — the order is
                // a product either way, but keeping the oracle's order makes the two lines comparable.
                maxHp *= healthMultiplier;
            }

            UnitStats stats = definition != null ? new UnitStats(maxHp, 100f) : null;
            controller.Initialize(definition, stats);

            // ...and the seam that lets a unit SHOW ITS SHIELD. The pool became real when the damage
            // pipeline learned to spend `UnitStats.ShitHp`, but nothing drew it: the alicorn's dome was a
            // private field on its controller that no renderer could read, so a shielded alicorn looked
            // exactly like an unshielded one. This is the reader, and it is the same missing-seam shape
            // as the weapon handover above — AddComponent never goes through VContainer, so the visual
            // has to be built here, where the body renderer and the controller both exist.
            //
            // AFTER Initialize, not before: AlicornController reads its tier from the definition's id
            // there, and the tier is what selects the dome (AS3 UnitAlicorn.as:191).
            //
            // Gated on HasSpellShieldOverlay so an ordinary NPC — whose pool is 0 for its whole life —
            // does not get a component and a per-frame poll that can never draw anything.
            //
            // `UsesBossShieldOverlay` is the second reason to build one, and it is NOT the same
            // question: the boss alicorn has no pool at all (`shithp` is declared and never assigned,
            // so HasSpellShieldOverlay is false for her) yet does draw a dome — `visShit3`, parked on
            // frame 1 in her constructor and shattered by `die()`. Gating on the pool alone is exactly
            // why the Super Alicorn has had no dome since the boss was ported.
            if (controller.HasSpellShieldOverlay || controller.UsesBossShieldOverlay)
            {
                // On the view, not the unit root: the dome sorts one step above the body renderer and
                // rides the same anchor. A decorated view is not recycled — UnitViewPool destroys it
                // on release rather than leaking the dome into the next occupant.
                var shieldOverlay = view.gameObject.AddComponent<UnitShieldOverlay>();
                shieldOverlay.Initialize(
                    stats,
                    controller.ShieldOverlayTier,
                    controller.UsesBossShieldOverlay,
                    renderer,
                    controller);
            }

            // ...and this is the seam that stops it falling through the floor. A unit's groundedness is
            // AS3's `isLaz` (Unit.as:1962) — a question about the tile under its feet — and the port was
            // answering it from Unity collision callbacks instead, whose answer is marginal because the
            // seat is 1 px and 1 px IS Box2D's contact tolerance. UnitGroundProbe documents it.
            controller.SetTileQuery(ResolveTileQuery());

            // ...and the seam that lets it stand on a CRATE. Groundedness is a tile question for flat
            // ground, but a crate is not a tile — it is an ObjectInstance in a list the tile query cannot
            // see — so without this a unit standing on a crate is ungrounded, gravity applies, and
            // MovePosition on a Kinematic body walks it straight down through the crate. That is AS3's
            // Unit.checkShelf (Unit.as:2713-2741), and it is the same missing-seam shape as SetTileQuery
            // above, one layer out. Null when there is no room, which is legal: a bare test spawn keeps
            // the tile-only answer.
            if (_room != null)
            {
                controller.SetObjectPhysicsLayer(_room.ObjectPhysicsLayer);
            }

            // ...and the seam that lets a CRATE hurt it. AS3 Unit.udarBox (Unit.as:4209-4240) applies
            // its damage through `Unit.damage()`, which reads the target's vulnerability table, its
            // `skin` and its armour pool — so the hit has to go through DamageSystem, not through
            // IDamageable.TakeDamage, which is a raw HP subtraction. AddComponent never runs VContainer
            // injection, so `[Inject]` on UnitController cannot reach a spawned unit and this handover
            // is the only path. Null is legal (a test spawn, or a scene without the service) and the
            // unit says so once, loudly, rather than silently going unarmoured.
            if (_damageSystem != null)
            {
                controller.SetDamageSystem(_damageSystem);
            }

            // ...and the seam that lets it be BURNED. Every live unit owns an effect set (AS3
            // Unit.as:494 declares `effects` on the base Unit, so it is the player's and every NPC's),
            // and this hands it a resolver so an id on an incoming hit can become a real effect. Same
            // handover shape as SetDamageSystem and for the same reason: AddComponent never goes
            // through VContainer. Null is legal (a bare test spawn) and leaves the resolver-less set,
            // which refuses every id rather than materialising a phantom effect.
            if (_effectResolver != null)
            {
                controller.SetEffectResolver(_effectResolver);
            }

            // ...and the seam that lets its status effects be SEEN. The unit's effects tick and deal
            // their damage without this — only the flame, the drip and the ring are missing, so the
            // failure is silent. Same handover shape as SetEffectResolver and for the same reason:
            // AddComponent never goes through VContainer.
            if (_particleEmitter != null)
            {
                controller.SetParticleEmitter(_particleEmitter);
            }

            // ...and the fog read-back its noise ripple needs. Handed over even when null: a room with
            // no mask must reach the rule as "no mask", not as "the probe was never installed", because
            // the rule treats the two identically but only the first is the truth.
            controller.SetNoiseVisibilityProbe(_noiseVisibilityProbe);

            // ...and the seam that moves its STEP off Unity's uncapped 50 Hz clock. See
            // UnitController.AttachSimulation for why that matters: a frame that costs more than one
            // fixed step runs every unit again inside it, so the units' own cost becomes the thing
            // that makes the frame long. Null clock/loop is the legacy path, which is what a bare test
            // spawn gets.
            if (_simClock != null && _simLoop != null)
            {
                controller.AttachSimulation(_simClock, _simLoop);
            }

            controller.ApplyPlacement(unit);

            // ── The health the record carries, applied last ────────────────────────────────────────
            //
            // A damaged unit used to heal to full the moment the player left the room: the record kept
            // no health, the view owned it, and the view is destroyed on every transition. This is the
            // read half; `WriteBackUnitState` below is the write.
            //
            // AFTER ApplyPlacement, and that ordering is not cosmetic: ApplyPlacement is where an elite
            // unit multiplies MaxHp (`UnitController.ApplyHeroTier`, AS3 `this.hp = this.maxhp =
            // this.maxhp * …`), so a restore placed earlier would be re-seeded to the un-promoted
            // ceiling and an elite boss would come back at two thirds health.
            //
            // MaxHp is deliberately NOT restored from the record: it is derived (definition ×
            // difficulty × tier), so the freshly built ceiling is the correct one and the record's copy
            // is only a note of what it used to be. CurrentHp is clamped to the ceiling actually built
            // for the same reason. The gate and the clamp are RoomStateRules.TryResolveRestoredHealth —
            // the "hasRuntimeHealth" half is what stops an untouched 100 being written over a 300 HP
            // ceiling, which is the mistake that would look like nothing at all until a boss was met.
            if (stats != null && RoomStateRules.TryResolveRestoredHealth(
                    unit.hasRuntimeHealth, unit.currentHealth, stats.MaxHp.Value, out float restoredHp))
            {
                stats.CurrentHp.Value = restoredHp;
            }

            // ...and the seam that runs the unit's authored DEATH script. Subscribed last, so the
            // controller is fully built by the time a death could reach it.
            SubscribeDeath(unit, controller);

            return unitObject;
        }

        /// <summary>
        /// The room's tile query, built once. Null when this spawner was constructed without a room
        /// (which is legal — the tests do it), in which case a unit keeps the collision-callback
        /// fallback in <c>UnitController</c> rather than being forced ungrounded.
        /// </summary>
        ITileQueryService ResolveTileQuery()
        {
            if (_tileQuery == null && _room != null)
            {
                _tileQuery = new UnifiedTileQueryService(_room);
            }

            return _tileQuery;
        }

        /// <summary>
        /// AS3 <c>this.hpmult</c> — the placement's authored health multiplier
        /// (<c>Unit.as:623-630</c>):
        ///
        /// <code>
        /// if(param3.@hpmult.length())      this.hpmult = param3.@hpmult;
        /// else if(param3.@multhp.length()) this.hpmult = param3.@multhp;
        /// </code>
        ///
        /// <para><b>Two attribute names, one field, and <c>hpmult</c> wins.</b> The placement attributes
        /// arrive as an untyped key/value list (<see cref="UnitInstance.attributes"/>), so neither name
        /// needed an importer change — but a reader that knows only one silently drops the other.</para>
        ///
        /// <para><b>Parsed with the invariant culture.</b> The room assets are authored with
        /// <c>.</c> decimals; a culture-sensitive parse would read <c>"1.5"</c> as 15 on a
        /// comma-decimal machine, which is the kind of bug that only shows up on someone else's
        /// PC.</para>
        ///
        /// <para>A missing, unparseable or non-positive value answers <c>1</c> — AS3's field default,
        /// and the only value that cannot turn a unit into a corpse at spawn.</para>
        /// </summary>
        static float ResolveHealthMultiplier(UnitInstance unit)
        {
            if (unit == null)
            {
                return 1f;
            }

            string raw = unit.GetAttribute("hpmult");
            if (string.IsNullOrEmpty(raw))
            {
                raw = unit.GetAttribute("multhp");
            }

            if (string.IsNullOrEmpty(raw))
            {
                return 1f;
            }

            return float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
                   && value > 0f
                ? value
                : 1f;
        }

        /// <summary>
        /// The controller type for a placement's <c>cl</c>. An empty id is normal — units placed by the
        /// random-enemy pass have no authored placement — so only a <i>named but unknown</i> controller
        /// warns, because that is a porting gap rather than the absence of one.
        /// </summary>
        Type ResolveControllerType(string controllerId)
        {
            if (string.IsNullOrWhiteSpace(controllerId))
            {
                return typeof(UnitController);
            }

            if (ControllerTypes.TryGetValue(controllerId, out Type type))
            {
                return type;
            }

            // Fallback: trim trailing digits (e.g. "zombie3" -> "zombie", "dron2" -> "dron", "bloat5" -> "bloat")
            string baseId = System.Text.RegularExpressions.Regex.Replace(controllerId, @"\d+$", "");
            if (!string.IsNullOrWhiteSpace(baseId) && ControllerTypes.TryGetValue(baseId, out Type baseType))
            {
                return baseType;
            }

            if (_warnedUnknownController.Add(controllerId))
            {
                Debug.LogWarning(
                    $"[RoomUnitSpawner] No port for AS3 controller class '{controllerId}' — falling back " +
                    $"to the base UnitController, which has no AI and no per-unit behaviour. " +
                    $"Known: {string.Join(", ", ControllerTypes.Keys)}.");
            }

            return typeof(UnitController);
        }

        /// <summary>
        /// The recovery half of the identity gate: a unit whose <b>deterministic</b> room-spawn id was
        /// refused still gets a host-minted runtime id, so it is replicated instead of invisible.
        ///
        /// <para><b>Why the refusal must not be the end of the story.</b>
        /// <c>RuntimeEntityIdService.RegisterCore</c> refuses an id held by a *different* record, and
        /// the registry holds those records <b>strongly</b> (<c>EntityRegistry._entities</c> is a plain
        /// <c>Dictionary&lt;ulong, object&gt;</c>), so a refusal is not a transient retry — nothing in the
        /// spawn path ever re-attempts the gate. Before this method existed the consequence was total:
        /// one stale holder at spawn time and the unit carried <c>EntityHash</c> 0 for the whole
        /// session, was never indexed by the mirror, never collected by the projector, and was invisible
        /// to every peer while the panel showed only <c>noId</c>/<c>id</c> diverging. The observed
        /// play-test was <c>live=7 id=2</c>: five units lost that way.</para>
        ///
        /// <para><b>The trade-off, stated plainly.</b> A deterministic id is stable across room
        /// re-entry; a runtime id is not, so a peer that re-enters the room sees a new entity rather
        /// than the same one moved. That is a real loss — but it is strictly smaller than the loss it
        /// replaces, because an id-less unit cannot be addressed on the wire at all. The host is the
        /// authority for ids, so minting one here is exactly the host's job; no peer ever predicts it.
        /// <see cref="RecoveredUnitCount"/> keeps the trade visible rather than silent, and the
        /// deterministic id that was lost is named in the warning.</para>
        ///
        /// <para><b>Bounded by construction.</b> This runs once per spawn, only on the refusal path, and
        /// mints exactly one id per refused record. The minted id cannot itself collide (the allocator is
        /// monotonic per run), so a second attempt is never needed and no retry loop exists to get
        /// wrong.</para>
        /// </summary>
        bool TryRecoverIdentity(UnitInstance unit, UnitController controller)
        {
            if (unit == null || controller == null)
            {
                return false;
            }

            EntityId minted = RuntimeEntityIdContext.AllocateRuntimeId();
            if (!RuntimeEntityIdContext.TryRegister(unit, minted)
                || !RuntimeEntityIdContext.TryDescribe(unit, out EntityId recoveredId, out EntityLifetime recoveredLifetime))
            {
                // Only reachable if the freshly minted id is already held, which the monotonic allocator
                // makes impossible; the caller's else branch then reports the unit as unstamped, so the
                // failure stays truthful rather than being claimed as a recovery.
                return false;
            }

            controller.AssignEntityId(recoveredId, recoveredLifetime);
            _recoveredUnits++;

            if (!_recoveryWarned)
            {
                _recoveryWarned = true;
                Debug.LogWarning("[PFE] room unit '" + unit.unitId + "' (entityId '" + unit.entityId +
                    "') lost its deterministic id to a live holder; recovered as '" + minted.DebugString +
                    "' so it stays visible to peers. collisions=" + RuntimeEntityIdContext.CollisionCount +
                    " recovered=" + _recoveredUnits + " tracked=" + RuntimeEntityIdContext.TrackedIdCount);
            }

            return true;
        }

        void DestroyUnit(UnitInstance unit)
        {
            if (!_spawned.TryGetValue(unit, out GameObject unitObject))
            {
                return;
            }

            UnsubscribeDeath(unit);
            WriteBackUnitState(unit, unitObject);
            RuntimeEntityIdContext.Unregister(unit);
            _spawned.Remove(unit);
            ReleaseView(unit);
            DestroyObject(unitObject);
        }

        /// <summary>
        /// Detach the unit's pooled view and hand it back, <b>before</b> the unit root is destroyed —
        /// the view is a child of that root, so releasing after <c>DestroyObject</c> would destroy the
        /// very thing the pool exists to keep. No-op on the inline path (no pool, nothing tracked).
        /// </summary>
        void ReleaseView(UnitInstance unit)
        {
            if (_viewPool == null)
            {
                return;
            }

            if (_spawnedViews.TryGetValue(unit, out UnitView view))
            {
                _spawnedViews.Remove(unit);
                _viewPool.Release(view);
            }
        }

        /// <summary>
        /// Copy a live controller's health onto its record <b>before</b> the view is destroyed.
        /// </summary>
        /// <remarks>
        /// <para><b>The write half of the pair whose read half is in <see cref="Spawn"/>.</b> The record
        /// outlives the view, and health is the one unit fact that changes every fight and is owned
        /// nowhere else — without this a room transition is a full heal, for the player's enemies and for
        /// a boss the player is halfway through killing.</para>
        ///
        /// <para><b>Read from <c>UnitStats</c>, not from the record's previous value.</b> That object is
        /// where AS3's <c>hp</c>/<c>maxhp</c> live in the port, and it is the only thing that knows the
        /// elite and difficulty multipliers the spawn applied. A missing stats object (a unit with no
        /// definition) leaves the record untouched rather than writing a made-up number.</para>
        /// </remarks>
        static void WriteBackUnitState(UnitInstance unit, GameObject unitObject)
        {
            if (unit == null || unitObject == null)
            {
                return;
            }

            if (!unitObject.TryGetComponent(out UnitController controller))
            {
                return;
            }

            UnitStats stats = controller.UnitStats;
            if (stats == null)
            {
                return;
            }

            unit.currentHealth = stats.CurrentHp.Value;
            unit.maxHealth = stats.MaxHp.Value;
            unit.hasRuntimeHealth = true;
        }

        static void DestroyObject(GameObject target)
        {
            if (target == null)
            {
                return;
            }

            if (Application.isPlaying)
            {
                UnityEngine.Object.Destroy(target);
            }
            else
            {
                UnityEngine.Object.DestroyImmediate(target);
            }
        }
    }
}
