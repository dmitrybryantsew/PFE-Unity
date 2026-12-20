using UnityEngine;
using VContainer;
using MessagePipe;
using PFE.Character;
using PFE.Core;
using PFE.Core.Endgame;
using PFE.Core.Input;
using PFE.Core.Messages;
using PFE.Entities.Units;
using PFE.Systems.Combat;
using PFE.Systems.Effects;
using PFE.Systems.Interaction;
using PFE.Systems.Inventory;
using PFE.Systems.Audio;
using PFE.Systems.Campaign;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Magic;
using PFE.Systems.Physics;
using PFE.Systems.RPG;
using PFE.Systems.Weapons;
namespace PFE.Entities.Player
{
    /// <summary>
    /// Player controller for LittlePip (the protagonist).
    /// Replaces UnitPlayer.as from ActionScript (5,017 lines condensed to ~200 lines).
    ///
    /// Key features:
    /// - WASD movement with acceleration
    /// - Jump with adjustable force
    /// - Dash/double-tap detection (TODO)
    /// - Weapon aiming and firing
    /// - Uses VContainer for dependency injection
    /// - Uses InputReader for decoupled input handling
    /// </summary>
    public class PlayerController : UnitController, IDamageContextSink
    {
        /// <summary>
        /// The player's step-up allowance — AS3 <c>UnitPlayer.as:2530-2569</c>, which is <b>not</b> the
        /// generic unit's 10/4.
        ///
        /// <para>The oracle sets <c>porog = 0</c> at rest and <c>porog = 20</c> inside the two walk
        /// branches (<c>:2550</c>, <c>:2569</c>), and <c>porog_jump = 10</c> while running or holding
        /// Up (<c>:2533</c>). The asymmetry is the point: a <i>stationary</i> player is stopped by any
        /// ledge, and a <i>walking</i> one climbs half a tile — 20 px, i.e. two <c>zForm</c> levels.</para>
        ///
        /// <para><b>Walking is read from <see cref="_velocity"/>, not from a key.</b> AS3's branch is
        /// "a walk key is held"; the only observable difference is a player who holds a key against a
        /// wall, whose velocity is zero — and in that state there is nothing to step onto anyway,
        /// because the step is evaluated while moving into the obstacle.</para>
        /// </summary>
        protected override float StepUpAllowancePixels =>
            _isGrounded
                ? (Mathf.Abs(_velocity.x) > 0.01f
                    ? TileQueryConstants.PlayerPorogWalk
                    : TileQueryConstants.PlayerPorogGrounded)
                : TileQueryConstants.PlayerPorogJump;

        /// <summary>
        /// AS3 <c>UnitPlayer.as:466</c> — <c>neujazMax = this.pers.neujazMax</c> — which is the
        /// difficulty-scaled <see cref="PFE.Entities.Units.ContactInvulnerabilityMath.PlayerMaxTicks"/>:
        /// 30 by default, 20 at difficulty 3 and 15 at difficulty 4.
        /// </summary>
        protected override int ContactInvulnerabilityMaxTicks =>
            PFE.Entities.Units.ContactInvulnerabilityMath.PlayerMaxTicks(GlobalDifficulty.Value);

        [Header("Player Specifics")]
        [SerializeField]
        [Tooltip("Should the player always face the mouse cursor?")]
        [LocalOnly(Note = "Config toggle; never replicated")]
        private bool _mouseAiming = true;

        [SerializeField]
        [Tooltip("Maximum time between directional taps for dash/drop-through detection.")]
        [LocalOnly(Note = "Config tuning; never replicated")]
        private float _doubleTapWindowSeconds = 0.25f;
        [LocalOnly(Note = "Wiring reference; legacy fallback motor, never replicated")]
        private TilePhysicsController _tilePhysics;
        [LocalOnly(Note = "Wiring reference; primary motor, never replicated")]
        private PlayerLocomotionController _locomotion;

        /// <summary>
        /// Runs the hold-to-act gesture for world objects. Optional — a player prefab without one keeps
        /// the immediate-press behaviour for every target, since every use below is null-guarded.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; hold-to-act gesture runner, never replicated")]
        private PlayerActionInteractor _actionInteractor;

        // The interact press frame-dedup moved to PlayerCommandExecutor (thread F): it is acting-side
        // state and lives beside the code that acts on the press.

        /// <summary>
        /// AS3 <c>UnitPlayer.ggControl</c> (<c>UnitPlayer.as:65</c>) — the cutscene input lock, set false
        /// by <c>controlOff()</c> (<c>:2037-2050</c>) and true by <c>controlOn()</c> (<c>:2053-2066</c>),
        /// both reached from the script commands <c>control off</c> / <c>control on</c>
        /// (<c>Script.as:239-246</c>).
        ///
        /// <para><b>Defaults to true, and that default is the whole safety property.</b> The lock is
        /// released by a <i>separate</i> authored command, so a session that never runs a script must be
        /// fully playable; and if a script's release is missed the failure is "the player cannot move",
        /// which is far worse than "the player could move during a cutscene". Both are why this is a
        /// plain bool on the controller rather than a counter of outstanding locks.</para>
        ///
        /// <para><b>What it does NOT reproduce.</b> The Oracle's <c>controlOff</c> also clears the
        /// controller, drops the telekinesis target, clears the action target, makes the player
        /// invulnerable, zeroes the walk counter and hides the weapon
        /// (<c>UnitPlayer.as:2037-2050</c>). The port gates movement, jump, dash and interact, which is
        /// what the player can observe; the rest is reported by
        /// <c>ScriptPresentationHost.ReportUnconsumed</c>'s siblings rather than guessed at here.</para>
        /// </summary>
        [Authoritative(Note = "AS3 ggControl cutscene lock; host-owned Sim truth (F-02)")]
        public bool ScriptControlEnabled
        {
            get => _scriptControlEnabled;
            set
            {
                // AS3 `controlOff()` (`UnitPlayer.as:2037-2051`) drops the held telekinetic target.
                if (_scriptControlEnabled && !value)
                {
                    _telekinesis?.Drop("controlOff");
                }
                _scriptControlEnabled = value;
            }
        }

        private bool _scriptControlEnabled = true;

        /// <summary>
        /// Set while a modal HUD message is on screen — the port's <c>guiPause</c> (<c>GUI.as:120</c>),
        /// which <c>impMess</c> raises so the player cannot walk or act while reading a tutorial popup
        /// (<c>GUI.as:1931</c>, and the per-frame re-assertion at <c>:2069-2076</c>).
        ///
        /// <para><b>Why this is a second flag rather than another write to
        /// <see cref="ScriptControlEnabled"/>.</b> <c>PlayerScriptControlLock</c> is a reconciler: it
        /// re-applies its remembered value on every frame where the controller disagrees
        /// (<c>PlayerScriptControlLock.Update</c>). A modal that wrote <c>ScriptControlEnabled = false</c>
        /// directly would therefore be undone on whichever frames that reconciler ran afterwards, and
        /// would also have to guess what to restore on dismissal — restoring <c>true</c> would release a
        /// cutscene's <c>control off</c> that the popup never took. Two independent flags ORed at the
        /// point of use cannot fight and need no restoration.</para>
        /// </summary>
        [Authoritative(Note = "Modal-HUD input block (guiPause); host-owned Sim truth (F-02)")]
        public bool ModalInputBlocked { get; set; }

        /// <summary>
        /// Whether player input is currently honoured at all — the cutscene lock <b>and</b> the modal
        /// block. Every input gate reads this rather than <see cref="ScriptControlEnabled"/> directly,
        /// so a new blocker cannot be added to one gate and forgotten in another.
        /// </summary>
        public bool ControlActive => ScriptControlEnabled && !ModalInputBlocked;

        /// <summary>
        /// Whether the world is frozen by an interface, published for the same reason
        /// <see cref="ControlActive"/> is: it is the <b>other</b> gate that zeroes the move vector
        /// (<c>LocalPlayerInputSampler.SampleFrame</c> ANDs it with the control lock), and a caller
        /// that can only see one of the two cannot tell "the player may not move" from "the player
        /// may move but the world is stopped".
        /// </summary>
        public bool WorldPaused => IsWorldPaused;

        /// <summary>
        /// True once the fixed-step simulation owns this body — i.e. after
        /// <see cref="AttachSimulation"/>. Before that there is no motor store to write into and no
        /// drive registered, so a body that receives input still cannot walk.
        ///
        /// <para><b>Why this is public.</b> The map spawns the player into the room ~11 s after boot
        /// (<c>map.spawnPlayer</c>), and every walk measured before that point reads as "input never
        /// arrived" when the truth is "there is no body to move yet". A harness needs to be able to
        /// ask which of the two it is looking at.</para>
        /// </summary>
        public bool SimulationAttached => SimDriven;

        // Dependencies (injected via VContainer)
        [LocalOnly(Note = "Wiring reference; injected input service, never replicated")]
        private InputReader _input;

        /// <summary>
        /// The input service, for the systems that need to read the mode's own keys.
        ///
        /// <para><b>Not named <c>Input</c>.</b> A member called <c>Input</c> shadows
        /// <c>UnityEngine.Input</c> inside this class, and every <c>Input.GetKey</c> below silently
        /// becomes a member lookup on <see cref="InputReader"/>. That is a compile error here, but it
        /// would be a silent rebind in a file that only used <c>Input.mousePosition</c>.</para>
        /// </summary>
        public InputReader InputService => _input;

        /// <summary>
        /// The interface pause gate — the port of <c>World.allStat</c>. Held by S.A.T.S. and the
        /// PipBuck while either is open.
        ///
        /// <para><b>Why the player reads it.</b> The gate freezes the room by skipping non-view
        /// tickables, but the player's own input handling runs in <c>Update</c>, which no bucket
        /// governs. Without this check the player walks and aims with the PipBuck open — the defect
        /// <c>10_SATS_TACTICAL_MODE.md</c> §5 lists as a prerequisite, and with S.A.T.S. open the
        /// queue would fire during the frozen frame it exists to plan.</para>
        /// </summary>
        [LocalOnly(Note = "Wiring reference; the shared pause gate, never replicated")]
        private PFE.Core.InterfacePauseGate _pauseGate;

        /// <summary>S.A.T.S. — the queue's aim override, and the plan's invalidation triggers.</summary>
        [LocalOnly(Note = "Wiring reference; the interface mode, never replicated")]
        private PFE.Systems.Combat.Sats.SatsController _sats;

        /// <summary>True while an interface (PipBuck or S.A.T.S.) has the world frozen.</summary>
        private bool IsWorldPaused => _pauseGate != null && _pauseGate.IsWorldPaused;

        /// <summary>
        /// One of the §3.11 cancel triggers — every call site names which of the seventeen it is, so
        /// <c>grep SatsInvalidationReason</c> enumerates the ledger instead of a reader having to
        /// trust a comment. Null-safe: a scene without the S.A.T.S. bootstrapper is legitimate.
        /// </summary>
        private void InvalidateSats(PFE.Systems.Combat.Sats.SatsInvalidationReason reason)
            => _sats?.Invalidate(reason);

        /// <summary>The room the S.A.T.S. ledger last saw — <c>null</c> until the first observation.</summary>
        [LocalOnly(Note = "S.A.T.S. room-transition observation cache; local interface state, derived on each peer and never replicated")]
        private PFE.Systems.Map.RoomInstance _satsObservedRoom;

        /// <summary>
        /// §3.11 row 11 — the plan dies when the player leaves the location
        /// (<c>UnitPlayer.as:602-605</c>, inside <c>outLoc</c>).
        ///
        /// <para><b>Why a poll rather than a call in <c>outLoc</c>.</b> The port has no <c>outLoc</c>:
        /// the Oracle's one method is split across <c>DoorTrigger</c>,
        /// <c>RoomTransitionManager</c>, <c>TerminalActions</c> and <c>ExitAction</c>, and none of those
        /// components participates in the container, so none of them can be handed the controller.
        /// Watching <c>landMap.currentRoom</c> from the player — which <i>is</i> injected — covers every
        /// one of those paths plus any a script invents, and cannot be forgotten by a future exit
        /// handler.</para>
        ///
        /// <para>The first observation is not a transition: it establishes the baseline, or a plan
        /// queued before the land map finished loading would be cancelled by startup.</para>
        /// </summary>
        private void PollSatsLocationExit()
        {
            PFE.Systems.Map.RoomInstance room = CurrentRoom;
            if (ReferenceEquals(room, _satsObservedRoom)) return;

            bool hadBaseline = _satsObservedRoom != null;
            _satsObservedRoom = room;

            if (hadBaseline)
            {
                InvalidateSats(PFE.Systems.Combat.Sats.SatsInvalidationReason.LocationExit);
            }
        }

        /// <summary>
        /// The interface gate and S.A.T.S., as a <b>second</b> injection method.
        ///
        /// <para><b>Why not two more parameters on <see cref="Construct"/>.</b> <c>PlayerRigBuilder</c>
        /// calls <c>PlayerWeaponLoadout.Construct</c> positionally, and <c>Construct</c> is the seam a
        /// hand-built rig uses; inserting parameters in the middle of it silently re-binds every
        /// argument after the insertion point. A separate <c>[Inject]</c> method leaves that seam
        /// exactly as it was and still gets the container's instances.</para>
        /// </summary>
        [Inject]
        public void InjectInterfaces(PFE.Core.InterfacePauseGate pauseGate,
                                     PFE.Systems.Combat.Sats.SatsController sats)
        {
            _pauseGate = pauseGate;
            _sats = sats;
        }
        [LocalOnly(Note = "Wiring reference; injected debug settings asset, never replicated")]
        private PFE.Core.PfeDebugSettings _debugSettings;

        /// <summary>
        /// The player's weapon, and the only weapon path there is.
        ///
        /// <para>The component exists from <c>Awake</c>, but the loadout does not create its
        /// <c>IWeaponController</c> until its own <c>Start()</c> — and Unity does not order
        /// <c>Start</c> between components. So every call below goes through the loadout's
        /// null-guarded forwarding methods rather than reaching for the controller directly.</para>
        ///
        /// <para>The legacy <c>WeaponLogic</c> / <c>WeaponView</c> / <c>IWeaponFactory</c> branch was
        /// retired in Phase 2.2. It had been unreachable since the Player prefab gained a
        /// <c>PlayerWeaponLoadout</c>, but it kept a second, half-wired weapon system alive.</para>
        /// </summary>
        [LocalOnly(Note = "Wiring reference; weapon loadout, never replicated")]
        private PlayerWeaponLoadout _loadout;
        [LocalOnly(Note = "Wiring reference; telekinesis component, never replicated")]
        private PlayerTelekinesisController _telekinesis;

        /// <summary>
        /// Runs AS3's mana block (<c>UnitPlayer.as:1302-1361</c>) once per sim tick. Created here
        /// because the player is motor-driven, so <see cref="PFE.Entities.Units.UnitController.SimTick"/>
        /// returns early for it and there is no other per-tick hook. See
        /// <see cref="PlayerManaTicker"/> for why it is a separate component.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; sim-tick component, never replicated")]
        private PlayerManaTicker _manaTicker;

        /// <summary>
        /// Runs the equipped armour's active ability — AS3's <c>keyArmor</c> press
        /// (<c>UnitPlayer.as:2450-2454</c>), <c>armorAbil()</c> (<c>:3873-3896</c>) and the pool block
        /// at <c>:1423-1445</c>. Created here for the same reason as <see cref="PlayerManaTicker"/>:
        /// the player is motor-driven, so <c>UnitController.SimTick</c> returns early for it and a
        /// separate <see cref="ISimTickable"/> is the only per-tick hook.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; sim-tick component, never replicated")]
        private PlayerArmourAbilityTicker _armourAbilityTicker;

        /// <summary>
        /// AS3's lurk (take-cover) verb — <c>lurk()</c>/<c>unlurk()</c>
        /// (<c>UnitPlayer.as:2992-3055</c>), the tap-Up trigger (<c>:2892-2917</c>) and the per-tick
        /// drive/exit (<c>:1030-1056</c>). Created here for the same reason as
        /// <see cref="PlayerManaTicker"/>; see <see cref="PlayerLurkController"/>.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; sim-tick component, never replicated")]
        private PlayerLurkController _lurk;

        /// <summary>
        /// Runs AS3's radiation block (<c>UnitPlayer.as:898-960</c>) once per sim tick and owns the
        /// player's exposure state. Created here for the same reason as <see cref="PlayerManaTicker"/>:
        /// the player is motor-driven, so <c>UnitController.SimTick</c> returns early for it and a
        /// separate <see cref="ISimTickable"/> is the only per-tick hook.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; sim-tick component, never replicated")]
        private PlayerRadiationTicker _radiationTicker;

        /// <summary>
        /// Runs AS3's regen block (<c>UnitPlayer.as:963-967</c>) once per sim tick — the regeneration
        /// implant's passive healing. Created and registered right after the radiation block, because
        /// AS3 has them adjacent inside one <c>actions()</c> and the radiation ceiling must be current
        /// before regen reads it.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; sim-tick component, never replicated")]
        private PlayerHealthRegenTicker _regenTicker;

        /// <summary>
        /// Runs AS3's air-supply block (<c>UnitPlayer.as:1362-1389</c>) once per sim tick — the lung
        /// drains under <c>isPlav</c>, drowns at zero, refills in the open air. Created here for the
        /// same reason as <see cref="PlayerManaTicker"/>: the player is motor-driven, so a separate
        /// <see cref="ISimTickable"/> is the only per-tick hook. It is what reads
        /// <c>CharacterStats.h2oPlav</c>, i.e. what makes <c>potion_swim</c> do anything.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; sim-tick component, never replicated")]
        private PlayerBreathTicker _breathTicker;

        /// <summary>
        /// The co-op bleedout's per-tick hook. Created in <c>Awake</c> like the other vitals tickers —
        /// the player is motor-driven, so <see cref="ISimTickable"/> is the only per-tick hook it has.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; sim-tick component, never replicated")]
        private PlayerCoopDeathTicker _coopDeathTicker;

        /// <summary>The revive verb on this body. Created with the ticker; see
        /// <see cref="ReviveInteractable"/> for why it hangs off the downed body.</summary>
        [LocalOnly(Note = "Wiring reference; interact component, never replicated")]
        private ReviveInteractable _reviveInteractable;

        /// <summary>
        /// The player's live radiation state — <c>gg.rad</c> and the accumulators around it. Read by the
        /// PipBuck pages and by RadAway; written by <see cref="PlayerRadiationTicker"/> and by any
        /// emitter that pushes exposure (the glowing ghoul's aura). Null only before <c>Awake</c>.
        /// </summary>
        public PlayerRadiationState Radiation => _radiationTicker != null ? _radiationTicker.State : null;

        /// <summary>
        /// The room the player is standing in — <c>gg.loc</c>. Follows the land map rather than caching
        /// a room, because a door within the same land never re-enters <c>MapBridge.SpawnPlayer</c>.
        /// </summary>
        public PFE.Systems.Map.RoomInstance CurrentRoom =>
            _pendingLandMap != null ? _pendingLandMap.currentRoom : null;

        /// <summary>
        /// Walk-over loot collection — AS3 <c>Loot.take()</c>'s automatic half, gated on the player's
        /// <c>isTake</c> window. Created here for the same reason as <see cref="PlayerManaTicker"/>: the
        /// player is motor-driven, so <c>UnitController.SimTick</c> returns early for it and a separate
        /// <see cref="ISimTickable"/> is the only per-tick hook. See <see cref="PlayerAutoPickup"/>.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; sim-tick component, never replicated")]
        private PlayerAutoPickup _autoPickup;

        /// <summary>
        /// The player's spell caster — the port of AS3 <c>UnitPlayer</c>'s spell half. Created here for
        /// the same reason as <see cref="PlayerManaTicker"/>: the player is motor-driven, so
        /// <c>UnitController.SimTick</c> returns early for it and a separate <c>ISimTickable</c> is the
        /// only way to get a per-tick hook. See <see cref="PlayerSpellCaster"/>.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; spell caster, never replicated")]
        private PlayerSpellCaster _spellCaster;

        /// <summary>
        /// The companion manager — AS3 <c>gg.callPet</c>/<c>gg.currentPet</c>/<c>gg.noPet</c>
        /// (<c>UnitPlayer.as:3899-3970</c>). Created in <c>Awake</c> and registered on the sim loop by
        /// <see cref="AttachSimulation"/>, for the same reason as <see cref="PlayerManaTicker"/>: the
        /// player is motor-driven, so a separate <see cref="ISimTickable"/> is the only per-tick hook.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; companion manager, never replicated")]
        private PFE.Entities.Pets.PetCompanion _petCompanion;

        /// <summary>
        /// The Alicorn Armor — AS3 <c>gg.alicornOn()/alicornOff()</c> (<c>UnitPlayer.as:3964-4002</c>).
        /// Created last in <c>Awake</c> because its sequence touches every other player component.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; alicorn armour sequence, never replicated")]
        private PlayerAlicornArmor _alicornArmor;

        /// <summary>
        /// The player's inventory. Created in <c>Awake</c> like the caster, and wired from both
        /// <c>Construct</c> and <c>Awake</c> — see <see cref="WireInventoryIfReady"/>. Per-player by
        /// construction, which is what a second co-op player needs.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; inventory component, never replicated")]
        private PlayerInventory _inventoryComponent;

        /// <summary>
        /// The session's registries, held until attach — thread E. Injection is not ordered against
        /// Awake (the file's standing warning), so both sides call <see cref="AttachPendingRegistriesIfReady"/>.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; view registries, never replicated")]
        private UnitViewRegistry _pendingViewRegistry;

        [LocalOnly(Note = "Wiring reference; view registries, never replicated")]
        private EliteEnemyRegistry _pendingEliteRegistry;

        /// <summary>
        /// Joins the session's view registries from whichever of <c>Construct</c>/<c>Awake</c> ran
        /// second — the same two-sided wire as <see cref="WireInventoryIfReady"/>. Until this runs the
        /// player's OnEnable could not register anything (no instance yet), and the attach itself is
        /// retroactive, so either order ends with the player in the projector's unit list.
        /// </summary>
        private void AttachPendingRegistriesIfReady()
        {
            if (_pendingViewRegistry == null && _pendingEliteRegistry == null) return;
            AttachViewRegistries(_pendingViewRegistry, _pendingEliteRegistry);
        }

