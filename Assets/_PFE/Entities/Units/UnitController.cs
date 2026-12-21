using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using VContainer;
using PFE.Data.Definitions;
using PFE.Systems.Combat;
using PFE.Systems.Audio;
using PFE.Systems.Effects;
using PFE.Systems.Inventory;
using PFE.Systems.Loot;
using PFE.Systems.Map;
using PFE.Systems.Map.Rendering;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Physics;
using PFE.Systems.Particles;
using PFE.Systems.Particles.Adapters;
using PFE.Systems.Weapons;
using PFE.Sim.Units;
using PFE.Sim.State;
using PFE.Sim.Status;
using PFE.Core.Rng;
using PFE.Core;
using PFE.Core.Profiling;
// Unity 6000 declares `UnityEngine.EntityId`, so the unqualified name is ambiguous (CS0104) in every
// file that imports UnityEngine. The alias is the project's standard fix.
using EntityId = PFE.Core.Ids.EntityId;
using PFE.Core.Ids;
namespace PFE.Entities.Units
{
    /// <summary>
    /// Base unit controller with custom physics.
    /// Replaces Unit.as from ActionScript - handles movement, collision, and physics.
    ///
    /// Key differences from AS3:
    /// - Uses Rigidbody2D in Kinematic mode for Unity collision integration
    /// - Vector2 instead of dx/dy variables
    /// - FixedDeltaTime instead of frame-based timing
    /// - Trigger-based collision instead of manual tile checking
    ///
    /// Original AS3 physics:
    /// - dx, dy for velocity
    /// - brake for friction
    /// - accel for acceleration
    /// - grav for gravity
    /// </summary>
    [RequireComponent(typeof(Rigidbody2D))]
    public class UnitController : MonoBehaviour, IDamageable, PFE.Core.ISimTickable, IEffectReceiver, IBloodSpraySource, IEffectVisualSink, PFE.Sim.Units.ICorpseDissolveEffects, IContactRetaliator
    {
        [Header("Configuration")]
        [SerializeField]
        [LocalOnly(Note = "Content reference (UnitDefinition asset); interned id on the wire (В§10)")]
        protected UnitDefinition _stats;

        [Header("Debug")]
        [SerializeField]
        [LocalOnly(Note = "Debug/cosmetic; never replicated")]
        protected bool _showDebugInfo = false;

        // State
        /// <summary>
        /// Phase 3 (thread J): the live Sim unit record forwards through <see cref="SimData"/> into
        /// the controller's <see cref="PFE.Sim.Units.UnitWorld"/> slot вЂ” the SAME handle the
        /// stealth and corpse blocks live under (see <see cref="StealthData"/>): one controller,
        /// one slot, three domains in lockstep, acquired and released by the drive lifecycle.
        /// <c>_localSim</c> is the fallback copy for a loop with no world, initialised to the same
        /// <see cref="SimUnitState.Default"/> a fresh slot starts at, so the two storage paths are
        /// indistinguishable through the public surface.
        /// </summary>
        [LocalOnly(Note = "Fallback copy of the unit record when the loop carries no UnitWorld")]
        private SimUnitState _localSim = SimUnitState.Default;

        /// <summary>
        /// The read/write view of this unit's <see cref="SimUnitState"/> вЂ” the unit-domain twin of
        /// <see cref="StealthData"/> and <see cref="CorpseData"/>: the world's slot (under the
        /// shared controller handle) when a world is pushed, the fallback copy otherwise. The
        /// seven motion/gait members below are forwarding properties onto it; capture/restore and
        /// the per-tick view sync route through it too.
        /// </summary>
        private ref SimUnitState SimData
        {
            get
            {
                UnitWorld world = StealthWorld;
                if (world == null)
                {
                    return ref _localSim;
                }

                EnsureStealthSlot(world);
                return ref world.AccessUnit(_stealthHandle);
            }
        }

        /// <summary>Read-only projection of the live record (snapshot capture / host comparison).</summary>
        public SimUnitState UnitState => SimData;

        /// <summary>
        /// The host-owned downed flag on this unit's record вЂ” AS3 <c>sost == 3</c>'s port.
        ///
        /// <para><b>Why a named property rather than exposing the record.</b> <see cref="SimData"/> is a
        /// <c>ref</c> return, so a subclass could already write any field through it; the reason this is
        /// spelled out is that <c>IsDown</c> is the one field a <i>subclass</i> (the player) owns the
        /// meaning of, and a reader should be able to find every writer by name. It rides the snapshot
        /// hash, so a write here is what makes the client draw a downed body.</para>
        /// </summary>
        protected bool IsDownedState
        {
            get => SimData.IsDown;
            set => SimData.IsDown = value;
        }

        /// <summary>The host-owned Debt byte on this unit's record вЂ” see
        /// <c>SimUnitState.DebtProgress</c>. Zero means "no debt".</summary>
        protected byte DebtProgressState
        {
            get => SimData.DebtProgress;
            set => SimData.DebtProgress = value;
        }

        /// <summary>
        /// Phase 3.3 (F-05 closure): the id of the <b>record</b> this view was built for, plus the
        /// lifetime it belongs to. Empty until <c>RoomUnitSpawner.Spawn</c> hands it over.
        ///
        /// <para><b>The controller does not register itself.</b> <see cref="PFE.Core.RuntimeEntityIdContext"/>
        /// is keyed on the record (<c>UnitInstance</c>) because <c>RefreshAll</c> destroys and rebuilds
        /// this component on every room entry вЂ” registering the component would collide with the record
        /// that already holds the id and trip <c>CollisionCount</c> on the first room entry. So this
        /// field is a <i>mirror</i> of the record's identity, stamped here for the code that only has a
        /// controller in hand: damage attribution, the snapshot projector and the debug overlay.</para>
        ///
        /// <para><b>Why a field and not a lookup.</b> <c>SimUnitState.EntityHash</c> is already the
        /// wire-side identity, and <see cref="UnitState"/> is what a projector reads. Keeping the pair in
        /// sync here means the projection never has to walk back from a component to a record вЂ” a walk
        /// that <c>RoomUnitSpawner</c>'s private <c>_spawned</c> map does not expose and that would have
        /// to be rebuilt per tick.</para>
        /// </summary>
        [LocalOnly(Note = "Mirror of the record's id + lifetime; the record and registry own the truth")]
        public EntityId EntityId { get; private set; }

        /// <summary>Whether a spawn path has stamped an id yet.</summary>
        public bool HasEntityId => EntityId.IsValid;

        /// <summary>
        /// The interned unit-definition id (<see cref="PFE.Sim.Content.ContentInternTable"/>) this view
        /// was built for. <c>Uninterned</c> (0) until <c>RoomUnitSpawner.Spawn</c> stamps it.
        /// </summary>
        [LocalOnly(Note = "Mirror of the record's interned definition id; the content table owns the mapping")]
        public ushort DefinitionId { get; private set; }

        /// <summary>
        /// Stamp the record's interned definition id onto this view and its live record. Called by the
        /// spawner, which is the only code that resolves the <c>UnitDefinition</c>.
        /// </summary>
        public void AssignDefinitionId(ushort definitionId)
        {
            DefinitionId = definitionId;
            SimData.DefinitionId = definitionId;
        }

        /// <summary>
        /// Project this unit's tick state into the wire record вЂ” the host-side half of unit
        /// replication, mirroring <c>Projectile.CaptureSimState</c>.
        ///
        /// <para><b>Most of the record is already live here.</b> <see cref="SimData"/> is the record
        /// <c>UnitController</c>'s own step mutates, so health, gait, status and pose need no
        /// translation. Only three things are stamped at capture time: the identity (owned by the
        /// record + registry, not by this component), the interned definition id, and the position.
        /// When an <see cref="IUnitAvatarViewSource"/> is installed (the multiplayer rig owners
        /// install one; a bare unit has none) the avatar extras вЂ” aim, weapon, animation state and
        /// frame вЂ” are stamped the same way.</para>
        ///
        /// <para><b>Position: <c>transform.localPosition</c> scaled by 100, which is exact for every
        /// unit <c>RoomUnitSpawner</c> builds.</b> The spawner parents the unit to the room root and
        /// sets <c>localPosition = PixelToUnity(unit.position)</c>, so the inverse recovers
        /// <c>unit.position</c>'s space вЂ” AS3 room-local pixels, the same space
        /// <c>SimRoomDelta</c> and <c>UnitInstance.position</c> use. <b>This is not yet verified for
        /// the player</b>, whose prefab is not parented to a room root; that is the first thing the
        /// next play-test should check, and <see cref="PFE.Systems.Replication.SimProjectileSnapshotProjector.ProjectedPlayerUnitCount"/>
        /// exists so it can be seen rather than guessed. The alternative вЂ” an origin-subtracting
        /// conversion that nobody has executed вЂ” would put a plausible-looking wrong number in a
        /// replicated field.</para>
        /// </summary>
        public SimUnitState CaptureSimState()
        {
            // The view-derived fields are stamped by the same sync the snapshot projector runs each
            // tick; capturing without syncing would hand any caller outside that pass (the
            // multiplayer adapter's body placement is the production one) a record whose position
            // is one sync stale.
            SyncUnitRecordForProjection();

            SimUnitState state = SimData;

            // Identity is re-asserted on the copy for the same reason ApplyUnitState re-asserts it
            // on the record: a hand-built or pre-id record must not report a blank identity while
            // the controller's mirrors say otherwise.
            state.EntityHash = EntityId.Hash;
            state.DefinitionId = DefinitionId;

            return state;
        }

        /// <summary>
        /// Stamps the view-derived fields into the live record вЂ” position from the transform, the
        /// avatar extras from the installed <see cref="IUnitAvatarViewSource"/> вЂ” plus the unit's
        /// room attribution into the world slot. Called once per tick by
        /// <c>UnitRecordSyncSystem</c> at <see cref="PFE.Core.SimTickOrder.ViewAligned"/>, before
        /// the snapshot projector reads the dense slot array: the projector itself never touches
        /// a view. The position mapping is exactly the one this class has always used
        /// (transform.localPosition Г— 100, exact for every unit RoomUnitSpawner builds; the
        /// unparented-player caveat is documented on <see cref="CaptureSimState"/>).
        /// </summary>
        public void SyncUnitRecordForProjection()
        {
            ref SimUnitState sim = ref SimData;

            // Host truth the client's HUD, target filters and death presentation read. Before v21
            // these fields were declared on the wire but never stamped by the projector, so a client
            // saw every NPC at the neutral faction with a zeroed health pair.
            sim.Faction = (int)Faction;
            if (_unitStats != null)
            {
                sim.Health = _unitStats.CurrentHp.Value;
                sim.MaxHealth = _unitStats.MaxHp.Value;
                sim.HasRuntimeHealth = true;
                sim.IsDead = !_unitStats.IsAlive;
                sim.RobotShieldHp = _unitStats.ShitHp;
            }

            byte robotFlags = SimUnitState.RobotFlagStamped;
            if (IsReprogrammed) robotFlags |= SimUnitState.RobotFlagReprogrammed;
            if (IsDetached) robotFlags |= SimUnitState.RobotFlagDetached;
            sim.RobotFlags = robotFlags;
            sim.RobotAux = 0;
            sim.RobotState = 0;
            sim.RobotAngle = 0;
            sim.RobotLamp = 0;
            sim.RobotEvents = 0;
            sim.RobotTransmitter = 0;

            IReplicatedUnitExtras extras = ReplicatedExtras;
            if (extras != null)
            {
                extras.StampReplicatedExtras(ref sim);
            }

            // Identity and definition are re-asserted on the LIVE record for the same reason
            // CaptureSimState re-asserts them on its copy вЂ” and this is the only per-tick writer, so
            // it is the only place that can repair a record whose slot appeared late.
            //
            // AssignEntityId writes into whichever record is live at that instant: the private
            // _localSim fallback when the unit does not yet know a world, the world slot when it
            // does. Nothing used to carry that hash across when the slot arrived afterwards, so a
            // unit could be correctly identified (HasEntityId true, `sync` and `noId` both healthy)
            // while its world slot still read hash 0. Play-test #10 measured exactly that:
            // `slots=16` вЂ” seven NPCs times controller-plus-motor slot, plus two players вЂ” beside
            // `id=2`, i.e. nine unit records in the world and not one NPC among them carrying its
            // identity. Writing it here makes the slot agree with the controller every tick, whatever
            // the order was.
            if (EntityId.IsValid)
            {
                sim.EntityHash = EntityId.Hash;
            }

            // Guarded exactly as ApplyUnitState guards it: Uninterned (0) means "this view has not
            // been told its definition yet", not "the definition is 0". Writing it unconditionally
            // would let a unit that received a good record from a peer вЂ” a client mirror, whose
            // ApplyUnitState wrote the host's definition id вЂ” have it wiped back to 0 on the very
            // next tick, which is the same class of two-answers-to-one-question bug the guard above
            // exists to prevent.
            if (DefinitionId != PFE.Sim.Content.ContentInternTable.Uninterned)
            {
                sim.DefinitionId = DefinitionId;
            }

            Vector2 roomLocalPixels = WorldCoordinates.UnityToPixel(transform.localPosition);
            sim.Px = roomLocalPixels.x;
            sim.Py = roomLocalPixels.y;

            // Visibility is a DECISION, not something a client can derive: a buried zombie hides its
            // animator and nothing else in the record says so. Left unreplicated, a client's copy
            // hides itself once, then the mirror stops its brain and nothing ever shows it again вЂ”
            // the reported "the ghoul did not draw on the client but took damage and died".
            sim.IsHidden = !_isVis;

            // The cloak's opacity rides the record for the same reason the hidden flag does вЂ” it is a
            // decision, not something a client can derive (a mirrored zebra's brain is stopped, so
            // nothing on that machine ever advances its fade). See SimUnitState.CloakAlpha for the
            // fail-open encoding: 0 means "not stamped", i.e. fully visible.
            sim.CloakAlpha = SimUnitState.EncodeCloakAlpha(_stealthAlpha);

            // Death and corpse dissolve are live-only host truth: neither the room record nor a
            // client can derive them. IsDead and IsDissolving drive the client's mirrored death and
            // dissolve, DissolveProgress lets a late joiner resume a half-burnt body, and
            // DissolveTip selects the same shader preset the host draws with. A replicated mirror
            // must keep the host's values instead of writing them back from its dormant corpse
            // store вЂ” the same "two answers to one question" guard the definition id above carries.
            if (!_replicatedMirror)
            {
                sim.IsDead = !IsAlive;
                bool dissolving = CorpseData.State == CorpseState.Dissolving;
                sim.IsDissolving = dissolving;
                sim.DissolveProgress = dissolving
                    ? Mathf.Clamp01(CorpseData.DissolveFrames / CorpseDamageMath.DissolveFrames)
                    : 0f;
                sim.DissolveTip = dissolving ? (byte)CorpseData.Tip : (byte)0;
            }

            IUnitAvatarViewSource avatar = _avatarViewSource;
            if (avatar != null)
            {
                sim.AimAngle = avatar.AimAngle;
                sim.WeaponIdHash = avatar.WeaponIdHash;
                sim.PoseId = avatar.AnimStateId;
                sim.PoseFrame = avatar.AnimFrame;

                // Facing rides the VISUAL truth, not the aim and not the raw record. The record's
                // FacingDirection is motor-less truth: the step's velocity rule (Unit.as control())
                // never runs for a motor-driven rig owner, so the field would freeze the avatar on
                // every client. Deriving it from the aim instead froze it the other way вЂ” the body
                // followed the mouse on clients while the local screen follows movement (the motor's
                // dx rule writes the root mirror every step), so a host walking left under a
                // right-side cursor turned on her own screen but not on the client's. The root's own
                // localScale.x IS the facing every body shape maintains (TilePhysicsController step
                // 8 for a motored rig, ApplyFacingToTransform for a motor-less one), on the local
                // player and on a simulated peer body alike вЂ” reading it back at capture replicates
                // exactly what the capturing machine sees.
                sim.FacingDirection = transform.localScale.x < 0f ? -1 : 1;
            }
            else
            {
                // A unit whose rig owner handed it no view source still has an animator вЂ” every NPC
                // does вЂ” and its animation state is the one avatar fact a mirrored enemy needs. Without
                // this fallback PoseId stays Unknown for every NPC, and a client's mirrored enemies
                // slide across the room in whatever pose they happened to be frozen in.
                //
                // Only the pose is taken here, not the facing. The facing above is read from the root
                // scale because a RIG owner maintains it; a motor-less unit maintains it from its own
                // record (ApplyFacingToTransform), so stamping it back from the scale would be a
                // round trip through the same field and could freeze a unit whose body does not use
                // the root scale for facing at all.
                if (_animatorForVisibility == null)
                {
                    _animatorForVisibility = GetComponentInChildren<UnitAnimator>(true);
                }
                if (_animatorForVisibility != null)
                {
                    sim.PoseId = PFE.Character.Animation.RemoteAnimStateIds.ToId(_animatorForVisibility.StateName);
                    sim.PoseFrame = (ushort)Mathf.Clamp(
                        _animatorForVisibility.CurrentFrame, 0, ushort.MaxValue);
                }
            }

            UnitWorld world = StealthWorld;
            if (world != null)
            {
                // Room attribution is part of the sync, not the record: the record itself stays
                // pure C#, and the projector matches this key against its active-room set. The
                // slot is ensured by the SimData access above, so the shared handle is valid here.
                RoomInstance room = Room;
                world.SetRoomKey(_stealthHandle,
                    room != null ? SimSnapshotProjectionRules.RoomKey(room.id) : 0UL);
            }
        }

        /// <summary>
        /// The rig owner's view-side source of the replicated avatar extras (aim / weapon / animation).
        /// Null on every unit whose rig has no animation or weapon vocabulary to report вЂ” a bare NPC,
        /// a fixture вЂ” and on those the record's avatar fields stay at their defaults, which the
        /// receiver reads as "aiming right, unarmed, state unknown".
        /// </summary>
        [LocalOnly(Note = "View seam to the rig's animation/weapon components; never replicated itself")]
        private IUnitAvatarViewSource _avatarViewSource;

        [LocalOnly(Note = "View seam to the robot/trap/boss replicated extras source; resolved lazily")]
        private IReplicatedUnitExtras _replicatedExtras;
        [LocalOnly(Note = "Derived cache; whether the extras lookup has run, never replicated")]
        private bool _replicatedExtrasResolved;

        private IReplicatedUnitExtras ReplicatedExtras
        {
            get
            {
                if (!_replicatedExtrasResolved)
                {
                    _replicatedExtrasResolved = true;
                    _replicatedExtras = GetComponentInChildren<IReplicatedUnitExtras>(true);
                }

                return _replicatedExtras;
            }
        }

        /// <summary>
        /// Whether this unit's definition vulnerability baseline has been seeded at least once. A
        /// mirrored unit spawned mid-session can reach <see cref="ApplyMirroredState"/> before (or
        /// without) the spawner's Initialize pass, and a neutral table would make its EMP/fire/cryo
        /// predictions disagree with the host.
        /// </summary>
        [LocalOnly(Note = "Derived seeding latch for the mirror path; never replicated")]
        private bool _vulnerabilityBaselineSeeded;

        /// <summary>Install (or clear, with null) the avatar view source <see cref="CaptureSimState"/>
        /// stamps from. Called once by the rig owner after the components it reads exist.</summary>
        public void SetAvatarViewSource(IUnitAvatarViewSource source)
        {
            _avatarViewSource = source;
        }

        /// <summary>
        /// Stamp the record's identity onto this view. Called by the spawner, after the record has been
        /// registered вЂ” never by the controller itself.
        /// </summary>
        public void AssignEntityId(EntityId id, EntityLifetime lifetime)
        {
            EntityId = id;

            if (!id.IsValid) return;

            SimData.EntityHash = id.Hash;
            SimData.Generation = lifetime.Generation;
            SimData.LifecycleSequence = lifetime.LifecycleSequence;
            SimData.ControllerSlot = EntityId.PlayerSlotOf(id.Hash);
        }

        /// <summary>Replace the live record (host correction / snapshot restore). The unit's existing
        /// step path re-projects it on the next tick: every motion/gait read now routes through
        /// <see cref="SimData"/>. <c>Px/Py</c> are still driven by the authored room instance, so this
        /// deliberately does not write <c>Transform</c> вЂ” that projection lands with Phase 2.</summary>
        public void ApplyUnitState(in SimUnitState state)
        {
            HostWriteGuard.CheckRestore();

            ref SimUnitState sim = ref SimData;
            sim = state;

            // Identity is not part of the state being restored. A snapshot from before this unit had an
            // id вЂ” or a hand-built <c>SimUnitState</c> in a fixture вЂ” carries EntityHash 0, and letting
            // that through would make the unit anonymous to the next projection while its EntityId
            // property still said otherwise: two answers to the same question, one of them stale.
            if (EntityId.IsValid) sim.EntityHash = EntityId.Hash;

            // Same argument for the interned definition id: content identity is not part of the state
            // being restored. A snapshot from a peer that has not stamped it yet вЂ” or a hand-built
            // record in a fixture вЂ” carries 0, and letting that through would make the unit look like
            // "definition 0" to the next projection instead of the definition it is.
            if (DefinitionId != PFE.Sim.Content.ContentInternTable.Uninterned)
            {
                sim.DefinitionId = DefinitionId;
            }
        }

        // в”Ђв”Ђ Client mirror: host-authoritative NPCs в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
        //
        // A client generates the same world from the same seed, so it spawns the same NPCs with the
        // same deterministic entity ids вЂ” and therefore also gets an EnemyBrain per NPC. Left alone
        // that brain runs a second, independent AI: both machines start from one state and then
        // disagree about positions, health, deaths and every loot roll that follows from them. The
        // mirror is the client's half of the fix: stop stepping this unit, and write the host's
        // record into it instead.

        /// <summary>
        /// Whether this unit's step and transform are driven by replicated host state rather than by
        /// its own physics/AI. False on the host, on a single-player game, and on a unit whose id has
        /// not been stamped yet.
        /// </summary>
        [LocalOnly(Note = "A client-side execution mode; never replicated")]
        public bool IsReplicatedMirror => _replicatedMirror;

        [LocalOnly(Note = "A client-side execution mode; never replicated")]
        private bool _replicatedMirror;

        /// <summary>
        /// Turn this unit into a mirror of the host's copy. Idempotent: the network layer calls it
        /// every time it sees a record for this hash, because the id stamp can land after the first
        /// snapshot and the transition must happen exactly once.
        ///
        /// <para><b>What this changes, and what it deliberately does not.</b> The step and the
        /// transform become host-owned (see <see cref="SimTick"/> and <see cref="FixedUpdate"/>),
        /// and <see cref="IsAuthoritativeForDeath"/> turns false so a mirrored death cannot award XP,
        /// drop loot or run an authored death script вЂ” the host already did all three, and doing them
        /// again on the client is exactly the double-loot class this project has already been bitten
        /// by. Everything else about the unit stays intact: its collider still exists (the player can
        /// still shoot it, and the host will agree), its animator still draws, and its record still
        /// feeds the projector, so a client that later becomes a host is not left with holes.</para>
        /// </summary>
        public void EnableReplicatedMirror()
        {
            _replicatedMirror = true;
        }

        /// <summary>
        /// Write one authoritative record into this unit вЂ” the client's half of unit replication.
        ///
        /// <para><b>Why the record alone is not enough.</b> <see cref="ApplyUnitState"/> deliberately
        /// does not write the transform (its own remarks say the projection "lands with Phase 2"),
        /// because on a host the step path is what owns the transform and a record write must not
        /// fight it. A mirror has no step path, so somebody has to write the position or the unit
        /// stands still while its record says it is running. The conversion is the exact inverse of
        /// <see cref="SyncUnitRecordForProjection"/>: <c>localPosition = PixelToUnity(Px, Py)</c>,
        /// which is correct because <c>RoomUnitSpawner</c> parents every unit to its room root.</para>
        ///
        /// <para><b>Why the write is NOT here.</b> The record arrives at snapshot rate and the unit is
        /// drawn at display rate, so a direct write makes every mirrored enemy step at 15 Hz.
        /// <c>PfeUnitMirror</c> owns the position instead: it snaps the first sample (nothing to ease
        /// from) and eases every later one across a render frame, through
        /// <c>PfeRemoteInterpolationRules</c> вЂ” the same rule the remote-player ghost uses. That file
        /// lives in Assembly-CSharp, which this assembly cannot reference, and that boundary is
        /// exactly why the buffer and the clock sit on the mirror rather than on the unit.</para>
        ///
        /// <para><b>Why the animator is driven by state id and not by frame.</b> The pose id is the
        /// agreed vocabulary (<c>RemoteAnimStateIds</c>) and the frame index is a per-clip cursor the
        /// host and the client advance on their own clocks. Replaying the host's frame would fight
        /// the client's own <c>AdvanceFrame</c>; setting the state and letting the local clock run is
        /// what makes a mirrored enemy walk instead of slide.</para>
        ///
        /// <para><b>Why health is written through <c>UnitStats</c> and not only into the record.</b>
        /// Every damage read on this machine вЂ” <c>IsAlive</c>, <c>CanBeHit</c>, the health bar, the
        /// corpse transition вЂ” goes through <c>UnitStats</c>. A record that said "dead" while
        /// <c>UnitStats</c> still said 100 HP would leave a mirrored enemy that the client's own
        /// projectiles pass straight through.</para>
        /// </summary>
        public void ApplyMirroredState(in SimUnitState state)
        {
            HostWriteGuard.CheckRestore();

            bool wasDead = SimData.IsDead;
            ApplyUnitState(state);

            // The position is deliberately NOT written here вЂ” PfeUnitMirror owns it so it can ease
            // between samples. See the remarks above.

            // Visibility comes from the host with everything else. A mirror's own brain is stopped,
            // so whatever it decided about visibility before the first record is frozen вЂ” and a
            // frozen "hidden" is an invisible enemy that can still be shot. Applied every record
            // rather than on a transition: SetVisible is idempotent and the record is the only
            // authority, so re-asserting cannot fight anything that still runs.
            SetVisible(!state.IsHidden);

            // вЂ¦and the cloak's opacity, for the same reason and on the same "the record is the only
            // authority" rule. A mirrored zebra's brain is stopped, so this is the ONLY writer of its
            // fade on this machine; without it a client draws every cloaked zebra solid.
            float replicatedAlpha = SimUnitState.DecodeCloakAlpha(state.CloakAlpha);
            SetStealthAlpha(replicatedAlpha);

            // The oracle's `invis` is sampled a tick before `alpha` reaches the same place, so the
            // mirror derives it from the alpha it was given rather than carrying a second byte. The
            // two agree at every value except the single tick `shine` spends at 15 on its way down
            // (see ZebraCloakMath.IsInvisible).
            SetCloaked(replicatedAlpha < PFE.Entities.Enemies.Archetypes.ZebraCloakMath.CloakAlphaThreshold);

            if (state.FacingDirection != 0)
            {
                float sign = state.FacingDirection < 0 ? -1f : 1f;
                Vector3 scale = transform.localScale;
                if ((scale.x < 0f ? -1f : 1f) != sign)
                {
                    transform.localScale = new Vector3(Mathf.Abs(scale.x) * sign, scale.y, scale.z);
                }
            }

            // Cached on the same field ApplyVisualVisibility uses, so a mirrored unit that is also
            // hidden by an NPC script does not pay a second GetComponentInChildren per snapshot.
            if (_animatorForVisibility == null)
            {
                _animatorForVisibility = GetComponentInChildren<UnitAnimator>(true);
            }
            if (_animatorForVisibility != null)
            {
                string stateName = PFE.Character.Animation.RemoteAnimStateIds.ToName(state.PoseId);
                if (!string.IsNullOrEmpty(stateName)) _animatorForVisibility.SetState(stateName);
            }

            ApplyMirroredVitals(state);
            EnsureMirroredDefinitionSeeds();

            // v21 robot block: faction/reprogrammed/detached are generic game truth; the extras
            // component owns the kind-specific visuals and mode state.
            if ((state.RobotFlags & SimUnitState.RobotFlagStamped) != 0)
            {
                int factionValue = state.Faction;
                if (factionValue >= 0 && factionValue <= 100)
                {
                    _instanceFaction = (FactionType)factionValue;
                }

                IsReprogrammed = (state.RobotFlags & SimUnitState.RobotFlagReprogrammed) != 0;
                if ((state.RobotFlags & SimUnitState.RobotFlagDetached) != 0)
                {
                    SetDetached();
                }
            }

            IReplicatedUnitExtras extras = ReplicatedExtras;
            if (extras != null)
            {
                extras.ApplyReplicatedExtras(in state);
                if (state.IsDead && !wasDead)
                {
                    extras.ApplyMirroredDeath();
                }
            }

            // The host's corpse dissolve, drawn on this machine without touching the authoritative
            // corpse state machine (the mirrored body never starts a dissolve of its own).
            ApplyMirroredDissolve(state);
        }

        /// <summary>
        /// Seed the definition's non-living flag and vulnerability baseline on a mirrored unit that
        /// may never have run the spawner's Initialize pass (a host-spawned replica). Once seeded,
        /// never overwritten вЂ” Boss Ultra's live EMP override lives on the same baseline.
        /// </summary>
        private void EnsureMirroredDefinitionSeeds()
        {
            if (_stats == null || _unitStats == null) return;

            _unitStats.isNonLiving = _stats.isNonLiving;
            if (_vulnerabilityBaselineSeeded) return;

            _vulnerabilityBaselineSeeded = true;
            if (_stats.fraction == FactionType.Player) return;

            _unitStats.SetVulnerabilityBaseline(_stats.vulnerabilities);
        }

        /// <summary>
        /// Mirror only the host's health numbers into this unit. Split out of
        /// <see cref="ApplyMirroredState"/> because the two callers need different halves: a mirrored
        /// NPC takes the whole record, while the LOCAL player takes only the vitals вЂ” its position is
        /// predicted and corrected (<c>SimPlayerReconcileRules</c>), not overwritten, and its animator
        /// belongs to its own rig.
        ///
        /// <para><b>Why health is written through <c>UnitStats</c> rather than into the record.</b>
        /// Every damage read on this machine вЂ” <c>IsAlive</c>, <c>CanBeHit</c>, the health bar, the
        /// corpse transition вЂ” goes through <c>UnitStats</c>. A record that said "dead" while
        /// <c>UnitStats</c> still said 100 HP would leave a unit the local projectiles pass straight
        /// through.</para>
        /// </summary>
        public void ApplyMirroredVitals(in SimUnitState state)
        {
            // The co-op downed flag and Debt ride the same record to the client; mirror them BEFORE
            // the runtime-health guard so a state that never stamped health still carries the
            // status, and so the local player's own downed prompt agrees with host truth.
            SimData.IsDown = state.IsDown;
            SimData.DebtProgress = state.DebtProgress;

            if (_unitStats != null && state.RobotShieldHp >= 0f)
            {
                _unitStats.ShitHp = state.RobotShieldHp;
            }

            if (_unitStats == null || !state.HasRuntimeHealth) return;

            if (_unitStats.MaxHp.Value != state.MaxHealth) _unitStats.MaxHp.Value = state.MaxHealth;
            if (_unitStats.CurrentHp.Value != state.Health) _unitStats.CurrentHp.Value = state.Health;
        }

        [Authoritative(Note = "Motor-less unit velocity; host-owned Sim truth (F-02)")]
        protected Vector2 _velocity
        {
            get => new Vector2(SimData.Vx, SimData.Vy);
            set { SimData.Vx = value.x; SimData.Vy = value.y; }
        }
        [Authoritative(Note = "Motor-less unit groundedness; host-owned Sim truth (F-02)")]
        protected bool _isGrounded { get => SimData.IsGrounded; set => SimData.IsGrounded = value; }

        /// <summary>
        /// AS3 <c>Unit.throu</c> (<c>Unit.as:296</c>) вЂ” "ignore one-way surfaces when asking what I am
        /// standing on".
        ///
        /// <para><b>A level, not a pulse, and that is the difference from the motor's player-side
        /// verb.</b> The oracle recomputes <c>throu</c> every frame (<c>UnitZombie.as:857-864</c>,
        /// <c>UnitPlayer.as:2640</c>) and the zombie's condition is <i>sustained</i> вЂ” it holds for as long
        /// as the target stays below. A pulse would drop the zombie once and re-ground it on the next
        /// tick, which reads as "the catwalk flickers".</para>
        ///
        /// <para><b>It is cleared by the writer, not by this class.</b> The owning brain asserts it every
        /// tick it runs, so a brain that stops ticking (a corpse, a buried ambusher) leaves the last value
        /// in place вЂ” which is harmless here because a corpse does not move and a buried unit is not
        /// standing on anything. A self-clearing timer would be a second rule about when the flag expires
        /// and would not be the oracle's.</para>
        /// </summary>
        [Authoritative(Note = "AS3 throu; host-owned Sim truth (F-02)")]
        protected bool _dropThroughPlatforms { get => SimData.DropThroughPlatforms; set => SimData.DropThroughPlatforms = value; }

        // 1 = Right, -1 = Left. The default now lives in the SimUnitState.Default initialiser.
        [Authoritative(Note = "AS3 storona; host-owned Sim truth (F-02)")]
        protected int _facingDirection { get => SimData.FacingDirection; set => SimData.FacingDirection = value; }

        /// <summary>
        /// AS3 <c>Unit.shX1</c>/<c>shX2</c> вЂ” how much of this unit's body width hangs past the edge of
        /// whatever it is standing on, per side. Negative means that side is fully supported; above
        /// <c>0.5</c> means more than half the body is over the edge. Written by
        /// <see cref="ResolveGroundState"/>; see <see cref="PFE.Entities.Units.UnitOverhangMath"/> for
        /// the oracle's four writers, the formula, and why the "no support" value is <c>1</c> and not a
        /// sentinel.
        ///
        /// <para><b>Both start at "no support", which is the safe reading for every early return.</b>
        /// AS3 writes <c>shX1 = shX2 = 1</c> at the start of each descending pass
        /// (<c>Unit.as:2251</c>), so a unit with no room, no collider or no query would carry the same
        /// value the oracle's first write produces вЂ” rather than a stale fraction from a platform it
        /// left ten ticks ago.</para>
        /// </summary>
        [Authoritative(Note = "AS3 shX1; host-owned Sim truth (F-02)")]
        protected float _overhangLeft { get => SimData.OverhangLeft; set => SimData.OverhangLeft = value; }

        /// <inheritdoc cref="_overhangLeft"/>
        [Authoritative(Note = "AS3 shX2; host-owned Sim truth (F-02)")]
        protected float _overhangRight { get => SimData.OverhangRight; set => SimData.OverhangRight = value; }


        // Components
        [LocalOnly(Note = "Wiring reference; Unity component, never replicated")]
        protected Rigidbody2D _rb;
        [LocalOnly(Note = "Wiring reference; Unity component, never replicated")]
        protected Collider2D _collider;
        [LocalOnly(Note = "Wiring reference; Unity component, never replicated")]
        private TilePhysicsController _cachedTilePhysics;
        [LocalOnly(Note = "Derived cache of _cachedTilePhysics != null; never replicated")]
        private bool _hasTilePhysics;

        /// <summary>
        /// The child <c>SpriteRenderer</c> the spawner drew this unit's body into, or <c>null</c> when
        /// nothing handed one over.
        ///
        /// <para><b>Why a seam rather than a <c>GetComponentInChildren</c>.</b> The sprite lives on a
        /// <i>child</i> of the unit вЂ” deliberately, because the unit's own transform must stay on the
        /// feet while the sprite is drawn 10 px below them (<c>RoomUnitSpawner.Spawn</c> documents the
        /// measurement). A component search would therefore find the <i>first</i> renderer under the
        /// unit, which is right today and silently wrong the moment a unit grows a second one (a held
        /// weapon, a shield dome, a muzzle flare). The spawner already holds the exact renderer it
        /// built, so it hands that one over вЂ” the same shape as <see cref="SetTileQuery"/> and
        /// <see cref="SetDamageSystem"/>, and for the same reason: <c>AddComponent</c> never goes
        /// through VContainer, so the owner is the only possible handover.</para>
        ///
        /// <para>Null is legal. A bare test spawn has no renderer, and a unit that never hides itself
        /// never reads this field.</para>
        /// </summary>
        [LocalOnly(Note = "View reference; the body sprite, never replicated")]
        protected SpriteRenderer _visualRenderer;

        [LocalOnly(Note = "View/cosmetic hero sprite scale; never replicated")]
        private float _heroVisualScale = 1f;

        [LocalOnly(Note = "View/cosmetic hero colour tint; never replicated")]
        private Color _heroTint = Color.white;

        [LocalOnly(Note = "View/cosmetic hero tint-applied latch; never replicated")]
        private bool _heroTintSet;

        /// <summary>
        /// Whether this unit's body is currently drawn вЂ” AS3 <c>Unit.isVis</c> (<c>Unit.as:188</c>).
        ///
        /// <para><b>Kept separate from the renderer's <c>enabled</c> flag on purpose.</b> The oracle's
        /// <c>isVis</c> is read back by behaviour (<c>UnitNPC.addVisual</c> recomputes it from
        /// <c>targNPC.hidden</c>; <c>UnitNPC.command("show")</c> sets it), and a hidden NPC is still
        /// targetable-but-ignored rather than absent. Deriving it from Unity would make a unit with no
        /// renderer read as permanently invisible, which is the opposite of true for a headless
        /// fixture.</para>
        /// </summary>
        [Authoritative(Note = "AS3 isVis, read back by behaviour; host-owned Sim truth (F-02)")]
        protected bool _isVis = true;

        /// <summary>
        /// The drawn opacity of this unit's body, 0..1 вЂ” AS3 <c>UnitZebra</c>'s <c>vis.alpha</c>
        /// (<c>UnitZebra.as:76-87</c>). 1 for every unit except a cloaked zebra.
        /// </summary>
        /// <remarks>
        /// <para><b>Why this is not <see cref="_isVis"/>.</b> The oracle has two independent answers for
        /// a zebra: <c>vis.alpha</c> is a continuous opacity, and <c>isVis</c> is
        /// <c>alpha &gt; 0.5</c> вЂ” a <i>derived</i> boolean that behaviour reads (targeting, the cursor).
        /// A cloaked zebra is <i>drawn</i> (faintly) while being neither targetable nor selectable, so
        /// folding the two into one flag would either make it invisible-but-targetable or hide the
        /// sprite entirely instead of fading it. <c>SetVisible(false)</c> keeps its own meaning вЂ”
        /// "do not draw this at all" вЂ” and the two compose: a hidden unit is hidden whatever its
        /// alpha.</para>
        ///
        /// <para><b>Not a tint.</b> The corpse dissolve writes the same <c>SpriteRenderer.color</c>, but
        /// it is not multiplied by this value: <see cref="OnDeath"/> resets the cloak to 1 and
        /// <see cref="ApplyDissolveFrame"/> uses full alpha, so a body that dies while cloaked still
        /// shows its death and dissolve as the oracle's <c>sost &gt; 1 в†’ shine = 100</c> makes it
        /// opaque.</para>
        /// </remarks>
        [LocalOnly(Note = "View/cosmetic opacity; replicated separately as SimUnitState.CloakAlpha")]
        protected float _stealthAlpha = 1f;

        [LocalOnly(Note = "View/cosmetic; whether the stealth fade wrote a sub-1 alpha onto the renderer")]
        private bool _stealthAlphaApplied;

        /// <summary>
        /// AS3 <c>UnitZebra.invis</c> вЂ” <c>shine &lt; 15</c>, the flag other units' targeting refuses
        /// (<c>Sats.as:464</c>, <c>UnitPet.as:387</c>, <c>UnitTurret.as:549</c>,
        /// <c>UnitNPC.as:449</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Deliberately not derived from <see cref="_stealthAlpha"/>.</b> The oracle samples
        /// <c>shine</c> in <c>control()</c> and <c>alpha</c> in <c>animate()</c>, one ramp tick apart,
        /// so deriving one from the other would shift the window by a tick. The host owns this flag;
        /// a mirror derives it from the replicated alpha, which is the same number the host's alpha
        /// reached (see <see cref="Sim.State.SimUnitState.CloakAlpha"/>).</para>
        /// </remarks>
        [LocalOnly(Note = "AS3 invis; host decides, mirror derives from the replicated CloakAlpha")]
        protected bool _isCloaked;

        /// <summary>
        /// The animator that actually owns the sprite write, resolved lazily by
        /// <see cref="ApplyVisualVisibility"/>.
        ///
        /// <para><b>Why the controller needs it at all.</b> <see cref="UnitAnimator.Draw"/> is the only
        /// writer of <c>renderer.enabled</c> and it re-derives that flag from its own <c>_visible</c>
        /// every animation frame, so a hide that stops at <c>renderer.enabled</c> is undone on the next
        /// frame вЂ” the failure <c>UnitAnimator._visible</c>'s own remarks warn about. The spawner hands
        /// every unit its renderer at spawn, but the renderer alone cannot carry a hide: it has to
        /// reach the animator's own flag or the next <c>Draw</c> undoes it. That is why the alicorn's
        /// <c>tr1</c> cloak was invisible in the log sense before this seam existed вЂ” it hid a sprite
        /// nobody was told about.</para>
        /// </summary>
        [LocalOnly(Note = "View reference; resolved for the visibility write, never replicated")]
        UnitAnimator _animatorForVisibility;

        // в”Ђв”Ђ Which clock owns this unit's step в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
        //
        // Exactly ONE driver may own a unit's step, and _hasTilePhysics decides which one:
        //
        //   motor-driven  (a TilePhysicsController is present) -> the MOTOR's SimTick, at
        //                   SimTickOrder.PlayerMotor. This class contributes nothing.
        //   motor-less    (no TilePhysicsController)           -> this class, either from
        //                   SimTick at SimTickOrder.UnitsAndAi or from FixedUpdate.
        //
        // Two drivers running at once is the classic double-step bug, so both entry points read
        // the SAME predicate rather than each keeping its own copy of the rule.
        [LocalOnly(Note = "Wiring reference; injected via AttachSimulation, never replicated")]
        private PFE.Core.SimClock _simClock;
        [LocalOnly(Note = "Wiring reference; injected via AttachSimulation, never replicated")]
        private PFE.Core.SimLoop _simLoop;
        [LocalOnly(Note = "Derived cache; whether AttachSimulation ran, never replicated")]
        private bool _simAttached;

        /// <summary>
        /// Protected access to the simulation loop for subclasses (e.g. enemy controllers).
        /// </summary>
        protected PFE.Core.SimLoop SimLoop => _simLoop;

        /// <summary>
        /// Protected access to the simulation clock for subclasses.
        /// </summary>
        protected PFE.Core.SimClock SimClock => _simClock;

        /// <summary>
        /// True when <c>SimLoop</c> owns this unit's step and <see cref="FixedUpdate"/> must stand
        /// down. Mirrors <c>TilePhysicsController.SimDriven</c>; see the block comment above.
        /// </summary>
        protected bool SimDriven => _simAttached && _simClock != null;

        /// <summary>
        /// Wall-clock seconds covered by one step of this unit.
        ///
        /// <para><b>The only thing the driver changes about the maths.</b> Every rate in the
        /// motor-less step is already per <i>second</i> вЂ” <c>UnitFallPhysics</c> takes a
        /// <c>deltaTime</c> and <see cref="Move"/> multiplies velocity by one вЂ” so unlike the motor
        /// (whose AS3 constants are per 30 Hz frame) there is no frame scaling to apply here, only a
        /// different <c>dt</c>. Legacy is <c>Time.fixedDeltaTime</c>, i.e. exactly the value the
        /// expression used before this migration, so the legacy path is unchanged by construction.</para>
        ///
        /// <para>Reuses <see cref="PFE.Systems.Physics.TilePhysicsStepMath.StepSeconds"/> rather than
        /// writing the ternary again: the motor already asks the same question, and two copies of
        /// "which dt is this step" is how the two paths would silently start disagreeing.</para>
        /// </summary>
        protected float StepSeconds => PFE.Systems.Physics.TilePhysicsStepMath.StepSeconds(
            SimDriven,
            UnityEngine.Time.fixedDeltaTime,
            _simClock != null ? _simClock.SimDt : 0f);

        /// <summary>
        /// The room's tile query вЂ” AS3's <c>loc</c>, and the authority for <see cref="_isGrounded"/>.
        /// Assigned by the spawner (<c>RoomUnitSpawner</c>), which is the layer that knows the room.
        /// Null for a unit built without one (a bare test spawn), in which case the collision callbacks
        /// below remain the only source of groundedness.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; AS3 loc, assigned by spawner, never replicated")]
        protected ITileQueryService _tileQuery;

        /// <summary>
        /// The room's prop physics layer вЂ” AS3's <c>loc.objs</c>, the list <c>Unit.checkShelf</c>
        /// iterates (<c>Unit.as:2717</c>). Assigned by the spawner alongside
        /// <see cref="SetTileQuery"/>, and null for a unit with no room.
        ///
        /// <para><b>Why a unit needs the props at all.</b> Groundedness is a tile question for flat
        /// ground, but a crate is not a tile: it is an <c>ObjectInstance</c> in a separate list that the
        /// tile query cannot see. Without this, a unit standing on a crate is ungrounded, gravity
        /// applies, and it sinks through the crate вЂ” the same failure shape as the floor bug
        /// <see cref="UnitGroundProbe"/> fixed, one layer out.</para>
        /// </summary>
        [LocalOnly(Note = "Wiring reference; AS3 loc.objs, assigned by spawner, never replicated")]
        protected RoomObjectPhysicsLayer _objectPhysicsLayer;

        /// <summary>
        /// The prop this unit is standing on, and the room-local pixel height of its top edge вЂ” the
        /// resolved answer from <see cref="ResolveGroundState"/>. Null when the unit is on a tile, in
        /// the air, or has no room.
        /// </summary>
        [Authoritative(Note = "AS3 stayOsn support prop; host-owned Sim truth (F-02)")]
        protected ObjectInstance _groundProp;
        [Authoritative(Note = "Support surface height; host-owned Sim truth (F-02)")]
        protected float? _groundPropSurfaceRoomLocalY;

        /// <summary>
        /// How far that prop moved last tick, in room-local pixels вЂ” AS3's <c>osndx</c>/<c>osndy</c>
        /// (<c>Unit.as:248</c>, <c>:250</c>), read from the support's <c>cdx</c>/<c>cdy</c>
        /// (<c>:2022-2023</c>) and added to the unit's motion so a unit riding a moving crate moves
        /// with it. Zero when there is no prop, or when the support moved further than
        /// <see cref="UnitCheckShelfMath.SupportFollowMaxDeltaPixels"/> in one tick (the oracle's
        /// detach, <c>:2016</c>).
        /// </summary>
        [Authoritative(Note = "AS3 osndx/osndy carry; host-owned Sim truth (F-02)")]
        protected Vector2 _groundPropCarryPixels
        {
            get => new Vector2(SimData.SupportCarryX, SimData.SupportCarryY);
            set { SimData.SupportCarryX = value.x; SimData.SupportCarryY = value.y; }
        }

        /// <summary>
        /// Colliders currently providing upward support, keyed by the <i>other</i> collider. Only used
        /// on the callback fallback path вЂ” see <see cref="OnCollisionExit2D"/> for why a set rather than
        /// a bool.
        /// </summary>
        [LocalOnly(Note = "Derived cache; collision-callback fallback accumulator, never replicated")]
        readonly HashSet<Collider2D> _supportingColliders = new HashSet<Collider2D>();

        // Stats (optional - subclasses like PlayerController will provide their own)
        [Authoritative(Note = "Mutable stats object (hp/vulnerabilities); host-owned Sim truth (F-02)")]
        protected UnitStats _unitStats;

        /// <summary>
        /// AS3 <c>Unit.lootIsDrop</c> (<c>Unit.as:4381-4383</c>) вЂ” the once-only guard on the death drop.
        ///
        /// <para>It is not decoration. <see cref="OnDeath"/> is reachable more than once for one unit:
        /// AS3 reaches its own drop block from the death handler, and a resurrected zombie
        /// (<c>UnitZombie</c>) or a re-entered death branch would otherwise roll the table twice and
        /// double the loot. AS3 gates on this flag and so does the port.</para>
        /// </summary>
        [Authoritative(Note = "AS3 lootIsDrop once-only guard; host-owned Sim truth (F-02)")]
        protected bool _lootDropped;

        /// <summary>
        /// Whether <see cref="OnDeath"/> has already run for the death this unit is currently in.
        ///
        /// <para>AS3 reaches <c>die()</c> more than once per death вЂ” every hit on a corpse re-enters it
        /// (<c>Unit.as:3713-3745</c>) вЂ” and guards the re-entry's <i>effects</i> individually
        /// (<c>lootIsDrop</c> for the drop, <c>sost == 1</c> for the death rattle). The port has one
        /// reaction (<see cref="OnDeath"/>) covering loot <i>and</i> XP, and only the loot half was
        /// guarded, so this flag is the missing half. See <see cref="RaiseDeath"/>.</para>
        /// </summary>
        [Authoritative(Note = "Once-only death reaction guard; host-owned Sim truth (F-02)")]
        protected bool _deathRaised;

        /// <summary>
        /// Whether this unit leaves loot when it dies. <c>true</c> for every unit in the world; the
        /// player overrides it to <c>false</c>.
        ///
        /// <para><b>Why it is a seam and not a special case inside <see cref="DropLootOnDeath"/>.</b> The
        /// player is a <see cref="UnitController"/> and its <c>OnDeath</c> calls <c>base</c>, so without
        /// this the player's own death would run the drop path: its id (<c>littlepip</c>) names no table,
        /// so it would roll nothing and log an "unmatched key" warning on every death вЂ” noise that reads
        /// like a content bug. AS3 never reaches here either: <c>UnitPlayer</c> does not drop loot, and a
        /// table keyed <c>littlepip</c> does not exist.</para>
        /// </summary>
        protected virtual bool DropsLootOnDeath => true;

        /// <summary>
        /// Runtime override of AS3 <c>Unit.trup</c> вЂ” <c>false</c> means "this death is destroyed
        /// outright", i.e. <c>expl(); exterminate()</c> rather than a body (<c>Unit.as:4333-4368</c>).
        ///
        /// <para><b>Why the row is not enough.</b> <c>trup</c> is a per-<i>instance</i> field in the
        /// oracle, and <c>Location.waveSpawn</c> writes it on every wave body:
        /// <c>_loc5_.trup = false;</c> (<c>Location.as:3019</c>). Every prob wave therefore leaves no
        /// corpse, while the same raider placed in a room keeps its body. The port read
        /// <see cref="UnitDefinition.leavesCorpse"/> only, so a wave's raiders died like authored ones
        /// вЂ” bodies, death animation and a second target for the player's fire. This flag is the
        /// per-spawn half; <see cref="LeavesCorpse"/> is the AND of the two.</para>
        /// </summary>
        [Authoritative(Note = "AS3 Unit.trup runtime override (waveSpawn); host-owned Sim truth (F-02)")]
        bool _runtimeNoCorpse;

        /// <summary>
        /// AS3 <c>Unit.trup</c> after both writers вЂ” the row's
        /// <see cref="UnitDefinition.leavesCorpse"/> and a runtime clear
        /// (<see cref="SetRuntimeNoCorpse"/>). Absent definition means a body, which is the oracle's own
        /// field default (<c>Unit.as:422</c>).
        /// </summary>
        public bool LeavesCorpse => _stats == null || (_stats.leavesCorpse && !_runtimeNoCorpse);

        /// <summary>
        /// <c>_loc5_.trup = false;</c> (<c>Location.as:3019</c>) вЂ” clear this instance's corpse.
        /// Called by the spawn layer for prob-wave bodies; takes effect on the next death because every
        /// reader goes through <see cref="LeavesCorpse"/>.
        /// </summary>
        public void SetRuntimeNoCorpse(bool noCorpse)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            _runtimeNoCorpse = noCorpse;
        }

        /// <summary>
        /// AS3 <c>Unit.hero</c> вЂ” the boss tier, read off the <b>placement</b> (<c>Unit.as:645</c>,
        /// <c>this.hero = param3.@hero</c>). <c>0</c> = an ordinary unit.
        ///
        /// <para>No <c>&lt;unit&gt;</c> row in <c>AllData.as</c> authors <c>hero</c> вЂ” the rows author a
        /// <i>name-list key</i> under the same attribute name (see <see cref="EliteNameKey"/>), which is
        /// a different fact. The tier is a per-placement one, which is why it arrives through
        /// <see cref="ApplyPlacement"/> and not through the definition: 41 placements across 33 room
        /// assets under <c>Resources/Rooms</c> author it (24 Г— <c>hero="1"</c>, 6 Г— <c>"2"</c>,
        /// 6 Г— <c>"3"</c>, 5 Г— <c>"4"</c>).</para>
        /// </summary>
        [Authoritative(Note = "AS3 hero placement tier; host-owned Sim truth (F-02)")]
        protected int _heroTier;

        // в”Ђв”Ђ The elite ("starred") block в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
        //
        // AS3 Unit.setHero() (Unit.as:1625-1672) runs once, from Location.createUnit, right after the
        // unit is constructed and before it is placed (Location.as:1203-1204). Everything it writes is a
        // PER-INSTANCE number: hp, dam, currentWeapon.damage, observ, walkSpeed/sitSpeed/runSpeed and
        // the vulnerability table. The port cannot write any of those back onto UnitDefinition вЂ” the
        // asset is shared by every unit of that id вЂ” so each one gets an instance field here and the
        // readers that used to read the definition straight now go through a property. That is the same
        // split UnitController.SkinResistance documents for `skin`.

        /// <summary>AS3 <c>this.dam *= вЂ¦</c> вЂ” scales <see cref="MeleeDamage"/> only.</summary>
        [Authoritative(Note = "AS3 dam *=; host-owned Sim truth (F-02)")]
        private float _eliteDamageMultiplier = 1f;

        /// <summary>AS3 <c>this.observ += 8</c> вЂ” a flat add on top of the row's <c>observ</c>.</summary>
        [Authoritative(Note = "AS3 observ += 8; host-owned Sim truth (F-02)")]
        private float _eliteObservationBonus;

        /// <summary>AS3 <c>this.xp *= 5</c> вЂ” a multiplier rather than a rewritten reward, so the
        /// definition's authored XP stays the single source for the base value.</summary>
        [Authoritative(Note = "AS3 xp *= 5; host-owned Sim truth (F-02)")]
        private float _eliteXpMultiplier = 1f;

        /// <summary>
        /// The generated (or authored) name, or <c>null</c> for a unit that has none вЂ” AS3 <c>nazv</c>.
        ///
        /// <para><c>null</c> and <c>""</c> are different states here, which is why this is not defaulted:
        /// <c>setHero</c> only overwrites <c>nazv</c> when <c>getName()</c> returned something
        /// (<c>Unit.as:1640-1645</c>), and an exhausted name list is exactly the case that returns
        /// nothing. A unit whose species list has run out keeps its species name and still gets the
        /// star and the stats.</para>
        /// </summary>
        [Authoritative(Note = "AS3 nazv; host-owned Sim truth (F-02)")]
        private string _eliteName;

        /// <summary>
        /// True once <see cref="ApplyEliteTier"/> has actually promoted this unit вЂ” i.e. the placement
        /// said <c>hero &gt; 0</c> <b>and</b> the unit's row can carry a hero at all (AS3's
        /// <c>if(!this.mHero) return;</c>). The nameplate keys off this, not off
        /// <see cref="HeroTier"/>, so a <c>hero="1"</c> placement on a row the oracle refuses to promote
        /// does not get a star the original would not have drawn.
        /// </summary>
        [Authoritative(Note = "Promoted-to-starred flag; host-owned Sim truth (F-02)")]
        private bool _isElite;

        /// <summary>
        /// AS3 <c>Unit.hero</c> вЂ” the boss tier this unit was placed with (<c>Unit.as:645</c>), or
        /// <c>0</c> for an ordinary unit. Read by the death drop's essence gate
        /// (<see cref="UnitDeathDrop.ShouldDropEssence"/>) and by the nameplate.
        /// </summary>
        public int HeroTier => _heroTier;

        /// <summary>
        /// True when this unit was actually promoted вЂ” see <see cref="_isElite"/>. Drives the gold star
        /// and the name label, and nothing in the damage path.
        /// </summary>
        public bool IsElite => _isElite;

        /// <summary>
        /// The unit's display name for a starred enemy, or <c>null</c> when it has none.
        /// <see cref="DisplayNameOrSpecies"/> is the fallback-aware reader.
        /// </summary>
        public string EliteName => _eliteName;

        /// <summary>
        /// The name to print over this unit вЂ” the elite name when there is one, otherwise
        /// <c>Res.txt("u", mid)</c> for the unit's id (<c>Unit.as:997-1000</c>).
        /// </summary>
        public string DisplayNameOrSpecies
        {
            get
            {
                if (!string.IsNullOrEmpty(_eliteName)) return _eliteName;
                if (_stats == null) return name;
                if (string.IsNullOrEmpty(_stats.id)) return name;

                // `UnitDron.as:76` вЂ” `if(this.tr == 100) nazv = "";`. The mega drone has no name, so
                // the SATS label/nameplate prints nothing rather than the missing-key marker
                // (`*unit_dront`) the localisation lookup would otherwise return.
                if (DroneRules.HidesUnitName(_stats.id)) return string.Empty;

                return ResolveUnitName(
                    PFE.UI.Common.PfeTextTableProvider.Shared,
                    _stats.id,
                    fallbackToKeyOnMiss: false);
            }
        }

        /// <summary>
        /// This unit's melee/contact damage вЂ” AS3 <c>Unit.dam</c>, i.e. the row's <c>&lt;comb damage&gt;</c>
        /// after <c>setHero</c>'s multiplier.
        ///
        /// <para><b>Why a property and not the definition field.</b> Three readers used to write
        /// <c>Definition.damage</c> inline (<c>UnitController</c>'s contact path, <c>ArmedShooterBrain</c>
        /// and <c>AlicornBrain</c>). A hero's <c>Г—1.8</c> has to reach all three, and the definition is a
        /// shared asset вЂ” multiplying it would promote every raider in the game the moment one was
        /// starred.</para>
        /// </summary>
        public float MeleeDamage =>
            (_stats != null ? _stats.damage : 0f) * _eliteDamageMultiplier;

        /// <summary>
        /// AS3 <c>this.dam *= multiplier</c> вЂ” scales <see cref="MeleeDamage"/> for this instance only.
        ///
        /// <para><b>The second writer of <see cref="_eliteDamageMultiplier"/>, and it multiplies for the
        /// same reason the elite path does.</b> AS3 has two independent call sites that reach
        /// <c>this.dam</c>: <c>setHero</c>'s <c>Г—1.8</c> (<c>Unit.as:1652-1655</c>) and
        /// <c>UnitBossNecr.spawn()</c>'s <c>summonAtkMult</c> (<c>:669</c>). They compose, so this
        /// multiplies rather than assigns. <c>protected</c> rather than <c>public</c> because the only
        /// legitimate caller is a subclass applying a documented oracle statement вЂ” an arbitrary
        /// public multiplier on a live unit is a cheat, not a port.</para>
        /// </summary>
        protected void ScaleMeleeDamage(float multiplier)
        {
            _eliteDamageMultiplier *= multiplier;
        }

        /// <summary>The XP this unit is worth вЂ” AS3 <c>this.xp</c> after <c>setHero</c>'s <c>Г—5</c>.</summary>
        ///
        /// <para>Read by the death award (<c>Unit.as:4397</c>) <b>and</b> by the gem roll
        /// (<c>:4460-4466</c>), which is why it is a property: the oracle's gem chance reads the same
        /// <c>this.xp</c> the award pays out, so a starred enemy is both worth more and more likely to
        /// drop a gem.</para>
        ///
        /// <para><b>Runtime override.</b> AS3's <c>UnitTurret.hack(1)</c> and <c>otryv()</c> pay this
        /// XP early and then assign <c>xp = 0</c> so a later death cannot pay it twice; <c>hack(2)</c>
        /// zeroes it without paying. <c>_runtimeXpReward</c> is that assignment вЂ” negative means the
        /// definition still decides.</para>
        private int _runtimeXpReward = -1;

        public int XpReward
        {
            get
            {
                if (_runtimeXpReward >= 0) return _runtimeXpReward;
                if (_stats == null) return 0;
                float scaled = _stats.xpReward * _eliteXpMultiplier;
                return scaled > 0f ? Mathf.RoundToInt(scaled) : 0;
            }
        }

        /// <summary>Override <see cref="XpReward"/> for this instance вЂ” AS3's <c>xp = 0</c>.</summary>
        public void SetXpReward(int value)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            _runtimeXpReward = value < 0 ? 0 : value;
        }

        /// <summary>
        /// Pay this unit's <see cref="XpReward"/> to the player immediately вЂ” AS3
        /// <c>loc.takeXP(xp, X, Y, true)</c>, the call <c>UnitTurret.hack(1)</c> and <c>otryv()</c>
        /// make before zeroing <c>xp</c>. Returns the amount paid (0 when nothing was due or no
        /// player exists, which is the bare-fixture case).
        /// </summary>
        public int AwardXpToPlayer()
        {
            int xp = XpReward;
            if (xp <= 0) return 0;

            var player = PFE.Core.SinglePlayerSlotContext.Current.GetPlayer(0);
            if (player == null || player.CharacterStats == null) return 0;

            player.CharacterStats.AddXp(xp, transform.position.x, transform.position.y);
            return xp;
        }

        /// <summary>Guards <see cref="ApplyHeroTier"/> against a second <see cref="ApplyPlacement"/>.</summary>
        [Authoritative(Note = "Once-only ApplyHeroTier guard; host-owned Sim truth (F-02)")]
        private bool _heroApplied;

        /// <summary>
        /// The key this unit's name list is filed under вЂ” AS3 <c>Unit.id_name</c>, which
        /// <c>Unit.getName()</c> hands to <c>Res.namesArr()</c> (<c>Unit.as:1483-1493</c>).
        ///
        /// <para><b><c>heroType</c> is the exact source; the two fallbacks are for assets imported
        /// before <c>UnitDataImporter</c> read the attribute.</b> AS3 sets <c>id_name</c> from
        /// <c>&lt;param hero='вЂ¦'&gt;</c> (<c>:1371-1375</c>), which the importer now writes into
        /// <see cref="UnitDefinition.heroType"/>. Every shipped <c>.asset</c> still carries an empty
        /// <c>heroType</c>, so the chain falls through to <c>parentId</c> and then <c>id</c>.
        ///
        /// <para>Counted on 2026-10-29 (<c>.workbuddy-ai/tmp/hero_rows.py</c>): 34 of the 148 rows
        /// author <c>hero</c>, and the fallback resolves the right list for 22 of them вЂ” 14 where the row
        /// id is the value (<c>raider</c>, <c>zombie</c>, <c>alicorn</c>, вЂ¦) and 8 where <c>parent</c> is
        /// (<c>bloat1..6</c>в†’<c>bloat</c>, <c>ant2..3</c>в†’<c>ant</c>). The other 12 (<c>bloodwing2</c>,
        /// <c>fish1..3</c>, <c>molerat</c>, <c>scorp1..3</c>, <c>robobrain</c>, <c>protect</c>,
        /// <c>protect1</c>, <c>gutsy1</c>) resolve to an id with no list and so cannot be promoted until
        /// the importer runs. That degradation is visible (no star) rather than wrong (a name from
        /// another species) вЂ” which is why the fallback is acceptable at all.</para>
        /// </summary>
        public string EliteNameKey => ResolveEliteNameKey(_stats);

        /// <summary>
        /// <see cref="EliteNameKey"/> as a pure function, so the spawn layer can ask the same question
        /// before a unit exists вЂ” <c>RoomPopulator</c> has to know whether a rolled tier will actually be
        /// applied before it writes the <c>hero</c> attribute onto the placement.
        /// </summary>
        public static string ResolveEliteNameKey(UnitDefinition definition)
        {
            if (definition == null) return null;
            string key;
            if (!string.IsNullOrEmpty(definition.heroType)) key = definition.heroType;
            else if (!string.IsNullOrEmpty(definition.parentId)) key = definition.parentId;
            else key = definition.id;

            // AS3 `UnitRaider.as:282-286`: `if(!msex) id_name += "_f";` вЂ” a female raider/slaver draws
            // its hero names from the `_f` list. `msex` is the row's `<vis sex='w'>`
            // (`Unit.as:1277-1281`), which the importer writes as `gender == Female`.
            //
            // Guarded on the list actually existing: not every family authors a female list, and
            // returning a key with no names would silently stop promotion everywhere (`CanCarryHero`
            // asks this same function). Data wins over the suffix.
            string femaleKey = key + FemaleNameSuffix;
            if (definition.gender == Gender.Female && UnitNameTable.Shared.HasList(femaleKey))
            {
                return femaleKey;
            }

            return key;
        }

        /// <summary><c>id_name += "_f"</c> (<c>UnitRaider.as:285</c>) вЂ” the female hero-name list suffix.</summary>
        public const string FemaleNameSuffix = "_f";

        /// <summary>
        /// Whether this row may be promoted at all вЂ” AS3 <c>Unit.mHero</c>, set from
        /// <c>&lt;param hero='вЂ¦'&gt;</c> at <c>Unit.as:1371-1375</c> and tested first thing in
        /// <c>setHero</c> (<c>:1628</c>).
        ///
        /// <para><b>Only <see cref="UnitDefinition.heroType"/> is consulted.</b> That field is the
        /// imported presence of the attribute, exactly the oracle's <c>mHero</c>. A name-list lookup is
        /// not a promotion flag: the <c>bloat</c> family has no <c>hero</c> attribute on the base row
        /// or on <c>bloat0</c>/<c>bloat7..10</c>, so a parent id pointing at <c>bloat</c> must not make
        /// those rows promotable merely because <c>bloat1..6</c> authored the name list key.</para>
        ///
        /// <para>Both answers are data questions about the row, never about a particular spawn, which is
        /// why this is static and takes the definition rather than reading <c>_stats</c>.</para>
        /// </summary>
        public static bool CanCarryHero(UnitDefinition definition)
        {
            if (ReferenceEquals(definition, null)) return false;
            return !string.IsNullOrEmpty(definition.heroType);
        }

        /// <summary><see cref="CanCarryHero"/> for this unit's own row.</summary>
        public bool CanBePromoted => CanCarryHero(_stats);

        /// <summary>
        /// Promote this unit to a starred enemy вЂ” AS3 <c>Unit.setHero(param1)</c>
        /// (<c>Unit.as:1625-1672</c>) and <c>setHeroVulners()</c> (<c>:1674-1695</c>), run once from
        /// <see cref="ApplyPlacement"/>.
        ///
        /// <para><b>The gate is the unit's ROW, not its placement.</b> <c>setHero</c> opens with
        /// <c>if(!this.mHero) return;</c>, and <c>mHero</c> comes from <c>&lt;param hero='вЂ¦'&gt;</c>
        /// (<c>:1371-1375</c>). So a <c>hero="3"</c> placement on a row that cannot be a hero gets
        /// <b>nothing</b> вЂ” no stats, no name, no star вЂ” which is why this is not simply
        /// <c>if (_heroTier &gt; 0)</c>. <see cref="HeroTier"/> still reports the placement's value,
        /// because <c>Unit.as:645</c> writes the field unconditionally and the essence drop reads it.</para>
        ///
        /// <para><b>The vulnerability block is not an elite perk.</b> <c>setHeroVulners()</c> is the last
        /// statement of <c>setHero</c>, <i>after</i> all the tier branches, so it runs for every
        /// hero-capable unit including the tier-0 majority вЂ” the oracle calls <c>setHero(_loc11_)</c>
        /// unconditionally at <c>Location.as:1204</c> and <c>_loc11_</c> is 0 unless the roll fired. See
        /// <see cref="ApplyHeroVulnerabilities"/>.</para>
        /// </summary>
        protected virtual void ApplyHeroTier()
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            if (_heroApplied) return;
            _heroApplied = true;

            // `if(!this.mHero) return;`
            if (!CanBePromoted) return;

            ApplyHeroVulnerabilities(_heroTier);

            if (_heroTier <= 0) return;

            _isElite = true;
            _eliteXpMultiplier = EliteEnemyRules.XpMultiplier;
            _eliteDamageMultiplier = EliteEnemyRules.DamageMultiplier(_heroTier);
            _eliteObservationBonus = EliteEnemyRules.ObservationBonus(_heroTier);

            // `this.hp = this.maxhp = this.maxhp * вЂ¦` вЂ” applied here rather than at UnitStats
            // construction because the tier only reaches the unit at ApplyPlacement, which the spawner
            // runs after Initialize. Nothing has hit the unit yet at this point, so re-seeding
            // CurrentHp from the new ceiling is the same number the oracle ends up with.
            if (_unitStats != null)
            {
                float health = _unitStats.MaxHp.Value * EliteEnemyRules.HealthMultiplier(_heroTier);
                _unitStats.MaxHp.Value = health;
                _unitStats.CurrentHp.Value = health;
            }

            // `if(this.currentWeapon) this.currentWeapon.damage *= 1.5` вЂ” tier 1 only, and routed
            // through a virtual because the weapon mounts live on EnemyController.
            float weaponMultiplier = EliteEnemyRules.WeaponDamageMultiplier(_heroTier);
            if (!Mathf.Approximately(weaponMultiplier, 1f))
            {
                ScaleWeaponDamage(weaponMultiplier);
            }

            // Tier 4's `walkSpeed/sitSpeed/runSpeed` вЂ” see EnemyBrain.ScaleMovementSpeeds for the
            // mapping onto the port's three speeds.
            if (_heroTier == EliteEnemyRules.MaxTier)
            {
                ScaleMovementSpeed(EliteEnemyRules.WalkSpeedMultiplier(_heroTier),
                                   EliteEnemyRules.RunSpeedMultiplier(_heroTier));
            }

            // The name is NOT drawn here. It arrives as the placement's `name` attribute, because the
            // draw belongs to the spawn stream that RoomPopulator owns вЂ” the same reason the tier
            // itself is rolled there. See RoomPopulator.RollEliteTier.
            _eliteRegistry?.Register(this);
        }

        /// <summary>
        /// <c>setHeroVulners()</c> вЂ” the four reductions every hero-capable unit gets, plus the two
        /// tier-specific blocks.
        ///
        /// <para><b>Multiplied onto the live table, not assigned.</b> The oracle writes
        /// <c>vulner[D_X] *= 0.7</c> onto whatever the unit already has, and the port's live table is
        /// <see cref="UnitStats.Vulnerabilities"/> вЂ” which composes with an authored
        /// <c>&lt;vulner&gt;</c> baseline the moment the spawner seeds one (it does not today; see
        /// <c>UnitStats.SetVulnerabilityBaseline</c>). Writing a bare 0.7 here would erase the authored
        /// table instead of reducing it.</para>
        ///
        /// <para><b>Two slots are unreachable.</b> The oracle also reduces <c>D_BALE</c> and
        /// <c>D_ASTRO</c> by 0.7 for every tier, but <see cref="VulnerabilityData"/> has no slot for
        /// either вЂ” <see cref="EliteEnemyRules.VulnerabilityMultiplier"/> names them.</para>
        /// </summary>
        protected virtual void ApplyHeroVulnerabilities(int tier)
        {
            if (_unitStats == null) return;

            VulnerabilityData table = _unitStats.Vulnerabilities;
            bool changed = false;

            for (int i = 0; i < EliteEnemyRules.ExpressibleTypes.Length; i++)
            {
                DamageType type = EliteEnemyRules.ExpressibleTypes[i];
                float multiplier = EliteEnemyRules.VulnerabilityMultiplier(tier, type);
                if (Mathf.Approximately(multiplier, 1f)) continue;

                table.SetVulnerability(type, table.GetVulnerability(type) * multiplier);
                changed = true;
            }

            // Override, not Set: the reduced table IS this unit's new baseline. Going through
            // SetVulnerabilityBaseline would recompute the live value from the old baseline and discard
            // the reduction the moment anything recalculated.
            if (changed)
            {
                _unitStats.OverrideVulnerabilityBaseline(table);
            }
        }

        /// <summary>
        /// Scale every weapon this unit carries вЂ” AS3's <c>currentWeapon.damage *= 1.5</c>. A no-op on
        /// the base class, because only <see cref="PFE.Entities.Enemies.EnemyController"/> owns mounts.
        /// </summary>
        protected virtual void ScaleWeaponDamage(float multiplier)
        {
        }

        /// <summary>
        /// Scale the unit's movement speeds вЂ” AS3's tier-4 <c>walkSpeed/sitSpeed/runSpeed</c> block. A
        /// no-op on the base class; <see cref="PFE.Entities.Enemies.EnemyController"/> forwards it to the
        /// brain, which is where the port keeps those three numbers.
        /// </summary>
        protected virtual void ScaleMovementSpeed(float walkScale, float runScale)
        {
        }

        /// <summary>
        /// Resolve a placement's <c>name</c> attribute вЂ” AS3 <c>nazv = Res.txt("u", param3.@name)</c>
        /// (<c>Unit.as:617</c>).
        ///
        /// <para><b>Two kinds of value arrive here.</b> An authored name is a <i>localisation id</i>
        /// (<c>name="madfox"</c> в†’ "Mad Fox", <c>name="lucerne"</c> в†’ "Lucerne"), while a generated one is
        /// the literal string the name list produced ("Pooptooth"). The oracle separates them with
        /// <c>uniqName</c>; the port separates them by looking the id up and falling back to the raw
        /// text, which is the same answer for both cases and needs no extra attribute.</para>
        ///
        /// <para><b>Why the lookup lives here and not in the HUD.</b> <c>nazv</c> is a unit field in the
        /// oracle, read by more than the label (<c>GUI.as:1287</c>, <c>:1321</c> print it in the
        /// interaction prompt). Resolving it at the HUD would give the label a name the rest of the game
        /// cannot see.</para>
        /// </summary>
        public static string ResolveUnitName(
            PFE.UI.PipBuck.PipTextTable text,
            string unitId,
            bool fallbackToKeyOnMiss)
        {
            if (string.IsNullOrEmpty(unitId)) return string.Empty;

            PFE.UI.PipBuck.PipTextTable table = text ?? PFE.UI.PipBuck.PipTextTable.Empty;
            if (table.TryGet("u", unitId, 0, out string localised) &&
                !string.IsNullOrEmpty(localised))
            {
                return localised;
            }

            return fallbackToKeyOnMiss ? unitId : table.Text("u", unitId);
        }

        public static string LocaliseUnitName(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return raw;

            return ResolveUnitName(
                PFE.UI.Common.PfeTextTableProvider.Shared,
                raw,
                fallbackToKeyOnMiss: true);
        }

        /// <summary>
        /// The faction this <b>placement</b> overrode, or <c>null</c> to fall back to the unit
        /// definition. Written by <see cref="ApplyPlacement"/>; see <see cref="Faction"/>.
        /// </summary>
        [Authoritative(Note = "Placement faction override; host-owned Sim truth (F-02)")]
        private FactionType? _instanceFaction;

        /// <summary>
        /// The runtime <c>npc</c> override (AS3 <c>Unit.npc</c>, set <c>false</c> by
        /// <c>UnitCaptive.free()</c> at <c>UnitCaptive.as:124</c>), or <c>null</c> to fall back to
        /// <see cref="UnitDefinition.isNpc"/>. Kept off the shared definition for the same reason as
        /// <see cref="_instanceFaction"/>.
        /// </summary>
        [Authoritative(Note = "Runtime npc override; host-owned Sim truth (F-02)")]
        private bool? _instanceIsNpc;

        /// <summary>
        /// The port's damage authority, used by <see cref="ReportPropImpact"/>.
        /// </summary>
        /// <remarks>
        /// <para><b>Two ways in, because there are two ways a unit comes to exist.</b> The player is
        /// built from a prefab whose GameObject is listed in the scene scope's
        /// <c>autoInjectGameObjects</c>, so <c>[Inject]</c> fills this. A room unit is built by
        /// <c>RoomUnitSpawner</c> with <c>AddComponent</c>, which VContainer never sees, so the
        /// spawner has to hand it over through <see cref="SetDamageSystem"/> instead. Without the
        /// second path every spawned enemy would silently fall back to the unarmoured branch below.</para>
        /// </remarks>
#pragma warning disable CS0649 // assigned by VContainer, or by SetDamageSystem
        [Inject]
        [LocalOnly(Note = "Wiring reference; damage authority service, never replicated")]
        private DamageSystem _damageSystem;
#pragma warning restore CS0649

        /// <summary>One-shot guard for the missing-<see cref="DamageSystem"/> warning.</summary>
        [LocalOnly(Note = "Derived cache; guards a log, never replicated")]
        private bool _warnedMissingDamageSystem;

        // PFE physics constants (from Unit.as in AS3).
        //
        // These are no longer literals here. They were the last site of the gravity census: GRAVITY
        // was a hand-derived 30.0f, documented as "'grav' * World.ddy", which is the per-frame
        // VELOCITY idiom applied to an ACCELERATION slot вЂ” 1 px/frameВІ Г— 30 frames/s instead of
        // Г— 30ВІ / 100 px-per-unit, i.e. 3.33Г— too strong. FRICTION_GROUND had the mirror-image
        // error: 1.0f scaled by `deltaTime * 60f`, so the frame rate was wrong (60, not AS3's 30)
        // AND the value was used as a px/frame velocity rather than a px/frameВІ acceleration,
        // netting 6.67Г— too strong. Both now come from UnitFallPhysics, which carries the AS3
        // file:line citations and is asserted directly by UnitFallPhysicsTests.
        //
        // The unit conversion is TileQueryConstants.PixelToUnit (0.01f) вЂ” never a hand-written
        // literal, which is how the port ended up with a `100f` and a `0.01f` in places that had
        // already drifted apart from the canonical pair.

        protected virtual void Awake()
        {
            ResolvePhysicsComponents();
            ApplyDefinitionToBody();
            SeedReplicCooldown();
        }

        /// <summary>
        /// Cache the physics components this controller drives, and put the body into the mode the manual
        /// mover expects.
        ///
        /// <para><b>Why this is a method and not just the body of <c>Awake</c>.</b> In play mode Unity runs
        /// <c>Awake</c> synchronously inside <c>AddComponent</c>, and <c>RoomUnitSpawner</c> depends on
        /// that: it adds the <c>Rigidbody2D</c> and <c>BoxCollider2D</c> <i>before</i> the controller
        /// (<c>:386</c>/<c>:389</c> against <c>:461</c>) precisely so the <c>GetComponent</c> calls below
        /// find them. But <b>EditMode never runs <c>Awake</c> for <c>AddComponent</c></b> вЂ” there is no
        /// <c>[ExecuteAlways]</c> anywhere in this project вЂ” so a fixture that builds a unit by hand and
        /// then drives <c>SimTick</c> gets a controller whose <c>_rb</c> is null, and <see cref="Move"/>
        /// dereferences it unguarded, so the first tick throws <c>NullReferenceException</c> out of
        /// <c>_rb.MovePosition</c>. Note the asymmetry that made this invisible: <c>Move</c>'s feet read
        /// guards <c>_collider</c> and nothing guards <c>_rb</c>, so a null collider degrades quietly
        /// while a null body throws.</para>
        ///
        /// <para><see cref="Initialize"/> is the documented "the definition has only just arrived" seam,
        /// and it runs after both components exist on every construction path, so resolving there as well
        /// closes the gap. Idempotent, so the play-mode double call costs nothing вЂ” the same reasoning as
        /// <c>EnemyController.Initialize</c>'s <c>_brain</c> re-resolve. The player is unaffected:
        /// <c>PlayerController</c> builds its own stats and deliberately does not pass through
        /// <see cref="Initialize"/> (<c>PlayerController.cs:440</c>).</para>
        /// </summary>
        protected void ResolvePhysicsComponents()
        {
            _rb = GetComponent<Rigidbody2D>();
            _collider = GetComponent<Collider2D>();

            // Use Kinematic mode - we control movement manually but Unity handles collision
            _rb.bodyType = RigidbodyType2D.Kinematic;
            _rb.useFullKinematicContacts = true; // Enable collision detection
            _rb.collisionDetectionMode = CollisionDetectionMode2D.Continuous; // Prevent tunneling

            _cachedTilePhysics = GetComponent<TilePhysicsController>();
            _hasTilePhysics = _cachedTilePhysics != null;
        }

        /// <summary>
        /// The flat list of live views this unit registers with вЂ” the snapshot projector's unit source
        /// and every brain's candidate pool. Null until <see cref="AttachViewRegistries"/>; consumers
        /// reach it through the unit so a fixture can substitute its own registry. Thread E replaced
        /// the old static registry with this injected instance; a fixture-built unit that never
        /// attaches simply never appears, which is the honest containerless answer.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; view registries, never replicated")]
        private UnitViewRegistry _viewRegistry;

        /// <summary>
        /// The promoted-unit registry this unit reports its hero tier to вЂ” thread E. Null until the
        /// spawner (or the player, from injection) attaches the container's instance.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; view registries, never replicated")]
        private EliteEnemyRegistry _eliteRegistry;

        /// <summary>Consumers reach the registry through the unit so a fixture can substitute its own.</summary>
        internal UnitViewRegistry ViewRegistry => _viewRegistry;

        /// <summary>
        /// Attach the session's registries, handed down the spawn chain by <c>RoomUnitSpawner</c> (or by
        /// <c>PlayerController</c>'s injection) вЂ” thread E's replacement for the old static registries.
        /// </summary>
        /// <remarks>
        /// <para><b>Called after <c>AddComponent</c>, which means after <c>OnEnable</c>.</b> Unity runs
        /// <c>OnEnable</c> inside <c>AddComponent</c>, before any handover can run, so the first enable
        /// cannot register and this method does it retroactively for a unit that is already active. A
        /// unit whose GameObject starts inactive is NOT registered here вЂ” its later <c>OnEnable</c>
        /// registers through the attached instance, which keeps membership exactly the active set, the
        /// invariant <c>EnemyBrain.RefreshTargetCandidates</c> relies on.</para>
        ///
        /// <para><b>Idempotent and order-free.</b> Either argument may be null (a fixture with no
        /// container); nulls are ignored, not an error, so a partial handover never wipes a previous
        /// one. Re-attaching the same instances is a no-op.</para>
        /// </remarks>
        public void AttachViewRegistries(UnitViewRegistry viewRegistry, EliteEnemyRegistry eliteRegistry)
        {
            if (viewRegistry != null)
            {
                _viewRegistry?.Unregister(this);
                _viewRegistry = viewRegistry;
                if (isActiveAndEnabled)
                {
                    _viewRegistry.Register(this);
                }
            }

            if (eliteRegistry != null)
            {
                _eliteRegistry?.Unregister(this);
                _eliteRegistry = eliteRegistry;
                // Promotion is decided in ApplyHeroTier, which runs after this handover on every spawn
                // path вЂ” so there is deliberately no retroactive Register here.
            }
        }

        /// <summary>
        /// Re-register with <c>SimLoop</c> across a disable/enable cycle, so a pooled or
        /// streamed-out-then-back unit does not silently stop ticking. <c>SimLoop.Register</c>
        /// de-duplicates, so a double call is harmless.
        /// </summary>
        protected virtual void OnEnable()
        {
            if (SimDriven)
            {
                RegisterSimDrive();
            }

            // The snapshot projector's flat list of live views. Registered here rather than in the
            // spawner for the same reason as the SimLoop line above: a pooled or re-enabled unit must
            // come back, and OnEnable is the one hook that fires on every path. Thread E: against the
            // attached instance, so fixtures own their own list; the first enable (before the handover)
            // has no instance yet and is covered retroactively by AttachViewRegistries.
            _viewRegistry?.Register(this);
        }

        /// <summary>
        /// Drop out of the live-view registry while disabled, so the registry matches what
        /// <c>FindObjectsByType</c> would return (active objects only).
        ///
        /// <para><b>Why this matters now.</b> <c>EnemyBrain.RefreshTargetCandidates</c> consumes
        /// <see cref="UnitViewRegistry"/> instead of running its own scene walk every tick вЂ” the
        /// registry only earns that trust if membership tracks ACTIVE units exactly. Room streaming
        /// hides non-current rooms with <c>SetActive(false)</c>, which fires OnDisable without a
        /// destroy: without this hook a hidden room's units would stay visible to every enemy's
        /// targeting sweep while invisible to the engine's equivalent query.</para>
        ///
        /// <para><c>virtual</c> for the same hiding reason as <see cref="OnDestroy"/> below: a
        /// subclass that declares its own <c>private void OnDisable()</c> silences this cleanup for
        /// itself: it must override and call <c>base.OnDisable()</c>.</para>
        /// </summary>
        protected virtual void OnDisable()
        {
            _viewRegistry?.Unregister(this);
        }

        /// <summary>
        /// Drop this unit's registration when it goes away.
        ///
        /// <para><b>Why this must exist.</b> <c>SimLoop</c> holds a plain <c>List&lt;ISimTickable&gt;</c>,
        /// not a Unity-aware container, so a destroyed unit left in it is a fake-null entry that
        /// <c>SimTick</c> is still called on вЂ” a <c>MissingReferenceException</c> on the first field
        /// access, once per tick, for every unit a room streaming pass destroyed. Units are destroyed
        /// on every room change, so this is the normal path, not an edge case.</para>
        ///
        /// <para><b><c>virtual</c> and <c>protected</c> deliberately.</b> A subclass that declares its
        /// own <c>private void OnDestroy()</c> <i>hides</i> this one вЂ” Unity's message dispatch finds
        /// the most-derived declaration and calls only that вЂ” so the base's cleanup would silently
        /// stop running. <see cref="PFE.Entities.Player.PlayerController"/> is exactly that case and
        /// overrides this with a <c>base.OnDestroy()</c> call. Any future subclass must do the
        /// same.</para>
        /// </summary>
        protected virtual void OnDestroy()
        {
            // Before the stealth slot is released: ReleaseDesintegrMaterial clears CorpseData.Tip
            // through that slot, and running it afterwards would re-acquire one on a dying unit.
            ReleaseDesintegrMaterial();

            // A destroyed unit must not stay on the nameplate's list: the HUD would keep projecting a
            // label onto a destroyed transform (a fake-null entry, exactly the shape this method's own
            // remarks describe for SimLoop). Harmless for a unit that was never promoted.
            _eliteRegistry?.Unregister(this);

            // ...and the projector's list, for exactly the reason above: a destroyed unit left in it
            // is a fake-null the projector would project every tick.
            _viewRegistry?.Unregister(this);

            if (SimDriven)
            {
                UnregisterSimDrive();
            }
            else
            {
                // A unit bound for records only (BindSimWorld) registered no drive, so there is
                // nothing to unregister вЂ” but its world slot is still a resource the world must get
                // back, and nothing else releases it. Without this, every NPC in every room leaks a
                // slot for the process lifetime, and the projector's walk grows without bound.
                ReleaseStealthSlot();
            }
        }

        /// <summary>
        /// Size <b>both</b> descriptions of the unit's body from the definition: the Unity
        /// <see cref="Collider2D"/> (world units) and the tile motor's collision box (pixels).
        ///
        /// <para><b>AS3 has one body; the port has two, so both are written here.</b> The oracle sizes a
        /// unit from its <c>&lt;phis sX sY&gt;</c> pair and puts the box <i>entirely above</i> the origin вЂ”
        /// <c>Y1 = Y - scY; Y2 = Y</c> (<c>Unit.as:1872-1881</c>) вЂ” because the origin is the unit's
        /// feet and the body grows upward. Writing only <c>size</c> leaves the collider <i>centred</i> on
        /// the feet: half the body sits inside the floor tile the unit stands on and the top half (the
        /// head) is outside the box that <see cref="CollisionBoxesOverlap"/> tests against. That was the
        /// shipped state of <c>Player.prefab</c> вЂ” the one construction path that never set the offset
        /// itself, unlike <c>RoomUnitSpawner</c> and <c>PlayerRigBuilder</c>, which both do it by hand.</para>
        ///
        /// <para><b>The motor is the other half.</b> <c>TilePhysicsController.collisionWidth/Height</c>
        /// default to 30Г—50 px and were only ever written by <c>RoomUnitSpawner</c>, so any unit built
        /// another way вЂ” the player above all вЂ” resolved walls, ceilings and ground against a box that
        /// was neither its own size nor its definition's (AS3's <c>littlepip</c> is 50Г—70). Both
        /// consumers now come from the same pair, so the box the F6 overlay draws and the box the motor
        /// collides with cannot disagree again.</para>
        /// </summary>
        protected void ApplyDefinitionToBody()
        {
            if (_stats == null)
            {
                return;
            }

            if (_collider is BoxCollider2D boxCollider)
            {
                boxCollider.size = new Vector2(_stats.Width, _stats.Height);
                boxCollider.offset = new Vector2(0f, _stats.Height * 0.5f);
            }

            // Absent on the legacy Rigidbody2D path, so this is a skip rather than a failure: a unit
            // with no motor has no tile body to size. The fallback GetComponent covers a caller that
            // reaches this without ResolvePhysicsComponents having cached the motor first.
            TilePhysicsController motor = _cachedTilePhysics != null
                ? _cachedTilePhysics
                : GetComponent<TilePhysicsController>();
            if (motor != null)
            {
                float stayWidthPx = UnitCollisionBoxMath.PixelsFromWorldUnits(_stats.Width);
                float stayHeightPx = UnitCollisionBoxMath.PixelsFromWorldUnits(_stats.Height);
                float sitHeightPx = UnitCollisionBoxMath.PixelsFromWorldUnits(_stats.sitHeight);

                // Row 0.3: the body box is a function of content resolved by ONE shared rule, so two
                // peers cannot disagree about the crouch because one of them read a different
                // serialized number. The motor is fed the RESOLVED box's fields, not the raw
                // conversions: computing a UnitBodyBox and then ignoring it would leave the rule
                // decorative while every lint still saw its name.
                //
                // Resolve throws on a non-positive standing size; those values are the "no authored
                // size, keep the motor's serialized default" sentinel. For that path build the
                // untouched pass-through box instead of turning missing content into a runtime throw вЂ”
                // ConfigureCollisionSize ignores non-positive values, which is the existing contract
                // pinned by UnitCollisionBoxMathTests.NonPositiveStaysTheSentinelRatherThanGoingNegative.
                UnitBodyBox bodyBox = stayWidthPx > 0f && stayHeightPx > 0f
                    ? UnitBodyBoxRules.Resolve(stayWidthPx, stayHeightPx, 0f, sitHeightPx)
                    : new UnitBodyBox(stayWidthPx, stayHeightPx, stayWidthPx, sitHeightPx);

                motor.ConfigureCollisionSize(
                    bodyBox.WidthPx, bodyBox.HeightPx, bodyBox.SitHeightPx);
            }
        }

        /// <summary>
        /// Inject this unit's definition and stats вЂ” the seam a runtime spawner needs.
        ///
        /// <para><b>Why a method and not a public field.</b> <see cref="_stats"/> and
        /// <see cref="_unitStats"/> are <c>protected</c> serialized fields that <b>no code assigns
        /// anywhere in the repo</b>, and no unit prefab exists to assign them (<c>Assets/_PFE/Prefabs</c>
        /// has no subdirectories at all). Without this seam a spawned unit reads
        /// <see cref="VulnerabilityData.Neutral"/> for its <c>&lt;vulner&gt;</c> table, has no health,
        /// and logs <c>"TakeDamage called but no UnitStats assigned!"</c> on every hit вЂ” precisely the
        /// "correct-but-empty until a spawner assigns a definition" state the
        /// <see cref="Vulnerabilities"/> doc comment describes.</para>
        ///
        /// <para><b>Call it after the component exists.</b> <c>AddComponent</c> runs <see cref="Awake"/>
        /// immediately, i.e. with <c>_stats == null</c>, so the collider sizing done there is repeated
        /// here rather than assumed вЂ” otherwise every spawned unit would keep the collider's default
        /// size and a 2Г—2 dummy would be as wide as a raider.</para>
        /// </summary>
        public virtual void Initialize(UnitDefinition stats, UnitStats unitStats)
        {
            // A second Initialize carrying the SAME stats object is a re-entry on a pooled/re-placed
            // unit and must not apply the level on top of its own output; one carrying a NEW object is
            // a fresh construction and must. `_baseMaxHp` is the pre-level ceiling in both cases, which
            // is what makes the level pass a recompute rather than an accumulation.
            if (!ReferenceEquals(_unitStats, unitStats))
            {
                _baseMaxHp = unitStats != null ? unitStats.MaxHp.Value : 0f;
                _levelApplied = false;
            }

            _stats = stats;
            _unitStats = unitStats;

            // Resolve before ApplyDefinitionToBody, which sizes the collider and the motor and skips
            // whatever is missing. In play mode Awake has already done this; in EditMode it has not.
            // See ResolvePhysicsComponents for why both paths call it.
            ResolvePhysicsComponents();
            ApplyDefinitionToBody();
            SeedEvasionFromDefinition();
            SeedArmourFromDefinition();
            SeedVulnerabilitiesFromDefinition();

            // AS3 `Location.createObj`'s `setLevel(enemyLevel)` call вЂ” after the constructor's health
            // and armour (`Unit.as:1128-1165`) and before `setHero` (`Location.as:1203-1204`). The
            // port's `setHero` is ApplyPlacement, which RoomUnitSpawner runs after this method returns,
            // so the hero's Г—2.5 lands on an already-levelled body exactly as the oracle's does.
            ApplySpawnLevel();

            // Seed the throw state's wall-slam damage from the definition (`<move damwall>`), scaled by
            // `Unit.as:1622`'s `damWall *= 1 + level * 0.04`. `ConfiguredWallDamage` is the same value
            // for callers that arm a throw from outside (PlayerTelekinesisController).
            WallDamage = ConfiguredWallDamage;

            // The stats object now exists, so the effect payloads have somewhere to route their damage.
            AttachEffectSinks();
        }

        /// <summary>
        /// The once-only latch and level assignment shared by every <c>setLevel</c> body.
        /// <see cref="ApplySpawnLevel"/> and a subclass that replaces it (the turret) both call this;
        /// a re-entered <c>Initialize</c> on a pooled unit returns <c>false</c> and compounds nothing.
        /// </summary>
        protected bool BeginSpawnLevel()
        {
            if (_levelApplied)
            {
                return false;
            }

            _levelApplied = true;
            UnitLevel = _spawnLevel;
            return true;
        }

        /// <summary>Level factor for the armour pool (<c>armor_hp *= 1 + level * 0.1</c>).</summary>
        protected virtual float ArmourPoolLevelScale(int level) => UnitLevelRules.ArmourHpScale(level);

        /// <summary>Level factor for the armour rating (<c>armor *= 1 + level * 0.05</c>).</summary>
        protected virtual float ArmourRatingLevelScale(int level) => UnitLevelRules.ArmourScale(level);

        /// <summary>
        /// AS3 <c>Unit.setLevel(level)</c> (<c>Unit.as:1598-1622</c>) вЂ” the per-room difficulty bonus
        /// that every spawned enemy carries, applied once at construction.
        ///
        /// <para><b>What it scales, and what it deliberately does not.</b> Health, natural skin,
        /// crit chance, observation and body damage are applied here; the armour pool and its rating
        /// are applied by <see cref="SeedArmourFromDefinition"/>, because they are part of the pool's
        /// construction and must see the pre-level HP; the weapon damage is stamped by
        /// <c>EnemyController.EquipWeapon</c>, because mounts are built by the archetype after this
        /// class's <c>Initialize</c> returns.</para>
        ///
        /// <para><b>Two oracle statements have no port destination and are therefore not invented
        /// here:</b> <c>radDamage *= 1 + 0.1В·L</c> (the port's <c>UnitDefinition.radiationDamage</c>
        /// has no runtime reader) and <c>weaponSkill *= 1 + 0.035В·L</c> вЂ” the latter is now read live
        /// by <c>EnemyController.EffectiveWeaponSkill</c> through
        /// <see cref="UnitLevelRules.WeaponSkillScale"/>, keyed off <see cref="UnitLevel"/>. The third
        /// вЂ” <c>damWall</c> вЂ” is seeded into <see cref="WallDamage"/> from
        /// <see cref="ConfiguredWallDamage"/> right after this method returns.</para>
        ///
        /// <para><b>Virtual for exactly one class today:</b> <see cref="TrainingDummyController"/>
        /// overrides <c>UnitTrain.setLevel</c> to a no-op (<c>UnitTrain.as:78-80</c>) because a dummy
        /// must never scale. Every other family вЂ” including all six bosses, whose AS3 overrides call
        /// <c>super.setLevel</c> first вЂ” inherits this.</para>
        /// </summary>
        protected virtual void ApplySpawnLevel()
        {
            if (!BeginSpawnLevel())
            {
                return;
            }

            if (_stats == null)
            {
                return;
            }

            if (_unitStats != null && _spawnLevel > 0 && ApplyCustomSpawnLevelScaling())
            {
                return;
            }

            // `damWall *= 1 + 0.04В·L` (:1610) вЂ” an absolute re-seed from the definition, not a
            // multiply of whatever is on the property, so a re-entry cannot compound it.
            WallDamage = _stats.wallDamage * UnitLevelRules.WallDamageScale(_spawnLevel);

            if (_unitStats == null || _spawnLevel <= 0)
            {
                return;
            }

            float hp = _baseMaxHp * UnitLevelRules.HpScale(_spawnLevel);
            _unitStats.MaxHp.Value = hp;
            _unitStats.CurrentHp.Value = hp;

            // `skin *= 1 + level * 0.05` вЂ” an absolute re-seed, not a multiply of what
            // SeedArmourFromDefinition just wrote, so a re-entry cannot compound it.
            _unitStats.skinResistance = _stats.skinThickness * UnitLevelRules.SkinScale(_spawnLevel);

            // `critCh = level * 0.01` вЂ” an ASSIGNMENT in the oracle, which overwrites any authored
            // crit. Nothing else writes this field on an NPC.
            _unitStats.critChanceBonus = UnitLevelRules.CritFlat(_spawnLevel);

            _levelObservationBonus = UnitLevelRules.ObservationBonus(_spawnLevel);

            // `dam *= 1 + level * 0.07` вЂ” routed through the same per-instance factor setHero and the
            // necromancer's summons use, so the three compose instead of overwriting each other.
            ScaleMeleeDamage(UnitLevelRules.DamageScale(_spawnLevel));
        }

        /// <summary>
        /// Per-class <c>setLevel</c> override hook вЂ” the subclass owns the scaling body and returns
        /// <c>true</c> when it has applied its own rules (AS3 <c>UnitMsp.setLevel</c> replaces the
        /// base method rather than calling super). Runs after the once-only latch and level
        /// assignment, and only when the unit has stats and a positive spawn level.
        /// </summary>
        protected virtual bool ApplyCustomSpawnLevelScaling() => false;

        /// <summary>The spawn level argument (<c>_spawnLevel</c>) for a subclass scaling pass.</summary>
        protected int SpawnLevelValue => _spawnLevel;

        /// <summary>The pre-level max HP (<c>_baseMaxHp</c>) for a subclass scaling pass.</summary>
        protected float BaseMaxHpValue => _baseMaxHp;

        /// <summary>Seed the level observation bonus for a subclass scaling pass.</summary>
        protected void SetLevelObservationBonus(float bonus) => _levelObservationBonus = bonus;

        /// <summary>Seed the spawn-time wall damage for a subclass scaling pass.</summary>
        protected void SetSpawnWallDamage(float wallDamage) => WallDamage = Mathf.Max(0f, wallDamage);

        /// <summary>
        /// Copy the definition's authored evasion onto the live stats вЂ” the producer for
        /// <c>@dexter</c>.
        ///
        /// <para>AS3 sets <c>dexter</c> in the <i>base</i> <c>Unit</c> constructor from the unit node
        /// (<c>Unit.as:1170-1172</c>), so it is a property of the unit, not of a subclass вЂ” which is why
        /// this lives here and not in a per-controller override. 71 units in <c>AllData.as</c> carry the
        /// attribute (up to <c>dexter='100'</c> on the stationary <c>npc</c>), and without this copy the
        /// imported value would sit on the definition and never reach the hit test вЂ” the same
        /// computed-then-dropped shape as the sprite pivot and the armoured dummy's <c>skin</c>.</para>
        ///
        /// <para>Only <c>dexter</c> is seeded. <c>dexterPlus</c> and <c>dodge</c> have no definition
        /// field because the oracle has no data for them вЂ” they are runtime, player-only values driven
        /// by the armour/RPG bridge. Seeding them here would invent a source.</para>
        ///
        /// <para><b>Data caveat.</b> Unit assets imported before <c>UnitDataImporter</c> stopped writing
        /// its defaults last carry <c>dexterity = 1</c> regardless of the template (the importer's own
        /// comment records that <c>dexter='100'</c> was being overwritten). So a stale asset reads as
        /// baseline evasion; a re-import is what makes the authored values live.</para>
        /// </summary>
        void SeedEvasionFromDefinition()
        {
            if (_stats == null || _unitStats == null)
            {
                return;
            }

            _unitStats.dexterity = _stats.dexterity;
        }

        /// <summary>
        /// Project the definition's authored armour onto the live stats вЂ” the producer for
        /// <c>@armor</c>/<c>@marmor</c>/<c>@armorhp</c>/<c>@aqual</c> and for <c>@skin</c>.
        ///
        /// <para><b>This is the seam the whole NPC armour mechanic was missing.</b> Everything
        /// downstream of it has been ported and tested for months: <c>ArmourWear.PoolIntegrityDamage</c>
        /// scales the wear (acid Г—4, explosive Г—2, divided by the weapon's <c>armorMult</c>),
        /// <c>DamageCalculator.ResolveDamage</c> runs the reliability roll and the flat reduction, and
        /// <c>UnitStats.ApplyDamage</c> writes the depleted pool back. But <b>nothing ever built an
        /// <see cref="ArmourState"/> from a unit's <c>&lt;comb&gt;</c> row</b> вЂ”
        /// <c>ArmourState.FromUnitPool</c> had exactly one kind of caller, a test вЂ” so every NPC
        /// answered <c>ArmourState.None</c> and took full damage, while 50 of the oracle's
        /// <c>&lt;comb&gt;</c> rows author a rating (robots, metal-clad raiders, the armoured monsters).
        /// The ported rules were unreachable, not wrong.</para>
        ///
        /// <para><b>Only the pool model, and only for non-player units.</b> AS3's block is guarded
        /// <c>!this.player</c> (<c>Unit.as:3578</c>): the player's armour is a projected <c>Armor</c>
        /// item written by <c>Armor.setArmor()</c>, and <c>PlayerController</c> builds its own
        /// <see cref="UnitStats"/> without ever calling this method. The <c>fraction</c> guard is
        /// therefore belt-and-braces rather than the mechanism вЂ” but it is also the faithful term, so a
        /// future spawn path that routes the player through <c>Initialize</c> cannot quietly give the
        /// player a second, item-less armour.</para>
        ///
        /// <para><b>The pool's capacity is not simply the unit's health.</b> See
        /// <see cref="UnitArmourMath.PoolCapacity"/>: an authored <c>@armorhp</c> ignores the difficulty
        /// cut, while the fallback arm reads the already-cut <c>this.hp</c>. <c>UnitStats.MaxHp</c> is
        /// the post-cut number, which is exactly what the fallback arm wants and what the authored arm
        /// must not use вЂ” so both are handed over separately.</para>
        ///
        /// <para><b><c>@skin</c> is the sibling term and was missing for the same reason.</b> The
        /// reduction block opens with <c>_loc8_ = this.skin</c> (<c>Unit.as:3615</c>, <c>:3623</c>), and
        /// <see cref="UnitStats.skinResistance"/> has been a live <i>reader</i> since the armoured
        /// training dummy landed вЂ” with <b>no writer from data</b>. 16 <c>&lt;comb&gt;</c> rows author
        /// <c>skin</c>; all 16 read 0. <c>TrainingDummyController</c> still overwrites this for its
        /// <c>tr='1'</c> variant, deliberately: AS3 raises the dummy's skin in its constructor
        /// (<c>UnitTrain.as:41-45</c>), and that runs after this seeding, exactly as before.</para>
        ///
        /// <para><b>Data caveat, and it is the honest kind.</b> <c>armourQuality</c> is a field the
        /// existing unit assets do not carry yet вЂ” the value used to be imported into a dead field
        /// called <c>waterAbility</c> (see its doc). So until <c>PFE/Data/Import Units from AllData.as</c>
        /// is run again, every asset answers <c>armourQuality = 0</c>, which means "the rating never
        /// applies": the pool still wears and the HUD/debug overlay shows it draining, but no damage is
        /// reduced. That is the pre-existing behaviour, not a regression вЂ” and a re-import is the whole
        /// fix, with no code change.</para>
        /// </summary>
        void SeedArmourFromDefinition()
        {
            if (_stats == null || _unitStats == null)
            {
                return;
            }

            _unitStats.skinResistance = _stats.skinThickness;

            if (_stats.fraction == FactionType.Player)
            {
                return;
            }

            ArmourState pool = UnitArmourMath.Build(
                armour: _stats.armor,
                magicArmour: _stats.magicArmor,
                // `node.@armorhp * this.hpmult` (:1160) вЂ” the authored arm is multiplied by the
                // placement's hpmult, which the spawner has already applied to MaxHp but cannot apply
                // here because this field is the definition's raw row value.
                authoredArmourHp: Mathf.RoundToInt(_stats.armorHealth * _spawnHealthMultiplier),
                hpAfterDifficulty: _unitStats.MaxHp.Value,
                quality: _stats.armourQuality,
                // `armor_hp *= 1 + level * 0.1` and `armor *= 1 + level * 0.05` (:1609-1612). Applied
                // at construction because the pool is a projection: scaling it afterwards would mean
                // rebuilding it, and the fallback arm must still read the PRE-level HP.
                capacityScale: ArmourPoolLevelScale(_spawnLevel),
                ratingScale: ArmourRatingLevelScale(_spawnLevel));

            // Nothing authored, or no capacity to wear вЂ” leave the projection at None rather than
            // publishing a zeroed one. `SetArmour` recomputes the vulnerability table, and an unarmoured
            // unit has nothing to recompute.
            if (!pool.IsEquipped)
            {
                return;
            }

            _unitStats.EquipArmour(pool);
        }

        /// <summary>
        /// Project the definition's authored <c>&lt;vulner&gt;</c> table onto the live stats вЂ” the
        /// producer for every vulnerability the damage resolver applies, and the seam that made every
        /// spawned robot EMP-immune.
        ///
        /// <para><b>What was broken.</b> <see cref="Vulnerabilities"/> prefers
        /// <see cref="UnitStats.Vulnerabilities"/> whenever a stats object exists вЂ” which is every
        /// spawned NPC вЂ” but <b>nothing ever seeded that object's baseline</b>. It therefore stayed at
        /// <see cref="VulnerabilityData.Neutral"/>, whose <c>emp</c> is <b>0</b>, so EMP dealt zero
        /// damage to almost every robot; and the same neutral table ignored the authored fire/cryo/
        /// spark/bleed/poison/venom resistances. Only <c>BossEncl</c> and <c>BossUltra</c> called
        /// <c>SetVulnerabilityBaseline</c> themselves, so those two were the only units whose data was
        /// live.</para>
        ///
        /// <para><b>Order, and why it is after the armour.</b> AS3 assigns <c>begvulner</c> from the
        /// unit node in the constructor (<c>Unit.as:977-984</c>) and <c>setLevel</c> runs later
        /// (<c>:1598</c>); the armour pool is constructed from the same constructor block and its
        /// <c>EquipArmour</c> recomputes the live table. Calling this after
        /// <see cref="SeedArmourFromDefinition"/> means the recompute sees the finished armour
        /// projection. For an NPC the projection is <see cref="ArmourModel.UnitPool"/>, which
        /// <see cref="UnitStats.RecalculateVulnerabilities"/> deliberately does not fold in вЂ” the
        /// oracle's <c>Unit</c> never reads an armour <c>resist</c> array вЂ” so the derived table is the
        /// authored baseline plus effects, exactly as AS3's <c>vulner[i] = begvulner[i]</c> loop
        /// produces.</para>
        ///
        /// <para><b>The player is excluded, for the same reason the armour is.</b>
        /// <c>CharacterStats</c> owns the player's derived table: <c>RecalculateStats</c> builds it
        /// from the perk/skill dictionary and the equipped armour (<c>Pers.setParameters</c>) and
        /// writes it through <see cref="CharacterStats.PushVulnerabilityBaseline"/>
        /// (<c>CharacterStats.cs:3716-3726</c>). Seeding the definition's row here as well would give
        /// the player a second writer, and if this ran after a recalculation it would clobber the
        /// perk-derived baseline until the next one. The <c>fraction == Player</c> guard is the same
        /// one <see cref="SeedArmourFromDefinition"/> uses.</para>
        ///
        /// <para><b><c>isNonLiving</c> rides along because it has the same owner.</b> AS3's <c>doop</c>
        /// is a class flag, not a stat, but the resolver reads it through
        /// <see cref="UnitStats.isNonLiving"/>; the importer projects it onto the definition, so this is
        /// the one place that can hand it over. It is written before the player guard because the
        /// player's <c>doop</c> is a property of its class, not of <c>CharacterStats</c>.</para>
        /// </summary>
        void SeedVulnerabilitiesFromDefinition()
        {
            if (_stats == null || _unitStats == null)
            {
                return;
            }

            _unitStats.isNonLiving = _stats.isNonLiving;
            _vulnerabilityBaselineSeeded = true;

            if (_stats.fraction == FactionType.Player)
            {
                return;
            }

            _unitStats.SetVulnerabilityBaseline(_stats.vulnerabilities);
        }

        /// <summary>
        /// The unit's evasion projection, read by the hit-avoidance test вЂ” AS3
        /// <c>Unit.dexter</c>/<c>dexterPlus</c>/<c>dodge</c>.
        ///
        /// <para>Falls back to <see cref="EvasionState.Default"/> when no stats are assigned, which is
        /// the oracle's own field defaults (dexter 1, the rest 0) вЂ” <b>not</b> all-zeroes, which would
        /// mean <c>dexter &lt;= 0</c>, i.e. "hit by everything".</para>
        /// </summary>
        public virtual EvasionState Evasion => _unitStats?.Evasion ?? EvasionState.Default;

        /// <summary>
        /// Give this unit the room's tile query, so groundedness can be answered the way AS3 answers
        /// it вЂ” <c>isLaz</c> (<c>Unit.as:1962</c>) вЂ” instead of from Unity collision callbacks.
        ///
        /// <para><b>Why this is the fix for "units fall through the floor when I walk past them".</b>
        /// A unit is seated 1 px above the tile surface, which is exactly Box2D's contact tolerance, so
        /// a resting unit's floor contact is a coin flip on float rounding. Meanwhile
        /// <c>OnCollisionExit2D</c> cleared <c>_isGrounded</c> for <b>any</b> collider вЂ” including the
        /// player, who only interpenetrates because both bodies are Kinematic. Once gravity starts on a
        /// Kinematic body, <c>MovePosition</c> is not stopped by static geometry and the unit walks out
        /// of the room. <see cref="UnitGroundProbe"/> documents the measurement;
        /// <c>ITileQueryService.IsOnGround</c> has a 10 px band and is not boundary-sensitive.</para>
        ///
        /// <para>Idempotent, and deliberately not called from <see cref="Awake"/>: <c>AddComponent</c>
        /// runs <c>Awake</c> before the spawner has a definition or a room, which is the same ordering
        /// trap <see cref="Initialize"/> exists for.</para>
        /// </summary>
        public virtual void SetTileQuery(ITileQueryService tileQuery)
        {
            _tileQuery = tileQuery;
        }

        /// <summary>
        /// The tile seam of the room this unit belongs to вЂ” the same handover as
        /// <see cref="SetTileQuery"/>, read side. Used by attachments of the unit's rig (a melee hit
        /// volume asking the tile grid whether the blade entered a wall) so they share the unit's
        /// room binding instead of carrying their own.
        ///
        /// <para><b>The handed-over query is the first answer, and the unit's own motor is the second вЂ”
        /// not a fallback in the "defensive" sense but the other half of the same seam.</b> Two
        /// construction paths exist and only one of them hands anything over: a unit the spawner built
        /// gets <see cref="SetTileQuery"/> (<c>RoomUnitSpawner.cs:1821</c>), while the <b>player is a
        /// scene object</b> вЂ” a <c>Player.prefab</c> instance that <c>MapBridge.SpawnPlayer</c>
        /// repositions, so <c>PlayerRigBuilder</c> (the only other production caller) never runs for it.
        /// Its <c>_tileQuery</c> therefore stayed <b>null for the whole single-player session</b>, and so
        /// did <see cref="Room"/> вЂ” which is stated outright in two places that already had to work
        /// around it (<c>BossNecrBrain.ApplySymbol</c>: "nothing in the spawn chain hands it a tile
        /// query вЂ¦ i.e. <c>null</c> in every ordinary session"; <c>PfeReplicationSession.BuildBody</c>,
        /// which binds a query of its own for multiplayer).</para>
        ///
        /// <para><b>What the null cost.</b> <c>MeleeHitVolume</c> is the only consumer of this property,
        /// and it resolves the grid through it (<c>GridTileAtPixel</c>): a null query answered "no tile
        /// here" for every plain tile, so <b>a player's melee swing could never damage or break a
        /// wall</b> вЂ” no spark, no impact sound, no decal, no damage, while the swing's own sample played
        /// and a door prop (found by a physics overlap, not the grid) still took the hit. Reported as
        /// "using the crowbar in begin, can't hit the wall". Enemy melee was unaffected because the
        /// spawner does hand its units a query, which is why this looked like a crowbar bug.</para>
        ///
        /// <para><b>Why the motor and not a cached room.</b> <c>TilePhysicsController.SetRoom</c>
        /// rebuilds its own <see cref="ITileQueryService"/> on every room binding, and the player's motor
        /// is re-bound per room through <c>RoomTransitionManager</c> в†’
        /// <c>RepositionForRoom</c> вЂ” including same-land door transitions, which never re-enter
        /// <c>MapBridge.SpawnPlayer</c>. Reading through the motor is therefore <i>live</i>; copying the
        /// query into <c>_tileQuery</c> at spawn would have frozen it to the room the land was entered
        /// in, which is the stale-room failure <c>TilePhysicsController</c>'s own remarks warn about.</para>
        /// </summary>
        public ITileQueryService TileQuery => _tileQuery ?? MotorTileQuery;

        /// <summary>
        /// The motor's own room binding, when this unit has one. Resolved by
        /// <see cref="ResolvePhysicsComponents"/> (from <see cref="Awake"/> and <see cref="Initialize"/>),
        /// so it is already here by the time anything asks. Null for a motor-less unit вЂ” a bare test
        /// spawn, or an object moved by something other than <c>TilePhysicsController</c> вЂ” and that is
        /// the honest "no room" answer rather than a substituted one.
        /// </summary>
        private ITileQueryService MotorTileQuery =>
            _cachedTilePhysics != null ? _cachedTilePhysics.TileQuery : null;

        /// <summary>
        /// The room this unit currently belongs to вЂ” AS3 <c>Unit.loc</c>, read through the tile query
        /// this unit answers with (handed over, or the motor's own). <c>null</c> for a unit with no
        /// room binding at all (a bare test spawn).
        ///
        /// <para><b>Why a property rather than a field.</b> The room is not the unit's to own: it comes
        /// in with <see cref="SetTileQuery"/>, changes when the unit is re-spawned into another room,
        /// and is already reachable from the query. A second field would be a second answer that could
        /// disagree вЂ” the failure shape this project keeps finding.</para>
        /// </summary>
        public RoomInstance Room => TileQuery != null ? TileQuery.Room : null;

        /// <summary>
        /// The room's prop physics layer вЂ” AS3's <c>loc.objs</c> list вЂ” with the motor/room fallback,
        /// for the same reason <see cref="TileQuery"/> has one: a scene-prefab unit (the live player)
        /// never went through the spawner's <see cref="SetObjectPhysicsLayer"/> handover.
        /// </summary>
        public RoomObjectPhysicsLayer ObjectPhysicsLayer =>
            _objectPhysicsLayer ?? Room?.ExistingObjectPhysicsLayer;

        /// <summary>
        /// Hand this unit the room's prop physics layer вЂ” AS3's <c>loc.objs</c>, the list
        /// <c>Unit.checkShelf</c> walks (<c>Unit.as:2717</c>). Assigned by the same spawner that calls
        /// <see cref="SetTileQuery"/>, because the same layer knows the room.
        ///
        /// <para>Idempotent, and a unit with no room keeps <c>null</c> here вЂ” in which case groundedness
        /// is a tile-only question, which is the correct answer for a unit standing on a bare floor.</para>
        /// </summary>
        public virtual void SetObjectPhysicsLayer(RoomObjectPhysicsLayer objectPhysicsLayer)
        {
            _objectPhysicsLayer = objectPhysicsLayer;
        }

        /// <summary>
        /// Hand this unit the exact <c>SpriteRenderer</c> the spawner drew its body into вЂ” the seam that
        /// lets <see cref="SetVisible"/> and a subclass that swaps its own art reach the right object.
        /// </summary>
        /// <remarks>
        /// <para><b>Called by <c>RoomUnitSpawner.Spawn</c> before <c>Initialize</c></b>, because
        /// <c>Initialize</c> is where an NPC subclass applies its own sprite and that needs the
        /// renderer to already be here. Same handover shape and same reason as
        /// <see cref="SetTileQuery"/>: the spawner built the child GameObject, so it is the only thing
        /// that holds the reference.</para>
        ///
        /// <para>Null is accepted and means "no renderer" вЂ” see <see cref="_visualRenderer"/>.</para>
        /// </remarks>
        public virtual void SetVisualRenderer(SpriteRenderer visualRenderer)
        {
            _visualRenderer = visualRenderer;
            ApplyVisualVisibility();

            // After the visibility write, because both touch the same renderer and the alpha has to be
            // the last word: `ApplyVisualVisibility` sets `enabled`, never `color`, but a pooled view
            // arrives with `color = white` from `UnitView.Configure`, so the stored fade is re-stamped
            // here rather than only when it next changes.
            ApplyStealthAlpha();

            if (_heroVisualScale != 1f)
            {
                ApplyVisualScaleToRenderer();
            }

            if (_heroTintSet)
            {
                ApplyVisualTintToRenderer();
            }
        }

        /// <summary>
        /// The body renderer handed to <see cref="SetVisualRenderer"/>, or <c>null</c> when none was.
        /// Read by sibling presenters (held weapon mounts, the griffin arm rig) that mirror the body's
        /// dissolve material, tint and visibility.
        /// </summary>
        public SpriteRenderer VisualRenderer => _visualRenderer;

        /// <summary>
        /// Draw a frame from <see cref="UnitDefinition.spriteSheet"/> on this unit's body renderer,
        /// re-anchoring it with the same rule <see cref="UnitView"/> and <see cref="UnitAnimator"/>
        /// use. This is the reader for DisplayObject visuals whose sheet holds the exported Flash
        /// timeline frames instead of blit rows вЂ” the <c>vismtrap</c> bear trap (<c>f001..f020</c>).
        /// </summary>
        /// <returns><c>true</c> when the frame index exists and was applied.</returns>
        public bool ApplySpriteSheetFrame(int frameIndex)
        {
            UnitDefinition definition = Definition;
            Sprite[] sheet = definition != null ? definition.spriteSheet : null;
            if (_visualRenderer == null || sheet == null || frameIndex < 0 || frameIndex >= sheet.Length)
            {
                return false;
            }

            Sprite sprite = sheet[frameIndex];
            if (sprite == null)
            {
                return false;
            }

            UnitSpriteAnchor.ApplyResolved(_visualRenderer, sprite, definition, definition.id);
            return true;
        }

        /// <summary>
        /// AS3 <c>Unit.isVis</c> (<c>Unit.as:188</c>) вЂ” whether this unit's body is drawn. Read by
        /// behaviour; see <see cref="_isVis"/>.
        /// </summary>
        public bool IsVisible => _isVis;

        /// <summary>
        /// Show or hide the unit's body вЂ” AS3's <c>vis.visible = вЂ¦</c> writes in
        /// <c>UnitNPC.hide</c> / <c>UnitNPC.command("show")</c> (<c>UnitNPC.as:283-295, 329-340</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>This does not touch the collider, the brain or <c>IsAlive</c>, and that is
        /// deliberate.</b> AS3's <c>hide()</c> sets <c>inter.active = false</c> and the sprite's
        /// <c>visible</c>, and nothing else вЂ” a hidden NPC is still simulated, still shootable and still
        /// occupies its tile. An "invisible means gone" implementation would make the surf story's
        /// hidden Calamity unkillable by the raiders he flies in to fight, which is the opposite of the
        /// beat.</para>
        /// </remarks>
        public virtual void SetVisible(bool visible)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            _isVis = visible;
            ApplyVisualVisibility();
        }

        /// <summary>
        /// The opacity this unit's body is drawn at вЂ” AS3 <c>vis.alpha</c>. 1 unless a zebra's cloak is
        /// fading. See <see cref="_stealthAlpha"/> for why this is not <see cref="IsVisible"/>.
        /// </summary>
        public float StealthAlpha => _stealthAlpha;

        /// <summary>
        /// Whether this unit is currently cloaked вЂ” AS3 <c>UnitZebra.invis</c>. Read by targeting
        /// (<see cref="IsSatsTargetable"/>, <c>EnemyBrain.RefreshTargetCandidates</c>) and by the elite
        /// nameplate.
        /// </summary>
        public bool IsCloaked => _isCloaked;

        /// <summary>
        /// Set the drawn opacity, 0..1 вЂ” the view half of the zebra cloak.
        /// </summary>
        /// <remarks>
        /// <para><b>No <c>HostWriteGuard</c>, and that is the point.</b> This is cosmetic view state: the
        /// host writes it from the brain, a client writes it from the replicated
        /// <see cref="Sim.State.SimUnitState.CloakAlpha"/>, and neither is a sim-truth mutation. Gating
        /// it the way <see cref="SetVisible"/> is gated would throw on every client frame.</para>
        ///
        /// <para><b>It survives a pool reuse only because the spawner re-hands the renderer.</b>
        /// <c>UnitView.Configure</c> resets <c>renderer.color</c> to white; <see cref="SetVisualRenderer"/>
        /// re-applies the stored value, so a recycled view cannot inherit the previous occupant's fade
        /// (or lose its own).</para>
        /// </remarks>
        public void SetStealthAlpha(float alpha)
        {
            if (_unitStats != null && !IsAlive)
            {
                _stealthAlpha = 1f;
            }
            else
            {
                _stealthAlpha = alpha < 0f ? 0f : (alpha > 1f ? 1f : alpha);
            }

            ApplyStealthAlpha();
        }

        /// <summary>
        /// Record the oracle's <c>invis</c> answer. Host-only in practice; a mirror derives it from the
        /// replicated alpha through <see cref="Sim.State.SimUnitState.DecodeCloakAlpha"/>.
        /// </summary>
        public void SetCloaked(bool cloaked) => _isCloaked = cloaked;

        /// <summary>
        /// Pushes <see cref="_stealthAlpha"/> onto the renderer's colour, preserving its RGB.
        /// </summary>
        /// <remarks>
        /// A no-op at 1 unless a sub-1 alpha was previously applied, which is every unit but a cloaked
        /// zebra: writing white unconditionally would stamp over the corpse dissolve's tint and the
        /// desintegr shader's per-frame colour, so the early-out is what keeps this change invisible to
        /// everything else. Once a fade has been written, restoring 1 must write it back onto the
        /// renderer instead of leaving the last low opacity in place.
        /// </remarks>
        void ApplyStealthAlpha()
        {
            if (_visualRenderer == null)
            {
                return;
            }

            bool translucent = _stealthAlpha < 1f;
            if (!translucent && !_stealthAlphaApplied)
            {
                return;
            }

            Color color = _visualRenderer.color;
            color.a = translucent ? _stealthAlpha : 1f;
            _visualRenderer.color = color;
            _stealthAlphaApplied = translucent;
        }

        /// <summary>
        /// Clear the cloak for a dying body so EnterCorpse / ApplyDissolveFrame start from full opacity.
        /// </summary>
        void ResetStealthForDeath()
        {
            _isCloaked = false;
            _stealthAlpha = 1f;
            ApplyStealthAlpha();
        }

        /// <summary>AS3 <c>vis.osn.scaleX = vis.osn.scaleY = вЂ¦ * s</c> вЂ” the hero bat's 1.2Г— sprite.</summary>
        protected void ApplyVisualScale(float scale)
        {
            if (scale <= 0f)
            {
                scale = 1f;
            }

            _heroVisualScale = scale;
            ApplyVisualScaleToRenderer();
        }

        /// <summary>AS3 <c>vis.transform.colorTransform = heroTransforms[hero - 1]</c>.</summary>
        protected void ApplyVisualTint(Color multiplier)
        {
            _heroTint = multiplier;
            _heroTintSet = true;
            ApplyVisualTintToRenderer();
        }

        void ApplyVisualScaleToRenderer()
        {
            if (_visualRenderer == null)
            {
                return;
            }

            UnitAnimator animator = _animatorForVisibility;
            if (animator == null)
            {
                animator = _visualRenderer.GetComponent<UnitAnimator>();
            }

            if (animator == null)
            {
                animator = GetComponentInChildren<UnitAnimator>(true);
            }

            if (animator != null)
            {
                animator.SetVisualScale(_heroVisualScale);
                if (animator.HasAnimation)
                {
                    return;
                }
            }

            if (_visualRenderer.sprite != null && Definition != null)
            {
                UnitSpriteAnchor.ApplyResolved(
                    _visualRenderer, _visualRenderer.sprite, Definition, Definition.id,
                    new Vector2(_heroVisualScale, _heroVisualScale));
            }
            else
            {
                _visualRenderer.transform.localScale =
                    new Vector3(_heroVisualScale, _heroVisualScale, 1f);
            }
        }

        void ApplyVisualTintToRenderer()
        {
            if (_visualRenderer == null || !_heroTintSet)
            {
                return;
            }

            Color current = _visualRenderer.color;
            _visualRenderer.color = new Color(_heroTint.r, _heroTint.g, _heroTint.b, current.a);
        }

        /// <summary>
        /// Pushes <see cref="_isVis"/> onto the renderer, tolerating a null one.
        ///
        /// <para><b>A separate method because the two writes arrive in either order.</b> The spawner
        /// hands the renderer over at spawn and a script hides the unit later, but a subclass may also
        /// hide itself during <c>Initialize</c> вЂ” before any handover in a bare test. Routing both
        /// through one call means neither order leaves the sprite disagreeing with <see cref="IsVisible"/>.
        /// </para>
        /// </summary>
        protected void ApplyVisualVisibility()
        {
            // The animator first: it is the authority, because Draw overwrites `renderer.enabled` from
            // its own flag on the next frame. Searched only while still null вЂ” a hide during
            // Initialize can legitimately run before the animator is attached, and caching that
            // "none" would leave the unit permanently unhideable.
            if (_animatorForVisibility == null)
            {
                _animatorForVisibility = GetComponentInChildren<UnitAnimator>(true);
            }

            if (_animatorForVisibility != null)
            {
                _animatorForVisibility.SetVisible(_isVis);
            }

            // Then the handed-over renderer, for the paths that have one and for the frame before the
            // animator draws: a unit whose animator has no cell yet sets `enabled = _visible && cell !=
            // null`, i.e. false, so leaving this out would make a show() wait for the first Draw.
            if (_visualRenderer != null)
            {
                _visualRenderer.enabled = _isVis;
            }
        }

        /// <summary>
        /// Hand this unit the port's damage authority вЂ” the seam <c>RoomUnitSpawner</c> needs, since
        /// <c>AddComponent</c> never goes through VContainer and so never satisfies
        /// <c>[Inject]</c>. See the field's remarks.
        /// </summary>
        public virtual void SetDamageSystem(DamageSystem damageSystem)
        {
            _damageSystem = damageSystem;
            AttachEffectSinks();
        }

        public DamageSystem DamageSystem => _damageSystem;
        public UnitDefinition Definition => _stats;

        /// <summary>
        /// Point this unit's effect payload seams at the two things only a controller can reach:
        /// <see cref="ReportEffectDamage"/> for the damage pipeline, and
        /// <see cref="ApplyInhibitorAura"/> for the one payload that must touch <i>other</i> units.
        ///
        /// <para><b>Safe to call more than once, and called from every place the unit's stats
        /// appear.</b> The two assignment sites are unrelated вЂ” <see cref="Initialize"/> for a spawned
        /// unit, and the player's own <c>Awake</c>, which builds its <c>UnitStats</c> itself вЂ” so the
        /// install cannot hang off one of them. <see cref="SetDamageSystem"/> calls it too, because the
        /// damage authority and the stats arrive in either order.</para>
        /// </summary>
        protected void AttachEffectSinks()
        {
            if (_unitStats == null)
            {
                return;
            }

            _unitStats.EffectDamageSink = ReportEffectDamage;

            // The inhibitor aura needs the room and the unit list, neither of which `UnitStats` can
            // name вЂ” see `ApplyInhibitorAura`. Installed here because this is the one place that runs
            // once the stats object exists, whichever of the three assignment paths built it.
            _unitStats.EffectAuraSink = ApplyInhibitorAura;
        }

        /// <summary>
        /// <c>inhibitor</c>'s payload вЂ” AS3 <c>Effect.secEffect</c>'s branch at <c>Effect.as:458-467</c>:
        /// re-slow every enemy of the owner within <c>valВІ</c>.
        ///
        /// <para><b>Reached through <see cref="UnitStats.EffectAuraSink"/>, and it must be.</b>
        /// <see cref="PFE.Systems.Effects.EffectPayloads"/> holds a <c>UnitStats</c> and nothing else, so
        /// it has no way to reach a <i>victim's</i> stats. The rule вЂ” same room, not self, alive, other
        /// faction, inside the radius вЂ” is
        /// <see cref="PFE.Systems.Effects.InhibitorAuraMath.ShouldSlow"/>, pinned offline; this method
        /// only supplies the answers it cannot know.</para>
        ///
        /// <para><b>Victims come from <see cref="UnitViewRegistry"/>, not from the room's record
        /// list.</b> <c>RoomInstance.units</c> holds <see cref="UnitInstance"/> records вЂ” data, not
        /// bodies вЂ” so a slow written there would reach nothing that moves. The registry is the port's
        /// "what is actually alive in this scene", which is the same set the enemy brains target from,
        /// and it is what <c>UnitRecordSyncSystem</c> walks.</para>
        ///
        /// <para><b>Distance is compared in Unity units, with the radius converted once.</b>
        /// <c>val</c> arrives in pixels (<c>sp_slow</c>'s <c>rad</c> is 200); squaring a pixel radius and
        /// comparing it against a units-squared distance would be off by 10 000Г—, which is the class of
        /// bug that looks like "the aura does nothing" rather than a wrong number.</para>
        /// </summary>
        private void ApplyInhibitorAura(ActiveEffect effect)
        {
            if (effect == null) return;

            RoomInstance room = Room;
            if (room == null) return;

            IReadOnlyList<UnitController> live = _viewRegistry != null ? _viewRegistry.Live : null;
            if (live == null || live.Count == 0) return;

            float radiusUnits = effect.Value * TileQueryConstants.PixelToUnit;
            Vector3 origin = transform.position;
            FactionType faction = Faction;

            for (int i = 0; i < live.Count; i++)
            {
                UnitController other = live[i];

                // A destroyed controller compares equal to null through Unity's operator, so this is
                // the entry test as well as the null test.
                if (other == null) continue;

                float dx = other.transform.position.x - origin.x;
                float dy = other.transform.position.y - origin.y;

                // `disabled` and `trigDis` have no port field; a body in the registry is eligible.
                if (!PFE.Systems.Effects.InhibitorAuraMath.ShouldSlow(
                        sameRoom: other.Room == room,
                        isSelf: ReferenceEquals(other, this),
                        alive: other.IsAlive,
                        otherFaction: other.Faction != faction,
                        eligible: true,
                        squaredDistance: dx * dx + dy * dy,
                        radius: radiusUnits))
                {
                    continue;
                }

                other.ApplySlow(PFE.Systems.Effects.InhibitorAuraMath.SlowFrames);
            }
        }

        /// <summary>
        /// AS3 <c>if(this.slow &gt; 0) { dx *= 0.75; dy *= 0.75; }</c> (<c>Unit.as:2008-2012</c>),
        /// answered for both movement drivers.
        ///
        /// <para>Read by <c>TilePhysicsController</c>'s force pass (motored) and by <see cref="Move"/>
        /// (motor-less), which are the two places the oracle's <c>forces()</c> ends up.</para>
        /// </summary>
        public bool IsSlowed => _unitStats != null && _unitStats.IsSlowed;

        /// <summary>
        /// <c>_loc1_.slow = 40</c> вЂ” the writer <c>inhibitor</c>'s aura uses. Public because the aura
        /// reaches its victims as controllers, not as stats.
        ///
        /// <para><b>Guarded, even though <see cref="UnitStats.SlowFrames"/> is not replicated.</b> That
        /// field is absent from the wire because it is <i>recomputed</i>, not because a client owns it:
        /// the only producer is a host-side effect tick, and the value feeds movement. So this is a
        /// cross-unit write into a movement input вЂ” the same shape as
        /// <see cref="ApplyKnockback"/>, which is guarded for the same reason вЂ” and a client reaching
        /// it would be simulating an authoritative aura, which is the defect the guard names rather
        /// than a state it may legally predict. Note the guard is
        /// <c>[Conditional("UNITY_ASSERTIONS")]</c>, so a release player carries none of this.</para>
        /// </summary>
        public void ApplySlow(int frames)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            _unitStats?.ApplySlow(frames);
        }

        /// <summary>
        /// Apply an effect's payload damage through the port's damage authority вЂ” AS3
        /// <c>owner.damage(val, type, null, true)</c> (<c>Effect.as:417/423/434/438</c>).
        ///
        /// <para><b>Why the payload cannot call <see cref="UnitStats.Damage"/> directly.</b> That method
        /// is the pipeline's <i>receiving</i> end вЂ” <see cref="TakeDamage"/> calls it after
        /// <c>DamageSystem</c> has computed the number вЂ” so using it as the entry point drops the
        /// vulnerability table, armour and <c>skin</c>, the floating damage number, and the death check.
        /// The owner saw the missing number as "they burn but no burn damage shown"; the death half is
        /// worse, because a burn could reach 0 HP and leave the unit standing.</para>
        ///
        /// <para><b>Why <see cref="PendingDamage.Contact"/> and not <c>Direct</c>.</b> The oracle's
        /// fourth argument (<c>true</c>) skips the hit-avoidance roll, and its third (<c>null</c>) means
        /// no bullet вЂ” no crit, no piercing, no armour multiplier, no knockback, no penetration. That is
        /// exactly <c>Contact</c>, the same shape <see cref="ReportPropImpact"/> uses for
        /// <c>udarBox</c>, and for the same two reasons.</para>
        /// </summary>
        protected virtual void ReportEffectDamage(float damage, DamageType type)
        {
            if (damage <= 0f)
            {
                return;
            }

            if (_damageSystem != null)
            {
                _damageSystem.Report(PendingDamage.Contact(
                    DamageContext.Contact(damage, type),
                    this,
                    transform.position,
                    suppressStagger: true));
                return;
            }

            // Unarmoured fallback. Loud rather than silent, for the same reason ReportPropImpact's is:
            // a raw subtraction that looks like a working payload is how a missing injection survives
            // to release.
            if (!_warnedMissingDamageSystem)
            {
                _warnedMissingDamageSystem = true;
                Debug.LogWarning(
                    $"[{GetType().Name}] effect payload damage has no DamageSystem, so it is being " +
                    "applied as raw HP damage вЂ” no armour, no vulnerabilities, no damage number. The " +
                    "spawner must call SetDamageSystem, or the unit's GameObject must be in the scene " +
                    "scope's autoInjectGameObjects.", this);
            }

            _unitStats?.Damage(damage);
        }

        /// <summary>
        /// Run AS3's <b>contact-attack pair</b> against another unit and report the hit: the attacker's
        /// <c>attKorp()</c> (<c>Unit.as:3267-3277</c>) followed by the target's <c>udarUnit()</c>
        /// (<c>:4125-4166</c>). An enemy brain reaches it the way <c>UnitZombie.control()</c> does вЂ”
        /// <c>attKorp(celUnit, shok &lt;= 0 ? 1 : 0.5)</c> (<c>UnitZombie.as:940</c>).
        ///
        /// <para><b>Why it must come through <see cref="DamageSystem"/> and not
        /// <c>target.TakeDamage</c>.</b> <c>TakeDamage</c> is the pipeline's <i>receiving</i> end вЂ” it is
        /// what <c>DamageSystem</c> calls once the number is computed вЂ” so entering there drops the
        /// target's vulnerability table, its <c>skin</c> resistance, its armour pool, the floating damage
        /// number and the death check. A zombie clawing a player through it would do exactly the
        /// unarmoured subtraction that <see cref="UnitStats.Damage"/> does, and nothing would look
        /// wrong until someone put armour on.</para>
        ///
        /// <para><b><see cref="PendingDamage.Contact"/>, not <c>Direct</c>.</b> <c>udarUnit</c> does not
        /// go through <c>udarBullet</c>, so the hit takes neither the hit-avoidance roll nor the
        /// <c>udarBullet</c> damage spread (<c>Г—0.7..1.3</c>, <c>:4085</c>) вЂ” the same shape
        /// <see cref="ReportEffectDamage"/> and <c>ReportPropImpact</c> use. It does have a spread of its
        /// own, <c>Г—0.8..1.2</c> at <c>:4150</c>, and that is drawn here, before the report, because the
        /// oracle draws it before <c>damage()</c> вЂ” see
        /// <see cref="DamageSystem.RollContactAttackVariance"/>.</para>
        ///
        /// <para><b>The rate limiter is the target's, not the attacker's.</b> There is no attack
        /// cooldown anywhere in this path: <c>attKorp</c> refuses a target whose <c>neujaz</c> is
        /// running (<c>:3273</c>), and <c>udarUnit</c> then grants that window (<c>:4135</c>). So an
        /// overlapping enemy lands a hit every <see cref="ContactInvulnerabilityMaxTicks"/> ticks and
        /// the attacker needs no timer of its own.</para>
        /// </summary>
        /// <param name="target">The unit being hit. The oracle's <c>param1</c>.</param>
        /// <param name="damageScale">
        /// AS3 <c>attKorp</c>'s <c>param2</c> вЂ” the caller's multiplier on the attacker's <c>dam</c>.
        /// <c>UnitZombie.as:940</c> passes <c>shok &lt;= 0 ? 1 : 0.5</c>, i.e. a half-strength hit while
        /// the attacker is still reacting.
        /// </param>
        /// <returns>True when a hit was reported. False covers every refusal вЂ” no target, a dead
        /// attacker, boxes that do not overlap, a target still inside its window, and a missing
        /// <see cref="DamageSystem"/>.</returns>
        public virtual bool TryContactAttack(UnitController target, float damageScale = 1f)
            => TryContactAttackCore(target, damageScale, requireOverlap: true);

        /// <summary>
        /// AS3 <c>Unit.udarBullet()</c>'s <c>retDamage</c> reflection (<c>Unit.as:4081-4084</c>) вЂ”
        /// <c>param1.owner.udarUnit(this)</c>. The attacker is hit with this unit's contact damage
        /// without the <c>attKorp</c> AABB gate, because the oracle calls <c>udarUnit</c> directly on
        /// the owner of the round that already landed.
        /// </summary>
        /// <remarks>
        /// <c>udarUnit</c> still applies its own <c>neujaz</c> window on the receiver (the attacker),
        /// the <c>Г—0.8..1.2</c> contact spread, the momentum exchange and this unit's <c>tipDamage</c>.
        /// Those are all in <see cref="TryContactAttackCore"/>, so the reflection reuses one body.
        /// </remarks>
        public virtual bool RetaliateContactAttack(UnitController attacker)
            => TryContactAttackCore(attacker, 1f, requireOverlap: false);

        private bool TryContactAttackCore(UnitController target, float damageScale, bool requireOverlap)
        {
            // AS3 attKorp:3269 вЂ” `this.sost > 1` refuses from a corpse, and a null target too.
            if (!IsAlive || target == null || damageScale <= 0f)
            {
                return false;
            }

            // AS3 attKorp:3273 вЂ” an AABB test on the two COLLISION boxes, not a distance threshold.
            // `param1.X1 > X2 || param1.X2 < X1 || param1.Y1 > Y2 || param1.Y2 < Y1`.
            if (requireOverlap && !CollisionBoxesOverlap(this, target))
            {
                return false;
            }

            return ExecuteContactAttack(target, damageScale);
        }

        /// <summary>
        /// Retaliate against a <c>retDam</c> shot that struck this unit вЂ” AS3 <c>Unit.as:4081-4084</c>,
        /// inside <c>udarBullet</c>: <c>if(this.retDamage &amp;&amp; param1.retDam &amp;&amp;
        /// Boolean(param1.owner)) param1.owner.udarUnit(this);</c>.
        ///
        /// <para><b>No AABB overlap test.</b> The oracle calls <c>param1.owner.udarUnit(this)</c>
        /// directly rather than through <c>attKorp</c>, because a hoof kick or scorpion punch can land
        /// from 0.6-0.7 m away without the body boxes overlapping. The same <c>IsContactInvulnerable</c>
        /// check, invulnerability grant, contact variance, momentum exchange and
        /// <see cref="PendingDamage.Contact"/> report still apply.</para>
        /// </summary>
        public virtual bool TryRetaliationContactAttack(UnitController attacker, float damageScale = 1f)
        {
            if (!IsAlive || attacker == null || attacker == this || damageScale <= 0f)
            {
                return false;
            }

            return ExecuteContactAttack(attacker, damageScale);
        }

        bool IContactRetaliator.TryRetaliateContactAttack(object attacker)
            => attacker is UnitController unit && TryRetaliationContactAttack(unit);

        /// <summary>
        /// AS3 <c>Unit.retDamage</c> (<c>Unit.as:190</c>, <c>:1367-1369</c>) вЂ” whether this unit
        /// retaliates against a <c>retDam</c> bullet.
        /// </summary>
        public bool RetaliatesOnContact => _stats != null && _stats.retDamage;

        private bool ExecuteContactAttack(UnitController target, float damageScale)
        {
            // AS3 attKorp:3273 вЂ” `|| param1.neujaz > 0`. Read on the TARGET.
            if (target.IsContactInvulnerable)
            {
                return false;
            }

            // AS3 udarUnit:4135 вЂ” granted before the damage, and before the dodge test, so a dodged
            // swing still spends the target's window. The port has no contact-dodge roll (that lives on
            // HitAvoidance and only the Direct path reaches it), so the grant sits here.
            target.GrantContactInvulnerability();

            // AS3 udarUnit:4150 вЂ” the spread, drawn before the damage is computed.
            // AS3 udarUnit:4166 вЂ” `this.damage(param1.dam * _loc3_ * param2, param1.tipDamage)`.
            // `MeleeDamage` is the row's `<comb damage>` after setHero's multiplier; `_stats.damageType`
            // is its `<comb tipdam>`, which Unit.as:186 declares as 2 (D_PHIS) and only an explicit
            // attribute moves.
            float baseDamage = MeleeDamage;
            DamageType type = _stats != null ? _stats.damageType : DamageType.PhysicalMelee;

            // The draw comes first because the oracle's does, and it is the only RNG this path takes вЂ”
            // the exchange below consumes none, so the order is preserved for readability rather than
            // for the stream. A hit with no DamageSystem cannot draw at all; it still exchanges, since
            // the shove is not part of the damage pipeline and AS3 applies it either way.
            float damage = _damageSystem != null
                ? baseDamage * _damageSystem.RollContactAttackVariance() * damageScale
                : baseDamage * damageScale;

            // AS3 udarUnit:4151-4159 вЂ” the momentum exchange, BETWEEN the spread and damage().
            ApplyContactCollisionExchange(target);

            if (_damageSystem != null)
            {
                DamageVerdict verdict = _damageSystem.Report(PendingDamage.Contact(
                    DamageContext.Contact(damage, type),
                    target,
                    target.transform.position));

                return verdict == DamageVerdict.Landed || verdict == DamageVerdict.Queued;
            }

            // Unarmoured fallback. Loud rather than silent, and the same shape ReportPropImpact uses:
            // a hit that quietly does nothing is indistinguishable from a hit that missed, and a raw
            // subtraction that looks like a working feature is how a missing injection survives to
            // release.
            if (!_warnedMissingDamageSystem)
            {
                _warnedMissingDamageSystem = true;
                Debug.LogWarning(
                    $"[{GetType().Name}] contact attack has no DamageSystem, so it is being applied as " +
                    "raw HP damage вЂ” no armour, no vulnerabilities, no damage number. The spawner must " +
                    "call SetDamageSystem, or the unit's GameObject must be in the scene scope's " +
                    "autoInjectGameObjects.", this);
            }

            target.TakeDamage(baseDamage * damageScale);
            return true;
        }

        /// <summary>
        /// AS3 <c>Unit.udarUnit()</c>'s momentum exchange (<c>Unit.as:4151-4159</c>) вЂ” the shove a
        /// contact attack delivers, which is a <b>different mechanic</b> from a weapon's
        /// <c>otbros</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>Why it is not <see cref="ApplyKnockback"/>.</b> That one is additive and comes from
        /// a bullet's <c>knockx/knocky В· otbros</c> вЂ” "knocked back by the damage". This one is a
        /// <b>replacement</b> of both bodies' velocities about their common centre of mass, and a
        /// contact attack never calls <c>otbros</c> at all (<c>udarUnit</c> goes straight to
        /// <c>damage()</c>). Two units charging each other therefore <i>swap</i> velocity rather than
        /// each gaining an impulse, and a claw with no weapon still shoves.</para>
        ///
        /// <para><b>Both sides are written, and the attacker is not spared.</b> A zombie that runs into
        /// a standing player stops, because the exchange gives it the centre-of-mass velocity. Writing
        /// only the target's half would make every melee attacker a perpetual-motion ram.</para>
        ///
        /// <para><b>The gate is the attacker's <see cref="CollisionTip"/>.</b> Slimes, spectres,
        /// necroses, the megadron and thunderhead author it as <c>0</c> in AS3 and therefore shove
        /// nothing; everyone else does.</para>
        ///
        /// <para><b>It runs even when the target is a corpse.</b> <c>udarUnit</c> has no <c>sost</c>
        /// test вЂ” the same reason a blade damages a corpse вЂ” and the port's <c>CanBeHit</c> work
        /// already made that call for damage. A body is a body.</para>
        /// </remarks>
        private void ApplyContactCollisionExchange(UnitController target)
        {
            if (!CollisionTip)
            {
                return;
            }

            UnitCollisionExchange exchange = UnitCollisionImpulseMath.ResolveExchange(
                attackerVelocityPixelsPerFrame: VelocityPixelsPerFrame,
                attackerMassa:                 Mass,
                attackerKnocked:               Knocked,
                targetVelocityPixelsPerFrame:  target.VelocityPixelsPerFrame,
                targetMassa:                   target.Mass,
                targetKnocked:                 target.Knocked);

            SetVelocityPixelsPerFrame(exchange.AttackerVelocityPixelsPerFrame);
            target.SetVelocityPixelsPerFrame(exchange.TargetVelocityPixelsPerFrame);
        }

        /// <summary>
        /// This unit's collision box in world space вЂ” AS3's <c>X1</c>/<c>X2</c>/<c>Y1</c>/<c>Y2</c>
        /// (<c>Unit.as:1875-1878</c>). When a unit has no collider (e.g. a remote peer body or
        /// definition-built test unit), falls back to the same feet-anchored <c>_stats</c> dimensions
        /// as <see cref="RoomLocalFeetBoundsPixels"/> so <c>BearTrapModule</c> and <c>TryContactAttack</c>
        /// agree on overlap.
        /// </summary>
        private Bounds CollisionBoxWorld
        {
            get
            {
                if (_collider != null) return _collider.bounds;

                Vector3 pos = transform.position;
                if (_stats != null && (_stats.Width > 0f || _stats.Height > 0f))
                {
                    return new Bounds(
                        new Vector3(pos.x, pos.y + _stats.Height * 0.5f, pos.z),
                        new Vector3(_stats.Width, _stats.Height, 0f));
                }

                return new Bounds(pos, Vector3.zero);
            }
        }

        /// <summary>
        /// AS3's collision-box overlap test вЂ” <c>attKorp</c>'s
        /// <c>param1.X1 &gt; X2 || param1.X2 &lt; X1 || param1.Y1 &gt; Y2 || param1.Y2 &lt; Y1</c>
        /// (<c>Unit.as:3273</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>The boxes are the Unity colliders, not a rectangle recomputed from the
        /// definition.</b> AS3's four edges are the unit's own body box, and the port's equivalent is the
        /// <see cref="Collider2D"/> that <c>ApplyDefinitionToBody</c> sizes from the same data вЂ”
        /// including the <b>feet-anchored</b> <c>offset</c> (<c>Y1 = Y - scY</c>, <c>Y2 = Y</c>), which a
        /// recomputed rectangle would have to duplicate and could get wrong. Reading the collider also
        /// means a unit whose definition is missing still has a box вЂ” Unity's default 1x1 вЂ” rather than
        /// none, so no test can pass or fail on whether a definition happened to be supplied.</para>
        ///
        /// <para>The oracle's other guard on this line, <c>param1.loc != loc</c>, has no port analogue:
        /// it refuses a target in a different <c>Location</c>, and the port's spawner builds one room's
        /// units at a time. Recorded rather than silently dropped.</para>
        /// </remarks>
        private static bool CollisionBoxesOverlap(UnitController a, UnitController b)
        {
            Bounds ba = a.CollisionBoxWorld;
            Bounds bb = b.CollisionBoxWorld;

            return ba.min.x <= bb.max.x && ba.max.x >= bb.min.x
                && ba.min.y <= bb.max.y && ba.max.y >= bb.min.y;
        }

        /// <summary>
        /// Hand this unit the fixed-step simulation, so <c>SimLoop</c> drives its step instead of
        /// Unity's <c>FixedUpdate</c>.
        ///
        /// <para><b>Why the step has to move.</b> <c>FixedUpdate</c> runs at Unity's fixed rate (50 Hz
        /// by default, so 1.67x AS3's 30) and, critically, Unity <i>catches up</i>: a frame that costs
        /// more than one fixed step runs the fixed step repeatedly inside it, with no cap but
        /// <c>Time.maximumDeltaTime</c>. Measured in the camp, that is 24-26 unit steps inside a single
        /// frame against 5 in a healthy one, so the units' own cost becomes the thing that makes the
        /// frame long вЂ” the spiral that produced 2 FPS. <c>SimLoop</c> structurally cannot do that: it
        /// clamps the accumulator to <c>SimDt * MaxCatchupTicks</c> and runs at most that many ticks
        /// per frame, dropping the rest. Moving onto it is what puts a ceiling on the worst frame.</para>
        ///
        /// <para><b>It also fixes a rate error, which is a behaviour change and is intended.</b> One
        /// tick is <c>SimClock.SimDt</c> = 1/30 s, so gravity and braking now accumulate 30 times a
        /// second rather than 50 вЂ” AS3's cadence. This is the work <see cref="ApplyGravity"/>'s remarks
        /// previously deferred by name ("moving this path onto the sim clock is separate work"); it is
        /// gated behind <c>PfeDebugSettings.SimTickUnits</c> so the two cadences can be A/B'd.</para>
        ///
        /// <para><b>Not called means the legacy path</b>, which is what every unit did before this
        /// existed. <c>MapBridge</c> is the caller, gated on the flag, and it reaches here through the
        /// spawner chain because a spawned unit is built with <c>AddComponent</c> and so never passes
        /// through VContainer.</para>
        ///
        /// <para>Idempotent: <c>SimLoop.Register</c> de-duplicates, so calling it twice вЂ” as a
        /// retroactive handover after an earlier one вЂ” registers once.</para>
        /// </summary>
        public virtual void AttachSimulation(PFE.Core.SimClock clock, PFE.Core.SimLoop loop)
        {
            if (clock == null || loop == null)
            {
                Debug.LogWarning(
                    "[PFE] UnitController.AttachSimulation called with a null clock or loop; staying " +
                    "on the legacy FixedUpdate path.", this);
                return;
            }

            _simClock = clock;
            _simLoop = loop;
            _simAttached = true;
            RegisterSimDrive();
        }

        /// <summary>
        /// Registers this unit with the batch drive lane when the loop carries one (thread J,
        /// Phase 2), else directly with the loop вЂ” the fixture fallback documented on
        /// <see cref="PFE.Core.SimLoop.UnitDrives"/>. The lane ticks every registered controller in
        /// one batch at <see cref="PFE.Core.SimTickOrder.UnitsAndAi"/> instead of the loop dispatching
        /// each unit as its own tickable, which is what stopped spawns and despawns from invalidating
        /// the dispatch order and the cost table.
        /// </summary>
        private void RegisterSimDrive()
        {
            UnitWorld world = StealthWorld;
            if (world != null)
            {
                EnsureStealthSlot(world);
            }

            UnitDriveLanes drives = _simLoop.UnitDrives;
            if (drives != null)
            {
                drives.Steps.Register(this);
            }
            else
            {
                _simLoop.Register(this);
            }
        }

        /// <summary>The unregister half of <see cref="RegisterSimDrive"/> вЂ” same lane-or-loop choice,
        /// so a unit that registered on a lane never tries to leave through the loop's own list.
        /// Also the slot release: the stealth record outlives no unit.</summary>
        private void UnregisterSimDrive()
        {
            ReleaseStealthSlot();
            UnitDriveLanes drives = _simLoop.UnitDrives;
            if (drives != null)
            {
                drives.Steps.Unregister(this);
            }
            else
            {
                _simLoop.Unregister(this);
            }
        }

        /// <summary>
        /// Execution order within a tick вЂ” <see cref="PFE.Core.SimTickOrder.UnitsAndAi"/>, which is
        /// after <c>PlayerMotor</c> (the player and the motor-driven units have moved) and before
        /// <c>Projectiles</c>.
        ///
        /// <para><b>Why after <c>RoomState</c>.</b> The room's own heartbeat вЂ” <c>RoomObjectPhysicsLayer</c>,
        /// which steps the props вЂ” runs at <c>SimTickOrder.RoomState</c> (10) on this same clock, so by
        /// the time a unit steps, this tick's prop motion has already been integrated. That ordering is
        /// load-bearing for the prop half of the step: <see cref="ResolveGroundState"/> reads the
        /// support's <c>cdx</c>/<c>cdy</c> carry and <see cref="SweepPropImpacts"/> reads prop
        /// velocities, and both must be this tick's numbers rather than the previous tick's.</para>
        /// </summary>
        public int TickOrder => PFE.Core.SimTickOrder.UnitsAndAi;

        /// <summary>
        /// The legacy driver: one step per Unity fixed step, for a unit with no motor and no sim.
        ///
        /// <para><b>Not <c>virtual</c>, deliberately.</b> It used to be, and
        /// <c>TrainingDummyController</c> overrode it to add its <c>hp = maxhp</c> tick вЂ” which meant
        /// the dummy's extra work ran on Unity's clock while the movement under it ran on the sim's,
        /// splitting one oracle frame across two clocks. The hook for "extra work in this unit's step"
        /// is <see cref="StepUnit"/>, which both drivers call, so a subclass cannot reintroduce that
        /// split.</para>
        /// </summary>
        private void FixedUpdate()
        {
            // A unit with a motor is owned by the motor; a sim-driven unit is owned by SimLoop. Both
            // predicates are the ones the sim path reads, so the two drivers cannot disagree about who
            // owns the step. A MIRRORED unit is owned by neither: its host-authored record already
            // says where it is, and a second integrator would only fight it.
            if (_hasTilePhysics || SimDriven || _replicatedMirror)
            {
                return;
            }

            using (PFE.Core.Profiling.PfeProfiler.Region("unit.fixedUpdate",
                "physics: one motor-less unit's step on Unity's fixed clock (ground state + gravity + friction + move + prop sweep)."))
            {
                StepUnit();
            }
        }

        /// <summary>
        /// The sim driver: one step per <c>SimLoop</c> tick, for a unit with no motor.
        /// </summary>
        /// <remarks>
        /// <para><b>A unit with a motor returns immediately.</b> The motor owns that unit's entire step
        /// (<c>TilePhysicsController.StepMotor</c>) and runs the contact countdown there, so stepping it
        /// here as well would decrement twice per step and halve every invulnerability window вЂ” a
        /// failure that presents as "the crate damages me twice as often as it should", i.e. as a
        /// damage-tuning bug rather than as a double tick. Same predicate as
        /// <see cref="FixedUpdate"/>, and the same reason.</para>
        ///
        /// <para><b>The region id differs from the legacy one on purpose.</b> The whole point of
        /// migrating is to be able to tell which driver is running, and a capture that reported
        /// <c>unit.fixedUpdate</c> for both would hide the answer. Read
        /// <c>unit.simTick</c> / <c>unit.fixedUpdate</c> call counts against <c>sim.tick</c> to confirm
        /// the flag took effect: a motor-less unit contributes one <c>unit.simTick</c> per
        /// <c>sim.tick</c>.</para>
        /// </remarks>
        public void SimTick(int tickIndex)
        {
            if (_hasTilePhysics)
            {
                return;
            }

            // A mirrored unit's whole step is the snapshot: position, health, pose and death all
            // arrive from the host. Running gravity, friction and the contact countdown here would
            // integrate a second copy of a body the host already integrated, and the two would part
            // company within a second. See ApplyMirroredState.
            if (_replicatedMirror)
            {
                return;
            }

            using (PFE.Core.Profiling.PfeProfiler.Region("unit.simTick",
                "physics: one motor-less unit's step on the sim clock. calls/calls(sim.tick) == motor-less unit count."))
            {
                StepUnit();
            }
        }

        /// <summary>
        /// One motor-less unit's step, shared by both of <i>its</i> drivers so they cannot drift apart.
        /// Its children are <c>unit.groundState</c> (tile query, then prop query) and
        /// <c>unit.propSweep</c> (the prop-impact sweep); the passes a <i>motored</i> unit shares with
        /// this one live in <see cref="RunPreMoveLifecyclePasses"/> and
        /// <see cref="RunPostMoveLifecyclePasses"/>, so this method holds only what is specific to
        /// stepping without a motor.
        ///
        /// <para><b>This is the hook a subclass overrides to add work to its own step.</b> AS3 puts
        /// such work in <c>control()</c>, which runs once per unit frame alongside <c>run()</c>;
        /// overriding a driver instead would put it on whichever clock that driver happens to be,
        /// which is the split this method exists to prevent.</para>
        /// </summary>
        protected virtual void StepUnit()
        {
            RunPreMoveLifecyclePasses(IsGrounded, VelocityPixelsPerFrame);

            ResolveGroundState();
            ApplyGravity();
            As3VelocityPixelsPerFrame = ApplyPostGravityForces(As3VelocityPixelsPerFrame, 1f);

            // AS3 `Unit.step` runs `forces()` then `control()` then `run()` (Unit.as:1806-1809), and
            // `run()` is where the brake and the position integration live. So the per-frame behaviour
            // hook sits between gravity and friction here, which is the same place: a `control()` that
            // adds to `dx`/`dy` (the NPC's fly thrust) is then damped and integrated by the same two
            // calls the oracle uses.
            TickControl();

            ApplyFriction();
            Move();

            RunPostMoveLifecyclePasses();
        }

        /// <summary>
        /// The per-frame passes every unit runs once per step, whichever driver owns that step, in the
        /// oracle's order вЂ” <c>Unit.as:1806-1809</c> plus the effect and corpse block at
        /// <c>:1836-1843</c>.
        ///
        /// <para><b>Why this is one method and not two call sequences.</b> <see cref="StepUnit"/> and
        /// <c>TilePhysicsController.StepMotor</c> each own a unit's whole step, depending on whether
        /// the unit has a motor. A pass added to only one of them is dead code on the live path, since
        /// <c>PfeDebugSettings.UnitMotor</c> is on and a motored unit never reaches
        /// <see cref="StepUnit"/> вЂ” which is exactly how a spike trap came to deal no damage while
        /// every fixture stayed green. This is the one place that sequence is written.</para>
        ///
        /// <para><b>What is deliberately not here.</b> <see cref="ResolveGroundState"/> and
        /// <see cref="TickControl"/> stay in each driver at its own position, because that position
        /// genuinely differs: a motor resolves ground from its own collision walk
        /// (<see cref="ResolveGroundStateFromMotor"/>) after the move, while a motor-less unit asks the
        /// tile query before gravity reads the answer; and AS3 puts <c>control()</c> between
        /// <c>forces()</c> and <c>run()</c>, which is between gravity and friction on the motor-less
        /// path and above the whole collision walk on the motor path. Moving either into this method
        /// would resequence one driver against the oracle.
        /// <c>MotorGroundStateLintTests</c> pins both calls on both paths.</para>
        /// </summary>
        /// <param name="isGrounded">Last step's grounded answer вЂ” AS3's <c>stay</c>. The acoustic pass
        /// reads it before this step's move can zero the velocity, so a unit that walks into a wall
        /// still reports the noise it made getting there.</param>
        /// <param name="velocityPixelsPerFrame">The velocity this step is about to act on, in AS3
        /// px/frame.</param>
            internal void RunPreMoveLifecyclePasses(bool isGrounded, Vector2 velocityPixelsPerFrame)
        {
            TickContactInvulnerability();

            // AS3 `Unit.slow`'s countdown вЂ” `if(this.slow > 0) --this.slow;` (`Unit.as:3210-3212`), one
            // of `actions()`'s counters and therefore part of this shared body. It must run BEFORE the
            // move, because the move is where the flag is read: decrementing afterwards would apply a
            // 40-frame slow for 41 frames, and doing it in only one driver would make the slow last
            // twice as long for a motored unit as for a motor-less one.
            _unitStats?.TickSlow();

            // AS3 runs the effect half of `Unit.step` inside the unit's own step (`Unit.as:3144-3158`)
            // and it is a subset of `step()`, not a separate driver вЂ” so it belongs on the shared step
            // body rather than on either driver, for exactly the reason described above: a driver-level
            // hook would put a burn on whichever clock that unit happens to use.
            TickEffects();

            // ...and the wound/stun counters, which AS3 runs in the same block, immediately after the
            // effect array's loop (`Unit.as:3160-3206`). Same reason as TickEffects for living on the
            // shared step body: the oracle's `step()` is one function and a driver-level hook would put
            // a bleed on whichever clock that unit happens to use.
            TickStatus();

            // ...and the corpse dissolve, which is the same block of AS3's `Unit.step` (`:1836-1843`:
            // `if(burn == null) animate(); else { burn.step(); if(burn.vse) exterminate(); }`). Both
            // drivers call it for the same reason they call TickEffects.
            TickCorpse();

            // ...and the acoustic half, for the same reason. It runs BEFORE the move because AS3's noise
            // block sits in the unit's own frame alongside `actions()`'s other countdowns, reading the
            // velocity the step is about to act on вЂ” a move that collides zeroes `dx`, so reading it
            // afterwards would silence every unit the moment it walked into a wall.
            TickNoise(isGrounded, velocityPixelsPerFrame);
            TickSuspicion();

            // ...and the target-side stealth half of the same frame. It reads the same velocity, and it
            // is the twin of the acoustic block: noise is how loud this unit is, stealth is how visible.
            TickStealth(velocityPixelsPerFrame);
        }

        /// <summary>
        /// The per-frame work that reads the step's settled velocity and acts on it, run once at the
        /// end of every unit step whichever driver owns it.
        ///
        /// <para><b>After the move, and that is the whole contract.</b> AS3 <c>Box.as:632</c> calls
        /// <c>attDrop</c> at the end of the box's own update, after <c>run()</c> has resolved that
        /// frame's collisions, and <c>Trap.attKorp</c> reads <c>dy</c> вЂ” so sweeping before the move
        /// would read a velocity the step has not yet acted on. Both drivers therefore call this after
        /// their own integration: <see cref="Move"/> on the motor-less path,
        /// <c>TilePhysicsController.SyncUnityPosition</c> and the boundary check on the motor path.</para>
        /// </summary>
        internal void RunPostMoveLifecyclePasses()
        {
            // Matching the oracle: the prop sweep reads a settled velocity, and it runs before the trap
            // sweep because a trap is a prop-shaped hazard the unit can also be standing on.
            SweepPropImpacts();

            // AS3 `Trap.step` (`Trap.as:147-161`) runs from the trap's own object step, which this port
            // does not have вЂ” so the unit sweeps instead, immediately after the prop sweep for the same
            // reason: `attKorp` reads `dy`, and the move is what settles it.
            SweepTrapImpacts();

            // AS3 `Unit.actions()` (`Unit.as:3218-3221`) вЂ” `if(this.t_throw > 0) --this.t_throw`.
            ThrowTicks = TickThrowTicks(ThrowTicks);
        }

        /// <summary>
        /// Advance this unit's status effects by one step вЂ” the effect half of AS3 <c>Unit.step</c>.
        ///
        /// <para><b>Public and idempotent-guarded by the caller, not by this method.</b> The motor-driven
        /// path (<c>TilePhysicsController.StepMotor</c>) calls this because it owns that unit's whole
        /// step; the motor-less paths reach it through <see cref="StepUnit"/>. Both pass the sim
        /// clock's <see cref="PFE.Core.SimClock.StepScale"/>, so the burn counts down in canonical 30 Hz
        /// frames whichever driver is running вЂ” see <c>ActiveEffectSet.Tick</c>.</para>
        ///
        /// <para>A unit with no <see cref="UnitStats"/> has no effects, which is the oracle's state for
        /// a target that is not a <c>Unit</c> at all.</para>
        /// </summary>
        public void TickEffects()
        {
            float scale = _simClock != null ? _simClock.StepScale : 1f;
            _unitStats?.TickEffects(scale);
        }

        /// <summary>
        /// This unit's own per-frame behaviour вЂ” the port's home for AS3 <c>Unit.control()</c>
        /// (<c>Unit.as:1820</c>), the virtual every unit subclass overrides to drive itself.
        ///
        /// <para><b>Why a named method and not just an override of <see cref="StepUnit"/>.</b>
        /// <c>StepUnit</c> runs only on the <i>motor-less</i> path: a unit with a
        /// <c>TilePhysicsController</c> is owned by <c>TilePhysicsController.StepMotor</c>, which is a
        /// separate driver, and <c>StepUnit</c> early-returns for it. A subclass that put its
        /// behaviour in <c>StepUnit</c> would therefore be dead the moment
        /// <c>PfeDebugSettings.UnitMotor</c> is switched on вЂ” a change that is invisible from the
        /// subclass and reads as "the NPC stopped working after an unrelated toggle". So the behaviour
        /// lives here and <b>both</b> drivers call it: <see cref="StepUnit"/> and
        /// <c>TilePhysicsController.StepMotor</c>, exactly as <see cref="TickEffects"/>,
        /// <c>TickNoise</c> and <c>TickStealth</c> already do.</para>
        ///
        /// <para><b>Order.</b> AS3 runs <c>forces()</c> в†’ <c>control()</c> в†’ <c>run()</c>
        /// (<c>Unit.as:1806-1809</c>), and <c>run()</c> is where the brake and the position write live.
        /// <see cref="StepUnit"/> therefore calls this between <see cref="ApplyGravity"/> and
        /// <see cref="ApplyFriction"/> вЂ” a subclass that adds to the velocity (the NPC's fly thrust)
        /// gets the same damping and the same integration the oracle gives it.</para>
        ///
        /// <para>The base implementation does nothing, which is the oracle's own base behaviour: the
        /// base <c>Unit</c> declares <c>control()</c> empty and every real behaviour is on a subclass.
        /// </para>
        /// </summary>
        public virtual void TickControl()
        {
        }

        // === Acoustic perception вЂ” AS3's `noise` / `makeNoise()` / `observation()` =================
        //
        // The arithmetic is all in NoiseMath; what lives here is the *state* вЂ” how loud this unit
        // currently is, and how suspicious of it the world has become.
        //
        // <b>Where the state lives (thread J, Phase 2): in a UnitWorld slot, not in fields on this
        // class.</b> The six pieces AS3 declares on `Unit`/`UnitPlayer` вЂ” noise, noise_t, the
        // landing-edge pair, obs/isObs and the target-side visibility group вЂ” moved into
        // <see cref="UnitStealthData"/> as one domain, and this class is a forwarding facade over
        // the slot its handle names. What stays here is the handle itself and the fallback copy a
        // unit keeps when its loop carries no world вЂ” the same pushed-seam-or-local contract as
        // <see cref="PFE.Core.SimLoop.UnitDrives"/>, so a bare `new SimLoop` fixture exercises
        // every path below without standing up a world. The *suspicion* meter is the one piece
        // AS3 declares on a subclass (`UnitPlayer`) rather than on `Unit`, and the note on
        // <see cref="Suspicion"/> says why it rides on every unit anyway.

        /// <summary>
        /// The slot this unit's stealth/noise/suspicion record lives in вЂ” acquired when the drive
        /// registers (see <see cref="RegisterSimDrive"/>), released when it unregisters, invalid
        /// whenever there is no world to name a slot in. Never replicated; it names host-local
        /// storage. The handle names THREE domains, not one: the corpse block
        /// (<see cref="CorpseData"/>) and the replicated unit record (<see cref="SimData"/>) share
        /// it, because all three belong to the same drive lifecycle вЂ” one controller, one slot,
        /// released once.
        /// </summary>
        [LocalOnly(Note = "UnitWorld slot handle; names host-local sim storage, never replicated")]
        private UnitHandle _stealthHandle;

        /// <summary>
        /// The fallback copy of the stealth record for a unit whose loop carries no
        /// <see cref="UnitWorld"/> вЂ” every offline fixture's situation. Initialised to the same
        /// <see cref="UnitStealthData.Default"/> a fresh world slot starts at, so the two storage
        /// paths are indistinguishable through the public surface.
        /// </summary>
        [LocalOnly(Note = "Fixture fallback store for the stealth domain; see PFE.Core.SimLoop.UnitWorld")]
        private UnitStealthData _localStealth = UnitStealthData.Default;

        /// <summary>
        /// The read/write view of this unit's stealth record вЂ” the world slot when one is pushed,
        /// the local fallback otherwise. <b>Borrowed, not stored:</b> callers hold the ref for one
        /// mutation block and re-acquire it on the next access, so nothing can hold a ref past a
        /// release.
        /// </summary>
        private ref UnitStealthData StealthData
        {
            get
            {
                UnitWorld world = StealthWorld;
                if (world == null)
                {
                    return ref _localStealth;
                }

                EnsureStealthSlot(world);
                return ref world.Access(_stealthHandle);
            }
        }

        /// <summary>The world this unit's stealth slot lives in вЂ” the same pushed seam the drive
        /// lanes travel on, so a unit and its state are always in the same place.</summary>
        private UnitWorld StealthWorld => _simLoop != null ? _simLoop.UnitWorld : null;

        /// <summary>
        /// Binds this unit's live record to the shared <see cref="UnitWorld"/> <b>without</b> turning
        /// on the fixed-step drive вЂ” the storage half of <see cref="AttachSimulation"/>, separated
        /// from the ticking half.
        ///
        /// <para><b>Why the two halves must be separable.</b> The snapshot projector reads unit
        /// records out of the world's dense slot array, and <see cref="SimData"/> only lands in a
        /// slot when this unit knows its loop. <see cref="AttachSimulation"/> was the only writer of
        /// that field, and the map bridge calls it behind <c>SimTickUnits || UnitMotor</c> вЂ” both
        /// default <b>false</b>. So on a default build every NPC kept its record in the private
        /// <see cref="_localSim"/> fallback, the world held only the units attached unconditionally
        /// (the local player and the peer body), and the projector reported exactly what play-test #9
        /// showed: <c>live=7 sync=7 noId=0</c> вЂ” every unit identified and stamped вЂ” while
        /// <c>id=2 unattr=1 projUnits=1</c>, i.e. two units in the world and one on the wire. The
        /// other five were invisible to every peer for the whole session, with no counter saying so,
        /// because nothing was ever skipped: they simply were not in the array.</para>
        ///
        /// <para><b>Why binding is not the same as driving.</b> This method never touches
        /// <see cref="_simAttached"/> or <see cref="_simClock"/> and never registers a drive, so
        /// <see cref="SimDriven"/> stays false and the unit keeps stepping on the legacy
        /// <c>FixedUpdate</c> path. Only the storage moves. Enabling the drive from here would change
        /// every unit's cadence from Unity's 50 Hz to the sim's 30 Hz, which is exactly the A/B the
        /// <c>SimTickUnits</c> flag exists to gate вЂ” a projection fix must not silently become a
        /// gameplay change.</para>
        ///
        /// <para><b>The fallback record is copied in, not dropped.</b> A retroactive bind (a room
        /// built before the loop was handed over) already stamped identity and definition into
        /// <see cref="_localSim"/>; switching the accessor to a fresh slot without copying would
        /// discard them and turn a correctly identified unit back into a hash-0 one.</para>
        /// </summary>
        public void BindSimWorld(PFE.Core.SimLoop loop)
        {
            if (loop == null)
            {
                return;
            }

            UnitWorld world = loop.UnitWorld;
            if (world == null)
            {
                return;
            }

            if (_simLoop == null)
            {
                _simLoop = loop;
            }

            if (_stealthHandle.IsValid)
            {
                return;
            }

            _stealthHandle = world.Acquire();
            if (_stealthHandle.IsValid)
            {
                world.AccessUnit(_stealthHandle) = _localSim;
            }
        }

        /// <summary>Idempotent acquire of the stealth slot. Called from drive registration so the
        /// slot exists before the first tick, and defensively from the data accessor so a unit
        /// whose world arrived after its registration still lands in a slot.</summary>
        private void EnsureStealthSlot(UnitWorld world)
        {
            if (!_stealthHandle.IsValid)
            {
                _stealthHandle = world.Acquire();
            }
        }

        /// <summary>The release half of <see cref="EnsureStealthSlot"/> вЂ” called from drive
        /// unregistration. A unit whose loop is already gone never had a slot in the only world
        /// that matters, and the fallback copy needs no cleanup.</summary>
        private void ReleaseStealthSlot()
        {
            UnitWorld world = StealthWorld;
            if (world != null && _stealthHandle.IsValid)
            {
                world.Release(ref _stealthHandle);
            }
        }

        /// <summary>How loud this unit currently is вЂ” AS3 <c>Unit.noise</c>.</summary>
        public int Noise => StealthData.Noise;

        /// <summary>
        /// This unit's base noise while running вЂ” AS3 <c>Unit.noiseRun</c>, from the definition's
        /// <c>noiseRun</c> (XML <c>&lt;vis noise='вЂ¦'/&gt;</c>).
        ///
        /// <para><b>Virtual because the oracle has ONE field, and the player's is written by a
        /// skill.</b> <c>Unit.noiseRun</c> is declared at <c>Unit.as:472</c> (200), seeded from the
        /// definition, and then overwritten by <c>Pers.setSkillParam</c>'s <c>this.gg[id] = v</c> path вЂ”
        /// the sneak skill's <c>&lt;sk id='noiseRun' v0='300' vd='-60'/&gt;</c> lands there. The port
        /// split that one field in two (definition here, <c>CharacterStats</c> there), which left the
        /// stat with no reader; <see cref="Entities.Player.PlayerController"/> overrides this to read
        /// the stat, and the two potions that write <c>noiseRun</c> reach perception through it.
        /// </para>
        /// </summary>
        public virtual int NoiseRun => _stats != null ? _stats.noiseRun : NoiseMath.DefaultNoiseRun;

        /// <summary>
        /// AS3 <c>Unit.activateTrap</c> (<c>Unit.as:430</c>, default <b>2</b>) вЂ” whether this unit sets
        /// traps off: <c>0</c> never, <c>1</c> tripwires and lasers but not a bear trap, <c>2</c>
        /// everything.
        ///
        /// <para><b>Virtual for the same reason as <see cref="NoiseRun"/>.</b> The oracle keeps this on
        /// the unit and writes it from <c>Pers</c>: <c>defaultParams</c> seeds the player at 2
        /// (<c>Pers.as:893</c>) and an effect can multiply it to 0 вЂ” which is exactly what
        /// <c>potion_shadow</c> does. The port had the value only on the definition, so the player's
        /// <c>&lt;sk id='activateTrap'&gt;</c> had nowhere to land and a shadowed player still armed
        /// every mine. <see cref="Entities.Player.PlayerController"/> overrides it from the stat.
        /// </para>
        /// </summary>
        public virtual int ActivateTrap => _stats != null ? _stats.activateTrap : 2;

        /// <summary>
        /// This unit's hearing multiplier вЂ” AS3 <c>Unit.ear</c>. <b>0 means stone deaf</b>, which is what
        /// every small robot in the roster authors.
        /// </summary>
        public float Ear => _stats != null ? _stats.ear : NoiseMath.DefaultEar;

        /// <summary>
        /// This unit's observation power вЂ” AS3 <c>Unit.observ</c>, the <c>obs</c> attribute. Multiplies
        /// how fast this unit builds suspicion of a target; it is <b>not</b> a sight range.
        ///
        /// <para>The tier-4 hero branch adds a flat <c>+8</c> (<c>Unit.as:1666</c>), which is why this
        /// sums an instance bonus rather than returning the row value; the level pass adds
        /// <c>min(level * 0.6, 15)</c> (<c>:1613</c>) through a second bonus, so a starred unit in a
        /// deep room carries both.</para>
        /// </summary>
        public float ObservationPower =>
            (_stats != null ? _stats.observationRange : 0f)
            + _eliteObservationBonus
            + _levelObservationBonus;

        /// <summary>
        /// This unit's sight-<b>range</b> scale вЂ” AS3 <c>Unit.vision</c> (<c>unit/Unit.as:484</c>), the
        /// last factor in <c>look()</c>'s range product (<c>:4587</c>).
        ///
        /// <para><b>Not <see cref="ObservationPower"/>.</b> <c>vision</c> scales how <i>far</i> this
        /// unit can see; <c>observ</c> scales how <i>fast</i> it becomes suspicious of what it sees.
        /// Two authored rows set it (0.8 and 0.3) and the rest keep the neutral 1.</para>
        ///
        /// <para><b>Runtime writes override the row.</b> <c>UnitSpriteBot.setNull(true)</c> sets
        /// <c>vision = 0.3</c> and <c>zlo()</c> sets <c>vision = 1</c> (<c>UnitSpriteBot.as:60</c>,
        /// <c>:88</c>), so the mutable <c>vision</c> field needs a per-instance override rather than
        /// mutating the shared definition.</para>
        /// </summary>
        public float VisionPower => _visionOverride ?? (_stats != null ? _stats.vision : 1f);

        [Authoritative(Note = "AS3 Unit.vision runtime write (UnitSpriteBot setNull/zlo); host-owned Sim truth (F-02)")]
        private float? _visionOverride;

        /// <summary>
        /// Set AS3's runtime <c>Unit.vision</c> override вЂ” <c>UnitSpriteBot.setNull(true)</c>
        /// (<c>:60</c>) and <c>zlo()</c> (<c>:88</c>). The caller also refreshes
        /// <c>EnemySensors.VisionPower</c>, which is the cached copy perception reads.
        /// </summary>
        public void SetVisionPowerOverride(float vision)
        {
            _visionOverride = vision;
        }

        /// <summary>
        /// Whether this unit is a machine for the status guards вЂ” AS3's
        /// <c>this.mech || this.opt.robot</c>.
        ///
        /// <para><b>One accessor, two oracle flags, and both are needed.</b> Every <c>dopEffect</c>
        /// guard that refuses a wound uses <c>!this.mech</c> (<c>Unit.as:3780-3827</c>), and the
        /// contusion/stun comments read <c>!this.opt.robot &amp;&amp; !this.mech</c>
        /// (<c>:3763</c>, <c>:3810</c>) вЂ” so a machine of either kind must answer <c>true</c> here.
        /// The <b>Robot family</b> question is a different one and is answered by
        /// <see cref="Family"/>, which reads only <c>opt.robot</c>
        /// (<see cref="PFE.Data.Definitions.UnitDefinition.isMechanical"/>); the electrical stun and
        /// the Robot Expert perk use that one.</para>
        ///
        /// <para>Folding them the other way вЂ” making <c>mech</c>-only units Robot-family вЂ” would give
        /// <c>thunderhead</c>, <c>mwall</c>, <c>scythe</c> and the traps a Robot Expert multiplier the
        /// oracle never grants, and would let an EMP stun them, which <c>:3751</c>'s
        /// <c>opt.robot</c> test refuses.</para>
        /// </summary>
        public bool IsMechanical => _stats != null && (_stats.isMechanical || _stats.isMech);

        /// <summary>
        /// The creature-family projection вЂ” AS3 <c>Unit.opt</c>'s <c>pony</c>, <c>zombie</c>,
        /// <c>robot</c>, <c>insect</c>, <c>monster</c> and <c>alicorn</c> flags
        /// (<c>Unit.as:1376-1401</c>), read by <c>Unit.damage()</c> against the attacker's
        /// <c>Pers.dam*</c> terms (<c>:3533-3562</c>).
        ///
        /// <para><b><c>Robot</c> is <c>opt.robot</c> only.</b> The nearby <c>mech</c> class flag is
        /// deliberately not folded in: it has no <c>Pers.dam*</c> term in the oracle, and the Robot
        /// Expert perk must not apply to <c>thunderhead</c>, <c>mwall</c>, <c>scythe</c> or the traps.
        /// <see cref="IsMechanical"/> answers the broader status-guard question
        /// (<c>mech || opt.robot</c>); this property answers the family question.</para>
        /// </summary>
        public UnitFamily Family
        {
            get
            {
                if (_stats == null) return UnitFamily.None;

                UnitFamily family = UnitFamily.None;
                if (_stats.isPony) family |= UnitFamily.Pony;
                if (_stats.isZombie) family |= UnitFamily.Zombie;
                if (_stats.isMechanical) family |= UnitFamily.Robot;
                if (_stats.isInsect) family |= UnitFamily.Insect;
                if (_stats.isMonster) family |= UnitFamily.Monster;
                if (_stats.isAlicorn) family |= UnitFamily.Alicorn;
                return family;
            }
        }

        /// <summary>
        /// The suspicion meter вЂ” AS3's <c>obs</c>/<c>isObs</c> pair. See
        /// <see cref="UnitStealthData.Suspicion"/> for why it rides on every unit rather than only
        /// the player's subclass: the sensor loop sees a <c>UnitController</c>, so the meter has to
        /// be reachable from here. Non-player units simply never accumulate any, because nothing
        /// calls <see cref="AddSuspicion"/> for them вЂ” which is the same statement AS3 makes by
        /// declaring the field on <c>UnitPlayer</c>.
        /// </summary>
        public NoiseMath.Observation Suspicion => StealthData.Suspicion;

        /// <summary>
        /// AS3 <c>UnitPlayer.maxObs = 20</c> вЂ” the value <see cref="Suspicion"/> commits at.
        /// </summary>
        public float MaxSuspicion => NoiseMath.DefaultMaxObservation;

        /// <summary>
        /// Ticks remaining on the "this unit made a sound" ripple cooldown вЂ” AS3 <c>Unit.noise_t</c>.
        /// Read by the F3 overlay; the in-world ripple AS3 emits from <c>makeNoise</c> is still not
        /// ported (recorded as an open item rather than quietly dropped).
        /// </summary>
        public int NoiseRippleTicks => StealthData.NoiseRippleTicks;

        /// <summary>
        /// AS3 <c>Unit.makeNoise(param1, param2)</c> вЂ” raise this unit's noise to at least
        /// <paramref name="amount"/>, and restart the ripple cooldown if it is due.
        ///
        /// <para><b>Public, because the two loudest things in the game are not movement.</b> Weapon fire
        /// (<c>Unit.crash()</c> в†’ <c>makeNoise(weap.noise, true)</c>) and doors
        /// (<c>makeNoise(pers.noiseDoorOpen, true)</c>) both reach it from outside the unit's own step,
        /// and both are authored 300вЂ“800 in the data вЂ” louder than any sprint. Movement calls it from
        /// <see cref="TickNoise"/>.</para>
        /// </summary>
        /// <param name="amount">The sound's radius contribution. Non-positive is ignored entirely.</param>
        /// <param name="isEvent">
        /// AS3's <c>param2</c> вЂ” <c>true</c> for a discrete event (a gunshot, a landing, a door), which
        /// is allowed to restart the ripple inside the cooldown's last third. A continuous source
        /// (footsteps) passes <c>false</c> and gets one ripple per 30 ticks.
        /// </param>
        public void MakeNoise(int amount, bool isEvent = false)
        {
            if (amount <= 0)
            {
                // AS3 returns before touching noise_t, so a silent call is not even a quiet ripple.
                return;
            }

            ref UnitStealthData data = ref StealthData;
            data.Noise = NoiseMath.MakeNoise(data.Noise, amount);

            // Note the ripple cooldown is refreshed whether or not the value actually rose: AS3's
            // `if(this.noise < param1)` guard covers only the assignment, and the `noise_t` block below
            // it is unconditional. A quiet footstep during a gunshot therefore still re-arms the
            // ripple вЂ” which is what makes the ripple read as "sound here", not "loudest sound here".
            if (NoiseMath.ShouldRefreshNoiseRipple(data.NoiseRippleTicks, isEvent))
            {
                data.NoiseRippleTicks = NoiseMath.NoiseRippleTicks;

                // AS3 emits INSIDE this block (`Unit.as:3250-3264`), so the ripple and the cooldown
                // are one event: the ring is drawn on the tick the counter is re-armed and never
                // otherwise. Emitting beside the block would draw one per footstep.
                TryEmitNoiseRipple(amount);
            }
        }

        /// <summary>
        /// Draw the off-screen noise ripple вЂ” the display half of
        /// <see cref="NoiseRippleRules.ShouldEmit"/>, which owns every decision.
        ///
        /// <para>Silent in three cases, all of them correct rather than errors: no particle emitter (a
        /// headless fixture), no fog probe (a room with fog off, where the oracle's <c>getTileVisi</c>
        /// is also "visible"), and the two gates the rule rejects.</para>
        /// </summary>
        private void TryEmitNoiseRipple(int amount)
        {
            if (_particleEmitter == null || IsPlayer)
            {
                return;
            }

            float? visibility = _noiseVisibilityProbe != null
                ? _noiseVisibilityProbe(WorldPosition)
                : null;

            RoomInstance room = Room;
            if (!NoiseRippleRules.ShouldEmit(
                    IsPlayer,
                    room != null && room.isActive,
                    visibility.HasValue,
                    visibility ?? 1f,
                    amount))
            {
                return;
            }

            // Pixels, because that is what EmitParticle takes; WorldPosition is Unity world units.
            var centrePixels = new Vector2(
                WorldPosition.x * TileQueryConstants.UnitToPixel,
                WorldPosition.y * TileQueryConstants.UnitToPixel);

            EmitParticle(NoiseRippleRules.ParticleId, centrePixels, new PFE.Systems.Particles.ParticleSpec
            {
                RX = NoiseRippleRules.RadiusPixels,
                RY = NoiseRippleRules.RadiusPixels,
                Alpha = NoiseRippleRules.Alpha(amount),
            });
        }

        /// <summary>
        /// One step of AS3's acoustic bookkeeping: the decay, the landing edge, and the movement noise.
        ///
        /// <para><b>Both facts are parameters because the two drivers disagree about where they live.</b>
        /// A motor-driven unit's groundedness and velocity belong to its
        /// <c>TilePhysicsController</c>; a motor-less unit's belong to this class. AS3 has one answer
        /// because it has one <c>run()</c>. Passing them in keeps the arithmetic in one place without
        /// making this class reach for a motor it may not have вЂ” and it is why this is not simply
        /// another parameterless <c>TickEffects()</c>.</para>
        ///
        /// <para><b>The landing is detected as an edge, one step late.</b> AS3 knows the impact
        /// <c>dy</c> because the shelf check that finds the ground is inside the same <c>run()</c> that
        /// integrated the fall. The port resolves groundedness before the move and zeroes the velocity
        /// during it, so by the time the edge is visible the speed is gone вЂ” hence
        /// <c>NoiseFallSpeedPixelsPerFrame</c> on the stealth record, which remembers the last airborne
        /// speed. One
        /// step of latency on a sound cue, and it means the value is the speed on the step <i>before</i>
        /// contact rather than at it, which is the same number for any constant-acceleration fall.</para>
        /// </summary>
        /// <param name="grounded">This driver's grounded state вЂ” AS3's <c>stay</c>.</param>
        /// <param name="velocityPixelsPerFrame">
        /// This driver's velocity in px/frame вЂ” the same quantity AS3's <c>dx</c>/<c>dy</c> hold. The
        /// sign convention differs between the drivers (the motor works in AS3's Y-down pixels, a
        /// motor-less unit's <c>_velocity</c> is Unity's Y-up units/s), which is why both thresholds
        /// compare magnitudes.
        /// </param>
        public void TickNoise(bool grounded, Vector2 velocityPixelsPerFrame)
        {
            ref UnitStealthData data = ref StealthData;

            if (grounded && !data.NoiseWasGrounded)
            {
                int landing = NoiseMath.LandingNoise(NoiseRun, data.NoiseFallSpeedPixelsPerFrame);
                if (landing > 0)
                {
                    MakeNoise(landing, isEvent: true);
                }
            }

            if (!grounded)
            {
                data.NoiseFallSpeedPixelsPerFrame = velocityPixelsPerFrame.y;
            }

            data.NoiseWasGrounded = grounded;

            data.Noise = NoiseMath.TickNoise(data.Noise);
            data.NoiseRippleTicks = NoiseMath.TickNoiseRipple(data.NoiseRippleTicks);

            int movement = NoiseMath.MovementNoise(NoiseRun, velocityPixelsPerFrame.x, grounded);
            if (movement > 0)
            {
                MakeNoise(movement);
            }
        }

        /// <summary>
        /// One step of the suspicion meter вЂ” AS3 <c>UnitPlayer</c>'s
        /// <c>if(obs &gt; 0 &amp;&amp; isObs &lt;= 0) obs -= minusObs;</c> and its hold countdown.
        ///
        /// <para>Called for every unit rather than only for the player, because "who is a target" is a
        /// question the sensors answer, not this class вЂ” see <see cref="Suspicion"/>. A unit nobody
        /// observes simply keeps a meter at zero, and ticking a zero costs two comparisons.</para>
        /// </summary>
        public void TickSuspicion()
        {
            ref UnitStealthData data = ref StealthData;
            data.Suspicion = NoiseMath.TickObservation(data.Suspicion);
        }

        /// <summary>
        /// Add to the suspicion meter вЂ” AS3 <c>UnitPlayer.observation(amount)</c>. Returns the meter's
        /// value after the add.
        /// </summary>
        /// <param name="amount">
        /// An already-scaled, non-negative intensity. The oracle's <c>observation()</c> does its
        /// <c>sneak</c>/<c>demask</c>/<c>stealthMult</c> scaling before this point; the port has no
        /// those inputs yet, so callers pass the raw sensor intensity and the scaling is an open item.
        /// </param>
        public float AddSuspicion(float amount)
        {
            ref UnitStealthData data = ref StealthData;
            data.Suspicion = NoiseMath.AddObservation(data.Suspicion, amount, MaxSuspicion);
            return data.Suspicion.Value;
        }

        /// <summary>
        /// AS3 <c>obs &gt;= maxObs</c> вЂ” whether the world has seen or heard enough of this unit to
        /// commit to it.
        /// </summary>
        /// <remarks>
        /// <b>There is deliberately no <c>ClearSuspicion()</c>.</b> The oracle never assigns <c>obs</c>
        /// back to zero anywhere вЂ” the only writes are the accumulator, the ceiling clamp and the decay
        /// (<c>:142187-142194</c>, <c>:140155-140157</c>). A reset method would look like housekeeping
        /// and would quietly delete a real mechanic: after a fight, the player stays "hot" for as long
        /// as the meter takes to drain (20 units at 0.1/tick в‰€ 6.7 s), which is why the original is
        /// hard to re-hide from immediately after being seen. Draining is the reset.
        /// </remarks>
        public bool IsObserved => NoiseMath.IsObserved(StealthData.Suspicion, MaxSuspicion);

        // === Stealth вЂ” AS3's target-side `visibility` / `stealthMult` / `demask` =====================
        //
        // The arithmetic is in StealthMath; the state rides on the same stealth record as the
        // acoustic half above (see the migration note there), so what lives here is only the
        // forwarding readers. AS3 declares the pieces on `Unit` (`visibility`, `stealthMult`,
        // `demask`, `detecting`) and on `UnitPlayer` (`lurked`, `isSit`), and the two readers already
        // hold a `UnitController`: `EnemySensors.Evaluate` takes `IReadOnlyList<UnitController>`, and
        // `AddSuspicion` is on this class.
        //
        // A unit that is not the player keeps the neutral state (visibility 2000, stealthMult 1,
        // demask 0, detecting 80). That is what makes the sensors' new per-target sight range equal the
        // old flat `VisionRangePixels` for every existing target вЂ” the calibration is named in
        // StealthMath.ReferenceVisibility rather than hidden here.

        /// <summary>
        /// The whole target-side stealth state вЂ” AS3's <c>visibility</c>/<c>stealthMult</c>/<c>demask</c>
        /// group. Handed out as one value so a reader sees a consistent snapshot.
        /// </summary>
        public StealthMath.StealthState Stealth => StealthData.Stealth;

        /// <summary>AS3 <c>Unit.visibility</c> вЂ” how large this unit looks to a searcher.</summary>
        public int Visibility => StealthData.Stealth.Visibility;

        /// <summary>AS3 <c>Unit.stealthMult</c> вЂ” the cloak multiplier (1, or 0.2 while cloaked).</summary>
        public float StealthMult => StealthData.Stealth.StealthMult;

        /// <summary>AS3 <c>Unit.demask</c> вЂ” the anti-stealth reveal from acting, 0вЂ¦200.</summary>
        public float Demask => StealthData.Stealth.Demask;

        /// <summary>
        /// AS3 <c>Unit.detecting</c> вЂ” the radius inside which an observer sees this unit regardless of
        /// facing. <b>0 while lurking or cloaked</b>, which deletes the point-blank tier.
        /// </summary>
        public int Detecting => StealthData.Stealth.Detecting;

        /// <summary>AS3 <c>UnitPlayer.lurked</c> вЂ” in cover.</summary>
        public bool Lurked => StealthData.Stealth.Lurked;

        /// <summary>AS3 <c>Unit.isSit</c> вЂ” resting.</summary>
        public bool IsSit => StealthData.Stealth.IsSit;

        /// <summary>
        /// AS3 <c>Pers.visiMult</c> вЂ” the armour/perk concealment multiplier. <b>Scales the suspicion
        /// contribution only, never the sight range</b> (<c>visiMult</c> appears nowhere in
        /// <c>unit/Unit.as</c>). Overridden by the player once the <c>Armor.sneak</c> channel exists;
        /// neutral here.
        /// </summary>
        protected virtual float StealthVisiMultSource => StealthMath.DefaultVisiMult;

        /// <summary>
        /// AS3 <c>Unit.stealthMult</c> вЂ” the cloak multiplier.
        ///
        /// <para><b>Not yet overridden by anything.</b> The hook exists so <c>PlayerController</c> can
        /// read <c>CharacterStats.stealthMult</c> вЂ” which the <c>stealth</c> effect writes вЂ” but nothing
        /// overrides it today, so every unit is neutral (1) and the cloak effect does not reach
        /// perception yet. That is the `stealth`-effect work item, not an oversight; see
        /// <c>docs/StealthSystem/03_GAP_LEDGER.md</c> В§0.</para>
        /// </summary>
        protected virtual float StealthMultSource => StealthMath.DefaultStealthMult;

        /// <summary>
        /// AS3 <c>Pers.sneakLurk</c> вЂ” the flat subtraction applied while lurking/sitting. Neutral here
        /// (the oracle's declaration, <c>unit/Pers.as:311</c>); <c>PlayerController</c> overrides it from
        /// <c>CharacterStats.sneakLurk</c>.
        /// </summary>
        /// <remarks>
        /// <b>The value that actually applies is 2.5, not 5.</b> <c>Pers.defaultParams()</c> never
        /// assigns <c>sneakLurk</c>, so the declaration's 5 survives only until the skill pass runs вЂ”
        /// and <c>&lt;skill id='sneak'&gt;</c>'s row <c>&lt;sk id='sneakLurk' v0='2.5' vd='0.5'/&gt;</c>
        /// has no <c>ref</c>, so it <i>assigns</i> <c>2.5 + 0.5В·tier</c> on every recompute
        /// (<c>AllData.as:5281</c>). Since <c>SeedSkillIds</c> puts every authored skill in the table at
        /// 0, that assignment always runs. The constant here is therefore only the pre-recompute
        /// value вЂ” which is why it is the declaration and not 2.5.
        /// </remarks>
        protected virtual float SneakLurkSource => StealthMath.DefaultSneakLurk;

        /// <summary>
        /// AS3 <c>UnitPlayer.lurked</c> вЂ” in cover, set by the <c>lurk()</c> verb and cleared by the
        /// per-tick exit block (<c>unit/UnitPlayer.as:1038-1055</c>). Neutral (false) here;
        /// <c>PlayerController</c> overrides it from its lurk controller.
        ///
        /// <para>Zeroes <c>detecting</c> and halves <c>visibility</c> (<c>StealthMath.Detecting</c>,
        /// <c>StealthMath.Visibility</c>) вЂ” the strongest single lever in the stealth model, and the
        /// reason the verb is worth porting at all.</para>
        /// </summary>
        protected virtual bool StealthLurkedSource => false;

        /// <summary>
        /// AS3 <c>Unit.isSit</c> вЂ” crouched. Neutral (false) here; <c>PlayerController</c> overrides it
        /// from <c>PlayerLocomotionController.IsCrouching</c>.
        ///
        /// <para><b>Only a fifth of lurking</b> вЂ” <c>observation()</c> subtracts
        /// <c>sneakLurk / 5</c> while sitting (<c>unit/UnitPlayer.as:3131</c>) and nothing else. It does
        /// <i>not</i> touch <c>visibility</c> or <c>detecting</c>, which is why crouching behind a wall
        /// is not the same as taking cover.</para>
        /// </summary>
        protected virtual bool StealthSitSource => false;

        /// <summary>
        /// AS3 <c>levit &gt; 0</c> вЂ” the player's levitation, one of the two per-tick <c>demask</c>
        /// writers (<c>unit/UnitPlayer.as:1113-1116</c>). Neutral here; <c>PlayerController</c> overrides
        /// it from <c>PlayerLocomotionController.IsLevitating</c>.
        /// </summary>
        protected virtual bool StealthLevitatingSource => false;

        /// <summary>
        /// AS3 <c>this.teleObj</c> вЂ” the player holding an object telekinetically, the other per-tick
        /// <c>demask</c> writer (<c>unit/UnitPlayer.as:1239-1242</c>). Neutral here;
        /// <c>PlayerController</c> overrides it from <c>PlayerTelekinesisController.IsHoldingObject</c>.
        /// </summary>
        protected virtual bool StealthTelekinesisSource => false;

        /// <summary>
        /// One step of the target-side stealth state вЂ” AS3's <c>UnitPlayer</c> per-tick block
        /// (<c>unit/UnitPlayer.as:1089-1132</c>) plus <c>Unit</c>'s demask decay
        /// (<c>unit/Unit.as:3139-3142</c>).
        ///
        /// <para><b>Called from the same two places <see cref="TickNoise"/> is, and for the same reason
        /// it takes its velocity as a parameter.</b> A motor-driven unit never reaches
        /// <c>StepUnit</c> вЂ” the motor owns that unit's whole step вЂ” so both drivers must call this, or
        /// it is dead on the live path. <c>MotorGroundStateLintTests</c> pins that pair, because that is
        /// exactly how the trap sweep came to deal no damage.</para>
        ///
        /// <para>The stat-derived multipliers are refreshed here rather than at their source because the
        /// effect system writes <c>CharacterStats</c> on its own schedule; reading them once per step is
        /// what makes a cloak take effect on the tick it is applied.</para>
        /// </summary>
        /// <param name="velocityPixelsPerFrame">
        /// This driver's velocity in AS3 px/frame вЂ” the quantity AS3's <c>dx</c>/<c>dy</c> hold. The
        /// sign convention differs between drivers, which is why every threshold in
        /// <see cref="StealthMath"/> compares magnitudes.
        /// </param>
        public void TickStealth(Vector2 velocityPixelsPerFrame)
        {
            ref UnitStealthData data = ref StealthData;
            StealthMath.StealthState stealth = data.Stealth;
            stealth.VisiMult = StealthVisiMultSource;
            stealth.StealthMult = StealthMultSource;
            stealth.SneakLurk = SneakLurkSource;

            // Posture is written BEFORE Tick, not after: Tick reads both flags to derive
            // `visibility` and `detecting`, so a flag written afterwards would be a frame late вЂ” and
            // the frame that matters is the one the player presses the key on.
            stealth.Lurked = StealthLurkedSource;
            stealth.IsSit = StealthSitSource;

            data.Stealth = StealthMath.Tick(
                stealth,
                velocityPixelsPerFrame.x,
                velocityPixelsPerFrame.y,
                levitating: StealthLevitatingSource,
                telekinesisHolding: StealthTelekinesisSource);
        }

        /// <summary>
        /// Raise this unit's <c>demask</c> вЂ” AS3's "you just did something loud" reveal. This is the
        /// <b>event</b> half of the demask writers, reached from their own call sites exactly as AS3
        /// reaches them: <c>weapon/Weapon.as:1575-1578</c> on firing, <c>unit/Unit.as:3765-3768</c> on
        /// taking a hit. (The per-tick writers вЂ” fast move, levitation, telekinesis вЂ” live in
        /// <see cref="StealthMath.Tick"/> instead, because AS3 runs them inside the step block.)
        ///
        /// <para><b>Raise-only, never assign.</b> Every oracle write is guarded by
        /// <c>if(demask &lt; X) demask = X;</c>, so a footstep during a gunshot cannot shorten the
        /// reveal вЂ” the same shape as <see cref="MakeNoise"/>, and for the same reason. See
        /// <see cref="StealthMath.RaiseDemask"/>.</para>
        /// </summary>
        /// <param name="amount">The value to raise to. Non-positive is ignored.</param>
        public void RaiseDemask(float amount)
        {
            ref UnitStealthData data = ref StealthData;
            StealthMath.StealthState stealth = data.Stealth;
            stealth.Demask = StealthMath.RaiseDemask(stealth.Demask, amount);
            data.Stealth = stealth;
        }

        /// <summary>
        /// The take-a-hit reveal вЂ” AS3 <c>Unit.as:3765-3768</c>:
        /// <c>if(this.demask &lt; 200) this.demask = 200;</c>.
        ///
        /// <para><b>A flat <see cref="StealthMath.DemaskMax"/>, not scaled by <c>visiMult</c>.</b> Of
        /// the five demask writers only the fast-move one is damped by stealth gear
        /// (<c>StealthMath.MovementDemask</c>); a wound is not, which is the whole anti-stealth design вЂ”
        /// a cloaked player who gets shot becomes findable for 40 ticks (~1.3 s) regardless of what they
        /// are wearing.</para>
        ///
        /// <para><b>Both damage entry points call this.</b> The oracle has one <c>damage()</c>; the port
        /// has <see cref="TakeDamage"/> (raw HP) and <see cref="ApplyDamage"/> (a resolved outcome with
        /// armour, resistances and a damage number). Adding it to one and not the other would make the
        /// reveal depend on <i>which</i> pipeline the hit came through вЂ” a burn tick would reveal and a
        /// bullet would not, or the reverse.</para>
        /// </summary>
        private void RaiseDamageDemask()
        {
            RaiseDemask(StealthMath.DemaskMax);
        }

        // === Wound / stun counters вЂ” AS3's `cut`, `poison`, `stun` and `t_hp` ====================
        //
        // Three plain fields on the oracle's `Unit` (`Unit.as:128`, `:130`, `:390`) plus the shared
        // cadence `t_hp`, ticked inside `Unit.step` (`:3160-3206`). They are NOT effects вЂ” no
        // definition, no level, no duration вЂ” which is why they live beside the effect set rather
        // than in it; see `UnitStatusMath`.
        //
        // **Why a field here and not a `UnitWorld` slot.** The stealth domain moved into the world
        // store when a batched driver needed to walk it (thread J, Phase 2). Nothing walks wound
        // counters: they are read by the unit that owns them (its own tick, its own HUD row) and
        // written by the damage path that just hit that same unit. A slot would add a handle, a
        // lifecycle and a fallback copy to buy an iteration nobody performs, and the replication
        // record that would eventually want one (`SimUnitState`) is hostв†’client for health and pose
        // only. If a later pass needs to sweep statuses, that is when the domain moves вЂ” not before.

        /// <summary>
        /// This unit's <c>cut</c>/<c>poison</c>/<c>stun</c> counters and their cadence. Advanced by
        /// <see cref="TickStatus"/>, written by <see cref="AccumulateWound"/> and
        /// <see cref="SetStun"/>, read by the HUD strip and the PipBuck's health and clinic rows.
        /// </summary>
        [LocalOnly(Note = "Host-local status counters; derived from damage, not replicated")]
        private UnitStatusData _status = UnitStatusData.Default;

        /// <summary>
        /// The counters as the rest of the game reads them. A copy: the mutators are
        /// <see cref="AccumulateWound"/> and <see cref="SetStun"/>, so a caller cannot assign a value
        /// that skipped <see cref="UnitStatusMath"/>'s rules.
        /// </summary>
        public UnitStatusData Status => _status;

        /// <summary>
        /// Whether this unit's AI is currently locked by a stun вЂ” AS3's <c>if(stun)</c> at the top of
        /// every archetype's <c>control()</c>.
        ///
        /// <para><b>The player is never locked.</b> <c>UnitPlayer.control()</c> (<c>:2077</c>) has no
        /// <c>stun</c> test; the counter still runs and still emits, but the player keeps moving. That
        /// asymmetry is the oracle's and is the reason this is a query rather than an input gate.</para>
        /// </summary>
        public bool IsStunned => _status.Stun > 0;

        /// <summary>
        /// <c>this.cut += amount</c> / <c>this.poison += amount</c> вЂ” the accumulation half of AS3's
        /// two wound arms (<c>Unit.as:3806</c>, <c>:3814</c>). Guard-free on purpose: the producer
        /// decides <i>whether</i> a hit may wound (vulnerability, <c>!mech</c>), and this records
        /// <i>that it did</i>.
        /// </summary>
        public void AccumulateWound(UnitStatusKind kind, float amount)
        {
            if (amount == 0f)
            {
                return;
            }

            switch (kind)
            {
                case UnitStatusKind.Cut:
                    _status.Cut = UnitStatusMath.Accumulate(_status.Cut, amount);
                    break;

                case UnitStatusKind.Poison:
                    _status.Poison = UnitStatusMath.Accumulate(_status.Poison, amount);
                    break;
            }
        }

        /// <summary>
        /// AS3 <c>celUnit.cut += dam / 3</c> (<c>UnitBat.as:287</c>) with the bleed immunity guard:
        /// bloodless and mechanical bodies cannot accumulate the wound.
        /// </summary>
        public void AddBleedCut(float amount)
        {
            if (amount <= 0f)
            {
                return;
            }

            if (!UnitStatusMath.CanApplyCut(
                    IsSusceptibleTo(DamageType.Bleed),
                    IsMechanical,
                    BloodType != BloodType.None))
            {
                return;
            }

            AccumulateWound(UnitStatusKind.Cut, amount);
        }

        /// <summary>
        /// <c>this.stun = frames</c> вЂ” an assignment, so a short stun replaces a long one
        /// (<c>Unit.as:3822</c>).
        /// </summary>
        public void SetStun(int frames)
        {
            if (frames <= 0)
            {
                return;
            }

            _status.Stun = frames;
        }

        /// <summary>
        /// <c>if(this.stun &lt; robotKZ) this.stun = robotKZ;</c> (<c>Unit.as:3755</c>) вЂ” the electrical
        /// arm's raise-only write. See <see cref="UnitStatusMath.RaiseStun"/> for why it is not the same
        /// verb as <see cref="SetStun"/>.
        /// </summary>
        public void RaiseStun(int frames)
        {
            _status.Stun = UnitStatusMath.RaiseStun(_status.Stun, frames);
        }

        /// <summary>
        /// <c>heal(amount, 3|4)</c> вЂ” AS3's two wound cures (<c>UnitPlayer.as:3180-3201</c>), used by a
        /// bandage's <c>@hcut</c>/<c>@hpoison</c> (<c>Invent.as:423-429</c>) and by the clinic's wound
        /// and poison rows (<c>PipPageMed.as:298-330</c>).
        ///
        /// <para><b>The two arms clamp differently, and that is not a typo in the oracle.</b>
        /// <c>cut</c> always floors at zero; <c>poison</c> only floors for a <b>positive</b> amount, so a
        /// non-positive amount adds poison. See <see cref="UnitStatusMath.HealPoison"/>.</para>
        /// </summary>
        public void HealWound(UnitStatusKind kind, float amount)
        {
            switch (kind)
            {
                case UnitStatusKind.Cut:
                    _status.Cut = UnitStatusMath.HealCut(_status.Cut, amount);
                    break;

                case UnitStatusKind.Poison:
                    _status.Poison = UnitStatusMath.HealPoison(_status.Poison, amount);
                    break;
            }
        }

        /// <summary>
        /// Clears all three counters вЂ” AS3's reset, used by a respawn and by death
        /// (<c>Unit.as:1716</c>, <c>:4373</c>).
        ///
        /// <para><b>Death is why this exists.</b> A corpse that kept bleeding would keep calling
        /// <c>damage()</c> on itself every second, and a corpse is still a legal target
        /// (<c>sost 3</c>) вЂ” so the wound would eat the body's overkill budget and could dissolve it
        /// from a wound dealt before it died.</para>
        /// </summary>
        public void ClearStatus()
        {
            _status = UnitStatusData.Default;
        }

        /// <summary>
        /// Write the counters from a save. The restore-side counterpart of
        /// <see cref="AccumulateWound"/> / <see cref="SetStun"/>, and the only way to assign
        /// <see cref="Status"/> wholesale.
        ///
        /// <para><b>Why a seam rather than a settable property.</b> <see cref="Status"/> is deliberately
        /// a copy whose only writers go through <see cref="UnitStatusMath"/>'s rules вЂ” a public setter
        /// would let any caller write a stun with no cadence or a negative cut. A load is the one
        /// legitimate exception: the file <i>is</i> the authority and its numbers were already produced
        /// by those rules on the way out. Keeping it a named method means the exception is visible at
        /// the call site and greppable, which a setter would not be.</para>
        ///
        /// <para><b>Nothing is applied here.</b> No damage, no tick, no emitter вЂ” the next frame's
        /// ordinary status tick acts on the restored numbers, so a reload is not a free extra hit.
        /// </para>
        /// </summary>
        public void RestoreStatus(in UnitStatusData status)
        {
            _status = status;
        }

        /// <summary>
        /// Advance the wound/stun counters by one frame and act on the result вЂ” the status half of
        /// AS3 <c>Unit.step</c> (<c>:3160-3206</c>), which sits immediately after the effect array's
        /// loop in the oracle and therefore immediately after <see cref="TickEffects"/> here.
        ///
        /// <para><b>The state is written back before the damage is applied.</b> Bleeding can kill, and
        /// the death path clears the counters (<see cref="ClearStatus"/>); writing the tick's result
        /// afterwards would resurrect a wound on a corpse and let it bleed again next frame.</para>
        ///
        /// <para><b>The second wound is re-tested against the live counter, not the tick's.</b> AS3's
        /// two arms are two separate <c>if(this.cut &gt; 0)</c> / <c>if(this.poison &gt; 0)</c> reads of
        /// the <i>field</i>, so a bleed that kills and zeroes the poison in <c>die()</c> stops the
        /// poison arm in that same frame. Reading the tick's cached value would poison a corpse.</para>
        ///
        /// <para><b>The water arm is read from the room, not stored.</b> AS3's third term is
        /// <c>inWater &amp;&amp; loc.wdam &gt; 0</c>, and neither half is a counter: submersion is this
        /// body's physics answer and <c>wdam</c>/<c>wtipdam</c> belong to the room the body is standing
        /// in. Both are re-read every frame, which is what makes walking out of lava stop the damage on
        /// the next frame rather than on the next tick. <see cref="Room"/> is this unit's own room, so
        /// two peers in two different rooms each get their own hazard вЂ” the value is room data that
        /// replicates with the room, so both peers agree on <i>whether</i> the water hurts, and only
        /// the HP consequence is host truth (it rides <see cref="ReportEffectDamage"/> like every other
        /// damage, and a client's copy is corrected by <c>SimUnitState.Health</c>).</para>
        /// </summary>
        public void TickStatus()
        {
            // The room's half of the water term. Read before the early-out because the early-out
            // cannot answer it: `IsIdle` covers the stored counters only, and a unit standing in lava
            // with no wound has every counter at rest.
            RoomInstance room = Room;
            RoomEnvironment environment = room != null ? room.environment : null;
            bool inWater = IsInWater;
            float waterDamage = environment != null ? environment.waterDamage : 0f;

            // AS3 `UnitPlayer.as:1553-1570` вЂ” the electric floor. Placed <b>outside</b> the wound gate
            // for the same reason the water term is read outside it: a player standing perfectly still
            // on a live metal plate has every status counter at rest, and that is precisely the case
            // the floor exists for. Gated on `IsPlayer` because the oracle's check lives in
            // `UnitPlayer.animate()` вЂ” an enemy walking the same floor is not shocked in AS3 either.
            if (IsPlayer)
            {
                TickElectricShock(room);
            }

            if (_status.IsIdle && !UnitStatusMath.WaterApplies(inWater, waterDamage))
            {
                // AS3 decrements `t_hp` on every frame, at the same level as the gate rather than
                // inside it (`:3206-3209`) вЂ” so an idle unit still lets the countdown reach zero, and
                // the next wound ticks on the frame it lands. Skipping this line freezes a partial
                // remainder from a wound that has already healed, and the next wound silently waits it
                // out. The water arm makes that visible: a hazard starts and stops the gate repeatedly.
                _status.FramesSinceDamage = UnitStatusMath.CoolDown(_status.FramesSinceDamage);
                return;
            }

            UnitStatusMath.TickResult result = UnitStatusMath.Tick(
                new UnitStatusMath.TickInput
                {
                    State = _status,
                    InWater = inWater,
                    WaterDamage = waterDamage,
                });

            _status = result.State;

            if (result.BleedDamage > 0f)
            {
                ReportEffectDamage(result.BleedDamage, DamageType.Bleed);
            }

            if (result.PoisonDamage > 0f && _status.Poison > 0f)
            {
                ReportEffectDamage(result.PoisonDamage, DamageType.Poison);
            }

            // :3179 вЂ” `Emitter.emit("poison", loc, X, Y - scY * 0.5)`. Emitted with the damage, so a
            // unit with no particle world draws nothing and loses nothing.
            if (result.PoisonTick)
            {
                EmitParticle("poison", (Vector2)transform.position * TileQueryConstants.UnitToPixel
                                       + new Vector2(0f, -SpriteSizePixels.y * 0.5f));
            }

            // :3184-3187 вЂ” `if(this.inWater && loc.wdam > 0) this.damage(loc.wdam, loc.wtipdam, null,
            // true)`. Placed here and not with the other two because the oracle's order inside the
            // block is cut, poison, poison-emitter, water вЂ” and the order is observable when the
            // second arm kills: a target already at zero still takes the hazard in AS3, which has no
            // liveness test anywhere in this block.
            if (result.WaterDamage > 0f)
            {
                ReportEffectDamage(result.WaterDamage,
                    UnitStatusMath.WaterDamageType(environment.waterDamageType));
            }

            // :3186-3199 вЂ” the spark cadence. A robot discharges and throws sparks; everything else
            // gets the stun ring. The `else if(!this.mech)` is the oracle's: a machine that is NOT
            // flagged `robot` draws nothing at all.
            if (result.StunTick)
            {
                Vector2 feet = (Vector2)transform.position * TileQueryConstants.UnitToPixel;

                if (IsMechanical)
                {
                    EmitParticle("discharge", feet + new Vector2(0f, -SpriteSizePixels.y * 0.5f));
                    EmitParticle("iskr", feet + new Vector2(0f, -SpriteSizePixels.y * 0.5f),
                        new PFE.Systems.Particles.ParticleSpec { Kol = 5 });
                }
                else
                {
                    EmitParticle("stun", feet + new Vector2(0f, -SpriteSizePixels.y * 0.75f));
                }
            }
        }

        // === The electric floor вЂ” AS3 UnitPlayer.animate (:1553-1570) + inLoc (:671-674) ==========

        /// <summary>
        /// AS3 <c>UnitPlayer.isStayDam</c> (<c>:1523</c> area) вЂ” the countdown between two shocks, and
        /// the entry grace. Advanced by <see cref="TickElectricShock"/>.
        /// </summary>
        int _electroCooldownTicks;

        /// <summary>
        /// Whether the <c>electroOn</c> banner has already been shown for the field this unit is
        /// standing in вЂ” the port's latch for AS3 <c>inLoc</c>'s one-shot
        /// <c>gui.infoText("electroOn", null, null, true)</c> (<c>:671-674</c>).
        ///
        /// <para>AS3 gets this for free: <c>inLoc</c> runs once, when the player enters a
        /// <c>Location</c>. The port's room transitions do not give the player a single "I have
        /// arrived" callback it can hang a hazard announcement on, so the latch is the first tick the
        /// field reads live. It clears when the field does, so walking out of the <c>electro</c> room
        /// and back in announces again.</para>
        /// </summary>
        bool _electroAnnounced;

        /// <summary>
        /// One frame of the electric floor вЂ” AS3 <c>UnitPlayer.as:1553-1570</c>, plus the entry grace
        /// from <c>inLoc</c> (<c>:671-674</c>).
        ///
        /// <para><b>The order is the oracle's and it is observable.</b> The cooldown is decremented
        /// <i>first</i> (<c>:1553-1556</c>), so a twenty-tick gap is twenty ticks between shocks rather
        /// than twenty-one. Then the field is read; then the grounding test; then the cooldown is armed
        /// <b>before</b> the damage is reported, so a shock that kills cannot be followed by a second
        /// one in the same frame from a re-entrant caller.</para>
        ///
        /// <para><b>Where the field comes from.</b> <c>RoomInstance.electroDamage</c>, which is folded
        /// from the room's own closed plates (<c>Location.electroCheck</c>). Room data, so it
        /// replicates with the room and both peers agree on <i>whether</i> the floor is live; only the
        /// HP consequence is host truth, and it rides <see cref="ReportEffectDamage"/> like every other
        /// hazard. A client's copy is corrected by <c>SimUnitState.Health</c>.</para>
        /// </summary>
        void TickElectricShock(RoomInstance room)
        {
            _electroCooldownTicks = ElectroFieldRule.Tick(_electroCooldownTicks);

            float field = room != null ? room.electroDamage : 0f;

            if (field <= 0f)
            {
                _electroAnnounced = false;
                return;
            }

            if (!_electroAnnounced)
            {
                _electroAnnounced = true;
                _electroCooldownTicks = ElectroFieldRule.EntryGraceTicks;
                PFE.Systems.Map.EnvironmentHazardFeedback.ShowInfo("electroOn");
                return;
            }

            if (!ElectroFieldRule.Shocks(IsStandingOnConductingSurface(), IsInWater, field, _electroCooldownTicks))
            {
                return;
            }

            _electroCooldownTicks = ElectroFieldRule.ShockCooldownTicks;
            ReportEffectDamage(field, DamageType.Spark);
        }

        /// <summary>
        /// AS3 <c>stay &amp;&amp; stayMat == 1</c> вЂ” is this unit standing on a <b>metal</b> surface.
        ///
        /// <para><b>The sample point is the floor, not the body.</b> <c>ResolveTileGravity</c> probes a
        /// quarter of the body height <i>up</i> from the feet, because a lift shaft's area is stamped
        /// over the air a unit occupies and a probe at the feet would read the floor and never lift.
        /// This question is the opposite one вЂ” "what am I standing on" вЂ” so it probes one pixel
        /// <i>below</i> the feet, which is the tile the downward collision pass landed on. Reusing the
        /// gravity sample here would read the air the body is in, which is <c>mat 0</c> everywhere, and
        /// the electric floor would never fire.</para>
        ///
        /// <para><b>Grounded is part of the test.</b> AS3's first term is <c>stay &amp;&amp;</c>; a body in
        /// mid-air over a metal floor is not conducting, which is why the <c>electro</c> room is
        /// crossable by jumping. <see cref="_isGrounded"/> is the port's <c>stay</c>.</para>
        /// </summary>
        protected bool IsStandingOnConductingSurface()
        {
            if (!_isGrounded)
            {
                return false;
            }

            RoomInstance room = Room;
            if (room == null || _collider == null)
            {
                return false;
            }

            Rect feet = RoomLocalFeetBoundsPixels();
            float sampleX = feet.center.x;
            float sampleY = feet.y - 1f;

            var coord = new Vector2Int(
                Mathf.FloorToInt(sampleX / TileQueryConstants.TileSize + 0.01f),
                Mathf.FloorToInt(sampleY / TileQueryConstants.TileSize + 0.01f));

            TileData tile = room.GetTileAtCoord(coord);

            // `TileData.material` holds the raw AS3 `mat` index вЂ” see `TileMaterialRules`, which exists
            // because a cast to `MaterialType` disagrees with AS3 from 2 upward. Metal is 1 in both.
            return tile != null && (int)tile.material == ElectroFieldRule.ConductingMaterial;
        }

        // === IEffectReceiver вЂ” AS3's `this.addEffect(...)` reach =============================
        //
        // AS3's on-hit block lives inside `Unit.damage()` (`Unit.as:3763-3834`) and adds to
        // `this.effects`. The port's resolver runs the producers (`OnHitEffectProducers`) against the
        // target rather than the target's own damage body, so the target must expose its set. A
        // Damageable that is not a Unit вЂ” a crate вЂ” simply does not implement this interface, which is
        // how "no receiver means no effects" is expressed in the type system.

        /// <summary>
        /// This unit's live effects. Backed by <see cref="UnitStats"/>, which is where AS3's
        /// <c>Unit.effects</c> array lives in the port вЂ” see <c>UnitStats.Effects</c>.
        /// </summary>
        public ActiveEffectSet Effects => _unitStats?.Effects;

        /// <summary>
        /// Whether this unit may receive an effect of the given damage type вЂ” AS3's
        /// <c>this.vulner[D_X] &gt; 0.1</c> guard on every <c>dopEffect</c> branch
        /// (<c>Unit.as:3774-3808</c>).
        ///
        /// <para>Read from <see cref="Vulnerabilities"/>, which is the live table the damage path also
        /// uses вЂ” so a resistance an effect writes and the susceptibility test cannot disagree. The
        /// threshold is <c>0.1</c>, not <c>0</c>: a tiny-but-nonzero vulnerability is also refused,
        /// which is the oracle.</para>
        /// </summary>
        public bool IsSusceptibleTo(DamageType type)
            => Vulnerabilities.GetVulnerability(type) > 0.1f;

        /// <summary>
        /// Give this unit's effect set a resolver вЂ” the seam <c>RoomUnitSpawner</c> needs, because
        /// <c>AddComponent</c> never goes through VContainer and so cannot receive the content
        /// registry by injection. Idempotent.
        /// </summary>
        /// <remarks>
        /// Without this call the unit's set is resolver-less: every <c>addEffect</c> is refused and the
        /// unit reads as "no effects", which is indistinguishable from a working set on a unit nothing
        /// has hit. This is why the method exists on the controller rather than only on
        /// <c>UnitStats</c> вЂ” the spawner holds the controller.
        /// </remarks>
        public virtual void SetEffectResolver(IEffectDefinitionResolver resolver)
        {
            // A unit's params are written by the unit's own fields, so NPC mode. The player overrides
            // this to install CharacterStats as the sink and switch to player mode вЂ” see
            // PlayerController.
            _unitStats?.EnsureEffects(resolver, PersMode.Npc);
        }

        /// <summary>
        /// Hand this unit the room's particle emitter and install it as its effect-visual sink вЂ” the
        /// seam <c>RoomUnitSpawner</c> needs, because <c>AddComponent</c> never goes through
        /// VContainer and so cannot receive the emitter by injection. Idempotent.
        /// </summary>
        /// <remarks>
        /// <para><b>Same handover shape as <see cref="SetEffectResolver"/>, and it is the only path.</b>
        /// Without it the unit's effects still tick and still deal their damage вЂ” only the visuals are
        /// absent, which is why the failure is silent rather than loud. Installing the sink here rather
        /// than on <c>UnitStats</c> is deliberate: the stats object has no sprite, no transform and no
        /// room, so it cannot anchor a flame, and this controller is where all three live.</para>
        ///
        /// <para><b>Null is legal and means "show nothing".</b> A bare test spawn, or a scene with no
        /// particle world, leaves the sink unset and every effect-visual hook becomes a no-op. It is not
        /// an error: most units in a headless run are not on screen.</para>
        /// </remarks>
        public virtual void SetParticleEmitter(RoomParticleEmitter emitter)
        {
            _particleEmitter = emitter;

            if (_unitStats != null)
            {
                _unitStats.EffectVisualSink = emitter != null ? this : null;
            }
        }

        /// <summary>
        /// The fog read-back the noise ripple needs вЂ” AS3 <c>Unit.getTileVisi()</c>
        /// (<c>Unit.as:4527-4530</c>), which the ripple's <c>!getTileVisi()</c> gate inverts.
        ///
        /// <para><b>Why this is a probe rather than a lookup.</b> The only implementation of
        /// <c>Tile.visi</c> in the port is a <i>renderer</i> read-back
        /// (<c>RoomBackdropRenderer.TryGetFogVisibility</c>), and this controller has no renderer
        /// reference вЂ” nor should it grow one, because a headless fixture must still run. So the
        /// room hands the answer in, exactly as it hands in the particle emitter. Unset means "no
        /// mask", which the rule treats as <i>visible</i> вЂ” and therefore as "do not ripple", which is
        /// what a fog-disabled room does in the oracle too.</para>
        ///
        /// <para><b>Null return means "no mask to sample", not "black".</b> Same distinction
        /// <c>SatsRules.FogAdmitsTarget</c> documents: a missing mask is drawn as nothing, so the unit
        /// is visible.</para>
        /// </summary>
        [LocalOnly(Note = "Fog read-back; view-owned, never replicated")]
        private System.Func<UnityEngine.Vector3, float?> _noiseVisibilityProbe;

        /// <summary>
        /// Install the fog read-back used by the noise ripple. Called by the room alongside
        /// <see cref="SetParticleEmitter"/>; null unsets it, which silences the ripple rather than
        /// spamming it.
        /// </summary>
        public void SetNoiseVisibilityProbe(System.Func<UnityEngine.Vector3, float?> probe)
        {
            _noiseVisibilityProbe = probe;
        }

        /// <summary>
        /// Emit a named particle at a Unity world position вЂ” the thin seam an archetype brain needs for
        /// the oracle's <c>Emitter.emit(id, loc, X, Y)</c> call sites.
        ///
        /// <para><b>Why a method on the unit rather than a field on the brain.</b> The emitter is
        /// injected into the <i>controller</i> by <c>RoomUnitSpawner</c> (<c>SetParticleEmitter</c>), the
        /// same handover that gives the effect visuals their sink; a brain has no DI access and would
        /// otherwise need a second, parallel wiring path that could be forgotten for exactly one
        /// archetype. Null-safe: a bare test spawn has no emitter, and <c>false</c> means "nothing was
        /// drawn", which is the honest answer there.</para>
        /// </summary>
        /// <returns><c>true</c> when the particle was accepted by the world.</returns>
        public bool EmitParticle(string particleId, Vector2 worldPositionPixels)
        {
            if (_particleEmitter == null || string.IsNullOrEmpty(particleId))
            {
                return false;
            }

            // The emitter works in Unity world units, not pixels вЂ” the conversion belongs to it, and
            // `Emit` does it (RoomParticleEmitter.TryToAs3Local). Passing pixels here would put every
            // quake flash a hundred times off screen.
            var worldUnits = new Vector3(
                worldPositionPixels.x * TileQueryConstants.PixelToUnit,
                worldPositionPixels.y * TileQueryConstants.PixelToUnit,
                transform.position.z);

            return _particleEmitter.Emit(particleId, worldUnits);
        }

        /// <summary>
        /// The same seam with a <see cref="PFE.Systems.Particles.ParticleSpec"/> вЂ” the oracle's fourth
        /// argument to <c>Emitter.emit(id, loc, X, Y, {kol:вЂ¦})</c>.
        ///
        /// <para><b>Why a second overload and not a widened one.</b> Every existing caller passes three
        /// arguments and means "the particle's own defaults"; only a blast needs to say
        /// <c>{kol:16}</c> for its sparks. A defaulted parameter would have changed the signature of a
        /// method 40 call sites depend on, for one caller's benefit.</para>
        /// </summary>
        public bool EmitParticle(string particleId, Vector2 worldPositionPixels,
                                 PFE.Systems.Particles.ParticleSpec overrides)
        {
            if (_particleEmitter == null || string.IsNullOrEmpty(particleId))
            {
                return false;
            }

            var worldUnits = new Vector3(
                worldPositionPixels.x * TileQueryConstants.PixelToUnit,
                worldPositionPixels.y * TileQueryConstants.PixelToUnit,
                transform.position.z);

            return _particleEmitter.Emit(particleId, worldUnits, overrides);
        }

        /// <summary>
        /// Ask the room whether this unit is standing on something, before gravity reads the answer.
        ///
        /// <para>Runs every physics step rather than being event-driven, because the question is about
        /// the <i>current</i> surface under the feet, not about a contact that happened. This is what
        /// makes a stale collision exit harmless: whatever the callbacks left in
        /// <see cref="_isGrounded"/>, it is overwritten here from the tile data.</para>
        ///
        /// <para><b>Two surfaces, in the oracle's order.</b> The tile grid is asked first; only if there
        /// is no tile under the feet is a <i>prop</i> a candidate. That is AS3's order inside <c>run()</c>
        /// вЂ” the tile loop (<c>Unit.as:2317-2330</c>), then <c>checkDiagon</c>, then <c>checkShelf</c>
        /// (<c>:2340</c>) вЂ” and it is also the only sane reading: a crate sitting on a floor must not
        /// shadow the floor. The prop half is what lets a unit stand on a crate at all, since a crate is
        /// an <c>ObjectInstance</c> in a list the tile query cannot see.</para>
        ///
        /// <para>No query means no room (a unit spawned outside one) вЂ” leave
        /// <see cref="_isGrounded"/> to the collision callbacks rather than forcing it false, which
        /// would make every such unit fall. A unit with a room but no prop layer gets the tile-only
        /// answer, which is correct for a bare floor and is the state a spawner that has not been
        /// updated yet leaves it in.</para>
        /// </summary>
        protected void ResolveGroundState()
        {
            // Wraps the WHOLE body, including its early returns, so the region's self time is the
            // tile query plus the rect maths and its child is the prop query. A unit on a bare floor
            // returns before the prop query, which is why this and `phys.prop.groundQuery` have
            // different call counts in a room with a floor everywhere.
            using (PFE.Core.Profiling.PfeProfiler.Region("unit.groundState",
                "physics: 'am I standing on something' вЂ” tile query first, prop query only if no tile. Per unit per step."))
            {
            bool wasGrounded = _isGrounded;
            // Clear the previous answer BEFORE any early return. A unit that loses its room, its
            // collider or its prop layer must not keep a stale support alive: the carry in Move() reads
            // `_groundPropCarryPixels` unconditionally, and a stale one would drag the unit sideways
            // every step for a crate it is no longer standing on.
            //
            // The PREVIOUS support's displacement is read first, because it is the second argument of
            // the oracle's own landing test (`checkShelf(dy, osndy)`, Unit.as:2340 вЂ” `osndy` comes from
            // `stayOsn`, i.e. from the prop this unit stood on last tick, Unit.as:2014-2026). It is
            // what lets a platform that rose this tick still be found: without it the surface is above
            // the un-shifted band, the unit reads as airborne, and gravity wins every tick until the
            // feet are below the platform top and no query can see them.
            Vector2 supportCarry = Vector2.zero;
            ObjectInstance previousSupport = _groundProp;
            if (previousSupport != null)
            {
                MapObjectDynamicStateData previousState = previousSupport.runtimeState?.dynamicState;
                if (previousState != null &&
                    UnitCheckShelfMath.IsSupportStillCarrying(previousState.cdx, previousState.cdy))
                {
                    supportCarry = new Vector2(previousState.cdx, previousState.cdy);
                }
            }

            _groundProp = null;
            _groundPropSurfaceRoomLocalY = null;
            _groundPropCarryPixels = Vector2.zero;

            // AS3 `Unit.as:2251` вЂ” `shX1 = shX2 = 1` at the start of the pass, i.e. "nothing supports
            // either side yet". Every early return below therefore leaves the value the oracle's own
            // first write would have produced, instead of a stale fraction from a platform this unit
            // left ten ticks ago. `1` is maximal overhang, not "unknown" вЂ” see UnitOverhangMath.
            _overhangLeft = UnitOverhangMath.NoSupportOverhang;
            _overhangRight = UnitOverhangMath.NoSupportOverhang;

            if (_tileQuery == null || _collider == null)
            {
                return;
            }

            Rect probe = UnitGroundProbe.ToProbeRectPixels(
                _collider.bounds, TileQueryConstants.PixelToUnit);

            // AS3 `throu`: while the owner has asked to drop, a one-way platform is not ground. Walls
            // still are вЂ” the Wall branch of the ground probe returns before the platform branch is
            // consulted вЂ” so a unit holding this flag on a solid floor does not sink. That is what lets
            // the zombie hold it for as long as the target stays below.
            _isGrounded = _tileQuery.IsOnGround(
                probe,
                new TileQueryOptions(canFallThroughPlatforms: _dropThroughPlatforms || ThrowTicks > 0));

            if (_isGrounded && !wasGrounded)
            {
                HeldByFaction = 0;
            }

            // AS3 `Unit.as:2301`/`:2305` вЂ” the tile loop writes the two overhang fractions as it
            // resolves the landing, and this is the same pass. The span is in world pixels and so is
            // `probe`, and the fraction is a *difference* of the two, so the room origin cancels and no
            // space conversion is needed here.
            ApplyOverhangIfGrounded(probe);

            // A tile under the feet wins outright вЂ” AS3 asks the tile grid first (the `while` loop at
            // Unit.as:2317-2330, then checkDiagon, then checkShelf last at :2340), and a floor is a
            // floor. Only when there is no tile is a prop a candidate for being the ground.
            //
            // `_dropThroughPlatforms` joins the early return for the same reason the tile answer wins:
            // AS3's `throu` skips `checkShelf` вЂ” the prop half вЂ” as well as the tile half
            // (Unit.as:2338-2341, `if(_loc5_ == 0 && !this.throu)`), so a crate must not become the floor
            // a unit asked to fall through. `t_throw > 0` is the same clause in the oracle's collision
            // predicate (Unit.as:2578).
            RoomObjectPhysicsLayer objectPhysicsLayer = ObjectPhysicsLayer;
            if (_isGrounded || objectPhysicsLayer == null || _dropThroughPlatforms || ThrowTicks > 0)
            {
                return;
            }

            // A unit moving UP is not standing on anything. AS3 gets this for free: `checkShelf` is
            // called only from the DOWNWARD branch of run() (`dy + osndy > 0`, Unit.as:2340 / :2422),
            // so a jump never consults a shelf at all. The port resolves groundedness BEFORE the step
            // and therefore has no direction to read вЂ” so it reads the velocity instead. Without this
            // gate a unit could never jump off a crate: the feet are still in the band on the tick the
            // jump starts, the prop branch would report grounded, and ApplyGravity would cancel the
            // upward velocity it is deliberately leaving alone.
            //
            // `<= 0`, not `< 0`: the resting case is `_velocity.y == 0`, and that is exactly the state
            // that has to keep reporting grounded.
            if (_velocity.y > 0f)
            {
                return;
            }

            // Hoisted into a local so the prop's overhang can be measured against the same feet rect the
            // search used вЂ” one definition of "where this unit's feet are", not two.
            Rect roomLocalFeet = RoomLocalFeetBoundsPixels();

            if (!objectPhysicsLayer.TryFindGroundPropUnder(
                    roomLocalFeet,
                    TileQueryConstants.PorogGrounded,
                    out ObjectInstance support,
                    out float surfaceRoomLocalY,
                    supportCarry.y))
            {
                return;
            }

            _groundProp = support;
            _groundPropSurfaceRoomLocalY = surfaceRoomLocalY;
            _isGrounded = true;
            if (!wasGrounded)
            {
                HeldByFaction = 0;
            }

            // AS3 `Unit.as:2722-2729` вЂ” `checkShelf` writes the *same* two fractions against the prop's
            // own `X1`/`X2`. It is the **last** writer in the oracle's order (tile loop, then
            // `checkDiagon`, then `checkShelf` at `:2340`), so on a crate the crate's edges are the
            // answer вЂ” which is exactly right, and is why a zombie that hopped onto a crate must read the
            // crate's edge and not the floor's. The prop's bounds are already room-local, and so is
            // `roomLocalFeet`, so the two sides of the subtraction share a space.
            Rect propBounds = support.GetApproximateBounds();
            ApplyOverhangFromSupport(roomLocalFeet, propBounds.xMin, propBounds.xMax);

            // AS3 Unit.as:2014-2026 вЂ” the carry is the support's LAST tick displacement, and only when
            // it is small enough to still be a floor. See UnitCheckShelfMath.IsSupportStillCarrying.
            MapObjectDynamicStateData supportState = support.runtimeState?.dynamicState;
            if (supportState != null &&
                UnitCheckShelfMath.IsSupportStillCarrying(supportState.cdx, supportState.cdy))
            {
                _groundPropCarryPixels = new Vector2(supportState.cdx, supportState.cdy);
            }
            }
        }

        /// <summary>
        /// The ground/overhang half of AS3's <c>run()</c> ground pass, for a unit whose step is owned by
        /// its <c>TilePhysicsController</c> motor вЂ” the live path (<c>PfeDebugSettings.UnitMotor</c>).
        ///
        /// <para><b>Why this has to exist at all, and what its absence cost.</b> A motored unit makes
        /// <see cref="_hasTilePhysics"/> true, and <see cref="SimTick"/> and <c>FixedUpdate</c> both
        /// return on that predicate вЂ” so <see cref="StepUnit"/>, and with it
        /// <see cref="ResolveGroundState"/>, <b>never ran for a motored unit</b>. Two fields therefore
        /// never moved:</para>
        ///
        /// <list type="bullet">
        /// <item><description><see cref="OverhangLeft"/>/<see cref="OverhangRight"/> kept their field
        /// initialiser, <see cref="UnitOverhangMath.NoSupportOverhang"/> = <c>1</c> вЂ” which is
        /// <i>maximal</i> overhang, i.e. "nothing supports me". Every threshold in the family reads that
        /// as "I am standing on a lip", so a chasing zombie took its half hop 50 % of ticks and a
        /// patrolling one took it 10 % of ticks and turned around on the other 90 %.</description></item>
        /// <item><description><see cref="_isGrounded"/> was written by nothing but the Unity collision
        /// callbacks вЂ” whose answer <see cref="UnitGroundProbe"/>'s own remarks call marginal by
        /// construction at the 1 px seat вЂ” so it flickered, and
        /// <c>ZombieBrain.ResolveAnimState</c>'s <c>!IsGrounded</c> branch drew the <c>jump</c> row
        /// instead of <c>run</c>.</description></item>
        /// </list>
        ///
        /// <para><b>AS3 cannot be in that state, and that is the proof it is a port defect rather than a
        /// tuning problem.</b> <c>stay</c> and <c>shX1</c>/<c>shX2</c> are written by <i>one</i> pass
        /// (<c>Unit.as:2251</c> seeds <c>shX = 1</c>, the tile loop at <c>:2301</c>/<c>:2305</c> reduces
        /// it, and the same pass sets <c>stay</c>) вЂ” so "grounded with nothing under me" is unreachable
        /// there, and the port reached it by splitting one pass across two components and then never
        /// calling one half.</para>
        ///
        /// <para><b>The motor owns groundedness; this method does not re-decide it.</b> That is
        /// deliberate and it is the one thing that makes the two halves agree. The motor resolves
        /// <c>stay</c> inside its own sub-stepped collision walk, where it also knows the <i>direction</i>
        /// of the motion вЂ” it clears groundedness before the vertical branch whenever it moves up
        /// (<c>TilePhysicsController.MoveSingleStep</c>), which is AS3's own behaviour and which
        /// <c>IsOnGround</c> cannot reproduce, because that samples the feet and a unit one pixel into
        /// its first airborne tick still has its feet in the ground tile. Taking the flag as a parameter
        /// is therefore what keeps <see cref="_isGrounded"/> a single source of truth instead of a
        /// second opinion. <c>PlayerController</c> already reads the motor's flag the same way
        /// (<c>_isGrounded = _tilePhysics.IsGrounded</c>).</para>
        ///
        /// <para><b>The prop arm of the pass is deliberately not repeated here.</b> The motor has its own
        /// <c>checkShelf</c> вЂ” <c>TryLandOnShelfProp</c>/<c>RegisterSupportProp</c>, called from inside
        /// the substep that lands on the prop вЂ” and it syncs the transform itself, so
        /// <see cref="_groundProp"/>/<see cref="_groundPropCarryPixels"/> would be written for a
        /// <c>Move()</c> that a motored unit never runs. One half of the pass per owner.</para>
        /// </summary>
        /// <param name="grounded">The motor's <c>stay</c> for the step it has just completed вЂ” its own
        /// <c>TilePhysicsController.IsGrounded</c>. The motor must call this <i>after</i> its move, so
        /// both the flag and <c>Collider2D.bounds</c> describe the same position.</param>
        public void ResolveGroundStateFromMotor(bool grounded)
        {
            using (PFE.Core.Profiling.PfeProfiler.Region("unit.groundState.motor",
                "physics: the motor-driven half of the ground pass вЂ” AS3 shX1/shX2 only. Called by TilePhysicsController.StepMotor."))
            {
                // AS3 `Unit.as:2251` вЂ” `shX1 = shX2 = 1` at the start of the pass. Written before the
                // early return below for the same reason ResolveGroundState writes it before its own:
                // a unit that loses its room must not keep a stale ledge from one it left.
                _overhangLeft = UnitOverhangMath.NoSupportOverhang;
                _overhangRight = UnitOverhangMath.NoSupportOverhang;

                bool wasGrounded = _isGrounded;
                _isGrounded = grounded;
                if (grounded && !wasGrounded)
                {
                    HeldByFaction = 0;
                }

                if (_tileQuery == null || _collider == null)
                {
                    return;
                }

                Rect probe = UnitGroundProbe.ToProbeRectPixels(
                    _collider.bounds, TileQueryConstants.PixelToUnit);

                ApplyOverhangIfGrounded(probe);
            }
        }

        /// <summary>
        /// AS3 <c>Unit.as:2301</c>/<c>:2305</c> вЂ” turn the span of tiles holding this unit up into its two
        /// overhang fractions, when it is grounded.
        ///
        /// <para><b>Shared by both drivers</b> so the motor-less path and the motor path cannot compute
        /// the ledge differently вЂ” which is exactly the drift that made the zombie hop in the live build
        /// and not in the tests. The groundedness test is the caller's, already resolved, and reading
        /// <see cref="_isGrounded"/> here rather than re-deriving it keeps the two call sites' only
        /// difference the <i>source</i> of that flag.</para>
        /// </summary>
        private void ApplyOverhangIfGrounded(Rect probe)
        {
            if (!_isGrounded)
            {
                return;
            }

            if (_tileQuery.TryGetSupportSpan(
                    probe,
                    new TileQueryOptions(canFallThroughPlatforms: _dropThroughPlatforms || ThrowTicks > 0),
                    out float supportLeftPx,
                    out float supportRightPx))
            {
                ApplyOverhangFromSupport(probe, supportLeftPx, supportRightPx);
            }
        }

        /// <summary>
        /// Turn a support span into this unit's two overhang fractions вЂ” AS3
        /// <c>shX1 = -(X1 - phX1)/scX</c> and <c>shX2 = (X2 - phX2)/scX</c>
        /// (<c>Unit.as:2301</c>/<c>:2305</c>).
        ///
        /// <para><b>Both arguments must be in the same pixel space, and it does not matter which.</b>
        /// The fraction is a difference over the body width, so room-local and world pixels give the
        /// identical answer вЂ” the room origin cancels. That is a convenience, not a licence: passing one
        /// side in world pixels and the other in room-local would offset every ledge in every room that
        /// is not at land (0,0), and look correct in every test built on an origin room. The two callers
        /// above are therefore deliberately consistent вЂ” the tile path passes world for both, the prop
        /// path room-local for both.</para>
        ///
        /// <para><b>The body width comes from the rect, not from <c>Stats</c>.</b> <c>scX</c> in the
        /// oracle <i>is</i> the collision box width (<c>Y1 = Y - scY</c>, <c>X1 = X - scX/2</c>), so the
        /// collider is the authority and a serialized stat could disagree with it.</para>
        /// </summary>
        /// <param name="feetRect">This unit's AABB, <c>xMin</c> at its left edge and <c>xMax</c> at its
        /// right.</param>
        /// <param name="supportLeftPx">The supporting tile's or prop's left edge, <c>phX1</c>.</param>
        /// <param name="supportRightPx">The supporting tile's or prop's right edge, <c>phX2</c>.</param>
        private void ApplyOverhangFromSupport(Rect feetRect, float supportLeftPx, float supportRightPx)
        {
            float width = feetRect.width;
            _overhangLeft = UnitOverhangMath.OverhangLeft(feetRect.xMin, supportLeftPx, width);
            _overhangRight = UnitOverhangMath.OverhangRight(feetRect.xMax, supportRightPx, width);
        }

        /// <summary>
        /// This unit's collider AABB in <b>room-local pixels</b>, with <c>yMin</c> at the feet.
        ///
        /// <para><b>Why not <see cref="UnitGroundProbe.ToProbeRectPixels"/>.</b> That rect deliberately
        /// shifts <c>yMin</c> 1 px <i>down</i> onto the tile surface, because <c>IsOnGround</c> samples a
        /// single point there. A prop query compares the feet against the prop's top edge, so it needs
        /// the feet, not the surface вЂ” handing it the probe rect would report every prop as 1 px higher
        /// than it is and, worse, hide the convention behind a helper whose name says "ground probe".
        /// Two rects, two questions.</para>
        ///
        /// <para>The room origin is <c>ITileQueryService.OriginPixel</c> вЂ” world pixels вЂ” so it is
        /// <b>subtracted</b> to reach room-local. <c>ObjectInstance.GetApproximateBounds()</c> is already
        /// room-local, and <c>Collider2D.bounds</c> is world units, so this is the one place the two
        /// spaces meet.</para>
        ///
        /// <para><b>A unit with no collider answers from its definition instead of throwing.</b> That
        /// is a real state, not a hypothetical: the host's peer body (<c>PfeRemoteBody</c>) was built
        /// without one, and <c>TriggerTrapModule.ScanRoom</c> calls this for <b>every</b> unit in
        /// <c>UnitViewRegistry.Live</c>. A throw here does not skip one candidate вЂ” it escapes
        /// <c>SimLoop.StepOnce</c> and aborts the whole tick, so the host's world froze for as long as
        /// the peer stood in a room containing a plate, a tripwire or a laser. Every other bounds
        /// reader in this class already tolerates a null collider (<see cref="ResolveGroundState"/>,
        /// the prop probes, the object-layer queries); this was the only one that did not, and it is
        /// the only one a room-wide sweep reaches. The fallback is AS3's own rule, which computes the
        /// box from <c>sX</c>/<c>sY</c> because the oracle has no collider at all вЂ” see
        /// <see cref="UnitCollisionBoxMath.FeetBoundsPixels"/>.</para>
        /// </summary>
        protected Rect RoomLocalFeetBoundsPixels()
        {
            ITileQueryService query = TileQuery;
            Vector2 origin = query != null ? query.OriginPixel : Vector2.zero;
            return RoomLocalFeetBoundsPixels(origin);
        }

        protected Rect RoomLocalFeetBoundsPixels(Vector2 origin)
        {
            float unitsToPixels = 1f / TileQueryConstants.PixelToUnit;

            if (_collider == null)
            {
                var feetPixels = new Vector2(
                    transform.position.x * unitsToPixels,
                    transform.position.y * unitsToPixels);

                return UnitCollisionBoxMath.FeetBoundsPixels(
                    _stats != null ? _stats.Width : 0f,
                    _stats != null ? _stats.Height : 0f,
                    feetPixels,
                    origin);
            }

            Bounds worldBounds = _collider.bounds;

            float width = worldBounds.size.x * unitsToPixels;
            float height = worldBounds.size.y * unitsToPixels;

            // Rect.y IS yMin, so the feet go in the `y` argument directly.
            return new Rect(
                worldBounds.min.x * unitsToPixels - origin.x,
                worldBounds.min.y * unitsToPixels - origin.y,
                width,
                height);
        }

        /// <summary>
        /// Apply gravity if not grounded.
        /// Replaces: <c>dy += World.ddy * _loc1_.grav * this.grav</c> (from <c>Unit.as:1962-1965</c>)
        ///
        /// <para>AS3's gate is <c>!levit &amp;&amp; this.isLaz == 0</c> (<c>Unit.as:1962</c>), where
        /// <c>isLaz</c> means "standing on something"; <see cref="_isGrounded"/> is this port's
        /// equivalent and is now resolved from the room's tile query by
        /// <see cref="ResolveGroundState"/> (the collision callbacks below are the fallback for a unit
        /// with no room). The magnitude, the per-tile <c>grav</c> multiplier and the terminal clamp
        /// live in <see cref="UnitFallPhysics.FallSpeed"/> / <see cref="UnitFallPhysics.LiftSpeed"/>,
        /// which are pure and tested вЂ” the value was the wrong part, not the shape of the branch.</para>
        ///
        /// <para><b>The branch is a three-way, not a two-way.</b> The oracle's condition
        /// (<c>grav &gt; 0 &amp;&amp; dy &lt; maxdy*grav || grav &lt; 0 &amp;&amp; dy &gt; maxdy*grav</c>)
        /// reads as "integrate" but is really "integrate downward, integrate upward, or don't
        /// integrate": <c>grav &lt; 0</c> is the lift shaft that pushes a unit up, and
        /// <c>grav == 0</c> leaves <c>dy</c> untouched. The negative arm is therefore taken before the
        /// grounded check, because a lift must push off the floor.</para>
        ///
        /// <para><b>The cadence is no longer fixed to FixedUpdate.</b> This used to carry a "known
        /// divergence" note: it ran in <c>FixedUpdate</c> against <c>Time.fixedDeltaTime</c> (Unity's
        /// default 50 Hz) rather than on <c>SimLoop</c> at the clock's 30 Hz tick. That is now the
        /// thing <see cref="AttachSimulation"/> changes вЂ” the <c>dt</c> comes from
        /// <see cref="StepSeconds"/>, which is <c>SimClock.SimDt</c> when the sim owns the step. The
        /// census's "one value, 1 px/frameВІ, everywhere that falls" still holds either way, because an
        /// acceleration integrated against any fixed delta produces the same speed after the same
        /// wall-clock time; only the step count per second differs.</para>
        /// </summary>
        protected void ApplyGravity()
        {
            // AS3 `forces()` (Unit.as:1915-1952) is `if(levit) вЂ¦ else if(isPlav) вЂ¦ else if(isFly) вЂ¦ else
            // gravity` вЂ” the levitation arm is FIRST and replaces every other one. An externally
            // levitated unit therefore takes neither gravity nor the flight brake: the thing holding it
            // up is the pull, and it is the pull that supplies its velocity.
            //
            // Without this the telekinetic's 2 px/frameВІ upward acceleration would fight a 1 px/frameВІ
            // downward one, and the victim would sink through the effect that is supposed to lift it.
            if (IsLevitated)
            {
                // AS3 `Unit.as:1919-1924` вЂ” the levitation arm is not a bare `return`:
                //     if(levit) { dy *= 0.8; dx *= 0.8; this.isLaz = 0; }
                // The damping is what makes a held unit settle instead of oscillating: the holder
                // accelerates toward a point and adds its nudge every tick, so without a term that
                // bleeds the speed off, a victim would cross the target at the per-axis cap and swing
                // back for ever. `isLaz = 0` is the same statement's second half вЂ” a lifted unit is not
                // standing on anything, and `stay` is read by `Box.checkShelf` and by the HUD hint.
                //
                // The exponent form, not `*= 0.8`: 0.8 is per AS3 frame at 30 Hz, and this runs on
                // whatever `StepSeconds` the active driver supplies (1/30 on the sim path, 1/60 on the
                // legacy one). A bare product would damp twice as often at 60 Hz.
                float damping = PFE.Systems.Telekinesis.TelekinesisMath.DampingOverInterval(0.8f, StepSeconds);
                As3VelocityPixelsPerFrame = As3VelocityPixelsPerFrame * damping;
                SetGrounded(false);
                return;
            }

            // AS3 Unit.as:1915-1952 вЂ” `forces()` is a branch ladder, not a pair of additive steps, and
            // the two arms are mutually exclusive. `if(levit) вЂ¦ else if(isPlav) вЂ¦ else if(isFly) { вЂ¦ }
            // else { gravity }` вЂ” a flyer takes the `isFly` arm and never reaches `dy += World.ddy`.
            //
            // This gate is the reason a `fly="1"` placement (surfCalam, the camp's observer, the whole
            // bloat family) does not sink: before it existed, every one of them was spawned, told to fly
            // by its own script, and pulled straight back down by the same gravity a walking unit obeys.
            // The oracle's `isFly` arm also carries the flyer's own damping вЂ” the speed cap and the
            // brake deadzone вЂ” which is why this is `ApplyFlightBrake()` and not a bare `return`: with no
            // ground brake to bleed it off, a flyer whose thrust is never capped accelerates for ever.
            if (IsFlying)
            {
                // в”Ђв”Ђ The brake runs exactly once per tick, and the flyer brain already ran it в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
                //
                // AS3's order is `forces() в†’ control() в†’ run()` (Unit.as:1806-1809): the 0.7 cap and
                // the brake deadzone are applied to the PREVIOUS frame's velocity, then `control()`
                // adds this frame's thrust. `FlyerBrain.Fly` вЂ” the port's `control()` вЂ” applies that
                // brake before it adds thrust and then marks the tick, so repeating it here would
                // decay the freshly-added thrust a second time (`0.7 * (0.7 * v + thrust)`). That
                // double brake is the bug this flag removes; a flyer whose brain did NOT brake (a
                // griffin, a pet, a boss, the fly-to-waypoint NPC verb) still gets the driver's brake,
                // which is the pre-existing behaviour for every one of them.
                if (!ConsumeFlightBrakeAppliedByBrain())
                {
                    ApplyFlightBrake();
                }

                ApplyFlyerContactFeedback();
                return;
            }

            // AS3 reads the tile under the unit's lower body on EVERY unit, every frame
            // (`loc.getAbsTile(X, Y - scY / 4).grav`, Unit.as:1960-1966, UnitPlayer.as:766-788) and
            // branches on its sign. This is the motor-less half of that read;
            // `TilePhysicsController.ApplyGravity` is the other.
            //
            // Both halves are required, and not for symmetry: `PfeDebugSettings.UnitMotor` is OFF by
            // default, so this is the LIVE path for every spawned unit while the player вЂ” whose rig
            // adds a motor unconditionally вЂ” is the only unit that takes the motor's copy. A read only
            // in the motor would make a lift shaft a player-only feature and leave every NPC standing
            // on the floor of a shaft that rises around them.
            float tileGravity = ResolveTileGravity();

            // The negative arm runs BEFORE the grounded check, because a lift has to push off the
            // floor: the oracle integrates gravity unconditionally, and a unit in a shaft is grounded
            // for as long as it takes to leave the tile it stands on.
            if (tileGravity < 0f)
            {
                SetVelocityY(UnitFallPhysics.LiftSpeed(_velocity.y, StepSeconds, tileGravity));
                return;
            }

            if (_isGrounded)
            {
                // Grounded: AS3 integrates nothing while `isLaz` (Unit.as:1962), so dy does not grow.
                // Cancelling a DOWNWARD dy is the part that matters вЂ” a residual negative velocity is
                // still applied by Move(), and MovePosition on a Kinematic body is not blocked by static
                // geometry, so even a small one walks the unit into the tile it is standing on. Upward
                // velocity is left alone so a jump is not swallowed.
                if (_velocity.y < 0f)
                {
                    PushSupportDownIfUnsettled();
                    SetVelocityY(0f);
                }

                return;
            }

            SetVelocityY(UnitFallPhysics.FallSpeed(_velocity.y, StepSeconds, tileGravity));
        }

        /// <summary>
        /// AS3 <c>loc.getAbsTile(X, Y - scY / 4).grav</c> вЂ” the gravity multiplier of the tile under the
        /// unit's <b>lower body</b>, not under its feet. The motor-less twin of
        /// <c>TilePhysicsController.ResolveTileGravity</c>; the two must answer the same question the
        /// same way, or <c>PfeDebugSettings.UnitMotor</c> decides whether a lift works.
        ///
        /// <para><b>Where the sample point comes from.</b> <c>UnitPlayer.as:767</c> and
        /// <c>Unit.as:1960</c> both probe a quarter of the body height above the feet (<c>Y</c> is the
        /// feet in the oracle, <c>scY</c> the body height). That offset is load-bearing for a lift
        /// shaft: the floor tile a unit stands on is <i>outside</i> the area (an area is stamped
        /// bottom-up over the air it lifts, not over the floor), so a probe at the feet would read 1
        /// and the unit would never leave the ground.</para>
        ///
        /// <para><b>Room-local pixels, because that is the space the tile grid lives in.</b>
        /// <see cref="RoomLocalFeetBoundsPixels"/> already subtracts the room origin, which is the one
        /// place the two spaces meet.</para>
        /// </summary>
        protected float ResolveTileGravity()
        {
            RoomInstance room = Room;
            if (room == null || _collider == null)
            {
                return TileData.DefaultGravity;
            }

            Rect feet = RoomLocalFeetBoundsPixels();
            float sampleX = feet.center.x;
            float sampleY = feet.y + feet.height * 0.25f;

            // The same +0.01 epsilon the motor's copy uses: a collider bound landing a hair under a
            // tile edge (39.9999 for 40) would floor into the previous tile, and the two drivers must
            // never disagree about which tile a unit is standing in.
            var coord = new Vector2Int(
                Mathf.FloorToInt(sampleX / TileQueryConstants.TileSize + 0.01f),
                Mathf.FloorToInt(sampleY / TileQueryConstants.TileSize + 0.01f));

            TileData tile = room.GetTileAtCoord(coord);

            // Missing tile answers the default, never 0: 0 means "weightless", so an out-of-room or
            // not-yet-filled tile would silently switch gravity off for whatever stands there.
            return tile != null ? tile.gravityMultiplier : TileData.DefaultGravity;
        }

        /// <summary>
        /// One step of AS3's <c>isFly</c> arm of <c>forces()</c> (<c>Unit.as:1934-1952</c>) вЂ” the
        /// replacement for gravity <i>and</i> for the ground brake, on a flying unit.
        ///
        /// <para><b>Why it is not folded into <see cref="ApplyGravity"/>'s body.</b> The two drivers
        /// disagree about where the unit's velocity lives вЂ” the motor keeps its own <c>dx</c>/<c>dy</c>
        /// and this class keeps <c>_velocity</c> in Unity units per second вЂ” so the read/write has to
        /// happen on the side that owns the value. This method is the motor-less side;
        /// <c>TilePhysicsController.ApplyGravity</c> is the other. Both route the arithmetic through
        /// <see cref="ApplyFlightBrakeToPixels"/>, so there is exactly one copy of it.</para>
        ///
        /// <para><b>Rate is 1 frame per step here.</b> This path's step is the sim clock's, which runs at
        /// <c>World.fps</c> = 30 вЂ” one step is one oracle frame, so the 0.7 decay applies whole. The
        /// motor passes its own <c>RateFramesPerStep</c>, because the legacy <c>FixedUpdate</c> path
        /// steps at 50 Hz and a whole 0.7 there would decay 1.67Г— too fast.</para>
        /// </summary>
        protected void ApplyFlightBrake()
        {
            As3VelocityPixelsPerFrame = ApplyFlightBrakeToPixels(As3VelocityPixelsPerFrame, 1f);
        }

        /// <summary>
        /// The number of canonical 30 Hz frames one step covers вЂ” the same number the motor scales
        /// its own damping by.
        ///
        /// <para><b>Why the flyer brain needs it.</b> <c>FlyerBrain.Fly</c> now applies the flight
        /// brake itself, pre-thrust, so it has to use the rate the physics driver would have used.
        /// The motor's <c>CanonicalRateFramesPerStep</c> is the authority when a motor owns the
        /// step; without one the unit's step is the sim clock's, i.e. exactly one AS3 frame.</para>
        /// </summary>
        public float FlightBrakeRateFrames =>
            _cachedTilePhysics != null ? _cachedTilePhysics.CanonicalRateFramesPerStep : 1f;

        // в”Ђв”Ђ turnX / turnY вЂ” AS3's collision feedback (Unit.as:2064-2082, :2404-2467) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
        //
        // The physics driver latches what it hit; the family module consumes the latch on the NEXT
        // tick. That one-tick latency is the oracle's: `control()` reads the latch `run()` set on the
        // previous frame. Signs are AS3's, not the port's y-up ones: turnX = 1 is a left-wall hit,
        // turnX = -1 a right-wall hit, turnY = 1 a ceiling hit and turnY = -1 a floor hit.

        [LocalOnly(Note = "AS3 turnX; transient collision feedback consumed by the flyer brain")]
        int _turnX;

        [LocalOnly(Note = "AS3 turnY; transient collision feedback consumed by the flyer brain")]
        int _turnY;

        [LocalOnly(Note = "The brain applied this tick's flight brake pre-thrust; drivers must not repeat it")]
        bool _brainAppliedFlightBrake;

        /// <summary>Record a wall hit for the next tick's flyer steering.</summary>
        public void LatchTurnX(int direction)
        {
            if (direction != 0)
            {
                _turnX = direction > 0 ? 1 : -1;
            }
        }

        /// <summary>Record a floor (<c>-1</c>) or ceiling (<c>1</c>) hit for the next tick's steering.</summary>
        public void LatchTurnY(int direction)
        {
            if (direction != 0)
            {
                _turnY = direction > 0 ? 1 : -1;
            }
        }

        /// <summary>Take the pending wall contact, clearing it вЂ” <c>turnX = 0</c> in AS3's <c>control()</c>.</summary>
        public int ConsumeTurnX()
        {
            int turn = _turnX;
            _turnX = 0;
            return turn;
        }

        /// <summary>Take the pending vertical contact, clearing it вЂ” <c>turnY = 0</c> in AS3's <c>control()</c>.</summary>
        public int ConsumeTurnY()
        {
            int turn = _turnY;
            _turnY = 0;
            return turn;
        }

        /// <summary>
        /// <c>FlyerBrain.Fly</c> has applied this tick's <c>forces()</c> brake. The driver consumes
        /// this and skips its own copy; see <see cref="ApplyGravity"/>.
        /// </summary>
        public void MarkFlightBrakeAppliedByBrain() => _brainAppliedFlightBrake = true;

        /// <summary>Whether the flyer brain already braked this tick; consumes the mark.</summary>
        public bool ConsumeFlightBrakeAppliedByBrain()
        {
            bool applied = _brainAppliedFlightBrake;
            _brainAppliedFlightBrake = false;
            return applied;
        }

        /// <summary>
        /// <c>UnitBat.as:239-240</c>'s <c>dx = aiDx = 0; dy = aiDy = 0</c>, through the velocity seam
        /// that works on both drivers. Also clears a pending motor command, so a motor cannot ramp the
        /// body back toward the speed it was just told to forget.
        /// </summary>
        public void ClearVelocity()
        {
            SetVelocityPixelsPerFrame(Vector2.zero);

            if (_cachedTilePhysics != null)
            {
                _cachedTilePhysics.SetDesiredHorizontalSpeed(0f);
                _cachedTilePhysics.SetDesiredVerticalSpeed(0f);
            }
        }

        /// <summary>
        /// AS3 <c>Unit.elast</c> (<c>Unit.as:242</c>, zeroed on death at <c>:4371</c>) вЂ” the fraction
        /// of the horizontal speed a wall hit returns. <c>0</c> is the shipped default and a dead
        /// stop; <see cref="PFE.Entities.Enemies.Archetypes.FlyerController"/> answers <c>0.5</c> for a
        /// live <c>UnitBat</c> (<c>UnitBat.as:47</c>).
        /// </summary>
        protected virtual float WallElasticity => 0f;

        /// <summary>The physics-facing read of <see cref="WallElasticity"/>, for the motor.</summary>
        public float WallElasticityValue => WallElasticity;

        /// <summary>
        /// The motor-less half of AS3's floor/ceiling feedback. A flyer never reaches the grounded
        /// gravity arm above, so the two vertical contacts are latched here: the ground probe already
        /// answered the floor this step, and the tile directly above the head answers the ceiling.
        /// The Y velocity is zeroed on contact exactly as <c>Unit.as:2261</c>/<c>:2416</c> does.
        /// </summary>
        void ApplyFlyerContactFeedback()
        {
            Vector2 velocity = As3VelocityPixelsPerFrame;

            if (velocity.y < 0f && _isGrounded)
            {
                LatchTurnY(-1);
                velocity.y = 0f;
                As3VelocityPixelsPerFrame = velocity;
                return;
            }

            if (velocity.y > 0f && IsSolidAboveHead())
            {
                LatchTurnY(1);
                velocity.y = 0f;
                As3VelocityPixelsPerFrame = velocity;
            }
        }

        /// <summary>
        /// Whether a solid wall tile sits immediately above this unit's body вЂ” the motor-less
        /// counterpart of <c>TilePhysicsController.CheckCeilingCollisionAt</c>. Sampled at the two
        /// body edges one pixel above the head, so a unit flush against a ceiling does not read the
        /// row it is already standing under.
        /// </summary>
        bool IsSolidAboveHead()
        {
            if (_tileQuery == null || _collider == null)
            {
                return false;
            }

            Bounds bounds = _collider.bounds;
            Vector2 origin = _tileQuery.OriginPixel;
            float unitsToPixels = TileQueryConstants.UnitToPixel;

            float topPixelY = bounds.max.y * unitsToPixels + 1f;
            int tileY = Mathf.FloorToInt((topPixelY - origin.y) / TileQueryConstants.TileSize);

            int firstTileX = Mathf.FloorToInt(
                (bounds.min.x * unitsToPixels + 1f - origin.x) / TileQueryConstants.TileSize);
            int lastTileX = Mathf.FloorToInt(
                (bounds.max.x * unitsToPixels - 1f - origin.x) / TileQueryConstants.TileSize);

            for (int x = firstTileX; x <= lastTileX; x++)
            {
                if (_tileQuery.IsSolidAt(new Vector2Int(x, tileY)))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// The flyer's damping for one step, as a pure function of an incoming velocity вЂ” the single
        /// place <b>both</b> drivers get it from.
        ///
        /// <para><b>Why the arithmetic lives here and not in each driver.</b> The two drivers disagree
        /// about where a unit's velocity lives вЂ” the motor keeps its own <c>dx</c>/<c>dy</c> in pixels
        /// per frame and this class keeps <c>_velocity</c> in Unity units per second вЂ” so each has to do
        /// its own read and write. But which <c>maxSpeed</c> and <c>brake</c> to resolve, and how to
        /// apply them, is one decision, and hand-writing it twice is exactly how the two would drift:
        /// the first draft had this class reading <c>_stats</c> and the motor reading
        /// <c>Unit.Definition</c>, which happen to be the same object today
        /// (<see cref="Definition"/>) and would not have to stay that way. The velocity is passed in and
        /// returned so neither driver needs to expose its storage.</para>
        ///
        /// <para><b>Rate.</b> The caller supplies the frame count its step covers: the sim clock runs at
        /// <c>World.fps</c> = 30, one step is one oracle frame, and the motor-less path passes
        /// <c>1f</c>. The motor passes its own <c>RateFramesPerStep</c>, because the legacy
        /// <c>FixedUpdate</c> path steps at 50 Hz and a whole 0.7 there would decay 1.67Г— too fast.</para>
        /// </summary>
        public Vector2 ApplyFlightBrakeToPixels(Vector2 velocityPixelsPerFrame, float rateFrames)
        {
            // A coaster (spritebot) replaces the `isFly` arm wholesale, including its `t_throw` gate:
            // `UnitSpriteBot.forces()` (:41-52) is only `dx *= 0.95; dy *= 0.95;` while flying.
            if (!FlightCoastDamping.HasValue && ThrowTicks > 0)
            {
                return velocityPixelsPerFrame;
            }

            return ApplyFlightBrakeCore(velocityPixelsPerFrame, rateFrames);
        }

        /// <summary>
        /// The body of <see cref="ApplyFlightBrakeToPixels"/> вЂ” the <b>NPC</b> flyer arm
        /// (<c>Unit.as:1934-1952</c>): a <c>maxSpeed</c> clamp, then a brake deadzone that zeroes
        /// either axis below the unit's <c>brake</c>.
        ///
        /// <para><b>Why this is a separate virtual and the public seam is not.</b> The player's
        /// <c>isFly</c> arm (<c>UnitPlayer.as:734-756</c>) is a different law вЂ” a pure per-frame
        /// damp (<c>dy *= 0.96</c> with run held, <c>* 0.9</c> otherwise), with <b>no</b>
        /// <c>maxSpeed</c> clamp and <b>no</b> deadzone. <c>PlayerController</c> overrides this core
        /// so the motor and the motor-less path both get the player's law through the one public
        /// seam, while the base text keeps its exact signature (pinned by
        /// <c>MotorGroundStateLintTests</c>).</para>
        /// </summary>
        protected virtual Vector2 ApplyFlightBrakeCore(Vector2 velocityPixelsPerFrame, float rateFrames)
        {
            // AS3 `UnitSpriteBot.forces()` (:41-52) replaces the whole `isFly` arm with exponential
            // coast damping вЂ” no `maxSpeed` cap, no `brake` dead-zone, and no `t_throw` test.
            float? coastDamping = FlightCoastDamping;
            if (coastDamping.HasValue)
            {
                return UnitFlyPhysics.ApplyCoast(velocityPixelsPerFrame, coastDamping.Value, rateFrames);
            }

            // AS3's `maxSpeed` is not a constant: `control()` rewrites it every frame from the unit's
            // own state (`UnitBloat.as:232`/`:237`/`:250` вЂ” `runSpeed`/`walkSpeed`/`sitSpeed`;
            // `UnitBat.as:251`/`:269` вЂ” `runSpeed`/`walkSpeed`/`runSpeed * 2.5`/`0`). The definition
            // carries only the walking value, so a flyer that charges or dives must be able to say so.
            // Without this seam the brake clamps every flyer to `moveSpeed`: a bat's state-6 dive
            // (5 Г— `moveSpeed`) and a bloat's charge (2 Г— `moveSpeed`) would both be trimmed back to
            // a walk on the first step after the brain commanded them.
            float maxSpeed = _flySpeedCapPixelsPerFrame
                             ?? UnitFlyPhysics.ResolveMaxSpeed(_stats != null ? _stats.moveSpeed : 0f);
            float brake = UnitFlyPhysics.ResolveBrake(_stats != null ? _stats.braking : 0f);

            return UnitFlyPhysics.ApplyBrake(velocityPixelsPerFrame, maxSpeed, brake, rateFrames);
        }

        /// <summary>
        /// AS3 <c>Unit.maxSpeed</c> as a value the brain moves per state вЂ” see
        /// <see cref="ApplyFlightBrakeToPixels"/> for why the definition's single number is not enough.
        ///
        /// <para><b>Null means "the definition decides".</b> Only a flyer sets this, and only from its
        /// own control ladder; every other unit keeps the definition's <c>moveSpeed</c>, which is the
        /// value AS3 itself reads from <c>&lt;move speed&gt;</c>.</para>
        ///
        /// <para><b>Zero is a real cap.</b> <c>UnitBat.as:265</c> sets <c>maxSpeed = 0</c> for the
        /// stall state, and the <c>isFly</c> arm then decays the velocity by 0.7 per frame until the
        /// deadzone eats it вЂ” the bat coasts to a stop. A sentinel such as <c>-1</c> would have to be
        /// tested for on every read, which is the same check as a nullable, with more room to get
        /// wrong.</para>
        /// </summary>
        public void SetFlySpeedCapPixelsPerFrame(float? maxSpeedPixelsPerFrame)
        {
            _flySpeedCapPixelsPerFrame = maxSpeedPixelsPerFrame;
        }

        [Authoritative(Note = "AS3 maxSpeed flyer override; host-owned Sim truth (F-02)")]
        float? _flySpeedCapPixelsPerFrame;

        private bool _ignoreTileCollisionForStep;

        /// <summary>
        /// AS3 <c>Unit.as:2438</c> вЂ” tile collision runs only <c>if(this.mater)</c>. A pet brain sets
        /// this every tick; the live step consumes it (motor-less <see cref="Move"/> or the motor's
        /// collision walk).
        /// </summary>
        public void SetIgnoreTileCollisionForStep(bool ignore)
        {
            _ignoreTileCollisionForStep = ignore;
        }

        public bool ConsumeIgnoreTileCollisionForStep()
        {
            bool ignore = _ignoreTileCollisionForStep;
            _ignoreTileCollisionForStep = false;
            return ignore;
        }

        /// <summary>
        /// Hand the prop under the feet a share of the unit's downward speed вЂ” AS3
        /// <c>Unit.as:2736</c>, the tail of <c>checkShelf</c>. A unit landing on a crate pushes it down.
        ///
        /// <para><b>This runs where the landing is resolved, not where it is detected.</b> The oracle
        /// performs it inside <c>checkShelf</c>, which is called from the downward branch of <c>run()</c>
        /// вЂ” after <c>forces()</c> has already added this frame's gravity, and before the position
        /// update. <see cref="ResolveGroundState"/> runs <i>before</i> <see cref="ApplyGravity"/> here
        /// (it has to: gravity reads the groundedness it produces), so doing it there would use a
        /// velocity one tick stale. Doing it in the grounded branch of <see cref="ApplyGravity"/> uses
        /// the same number the oracle does вЂ” the speed the unit arrived with вЂ” and the tick's own
        /// gravity increment is skipped anyway because the unit is grounded. The residual difference is
        /// at most one frame of gravity (1 px/frame), and the port's version is the honest impact
        /// speed.</para>
        ///
        /// <para><b>Why no "just landed" latch.</b> The oracle gates this on <c>if(!_loc4_.stay)</c>, so
        /// a settled crate is not pushed and a settling one is pushed every tick until it rests. The
        /// gate does the work a latch would, and it is the oracle's own. See
        /// <see cref="UnitCheckShelfMath.MomentumShareDownwardPixelsPerSecond"/>.</para>
        ///
        /// <para><c>_loc4_.fixPlav = false</c> (<c>:2737</c>) has no port counterpart: <c>fixPlav</c> is
        /// the buoyancy-equilibrium latch (<c>Box.as:28</c>, <c>:625-628</c>, <c>:949-953</c>) and this
        /// port has no buoyancy state machine to clear. Recorded rather than invented вЂ” a field written
        /// and never read is a decoy, which is the failure this port already has four of.</para>
        /// </summary>
        void PushSupportDownIfUnsettled()
        {
            if (_groundProp == null)
            {
                return;
            }

            MapObjectDynamicStateData supportState = _groundProp.runtimeState?.dynamicState;
            if (supportState == null || supportState.stay)
            {
                return;
            }

            float unitDownwardPixelsPerSecond = -_velocity.y * TileQueryConstants.UnitToPixel;

            float share = UnitCheckShelfMath.MomentumShareDownwardPixelsPerSecond(
                unitDownwardPixelsPerSecond,
                Mass,
                _groundProp.GetAs3Massa());

            supportState.velocity = UnitCheckShelfMath.SupportVelocityAfterLanding(
                supportState.velocity, share);
        }

        /// <summary>
        /// Apply friction to slow down horizontal movement.
        /// Replaces: dx -= brake (from Unit.as)
        ///
        /// <para><b>The invented air-friction branch is gone.</b> <c>FRICTION_AIR = 0.1f</c> had no
        /// AS3 counterpart: the only damping AS3 applies outside the <c>stay</c> branch is the water
        /// branch <c>dx *= 0.5</c> (<c>Unit.as:1958</c>) and the flight branch's speed cap, neither
        /// of which is "air friction". This is the same removal the prop census made when it deleted
        /// <c>RoomObjectPhysicsLayer.AirDrag</c>, and for the same reason: a force AS3 does not have
        /// is not a tuning choice, it is a different game.</para>
        ///
        /// <para><b>Still divergent, and named rather than silently changed:</b> AS3 applies braking
        /// only while <c>stay</c> and branches on the walk input toward <c>maxSpeed</c>
        /// (<c>Unit.as:1970-1990</c>). This path has no walk input вЂ” it exists for units with no
        /// motor вЂ” so it brakes toward rest unconditionally. See
        /// <see cref="UnitFallPhysics.GroundBrake"/>.</para>
        /// </summary>
        protected void ApplyFriction()
        {
            // AS3 Unit.as:1967-1990 вЂ” the braking below is the `else` arm of the very branch whose
            // `isFly` arm ApplyGravity already took. Running both would apply two different damping laws
            // to one velocity: the flyer's 0.7 cap-and-deadzone, and then a constant ground deceleration
            // on x. The oracle applies exactly one, and for a flyer it is the former.
            if (IsFlying)
            {
                return;
            }

            SetVelocityX(UnitFallPhysics.GroundBrake(_velocity.x, StepSeconds));
        }

        /// <summary>
        /// Apply calculated velocity to the Rigidbody.
        /// Replaces the position update logic from Unit.as step()
        /// Uses MovePosition for proper kinematic collision detection.
        /// </summary>
        protected void Move()
        {
            // AS3 wraps the whole position integration in `if(!this.fixed)` (Unit.as:1809): the
            // `forces()` and `control()` calls sit ABOVE that gate and still run, but `run()` вЂ” the
            // function holding `X += dx` вЂ” is never called, so X/Y never change. MovePosition is this
            // port's only write to position, so it is the single call the gate has to cover.
            //
            // Two consequences, both the oracle's behaviour rather than a shortcut:
            //   - a fixed unit is immune to knockback DISPLACEMENT. `otbros` has no `fixed` gate
            //     (only `invulner`), so a shot still adds to dx вЂ” the value simply never lands.
            //   - it takes no collision response, because run() also owns wall resolution
            //     (turnX / kray / wall damage) and skipping MovePosition skips the contacts.
            // Its immunity to being MOVED is therefore not a new rule layered on top; it falls out of
            // gating the same single write the oracle gates.
            //
            // AS3 runs tile collision only `if(this.mater)` (`Unit.as:2438`).
            bool ignoreTileCollision = ConsumeIgnoreTileCollisionForStep();

            if (!IsFixed)
            {
                // Read the feet BEFORE the write. MovePosition's effect on Collider2D.bounds within the
                // same step is not something to rely on, and the snap below needs an absolute
                // pre-move reference rather than a post-move one.
                float feetBeforeWorldPixelY = _collider != null
                    ? _collider.bounds.min.y * TileQueryConstants.UnitToPixel
                    : 0f;

                Vector2 deltaUnits = _velocity * StepSeconds;

                // The inhibitor slow вЂ” AS3 `if(slow > 0) { dx *= 0.75; dy *= 0.75; }`
                // (Unit.as:2008-2012). The motored half of this rule is in
                // `TilePhysicsController.StepMotor`, and both use `InhibitorAuraMath.SlowMultiplier` so
                // the two cannot drift.
                //
                // Applied to the DELTA and not to `_velocity` itself: `_velocity` is a forwarding
                // property onto the sim record, and the oracle rebuilds `dx`/`dy` from scratch every
                // frame in `forces()`. Scaling the stored value here would compound 0.75 per step, which
                // at 30 Hz is a unit that stops dead in half a second instead of moving at 75%.
                if (IsSlowed)
                {
                    deltaUnits *= PFE.Systems.Effects.InhibitorAuraMath.SlowMultiplier;
                }

                // AS3 adds the support's last-tick displacement to dx/dy BEFORE the run
                // (`X += (dx + osndx) / param1`, Unit.as:2063) so a unit riding a moving crate is
                // translated with it and is still stopped by walls. Same here: added before the
                // horizontal resolve, so the wall sweep sees the total motion rather than the unit's
                // own velocity alone. Zero when there is no support, so this is a no-op for a unit on
                // a tile or in the air.
                deltaUnits += _groundPropCarryPixels * TileQueryConstants.PixelToUnit;

                // Horizontal motion is resolved against the room's tiles; vertical is not.
                //
                // MovePosition on a Kinematic body is not blocked by static geometry, so before this
                // the only thing that ever stopped a unit was the ground probe below the feet. A unit
                // walked and was knocked straight through walls. See UnitWallMotion.
                // AS3 runs tile collision only `if(this.mater)` вЂ” skip it when the pet is unmaterial.
                if (!ignoreTileCollision)
                {
                    UnitWallResolution wall = ResolveHorizontalMotion(deltaUnits.x);
                    deltaUnits.x = wall.AppliedDeltaXPx * TileQueryConstants.PixelToUnit;

                    // AS3's step-up writes Y as well as X (`Y = _loc2_.phY1`, Unit.as:2133 / :2210), so a
                    // climbed ledge has to move the body up. Applied as an absolute delta from the
                    // pre-move feet, like the prop snap below, because the step's height is a position
                    // (the obstacle's top), not a velocity.
                    if (wall.StepUpPixels > 0f)
                    {
                        deltaUnits.y = wall.StepUpPixels * TileQueryConstants.PixelToUnit;
                    }
                }

                // AS3 snaps Y to the shelf top (`Y = _loc5_`, Unit.as:2358). The porog band is a
                // step-up allowance, not a resting height, so without this a unit can read as grounded
                // while hovering up to 10 px above the crate. Resolved as an absolute delta rather than
                // a second position write, so the unit is placed once per step.
                if (_groundProp != null && _groundPropSurfaceRoomLocalY.HasValue)
                {
                    float surfaceWorldPixelY = UnitCheckShelfMath.FeetWorldPixelY(
                        _groundPropSurfaceRoomLocalY.Value, _tileQuery.OriginPixel.y);

                    deltaUnits.y = (surfaceWorldPixelY - feetBeforeWorldPixelY) * TileQueryConstants.PixelToUnit;
                }

                _rb.MovePosition(transform.position + (Vector3)deltaUnits);
            }

            // Facing is deliberately OUTSIDE the gate. AS3 sets `storona` in control(), which runs
            // before :1809, and setVisPos()/animate() still run for a fixed unit вЂ” so a pinned turret
            // that turns to face what it is shooting at is the oracle's behaviour, not a leak. Gating
            // this would be the tempting "obviously right" move and it would be wrong.
            //
            // Update facing direction based on velocity
            if (_velocity.x > 0.1f) _facingDirection = 1;
            else if (_velocity.x < -0.1f) _facingDirection = -1;

            ApplyFacingToTransform();

            // Debug info
            if (_showDebugInfo)
            {
                Debug.DrawRay(transform.position, _velocity, Color.green);
            }
        }

        /// <summary>
        /// AS3's step-up allowance for this unit right now, in pixels вЂ” <c>stay ? porog :
        /// porog_jump</c> (<c>Unit.as:2131</c> / <c>:2208</c>).
        ///
        /// <para><b>Why it is a property and not a constant.</b> The oracle's values are per-family
        /// and per-state: a generic unit carries <c>porog = 10</c> / <c>porog_jump = 4</c>
        /// (<c>Unit.as:278-279</c>) while the player carries <b>0 standing and 20 walking</b>
        /// (<c>UnitPlayer.as:2530-2569</c>). 10 px is one <c>zForm</c> level and 20 px is two, which is
        /// exactly why a half-tile step is walkable in the original.</para>
        ///
        /// <para>Read at the moment of the step, so it uses the previous tick's grounded flag вЂ” the
        /// same lag AS3's <c>stay</c> has, since <c>stay</c> is written by the ground pass that runs
        /// after <c>run()</c>'s horizontal block.</para>
        /// </summary>
        protected virtual float StepUpAllowancePixels =>
            _isGrounded ? TileQueryConstants.PorogGrounded : TileQueryConstants.PorogAirborne;

        /// <summary>
        /// Sweeps this step's horizontal motion against the room's tiles and returns the distance the
        /// unit may actually travel. See <see cref="UnitWallMotion"/> for why this exists.
        /// </summary>
        /// <remarks>
        /// <para><b>Blocked means stopped, not bounced.</b> AS3 answers a wall with
        /// <c>dx = Math.abs(dx) * this.elast</c> (<c>Unit.as:2144</c> / <c>:2221</c>), and
        /// <c>elast</c> is <c>0</c> for every shipped unit вЂ” <c>Unit.as:242</c> initialises it to zero
        /// and no <c>&lt;move&gt;</c> node in <c>AllData.as</c> authors one. So the response is a dead
        /// stop, which is exactly "cancel the velocity". Only <c>dx</c> is touched: AS3's wall branch
        /// never writes <c>dy</c>, so a unit sliding down a wall keeps falling.</para>
        ///
        /// <para>Three no-op paths, all of them "there is nothing to ask": no room (a unit spawned
        /// outside one), no collider, and no horizontal motion at all вЂ” the last is worth the branch
        /// because it is the common case for a unit that is standing still or only falling.</para>
        /// </remarks>
        /// <returns>The applied horizontal delta and the step-up lift, both in <b>world pixels</b>.
        /// Pixels rather than units because the caller applies both to a pixel-space
        /// <c>deltaUnits</c> in one place, and mixing the two conventions across a return value is
        /// how the 100Г— factor goes missing.</returns>
        protected UnitWallResolution ResolveHorizontalMotion(float deltaXUnits)
        {
            if (_tileQuery == null || _collider == null || deltaXUnits == 0f)
            {
                return new UnitWallResolution(deltaXUnits * TileQueryConstants.UnitToPixel, blocked: false);
            }

            TileBox boxPx = UnitWallMotion.ToMoveBoxPixels(
                _collider.bounds, TileQueryConstants.PixelToUnit);

            UnitWallResolution resolution = UnitWallMotion.Resolve(
                _tileQuery, boxPx, deltaXUnits * TileQueryConstants.UnitToPixel, StepUpAllowancePixels);

            if (resolution.Blocked)
            {
                // AS3 `Unit.as:2069-2080` / `:2225`: a wall writes `turnX` and reflects `dx` by
                // `elast`. `elast` is 0 for every shipped unit, so the reflection is a dead stop for
                // everything except a live bat (`UnitBat.as:47`, also pinned in FlyerController).
                // The position response is unchanged вЂ” UnitWallMotion has already clamped the body
                // flush to the wall face; this only decides what velocity is carried out of it.
                bool hitLeftWall = deltaXUnits < 0f;
                LatchTurnX(hitLeftWall ? 1 : -1);

                SetVelocityX(UnitFlyPhysics.WallBounceVelocityX(_velocity.x, hitLeftWall, WallElasticity));
            }

            return resolution;
        }

        /// <summary>
        /// Mirror the sprite for <see cref="_facingDirection"/>.
        /// Note: in PFE sprites always face right, so left is the flipped case.
        /// </summary>
        protected virtual void ApplyFacingToTransform()
        {
            if (_cachedTilePhysics != null && _facingDirection != 0)
            {
                _cachedTilePhysics.SetFacingDirection(_facingDirection);
                return;
            }

            if (transform.localScale.x != _facingDirection)
            {
                transform.localScale = new Vector3(_facingDirection, 1, 1);
            }
        }

        /// <summary>
        /// Explicitly set the unit's facing direction (+1 for Right, -1 for Left).
        /// </summary>
        public virtual void SetFacing(int direction)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            _facingDirection = direction >= 0 ? 1 : -1;
            ApplyFacingToTransform();
        }

        /// <summary>
        /// The placement's <c>ai</c> attribute, verbatim вЂ” AS3 <c>Unit.aiTip</c>
        /// (<c>Unit.as:404</c>, written once at <c>:619-621</c>: <c>if(param3.@ai.length()) this.aiTip =
        /// param3.@ai;</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Stored raw and interpreted by family, because that is the oracle's own shape.</b>
        /// AS3 keeps one string on the base class and lets each family's constructor decide what its
        /// spellings mean. <see cref="PlacementAi"/> is the interpreted form; this is the input, kept so a
        /// reader can tell "authored nothing" from "authored a spelling I do not know" вЂ” the difference
        /// between <c>ai</c> absent and <c>Rooms.as:1936</c>'s <c>ai="quet"</c> typo, which the oracle
        /// treats as absent and which any normalising match would silently repair.</para>
        /// </remarks>
        [Authoritative(Note = "AS3 aiTip placement attribute; host-owned Sim truth (F-02)")]
        public string PlacementAiTip { get; private set; } = string.Empty;

        /// <summary>
        /// Which family's rules interpret this unit's placement <c>ai</c> вЂ” AS3's own discriminator.
        /// </summary>
        /// <remarks>
        /// <para><b>Why this has to be overridden rather than derived from the unit id.</b> The family is
        /// a <i>class</i> fact in AS3, and the port's class tree does not mirror AS3's:
        /// <c>NecrosController</c> derives from <c>ArmedShooterController</c> here because it shares the
        /// weapon-rolling controller, but <c>UnitNecros extends Unit</c> in the oracle and therefore reads
        /// only <c>stay</c>. A derived family would silently hand the necros the raider's
        /// <c>quiet</c>/<c>sniper</c> spellings. So each concrete controller states its own family, and
        /// the default is <see cref="UnitAiFamily.Generic"/> вЂ” "no <c>aiTip</c> reader at all", which is
        /// what the base <c>Unit</c> and <c>UnitPon</c> are.</para>
        /// </remarks>
        protected virtual UnitAiFamily AiFamily => UnitAiFamily.Generic;

        /// <summary>
        /// The interpreted form of <see cref="PlacementAiTip"/>, computed once in
        /// <see cref="ApplyPlacement"/>. Defaults to <see cref="PlacementAiEffect.None"/>, which is the
        /// correct answer for a unit that was never given a placement (a test spawn) and for every
        /// <see cref="UnitAiFamily.Generic"/> family.
        /// </summary>
        [Authoritative(Note = "Interpreted placement ai flags; host-owned Sim truth (F-02)")]
        PlacementAiEffect _placementAi;

        // The placement `weap` pair вЂ” see ApplyPlacement for why presence and value are separate.
        [Authoritative(Note = "AS3 param3.@weap presence; host-owned Sim truth (F-02)")]
        bool _placementWeapPresent;
        [Authoritative(Note = "AS3 param3.@weap value; host-owned Sim truth (F-02)")]
        string _placementWeapText = string.Empty;

        // AS3 `param3.@red.length()` вЂ” the "this zebra does not wear a cloak" placement flag
        // (UnitZebra.as:26-30). Presence, not value; see ApplyPlacement.
        [Authoritative(Note = "AS3 param3.@red presence; host-owned Sim truth (F-02)")]
        bool _placementRed;

        // AS3 `param3.@unres.length()` (Unit.as:631-634) вЂ” the "this unit does not answer a shout"
        // placement flag. Presence, not value; see ApplyPlacement.
        [Authoritative(Note = "AS3 param3.@unres presence; host-owned Sim truth (F-02)")]
        bool _placementUnres;

        // AS3 `param3.@noagro.length()` вЂ” Unit.as:3071's second term, the placement that never
        // breaks its spawn patience (`RoomsComm`'s colonel). Presence, not value; see ApplyPlacement.
        [Authoritative(Note = "AS3 param3.@noagro presence; host-owned Sim truth (F-02)")]
        bool _placementNoAgro;

        /// <summary>
        /// The interpreted placement <c>ai</c> вЂ” <see cref="UnitPlacementAi.Interpret"/> of
        /// <see cref="PlacementAiTip"/> for <see cref="AiFamily"/>.
        /// </summary>
        public PlacementAiEffect PlacementAi => _placementAi;

        /// <summary>
        /// Whether this placement pins the unit to its post вЂ” AS3's <c>stroll = false</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>Two sources, and only one family honours the second.</b> The placement's own
        /// <c>ai</c> spelling is the first (<c>UnitRaider.as:227-241</c> вЂ” <c>stay</c>, <c>quiet</c>,
        /// <c>sniper</c>; <c>UnitAlicorn.as:206-214</c> вЂ” <c>stay</c>, <c>quiet</c>;
        /// <c>UnitAIRobot.as:49-52</c> вЂ” <c>quiet</c> alone; <c>UnitNecros.as:102</c> вЂ” <c>stay</c>
        /// alone). The unit <i>row</i>'s own <c>&lt;un stay='1'/&gt;</c> is the second
        /// (<c>UnitRaider.as:351-354</c>), and <c>UnitRaider</c>'s constructor is its only reader in the
        /// whole tree вЂ” so the row half is gated on <see cref="UnitAiFamily.Raider"/> rather than applied
        /// to every unit. Exactly one unit authors it (<c>zebra3</c>, <c>AllData.as:361</c>).</para>
        ///
        /// <para><b>What it suppresses, and what it must not.</b> Only the idle <i>wander</i> roll:
        /// <c>if(this.stroll) aiState = Math.floor(Math.random() * 2); else aiState = 0;</c>
        /// (<c>UnitRaider.as:725-742</c>, and the same test at <c>UnitAIRobot.as:204</c> and
        /// <c>UnitAlicorn.as:609</c>). A pinned unit still turns to face, still hears, still sees, still
        /// raises the alarm and still shoots. Suppressing more would make <c>ai="stay"</c> mean "deaf and
        /// blind", which is not what the data says.</para>
        ///
        /// <para><b>Read lazily, not cached in <see cref="ApplyPlacement"/>.</b> The row half needs
        /// <see cref="Definition"/>, and the spawn order is definition в†’ placement, but a caller that
        /// applies a placement before assigning a definition must not get a stale <c>false</c>. The
        /// property form is correct under either order.</para>
        /// </remarks>
        public bool PlacementStaysPut =>
            (_placementAi & PlacementAiEffect.PinsToPost) != 0
            || (AiFamily == UnitAiFamily.Raider && Definition != null && Definition.willStayInPlace);

        /// <summary>
        /// Whether this placement mutes the unit's idle voice barks вЂ” AS3's <c>quiet = true</c>
        /// (<c>UnitRaider.as:231-235</c>, <c>UnitAlicorn.as:210-214</c>,
        /// <c>UnitAIRobot.as:49-52</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Read at the idle call site, not inside <see cref="TryReplic"/>.</b> The oracle's two
        /// readers are <c>if(!this.quiet &amp;&amp; isrnd(0.001)) this.replic("neutral");</c>
        /// (<c>UnitRaider.as:1060</c>, <c>:1079</c>) вЂ” the flag guards the <i>roll</i>, not the method, so
        /// a quiet unit still says <c>attack</c>, <c>dam</c>, <c>die</c> and everything else. Moving the
        /// test into <c>replic</c> would silence a sniper placement's death rattle, which is the opposite
        /// of what <c>ai="quiet"</c> means.</para>
        ///
        /// <para>Its <i>other</i> effect вЂ” clearing <c>stroll</c>, which the oracle's shared branch does
        /// at the same time вЂ” is modelled as <see cref="PlacementStaysPut"/>.</para>
        /// </remarks>
        public bool PlacementIsQuiet => (_placementAi & PlacementAiEffect.Quiet) != 0;

        // в”Ђв”Ђ Speech в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        /// <summary>
        /// AS3 <c>Unit.t_replic</c> (<c>Unit.as:498</c>) вЂ” the speech cooldown, in ticks. Positive means
        /// "not yet", zero or negative means "may speak".
        /// </summary>
        [Authoritative(Note = "AS3 t_replic speech cooldown; host-owned Sim truth (F-02)")]
        protected int _replicCooldown;

        /// <summary>Whether <see cref="_replicCooldown"/> has been seeded with the oracle's random start.</summary>
        [Authoritative(Note = "Speech cooldown seed guard; host-owned Sim truth (F-02)")]
        private bool _replicCooldownSeeded;

        /// <summary>A per-unit voice-set override вЂ” the NPC persona's <c>replic</c>, or <c>"pip"</c>.</summary>
        [LocalOnly(Note = "View/cosmetic; selects the voice set, never replicated")]
        private string _replicaIdOverride;

        /// <summary>
        /// AS3 <c>Unit.id_replic</c> вЂ” the voice set this unit speaks with, or <c>null</c>/empty for a
        /// unit that never speaks.
        ///
        /// <para><b>Resolved from the <c>AllData</c> row, not from the unit asset.</b> The id lives on
        /// the family row's <c>&lt;vis replic='вЂ¦'&gt;</c> and is inherited by every variant, so the
        /// lookup walks <c>@parent</c> вЂ” see <c>ReplicCatalog.SpeakerFor</c>. A subclass with a better
        /// source overrides this: <see cref="PFE.Entities.Player.PlayerController"/> answers
        /// <c>"pip"</c>, and <c>UnitNPCController</c> answers its persona's own id.</para>
        /// </summary>
        public virtual string ReplicaId
        {
            get
            {
                if (!string.IsNullOrEmpty(_replicaIdOverride)) return _replicaIdOverride;

                string unitId = Definition != null ? Definition.id : null;
                return string.IsNullOrEmpty(unitId) ? null : PFE.Systems.Units.ReplicCatalog.Shared.SpeakerFor(unitId);
            }
        }

        /// <summary>
        /// AS3 <c>Unit.msex</c> вЂ” true unless the row authored <c>&lt;vis sex='w'&gt;</c>
        /// (<c>Unit.as:434</c> default, <c>:1279-1281</c> the only writer).
        ///
        /// <para><b>The polarity is the trap.</b> <c>msex</c> defaults to <b>true</b> and is only ever
        /// set false for a female row, so a unit with no <c>sex</c> attribute takes the <i>male</i> half
        /// of a <c>#male|female#</c> splice. Deriving it as <c>gender == Male</c> would send every
        /// unspecified unit вЂ” which is most of them вЂ” down the female branch.</para>
        /// </summary>
        public virtual bool ReplicUsesMaleForms => Definition == null || Definition.gender != Gender.Female;

        /// <summary>
        /// Set the voice set explicitly, for a unit whose id does not resolve one вЂ” an NPC persona
        /// (<c>&lt;npc replic='вЂ¦'&gt;</c>) or the player.
        /// </summary>
        public void SetReplicaId(string replicaId)
        {
            _replicaIdOverride = string.IsNullOrEmpty(replicaId) ? null : replicaId;
        }

        /// <summary>
        /// AS3 <c>t_replic = 0</c> вЂ” the two script verbs that force a line through
        /// (<c>UnitNPC.as:365-369</c> <c>replic("vse")</c>, <c>:386-390</c> <c>replic(param1.val)</c>).
        /// </summary>
        protected void ResetReplicCooldown()
        {
            _replicCooldown = 0;
            _replicCooldownSeeded = true;
        }

        /// <summary>
        /// AS3 <c>Unit.replic(kind)</c> (<c>Unit.as:4813-4850</c>) вЂ” try to say something.
        ///
        /// <para><b>The gates, in the oracle's order.</b> Dead or disabled в†’ silent; no voice set в†’
        /// silent; the <c>dam</c>/<c>die</c> window rolls; then the cooldown. Only after all of those
        /// does a line get looked up, and the cooldown is charged even when the lookup fails вЂ” see
        /// <see cref="ReplicRules.TryOpenWindow"/> for why that order is load-bearing.</para>
        ///
        /// <para><b>Randomness comes from <see cref="UnityEngine.Random"/>, deliberately.</b> The oracle
        /// has one global <c>Math.random()</c> stream and its bark draws are interleaved with gameplay
        /// rolls. The port's seeded stream (<c>IRngService</c>) is what makes loot and spawns
        /// reproducible, so spending it on a cosmetic line would shift every later gameplay roll in the
        /// room вЂ” the exact failure the boss-summon path avoids by composing its own id instead of
        /// calling <c>ResolveSpawnId</c>. A bark must not move a bullet.</para>
        /// </summary>
        /// <returns><c>true</c> when a bubble was emitted.</returns>
        public virtual bool TryReplic(ReplicKind kind)
        {
            return TryReplicCore(kind, IsAlive);
        }

        /// <summary>
        /// <see cref="TryReplic"/> with the aliveness gate passed in, because the death rattle is spoken
        /// <b>while the unit is already at zero HP</b>.
        ///
        /// <para><b>This is not a convenience вЂ” it is the oracle's evaluation order.</b>
        /// <c>Unit.damage()</c> subtracts HP, calls <c>die()</c>, and <c>die()</c> calls
        /// <c>replic("die")</c> <i>before</i> it assigns <c>sost = 3</c> (<c>Unit.as:4333-4343</c>), so
        /// the <c>sost != 1</c> gate at the top of <c>replic</c> still sees a living unit. The port's
        /// <c>IsAlive</c> is already false by then, so passing <c>true</c> here is what reproduces the
        /// oracle rather than an exception to it.</para>
        /// </summary>
        protected bool TryReplicCore(ReplicKind kind, bool alive)
        {
            if (!alive || !isActiveAndEnabled) return false;
            if (kind == ReplicKind.None) return false;

            string speaker = ReplicaId;
            if (string.IsNullOrEmpty(speaker)) return false;

            SeedReplicCooldown();

            // `UnitRaider.replic` вЂ” the flamer/grenadier bodies swap their attack line for a
            // weapon-specific one. Rolled only when the oracle would roll: on an attack frame that is
            // already off cooldown, and only for the two variants that have an alternative.
            if (kind == ReplicKind.Attack && _replicCooldown <= 0)
            {
                int tr = VariantIndex;
                if (tr == ReplicRules.RaiderFlamerTr || tr == ReplicRules.RaiderGrenadierTr)
                {
                    kind = ReplicRules.OverrideRaiderKind(kind, tr, Random.value);
                }
            }

            // `replic` draws the window roll only inside its dam/die arms, so drawing it for every kind
            // would consume two values per attempt instead of one on the common path.
            float windowRoll = kind == ReplicKind.Dam || kind == ReplicKind.Die ? Random.value : 0f;
            float cooldownRoll = Random.value;

            if (!ReplicRules.TryOpenWindow(kind, ref _replicCooldown, windowRoll, cooldownRoll)) return false;

            bool male = ReplicUsesMaleForms;
            bool matureFilter = PFE.UI.PipBuck.PipTextTable.MatureContentFilter;
            string playerName = PFE.Systems.Units.ReplicCatalog.PlayerName;

            if (!PFE.Systems.Units.ReplicCatalog.Shared.TryResolve(
                    Definition != null ? Definition.id : null, kind, Random.value, male, matureFilter,
                    playerName, out string text))
            {
                // The cooldown is already charged. That is AS3's order вЂ” the assignment sits above
                // `Res.repText` вЂ” and it is what stops an act the voice set lacks from retrying every
                // frame of the state that calls it.
                return false;
            }

            PFE.Systems.Units.UnitBarkFeed.Emit(transform.position, text, IsPlayer, Random.value);
            return true;
        }

        /// <summary>
        /// The unit's AS3 <c>tr</c> вЂ” the variant index, derived from the id the way
        /// <c>UnitRaider.as:150</c> composes it (<c>id = parentId + tr</c>). <c>0</c> when the id is the
        /// family row itself or carries no numeric suffix.
        /// </summary>
        /// <remarks>
        /// Derived rather than stored because the importer never wrote a <c>tr</c> field: the variant
        /// <i>is</i> the row, and <c>raider8</c> minus its <c>parentId</c> is the whole answer. The
        /// raider family's <c>raider9</c> is the only <c>tr=9</c> body in the game, and no other family
        /// reaches 8 вЂ” a slaver has six variants, a zebra five, a merc five вЂ” so reading the suffix is
        /// equivalent to reading the oracle's field on every row that exists.
        /// </remarks>
        public int VariantIndex
        {
            get
            {
                if (Definition == null) return 0;
                string id = Definition.id;
                string parent = Definition.parentId;
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(parent)) return 0;
                if (!id.StartsWith(parent, System.StringComparison.Ordinal)) return 0;

                string suffix = id.Substring(parent.Length);
                return int.TryParse(suffix, NumberStyles.Integer, CultureInfo.InvariantCulture, out int tr) ? tr : 0;
            }
        }

        /// <summary>
        /// The damage-path bark вЂ” <c>if(this.hp &gt; 0 &amp;&amp; !this.player &amp;&amp; this.isrnd()) this.replic("dam");</c>
        /// (<c>Unit.as:3962-3965</c>).
        ///
        /// <para><b>Two gates, one line.</b> This method owns the 50 % call-site roll and
        /// <see cref="TryReplic"/> owns the 5 % window roll, so a hit has a 2.5 % chance of producing a
        /// line. Collapsing them would make every wounded enemy complain on every bullet, and the
        /// oracle's split is the reason a firefight has any chance of staying quiet.</para>
        ///
        /// <para><b>Called only while the unit is still alive.</b> The oracle's <c>hp &gt; 0</c> test is
        /// after the subtraction, so a killing blow barks <c>die</c>, never <c>dam</c>.</para>
        /// </summary>
        protected void TryBarkDamaged()
        {
            if (IsPlayer) return;
            if (!ReplicRules.IsRandom(Random.value, ReplicRules.DamageBarkChance)) return;
            TryReplic(ReplicKind.Dam);
        }

        /// <summary>
        /// The death rattle вЂ” <c>replic("die")</c> inside <c>die()</c>'s corpse branch
        /// (<c>Unit.as:4333-4335</c>).
        ///
        /// <para><b>Only when the body survives the blow.</b> The branch is
        /// <c>else if(this.trup &amp;&amp; this.hp &gt; -this.maxhp * 2)</c> вЂ” an overkill past twice the
        /// unit's maximum HP falls through to the blood/burn arms instead, so a corpse torn apart by a
        /// rocket does not get a last word. The port's equivalent of that threshold is
        /// <see cref="UnitStats.CorpseDestroyed"/>.</para>
        /// </summary>
        protected void TryBarkDeath()
        {
            if (_unitStats != null && _unitStats.CorpseDestroyed) return;
            TryReplicCore(ReplicKind.Die, alive: true);
        }

        /// <summary>
        /// Seed <see cref="_replicCooldown"/> with AS3's construction-time value
        /// (<c>Math.random() * 100 - 50</c>, <c>Unit.as:498</c>).
        ///
        /// <para><b>Seeded lazily as well as in <c>Awake</c>.</b> EditMode never runs <c>Awake</c> for
        /// <c>AddComponent</c> (see <see cref="ResolvePhysicsComponents"/>), and a unit built by a
        /// fixture must not start with a cooldown of zero вЂ” that would make the first bark of every
        /// fixture deterministic, hiding exactly the gate the fixture is meant to pin.</para>
        /// </summary>
        private void SeedReplicCooldown()
        {
            if (_replicCooldownSeeded) return;
            _replicCooldownSeeded = true;
            _replicCooldown = ReplicRules.InitialCooldown(Random.value);
        }

        /// <summary>
        /// Whether this placement stops the unit closing distance вЂ” AS3's <c>moving = false</c>, set by
        /// the <c>sniper</c> spelling alone (<c>UnitRaider.as:236-241</c>).
        /// </summary>
        /// <remarks>
        /// <c>UnitRaider.as:768-771</c> is the reader that matters: <c>if(!this.moving) aiState = 4;</c>
        /// runs <i>after</i> the state has been chosen and before it executes, so it beats even the dash
        /// roll at <c>:765</c>. Six placements in the shipped rooms author <c>ai="sniper"</c> вЂ” two
        /// slavers, two rangers, one zebra, one raider.
        /// </remarks>
        public bool PlacementHoldsPosition => (_placementAi & PlacementAiEffect.HoldsPosition) != 0;

        /// <summary>
        /// Whether this placement raises the unit's weapon skill to 2 вЂ” AS3's <c>weaponSkill = 2</c>, set
        /// by the <c>sniper</c> spelling alone (<c>UnitRaider.as:236-241</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Consumed since Block 3.</b> <c>EnemyController.EffectiveWeaponSkill</c> reads this
        /// flag (with the row's <c>&lt;comb skill&gt;</c> and <c>setLevel</c>'s 3.5 %-per-level scale)
        /// and feeds it to <c>EnemyWeaponStatSource.WeaponSkillMultiplier</c>, which divides the spread
        /// (<c>Weapon.as:1454-1458</c>) and multiplies damage (<c>:1627-1630</c>) вЂ” so <c>2</c> is
        /// "half the spread" for a sniper placement (RAID-04 / SLAV-06).</para>
        /// </remarks>
        public bool PlacementUsesSniperSkill => (_placementAi & PlacementAiEffect.SniperSkill) != 0;

        /// <summary>
        /// Read this unit's authored placement вЂ” AS3's <c>Unit</c> constructor reading its <c>node</c>.
        ///
        /// <para><b>Facing is base behaviour, not a per-controller one.</b> <c>Unit.as:596-611</c>
        /// resolves <c>@turn</c> in the <i>base</i> constructor: positive в†’ right, negative в†’ left, and
        /// <b>absent в†’ a coin flip</b> (<c>storona = this.isrnd() ? 1 : -1</c>). <c>UnitTrain.as:16-30</c>
        /// repeats all three cases, which is exactly why an earlier plan put this in the dummy вЂ” the
        /// subclass duplicates the base rather than owning the rule.</para>
        ///
        /// <para><b>The value is resolved once, at population time.</b> The coin flip needs the spawn
        /// stream, which belongs to <c>RoomPopulator</c> вЂ” the layer that generated the room вЂ” not to the
        /// presenter that draws it. So the facing arrives on <see cref="UnitInstance.facingDirection"/>
        /// and this method only applies it. See <see cref="ResolveFacing"/> for the rule.</para>
        /// </summary>
        public virtual void ApplyPlacement(UnitInstance placement)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            if (placement == null)
            {
                return;
            }

            _facingDirection = placement.facingDirection;
            ApplyFacingToTransform();

            // AS3 `this.hero = param3.@hero` (Unit.as:645). The placement carries it, the definition
            // never does вЂ” see _heroTier. Absent or unparseable leaves the tier at 0, which is AS3's
            // field default and therefore an ordinary, non-hero unit.
            if (int.TryParse(placement.GetAttribute("hero", string.Empty), NumberStyles.Integer,
                             CultureInfo.InvariantCulture, out int hero))
            {
                _heroTier = hero;
            }

            // AS3 `param3.@name` (Unit.as:614-618) вЂ” the authored name of a unique enemy, and in the
            // port also the carrier of a *generated* one: RoomPopulator writes the name it drew into
            // this same attribute, because the draw has to come from the spawn stream (see
            // RollEliteTier). `Res.txt("u", name)` is the oracle's lookup, so an authored id such as
            // `madfox` becomes "Mad Fox" while a generated name misses the table and is used verbatim.
            string placementName = placement.GetAttribute("name", null);
            if (!string.IsNullOrEmpty(placementName))
            {
                _eliteName = LocaliseUnitName(placementName);
            }

            // AS3 `Location.as:1204` вЂ” `setHero` runs at creation, right after `setLevel`. It has to
            // come after the name read, because `setHero` keeps an authored name and only generates one
            // when there is none.
            ApplyHeroTier();

            // AS3 `if(param3 && param3.@fraction.length()) fraction = param3.@fraction;`
            // (UnitTurret.as:140-142, and the same read on every other placed unit). Assigned only
            // when the placement actually authored one вЂ” `fraction = null` on the placement means
            // "the row was silent", which must leave the definition's value standing. Writing the
            // nullable straight through would be wrong in the other direction: a second
            // ApplyPlacement call with a silent placement would erase an earlier override.
            if (placement.fraction.HasValue)
            {
                _instanceFaction = placement.fraction;
            }

            // `_loc5_.trup = false;` on a wave spawn (`Location.as:3019`) вЂ” see UnitInstance.runtimeNoCorpse.
            // Applied unconditionally so a re-applied placement cannot leave a stale latch behind.
            SetRuntimeNoCorpse(placement.runtimeNoCorpse);
            // AS3 `UnitTurret.reprog` (<c>UnitTurret.as:23, 160-163, 396, 409</c>) вЂ” the explicit
            // "this turret was reprogrammed" flag, as distinct from a merely authored
            // `fraction="100"` placement. The placement record carries it when homeAtk applies
            // `hack(2)` (<c>Location.as:1229-1238</c>); `TrapController.Hack(1/2)` also sets it at
            // runtime. Sticky like `_instanceFaction`: a later silent placement must not erase it.
            if (placement.reprogrammed)
            {
                IsReprogrammed = true;
            }

            // AS3 `Unit.as:619-621` вЂ” the placement's `ai` attribute, read ONCE on the base unit into
            // `aiTip`, then interpreted by each family's own constructor (`UnitRaider.as:227-241`,
            // `UnitAlicorn.as:206-222`, `UnitAIRobot.as:49-52`, `UnitNecros.as:102`). The port had NO
            // reader for a non-NPC placement's `ai` at all (`UnitNPCController.SetPlacement` was the only
            // `GetAttribute("ai")` in the tree), so the surf room's seven raiders вЂ” six authored
            // `ai="stay"` and one `ai="quiet"` вЂ” patrolled where the oracle leaves them standing, and
            // three `ai="stay"` hellhounds would have been pinned by a global mapping even though the
            // oracle's hellhound reads none of it.
            //
            // One read, one copy: `AiFamily` is the discriminator and `UnitPlacementAi.Interpret` is the
            // table. A brain reads the answer back through the `Placement*` properties rather than
            // re-reading `GetAttribute("ai")`, which is how two units of the same family end up
            // disagreeing about their own data.
            PlacementAiTip = placement.GetAttribute("ai", string.Empty) ?? string.Empty;
            _placementAi = UnitPlacementAi.Interpret(AiFamily, PlacementAiTip);

            // AS3 `UnitRaider.as:170` вЂ” the placement's `weap` attribute, the middle arm of the raider
            // family's three-way weapon choice. Captured here, next to `ai`, for the same reason: it is a
            // placement fact, `ApplyPlacement` is the one place a placement is read, and a second reader
            // would be a second copy.
            //
            // TWO fields, not one, and that is not redundancy. `GetAttribute("weap", "")` answers "" for
            // both an absent attribute and an authored empty one, and the oracle tells the two apart вЂ”
            // `param3.@weap.length()` counts attributes, so `weap=""` is present and means "explicitly
            // unarmed", while absent means "roll the unit row". Two shipped zebras author `weap=""`
            // (RoomsMbase.as:4246, RoomsSerial.as:6253) and would be armed by a value-only read.
            //
            // Only `UnitRaider`'s own subclasses read this in AS3, so the reader gates on
            // `AiFamily == Raider` exactly as the `ai` mapping does; see UnitPlacementWeapon.
            _placementWeapPresent = MapObjectDataUtility.HasAttribute(
                placement.attributes, UnitPlacementWeapon.AttributeName);
            _placementWeapText = _placementWeapPresent
                ? (placement.GetAttribute(UnitPlacementWeapon.AttributeName, string.Empty) ?? string.Empty)
                : string.Empty;

            // AS3 `if(Boolean(param3) && Boolean(param3.@red.length()))` (UnitZebra.as:26-30) вЂ” the
            // "red" zebra, the one that does not wear a cloak. Read as a PRESENCE test, not as a value:
            // `.length()` counts matching attributes, so `red="0"` would still set the flag. All five
            // shipped placements author `red="1"` (RoomsSerial2.as:2151-2156, :2653), but reproducing
            // the presence test is what keeps a future `red="0"` from silently meaning "cloaked".
            //
            // Only UnitZebra reads it, and it is the only reader of the attribute in the whole oracle вЂ”
            // so the read is unconditional here (like `weap`) and the *interpretation* is gated on the
            // family in ArmedShooterBrain, where the family id is already resolved.
            _placementRed = MapObjectDataUtility.HasAttribute(placement.attributes, "red");

            // AS3 `if(param3.@unres.length()) this.unres = true;` (Unit.as:631-634) вЂ” the one-shot
            // deafness to a neighbour's `budilo` shout (`:4279`). Presence, not value, for the same
            // reason as `red`: `.length()` counts matching attributes. Ten shipped placements author
            // it вЂ” the `rubanok` slaver and the `room_5_0` sniper raider among them вЂ” and every one
            // of them is a set-piece the original game does not let the room wake.
            //
            // Read unconditionally here (like `weap` and `red`), because `Unit` is the class that owns
            // the field; the gate is inside `EnemyBrain.Budilo`, where the receiver is inspected.
            _placementUnres = MapObjectDataUtility.HasAttribute(placement.attributes, "unres");

            // `noagro` вЂ” the placement-level half of AS3's `oduplenie` freeze (`Unit.as:3071`). Only one
            // shipped placement authors it (`rooms_comm/room_2_0`, the colonel's scripted scene), and
            // without it that unit would walk out of its own cutscene the moment the player is glimpsed.
            _placementNoAgro = MapObjectDataUtility.HasAttribute(placement.attributes, "noagro");

            // AS3 `Unit.create` -> the base constructor's `inter` вЂ” the Interact built from the placed
            // node's own `<item>` children, which `Unit.dropLoot` opens with (`if(inter) inter.loot();`,
            // Unit.as:4450-4455). Kept by reference rather than copied: the `UnitInstance` is the room's
            // own record, it outlives the unit, and AS3's `inter` likewise holds the node.
            _placementItems = placement.items;

            // AS3 `Unit.as:637` вЂ” `questId = param3.@qid`, the placement's kill-quest key. Split
            // children inherit it (`UnitBloat.as:172-174`).
            _questId = placement.GetAttribute("qid", string.Empty) ?? string.Empty;
        }

        /// <summary>The placement's own <c>&lt;item&gt;</c> children, or <c>null</c>.</summary>
        public List<MapObjectItemData> PlacementItems => _placementItems;

        [Authoritative(Note = "Placement item children (drop loot); host-owned Sim truth (F-02)")]
        private List<MapObjectItemData> _placementItems;

        /// <summary>AS3 <c>Unit.questId</c> вЂ” the placement's <c>qid</c>, or <c>""</c>.</summary>
        public string QuestId => _questId;

        [Authoritative(Note = "AS3 Unit.questId from placement qid; host-owned Sim truth (F-02)")]
        private string _questId = string.Empty;

        /// <summary>
        /// Whether this placement authored a <c>weap</c> attribute at all, regardless of its value вЂ”
        /// AS3's <c>param3.@weap.length()</c>. See <see cref="PlacementWeaponMode"/> for why the two
        /// questions are separate.
        /// </summary>
        public bool PlacementWeapPresent => _placementWeapPresent;

        /// <summary>
        /// The placement's <c>weap</c> text, or <c>""</c> when the attribute was absent.
        /// </summary>
        public string PlacementWeapText => _placementWeapText;

        /// <summary>
        /// Whether this placement authored <c>red</c> at all вЂ” AS3's <c>param3.@red.length()</c>, the
        /// "this zebra does not wear a cloak" flag (<c>UnitZebra.as:26-30</c>). Read by
        /// <c>ArmedShooterBrain</c> for the zebra family only; every other family ignores it, exactly as
        /// the oracle does.
        /// </summary>
        public bool PlacementIsRed => _placementRed;

        /// <summary>
        /// Whether this unit ignores a neighbour's shout вЂ” AS3 <c>Unit.unres</c>
        /// (<c>Unit.as:488</c>, written from the placement's <c>unres</c> attribute at <c>:631-634</c>
        /// and read by <c>budilo()</c> at <c>:4279</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Why a set-piece placement needs it.</b> The named fights вЂ” <c>rubanok</c> the
        /// slaver, the <c>room_5_0</c> sniper raider, the Madfox hero raider, the <c>davilka</c>
        /// <c>eqd</c> вЂ” are authored <c>unres="1"</c> so that clearing the room around them does not
        /// also start the fight they are holding still for. Without the flag, every one of those
        /// encounters could be triggered by a random ally dying two tiles away.</para>
        ///
        /// <para><b>It gates the shout, not perception.</b> AS3's <c>budilo</c> is the only reader;
        /// an <c>unres</c> unit still sees, still hears the player's own noise, still panics when shot
        /// and still calls for help. It is deaf to its <i>allies'</i> alarm only.</para>
        /// </remarks>
        public bool IsUnresponsiveToShouts => _placementUnres;

        /// <summary>
        /// Whether this placement holds its spawn patience indefinitely вЂ” AS3 <c>Unit.noAgro</c>,
        /// read off the placement in <c>actions()</c>'s <c>oduplenie</c> gate (<c>Unit.as:3071</c>).
        ///
        /// <para><b>One shipped placement authors it</b> (<c>rooms_comm/room_2_0.asset:248</c>, the
        /// colonel's scene). Its effect in the oracle is to stop <c>oduplenie</c> from draining at all,
        /// i.e. <c>findCel()</c> keeps returning <c>false</c> for as long as the flag is set вЂ” the unit
        /// simply never notices the player. The port's reader is
        /// <c>EnemyBrain.AggroGraceHolds</c>.</para>
        /// </summary>
        public bool PlacementNoAgro => _placementNoAgro;

        /// <summary>
        /// What <see cref="PlacementWeapPresent"/>/<see cref="PlacementWeapText"/> mean for this unit's
        /// weapon вЂ” AS3's three-way choice, as a value.
        /// </summary>
        public PlacementWeaponMode PlacementWeaponMode =>
            UnitPlacementWeapon.Resolve(_placementWeapPresent, _placementWeapText);

        /// <summary>
        /// Raised by the brain when it starts a placement's authored unit alarm script
        /// (<c>&lt;scr eve="alarm"&gt;</c> / <c>alarm="вЂ¦"</c>). <c>RoomUnitSpawner</c> subscribes and
        /// forwards to its <c>AreaTriggerSystem</c>, which owns the room's <c>ScriptRunner</c> вЂ” the
        /// same ownership split as the death script (<c>AreaTriggerSystem.OnUnitDestroyed</c>).
        /// </summary>
        public event System.Action<UnitController> UnitAlarmScriptRequested;

        /// <summary>Ask the room's scripting layer to start this unit's authored alarm script.</summary>
        public void RequestUnitAlarmScript()
        {
            UnitAlarmScriptRequested?.Invoke(this);
        }

        /// <summary>
        /// AS3 <c>Unit.command(param1, param2)</c> (<c>Unit.as:4784-4811</c>) вЂ” a script action
        /// addressed to this unit by uid or code.
        ///
        /// <para><b>The base vocabulary is short on purpose.</b> <c>Unit.command</c> forwards to
        /// <c>Obj.command</c> (<c>Obj.as:221-229</c> вЂ” whose verb is <c>show</c>, the camera focus) and
        /// then handles <c>activate</c> and <c>fraction</c>. The rest of the script-facing verbs live
        /// on subclasses: <c>UnitNPC</c> (<c>show</c>, <c>fly</c>, <c>sign</c>, <c>ai</c>, <c>rep</c>, вЂ¦)
        /// and the raider family's <c>off</c>/<c>on</c>/<c>turn</c> (<c>UnitRaider.as:1559-1588</c>).
        /// Putting those family verbs here would make every unit answer them.</para>
        ///
        /// <para><b><c>activate</c> is the resurrection verb, not a spawn.</b>
        /// <c>Unit.as:4787-4798</c> clears <c>noAct</c>/<c>disabled</c>, re-runs <c>setNull(true)</c> +
        /// <c>addVisual()</c> and emits the <c>tele</c> particle вЂ” it is what brings a removed unit
        /// back. The port models the two flags it owns (<see cref="IsVisible"/> plus the effect-free
        /// path) and leaves the particle emitter to the effect system, which the spawner already
        /// wires.</para>
        ///
        /// <para><b><c>fraction</c> rewrites the unit's side at runtime</b> and, in the oracle, also
        /// re-arms <c>warn</c> вЂ” <c>warn = (fraction != F_PLAYER)</c>. That second half matters: it is
        /// what makes a captured turret stop shooting the player, and it is why this writes the
        /// per-instance override rather than the definition.</para>
        /// </summary>
        /// <returns>
        /// <c>true</c> when this class or a subclass recognised and ran the verb. <c>false</c> lets the
        /// caller try the object host and then report an unmatched uid вЂ” see
        /// <see cref="PFE.Systems.Map.Scripting.IUnitCommandHost"/>.
        /// </returns>
        public virtual bool Command(string verb, string value)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            if (string.IsNullOrEmpty(verb))
            {
                return false;
            }

            switch (verb.Trim().ToLowerInvariant())
            {
                case "activate":
                    // Unit.as:4787-4798. The oracle clears `noAct` and `disabled` and re-adds the
                    // visual; the port's equivalent pair is the visibility flag and (for the callers
                    // that set it) the dead flag, which `IsAlive` derives from the stats.
                    SetVisible(true);
                    return true;

                case "fraction":
                    // Unit.as:4799-4810 вЂ” `this.fraction = int(param2)`, and `warn` follows. Non-numeric
                    // coerces to NaN in AS3 and every comparison against it is false, so the port
                    // treats an unparseable value as "leave it alone" rather than inventing Neutral вЂ”
                    // the same call RoomPopulator.ResolvePlacementFaction makes for the authored case.
                    if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture,
                                     out int fraction))
                    {
                        _instanceFaction = (FactionType)fraction;
                    }

                    return true;

                case "show":
                    // Obj.as:221-229 (`Unit.as:4784-4811` calls super.command): `cam.showOn = true;
                    // showX = X; showY = Y;`. The script action `show targ="sharp"` reaches this
                    // through RoomUnitSpawner.UnitCommand, so it returns handled rather than warning.
                    CameraFollow.ShowOnUnit(transform.position);
                    return true;

                default:
                    return false;
            }
        }

        /// <summary>
        /// AS3's <c>@turn</c> resolution (<c>Unit.as:596-611</c>), as a pure function so the only
        /// varying input is the coin flip the caller supplies.
        ///
        /// <para>A <b>present but non-positive</b> <c>turn</c> is not the same as an absent one: AS3
        /// only tests <c>&gt; 0</c> and <c>&lt; 0</c>, so <c>turn="0"</c> leaves <c>storona</c> at
        /// whatever it was (<c>Obj.as:24</c> initialises it to 1) and never reaches the coin flip вЂ” the
        /// flip lives in the attribute's <c>else</c> branch. Collapsing those two cases would make a
        /// <c>turn="0"</c> unit face a random direction.</para>
        ///
        /// <para><b>Parsed as a float, not an int, because AS3 compares against a coerced Number.</b>
        /// <c>@turn &gt; 0</c> on <c>"1.5"</c> is true in AS3, so an integer parse would send a
        /// fractional turn down the fall-through path instead of the positive one. Non-numeric values
        /// coerce to <c>NaN</c>, whose comparisons are both false вЂ” the same fall-through as
        /// <c>"0"</c>, which <c>float.TryParse</c> reproduces exactly.</para>
        /// </summary>
        public static int ResolveFacing(string turn, int currentFacing, PFE.Core.Rng.IRngService rng)
        {
            if (!string.IsNullOrEmpty(turn))
            {
                if (float.TryParse(turn, NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
                {
                    if (value > 0f) return 1;
                    if (value < 0f) return -1;
                }

                return currentFacing;
            }

            if (rng == null)
            {
                return currentFacing;
            }

            return rng.Chance(0.5f) ? 1 : -1;
        }

        /// <summary>
        /// Add external force (explosions, knockback, etc.).
        /// Replaces Unit.as forces() function.
        /// </summary>
        public void AddForce(Vector2 force)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            _velocity += force;
        }

        /// <summary>
        /// Set horizontal velocity directly.
        /// </summary>
        public void SetVelocityX(float velocityX)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            // Phase 1.5: _velocity is a forwarding property onto the live record now, and a property
            // cannot be assigned through (`_velocity.x = ...` would write into a temporary copy).
            // This setter is the single legal write path for the X half, and every in-class site
            // routes through it.
            SimData.Vx = velocityX;
        }

        /// <summary>
        /// Set vertical velocity directly (for jumping).
        /// </summary>
        public void SetVelocityY(float velocityY)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            SimData.Vy = velocityY;
        }

        /// <summary>
        /// AS3 <c>Unit.levit</c> вЂ” the levitation magnitude, where <b>1</b> is the unit's own lift,
        /// <b>2</b> is a telekinetic hold (or the zombie's pull), and the alicorn/boss stamp
        /// <c>Pers.teleEnemy</c> (60) or its tr2 half (30). <see cref="IsLevitated"/> is the
        /// <c>levit &gt; 0</c> gate both gravity drivers read; <see cref="LevitationKind"/> keeps
        /// "holding itself up" separate from "held by someone else".
        /// </summary>
        public enum UnitLevitationKind
        {
            None = 0,
            Self = 1,
            Held = 2
        }

        [Authoritative(Note = "AS3 levit magnitude; host-owned Sim truth (F-02)")]
        public int LevitationTicks { get; private set; }

        [Authoritative(Note = "AS3 Unit.fracLevit; host-owned Sim truth (F-02)")]
        public int HeldByFaction { get; private set; }

        [Authoritative(Note = "AS3 levit == 1 versus held; host-owned Sim truth (F-02)")]
        public UnitLevitationKind LevitationKind { get; private set; }

        [LocalOnly(Note = "View-only telekinesis aura flag; never replicated")]
        public bool IsTelekinesisGlowActive { get; private set; }

        [LocalOnly(Note = "View-only saved renderer tint before the telekinesis aura; never replicated")]
        private Color _telekinesisGlowBaseColor;

        [LocalOnly(Note = "View-only guard for the saved renderer tint; never replicated")]
        private bool _hasTelekinesisGlowBaseColor;

        /// <summary>
        /// Is this unit levitated (by its own lift or by a telekinetic hold)? AS3 <c>levit &gt; 0</c>.
        /// </summary>
        public bool IsLevitated => LevitationTicks > 0;

        /// <summary>AS3 <c>levit == 1</c> вЂ” the unit is holding itself up rather than being held.</summary>
        public bool IsSelfLevitated => LevitationKind == UnitLevitationKind.Self;

        /// <summary>AS3 <c>levit == 2</c> / the telekinetic hold.</summary>
        public bool IsHeldLevitated => LevitationKind == UnitLevitationKind.Held;

        /// <summary>AS3 <c>fracLevit</c> on a unit вЂ” the faction holding it, or 0.</summary>
        public int FracLevit => HeldByFaction;

        /// <summary>
        /// Set or clear <see cref="IsLevitated"/>. The caller owns the lifetime: AS3 clears it in
        /// <c>superSilaVse()</c> and on death (<c>UnitZombie.as:353, 1214-1221</c>), and a stale flag
        /// would leave a unit floating for ever with nothing on screen to explain it.
        /// </summary>
        public void SetLevitated(bool levitated)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            if (levitated)
            {
                LevitationTicks = 2;
                LevitationKind = UnitLevitationKind.Held;
                return;
            }

            LevitationTicks = 0;
            LevitationKind = UnitLevitationKind.None;
            HeldByFaction = 0;
            SetTelekinesisGlow(false);
        }

        /// <summary>
        /// Stamp the full telekinetic-hold state on a grabbed unit: AS3 <c>levit</c>, <c>fracLevit</c>,
        /// and the purple <c>teleFilter</c> aura (<c>UnitAlicorn.as:1170-1190</c>,
        /// <c>UnitBossAlicorn.as:621-641</c>).
        /// </summary>
        public void SetTelekineticHoldState(int levitationTicks, FactionType holderFaction, bool showAura)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            LevitationTicks = Mathf.Max(0, levitationTicks);
            LevitationKind = LevitationTicks > 0
                ? UnitLevitationKind.Held
                : UnitLevitationKind.None;
            HeldByFaction = (int)holderFaction;
            if (LevitationTicks > 0)
            {
                _isGrounded = false;
            }
            SetTelekinesisGlow(showAura && LevitationTicks > 0);
        }

        /// <summary>Release a telekinetic hold's levitation, faction stamp and aura together.</summary>
        public void ClearTelekineticHoldState()
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            LevitationTicks = 0;
            LevitationKind = UnitLevitationKind.None;
            HeldByFaction = 0;
            SetTelekinesisGlow(false);
        }

        /// <summary>Cosmetic telekinesis aura вЂ” AS3 <c>vis.filters = [teleFilter]</c>.</summary>
        public void SetTelekinesisGlow(bool active)
        {
            if (IsTelekinesisGlowActive == active)
            {
                return;
            }

            IsTelekinesisGlowActive = active;

            if (_visualRenderer == null)
            {
                return;
            }

            if (active)
            {
                _telekinesisGlowBaseColor = _visualRenderer.color;
                _hasTelekinesisGlowBaseColor = true;
                Color tinted = _telekinesisGlowBaseColor;
                _visualRenderer.color = new Color(tinted.r * 0.75f, tinted.g * 0.55f, tinted.b, tinted.a);
            }
            else if (_hasTelekinesisGlowBaseColor)
            {
                _visualRenderer.color = _telekinesisGlowBaseColor;
                _hasTelekinesisGlowBaseColor = false;
            }
        }

        /// <summary>
        /// Add a velocity to this unit in <b>AS3's units вЂ” pixels per 30 Hz frame</b>, routed to
        /// whichever movement layer is actually stepping it.
        ///
        /// <para><b>Why <see cref="AddForce"/> is not enough.</b> That method writes
        /// <c>_velocity</c>, the Unity-units-per-second field the <i>motor-less</i> path integrates. A
        /// motor-driven unit (the shipped default) keeps its velocity in <c>TilePhysicsController.dx/dy</c>
        /// and never reads <c>_velocity</c>, so a force added there is silently discarded вЂ” the same
        /// two-storage trap <c>EnemyBrain.MoveHorizontal</c> documents for horizontal speed.</para>
        ///
        /// <para><b>Additive, not absolute</b> вЂ” AS3's telekinetic writes
        /// <c>teleUnit.dx += l1</c> (<c>UnitZombie.as:1181</c>), so a pull composes with whatever the
        /// target is already doing instead of teleporting it to a speed.</para>
        /// </summary>
        /// <param name="velocityPixelsPerFrame">The delta to add, in AS3's px/frame.</param>
        public void AddVelocityPixelsPerFrame(Vector2 velocityPixelsPerFrame)
        {
            if (_cachedTilePhysics != null)
            {
                _cachedTilePhysics.AddForce(velocityPixelsPerFrame.x, velocityPixelsPerFrame.y);
                return;
            }

            _velocity += velocityPixelsPerFrame * TileQueryConstants.PerFrameVelocityToUnitsPerSecond;
        }

        /// <summary>
        /// AS3 <c>cast_kdash</c>'s impulse (<c>Spell.as:359-363</c>): <c>dx += x; dy += y;</c> followed
        /// by <c>gg.kdash_t = frames</c>.
        ///
        /// <para><b>Why not <see cref="AddVelocityPixelsPerFrame"/> alone.</b> The added velocity is the
        /// easy half; the <i>timer</i> is what makes a dash a dash. AS3's <c>forces()</c> takes the
        /// <c>kdash_t</c> arm <b>first</b> (<c>UnitPlayer.as:716-723</c>), which skips gravity and keeps
        /// the impulse intact for its whole duration вЂ” without it, gravity pulls the dash out of the air
        /// on the next tick. The motor's <c>Dash</c> already owns that arm (<c>dashTimer</c>), so the
        /// spell routes through it rather than duplicating the flag.</para>
        ///
        /// <para><b>A unit with no motor takes the plain add.</b> The shipped player always has one
        /// (<c>PfeDebugSettings.UnitMotor</c> is on), so this fallback is the bare-fixture path; it
        /// moves the body but does not suppress gravity, which is the honest behaviour for a rig that
        /// has no <c>forces()</c> to suppress. It does cancel levitation, because that half is the
        /// unit's own state and not the motor's.</para>
        /// </summary>
        /// <param name="velocityPixelsPerFrame">The clamped impulse, in AS3 px/frame.</param>
        /// <param name="frames">AS3 <c>kdash_t</c> вЂ” the dash's duration in 30 Hz frames.</param>
        public void ApplySpellDash(Vector2 velocityPixelsPerFrame, int frames)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);

            // `this.owner.levit = 0` вЂ” outside the motor branch because it is unit state, and a
            // levitated unit with no motor would otherwise keep the 0.8 damping that eats the dash.
            SetLevitated(false);

            if (_cachedTilePhysics != null)
            {
                // The raw impulse, not direction + speed: the oracle ADDS a vector, and normalising it
                // here is what let the motor's assign-shaped Dash overwrite a fall with the dash.
                _cachedTilePhysics.SpellDash(
                    velocityPixelsPerFrame,
                    frames / PFE.Core.SimClock.FramesPerSecond,
                    PFE.Systems.Magic.SpellEffectMath.KdashDropThroughFrames(frames)
                        / PFE.Core.SimClock.FramesPerSecond);
                return;
            }

            AddVelocityPixelsPerFrame(velocityPixelsPerFrame);
        }

        /// <summary>
        /// AS3 <c>Unit.throu</c> (<c>Unit.as:296</c>) вЂ” ask this unit's ground probe to ignore one-way
        /// platforms, so it falls through whatever it is standing on.
        ///
        /// <para><b>The caller asserts it every tick it wants the drop</b>, exactly as
        /// <c>UnitZombie.control()</c> recomputes the oracle's flag every frame (<c>:857-864</c>). This is
        /// a level, not a one-shot: see <see cref="_dropThroughPlatforms"/> for why, and for why the
        /// clearing is the writer's job rather than a timer's.</para>
        ///
        /// <para><b>Nothing happens until the next step.</b> The flag is read by
        /// <see cref="ResolveGroundState"/>, which <see cref="StepUnit"/> runs once per step; the caller
        /// is the brain, whose tick is ordered before the unit's. Setting it after a step and reading the
        /// answer in the same tick would see the previous tick's groundedness вЂ” the same ordering trap
        /// <c>TilePhysicsController</c>'s motor-side verb has.</para>
        /// </summary>
        public virtual void SetDropThroughPlatforms(bool shouldDropThrough)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            _dropThroughPlatforms = shouldDropThrough;
        }

        /// <summary>
        /// Ground detection using collision normals вЂ” the <b>fallback</b> path, used only when this
        /// unit has no room and therefore no tile query (see <see cref="SetTileQuery"/>).
        /// Replaces the tile-based ground checking from AS3.
        /// </summary>
        private void OnCollisionEnter2D(Collision2D collision)
        {
            // Client puppets run these callbacks too (kinematic contacts still fire), but on a client
            // The record is mirror truth owned by snapshots вЂ” a local Unity contact must not originate
            // writes into it. The HostWriteGuard in SetVelocityY used to throw here every physics step
            // (75k times in one MP session); in a release player the guard compiles out and the write
            // landed anyway. Skip the whole fallback on any non-host context.
            if (SimAuthorityContext.Current != SimWriteContext.HostSimulation) return;

            if (HasUpwardContact(collision))
            {
                _supportingColliders.Add(collision.collider);
                _isGrounded = true;
                SetVelocityY(0); // Stop falling
            }
        }

        private void OnCollisionStay2D(Collision2D collision)
        {
            if (SimAuthorityContext.Current != SimWriteContext.HostSimulation) return;

            if (HasUpwardContact(collision))
            {
                _supportingColliders.Add(collision.collider);
                _isGrounded = true;
                SetVelocityY(Mathf.Min(_velocity.y, 0)); // Don't fall through floor
            }
            else
            {
                // A side contact: it never made this unit grounded, so it must not keep it that way.
                _supportingColliders.Remove(collision.collider);
            }
        }

        /// <summary>
        /// Clear groundedness only when the collider that left was one of the supports.
        ///
        /// <para><b>This was unconditional, and that was a real defect.</b> Any collider leaving
        /// cleared the flag вЂ” including the player, who only interpenetrates a unit because both
        /// Rigidbody2D bodies are Kinematic (<c>m_BodyType: 1</c>) and neither can push the other. So
        /// brushing past a unit cancelled its groundedness, gravity started, and because a Kinematic
        /// body's <c>MovePosition</c> is not blocked by static geometry the unit then sank out of the
        /// room. The user's report вЂ” "I pass through them, they start to fall down" вЂ” is this line.</para>
        ///
        /// <para>A set rather than a bool, because a unit can rest on more than one collider and only
        /// the last support's exit may unground it. Entries are dropped by
        /// <see cref="OnCollisionStay2D"/> when a contact stops being upward, so a support that
        /// silently disappears cannot strand a stale entry.</para>
        /// </summary>
        private void OnCollisionExit2D(Collision2D collision)
        {
            // Same authority gate as the enter/stay handlers: on a client the record's IsGrounded is
            // mirror truth and a local contact lifecycle must not write it.
            if (SimAuthorityContext.Current != SimWriteContext.HostSimulation) return;

            _supportingColliders.Remove(collision.collider);

            if (_supportingColliders.Count == 0)
            {
                _isGrounded = false;
            }
        }

        /// <summary>
        /// Whether any contact in this collision has a normal pointing up вЂ” the port's stand-in for
        /// AS3's <c>isLaz</c> on the no-tile-query path.
        /// </summary>
        private static bool HasUpwardContact(Collision2D collision)
        {
            foreach (ContactPoint2D contact in collision.contacts)
            {
                if (contact.normal.y > 0.7f)
                {
                    return true;
                }
            }

            return false;
        }

        // Public getters

        public bool IsGrounded => _isGrounded;
        public void SetGrounded(bool grounded)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            bool wasGrounded = _isGrounded;
            _isGrounded = grounded;
            if (grounded && !wasGrounded)
            {
                HeldByFaction = 0;
            }
        }
        public Vector2 Velocity => _velocity;
        public int FacingDirection => _facingDirection;

        /// <summary>
        /// AS3 <c>Unit.areaTestTip</c> (<c>Unit.as:442</c>) вЂ” the key an <c>Area</c> matches to decide
        /// whether this unit is its activator (<c>Area.as:316-331</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Two classes write it in the oracle, and only one of them matters for a fight.</b>
        /// <c>UnitBossNecr.as:82</c> sets <c>"en"</c> in the constructor, which is what makes the eight
        /// <c>port</c> areas of <c>bossnecr1</c> teleport <i>her</i>; her summons inherit it
        /// (<c>:668</c>). <c>UnitRaider.as:494,709,737</c> writes <c>"raider"</c> for a script-driven
        /// interaction. Empty is the AS3 default and matches no area, so an unset tip is inert.</para>
        ///
        /// <para><b>Why it lives on the controller and not the definition.</b> It is set in code by the
        /// class constructor, not authored in <c>AllData.as</c> вЂ” an importer cannot see it, exactly like
        /// the zebra's <c>tupizna</c>/<c>dash</c> constants.</para>
        /// </remarks>
        public string AreaTestTip { get; set; } = string.Empty;

        /// <summary>
        /// This unit's collision rectangle in room-local pixels, y-up вЂ” the port's answer to AS3
        /// <c>Obj.areaTest</c>'s <c>X1/X2/Y1/Y2</c> (<c>Obj.as:287-294</c>).
        /// </summary>
        /// <remarks>
        /// A public wrapper around <see cref="RoomLocalFeetBoundsPixels"/> because the area poll lives in
        /// <see cref="PFE.Systems.Map.Rendering.RoomUnitSpawner"/>, which is not a subclass. The
        /// protected method stays the single implementation so the room-origin subtraction cannot drift
        /// between the two callers.
        /// </remarks>
        public Rect RoomLocalBoundsPixels() => RoomLocalFeetBoundsPixels();

        /// <summary>
        /// This unit's collision rectangle in pixels relative to an explicit room origin, so a room-bound
        /// trap or trigger always compares candidates in its own room coordinate frame even if the
        /// candidate is transitioning rooms or carries no <see cref="TileQuery"/>.
        /// </summary>
        public Rect RoomLocalBoundsPixels(Vector2 originPixel) => RoomLocalFeetBoundsPixels(originPixel);

        /// <summary>
        /// AS3 <c>Unit.shX1</c> вЂ” how much of this unit's body width hangs past the <b>left</b> edge of
        /// whatever it is standing on. Negative means that side is fully supported; above <c>0.5</c> means
        /// more than half the body is over the edge; <c>1</c> means nothing was found under it at all,
        /// which is <i>maximal</i> overhang and not a sentinel. Resolved by
        /// <see cref="ResolveGroundState"/>, so it lags the current tick's movement by one step вЂ” which is
        /// exactly what AS3 does, since <c>control()</c> reads what the previous frame's <c>run()</c>
        /// wrote. See <see cref="PFE.Entities.Units.UnitOverhangMath"/>.
        /// </summary>
        public float OverhangLeft => _overhangLeft;

        /// <inheritdoc cref="OverhangLeft"/>
        public float OverhangRight => _overhangRight;

        /// <summary>
        /// The overhang on the side this unit is facing вЂ” AS3's <c>aiNapr &lt; 0 ? shX1 : shX2</c>
        /// selection, which every consumer in the family writes out inline. Kept here rather than at each
        /// call site so "the edge ahead" has one definition and cannot be read as "the edge behind" in one
        /// archetype and not another.
        ///
        /// <para><b>It uses the unit's <i>actual</i> facing, not a desired direction.</b> AS3's
        /// <c>aiNapr</c> is the direction the AI wants to go this tick, which is aliased to <c>storona</c>
        /// everywhere either is written вЂ” so for a patrolling unit the two coincide. For a chasing one
        /// they do not: the port re-derives facing from the target's X every tick
        /// (<c>EnemyBrain.TickCombatChase</c>), so "I want to go left but I am stuck" is not
        /// representable. That is the honest reading of what the port has, and it is recorded rather than
        /// papered over вЂ” see <c>docs/OnEnemiesAndAi/26_вЂ¦md</c> В§2.2.</para>
        /// </summary>
        public float OverhangAhead => UnitOverhangMath.OverhangToward(
            _facingDirection, _overhangLeft, _overhangRight);
        public UnitDefinition Stats => _stats;
        public UnitStats UnitStats => _unitStats;

        /// <summary>
        /// This unit's <b>feet</b> in world units вЂ” AS3's <c>Y</c>, which is also this transform's own
        /// position. Anything that needs "how tall is this unit and where does it stand" вЂ” the weapon
        /// hold point, a mount, a muzzle height вЂ” starts here.
        ///
        /// <para><b>Why the transform and not the collider.</b> Three independent places agree that
        /// the unit's origin is the bottom of its body box, so <c>transform.position.y</c> <i>is</i>
        /// the feet and no collider arithmetic is needed:</para>
        /// <list type="bullet">
        /// <item><description><c>RoomSetup.FindPlayerSpawnPixels</c> returns the top of the ground tile
        /// and comments it "Return pixel position at feet".</description></item>
        /// <item><description><c>TilePhysicsController</c>'s gizmo calls its pixel position
        /// <c>colliderFeet</c> and grows the box <b>upward</b> from it
        /// (<c>TilePhysicsController.cs:1587-1590</c>).</description></item>
        /// <item><description>AS3 <c>Unit.as:1875-1878</c> вЂ” <c>Y1 = Y - scY</c> is the box's top and
        /// <c>Y2 = Y</c> its bottom вЂ” which <c>UnitSpriteAnchor</c> reproduces for spawned
        /// units.</description></item>
        /// </list>
        ///
        /// <para><b>Do not derive this from <c>collider.bounds.min.y</c>.</b> That is the feet only
        /// when the collider's offset is <c>+height/2</c>, which is what
        /// <c>RoomUnitSpawner.cs:330</c> gives every <i>spawned</i> unit вЂ” but the hand-authored
        /// <c>Player.prefab</c> ships a <c>BoxCollider2D</c> with offset <c>(0, 0)</c>, so its bounds
        /// hang half a body below the origin. Using the bounds would put a held weapon 0.35 units too
        /// low for the player and correct for everything else, which is the worst kind of
        /// inconsistency. <see cref="Move"/> uses the bounds deliberately, for the ground-prop probe
        /// only; that is a different question from "where are this unit's feet".</para>
        /// </summary>
        public float FeetWorldY => transform.position.y;

        /// <summary>
        /// This unit's faction вЂ” the team id that decides who may damage whom
        /// (<see cref="PFE.Systems.Weapons.FactionRule"/>).
        ///
        /// <para>AS3 keeps it on the unit and sets the player's <i>in code</i>, not in data:
        /// <c>UnitPlayer.as:385</c> assigns <c>fraction = F_PLAYER</c>, and <c>littlepip</c> carries no
        /// <c>fraction</c> attribute at all. <see cref="PFE.Entities.Player.PlayerController"/>
        /// mirrors that with an override rather than by writing to <c>_stats</c>, which is a
        /// ScriptableObject shared by every instance of the unit вЂ” mutating it at runtime would leak
        /// a value into the project asset.</para>
        ///
        /// <para><b>Three layers, in AS3's order.</b> <c>Unit.as:454</c> defaults the field to
        /// <c>0</c>; the unit's own <c>&lt;unit&gt;</c> row or its <c>parent</c> chain supplies the
        /// value (<c>UnitDataImporter</c> resolves that chain); and the <b>placed</b> <c>&lt;obj&gt;</c>
        /// row overrides both вЂ” <c>UnitTurret.as:140-142</c> <c>if(param3 &amp;&amp;
        /// param3.@fraction.length()) fraction = param3.@fraction;</c>. The placement layer is
        /// <see cref="_instanceFaction"/>, written by <see cref="ApplyPlacement"/>, and it is why the
        /// camp turrets are the player's: every one is authored <c>fraction="100"</c>
        /// (<c>RoomsCamp.as:86-90, 127-130, 794</c>) while the <c>turret</c> row
        /// (<c>AllData.as:1758</c>) carries no <c>fraction</c> at all, so the definition cannot supply
        /// it. <c>UnitTurret</c> does not default to <c>F_PLAYER</c> in its constructor either вЂ”
        /// only <c>hack()</c> (<c>:397-410</c>) assigns it.</para>
        ///
        /// <para><b>Read as the definition's value when the placement is silent.</b>
        /// <c>_instanceFaction ?? _stats.fraction</c> вЂ” not <c>?? Neutral</c>. A silent placement means
        /// "no override", and the definition is a real answer for the 132 units whose rows carry one.
        /// </para>
        ///
        /// <para><b>Not written back to <c>_stats</c>.</b> <c>UnitDefinition</c> is a ScriptableObject
        /// shared by every instance of the unit, so a runtime write would leak one placement's
        /// override into the project asset and into every other room that spawns the same id.</para>
        /// </summary>
        public virtual FactionType Faction =>
            _instanceFaction ?? (_stats != null ? _stats.fraction : FactionType.Neutral);

        /// <summary>
        /// AS3 <c>UnitTurret.reprog</c> (<c>UnitTurret.as:23</c>) вЂ” the explicit "reprogrammed"
        /// flag, separate from <see cref="Faction"/>.
        ///
        /// <para><b>Why a second flag is needed.</b> An authored camp turret is placed with
        /// <c>fraction="100"</c> (<c>F_PLAYER</c>) but never calls <c>hack()</c>, so AS3 leaves its
        /// <c>reprog</c> false: <c>UnitTurret.findCel</c> takes the <c>if(!this.reprog) return
        /// super.findCel()</c> arm (<c>:534-537</c>), which only targets the player (and refused
        /// because same-faction) or a <c>priorUnit</c> that attacked it. Only a turret whose
        /// <c>hack(1)</c>/<c>hack(2)</c> ran вЂ” or a <c>homeAtk</c> spawn, whose <c>hack(2)</c>
        /// runs in <c>Location.createUnit</c> (<c>:1229-1238</c>) вЂ” sets <c>reprog = true</c> and
        /// therefore scans every room unit (<c>:547-557</c>). Reading <c>Faction == Player</c>
        /// instead would make every camp defence shoot across the room at raiders the player has
        /// not engaged, which is a different game from the oracle's calm base turrets.</para>
        ///
        /// <para>Read by <c>EnemyBrain.ScansAllRoomUnits</c>; written by
        /// <see cref="ApplyPlacement"/> (the placement's <c>reprogrammed</c> fact) and
        /// <c>TrapController.Hack</c>.</para>
        /// </summary>
        public bool IsReprogrammed { get; protected set; }

        /// <summary>
        /// Whether a <c>IWeaponHoldPointSource</c> may be attached to <b>this unit's own
        /// GameObject</b> rather than to a child node. Default <c>false</c>.
        ///
        /// <para><b>Why the mount has to ask instead of just looking.</b> A child part is found by a
        /// recursive search that the mount caches against the owner's <c>childCount</c> вЂ” adding a child
        /// moves that number, so the cache invalidates itself. A part added to the unit <i>itself</i>
        /// does not, so the mount needs a separate, cheap way to know it is worth re-checking. Every
        /// armed unit in the game would otherwise pay a native <c>TryGetComponent</c> per tick for a
        /// part only one class in the project ever attaches.</para>
        ///
        /// <para>The one class that does is <c>BossAlicornController</c> (the animated bone table,
        /// <c>UnitBossAlicorn.setWeaponPos</c>). A new self-attaching part must override this, or it
        /// will be found once at spawn and never re-checked.</para>
        /// </summary>
        public virtual bool HostsOwnWeaponHoldPoint => false;

        /// <summary>
        /// Re-point this unit's faction at runtime вЂ” AS3's <c>fraction = Unit.F_PLAYER</c> inside
        /// <c>UnitTurret.hack()</c> (<c>UnitTurret.as:401</c>, <c>:410</c>).
        ///
        /// <para><b>Writes the placement layer, never the definition.</b> <c>UnitDefinition</c> is a
        /// ScriptableObject shared by every instance of the id, so writing the stat would reprogram
        /// every turret in the project the moment one terminal is used. This is the same rule
        /// <see cref="Faction"/> documents for the read side.</para>
        /// </summary>
        public void SetRuntimeFaction(FactionType faction)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            _instanceFaction = faction;
        }

        /// <summary>
        /// AS3 <c>Unit.npc</c> вЂ” whether this unit is a non-combatant (captives, NPCs, vendors). Read
        /// from the definition's <c>&lt;param npc&gt;</c> unless a runtime override was written; see
        /// <see cref="SetRuntimeIsNpc"/>.
        /// </summary>
        public virtual bool IsNpc => _instanceIsNpc ?? (_stats != null && _stats.isNpc);

        /// <summary>
        /// Re-point this unit's <c>npc</c> flag at runtime вЂ” AS3 <c>UnitCaptive.free()</c>'s
        /// <c>npc = false</c> (<c>UnitCaptive.as:124</c>). Writes the per-instance override, never
        /// the shared definition.
        /// </summary>
        public void SetRuntimeIsNpc(bool isNpc)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            _instanceIsNpc = isNpc;
        }

        /// <summary>
        /// AS3 <c>Unit.hack(param1 = 0)</c> (<c>Unit.as:4298-4300</c>) вЂ” the base is an <b>empty
        /// method</b>, so a hack terminal sweeping the room does nothing to an ordinary raider. Only
        /// units that override it react; in the shipped game that is <c>UnitTurret</c>.
        ///
        /// <para><b>0 = shut down, 1 = reprogram to the player, 2 = reprogram silently.</b> The three
        /// arms are <c>UnitTurret.as:385-414</c>. A <c>hack_robot</c> terminal passes
        /// <c>World.w.pers.security</c>, so <c>Pers.security == 0</c> turns turrets <i>off</i> and a
        /// security perk turns them <i>friendly</i> вЂ” the same verb, two very different outcomes.</para>
        /// </summary>
        public virtual void Hack(int mode = 0)
        {
        }

        /// <summary>
        /// Whether this unit is player-controlled.
        /// Enemies don't degrade weapons, have different recoil, etc.
        /// </summary>
        public virtual bool IsPlayer => false;

        // === IDamageable Implementation ===

        [LocalOnly(Note = "Per-call damage type carried by the typed TakeDamage overload; never replicated")]
        private DamageType _pendingDamageType;

        [LocalOnly(Note = "Whether _pendingDamageType is active for the current TakeDamage call; never replicated")]
        private bool _hasPendingDamageType;

        /// <summary>
        /// Apply damage of an explicit type вЂ” AS3 <c>Unit.damage(param1, param2, вЂ¦)</c>'s <c>param2</c>
        /// on the raw (non-resolver) path.
        /// </summary>
        /// <remarks>
        /// <para><b>Carried through the ordinary virtual <see cref="TakeDamage(float)"/> chain</b> so
        /// every subclass override keeps applying вЂ” the player's invulnerability and co-op guards, a
        /// pet's post-death guard, the phoenix's one-shot kill and the enemy brain's notice.</para>
        ///
        /// <para><b>Why the type is not a second copy of the damage path.</b> The raw entry point has
        /// one body and one set of overrides; a parallel typed body would have to duplicate every one
        /// of them and would drift. The pending type is read by
        /// <see cref="IncomingDamageType"/> inside the single virtual body and restored in a
        /// <c>finally</c>, so a nested call cannot leak its type out.</para>
        /// </remarks>
        public void TakeDamage(float damage, DamageType damageType)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);

            DamageType previousType = _pendingDamageType;
            bool hadPendingType = _hasPendingDamageType;
            _pendingDamageType = damageType;
            _hasPendingDamageType = true;
            try
            {
                TakeDamage(damage);
            }
            finally
            {
                _pendingDamageType = previousType;
                _hasPendingDamageType = hadPendingType;
            }
        }

        /// <summary>
        /// The damage type in force for the current hit вЂ” the typed overload's argument while it runs,
        /// otherwise <see cref="DamageType.PhysicalBullet"/>.
        /// </summary>
        protected DamageType IncomingDamageType =>
            _hasPendingDamageType ? _pendingDamageType : DamageType.PhysicalBullet;

        /// <summary>
        /// Apply damage to this unit.
        /// Base implementation uses UnitStats if available.
        /// Subclasses can override for custom behavior (e.g., PlayerController).
        /// </summary>
        /// <remarks>
        /// <para><b>A dead unit is not a no-op вЂ” it is a corpse, and AS3 keeps damaging it.</b>
        /// <c>Unit.damage()</c> has no <c>sost</c> guard (<c>Unit.as:3527-3995</c>), so a hit on a body
        /// still runs the whole reduction block, still does <c>hp -= param1</c>, and still re-enters
        /// <c>die()</c> (<c>:3713-3745</c>) вЂ” which is the mechanism that eventually destroys it. The
        /// <see cref="IsAlive"/> branch below is the death transition; the corpse branch is the
        /// <i>continuation</i> of the same field, and it must not run <see cref="RaiseDeath"/> again
        /// (see <see cref="RaiseDeath"/>).</para>
        /// </remarks>
        public virtual void TakeDamage(float damage)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);

            // A mirrored unit's health is host truth. Applying local damage here would drop its HP on
            // this machine only, and the next snapshot would put it back вЂ” a health bar that flickers
            // and a target that dies and un-dies. The host owns the damage; the snapshot carries the
            // result. This is the per-unit half of "a client never originates authoritative state",
            // and it is per-unit rather than per-process because the local PLAYER is not a mirror and
            // still predicts its own damage.
            if (_replicatedMirror) return;

            if (_unitStats == null)
            {
                Debug.LogWarning($"[{GetType().Name}] TakeDamage called but no UnitStats assigned!");
                return;
            }

            if (!IsAlive)
            {
                ApplyCorpseDamage(damage, IncomingDamageType);
                return;
            }

            // An untyped hit is a bullet-equivalent hit (`D_BUL`), so it must not inherit the type of an
            // earlier elemental hit that did not kill вЂ” otherwise a scripted or dev-console kill could
            // dissolve with a stale preset.
            CorpseData.LastDamageType = IncomingDamageType;
            _unitStats.Damage(damage);

            // AS3 `Unit.as:3765-3768` вЂ” a hit reveals the target to everyone looking, and it is the one
            // demask writer that is an EVENT rather than a per-tick state. It sits after the subtraction
            // and before the death branch, exactly where the oracle has it: a killing blow raises it on
            // a body whose flag no longer matters, which is harmless, while raising it only on survivors
            // would make the fifth hit of a burst stop revealing.
            RaiseDamageDemask();

            // Handle death if applicable
            if (!IsAlive)
            {
                RaiseDeath();
            }
            else
            {
                // `Unit.as:3962-3965` вЂ” the bark sits after the subtraction and behind `hp > 0`, so a
                // killing blow takes the death rattle instead of complaining about the wound.
                TryBarkDamaged();
            }
        }

        /// <summary>
        /// Apply an already-resolved outcome: armour integrity first, then health.
        /// Base implementation delegates to <see cref="UnitStats"/>; subclasses can override.
        /// </summary>
        /// <returns><c>true</c> if this hit broke the armour.</returns>
        public virtual bool ApplyDamage(in DamageOutcome outcome)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);

            // See TakeDamage: a mirrored unit's health is host truth, so a local hit is not applied.
            // The bool answer is "did this break the armour", and nothing broke because nothing was
            // applied вЂ” returning true would tell the shooter it stripped a plate it never touched.
            if (_replicatedMirror) return false;

            if (_unitStats == null)
            {
                Debug.LogWarning($"[{GetType().Name}] ApplyDamage called but no UnitStats assigned!");
                return false;
            }

            // A corpse has no armour integrity left to wear and no shield to spend вЂ” the oracle's
            // armour pool was zeroed by `die()` (`Unit.as:4369`), and re-running the wear path here
            // would write condition onto an item the body is no longer holding. Only the HP half
            // applies, which is exactly what is left of AS3's `hp -= param1`.
            if (!IsAlive)
            {
                ApplyCorpseDamage(outcome.HpDamage, outcome.DamageType);
                return false;
            }

            // AS3 reads `param2` right where it subtracts the HP (`Unit.as:3713-3741`); the port reads it
            // off the outcome here, for the same reason and at the same moment вЂ” before the death branch
            // table can ask which preset the killing blow wanted.
            CorpseData.LastDamageType = outcome.DamageType;

            bool broke = _unitStats.ApplyDamage(outcome);

            // The same raise as TakeDamage's, on the other damage entry point вЂ” see RaiseDamageDemask.
            RaiseDamageDemask();

            // Handle death if applicable
            if (!IsAlive)
            {
                RaiseDeath();
            }
            else
            {
                // See TakeDamage: the damage bark is gated on the unit still being alive after the hit.
                TryBarkDamaged();
            }

            return broke;
        }

        /// <summary>
        /// The unit's armour projection, read by the damage resolver.
        /// <see cref="ArmourState.None"/> when unarmoured or when no stats are assigned.
        /// </summary>
        public virtual ArmourState Armour => _unitStats?.armour ?? ArmourState.None;

        /// <summary>
        /// The unit's vulnerability table, read by the damage resolver.
        /// <see cref="VulnerabilityData.Neutral"/> when nothing is assigned.
        /// </summary>
        /// <remarks>
        /// <para><b>The baseline comes from the definition; the live table comes from
        /// <see cref="UnitStats"/>.</b> That is AS3's own split, and an earlier revision of this comment
        /// collapsed it by claiming the table "belongs where the importer put it" because nothing writes
        /// it. <c>begvulner</c> is a unit's static <c>&lt;vulner&gt;</c> element
        /// (<c>Unit.as:977-984</c>); <c>vulner</c> is <i>derived</i> from it вЂ” and for the player the
        /// derivation is not the identity, because <c>Pers.armorParameters():2067</c> folds the equipped
        /// armour's <c>resist</c> in. A unit with no <see cref="UnitStats"/> has no derivation to run, so
        /// its baseline <i>is</i> its live table; that is why the fallback is the definition itself and
        /// not an error.</para>
        ///
        /// <para><b>Neutral, not identity, when there is no definition</b> вЂ” and that is the value, not a
        /// placeholder. AS3's baseline for a unit with no element is <c>1</c> everywhere except
        /// <c>emp = 0</c> (<c>Unit.as:583-590</c>), and the player has no <c>&lt;unit&gt;</c> in
        /// <c>AllData.as</c> at all, so neutral is exactly right for the player.</para>
        ///
        /// <para><b>What is live today.</b> A NPC spawned through <see cref="Initialize"/> now has its
        /// definition's <c>&lt;vulner&gt;</c> table installed as the <see cref="UnitStats"/> baseline
        /// by <see cref="SeedVulnerabilitiesFromDefinition"/> вЂ” the missing half that left every robot
        /// on <see cref="VulnerabilityData.Neutral"/> and therefore immune to EMP. The player is the
        /// one exception, deliberately: <c>CharacterStats.RecalculateStats</c> derives its table from
        /// perks, skills and the equipped armour and writes the same baseline, so seeding the
        /// definition's row there would be a second writer. A unit with no <see cref="UnitStats"/>
        /// still falls back to the definition directly.</para>
        /// </remarks>
        public virtual VulnerabilityData Vulnerabilities
        {
            get
            {
                if (_unitStats != null)
                    return _unitStats.Vulnerabilities;

                return _stats != null ? _stats.vulnerabilities : VulnerabilityData.Neutral;
            }
        }

        /// <summary>
        /// The unit's natural resistance, read by the damage resolver вЂ” AS3 <c>Unit.skin</c>.
        /// <c>0</c> when no stats are assigned, which is AS3's own default.
        /// </summary>
        /// <remarks>
        /// <para><b>Read from <see cref="UnitStats"/> and not from the definition, deliberately.</b>
        /// <c>skin</c> is not a constant: <c>UnitTrain</c> raises it for the armoured variant
        /// (<c>UnitTrain.as:41-45</c>, <c>skin = 20</c>) and <c>Unit.setLevel()</c> scales it by level
        /// (<c>Unit.as:1611</c>, <c>this.skin *= 1 + this.level * 0.05</c>). So the definition's value is
        /// the <i>baseline</i> and the live value belongs on the mutable stats object вЂ” the same split
        /// as <see cref="Armour"/> and <see cref="Vulnerabilities"/>.</para>
        ///
        /// <para><b>Nothing was reading this, which is why the armoured dummy looked unarmoured.</b>
        /// <see cref="TrainingDummyController"/> has written <c>skinResistance = 20</c> for the
        /// <c>tr='1'</c> variant since the unit slice landed, and <c>DamageCalculator</c> has applied a
        /// <c>skinResistance</c> argument for longer than that вЂ” but the only production caller passed a
        /// literal <c>0f</c>. Exposing it here is what lets <c>DamageSystem</c> read it instead.</para>
        /// </remarks>
        public virtual float SkinResistance => _unitStats?.skinResistance ?? 0f;

        /// <summary>
        /// The player's <c>Pers</c> block вЂ” AS3 <c>UnitPlayer.pers</c> вЂ” or <c>null</c> for anything
        /// that is not the player. <b>This is the one door from a unit to the perk-derived stats.</b>
        /// </summary>
        /// <remarks>
        /// <para><b>Why it exists.</b> Twelve <c>Pers</c> fields drive combat, locomotion and chem
        /// behaviour and are read at the point of use rather than cached on the weapon or the unit:
        /// <c>autoExpl</c> (<c>Bullet.as:784</c>/<c>:825</c>), <c>explRadMult</c>
        /// (<c>Weapon.as:1677</c>, <c>WThrow.as:156</c>), <c>sapper</c> (<c>WThrow.as:169-173</c>),
        /// <c>grenader</c> (<c>WThrow.as:199-203</c>), <c>armorVulner</c> (<c>UnitPlayer.as:3297</c>),
        /// <c>bigGunsSlow</c> (<c>UnitPlayer.as:2488-2490</c>), <c>metaMult</c>
        /// (<c>UnitPlayer.as:955</c>), <c>himTimeMult</c>/<c>himBadMult</c>
        /// (<c>Invent.as:479</c>/<c>:495</c>), <c>drotMult</c> (<c>Weapon.as:973</c>). Every one of
        /// those consumers holds a <see cref="UnitController"/>, not a player вЂ” the explosion path in
        /// <c>Projectile</c>, the spawner, the damage resolver, the heal ticker. They need one way to
        /// ask "does this unit have a <c>Pers</c>?" without each of them doing
        /// <c>is PlayerController</c> and reaching for <c>CharacterStats</c>.</para>
        ///
        /// <para><b>Why <c>null</c> and not a neutral instance.</b> AS3 declares <c>pers</c> on
        /// <c>UnitPlayer</c> only вЂ” <c>Unit</c> has no such field, which is exactly why every read site
        /// in the oracle is either inside <c>UnitPlayer</c> or guarded by <c>owner.player</c>. A
        /// neutral instance would make "this NPC has no perks" indistinguishable from "this NPC's
        /// perks are all rank 0", and the two differ the moment a default is not the identity
        /// (<c>bigGunsSlow</c> defaults to <c>1</c>, meaning <i>heavy guns DO slow you</i>, so a
        /// neutral instance answering <c>0</c> would silently remove the penalty from every NPC).
        /// Consumers therefore test for <c>null</c> and take the oracle's own default вЂ” see each
        /// accessor's doc.</para>
        ///
        /// <para><b>Set on <see cref="PlayerController"/>, never here.</b> The field lives on the
        /// player controller because <c>CharacterStats</c> is created there (<c>PlayerController</c>
        /// installs it as the effect sink); a unit that is not the player has no <c>Pers</c> and must
        /// not grow one.</para>
        /// </remarks>
        public virtual PFE.Systems.RPG.CharacterStats PersStats => null;

        /// <summary>
        /// The unit's spell/boss shield pool, read by the damage resolver вЂ” AS3 <c>Unit.shithp</c>.
        /// <c>0</c> when no stats are assigned or no shield is up, which is AS3's own field default.
        /// </summary>
        /// <remarks>
        /// <para><b>The state lives on <see cref="UnitStats"/>, the rule lives in
        /// <c>SpellShield</c>, and this is only the read the resolver needs.</b> Same split as
        /// <see cref="SkinResistance"/>: the resolver reads it locally and hands back the post-hit pool
        /// on <c>DamageOutcome.ShieldHpAfter</c>, which <c>UnitStats.ApplyDamage</c> writes down.</para>
        ///
        /// <para><b>This is what makes the alicorn's shield actually absorb damage.</b>
        /// <c>AlicornController</c> used to keep its own private <c>_shieldHp</c> and subtract from it
        /// in an overridden <c>ApplyDamage</c> вЂ” a second, divergent absorption that the resolver knew
        /// nothing about, so the shield neither fed <c>shitArmor</c> into the reduction nor set
        /// <c>allVulnerMult</c>, and nothing else in the game could see it.</para>
        /// </remarks>
        public virtual float ShieldHp => _unitStats?.ShitHp ?? 0f;

        /// <summary>
        /// The shield's flat rating вЂ” AS3 <c>Unit.shitArmor</c> (<c>Unit.as:160</c>, default <c>20</c>).
        /// Read only while <see cref="ShieldHp"/> is positive.
        /// </summary>
        /// <remarks>
        /// Forwarded rather than answered with AS3's field default of <c>20</c>: the rating is
        /// per-unit (the alicorn sets <c>25</c>, or <c>50</c> on tr3 вЂ” <c>UnitAlicorn.as:152/172</c>) and
        /// <c>UnitTurret.as:507</c> sets it to <c>0</c> while its shield is up, so a constant here would
        /// be wrong for both. A unit with no stats answers <c>0</c>, which contributes nothing вЂ” the
        /// unshielded behaviour.
        /// </remarks>
        public virtual float ShieldArmor => _unitStats?.ShitArmor ?? 0f;

        /// <summary>
        /// The tier that selects this unit's shield <b>dome</b> вЂ” AS3's <c>tr</c> as the shield visual
        /// reads it (<c>UnitAlicorn.as:191</c>). <c>0</c> for every unit that is not an alicorn.
        /// </summary>
        /// <remarks>
        /// <para><b>It is a read on the controller rather than a field on the unit's data row because
        /// the oracle decides it by class.</b> <c>if(this.tr == 3) new visShit2() else new visShit()</c>
        /// lives in the alicorn's constructor, and the three dome classes are instantiated by three
        /// different unit classes. So the tier is a property of the controller, exactly like
        /// <see cref="IsPlayer"/> and <see cref="IsNonLiving"/>.</para>
        ///
        /// <para><b>Separate from <see cref="ShieldHp"/> on purpose.</b> The pool decides <i>whether</i>
        /// a dome shows; this decides <i>which</i>. A unit can have one without the other вЂ” the
        /// player's <c>sp_mshit</c> shield has a pool and its own dome that is not one of these three,
        /// and an un-imported <c>visShit2</c> leaves a tr3 alicorn with a pool and no exact dome.</para>
        /// </remarks>
        public virtual int ShieldOverlayTier => 0;

        /// <summary>
        /// Whether this unit draws <c>visShit3</c> вЂ” the dome <c>UnitBossAlicorn</c> builds
        /// (<c>UnitBossAlicorn.as:123-127</c>), the only place the oracle instantiates it.
        /// </summary>
        /// <remarks>
        /// <b>Nothing returns <c>true</c> today, and that is correct.</b> The boss alicorn's dome is a
        /// one-shot: <c>die():709-712</c> plays it from frame 2 on the first lethal hit and revives the
        /// boss, rather than the pool-driven show/hide every other dome uses. <c>BossAlicornController</c>
        /// therefore answers <c>false</c> вЂ” see the note there. This member is kept because the mapping
        /// and the <c>boss</c> clip slot are real; only the play-once driver is missing.
        /// </remarks>
        public virtual bool UsesBossShieldOverlay => false;

        /// <summary>
        /// Whether this unit is one of the classes that can ever have a positive
        /// <see cref="ShieldHp"/> вЂ” and therefore the only ones that need a shield <b>dome</b> built.
        /// </summary>
        /// <remarks>
        /// <para><b>AS3's own list, from the places that write <c>shithp</c>:</b> the <c>sp_mshit</c>
        /// spell (<c>Spell.as:309-316</c>, which targets the caster and is how the <i>player</i> gets
        /// one) and three bosses that set it directly вЂ” <c>UnitAlicorn.as:1090</c>,
        /// <c>UnitBossDron.as:275</c>, <c>UnitBossUltra.as:441/452</c>. <c>UnitBossAlicorn</c> is
        /// <b>not</b> on the list despite declaring <c>shitMaxHp</c>/<c>t_shit</c>/<c>shitArmor</c>: it
        /// never assigns <c>shithp</c>, so its pool is 0 for its whole life. An ordinary NPC is the same
        /// вЂ” building a renderer for one is a component and a poll that can never draw anything.</para>
        ///
        /// <para><b>Only the ordinary alicorn answers true today.</b> <c>BossDron</c> and
        /// <c>BossUltra</c> still carry private shield fields that the damage pipeline cannot see, so a
        /// dome for them would poll a pool that never moves. They are deliberately left out until that
        /// shield is moved onto <see cref="ShieldHp"/> like the alicorn's вЂ” recorded, not forgotten.</para>
        /// </remarks>
        public virtual bool HasSpellShieldOverlay => false;

        /// <summary>
        /// AS3 <c>Unit.knocked</c> вЂ” this unit's susceptibility to being thrown. Authored on the
        /// definition's <c>&lt;move&gt;</c> node; AS3's own default is <c>1</c>.
        /// </summary>
        /// <remarks>
        /// <b>From the definition, not <see cref="UnitStats"/>,</b> unlike <see cref="Armour"/> and
        /// <see cref="SkinResistance"/> вЂ” nothing scales it at runtime in AS3, so there is no live copy
        /// to prefer. A unit with no definition answers <c>1</c> rather than <c>0</c>, because <c>0</c>
        /// is not "no data" here: it is the authored "cannot be moved" flag that turrets, <c>fixed</c>
        /// units and <c>UnitBossNecr</c>'s shadow all carry.
        /// </remarks>
        public virtual float Knocked => _stats != null ? _stats.knocked : 1f;

        /// <summary>
        /// AS3 <c>Unit.massa</c> вЂ” the weight divisor, already divided by 50 as AS3 does. See
        /// <see cref="UnitDefinition.Massa"/> for why the raw attribute is not this number.
        /// </summary>
        /// <remarks>
        /// Falls back to AS3's field default of <c>1</c> when no definition is assigned вЂ” the same value
        /// <see cref="KnockbackMath"/> substitutes for a non-positive mass вЂ” so a unit the spawner has
        /// not initialised yet is knocked back normally rather than not at all.
        /// </remarks>
        public virtual float Mass => _stats != null ? _stats.Massa : 1f;

        /// <summary>
        /// AS3 <c>Obj.levitPoss</c> вЂ” whether the player may telekinetically hold this unit.
        /// Default <c>true</c>; only <c>&lt;move levit='0'&gt;</c> clears it (<c>Unit.as:1094-1097</c>).
        /// </summary>
        public virtual bool LevitPoss => _stats == null || _stats.levitPoss;

        /// <summary>AS3 <c>Unit.levit_max</c> вЂ” hold budget in ticks; <c>0</c> = unlimited.</summary>
        public virtual float LevitMax => _stats != null ? _stats.levitMax : 0f;

        /// <summary>AS3 <c>Unit.noBox</c> вЂ” immune to prop/box contacts (Unit.as:4213).</summary>
        public virtual bool ImmuneToBoxes => _stats != null && _stats.ResolveImmuneToBoxes();

        /// <summary>
        /// AS3 <c>Unit.alarma(sourceX, sourceY)</c> вЂ” alert this unit to a disturbance (a telekinetic
        /// grab calls it with the player's position, <c>UnitPlayer.as:1821-1824</c>). Base is a no-op;
        /// <c>EnemyController</c> forwards it to its brain.
        /// </summary>
        public virtual void Alarma(float sourceX = -1f, float sourceY = -1f)
        {
        }

        /// <summary>
        /// AS3 <c>Unit.collisionTip</c> вЂ” whether this unit <b>exchanges momentum</b> when its contact
        /// attack lands (<c>Unit.as:196</c>, default <c>1</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Read on the ATTACKER, in <see cref="TryContactAttack"/>.</b> AS3's test is
        /// <c>if(param1.collisionTip == 1)</c> (<c>Unit.as:4151</c>) inside the <i>target's</i>
        /// <c>udarUnit</c>, where <c>param1</c> is the striker вЂ” so this is the striker's flag. A
        /// <c>false</c> here means "this unit's claw does not shove", not "this unit cannot be shoved";
        /// the latter is <see cref="Knocked"/> and they are independent.</para>
        ///
        /// <para><b>Six AS3 subclasses set it to <c>0</c>, all in their constructors, and five of them
        /// are ported.</b> <c>UnitSlime.as:65</c>, <c>UnitSpectre.as:33</c>, <c>UnitNecros.as:29</c>,
        /// <c>UnitBossDron.as:60</c> and <c>UnitThunderHead.as:147</c> each override this to
        /// <c>false</c> on their controller. <c>UnitScythe.as:44</c> is the sixth and has no controller
        /// to override вЂ” the scythe is a self-propelled blade entity whose <c>forces()</c> is empty
        /// (<c>UnitScythe.as:56-58</c>), not an archetype вЂ” so it is a recorded gap.</para>
        ///
        /// <para><b><c>true</c> is the right fallback</b> and AS3's own field default. Answering
        /// <c>false</c> for a unit with no definition would silently disable the shove for the whole
        /// roster, which is the state the port was in before this landed.</para>
        ///
        /// <para><b>Virtual, like <see cref="IsFixed"/>, <see cref="Knocked"/> and
        /// <see cref="Mass"/>,</b> because AS3 assigns it per <i>class</i> and the port's importer has no
        /// attribute to read вЂ” <c>collisionTip</c> appears in no unit row. A controller is the class
        /// the port does have.</para>
        /// </remarks>
        public virtual bool CollisionTip =>
            UnitCollisionImpulseMath.CollisionTipDefault
            && !UnitCollisionImpulseMath.DisablesContactExchange(Definition != null ? Definition.id : null);

        // === IBloodSpraySource вЂ” AS3 `Unit.blood` and `scX`/`scY` ==============================
        //
        // A second optional interface, for the same reason `IEffectReceiver` is one: AS3's blood block
        // lives inside `Unit.damage()` (`Unit.as:3844-3899`), so it is a Unit behaviour. A damageable
        // that is not a unit вЂ” a crate, a mine вЂ” does not implement this, and the damage path then
        // emits no blood for it, which is what the type system is being asked to say.

        /// <summary>
        /// AS3 <c>Unit.blood</c> вЂ” <c>0</c> = none, <c>1</c> = red, <c>2</c> = green, <c>3</c> = pink.
        /// </summary>
        /// <remarks>
        /// <b>From the definition, not <see cref="UnitStats"/>,</b> because AS3 never mutates it after
        /// construction. The fallback is <see cref="BloodType.None"/>, AS3's own field default
        /// (<c>Unit.as:416</c>) вЂ” not red. A unit whose spawner has not assigned a definition yet must
        /// not spray red blood, and <c>None</c> is also the flag that means "immune to bleed"
        /// (<c>:1417-1420</c>).
        /// </remarks>
        public virtual BloodType BloodType => _stats != null ? _stats.bloodType : BloodType.None;

        /// <summary>
        /// AS3 <c>scX</c>/<c>scY</c> in pixels вЂ” the authored <c>&lt;phis sX sY&gt;</c> pair.
        /// </summary>
        /// <remarks>
        /// <see cref="UnitDefinition.Width"/>/<see cref="UnitDefinition.Height"/> hold the same numbers
        /// divided by 100 (the importer's pixel в†’ Unity-unit conversion), so this multiplies back. It is
        /// deliberately pixels and not Unity units: the caller is placing particles in AS3 room-local
        /// pixels, and a silent Г—100 in the middle of that is exactly the coordinate mistake lesson #51
        /// records.
        /// </remarks>
        public virtual Vector2 SpriteSizePixels => _stats != null
            ? new Vector2(_stats.Width * 100f, _stats.Height * 100f)
            : Vector2.zero;

        /// <summary>
        /// This unit's origin in Unity world space вЂ” AS3's <c>X</c>/<c>Y</c>, which is the <b>bottom</b>
        /// of the body box and its horizontal centre (<c>Unit.as:1875-1878</c>:
        /// <c>Y1 = Y - scY</c>, <c>Y2 = Y</c>, <c>X1 = X - scX / 2</c>, <c>X2 = X + scX / 2</c>).
        /// </summary>
        /// <remarks>
        /// <para>See <see cref="IBloodSpraySource.WorldPosition"/> for why it is the origin rather than
        /// the sprite's centre вЂ” the blood block expresses every emission as an offset from
        /// <c>X</c>/<c>Y</c>, so handing in the centre would double-apply the half-height.</para>
        ///
        /// <para><b>A Unity read inside a tick, recorded rather than hidden.</b> The damage drain runs on
        /// <c>SimLoop</c>, and the sim's contract is that a tick reads no <c>Transform</c>. This one
        /// does, for the same reason <c>Projectile.ApplyHoming</c> does: the value is consumed by a
        /// presentation emit and never feeds back into a simulation decision, and units have no
        /// sim-owned position to read instead. The failure mode is a unit whose blood lags its body by
        /// one frame вЂ” a visual artefact, not a divergence that can compound.</para>
        /// </remarks>
        public virtual Vector3 WorldPosition => transform.position;

        /// <summary>
        /// AS3's <c>if(!(this.player &amp;&amp; World.w.alicorn))</c> (<c>Unit.as:3861</c>) вЂ” false for every
        /// unit that is not the player in the armour, which is every unit but one.
        /// </summary>
        /// <remarks>
        /// <b>Virtual rather than a <c>UnitStats</c> read</b> because the flag it needs is the player's
        /// (<c>World.w.alicorn</c> is a global, not a per-unit field), and <c>UnitStats</c> is shared
        /// with enemies who must never see it. <c>PlayerController</c> is the only override; see its
        /// remarks for why a caller-side world flag would be wrong.
        /// </remarks>
        public virtual bool SuppressesBloodSpray => false;

        // === IEffectVisualSink вЂ” AS3 `Effect.stepEffect` / `Effect.secEffect` ====================
        //
        // A third optional interface, for the same reason `IBloodSpraySource` is one: AS3's effect
        // visuals are emitted from inside `Effect`, but a flame needs a sprite, a transform and a room,
        // and none of those exist on `UnitStats`. So the stats object forwards its effect ticks here and
        // this class supplies the presentation reads and does the emitting.

        /// <summary>
        /// The room's emitter, handed over by <see cref="SetParticleEmitter"/>. Null means "show
        /// nothing" and is legal вЂ” see that method.
        /// </summary>
        [LocalOnly(Note = "View reference; room particle emitter, never replicated")]
        private RoomParticleEmitter _particleEmitter;

        /// <summary>
        /// Reused between emits so a burning unit does not allocate a list on every tick. Safe because
        /// the rules clear it on entry and the emit loop is synchronous.
        /// </summary>
        [LocalOnly(Note = "View/cosmetic; reused emit list, never replicated")]
        private readonly List<ParticleEmit> _effectVisualEmits = new List<ParticleEmit>();

        /// <summary>
        /// AS3 <c>sost &lt; 4</c> вЂ” the unit is still in the world and still drawn.
        /// </summary>
        /// <remarks>
        /// <para><b>This used to be <c>=&gt; IsAlive</c>, and that was the corpse bug in one line.</b>
        /// AS3's <c>sost</c> is <c>1</c> alive, <c>2</c> dying, <c>3</c> corpse, <c>4</c> removed, and a
        /// corpse is inside the <c>&lt; 4</c> test: it is still in <c>loc.units</c>, still drawn, still
        /// solid and still takes damage. Collapsing <c>3</c> and <c>4</c> into "not alive" is what made
        /// a body absorb infinite rounds and stop a penetrator. See <see cref="CorpseState"/>.</para>
        /// </remarks>
        public virtual bool IsInWorld => IsAlive || IsCorpse;

        /// <summary>
        /// Whether this unit is a body rather than a live creature вЂ” AS3 <c>sost == 3</c>.
        /// </summary>
        public bool IsCorpse =>
            CorpseData.State == CorpseState.Corpse || CorpseData.State == CorpseState.Dissolving;

        /// <summary>
        /// Whether the body has been taken out of the world вЂ” AS3 <c>sost == 4</c>. A resurrecting
        /// zombie must check this: AS3 only counts its timer down while the corpse still exists
        /// (<c>UnitZombie.as:219</c>, <c>sost == 3 &amp;&amp; isRes &amp;&amp; t_res &lt; 20</c>), so a body the player
        /// destroyed can no longer get up.
        /// </summary>
        public bool IsCorpseRemoved => CorpseData.State == CorpseState.Removed;

        /// <summary>
        /// Whether the body is in an active dissolve вЂ” AS3's <c>sost == 3</c> with a live
        /// <c>Desintegr</c>. A resurrecting zombie treats this like <see cref="IsCorpseRemoved"/>: the
        /// body is already burning away and must not stand back up mid-dissolve.
        /// </summary>
        public bool IsDissolvingCorpse => CorpseData.State == CorpseState.Dissolving;

        // === Corpse lifecycle storage (thread J, Phase 2) ==========================================
        //
        // <b>Where the state lives: in the UnitWorld slot, not in fields on this class.</b> The four
        // pieces AS3's `sost`/`die()` branch table needs вЂ” the state, the dissolve countdown, the
        // dissolve preset, and the killing blow's damage type вЂ” moved into <see cref="UnitCorpseData"/>
        // as the second domain beside the stealth record, and this surface forwards. The view-only
        // halves (the per-body dissolve material, the captured tint) stay below as [LocalOnly]
        // fields: they never approach the wire, and a sim store must not hold Unity objects. The
        // record shares `_stealthHandle` вЂ” both domains live and die with the same unit, so one
        // handle names both of its slots. The state machine itself (<see cref="CorpseState"/>) moved
        // to PFE.Sim.Units with the record.

        /// <summary>
        /// The fallback copy of the corpse record for a unit whose loop carries no
        /// <see cref="UnitWorld"/> вЂ” every offline fixture's situation. Initialised to the same
        /// <see cref="UnitCorpseData.Default"/> a fresh world slot starts at, so the two storage
        /// paths are indistinguishable through the public surface.
        /// </summary>
        [LocalOnly(Note = "Fixture fallback store for the corpse domain; see PFE.Core.SimLoop.UnitWorld")]
        private UnitCorpseData _localCorpse = UnitCorpseData.Default;

        /// <summary>
        /// The read/write view of this unit's corpse record вЂ” the world slot beside the stealth one
        /// when a world is pushed, the local fallback otherwise. <b>Borrowed, not stored:</b> callers
        /// hold the ref for one mutation block and re-acquire it on the next access, exactly as
        /// <see cref="StealthData"/> documents.
        /// </summary>
        private ref UnitCorpseData CorpseData
        {
            get
            {
                UnitWorld world = StealthWorld;
                if (world == null)
                {
                    return ref _localCorpse;
                }

                EnsureStealthSlot(world);
                return ref world.AccessCorpse(_stealthHandle);
            }
        }

        /// <summary>
        /// The dissolve preset chosen for this unit's body, or <see cref="DesintegrTip.None"/> before a
        /// dissolve starts (and again once the body has been released).
        /// </summary>
        protected DesintegrTip CorpseTip => CorpseData.Tip;

        /// <summary>
        /// Record the damage type of the hit that is about to kill or dissolve this unit вЂ” AS3's
        /// <c>Unit.damage()</c> remembering <c>param2</c> for <c>die()</c>.
        /// </summary>
        protected void SetLastDamageType(DamageType damageType)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            CorpseData.LastDamageType = damageType;
        }

        /// <summary>
        /// The per-body dissolve material, created when the burn starts and destroyed when it ends.
        /// </summary>
        /// <remarks>
        /// <para><b>One material per dissolving body, not one shared.</b> A <c>SpriteRenderer</c> binds its
        /// sprite's texture through its own property block, so driving <c>_Dissolve</c> with
        /// <c>SetPropertyBlock</c> on a shared material would drop <c>_MainTex</c> and draw a white quad.
        /// See <see cref="DesintegrMaterial"/>.</para>
        ///
        /// <para><b>Null is a legal, working state.</b> No shader (stripped from a player build, or a
        /// headless test host) means the dissolve falls back to the alpha fade, which is what the port
        /// did before this landed.</para>
        /// </remarks>
        [LocalOnly(Note = "View reference; per-body dissolve material, never replicated")]
        private Material _desintegrMaterial;

        /// <summary>
        /// The renderer tint captured when the dissolve started, so the fallback fade multiplies the
        /// sprite's own colour instead of forcing it to white.
        /// </summary>
        [LocalOnly(Note = "View/cosmetic; dissolve fade tint, never replicated")]
        private Color _corpseBaseColor = Color.white;

        /// <summary>
        /// Whether this client mirror is currently drawing a host-driven dissolve. View-only: the
        /// authoritative flag is the mirrored record's <c>IsDissolving</c> and this machine's own
        /// <c>CorpseData</c> stays untouched, because a client never starts a dissolve.
        /// </summary>
        [LocalOnly(Note = "View/cosmetic; mirrored dissolve active, never replicated")]
        private bool _mirrorDissolving;

        /// <summary>The preset the mirrored dissolve is currently drawing with.</summary>
        [LocalOnly(Note = "View/cosmetic; mirrored dissolve preset, never replicated")]
        private DesintegrTip _mirrorDissolveTip;

        /// <summary>
        /// Whether a hit may still be resolved against this unit вЂ” AS3's bullet and blast filters,
        /// which test <c>sost == 4</c> and nothing else (<c>Bullet.as:513</c>, <c>:756</c>,
        /// <c>:809</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>The whole corpse fix hangs off this member being different from
        /// <see cref="IsAlive"/>.</b> A live unit and a body both answer <c>true</c>; only the removed
        /// state answers <c>false</c>. Before it existed, every damage source in the port gated on
        /// <c>IsAlive</c> and therefore skipped a corpse entirely вЂ” no damage, no penetration spend,
        /// no pass-through, and (because the projectile's stop path is unconditional) a round that
        /// always died on the body. See <c>docs/AUDIT_corpse_damage_and_piercing_2026-10-18.md</c>.</para>
        ///
        /// <para>A dissolving body still answers <c>true</c>, which is deliberate: AS3 keeps it solid
        /// for the 40 frames of the burn.</para>
        /// </remarks>
        public virtual bool CanBeHit => IsAlive || IsCorpse;

        /// <summary>
        /// AS3 <c>Unit.isPlav</c> вЂ” the unit's <b>upper body</b> is submerged (<c>Unit.as:2627-2655</c>,
        /// the 75%-height sample). Read only by the <c>namok</c> droplet, which is suppressed when it is
        /// true.
        /// </summary>
        [Authoritative(Note = "AS3 isPlav override; host-owned Sim truth (F-02)")]
        protected bool _isSubmergedOverride;
        public void SetSubmergedOverride(bool submerged)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            _isSubmergedOverride = submerged;
        }
        public virtual bool IsFullySubmerged => _cachedTilePhysics != null ? _cachedTilePhysics.IsFullySubmerged : _isSubmergedOverride;
        public virtual bool IsInWater => _cachedTilePhysics != null ? _cachedTilePhysics.IsInWater : _isSubmergedOverride;

        /// <summary>
        /// AS3 <c>Unit.allVulnerMult</c> (<c>Unit.as:146</c>, default <c>1</c>) вЂ” the last multiplier
        /// applied to every hit (<c>Unit.damage():3681</c>), and the target-side read
        /// <see cref="PFE.Systems.Combat.IDamageable.AllVulnerabilityMultiplier"/> exposes.
        ///
        /// <para><b>Why it is a plain settable field here rather than a projection.</b> The oracle has a
        /// single field on the unit and three writers: the skill/effect pipeline (the player's
        /// <c>CharacterStats.allVulnerMult</c>), <c>Pers.defaultParams</c> (1), and the boss shield
        /// (<c>UnitAlicorn.as:586-593</c>, <c>0.6</c>/<c>0.4</c> while <c>shithp &gt; 0</c>). The player
        /// path already owns <c>CharacterStats</c>; the shield path needs to write this from a
        /// controller. One settable value lets both, and keeps the arithmetic in
        /// <c>DamageCalculator</c> where the rest of the formula lives.</para>
        ///
        /// <para><b>The player's contribution is now wired, through an override.</b>
        /// <c>CharacterStats.allVulnerMult</c> is copied nowhere (it is a <c>Pers</c> field, and this
        /// class must not read <c>Pers</c>), so <see cref="Entities.Player.PlayerController"/>
        /// overrides this property to return it. That is the oracle's own split: the alicorn shield and
        /// a pet write the value on the unit, while the player's comes from the stat pipeline. Before
        /// the override existed the player's <c>defense</c>/<c>survival</c> ranks and every
        /// <c>allVulnerMult</c> effect (including <c>potion_shadow</c>'s <c>Г—0.1</c>) were inert.</para>
        /// </summary>
        [Authoritative(Note = "AS3 allVulnerMult; host-owned Sim truth (F-02)")]
        public virtual float AllVulnerabilityMultiplier { get; set; } = 1f;

        /// <summary>
        /// The multiplier on <b>worn-armour integrity damage</b> вЂ” AS3 <c>Pers.armorVulner</c>, read at
        /// <c>UnitPlayer.as:3297</c>. <c>1</c> for every unit that is not the player, which is the
        /// oracle's own default.
        /// </summary>
        /// <remarks>
        /// <para><b>Derived from <see cref="PersStats"/>, not stored.</b> The oracle keeps this on
        /// <c>Pers</c>, so there is exactly one writer вЂ” the skill/effect pipeline in
        /// <c>CharacterStats</c> вЂ” and a copy here would be a second place for it to go stale. The
        /// <c>durable</c> perk sets <c>0.8</c>.</para>
        ///
        /// <para><b>Not the same quantity as <see cref="AllVulnerabilityMultiplier"/>. That one scales
        /// health damage; this one scales plate wear only.</b> A target with no <c>Pers</c> answers
        /// <c>1</c>, so no NPC's armour behaviour changes.</para>
        /// </remarks>
        public virtual float ArmourVulnerability => PersStats != null ? PersStats.armorVulner : 1f;

        /// <summary>
        /// AS3 <c>storona</c> вЂ” the unit's facing as a sign, <c>+1</c> or <c>-1</c>
        /// (<c>Unit.as:596-611</c>). Read only by the <c>drunk</c> drip, to hang the droplet off the
        /// side the unit faces.
        /// </summary>
        public virtual float Facing => _facingDirection;

        /// <summary>
        /// The <c>fetter</c> ring's own AS3 room-local position, for an owner that has one.
        /// </summary>
        /// <returns>
        /// <b>False on this base class</b>, because <c>fetX</c>/<c>fetY</c> are declared on
        /// <c>UnitPlayer</c> (<c>UnitPlayer.as:117-119</c>) and this controller is not the player. The
        /// player subclass overrides it. <see cref="EffectVisualRules"/> gates the whole <c>fetter</c>
        /// arm on <c>IsPlayer</c> for the same reason, so this returning false is consistent rather than
        /// the thing that stops the emit.
        /// </returns>
        public virtual bool TryGetFetterAnchor(out Vector2 as3Local)
        {
            as3Local = Vector2.zero;
            return false;
        }

        void IEffectVisualSink.OnEffectStepVisual(ActiveEffect effect)
            => EmitEffectVisuals(effect, payload: false);

        void IEffectVisualSink.OnEffectPayloadVisual(ActiveEffect effect)
            => EmitEffectVisuals(effect, payload: true);

        /// <summary>
        /// Anchor an effect's visuals on this unit and emit them вЂ” the thin half of AS3
        /// <c>Effect.stepEffect()</c>/<c>secEffect()</c>, exactly as <c>DamageSystem.EmitBloodSpray</c>
        /// is the thin half of the blood block.
        /// </summary>
        /// <remarks>
        /// <para><b>All the decisions live in <see cref="EffectVisualRules"/></b> вЂ” the ids, the gates,
        /// the offsets and the scatter. This method only reads the owner's presentation state, converts
        /// the anchor, and forwards. That split is what lets the rules be pinned by an offline fixture;
        /// a rule written here would be reachable only through a live scene.</para>
        ///
        /// <para><b>No RNG is passed, deliberately.</b> The only arm that draws is <c>blindness</c>,
        /// which is player-only and therefore unreachable while the player stack is unported. Passing
        /// null makes the rules fall back to the interval's lower bound rather than inventing a stream вЂ”
        /// and the moment a player override supplies one, this is the single line to change.</para>
        /// </remarks>
        private void EmitEffectVisuals(ActiveEffect effect, bool payload)
        {
            if (_particleEmitter == null || effect == null)
            {
                return;
            }

            // No room pushed means no origin and no height, so there is no correct position. The
            // adapter counts the refusal; see RoomParticleEmitter.RefusedWithoutRoom.
            if (!_particleEmitter.TryToAs3Local(WorldPosition, out Vector2 anchor))
            {
                return;
            }

            TryGetFetterAnchor(out Vector2 fetter);

            var ctx = new EffectVisualContext(
                effectId:     effect.Id,
                level:        effect.Level,
                isPlayer:     IsPlayer,
                isInWorld:    IsInWorld,
                isFloating:   IsFullySubmerged,
                x:            anchor.x,
                y:            anchor.y,
                spriteHeight: SpriteSizePixels.y,
                facing:       Facing,
                fetterX:      fetter.x,
                fetterY:      fetter.y);

            bool any = payload
                ? EffectVisualRules.PlanPayloadVisual(ctx, null, _effectVisualEmits)
                : EffectVisualRules.PlanStepVisual(ctx, _effectVisualEmits);

            if (!any)
            {
                return;
            }

            // EmitAt, not Emit: the rules already produced AS3 room-local pixels, so going back out to
            // Unity space and in again is how the Y mirror gets applied a second time.
            foreach (ParticleEmit emit in _effectVisualEmits)
            {
                _particleEmitter.EmitAt(
                    emit.Id,
                    new Vector2(anchor.x + emit.OffsetX, anchor.y + emit.OffsetY),
                    emit.Spec);
            }
        }

        /// <summary>
        /// AS3 <c>Unit.invulner</c> вЂ” the definition's authored flag, or the runtime one a script set.
        /// </summary>
        /// <remarks>
        /// <para><b>The runtime half is <see cref="RuntimeInvulnerable"/>, and it is the cutscene's whole
        /// protection.</b> AS3's <c>dialog</c> action calls <c>World.w.gg.controlOff()</c>
        /// (<c>Script.as:260-271</c>), and <c>UnitPlayer.controlOff()</c> (<c>:2037-2049</c>) sets
        /// <c>invulner = true</c>; <c>controlOn()</c> (<c>:2053-2065</c>) clears it. That flag is read as
        /// part of the admission test in <c>Unit.findCel</c>'s player arm вЂ” <c>Unit.as:4658</c> is
        /// <c>if(!(this.isMeet(loc.gg) &amp;&amp; !loc.gg.invulner &amp;&amp; this.fraction != F_PLAYER))</c>
        /// вЂ” so an enemy does not merely fail to damage the player during a dialogue, it never selects
        /// him as a target. The port had the authored flag and nothing that changed it, which is the gap
        /// this closes.</para>
        ///
        /// <para><b>Why the definition half is kept rather than replaced.</b> AS3 sets <c>invulner</c>
        /// from the unit node too (<c>Unit.as:1341</c>, <c>node.@invulner &gt; 0</c>) and
        /// <c>UnitBossNecr</c> raises it for the duration of its shadow phase. The two are the same
        /// field in the oracle; here the authored one is read from the definition and the runtime one is
        /// a settable bit, and a unit is invulnerable when either says so.</para>
        /// </remarks>
        public virtual bool IsInvulnerable =>
            RuntimeInvulnerable || (_stats != null && _stats.isInvulnerable);

        /// <summary>
        /// AS3 <c>Unit.invulner</c>'s runtime half вЂ” raised by <c>controlOff</c> and cleared by
        /// <c>controlOn</c> (<c>UnitPlayer.as:2037-2065</c>).
        /// </summary>
        /// <remarks>
        /// <b>Not serialised, and not read from data.</b> Nothing in the oracle's unit rows writes it
        /// (the importer pins <c>isInvulnerable = false</c>), so a serialised field here would be a
        /// switch no data could ever set. The only writer is the script lock вЂ”
        /// <c>PlayerScriptControlLock</c>, which is the port's <c>gg.controlOff()/controlOn()</c>.
        /// </remarks>
        [Authoritative(Note = "AS3 invulner runtime half; host-owned Sim truth (F-02)")]
        public bool RuntimeInvulnerable { get; set; }

        /// <summary>
        /// Whether this unit is one of AS3's <c>doop</c> units вЂ” AS3 <c>Unit.doop</c>
        /// (<c>Unit.as:436</c>). Read by the hit resolver to suppress the stealth crit
        /// (<c>Unit.damage():3659</c>, <c>!this.doop</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Fed from the definition now.</b> AS3 sets <c>doop</c> per <i>class</i> in each
        /// unit subclass's constructor, selected from the placement's <c>cl</c> attribute
        /// (<c>Unit.as:710-800</c>) вЂ” a class name the port's <c>UnitDataImporter</c> does not read.
        /// <see cref="PFE.Data.Definitions.UnitDefinition.isNonLiving"/> is therefore the importer's
        /// projection: it reads a literal <c>&lt;param doop&gt;</c> when present and otherwise maps the
        /// measured class rows by id (<c>transmitter</c>, the traps, <c>mwall</c>, <c>scythe</c>,
        /// <c>slime</c>, <c>spectre</c>, <c>phoenix</c>, <c>necros</c>, вЂ¦).
        /// <see cref="Initialize"/> copies it onto <see cref="UnitStats.isNonLiving"/>, which is the
        /// object the resolver reads, so the value is live for a spawned unit.</para>
        ///
        /// <para><b>Falling back to <c>false</c> is still the safe direction.</b> A unit with no
        /// <see cref="UnitStats"/> has no class projection to read, and <c>false</c> (living) only
        /// means "the stealth crit and contusion arms apply", which is the pre-existing behaviour for
        /// every such target. The flag is a property of the unit's identity, exactly like
        /// <see cref="Faction"/> and <see cref="Knocked"/>, so supplying it first is correct.</para>
        /// </remarks>
        public virtual bool IsNonLiving => _unitStats != null && _unitStats.isNonLiving;

        /// <summary>
        /// AS3 <c>Unit.fixed</c> вЂ” this unit is pinned in place and its position integration is
        /// skipped entirely (<c>Unit.as:1809</c>).
        /// </summary>
        /// <remarks>
        /// <b>What a fixed unit still does.</b> Only the <c>run()</c> call is gated. <c>forces()</c>
        /// and <c>control()</c> run above the gate, so velocity still accumulates and facing still
        /// updates; <c>checkWater()</c>, <c>actions()</c>, <c>setVisPos()</c> and <c>animate()</c> run
        /// below it. The visible result is a statue that can still aim, still take damage, and still
        /// be shot at вЂ” it just never changes position. See <see cref="UnitDefinition.isFixed"/> for
        /// the two knockback consequences and the box-wall gate at <c>:4223</c>.
        ///
        /// <para><b>From the definition, and deliberately <c>virtual</c>.</b> AS3's <c>fixed</c> is a
        /// runtime-mutable field that eleven unit subclasses flip вЂ” <c>UnitTurret.as:462</c> and
        /// <c>UnitZombie.as:455</c> clear it, <c>Unit.as:3130</c> clears it on a unit that has
        /// levitated for 75 ticks. None of those subclasses is ported, so there is no runtime writer
        /// to model today and adding a mutable backing field would be dead code. <c>virtual</c> is the
        /// hook: a ported <c>UnitTurretController</c> overrides this with its own flag rather than
        /// making the definition mutable. Same shape as <see cref="Knocked"/> and <see cref="Mass"/>,
        /// which read the definition for the same reason.</para>
        /// </remarks>
        public virtual bool IsFixed => _stats != null && _stats.isFixed && !_detached;

        [Authoritative(Note = "AS3 Unit.fixed cleared by otryv; host-owned Sim truth (F-02)")]
        private bool _detached;

        /// <summary>Whether <see cref="Otryv"/> has cleared this unit's fixed flag.</summary>
        public bool IsDetached => _detached;

        /// <summary>
        /// Clear AS3 <c>Unit.fixed</c> at runtime вЂ” the body of <c>Unit.otryv()</c> and the tear-off
        /// <c>UnitTurret.otryv()</c> performs after 75 telekinetic hold ticks (<c>Unit.as:3124-3136</c>).
        /// </summary>
        public void SetDetached()
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            _detached = true;
        }

        /// <summary>
        /// AS3 <c>Unit.otryv()</c> (<c>Unit.as:2828-2831</c>) вЂ” the base implementation only clears
        /// <c>fixed</c>. <c>UnitTurret</c> overrides it to also tear the mount off its base.
        /// </summary>
        public virtual void Otryv()
        {
            if (SimAuthorityContext.IsClientPeer) return;
            SetDetached();
        }

        /// <summary>
        /// Adds a knockback impulse to this unit's velocity вЂ” AS3's <c>dx += вЂ¦; dy += вЂ¦</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>The impulse is in Unity units per second</b>, which is what
        /// <c>DamageSystem.ApplyKnockback</c> converts AS3's px/frame into. It must be routed through
        /// <see cref="AddVelocityPixelsPerFrame"/> and <b>not</b> written to <c>_velocity</c>
        /// directly.</para>
        ///
        /// <para><b>Why that is a fix and not a refactor.</b> This method used to be
        /// <c>AddForce(impulse)</c>, i.e. <c>_velocity += impulse</c>. <c>_velocity</c> is the
        /// <i>motor-less</i> storage вЂ” it is read by <see cref="StepUnit"/> and by nothing else. A unit
        /// with a <c>TilePhysicsController</c> keeps its velocity in that component's own
        /// <c>dx</c>/<c>dy</c> and never looks at <c>_velocity</c> at all (see
        /// <see cref="As3VelocityPixelsPerFrame"/>), so for every motor-driven unit the impulse was
        /// written and then silently dropped. The <b>player</b> is always motor-driven вЂ”
        /// <c>PlayerLocomotionController</c> declares <c>[RequireComponent(typeof(TilePhysicsController))]</c>
        /// and <c>PlayerRigBuilder</c> adds one вЂ” so no shot, blast or throw had ever moved the player,
        /// while every NPC (motor-less by default, <c>PfeDebugSettings.UnitMotor</c> off) was thrown
        /// correctly. That asymmetry is exactly what makes this class of bug survive a play-test: the
        /// mechanic visibly works on the thing you are shooting at.</para>
        ///
        /// <para><b>Both paths are unchanged in value.</b> For a motor-less unit
        /// <see cref="AddVelocityPixelsPerFrame"/> multiplies by
        /// <c>TileQueryConstants.PerFrameVelocityToUnitsPerSecond</c> and this method divides by it, so
        /// the net write is <c>_velocity += impulse</c> вЂ” the same quantity to within one rounding step
        /// (a divide and a multiply by the same constant, not an exact identity in binary floating
        /// point). Only the motor-driven path changes, and it changes from "discarded" to "applied in
        /// px/frame", which is the unit the motor's own <c>AddForce</c> expects.</para>
        /// </remarks>
        public virtual void ApplyKnockback(Vector2 impulse)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            AddVelocityPixelsPerFrame(impulse / TileQueryConstants.PerFrameVelocityToUnitsPerSecond);
        }

        // === Timed contact invulnerability вЂ” AS3 `neujaz` ===================================
        //
        // AS3's `neujaz` is the cooldown on CONTACT damage. It is not a general invulnerability and
        // it is not a health mechanic; it is what stops a crate resting on a unit, or a sword
        // sweeping through one, from applying its damage on every single frame it overlaps.
        //
        // Every gate in the oracle, exhaustively (19 sites, `grep -rn neujaz` over the AS3 scripts):
        //
        //   Unit.as:392   `public var neujaz:int = 0;`
        //   Unit.as:394   `public var neujazMax:int = 20;`
        //   Unit.as:3061  `if(this.neujaz > 0) { --this.neujaz; }`   -- inside actions()
        //   Unit.as:4131  udarUnit  -- `if(this.neujaz > 0) return false;`
        //   Unit.as:4135  udarUnit  -- `this.neujaz = this.neujazMax;`
        //   Unit.as:3273  attKorp   -- `|| param1.neujaz > 0` in the refusal (it calls udarUnit)
        //   Unit.as:4213  udarBox   -- `if(this.neujaz > 0 || this.noBox || param1.loc != loc)`
        //   Unit.as:4222  udarBox   -- `this.neujaz = this.neujazMax;`
        //   Box.as:926    attDrop   -- refuses a target that is already neujaz'd
        //   Box.as:930    attDrop   -- `_loc1_.neujaz = 12;`  (the throw grace; a LITERAL, not max)
        //   Trap.as:182/189/194      -- the same refuse-then-grant pattern for a floor trap
        //   Pers.as:381   `neujazMax:int = 30`  -- the PLAYER's value, by difficulty (:820 -> 20
        //                                          for difficulty 3, :837 -> 15 for difficulty 4)
        //   UnitPlayer.as:466 `neujazMax = this.pers.neujazMax;`
        //
        // вљ  `udarBullet` (Unit.as:4067) has NO neujaz gate вЂ” verified by reading the function, not
        // by grep. That is why this state must NOT be folded into TakeDamage/ApplyDamage or into
        // IDamageable: those are the shared entry points a projectile also uses, so a gate there
        // would make bullets pass through a unit that had just been hit by anything else. neujaz
        // gates MELEE, CONTACT and PROP paths only.
        //
        // вљ  One path is deliberately left un-gated, and this is a divergence: the port's melee
        // (`MeleeHitVolume`) fires on Unity's `OnTriggerEnter2D`, so it is already once-per-entry
        // rather than AS3's once-per-frame sweep. Adding this gate there would make a second swing
        // inside 20 ticks miss, which AS3 does but the port's trigger does not reproduce. Left as
        // is rather than silently changed; see the open list in TOPIC_prop_impact_damage.

        /// <summary>
        /// AS3 <c>Unit.neujaz</c> (<c>Unit.as:392</c>) вЂ” remaining ticks of contact invulnerability.
        ///
        /// <para><b>A frame counter, and it stays one.</b> <see cref="PFE.Core.ISimTickable"/>'s rule
        /// is explicit вЂ” "do not convert AS3 frame counts into seconds inside a tick" вЂ” so this
        /// decrements by 1 per unit step and is never scaled by <c>deltaTime</c>. Its wall-clock
        /// duration therefore depends on the step rate, exactly as every other counter in this class
        /// does.</para>
        /// </summary>
        [Authoritative(Note = "AS3 neujaz contact invulnerability; host-owned Sim truth (F-02)")]
        protected int _contactInvulnerabilityTicks;

        /// <summary>
        /// AS3 <c>Unit.neujazMax</c> (<c>Unit.as:394</c>) вЂ” the value a landed contact hit writes into
        /// <see cref="_contactInvulnerabilityTicks"/>.
        /// </summary>
        /// <remarks>
        /// <para><b>AS3's field default is 20, and that is what a non-player unit uses.</b> The
        /// <i>player</i> does not: <c>UnitPlayer.as:466</c> copies <c>Pers.neujazMax</c>, which is
        /// <c>30</c> at <c>Pers.as:381</c> and is then rewritten by difficulty вЂ” <c>20</c> at
        /// <c>:820</c> (difficulty 3) and <c>15</c> at <c>:837</c> (difficulty 4). So the player's
        /// window is difficulty-dependent and an NPC's is a flat 20. <c>virtual</c> is the hook: a
        /// ported <c>PlayerController</c> overrides this with its difficulty value rather than this
        /// class learning about difficulties.</para>
        ///
        /// <para>Note it is <b>not</b> the throw grace. <c>Box.as:930</c> assigns a literal <c>12</c>
        /// for that, which is a different window and 40% shorter.</para>
        /// </remarks>
        protected virtual int ContactInvulnerabilityMaxTicks => ContactInvulnerabilityMath.DefaultMaxTicks;

        /// <summary>
        /// Whether this unit is currently refusing contact damage вЂ” AS3's <c>neujaz &gt; 0</c>.
        ///
        /// <para>Read by the contact/prop paths before they apply anything. It must <b>not</b> be
        /// consulted by anything that models a projectile: see the block comment above
        /// <see cref="_contactInvulnerabilityTicks"/> for why.</para>
        /// </summary>
        public virtual bool IsContactInvulnerable => ContactInvulnerabilityMath.IsActive(_contactInvulnerabilityTicks);

        /// <summary>
        /// Grant <paramref name="ticks"/> of contact invulnerability вЂ” AS3's <c>neujaz = вЂ¦</c>.
        /// </summary>
        /// <remarks>
        /// <b>Assigns, it does not take a maximum.</b> AS3 writes the field directly at every grant
        /// site (<c>Unit.as:4135</c>, <c>:4222</c>, <c>Box.as:930</c>), so a shorter grant would
        /// <i>shorten</i> a longer window already running. That is safe in the oracle only because
        /// every grant site is guarded by a <c>neujaz &gt; 0</c> refusal immediately above it, so a
        /// grant is always from zero. This method does not repeat that guard вЂ” the caller owns it,
        /// exactly as in the oracle вЂ” so a caller that grants unconditionally can truncate a window.
        /// </remarks>
        public virtual void GrantContactInvulnerability(int ticks)
        {
            _contactInvulnerabilityTicks = ticks;
        }

        /// <summary>
        /// Grant this unit its own full window вЂ” AS3's <c>this.neujaz = this.neujazMax</c> at
        /// <c>Unit.as:4135</c> (the contact-attack grant) and <c>:4222</c> (the prop-impact one).
        ///
        /// <para><b>Why an overload rather than making <see cref="ContactInvulnerabilityMaxTicks"/>
        /// public.</b> That field is <c>virtual</c> precisely so a subclass can substitute its own value
        /// вЂ” <c>PlayerController</c> uses the difficulty-scaled <c>Pers.neujazMax</c> вЂ” and the grant
        /// site in the oracle is written on the <i>target</i>, from inside the attacker's call
        /// (<c>param1.udarUnit(this, вЂ¦)</c>). So an attacker needs "give the target its own window"
        /// without knowing what that window is. Exposing the number would invite a caller to pass the
        /// wrong one.</para>
        /// </summary>
        public virtual void GrantContactInvulnerability()
        {
            _contactInvulnerabilityTicks = ContactInvulnerabilityMaxTicks;
        }

        /// <summary>
        /// One tick of the contact-invulnerability countdown вЂ” AS3 <c>Unit.actions()</c>
        /// (<c>Unit.as:3061-3064</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Call it once per unit step, from whichever driver owns the step.</b> The oracle's
        /// <c>actions()</c> runs once per frame from <c>Unit.as:1827</c>, <i>after</i> the movement
        /// block (<c>:1809-1825</c>) вЂ” so a unit hit during its own move is decremented in the same
        /// frame. This port ticks the counter <i>before</i> the step's own logic instead, which grants
        /// the full window rather than window-minus-one. Recorded rather than hidden: the difference
        /// is a single tick, and it depends on room object order in the oracle anyway, since a box's
        /// <c>attDrop</c> runs in the box's frame and the unit's <c>actions()</c> in the unit's.</para>
        ///
        /// <para><b>Both drivers must call it exactly once.</b> The player's step is owned by
        /// <c>TilePhysicsController.StepMotor</c>; an NPC's by <see cref="SimTick"/> when the sim owns
        /// the step and by <see cref="FixedUpdate"/> when it does not. Each calls this from its own
        /// path and no unit is stepped by two of them, so a unit cannot be decremented twice in one
        /// step вЂ” which would halve every window.</para>
        /// </remarks>
        public virtual void TickContactInvulnerability()
        {
            _contactInvulnerabilityTicks = ContactInvulnerabilityMath.Tick(_contactInvulnerabilityTicks);
        }

        // === Thrown-unit wall slam вЂ” AS3 `t_throw` / `damWall` ===============================
        //
        // `UnitAlicorn.throwTele` and `UnitBossAlicorn.throwTele` stamp a thrown player with
        // `damWall = dam / 2` and `t_throw = 30` (UnitAlicorn.as:1231-1235,
        // UnitBossAlicorn.as:686-690). While `t_throw > 0` the player skips the flyer brake
        // (Unit.as:1936) and falls through one-way platforms (Unit.as:2578); hitting a wall, floor
        // or ceiling above `damWallSpeed` (12 px/frame) calls `damageWall`, dealing
        // `sqrt(dxВІ+dyВІ) / 12 * damWall` physical damage and zeroing `t_throw`
        // (Unit.as:3992-4001, and the four collision gates at :2138/:2215/:2315/:2446).

        /// <summary>AS3 <c>Unit.damWallSpeed</c> вЂ” the impact speed a thrown unit must exceed, px/frame.</summary>
        public const float WallSlamSpeedThresholdPixelsPerFrame = 12f;

        public const int WallSideRight = 1;
        public const int WallSideLeft = 2;
        public const int WallSideFloor = 3;
        public const int WallSideCeiling = 4;

        [Authoritative(Note = "AS3 t_throw; host-owned Sim truth (F-02)")]
        public int ThrowTicks { get; private set; }

        [Authoritative(Note = "AS3 damWall; host-owned Sim truth (F-02)")]
        public float WallDamage { get; private set; }

        /// <summary>
        /// AS3 <c>Unit.damWall</c> from <c>&lt;move damwall&gt;</c>, scaled by
        /// <c>UnitLevelRules.WallDamageScale(level)</c> (<c>Unit.as:1622</c>).
        /// </summary>
        public float ConfiguredWallDamage =>
            _stats != null && _stats.wallDamage > 0
                ? _stats.wallDamage * UnitLevelRules.WallDamageScale(_spawnLevel)
                : 0f;

        /// <summary>Arm or retune the thrown-unit state вЂ” AS3 <c>t_throw = N; damWall = X;</c>.</summary>
        public void SetThrowState(int throwTicks, float wallDamage)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            ThrowTicks = Mathf.Max(0, throwTicks);
            WallDamage = Mathf.Max(0f, wallDamage);
        }

        /// <summary>One step of the <c>if(this.t_throw &gt; 0) --this.t_throw</c> counter (<c>Unit.as:3218-3221</c>).</summary>
        public static int TickThrowTicks(int throwTicks) => throwTicks > 0 ? throwTicks - 1 : 0;

        /// <summary>
        /// AS3's four wall-slam gates (<c>:2138</c>, <c>:2215</c>, <c>:2315</c>, <c>:2446</c>): the
        /// velocity on the colliding axis must exceed <see cref="WallSlamSpeedThresholdPixelsPerFrame"/>
        /// in the direction of travel. Unity's Y is up, so the floor gate is <c>vy &lt; -12</c> and the
        /// ceiling gate <c>vy &gt; 12</c>.
        /// </summary>
        public static bool IsWallSlamImpact(int wallSide, int throwTicks, float wallDamage, Vector2 velocityPixelsPerFrame)
        {
            if (throwTicks <= 0 || wallDamage <= 0f)
            {
                return false;
            }

            switch (wallSide)
            {
                case WallSideRight:
                    return velocityPixelsPerFrame.x > WallSlamSpeedThresholdPixelsPerFrame;
                case WallSideLeft:
                    return velocityPixelsPerFrame.x < -WallSlamSpeedThresholdPixelsPerFrame;
                case WallSideFloor:
                    return velocityPixelsPerFrame.y < -WallSlamSpeedThresholdPixelsPerFrame;
                case WallSideCeiling:
                    return velocityPixelsPerFrame.y > WallSlamSpeedThresholdPixelsPerFrame;
                default:
                    return false;
            }
        }

        /// <summary><c>sqrt(dxВІ+dyВІ) / damWallSpeed * damWall</c> вЂ” AS3 <c>Unit.damageWall</c>.</summary>
        public static float WallSlamDamage(float wallDamage, Vector2 velocityPixelsPerFrame)
        {
            if (wallDamage <= 0f)
            {
                return 0f;
            }

            return velocityPixelsPerFrame.magnitude / WallSlamSpeedThresholdPixelsPerFrame * wallDamage;
        }

        /// <summary>
        /// Apply AS3 <c>damageWall</c> when a thrown unit collides with a wall, floor or ceiling. Clears
        /// <see cref="ThrowTicks"/> and reports the physical damage through the same contact pipeline
        /// as <see cref="ReportPropImpact"/>.
        /// </summary>
        public void ApplyThrowWallImpact(int wallSide, Vector2 velocityPixelsPerFrame)
        {
            if (!IsWallSlamImpact(wallSide, ThrowTicks, WallDamage, velocityPixelsPerFrame))
            {
                return;
            }

            float damage = WallSlamDamage(WallDamage, velocityPixelsPerFrame);
            ThrowTicks = 0;
            ReportPropImpact(damage);
        }

        // === Prop impacts вЂ” AS3 Box.attDrop (Box.as:914-940) + Unit.udarBox (Unit.as:4209-4240) ===
        //
        // End to end the feature is: a prop moving faster than sqrt(50) ~ 7.07 px/frame that overlaps a
        // unit hits it ONCE, for `massa * (vel2 - 50) * 0.2`, and the unit is then immune to contact
        // for `neujazMax` ticks. The halves live in RoomObjectPhysicsLayer.TryFindImpactingPropFor
        // (which prop) and here (what happens to it and to the unit).
        //
        // вљ  It is driven from the UNIT and not from the prop, which inverts the oracle's loop nest. See
        // TryFindImpactingPropFor for why, and for why "the hardest overlapping prop" is equivalent to
        // AS3's "every overlapping prop".
        //
        // вљ  Two oracle branches are deliberately NOT ported, both because their inputs are not
        // imported вЂ” recorded rather than silently dropped:
        //   * `Unit.as:4217-4221` вЂ” `if(param1.molnDam > 0) { this.damage(param1.molnDam, D_SPARK);
        //     return 1; }`. A prop carrying `moln` (lightning) damage zaps instead of crushing, does
        //     NOT grant neujaz and does NOT exchange momentum. The data has one such prop
        //     (`AllData.as`: `id='moln1' вЂ¦ moln='400' period='40' wall='2'`), and `moln` is not in
        //     MapObjectDefinition; the periodic discharge it also drives (`Box.as:554-569` ->
        //     `attMoln()`) is the larger half of that feature and is unported too.
        //   * `Unit.as:4238` вЂ” `this.priorUnit = null;`. `priorUnit` is written at `:4205` by
        //     `udarUnit` and read by nothing the port models.

        /// <summary>
        /// This unit's velocity in AS3's own units вЂ” <b>pixels per 30 Hz frame</b> вЂ” whichever
        /// component actually owns it.
        /// </summary>
        /// <remarks>
        /// <b>Two homes, one question.</b> A unit with a motor (<c>TilePhysicsController</c>) keeps its
        /// velocity there, already in px/frame; a unit without one keeps it in <see cref="_velocity"/>,
        /// in Unity units per second. The oracle's momentum exchange (<c>Unit.as:4225-4230</c>) is in
        /// px/frame, so the conversion has to happen on exactly one side of this property and not the
        /// other. Putting the choice here means a wrong unit is a compile-time mismatch at the call
        /// site rather than a silent 0.3Г— or 3.33Г—.
        /// </remarks>
        protected virtual Vector2 As3VelocityPixelsPerFrame
        {
            get
            {
                if (_cachedTilePhysics != null)
                {
                    return _cachedTilePhysics.VelocityPixelsPerFrame;
                }

                return _velocity / TileQueryConstants.PerFrameVelocityToUnitsPerSecond;
            }
            set
            {
                if (_cachedTilePhysics != null)
                {
                    _cachedTilePhysics.VelocityPixelsPerFrame = value;
                    return;
                }

                _velocity = value * TileQueryConstants.PerFrameVelocityToUnitsPerSecond;
            }
        }

        /// <summary>
        /// Public read-only view of <see cref="As3VelocityPixelsPerFrame"/>.
        ///
        /// <para><b>Added for the enemy brains, which are not subclasses.</b> An AS3 <c>animate()</c>
        /// branches on <c>dx</c> in <i>px/frame</i> (<c>UnitZombie.as:276-297</c>: <c>dx &lt; 1</c> is
        /// "stay", <c>|dx| &gt; 6</c> is "trot"), and <c>EnemyBrain</c> is a separate MonoBehaviour, so
        /// it cannot reach the protected member. Reading <c>Velocity</c> instead would be the silent
        /// 0.3Г— error the property above documents вЂ” a walking zombie would read 0.3 px/frame and a
        /// running one 3 px/frame, so every threshold in the oracle would be crossed at the wrong
        /// time.</para>
        /// </summary>
        public Vector2 VelocityPixelsPerFrame => As3VelocityPixelsPerFrame;

        /// <summary>
        /// Replace this unit's velocity, in AS3's own units вЂ” <b>pixels per 30 Hz frame</b> вЂ” through
        /// the same two-storage seam <see cref="VelocityPixelsPerFrame"/> reads.
        /// </summary>
        /// <remarks>
        /// <para><b>Replace, not add.</b> AS3 has both: <c>otbros</c> does <c>dx += вЂ¦</c> (that is
        /// <see cref="AddVelocityPixelsPerFrame"/>) while <c>udarUnit</c>'s exchange <i>assigns</i>
        /// <c>dx = вЂ¦</c>. Using the additive one for the exchange would let two bodies gain energy on
        /// every contact, so the two verbs have to stay separate.</para>
        ///
        /// <para><b>Why a method and not a settable property.</b> <see cref="As3VelocityPixelsPerFrame"/>
        /// is protected; a public setter on this class would also make
        /// <see cref="VelocityPixelsPerFrame"/> writable and every caller that reads it a candidate for
        /// accidentally writing it. A verb is greppable вЂ” the callers are the contact exchange and
        /// <c>FlyerBrain.Fly</c>, which has to assign rather than ramp a flyer's thrust (the motor's
        /// <c>MoveTowards</c> is a 2 px/frameВІ acceleration, and AS3's <c>dx +=</c> is instant).</para>
        /// </remarks>
        public void SetVelocityPixelsPerFrame(Vector2 velocityPixelsPerFrame)
        {
            As3VelocityPixelsPerFrame = velocityPixelsPerFrame;
        }

        /// <summary>
        /// Run this unit's side of AS3 <c>Box.attDrop</c> (<c>Box.as:914-940</c>) and
        /// <c>Unit.udarBox</c> (<c>Unit.as:4209-4240</c>): find the hardest prop overlapping this unit
        /// that is moving fast enough to hurt, and either damage the unit with it or hand it the throw
        /// grace.
        ///
        /// <para><b>Call once per unit step, from the driver that owns the step</b> вЂ” after the move,
        /// matching the oracle, where <c>attDrop</c> runs at the end of the box's own update
        /// (<c>Box.as:632</c>) and after <c>run()</c> has resolved the frame's collisions. Running it
        /// before the move would read a velocity the step has not yet acted on.</para>
        ///
        /// <para><b>Safe to call for a unit with no room or no props.</b> Both are ordinary states
        /// (a unit spawned outside a room, a room with nothing dynamic in it) and both return
        /// immediately, so no caller needs to pre-check.</para>
        /// </summary>
        public virtual void SweepPropImpacts()
        {
            // Wraps the whole sweep so its self time is the grants/momentum exchange and its child is
            // `phys.prop.impactQuery`. The two early returns (no layer, contact-invulnerable) are
            // INSIDE the region on purpose: a sweep that is skipped every step is a different finding
            // from one that runs every step, and only the call count distinguishes them.
            using (PFE.Core.Profiling.PfeProfiler.Region("unit.propSweep",
                "physics: the 'boxes damage units' sweep (Unit.udarBox) вЂ” once per unit per step."))
            {
            RoomObjectPhysicsLayer objectPhysicsLayer = ObjectPhysicsLayer;
            if (objectPhysicsLayer == null || _collider == null)
            {
                return;
            }

            // AS3 `Box.as:926` вЂ” `_loc1_.neujaz > 0` refuses the hit. Checked before the query so an
            // already-immune unit never pays for the scan, and so the throw-grace grant below can never
            // be immediately overwritten by a damage grant in the same step.
            if (IsContactInvulnerable)
            {
                return;
            }

            // AS3 Unit.as:4213 вЂ” `if(this.neujaz > 0 || this.noBox || param1.loc != loc) return 0;`.
            // The UnitDamager and UnitTrigger classes set noBox in their constructors.
            if (ImmuneToBoxes)
            {
                return;
            }

            if (!objectPhysicsLayer.TryFindImpactingPropFor(
                    RoomLocalFeetBoundsPixels(),
                    (int)Faction,
                    out ObjectInstance prop,
                    out float velocitySquaredPixelsPerFrame))
            {
                return;
            }

            MapObjectDynamicStateData propState = prop.runtimeState?.dynamicState;
            if (propState == null)
            {
                return;
            }

            // AS3 `Box.as:928-931` вЂ” a prop still inside its THROW WINDOW does not damage. It hands the
            // unit the fixed 12-tick grace instead, and crucially does NOT clear the prop's own
            // `isThrow`: a crate still in flight keeps its window for every unit it passes through.
            //
            // вљ  The gate is `t_throw`, NOT `isThrow`. They are different fields with different writers,
            // and reading the wrong one is what made every alicorn-thrown crate harmless: `isThrow` is
            // set by every thrower and cleared only by a wall/floor hit, so gating on it meant a crate
            // thrown across open air refused to damage anything until it happened to touch geometry.
            // `t_throw` is written by exactly one site in the whole oracle вЂ” the player's throw
            // (`UnitPlayer.as:1871`, `= 2`) вЂ” so an alicorn's or the boss's throw arrives here with a
            // window of zero and hurts on the first overlapping unit, as the oracle does. The two
            // constants live in `PropThrowGrace`; the countdown is the prop layer's (`Box.as:646`).
            if (PropThrowGrace.IsActive(propState.throwGraceTicks))
            {
                GrantContactInvulnerability(PropImpactMath.ThrowGraceInvulnerabilityTicks);
                return;
            }

            // AS3 Unit.as:4217-4221 вЂ” a `moln` prop zaps instead of crushing: it reports D_SPARK
            // damage and returns BEFORE the momentum exchange and without granting neujaz.
            float molnDamage = prop.GetMolnDamage();
            if (molnDamage > 0f)
            {
                ApplyBoxLightning(molnDamage);
                return;
            }

            float propMassaAs3 = prop.GetAs3Massa();
            Vector2 propVelocityPerFrame = PropImpactMath.ToPixelsPerFrame(propState.velocity);

            PropImpactExchange exchange = PropImpactMath.ResolveExchange(
                As3VelocityPixelsPerFrame,
                Mass,
                Knocked,
                IsFixed,
                propVelocityPerFrame,
                propMassaAs3);

            // Both sides are written back, at `Unit.as:4227-4235`, BEFORE the damage at `:4237` вЂ” the
            // order matters only because the damage must not be able to read the post-exchange
            // velocity, which it cannot in any case since `vel2` was captured at `Box.as:917`.
            As3VelocityPixelsPerFrame = exchange.UnitVelocityPixelsPerFrame;
            propState.velocity = PropImpactMath.FromPixelsPerFrame(exchange.PropVelocityPixelsPerFrame);

            // AS3 `Box.as:934` вЂ” `this.isThrow = false`. A prop that has landed a damaging hit stops
            // being a throw, so it damages the next thing it touches rather than granting grace.
            propState.isThrown = false;

            // AS3 `Unit.as:4222`. Granted before the damage is reported so a re-entrant sweep in the
            // same step cannot double-hit.
            GrantContactInvulnerability(ContactInvulnerabilityMaxTicks);

            // AS3 `Unit.as:4237`. The `vel2` is the one the query's gate accepted вЂ” pre-exchange, which
            // is what the oracle reads; see PropImpactMath.ImpactDamage.
            ReportPropImpact(PropImpactMath.ImpactDamage(propMassaAs3, velocitySquaredPixelsPerFrame));

            // AS3 UnitPlayer.as:3374-3382 вЂ” the player's udarBox override shocks itself on a metal
            // prop contact inside a live electric field. Only the normal exchange path (return 2)
            // reaches it, which is this point.
            OnPropImpactElectrocution(prop);
            }
        }

        /// <summary>
        /// AS3 <c>UnitPlayer.udarBox</c>'s post-exchange electric shock (<c>UnitPlayer.as:3374-3382</c>).
        /// Base units have no override; the player checks the room field and moves material 1.
        /// </summary>
        protected virtual void OnPropImpactElectrocution(ObjectInstance prop)
        {
        }

        /// <summary>
        /// Hand a prop impact's damage to the port's damage authority.
        /// </summary>
        /// <remarks>
        /// <para><b>Why not <see cref="TakeDamage"/>.</b> <c>UnitStats.Damage(amount)</c> is a raw HP
        /// subtraction: no vulnerability table, no <c>skin</c>, no armour pool. AS3's
        /// <c>Unit.damage()</c> applies all three вЂ” and does so on the <c>param3 == null</c> path a
        /// prop impact takes (<c>:3527-3530</c>, <c>:3611-3637</c>). Routing a crate through
        /// <c>TakeDamage</c> would make it hurt an armoured unit exactly as much as a bare one, which
        /// is the kind of silent wrongness this port keeps finding.</para>
        ///
        /// <para><b>Why <see cref="PendingDamage.Contact"/> and not <c>Direct</c>.</b> <c>udarBox</c>
        /// calls <c>damage()</c> directly, so the hit takes neither the avoidance roll nor the
        /// В±30% damage spread that <c>udarBullet</c> applies (<c>:4085</c>). <c>Direct</c> would take
        /// both.</para>
        /// </remarks>
        protected virtual void ReportPropImpact(float damage)
        {
            if (damage <= 0f)
            {
                return;
            }

            if (_damageSystem != null)
            {
                _damageSystem.Report(PendingDamage.Contact(
                    DamageContext.Contact(damage, DamageType.PhysicalMelee),
                    this,
                    transform.position));
                return;
            }

            // Unarmoured fallback. Loud rather than silent: an unarmed fallback that looks like a
            // working feature is how a missing injection survives to release. Same shape as
            // MeleeHitVolume's.
            if (!_warnedMissingDamageSystem)
            {
                _warnedMissingDamageSystem = true;
                Debug.LogWarning(
                    $"[{GetType().Name}] prop impact has no DamageSystem, so it is being applied as " +
                    "raw HP damage вЂ” no armour, no vulnerabilities. The spawner must call " +
                    "SetDamageSystem, or the unit's GameObject must be in the scene scope's " +
                    "autoInjectGameObjects.", this);
            }

            TakeDamage(damage);
        }

        /// <summary>
        /// The <c>moln</c> arm of AS3 <c>Unit.udarBox</c> (<c>Unit.as:4215-4221</c>), reached from
        /// <c>Box.attMoln</c> (<c>Box.as:730-743</c>) when a lightning plate discharges on top of this
        /// unit.
        ///
        /// <para><b>The oracle's arm, verbatim:</b></para>
        /// <code>
        /// if(this.neujaz &gt; 0 || this.noBox || param1.loc != loc) return 0;
        /// if(param1.molnDam &gt; 0) {
        ///    this.damage(param1.molnDam, D_SPARK);
        ///    return 1;
        /// }
        /// this.neujaz = this.neujazMax;   // вЂ¦ the prop-impact path, not this one
        /// </code>
        ///
        /// <para><b>Lightning does not grant contact invulnerability.</b> The moln arm returns
        /// <i>before</i> <c>this.neujaz = this.neujazMax</c>, so a unit struck by a plate is still
        /// hittable by the next thing that touches it вЂ” the plate's own <c>period</c> is the only
        /// limiter. Adding a grant here would make a <c>moln</c> room <i>safer</i> than the oracle's,
        /// which is the wrong direction to be wrong in.</para>
        ///
        /// <para><b>It <i>is</i> gated by an existing grant, though</b> вЂ” the <c>neujaz</c> test is
        /// above the moln branch, so a unit that a thrown crate just clipped is immune to the next
        /// bolt. That reads like a bug and is the oracle; kept.</para>
        ///
        /// <para><b><c>noBox</c> is not modelled</b> вЂ” the port has no such flag, and the same gap
        /// already applies to <see cref="SweepPropImpacts"/>. The room check (<c>param1.loc != loc</c>)
        /// is the caller's: <c>RoomUnitSpawner.ApplyMolnDischarge</c> only walks its own room's units.
        /// </para>
        /// </summary>
        /// <returns><c>true</c> when the bolt landed.</returns>
        public virtual bool ApplyBoxLightning(float damage)
        {
            if (damage <= 0f || !IsAlive || IsContactInvulnerable || ImmuneToBoxes)
            {
                return false;
            }

            ReportEffectDamage(damage, DamageType.Spark);
            return true;
        }

        /// <summary>
        /// When non-null, the flyer arm of <c>forces()</c> is a pure per-frame exponential coast damp вЂ”
        /// AS3 <c>UnitSpriteBot.forces()</c> (<c>UnitSpriteBot.as:41-52</c>): <c>dx *= 0.95;
        /// dy *= 0.95;</c>, with no <c>maxSpeed</c> cap and no <c>brake</c> dead-zone.
        ///
        /// <para><b>Why a nullable property and not a flag.</b> The value is the damping factor, so a
        /// null is the ordinary flyer (<see cref="UnitFlyPhysics.ApplyBrake"/>) and a number is the
        /// overridden arm. Both drivers reach it through <see cref="ApplyFlightBrakeCore"/>, so the
        /// motor and the motor-less step cannot disagree.</para>
        /// </summary>
        protected virtual float? FlightCoastDamping => null;

        /// both arms of <c>Trap.attKorp</c> test.
        ///
        /// <para><b>Two consumers, and they must not be allowed to disagree.</b> The trap rule above asks
        /// whether this unit passes over a spike field; <see cref="ApplyGravity"/> asks whether it falls
        /// at all. In the oracle those are one flag (<c>Unit.isFly</c>) read from two places
        /// (<c>Trap.attKorp</c> and <c>forces()</c>), so a subclass that overrode only one of them would
        /// produce a unit that hovers over the spikes and then lands in them. Both read this property;
        /// neither re-derives it.</para>
        ///
        /// <para>Defaults to <c>false</c>, which is the oracle's own field default
        /// (<c>Unit.as:284</c> <c>isFly:Boolean = false</c>).</para>
        /// </summary>
        protected virtual bool IsFlying => false;

        /// <summary>
        /// The physics-facing read of <see cref="IsFlying"/>, for the one caller that is not a subclass.
        ///
        /// <para><b>Why the motor cannot use <see cref="IsFlying"/> directly.</b>
        /// <c>TilePhysicsController</c> owns a motor-driven unit's whole step вЂ” it is a separate
        /// component, not a base class вЂ” so it cannot see a <c>protected</c> member. It has to ask the
        /// same question the motor-less path asks itself, and it has to get the same answer, or
        /// <c>PfeDebugSettings.UnitMotor</c> becomes a switch that changes whether a flyer falls.</para>
        /// </summary>
        public bool IsFlyingUnit => IsFlying;

        /// <summary>
        /// The per-step hook between <c>forces()</c>'s gravity pass and the move вЂ” the oracle's
        /// <c>UnitGutsy.forces()</c> tail (<c>UnitGutsy.as:44-51</c>: <c>super.forces(); if(sost &lt; 3
        /// &amp;&amp; dy &gt; 0) dy *= 0.9;</c>). Both drivers call it after their own gravity pass,
        /// through <see cref="ApplyPostGravityForcesToPixels"/> from the motor and directly from
        /// <see cref="StepUnit"/> on the motor-less path.
        ///
        /// <para><b>Input and output are AS3 pixels per frame, y-up</b> вЂ” the same sign convention as
        /// <c>VelocityPixelsPerFrame</c>. Returning the argument unchanged is the identity for every
        /// archetype whose <c>forces()</c> override adds no term.</para>
        /// </summary>
        protected virtual Vector2 ApplyPostGravityForces(Vector2 velocityPixelsPerFrame, float rateFrames)
            => velocityPixelsPerFrame;

        /// <summary>
        /// The motor's forwarder onto <see cref="ApplyPostGravityForces"/> вЂ” the same public seam
        /// <see cref="IsFlyingUnit"/> is, for the same reason: <c>TilePhysicsController</c> is a
        /// separate component and cannot see a <c>protected</c> virtual.
        /// </summary>
        public Vector2 ApplyPostGravityForcesToPixels(Vector2 velocityPixelsPerFrame, float rateFrames)
            => ApplyPostGravityForces(velocityPixelsPerFrame, rateFrames);

        /// <summary>
        /// Run this unit's side of AS3 <c>Trap.step</c>/<c>Trap.attKorp</c> (<c>Trap.as:147-197</c>):
        /// find a spike trap this unit is falling or rising into, damage it, and start the contact
        /// immunity window.
        ///
        /// <para><b>Call once per unit step, after <see cref="SweepPropImpacts"/></b> вЂ” both read the
        /// velocity the move has just settled, and the oracle reads <c>dy</c> at that same point.</para>
        ///
        /// <para><b>Safe for a unit with no room, no layer or no traps.</b> All three are ordinary
        /// states and all three return immediately, so no caller needs to pre-check.</para>
        /// </summary>
        public virtual void SweepTrapImpacts()
        {
            RoomObjectPhysicsLayer objectPhysicsLayer = ObjectPhysicsLayer;
            if (objectPhysicsLayer == null || _collider == null)
            {
                return;
            }

            // AS3 `Trap.step()` (`loc/Trap.as:156`) вЂ” `if(_loc1_.activateTrap != 0 && _loc1_.sost != 4)`.
            // Skips removed/unhittable units, NPCs/pets (`activateTrap == 0`), and a player under
            // shadow/rat potions (`activateTrap` multiplied to 0). Light Step sets `activateTrap = 1`,
            // which still triggers spikes in AS3 and here.
            if (!CanBeHit || ActivateTrap == 0)
            {
                return;
            }

            // AS3 `Trap.attKorp:182` вЂ” `Boolean(param1.neujaz)` refuses the hit, and every firing arm
            // sets `neujaz = neujazMax` (`:189`/`:194`). Checking before the query means a unit already
            // inside a window never pays for the scan, and вЂ” because a prop impact can grant the same
            // window earlier in this step вЂ” the trap can never double-hit a crate's victim.
            if (IsContactInvulnerable)
            {
                return;
            }

            float difficulty = TileQuery?.Room?.difficulty?.enemyLevel ?? 0f;

            if (!objectPhysicsLayer.TryFindImpactingTrapFor(
                    RoomLocalFeetBoundsPixels(),
                    TrapTriggerMath.ToAs3Dy(VelocityPixelsPerFrame.y),
                    0f, // AS3 `osndy`: the port carries no support displacement for tile ground. See
                        // TrapTriggerMath.TryResolveDamage вЂ” the rising arm degenerates to `dy < 0`.
                    Mass,
                    difficulty,
                    IsFlying,
                    out RoomObjectPhysicsLayer.TrapEntry trap,
                    out float damage))
            {
                return;
            }

            // AS3 `Trap.as:189`/`:194` вЂ” `param1.neujaz = param1.neujazMax`. Granted before the damage
            // is reported, matching the prop sweep, so a re-entrant sweep in the same step cannot
            // double-hit.
            GrantContactInvulnerability(ContactInvulnerabilityMaxTicks);

            ReportTrapImpact(damage, trap);
        }

        /// <summary>
        /// Hand a spike trap's damage to the port's damage authority.
        /// </summary>
        /// <remarks>
        /// <para><b>Why <see cref="PendingDamage.Contact"/>, same as the prop impact.</b> AS3
        /// <c>Trap.attKorp</c> calls <c>param1.damage(amount, tipDamage)</c> directly вЂ” no avoidance
        /// roll, no В±30% spread вЂ” so <c>Direct</c> would be wrong in exactly the way the prop sweep's
        /// remarks describe.</para>
        ///
        /// <para><b>AS3's <c>@tipdam</c> is not mapped.</b> The oracle passes it as the damage
        /// <i>type</i>; no shipped <c>spikes</c>/<c>fspikes</c> row authors one (both rows carry only
        /// <c>@damage</c>), so every trap hit is <see cref="DamageType.PhysicalMelee"/>. If a row ever
        /// gains a <c>@tipdam</c>, this is the line that has to learn it.</para>
        /// </remarks>
        protected virtual void ReportTrapImpact(float damage, RoomObjectPhysicsLayer.TrapEntry trap)
        {
            if (damage <= 0f)
            {
                return;
            }

            if (_damageSystem != null)
            {
                _damageSystem.Report(PendingDamage.Contact(
                    DamageContext.Contact(damage, DamageType.PhysicalMelee),
                    this,
                    transform.position));
                return;
            }

            if (!_warnedMissingDamageSystem)
            {
                _warnedMissingDamageSystem = true;
                Debug.LogWarning(
                    $"[{GetType().Name}] a spike trap ('{trap?.Object?.objectId}') has no DamageSystem, " +
                    "so it is being applied as raw HP damage вЂ” no armour, no vulnerabilities. The " +
                    "spawner must call SetDamageSystem, or the unit's GameObject must be in the scene " +
                    "scope's autoInjectGameObjects.", this);
            }

            TakeDamage(damage);
        }

        /// <summary>
        /// Current health from stats.
        /// Returns 0 if no stats assigned.
        /// </summary>
        public virtual float CurrentHealth => _unitStats?.CurrentHp.Value ?? 0f;

        /// <summary>
        /// Maximum health from stats.
        /// Returns 1 if no stats assigned (to avoid divide by zero).
        /// </summary>
        public virtual float MaxHealth => _unitStats?.MaxHp.Value ?? 1f;

        /// <summary>
        /// Whether this unit is alive.
        /// Returns false if no stats assigned.
        /// </summary>
        public virtual bool IsAlive => _unitStats?.IsAlive ?? false;

        /// <summary>
        /// The level this unit was spawned at вЂ” AS3 <c>Unit.level</c> after
        /// <c>Location.createObj</c>'s <c>setLevel(enemyLevel)</c> (<c>Unit.as:1600</c>), shown in the
        /// S.A.T.S. hover panel as <c>level + 1</c> (<c>Sats.as:505</c>).
        ///
        /// <para><b>Written once, by <see cref="ApplySpawnLevel"/>, from
        /// <see cref="_spawnLevel"/>.</b> The spawner hands the level over before
        /// <c>Initialize</c> (see <see cref="SetSpawnLevel"/>) so the body and the weapon mounts are
        /// built with it, and <c>ApplySpawnLevel</c> is the only writer. A unit spawned without a room вЂ”
        /// a test fixture, the player, an NPC вЂ” stays at 0, which is the identity for every scale in
        /// <see cref="UnitLevelRules"/>.</para>
        /// </summary>
        [Authoritative(Note = "AS3 Unit.level difficulty bonus; host-owned Sim truth (F-02)")]
        public int UnitLevel { get; private set; }

        /// <summary>
        /// The level the spawner resolved for this unit, or 0 when it never set one.
        ///
        /// <para>Held between <see cref="SetSpawnLevel"/> and <see cref="ApplySpawnLevel"/> because the
        /// oracle's order is constructor в†’ <c>setLevel</c> в†’ <c>setHero</c>, and the port's constructor
        /// is <see cref="Initialize"/> while the hero block is <see cref="ApplyPlacement"/>. The level
        /// has to be readable <i>during</i> construction вЂ” the armour pool and the weapon mounts are
        /// built there вЂ” which is why it is pushed in rather than passed to one method.</para>
        /// </summary>
        [Authoritative(Note = "Pending AS3 setLevel argument; host-owned Sim truth (F-02)")]
        private int _spawnLevel;

        /// <summary>
        /// AS3's per-placement <c>hpmult</c> (<c>Unit.as:623-630</c>, applied at <c>:1128</c>) вЂ” a
        /// multiplier on the unit's authored health, authored on the <c>&lt;obj&gt;</c> placement rather
        /// than on the unit row.
        ///
        /// <para>Held here because it also multiplies an authored <c>@armorhp</c>
        /// (<c>:1160</c>: <c>node.@armorhp * this.hpmult</c>), which is read by
        /// <see cref="SeedArmourFromDefinition"/> during construction. The spawner has already applied
        /// it to <c>MaxHp</c> вЂ” that half needs no state вЂ” so this field exists only for the armour
        /// arm.</para>
        /// </summary>
        [Authoritative(Note = "AS3 Unit.hpmult from the placement; host-owned Sim truth (F-02)")]
        private float _spawnHealthMultiplier = 1f;

        /// <summary>
        /// AS3 <c>min(level * 0.6, 15)</c> (<c>Unit.as:1613</c>) вЂ” the level term on
        /// <see cref="ObservationPower"/>, kept apart from the hero's <c>+8</c> so the two compose and
        /// neither has to know about the other.
        /// </summary>
        [Authoritative(Note = "AS3 observ += min(level*0.6,15); host-owned Sim truth (F-02)")]
        private float _levelObservationBonus;

        /// <summary>Guards <see cref="ApplySpawnLevel"/> against a second application вЂ” the same shape
        /// as <c>_heroApplied</c>, and load-bearing for the same reason: <c>Initialize</c> is re-entered
        /// on a pooled/re-placed unit and the scales are multiplicative.</summary>
        [Authoritative(Note = "Once-only setLevel guard; host-owned Sim truth (F-02)")]
        private bool _levelApplied;

        /// <summary>
        /// The unit's maximum HP <b>before</b> the level pass вЂ” AS3 <c>this.hp</c> as the constructor
        /// leaves it (authored Г— <c>hpmult</c>, then the difficulty cut). Captured in
        /// <see cref="Initialize"/> so the level multiplier is applied to the base rather than to its own
        /// previous output.
        /// </summary>
        [Authoritative(Note = "Pre-setLevel max HP; host-owned Sim truth (F-02)")]
        private float _baseMaxHp;

        /// <summary>
        /// Hand the spawner's resolved level to a unit that is about to be constructed вЂ” AS3
        /// <c>Location.createObj</c>'s <c>_loc14_</c>, computed by
        /// <see cref="PFE.Systems.Combat.UnitLevelRules.LevelFor"/>.
        ///
        /// <para><b>Call before <see cref="Initialize"/>.</b> Two construction steps read it: the armour
        /// pool (<c>capacityScale</c>/<c>ratingScale</c>) and the weapon mounts' damage stamp
        /// (<c>EnemyController.EquipWeapon</c>). A call afterwards would leave both at the un-levelled
        /// value while the body scaled вЂ” a unit whose health grew but whose armour and weapon did
        /// not.</para>
        /// </summary>
        /// <param name="level">AS3 <c>setLevel</c>'s argument; 0 is the identity.</param>
        /// <param name="healthMultiplier">
        /// AS3 <c>hpmult</c> from the placement, or 1. The spawner applies it to <c>MaxHp</c> itself;
        /// this copy is for an authored <c>@armorhp</c>.
        /// </param>
        public void SetSpawnLevel(int level, float healthMultiplier = 1f)
        {
            _spawnLevel = level > 0 ? level : 0;
            _spawnHealthMultiplier = healthMultiplier > 0f ? healthMultiplier : 1f;
        }

        /// <summary>
        /// Whether S.A.T.S. may place this unit in its target set вЂ” the port's composition of the four
        /// filters <c>Sats.getUnits</c> applies before the line-of-sight and fog tests
        /// (<c>Sats.as:464</c>):
        ///
        /// <list type="bullet">
        /// <item><description><c>isSats</c> вЂ” the definition flag (<see cref="UnitDefinition.satsTargetable"/>),
        ///   false on the five friendly NPC rows. The class-level bans (<c>UnitDamager</c>,
        ///   <c>UnitPet</c>, <c>UnitTrigger</c>, a cloaked <c>UnitTurret</c>) are not spawned through a
        ///   <see cref="UnitDefinition"/> in the port, so the definition flag is the whole answer here.</description></item>
        /// <item><description><c>sost &lt; 3</c> вЂ” alive, which the port reads as <see cref="IsAlive"/>.</description></item>
        /// <item><description><c>!invis</c> вЂ” not hard-invisible, which the port reads as <see cref="IsVisible"/>.</description></item>
        /// <item><description>not the player вЂ” the caller passes <paramref name="player"/> and this is a
        ///   reference comparison, the port of <c>gg.isMeet(u)</c>'s self-exclusion.</description></item>
        /// </list>
        ///
        /// <para><b>Virtual, and deliberately so.</b> A cloaked turret (AS3 <c>UnitTurret.as:700</c>)
        /// reports <c>isSats = false</c> only while its cloak is up вЂ” a per-instance state, not a row
        /// flag вЂ” so that subclass overrides this to fold its own condition in rather than being
        /// special-cased at the call site.</para>
        /// </summary>
        /// <param name="player">The player's own controller; the unit is excluded when it IS the player.</param>
        public virtual bool IsSatsTargetable(UnitController player)
        {
            if (ReferenceEquals(this, player)) return false;
            if (_stats != null && !_stats.satsTargetable) return false;
            if (!IsAlive) return false;
            if (!IsVisible) return false;

            // AS3 `Sats.as:464` вЂ” `!u.invis`. A cloaked zebra is skipped by S.A.T.S. even while it is
            // drawn: the oracle's `invis` is `shine < 15`, a different threshold from `isVis`
            // (`alpha > 0.5`), and this is the one the perk's target list uses.
            if (IsCloaked) return false;

            return true;
        }

        /// <summary>
        /// Whether this instance is allowed to act on a death it has just observed.
        ///
        /// <para><b>This is the multiplayer authority seam, and it is unconditionally <c>true</c>
        /// today</b> вЂ” the project has no networking layer (no netcode package, no
        /// <c>NetworkBehaviour</c>). It exists so the decision has a name and exactly one home:
        /// <see cref="RaiseDeath"/> is the only place a death is acted on, so a host-authoritative
        /// pass has one member to override rather than three call sites to hunt down.</para>
        ///
        /// <para><b>Why it is not cosmetic.</b> <see cref="OnDeath"/> awards XP to the player
        /// (<c>AS3 Unit.as:4397</c>), and subclasses drop loot and play death animations вЂ” all
        /// shared-world facts. In a host-authoritative session a client that ran the same damage code
        /// locally would award itself XP for a kill the host never agreed to.</para>
        ///
        /// <para><b>Scope, stated honestly.</b> This gates the <i>reaction</i>, not the whole rule. The
        /// complete rule is that damage is applied on the host at all, which would be gated at
        /// <see cref="TakeDamage"/>, <see cref="ApplyDamage"/> and
        /// <c>CharacterStats.ApplyOrganDamage</c>. Those are deliberately left ungated: gating them now
        /// changes single-player behaviour for no benefit, and where the split falls is still an open
        /// design decision.</para>
        /// </summary>
        protected virtual bool IsAuthoritativeForDeath => !_replicatedMirror;

        /// <summary>
        /// The single funnel for "this unit has died". Every death path goes through here, so the
        /// authority check cannot be forgotten at a new call site.
        ///
        /// <para>Deliberately <i>not</i> named <c>OnDeath</c>: <see cref="OnDeath"/> is the overridable
        /// reaction, and a subclass that overrode it without calling <c>base</c> would bypass this
        /// gate.</para>
        /// </summary>
        /// <returns><c>true</c> when the death was acted on.</returns>
        protected bool RaiseDeath()
        {
            if (!IsAuthoritativeForDeath) return false;

            // AS3 re-enters `die()` on every hit that lands on a corpse (`Unit.as:3713-3745`), and
            // `die()`'s tail is written to survive that: loot is guarded by `lootIsDrop` and the death
            // rattle by `sost == 1`. The port had only the loot half, so this latch is the missing
            // one вЂ” and it matters the moment corpses take damage, because `OnDeath` awards XP with no
            // guard at all: every hit on a body would have paid the player again.
            //
            // The latch is released when a subclass leaves the unit ALIVE after the reaction. The
            // training dummy does exactly that (`OnDeath` restores full HP вЂ” AS3 `UnitTrain.as:65-68`),
            // and a permanent latch would kill it on its second zero.
            if (_deathRaised && !IsAlive) return false;

            _deathRaised = true;

            // `Unit.as:4333-4335` вЂ” the death rattle is spoken inside `die()`, before `sost = 3`, so it
            // is attempted before `OnDeath` and with the aliveness gate passed in rather than read.
            TryBarkDeath();

            // Measured here rather than inside `OnDeath`, and that placement is the whole point: eight
            // subclasses override it (player, pet, dummy, enemy, boss, flyer, shooter, alicorn) and
            // several do work of their own before calling `base.OnDeath()`. A scope inside the base body
            // would silently measure only the subclass that forgot to override, which is the same defect
            // the brain scopes had. `RaiseDeath` is the single funnel every death path goes through, so
            // one scope here covers all of them and nothing can double-open it.
            using (PfeProfiler.Region("unit.onDeath",
                "sim: the death reaction -- override body, loot drop, XP award, corpse entry"))
            {
                OnDeath();
            }

            if (IsAlive)
            {
                _deathRaised = false;
            }
            else
            {
                // AS3 `runScript()` (`Unit.as:4483`) вЂ” the room-facing half of a death, fired after the
                // body has been decided so a cutscene cannot tear the room down mid-`OnDeath`. See
                // <see cref="Died"/> for why it is an event rather than a call.
                Died?.Invoke(this);
            }

            return true;
        }

        /// <summary>
        /// Raised once for each death this unit actually stays dead from вЂ” the hook a room uses to run
        /// the unit's authored death script (<c>scrDie</c>).
        ///
        /// <para><b>What the oracle does here.</b> <c>Unit.die()</c>'s tail calls <c>runScript()</c>
        /// (<c>Unit.as:4392</c>), which starts <c>scrDie</c> (<c>:4483-4489</c>) вЂ” built either from an
        /// inline <c>&lt;scr&gt;</c> whose <c>eve</c> is <c>"die"</c> <b>or absent</b>
        /// (<c>:1566-1575</c>), or from the <c>scr="id"</c> attribute, which <i>overrides</i> the inline
        /// one because it is assigned after the loop (<c>:1580-1582</c>).</para>
        ///
        /// <para><b>Why an event and not a direct call.</b> A unit is built with <c>AddComponent</c>, so
        /// nothing injects it and it has no reference to the scripting layer вЂ” the spawner is the one
        /// place that holds both halves. The same reasoning is why <c>RoomUnitSpawner.CheckDeaths</c>
        /// polls for the prob-room kill count; an event is the synchronous half of that seam, which is
        /// what a death script needs: a unit removed from <c>room.units</c> in the same frame would
        /// never be seen by a scan, and its script would silently not run.</para>
        ///
        /// <para><b>Not raised</b> when a subclass leaves the unit alive (<see cref="TrainingDummyController"/>
        /// restores full HP in its <c>OnDeath</c>) вЂ” that is a latch release, not a death.</para>
        /// </summary>
        // Authority: host-owned (the death script is authoritative). Not marked with an attribute
        // because SimAuthorityAttribute does not target events; the lint keys on fields, and the
        // compiler-generated backing delegate is an implementation detail of this declaration.
        public event System.Action<UnitController> Died;

        /// <summary>
        /// Whether <see cref="OnDeath"/> has been acted on for the current death. See
        /// <see cref="RaiseDeath"/>.
        /// </summary>
        protected bool DeathRaised => _deathRaised;

        /// <summary>
        /// Clears the once-only death latch when a unit is brought back to life (e.g. player MAS
        /// resurrection at <c>t_die == 100</c>), so a subsequent death is not suppressed.
        /// </summary>
        protected void ResetDeathLatch()
        {
            _deathRaised = false;
        }

        /// <summary>
        /// The audio service a dissolve's one-shot sound plays through, or <c>null</c> for silence.
        /// </summary>
        /// <remarks>
        /// <para><b>A virtual read rather than a field, because the service is already held one level
        /// down.</b> <c>EnemyController</c> receives <see cref="ISoundService"/> in
        /// <c>SetWeaponServices</c> вЂ” the same handover that gave enemies their first sound at all вЂ” and
        /// keeps it private. Copying it into a second field here would be two references to one object
        /// that a future re-handover could leave disagreeing; forwarding is one.</para>
        ///
        /// <para><c>null</c> is the base answer and means "this unit makes no dissolve noise", which is
        /// correct for the player (no corpse, never dissolves) and for a headless fixture. It is not an
        /// error and nothing logs it.</para>
        /// </remarks>
        protected virtual ISoundService DeathSoundService => null;

        /// <summary>
        /// Optional handover for interactable units (the captive's <c>metal_door_open</c>), so a unit
        /// built with <c>AddComponent</c> can play a sound without being an <c>EnemyController</c>.
        /// </summary>
        [LocalOnly(Note = "Sound service reference handed over by the spawner; never replicated")]
        private ISoundService _interactionSoundService;

        /// <summary>Hand over the scene's sound service for this unit's interaction sounds.</summary>
        public void SetSoundService(ISoundService soundService)
        {
            _interactionSoundService = soundService;
        }

        /// <summary>The sound service interaction code plays through; null means silence.</summary>
        protected ISoundService InteractionSoundService => _interactionSoundService ?? DeathSoundService;

        /// <summary>
        /// The audio service corpse-dropped loot plays its landing samples through, or <c>null</c> for
        /// silence. Thread E (<c>SoundBus.Current</c>'s retirement): the drop path used to reach the
        /// ambient static; now each spawn carries the service its unit was handed.
        /// </summary>
        /// <remarks>
        /// Same forwarding shape as <see cref="DeathSoundService"/>: <c>EnemyController</c> already
        /// holds the service from <c>SetWeaponServices</c> and forwards it here; the base answer is
        /// <c>null</c>, which is correct for the player (wired explicitly by <c>PlayerController</c>)
        /// and for a headless fixture.
        /// </remarks>
        protected virtual ISoundService LootDropSoundService => null;

        /// <summary>
        /// Called when this unit dies.
        /// Base implementation logs death. Subclasses can override for death effects.
        /// </summary>
        protected virtual void OnDeath()
        {
            // AS3 `Unit.as:4373` вЂ” `this.stun = 0;`, and the wider reset at `:1716` for the wound
            // counters. A corpse that kept bleeding would call `damage()` on itself every second, and a
            // corpse is still a legal target (`sost 3`), so the wound would eat the body's overkill
            // budget and could dissolve a body from a wound dealt before it died.
            ClearStatus();

            SetTelekinesisGlow(false);
            ResetStealthForDeath();

            // Was unconditional, and that is the one line in this method that cost more than it said.
            // In the Editor every Debug.Log extracts a stack trace and re-flows the Console, and a
            // single firefight in a 100-unit room retires dozens of units вЂ” so a death wave paid it
            // dozens of times inside one tick, on the same tick that is already the frame's worst.
            // "[UnitMerc] has died!" is a trace, not telemetry: the corpse on the floor says the same
            // thing. Behind the debug switch (OFF by default), read through the cached static rather
            // than an injected field because this class has no settings dependency and must not grow
            // one for a log.
            if (DebugOverlays.Settings != null && DebugOverlays.Settings.LogUnitDeaths)
            {
                Debug.Log($"[{GetType().Name}] has died!");
            }

            // The star goes out with the unit. AS3 hides the whole hpBar when `hp <= 0`
            // (Unit.visDetails():2985), so a corpse keeps neither the bar nor the star.
            _eliteRegistry?.Unregister(this);

            // AS3 Unit.as:4392-4394 вЂ” runScript(), dropLoot(), incStat(). The drop comes BEFORE the XP
            // award (:4397), and that order is observable: the gem chance reads `this.xp`, which the
            // award path does not clear until after it has run.
            //
            // Its own scope, nested inside `unit.onDeath`, because it is the one part of a death that is
            // not O(1): the table roll, the essence/gem rolls, the dropped gun and the physics spill are
            // all downstream of it, and `LootRuntime.TryEnsureLoaded` alone used to cost 42.6 ms the
            // first time a corpse asked. Nested scopes subtract from the parent's self time, so the two
            // regions stay separable instead of `unit.dropLoot` being folded back into `unit.onDeath`.
            using (PfeProfiler.Region("unit.dropLoot",
                "sim: roll + spill a corpse's loot (table, essence, gem, wielded weapon, physics spill)"))
            {
                DropLootOnDeath();
            }

            // Reward XP to player (AS3 Unit.as:4397 loc.takeXP(this.xp, X, Y, true))
            // `XpReward`, not `_stats.xpReward`: a starred enemy is worth five times its row
            // (Unit.as:1646).
            if (XpReward > 0)
            {
                // Its own scope because it is the only part of a death that reaches out of the unit:
                // the award can cross a level boundary, and a level-up rebuilds HUD text and re-rolls
                // derived stats. Nested scopes subtract from the parent's self time, so `unit.onDeath`
                // stops carrying that cost silently. The `XpReward > 0` early-out stays OUTSIDE the
                // scope on purpose вЂ” a death worth nothing reports no call rather than a cheap one.
                using (PfeProfiler.Region("unit.xpAward",
                    "sim: award the corpse's XP (can cross a level boundary and rebuild HUD/derived stats)"))
                {
                    AwardXpToPlayer();
                }
            }

            // AS3 `Unit.die()`'s branch table (`:4302-4368`) вЂ” what the body becomes. Last, because
            // the oracle runs `runScript`/`dropLoot`/`incStat` in `die()`'s tail and the branch table
            // at its head, and the drop must not be conditional on which arm was taken.
            //
            // Scoped here rather than inside `EnterCorpse` because this is its only call site, and the
            // scope has to sit outside the method's own `IsPlayer` / already-a-corpse early-out: a
            // death that decides nothing should report no call, not a free one. What lands in here is
            // the disintegration roll plus whichever arm it picks вЂ” a burn's dissolve, a `trup='0'`
            // body's blood burst (`massa * 50` particles), or the plain corpse state write.
            using (PfeProfiler.Region("unit.enterCorpse",
                "sim: die()'s branch table -- the disintegration roll and the arm it picks (dissolve, " +
                "blood burst, corpse)"))
            {
                EnterCorpse();
            }

            // Base class doesn't destroy the GameObject.
            // Subclasses can override to play death animations, drop loot, etc.
        }

        // === Corpse lifecycle вЂ” AS3's `sost == 3` ==================================================
        //
        // The oracle's death is not an event, it is a state. `die()` runs at the moment HP reaches
        // zero and again on every hit after that, and what keeps a body around is `hp > -maxhp * 2`.
        // The port models that as `CorpseState` plus `UnitStats.Overkill`; the two together are
        // `sost == 3` and its remaining body. See docs/AUDIT_corpse_damage_and_piercing_2026-10-18.md.

        /// <summary>
        /// AS3 <c>Unit.die()</c>'s branch table (<c>Unit.as:4302-4368</c>) вЂ” what this unit's body
        /// becomes now that it is dead.
        /// </summary>
        /// <remarks>
        /// <para><b>Which arms the port answers, and which it cannot.</b> AS3 tries, in order:
        /// <c>noDestr</c> (a body that can never be destroyed), <c>param1 &gt; 0</c> (the damage type
        /// asked for a burn), <c>trup &amp;&amp; hp &gt; -maxhp*2</c> (an ordinary body),
        /// <c>trup &amp;&amp; blood &gt; 0</c> (enough overkill вЂ” burn it away), then
        /// <c>expl(); exterminate()</c>. The port answers four of them: a damage-type burn, a body, a
        /// body already past its threshold, or nothing at all. <c>noDestr</c> is still not imported
        /// anywhere вЂ” В§6 step 5 of the audit, a recorded gap, not a silent omission.</para>
        ///
        /// <para><b>The <c>trup='0'</c> arm now bursts as the oracle does.</b> <c>expl()</c>
        /// (<c>Unit.as:4423-4448</c>) casts <c>massa * 50</c> blood particles across the body's own box
        /// before <c>exterminate()</c> removes it, which is why a rat shot with a plasma rifle sprays
        /// gore instead of blinking out. The port used to skip straight to removal.</para>
        /// </remarks>
        private void EnterCorpse()
        {
            // AS3 `UnitPlayer.die()` is the game-over path, not a body: the player leaves no corpse
            // and never becomes a target. Gating here rather than inside `OnDeath` keeps the subclass
            // override (which calls `base`) honest.
            if (IsPlayer || CorpseData.State != CorpseState.None)
            {
                return;
            }

            if (_unitStats != null)
            {
                _unitStats.ShitHp = 0f;
                AllVulnerabilityMultiplier = 1f;
            }

            // в”Ђв”Ђ AS3's `param1 > 0` arm вЂ” the killing blow asked for a burn (`Unit.as:4325-4333`) в”Ђв”Ђв”Ђв”Ђв”Ђ
            //
            // This arm is FIRST after `noDestr` and it beats both `trup` arms, which is why it sits above
            // the `leavesCorpse` test: a rat killed by fire does not burst into gore, it burns away, even
            // though `trup='0'`. `die()`'s own tail here is `dexter = 100; fraction = 0; throu = false;
            // sost = 3` вЂ” the same "this is now a body" bookkeeping the other arms do, which the dissolve
            // state covers.
            if (_unitStats != null)
            {
                // `TipForDamageType` reads `rnd01` only for `DamageType.Laser`; drawing `Random.value`
                // for every other death would shift the shared stream for no consumer.
                float roll = CorpseData.LastDamageType == DamageType.Laser ? Random.value : 0f;
                DesintegrTip damageTip = DesintegrRules.TipForDamageType(
                    CorpseData.LastDamageType,
                    _unitStats.Overkill,
                    _unitStats.MaxHp.Value,
                    // `trup` вЂ” the row's flag AND any runtime clear (waveSpawn).
                    LeavesCorpse,
                    roll);

                if (damageTip != DesintegrTip.None)
                {
                    BeginDissolve(damageTip);
                    return;
                }
            }

            if (ExterminatesImmediatelyOnDeath)
            {
                ExterminateCorpse(bloodBurst: false);
                return;
            }

            // `trup='0'` вЂ” AS3's "destroyed outright": no body, no death row. `expl(); exterminate()`
            // (`Unit.as:4366-4367`), which in the port is "burst into blood, then stop being a target
            // and stop being drawn".
            // Three units author it (`rat`, `tarakan`, `ant`) and they author no `die` row either.
            if (!LeavesCorpse)
            {
                ExterminateCorpse(bloodBurst: true);
                return;
            }

            // The death blow's own overkill can already be past the threshold вЂ” a plasma round that
            // lands for three times the body's health destroys it on the frame it dies, which AS3
            // reaches by falling through the `hp > -maxhp*2` arm on the same `die()` call.
            if (_unitStats != null && _unitStats.CorpseDestroyed)
            {
                BeginCorpseDestroy();
                return;
            }

            ApplyCorpseBodyBox();
            CorpseData.State = CorpseState.Corpse;
        }

        /// <summary>
        /// Whether this unit's death skips the corpse body entirely once no dissolve preset applies
        /// (the phoenix's <c>expl(); exterminate();</c>, <c>UnitPhoenix.as:40-58</c>).
        /// </summary>
        protected virtual bool ExterminatesImmediatelyOnDeath => false;

        /// <summary>
        /// AS3 <c>Unit.die()</c>'s <c>trup &amp;&amp; hp &gt; -maxhp*2</c> arm shrinks the corpse box to
        /// <c>sitX</c>/<c>sitY</c> (<c>Unit.as:4337-4341</c>). The port has one authored crouch size
        /// (<c>sitHeight</c>), so the width stays the standing width and the height becomes the crouch
        /// height.
        /// </summary>
        private void ApplyCorpseBodyBox()
        {
            if (_stats == null)
            {
                return;
            }

            float sitHeight = _stats.sitHeight > 0f ? _stats.sitHeight : _stats.Height * 0.5f;

            if (_collider is BoxCollider2D box)
            {
                box.size = new Vector2(_stats.Width, sitHeight);
                box.offset = new Vector2(0f, sitHeight * 0.5f);
            }

            if (_cachedTilePhysics != null)
            {
                float widthPx = UnitCollisionBoxMath.PixelsFromWorldUnits(_stats.Width);
                float sitPx = UnitCollisionBoxMath.PixelsFromWorldUnits(sitHeight);
                _cachedTilePhysics.ConfigureCollisionSize(widthPx, sitPx, sitPx);
            }
        }

        /// <summary>
        /// One hit on a body. AS3's <c>Unit.damage()</c> has no <c>sost</c> guard, so this is the same
        /// <c>hp -= param1</c> as a hit on a living unit вЂ” it just has nothing left to spend it on but
        /// the overkill budget, and that budget is what eventually destroys the body. The hit's own
        /// damage type is re-evaluated against the dissolution table, as AS3 re-enters <c>die()</c> on
        /// every corpse hit (<c>Unit.as:3713-3745</c>).
        /// </summary>
        private void ApplyCorpseDamage(float damage, DamageType damageType = DamageType.PhysicalBullet)
        {
            // `CorpseState.None` means "not alive, but not a body" вЂ” the player's game-over path, or a
            // death this peer is not authoritative for. Neither has anything to damage: the player's
            // controller must not lose its collider to a stray round after death, and a suppressed
            // death is not simulated here at all.
            if (damage <= 0f || _unitStats == null) return;
            if (CorpseData.State != CorpseState.Corpse && CorpseData.State != CorpseState.Dissolving) return;

            _unitStats.Damage(damage);

            // A dissolve already running owns the preset and the countdown: later hits bank overkill but
            // must not restart the burn or switch its tip.
            if (CorpseData.State == CorpseState.Dissolving)
            {
                return;
            }

            // The damage-type arm outranks the overkill arm, exactly as `param1 > 0` outranks
            // `hp <= -maxhp * 2` in `Unit.die()`. The roll is Laser-only вЂ” `TipForDamageType` reads it
            // nowhere else вЂ” so no other hit consumes from the shared random stream.
            float roll = damageType == DamageType.Laser ? Random.value : 0f;
            DesintegrTip damageTip = DesintegrRules.TipForDamageType(
                damageType,
                _unitStats.Overkill,
                _unitStats.MaxHp.Value,
                LeavesCorpse,
                roll);

            if (damageTip != DesintegrTip.None)
            {
                CorpseData.LastDamageType = damageType;
                BeginDissolve(damageTip);
                return;
            }

            if (_unitStats.CorpseDestroyed)
            {
                BeginCorpseDestroy();
            }
        }

        /// <summary>
        /// AS3's last two <c>die()</c> arms: a bloody body burns away over 40 frames
        /// (<c>initBurn(4 + blood)</c>, <c>Unit.as:4347-4353</c>), a bloodless one is gone at once
        /// (<c>expl(); exterminate()</c>, <c>:4360-4367</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>This is the blood-colour half of <c>initBurn</c>.</b>
        /// <c>DesintegrRules.TipForOverkill</c> is <c>4 + blood</c> verbatim, so a red-blooded unit
        /// dissolves with the red preset, a zombie with the green one and a pink-blooded creature with
        /// the pink one вЂ” three different particle rows, three different colour ramps.</para>
        ///
        /// <para><b>The other half is the damage type</b>, which is a <i>different</i> arm of the same
        /// branch table and does not pass through here: <see cref="EnterCorpse"/> asks
        /// <see cref="DesintegrRules.TipForDamageType"/> first, because <c>param1 &gt; 0</c> outranks both
        /// <c>trup</c> arms (<c>Unit.as:4325</c>). Both halves end in <see cref="BeginDissolve"/>, which
        /// is the only place a dissolve starts.</para>
        /// </remarks>
        private void BeginCorpseDestroy()
        {
            if (CorpseData.State == CorpseState.Removed || CorpseData.State == CorpseState.Dissolving)
            {
                return;
            }

            // AS3's arm order, read from the other end: `die()` reaches this point only when
            // `trup && hp > -maxhp*2` has ALREADY failed, so the body is going. What is left to decide
            // is whether it goes with a burn (`trup && blood > 0`) or immediately.
            DesintegrTip tip = DesintegrRules.TipForOverkill(BloodType);

            if (!DesintegrRules.IsDissolve(tip))
            {
                // Bloodless вЂ” `expl()` tests `this.blood` first and does nothing, so this is the plain
                // `exterminate()` of `Unit.as:4360-4367`. The burst is still requested because the
                // `trup='0'` arm reaches the same call and *does* have blood; `ExterminateCorpse`'s own
                // gate is the one that decides, not this branch.
                ExterminateCorpse(bloodBurst: true);
                return;
            }

            BeginDissolve(tip);
        }

        /// <summary>
        /// Start the 40-frame dissolve with an already-decided preset вЂ” AS3
        /// <c>initBurn(param1)</c> (<c>Unit.as:4469-4481</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Two callers, one entry point.</b> The blood arm
        /// (<see cref="BeginCorpseDestroy"/>) and the damage-type arm (<see cref="EnterCorpse"/>) decide
        /// <i>which</i> preset; everything after that decision вЂ” the state, the material swap, the glow
        /// radius, the one-shot sound вЂ” is identical, and duplicating it is how the two would drift.</para>
        ///
        /// <para><b>The material, and why it is created here rather than in the tick.</b> A dissolving
        /// body is the only thing in the project that needs the dissolve shader, so it is swapped in at
        /// the start and out at the end; creating it lazily on the first tick would leave the first
        /// frame of every dissolve untinted. <see cref="DesintegrMaterial"/> explains why it is a
        /// per-body material and not a property block.</para>
        /// </remarks>
        private void BeginDissolve(DesintegrTip tip)
        {
            if (CorpseData.State == CorpseState.Removed || CorpseData.State == CorpseState.Dissolving)
            {
                return;
            }

            CorpseData.State = CorpseState.Dissolving;
            CorpseData.DissolveFrames = 0f;
            CorpseData.Tip = tip;

            EnsureDissolveMaterial();
            PlayDissolveSound(tip);
        }

        /// <summary>
        /// Create and bind the per-body dissolve material if the body renderer has none yet вЂ” the
        /// material swap, the captured base tint and the glow radius, shared by the host's dissolve
        /// and a client mirror's replicated one.
        /// </summary>
        private void EnsureDissolveMaterial()
        {
            if (_visualRenderer == null || _desintegrMaterial != null)
            {
                return;
            }

            // Captured with alpha 1: the cloak fade is cleared on death
            // (OnDeath -> ResetStealthForDeath) and the dissolve uses its own full-alpha frame,
            // so a body that dies cloaked cannot dissolve at 5 % for its whole 40 frames.
            Color baseColor = _visualRenderer.color;
            baseColor.a = 1f;
            _corpseBaseColor = baseColor;

            _desintegrMaterial = DesintegrMaterial.Create();
            if (_desintegrMaterial != null)
            {
                _visualRenderer.sharedMaterial = _desintegrMaterial;

                // The oracle's GlowFilter is 3 px; the shader's taps are in UV. Converted once,
                // here, from the body's own authored size rather than per frame.
                _desintegrMaterial.SetFloat(
                    ShaderGlowRadiusUv, DesintegrMaterial.GlowRadiusUv(SpriteSizePixels));
            }
        }

        /// <summary>
        /// Play the dissolve's one-shot start sound вЂ” AS3 <c>Desintegr.as:67, :74, :81, :88</c>,
        /// <c>Snd.ps(id, X, Y)</c> in the constructor, i.e. once, at the start. The three blood tips
        /// have no such call and are silent by design.
        /// </summary>
        private void PlayDissolveSound(DesintegrTip tip)
        {
            string sound = DesintegrRules.SoundId(tip);
            ISoundService soundService = DeathSoundService;
            if (!string.IsNullOrEmpty(sound) && soundService != null)
            {
                soundService.Play(sound, transform.position);
            }
        }

        /// <summary>
        /// Draw the host's corpse dissolve on a mirrored client. View-only: this machine's own
        /// <c>CorpseData.State</c> stays untouched, because a client never starts a dissolve вЂ” the
        /// same host-truth-to-view split <see cref="ApplyMirroredState"/> already does for visibility
        /// and cloak alpha.
        /// </summary>
        private void ApplyMirroredDissolve(in SimUnitState state)
        {
            if (state.IsDissolving)
            {
                DesintegrTip tip = (DesintegrTip)state.DissolveTip;
                if (!DesintegrRules.IsDissolve(tip))
                {
                    // A record that says dissolving without a stamped preset (a partially built
                    // fixture snapshot) still has to show a visible dissolve rather than silently
                    // skipping the shader: derive the overkill preset, then the red blood one.
                    tip = DesintegrRules.TipForOverkill(BloodType);
                    if (!DesintegrRules.IsDissolve(tip))
                    {
                        tip = DesintegrTip.BloodRed;
                    }
                }

                bool entering = !_mirrorDissolving;
                if (entering || _mirrorDissolveTip != tip)
                {
                    EnsureDissolveMaterial();
                    _mirrorDissolveTip = tip;
                }

                _mirrorDissolving = true;

                float progress = Mathf.Clamp01(state.DissolveProgress);
                float dissolveFrames = progress * CorpseDamageMath.DissolveFrames;
                ApplyDissolveVisualFrame(
                    tip, CorpseDissolvePass.FrameIndex(dissolveFrames), dissolveFrames);

                // A late joiner (already partway through the burn) must not hear the burn's one-shot
                // burst on arrival; only a fresh dissolve plays it.
                if (entering && progress <= 0.1f)
                {
                    PlayDissolveSound(tip);
                }
                return;
            }

            if (_mirrorDissolving || _desintegrMaterial != null)
            {
                ReleaseDesintegrMaterial();
                _mirrorDissolving = false;
                _mirrorDissolveTip = DesintegrTip.None;

                if (_visualRenderer != null)
                {
                    Color color = _corpseBaseColor;
                    color.a = _stealthAlpha;
                    _visualRenderer.color = color;
                }
            }
        }

        /// <summary>The shader property name for the glow radius вЂ” <c>PFE_UnitDissolve.shader</c>'s own.</summary>
        private const string ShaderGlowRadiusUv = "_GlowRadiusUV";

        /// <summary>Shader property: the erosion threshold, 0..1.</summary>
        private const string ShaderDissolve = "_Dissolve";

        /// <summary>Shader property: the accumulated colour multiplier, <c>_MulR/_MulG/_MulB</c>.</summary>
        private static readonly int ShaderMulR = Shader.PropertyToID("_MulR");
        private static readonly int ShaderMulG = Shader.PropertyToID("_MulG");
        private static readonly int ShaderMulB = Shader.PropertyToID("_MulB");

        /// <summary>Shader property: the accumulated colour offset, <c>_AddR/_AddG/_AddB</c>.</summary>
        private static readonly int ShaderAddR = Shader.PropertyToID("_AddR");
        private static readonly int ShaderAddG = Shader.PropertyToID("_AddG");
        private static readonly int ShaderAddB = Shader.PropertyToID("_AddB");

        /// <summary>Shader property: the glow's colour and alpha.</summary>
        private static readonly int ShaderGlowColor = Shader.PropertyToID("_GlowColor");
        private static readonly int ShaderGlowAlpha = Shader.PropertyToID("_GlowAlpha");

        /// <summary>
        /// Advance a dissolving body by one step вЂ” AS3's <c>Unit.step</c> arm that calls
        /// <c>burn.step()</c> and then <c>exterminate()</c> when <c>burn.vse</c> goes true
        /// (<c>Unit.as:1839-1843</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Called from both drivers, next to <see cref="TickEffects"/>.</b> A motor-driven unit
        /// never reaches <see cref="StepUnit"/> вЂ” <c>TilePhysicsController.StepMotor</c> owns its step вЂ”
        /// so a dissolve ticked only there would freeze for every spawned enemy in the shipped
        /// configuration. That is the same trap <c>TickNoise</c>/<c>TickStealth</c>/<c>TickControl</c>
        /// document at their call sites.</para>
        ///
        /// <para>The countdown is in <b>canonical 30 Hz frames</b>, accumulated through
        /// <see cref="PFE.Core.SimClock.StepScale"/>, so a 60 Hz build dissolves a body in the same
        /// wall-clock 1.33 s the oracle does rather than in half of it.</para>
        ///
        /// <para><b>One frame number drives all three effects.</b> The tint, the erosion and the glow are
        /// three reads of the same <c>burnN</c> (<c>Desintegr.as:112-135</c>), so they are computed from
        /// one integer here instead of three independent counters that could drift apart вЂ” which is how a
        /// body ends up fully eroded while still tinted, or glowing after it is gone.</para>
        /// </remarks>
        /// <summary>
        /// Advance this unit's corpse dissolve by one step вЂ” AS3's <c>burn.step(); if(burn.vse)
        /// exterminate();</c> block (<c>Unit.as:1836-1843</c>). The decision half lives in
        /// <see cref="PFE.Sim.Units.CorpseDissolvePass"/> (pure, offline-testable, Unity-free); this
        /// method is the driver: it borrows the corpse record, supplies the clock rate and the emit
        /// draw, and performs the effects through the <see cref="PFE.Sim.Units.ICorpseDissolveEffects"/>
        /// members implemented below.
        ///
        /// <para><b>The call position is the contract.</b> Both the motor-less step and the motor's
        /// step call this exactly where the fused method sat вЂ” after <c>TickEffects</c>, before the
        /// noise/move blocks вЂ” so a burn that completes inside <c>TickEffects</c> still begins
        /// dissolving and advances its first frame in the same step. A system at a different SimLoop
        /// bucket would see the fresh dissolve one tick late and shift every frame count.</para>
        /// </summary>
        public void TickCorpse()
        {
            ref UnitCorpseData data = ref CorpseData;
            float scale = _simClock != null ? _simClock.StepScale : 1f;
            PFE.Sim.Units.CorpseDissolvePass.Tick(ref data, this, scale, UnityEngine.Random.value);
        }

        // в”Ђв”Ђ ICorpseDissolveEffects вЂ” the explicit surface the dissolve pass commands в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
        //
        // Each member is a forwarder onto the private effect machinery the fused TickCorpse used to
        // call directly вЂ” no member re-derives anything, so the pass view and the unit view cannot
        // drift apart. Mass is satisfied implicitly by the public property.

        void ICorpseDissolveEffects.ApplyDissolveFrame(int frame) => ApplyDissolveFrame(frame);
        void ICorpseDissolveEffects.EmitDissolveParticles() => EmitCorpseDissolveParticles();
        void ICorpseDissolveEffects.ExterminateCorpse(bool bloodBurst) => ExterminateCorpse(bloodBurst);

        /// <summary>
        /// Push one frame of the dissolve onto the body's renderer вЂ” the tint, the erosion threshold and
        /// the glow (<c>Desintegr.as:112-135</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Two paths, and the shader one is the real one.</b> With a dissolve material the three
        /// effects are three uniforms: the colour ramp, the threshold and the halo. Without one вЂ” a
        /// stripped shader, a headless host вЂ” the body falls back to the alpha fade the port shipped
        /// before, which is a worse effect but the same timing, so nothing downstream (the removal frame,
        /// the corpse's solidity) changes between the two.</para>
        ///
        /// <para><b>The fallback deliberately does NOT apply the tint.</b> The oracle's tint is a
        /// <c>ColorTransform</c> with additive offsets; <c>SpriteRenderer.color</c> only multiplies, so
        /// writing the ramp into it would darken a fire-death body instead of brightening it вЂ” the wrong
        /// colour in the wrong direction, which is worse than no tint at all.</para>
        /// </remarks>
        private void ApplyDissolveFrame(int frame)
        {
            ApplyDissolveVisualFrame(CorpseData.Tip, frame, CorpseData.DissolveFrames);
        }

        /// <summary>
        /// Push one frame of a dissolve preset onto the body's renderer вЂ” the tint, the erosion
        /// threshold and the glow (<c>Desintegr.as:112-135</c>), shared by the host's corpse tick and
        /// a client mirror's replicated frame.
        /// </summary>
        /// <remarks>
        /// <para><b>Two paths, and the shader one is the real one.</b> With a dissolve material the three
        /// effects are three uniforms: the colour ramp, the threshold and the halo. Without one вЂ” a
        /// stripped shader, a headless host вЂ” the body falls back to the alpha fade the port shipped
        /// before, which is a worse effect but the same timing, so nothing downstream (the removal frame,
        /// the corpse's solidity) changes between the two.</para>
        ///
        /// <para><b>The fallback deliberately does NOT apply the tint.</b> The oracle's tint is a
        /// <c>ColorTransform</c> with additive offsets; <c>SpriteRenderer.color</c> only multiplies, so
        /// writing the ramp into it would darken a fire-death body instead of brightening it вЂ” the wrong
        /// colour in the wrong direction, which is worse than no tint at all.</para>
        /// </remarks>
        private void ApplyDissolveVisualFrame(DesintegrTip tip, int frame, float dissolveFrames)
        {
            if (_visualRenderer == null)
            {
                return;
            }

            if (_desintegrMaterial != null)
            {
                DesintegrTint tint = DesintegrRules.TintAt(tip, frame);

                _desintegrMaterial.SetFloat(ShaderMulR, tint.MulR);
                _desintegrMaterial.SetFloat(ShaderMulG, tint.MulG);
                _desintegrMaterial.SetFloat(ShaderMulB, tint.MulB);
                _desintegrMaterial.SetFloat(ShaderAddR, tint.AddR);
                _desintegrMaterial.SetFloat(ShaderAddG, tint.AddG);
                _desintegrMaterial.SetFloat(ShaderAddB, tint.AddB);

                _desintegrMaterial.SetFloat(ShaderDissolve, DesintegrRules.ErodeFraction(frame));
                _desintegrMaterial.SetFloat(ShaderGlowAlpha, DesintegrRules.GlowAlpha(frame));

                int rgb = DesintegrRules.GlowColorRgb(tip);
                _desintegrMaterial.SetColor(ShaderGlowColor, new Color(
                    ((rgb >> 16) & 0xFF) / 255f,
                    ((rgb >> 8) & 0xFF) / 255f,
                    (rgb & 0xFF) / 255f,
                    1f));

                // The shader's `_Dissolve` erosion owns the fade; keep the renderer at full alpha so
                // a stale cloak value can never make the dissolving body invisible.
                Color shaderColor = _visualRenderer.color;
                shaderColor.a = 1f;
                _visualRenderer.color = shaderColor;
                return;
            }

            // No shader: the pre-existing fade, unchanged so that its behaviour stays pinned by
            // CorpseLifecycleTests. `_corpseBaseColor` is captured at alpha 1 and the cloak is reset
            // on death, so a stale low cloak alpha cannot multiply this fade down either.
            float t = Mathf.Clamp01(dissolveFrames / CorpseDamageMath.DissolveFrames);
            Color color = _corpseBaseColor;
            color.a *= 1f - t;
            _visualRenderer.color = color;
        }

        /// <summary>
        /// The dissolve's particles вЂ” AS3 <c>Desintegr.step</c>'s <c>Emitter.emit(burnPart, вЂ¦)</c>,
        /// where <c>burnPart</c> is the tip's own row (<c>serv/Desintegr.as:65-107</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>The spec reproduces an oracle bug on purpose.</b> <c>Desintegr.as:124-127</c> passes
        /// <c>{ "rx": scX * 0.75, "rx": scY * 0.5 }</c> вЂ” the same key twice, so <c>ry</c> is never
        /// supplied and <c>rx</c> ends up as <c>scY * 0.5</c>. The port used to pass
        /// <c>rx = scX*0.35, ry = scY*0.25</c>, which is the "intended" reading and gives every dissolve
        /// a wider, flatter spray than the game has. See
        /// <see cref="DesintegrRules.ParticleJitterX"/>.</para>
        ///
        /// <para><b>One particle per emit, not two.</b> The oracle passes no <c>kol</c> at all here, so
        /// <c>Emitter.cast</c> spawns its default of one; the port's old <c>Kol = 2</c> doubled the
        /// density and is what made the spray read as a fountain rather than as crumbling.</para>
        /// </remarks>
        private void EmitCorpseDissolveParticles()
        {
            if (_particleEmitter == null)
            {
                return;
            }

            string id = DesintegrRules.ParticleId(CorpseData.Tip);
            if (string.IsNullOrEmpty(id))
            {
                return;
            }

            if (!_particleEmitter.TryToAs3Local(WorldPosition, out Vector2 anchor))
            {
                return;
            }

            Vector2 size = SpriteSizePixels;
            var spec = new ParticleSpec
            {
                RX = DesintegrRules.ParticleJitterX(size.x, size.y),
                RY = DesintegrRules.ParticleJitterY(size.x, size.y),
            };

            // `Y - scY / 2`, the body's centre вЂ” the same anchor AS3's `Desintegr` emits from.
            _particleEmitter.EmitAt(id, new Vector2(anchor.x, anchor.y - size.y * 0.5f), spec);
        }

        /// <summary>
        /// AS3 <c>expl()</c> (<c>Unit.as:4423-4448</c>) вЂ” the blood burst a body throws when it is removed
        /// <b>without</b> a dissolve, and then <c>exterminate()</c> (<c>:4411-4421</c>):
        /// <c>loc.remObj(this)</c>, <c>sost = 4</c>, <c>disabled = true</c>.
        /// </summary>
        /// <param name="bloodBurst">
        /// Whether to run <c>expl()</c> first. True on the two non-burning arms of <c>die()</c>
        /// (<c>:4320-4332</c> and <c>:4360-4367</c>), false when the dissolve has already played вЂ” the
        /// oracle's <c>burn.vse</c> path calls <c>exterminate()</c> alone (<c>Unit.as:1839-1843</c>).
        /// </param>
        /// <remarks>
        /// <para><b>The burst is <c>massa * 50</c> particles across the body's own box.</b> For a rat that
        /// is a handful, for a boss fifty; either way it is the difference between "shot into a red mist"
        /// and "blinked out", which is the whole of <c>expl()</c>.</para>
        ///
        /// <para><b>The port has no room-local unit list, so "out of the world" is expressed as the three
        /// things that list membership bought:</b> it is no longer a physics body (no collider, no
        /// simulated rigidbody), it is no longer drawn, and <see cref="CanBeHit"/> is false. The
        /// GameObject stays alive because the brain, the health overlay and the loot code all still hold
        /// references to it вЂ” destroying it here would turn every one of those into a null check the
        /// oracle does not have.</para>
        /// </remarks>
        private void ExterminateCorpse(bool bloodBurst)
        {
            if (CorpseData.State == CorpseState.Removed)
            {
                return;
            }

            if (bloodBurst)
            {
                EmitExterminationBurst();
            }

            CorpseData.State = CorpseState.Removed;
            CorpseData.DissolveFrames = 0f;

            ReleaseDesintegrMaterial();

            if (_collider != null) _collider.enabled = false;
            if (_rb != null) _rb.simulated = false;

            SetVisible(false);
        }

        /// <summary>
        /// AS3 <c>expl()</c> вЂ” <c>bloodEmit.cast(loc, X, Y, {kol: massa * 50, rx: scX/2, ry: scY/2})</c>
        /// (<c>Unit.as:4442-4446</c>).
        /// </summary>
        /// <remarks>
        /// <b>The whole body is gated on <c>if(this.blood)</c></b> (<c>:4425</c>), so a bloodless unit's
        /// removal is silent and this returns without touching the emitter. The emitter itself is picked
        /// from the blood colour (<c>:4429-4440</c>) вЂ” the same three rows the dissolve uses.
        /// </remarks>
        protected virtual void EmitExterminationBurst()
        {
            if (_particleEmitter == null)
            {
                return;
            }

            string id = DesintegrRules.ParticleId(DesintegrRules.TipForOverkill(BloodType));
            if (string.IsNullOrEmpty(id))
            {
                return;
            }

            int count = DesintegrRules.ExplosionCount(Mass);
            if (count <= 0)
            {
                return;
            }

            if (!_particleEmitter.TryToAs3Local(WorldPosition, out Vector2 anchor))
            {
                return;
            }

            Vector2 size = SpriteSizePixels;
            var spec = new ParticleSpec
            {
                Kol = count,
                RX  = size.x * 0.5f,
                RY  = size.y * 0.5f,
            };

            // `cast(loc, X, Y, вЂ¦)` вЂ” the unit's own origin, NOT the mid-height the dissolve uses. The
            // difference is visible: a burst anchored at the feet looks like the body fell apart upward.
            _particleEmitter.EmitAt(id, anchor, spec);
        }

        /// <summary>
        /// Drop the per-body dissolve material and hand the renderer back its shared presenter material.
        /// </summary>
        /// <remarks>
        /// <para><b>Required on both exits, not just removal.</b> A unit can be revived вЂ” a boss's second
        /// life, a zombie getting up вЂ” and it would otherwise come back wearing a material whose
        /// <c>_Dissolve</c> is still 0.6, i.e. a body with holes in it.</para>
        ///
        /// <para>The shared presenter material is re-fetched rather than remembered, because it is a
        /// static that a domain reload can recreate; the dissolve material is the only object this class
        /// owns and must destroy.</para>
        /// </remarks>
        private void ReleaseDesintegrMaterial()
        {
            // The preset belongs to the corpse record, not to the material: a shader-less or headless
            // unit never allocates one, and a revived body must still come back with no dissolve tip.
            CorpseData.Tip = DesintegrTip.None;

            if (_desintegrMaterial == null)
            {
                return;
            }

            if (_visualRenderer != null)
            {
                _visualRenderer.sharedMaterial = SpritePresenterMaterial.Get();
            }

            if (Application.isPlaying)
            {
                Destroy(_desintegrMaterial);
            }
            else
            {
                DestroyImmediate(_desintegrMaterial);
            }
            _desintegrMaterial = null;
        }

        /// <summary>
        /// Put a body back on its feet вЂ” AS3 sets <c>sost = 1</c> directly when a boss takes its second
        /// life (<c>UnitBossNecr.as:571-584</c>) or a zombie resurrects (<c>UnitZombie.as:495-524</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Required, not optional.</b> <see cref="ExterminateCorpse"/> turns off the collider
        /// and the rigidbody, so a revive that only wrote HP would leave an invisible, intangible unit
        /// that every damage source would skip вЂ” the same class of bug as the corpse itself, one state
        /// over. The once-only death latch and the overkill budget are cleared here too: a revived
        /// unit's next death must raise <see cref="RaiseDeath"/> and start a fresh body instead of
        /// being swallowed by, or inheriting from, the previous death.</para>
        ///
        /// <para><b>A half-finished dissolve is undone too.</b> The material goes back to the presenter's,
        /// the tint to the base colour and the dissolve preset to none, or a revived unit would keep
        /// the erosion threshold or tip it had reached when it died.</para>
        /// </remarks>
        public void ReviveFromCorpse()
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);

            // Above the CorpseState.None early-out: ZombieController.Resurrect can be reached from a
            // fixture whose HP was written to zero without EnterCorpse ever running, and the latch and
            // overkill must be cleared for that revive as well.
            ResetDeathLatch();
            _unitStats?.ResetOverkill();

            if (CorpseData.State == CorpseState.None)
            {
                return;
            }

            CorpseData.State = CorpseState.None;
            CorpseData.DissolveFrames = 0f;

            ReleaseDesintegrMaterial();

            if (_collider != null) _collider.enabled = true;
            if (_rb != null) _rb.simulated = true;
            ApplyDefinitionToBody();

            if (_visualRenderer != null)
            {
                Color color = _corpseBaseColor;
                color.a = 1f;
                _visualRenderer.color = color;
            }

            SetVisible(true);
        }

        /// <summary>
        /// AS3 <c>Unit.dropLoot()</c> (<c>Unit.as:4450-4467</c>) вЂ” the death drop. Split out of
        /// <see cref="OnDeath"/> so a subclass that overrides the reaction can still call it, and so the
        /// once-only guard has one home.
        ///
        /// <para><b>Three parts, in oracle order.</b></para>
        /// <list type="number">
        ///   <item><description>the <b>table</b> roll вЂ” <c>inter.loot()</c> в†’ <c>LootGen.lootDrop</c>
        ///     (<c>Interact.as:2007-2010</c>), keyed by <see cref="UnitDeathDrop.ResolveLootTableKey"/>.
        ///     This is the substantive half: 47 unit tables.</description></item>
        ///   <item><description><c>essence</c> when <c>hero &gt; 0</c>, the unit is not a robot, and the
        ///     0.75 roll passes.</description></item>
        ///   <item><description><c>gem1..3</c> on the treasure-perk chance
        ///     <c>dropTre * xp / 4000</c>.</description></item>
        /// </list>
        ///
        /// <para><b>What is deliberately not wired.</b> The <b>table</b> roll still runs with no perk
        /// flags (<c>ctx.Pers == null</c>), so <c>freel</c>/<c>barahlo</c> do not add their extra rolls and
        /// money stacks do not scale by <c>capsMult</c> вЂ” that is the perk-flags seam (D10), which has no
        /// shipping implementation yet. The gem gate is the exception: <c>dropTre</c> is read straight off
        /// the player's <c>CharacterStats</c>, because it is the one perk flag <c>dropLoot</c> itself
        /// reads. A <c>LootContext</c> whose pools failed to load returns <c>null</c> and the drop is
        /// skipped loudly rather than silently.</para>
        ///
        /// <para><b>The outer gate is reduced, and here is why.</b> AS3's guard is
        /// <c>!lootIsDrop &amp;&amp; (!isRes || sost == 4 || burn)</c> (<c>Unit.as:4381</c>). The second
        /// half exists for <b>resurrecting</b> zombies: a unit with <c>&lt;un res='вЂ¦'/&gt;</c> is buried
        /// rather than killed, so it must not drop until it is <i>finally</i> gone (<c>sost == 4</c>) or
        /// burnt. <b>The port has no resurrection</b> вЂ” <c>UnitZombie.as:495-524</c>'s 300-tick countdown
        /// is not ported, so <c>zombie7/8/9</c> (<c>UnitDefinition.canResurrect</c>, written by the
        /// importer and read by nothing) die once and are removed. This death <i>is</i> the final one, so
        /// the disjunction reduces to <c>true</c> and the gate is <c>!lootDropped</c> alone. Gating on
        /// <c>canResurrect</c> instead would be worse than the reduction: those three units would drop
        /// nothing for the whole game. Owner-verifiable: if resurrection is ever ported, this gate must
        /// grow its second half back.</para>
        /// </summary>
        protected virtual void DropLootOnDeath()
        {
            if (!DropsLootOnDeath) return;
            if (_lootDropped) return;                       // AS3 lootIsDrop (:4381-4383)
            _lootDropped = true;

            if (_stats == null) return;

            // Resolved but NOT gated on. `ResolveLootTableKey` falls back to the unit id, so this is only
            // empty when the unit has no id at all вЂ” but even that case must still drop its placement
            // items, because AS3's `if(inter) inter.loot();` (`Unit.as:4452-455`) runs before anything
            // that reads `cont`. The old `if (string.IsNullOrEmpty(key)) return;` therefore had to move
            // BELOW the placed-items block: it was the difference between "this boss drops its key" and
            // "this boss drops nothing", and for a unit whose id never made it into `UnitKeys` it decided
            // which by accident.
            string key = UnitDeathDrop.ResolveLootTableKey(_stats.lootTableKey, _stats.controllerId, _stats.id);

            LootContext ctx = LootRuntime.CreateContext(key);
            if (ctx == null)
            {
                // LootRuntime has already logged why (the AllData resource failed to parse).
                return;
            }

            PFE.Entities.Player.PlayerController player = PFE.Core.SinglePlayerSlotContext.Current.GetPlayer(0);

            ctx.Hero = _heroTier;
            RoomInstance room = _tileQuery?.Room;
            RoomDifficulty difficulty = room?.difficulty;
            ctx.LocDifLevel = difficulty != null ? Mathf.RoundToInt(difficulty.baseDifficulty) : 0;
            ctx.WeaponLevel = difficulty != null ? difficulty.weaponLevel : 1f;
            ctx.AllDif = 50f;      // lootDrop forces lootBroken = false (LootGen.as:789)
            ctx.LootBroken = false;

            // The perks and the environment вЂ” the D9 wiring, the same two adapters the container sink
            // installs. Without them a unit drop rolled with no `freel`/`barahlo` extra rolls, money that
            // never scaled by `capsMult Г— difCapsMult`, no act id and `LacksWeapon` always true. See
            // ContainerPropPresenter.ApplyRoomDifficulty for the per-field oracle citations; the only
            // difference here is that the loot is dropped by a corpse rather than opened by a player, so
            // the perks still come from the player (they are `World.w.pers`, not the unit's).
            //
            // `GameStage`, `LootLimit` and the per-run limit store are already on the context вЂ”
            // LootRuntime.CreateContext filled them from the current land's published values.
            ctx.Pers = player != null ? player.CharacterStats : null;
            ctx.Env = new RoomLootEnvironment(
                biom: room != null ? room.biome : 0,
                itemsTip: string.Empty,   // AS3 loc.itemsTip; `@items` is not imported yet (see the adapter)
                actId: LootRuntime.LandActId,
                landRnd: LootRuntime.LandRnd,
                hasProb: room != null && !string.IsNullOrEmpty(room.probId),
                lacksWeapon: weaponId => WeaponLacks(player, weaponId));

            float centreY = transform.position.y + (_stats.Height * 0.5f);   // AS3 `Y - scY/2`

            // AS3 `Unit.dropLoot`'s FIRST statement вЂ” `if(inter) { inter.loot(); }`
            // (Unit.as:4452-4455), and inside `Interact.loot` the `<item>` children are looped before the
            // `cont` table is touched (Interact.as:1975-2000 then :2005-2010). So the placement's own items
            // come first, and the essence and gem rolls come last вЂ” that ordering is preserved here.
            //
            // This is the boss's `key_sewer`. `bossraider` at
            // `Assets/_PFE/Data/Resources/Rooms/rooms_nio/bossraider.asset:158-178` authors
            // `<item id="key_sewer" imp="1"/>`, and `imp` is what makes it drop-mode 2 rather than 1 вЂ”
            // which is what exempts a quest item from the per-run loot limit (LootGen.as:261).
            if (_placementItems != null && _placementItems.Count > 0)
            {
                LootRoller.RollPlacedItems(UnitLootRules.PlacedItems(_placementItems), ctx,
                                          nx: transform.position.x, ny: centreY);
            }

            // AS3's `Interact.loot` second half вЂ” `LootGen.lootDrop(вЂ¦, this.cont, вЂ¦)`
            // (Interact.as:2005-2010), which only runs for a `cont` the container actually carries.
            // Guarded here rather than above so the placed items drop first and regardless.
            if (!string.IsNullOrEmpty(key))
            {
                LootRoller.RollUnitDrop(key, ctx, transform.position.x, centreY);
            }

            IRngService rng = ctx.Rng;

            // AS3 :4456 вЂ” hero > 0 && opt.robot != true && isrnd(0.75).
            // IsMechanical is the port's `opt.robot` (UnitController.IsMechanical).
            if (UnitDeathDrop.ShouldDropEssence(_heroTier, IsMechanical, rng.NextFloat()))
            {
                LootRoller.RollPlacedItem(UnitDeathDrop.EssenceItemId, ctx, nx: transform.position.x, ny: centreY);
            }

            // AS3 :4460-4466 вЂ” pers.dropTre > 0 && xp > 0 && rnd < dropTre * xp / 4000.
            // `XpReward` for the same reason as the award above: the oracle's `this.xp` is the
            // multiplied one, so a starred enemy is both worth more and likelier to drop a gem.
            float dropTre = player != null && player.CharacterStats != null ? player.CharacterStats.dropTre : 0f;
            if (UnitDeathDrop.ShouldDropGem(dropTre, XpReward, rng.NextFloat()))
            {
                LootRoller.RollPlacedItem(UnitDeathDrop.RollGemId(rng.NextFloat()), ctx,
                                          nx: transform.position.x, ny: centreY);
            }

            // AS3 `UnitRaider.dropLoot` (:507-523) вЂ” the gun the corpse was holding, dropped
            // <b>after</b> `super.dropLoot()` returns, i.e. after the table, the essence and the gem.
            // A no-op for every family that does not override `dropLoot`, which is all of them except
            // the raider family and the two bosses that carry a gun: `UnitBossRaider` (which drops its
            // carbine/flamer unconditionally, `UnitBossRaider.as:199-227`) and `UnitBossAlicorn` (which
            // hides its weapon and does NOT drop it, `UnitBossAlicorn.as:166-172`). The other four
            // bosses hold no weapon at all.
            //
            // Rolled into `ctx` rather than spawned here so the dropped weapon goes through the same
            // item-construction rules as every other drop вЂ” the `kol = 0` condition band, the `^N`
            // variant split and the per-run `@limit` check are all the roller's, not a second copy's.
            DropWieldedWeapon(ctx, centreY);

            // Scoped separately from the roll above: `SpillDrops` is where the rolled ids become world
            // objects, and a corpse's first-ever pickup is the one part of a drop that has a first-use
            // cost of its own (GameObject + collider + SpriteRenderer + sorting layer, all per item).
            // Splitting roll from spill is what tells the next firefight run which half a 20 ms
            // `unit.dropLoot` actually was.
            using (PfeProfiler.Region("unit.spillDrops",
                "sim: turn the rolled ids into world pickups (per-item GameObject, collider, renderer)"))
            {
                SpillDrops(ctx, player, centreY);
            }

            // AS3 `Unit.die()`'s last loot statement вЂ” `if(this.opt && this.opt.hbonus)
            // loc.createHealBonus(X, Y - scY/2);` (`Unit.as:4404-4407`), after `dropLoot`, the XP award
            // and the prob check. `bonusHeal` is the player's stat, and `createHealBonus` returns at
            // once when it is zero (`Location.as:3043-3046`) вЂ” both halves are in
            // `UnitDeathDrop.ShouldDropHealBonus`.
            float healBonus = player != null && player.CharacterStats != null
                ? player.CharacterStats.bonusHeal
                : 0f;

            if (UnitDeathDrop.ShouldDropHealBonus(_stats.hasHeroBonus, healBonus))
            {
                Vector2 centrePixels = new Vector2(
                    transform.position.x * TileQueryConstants.UnitToPixel,
                    centreY * TileQueryConstants.UnitToPixel);

                TrySpawnHealBonus(centrePixels, healBonus);
            }
        }

        /// <summary>
        /// Raised when a corpse must leave AS3's heal bonus вЂ” <c>Location.createHealBonus</c>
        /// (<c>Location.as:3041-3055</c>), reached from <c>Unit.die()</c> (<c>:4404-4407</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Handlers receive <c>(source, centrePixels, amount)</c>:</b> the corpse, the body
        /// centre in <b>world pixels</b> вЂ” AS3's <c>(X, Y - scY/2)</c> вЂ” and
        /// <c>pers.bonusHeal * pers.bonusHealMult</c>'s port value, which is the player's
        /// <c>bonusHeal</c> because <c>bonusHealMult</c> is not imported (see
        /// <c>DifficultyRules</c>). The pickup's own lifetime is
        /// <see cref="UnitDeathDrop.HealBonusLifetimeTicks"/>.</para>
        ///
        /// <para><b>Why a seam rather than a pickup class.</b> The oracle's <c>Bonus</c> is a generic
        /// world object with a <c>visualHealBonus</c> sprite and a 300-tick life; the port has the sprite
        /// origin (<c>VisualSpriteOrigins</c>) but no <c>Bonus</c> type anywhere. Spawning something
        /// else вЂ” a medkit <see cref="PFE.Systems.Inventory.WorldItemPickup"/>, say вЂ” would invent a
        /// reward the oracle does not give. So the death path raises exactly what it knows (position and
        /// amount) and the presentation layer owns the object.</para>
        /// </remarks>
        public event System.Action<UnitController, Vector2, float> HealBonusDropRequested;

        /// <summary>
        /// The spawn half of <see cref="HealBonusDropRequested"/> вЂ” overridable so a room-level spawner
        /// can build the pickup, and virtual so a fixture can assert the call without one.
        /// </summary>
        /// <returns>Whether anything was asked for. <c>false</c> means no listener is attached, which is
        /// the honest state of a build with no bonus presenter.</returns>
        protected virtual bool TrySpawnHealBonus(Vector2 centreWorldPixels, float amount)
        {
            if (amount <= 0f) return false;

            System.Action<UnitController, Vector2, float> handler = HealBonusDropRequested;
            if (handler == null) return false;

            handler(this, centreWorldPixels, amount);
            return true;
        }

        /// <summary>
        /// AS3 <c>UnitRaider.dropLoot</c>'s second half (<c>UnitRaider.as:507-523</c>) вЂ” drop the weapon
        /// the corpse was holding, in 5вЂ“20 % condition, as its own <c>^N</c> variant when it had one.
        ///
        /// <para><b>Why a virtual hook and not an override of <see cref="DropLootOnDeath"/>.</b> The
        /// oracle puts this <i>inside</i> <c>dropLoot</c>, after <c>super.dropLoot()</c>, so it sits
        /// behind the same once-only guard (<c>!lootIsDrop</c>, <c>Unit.as:4381</c>) as the table roll:
        /// a second <c>die()</c> on a body that is already a corpse must not drop a second gun. An
        /// override of <see cref="DropLootOnDeath"/> would have to re-implement that guard, and
        /// <c>_lootDropped</c> is private. The hook therefore runs exactly where the oracle runs it and
        /// inherits the guard for free.</para>
        ///
        /// <para><b>Default: nothing.</b> Only the raider family overrides this. The base <c>Unit</c> has
        /// no <c>isDropArm</c> and its <c>dropLoot</c> never looks at <c>currentWeapon</c>.</para>
        /// </summary>
        protected virtual void DropWieldedWeapon(LootContext ctx, float centreY)
        {
        }

        /// <summary>
        /// AS3 <c>World.w.invent.weapons[id] == null || weapons[id].variant == 0</c> вЂ” the gate on the
        /// four <c>specweap</c> unique-weapon candidates (<c>LootGen.as:745-755</c>).
        ///
        /// <para><b>A missing player or inventory answers <c>false</c>, deliberately.</b> The branch
        /// <i>hands out</i> the weapon when this is true, so "cannot answer" must not read as "lacks it" вЂ”
        /// that would drop <c>lsword^1</c>, <c>antidrak^1</c>, <c>quick^1</c> and <c>mlau^1</c> into the
        /// world on every corpse. <c>false</c> means "assume the player has it", which withholds a unique
        /// weapon rather than duplicating one. Named as an assumption rather than hidden behind a constant
        /// in the adapter. Same helper shape as <c>ContainerPropPresenter.WeaponLacks</c>.</para>
        /// </summary>
        private static bool WeaponLacks(PFE.Entities.Player.PlayerController player, string weaponId)
        {
            if (player == null || string.IsNullOrEmpty(weaponId)) return false;

            PlayerInventory inventory = player.GetComponent<PlayerInventory>();
            GameInventory gameInventory = inventory != null ? inventory.Inventory : null;
            if (gameInventory == null) return false;

            GameWeaponInstance weapon = gameInventory.GetWeapon(weaponId);
            return weapon == null || weapon.Variant == 0;
        }

        /// <summary>
        /// Put the rolled items into the world around the corpse вЂ” the port's stand-in for AS3's
        /// <c>Loot</c> props falling out (<c>LootGen.as:287-294</c>).
        ///
        /// <para><b>Walk-over collection, like the oracle.</b> AS3's <c>LootGen</c> call site omits the
        /// <c>nauto</c> argument, so the constructor default <c>true</c> applies (<c>Loot.as:33,238</c>) вЂ”
        /// a kill's loot is magnetic, unlike a player's own drop. <c>autoCollect: true</c> reproduces
        /// that.</para>
        ///
        /// <para>An id that resolves to no definition <b>in the table its tip names</b> is <b>named in a
        /// warning</b>, never dropped silently вЂ” a silent skip would read as "the table is thinner than it
        /// is".</para>
        /// </summary>
        private void SpillDrops(LootContext ctx, PFE.Entities.Player.PlayerController player, float centreY)
        {
            PlayerInventory inventory = player != null ? player.GetComponent<PlayerInventory>() : null;
            if (inventory == null)
            {
                if (ctx.Results.Count > 0)
                {
                    Debug.LogWarning($"[{GetType().Name}] '{ctx.TableKey}' rolled {ctx.Results.Count} " +
                                     "item(s) but there is no PlayerInventory to resolve them, so nothing " +
                                     "was spawned.");
                }
                return;
            }

            IRngService rng = ctx.Rng;
            int spawned = 0;

            for (int i = 0; i < ctx.Results.Count; i++)
            {
                LootRoll roll = ctx.Results[i];

                // A weapon roll's id lives in ContentType.Weapon, not ContentType.Item, so the item
                // resolver answers null for it вЂ” permanently, for every weapon. A kill's weapon drop used
                // to be lost here with a warning; asking the table the tip names is the fix.
                if (LootTips.IsWeaponTip(roll.Tip))
                {
                    WeaponDefinition weapon = inventory.ResolveWeapon(roll.ItemId);
                    if (weapon == null)
                    {
                        Debug.LogWarning($"[{GetType().Name}] '{ctx.TableKey}' rolled '{roll.ItemId}' (tip '" +
                                         roll.Tip + "') but no WeaponDefinition resolves it вЂ” it was not " +
                                         "spawned. The tip names the weapon table, so this id is absent " +
                                         "from ContentType.Weapon rather than from the item table.");
                        continue;
                    }

                    // One instance, never a stack: a weapon carries its own condition, magazine and
                    // respect state, and AS3 forces weapons to kol 1 (Item.as:176-178).
                    //
                    // `Variant` and `Condition` are carried, not dropped. Until this, both were computed
                    // by the roller and thrown away here, so a rolled `lsword^1` spawned as a base
                    // `lsword` and every dropped weapon arrived pristine вЂ” while AS3 hands
                    // `Invent.take` an item whose `sost` is 0.05..0.20 for a `kol = 0` roll
                    // (Item.as:185-188) and whose `variant` is the `^N` tier. `HpMultiplier` is AS3's
                    // `multHP` (0.4 for a broken container), which `take` multiplies into the same
                    // product: `hp = round(char[v].@maxhp * sost * multHP)` (Invent.as:1068-1075).
                    Vector3 weaponWhere = DropScatter(rng, centreY);
                    if (WorldItemPickup.Spawn(weapon, 1, weaponWhere, autoCollect: true,
                                              variant: roll.Variant,
                                              condition: roll.Condition * roll.HpMultiplier,
                                              jump: true, room: Room,
                                              fallSoundId: FallSoundFor(roll.Tip, roll.ItemId, isWeapon: true),
                                              soundService: LootDropSoundService) != null)
                    {
                        spawned++;
                    }

                    continue;
                }

                ItemDefinition definition = inventory.ResolveItem(roll.ItemId);
                if (definition == null)
                {
                    Debug.LogWarning($"[{GetType().Name}] '{ctx.TableKey}' rolled '{roll.ItemId}' (tip '" +
                                     roll.Tip + "') but no ItemDefinition resolves it вЂ” it was not spawned.");
                    continue;
                }

                Vector3 where = DropScatter(rng, centreY);

                // `jump: true` вЂ” AS3 `LootGen.newLoot` builds every corpse drop as
                // `new Loot(loc, item, nx, ny, true)` (LootGen.as:293), so a kill's loot is lobbed and
                // falls rather than appearing already at rest.
                if (WorldItemPickup.Spawn(definition, roll.Quantity, where, autoCollect: true,
                                          jump: true, room: Room,
                                          fallSoundId: FallSoundFor(roll.Tip, roll.ItemId, isWeapon: false),
                                          soundService: LootDropSoundService) != null)
                {
                    spawned++;
                }
            }

            for (int i = 0; i < ctx.UnmatchedKeys.Count; i++)
            {
                Debug.LogWarning($"[{GetType().Name}] drop key '{ctx.UnmatchedKeys[i]}' matched no loot " +
                                 "table вЂ” nothing was rolled. (AS3 is silent here; see Q1.)");
            }

            if (spawned == 0 && ctx.Results.Count == 0)
            {
                // Same gate as the death line above, and for the same reason: this fires on every
                // corpse whose table came up empty, which in a low-tier room is most of them. It is a
                // trace of the oracle's own `dropLoot` returning false, not something to ship loudly.
                if (DebugOverlays.Settings != null && DebugOverlays.Settings.LogUnitDeaths)
                {
                    Debug.Log($"[{GetType().Name}] '{ctx.TableKey}' yielded nothing (AS3's dropLoot returned false).");
                }
            }
        }

        /// <summary>
        /// A small deterministic scatter around the corpse, reusing the loot stream so a seeded test can
        /// predict it вЂ” the port's stand-in for AS3's fall and bounce.
        ///
        /// <para><b>Extracted so the two content types consume the RNG in the same order.</b> Both
        /// <c>NextFloat</c> calls happen here and nowhere else, so a weapon branch and an item branch
        /// scatter identically. Two hand-copied versions of this expression is precisely how a seeded
        /// sequence drifts the first time someone edits one of them.</para>
        /// </summary>
        private Vector3 DropScatter(IRngService rng, float centreY)
        {
            return new Vector3(
                transform.position.x + (rng.NextFloat() * 2f - 1f) * DropScatterRadius,
                centreY + (rng.NextFloat() * 2f - 1f) * DropScatterRadius,
                transform.position.z);
        }

        /// <summary>Half-extent of the eject scatter, in world units. Still used by a corpse drop,
        /// because AS3's <c>lootDrop</c> hands every item the unit's own point and lets the <b>throw</b>
        /// spread them вЂ” the port keeps a small offset on top so a multi-item spill does not start every
        /// arc from the same pixel. The falling itself is <c>LootFallRules</c>.</summary>
        private const float DropScatterRadius = 0.3f;

        /// <summary>
        /// The landing sample for one spilled item вЂ” AS3 <c>Loot.sndFall</c>, resolved by
        /// <see cref="LootFallRules.ResolveFallSoundId(ILootItemCatalog, bool, string, string)"/>. One
        /// shared rule for all three drop sites, because the ladder is tip-routed and a weapon must be
        /// read off <c>&lt;snd fall&gt;</c> rather than the row's own <c>@fall</c>.
        /// </summary>
        private static string FallSoundFor(string tip, string itemId, bool isWeapon)
            => LootFallRules.ResolveFallSoundId(LootRuntime.Catalog, isWeapon, tip, itemId);
    }
}
