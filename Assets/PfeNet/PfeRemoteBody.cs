using System;
using PFE.Character;
using PFE.Character.Animation;
using PFE.Core;
using PFE.Core.Input;
using PFE.Core.Scripting;
using PFE.Data.Definitions;
using PFE.Entities.Player;
using PFE.Entities.Units;
using PFE.Sim.Replication;
using PFE.Sim.State;
using PFE.Systems.Combat;
using PFE.Systems.Effects;
using PFE.Systems.Campaign;
using PFE.Systems.Inventory;
using PFE.Systems.Magic;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Particles.Adapters;
using PFE.Systems.Physics;
using PFE.Systems.Weapons;
using UnityEngine;
// UnityEngine also declares an EntityId; the Sim one is the identity that crosses the wire.
using EntityId = PFE.Core.Ids.EntityId;

namespace PFE.Net
{
    /// <summary>Everything a remote body needs handed to it. No service is resolved implicitly:
    /// <c>AddComponent</c> is never observed by VContainer, so <c>[Inject]</c> would never reach a
    /// runtime-built entity.</summary>
    public sealed class PfeRemoteBodyContext
    {
        public byte Slot;
        public bool Simulated;
        public RoomInstance Room;
        public UnitDefinition Definition;
        public SimClock Clock;
        public SimLoop Loop;
        public DamageSystem DamageSystem;
        public IEffectDefinitionResolver EffectResolver;
        public RoomParticleEmitter ParticleEmitter;
        public CharacterQuadAssembler VisualSource;

        /// <summary>The local player's unit definition — the body box (<c>Width</c>/<c>Height</c>)
        /// the remote weapon view's hold-point rule reads. Set for both body shapes (the rig the
        /// visual is copied from is the local player); null degrades the view to the shipped
        /// player's 0.5×0.7 default.</summary>
        public UnitDefinition OwnerDefinition;
        public ILocomotionAbilities AbilitySource;
        public Vector2 SpawnPixel;

        /// <summary>The local player's <c>CharacterAnimationDriver</c>, read for its serialized frame
        /// mappings (stay-aim sub-range, jump velocity mapping). A simulated peer body has no prefab
        /// to configure them, and without the copy the host's view of the peer — and the state/frame
        /// it captures for the clients — would drop the aim tilt and fall pose the local rig draws.</summary>
        public CharacterAnimationDriver AnimationSource;

        /// <summary>The local rig's held-weapon renderer — the template for the remote body's weapon
        /// child: its sprite art vocabulary, sorting layer and order are copied. Its local position
        /// is NOT: the local presenter overwrites that transform every frame, so a copy is always
        /// the origin; the remote view derives the hold point per frame instead. Null means the rig
        /// has no weapon child and the remote body draws no weapon.</summary>
        public SpriteRenderer WeaponVisualSource;

        /// <summary>The container's projectile factory — arms the host-side weapon mount. Null leaves
        /// the body unarmed (the mount says so once), never throws inside a spawn loop.</summary>
        public PFE.Systems.Combat.IProjectileFactory ProjectileFactory;

        /// <summary>Optional services handed to the weapon mount: resolver (spawner init), sound (a
        /// peer's shot is heard by the host's AI), RNG (spread rolls), debug settings. Each may be
        /// null; the mount degrades rather than refuses.</summary>
        public VContainer.IObjectResolver Resolver;
        public PFE.Systems.Audio.ISoundService Sound;
        public PFE.Core.Rng.IRngService Rng;
        public PfeDebugSettings Debug;

        /// <summary>
        /// The ammo-id → ballistics-row lookup the mount's shots need. The player's loadout builds one
        /// from the container's <c>ContentRegistry</c>; a peer body has no loadout, and the mount used
        /// to be handed a literal <c>null</c> here — so every round the host fired for a peer resolved
        /// no ammo row, which skips the round's precision/damage/pierce terms AND its
        /// <c>extraDurabilityCost</c>. The second one is a spread divergence over time: the peer's own
        /// gun wears one point per shot faster than the host's copy of it. Null is still legal (a test
        /// container), and then a shot simply carries the weapon's own numbers, which is AS3's own
        /// "неправильный патрон" branch.
        /// </summary>
        public PFE.Systems.Weapons.IAmmoResolver AmmoResolver;

        /// <summary>The live land map for the peer's spell caster (line-of-sight / wall spawns). Null
        /// degrades to the body's own room query.</summary>
        public LandMap LandMap;

        /// <summary>The content registry the peer's spell book resolves <c>ItemDefinition.spellData</c>
        /// from. Null leaves the spell book empty (spells refused rather than guessed).</summary>
        public PFE.Data.ContentRegistry ContentRegistry;
    }

    /// <summary>
    /// A body for a remote peer, built from code (F-12). Two shapes, because the authority model
    /// makes them different things:
    ///
    /// <list type="bullet">
    /// <item><b>Host (<see cref="Simulated"/>):</b> a real <see cref="UnitController"/> with a
    /// <see cref="TilePhysicsController"/> motor and a <see cref="PlayerLocomotionController"/>,
    /// driven by the peer's admitted commands. It is registered by <c>UnitController.OnEnable</c>, so
    /// <c>SimProjectileSnapshotProjector</c> projects it with no extra hand-over — the body appears in
    /// <c>SimRoomDelta.Units</c> because it is a live unit, not because anything special-cases it.</item>
    /// <item><b>Client (<c>Simulated == false</c>):</b> a display-only ghost — a GameObject wearing a
    /// <c>CharacterQuadAssembler</c> pony rig fed from the local player's own definition, style and
    /// appearance, no physics and no <see cref="UnitController"/>. This is deliberate. A client-side
    /// <c>UnitController</c> would run its own step and integrate its own velocity against
    /// the position the host just replicated, so the two writers would fight and the body would jitter
    /// by an amount that looks like packet loss. Authority is the host's; the client only draws.</item>
    /// </list>
    ///
    /// <para><b>Built disabled, then activated.</b> Every <c>Awake</c> in this repo resolves its
    /// siblings with one non-retrying <c>GetComponent</c>, so a component added after its dependency
    /// on a live object holds null forever. Building disabled reproduces a prefab's ordering (all
    /// components exist before any <c>Awake</c> runs) and makes the add order stop mattering.</para>
    ///
    /// <para><b>What is deliberately not handed over.</b> <c>SetObjectPhysicsLayer</c> is skipped: the
    /// body cannot stand on a crate, which is a limitation of a proxy avatar rather than a crash. The
    /// player-only rig components (weapon loadout, interactor, camera, input) are not built at all —
    /// a remote body must never read the local player's input.</para>
    /// </summary>
    public sealed class PfeRemoteBody
    {
        private readonly bool _simulated;
        private readonly Transform _root;
        private readonly TilePhysicsController _motor;
        private readonly CharacterQuadAssembler _assembler;
        private readonly PfeRemoteWeaponView _weaponView;
        private readonly PeerAvatarViewSource _avatarSource;
        private readonly PFE.Systems.Weapons.EnemyWeaponMount _weaponMount;
        private readonly PFE.Systems.Weapons.EnemyWeaponMount _throwMount;
        private readonly PlayerSpellCaster _spellCaster;
        private Vector2 _spellAimWorld;
        private ulong _mountedThrowHash;
        private readonly PfeRemoteReviveInteractable _reviveInteractable;
        private readonly PFE.Systems.Combat.IProjectileFactory _projectileFactory;
        private readonly VContainer.IObjectResolver _resolver;
        private readonly PFE.Systems.Audio.ISoundService _sound;
        private readonly PFE.Core.Rng.IRngService _rng;
        private readonly PfeDebugSettings _debug;
        private uint _lastCommandSequence;
        private ulong _mountedWeaponHash;
        private bool _mountArmWarned;

        /// <summary>
        /// The world X the weapon mount was last aimed at (the remote body's <c>owner.celX</c>).
        /// Written by <see cref="DriveWeapon"/> from the point <see cref="ResolveAimTarget"/>
        /// projects along the command's aim ray, so the locomotion precision provider can compare
        /// it against the mount's tracked barrel X exactly as <c>PlayerController.cs:937-940</c>
        /// does. <see cref="_hasWeaponAimTarget"/> stays false until the first armed command
        /// carries an aim — comparing against 0 before that would invent a facing.
        /// </summary>
        private float _lastWeaponAimTargetX;
        private bool _hasWeaponAimTarget;

        /// <summary>Whether the one retry for the CURRENT carried weapon has been spent. Bounded by
        /// the hash rather than by a tick count: a weapon that cannot arm (an unarmed definition, a
        /// build without the asset) must not be re-initialised every command, and a weapon that can
        /// must not be abandoned after a single transient failure.</summary>
        private bool _mountArmRetried;
        private EntityId _id;

        /// <summary>
        /// The peer's real character sheet, once they have announced one. Null until then, and null
        /// forever for a peer that never sends a loadout — which is why every consumer must treat
        /// "no sheet" as "simulate a default body" rather than as an error.
        /// </summary>
        private PFE.Systems.RPG.CharacterStats _characterStats;

        /// <summary>
        /// The peer's inventory mirror, handed to the weapon mount so it spends real rounds. Null
        /// keeps the mount in its documented training state (infinite ammo, identity multipliers).
        /// </summary>
        private IAmmoSource _ammoSource;
        private IWeaponStatSource _statSource;
        private IManaSource _manaSource;

        /// <summary>
        /// The per-instance numbers of the peer's carried weapon — its tier and its wear. The same
        /// mirror that answers ammo answers these (<see cref="IWeaponInstanceSource"/>), so a body
        /// either has both facts or neither.
        /// </summary>
        private IWeaponInstanceSource _instanceSource;

        /// <summary>The tier <see cref="_mountedWeaponHash"/> was armed at, and the wear applied to
        /// it. Kept so a re-announcement can tell "the same gun" from "a different tier of the same
        /// gun" without rebuilding the controller for the first case.</summary>
        private int _mountedVariant;
        private float _mountedCondition;

        /// <summary>The ammo lookup handed to the mount — see
        /// <see cref="PfeRemoteBodyContext.AmmoResolver"/>.</summary>
        private PFE.Systems.Weapons.IAmmoResolver _ammoResolver;

        // Display-only interpolation buffer (F-12 Wave 2A): the newest usable snapshot is the
        // target, the position the viewer last saw is the origin, and TickVisual eases between
        // them every render frame. Simulated host bodies never touch these — their motor owns
        // the transform.
        private bool _hasInterpTarget;
        private float _prevPx, _prevPy;
        private float _targetPx, _targetPy;
        private float _interpElapsed;