        /// <summary>
        /// The land's first-acquisition item scripts — AS3 <c>Land.itemScripts</c> +
        /// <c>Invent.takeScript</c> (<c>Land.as:141-149</c>, <c>Invent.as:1554-1560</c>). Created in
        /// <c>Awake</c> alongside the inventory, because it subscribes to the inventory's
        /// <c>OnItemAdded</c>/<c>OnWeaponAdded</c> and must therefore be built after it exists.
        ///
        /// <para>Without this, taking the Cogwheel opened no quest: <c>collectHS</c> is granted from
        /// exactly one place in the game, and that place is a <c>&lt;scr eve='take' item='col1'&gt;</c>
        /// block (<c>GameData.as:44-46</c>).</para>
        /// </summary>
        [LocalOnly(Note = "Wiring reference; take-event scripts, never replicated")]
        private PFE.Systems.Map.Scripting.LandItemScriptRunner _itemTakeScripts;

        // The three spell input subscribers, held between Construct and Awake because Unity does not
        // order the two. Same reason and same shape as _pendingEffectResolver above.
        [LocalOnly(Note = "Wiring reference; DI-held pre-Awake, never replicated")]
        private ISubscriber<SpellCastMessage> _pendingSpellCastSubscriber;
        [LocalOnly(Note = "Wiring reference; DI-held pre-Awake, never replicated")]
        private ISubscriber<SpellHotkeyMessage> _pendingSpellHotkeySubscriber;
        [LocalOnly(Note = "Wiring reference; DI-held pre-Awake, never replicated")]
        private PFE.Systems.Map.LandMap _pendingLandMap;
        [LocalOnly(Note = "Wiring reference; DI-held pre-Awake, never replicated")]
        private PFE.Systems.Audio.ISoundService _pendingSoundService;
        [LocalOnly(Note = "Wiring reference; DI-held pre-Awake, never replicated")]
        private PFE.Data.ContentRegistry _pendingRegistry;

        /// <summary>
        /// The campaign singleton held between Construct and Awake — thread E. Feeds the inventory's
        /// first-take script lookup and the take-script runner; both tolerate null and fall back to
        /// <c>CampaignManager.Current</c>, the tracked static that serves containerless rigs.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; DI-held pre-Awake, never replicated")]
        private PFE.Systems.Campaign.CampaignManager _pendingCampaign;

        /// <summary>
        /// The script system the take-script runner registers with — thread E. Same held-between-
        /// Construct-and-Awake wiring as the campaign; the runner falls back to
        /// <c>ScriptSystem.Current</c> when this is null.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; DI-held pre-Awake, never replicated")]
        private PFE.Systems.Map.Scripting.ScriptSystem _pendingScriptSystem;

        // The MessagePipe subscription bag moved into LocalPlayerInputSampler with the subscriptions
        // it disposes (thread F).

        [LocalOnly(Note = "View reference; cached camera, never replicated")]
        private Camera _mainCamera;
        [Authoritative(Note = "Locomotion run state mirror; host-owned Sim truth (F-02)")]
        private bool _isRunning;

        /// <summary>AS3 <c>isrnd(0.1)</c> (<c>UnitPlayer.as:1509</c>) — the per-tick <c>autoAttack</c> flip chance.</summary>
        private const float AutoAttackFlipChance = 0.1f;

        /// <summary>AS3 <c>isrnd(0.05)</c> (<c>UnitPlayer.as:1170</c>) — the forced-aim scatter chance per tick.</summary>
        private const float ForcedAimScatterChance = 0.05f;

        /// <summary>
        /// The aim point the <c>vote</c> effect is holding, in world units. It survives between ticks
        /// on purpose: AS3's forced-aim arm only reassigns <c>celX</c>/<c>celY</c> on the 5 % roll, so
        /// the aim freezes wherever it last was.
        /// </summary>
        [Authoritative(Note = "vote-effect held aim point (AS3 celX/celY); host-owned Sim truth (F-02)")]
        private Vector3 _forcedAimTarget;

        /// <summary>Whether <see cref="_forcedAimTarget"/> has been seeded since the effect started.</summary>
        [Authoritative(Note = "Forced-aim seed flag; host-owned Sim truth (F-02)")]
        private bool _forcedAimValid;

        /// <summary>
        /// Whether the <c>vote</c> effect is currently holding the trigger for the player. Edge
        /// tracking only: the loadout is told on the transition, not every tick, because
        /// <c>BeginAttack</c>/<c>EndAttack</c> latch a held flag rather than firing once.
        /// </summary>
        [Authoritative(Note = "vote-effect trigger-hold latch; host-owned Sim truth (F-02)")]
        private bool _forcedAttackActive;
        [ClientPredicted(Note = "Sampled aim angle fed into PlayerCommand; predicted (F-03)")]
        private float _aimAngle;

        // F-03 / Phase 2.1: the local player's intent as a tick-stamped command stream now lives in
        // LocalPlayerInputSampler (thread F) — the tape, the sequence counter, the double-tap state
        // and every input subscription moved there. The tape is a Producer, not a read-back cache:
        // Update() samples input per render frame while SimLoop ticks at 30 Hz, and PlayerCommandTape
        // folds the frames of one tick into ONE entry; the local consumer executes the fresh frame
        // (see Update below), never a tape lookup.
        [LocalOnly(Note = "Wiring reference; input→intent half, never replicated")]
        private LocalPlayerInputSampler _inputSampler;

        [LocalOnly(Note = "Wiring reference; intent→subsystem half, never replicated")]
        private PlayerCommandExecutor _commandExecutor;

        /// <summary>
        /// Create the sampler/executor pair on first use. Both <c>Construct</c> and <c>Awake</c> call
        /// this because Unity does not order the container's injection against the component's own
        /// awake — and the executor's context needs <c>this</c>, which field initializers cannot
        /// reference (CS0027). Idempotent: the pair is created once and shared by both entry points.
        /// </summary>
        private void EnsureInputStack()
        {
            if (_commandExecutor == null)
            {
                _commandExecutor = new PlayerCommandExecutor(new PlayerCommandContext(this));
            }
            if (_inputSampler == null)
            {
                _inputSampler = new LocalPlayerInputSampler();
            }
        }

        /// <summary>The local player's recent command window (redundant last-N). Read-only to callers.</summary>
        public PFE.Core.Input.PlayerCommandBuffer CommandBuffer => _inputSampler.CommandBuffer;

        public PlayerTelekinesisController Telekinesis => _telekinesis;

        /// <summary>The sound service this player was injected with, or null in a bare rig.</summary>
        public ISoundService SoundService => _pendingSoundService;

        /// <summary>The room particle emitter this player was injected with, or null in a bare rig.</summary>
        public PFE.Systems.Particles.Adapters.RoomParticleEmitter ParticleEmitter => _pendingParticleEmitter;
        [LocalOnly(Note = "Wiring reference; RPG stats component, never replicated")]
        private CharacterStats _characterStats;
        public CharacterStats CharacterStats => _characterStats;

        /// <summary>
        /// AS3 <c>UnitPlayer.pers</c> — the perk-derived stat block, which exists only for the player.
        /// This is the override that makes <c>UnitController.PersStats</c> answer for the player, and
        /// therefore the one line that turns every consumer of the twelve perk-driven <c>Pers</c> fields
        /// (<c>autoExpl</c>, <c>explRadMult</c>, <c>sapper</c>, <c>grenader</c>, <c>armorVulner</c>,
        /// <c>bigGunsSlow</c>, <c>metaMult</c>, <c>himTimeMult</c>, <c>himBadMult</c>, <c>drotMult</c>, …)
        /// from a hardcoded default into a live read.
        /// </summary>
        /// <remarks>
        /// <para><b>Deliberately the same object as <see cref="CharacterStats"/>.</b> Two accessors and
        /// one field: the base-class name says "the AS3 concept", the derived name says "the port's
        /// component", and neither is allowed to become a second storage location.</para>
        /// </remarks>
        public override CharacterStats PersStats => _characterStats;

        /// <summary>
        /// Who the player is — the name and the body chosen in the main menu, or read back from a
        /// save. <c>null</c> until something writes one; see <see cref="ApplyCharacter"/>.
        ///
        /// <para><b>Why [LocalOnly].</b> The accepted design is a roster of characters stored on the
        /// client, one per peer, and the host simulates whichever body a peer sent stats for. Identity
        /// is therefore per-peer by construction: it must never ride a snapshot, or every client would
        /// be drawn as the host's pony.</para>
        /// </summary>
        [LocalOnly(Note = "Per-peer identity (roster is client-side); never replicated")]
        private CharacterProfile _character;

        /// <summary>
        /// The rig that draws the character. Resolved on the first push rather than in <c>Awake</c>,
        /// because this controller's <c>Awake</c> (order 0) runs <i>after</i> the visual's
        /// (order -150) — the visual exists by then, but a rig-less harness must not be a hard
        /// dependency.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; view component, never replicated")]
        private PlayerCharacterVisual _characterVisual;

        /// <summary>
        /// Whether this body has already been given its preset's starting sheet and bag.
        ///
        /// <para><b>Why the latch is on the body and not on the spawn path.</b> <c>SpawnPlayer</c> runs
        /// on every land load, and a seed that ran with it would add fifty of every potion again each
        /// time the player walked through a door. <c>ApplyCharacter</c>'s first-writer-wins rule covers
        /// identity but not the bag: a re-entry to the same body keeps the character and would still
        /// re-grant the items. This is the smallest state that makes "apply the starting condition
        /// exactly once per body" true regardless of how many times spawn runs.</para>
        /// </summary>
        [LocalOnly(Note = "Per-body one-shot latch; never replicated")]
        private bool _characterSeedApplied;

        /// <summary>
        /// The room resolver this controller installed on <c>WorldItemPickup.RoomProvider</c>, kept so
        /// <see cref="OnDestroy"/> can tell "still mine" from "already replaced" before clearing it.
        /// </summary>
        [LocalOnly(Note = "Wiring reference; installed room resolver delegate, never replicated")]
        private System.Func<PFE.Systems.Map.RoomInstance> _lootRoomProvider;

        /// <summary>
        /// The player's companions — AS3 <c>gg.callPet</c> and the three pet fields it keeps. Never
        /// null after <c>Awake</c>.
        /// </summary>
        public PFE.Entities.Pets.PetCompanion Pets => _petCompanion;

        /// <summary>
        /// The Alicorn Armor switch — never null after <c>Awake</c>. The script host resolves it
        /// through the container; the debug overlay uses it to equip the armour without a save.
        /// </summary>
        public PlayerAlicornArmor AlicornArmor => _alicornArmor;

        // VContainer Injection
        [Inject]
        public void Construct(
            InputReader input,
            ISubscriber<AttackMessage> attackSubscriber,
            ISubscriber<TeleportMessage> teleportSubscriber,
            ISubscriber<InteractMessage> interactSubscriber,
            ISubscriber<ReloadMessage> reloadSubscriber,
            ISubscriber<SpellCastMessage> spellCastSubscriber,
            ISubscriber<SpellHotkeyMessage> spellHotkeySubscriber,
            ISubscriber<GrenadeMessage> grenadeSubscriber,
            ISubscriber<PunchMessage> punchSubscriber,
            ISubscriber<MagicWeaponMessage> magicWeaponSubscriber,
            PFE.Core.PfeDebugSettings debugSettings,
            // Required, not optional: VContainer has no optional parameters (it resolves every [Inject]
            // argument or throws), so a default value here would document a fallback that never happens.
            // ISoundService is already a required dependency of PlayerWeaponLoadout, so it is registered.
            PFE.Systems.Map.LandMap landMap,
            PFE.Systems.Audio.ISoundService soundService,
            // The room's particle emitter. The player needs it for the same reason a spawned NPC
            // does — its effect visuals (the burning flame, the poison drip) are emitted through it —
            // but it CANNOT come down the spawner chain that reaches every other unit, because the
            // player is a scene object rather than something RoomUnitSpawner builds. Without this
            // parameter the player's EffectVisualSink stays null and a burning player shows nothing
            // while a burning enemy shows a flame: the asymmetry is the tell.
            PFE.Systems.Particles.Adapters.RoomParticleEmitter particleEmitter,
            PFE.Data.ContentRegistry registry = null,
            // Thread E: the view/elite registries the player joins like any spawned unit. Optional for
            // the same reason the registry is: a plain-Awake test rig has no container. Registered
            // unconditionally in GameLifetimeScope, so production always fills them.
            UnitViewRegistry viewRegistry = null,
            EliteEnemyRegistry eliteRegistry = null,
            // Thread E: the campaign singleton, handed to the inventory (first-take quest scripts)
            // and the take-script runner. Same optionality as the registries — a bare-Awake rig has
            // no container, and both consumers fall back to CampaignManager.Current.
            PFE.Systems.Campaign.CampaignManager campaign = null,
            // Thread E: the script system the take-script runner registers runners with. Optional
            // for the same reason the campaign is; the runner falls back to ScriptSystem.Current.
            PFE.Systems.Map.Scripting.ScriptSystem scriptSystem = null)
        {
            _input = input;
            _debugSettings = debugSettings;
            _pendingLandMap = landMap;
            _pendingSoundService = soundService;
            _pendingRegistry = registry;
            _pendingViewRegistry = viewRegistry;
            _pendingEliteRegistry = eliteRegistry;
            _pendingCampaign = campaign;
            _pendingScriptSystem = scriptSystem;
            AttachPendingRegistriesIfReady();

            // Held until Awake has built the caster's own collaborators. See WireSpellCasterIfReady.
            _pendingSpellCastSubscriber = spellCastSubscriber;
            _pendingSpellHotkeySubscriber = spellHotkeySubscriber;
            WireSpellCasterIfReady();

            // Same ordering problem, same answer, for the inventory: the registry arrives here, while
            // the loadout and the caster are built in Awake, so both sides call the wire. See
            // WireInventoryIfReady for why the loadout half is order-critical.
            EnsureInventoryComponent();
            WireInventoryIfReady();

            // The effect-definition resolver, built from the DI singleton the container already owns so
            // there is one resolution story rather than a second registration to keep in step. Handed
            // to the player's effect set here — but only if Awake has already built `_unitStats`, since
            // Unity does not order a scene component's Awake against the scope's injection. When it has
            // not, `_pendingEffectResolver` is applied at the end of Awake instead; see ApplyEffect
            // Resolver. A null registry (a plain-Awake test rig) leaves the set resolver-less, which
            // refuses every id rather than materialising a phantom effect.
            _pendingEffectResolver = registry != null
                ? new ContentRegistryEffectDefinitionResolver(registry)
                : null;
            ApplyEffectResolverIfReady();

            // Same ordering problem, same answer. See ApplyParticleEmitterIfReady.
            _pendingParticleEmitter = particleEmitter;
            ApplyParticleEmitterIfReady();
            _telekinesis?.SetFeedbackServices(_pendingSoundService, _pendingParticleEmitter);

            // And again for radiation: the land map and the sound service arrive here, the stats are
            // built in Awake. Whichever runs second wins; Construct is idempotent.
            WireRadiationTickerIfReady();

            if (_debugSettings.LogDependencyInjectionConstruct)
                Debug.Log("[PlayerController] Construct() called — dependencies injected.");

            // ── Input → intent: the sampler owns every input subscription ────────────────────────────
            //
            // The controller no longer subscribes to gameplay messages itself (thread F): the sampler
            // is the sole subscriber, folds the per-frame stream into tick-stamped PlayerCommands, and
            // forwards the discrete action edges to the executor straight away. The double-injection
            // re-subscription guard (the player GameObject is injected by both RegisterComponent and
            // the scene scope's autoInjectGameObjects) moved into LocalPlayerInputSampler.Construct
            // with the subscriptions it protects.
            EnsureInputStack();
            _inputSampler.Construct(
                input,
                attackSubscriber,
                teleportSubscriber,
                interactSubscriber,
                reloadSubscriber,
                spellCastSubscriber,
                spellHotkeySubscriber,
                grenadeSubscriber,
                punchSubscriber,
                magicWeaponSubscriber,
                debugSettings,
                _commandExecutor,
                _doubleTapWindowSeconds);
            _commandExecutor.BindDebugSettings(debugSettings);
        }

        /// <summary>
        /// The player's effect set uses the <b>player</b> param-replay path — AS3
        /// <c>Pers.setParameters</c> rather than <c>Unit.setEffParams</c>.
        ///
        /// <para>The two differ in two ways that both matter: the index is <c>eff.lvl</c> (not a
        /// hardcoded 1) and effects that are being removed are <b>skipped</b> (<c>Pers.as:2202</c>),
        /// where the NPC path replays them with index 0. So the mode has to be set from the player side
        /// or every player effect would resolve its per-level value from the wrong vector entry.</para>
        /// </summary>
        public override void SetEffectResolver(IEffectDefinitionResolver resolver)
        {
            base._unitStats?.EnsureEffects(resolver, PFE.Data.Definitions.PersMode.Player);

            // The Alicorn Armor's stat block is an effect ROW applied at level 1 rather than a live
            // effect (`Pers.as:2232` reads `AllData.d.eff.(@id == "alicorn")` and calls
            // `setSkillParam(xml, 1)`), so `CharacterStats` needs the row itself, not a set entry.
            // Handing it over here — the one place the player receives the resolver — means the row
            // arrives by the same injection as the effect set and a rig without content simply gets
            // no block instead of a null reference.
            if (_characterStats != null)
            {
                _characterStats.AlicornEffectSource =
                    () => resolver?.Resolve(PFE.Sim.RPG.AlicornArmorRules.EffectId);
            }
        }

        /// <summary>
        /// The resolver the container hands over in <see cref="Construct"/>, held until the unit's
        /// effect set exists.
        ///
        /// <para><b>Why it cannot just be applied in <c>Construct</c>.</b> The player object is
        /// injected by VContainer — which runs during the scope's build — but <c>_unitStats</c> is
        /// created in <c>Awake</c>, and Unity does not order the two. Applying in whichever of
        /// <c>Construct</c>/<c>Awake</c> runs second removes the dependency on that order rather than
        /// asserting one.</para>
        /// </summary>
        [LocalOnly(Note = "Wiring reference; DI-held pre-Awake, never replicated")]
        private IEffectDefinitionResolver _pendingEffectResolver;

        private void ApplyEffectResolverIfReady()
        {
            if (_pendingEffectResolver != null && base._unitStats != null)
            {
                SetEffectResolver(_pendingEffectResolver);
            }
        }

        /// <summary>
        /// The room's particle emitter, held until <c>Awake</c> has built the unit's effect set.
        ///
        /// <para><b>Why the player needs this at all.</b> Every other unit gets its emitter from
        /// <c>RoomUnitSpawner</c>, which builds them and hands it over as it goes. The player is a
        /// <i>scene object</i> — nothing spawns it — so it is in none of that chain and its
        /// <c>EffectVisualSink</c> stayed null. The symptom is precisely asymmetric: a burning enemy
        /// draws a flame, a burning player draws nothing, which reads as "the player is special"
        /// rather than "the player missed a handover".</para>
        ///
        /// <para><b>Why it cannot just be applied in <c>Construct</c>.</b> Identical to
        /// <see cref="ApplyEffectResolverIfReady"/>: the emitter arrives by VContainer injection, which
        /// runs during the scope's build, while <c>_unitStats</c> is created in <c>Awake</c> — and
        /// <c>UnitController.SetParticleEmitter</c> only installs the sink when <c>_unitStats</c>
        /// already exists. Applying in whichever of <c>Construct</c>/<c>Awake</c> runs second removes
        /// the dependency on that order instead of asserting one.</para>
        /// </summary>
        [LocalOnly(Note = "Wiring reference; DI-held pre-Awake, never replicated")]
        private PFE.Systems.Particles.Adapters.RoomParticleEmitter _pendingParticleEmitter;

        private void ApplyParticleEmitterIfReady()
        {
            if (_pendingParticleEmitter != null && base._unitStats != null)
            {
                SetParticleEmitter(_pendingParticleEmitter);
            }

            _telekinesis?.SetFeedbackServices(_pendingSoundService, _pendingParticleEmitter);
        }

        /// <summary>
        /// Wires the spell caster once both halves exist — the component and its collaborators from
        /// <c>Awake</c>, the injected world/sound/registry/subscribers from <c>Construct</c>. Called from
        /// both, so it does not matter which runs first.
        ///
        /// <para>Without this the caster would be built with a null <c>LandMap</c> (no line-of-sight ray)
        /// or, worse, with no input subscriptions at all — the latter presents as "C does nothing" and
        /// the former as "spells cast through walls", neither of which points at the ordering.</para>
        /// </summary>
        private void WireSpellCasterIfReady()
        {
            if (_spellCaster == null || base._unitStats == null || _characterStats == null) return;
            if (_pendingSpellCastSubscriber == null) return;

            // The magic mount is optional: a rig without WeaponMounts falls back to the body position,
            // which is what the weapon path does too. Not a reason to leave the caster unwired.
            var mounts = GetComponent<WeaponMounts>() ?? GetComponentInChildren<WeaponMounts>();

            _spellCaster.Construct(
                _characterStats,
                base._unitStats,
                mounts,
                _pendingLandMap,
                _pendingSoundService,
                _pendingRegistry,
                // AS3 casts at the cursor (World.w.celX/celY). The loadout already receives the projected
                // mouse world position every frame, so the spell aims where the weapon aims.
                aimProvider: () => _loadout != null ? _loadout.AimTarget : Vector2.zero);

            _spellCaster.BindInput(_pendingSpellCastSubscriber, _pendingSpellHotkeySubscriber);
        }

        /// <summary>
        /// Create the player's inventory component if it is not already present.
        ///
        /// <para><b>Added at runtime, not authored into the prefab.</b> The player is assembled from
        /// components in <c>Awake</c> (stats, mana ticker, spell caster), so a runtime-only component
        /// needs no scene edit — and a scene edit is the owner's call, not the agent's (rule #5).
        /// Idempotent because <c>Construct</c> and <c>Awake</c> both call it, in either order.</para>
        /// </summary>
        private void EnsureInventoryComponent()
        {
            if (_inventoryComponent != null) return;
            _inventoryComponent = GetComponent<PlayerInventory>() ?? gameObject.AddComponent<PlayerInventory>();
        }

        /// <summary>
        /// The player's own corpse-dropped loot plays through the injected service — see
        /// <see cref="UnitController.LootDropSoundService"/>. Thread E: replaces the retired
        /// <c>SoundBus.Current</c> reach.
        /// </summary>
        protected override ISoundService LootDropSoundService => _pendingSoundService;