        private PfeRemoteBody(byte slot, EntityId id, Transform root, bool simulated,
            UnitController unit, PlayerLocomotionController locomotion, TilePhysicsController motor,
            CharacterQuadAssembler assembler, PfeRemoteWeaponView weaponView,
            PeerAvatarViewSource avatarSource, PFE.Systems.Weapons.EnemyWeaponMount weaponMount,
            PFE.Systems.Weapons.EnemyWeaponMount throwMount,
            PlayerSpellCaster spellCaster,
            PFE.Systems.RPG.CharacterStats characterStats,
            PFE.Systems.Weapons.WeaponMounts spellMounts,
            LandMap landMap,
            PFE.Data.ContentRegistry contentRegistry,
            SimLoop loop,
            PFE.Systems.Combat.IProjectileFactory projectileFactory,
            VContainer.IObjectResolver resolver,
            PFE.Systems.Audio.ISoundService sound,
            PFE.Core.Rng.IRngService rng,
            PfeDebugSettings debug,
            PFE.Systems.Weapons.IAmmoResolver ammoResolver = null)
        {
            Slot = slot;
            _id = id;
            _root = root;
            _simulated = simulated;
            Unit = unit;
            Locomotion = locomotion;
            _motor = motor;
            _assembler = assembler;
            _weaponView = weaponView;
            _avatarSource = avatarSource;
            _weaponMount = weaponMount;
            _throwMount = throwMount;
            _spellCaster = spellCaster;
            _characterStats = characterStats;
            _projectileFactory = projectileFactory;
            _resolver = resolver;
            _sound = sound;
            _rng = rng;
            _debug = debug;
            _ammoResolver = ammoResolver;

            if (simulated && _spellCaster != null)
            {
                _spellCaster.Construct(
                    characterStats,
                    unit != null ? unit.UnitStats : null,
                    spellMounts,
                    landMap,
                    sound,
                    contentRegistry,
                    () => _spellAimWorld,
                    () => _motor != null ? _motor.CurrentRoom : null);
                _spellCaster.Attach(loop != null ? loop.Clock : null, loop);
            }

            _reviveInteractable = root != null
                ? root.GetComponent<PfeRemoteReviveInteractable>()
                : null;

            if (!simulated && _reviveInteractable != null)
            {
                _reviveInteractable.ConstructClient(this);
            }
        }

        /// <summary>
        /// Wire the movement-precision inputs the host-simulated body shares with the local player.
        ///
        /// <para><b>Why the peer body needs them.</b> The host simulates this body from the peer's
        /// admitted commands, so the two weapon-dependent situational terms that change movement and
        /// shot precision must be answered from the peer's own mount the way
        /// <c>PlayerController.Awake</c> answers them for the local player:</para>
        /// <list type="bullet">
        /// <item><description><c>WeaponMassProvider</c> — AS3 <c>currentWeapon.massa</c>, the raw
        /// <c>meleeMassa</c> divided by 50 (<c>Weapon.as:715-721</c>), so a heavy weapon slows the
        /// peer's run on the host exactly as it slows the client's own prediction.</description></item>
        /// <item><description><c>WeaponFacingDiffersProvider</c> — AS3 <c>currentWeapon.storona !=
        /// storona</c> (<c>UnitPlayer.as:1197-1199</c>): the weapon faces along
        /// <c>Weapon.actions()</c>'s <c>X &lt; owner.celX ? 1 : -1</c>
        /// (<c>Weapon.as:1060-1067</c>), compared against the body's own facing.</description></item>
        /// </list>
        ///
        /// <para><b><c>SuppressSituationalPrecisionProvider</c> is deliberately left unset.</b>
        /// Its two sources — the S.A.T.S. shot queue and the lurk flag — are both
        /// <c>[LocalOnly]</c> interface state on <c>PlayerController</c> today and are not
        /// replicated to a peer body. Supplying a guessed flag would silently change the peer's
        /// precision multiplier; leaving the provider null is the honest "suppression not known
        /// here" value and keeps the four situational terms active until those flags replicate.</para>
        /// </summary>
        private void WireLocomotionPrecisionProviders()
        {
            if (!_simulated || Locomotion == null) return;

            // The precision publish early-returns without a CharacterStats; bind the peer's sheet
            // the same way PlayerController hands its own to the locomotion.
            if (_characterStats != null) Locomotion.SetCharacterStats(_characterStats);

            Locomotion.WeaponMassProvider = () =>
            {
                EnemyWeaponMount mount = _weaponMount;
                WeaponDefinition def = mount != null ? mount.Definition : null;
                return def != null ? def.meleeMassa / 50f : 0f;
            };

            Locomotion.WeaponFacingDiffersProvider = () =>
            {
                if (_weaponMount == null || !_weaponMount.IsArmed || _weaponMount.Controller == null
                    || Unit == null)
                {
                    return false;
                }

                // No command has aimed the mount yet, so there is no celX to compare against.
                if (!_hasWeaponAimTarget) return false;

                // AS3 Weapon.actions() (Weapon.as:1060-1067): storona = X < owner.celX ? 1 : -1.
                // X is the mount's tracked barrel position; celX is the command's projected aim point.
                int weaponFacing = _lastWeaponAimTargetX > _weaponMount.Controller.State.X ? 1 : -1;
                return weaponFacing != Unit.FacingDirection;
            };
        }

        public byte Slot { get; }
        public UnitController Unit { get; }
        public PlayerLocomotionController Locomotion { get; }
        public ulong BodyHash => _id.Hash;
        public bool IsSimulated => _simulated;

        /// <summary>The co-op downed-model unit when this is a simulated host body, else null.</summary>
        public PfeRemotePlayerUnit CoopUnit => Unit as PfeRemotePlayerUnit;

        /// <summary>Whether this body is on the floor waiting for a teammate.</summary>
        public bool IsDowned => CoopUnit != null && CoopUnit.IsDowned;

        /// <summary>Whether this body still carries a permadeath Debt.</summary>
        public bool HasDebt => CoopUnit != null && CoopUnit.HasDebt;

        /// <summary>Host: advance the peer body's bleedout one authoritative tick.</summary>
        public void TickCoopDowned()
        {
            if (_simulated) CoopUnit?.TickCoopDowned();
        }

        /// <summary>Host: pick this peer body up. Gated by the shared co-op rule inside the unit.</summary>
        public bool TryRevive()
        {
            if (!_simulated) return false;
            return CoopUnit != null && CoopUnit.TryRevive();
        }

        /// <summary>Host: bring this peer back with the host's party respawn / resurrection.</summary>
        public void ResurrectForParty()
        {
            if (_simulated) CoopUnit?.ResurrectForParty();
        }

        /// <summary>The revive prompt hung on this body, for the host cursor and the client probe.</summary>
        public PfeRemoteReviveInteractable ReviveInteractable => _reviveInteractable;

        /// <summary>Client: the host's record says this display body is downed.</summary>
        public bool ClientDowned { get; private set; }

        /// <summary>Client: the host's record says this display body still carries a Debt.</summary>
        public bool ClientHasDebt { get; private set; }

        /// <summary>Whether a display body is currently shown; a hidden peer has left this room.</summary>
        public bool IsClientVisible =>
            !_simulated && _root != null && _root.gameObject.activeInHierarchy;

        /// <summary>The peer's announced character sheet, or null when they have never sent one.</summary>
        public PFE.Systems.RPG.CharacterStats CharacterStats => _characterStats;

        /// <summary>Whether the host is simulating this body with the peer's real stats. False means
        /// the body is a 100-hp default, which is the defect the loadout kind exists to remove.</summary>
        public bool HasCharacterSheet => _characterStats != null;

        /// <summary>How many loadouts have been applied to this body. Zero with a joined peer means
        /// the announcement never arrived or never matched a slot.</summary>
        public int LoadoutsApplied { get; private set; }

        /// <summary>Count one applied loadout. Called by the applier after the sheet and the weapon
        /// economy both landed, so the counter means "this body is now the peer's character" rather
        /// than "a message arrived".</summary>
        public void NoteLoadoutApplied() => LoadoutsApplied++;

        /// <summary>
        /// Create and bind the peer's <c>CharacterStats</c> on this body, or return the existing one.
        ///
        /// <para><b>Why the host needs a real <c>CharacterStats</c> rather than a bag of floats.</b>
        /// Everything that reads a peer's combat numbers — the weapon's stat source, damage resolution,
        /// armour, organ damage — reads <c>CharacterStats</c> or the <c>UnitStats</c> it binds. Building
        /// the same component the player builds and feeding it the peer's <c>RPGSaveData</c> means the
        /// host derives every number with the same <c>RecalculateStats</c> the client used, so the two
        /// cannot disagree about what a perk means.</para>
        /// </summary>
        public PFE.Systems.RPG.CharacterStats EnsureCharacterSheet()
        {
            if (!_simulated || Unit == null)
            {
                // A client's ghost body has no simulation to feed; only the host's simulated body
                // takes a sheet.
                return null;
            }

            if (_characterStats != null)
            {
                return _characterStats;
            }

            _characterStats = Unit.GetComponent<PFE.Systems.RPG.CharacterStats>()
                              ?? (PFE.Systems.RPG.CharacterStats)Unit.gameObject.AddComponent(
                                  typeof(PFE.Systems.RPG.CharacterStats));

            // Bind BEFORE any data lands: BindUnitStats is what writes MaxHp onto the body's UnitStats,
            // and RecalculateStats preserves the current/max fraction — so an unbound sheet would
            // recalculate against a null pool and leave the body at whatever it was born with.
            //
            // `UnitStats`, not `Stats`: on a UnitController `Stats` is the UnitDefinition (the content
            // row), and the live pool is the separately-named property. Passing the definition here
            // compiles as "wrong type" and would be an obvious error — but the same mix-up inside a
            // method that took an object would not.
            if (Unit.UnitStats != null)
            {
                _characterStats.BindUnitStats(Unit.UnitStats);
            }

            return _characterStats;
        }