        /// <summary>
        /// Binds the radiation ticker's collaborators from whichever of <c>Construct</c>/<c>Awake</c>
        /// ran second — the same two-sided wire as <see cref="WireInventoryIfReady"/>.
        ///
        /// <para><b>Why it cannot be done once.</b> The land map and the sound service are injected
        /// (<c>Construct</c>); <c>CharacterStats</c> and <c>UnitStats</c> are built in <c>Awake</c>.
        /// A ticker bound from only one of those moments would run with a null room — no ambient
        /// radiation and no object scan — or with null stats, i.e. no exposure at all.</para>
        /// </summary>
        private void WireRadiationTickerIfReady()
        {
            if (_radiationTicker == null || _characterStats == null || base._unitStats == null)
            {
                return;
            }

            _radiationTicker.Construct(this, _characterStats, base._unitStats, _pendingLandMap, _pendingSoundService);

            // The Rad Child perk scales organ damage by the player's remaining headroom
            // (Pers.as:1675-1678), so the RPG layer needs the exposure number too.
            _characterStats.RadiationProvider = () => _radiationTicker != null ? _radiationTicker.State.Rad : 0f;

            // RadAway reaches the same state through the inventory, which is built in a different
            // method and may not exist yet. Setting it here and in WireInventoryIfReady covers both
            // orders.
            if (_inventoryComponent != null)
            {
                _inventoryComponent.Radiation = _radiationTicker.State;

                // A bandage's `@hcut` / `@hpoison` (`Invent.as:423-429`) heal the wound counters this
                // controller owns, so the inventory needs a way back to them. Same two-sided wire as
                // the radiation state above, and for the same reason: the inventory is built in a
                // different method and may arrive after this runs.
                _inventoryComponent.WoundProvider = () => this;
            }
        }

        /// <summary>
        /// Build and bind the inventory from whichever of <c>Construct</c>/<c>Awake</c> ran second.
        ///
        /// <para><b>Both sides are needed and neither can do it alone:</b> the content registry arrives
        /// in <c>Construct</c> (it is the container's), while the loadout and the spell caster are built
        /// in <c>Awake</c>. So each side calls this and it does whatever is possible at that moment.</para>
        ///
        /// <para><b>The loadout binding is order-critical.</b> <c>PlayerWeaponLoadout.Start</c> equips
        /// the starting weapon, and the <c>AmmoSource</c> setter only rebuilds the factory for
        /// <i>future</i> equips — so a weapon equipped before this runs keeps a null ammo source and
        /// reloads for free (infinite ammo) for the rest of its life. <c>Awake</c> precedes
        /// <c>Start</c>, so calling this from <c>Awake</c> is what makes that impossible.</para>
        /// </summary>
        private void WireInventoryIfReady()
        {
            if (_inventoryComponent == null) return;

            if (_loadout != null) _inventoryComponent.BindLoadout(_loadout);
            if (_spellCaster != null) _inventoryComponent.BindSpellCaster(_spellCaster);

            // Null before injection; PlayerInventory tolerates it and rebuilds its sink once the real
            // registry arrives, so calling this with null is a no-op rather than a permanent downgrade.
            // The sound service rides the same two-sided wire so a dropped item's landing sample plays
            // through the injected service instead of the retired SoundBus static.
            _inventoryComponent.Construct(_pendingRegistry, _pendingSoundService, _pendingCampaign);

            // RadAway's destination. Null until the radiation ticker is built (it is created later in
            // Awake than this can run), so WireRadiationTickerIfReady sets it again from the other side.
            _inventoryComponent.Radiation = Radiation;

            // AS3 `Invent.useItem` refuses food, chems and zebra potions while `World.w.alicorn`
            // (`Invent.as:624-700`, via the `alicornNot` tip). The flag is read per use, so the armour
            // taking effect mid-run changes the answer without re-wiring anything.
            _inventoryComponent.AlicornProvider = () => _isAlicornForm;

            // See WireRadiationTickerIfReady: the wound counters are this controller's own, so the
            // provider is the controller itself.
            _inventoryComponent.WoundProvider = () => this;
        }

        protected override void Awake()
        {
            base.Awake();
            _mainCamera = Camera.main;
            _tilePhysics = GetComponent<TilePhysicsController>();
            _locomotion = GetComponent<PlayerLocomotionController>();
            _loadout = GetComponent<PlayerWeaponLoadout>();

            // AS3 `UnitPlayer.as:2488-2490` needs `currentWeapon.massa` inside the locomotion speed
            // ladder, and the loadout is this component's — not locomotion's. Handing it over as a
            // provider keeps one owner per piece of state, the same shape the weapon-facing term and
            // the muzzle point already use.
            //
            // `WeaponDefinition.meleeMassa` holds `<phis massa>` RAW, and AS3's `massa` is that value
            // divided by 50 (`Weapon.as:715-721`); 0 means the row authored none, which never reaches
            // the `>= 0.1` gate.
            if (_locomotion != null)
            {
                _locomotion.WeaponMassProvider = () =>
                {
                    var weapon = _loadout != null ? _loadout.Current?.State.Def : null;
                    return weapon != null ? weapon.meleeMassa / 50f : 0f;
                };
                _locomotion.SuppressSituationalPrecisionProvider = () =>
                    (_sats != null && _sats.HasQueuedShots) || (_lurk != null && _lurk.IsLurked);
                _locomotion.WeaponFacingDiffersProvider = () =>
                {
                    var weapon = _loadout != null ? _loadout.Current : null;
                    if (weapon == null) return false;
                    // AS3 Weapon.actions(): storona = X < owner.celX ? 1 : -1.
                    float aimX = _loadout.AimTarget.x;
                    int weaponFacing = aimX > weapon.State.X ? 1 : -1;
                    return weaponFacing != FacingDirection;
                };

                // The locomotion publish runs at -200, before PlayerWeaponLoadout.FixedUpdate (-100)
                // drives the S.A.T.S. queue. The loadout invokes this immediately after
                // DriveSatsQueue(), so a tick that empties the queue (or moves the aim to the front
                // cell) publishes the post-queue suppression and aim before any shot is fired; AS3
                // checks `sats.que.length == 0 && !lurked` after `sats.act()`
                // (UnitPlayer.as:1133-1201).
                if (_loadout != null)
                {
                    _loadout.PrecisionRefreshHook = _locomotion.RefreshPrecisionState;
                }
            }
            // The replication seam for the avatar extras (aim/weapon/animation). Test rigs without
            // an assembler simply report "state unknown" forever; that is the safe default, not a
            // crash, because capture stamps only what the provider returns.
            SetAvatarViewSource(new AvatarViewSource(this, GetComponent<CharacterQuadAssembler>()));
            _actionInteractor = GetComponent<PlayerActionInteractor>();
            _telekinesis = GetComponent<PlayerTelekinesisController>() ?? gameObject.AddComponent<PlayerTelekinesisController>();
            _telekinesis.SetFeedbackServices(_pendingSoundService, _pendingParticleEmitter);
            // The executor's component half is bound here — every component it drives exists from this
            // point of Awake on. Its context half (this) was supplied at construction.
            EnsureInputStack();
            _commandExecutor.BindComponents(
                _locomotion,
                _telekinesis,
                _loadout,
                _tilePhysics,
                _actionInteractor);
            base._unitStats = new UnitStats();
            _characterStats = GetComponent<CharacterStats>() ?? gameObject.AddComponent<CharacterStats>();
            _characterStats.BindUnitStats(base._unitStats);

            // AS3 `Pers.setParameters` branches on the GLOBAL `World.w.alicorn` (`Pers.as:2191`,
            // `:2207`). The port's equivalent is this controller's own flag, so the RPG block asks
            // for it live rather than caching a bool: the armour is switched on mid-campaign, and a
            // cached copy would leave the next recompute (a level-up, a dropped item) applying the
            // ordinary armour/skill branch again.
            _characterStats.AlicornFormProvider = () => _isAlicornForm;

            // Where a code-spawned loot pickup finds the room it must fall through. A pickup is built with
            // `new GameObject` and has no injection point, so this is the same settable-static idiom
            // `LootRuntime` uses for the loot tables. The player is the one who opens containers and drops
            // items, and `CurrentRoom` follows the land map rather than caching, so this stays correct
            // across a room transition without being re-wired.
            _lootRoomProvider = () => CurrentRoom;
            PFE.Systems.Inventory.WorldItemPickup.RoomProvider = _lootRoomProvider;

            // AS3 `new Pers()` applies `setGlobalDif(globalDif)` at construction (Pers.as:517-528), and
            // `Game.changeDif` re-applies it plus `setParameters()` on every change (Game.as:326-327).
            // Both halves land here: the setting is read once now, and the event covers a mid-run change
            // (the dev-console `dif` verb). Applied on the PLAYER only — the oracle's table is
            // `World.w.pers`, and an NPC has no Pers.
            _characterStats.ApplyGlobalDifficulty(PFE.Systems.Campaign.GlobalDifficulty.Value);
            PFE.Systems.Campaign.GlobalDifficulty.Changed += OnGlobalDifficultyChanged;

            // The six optional rules change two things on this character: the level curve
            // (fastxp/hardskills) and, through the bag, whether it is measured (hardinv). Both are
            // re-derived here so a boot seed, a save restore and a console toggle all reach the same
            // one place.
            _characterStats.ApplyRunRules();
            PFE.Systems.Campaign.RunRules.Changed += OnRunRulesChanged;

            // The player builds its own stats rather than receiving them from RoomUnitSpawner, so it
            // does not pass through UnitController.Initialize — and without this the player's effect
            // payload damage (a burn tick, an acid tick) would fall back to the raw HP subtraction:
            // no vulnerability, no armour, no damage number, and no death check.
            AttachEffectSinks();

            // AS3's mana block. Registered on the sim clock by AttachSimulation below; until that
            // runs it falls back to FixedUpdate and warns, so it is never silently absent.
            _manaTicker = GetComponent<PlayerManaTicker>() ?? gameObject.AddComponent<PlayerManaTicker>();
            _manaTicker.Construct(_characterStats, _locomotion, _telekinesis);

            // AS3's armour ability — the `N` toggle and the armour's own mana pool. Created here and
            // constructed with the UNIT stats (not the character block): the pool, the ability id and
            // the effect set all live on UnitStats, and the effect it applies is a unit effect. It
            // reads `UnitStats.Effects` per tick rather than caching it, because `SetEffectResolver`
            // rebuilds that set when the content resolver arrives.
            _armourAbilityTicker = GetComponent<PlayerArmourAbilityTicker>()
                ?? gameObject.AddComponent<PlayerArmourAbilityTicker>();
            _armourAbilityTicker.Construct(base._unitStats);

            // AS3's lurk verb. Wired with delegates rather than references because the three things it
            // asks about live in three different places: `stay` is the motor's grounded answer, the
            // position has to be converted to AS3 pixels with Y flipped, and the tile predicate needs
            // the room's tile array. `boxes` answers empty until a prop-geometry source exists — no
            // shipped room authors `lurk` on an `<obj>` placement, so the tile fallback is the live
            // path (2 tile forms carry `lurk`).
            _lurk = GetComponent<PlayerLurkController>() ?? gameObject.AddComponent<PlayerLurkController>();
            _lurk.Construct(
                stay: () => _locomotion != null && _locomotion.CurrentSnapshot.IsGrounded,
                positionAs3: () =>
                {
                    Vector3 p = transform.position;
                    // AS3's Y runs DOWN and the port's runs UP (project rule #18: a mirror, never a
                    // floor). Pixels, not Unity units — LurkMath's thresholds are all AS3 px.
                    return new Vector2(
                        p.x * PFE.Systems.Map.TileQuery.TileQueryConstants.UnitToPixel,
                        -p.y * PFE.Systems.Map.TileQuery.TileQueryConstants.UnitToPixel);
                },
                tileIsLurk: TileIsLurk,
                boxes: null,
                locomotion: _locomotion);
            _commandExecutor?.BindLurkDrive(() => _lurk != null ? _lurk.DriveInputX : null);

            // AS3's radiation block. Created here and wired from BOTH sides, because the land map and
            // the sound service arrive in Construct while `_characterStats`/`_unitStats` are built here
            // — Unity does not order the two. Construct is idempotent.
            _radiationTicker = GetComponent<PlayerRadiationTicker>() ?? gameObject.AddComponent<PlayerRadiationTicker>();
            WireRadiationTickerIfReady();

            // AS3's regen block. Created here for the same reason and wired from both sides: it reads
            // `regenFew`/`regenMax` off CharacterStats, which is built above, and the hp off UnitStats.
            _regenTicker = GetComponent<PlayerHealthRegenTicker>() ?? gameObject.AddComponent<PlayerHealthRegenTicker>();
            _regenTicker.Construct(_characterStats);

            // AS3's air supply. Created here, and `this` is the unit half: `isPlav` is the motor's
            // 75 % water sample, which only the player's own controller can answer.
            _breathTicker = GetComponent<PlayerBreathTicker>() ?? gameObject.AddComponent<PlayerBreathTicker>();
            _breathTicker.Construct(_characterStats, this);

            // The co-op bleedout. Created unconditionally and driven by `this`: in a single-player run
            // it finds the phase at `Alive` on every tick and costs one branch, which is cheaper than a
            // component that has to be added the moment a peer joins.
            _coopDeathTicker = GetComponent<PlayerCoopDeathTicker>() ?? gameObject.AddComponent<PlayerCoopDeathTicker>();
            _coopDeathTicker.Construct(this);

            // The revive verb lives on the downed body, so a teammate's cursor finds it and the downed
            // player's own does not (FindCursorTarget skips the caller's GameObject).
            _reviveInteractable = GetComponent<ReviveInteractable>() ?? gameObject.AddComponent<ReviveInteractable>();
            _reviveInteractable.Construct(this);

            // AS3's spell half. The component is created here so `GetComponentInParent<PlayerSpellCaster>`
            // finds it the moment the inventory asks to select a spell, but its dependencies are wired by
            // WireSpellCasterIfReady below — the container's half arrives in Construct and Unity does not
            // order Construct against Awake.
            _spellCaster = GetComponent<PlayerSpellCaster>() ?? gameObject.AddComponent<PlayerSpellCaster>();
            WireSpellCasterIfReady();

            // The player's inventory. Created here for the same reason as the caster — the player is
            // assembled in Awake, so a runtime-only component needs no scene edit — and wired from both
            // sides because Unity does not order Awake against the container's injection.
            EnsureInventoryComponent();
            WireInventoryIfReady();

            // AS3 Pers.setInvParameters(this.gg.invent) (Pers.as:2227) reads the inventory during every
            // full stat recalculation, and AS3 Invent.take ends in gg.pers.setParameters()
            // (Invent.as:1220) — so PICKING UP the screwdriver is what grants possLockPick, and
            // dropping it removes the grant on the next recalc. Both halves land here: the recalc
            // reads rows through the inventory (step 5.5), and every add/remove mutation schedules
            // one. ItemQuantityAdded covers every arrival including stack growth (the cogwheel
            // lesson, see PlayerInventory.Construct); OnItemRemoved covers a spent stack, whose row
            // lingers at Quantity 0 and must stop granting.
            _characterStats.ItemSkillSource = _inventoryComponent;

            // The carry-weight half of the same seam: Pers.invMassParam() (Pers.as:2077-2150) reads
            // World.w.invent's mass and writes maxSpeed/accelMult/speedShtr/jumpMult/noStairs, which
            // the locomotion layer then obeys. Two directions, because the bag needs the character's
            // maxm* ceilings and the character needs the bag's mass — wiring one without the other
            // leaves the caps at zero or the mass unread.
            _characterStats.MassSource = _inventoryComponent;
            _characterStats.MassPenaltiesApply = MassPenaltiesApply;
            if (_inventoryComponent.Inventory != null)
            {
                _inventoryComponent.Inventory.MassCaps = _characterStats;
                _inventoryComponent.Inventory.ItemQuantityAdded += OnInventoryStatsDirty;
                _inventoryComponent.Inventory.OnItemRemoved += OnItemRemovedRecalc;
            }

            // Walk-over loot collection. Created AFTER the inventory block above because it needs the
            // PlayerInventory that block has just ensured exists; putting it on the sim clock is
            // AttachSimulation's job below.
            _autoPickup = GetComponent<PlayerAutoPickup>() ?? gameObject.AddComponent<PlayerAutoPickup>();
            _autoPickup.Construct(_inventoryComponent, this);

            // The companions. Created here so `PlayerInventory`'s `@pet` branch and the PipBuck's pet row
            // both find it the moment they ask; put on the sim clock by AttachSimulation below.
            _petCompanion = GetComponent<PFE.Entities.Pets.PetCompanion>()
                            ?? gameObject.AddComponent<PFE.Entities.Pets.PetCompanion>();
            _petCompanion.Construct(this);

            // `Effect.as:168-186, :286-300, :358-367` — potion_shadow / potion_rat stow the pet and
            // restore it when the effect ends.
            if (base._unitStats != null)
            {
                base._unitStats.EffectStartedObserver += OnPetPotionEffectStarted;
                base._unitStats.EffectEndedObserver += OnPetPotionEffectEnded;
            }

            // AS3 `UnitPlayer.callPet` refuses while `World.w.alicorn` (`:3906`), and `alicornOn`
            // recalls the companion (`:3979`). Both halves read the same live flag.
            _petCompanion.AlicornProvider = () => _isAlicornForm;

            // AS3 `loc.petOn` — `World.w.loc` is the PLAYER's room, and this is the one binding of it.
            // Three rules clear the flag and all three land on `RoomEnvironment.petsOff`: an authored
            // `<options petoff>` (`Location.as:495-498`), a conf-2 land's cells below row 1
            // (`Land.as:568-571`), and every challenge room whose prob is not `tip="2"`
            // (`Probation.as:100-103`). A room with no environment is the permissive answer, which is
            // AS3's declaration default.
            _petCompanion.PetsAllowedProvider = room =>
                room == null || room.environment == null || !room.environment.petsOff;

            // The Alicorn Armor. Created here, last of the player's components, because its sequence
            // touches all of them: `alicornOn` unequips the armour, grants five weapons, recalls the
            // pet, ends every effect, heals and recomputes the stat block. Built earlier it would
            // hold nulls for the pieces `Awake` has not created yet.
            _alicornArmor = GetComponent<PlayerAlicornArmor>() ?? gameObject.AddComponent<PlayerAlicornArmor>();
            _alicornArmor.Construct(this, _characterStats, base._unitStats,
                _inventoryComponent, _petCompanion, _loadout, _pendingSoundService);

            // The land's `eve='take'` item scripts. Built after the inventory for the same reason
            // `_autoPickup` is: it subscribes to that inventory's OnItemAdded/OnWeaponAdded. The
            // LandMap is passed as a factory because the injection that fills `_pendingLandMap` is not
            // ordered against this Awake.
            _itemTakeScripts = GetComponent<PFE.Systems.Map.Scripting.LandItemScriptRunner>()
                ?? gameObject.AddComponent<PFE.Systems.Map.Scripting.LandItemScriptRunner>();
            _itemTakeScripts.Construct(_inventoryComponent, () => _pendingLandMap, campaign: _pendingCampaign,
                scriptSystem: _pendingScriptSystem);

            // AS3 Pers.die() fires from inside damage() / bloodDamage() / manaDamage() when an organ
            // reaches zero (Pers.as:1693-1697, :1793-1797, :1739-1743). CharacterStats raises the
            // event; what dying means is this class's business.
            _characterStats.onDeath += OnCharacterDeath;
            _characterStats.onLevelUp += OnCharacterLevelUp;
            _characterStats.onStatsRecalculated += OnCharacterStatsRecalculated;

            if (_locomotion != null)
            {
                _locomotion.SetUnitStats(base._unitStats);
                // AS3's UnitPlayer.control() rebuilds `precMult` from the player's locomotion state
                // every tick (UnitPlayer.as:1181-1200), and the weapon reads the composed value when
                // it fires. The locomotion controller owns that state, so it publishes it here rather
                // than the weapon layer reaching back into movement.
                _locomotion.SetCharacterStats(_characterStats);
            }

            // If Construct already ran (injection before Awake), this applies the resolver the
            // container handed over; if Construct has not run yet it is a no-op and Construct's own
            // call applies it. Either order ends with the player's effect set wired.
            ApplyEffectResolverIfReady();

            // …and the same for the effect VISUALS. Without this second call a burning player emits
            // no flame even though every enemy does, because the emitter only reaches this class by
            // injection and the sink only installs once _unitStats exists.
            ApplyParticleEmitterIfReady();

            // …and the same for the view registries (thread E): the player is a unit like any other
            // for the snapshot projector's unit list, and Construct is not ordered against this Awake.
            AttachPendingRegistriesIfReady();
        }

        /// <summary>
        /// Adds the mana block to the sim clock alongside the base registration.
        ///
        /// <para>The base registers this UnitController at <c>SimTickOrder.UnitsAndAi</c>, but its
        /// <c>SimTick</c> returns early for a motor-driven unit — which the player is — so that
        /// registration does no work for the player. The mana ticker therefore needs its own
        /// registration, and this is the only hook the engine calls to hand out the clock.</para>
        /// </summary>
        public override void AttachSimulation(PFE.Core.SimClock clock, PFE.Core.SimLoop loop)
        {
            base.AttachSimulation(clock, loop);

            // The swim impulse, first of the per-frame blocks because it is the only one that is a
            // pulse rather than a level: it is registered at SimTickOrder.Input so it lands before the
            // motor's step consumes it. Registered even when the motor itself stays on FixedUpdate —
            // the two drivers are independent flags, and the impulse is a frame count either way.
            if (_locomotion != null)
            {
                _locomotion.AttachSimulation(clock, loop);
            }

            if (_manaTicker != null)
            {
                _manaTicker.Attach(clock, loop);
            }

            // Same order and the same reason: the pool must be decremented before the motor reads it,
            // and AS3 has the pool block at `UnitPlayer.as:1423` — above the movement that follows.
            if (_armourAbilityTicker != null)
            {
                _armourAbilityTicker.Attach(clock, loop);
            }

            // The lurk verb's tap window is a frame count (7 ticks ≈ 0.23 s), so it has to ride the
            // sim clock like the mana pool does rather than a fixed step.
            if (_lurk != null)
            {
                _lurk.Attach(clock, loop);
            }

            // Registered after the mana block, at the same PlayerMotor order, so exposure is billed
            // after the motor has placed the player for this tick — walking into a reactor costs the
            // frame you walked in, not the one before it.
            if (_radiationTicker != null)
            {
                _radiationTicker.Attach(clock, loop);
            }

            // The co-op bleedout counts sim ticks, so it has to ride the loop rather than a render
            // rate. Registered at the same order as the vitals blocks: a hit that puts the player down
            // resolves at `SimTickOrder.Damage`, which is later in the tick, so the countdown cannot
            // spend a tick on the frame the player fell.
            if (_coopDeathTicker != null)
            {
                _coopDeathTicker.Attach(clock, loop);
            }

            // Registered immediately after the radiation block, at the same order: AS3 has the
            // exposure block, then `healhp`, then regen inside one `actions()`, and at equal order
            // SimLoop runs in registration order. Regen first would top the player up and let the
            // same tick's exposure claw it back — a jittery bar instead of a smooth one.
            if (_regenTicker != null)
            {
                _regenTicker.Attach(clock, loop);
            }

            // Last of the vitals blocks, at the same order. AS3's breath test is the tail of
            // `control()` — after the mana block and after the exposure/regen pair — so it reads the
            // position the motor has already committed for this tick. Registered after regen for the
            // same registration-order reason: a drowning frame must not be healed back in the same
            // tick it was billed.
            if (_breathTicker != null)
            {
                _breathTicker.Attach(clock, loop);
            }

            // Registered after the mana ticker on purpose: both sit at SimTickOrder.PlayerMotor, and at
            // equal order SimLoop runs them in registration order — so the mana block resolves before a
            // cast can spend from the pool, which is the AS3 order (step()'s mana block precedes
            // control()).
            if (_spellCaster != null)
            {
                _spellCaster.Attach(clock, loop);
            }

            // Loot collection, also at PlayerMotor order and registered last. At equal order SimLoop runs
            // in registration order, and this one only reads the player's transform — it owns no state any
            // earlier block depends on — so last is both safe and the least surprising place for it.
            if (_autoPickup != null)
            {
                _autoPickup.Attach(clock, loop);
            }

            // Companions, at the same order and registered last: the pet's own brain ticks at
            // `SimTickOrder.UnitMotor - 1`, so the player has already been placed for this tick when the
            // pet reads the player's position — the same ordering the oracle gets from
            // `UnitPlayer.step` running before `UnitPet.step` in the room's unit list.
            if (_petCompanion != null)
            {
                _petCompanion.Attach(clock, loop);
            }
        }