        /// <summary>
        /// Give the weapon mount the peer's economy: their inventory (ammo), their stat multipliers
        /// (damage/reload/recoil perks), their mana, and — through the same mirror — the tier and wear
        /// of the gun in their hands. Re-arms when any of that is NEW; a repeat of the same objects
        /// with the same numbers changes nothing.
        /// </summary>
        /// <remarks>
        /// <para><b>Why "only when it changed" is the fix, not an optimisation.</b> The client
        /// re-announces its sheet every half second whenever the encoded bytes differ, and firing
        /// changes them every shot: the magazine and the wear are both in the payload. Each accepted
        /// announcement lands here, and this method used to re-arm unconditionally —
        /// <c>EnemyWeaponMount.Initialize</c> builds a fresh controller and a fresh
        /// <c>WeaponRuntimeState</c>, which resets <c>RotUp</c> (the recoil climb the shot angle is
        /// computed from), <c>CurrentDurability</c> (the wear fraction that scales spread by up to 3x),
        /// <c>TAttack</c>/<c>TAuto</c>/<c>TReload</c>/<c>TPrep</c> and the magazine. So during sustained
        /// fire the host's copy of the peer's gun was rebuilt twice a second while the peer's own gun
        /// accumulated recoil and wear — the two spread cones diverged by construction, and the
        /// divergence grew the longer the burst lasted.</para>
        ///
        /// <para><b>The guard is on identity plus the two announced numbers.</b> The mirror and the
        /// sheet are the same instances for the life of a slot (the applier reuses them), so a
        /// reference compare answers "did the peer's economy change" — except for the tier and the
        /// wear, which are values inside the mirror and are what the mount actually consumes. A tier
        /// change must rebuild (the definition's deviation/pellets/recoil come from the tier's own
        /// <c>&lt;char&gt;</c> node); a wear change must NOT, because that is just the same gun
        /// getting older and the state already tracks it.</para>
        /// </remarks>
        public void AttachWeaponEconomy(IAmmoSource ammo, IWeaponStatSource stats, IManaSource mana,
            IWeaponInstanceSource instances = null)
        {
            bool sourcesChanged = !ReferenceEquals(_ammoSource, ammo)
                || !ReferenceEquals(_statSource, stats)
                || !ReferenceEquals(_manaSource, mana)
                || !ReferenceEquals(_instanceSource, instances);

            _ammoSource = ammo;
            _statSource = stats;
            _manaSource = mana;
            _instanceSource = instances;

            if (!_simulated || _weaponMount == null) return;

            if (_spellCaster != null)
            {
                PfePeerInventoryMirror mirror = _ammoSource as PfePeerInventoryMirror;
                _spellCaster.SetRemoteSpellOwnership(
                    id => mirror != null && mirror.Has(id, isWeapon: false, quantity: 1));
            }

            // Re-arm through the same path a weapon change takes, so there is exactly one place that
            // builds a controller. The retry latch is cleared because this is a NEW reason to arm, not
            // a repeat of the last failed attempt.
            if (_mountedWeaponHash == 0UL)
            {
                if (_mountedThrowHash != 0UL) TryArmThrowMount(_mountedThrowHash);
                return;
            }

            // A repeat announcement that names the same gun at the same tier is not a reason to
            // rebuild: see the remarks above.
            if (!sourcesChanged && _weaponMount.IsArmed && !MountedTierChanged()) return;

            _mountArmRetried = false;
            TryArmMount(_mountedWeaponHash);

            if (_mountedThrowHash != 0UL)
            {
                TryArmThrowMount(_mountedThrowHash);
            }
        }

        /// <summary>
        /// Whether the announced tier for the mounted weapon differs from the one it was armed at. The
        /// wear is deliberately not part of this: a worn gun is the same gun, and rebuilding it for
        /// every point of durability would reset the recoil the wear is meant to be judged against.
        /// </summary>
        private bool MountedTierChanged()
        {
            WeaponDefinition mounted = PfeRemoteWeaponCatalog.Resolve(_mountedWeaponHash);
            if (mounted == null) return false;
            return AnnouncedVariant(mounted.weaponId) != _mountedVariant;
        }

        /// <summary>The tier the peer announced for <paramref name="weaponId"/>, or 0 when this body
        /// has no instance source or the mirror has never heard of the id.</summary>
        private int AnnouncedVariant(string weaponId)
        {
            return _instanceSource != null
                && _instanceSource.TryGetWeaponInstance(weaponId, out int variant, out _)
                    ? variant
                    : 0;
        }

        /// <summary>
        /// How many state samples ever reached <see cref="ApplyState"/> — counted on ENTRY, before the
        /// simulated-body early return.
        ///
        /// <para><b>This exists because the other three counters are structurally zero for a simulated
        /// body.</b> <c>AppliedStates</c>, <c>AnimStatesApplied</c> and <c>AnimFrameChanges</c> are only
        /// written after that return, so a host peer body reports <c>state=0 anim=0 frames=0</c> whether
        /// or not anything arrived — three zeros that read as three faults and diagnose none. This
        /// counter separates "no channel" from "channel but nothing applied", which is the difference
        /// between a transport gap and a wiring gap.</para>
        ///
        /// <para><see cref="DrawnFrameChanges"/> closes the third of those three: a host body's
        /// animation is now measured on the path it actually takes, so <c>frames=</c> is meaningful
        /// for both shapes. <c>state=</c> and <c>anim=</c> stay at 0 on the host by construction, and
        /// that is correct rather than diagnostic — nothing is applied from a snapshot there.</para>
        /// </summary>
        public int StateSamples { get; private set; }

        /// <summary>The facing actually drawn — the sign of the root's <c>localScale.x</c>, which is the
        /// one thing every body shape maintains. Compared against <see cref="RecordFacing"/> in the
        /// panel, it separates "the facing was never set" from "it was set and never reached the root".</summary>
        public int RootFacing => _root == null ? 0 : (_root.localScale.x < 0f ? -1 : 1);

        /// <summary>
        /// Whether this body carries a <c>UnitController</c> at all. A <b>view</b> body does not — it is
        /// drawn from snapshots and owns no record — so <see cref="RecordFacing"/> has nothing to read
        /// and returns 0. Printing that 0 unqualified is the trap this property exists to close: the
        /// first dump after the facing readback landed showed `face=-1/0` and read as "the wire carries
        /// facing 0", when the truth was "there is no record to read". A zero from an absent source is
        /// not a measurement.
        /// </summary>
        public bool HasUnit => Unit != null;

        /// <summary>The facing the unit's own record carries, before any transform mirror. Meaningless
        /// when <see cref="HasUnit"/> is false — see that property.</summary>
        public int RecordFacing => Unit != null ? Unit.FacingDirection : 0;

        /// <summary>The room the simulated body currently resolves tiles against — the host-side
        /// answer to "which room is this peer in", read by the session's per-tick room-presence
        /// pass. Null for a display body: it has no motor and no room of its own, it only draws
        /// where the host's snapshot says.</summary>
        public RoomInstance Room => _simulated && _motor != null ? _motor.CurrentRoom : null;

        /// <summary>
        /// Where this machine draws the peer, in Unity WORLD units — the same space the scenario CSV's
        /// <c>posX</c>/<c>posY</c> columns already use for the local player.
        ///
        /// <para>The space is not a detail. Game pixel space is 100 px to the unit, so a value
        /// published in pixels beside a CSV column in units differs by two orders of magnitude, and
        /// an assertion written against the wrong one passes on a threshold a hundred times too
        /// small. Publishing in the CSV's space means the two numbers a movement assertion compares
        /// are directly comparable.</para>
        ///
        /// <para>Zero when there is no root: a body with nothing to draw has no position, and the
        /// caller must treat that as absent (<c>HasPeer</c>) rather than as "the peer is at the
        /// origin" — which would read as a four-hundred-pixel jump on the first snapshot.</para>
        /// </summary>
        public Vector3 WorldPosition => _root == null ? Vector3.zero : _root.position;

        /// <summary>
        /// Where the HOST says this body is, in Unity world units — the newest replicated sample the
        /// display is easing toward, not where it currently draws.
        ///
        /// <para><b>Why both positions are needed.</b> <see cref="WorldPosition"/> is what the viewer
        /// sees; this is what the wire said. Their difference is the only number that separates "the
        /// host is wrong" from "the client draws it wrong", and it is what the expected-vs-actual
        /// overlay draws a tether between. False when no sample has arrived yet, so a body that has
        /// never been placed is absent rather than sitting at the origin.</para>
        /// </summary>
        public Vector3 ReplicatedTargetWorld =>
            WorldCoordinates.PixelToUnity(new Vector2(_targetPx, _targetPy));

        /// <summary>True once a replicated sample has placed this body.</summary>
        public bool HasReplicatedTarget => _hasInterpTarget;

        /// <summary>
        /// How far the display has drifted from its newest sample, in game pixels. Zero for a
        /// simulated body (it IS authority, so there is nothing to drift from).
        /// </summary>
        public float DisplayDriftPixels
        {
            get
            {
                if (_simulated || _root == null || !_hasInterpTarget) return 0f;
                Vector2 drawn = WorldCoordinates.UnityToPixel(_root.position);
                float dx = drawn.x - _targetPx;
                float dy = drawn.y - _targetPy;
                return Mathf.Sqrt(dx * dx + dy * dy);
            }
        }

        /// <summary>
        /// Seconds since the current interpolation window opened. Beyond
        /// <c>PfeRemoteInterpolationRules.WindowSeconds</c> the display is holding its last sample
        /// while the peer keeps moving — the "starvation" the overlay's status bar flags.
        /// </summary>
        public float InterpolationAgeSeconds => _interpElapsed;

        /// <summary>The weapon's hold point in world units, or false when this body has no gun to
        /// draw. Used by the overlay and by the harness's attach-radius readback: a hold point a long
        /// way from the body root is a detached gun, and one at the origin is a gun nobody parented.</summary>
        public bool TryGetWeaponHoldWorld(out Vector2 hold)
        {
            hold = Vector2.zero;
            if (_weaponView == null) return false;
            Vector2? computed = _weaponView.ComputeHoldWorldPosition();
            if (!computed.HasValue) return false;
            hold = computed.Value;
            return true;
        }

        public int AppliedCommands { get; private set; }
        public int AppliedStates { get; private set; }
        public int SkippedStaleCommands { get; private set; }
        public int SkippedForeignStates { get; private set; }

        /// <summary>The aim angle the newest admitted command carried, in degrees. Together with
        /// <see cref="LastMountedAimDegrees"/> this is the pair that settles "the peer aimed left and
        /// the host's rounds went right": equal values mean the aim arrived and the mount took it,
        /// so the mirroring is downstream of the mount; a mounted value stuck at 0 while this one
        /// moves means the mount is being pointed by something other than the command.</summary>
        public float LastCommandAimDegrees { get; private set; }

        /// <summary>The angle the weapon mount was last pointed with, in degrees.</summary>
        public float LastMountedAimDegrees { get; private set; }

        private ushort _lastAppliedPoseFrame;

        /// <summary>The peer's character name as last announced, or empty for a peer that never
        /// established one. Cosmetic to the sim; read by diagnostics that have to say WHICH peer a
        /// body is when both are the same prefab.</summary>
        public string DisplayName { get; private set; } = string.Empty;

        /// <summary>How many times this body has been redrawn in the peer's own colours. Zero with a
        /// loadout applied is the "the sheet arrived but the body is still the local rig's pony" case,
        /// which used to be every session.</summary>
        public int AppearanceAppliedCount { get; private set; }