        protected override void OnDestroy()
        {
            // Only clear the loot room resolver if it is still the one THIS controller installed — a
            // respawn that built a new player before this one was torn down must not have its wiring
            // dropped by the old object's teardown.
            if (ReferenceEquals(PFE.Systems.Inventory.WorldItemPickup.RoomProvider, _lootRoomProvider))
            {
                PFE.Systems.Inventory.WorldItemPickup.RoomProvider = null;
            }

            PFE.Systems.Campaign.GlobalDifficulty.Changed -= OnGlobalDifficultyChanged;
            PFE.Systems.Campaign.RunRules.Changed -= OnRunRulesChanged;

            if (_characterStats != null)
            {
                _characterStats.onDeath -= OnCharacterDeath;
                _characterStats.onLevelUp -= OnCharacterLevelUp;
                _characterStats.onStatsRecalculated -= OnCharacterStatsRecalculated;
            }

            if (base._unitStats != null)
            {
                base._unitStats.EffectStartedObserver -= OnPetPotionEffectStarted;
                base._unitStats.EffectEndedObserver -= OnPetPotionEffectEnded;
            }

            if (_inventoryComponent != null && _inventoryComponent.Inventory != null)
            {
                _inventoryComponent.Inventory.ItemQuantityAdded -= OnInventoryStatsDirty;
                _inventoryComponent.Inventory.OnItemRemoved -= OnItemRemovedRecalc;
            }

            // Clean up MessagePipe subscriptions (owned by the sampler since thread F)
            _inputSampler.Dispose();

            // The base drops this unit's SimLoop registration. This override used to be `private`,
            // which HIDES a base `OnDestroy` rather than calling it — Unity's message dispatch finds
            // the most-derived declaration and invokes only that. Harmless while the base had no
            // OnDestroy; a leaked registration the moment it gained one.
            base.OnDestroy();
        }

        /// <summary>
        /// AS3 <c>Game.changeDif</c>'s tail (<c>Game.as:326-327</c>): re-apply the parameter table and
        /// recompute the derived block. Subscribed in <c>Awake</c>, dropped in <c>OnDestroy</c>.
        /// </summary>
        private void OnGlobalDifficultyChanged(int globalDif)
        {
            if (_characterStats == null) return;

            _characterStats.ApplyGlobalDifficulty(globalDif);
            Debug.Log($"[PlayerController] globalDif changed to {globalDif}; the Pers parameter table was " +
                      "re-applied (organMult/dieDamage/teleMana/difCapsMult).");
        }

        /// <summary>
        /// The optional-rule half of the same idea: rebuild the run-adjusted curve (fastxp/hardskills)
        /// and re-evaluate the bag's limits (hardinv). Subscribed in <c>Awake</c>, dropped in
        /// <c>OnDestroy</c>.
        /// </summary>
        private void OnRunRulesChanged(int flags)
        {
            // Hardcore first, and before the stats guard: a load into a scene where the stats block
            // has not been built yet still must not come back with permadeath silently switched off.
            // Host only — `SetHardcoreRun` is an [Authoritative] write and throws on a client.
            if (SimAuthorityContext.PeerRole == SimPeerRole.Host)
            {
                SetHardcoreRun(PFE.Systems.Campaign.RunRules.WeLiveOnce);
            }

            if (_characterStats == null) return;

            _characterStats.ApplyRunRules();

            if (_inventoryComponent != null && _inventoryComponent.Inventory != null)
            {
                _inventoryComponent.Inventory.HardInventory = PFE.Systems.Campaign.RunRules.LimitedInventory;
                _characterStats.InvMassParam();
            }

            Debug.Log($"[PlayerController] runRules changed to " +
                      $"{(PFE.UI.MainMenu.NewGameRuleFlags)flags}.");
        }

        /// <summary>
        /// AS3 <c>World.w.loc &amp;&amp; !loc.base &amp;&amp; !loc.train &amp;&amp; !World.w.alicorn</c>
        /// (<c>Pers.as:2120</c>) — the location gate on the carry-weight SPEED tiers.
        ///
        /// <para><b>No land means no penalty, which is the oracle's own answer.</b> AS3's guard starts
        /// with <c>World.w.loc</c>: between lands there is no <c>loc</c> and the tiers do not run. The
        /// port's equivalent "no land" is a missing campaign (main menu, boot), so this returns false
        /// there rather than penalising a character standing nowhere.</para>
        ///
        /// <para><b>Two arms have no port data.</b> <c>loc.train</c> is a land type the campaign does
        /// not model, and <c>World.w.alicorn</c> is the player-as-alicorn mode, which does not exist
        /// here (<c>AlicornProvider</c> is unwired and answers false everywhere). Only the base arm is
        /// read, so an overloaded player can still fix their bag in a base — which is the arm that
        /// matters, because it is where the vault is.</para>
        /// </summary>
        private bool MassPenaltiesApply()
        {
            PFE.Systems.Campaign.CampaignManager campaign =
                _pendingCampaign ?? PFE.Systems.Campaign.CampaignManager.Current;
            return campaign != null && !campaign.IsCurrentLandBase;
        }

        /// <summary>
        /// The port of AS3 <c>Invent.take</c>'s tail (<c>Invent.as:1220</c>): a full recalculation after
        /// every inventory mutation, which is what makes carrying the screwdriver grant
        /// <c>possLockPick</c> the moment it lands in the bag. Also fired by <c>usePotion</c>'s three
        /// call sites in AS3 (Invent.as:397/458/477) — the port's consumable path raises the same two
        /// events, so one handler covers both.
        /// </summary>
        private void OnInventoryStatsDirty(GameItemInstance item, int quantity)
        {
            if (_characterStats != null) _characterStats.RecalculateStats();
        }

        private void OnItemRemovedRecalc(GameItemInstance item)
        {
            if (_characterStats != null) _characterStats.RecalculateStats();
        }

        /// <summary>
        /// AS3 <c>Pers.setLevel</c> → <c>gg.pet.setLevel(level)</c> plus the level-up free phoenix
        /// revive (<c>Pers.as:1135-1137</c>, <c>UnitPlayer.as:3495-3501</c>).
        /// </summary>
        private void OnCharacterLevelUp(int level)
        {
            _petCompanion?.OnPlayerLevelUp();
        }

        /// <summary>
        /// Every full stat recalculation (perk pick, level-up, inventory change) refreshes the live
        /// pet's <c>UnitPet.setLevel</c> numbers so Empathy / owl implants reach it without a re-summon.
        /// </summary>
        private void OnCharacterStatsRecalculated()
        {
            _petCompanion?.RefreshActivePet();
        }

        private void OnPetPotionEffectStarted(string effectId)
        {
            if (effectId == "potion_shadow" || effectId == "potion_rat")
            {
                _petCompanion?.UncallPet(keepRet: true);
            }
        }

        private void OnPetPotionEffectEnded(string effectId)
        {
            if (effectId == "potion_shadow" || effectId == "potion_rat")
            {
                _petCompanion?.RestoreReturnedPet();
            }
        }

        private void Update()
        {
            HandleAiming();
            UpdateForcedAttack();

            // The per-frame intent: the sampler reads the input devices, folds what they produced into
            // one command for this frame's tick, and pushes it onto the replay tape. The controller
            // never reads the tape back — the same fresh frame goes straight to the executor, which is
            // the wiring fact PlayerCommandConsumptionLintTests pins (the 2026-11-06 lost-jump defect
            // was a read-back between these two lines).
            bool controlActive = ControlActive && !IsDowned;

            bool spellCastHeld = false;
            bool spellHotkeyHeld = false;
            string spellId = null;
            if (_spellCaster != null)
            {
                if (_spellCaster.DefHeld)
                {
                    spellCastHeld = true;
                    spellId = _spellCaster.DefSpellId;
                }
                else if (_spellCaster.TryGetHeldHotkeySpellId(out spellId))
                {
                    spellHotkeyHeld = true;
                }
            }
            ulong spellIdHash = string.IsNullOrEmpty(spellId)
                ? 0UL
                : PFE.Sim.State.SimSnapshotProjectionRules.LootItemKey(spellId, isWeapon: false);
            Vector2 spellTargetWorld = _loadout != null ? _loadout.AimTarget : Vector2.zero;

            LocalPlayerInputSampler.SampledFrame frame = _inputSampler.SampleFrame(
                controlActive: controlActive,
                isWorldPaused: IsWorldPaused,
                zaput: _characterStats != null && _characterStats.zaput != 0,
                aimAngle: _aimAngle,
                weaponKey: CurrentWeaponKey(),
                motorDriven: _locomotion != null,
                commandTick: SimLoop != null ? SimLoop.TickIndex + 1 : 0,
                // The player's own slot from the F-09 context. Single-player has one local slot
                // (index 0); a multiplayer context would resolve this client's slot differently.
                // The seam is that the context is consulted, not that the answer changes today.
                commandSlot: 0,
                // The teleport level is read back off the locomotion so the command carries the
                // POST-telekinesis-steal key state, and the last cursor the camera forwarded.
                teleportHeld: _locomotion != null && _locomotion.IsTeleportHeld,
                teleportCursorPixels: _locomotion != null ? _locomotion.CursorWorldPixels : Vector2.zero,
                spellCastHeld: spellCastHeld,
                spellHotkeyHeld: spellHotkeyHeld,
                spellIdHash: spellIdHash,
                spellTargetWorldX: spellTargetWorld.x,
                spellTargetWorldY: spellTargetWorld.y,
                throwWeaponKey: CurrentThrowWeaponKey());

            _commandExecutor.Execute(in frame, frame.HasCommand ? ResolveCursorWorldPixels() : null);

            if (frame.ArmTakeWindow)
            {
                _autoPickup?.ArmTakeWindow();
            }

            PollSatsLocationExit();

            // Refreshed every frame, before anything reads it: this is the port of AS3's
            // `World.w.loc.celObj`, which `Location.step` recomputes on every frame
            // (Location.as:3371-3394) and `GUI.setCelObj` then draws the floating prompt from
            // (GUI.as:1244-1467). Gated on the same cutscene lock the interact key uses — a script
            // that has taken control must not leave a prompt hanging over an object the player
            // cannot work.
            //
            // The cost is one `Physics2D.OverlapCircleAll` at the cursor per frame, which is what
            // the Oracle's own per-frame object scan costs; it is not a scene walk.
            CurrentInteractTarget = ControlActive && !IsDowned ? FindInteractTarget() : null;

            // Direct interact check (E key or Right-Click), the poll that backs the Interact message
            // stream. Both edges are read, because acting is a hold: AS3 keeps keyAction as a held
            // boolean (set at Ctr.as:699, cleared at :797) and UnitPlayer.as:2115-2135 acts on the
            // false edge by abandoning the action. The press is gated on the cutscene lock — `control
            // off` must also stop the player opening a door mid-script — while the release is
            // deliberately NOT gated, so a lock that lands mid-hold still delivers the abandon and
            // the interactor cannot stay stuck in its "acting" state. The executor dedups the two
            // streams by frame, so the redundancy cannot double-fire.
            _inputSampler.PollLegacyInteractEdges(controlActive);

            // `UnitPlayer.as:2287-2317` — the U pet key: hold > 20 frames sends the pet to the player,
            // release orders it onto an enemy under the cursor (or to the cursor point).
            PollPetCommand(controlActive);

            // AS3 `keyCrack` (default Y, Ctr.as:30 → UnitPlayer.as:2136-2139): the runa/reboot bypass
            // on the object under the cursor.
            PollCrackAction(controlActive);
        }

        private int _petKeyHeldFrames;

        /// <summary>
        /// AS3 <c>crackAction()</c> (<c>UnitPlayer.as:2003-2012</c>, key <c>keyCrack</c> =
        /// <c>Keyboard.Y</c> at <c>Ctr.as:30</c>): use the runa/reboot bypass on the cursor target
        /// when <c>needRuna</c> answers true. The target lookup already enforces the cursor hit and
        /// the action range, which are the oracle's own guards.
        /// </summary>
        private void PollCrackAction(bool controlActive)
        {
            if (!controlActive) return;

            bool pressed = UnityEngine.Input.GetKeyDown(KeyCode.Y) ||
                (UnityEngine.InputSystem.Keyboard.current != null &&
                 UnityEngine.InputSystem.Keyboard.current.yKey.wasPressedThisFrame);
            if (!pressed) return;

            if (CurrentInteractTarget == null) return;
            if (!(CurrentInteractTarget is PFE.Systems.Security.ISecurityObject security)) return;
            if (SimAuthorityContext.PeerRole == SimPeerRole.Client) return;

            PFE.Systems.Security.SecurityGate.TryBypass(
                gameObject, security.ObjectInstance, security.Room);
        }

        private void PollPetCommand(bool controlActive)
        {
            if (_petCompanion == null) return;

            bool held = controlActive && (
                UnityEngine.Input.GetKey(KeyCode.U) ||
                (UnityEngine.InputSystem.Keyboard.current != null &&
                 UnityEngine.InputSystem.Keyboard.current.uKey.isPressed));

            if (held)
            {
                _petKeyHeldFrames++;
                if (!PFE.Systems.Pets.PetRules.IssuesHoldCommand(_petKeyHeldFrames)) return;

                _petKeyHeldFrames = 0;
                PFE.Entities.Pets.PetController pet = _petCompanion.ActivePet;
                if (pet == null) return;

                if (TryPlayerAs3Position(out Vector2 self))
                {
                    (pet.Brain as PFE.Entities.Pets.PetBrain)?.Goto(
                        self.x,
                        self.y - PFE.Systems.Pets.PetRules.CommandAbovePlayerPixels,
                        tempUnmat: true);
                }

                return;
            }

            if (_petKeyHeldFrames > 0)
            {
                PFE.Entities.Pets.PetController pet = _petCompanion.ActivePet;
                PFE.Entities.Pets.PetBrain brain = pet != null ? pet.Brain as PFE.Entities.Pets.PetBrain : null;
                if (brain != null)
                {
                    UnitController enemy = FindEnemyUnderCursor();
                    if (enemy != null && enemy.Faction != Faction)
                    {
                        brain.Atk(enemy);
                    }
                    else if (TryCursorAs3Position(out Vector2 cursorAs3))
                    {
                        brain.Goto(cursorAs3.x, cursorAs3.y);
                    }
                }
            }

            _petKeyHeldFrames = 0;
        }

        private bool TryPlayerAs3Position(out Vector2 as3)
        {
            as3 = default;
            RoomInstance room = CurrentRoom;
            if (room == null) return false;

            Vector2 origin = TileQuery != null ? TileQuery.OriginPixel : Vector2.zero;
            as3 = WorldCoordinates.UnityWorldToAs3RoomLocal(transform.position, origin, room.height);
            return true;
        }

        private bool TryCursorAs3Position(out Vector2 as3)
        {
            as3 = default;
            RoomInstance room = CurrentRoom;
            Vector2? cursorPixels = ResolveCursorWorldPixels();
            if (room == null || !cursorPixels.HasValue) return false;

            Vector2 origin = TileQuery != null ? TileQuery.OriginPixel : Vector2.zero;
            Vector3 cursorWorld = new Vector3(
                cursorPixels.Value.x / TileQueryConstants.UnitToPixel,
                cursorPixels.Value.y / TileQueryConstants.UnitToPixel,
                0f);
            as3 = WorldCoordinates.UnityWorldToAs3RoomLocal(cursorWorld, origin, room.height);
            return true;
        }

        private UnitController FindEnemyUnderCursor()
        {
            if (_mainCamera == null)
            {
                _mainCamera = Camera.main;
                if (_mainCamera == null) _mainCamera = FindFirstObjectByType<Camera>();
            }
            if (_mainCamera == null) return null;

            Vector3 mouseScreen = Input.mousePosition;
            if (!_mainCamera.orthographic)
            {
                mouseScreen.z = -_mainCamera.transform.position.z;
            }
            Vector3 mouseWorld = _mainCamera.ScreenToWorldPoint(mouseScreen);
            mouseWorld.z = 0f;

            Collider2D[] hits = Physics2D.OverlapCircleAll(mouseWorld, CursorHitRadius);
            for (int i = 0; i < hits.Length; i++)
            {
                Collider2D hit = hits[i];
                if (hit == null) continue;

                UnitController unit = hit.GetComponentInParent<UnitController>();
                if (unit != null && unit != this && unit.IsAlive)
                {
                    return unit;
                }
            }

            return null;
        }

        /// <summary>
        /// The cursor in world pixels for this frame, or null when no camera has been resolved yet.
        /// ONLY a real cursor is ever handed over: `SetCursorWorldPixels` disables the telekinesis
        /// controller's own camera fallback, so forwarding a zero placeholder would pin the cursor to
        /// the room origin and make every grab miss — while looking exactly like a range problem.
        /// </summary>
        private Vector2? ResolveCursorWorldPixels()
        {
            if (_mainCamera == null)
            {
                // `_mainCamera` is cached from Camera.main at Awake, so a camera created later leaves
                // it null forever. Retry here; `Camera.main` is cheap and cached by Unity, unlike a
                // scene scan.
                _mainCamera = Camera.main;
            }
            if (_mainCamera == null)
            {
                return null;
            }

            // `Input.mousePosition.z` is always 0, and `ScreenToWorldPoint` reads that z as the
            // DISTANCE IN FRONT OF THE CAMERA. On a perspective camera a z of 0 is the near plane, so
            // the "world point" comes back sitting on the camera — and the camera follows the player,
            // so the cursor silently tracks the player instead of the mouse. Pass the distance to the
            // plane the rooms live on: z = 0. For an orthographic camera this assignment is a no-op.
            Vector3 mouseScreen = Input.mousePosition;
            if (!_mainCamera.orthographic)
            {
                mouseScreen.z = -_mainCamera.transform.position.z;
            }

            Vector3 mouseWorld = _mainCamera.ScreenToWorldPoint(mouseScreen);
            // Convert Unity world units to pixel space
            return new Vector2(
                mouseWorld.x * TileQueryConstants.UnitToPixel,
                mouseWorld.y * TileQueryConstants.UnitToPixel);
        }

        /// <summary>
        /// No-motor fallback: the original Rigidbody2D movement for a hand-built rig that has neither
        /// a <see cref="PlayerLocomotionController"/> nor a <see cref="TilePhysicsController"/>. Kept
        /// on the controller because it writes <c>UnitController</c>-internal state directly.
        /// </summary>
        private void ApplyFallbackMotor(Vector2 input)
        {
            if (input == Vector2.zero)
            {
                _isRunning = false;
                return;
            }

            float targetSpeed = _isRunning ? base._stats.RunSpeed : base._stats.WalkSpeed;
            float acceleration = base._stats.Acceleration * Time.deltaTime * 50f;
            float targetVelocityX = input.x * targetSpeed;
            SetVelocityX(Mathf.MoveTowards(_velocity.x, targetVelocityX, acceleration));
        }

        // HandleMovementInput, DetectHorizontalDoubleTap and DetectDownDoubleTap moved to
        // LocalPlayerInputSampler (thread F): the input read, the gate/zaput shaping, the edge
        // detection, the command build and the tape push are the sampler's "input → intent" half;
        // the motor dispatch half lives in PlayerCommandExecutor.Execute, called from Update.

        /// <summary>
        /// Handle weapon aiming towards mouse cursor.
        /// Original PFE had weapons rotate around the player character.
        /// </summary>
        private void HandleAiming()
        {
            if (!_mouseAiming || _mainCamera == null) return;

            // AS3 `:1164-1176` — the aim block is a THREE-way, and S.A.T.S. is the first arm:
            //   if (sats.que.length > 0)  { celX = que[0].X; celY = que[0].Y }
            //   else if (attackForever)   { if(isrnd(0.05)) celX/celY = a random point in the room }
            //   else                      { celX = World.w.celX; celY = World.w.celY }
            //
            // The queued cell wins over everything, including the `vote` effect: a plan the player
            // has already paid for is not scattered by a panic. It also wins over the pause gate,
            // because a live queue outlives the mode — that is what "accept" means — and the weapon
            // keeps its aim on the queued target until the plan is spent.
            if (_sats != null && _sats.QueueAimWorldUnits.HasValue)
            {
                ApplyAimTarget(_sats.QueueAimWorldUnits.Value);
                return;
            }

            // The world is frozen while an interface is open; a frozen player does not re-aim.
            if (IsWorldPaused) return;

            // AS3 `:1164-1176` — the third read site of `attackForever`, and the one that makes `vote`
            // read as panic rather than as a stuck trigger. The oracle's aim block is a three-way:
            //   if (sats.que.length > 0)  … VATS queue
            //   else if (attackForever)   { if(isrnd(0.05)) celX/celY = a random point in the room }
            //   else                      { celX = World.w.celX; celY = World.w.celY }
            // So while the effect runs the aim point STOPS tracking the cursor: it holds its last value
            // and teleports somewhere random on 5 % of ticks. The `else` arm is not reached at all —
            // this is a freeze plus scatter, not a wobble around the cursor.
            if (_characterStats != null && _characterStats.attackForever > 0)
            {
                if (!_forcedAimValid || UnityEngine.Random.value < ForcedAimScatterChance)
                {
                    _forcedAimTarget = RandomAimPointInCurrentRoom();
                    _forcedAimValid = true;
                }

                ApplyAimTarget(_forcedAimTarget);
                return;
            }

            _forcedAimValid = false;

            Vector3 mouseScreen = Input.mousePosition;
            // Same near-plane trap as the cursor forward in Update above: `Input.mousePosition.z` is 0, which on
            // a perspective camera means "on the camera", not "on the z = 0 plane the rooms live on".
            // Aim then collapses toward the player and the facing is wrong. Pass the plane distance.
            if (!_mainCamera.orthographic)
            {
                mouseScreen.z = -_mainCamera.transform.position.z;
            }

            Vector3 mouseWorld  = _mainCamera.ScreenToWorldPoint(mouseScreen);
            mouseWorld.z = 0f;

            ApplyAimTarget(mouseWorld);
        }