        /// <summary>
        /// Draw this body as the peer's character rather than as a copy of the local rig.
        ///
        /// <para><b>What this replaces.</b> <see cref="AttachVisual"/> builds the rig from the LOCAL
        /// player's assembler, including its appearance, because at build time nothing has described
        /// the peer yet. The loadout arrives after the body exists, so the correction has to be a
        /// second write — and <c>CharacterQuadAssembler.Appearance</c> is built for exactly that: its
        /// setter re-applies the tint when the rig is already assembled.</para>
        ///
        /// <para><b>Why it is not part of the context.</b> A context is consumed once, at creation. The
        /// appearance is per-character and re-announced whenever the player changes it, so it belongs
        /// to the same stream as the sheet — one code path for "the peer is this character now".</para>
        /// </summary>
        public void ApplyAppearance(in SimPeerAppearance appearance, string displayName)
        {
            if (displayName != null)
            {
                DisplayName = displayName;
            }

            if (_assembler == null)
            {
                // A body built without a visual source (no local rig to copy from) has nothing to
                // tint. Not an error: the sim half of the body is unaffected, and the counter stays
                // zero so the overlay can say why the peer is invisible.
                return;
            }

            _assembler.Appearance = PfePeerAppearanceCodec.FromWire(in appearance);
            AppearanceAppliedCount++;
        }

        /// <summary>How many applied poses carried a frame this body had not shown yet. This is the
        /// number that separates "the pose took" from "the avatar moves": a still image applies one
        /// state forever and scores 0 here while <see cref="AnimStatesApplied"/> looks healthy.
        /// <b>View bodies only</b> — it is written inside <see cref="ApplyState"/>, which a simulated
        /// body returns from before reaching it. Use <see cref="AnimationFrameChanges"/> for the
        /// shape-aware answer.</summary>
        public int AnimFrameChanges { get; private set; }

        /// <summary>How many frames the rig this machine DRAWS has advanced, sampled off the
        /// assembler's own <c>CurrentFrame</c> once per render frame.
        ///
        /// <para><b>Why a simulated body needs its own counter.</b> The host's peer body is driven by
        /// its own <c>CharacterAnimationDriver</c> — the same FSM the local rig runs — and never by
        /// <see cref="ApplyState"/>, which it returns from immediately. Every counter below that
        /// return therefore reads 0 on the host, and `frames=0` there was being read as "the peer
        /// slides as a still image over 473 px" when it only ever meant "this counter is not on the
        /// path a host body takes". A zero from an absent source is not a measurement — the same
        /// trap <see cref="StateSamples"/> exists to close, one layer up.</para>
        ///
        /// <para>Sampled, not inferred: the frame the assembler reports is the frame its quads were
        /// last built from, so this moves exactly when the picture does.</para>
        /// </summary>
        public int DrawnFrameChanges { get; private set; }

        /// <summary>The frame-advance count that applies to THIS body shape: the drawn-rig sample for
        /// a simulated body, the applied-pose delta for a view body.
        ///
        /// <para>They are two different measurements of one question — "is the peer's avatar moving" —
        /// and each is the only one its shape can produce, so publishing either alone would report
        /// the other's zero as a fault. The overlay row names the shape beside the number
        /// (`slot N sim` / `slot N view`), which is what makes the value attributable.</para></summary>
        public int AnimationFrameChanges => _simulated ? DrawnFrameChanges : AnimFrameChanges;

        /// <summary>The rig frame last counted by <see cref="SampleDrawnAnimation"/>. -1 until the
        /// first sample, because the first read is a baseline and not a change — counting it would
        /// make every body report one advance it never drew.</summary>
        private int _lastDrawnFrame = -1;

        /// <summary>The slice-4 fire readbacks, straight off the host-side mount: armed at all, the
        /// trigger as last admitted, and how many shot batches the mount has produced. "The peer
        /// fired and nothing came out" splits at these three: unarmed (the carried hash never
        /// resolved), armed-but-never-firing (FireHeld never reached the mount), firing (the
        /// spawner or the snapshot path is the broken link).</summary>
        public bool IsWeaponArmed => _weaponMount != null && _weaponMount.IsArmed;
        public bool WeaponTriggerHeld => _weaponMount != null && _weaponMount.IsFiring;
        public int WeaponShotsFired => _weaponMount != null ? _weaponMount.ShotsFired : 0;

        /// <summary>How many snapshot states this body's rig actually <b>drew</b> — the pose was
        /// requested, <c>SetState</c> accepted it, and the read-back agrees. Counted after the call,
        /// not on entering it: <c>SetState</c> returns without changing anything when the definition
        /// carries no such clip, and counting the attempt made a frozen body read as animated.</summary>
        public int AnimStatesApplied { get; private set; }

        /// <summary>Whether the first refused pose has already been recorded. One ring entry per
        /// body is enough to carry the pose id and clip name; the counter carries the frequency.</summary>
        private bool _refusedPoseRecorded;

        /// <summary>The held-weapon view built for this body, or null when the rig template was
        /// missing. Exposed for the session overlay's weapon readback (hash + sprite changes).</summary>
        public PfeRemoteWeaponView WeaponView => _weaponView;

        /// <summary>
        /// This body's entity hash — the same id its unit record carries, and the same value a round
        /// it fired reports as <c>SimProjectileState.LauncherHash</c>. Exposed so a client can route
        /// a newly seen round back to the gun that fired it: snapshots are host → client, so a
        /// client's copy of the host's body has no command channel to learn the trigger from.
        /// </summary>
        public ulong EntityHash => _id.Hash;

        /// <summary>Build one body. Returns null and a reason rather than a half-built object: a body
        /// that exists but was never handed a seam is worse than no body, because it looks alive.</summary>
        public static PfeRemoteBody TryCreate(in PfeRemoteBodyContext ctx, out string error)
        {
            error = null;

            if (!PfeRemoteBodyRules.TryBodyId(ctx.Slot, out EntityId id))
            {
                error = "slot " + ctx.Slot + " is not a peer slot";
                return null;
            }

            if (ctx.Room == null)
            {
                error = "no room";
                return null;
            }

            GameObject go = null;
            try
            {
                go = new GameObject(ctx.Simulated ? "PfeRemotePlayer" : "PfeRemotePlayerView");
                go.SetActive(false);
                go.transform.position = WorldCoordinates.PixelToUnity(ctx.SpawnPixel);

                AttachVisual(go, ctx);
                CharacterQuadAssembler assembler = go.GetComponent<CharacterQuadAssembler>();

                UnitController unit = null;
                PlayerLocomotionController locomotion = null;
                TilePhysicsController motor = null;
                PeerAvatarViewSource avatarSource = null;
                EnemyWeaponMount weaponMount = null;
                EnemyWeaponMount throwMount = null;
                PlayerSpellCaster spellCaster = null;
                PFE.Systems.RPG.CharacterStats spellStats = null;
                WeaponMounts spellMounts = null;

                // The held-weapon visual is built for BOTH body shapes: the client ghost needs it to
                // draw the peer's gun, and the simulated host body needs it so the HOST sees the same
                // gun on the peer it is simulating. Display-only — see PfeRemoteWeaponView.
                PfeRemoteWeaponView weaponView = BuildWeaponView(go, ctx);

                if (ctx.Simulated)
                {
                    if (ctx.Definition == null)
                    {
                        error = "no unit definition for a simulated body";
                        return null;
                    }

                    // Motor first is the documented order for an ACTIVE build; the disabled build
                    // makes it irrelevant, and keeping it costs nothing if that ever changes.
                    motor = go.AddComponent<TilePhysicsController>();
                    motor.SetRoom(ctx.Room);
                    if (ctx.Clock != null && ctx.Loop != null) motor.AttachSimulation(ctx.Clock, ctx.Loop);

                    // ── The body box ───────────────────────────────────────────────────────────────
                    //
                    // Not optional, and not only for physics. `UnitController` answers every question
                    // about WHERE its body is from its own `Collider2D`: the ground probe, the tile
                    // query, the prop overhang, the F6 overlay — and `RoomLocalBoundsPixels`, which
                    // `TriggerTrapModule.ScanRoom` calls for EVERY unit in `UnitViewRegistry.Live`.
                    // This body joins that registry (see the attach below), so a room containing a
                    // plate, a tripwire or a laser plus the peer standing in it threw
                    // `MissingComponentException` out of `SimLoop.StepOnce` and aborted the entire
                    // tick — the host's world froze, not just the peer's avatar. A bare GameObject
                    // gets no collider from `[RequireComponent(typeof(Rigidbody2D))]`; only the
                    // Rigidbody2D comes for free, which is why the null body threw loudly in
                    // `Move` while the null collider degraded quietly everywhere else.
                    //
                    // Bare and unsized on purpose: `Initialize` below runs `ApplyDefinitionToBody`,
                    // which writes `size = (Width, Height)` and `offset.y = Height * 0.5` — AS3's
                    // `Y1 = Y - scY; Y2 = Y` box — exactly as it does for the local player built by
                    // `PlayerRigBuilder`. Sizing it here as well would give one box two writers.
                    go.AddComponent<BoxCollider2D>();

                    // The remote player body runs the same co-op downed/bleedout/revive model as the
                    // local PlayerController. Subclassing is what lets OnDeath intercept the zero
                    // before the ordinary death reaction runs.
                    PfeRemotePlayerUnit remoteUnit = go.AddComponent<PfeRemotePlayerUnit>();
                    remoteUnit.BindSlot(ctx.Slot);
                    unit = remoteUnit;
                    unit.Initialize(ctx.Definition, new UnitStats());
                    unit.SetTileQuery(new UnifiedTileQueryService(ctx.Room));
                    unit.SetDamageSystem(ctx.DamageSystem);
                    unit.SetEffectResolver(ctx.EffectResolver);
                    unit.SetParticleEmitter(ctx.ParticleEmitter);
                    if (ctx.Clock != null && ctx.Loop != null) unit.AttachSimulation(ctx.Clock, ctx.Loop);
                    unit.AssignEntityId(id, PfeRemoteBodyRules.BodyLifetime(ctx.Slot));

                    // ── Membership in the replication view registry ───────────────────────────
                    //
                    // `UnitRecordSyncSystem.SyncAll` stamps every unit's record AND its room key by
                    // walking `UnitViewRegistry.Live` — it does not walk the world. A peer body built
                    // here was never in that list, so its slot kept room key 0 for its whole life and
                    // `CollectUnits` dropped it as unattributed. Play-test #12 named it:
                    //   `unattr=1(0x215AAEF85A28CA4D slot=-1 room=0)`
                    // — that hash is this body, and `room=0` is the whole fault. The chain from there
                    // is three numbers in the dumps: no room key → not projected → `projPlayers=0` →
                    // the peer never receives a record of ITSELF → `reconcile samples=0` → the two
                    // machines drift apart with no correction anywhere. That is the reported "the host
                    // does not sync me when we mismatch".
                    //
                    // Attached while the GameObject is still INACTIVE, which is the documented contract
                    // on AttachViewRegistries: the later SetActive(true) registers through the attached
                    // instance, so membership stays exactly the active set that EnemyBrain's candidate
                    // refresh relies on. Destroy() then unregisters through OnDisable as every unit does.
                    // The Type overload, not the generic one: this file deliberately does not import
                    // `VContainer` (it fully-qualifies to avoid the EntityId clash), and the generic
                    // TryResolve is a namespace-scoped extension. The interface member needs no using.
                    UnitViewRegistry unitViews = null;
                    if (ctx.Resolver != null)
                    {
                        object resolved;
                        if (ctx.Resolver.TryResolve(typeof(UnitViewRegistry), out resolved))
                        {
                            unitViews = resolved as UnitViewRegistry;
                        }
                    }
                    unit.AttachViewRegistries(unitViews, null);

                    // A remote player's body is a PLAYER, not the definition's faction. The shipped
                    // player definition carries fraction=2 (Raider) because the real player overrides
                    // Faction => FactionType.Player in code (AS3 UnitPlayer.as:385 sets F_PLAYER); a
                    // plain UnitController initialized from the definition resolves Raider instead, and
                    // every turret, zombie and raider in the room opens fire on the connected peer.
                    // SetRuntimeFaction writes the instance layer, never the shared ScriptableObject.
                    unit.SetRuntimeFaction(FactionType.Player);

                    // The peer's character sheet and spell caster. The sheet is created as soon as
                    // the body exists (a default 100-hp sheet until the loadout announcement lands)
                    // so the remote spell caster always has a live mana pool to read; the loadout
                    // applier reuses the same component instance and recalculates it.
                    spellStats = go.GetComponent<PFE.Systems.RPG.CharacterStats>()
                                 ?? go.AddComponent<PFE.Systems.RPG.CharacterStats>();
                    if (unit.UnitStats != null) spellStats.BindUnitStats(unit.UnitStats);
                    spellMounts = go.AddComponent<WeaponMounts>();
                    spellCaster = go.AddComponent<PlayerSpellCaster>();

                    float holdHeight = ctx.OwnerDefinition != null && ctx.OwnerDefinition.Height > 0f
                        ? ctx.OwnerDefinition.Height
                        : 0.7f;
                    var magicHold = new GameObject("MagicHoldPoint");
                    magicHold.transform.SetParent(go.transform, false);
                    magicHold.transform.localPosition = new Vector3(0f, holdHeight * 0.75f, 0f);
                    var weaponHold = new GameObject("WeaponHoldPoint");
                    weaponHold.transform.SetParent(go.transform, false);
                    weaponHold.transform.localPosition = new Vector3(0f, holdHeight * 0.55f, 0f);
                    spellMounts.SetMountPoints(weaponHold.transform, magicHold.transform, weaponHold.transform);

                    // Abilities with the mana gates removed (see RemoteBodyAbilities). Without this
                    // the body can never levitate, double-jump or teleport — no ILocomotionAbilities
                    // resolves on it — and the host simulation diverges from the client the moment
                    // the peer leaves the ground.
                    var abilities = go.AddComponent<RemoteBodyAbilities>();
                    abilities.Source = ctx.AbilitySource;

                    locomotion = go.AddComponent<PlayerLocomotionController>();
                    // The swim impulse is a per-sim-tick pulse; register it on the sim clock exactly
                    // like PlayerController does for the local player, or swimming integrates at the
                    // FixedUpdate cadence and the body drifts from the client's own simulation.
                    if (ctx.Clock != null && ctx.Loop != null) locomotion.AttachSimulation(ctx.Clock, ctx.Loop);

                    // The peer's mana pool must regenerate at the same sim cadence as the local rig,
                    // or every spell cast on the host eventually fails its mana gate.
                    var manaTicker = go.AddComponent<PlayerManaTicker>();
                    manaTicker.Construct(spellStats, locomotion, null);
                    if (ctx.Clock != null && ctx.Loop != null) manaTicker.Attach(ctx.Clock, ctx.Loop);

                    // The animation FSM the local rig runs. It resolves the assembler and the
                    // locomotion by GetComponent in Awake (deferred to SetActive below), so it must be
                    // added after both. The frame mappings are copied from the local rig — without
                    // them the host captures "stay" frame 0 for a peer aiming up, and every client
                    // draws the remote player un-aimed.
                    var driver = go.AddComponent<CharacterAnimationDriver>();
                    driver.CopyFrameMappingsFrom(ctx.AnimationSource);

                    // The capture seam: stamps aim (from the locomotion the commands drive), weapon
                    // (from the last admitted command) and animation (from the assembler this driver
                    // is playing) into the unit record the projector emits for this body.
                    avatarSource = new PeerAvatarViewSource(locomotion, assembler);
                    unit.SetAvatarViewSource(avatarSource);

                    // The host-side weapon mount: the reusable NPC mount, re-armed from the weapon
                    // hash each admitted command carries. ForceNonRigidMount = true matches
                    // PlayerWeaponLoadout (weaponKrep = 0) so aiming behind the character never
                    // mirrors bullets into the front 180° hemisphere, and the custom hold/muzzle
                    // providers feed the exact drawn barrel tip from PfeRemoteWeaponView even though
                    // the mount's duplicate presenter is hidden.
                    weaponMount = go.AddComponent<EnemyWeaponMount>();
                    weaponMount.ForceNonRigidMount = true;
                    if (weaponView != null)
                    {
                        weaponMount.CustomHoldProvider = weaponView.ComputeHoldWorldPosition;
                        weaponMount.CustomMuzzleProvider = weaponView.ComputeMuzzleWorldPosition;
                    }

                    // The quick-grenade/mine mount, a second weapon slot beside the one in hand
                    // (AS3's `throwWeapon`). It lives on its own child because EnemyWeaponMount is
                    // DisallowMultipleComponent and owns its own spawner/presenter.
                    var throwGo = new GameObject("ThrowMount");
                    throwGo.transform.SetParent(go.transform, false);
                    throwMount = throwGo.AddComponent<EnemyWeaponMount>();
                    throwMount.ForceNonRigidMount = true;
                    if (weaponView != null)
                    {
                        throwMount.CustomHoldProvider = weaponView.ComputeHoldWorldPosition;
                        throwMount.CustomMuzzleProvider = weaponView.ComputeMuzzleWorldPosition;
                    }

                    // The host's local player finds this body by collider overlap, exactly like it
                    // finds the local PlayerController's ReviveInteractable. Without it host -> client
                    // revives have no prompt to press E on.
                    var remoteRevive = go.AddComponent<PfeRemoteReviveInteractable>();
                    remoteRevive.Construct(remoteUnit);
                }
                else
                {
                    // Display bodies have no UnitController but still carry the client-side revive
                    // prompt component; it is added while inactive so its Awake sees the full body.
                    go.AddComponent<PfeRemoteReviveInteractable>();
                }

                go.SetActive(true);
                PfeRemoteBody body = new PfeRemoteBody(ctx.Slot, id, go.transform, ctx.Simulated, unit, locomotion,
                    motor, assembler, weaponView, avatarSource, weaponMount,
                    throwMount, spellCaster, spellStats, spellMounts,
                    ctx.LandMap, ctx.ContentRegistry, ctx.Loop,
                    ctx.ProjectileFactory, ctx.Resolver, ctx.Sound, ctx.Rng, ctx.Debug,
                    ctx.AmmoResolver);
                body.WireLocomotionPrecisionProviders();
                return body;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                if (go != null) UnityEngine.Object.Destroy(go);
                return null;
            }
        }

        /// <summary>Build the remote avatar's body from the local player's own character rig. The pony
        /// is a multi-part <see cref="CharacterQuadAssembler"/> rig (body/mane/tail/eyes quads) living on
        /// the player root — the prefab's ONLY static SpriteRenderer is the rifle under the Weapon
        /// child, so the previous "copy the first SpriteRenderer" build drew a floating gun as the
        /// remote player's entire body. Setting a real assembler up from the same definition, style and
        /// appearance draws the same pony both shapes of body need, and because the assembler hangs its
        /// slots under the body root, the host body's own facing mirror (<c>UnitController</c> writes
        /// <c>localScale.x = facing</c> on the root) flips the rig with no extra code here.</summary>
        private static void AttachVisual(GameObject go, in PfeRemoteBodyContext ctx)
        {
            CharacterQuadAssembler source = ctx.VisualSource;
            if (source == null || source.Definition == null) return;

            var assembler = go.AddComponent<CharacterQuadAssembler>();
            assembler.SortingLayerName = source.SortingLayerName;
            assembler.Setup(source.Definition, source.StyleData,
                source.Appearance ?? CharacterAppearance.CreateDefault());
        }

        /// <summary>
        /// Build the held-weapon child from the local rig's weapon renderer as the template — the
        /// same hand-over idiom as <see cref="AttachVisual"/>: sorting and art come from the rig,
        /// while the POSITION is deliberately NOT copied — the local presenter's per-frame hold
        /// derivation owns the transform on the rig, so the child's static localPosition is just
        /// the origin, and copying it parks the remote gun at the pony's feet. The view re-derives
        /// the hold point per frame instead (see <see cref="PfeRemoteWeaponView"/>), from the body
        /// box of <paramref name="ownerStats"/> and the replicated aim angle.
        /// </summary>
        /// <returns>The view, or null (no weapon drawn) when the rig has no weapon child.</returns>
        private static PfeRemoteWeaponView BuildWeaponView(GameObject go, in PfeRemoteBodyContext ctx)
        {
            SpriteRenderer source = ctx.WeaponVisualSource;
            if (source == null) return null;

            var weaponGo = new GameObject("Weapon");
            weaponGo.transform.SetParent(go.transform, false);
            weaponGo.transform.localScale = source.transform.localScale;

            var renderer = weaponGo.AddComponent<SpriteRenderer>();
            renderer.sortingLayerName = source.sortingLayerName;
            renderer.sortingOrder = source.sortingOrder;
            renderer.enabled = false;

            // The renderer exists before the component that drives it, so Init is a hand-over, never
            // a search — the AddComponent ordering trap this class was built to avoid.
            var view = weaponGo.AddComponent<PfeRemoteWeaponView>();
            view.Init(renderer);

            // The body box the hold rule reads — the local player's own definition, for both body
            // shapes (see PfeRemoteBodyContext.OwnerDefinition).
            if (ctx.OwnerDefinition != null)
                view.SetBodySize(ctx.OwnerDefinition.Width, ctx.OwnerDefinition.Height);
            return view;
        }