        /// <summary>
        /// Turn a world-space aim point into the facing angle and hand it to the loadout. Split out of
        /// <see cref="HandleAiming"/> so the forced-aim path and the cursor path cannot drift apart.
        ///
        /// <para><b>The angle is measured from the GUN, not from the feet.</b> AS3 computes the
        /// weapon's rotation from its own <c>X/Y</c> toward <c>celX/celY</c>
        /// (<c>Weapon.actions</c>, <c>Weapon.as:1450-1460</c>), and <c>X/Y</c> is the hold point
        /// <c>setWeaponPos</c> just derived — so the round leaves along "gun → cursor". This method
        /// used to measure "feet → cursor" instead, which is a different line: the gun sits up to half
        /// a body-width off the body's centre, and at close range the two directions differ by 3°-7°.
        /// Locally that only tilted the drawn weapon slightly; across the wire it was the whole of
        /// "the host's copy of my rounds lands somewhere else", because <c>AimAngle</c> is the only aim
        /// channel a command carries and the host reconstructs the mount's direction from it. Measuring
        /// it here means the reported angle, the locally fired angle and the host's reconstructed
        /// angle are one number.</para>
        ///
        /// <para><b>Order: target first, then the origin.</b> The hold point is a function of the aim
        /// target (AS3's <c>setWeaponPos</c> reads <c>celX/celY</c> to decide whether the gun reaches
        /// past the snout), so the loadout must know this frame's point before it can answer where the
        /// gun is. The reverse order would measure from last frame's hold point — a frame of lag in
        /// exactly the value that decides the shot's direction.</para>
        private void ApplyAimTarget(Vector3 targetWorld)
        {
            // Push the aim target into the loadout; the controller, the presenter and the hold-point
            // rule below all read it from there.
            _loadout?.SetAimTarget(targetWorld);

            Vector2 origin = transform.position;
            if (_loadout != null && _loadout.TryGetAimOrigin(out Vector2 gunOrigin))
                origin = gunOrigin;

            Vector2 aimDirection = (Vector2)targetWorld - origin;
            _aimAngle = Mathf.Atan2(aimDirection.y, aimDirection.x) * Mathf.Rad2Deg;
        }

        /// <summary>
        /// The equipped weapon as the wire's hash vocabulary, or 0 when unarmed. The loadout is the
        /// authority on what is in hand; nothing equipped (or a loadout-less test rig) hashes to 0,
        /// which both the host stamp and the client's weapon view read as "no weapon".
        /// </summary>
        private ulong CurrentWeaponIdHash()
        {
            string weaponId = _loadout != null ? _loadout.Current?.State.Def?.weaponId : null;
            return string.IsNullOrEmpty(weaponId)
                ? 0UL
                : PFE.Sim.State.SimSnapshotProjectionRules.LootItemKey(weaponId, isWeapon: true);
        }

        /// <summary>
        /// The equipped weapon as the interned key the command uplink carries (protocol v10), or
        /// <c>Uninterned</c> when unarmed or not in this build's weapon table. The host converts the
        /// key back to the content hash at the body boundary; the local capture path keeps sending
        /// the hash itself (<see cref="CurrentWeaponIdHash"/>), so a key the table cannot resolve
        /// degrades to "unarmed" only on the uplink, never on the local avatar.
        /// </summary>
        private ushort CurrentWeaponKey()
        {
            string weaponId = _loadout != null ? _loadout.Current?.State.Def?.weaponId : null;
            return string.IsNullOrEmpty(weaponId)
                ? PFE.Sim.Content.ContentInternTable.Uninterned
                : PFE.Sim.Content.SimWeaponKeyRules.ResolveWeaponKey(
                    ContentInternContext.Weapons, weaponId);
        }

        /// <summary>The grenade-slot weapon as the interned key the command uplink carries (v19), or
        /// Uninterned when the slot is empty / the id is not in this build's weapon table.</summary>
        private ushort CurrentThrowWeaponKey()
        {
            string weaponId = _loadout != null ? _loadout.ThrowWeapon?.State.Def?.weaponId : null;
            return string.IsNullOrEmpty(weaponId)
                ? PFE.Sim.Content.ContentInternTable.Uninterned
                : PFE.Sim.Content.SimWeaponKeyRules.ResolveWeaponKey(
                    ContentInternContext.Weapons, weaponId);
        }

        /// <summary>
        /// The <see cref="IUnitAvatarViewSource"/> the local rig installs on itself, so the shared
        /// capture path replicates aim, weapon and animation without <c>UnitController</c> knowing
        /// where any of them live. Reads its four values live each capture: aim from the controller,
        /// weapon from the loadout, animation state/frame straight off the assembler the
        /// <c>CharacterAnimationDriver</c> is already driving — there is no second write path to
        /// drift from the local view.
        /// </summary>
        private sealed class AvatarViewSource : IUnitAvatarViewSource
        {
            [LocalOnly(Note = "Wiring back-reference; the view source reads the owner's live state, it carries none of its own")]
            private readonly PlayerController _owner;
            [LocalOnly(Note = "View-layer assembler reference, fixed at construction; the animation driver owns the state it reads")]
            private readonly CharacterQuadAssembler _assembler;

            public AvatarViewSource(PlayerController owner, CharacterQuadAssembler assembler)
            {
                _owner = owner;
                _assembler = assembler;
            }

            public float AimAngle => _owner._aimAngle;

            public ulong WeaponIdHash => _owner.CurrentWeaponIdHash();

            public byte AnimStateId =>
                _assembler != null
                    ? PFE.Character.Animation.RemoteAnimStateIds.ToId(_assembler.CurrentState)
                    : PFE.Character.Animation.RemoteAnimStateIds.Unknown;

            public ushort AnimFrame =>
                _assembler != null ? (ushort)Mathf.Clamp(_assembler.CurrentFrame, 0, ushort.MaxValue) : (ushort)0;
        }

        /// <summary>
        /// The <see cref="PlayerCommandExecutor.IPlayerContext"/> the local rig installs on its
        /// executor — the rig-specific services the executor needs that are not components: the
        /// authority gates (cutscene lock is consulted at the call sites in <c>Update</c>, but
        /// <c>attackForever</c> and the S.A.T.S. state gate the discrete actions), S.A.T.S.
        /// invalidation, interact targeting, and the motor-state mirrors that land on
        /// <c>UnitController</c> fields. A host-side body for a remote peer implements the same
        /// interface against Sim state; that is the seam that keeps one execution code path for
        /// local and remote players (thread F).
        /// </summary>
        private sealed class PlayerCommandContext : PlayerCommandExecutor.IPlayerContext
        {
            [LocalOnly(Note = "Wiring back-reference; reads the owner's live state, carries none of its own")]
            private readonly PlayerController _owner;

            public PlayerCommandContext(PlayerController owner)
            {
                _owner = owner;
            }

            public GameObject Self => _owner.gameObject;

            public float AttackForever =>
                _owner._characterStats != null ? _owner._characterStats.attackForever : 0f;

            public bool AttackPossible => _owner.AttackPossible;

            public bool IsDowned => _owner.IsDowned;

            public bool ControlActive => _owner.ControlActive;

            public bool WorldPaused => _owner.WorldPaused;

            public bool IsGrounded => _owner.IsGrounded;

            public bool InBaseRoom => _owner.IsInBaseLand;

            public bool IsLurked => _owner._lurk != null && _owner._lurk.IsLurked;

            public bool IsAlicorn => _owner.IsAlicornForm;

            public bool ActionHeld =>
                _owner._input != null && _owner._input.Interact != null && _owner._input.Interact.IsPressed();

            public bool SatsHasQueuedShots => _owner._sats != null && _owner._sats.HasQueuedShots;

            public bool SatsIsActive => _owner._sats != null && _owner._sats.IsActive;

            public void InvalidateSats(PFE.Systems.Combat.Sats.SatsInvalidationReason reason)
                => _owner.InvalidateSats(reason);

            public PFE.Systems.Interaction.IInteractable FindCursorTarget() => _owner.FindCursorTarget();

            public PFE.Systems.Interaction.IInteractable FindInteractTarget() => _owner.FindInteractTarget();

            public bool BeginOrPerformInteract(PFE.Systems.Interaction.IInteractable target)
                => _owner.BeginOrPerformInteract(target);

            public void MirrorLocomotionState(bool isGrounded, bool isRunning)
            {
                _owner._isGrounded = isGrounded;
                _owner._isRunning = isRunning;
            }

            public void MirrorLegacyGrounded(bool isGrounded) => _owner._isGrounded = isGrounded;

            public void ApplyFallbackMotor(Vector2 processedMoveInput)
                => _owner.ApplyFallbackMotor(processedMoveInput);
        }

        /// <summary>
        /// AS3 <c>celX = Math.random() * loc.limX</c> / <c>celY = Math.random() * loc.limY</c>
        /// (<c>:1172-1173</c>) — a uniformly random point across the room's pixel extent.
        /// </summary>
        /// <remarks>
        /// <b>Built from the documented origin helpers, not from <c>tile * TILE_SIZE</c>.</b>
        /// <c>WorldCoordinates.RoomOriginPixelY</c> returns a room's origin as its <i>bottom edge in
        /// world pixels</i>, and the room extends upward from there, so the rect needs no Y mirror —
        /// unlike the AS3→room-local conversions, which do. The inset is <c>borderOffset</c> tiles on
        /// both axes, the same subtraction <c>UnitNPCController.As3PixelsToRoomLocal</c> makes.
        /// </remarks>
        private Vector3 RandomAimPointInCurrentRoom()
        {
            PFE.Systems.Map.RoomInstance room = CurrentRoom;
            if (room == null)
            {
                // No room resolved: hold the player's own position rather than inventing a target.
                return transform.position;
            }

            float tile = WorldConstants.TILE_SIZE;
            int borderOffset = Mathf.Max(0, room.borderOffset);
            float widthPixels = Mathf.Max(1, room.width - borderOffset) * tile;
            float heightPixels = Mathf.Max(1, room.height - borderOffset) * tile;

            float originPixelX = WorldCoordinates.RoomOriginPixelX(room.landPosition.x, borderOffset);
            float originPixelY = WorldCoordinates.RoomOriginPixelY(room.landPosition.y, borderOffset);

            float pixelX = originPixelX + UnityEngine.Random.Range(0f, widthPixels);
            float pixelY = originPixelY + UnityEngine.Random.Range(0f, heightPixels);

            return new Vector3(
                pixelX / TileQueryConstants.UnitToPixel,
                pixelY / TileQueryConstants.UnitToPixel,
                0f);
        }

        /// <summary>
        /// AS3 <c>UnitPlayer.damage():3253-3268</c> — a psionic hit, applied before any HP logic.
        /// </summary>
        /// <remarks>
        /// <para><b>Why this seam and not <c>OnHitEffectProducers</c>.</b> Every other <c>dopEffect</c>
        /// arm is a generic producer gated on the target's susceptibility, because AS3's
        /// <c>Unit.damage()</c> is. <c>psy</c> is not one of those: it lives in the <i>player's</i>
        /// override, above the <c>loc.train || loc.base</c> early return, with no <c>vulner</c> test and
        /// no <c>dopCh</c> re-roll. Routing it through the generic path would add a resistance gate and
        /// an extra RNG draw the oracle does not have — and would apply it to NPCs, which the oracle
        /// never does.</para>
        ///
        /// <para><b>It never refuses the hit.</b> AS3 runs this block and then continues into the normal
        /// damage body, so <c>false</c> is "not refused". Contrast the alicorn's own <c>damage()</c>
        /// override, whose <c>tr2</c> arm really does <c>return 0</c>.</para>
        /// </remarks>
        bool IDamageContextSink.OnDamageContext(in DamageContext context)
        {
            // AS3 `UnitPlayer.damage():3253-3268` runs the psy roll at the top of the override, before
            // `super.damage()` — whose first statement (`Unit.as:3519`) is `if(this.invulner) return 0;`.
            // So the scripted invulnerability (cutscene control lock) keeps the psy effect and then
            // refuses the hit; the cheat refuses the whole hit, psy included ("full invulnerability").
            if (!_cheatInvulnerable && PsyEffectRules.IsPsyHit(context.DopEffect))
            {
                // The draw is passed, not pre-computed: AS3's second `isrnd()` is conditional, and
                // drawing both up front would shift the RNG stream for every later hit in the tick.
                string effectId = PsyEffectRules.RollEffect(() => UnityEngine.Random.value);
                _unitStats?.Effects?.AddEffect(effectId, 0f);
            }

            // Refusing here is what makes the hit do nothing at all: DamageSystem returns
            // `DamageVerdict.Refused` before armour wear, crit, on-hit status effects, blood, the
            // floating number and knockback. The round still stops, which is AS3's `return 0`.
            if (IsInvulnerable) return true;

            // The Debt pays differently for a boss than for a mob (see CoopDeathRules.DebtCredit), and
            // the landed-damage path has no attacker on it — this pre-hit inspection is the only place
            // the source is still known. One-shot: the damage call that follows consumes it.
            _lastHitFromBoss = IsBossAttacker(context.OwnerId);

            return false;
        }

        /// <summary>
        /// The player's half of the effect-payload entry point — AS3 <c>owner.damage(val, type, null,
        /// true)</c>, which the base <see cref="UnitController.ReportEffectDamage"/> routes through
        /// <c>DamageSystem</c>. The early return covers the unarmoured fallback (no <c>DamageSystem</c>
        /// in the scene), which would otherwise write <c>UnitStats.Damage</c> straight past every gate
        /// above. Radiation elemental ticks, drowning and the bleed/poison/burn effect ticks all arrive
        /// here.
        /// </summary>
        protected override void ReportEffectDamage(float damage, PFE.Data.Definitions.DamageType type)
        {
            if (IsInvulnerable) return;
            base.ReportEffectDamage(damage, type);
        }

        /// <summary>
        /// AS3 <c>UnitPlayer.electroDamage</c> (<c>UnitPlayer.as:3345-3372</c>) — D_SPARK damage from
        /// the electric floor or a metal prop. Routed through <see cref="ReportEffectDamage"/> so the
        /// damage authority applies the same payload path as the floor's own tick.
        /// </summary>
        public void ApplyElectroDamage(float damage, Vector2? sourceRoomLocalPx = null)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            if (damage <= 0f || IsInvulnerable)
            {
                return;
            }

            ReportEffectDamage(damage, PFE.Data.Definitions.DamageType.Spark);
            _pendingSoundService?.Play("electro", transform.position);
        }

        /// <summary>
        /// AS3 <c>UnitPlayer.udarBox</c> override (<c>UnitPlayer.as:3374-3382</c>): after the normal
        /// momentum exchange, a metal (<c>mat == 1</c>) prop contact in a live electric field shocks
        /// the player as well.
        /// </summary>
        protected override void OnPropImpactElectrocution(ObjectInstance prop)
        {
            if (prop == null || prop.GetMaterialCode() != ElectroFieldRule.ConductingMaterial)
            {
                return;
            }

            RoomInstance room = Room;
            if (room == null || room.electroDamage <= 0f)
            {
                return;
            }

            ApplyElectroDamage(room.electroDamage, prop.position);
        }

        /// <summary>
        /// Whether the entity that owns an incoming hit is a boss.
        ///
        /// <para><b>Answered by type, not by a flag on the hit.</b> <c>DamageOutcome</c> carries no
        /// attacker — it is the resolved numbers, not the source — so the only place the source is
        /// still known is the pre-hit <see cref="DamageContext"/>. A lookup that misses (the attacker
        /// died, or the hit came from a hazard with no entity) answers <c>false</c>, which charges the
        /// hit at the ordinary cap: under-crediting a hazard is harmless, over-crediting it would let a
        /// fire clear a Debt in one tick.</para>
        /// </summary>
        private static bool IsBossAttacker(PFE.Core.Ids.EntityId ownerId)
        {
            if (!ownerId.IsValid) return false;

            PFE.Core.Ids.IEntityRegistry registry = PFE.Core.RuntimeEntityIdContext.Registry;
            if (registry == null) return false;

            return registry.TryGetEntity<PFE.Entities.Enemies.Bosses.BossController>(ownerId, out _);
        }

        /// <summary>
        /// AS3 <c>UnitPlayer.as:1507-1516</c> — the <c>vote</c> effect's forced attack.
        ///
        /// <para><b>What the oracle does.</b> <c>attackForever</c> does not hold the fire button; it
        /// drives <c>autoAttack</c>, and <c>autoAttack</c> is what the fire gate reads:
        /// <c>if((ctr.keyAttack || autoAttack) &amp;&amp; …)</c> (<c>:2318</c>). While
        /// <c>attackForever &gt; 0</c> the oracle flips <c>autoAttack</c> at 10 % per tick — so the
        /// player stutters between firing and not firing rather than holding the trigger — and the
        /// instant <c>attackForever</c> clears it forces <c>autoAttack = 0</c>.</para>
        ///
        /// <para><b>Why the loadout is driven directly instead of through
        /// <see cref="PlayerCommandExecutor.AttackEdge"/>.</b> That path first tries to interact with whatever is
        /// under the cursor. AS3's <c>autoAttack</c> substitutes for <c>keyAttack</c> at the <i>weapon</i>
        /// gate, which sits below the interact decision — a panicking player who happens to be pointing
        /// at a door should keep firing, not open it.</para>
        /// </summary>
        private void UpdateForcedAttack()
        {
            if (_characterStats == null)
            {
                return;
            }

            // A cutscene or a modal panel owns the input; do not let a status effect fire through it.
            // The effect keeps ticking, it simply cannot act until control returns.
            if (!ControlActive)
            {
                return;
            }

            if (_characterStats.attackForever > 0)
            {
                // `if(isrnd(0.1)) this.autoAttack = 1 - this.autoAttack;` (`:1509-1512`).
                if (UnityEngine.Random.value < AutoAttackFlipChance)
                {
                    _characterStats.autoAttack = 1 - _characterStats.autoAttack;
                }
            }
            else
            {
                // `else { this.autoAttack = 0; }` (`:1514-1517`).
                _characterStats.autoAttack = 0;
            }

            bool forced = _characterStats.autoAttack != 0;
            if (forced == _forcedAttackActive)
            {
                return;
            }

            _forcedAttackActive = forced;

            if (forced)
            {
                // `atkPoss` is on the same `&&` chain as `keyAttack || autoAttack` (:2318), so a
                // shadow-potioned player cannot be made to fire by the `vote` effect either.
                if (AttackPossible)
                {
                    _loadout?.BeginAttack();
                }
            }
            else if (_input == null || !_input.IsAttackHeld)
            {
                // Release only when the player is not holding the button themselves: AS3's gate is
                // `keyAttack || autoAttack`, so the forced term clearing must not cancel a real hold.
                _loadout?.EndAttack();
            }
        }

        // ── Identity ──────────────────────────────────────────────────────────

        /// <summary>
        /// The player is player-controlled. AS3's <c>Unit.player</c>.
        ///
        /// <para><b>This was a latent lie until now:</b> <c>UnitController.IsPlayer</c> is
        /// <c>virtual … => false</c> and nothing overrode it, so every unit — the player included —
        /// reported <c>false</c>. Nothing in production read it, which is why it never showed, but
        /// AS3 branches on <c>_loc1_.player</c> in the explosion path
        /// (<c>weapon/Bullet.as:782</c>, <c>:817</c>) and that branch is exactly where the player's
        /// own-explosion multiplier lives.</para>
        /// </summary>
        public override bool IsPlayer => true;

        /// <summary>
        /// The player's faction. AS3 sets this in code, not in data — <c>UnitPlayer.as:385</c>
        /// <c>fraction = F_PLAYER</c> — because <c>littlepip</c> carries no <c>fraction</c> attribute
        /// in <c>AllData.as</c> at all. Overriding here rather than writing <c>Stats.fraction</c>
        /// keeps the shared <c>UnitDefinition</c> asset untouched.
        /// </summary>
        public override PFE.Data.Definitions.FactionType Faction => PFE.Data.Definitions.FactionType.Player;

        /// <summary>
        /// The character this player is playing — name plus appearance. <c>null</c> until somebody
        /// writes one, which is the honest state both for a save that predates identity and for a
        /// headless test rig.
        /// </summary>
        public CharacterProfile Character => _character;

        /// <summary>
        /// Whether a character has been established — the latch <see cref="ApplyCharacter"/> honours.
        /// </summary>
        public bool HasCharacter => _character != null;

        /// <summary>
        /// Establish or replace the player's character, and push its appearance onto the rig.
        ///
        /// <para><b>First writer wins by default.</b> Two systems legitimately want to set this: the
        /// new-game hand-off (the menu's chosen name and body) and the save loader (what was stored).
        /// Both fire on a load — loading a map re-runs the spawn path, and the save restores
        /// afterwards — so an unconditional write would let the later, emptier one win and turn a
        /// loaded pony back into the default grey one. Refusing the second write makes the order
        /// irrelevant; <paramref name="overwrite"/> is the explicit opt-in for a genuine replacement
        /// (a roster swap, or re-entering the customisation dialog mid-session).</para>
        ///
        /// <para><b>Why the appearance is pushed from here rather than read by the view.</b>
        /// <c>PlayerCharacterVisual</c> runs at execution order -150 and sets the rig up in its own
        /// <c>Awake</c> — i.e. <i>before</i> this controller's <c>Awake</c> (order 0) has created
        /// anything. It therefore cannot ask for a character that does not exist yet, and the
        /// controller has to hand it one afterwards. <see cref="PlayerCharacterVisual.ApplyAppearance"/>
        /// had no caller at all before this, which is exactly why a loaded save drew the default
        /// body.</para>
        /// </summary>
        /// <returns>True when the profile was applied; false when it was refused or null.</returns>
        public bool ApplyCharacter(CharacterProfile profile, bool overwrite = false)
        {
            if (profile == null)
            {
                return false;
            }

            if (_character != null && !overwrite)
            {
                return false;
            }

            if (_character == null)
            {
                // Clone, not the reference: the caller keeps its own instance (the roster, or a save
                // held in memory) and a later edit there must not retroactively restyle the character
                // that is already in play.
                _character = profile.Clone();
            }
            else
            {
                // Overwrite in place so anything holding the reference sees the change.
                _character.CopyFrom(profile);
            }

            // The same name, in the one place dialogue reads it: AS3's `World.w.pers.persName`,
            // substituted for `@lp` in a line (Res.as:310). Ten shipped lines address the player that
            // way, and the static was documented as "can be overwritten once a save is loaded" while
            // nothing ever wrote it — so every NPC called the player Littlepip whatever the menu or the
            // save said. Written here rather than at each of the three entry points because this method
            // is the single writer for identity.
            PFE.Systems.Units.ReplicCatalog.PlayerName = _character.DisplayNameOrFallback();

            PushCharacterToVisual();
            return true;
        }