        /// <summary>
        /// Host: drive the body with one admitted command. Each command is applied exactly once — the
        /// one-shot edges (<c>JumpPressed</c>, <c>DashPressed</c>) live on the command, so re-applying a
        /// held command every tick would re-fire jump and dash forever.
        /// </summary>
        public void Drive(in PlayerCommand command)
        {
            if (!_simulated || Locomotion == null) return;

            if (!PfeRemoteBodyRules.IsNewerCommand(command.Sequence, _lastCommandSequence))
            {
                SkippedStaleCommands++;
                return;
            }

            _lastCommandSequence = command.Sequence;

            if ((CoopUnit != null && (CoopUnit.IsDowned || CoopUnit.CoopPhase != CoopDownedPhase.Alive))
                || (Unit != null && !Unit.IsAlive))
            {
                // A downed or dead body is on the floor: no movement, no teleport, no trigger. The
                // sequence is still acknowledged so the peer's command tape advances normally.
                PlayerCommand idle = default;
                idle.SlotIndex = command.SlotIndex;
                idle.AimAngle = command.AimAngle;
                Locomotion.SetIntent(idle);
                Locomotion.SetTeleportHeld(false);
                if (_weaponMount != null) _weaponMount.SetFiring(false);
                if (_throwMount != null) _throwMount.SetFiring(false);
                _spellCaster?.SetRemoteSpellIntent(false, null);
                AppliedCommands++;
                return;
            }

            Locomotion.SetIntent(PfeRemoteBodyRules.ToBodyIntent(command, Slot));

            // Facing rides the command because it is the ONLY channel that carries it: snapshots are
            // host → client, so this body's record facing (which the peer's own machine stamps) never
            // arrives here. Without this the body keeps the facing it was built with for the process
            // lifetime, and a client that walks and fires to its left is drawn on the host facing
            // right while its rounds correctly fly left — the aim arrives, the facing never did.
            // The rule and its deadzone are the ones the peer's own screen uses, so the two turn
            // together rather than one following movement and the other following the cursor.
            int facing = PFE.Sim.Replication.SimPeerFacingRules.FacingFromIntent(
                command.MoveX, Unit != null ? Unit.FacingDirection : 1);
            if (Unit != null && Unit.FacingDirection != facing) Unit.SetFacing(facing);

            // Teleport is hold-to-charge, release-to-execute at the cursor — a level and a point the
            // plain SetIntent(command) path does not carry. The cursor rides the wire only while the
            // level is held (v10 conditional codec), so it is forwarded only on held ticks: the
            // release executes at the last held tick's cursor, which is at most one tick of cursor
            // movement away from the release-frame cursor and is snapped to a destination cell by
            // PlayerTeleportTargetMath anyway. Forwarding an absent cursor as (0,0) would be worse.
            Locomotion.SetTeleportHeld(command.TeleportHeld);
            if (command.TeleportHeld)
            {
                Locomotion.SetCursorWorldPixels(new Vector2(command.CursorWorldX, command.CursorWorldY));
            }

            // The held weapon rides the command as an interned key; the aim comes straight from the
            // command (not the 1-frame-lagged locomotion snapshot) so ComputeMuzzleWorldPosition aligns
            // with the exact barrel direction on the tick the round spawns.
            ulong weaponHash = ToWeaponHash(command.WeaponKey);
            if (_avatarSource != null) _avatarSource.SetWeaponIdHash(weaponHash);
            if (_weaponView != null)
            {
                _weaponView.SetWeapon(weaponHash);
                _weaponView.SetAim(command.AimAngle);
            }

            DriveWeapon(in command, weaponHash);
            DriveThrow(in command);
            DriveSpell(in command);

            // The remote gun's own fire clip. The mount fires the rounds; this view draws them, and
            // it is driven by the COMMAND rather than by the mount so the two faults stay separable:
            // a gun that animates while no rounds fly is a mount fault, and rounds that fly under a
            // motionless gun is this line. Level, not edge — a held trigger keeps the clip alive,
            // which is what the local FSM's countdown does.
            if (command.FireHeld && _weaponView != null) _weaponView.TriggerFire();

            AppliedCommands++;
        }

        /// <summary>
        /// The host boundary of the interned weapon key (protocol v10). The command carries a
        /// <c>ushort</c> key into <see cref="ContentInternContext.Weapons"/>; the unit record and the
        /// weapon catalog still speak the content hash, so the key is resolved back through the
        /// content id — key → id → <c>LootItemKey(id, true)</c> — which is exactly the hash the
        /// producer sent before v10. An unarmed key (<see cref="PFE.Sim.Content.ContentInternTable.Uninterned"/>)
        /// or a key this build's table does not hold resolves to 0, "nothing equipped", never a
        /// guessed hash.
        /// </summary>
        private static ulong ToWeaponHash(ushort weaponKey)
        {
            return PFE.Sim.Content.SimWeaponKeyRules.ResolveWeaponHash(
                ContentInternContext.Weapons, weaponKey);
        }

        /// <summary>
        /// Host: keep the weapon mount in step with one admitted command — re-arm when the carried
        /// weapon hash changed, aim along the command's aim angle, hold or release the trigger.
        /// </summary>
        /// <para><b>Why the mount and not a bespoke spawner.</b> The mount is the reusable NPC weapon
        /// stack — controller, spawner, spread rolls, sound announcement, beam upkeep. Its owner
        /// resolves to this body's UnitController, so a peer's round carries the PLAYER faction and
        /// the peer's identity; the host's AI hears the shot and can be hit by it. What the host
        /// cannot do honestly is spend the peer's ammo (it lives on the client's machine): the
        /// mount's npcOwner mode leaves ammo untracked, the same documented gap as remote container
        /// perks.</para>
        private void DriveWeapon(in PlayerCommand command, ulong weaponHash)
        {
            if (_weaponMount == null) return;

            // Arm when the carried weapon changes — and retry ONCE if a carried weapon failed to
            // arm. The mount used to be armed exactly once per hash, so any transient failure at
            // that instant (the weapon catalog's Resources scan running before the folder was
            // available, the projectile factory not resolved yet) left the peer unarmed for the
            // whole session while every counter on the panel read healthy. That is precisely the
            // "the host cannot see my gun, so I can never fire at it" report: the peer's trigger
            // drives a mount that was never built.
            if (weaponHash != _mountedWeaponHash)
            {
                _mountedWeaponHash = weaponHash;
                _mountArmRetried = false;

                // The catalog size is recorded AT the arm attempt, not read later: "the scan was
                // empty when this body armed" is a different fault from "the scan is empty now",
                // and only a value taken at this instant can tell them apart.
                NetForensics.Mark(NetForensicsLink.BodyWeapon, Time.unscaledTime, weaponHash, 0UL,
                    PfeRemoteWeaponCatalog.Count, "slot " + Slot);

                TryArmMount(weaponHash);
            }
            else if (weaponHash != 0UL && !_weaponMount.IsArmed && !_mountArmRetried)
            {
                // One retry per weapon, never a loop: an unarmed definition stays unarmed, and
                // Initialize allocates a controller, so repeating it per command would leak.
                _mountArmRetried = true;
                TryArmMount(weaponHash);
            }

            if (!_weaponMount.IsArmed) return;

            // The mount wants a target point, not an angle: push a point out along the aim ray. The
            // distance is arbitrary (10 units) — only the direction is read.
            //
            // The COMMAND is the authority here, not the locomotion's snapshot. The snapshot is an
            // echo of the same angle, republished on the body's own FixedUpdate, so reading it added
            // a frame of lag and — before the first publish — aimed at angle 0. That is the whole of
            // "the host's copy of my rounds always flies right": the peer's aim arrived on every
            // command, and the mount was pointed by a field that had not been written yet. The
            // command is the only channel that carries the peer's intent, so it is what the mount
            // is pointed with.
            //
            // The ORIGIN is the gun, not the feet. `RangedWeaponController` computes the shot angle
            // from the weapon's own `State.X/Y` toward this point (AS3 `Weapon.as:1450-1460` does the
            // same from `this.X/this.Y`), and `PlayerController.ApplyAimTarget` now measures the angle
            // it reports from the same hold point. Projecting from the feet instead put a second,
            // different origin into the chain: the mount aimed a point 10 units along the FEET ray and
            // then re-derived the direction from a gun that sits up to half a body-width away, which
            // is the 3°-7° "my crosshair is on him and the round misses" offset — and, when the aim
            // is close enough that the gun is on the far side of that point, it also flips
            // `Mathf.Sign(State.X - aimTarget.x)` and the recoil lift pushes the wrong way.
            float aimRad = command.AimAngle * Mathf.Deg2Rad;
            Vector3 target = ResolveAimTarget(in command, aimRad);
            _lastWeaponAimTargetX = target.x;
            _hasWeaponAimTarget = true;
            _weaponMount.SetAimTarget(target);
            _weaponMount.SetFiring(command.FireHeld);

            // The readback that separates "the peer never aimed left" from "the mount ignored it":
            // the angle the command carried, and the angle the mount was actually pointed with.
            LastCommandAimDegrees = command.AimAngle;
            LastMountedAimDegrees = aimRad * Mathf.Rad2Deg;
        }

        /// <summary>The point along the command's aim ray the mounts are pointed at. The length is
        /// arbitrary — only the direction is read.</summary>
        private Vector3 ResolveAimTarget(in PlayerCommand command, float aimRad)
        {
            Vector3 origin = _root != null ? _root.position : Vector3.zero;
            Vector2? hold = _weaponView != null ? _weaponView.ComputeHoldWorldPosition() : null;
            if (hold.HasValue)
            {
                origin = new Vector3(hold.Value.x, hold.Value.y, 0f);
            }

            return origin + new Vector3(Mathf.Cos(aimRad), Mathf.Sin(aimRad), 0f) * 10f;
        }

        /// <summary>
        /// Host: drive the peer's quick-grenade/mine slot from the command's <c>[G]</c> edge.
        /// The throwable rides the interned key exactly like the held weapon; the mount fires one
        /// pulse per edge (<see cref="EnemyWeaponMount.FireOnce"/>), matching AS3's single
        /// <c>throwWeapon.attack()</c> call rather than a held trigger.
        /// </summary>
        private void DriveThrow(in PlayerCommand command)
        {
            if (_throwMount == null) return;

            ulong throwHash = ToWeaponHash(command.ThrowWeaponKey);
            if (command.GrenadePressed && throwHash != 0UL && throwHash != _mountedThrowHash)
            {
                _mountedThrowHash = throwHash;
                TryArmThrowMount(throwHash);
            }

            if (!_throwMount.IsArmed) return;

            float aimRad = command.AimAngle * Mathf.Deg2Rad;
            _throwMount.SetAimTarget(ResolveAimTarget(in command, aimRad));
            _throwMount.SetFiring(false);
            if (command.GrenadePressed && throwHash != 0UL) _throwMount.FireOnce();
        }

        private void TryArmThrowMount(ulong weaponHash)
        {
            WeaponDefinition def = weaponHash == 0UL
                ? null
                : PfeRemoteWeaponCatalog.Resolve(weaponHash);

            bool armable = def != null && !def.IsUnarmed && _projectileFactory != null;
            _throwMount.Initialize(
                armable ? def : null,
                FactionType.Player,
                armable ? _projectileFactory : null,
                _resolver, _sound, _debug, _rng,
                _ammoSource, _statSource, _manaSource,
                _ammoResolver);
            _throwMount.SetHeldVisualVisible(false);
        }

        /// <summary>
        /// Host: drive the peer's supportive spell caster from the command's spell trigger. The
        /// spell id rides the command as a content hash (a spell row is an item definition); the
        /// reverse lookup resolves it against this build's content, so an unknown id is refused
        /// rather than guessed. The caster itself runs the normal prod/cooldown/mana rule.
        /// </summary>
        private void DriveSpell(in PlayerCommand command)
        {
            if (_spellCaster == null) return;

            _spellAimWorld = new Vector2(command.SpellTargetWorldX, command.SpellTargetWorldY);

            bool active = command.SpellCastActive && command.SpellIdHash != 0UL;
            string spellId = null;
            if (active
                && !PFE.Sim.State.SimLootHashContext.TryGetId(
                    command.SpellIdHash, isWeapon: false, out spellId))
            {
                spellId = null;
            }

            _spellCaster.SetRemoteSpellIntent(active && !string.IsNullOrEmpty(spellId), spellId);
        }

        /// <summary>
        /// Resolve one carried weapon hash into the mount, or leave it unarmed. Separated from
        /// <see cref="DriveWeapon"/> because it now has two callers (the change path and the single
        /// retry) and because the warning below must fire once per body, not once per call.
        /// </summary>
        private void TryArmMount(ulong weaponHash)
        {
            // Punch/kick and bare hooves stay unarmed: Initialize(null) leaves the mount unarmed
            // and says nothing (the unarmed case is not a failure).
            WeaponDefinition def = weaponHash == 0UL
                ? null
                : PfeRemoteWeaponCatalog.Resolve(weaponHash);

            // ── The peer's tier and wear, folded into the definition the mount fires ─────────────
            //
            // `PlayerWeaponLoadout.Equip` resolves `WeaponVariantStats.Effective` from the tier on
            // `GameWeaponInstance`, so the client fires the tier it picked up. The host armed every
            // peer with the BASE tier, whose `deviation`, `projectilesPerShot`, `rapid`,
            // `recoilFrames` and `maxDurability` can all differ — the first two are spread, directly.
            // `Effective(def, 0)` returns the asset itself, so a tier-0 gun costs nothing extra.
            _mountedVariant = 0;
            _mountedCondition = 0f;
            WeaponDefinition effective = def;
            if (def != null && _instanceSource != null
                && _instanceSource.TryGetWeaponInstance(def.weaponId, out int variant, out float condition))
            {
                _mountedVariant = variant;
                _mountedCondition = condition;
                effective = WeaponVariantStats.Effective(def, variant);
            }

            bool armable = effective != null && !effective.IsUnarmed && _projectileFactory != null;
            _weaponMount.Initialize(
                armable ? effective : null,
                FactionType.Player,
                armable ? _projectileFactory : null,
                _resolver, _sound, _debug, _rng,
                // The peer's own economy. All of them are null until a loadout arrives, which is the
                // mount's documented training state — the same behaviour every body had before the
                // loadout kind existed, so an old peer or a failed announcement degrades rather than
                // breaks.
                _ammoSource, _statSource, _manaSource,
                // Without this the mount resolves no ammo row for any round: the round's
                // precision/damage/pierce terms and its `extraDurabilityCost` are all skipped, so the
                // host's copy of the gun wore one point per shot slower than the peer's — a spread
                // divergence that grows with the length of the fight.
                _ammoResolver);
            _weaponMount.SetHeldVisualVisible(false);

            // Seed the controller's tracked world position to the mount's hold point — the same
            // first-tick stale State.X fix PlayerWeaponLoadout.Equip applies to the local player.
            // State.X is born at 0, and the host locomotion's precision publish runs before the
            // mount's first Tick, so a peer far from the world origin would otherwise have its
            // weapon facing compared against the origin instead of the barrel's actual side.
            if (_weaponMount.IsArmed && _weaponMount.Controller != null)
            {
                Vector2 holdPoint = _weaponMount.ResolveHoldPoint();
                _weaponMount.Controller.State.X = holdPoint.x;
                _weaponMount.Controller.State.Y = holdPoint.y;
            }

            // ── The wear the peer announced, applied to the state the shot is computed from ─────
            //
            // `State.Breaking()` is `WeaponWearMath.Breaking(maxDurability, CurrentDurability)`, and
            // the spread, the jam chance and the damage multiplier all read it. `Initialize` builds a
            // state at full durability, so a worn peer gun would fire on the host as if it were new.
            // Clamped into the tier's own ceiling, and skipped when the announcement carries no
            // condition (0 = "nothing announced", which is what a malformed row degrades to).
            if (_weaponMount.IsArmed && effective != null && _mountedCondition > 0f)
            {
                var state = _weaponMount.Controller.State;
                state.CurrentDurability = Mathf.Clamp(
                    Mathf.RoundToInt(_mountedCondition), 0, Mathf.Max(0, effective.maxDurability));
            }

            // The play-test readback: "the peer fired and nothing came out" is invisible without
            // a record of whether the mount ever armed. Log the arm, and log a non-zero hash
            // that failed to arm ONCE, naming the exact broken link — the alternative is a
            // silent unarmed body that every counter reports as healthy.
            if (_weaponMount.IsArmed)
            {
                NetForensics.Mark(NetForensicsLink.BodyArmed, Time.unscaledTime, weaponHash, 0UL, Slot);
                Debug.Log($"[PfeRemoteBody] slot {Slot} armed '{def.weaponId}' " +
                          $"(hash 0x{weaponHash:X16}); FireHeld will drive the mount");
            }
            else if (weaponHash != 0UL)
            {
                // The reason code travels in B, the slot in N — see NetForensics.ArmFailureReason.
                // Recorded on every failed attempt (at most two per weapon: the arm and the single
                // retry), because "the retry also failed" is the fact that separates a transient
                // miss from a build that cannot arm this weapon at all.
                ulong reasonCode = def == null ? 0UL : def.IsUnarmed ? 1UL : 2UL;
                NetForensics.Mark(NetForensicsLink.BodyArmFailed, Time.unscaledTime, weaponHash,
                    reasonCode, Slot);

                if (!_mountArmWarned)
                {
                    _mountArmWarned = true;
                    string reason = def == null
                        ? "catalog miss — the hash is not in PfeRemoteWeaponCatalog (catalog holds " +
                          PfeRemoteWeaponCatalog.Count + " definitions)"
                        : def.IsUnarmed
                            ? "the definition is unarmed"
                            : "no IProjectileFactory in the body context";
                    Debug.LogWarning($"[PfeRemoteBody] slot {Slot} carried weapon hash " +
                                     $"0x{weaponHash:X16} but the mount stayed UNARMED: {reason}. " +
                                     "The peer's FireHeld will do nothing.");
                }
            }
        }

        /// <summary>
        /// Host: advance the weapon mount one fixed sim tick — cooldowns, automatic pacing and beam
        /// upkeep. Called EVERY tick from the session, not only when a fresh command arrived:
        /// <see cref="Drive"/> refuses stale sequences, but a held trigger and a cooling barrel do
        /// not freeze between deliveries.
        /// </summary>
        public void TickWeapons()
        {
            if (!_simulated) return;
            float dt = 1f / SimClock.FramesPerSecond;
            if (_weaponMount != null && _weaponMount.IsArmed) _weaponMount.Tick(dt);
            if (_throwMount != null && _throwMount.IsArmed) _throwMount.Tick(dt);
        }

        /// <summary>
        /// Host: move the simulated body into another room, arriving at <paramref name="worldPos"/>.
        /// This is the receiving half of the peer's <c>PeerRoomTransition</c> declaration — the same
        /// hand-off <c>RoomTransitionManager</c> performs on a local player (<c>SetRoom</c> to
        /// refresh the collision context, then re-sync the authoritative pixel state and clear
        /// velocity), plus the tile-query rebind that keeps the projector attributing the body to
        /// the room it now stands in. A no-op on a display body: a client-side motor would integrate
        /// against the position the host just replicated, and the two writers would fight.
        /// </summary>
        public void Relocate(RoomInstance room, Vector3 worldPos)
        {
            if (!_simulated || room == null || _motor == null || Unit == null) return;

            _motor.RepositionForRoom(room, worldPos);
            Unit.SetTileQuery(new UnifiedTileQueryService(room));
        }

        /// <summary>
        /// Client: feed the ghost one host snapshot. The position does NOT go to the transform
        /// here — it re-aims the interpolation buffer (<see cref="PushInterpTarget"/>), and the
        /// per-render-frame <see cref="TickVisual"/> owns the single transform write. Samples
        /// arrive on the network's clock; transform writes happen on the display's clock.
        /// </summary>
        public void ApplyState(in SimUnitState state)
        {
            // Counted before ANY early return. See StateSamples: for a simulated body every counter
            // below this line is unreachable, so this is the only one that can say whether the channel
            // is silent or the wiring is.
            StateSamples++;

            if (_simulated) return;

            if (!PfeRemoteBodyRules.IsBodyRecord(BodyHash, state))
            {
                SkippedForeignStates++;
                return;
            }

            if (!PfeRemoteBodyRules.IsUsablePosition(state.Px, state.Py)) return;

            // Downed/revive state is host truth carried on the same unit record; mirror it so the
            // client draws the prompt and offers the revive verb only when the host will accept it.
            ClientDowned = state.IsDown;
            ClientHasDebt = state.DebtProgress > 0;

            PushInterpTarget(state.Px, state.Py);

            // Mirror for the host's facing — UnitController.FacingDirection on the wire. The simulated
            // host body does not need this (its own controller mirrors the root, assembler included);
            // a view body has no controller, so without the write the ghost pony faces one way forever.
            int facing = state.FacingDirection < 0 ? -1 : 1;
            if (_root.localScale.x != (float)facing)
            {
                _root.localScale = new Vector3(facing, 1f, 1f);
            }

            ApplyAvatarState(in state);
            SetRemoteVisible(true);
            AppliedStates++;
        }

        /// <summary>
        /// Client: re-aim the display interpolation at the newest host sample. A teleport-sized
        /// displacement (room transition, respawn) snaps — both anchors land on the sample, so the
        /// ghost is exactly where the host put it and never smears across the screen. Anything
        /// shorter opens a new window that starts from the position the viewer actually sees, not
        /// from the old target the viewer never reached, so a late snapshot eases instead of
        /// jumping.
        ///
        /// <para><b>The snap test compares consecutive SAMPLES, not the window origin.</b> It used to
        /// measure from <c>_prevPx/_prevPy</c> — where the viewer stood when the current window
        /// opened. That anchor does not move while the viewer is mid-window, so a sustained fast
        /// move accumulated against a fixed point: three 60 px dash samples reach 180 px from the
        /// origin and the fourth snapped, teleporting a peer who was merely running. The displacement
        /// that means "teleport" is the one between two host samples, so that is what is measured;
        /// the origin is only the easing start, which the branch below still reads from the viewer's
        /// current position.</para>
        /// </summary>
        private void PushInterpTarget(float px, float py)
        {
            if (_hasInterpTarget &&
                !PfeRemoteInterpolationRules.ShouldSnap(true, _targetPx, _targetPy, px, py))
            {
                PfeRemoteInterpolationRules.Sample(
                    _prevPx, _prevPy, _targetPx, _targetPy,
                    _interpElapsed, PfeRemoteInterpolationRules.WindowSeconds,
                    out _prevPx, out _prevPy);
            }
            else
            {
                _prevPx = px;
                _prevPy = py;
            }

            _targetPx = px;
            _targetPy = py;
            _interpElapsed = 0f;
            _hasInterpTarget = true;
        }