        /// <summary>
        /// Claim the one-shot right to apply this body's starting sheet and bag.
        ///
        /// <para><b>Returns false on every call after the first.</b> The caller uses it as a gate rather
        /// than a flag so the check and the claim cannot be separated: a caller that read a property and
        /// then set it would be correct only until two spawn paths ran in the same frame, which is
        /// exactly what a scene load plus a land restore can do.</para>
        /// </summary>
        public bool TryMarkCharacterSeeded()
        {
            if (_characterSeedApplied)
            {
                return false;
            }

            _characterSeedApplied = true;
            return true;
        }

        /// <summary>Whether this body has already been seeded (read-only view of the latch).</summary>
        public bool CharacterSeedApplied => _characterSeedApplied;

        /// <summary>
        /// Hand the current appearance to the rig. Resolved lazily and allowed to be missing: the
        /// harnesses drive this controller with no visual at all, and a missing sprite is not a reason
        /// to fail a spawn.
        /// </summary>
        void PushCharacterToVisual()
        {
            if (_character == null)
            {
                return;
            }

            if (_characterVisual == null)
            {
                // includeInactive: a spawner that builds the body disabled and enables it later still
                // has a visual to push onto, and the visual keeps the value for its own Awake.
                _characterVisual = GetComponentInChildren<PlayerCharacterVisual>(true);
            }

            if (_characterVisual == null)
            {
                Debug.LogWarning(
                    "[PlayerController] No PlayerCharacterVisual under the player, so the chosen " +
                    "appearance cannot be shown. The character is still stored — only the sprite is " +
                    "affected.", this);
                return;
            }

            _characterVisual.ApplyAppearance(_character.Appearance);
        }

        /// <summary>
        /// AS3 <c>UnitPlayer.levit &gt; 0</c> (<c>unit/UnitPlayer.as:1113-1116</c>) — levitation is one of
        /// the two per-tick <c>demask</c> writers, so it reaches perception the same way the fast-move
        /// raise does. Read from the locomotion controller, which owns the state; null is legal before
        /// <c>Awake</c> wires it and means "not levitating".
        /// </summary>
        protected override bool StealthLevitatingSource => _locomotion != null && _locomotion.IsLevitating;

        /// <summary>
        /// AS3 <c>UnitPlayer.teleObj</c> (<c>unit/UnitPlayer.as:1239-1242</c>) — the other per-tick
        /// <c>demask</c> writer. Held telekinetically, the player is revealed as plainly as a levitating
        /// one; the state ends when the object is dropped or thrown.
        /// </summary>
        protected override bool StealthTelekinesisSource => _telekinesis != null && _telekinesis.IsHoldingObject;

        /// <summary>
        /// AS3 <c>Pers.visiMult</c> — the armour/perk concealment multiplier, and the first of the two
        /// channels <c>potion_shadow</c> needs.
        ///
        /// <para><b>Why the player and not the base class.</b> <c>visiMult</c> is a <c>Pers</c> field
        /// (<c>Pers.as:305</c>) with no unit-side counterpart, so only the player stack can answer it.
        /// The base class was neutral on purpose ("overridden by the player once the Armor.sneak
        /// channel exists"); this override is that channel's first half, and it is what makes
        /// <c>potion_shadow</c>'s <c>visiMult ×0</c> actually hide anything — the demask floor
        /// (<c>UnitPlayer.as:1100-1102</c>) and the move-suspicion term (<c>:3124</c>) both read it.
        /// </para>
        /// </summary>
        protected override float StealthVisiMultSource =>
            _characterStats != null ? _characterStats.visiMult : base.StealthVisiMultSource;

        /// <summary>
        /// AS3 <c>Unit.stealthMult</c> for the player — the second half of <c>potion_shadow</c>, and
        /// the cloak's own value.
        ///
        /// <para><b>This was the port's recorded "stealth does not reach perception" gap.</b> The hook
        /// existed with the comment "nothing overrides it today"; the stat it was meant to read
        /// (<c>CharacterStats.stealthMult</c>) was written by the <c>stealth</c> effect and by
        /// <c>potion_shadow</c> (<c>×0.01</c>) and read by nothing. With this override the value
        /// reaches <c>StealthMath.Tick</c>, which is where AS3's
        /// <c>visibility × stealthMult × visMult + demask</c> formula already lives — and
        /// <c>stealthMult &lt; 0.5</c> also deletes the point-blank tier (<c>UnitPlayer.as:1129</c>).
        /// </para>
        /// </summary>
        protected override float StealthMultSource =>
            _characterStats != null ? _characterStats.stealthMult : base.StealthMultSource;

        /// <summary>
        /// "Is the tile at this absolute AS3 pixel position lurk floor" — the predicate
        /// <c>LurkMath.FlankTilesLurk</c> calls (<c>unit/UnitPlayer.as:3036</c>:
        /// <c>loc.getAbsTile(X - 20, Y - 10).lurk</c>).
        ///
        /// <para><b>Why the conversion is <c>(x, -y)</c> and nothing else.</b> The two coordinate
        /// systems are mirrors: AS3's Y runs down, the port's runs up, and the port mirrors the whole
        /// land grid vertically (<c>WorldCoordinates.LandRowToWorldPixelY</c>). Whatever constant that
        /// mirror introduces, it cancels when the point is expressed <i>relative to the player</i>,
        /// whose own AS3 position is <c>(p.x·100, −p.y·100)</c> — so an absolute AS3 point maps to
        /// <c>(x, −y)</c> world pixels. Deriving it this way rather than from a global formula is
        /// deliberate: the constant is not observable from the player, and the project's rule is a
        /// mirror, never a floor.</para>
        ///
        /// <para><b>Room-local, not world.</b> <see cref="RoomInstance.GetTileAt"/> indexes the room's
        /// own array, so the room origin comes off. Skipping that is correct only for a room at land
        /// (0,0) — the classic "looks fine in every test built on an origin room".</para>
        /// </summary>
        private bool TileIsLurk(float as3X, float as3Y)
        {
            RoomInstance room = CurrentRoom;
            if (room == null || room.tiles == null)
            {
                return false;
            }

            float originX = WorldCoordinates.RoomOriginPixelX(room.landPosition.x, room.borderOffset);
            float originY = WorldCoordinates.RoomOriginPixelY(room.landPosition.y, room.borderOffset);

            TileData tile = room.GetTileAt(new Vector2(as3X - originX, -as3Y - originY));
            return tile != null && tile.lurk != 0;
        }

        /// <summary>
        /// AS3 <c>Pers.sneakLurk</c> for the player — the flat subtraction from the suspicion
        /// contribution while lurking, and a fifth of it while crouched
        /// (<c>UnitPlayer.as:3125</c>, <c>:3131</c>).
        ///
        /// <para><b>Read from the stat, not the constant.</b> The base hook answers the declaration
        /// value (5); the value that actually applies in the oracle is the sneak skill's
        /// <c>2.5 + 0.5·tier</c> (<c>AllData.as:5281</c>, an assignment, so it always runs). Leaving
        /// the base value in place would have made lurking twice as strong as the original at tier 0
        /// and scale with nothing.</para>
        /// </summary>
        protected override float SneakLurkSource =>
            _characterStats != null ? _characterStats.sneakLurk : base.SneakLurkSource;

        /// <summary>
        /// AS3 <c>UnitPlayer.lurked</c> — whether the player is holding cover. Set by the lurk verb
        /// (tap Up while standing still, <c>UnitPlayer.as:2913-2916</c>) and cleared by the per-tick
        /// exit block (<c>:1038-1055</c>).
        /// </summary>
        protected override bool StealthLurkedSource => _lurk != null && _lurk.IsLurked;

        /// <summary>
        /// AS3 <c>Unit.isSit</c> — crouched. The port keeps this latch on the locomotion controller
        /// (<c>PlayerLocomotionController.IsCrouching</c>), which is where the hold debounce, the roll
        /// and the low-ceiling override live.
        ///
        /// <para>It reaches the stealth model only as the <c>sneakLurk / 5</c> subtraction — crouching
        /// does <b>not</b> halve <c>visibility</c> or zero <c>detecting</c>, so it is not a substitute
        /// for taking cover.</para>
        /// </summary>
        protected override bool StealthSitSource => _locomotion != null && _locomotion.IsCrouching;

        /// <summary>
        /// AS3 <c>Unit.noiseRun</c> for the player — the stat, not the definition.
        ///
        /// <para>The oracle has one field and the sneak skill writes it
        /// (<c>&lt;sk id='noiseRun' v0='300' vd='-60'/&gt;</c>, applied through
        /// <c>Pers.setSkillParam</c>'s <c>gg[id]</c> branch). The port kept the stat on
        /// <c>CharacterStats</c> and the definition value on the unit, so the stat was dead — and
        /// <c>potion_shadow</c>/<c>potion_rat</c>'s <c>noiseRun ×0</c> with it. 300 at sneak tier 0 is
        /// the oracle's own value, louder than the 200 declaration default.</para>
        /// </summary>
        public override int NoiseRun =>
            _characterStats != null ? Mathf.RoundToInt(_characterStats.noiseRun) : base.NoiseRun;

        /// <summary>
        /// AS3 <c>Unit.activateTrap</c> for the player — the shadow and rat potions multiply it to
        /// <b>0</b>, which is what lets them walk over mines without arming them
        /// (<c>Mine.as:315</c>, <c>Trap.as:156</c>).
        /// </summary>
        public override int ActivateTrap =>
            _characterStats != null ? _characterStats.activateTrap : base.ActivateTrap;

        /// <summary>
        /// AS3 <c>Unit.allVulnerMult</c> for the player — the <c>Pers</c> half of the field, which the
        /// base class cannot reach.
        ///
        /// <para><b>Derived, so the setter is a no-op.</b> Nothing writes this on the player: the
        /// alicorn shield and a pet write it on their own controllers, and the player's value is
        /// recomputed from identity by <c>CharacterStats.RecalculateStats</c> on every stat change.
        /// Keeping it settable would invite a second writer and a second truth — the exact shape the
        /// base class's comment warns about.</para>
        /// </summary>
        public override float AllVulnerabilityMultiplier
        {
            get => _characterStats != null ? _characterStats.allVulnerMult : base.AllVulnerabilityMultiplier;
            set { }
        }

        /// <summary>
        /// AS3 <c>UnitPlayer.atkPoss</c> — <b>false</b> makes every attack arm refuse.
        ///
        /// <para>The oracle declares it on the player only (<c>UnitPlayer.as:205</c>) and seeds it
        /// from <c>Pers.defaultParams</c> (<c>Pers.as:889</c>), so it is a <c>Pers</c> field with no
        /// unit-side counterpart — the base class cannot answer it, exactly like
        /// <see cref="StealthVisiMultSource"/>. <c>potion_shadow</c> and <c>potion_rat</c> set it to
        /// 0 (<c>AllData.as:6152</c>, <c>:6191</c>); nothing else in the game writes it.</para>
        ///
        /// <para><b>Read as "not zero", not "&gt; 0".</b> <c>Pers.setSkillParam</c>'s plain
        /// <c>gg[id] = v</c> branch assigns, so a hypothetical negative would still be "attack
        /// possible" in the oracle's <c>if(this.atkPoss)</c> truthiness test — matching that here
        /// keeps the port honest if a mod ever authors one.</para>
        /// </summary>
        public bool AttackPossible => _characterStats == null || _characterStats.atkPoss != 0;

        /// <summary>
        /// AS3 <c>World.w.loc.base</c> — the player is standing in a base land (safe room).
        ///
        /// <para><b>Why a land flag and not a room flag.</b> <c>loc</c> is the land, not the room, and
        /// the oracle's base definition lives on the land's <c>tip</c> (<c>CampaignManager.IsBaseLandTip</c>).
        /// The per-room geometry carries no such bit, so asking the room would invent one.</para>
        ///
        /// <para><b>No campaign means "not base".</b> Between lands there is no <c>loc</c> at all, and
        /// the oracle's own guards start with <c>World.w.loc &amp;&amp;</c>; the punch gate treats that as
        /// "not in a safe room" rather than locking the hooves out mid-boot.</para>
        /// </summary>
        public bool IsInBaseLand
        {
            get
            {
                PFE.Systems.Campaign.CampaignManager campaign =
                    _pendingCampaign ?? PFE.Systems.Campaign.CampaignManager.Current;
                return campaign != null && campaign.IsCurrentLandBase;
            }
        }