        /// <summary>
        /// Host: read the frame the simulated body's rig is on and count a change. Called once per
        /// render frame by the session, which otherwise only ticks display bodies.
        ///
        /// <para>This observes and never drives: the driver advances the rig in its own
        /// <c>FixedUpdate</c>, and writing a frame from here would fight it. A body built without a
        /// visual source has no assembler and counts nothing, rather than reporting a frame it does
        /// not have.</para>
        /// </summary>
        public void SampleDrawnAnimation()
        {
            if (!_simulated || _assembler == null) return;

            int frame = _assembler.CurrentFrame;
            if (_lastDrawnFrame < 0)
            {
                _lastDrawnFrame = frame;
                return;
            }

            if (frame == _lastDrawnFrame) return;

            _lastDrawnFrame = frame;
            DrawnFrameChanges++;
        }

        /// <summary>
        /// Client: advance the display-only body one render frame and write the transform. The
        /// session calls this from its own Update — this class is not a MonoBehaviour and has no
        /// frame callback of its own. Simulated host bodies never take this path: they are
        /// authority, and their motor writes the transform every sim tick.
        /// </summary>
        public void TickVisual(float dt)
        {
            if (_simulated || !_hasInterpTarget || _root == null) return;

            // The per-frame display cost, one scope per body per frame. State application is scoped
            // once for the whole pass by the session (see ApplyBodyStates); this is the other half,
            // and it is the half that runs at render rate rather than at snapshot rate.
            using (PFE.Core.Profiling.PfeNetMarkers.RemoteBody.Auto())
            {
                _interpElapsed += dt;
                PfeRemoteInterpolationRules.Sample(
                    _prevPx, _prevPy, _targetPx, _targetPy,
                    _interpElapsed, PfeRemoteInterpolationRules.WindowSeconds,
                    out float px, out float py);
                _root.position = WorldCoordinates.PixelToUnity(new Vector2(px, py));
            }
        }

        /// <summary>
        /// Client: draw the peer's avatar extras — the animation state/frame, the held weapon and the
        /// aim angle — from the unit record. Animation applies only when the host named a state this
        /// build knows (<see cref="RemoteAnimStateIds.Unknown"/> keeps the current state, it does not
        /// guess); <c>SetState</c> additionally no-ops on a clip the local definition does not carry,
        /// so a missing clip is a frozen pose, never a crash. The weapon view skips redundant hash
        /// writes, and its transform work runs on its own LateUpdate.
        /// </summary>
        private void ApplyAvatarState(in SimUnitState state)
        {
            // The pose chain, counted at each of the three places it can die. `AnimStatesApplied`
            // used to count entry into this branch, which read as "animated" for a body whose clip
            // was missing — the exact shape "no animation is playing when fire" takes. Now the
            // counter only moves when the rig's read-back says the pose took, and every way of not
            // taking has its own counter in the dump.
            if (state.PoseId == RemoteAnimStateIds.Unknown)
            {
                NetForensics.Bump(NetForensicsLink.AnimPoseUnknown);
            }
            else if (_assembler == null)
            {
                NetForensics.Bump(NetForensicsLink.AnimPoseNoRig);
            }
            else
            {
                string animName = RemoteAnimStateIds.ToName(state.PoseId);
                if (animName == null)
                {
                    // An id this build cannot name: the two peers disagree on the table.
                    NetForensics.Bump(NetForensicsLink.AnimPoseUnknown);
                }
                else if (_assembler.CurrentState != animName || _assembler.CurrentFrame != state.PoseFrame)
                {
                    _assembler.SetState(animName, state.PoseFrame);

                    if (_assembler.CurrentState == animName)
                    {
                        AnimStatesApplied++;
                        NetForensics.Bump(NetForensicsLink.AnimPoseApplied);

                        // A pose that takes with the SAME frame as last time is a still image: the
                        // state name arrived, the rig accepted it, and nothing moves. `AnimStatesApplied`
                        // cannot tell that apart from real animation — play-test #9's client reported
                        // 178 applied poses and the owner saw a statue — so the frame delta is counted
                        // separately. Zero here with a healthy applied count means the producer's
                        // AnimFrame never changes, which is a capture fault, not a draw fault.
                        if (state.PoseFrame != _lastAppliedPoseFrame)
                        {
                            _lastAppliedPoseFrame = state.PoseFrame;
                            AnimFrameChanges++;
                        }
                    }
                    else
                    {
                        // SetState returns silently when the definition has no such clip. Mark the
                        // first one (it carries the pose id and the clip name); Bump the rest, or a
                        // permanently missing clip would evict the ring once per snapshot.
                        if (!_refusedPoseRecorded)
                        {
                            _refusedPoseRecorded = true;
                            NetForensics.Mark(NetForensicsLink.AnimPoseRefused, Time.unscaledTime,
                                state.PoseId, 0UL, state.PoseFrame, animName);
                        }
                        else
                        {
                            NetForensics.Bump(NetForensicsLink.AnimPoseRefused);
                        }
                    }
                }
            }

            if (_weaponView != null)
            {
                _weaponView.SetWeapon(state.WeaponIdHash);
                _weaponView.SetAim(state.AimAngle);
            }
        }

        /// <summary>
        /// Show or hide a display-only body. The receiver hides every display body at the start of a
        /// snapshot and only a matching record in the receiver's own room turns one back on. Without
        /// this, a host avatar that walked into another room leaves a statue at its last position in
        /// the room the camera still follows — a ghost that looks like a desync but is a stale draw.
        ///
        /// <para>Simulated host bodies are never touched: they are authority, not a projection, and
        /// deactivating one would stop its locomotion mid-command.</para>
        /// </summary>
        public void SetRemoteVisible(bool visible)
        {
            if (_simulated || _root == null) return;

            GameObject root = _root.gameObject;
            if (root.activeSelf == visible) return;
            root.SetActive(visible);
        }

        /// <summary>Tear the body down. A destroyed body that stays in <c>UnitViewRegistry</c> would be
        /// projected as an anonymous unit, which is the hash-0 case the projector already skips.</summary>
        public void Destroy()
        {
            if (_root != null) UnityEngine.Object.Destroy(_root.gameObject);
        }

        /// <summary>
        /// The <see cref="IUnitAvatarViewSource"/> a simulated body installs on its unit — the host
        /// capture seam for the peer's avatar extras. Aim is read live from the locomotion the
        /// admitted commands drive (the same <c>CurrentSnapshot.AimAngle</c> the local rig's
        /// animation consumes); the weapon is the last admitted command's hash, written by
        /// <see cref="Drive"/>; the animation is whatever the body's own
        /// <c>CharacterAnimationDriver</c> is currently playing.
        /// </summary>
        private sealed class PeerAvatarViewSource : IUnitAvatarViewSource
        {
            private readonly PlayerLocomotionController _locomotion;
            private readonly CharacterQuadAssembler _assembler;
            private ulong _weaponIdHash;

            public PeerAvatarViewSource(PlayerLocomotionController locomotion,
                CharacterQuadAssembler assembler)
            {
                _locomotion = locomotion;
                _assembler = assembler;
            }

            /// <summary>The held weapon per the newest admitted command. Written by Drive rather than
            /// read from a component because a simulated body has no loadout — the peer's inventory
            /// is the only authority and the command is the only channel to it.</summary>
            public void SetWeaponIdHash(ulong weaponIdHash) => _weaponIdHash = weaponIdHash;

            public float AimAngle =>
                _locomotion != null ? _locomotion.CurrentSnapshot.AimAngle : 0f;

            public ulong WeaponIdHash => _weaponIdHash;

            public byte AnimStateId =>
                _assembler != null
                    ? RemoteAnimStateIds.ToId(_assembler.CurrentState)
                    : RemoteAnimStateIds.Unknown;

            public ushort AnimFrame =>
                _assembler != null
                    ? (ushort)Mathf.Clamp(_assembler.CurrentFrame, 0, ushort.MaxValue)
                    : (ushort)0;
        }

        /// <summary>
        /// The ability sheet a simulated host body runs on: the local player's
        /// <see cref="ILocomotionAbilities"/> with every mana gate forced open. The host body is
        /// driven by the peer's admitted commands, and the peer's own simulation has ALREADY paid the
        /// mana for the levitation upkeep or the teleport — re-charging mana here would need the
        /// client's mana pool on the host, and a body that runs dry at a different moment than the
        /// client is exactly the "host thinks I'm on the ground while I'm on the ceiling" desync.
        /// <para>Implemented as a component (not just handing the source to the locomotion) because
        /// <c>PlayerLocomotionController.Awake</c> resolves its abilities with
        /// <c>GetComponent&lt;ILocomotionAbilities&gt;()</c> — the body must WEAR the sheet for the
        /// lookup to find it.</para>
        /// </summary>
        private sealed class RemoteBodyAbilities : MonoBehaviour, ILocomotionAbilities
        {
            public ILocomotionAbilities Source;

            public bool InfiniteMana => true;
            public bool CanDoubleJump => Source != null && Source.CanDoubleJump;
            public bool CanLevitate => Source != null && Source.CanLevitate;
            public bool CanAirDash => Source != null && Source.CanAirDash;
            public bool CanWallJump => Source != null && Source.CanWallJump;
            public int MaxJumpCount => Source != null ? Source.MaxJumpCount : 1;
            public float JumpForceMultiplier => Source != null ? Source.JumpForceMultiplier : 1f;
            public float AirJumpForceRatio => Source != null ? Source.AirJumpForceRatio : 0.8f;
            public float MoveSpeedMultiplier => Source != null ? Source.MoveSpeedMultiplier : 1f;
            public float LevitationMaxHeight => Source != null ? Source.LevitationMaxHeight : 0f;
            public float LevitationAcceleration => Source != null ? Source.LevitationAcceleration : 0f;
            public float LevitationManaCostPerTick => Source != null ? Source.LevitationManaCostPerTick : 0f;
            public float LevitationManaCostUpward => Source != null ? Source.LevitationManaCostUpward : 0f;
            public bool CanTeleport => Source != null && Source.CanTeleport;
            public float TeleportChargeTimeSeconds =>
                Source != null ? Source.TeleportChargeTimeSeconds : 0f;
            public float TeleportManaCost => Source != null ? Source.TeleportManaCost : 0f;
            public float TeleportCooldownSeconds =>
                Source != null ? Source.TeleportCooldownSeconds : 0f;
        }
    }
}