        /// <summary>
        /// Apply damage to the player.
        /// Overrides base implementation to add player-specific death handling.
        /// </summary>
        public override void TakeDamage(float damage)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);

            // AS3 `Unit.damage():3519-3522` — `if(this.invulner) return 0;` is the first statement of
            // the base body. Nothing is subtracted, no organ is touched and the Debt is not credited.
            if (IsInvulnerable) return;

            // While downed the body is untouchable: the bleedout is the timer that decides this death,
            // and a hit that killed a downed player outright would make the ten seconds decorative.
            // The Debt still pays for the hit — standing in fire is supposed to be how it clears.
            if (_coopPhase == CoopDownedPhase.Downed)
            {
                CreditDebt(damage, _lastHitFromBoss);
                _lastHitFromBoss = false;
                return;
            }

            // Call base implementation (handles UnitStats damage and death check)
            base.TakeDamage(damage);

            CreditDebt(damage, _lastHitFromBoss);
            _lastHitFromBoss = false;

            if (_characterStats != null &&
                PFE.Sim.RPG.AlicornArmorRules.OrganDamageApplies(_isAlicornForm))
            {
                _characterStats.ApplyOrganDamage(damage);
            }

            TryBarkPlayerDamaged(damage);

            // Player-specific damage feedback
            // TODO: Trigger damage feedback (screen shake, flash, etc.)
        }

        public override bool ApplyDamage(in DamageOutcome outcome)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);

            // AS3 `Unit.damage():3519-3522`: an invulnerable target takes nothing and breaks nothing.
            if (IsInvulnerable) return false;

            if (_coopPhase == CoopDownedPhase.Downed)
            {
                CreditDebt(outcome.HpDamage, _lastHitFromBoss);
                _lastHitFromBoss = false;
                return false;
            }

            bool broke = base.ApplyDamage(outcome);

            CreditDebt(outcome.HpDamage, _lastHitFromBoss);
            _lastHitFromBoss = false;

            // UnitPlayer.as:3337-3341 — while the armour is worn the organ and blood pools take no
            // damage at all; the only death left is the health bar reaching zero. Without this gate
            // an organ (sized from inMaxHP, not the armour's x5 maxhp) reaches zero and Pers.die()
            // ends the run with the main bar still well above zero.
            if (_characterStats != null && outcome.HpDamage > 0f &&
                PFE.Sim.RPG.AlicornArmorRules.OrganDamageApplies(_isAlicornForm))
            {
                _characterStats.ApplyOrganDamage(outcome.HpDamage, (int)outcome.DamageType);
            }

            TryBarkPlayerDamaged(outcome.HpDamage);
            return broke;
        }

        // ── Speech ──────────────────────────────────────────────────────────────

        /// <summary>
        /// The player's voice set — <c>UnitPlayer.as:350</c> <c>id_replic = "pip"</c>, set in the
        /// constructor because the player has no <c>&lt;unit&gt;</c> row in <c>AllData</c> at all.
        /// </summary>
        public override string ReplicaId => "pip";

        /// <summary>The last line the player said — <c>UnitPlayer.prev_replic</c> (<c>:307</c>).</summary>
        [Authoritative(Note = "AS3 prev_replic no-repeat speech state; host-owned Sim truth (F-02)")]
        private string _prevReplic;

        /// <summary>
        /// <c>UnitPlayer.replic</c> (<c>UnitPlayer.as:4967-4995</c>) — the player's own speech path,
        /// which differs from the generic unit's in four ways and every one of them is visible.
        /// </summary>
        /// <remarks>
        /// <para><b>1. No <c>dam</c>/<c>die</c> window rolls.</b> The generic <c>replic</c> zeroes the
        /// cooldown on a 5 %/50 % roll; the player's version has no such arm. Its damage gate lives at
        /// the <i>call site</i> instead and is proportional to the hit —
        /// <c>if(_loc6_ / maxhp &gt; 0.1 &amp;&amp; isrnd(_loc6_ / maxhp))</c>
        /// (<c>UnitPlayer.as:3327-3330</c>) — so a scratch never makes her flinch and a rocket always
        /// does. See <see cref="TryBarkPlayerDamaged"/>.</para>
        ///
        /// <para><b>2. A shorter cooldown.</b> <c>75 + random*30</c> instead of the generic
        /// 110 + random*150. The player comments on what happens to her far more often than a raider
        /// does, and this is the number that decides it.</para>
        ///
        /// <para><b>3. No repeats.</b> If the drawn line equals the previous one the oracle draws
        /// <i>again</i>, and only gives up if the second draw also matches. That is why the player never
        /// says "Ouch!" twice in a row even though the table has nine <c>dam</c> lines.</para>
        ///
        /// <para><b>4. Female forms, always.</b> The call passes <c>msex = false</c> literally, rather
        /// than reading the unit's <c>sex</c> attribute — Littlepip is the protagonist, and the
        /// <c>#male|female#</c> splice must take the female half whatever the (nonexistent) row says.</para>
        ///
        /// <para><b>And the bubble is <c>replic2</c>.</b> Same text, 90 px above the feet instead of
        /// 110, with a ±10 px jitter instead of ±25 (<c>:4990-4993</c>).</para>
        /// </remarks>
        public override bool TryReplic(PFE.Sim.Units.ReplicKind kind)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            if (!IsAlive || !isActiveAndEnabled) return false;
            if (kind == PFE.Sim.Units.ReplicKind.None) return false;
            if (_replicCooldown > 0) return false;

            _replicCooldown = 75 + (int)(UnityEngine.Random.value * 30f);

            bool matureFilter = PFE.UI.PipBuck.PipTextTable.MatureContentFilter;
            string playerName = PFE.Systems.Units.ReplicCatalog.PlayerName;

            if (!PFE.Systems.Units.ReplicCatalog.Shared.TryResolve(
                    "pip", kind, UnityEngine.Random.value, male: false, matureFilter, playerName, out string text))
            {
                return false;
            }

            // One retry on a repeat, then give up — `UnitPlayer.as:4982-4989`.
            if (text == _prevReplic)
            {
                if (!PFE.Systems.Units.ReplicCatalog.Shared.TryResolve(
                        "pip", kind, UnityEngine.Random.value, male: false, matureFilter, playerName,
                        out string retry))
                {
                    return false;
                }

                if (retry == _prevReplic) return false;
                text = retry;
            }

            _prevReplic = text;
            PFE.Systems.Units.UnitBarkFeed.Emit(transform.position, text, player: true, UnityEngine.Random.value);
            return true;
        }

        /// <summary>
        /// The player's damage bark — <c>if(_loc6_ / maxhp &gt; 0.1 &amp;&amp; isrnd(_loc6_ / maxhp))
        /// this.replic("dam");</c> (<c>UnitPlayer.as:3327-3330</c>).
        /// </summary>
        /// <param name="dealt">The HP damage the hit actually took, after armour and resistance.</param>
        private void TryBarkPlayerDamaged(float dealt)
        {
            float maxHp = MaxHealth;
            if (maxHp <= 0f || dealt <= 0f) return;

            float fraction = dealt / maxHp;
            if (fraction <= 0.1f) return;
            if (!PFE.Sim.Units.ReplicRules.IsRandom(UnityEngine.Random.value, fraction)) return;

            TryReplic(PFE.Sim.Units.ReplicKind.Dam);
        }

        // Organ trauma can fire more than once (each of head/torso/legs/blood is checked), and a
        // dead player must not run the death path repeatedly.
        [Authoritative(Note = "Once-only organ-death latch; host-owned Sim truth (F-02)")]
        private bool _characterDeathHandled;

        /// <summary>Once-only latch for the hardcore death save. Local bookkeeping, but it is written
        /// from an [Authoritative] path (<see cref="OnDeath"/>), so it is marked like its neighbour.</summary>
        [Authoritative(Note = "Once-only hardcore death save latch")]
        private bool _hardcoreDeathSaved;

        // AS3 `Pers.die()` sets `gg.sost = 3` (via `die(10)` or directly if already dying), which
        // routes `World.ggDieStep()` at `t_die == 150` to Base Camp (`rbl`) instead of a checkpoint.
        [Authoritative(Note = "Whether the current death escalated to sost = 3 base-camp evacuation")]
        private bool _pendingOrganEvacuation;

        // AS3 `Pers.hardcore` — "We live once" permadeath rule flag.
        [Authoritative(Note = "AS3 Pers.hardcore one-life mode flag")]
        private bool _isHardcoreRun;

        // AS3 `World.w.alicorn` — true only during the final Stable Pi / Thunderhead alicorn-armor
        // sequence (`stablePi4` → `vse`), which is the sole gameplay path to `gameover` / `end_bad`.
        [Authoritative(Note = "AS3 World.w.alicorn final-sequence alicorn armor state")]
        private bool _isAlicornForm;

        /// <summary>AS3 <c>Pers.hardcore</c> — true only when the run was started with "We live once".</summary>
        public bool IsHardcoreRun => _isHardcoreRun;

        /// <summary>Sets <see cref="IsHardcoreRun"/> (seeded from <c>NewGameRuleFlags.WeLiveOnce</c> at boot).</summary>
        public void SetHardcoreRun(bool hardcore)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            _isHardcoreRun = hardcore;
        }

        /// <summary>AS3 <c>World.w.alicorn</c> — true only during the Stable Pi / Thunderhead alicorn sequence.</summary>
        public bool IsAlicornForm => _isAlicornForm;

        /// <summary>Sets <see cref="IsAlicornForm"/> (AS3 <c>alicornOn</c>/<c>alicornOff</c>).</summary>
        public void SetAlicornForm(bool active)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            _isAlicornForm = active;
        }

        // ── Dev cheat: full invulnerability ──────────────────────────────────────

        /// <summary>
        /// The dev-console <c>god</c> / F2-cheats "Full Invulnerability" toggle.
        ///
        /// <para><b>Why a dedicated bit rather than AS3's <c>World.w.godMode</c>.</b> The oracle's
        /// <c>godMode</c> only restores HP after a hit, skips armour wear and organ damage, and refuses
        /// <c>die()</c> — the player is still targeted, knocked back, disoriented and radiated. This
        /// cheat is the port's "full" form: it folds into <see cref="IsInvulnerable"/> (so the AI stops
        /// selecting the player, knockback is skipped and the radiation ticker's <c>invulnerable</c>
        /// arm closes), and the damage/death entry points below refuse the hit outright. The scripted
        /// cutscene bit (<see cref="UnitController.RuntimeInvulnerable"/>) stays separate because
        /// <c>PlayerScriptControlLock</c> clears it on <c>control on</c>; a cheat that a cutscene
        /// ending would switch off is not a cheat.</para>
        /// </summary>
        [LocalOnly(Note = "Dev cheat: full player invulnerability toggle; local debug state, never replicated")]
        private bool _cheatInvulnerable;

        /// <summary>Whether the full-invulnerability cheat is on.</summary>
        public bool IsCheatInvulnerable => _cheatInvulnerable;

        /// <summary>
        /// Turns the full-invulnerability cheat on or off.
        ///
        /// <para>Turning it on while the body is downed also stands it back up: a downed player is held
        /// alive at 1 HP and bleeds out on a timer that no damage gate touches. No Debt is charged —
        /// the Debt is paid by taking damage, which this cheat refuses.</para>
        /// </summary>
        public void SetCheatInvulnerable(bool active)
        {
            _cheatInvulnerable = active;

            if (!active) return;

            if (_coopPhase == CoopDownedPhase.Downed)
            {
                _coopPhase = CoopDownedPhase.Alive;
                _bleedoutTicksLeft = 0;
                IsDownedState = false;

                UnitStats stats = Stats;
                if (stats != null && stats.CurrentHp.Value < CoopDeathRules.DownedHp)
                {
                    stats.CurrentHp.Value = CoopDeathRules.ReviveHealth(stats.MaxHp.Value);
                }
            }
        }

        /// <summary>
        /// AS3 <c>Unit.invulner</c> for the player: the scripted runtime bit, the authored flag, or the
        /// full-invulnerability cheat. Every reader of <see cref="UnitController.IsInvulnerable"/> —
        /// enemy target selection, pet targeting, knockback, the radiation ticker — sees the cheat
        /// through this override without needing a second check.
        /// </summary>
        public override bool IsInvulnerable => _cheatInvulnerable || base.IsInvulnerable;

        // ── Co-op death: downed, bleedout, revive, Debt, reroll ─────────────────

        /// <summary>Where this body is in the co-op death model. Single player never leaves
        /// <see cref="CoopDownedPhase.Alive"/> — <see cref="TryEnterCoopDowned"/> refuses when the
        /// session has one player, which is what keeps the oracle's death paths untouched.</summary>
        [Authoritative(Note = "Co-op downed phase; host-owned")]
        private CoopDownedPhase _coopPhase;

        /// <summary>Ticks left before the bleedout resolves. Host-owned; the countdown itself is
        /// driven by <c>PlayerCoopDeathTicker</c> at <c>SimTickOrder.PlayerMotor</c>.</summary>
        [Authoritative(Note = "Co-op bleedout countdown; host-owned")]
        private int _bleedoutTicksLeft;

        /// <summary>Debt damage absorbed since the last revive. Host-owned; only the fraction reaches
        /// the wire (<c>SimUnitState.DebtProgress</c>).</summary>
        [Authoritative(Note = "Co-op Debt absorbed so far; host-owned")]
        private float _debtCredited;

        /// <summary>The Debt total this revive has to absorb. Host-owned.</summary>
        [Authoritative(Note = "Co-op Debt total; host-owned")]
        private float _debtRequired;

        /// <summary>Whether the hit being applied right now came from a boss — set by
        /// <see cref="IDamageContextSink.OnDamageContext"/> and consumed once by the damage path.
        /// Boss hits pay their whole damage into the Debt; ordinary hits are capped.</summary>
        [Authoritative(Note = "One-shot flag for the current hit's source; host-owned")]
        private bool _lastHitFromBoss;

        /// <summary>Where this body is in the co-op death model.</summary>
        public CoopDownedPhase CoopPhase => _coopPhase;

        /// <summary>Whether this body is on the floor waiting for a teammate. On a client the host's
        /// copy is the authority, so the mirrored <c>IsDown</c> flag also answers true while the local
        /// prediction catches up.</summary>
        public bool IsDowned => _coopPhase == CoopDownedPhase.Downed || IsDownedState;

        /// <summary>Ticks left in the bleedout, for the HUD and for readbacks.</summary>
        public int BleedoutTicksLeft => _bleedoutTicksLeft;

        /// <summary>Whether a Debt is currently on this character — the gate on a second revive.</summary>
        public bool HasDebt => DebtProgressState > 0;

        /// <summary>0…1, the share of the Debt already paid. 1 when there is none.</summary>
        public float DebtPaidFraction
        {
            get
            {
                byte progress = DebtProgressState;
                return progress <= 0 ? 1f : 1f - progress / 255f;
            }
        }

        /// <summary>
        /// The tick the co-op death model runs on: hold the downed body at
        /// <see cref="CoopDeathRules.DownedHp"/> and count the bleedout down.
        ///
        /// <para><b>Why the hold is here and not in the damage path.</b> Four separate drains can take
        /// a body below zero — a hit, radiation, drowning, a wound — and each has its own entry point.
        /// Clamping in one tick is the only version that cannot miss a fifth one added later.</para>
        /// </summary>
        public void TickCoopDowned()
        {
            if (_coopPhase != CoopDownedPhase.Downed) return;

            // Re-check the party each tick: the host can go down first and the last standing peer
            // second, which must resolve the simultaneous-wipe arm immediately rather than letting
            // the host's bleedout fall through to CheckpointRespawn/Reroll and bypass PartyWipe.
            int total = global::MapBridge.CoopPartyTotal?.Invoke() ?? 1;
            if (CoopDeathRules.IsCoop(total))
            {
                int othersOut = global::MapBridge.CoopOtherPlayersDownedOrDead?.Invoke() ?? 0;
                if (othersOut + 1 >= total)
                {
                    CoopDownedOutcome outcome =
                        CoopDeathRules.ResolveDowned(_isHardcoreRun, HasDebt, allPlayersDowned: true);
                    if (outcome == CoopDownedOutcome.PartyWipe)
                    {
                        BeginPartyWipe();
                        return;
                    }
                    if (outcome == CoopDownedOutcome.PartyRespawn)
                    {
                        BeginPartyRespawn();
                        return;
                    }
                }
            }

            HoldDownedBody();

            if (_bleedoutTicksLeft > 0) _bleedoutTicksLeft--;
            if (_bleedoutTicksLeft > 0) return;

            ResolveBleedoutExpiry();
        }

        /// <summary>
        /// A teammate picked this player up — the verb behind <c>ReviveInteractable</c>.
        ///
        /// <para><b>Host-authoritative, like every other write on this body.</b> The interact sink runs
        /// the host's copy of the verb, so a client's press is a request that reaches this method only
        /// through the host.</para>
        ///
        /// <returns><c>true</c> when the player got up. <c>false</c> when there was nobody down, or
        /// when the Debt forbids it — a revived player in permadeath cannot be picked up a second
        /// time, and that refusal is the rule rather than a missing feature.</returns>
        /// </summary>
        public bool TryRevive()
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);

            if (!CoopDeathRules.CanRevive(_coopPhase, HasDebt))
            {
                if (HasDebt)
                {
                    Debug.Log("[PlayerController] revive refused: this character is still carrying the Debt " +
                              "from the last one. In a permadeath run that is permanent.");
                }
                return false;
            }

            _coopPhase = CoopDownedPhase.Alive;
            _bleedoutTicksLeft = 0;
            IsDownedState = false;

            UnitStats stats = Stats;
            if (stats != null)
            {
                stats.CurrentHp.Value = CoopDeathRules.ReviveHealth(stats.MaxHp.Value);
                stats.ResetOverkill();
            }

            // Only permadeath makes the revive cost something. Without it a revive is free and
            // repeatable, which is the "player never loses a character" half of the rule.
            if (_isHardcoreRun) BeginDebt();

            Debug.Log($"[PlayerController] revived{(HasDebt ? " with a Debt of " + _debtRequired : string.Empty)}.");
            CoopDeathFeedback.Show("Revived.");
            return true;
        }

        /// <summary>The Debt a revive leaves behind — <c>maxHp × 3</c>, paid down by taking damage.</summary>
        private void BeginDebt()
        {
            UnitStats stats = Stats;
            _debtRequired = CoopDeathRules.RequiredDebtDamage(stats != null ? stats.MaxHp.Value : 0f);
            _debtCredited = 0f;
            DebtProgressState = _debtRequired > 0f ? (byte)255 : (byte)0;
        }

        /// <summary>Credits one landed hit against the Debt and clears it when it is paid.</summary>
        private void CreditDebt(float damage, bool fromBoss)
        {
            if (_debtRequired <= 0f || damage <= 0f) return;

            _debtCredited += CoopDeathRules.DebtCredit(damage, _debtRequired, fromBoss);

            if (CoopDeathRules.DebtCleared(_debtCredited, _debtRequired))
            {
                _debtCredited = 0f;
                _debtRequired = 0f;
                DebtProgressState = 0;
                Debug.Log("[PlayerController] the Debt is paid off; this character can be revived again.");
                CoopDeathFeedback.Show("Debt paid off.");
                return;
            }

            float remaining = 1f - _debtCredited / _debtRequired;
            int scaled = UnityEngine.Mathf.RoundToInt(remaining * 255f);
            if (scaled < 1) scaled = 1;
            if (scaled > 255) scaled = 255;
            DebtProgressState = (byte)scaled;
        }

        /// <summary>Clamps a downed body back to <see cref="CoopDeathRules.DownedHp"/>.</summary>
        private void HoldDownedBody()
        {
            UnitStats stats = Stats;
            if (stats == null) return;
            if (stats.CurrentHp.Value < CoopDeathRules.DownedHp)
            {
                stats.CurrentHp.Value = CoopDeathRules.DownedHp;
            }
        }

        /// <summary>
        /// The co-op branch of <see cref="OnDeath"/>: decides which arm this zero belongs to and, when
        /// it is not an ordinary death, takes it.
        ///
        /// <returns><c>true</c> when the death was handled here and the ordinary sequence must not
        /// run.</returns>
        /// </summary>
        private bool TryEnterCoopDowned()
        {
            int total = global::MapBridge.CoopPartyTotal?.Invoke() ?? 1;
            if (!CoopDeathRules.IsCoop(total)) return false;

            // Resolving means the bleedout already decided this death; Alive means this is a new one.
            if (_coopPhase != CoopDownedPhase.Alive) return false;

            int othersOut = global::MapBridge.CoopOtherPlayersDownedOrDead?.Invoke() ?? 0;
            bool allDown = othersOut + 1 >= total;

            CoopDownedOutcome outcome =
                CoopDeathRules.ResolveDowned(_isHardcoreRun, HasDebt, allDown);

            switch (outcome)
            {
                case CoopDownedOutcome.BleedOut:
                    EnterDowned();
                    return true;

                case CoopDownedOutcome.Reroll:
                    BeginRerolledDeath();
                    return true;

                case CoopDownedOutcome.PartyRespawn:
                    BeginPartyRespawn();
                    return true;

                case CoopDownedOutcome.PartyWipe:
                    BeginPartyWipe();
                    return true;

                default:
                    return false;
            }
        }

        /// <summary>Puts the body on the floor with the bleedout running.</summary>
        private void EnterDowned()
        {
            _telekinesis?.Drop("downed");
            _coopPhase = CoopDownedPhase.Downed;
            _bleedoutTicksLeft = CoopDeathRules.BleedoutTicks;
            IsDownedState = true;
            HoldDownedBody();

            int seconds = CoopDeathRules.BleedoutTicks / 30;
            Debug.Log($"[PlayerController] downed — {seconds} s to be revived, or the bleedout resolves.");
            CoopDeathFeedback.Show($"Down — {seconds} s. Hold E on a teammate to revive.", bottom: true);
        }

        /// <summary>
        /// The bleedout ran out. Without permadeath this is the ordinary death (checkpoint restore,
        /// character intact); with it, the character is lost and the reroll begins.
        /// </summary>
        private void ResolveBleedoutExpiry()
        {
            CoopDownedOutcome outcome = CoopDeathRules.ResolveBleedoutExpiry(_isHardcoreRun);

            Debug.Log(outcome == CoopDownedOutcome.Reroll
                ? "[PlayerController] bleedout expired — permadeath, the character is lost."
                : "[PlayerController] bleedout expired — returning to the checkpoint.");

            if (outcome == CoopDownedOutcome.Reroll)
            {
                BeginRerolledDeath();
                return;
            }

            AnnounceCoopDeath(coopReroll: false, partyWipe: false);
        }

        /// <summary>Everyone went down at once with permadeath off: the whole party returns together.</summary>
        private void BeginPartyRespawn()
        {
            Debug.Log("[PlayerController] the whole party went down at once — returning to the checkpoint.");
            AnnounceCoopDeath(coopReroll: false, partyWipe: false);
        }

        /// <summary>Everyone went down at once with permadeath on: the run is over.</summary>
        private void BeginPartyWipe()
        {
            Debug.LogWarning("[PlayerController] the whole party went down at once in a permadeath run — " +
                             "the co-op run is lost.");
            AnnounceCoopDeath(coopReroll: false, partyWipe: true);
        }

        /// <summary>
        /// This player is out for good while the party lives: reroll the character, then run the
        /// ordinary death delay so the new body comes back at the checkpoint.
        /// </summary>
        private void BeginRerolledDeath()
        {
            ApplyCoopReroll();
            AnnounceCoopDeath(coopReroll: true, partyWipe: false);
        }

        /// <summary>
        /// Leaves the downed state and announces the death that follows it.
        ///
        /// <para><b>The order is load-bearing.</b> The phase has to leave <c>Downed</c> first, or the
        /// <see cref="OnDeath"/> that this call ends in would be read as a second downing and put the
        /// body straight back on the floor. The health is zeroed because the body really is a corpse —
        /// the checkpoint restore at <c>t_die == 150</c> is what brings it back.</para>
        /// </summary>
        private void AnnounceCoopDeath(bool coopReroll, bool partyWipe)
        {
            _coopPhase = CoopDownedPhase.Resolving;
            _bleedoutTicksLeft = 0;
            IsDownedState = false;

            UnitStats stats = Stats;
            if (stats != null) stats.CurrentHp.Value = 0f;

            // `RaiseDeath` is the one funnel every death goes through, and its latch was released when
            // the downed body was left alive — so this re-enters `OnDeath`, which now sees `Resolving`
            // and takes the ordinary path with the co-op flags attached.
            _coopDeathReroll = coopReroll;
            _coopDeathPartyWipe = partyWipe;
            RaiseDeath();
        }

        /// <summary>Carried into <see cref="BuildDeathContext"/> for the announcement that follows a
        /// co-op resolution. Cleared as soon as it is read.</summary>
        [Authoritative(Note = "Co-op death kind for the announcement in flight; host-owned")]
        private bool _coopDeathReroll;

        [Authoritative(Note = "Co-op party-wipe flag for the announcement in flight; host-owned")]
        private bool _coopDeathPartyWipe;

        /// <summary>
        /// Rebuilds the character at two thirds of its level, as the permadeath cost.
        ///
        /// <para><b>What survives and what does not.</b> The character keeps its identity (name,
        /// appearance) and its learning rate — a slow learner stays a slow learner — and loses the
        /// levels, the skills, the perks and the gear, which converts to caps at two thirds of its sell
        /// value. That is the trade the rule is making: the run continues, the character does not.</para>
        /// </summary>
        private void ApplyCoopReroll()
        {
            if (_characterStats == null)
            {
                Debug.LogWarning("[PlayerController] reroll: no CharacterStats, so the character was not " +
                                 "rebuilt. The party continues with the old sheet.");
                return;
            }

            // The bag first: it is the OLD character's, and `CoopRerollLiquidation` values it against
            // the same @sell table the vendor's Sell page reads, so the caps credit is two thirds of
            // what the party would have got for selling it by hand.
            int caps = CoopRerollLiquidation.Liquidate(
                _inventoryComponent != null ? _inventoryComponent.Inventory : null,
                PlayerInventory.ItemRowAttrsOrNull);

            int oldLevel = _characterStats.Level;
            int newLevel = CoopDeathRules.RerollLevel(oldLevel);
            _characterStats.ApplyCoopReroll(newLevel);

            Debug.Log($"[PlayerController] character rerolled: level {oldLevel} -> {newLevel}, " +
                      $"gear sold for {caps} caps.");
            CoopDeathFeedback.Show($"Your character is gone. A new one starts at level {newLevel} " +
                                   $"with {caps} caps from the old one's gear.");
        }

        /// <summary>
        /// Forces the flight state — AS3 <c>isFly</c>, which <c>alicornOff</c> clears
        /// (<c>UnitPlayer.as:3994</c>) and <c>alicornOn</c> does not set (the player still has to
        /// double-jump into the air). Forwarded to the locomotion controller, which owns the mode.
        /// </summary>
        public void SetFlying(bool flying)
        {
            _locomotion?.SetFlying(flying);
        }

        /// <summary>
        /// AS3 <c>UnitPlayer.isFly</c> — whether the player is currently in flight.
        ///
        /// <para><b>This is the <see cref="UnitController.IsFlying"/> override, not a shadow.</b> It
        /// used to be a plain <c>public bool IsFlying</c>, which hides rather than overrides the
        /// base <c>protected virtual IsFlying</c>, so <see cref="UnitController.IsFlyingUnit"/>
        /// stayed <c>false</c> for the player: <c>TilePhysicsController.ApplyGravity</c> never took
        /// its flyer arm, nothing damped <c>dy</c> while flying, and the hover bob's
        /// <c>sin(t_fly)/5</c> accumulated into a steady upward drift (~2 px/frame). Callers outside
        /// the class read <see cref="UnitController.IsFlyingUnit"/>.</para>
        /// </summary>
        protected override bool IsFlying => _locomotion != null && _locomotion.IsFlying;

        /// <summary>
        /// AS3 <c>UnitPlayer.as:734-756</c> — the player's own <c>isFly</c> arm of <c>forces()</c>:
        /// a pure per-frame damp on the vertical (<c>dy *= 0.96</c> while the run key is held,
        /// <c>* 0.9</c> otherwise), with <b>no</b> <c>maxSpeed</c> clamp and <b>no</b> brake deadzone
        /// (that cap-and-deadzone law is the NPC arm, <c>Unit.as:1934-1952</c>, which the base
        /// implementation keeps). The horizontal is left to the motor's own drag — see
        /// <see cref="FlightMath"/>'s class doc.
        ///
        /// <para><b>Order matters.</b> The motor calls this in <c>ApplyGravity</c> (step 2) BEFORE it
        /// consumes the pending vertical impulse (step 2c), so the damp hits the previous frame's
        /// velocity and the bob/climb is added after — the oracle's <c>forces()</c> order. Damped,
        /// the bob is a bounded zero-mean oscillation instead of a drift.</para>
        /// </summary>
        protected override Vector2 ApplyFlightBrakeCore(Vector2 velocityPixelsPerFrame, float rateFrames)
        {
            if (_locomotion == null)
            {
                return velocityPixelsPerFrame;
            }

            velocityPixelsPerFrame.y *= FlightMath.DampOverFrames(_locomotion.IsRunHeld, rateFrames);
            return velocityPixelsPerFrame;
        }

        /// <summary>
        /// The Alicorn Armor does not bleed — AS3 <c>if(!(this.player &amp;&amp; World.w.alicorn))</c>
        /// wrapping the whole blood block (<c>Unit.as:3861</c>).
        ///
        /// <para>Note the shape: the oracle's test is <b>both</b> terms, and this override is the player
        /// half while <see cref="IsAlicornForm"/> is the other. It is a suppression of the <i>spray
        /// only</i> — the damage itself still lands, which is why this is not a damage-modifier
        /// hook.</para>
        /// </summary>
        public override bool SuppressesBloodSpray => _isAlicornForm;

        /// <summary>
        /// Organ-level death — AS3's <c>Pers.die()</c>. Distinct from the <c>UnitStats.CurrentHp</c>
        /// path that already reaches <see cref="OnDeath"/>: in AS3 an organ hitting zero kills you
        /// even while the outer HP bar still has points in it, and escalates the death to
        /// <c>sost = 3</c> (MAS emergency evacuation to Base Camp).
        /// </summary>
        private void OnCharacterDeath()
        {
            // A cheat invulnerable player cannot be killed by an organ reaching zero either.
            if (_cheatInvulnerable) return;

            _telekinesis?.Drop("death");
            _pendingOrganEvacuation = true;
            if (_characterDeathHandled) return;

            // Funnel through RaiseDeath so this path consults the same multiplayer authority seam as
            // the two UnitController death paths (UnitController.IsAuthoritativeForDeath). The latch
            // is only set when the death was actually acted on, so a suppressed death does not latch
            // and block a later authoritative one.
            if (RaiseDeath()) _characterDeathHandled = true;
        }

        /// <summary>
        /// The player is never a loot source. See <c>UnitController.DropsLootOnDeath</c> — without this
        /// the player's own death would run the drop path and log an "unmatched key" warning for
        /// <c>littlepip</c>, which names no table.
        /// </summary>
        protected override bool DropsLootOnDeath => false;

        /// <summary>
        /// The player's death — AS3 <c>UnitPlayer.die()</c>'s entry (<c>UnitPlayer.as:3384-3455</c>).
        ///
        /// <para><b>This method announces the death; it does not run the sequence.</b> Everything the
        /// oracle does after <c>die()</c> — the <c>t_die</c> countdown, the fade, the checkpoint restore
        /// or base-camp evacuation, <c>resurect()</c>, or the <c>gameover</c> script — lives in
        /// <see cref="GameOverFlowLogic"/>, which has no Unity in it and is therefore testable offline.</para>
        ///
        /// <para><b>The authority gate stays first, and the mirror body must not announce.</b>
        /// <c>HostWriteGuard.Check(SimAuthority.Authoritative)</c> throws on a client that originates an
        /// authoritative write, and a replicated mirror is not the local player — so a client that saw
        /// its peer die shows the death through the snapshot, not through this path. The headless
        /// harness has no sink at all; <see cref="GameOverFlow.RequestDeath"/> records the request and
        /// returns false, which is what makes "the player died" observable in a run with no overlay.</para>
        /// </summary>
        protected override void OnDeath()
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);

            // Safety net for the cheat: every damage path is already refused above, but if something
            // outside the pipeline zeroes HP directly (a script, a debug write), the run must not end.
            // Restoring 1 HP leaves the body alive, so `RaiseDeath` releases its latch again.
            if (_cheatInvulnerable)
            {
                UnitStats stats = Stats;
                if (stats != null && stats.CurrentHp.Value < 1f) stats.CurrentHp.Value = 1f;
                return;
            }

            // A body already on the floor is not dying again: the bleedout owns what happens next. The
            // clamp is what keeps a radiation tick or a wound from turning the wait into a corpse — and
            // leaving the body ALIVE is also what makes `RaiseDeath` release its once-only latch, so the
            // bleedout can still resolve into a real death later.
            if (_coopPhase == CoopDownedPhase.Downed)
            {
                HoldDownedBody();
                return;
            }

            // Co-op decides first: downed, reroll, party respawn or party wipe. A single-player run
            // falls straight through, which is what keeps the oracle's paths untouched.
            if (TryEnterCoopDowned())
            {
                return;
            }

            ResolveDeath();
        }

        /// <summary>
        /// The ordinary death — everything <c>UnitPlayer.die()</c> does once the outcome is decided.
        ///
        /// <para><b>Split out of <see cref="OnDeath"/> so the co-op bleedout can reach it.</b> A missed
        /// bleedout has to announce a death that no damage event produced, and re-entering
        /// <c>OnDeath</c> through <c>RaiseDeath</c> would re-run the co-op branch that just decided
        /// against it. This body is the part that must run exactly once per death.</para>
        /// </summary>
        private void ResolveDeath()
        {
            _telekinesis?.Drop("death");
            base.OnDeath();

            Debug.Log("[PlayerController] LittlePip has died!");

            // AS3 UnitPlayer.die() (:3408-3411): on an ordinary HP death (`param1 < 10`), apply the
            // difficulty-scaled death organ injury (`pers.damage(0, 0, true)`). If that drops an organ
            // to zero, CharacterStats raises `onDeath` → `OnCharacterDeath()`, setting
            // `_pendingOrganEvacuation` so `sost = 3` evacuates the player to Base Camp (`rbl`).
            if (!_pendingOrganEvacuation && !_isAlicornForm && _characterStats != null)
            {
                _characterStats.ApplyOrganDamage(0f, 0, forceFatal: true);
            }

            // AS3 `die()` calls `controlOff()` first (`UnitPlayer.as:3413`). The port cannot write
            // `ScriptControlEnabled` here: `PlayerScriptControlLock` is a reconciler that re-asserts its
            // remembered value every frame it disagrees, so a direct write would be undone on the next
            // Update. The lock therefore travels the one path that owns it — the sink publishes
            // `ScriptControlLockMessage(false)` through `IScriptPresentationHost`, exactly as a script's
            // `control off` does.

            // AS3 `die()` on a hardcore run saves the world before it announces anything
            // (`UnitPlayer.as:3413-3420`: `if(this.pers.hardcore && param1 >= 0) this.world.saveGame(-2)`),
            // so the run's own file ends at the death and an older save cannot be used to rewind a
            // permadeath. The port has one autosave slot per run instead of the oracle's numbered
            // cells, so that is the slot finalised here.
            if (_isHardcoreRun && !_coopDeathReroll && !_coopDeathPartyWipe)
            {
                FinaliseHardcoreDeath();
            }

            bool delivered = GameOverFlow.RequestDeath(BuildDeathContext());
            if (!delivered)
            {
                // Named once, because "the player died and nothing happened" and "the player never died"
                // must not look the same in a headless log.
                Debug.LogWarning("[PlayerController] The player died but no game-over screen is " +
                                 "listening, so nothing was shown. See GameOverFlow.");
            }
        }

        /// <summary>
        /// The hardcore death save — AS3 <c>world.saveGame(-2)</c> from <c>UnitPlayer.die()</c>.
        ///
        /// <para><b>Named, because "nothing happened" and "the save failed" must not look the same.</b>
        /// A hardcore run whose final save silently failed is a run a player can rewind by loading an
        /// older file — the exact thing the rule promises cannot happen.</para>
        /// </summary>
        private void FinaliseHardcoreDeath()
        {
            // The organ-evacuation path re-enters OnDeath (CharacterStats.onDeath → RaiseDeath), so
            // without this latch a single death would serialise the world twice.
            if (_hardcoreDeathSaved) return;
            _hardcoreDeathSaved = true;

            PFE.Systems.Map.Serialization.SaveManager saves =
                PFE.Systems.Map.Serialization.SaveManager.Instance;
            if (saves == null)
            {
                Debug.LogWarning("[PlayerController] hardcore death: no SaveManager in this scene, so " +
                                 "the run was not finalised. An older save can still be loaded.");
                return;
            }

            bool ok = saves.SaveGame(PFE.Systems.Map.Serialization.SaveManager.AutoSaveSlotId);
            Debug.Log(ok
                ? "[PlayerController] hardcore death: the run was finalised in the autosave slot."
                : "[PlayerController] hardcore death: the final save FAILED (no LandMap, or the " +
                  "serializer refused). The run is not finalised.");
        }

        /// <summary>
        /// The facts <c>UnitPlayer.die()</c> branches on: hardcore ("We live once"), alicorn form
        /// (final Stable Pi / Thunderhead sequence only), death cause (ordinary HP death vs.
        /// organ/blood evacuation), reputation, and whether a checkpoint is currently active.
        /// </summary>
        private DeathContext BuildDeathContext()
        {
            // The co-op kind is consumed once: it describes the death being announced right now, and a
            // stale `true` would make the next, ordinary death a reroll.
            bool coopReroll = _coopDeathReroll;
            bool coopPartyWipe = _coopDeathPartyWipe;
            _coopDeathReroll = false;
            _coopDeathPartyWipe = false;

            return new DeathContext(
                hardcore: _isHardcoreRun,
                alicorn: _isAlicornForm,
                cause: _pendingOrganEvacuation ? DeathCause.Disintegrated : DeathCause.Health,
                reputation: 0,
                repGood: EndgameRules.RepGoodThreshold,
                checkpointAvailable: PFE.Systems.Campaign.CampaignManager.Current?.CurrentCheckpoint != null,
                coopReroll: coopReroll,
                coopPartyWipe: coopPartyWipe);
        }

        /// <summary>
        /// AS3 <c>UnitPlayer.resurect()</c> (<c>UnitPlayer.as:3456-3495</c>), called at
        /// <c>t_die == 100</c> during a non-hardcore, non-alicorn MAS rescue.
        ///
        /// <para>Restores HP to <c>min(100, maxhp / 2)</c>, clamps radiation to <c>[0, maxhp - 40]</c>
        /// with 250-frame source grace, clears wounds and timed effects, refills mana, raises the mana
        /// organ to at least 50, grants the stackable <c>"dead"</c> ("ERS User") perk, and clears the
        /// death latches so a future death is handled cleanly.</para>
        /// </summary>
        public void Resurrect()
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);

            ResetDeathLatch();
            _characterDeathHandled = false;
            _pendingOrganEvacuation = false;
            _coopPhase = CoopDownedPhase.Alive;
            _bleedoutTicksLeft = 0;
            IsDownedState = false;

            ReviveFromCorpse();
            SetVelocityX(0f);
            SetVelocityY(0f);

            float maxHp = base._unitStats != null ? base._unitStats.MaxHp.Value : 100f;

            // AS3 :3461-3468, :3481, :3485 — clamp rad to [0, maxhp - 40], t_nogas = 250, drad2 = 0.
            if (Radiation != null)
            {
                Radiation.OnResurrect(maxHp);
                if (base._unitStats != null)
                {
                    base._unitStats.HpCeiling = Mathf.Max(1f, maxHp - Radiation.Rad);
                }
            }

            if (base._unitStats != null)
            {
                // AS3 :3469-3475 — hp = 0; heal(min(100, maxhp / 2)). Write directly so stale overkill
                // from the killing blow cannot swallow the resurrection HP, then read Overkill to clear it.
                float ceiling = base._unitStats.HpCeiling < maxHp ? base._unitStats.HpCeiling : maxHp;
                float targetHp = Mathf.Clamp(EndgameRules.ResurrectHp(maxHp), 1f, Mathf.Max(1f, ceiling));
                if (base._unitStats.CurrentHp.Value < targetHp)
                {
                    base._unitStats.CurrentHp.Value = targetHp;
                }
                _ = base._unitStats.Overkill;

                // AS3 :3484 — mana = h2o = stam = 1000 (clamped to pool max).
                base._unitStats.Mana.Value = base._unitStats.MaxMana.Value;

                // AS3 :3492 — endAllEffect().
                base._unitStats.Effects.Clear();
            }

            // AS3 :3473 — cut = poison = 0.
            ClearStatus();

            if (_characterStats != null)
            {
                // AS3 :3474 — pers.addPerk("dead") ("ERS User").
                _characterStats.AddPerk(EndgameRules.ResurrectionPerkId);

                // AS3 :3476-3479 — if (pers.manaHP < 50) pers.heal(min(50, 50 - pers.manaHP), 6).
                if (_characterStats.manaHp < EndgameRules.ResurrectManaOrganFloor)
                {
                    float missing = EndgameRules.ResurrectManaOrganFloor - _characterStats.manaHp;
                    _characterStats.HealOrgan(
                        Mathf.Min(EndgameRules.ResurrectManaOrganFloor, missing),
                        PFE.Sim.Campaign.CheckpointRules.ManaOrganIndex);
                }

                // AS3 :3484 — refill magic mana pool.
                _characterStats.MagicMana = _characterStats.MaxMagicMana;

                // AS3 :3494 — pers.setParameters().
                _characterStats.RecalculateStats();
            }

            // Party respawn/resurrection is symmetric: dead or downed peers come back with the host.
            global::MapBridge.HostPartyResurrect?.Invoke();
        }

        /// <summary>
        /// The radiation block's death arm — <c>UnitPlayer.as:929-931</c>, <c>if(hp &lt;= 0) this.die()</c>.
        ///
        /// <para><b>Why this is a method and not a direct <c>CurrentHp</c> write in the ticker.</b> The
        /// hp has already been clamped by the ticker; what is left is the <i>reaction</i>, and every
        /// death in the port funnels through <see cref="PFE.Entities.Units.UnitController.RaiseDeath"/>
        /// so the multiplayer authority gate and the once-only latch both apply. Writing hp to zero from
        /// a sibling component would leave a player at 0 hp and still standing.</para>
        /// </summary>
        public void KillFromRadiation()
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);

            // The radiation ticker already skips absorption for an invulnerable player; this closes
            // the direct call too (the ticker's death arm would otherwise zero HP on its own).
            if (IsInvulnerable) return;

            if (base._unitStats == null || !IsAlive)
            {
                return;
            }

            base._unitStats.CurrentHp.Value = 0f;

            if (!IsAlive)
            {
                RaiseDeath();
            }
        }

        /// <summary>
        /// A radioactive source's elemental damage, paid out every 30 frames by
        /// <see cref="PlayerRadiationTicker"/> — <c>UnitPlayer.as:1536-1551</c>.
        ///
        /// <para>Routed through <c>ReportEffectDamage</c> rather than <c>UnitStats.Damage</c> so armour,
        /// vulnerabilities, the floating number and the death check all apply — the same reason an
        /// effect tick does. The oracle's own call is <c>damage(val, type, null, true)</c>, which is
        /// exactly that path's shape.</para>
        /// </summary>
        public void ApplyRadiationElementalDamage(float damage, PFE.Data.Definitions.DamageType type)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            ReportEffectDamage(damage, type);
        }

        /// <summary>
        /// The drowning wound — AS3 <c>damage(maxhp / 500, D_INSIDE, null, true)</c>
        /// (<c>UnitPlayer.as:1375</c>), paid once per frame of a spent lung by
        /// <see cref="PlayerBreathTicker"/>.
        ///
        /// <para><b>Same route as <see cref="ApplyRadiationElementalDamage"/> and for the same
        /// reason.</b> The oracle's fourth argument is <c>true</c> — the armour bypass — but the
        /// <i>type</i> still matters: <c>D_INSIDE</c> is a real vulnerability channel
        /// (<c>DamageType.Internal</c>, 100) and a mod can resist it. Writing
        /// <c>UnitStats.CurrentHp</c> directly, the way the regeneration block does, would make the
        /// wound unresistable and unnumbered — a silent divergence that only shows up on a build
        /// where drowning is meant to be survivable.</para>
        /// </summary>
        public void ApplyDrownDamage(float damage)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            ReportEffectDamage(damage, PFE.Data.Definitions.DamageType.Internal);
        }

        // There is deliberately no serialized interaction radius any more. The reach is AS3's
        // World.w.actionDist, read from WorldConstants.ACTION_REACH by both this class and every
        // IInteractable, so a scene cannot widen it by accident and the two cannot drift apart.

        /// <summary>
        /// The interactable under the cursor, within reach, as of this frame — the port of AS3's
        /// <c>World.w.loc.celObj</c>. <c>Location.step</c> refreshes that every frame
        /// (<c>Location.as:3371-3394</c>) and <c>GUI.setCelObj</c> reads it to draw the world-anchored
        /// interaction prompt (<c>GUI.as:1244-1467</c>); <c>Update</c> refreshes this one the same way.
        ///
        /// <para>Null when nothing is under the cursor, when the target is out of reach, or while a
        /// script holds control. Read-only: the prompt view consumes it, nothing writes it but
        /// <see cref="Update"/>.</para>
        /// </summary>
        [Authoritative(Note = "AS3 celObj per-frame target; host-owned Sim truth (F-02)")]
        public IInteractable CurrentInteractTarget { get; private set; }
        /// <summary>
        /// The interactable under the mouse cursor, if one is within reach. AS3:
        /// <c>loc.celObj &amp;&amp; loc.celObj.onCursor</c> (<c>UnitPlayer.as:1931</c>).
        /// </summary>
        private IInteractable FindCursorTarget()
        {
            if (_mainCamera == null)
            {
                _mainCamera = Camera.main;
                if (_mainCamera == null) _mainCamera = FindFirstObjectByType<Camera>();
            }
            if (_mainCamera == null) return null;

            Vector3 mouseScreen = Input.mousePosition;
            if (!_mainCamera.orthographic)
            {
                mouseScreen.z = -_mainCamera.transform.position.z;
            }
            Vector3 mouseWorld = _mainCamera.ScreenToWorldPoint(mouseScreen);
            mouseWorld.z = 0f;
            Vector2 playerPos = transform.position;

            Collider2D[] cursorHits = Physics2D.OverlapCircleAll(mouseWorld, CursorHitRadius);
            for (int i = 0; i < cursorHits.Length; i++)
            {
                Collider2D hit = cursorHits[i];
                if (hit == null || hit.gameObject == gameObject) continue;

                IInteractable cursorInteractable = hit.GetComponent<IInteractable>() ?? hit.GetComponentInParent<IInteractable>();
                if (cursorInteractable != null && cursorInteractable.CanInteract(gameObject)
                    && HasInteractionLineOfSight(hit, cursorInteractable))
                {
                    Vector2 closestPt = hit.ClosestPoint(playerPos);
                    float distSq = (closestPt - playerPos).sqrMagnitude;
                    if (distSq <= WorldConstants.ACTION_REACH * WorldConstants.ACTION_REACH)
                    {
                        return cursorInteractable;
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// The [E]-key interact target: the cursor hit first, then the proximity revive probe the
        /// session supplies on clients. Kept separate from <see cref="FindCursorTarget"/> so a left
        /// click near a downed teammate is still a shot, not an interact.
        /// </summary>
        private IInteractable FindInteractTarget()
        {
            IInteractable cursor = FindCursorTarget();
            if (cursor != null) return cursor;

            if (global::MapBridge.RemoteReviveTargetProbe != null)
            {
                IInteractable remote = global::MapBridge.RemoteReviveTargetProbe(gameObject);
                if (remote != null && remote.CanInteract(gameObject))
                {
                    return remote;
                }
            }
            return null;
        }

        /// <summary>
        /// Radius of the cursor probe, in world units. AS3 asks whether the <i>cell</i> under the
        /// cursor is the one holding the object (<c>loc.celObj.onCursor</c>), and a cell is
        /// <c>World.tileX</c> = 40 source pixels = 0.4 world units. A 0.45 probe covers that cell
        /// with a hair of slack for small props whose collider sits inside the tile.
        /// </summary>
        private const float CursorHitRadius = 0.45f;

        /// <summary>
        /// Acts on <paramref name="target"/>: starts a hold if it authors a duration, otherwise
        /// interacts at once — AS3's zero-time branch (<c>UnitPlayer.as:1985-1988</c>).
        ///
        /// <para>Shared by the interact key and by <see cref="PlayerCommandExecutor"/>'s
        /// "clicking an interactable interacts instead of attacking" path, so both obey the same rule.
        /// Splitting them is how a held Z door would open instantly on a left-click while needing a
        /// third of a second on E.</para>
        /// </summary>
        /// <returns>True when the target was consumed, so the caller must not also act.</returns>
        private bool BeginOrPerformInteract(IInteractable target)
        {
            if (target == null)
            {
                return false;
            }

            Component targetComponent = target as Component;
            if (targetComponent != null &&
                !HasInteractionLineOfSight(targetComponent.transform.position, target))
            {
                return false;
            }

            if (target is IHoldInteractable hold)
            {
                int holdFrames = PlayerActionInteractor.ResolveHoldFrames(hold, gameObject);
                if (holdFrames > 0)
                {
                    if (_actionInteractor != null &&
                        _actionInteractor.TryBeginHold(hold, gameObject, hold.WorldPosition, holdFrames))
                    {
                        return true;
                    }
                }
            }

            target.Interact(gameObject);
            return true;
        }

        private bool HasInteractionLineOfSight(Collider2D targetCollider, IInteractable target)
        {
            Vector3 targetWorldPos;
            if (targetCollider != null)
            {
                targetWorldPos = targetCollider.bounds.center;
            }
            else if (target is Component targetComponent)
            {
                targetWorldPos = targetComponent.transform.position;
            }
            else
            {
                return true;
            }

            return HasInteractionLineOfSight(targetWorldPos, target, targetCollider);
        }

        private bool HasInteractionLineOfSight(Vector3 targetWorldPos, IInteractable target)
        {
            Component targetComponent = target as Component;
            Collider2D targetCollider = targetComponent != null ? targetComponent.GetComponent<Collider2D>() : null;
            Vector3 targetCentre = targetCollider != null ? targetCollider.bounds.center : targetWorldPos;
            return HasInteractionLineOfSight(targetCentre, target, targetCollider);
        }

        private bool HasInteractionLineOfSight(Vector3 targetWorldPos, IInteractable target, Collider2D targetCollider)
        {
            ITileQueryService query = TileQuery;
            if (query == null || query.Room == null)
            {
                return true;
            }

            Vector2 ownerFeetPx = new Vector2(transform.position.x, FeetWorldY) * TileQueryConstants.UnitToPixel;
            float bodyHeight = Definition != null && Definition.Height > 0f ? Definition.Height : 0.7f;
            float bodyHeightPx = bodyHeight * TileQueryConstants.UnitToPixel;
            Vector2 targetCentrePx = new Vector2(targetWorldPos.x, targetWorldPos.y)
                                     * TileQueryConstants.UnitToPixel;

            return !MeleeLineOfSightMath.IsInteractionBlocked(
                ownerFeetPx, bodyHeightPx, targetCentrePx,
                px => IsInteractionBlockingAtPx(query, px, target, targetCollider));
        }

        private static bool IsInteractionBlockingAtPx(
            ITileQueryService query, Vector2 worldPx, IInteractable target, Collider2D targetCollider)
        {
            Vector2 localPx = worldPx - query.OriginPixel;
            Vector2Int coord = WorldCoordinates.PixelToTile(localPx);

            if (query.ClassifySurface(coord) != SurfaceKind.Solid)
            {
                return false;
            }

            TileData tile = query.Room.GetTileAtCoord(coord);
            if (tile == null || !ProjectilePhysicsMath.IsPointInsideSolidTileBounds(
                    coord.x, coord.y, tile.HeightScale, localPx))
            {
                return false;
            }

            if (target is PFE.Systems.Map.Rendering.DoorPropPresenter door && door.IsDoorBox
                && tile.doorOcclusion != TileData.NoDoorOcclusion
                && TargetCoversPixel(targetCollider, worldPx))
            {
                return false;
            }

            return true;
        }

        private static bool TargetCoversPixel(Collider2D targetCollider, Vector2 worldPx)
        {
            if (targetCollider == null)
            {
                return false;
            }

            Vector2 worldUnits = worldPx * TileQueryConstants.PixelToUnit;
            const float slack = 0.02f;
            Bounds bounds = targetCollider.bounds;
            return worldUnits.x >= bounds.min.x - slack && worldUnits.x <= bounds.max.x + slack &&
                   worldUnits.y >= bounds.min.y - slack && worldUnits.y <= bounds.max.y + slack;
        }

        // Public getters

        public new UnitStats Stats => base._unitStats;
        public bool IsRunning => _locomotion != null ? _locomotion.CurrentSnapshot.IsRunning : _isRunning;

        /// <summary>
        /// Whether the unit is crouched/crawling — AS3 <c>isSit</c>. Read by the fog light: AS3
        /// halves the unit's box height while sitting (<c>Unit.sit():2520</c>,
        /// <c>scY = sitY = stayY / 2</c>), and the light hangs off the box's top, so a crawling
        /// unit's light drops into the crawl space with it. See
        /// <see cref="FogLightCurrentHeightPixels"/>.
        /// </summary>
        public bool IsCrouching => _locomotion != null && _locomotion.IsCrouching;

        /// <summary>
        /// The unit's <i>current</i> box height for the fog pass, in pixels — AS3 <c>scY</c>:
        /// the standing sprite height normally, <c>sitY</c> while crouched
        /// (<c>Unit.as:2519-2525</c>). <c>Location.lighting():3140</c> puts the light at the box's
        /// top plus a standing-height term (<c>Y - scY + stayY * 0.247</c>), so feeding it the
        /// standing height while crawling parks the light ~35 px too high — inside the solid tile
        /// above a one-tile passage, where it reveals the tiles overhead that the oracle leaves
        /// dark (the "crawling under one tile reveals 2 tiles above" report).
        /// </summary>
        public float FogLightCurrentHeightPixels
        {
            get
            {
                float standing = SpriteSizePixels.y;
                if (!IsCrouching)
                {
                    return standing;
                }

                // AS3 `sitY` defaults to `stayY / 2` (Unit.as:1037-1044); the definition's
                // `sitHeight` is that value in Unity units (0.35 for Littlepip = 35 px). Fall back
                // to the half when no definition is wired, so the light still drops.
                float sitPixels = _stats != null && _stats.sitHeight > 0f
                    ? _stats.sitHeight * 100f
                    : standing * 0.5f;
                return Mathf.Min(sitPixels, standing);
            }
        }
    }
}
