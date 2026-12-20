using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using PFE.Systems.Inventory;
using PFE.Systems.Map;
using PFE.Systems.Map.Streaming;
using PFE.Systems.Map.Rendering.RoomTerrain;
using PFE.Entities.Player;
using PFE.Core;
using Profiler = PFE.Core.Profiling.PfeProfiler;

namespace PFE.Systems.Map.Rendering
{
    /// <summary>
    /// MonoBehaviour controller for visual representation of a room.
    /// Manages tile rendering and GameObject lifecycle for a single room.
    /// </summary>
    [DisallowMultipleComponent]
    public class RoomVisualController : MonoBehaviour
    {
        private static readonly Vector3 BackgroundTileLayerLocalPosition = new Vector3(0f, 0f, -1f);

        [Header("Room Data")]
        [SerializeField] private RoomInstance roomInstance = null;

        [Header("Rendering")]
        [SerializeField] private TileFormDatabase tileFormDatabase = null;
        [SerializeField] private TileTextureLookup tileTextureLookup = null;
        [SerializeField] private MaterialRenderDatabase materialRenderDb = null;

        /// <summary>
        /// The art the quarter terrain renderer needs.
        ///
        /// <para><b>Optional, and that is deliberate.</b> It is resolved through
        /// <see cref="RoomTerrainWiring.ResolveArt"/>, which falls back to the editor's asset database at
        /// the importer's own output path — so the flag can be flipped from the console and tried without
        /// a scene edit first. A Player build has no asset database, so a build that wants the quarter
        /// renderer must have this assigned; the log line names that case rather than drawing an empty
        /// room.</para>
        /// </summary>
        [SerializeField] private RoomTerrainArt roomTerrainArt = null;

        [SerializeField] private RoomBackgroundLookup roomBackgroundLookup = null;
        [SerializeField] private RoomBackdropSettingsLookup roomBackdropSettingsLookup = null;
        [SerializeField] private PfeDebugSettings debugSettings = null;
        [Tooltip("Scales room backwall texture sampling. Values above 1 make the texture appear larger; values below 1 make it tile more densely.")]
        [SerializeField] private Vector2 backdropTextureScale = Vector2.one;
        [Tooltip("Offsets room backwall texture sampling in texture-repeat units. 1 moves by one full texture repeat.")]
        [SerializeField] private Vector2 backdropTextureOffset = Vector2.zero;
        [SerializeField] private bool flipBackdropTextureX = false;
        [SerializeField] private bool flipBackdropTextureY = true;
        [SerializeField] private Color backdropTint = Color.white;
        [SerializeField] private float backdropBrightness = 1f;
        [Tooltip("Optional sharpening applied to the generated backwall texture. Useful for matching the crisper Flash presentation.")]
        [Range(0f, 2f)]
        [SerializeField] private float backdropSharpenStrength = 0f;
        [SerializeField] private Color backgroundAssetTint = Color.white;
        [SerializeField] private float backgroundAssetBrightness = 1f;
        [Tooltip("Debug toggle to isolate whether backdrop shadow baking is causing the room to look too dark or blurry.")]
        [SerializeField] private bool disableBackdropShadowBakeForDebug = false;
        [SerializeField] private Transform tileParent = null;
        [SerializeField] private Transform backgroundParent = null;
        [SerializeField] private Transform backgroundTileParent = null;
        [SerializeField] private Transform backgroundObjectParent = null;
        [SerializeField] private Transform backgroundPhysicalObjectParent = null;
        [SerializeField] private Transform lightingParent = null;
        [SerializeField] private Transform fogOfWarParent = null;

        [Header("Editor Preview")]
        [SerializeField] private RoomTemplate previewTemplate = null;
        [SerializeField] private Vector3Int previewLandPosition = Vector3Int.zero;

        [Header("Debug")]
        [SerializeField] private bool showContourDebugOverlay = false;
        [SerializeField] private bool useLongDebugExport = false;

        [Header("State")]
        [SerializeField] private bool isInitialized = false;
        [SerializeField] private bool isVisible = true;
        [SerializeField] private bool fogOfWarDisabled = false;

        /// <summary>
        /// The quarter terrain renderer — the room's terrain picture. Built for every room; null only
        /// when the build itself failed (missing art asset, missing shader), which is an error, not a
        /// rendering mode.
        /// </summary>
        /// <remarks>
        /// Held so <see cref="ClearVisuals"/> can destroy it with the room and so a caller can read the
        /// build's own numbers (<c>ShapesPlaced</c>, <c>LayerCount</c>, <c>LastBuildMilliseconds</c>)
        /// without hunting for the component.
        /// </remarks>
        private RoomTerrainRenderer roomTerrainRenderer;

        /// <summary>
        /// The quarter terrain renderer for the Z-door background layer (a second
        /// <see cref="RoomInstance"/> drawn behind the main room), when the room has one. Own instance
        /// on purpose: each renderer subscribes to one room's <c>TilesMutated</c>, and the background
        /// room has its own grid and its own mutation event.
        /// </summary>
        private RoomTerrainRenderer backgroundTerrainRenderer;

        /// <summary>
        /// Where this room's tiles stamp the decals a hit leaves — AS3's <c>Grafon.frontBmp</c>, minus
        /// the bitmap. Exposed to the data side through <see cref="RoomInstance.Decals"/> so a hit that
        /// arrives without a picture path (the headless harness, a host-simulated room) is real and
        /// invisible rather than an error.
        ///
        /// <para><b>Created for both terrain paths.</b> The decal is the one piece of the picture that
        /// neither renderer owns: the quarter renderer draws the terrain as a mesh and the shipped path
        /// composites one sprite per cell, and neither can accept a stamp at an arbitrary pixel. A layer
        /// of pooled sprites above <see cref="MapSortingLayers.MainTiles"/> is the answer for both, so
        /// this is built once in <c>Initialize</c> regardless of which path runs.</para>
        /// </summary>
        private TileDecalLayer tileDecalLayer;

        private RoomBackdropRenderer roomBackdropRenderer;
        private RoomObjectVisualManager roomObjectVisualManager;
        private RoomUnitSpawner roomUnitSpawner;
        private PFE.Systems.Map.Scripting.AreaTriggerSystem areaTriggerSystem;

        /// <summary>
        /// The player whose light drives the fog — <b>the player, not its transform</b>, because the
        /// light is not at the transform's origin. See
        /// <see cref="FogOcclusionMath.ResolvePlayerLightPixelOffset"/>: AS3 puts the player's light
        /// 12 px in front of the unit and 75.3 % of the way up its sprite
        /// (<c>Location.lighting():3137-3140</c>), and both terms need the unit's own state — its
        /// facing and its sprite height. Cached so the per-frame path does not search for it.
        /// </summary>
        private PlayerController visibilityRevealTargetPlayer;

        /// <summary>
        /// The port's damage authority, forwarded to every <see cref="RoomUnitSpawner"/> this
        /// controller builds.
        /// </summary>
        /// <remarks>
        /// <para>Held here rather than read from a container because this controller is a scene object
        /// with no <c>[Inject]</c> of its own — <c>MapBridge</c> is the injected one, and it owns this
        /// component as a serialized field. <c>MapBridge</c> hands it over; see
        /// <see cref="SetDamageSystem"/>.</para>
        ///
        /// <para>Stored before the first room is built in the normal order (MapBridge's
        /// <c>Construct</c> runs, then <c>Start</c> kicks off world generation), but a later handover
        /// still reaches a spawner that already exists, so the two are not order-dependent.</para>
        /// </remarks>
        private PFE.Systems.Combat.DamageSystem damageSystem;

        /// <summary>
        /// The fixed-step simulation, forwarded to every <see cref="RoomUnitSpawner"/> this controller
        /// builds so a motor-less unit steps on <c>SimLoop</c> rather than Unity's <c>FixedUpdate</c>.
        /// </summary>
        /// <remarks>
        /// Held here for the same reason <see cref="damageSystem"/> is: this controller is a scene
        /// object with no <c>[Inject]</c> of its own, and <c>MapBridge</c> — the injected one — owns it
        /// as a serialized field, so the handover has to be walked down by hand. Stored before the
        /// first room is built in the normal order, but <see cref="AttachSimulation"/> also reaches a
        /// spawner that already exists, so the two are not order-dependent.
        /// </remarks>
        private PFE.Core.SimClock simClock;
        private PFE.Core.SimLoop simLoop;

        /// <summary>
        /// The effect-definition resolver, forwarded to every <see cref="RoomUnitSpawner"/> this
        /// controller builds so a spawned unit's status effects can resolve their ids.
        /// </summary>
        /// <remarks>
        /// Held here for the same reason <see cref="damageSystem"/> is: this controller is a scene
        /// object with no <c>[Inject]</c> of its own, and <c>MapBridge</c> — the injected one — owns it
        /// as a serialized field, so the handover is walked down by hand. Stored before the first room
        /// is built in the normal order, but <see cref="SetEffectResolver"/> also reaches a spawner that
        /// already exists, so the two are not order-dependent.
        /// </remarks>
        private PFE.Systems.Effects.IEffectDefinitionResolver effectResolver;

        /// <summary>
        /// The container, forwarded to every <see cref="RoomUnitSpawner"/> this controller builds so a
        /// spawned enemy can reach the weapon and audio services <c>[Inject]</c> cannot deliver to it.
        /// </summary>
        /// <remarks>
        /// Held here for the same reason <see cref="damageSystem"/> is: this controller is a scene
        /// object with no <c>[Inject]</c> of its own, and <c>MapBridge</c> — the injected one — owns it
        /// as a serialized field, so the handover has to be walked down by hand. Stored before the
        /// first room is built in the normal order, but <see cref="SetCombatServices"/> also reaches a
        /// spawner that already exists, so the two are not order-dependent.
        /// </remarks>
        private VContainer.IObjectResolver resolver;

        /// <summary>
        /// The live particle population and its art catalogue, handed down the same chain as
        /// <see cref="effectResolver"/> (this controller is a scene object with no <c>[Inject]</c> of its
        /// own, so <c>MapBridge</c> walks them down by hand).
        /// </summary>
        private PFE.Systems.Particles.ParticleWorld particleWorld;
        private PFE.Systems.Particles.Rendering.ParticleSpriteCatalog particleCatalog;

        /// <summary>
        /// The two room-scoped particle adapters. Both are handed the current room's tile query in
        /// <see cref="Initialize"/> and cleared in <see cref="ClearVisuals"/>.
        ///
        /// <para><b>Why this controller owns the push.</b> Both adapters need the room's
        /// <c>ITileQueryService</c> — the water adapter for the <c>water=</c> lifetime rule, the emitter
        /// for the world→AS3 coordinate conversion — and this is the room-scoped object that holds
        /// <c>roomInstance</c> and already owns the particle view. Nothing else in the chain knows which
        /// room is current, and a stale query would convert every particle against the previous room's
        /// origin: correct in the room everyone tests in, wrong one land step away.</para>
        /// </summary>
        private PFE.Systems.Particles.Adapters.TileQueryParticleWater particleTileWater;
        private PFE.Systems.Particles.Adapters.RoomParticleEmitter particleEmitter;

        /// <summary>
        /// The room's particle view. Created lazily by <see cref="EnsureParticleRenderer"/>, because this
        /// controller's <c>transform</c> is the room root and it exists from scene load — the renderer can
        /// be attached long before any room is built.
        /// </summary>
        private PFE.Systems.Particles.Rendering.ParticleRenderer particleRenderer;

        /// <summary>
        /// The room height <see cref="particleRenderer"/> was last attached with, or <c>-1</c> when it
        /// has never been attached. <see cref="EnsureParticleRenderer"/> re-attaches whenever the current
        /// room's height differs from this.
        ///
        /// <para><b>Why a cache rather than "attach once".</b> This renderer outlives the room it is
        /// created for: <c>MapBridge</c>'s constructor hands the particle world down before any
        /// <see cref="RoomInstance"/> exists, so the first attach happens with
        /// <c>WorldConstants.ROOM_HEIGHT</c> — 25 — and <see cref="ClearVisuals"/> deliberately keeps the
        /// renderer alive across rooms. With no re-attach, every particle in any room that is not 25
        /// tiles tall is mirrored about the wrong mid-height. That is 2 x (height - 25) x 0.4 units of
        /// vertical displacement: invisible in the authored campaign, 2.8 units in the default
        /// RandomRooms canvas (32), and <b>30 units — most of the room — at 200x100</b>, where an
        /// explosion's flash and sparks land far below the wall it just hit. Reported as "explosion far
        /// away from impact point" in large random rooms.</para>
        /// </summary>
        private int particleRendererRoomHeightTiles = -1;

        /// <summary>
        /// Whether fog of war / darkness overlay is disabled (revealed).
        /// </summary>
        public bool FogOfWarDisabled
        {
            get => fogOfWarDisabled;
            set => SetFogOfWarDisabled(value);
        }

        /// <summary>
        /// The quarter terrain renderer for the current room, or null when its build failed (missing
        /// art asset or shader — an error, logged at build time).
        ///
        /// <para>Read-only and read by nothing in the game: it exists so a debug tool can answer "did the
        /// room actually get a picture" without searching the hierarchy, and so the console and the
        /// hierarchy agree about which renderer is live.</para>
        ///
        /// <para><b>Deliberately not named <c>RoomTerrainRenderer</c>.</b> A member with a type's name
        /// hides that type inside its own class, and this file uses
        /// <c>AddComponent&lt;RoomTerrainRenderer&gt;()</c> a few lines below — the generic argument would
        /// then resolve against the property and fail with a message that names the property, not the
        /// shadowing.</para>
        /// </summary>
        public RoomTerrainRenderer QuadTerrainRenderer => roomTerrainRenderer;

        /// <summary>
        /// Enable or disable fog of war in this room.
        /// </summary>
        public void SetFogOfWarDisabled(bool disabled)
        {
            fogOfWarDisabled = disabled;
            if (roomBackdropRenderer != null)
            {
                roomBackdropRenderer.SetFogOfWarDisabled(disabled);
            }
            if (fogOfWarParent != null)
            {
                fogOfWarParent.gameObject.SetActive(!disabled);
            }
        }

        /// <summary>
        /// Permanently reveal all tiles in the current room's visibility mask.
        /// </summary>
        public void RevealFogOfWar()
        {
            if (roomBackdropRenderer != null)
            {
                roomBackdropRenderer.RevealAll();
            }
        }

        /// <summary>
        /// Get the room instance this controller renders.
        /// </summary>
        public RoomInstance RoomInstance => roomInstance;

        /// <summary>
        /// Get the area trigger system for this room.
        /// </summary>
        public PFE.Systems.Map.Scripting.AreaTriggerSystem AreaTriggerSystem => areaTriggerSystem;

        /// <summary>
        /// Give this controller the port's damage authority, which it forwards to the room's unit
        /// spawner so a prop impact on an enemy resolves through armour and vulnerabilities instead of
        /// as raw HP. See <c>RoomUnitSpawner</c>'s field remarks for why the spawner cannot get it from
        /// VContainer.
        /// </summary>
        /// <remarks>
        /// <b>Safe in either order, and it never rebuilds the spawner.</b> A spawner is stateful — it
        /// owns one GameObject per unit record — so replacing it would orphan every existing unit's
        /// GameObject and spawn a second copy of it. The handover is therefore a setter on the spawner
        /// that reaches the units already built as well as the ones still to come.
        /// </remarks>
        public void SetDamageSystem(PFE.Systems.Combat.DamageSystem system)
        {
            damageSystem = system;
            roomUnitSpawner?.SetDamageSystem(system);
        }

        /// <summary>
        /// Hand this controller the fixed-step simulation, so the units it spawns step on the sim clock
        /// instead of Unity's <c>FixedUpdate</c>.
        /// </summary>
        /// <remarks>
        /// <b>Safe in either order, and it never rebuilds the spawner.</b> Same shape as
        /// <see cref="SetDamageSystem"/> and for the same reason: the spawner is stateful — it owns one
        /// GameObject per unit record — so replacing it would orphan every existing unit and spawn a
        /// duplicate. The stored clock is used by the next <c>Initialize</c>; the setter on the spawner
        /// covers a room that was already built.
        /// </remarks>
        public void AttachSimulation(PFE.Core.SimClock clock, PFE.Core.SimLoop loop)
        {
            simClock = clock;
            simLoop = loop;
            roomUnitSpawner?.AttachSimulation(clock, loop);
        }

        /// <summary>
        /// Hand the room's units the loop whose <c>UnitWorld</c> holds their live records — the
        /// storage half of <see cref="AttachSimulation"/>, and unconditional where that one is gated
        /// on <c>SimTickUnits || UnitMotor</c>.
        /// </summary>
        /// <remarks>
        /// <b>Why this cannot ride the drive handover.</b> The snapshot projector reads records out of
        /// the world's slot array. A unit that never learns the loop keeps its record in a private
        /// fallback, is absent from that array, and is therefore projected by nobody — with every
        /// counter reading healthy, because nothing was skipped: it was never there. On a default build
        /// both unit flags are false, so gating storage on them made every NPC invisible to every peer
        /// (play-test #9: <c>live=7 sync=7 noId=0</c> beside <c>projUnits=1</c>).
        /// </remarks>
        public void BindSimWorld(PFE.Core.SimLoop loop)
        {
            roomUnitSpawner?.BindSimWorld(loop);
        }

        /// <summary>
        /// Give this controller the resolver that turns an effect id into its template, which it
        /// forwards to the room's unit spawner so a spawned NPC can carry status effects.
        /// </summary>
        /// <remarks>
        /// <b>Safe in either order, and it never rebuilds the spawner.</b> Same shape as
        /// <see cref="SetDamageSystem"/> and for the same reason: the spawner is stateful — it owns one
        /// GameObject per unit record — so replacing it would orphan every existing unit and spawn a
        /// duplicate. The stored resolver is used by the next <c>Initialize</c>; the setter on the
        /// spawner covers a room that was already built.
        /// </remarks>
        public void SetEffectResolver(PFE.Systems.Effects.IEffectDefinitionResolver resolver)
        {
            effectResolver = resolver;
            roomUnitSpawner?.SetEffectResolver(resolver);
        }

        /// <summary>
        /// Give this controller the container, which it forwards to the room's unit spawner so a
        /// spawned enemy can resolve the weapon and audio services it cannot get from <c>[Inject]</c>.
        /// </summary>
        /// <remarks>
        /// <b>Safe in either order, and it never rebuilds the spawner.</b> Same shape as
        /// <see cref="SetDamageSystem"/> and for the same reason: the spawner is stateful — it owns one
        /// GameObject per unit record — so replacing it would orphan every existing unit and spawn a
        /// duplicate. The stored container is used by the next <c>Initialize</c>; the setter on the
        /// spawner covers a room that was already built.
        /// </remarks>
        public void SetCombatServices(VContainer.IObjectResolver objectResolver)
        {
            resolver = objectResolver;
            roomUnitSpawner?.SetCombatServices(objectResolver);
        }

        /// <summary>
        /// The scene's sound service, resolved from the container handed to
        /// <see cref="SetCombatServices"/>, or null when there is none (a fixture, or a scene without a
        /// <c>SoundService</c> — which is the legitimate silent answer, same as the retired
        /// <c>SoundBus.Current</c> returning null). Resolved per call, like
        /// <c>RoomUnitSpawner.EnsureCombatServices</c>: a missing registration must not take the room
        /// build down, and one try/catch per room Initialize is free next to the terrain build.
        /// </summary>
        private PFE.Systems.Audio.ISoundService ResolveSoundService()
        {
            if (resolver == null) return null;
            try
            {
                return (PFE.Systems.Audio.ISoundService)resolver.Resolve(typeof(PFE.Systems.Audio.ISoundService));
            }
            catch { return null; }
        }

        /// <summary>
        /// The container's shared unit-view pool, resolved the same lazy way as the sound service —
        /// this controller is AddComponent-built, so [Inject] never runs on it. Thread J: one pool
        /// serves every room's spawner, which is what lets a view released by the room being left be
        /// reused by the room being entered. A null resolver (fixture-built controller) reads as
        /// null, and the spawner keeps its inline visual path.
        /// </summary>
        private PFE.Entities.Units.UnitViewPool ResolveUnitViewPool()
        {
            if (resolver == null) return null;
            try
            {
                return (PFE.Entities.Units.UnitViewPool)resolver.Resolve(typeof(PFE.Entities.Units.UnitViewPool));
            }
            catch { return null; }
        }

        /// <summary>
        /// The container's campaign singleton, resolved the same lazy way as the sound service — this
        /// controller is AddComponent-built, so [Inject] never runs on it and the resolver is pushed
        /// by <see cref="SetCombatServices"/>. Thread E: handed to the AreaTriggerSystem this
        /// controller constructs, so the trigger layer prefers the injected instance over the tracked
        /// static. A null resolver (fixture-built controller) reads as null, and every consumer's
        /// static fallback covers that exactly as before.
        /// </summary>
        private PFE.Systems.Campaign.CampaignManager ResolveCampaign()
        {
            if (resolver == null) return null;
            try
            {
                return (PFE.Systems.Campaign.CampaignManager)resolver.Resolve(typeof(PFE.Systems.Campaign.CampaignManager));
            }
            catch { return null; }
        }

        /// <summary>
        /// The container's script system, resolved the same lazy way as the sound service — this
        /// controller is AddComponent-built and the resolver is pushed, never injected. Thread E:
        /// preferred over the <c>ScriptSystem.Current</c> static at the register/unregister sites, and
        /// handed to the AreaTriggerSystem this controller constructs.
        /// </summary>
        private PFE.Systems.Map.Scripting.ScriptSystem ResolveScriptSystem()
        {
            if (resolver == null) return null;
            try
            {
                return (PFE.Systems.Map.Scripting.ScriptSystem)resolver.Resolve(typeof(PFE.Systems.Map.Scripting.ScriptSystem));
            }
            catch { return null; }
        }

        /// <summary>
        /// The script system the room publishes its <c>@targ</c> host through — the injected instance
        /// when the resolver can provide it, otherwise the tracked static the containerless paths
        /// still serve. A property (re-read per call), not a captured local, so a scene-teardown
        /// order where the system is disposed before this controller still reads null-tolerantly.
        /// </summary>
        private PFE.Systems.Map.Scripting.ScriptSystem ActiveScriptSystem =>
            ResolveScriptSystem() ?? PFE.Systems.Map.Scripting.ScriptSystem.Current;

        /// <summary>
        /// Hands the room the particle population and its art catalogue, and creates the view.
        ///
        /// <para><b>Why the room owns the particles.</b> AS3 adds each <c>Part</c> to the
        /// <b><c>Location</c></b> (<c>Emitter.as:362</c>), so particles are room-scoped: they are drawn
        /// above the room's foreground tiles and below its water and lighting overlays, and they die with
        /// the room. Parenting them to a unit instead gives the player muzzle smoke that follows them
        /// around the map.</para>
        ///
        /// <para><b>Both arguments are stored, not just used.</b> <see cref="EnsureParticleRenderer"/>
        /// re-creates the view if a visual clear removed it, so it needs the collaborators to survive
        /// here rather than being captured once.</para>
        /// </summary>
        public void SetParticleWorld(
            PFE.Systems.Particles.ParticleWorld world,
            PFE.Systems.Particles.Rendering.ParticleSpriteCatalog catalog)
        {
            particleWorld = world;
            particleCatalog = catalog;
            EnsureParticleRenderer();
        }

        /// <summary>
        /// Hands down the two room-scoped particle adapters and pushes the current room's tile query
        /// into them — see <see cref="particleTileWater"/> for why this controller owns that push.
        /// </summary>
        public void SetParticleAdapters(
            PFE.Systems.Particles.Adapters.TileQueryParticleWater tileWater,
            PFE.Systems.Particles.Adapters.RoomParticleEmitter emitter)
        {
            particleTileWater = tileWater;
            particleEmitter = emitter;

            // Pushed here as well as in Initialize: MapBridge hands the adapters down after the first
            // room may already have been built, and an adapter that missed its only push would answer
            // dry and refuse to emit for the whole session.
            PushParticleTileQuery();

            // Same reason, one layer down: the first room's units were built before this arrived, so
            // the spawner has to reach back and hand them the emitter. Without this the opening room's
            // effects would never draw while every later room's would — a difference that looks like a
            // room-specific bug rather than a missed handover.
            roomUnitSpawner?.SetParticleEmitter(emitter);

            // And the same handover for the scripted unlock's `shine()` (Interact.as:1678-1686): the
            // trigger layer is built before this adapter exists, so without this push the begDoor
            // cutscene's unlock in the opening room would flash nothing while later rooms worked.
            areaTriggerSystem?.SetParticleEmitter(emitter);
        }

        /// <summary>
        /// Builds the current room's tile query and pushes it into both particle adapters, or clears
        /// them when there is no room. Null is the honest answer for a teardown: the adapters then
        /// answer dry and refuse to emit rather than converting against a room that is gone.
        /// </summary>
        private void PushParticleTileQuery()
        {
            PFE.Systems.Map.TileQuery.ITileQueryService query = roomInstance != null
                ? new PFE.Systems.Map.TileQuery.UnifiedTileQueryService(roomInstance)
                : null;

            particleTileWater?.SetTileQuery(query);
            particleEmitter?.SetTileQuery(query);
        }

        /// <summary>
        /// Creates the particle view under the room root if it is missing, and keeps its <b>room
        /// height</b> in step with the room currently shown.
        ///
        /// <para>Called from <see cref="SetParticleWorld"/>, from <see cref="Initialize"/> and again
        /// every frame from <see cref="UpdateVisuals"/>. The per-frame call is deliberate: <see
        /// cref="ClearVisuals"/> may tear the child down on a room rebuild, and a renderer that is never
        /// re-created presents as "particles worked, then stopped after the first room transition" — the
        /// kind of failure that costs an afternoon. The creation guard is a single null test.</para>
        ///
        /// <para><b>The height is re-read on every call, not just at creation.</b> It used to be an
        /// early return when the renderer existed, which froze the mirror at whatever room (or the 25-tile
        /// default) was current the first time <see cref="SetParticleWorld"/> ran — i.e. before any room
        /// existed. See <see cref="particleRendererRoomHeightTiles"/> for the arithmetic and the symptom.
        /// </para>
        /// </summary>
        private void EnsureParticleRenderer()
        {
            if (particleWorld == null || particleCatalog == null) return;

            if (particleRenderer == null)
            {
                var rendererObject = new GameObject("__ParticleRenderer");
                rendererObject.transform.SetParent(transform, false);

                particleRenderer = rendererObject.AddComponent<PFE.Systems.Particles.Rendering.ParticleRenderer>();
                particleRenderer.Initialize(particleWorld, particleCatalog);
                particleRendererRoomHeightTiles = -1;
            }

            // The room root IS this controller's transform, and it is the space `ParticleState.X/Y`
            // (room-local pixels) are expressed in. Attaching anywhere else displaces every particle by a
            // room width in any room that is not at the origin.
            //
            // The height goes with it because `ParticleState.Y` is AS3's downward axis and the port's is
            // upward: the renderer mirrors about the room height, so it must be the ROOM's height and not
            // the 25-tile default. `roomInstance` is the same object the tile grid and doors are built
            // from, so all three agree — but only once a room has been assigned, which is why this is
            // re-checked rather than written once at creation.
            int roomHeightTiles = roomInstance != null ? roomInstance.height : WorldConstants.ROOM_HEIGHT;
            if (roomHeightTiles == particleRendererRoomHeightTiles) return;

            particleRenderer.AttachTo(transform, roomHeightTiles);
            particleRendererRoomHeightTiles = roomHeightTiles;
        }

        /// <summary>
        /// Fired when an area trigger executes a gotoland command to transition to another land.
        /// </summary>
        public event Action<string> OnGotoLand;

        /// <summary>
        /// The <c>goto x y</c> half — AS3 <c>Land.gotoXY</c> (<c>Land.as:1277-1301</c>): move the player
        /// into the room at that grid position of the current land and put him on its spawn point.
        ///
        /// <para><b>Why this is a method and not a lambda.</b> It has to resolve the player per call: the
        /// controller is built once per room and the player can be replaced by a respawn or a land
        /// rebuild. A captured reference would teleport a destroyed body, which throws nothing and moves
        /// nothing.</para>
        ///
        /// <para><b>The bounds clamp is <c>TransitionToRoom</c>'s own.</b> <c>Land.gotoXY</c> clamps to
        /// <c>minLocX..maxLocX-1</c> before activating; the port's equivalent is the room lookup, which
        /// misses for an out-of-grid coordinate and reports it. An authored <c>goto</c> outside the grid
        /// is a data error, not a value to silently saturate.</para>
        /// </summary>
        void HandleGotoRoom(int roomX, int roomY)
        {
            RoomTransitionManager transitions = RoomTransitionManager.Instance;
            if (transitions == null)
            {
                Debug.LogWarning($"[RoomVisualController] `goto {roomX} {roomY}` could not run: there is " +
                                 "no RoomTransitionManager, so there is no land to move within.");
                return;
            }

            PFE.Entities.Player.PlayerController player = PFE.Core.SinglePlayerSlotContext.Current.GetPlayer(0);
            if (player == null)
            {
                Debug.LogWarning($"[RoomVisualController] `goto {roomX} {roomY}` could not run: no player " +
                                 "is registered, so there is nobody to move.");
                return;
            }

            transitions.TransitionToRoom(new Vector3Int(roomX, roomY, 0), player.gameObject);
        }

        /// <summary>
        /// Is this room currently visible?
        /// </summary>
        public bool IsVisible => isVisible;
        public bool ShowContourDebugOverlay
        {
            get => showContourDebugOverlay;
            set => showContourDebugOverlay = value;
        }

        public bool UseLongDebugExport
        {
            get => useLongDebugExport;
            set => useLongDebugExport = value;
        }

        /// <summary>
        /// Assign the render assets this controller draws from — the material database the quarter
        /// terrain renderer projects, and the background lookup the backdrop and the land's
        /// <c>fon</c> plane read. A null background lookup leaves the current one in place, so a
        /// caller that has no opinion does not erase the scene's wiring.
        ///
        /// <para><c>TileTextureLookup</c> is not an argument: the backdrop's backwall texture is the
        /// one remaining consumer, and it comes from the serialized field on this scene component.
        /// </para>
        /// </summary>
        public void ConfigureRenderAssets(MaterialRenderDatabase materialDatabase, RoomBackgroundLookup backgroundLookup = null)
        {
            materialRenderDb = materialDatabase;
            if (backgroundLookup != null)
            {
                roomBackgroundLookup = backgroundLookup;
            }
        }

        /// <summary>
        /// Host-only predicate indicating whether an outgoing room still has remote peers occupying it
        /// and should be parked into background simulation instead of destroyed during a local camera
        /// transition. Null in single-player and on clients.
        /// </summary>
        public System.Func<RoomInstance, bool> ShouldKeepRoomSimulatingInBackground { get; set; }

        private sealed class BackgroundRoomSim
        {
            public RoomInstance Room;
            public Transform BgObjectsParent;
            public Transform PhysObjectsParent;
            public RoomObjectVisualManager ObjectManager;
            public RoomUnitSpawner UnitSpawner;
            public PFE.Systems.Map.Scripting.AreaTriggerSystem AreaTriggers;
        }

        private readonly Dictionary<RoomInstance, BackgroundRoomSim> _backgroundSims =
            new Dictionary<RoomInstance, BackgroundRoomSim>(4);
        private Transform _backgroundSimParent;
        private Transform _activeBgObjectsGroup;
        private Transform _activePhysObjectsGroup;

        private Transform EnsureBackgroundSimParent()
        {
            if (_backgroundSimParent == null)
            {
                var go = new GameObject("BackgroundSimRooms");
                // Deliberately NOT parented to RoomVisualController.transform: Initialize() moves
                // this controller's transform to the host's presentation room origin on every room
                // transition, which would teleport every background-simulated room right on top of
                // the room the host just entered.
                go.transform.position = Vector3.zero;
                _backgroundSimParent = go.transform;
            }
            return _backgroundSimParent;
        }

        private static void SetRenderersVisible(Transform root, bool visible)
        {
            if (root == null) return;
            Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
            bool hide = !visible;
            for (int i = 0; i < renderers.Length; i++)
            {
                // forceRenderingOff rather than enabled: animated props (RoomObjectVisualManager)
                // and NPCs (UnitNPCController/NpcVisualAnimator) write Renderer.enabled during
                // updates, which used to re-show parked rooms' props and bubbles; forceRenderingOff
                // suppresses drawing unconditionally while preserving each renderer's true enabled
                // state when the room is adopted back into presentation.
                if (renderers[i] != null) renderers[i].forceRenderingOff = hide;
            }
        }

        /// <summary>
        /// Host only: ensure <paramref name="room"/> has live unit spawners, container/door presenters,
        /// and trigger hosts simulating in the background when a remote peer enters a room the host's
        /// camera is not currently presenting.
        /// </summary>
        public void EnsureBackgroundRoomSimulation(RoomInstance room)
        {
            if (room == null || ReferenceEquals(room, roomInstance) || _backgroundSims.ContainsKey(room))
            {
                return;
            }

            debugSettings = ResolveDebugSettings();
            Transform simParent = EnsureBackgroundSimParent();
            Vector3 roomWorldPos = GetRoomWorldPosition(room);

            var bgGo = new GameObject("BgSim_Obj_" + room.id);
            bgGo.transform.SetParent(simParent, false);
            bgGo.transform.position = roomWorldPos;
            var physGo = new GameObject("BgSim_Phys_" + room.id);
            physGo.transform.SetParent(simParent, false);
            physGo.transform.position = roomWorldPos;

            var triggers = new PFE.Systems.Map.Scripting.AreaTriggerSystem(
                promptPublisher: null,
                markerPublisher: null,
                landTransitionPublisher: null,
                luaBridge: null,
                landHost: null,
                campaign: ResolveCampaign(),
                scriptSystem: ResolveScriptSystem());
            triggers.OnGotoLand += land => OnGotoLand?.Invoke(land);
            ActiveScriptSystem?.RegisterObjectHost(room, triggers);

            var objMgr = new RoomObjectVisualManager(room, bgGo.transform, physGo.transform, triggers, ResolveSoundService());
            objMgr.RefreshAll();

            var spawner = new RoomUnitSpawner(
                room, physGo.transform, damageSystem: damageSystem,
                simClock: simClock, simLoop: simLoop, effectResolver: effectResolver,
                particleEmitter: particleEmitter,
                useTileMotor: debugSettings != null && debugSettings.UnitMotor,
                resolver: resolver,
                unitViewPool: debugSettings != null && debugSettings.PooledUnitViews
                    ? ResolveUnitViewPool()
                    : null);
            spawner.RefreshAll();

            triggers.SetUnitHost(spawner);
            triggers.SetAreaUnitHost(spawner);
            triggers.SetParticleEmitter(particleEmitter);
            spawner.SetScriptHosts(triggers, triggers);

            SetRenderersVisible(bgGo.transform, false);
            SetRenderersVisible(physGo.transform, false);

            _backgroundSims[room] = new BackgroundRoomSim
            {
                Room = room,
                BgObjectsParent = bgGo.transform,
                PhysObjectsParent = physGo.transform,
                ObjectManager = objMgr,
                UnitSpawner = spawner,
                AreaTriggers = triggers,
            };
        }

        /// <summary>Host only: tear down a background-simulated room once all peers have left it.</summary>
        public void ReleaseBackgroundRoomSimulation(RoomInstance room)
        {
            if (room == null) return;
            BackgroundRoomSim sim;
            if (!_backgroundSims.TryGetValue(room, out sim)) return;
            _backgroundSims.Remove(room);
            DestroyBackgroundSim(sim);
        }

        /// <summary>Tear down every background-simulated room (land transition or controller destroy).</summary>
        public void ClearAllBackgroundRoomSimulations()
        {
            if (_backgroundSims.Count > 0)
            {
                var all = new List<BackgroundRoomSim>(_backgroundSims.Values);
                _backgroundSims.Clear();
                for (int i = 0; i < all.Count; i++)
                {
                    DestroyBackgroundSim(all[i]);
                }
            }

            if (_backgroundSimParent != null)
            {
                DestroyObject(_backgroundSimParent.gameObject);
                _backgroundSimParent = null;
            }
        }

        private void DestroyBackgroundSim(BackgroundRoomSim sim)
        {
            if (sim == null) return;
            sim.ObjectManager?.DestroyAll();
            sim.UnitSpawner?.DestroyAll();
            sim.AreaTriggers?.Dispose();
            if (sim.Room != null) ActiveScriptSystem?.UnregisterObjectHost(sim.Room);
            if (sim.BgObjectsParent != null) DestroyObject(sim.BgObjectsParent.gameObject);
            if (sim.PhysObjectsParent != null) DestroyObject(sim.PhysObjectsParent.gameObject);
        }

        private void ParkCurrentRoomIfStillOccupied(RoomInstance nextRoom)
        {
            if (roomInstance == null || ReferenceEquals(roomInstance, nextRoom)) return;
            if (ShouldKeepRoomSimulatingInBackground == null || !ShouldKeepRoomSimulatingInBackground(roomInstance)) return;
            if (roomObjectVisualManager == null && roomUnitSpawner == null) return;
            if (_backgroundSims.ContainsKey(roomInstance)) return;

            Transform simParent = EnsureBackgroundSimParent();
            Vector3 parkedWorldPos = GetRoomWorldPosition(roomInstance);
            if (_activeBgObjectsGroup != null)
            {
                _activeBgObjectsGroup.SetParent(simParent, false);
                _activeBgObjectsGroup.position = parkedWorldPos;
                SetRenderersVisible(_activeBgObjectsGroup, false);
            }
            if (_activePhysObjectsGroup != null)
            {
                _activePhysObjectsGroup.SetParent(simParent, false);
                _activePhysObjectsGroup.position = parkedWorldPos;
                SetRenderersVisible(_activePhysObjectsGroup, false);
            }

            _backgroundSims[roomInstance] = new BackgroundRoomSim
            {
                Room = roomInstance,
                BgObjectsParent = _activeBgObjectsGroup,
                PhysObjectsParent = _activePhysObjectsGroup,
                ObjectManager = roomObjectVisualManager,
                UnitSpawner = roomUnitSpawner,
                AreaTriggers = areaTriggerSystem,
            };

            // Detach before ClearVisuals so only terrain/backdrop/decals are cleared while
            // the live units, containers, and doors keep simulating for the peer still in that room.
            _activeBgObjectsGroup = null;
            _activePhysObjectsGroup = null;
            roomObjectVisualManager = null;
            roomUnitSpawner = null;
            areaTriggerSystem = null;
        }

        /// <summary>
        /// Initialize the room visual controller.
        /// </summary>
        public void Initialize(RoomInstance room)
        {
            // Drop the previous room's prob step before anything else. The hook is a single slot on the
            // room and holds a delegate onto THIS component; leaving it behind would let a room that has
            // been parked as a background simulation keep stepping a controller that now presents a
            // different room. The method also guards on identity — this is the cheap half.
            if (roomInstance != null && roomInstance.ProbStepHook != null &&
                roomInstance.ProbStepHook.Target == (object)this)
            {
                roomInstance.ProbStepHook = null;
            }

            // Same rule for the autoclose fire slot: one slot per room, holding a delegate onto THIS
            // component, so a parked room must not keep firing into the controller that moved on.
            if (roomInstance != null && roomInstance.AutoCloseHook != null &&
                roomInstance.AutoCloseHook.Target == (object)this)
            {
                roomInstance.AutoCloseHook = null;
            }

            // And the same for the lightning plates: a parked room must not keep firing a controller
            // that now presents a different room.
            if (roomInstance != null && roomInstance.MolnHook != null &&
                roomInstance.MolnHook.Target == (object)this)
            {
                roomInstance.MolnHook = null;
            }

            if (isInitialized)
            {
                ParkCurrentRoomIfStillOccupied(room);
                ClearVisuals();
            }

            debugSettings = ResolveDebugSettings();
            if (debugSettings != null && debugSettings.LogRoomRenderingLifecycle)
            {
                Debug.Log($"[RoomVisualController] Initializing room {room?.id}...");
            }

            roomInstance = room;

            // Hand this room its prob step (AS3 `Location.step` → `prob.step()`, `Location.as:3355-3358`).
            // Bound here, not driven from a tick of our own: the wave countdown is a FRAME count at
            // 30 fps, and this component's per-frame method is `LateUpdate`. Only `RoomInstance.Update`
            // is the port's 30 Hz step. The setter is above so a parked room cannot keep calling us.
            if (roomInstance != null)
            {
                roomInstance.ProbStepHook = StepProbRoom;

                // `Interact.step`'s autoclose fire slot (Interact.as:630-637). Bound next to the prob
                // step because it is the same kind of thing: a 30 Hz countdown owned by the room, whose
                // effect needs something the room cannot hold.
                roomInstance.AutoCloseHook = StepAutoClose;

                // `Box.step`'s lightning discharge (`Box.as:554-569` -> `attMoln`, `:730-743`). Same
                // kind of binding: a 30 Hz countdown the room owns, whose consequence needs bodies the
                // room does not hold.
                roomInstance.MolnHook = StepMoln;
            }

            Profiler.Mark("room.resolveTileDb");
            visibilityRevealTargetPlayer = null;

            // Point the particle adapters at THIS room. Done here rather than at the particle-view
            // creation below because the adapters are pushed, not injected, and this is the first
            // moment the room is known. Null room pushes null, which is the honest teardown answer.
            PushParticleTileQuery();

            // Check whether this room is already simulating live in the background (e.g. a co-op peer
            // entered it first). Adopting it avoids re-spawning enemies/containers/doors from scratch.
            BackgroundRoomSim adopted = null;
            if (room != null && _backgroundSims.TryGetValue(room, out adopted))
            {
                _backgroundSims.Remove(room);
            }

            if (adopted != null && adopted.AreaTriggers != null)
            {
                areaTriggerSystem = adopted.AreaTriggers;
            }
            else
            {
                // The scripting/trigger layer is not a rendering concern, so create and wire it BEFORE
                // the render-asset guards below. Otherwise a missing tile database leaves
                // AreaTriggerSystem null, which silently kills the OnGotoLand forwarding chain that
                // MapBridge subscribes to.
                areaTriggerSystem = new PFE.Systems.Map.Scripting.AreaTriggerSystem(
                    promptPublisher: null,
                    markerPublisher: null,
                    landTransitionPublisher: null,
                    luaBridge: null,
                    landHost: null,
                    campaign: ResolveCampaign(),
                    scriptSystem: ResolveScriptSystem());
                areaTriggerSystem.OnGotoLand += land => OnGotoLand?.Invoke(land);

                // AS3 `goto x y` → `Land.gotoXY` (`Land.as:1277-1301`): clamp to the land's room grid,
                // `ativateLoc()`, `setGGToSpawnPoint()`. `TransitionToRoom` is the port's pair of those
                // two calls — it resolves the target `RoomInstance` and spawns the player at its centre.
                //
                // Only the PRESENTED room forwards this. The same wiring exists for a background room
                // (`EnsureBackgroundRoomSimulation`) for `OnGotoLand`, because a land change is
                // global — but a `goto` is "move the player to this room of this land", and a
                // background room's script must not be able to yank him into a room he is not in.
                areaTriggerSystem.OnGotoXY += HandleGotoRoom;

                // Publish this room's `@targ` host so a script that is NOT owned by a room can still
                // resolve a target against one. The caller that needs it is the land-level
                // `<scr eve='take' item='…'>` path: it starts from an inventory event on the player, which
                // knows the room it is standing in but has no way to reach the object host that serves it
                // (`RoomInstance` is plain map data with no back-reference to its renderer, deliberately).
                // This controller is the only thing that constructs an AreaTriggerSystem, so it is the only
                // place that can publish the pair.
                ActiveScriptSystem?.RegisterObjectHost(roomInstance, areaTriggerSystem);
            }

            if (room == null)
            {
                Debug.LogError("[RoomVisualController] Cannot initialize with null room!");
                return;
            }

            // Create parent transforms
            if (tileParent == null)
            {
                GameObject tileParentObj = new GameObject("Tiles");
                tileParentObj.transform.SetParent(transform);
                tileParent = tileParentObj.transform;
            }

            if (backgroundParent == null)
            {
                GameObject bgParentObj = new GameObject("Background");
                bgParentObj.transform.SetParent(transform);
                backgroundParent = bgParentObj.transform;
            }

            EnsureBackgroundTileParent();
            EnsureOverlayParents();
            EnsureObjectParents();
            CleanupLegacyOverlayChildren();
            EnsureDecalLayer();

            if (room.hasBackgroundLayer && room.backgroundRoom == null)
            {
                Debug.LogWarning($"[RoomVisualController] Room '{room.id}' expects a background layer, but no background room instance is attached.");
            }

            ApplyStoredRoomTintSettingsIfAvailable(room);
            ApplyStoredBackdropSettingsIfAvailable(room);
            Profiler.Mark("room.storedSettings.applied");
            roomBackdropRenderer = new RoomBackdropRenderer(
                room,
                tileTextureLookup,
                roomBackgroundLookup,
                roomBackdropSettingsLookup,
                GetCurrentRoomStorageKey(),
                backgroundParent,
                fogOfWarParent,
                backdropTextureScale,
                backdropTextureOffset,
                flipBackdropTextureX,
                flipBackdropTextureY,
                GetCurrentBackdropTintSettings(),
                backdropSharpenStrength,
                GetCurrentBackgroundAssetTintSettings(),
                disableBackdropShadowBakeForDebug);
                Profiler.Mark("room.backdropRenderer.ctor");

            using (Profiler.Region("room.kontur.calculateAll", "boot: expected trivial"))
            {
                KonturCalculator.CalculateAll(room);
            }

            // The terrain picture is a mesh built from the tile grid; the room's collision lives in
            // the tile grid itself, queried through ITileQueryService — since Stage D there are no
            // per-tile objects at all (the ~1 136 collider-only GameObjects this used to build went
            // with TileCollisionBuilder).
            using (Profiler.Region("room.terrain.quad", "quarter renderer — the room's terrain picture"))
            {
                BuildRoomTerrain(room);
            }

            if (debugSettings != null && debugSettings.LogRoomRenderingLifecycle)
            {
                Debug.Log($"[RoomVisualController] Quarter renderer built this room's terrain; " +
                          "collision is served from the tile grid.");
            }

            if (room.hasBackgroundLayer && room.backgroundRoom != null)
            {
                using (Profiler.Region("room.terrain.quad.bg", "quarter renderer for the Z-door background layer"))
                {
                    BuildBackgroundTerrain(room);
                }
            }

            using (Profiler.Region("room.backdrop.createVisuals", "boot: MEASURED 1453ms (2026-09-25) — 2nd largest item. Now split into backdrop.* sub-regions"))
            {
                roomBackdropRenderer.CreateVisuals();
                roomBackdropRenderer.SetFogOfWarDisabled(fogOfWarDisabled);
            }

            if (adopted != null && adopted.ObjectManager != null && adopted.UnitSpawner != null)
            {
                _activeBgObjectsGroup = adopted.BgObjectsParent;
                _activePhysObjectsGroup = adopted.PhysObjectsParent;
                if (_activeBgObjectsGroup != null)
                {
                    _activeBgObjectsGroup.SetParent(backgroundObjectParent, false);
                    _activeBgObjectsGroup.localPosition = Vector3.zero;
                    SetRenderersVisible(_activeBgObjectsGroup, true);
                }
                if (_activePhysObjectsGroup != null)
                {
                    _activePhysObjectsGroup.SetParent(backgroundPhysicalObjectParent, false);
                    _activePhysObjectsGroup.localPosition = Vector3.zero;
                    SetRenderersVisible(_activePhysObjectsGroup, true);
                }

                roomObjectVisualManager = adopted.ObjectManager;
                roomUnitSpawner = adopted.UnitSpawner;
                roomObjectVisualManager.RefreshAll();
                roomUnitSpawner.RefreshAll();
            }
            else
            {
                var bgGroupGo = new GameObject("RoomObj_" + room.id);
                bgGroupGo.transform.SetParent(backgroundObjectParent, false);
                _activeBgObjectsGroup = bgGroupGo.transform;

                var physGroupGo = new GameObject("RoomPhys_" + room.id);
                physGroupGo.transform.SetParent(backgroundPhysicalObjectParent, false);
                _activePhysObjectsGroup = physGroupGo.transform;

                roomObjectVisualManager = new RoomObjectVisualManager(room, _activeBgObjectsGroup, _activePhysObjectsGroup, areaTriggerSystem, ResolveSoundService());
                using (Profiler.Region("room.objects.refreshAll", "boot/transition: instantiate and refresh all room object visuals"))
                {
                    roomObjectVisualManager.RefreshAll();
                }

                // Units share the physical-object parent: they are bodies in the world, not backdrop.
                // This is the producer the unit layer was missing — until now room.units had readers
                // (RoomStateSnapshot, this controller's own bounds checks) and no instantiation site, so
                // every authored enemy existed as data and was never drawn.
                roomUnitSpawner = new RoomUnitSpawner(
                    room, _activePhysObjectsGroup, damageSystem: damageSystem,
                    simClock: simClock, simLoop: simLoop, effectResolver: effectResolver,
                    particleEmitter: particleEmitter,
                    // Stage C path 6: read once at build time, like every other flag on this seam.
                    useTileMotor: debugSettings != null && debugSettings.UnitMotor,
                    // The container the spawner reaches the weapon/audio services through. Without it a
                    // spawned enemy has no weapon stack and no voice — see RoomUnitSpawner's field remarks.
                    resolver: resolver,
                    // Thread J: pooled "Visual" children, when the flag is on. Read once at build time,
                    // like UnitMotor above; null keeps the inline-build path.
                    unitViewPool: debugSettings != null && debugSettings.PooledUnitViews
                        ? ResolveUnitViewPool()
                        : null);
                using (Profiler.Region("room.units.refreshAll", "boot/transition: instantiate and wire all room unit visuals & controllers"))
                {
                    roomUnitSpawner.RefreshAll();
                }
            }

            // ...and the floor loot, which is the one thing in this room that is NOT rebuilt from the
            // template: props and units come back from `room.objects` / `room.units`, which survive, and
            // loot comes back from `room.droppedItems`, which is the only place a dropped stack exists at
            // all. See WorldItemPickup.RestoreForRoom for why an already-live view is skipped (a save
            // applied to the room the player is standing in) and why an unresolvable id is retried
            // rather than dropped.
            using (Profiler.Region("room.loot.restore", "boot: floor loot rebuilt from the room's records"))
            {
                WorldItemPickup.RestoreForRoom(room);
            }
            Profiler.Mark("room.loot.restore");

            // ...and this is the line that makes a script's `@targ` able to name a UNIT.
            //
            // AS3 keeps ONE lookup table per land — `Script.as:218-236` resolves every `@targ` through
            // `this.land.uidObjs[param1.targ]`, and units register into it at spawn alongside objects.
            // The port split that table by ownership (objects on AreaTriggerSystem, live units on this
            // spawner), so the runner has to be able to reach both halves. Without this call the unit
            // half exists but is unreachable, and `surfStory`'s five `@targ="surfCalam"` actions are
            // dropped with "no object in the room matches that uid or code" — the exact symptom that
            // started the Calamity work.
            //
            // AFTER RefreshAll, because the host answers against the spawned GameObjects: a handover
            // before the units exist would resolve `surfCalam` to a record with no controller behind it.
            areaTriggerSystem.SetUnitHost(roomUnitSpawner);

            // ...and the same spawner for the OTHER question an Area asks of the unit list: "is one of
            // my bodies inside this rectangle" (`Area.as:316-331`). That is what moves the necromancer
            // between the eight `port` areas of `bossnecr1` — an activator the player-only trigger
            // collider can never see. Same ordering requirement as above: the host answers against
            // spawned GameObjects, so it must be handed over after RefreshAll.
            areaTriggerSystem.SetAreaUnitHost(roomUnitSpawner);

            // ...and the particle adapter, for the `shine()` that ends a scripted unlock
            // (Interact.as:1678-1686). Pushed here as well as in SetParticleAdapters because the two
            // orderings are both real: the adapter may arrive first (this path) or the room may be
            // built first (that one).
            areaTriggerSystem.SetParticleEmitter(particleEmitter);

            // ...and the same table, handed the other way, so a DIALOGUE script can resolve `@targ`.
            //
            // AS3 builds a dialogue's script with the land as its context (`NPC.as:322`,
            // `new Script(node, World.w.land, owner, true)`), and `Script.com` resolves every `@targ`
            // through `land.uidObjs` — objects and units in one table. The port splits that table by
            // ownership, so an NPC needs BOTH halves; `RoomUnitSpawner.UnitCommand` alone would let a
            // dialogue name a unit but not an object, and the shipped data does both
            // (`unlock targ="doorRBL1"`, `sign targ="worldMap"`, `check targ="rblCalam"`).
            //
            // `AreaTriggerSystem` implements all three host interfaces, so the same instance serves the
            // room's own runner and every NPC's dialogue runner — one lookup, two callers, which is what
            // the oracle has.
            roomUnitSpawner.SetScriptHosts(areaTriggerSystem, areaTriggerSystem);

            // ...and the fog read-back its noise ripple inverts (`Unit.getTileVisi`). The mask this
            // samples is the same one S.A.T.S. uses to admit a target, so a ripple and a S.A.T.S. cell
            // can never disagree about whether a unit is in cover.
            roomUnitSpawner.SetNoiseVisibilityProbe(FogVisibilityForNoiseRipple);

            EnsureBoundaryDoorTriggers(room);

            // Set world position
            Vector3 worldPos = GetRoomWorldPosition();
            transform.position = worldPos;
            if (debugSettings != null && debugSettings.LogRoomRenderingLifecycle)
            {
                Debug.Log($"[RoomVisualController] Room positioned at world: {worldPos}");
            }

            // Now that `roomInstance` is this room and the root sits at its origin, re-point the
            // particle view at this room's height. Done here rather than left to the next
            // UpdateVisuals so a room whose population emits (a scripted `shine()`, a spawn puff) is
            // drawn with the right mirror on the very frame it is built. Idempotent — it re-attaches
            // only when the height actually changed.
            EnsureParticleRenderer();

            isInitialized = true;
            if (debugSettings != null && debugSettings.LogRoomRenderingLifecycle)
            {
                Debug.Log($"[RoomVisualController] Room {room.id} initialized successfully; " +
                          "terrain rendered, collision served from the tile grid.");
            }
        }

        /// <summary>
        /// Builds the quarter terrain renderer for this room — the room's terrain picture.
        ///
        /// <para><b>Failure is an error, not a fallback.</b> The quarter renderer is the only terrain
        /// renderer; when it cannot build (art asset absent, no material database, shader missing) the
        /// room has no picture, and that is logged as an error rather than silently switching to a
        /// second implementation. The collision-only tile objects are built regardless, so the room
        /// stays playable either way.</para>
        /// </summary>
        private void BuildRoomTerrain(RoomInstance room)
        {
            BuildTerrainForRoom(room, background: false);
        }

        /// <summary>
        /// Builds the quarter terrain renderer for the Z-door background layer — a second
        /// <see cref="RoomInstance"/> drawn behind the main room on
        /// <see cref="MapSortingLayers.BackgroundTiles"/>. See
        /// <see cref="RoomTerrainWiring.ResolveBackgroundOptions"/> for why the build packs every pass
        /// onto one sorting layer at the shipped path's -3000 offset.
        /// </summary>
        private void BuildBackgroundTerrain(RoomInstance room)
        {
            BuildTerrainForRoom(room.backgroundRoom, background: true);
        }

        /// <summary>The shared build: one renderer instance per room, parented to the layer's transform.</summary>
        private void BuildTerrainForRoom(RoomInstance targetRoom, bool background)
        {
            if (targetRoom == null) return;

            RoomTerrainArt art = RoomTerrainWiring.ResolveArt(roomTerrainArt);

            if (!RoomTerrainWiring.TryResolve(art, materialRenderDb, out string reason))
            {
                Debug.LogError(
                    $"[RoomTerrain] Quarter renderer NOT built for {(background ? "background of " : "")}room '{targetRoom.id}': {reason}. " +
                    "The quarter renderer is the only terrain renderer, so this room has no terrain picture.");
                return;
            }

            var go = new GameObject(background ? "RoomTerrainBackground" : "RoomTerrain");
            // worldPositionStays: false — the renderer's coordinates are the room's own local grid
            // (`x * cell`, `y * cell` with the top of the room at `height * cell`), so a parent offset
            // would move every shape and put the bitmap fill's origin somewhere else. The background
            // parent additionally carries the -1 z offset that keeps the back layer behind the main
            // room in camera depth.
            go.transform.SetParent(background ? backgroundTileParent : transform, false);

            var renderer = go.AddComponent<RoomTerrainRenderer>();
            RoomTerrainRenderer.Options options = background
                ? RoomTerrainWiring.ResolveBackgroundOptions(RoomTerrainWiring.ShippedCellSize)
                : RoomTerrainWiring.ResolveOptions(RoomTerrainWiring.ShippedCellSize);
            renderer.Build(targetRoom, art, materialRenderDb, options);

            if (!renderer.IsBuilt)
            {
                // Build() already logged why (no shader).
                DestroyObject(go);
                return;
            }

            if (background)
            {
                backgroundTerrainRenderer = renderer;
            }
            else
            {
                roomTerrainRenderer = renderer;
            }

            Debug.Log(
                $"[RoomTerrain] Room '{targetRoom.id}'{(background ? " (background layer)" : "")} drawn by the quarter renderer: " +
                $"{renderer.ShapesPlaced} shape(s) in {renderer.LayerCount} layer(s) " +
                $"× {renderer.MeshesPerLayer} mesh(es) (chunk {renderer.ChunkSize}), " +
                $"{renderer.OverlaysPlaced} overlay(s), {renderer.LastBuildMilliseconds:0.0} ms. " +
                $"Layer meshes hold {renderer.LayerVertexCount} vertices bounded by " +
                $"{renderer.LayerBounds.size} at {renderer.LayerBounds.center} — a zero-size box " +
                "here means every layer is culled and the room draws no terrain. " +
                "Tile objects are built for collision only — no composited sprites. " +
                "Layers is the terrain's own floor on the HUD's Batches count.");

            if (renderer.OverwrittenShapes != 0)
            {
                // Four quarters of a cell belong on four different half-cell slots, so a correct build
                // replaces nothing. Non-zero means the mask grid and the Tilemap grid disagree about the
                // cell size, and the picture is missing three quarters out of four while ShapesPlaced
                // reports all of them.
                Debug.LogError(
                    $"[RoomTerrain] {renderer.OverwrittenShapes} shape(s) replaced a shape already in that cell — " +
                    "the half-cell grid is wrong and the room is missing quarters.");
            }
        }

        /// <summary>
        /// Get world position for this room.
        /// Accounts for the room's pixel origin in the land grid.
        /// </summary>
        private Vector3 GetRoomWorldPosition()
        {
            return GetRoomWorldPosition(roomInstance);
        }

        private static Vector3 GetRoomWorldPosition(RoomInstance room)
        {
            if (room == null)
                return Vector3.zero;

            int borderOffset = Mathf.Max(0, room.borderOffset);

            Vector2 roomPixelPos = new Vector2(
                WorldCoordinates.RoomOriginPixelX(room.landPosition.x, borderOffset),
                WorldCoordinates.RoomOriginPixelY(room.landPosition.y, borderOffset)
            );

            return WorldCoordinates.PixelToUnity(roomPixelPos);
        }

        /// <summary>
        /// Instantiate boundary door triggers for all active DoorInstances in the room.
        /// </summary>
        public void EnsureBoundaryDoorTriggers(RoomInstance room)
        {
            if (room?.doors == null || room.doors.Count == 0) return;

            Transform doorParent = transform.Find("DoorTriggers");
            if (doorParent == null)
            {
                var doorParentGo = new GameObject("DoorTriggers");
                doorParentGo.transform.SetParent(transform, false);
                doorParent = doorParentGo.transform;
            }

            for (int i = 0; i < room.doors.Count; i++)
            {
                DoorInstance door = room.doors[i];
                if (door == null || !door.isActive) continue;

                // Validate that the door position is NOT inside a solid wall
                TileData tile = room.GetTileAtCoord(door.tilePosition);
                if (tile != null && tile.physicsType == TilePhysicsType.Wall)
                {
                    continue;
                }

                string doorName = $"DoorTrigger_{door.doorIndex}_{door.side}";
                Transform existing = doorParent.Find(doorName);
                GameObject doorGo = existing != null ? existing.gameObject : new GameObject(doorName);
                doorGo.transform.SetParent(doorParent, false);

                // Convert tile position to room local Unity space.
                // Top/Bottom doors open a 2-tile-wide shaft [tilePosition.x, tilePosition.x + 1];
                // center the trigger across both columns so entering either side triggers transition.
                bool isVertical = door.side == DoorSide.Left || door.side == DoorSide.Right;
                Vector2 tilePixel = WorldCoordinates.TileToPixel(door.tilePosition);
                Vector2 centerOffset = isVertical
                    ? new Vector2(WorldConstants.TILE_SIZE * 0.5f, WorldConstants.TILE_SIZE * 0.5f)
                    : new Vector2(WorldConstants.TILE_SIZE, WorldConstants.TILE_SIZE * 0.5f);
                Vector3 localUnityPos = WorldCoordinates.PixelToUnity(tilePixel + centerOffset);
                doorGo.transform.localPosition = localUnityPos;

                BoxCollider2D collider = doorGo.GetComponent<BoxCollider2D>();
                if (collider == null)
                {
                    collider = doorGo.AddComponent<BoxCollider2D>();
                }
                collider.isTrigger = true;

                // Size collider depending on horizontal or vertical door
                float w = isVertical ? 0.20f : 0.80f;
                float h = isVertical ? 0.40f : 0.20f;
                collider.size = new Vector2(w, h);
                collider.offset = Vector2.zero;

                DoorTrigger trigger = doorGo.GetComponent<DoorTrigger>();
                if (trigger == null)
                {
                    trigger = doorGo.AddComponent<DoorTrigger>();
                }
                trigger.SetDoor(door, room);
            }
        }

        /// <summary>
        /// Update visual state.
        /// </summary>
        public void UpdateVisuals()
        {
            if (!isInitialized)
                return;

            // Self-healing: ClearVisuals may have taken the particle view down on a room rebuild.
            EnsureParticleRenderer();

            roomObjectVisualManager?.RefreshAll();
            roomUnitSpawner?.RefreshAll();

            // AS3 `if(loc.prob) loc.prob.check()` from inside a unit's `die()` (Unit.as:4395-4402). The
            // scan is the port's inverse of that: the spawned controllers hold the live aliveness and
            // nothing gives a unit a reference back to its room, so the room asks them.
            //
            // Here rather than in a tick of its own because this method is already the per-frame room
            // refresh — adding a second driver for the one call would be a second schedule to drift.
            ReportProbRoomDeaths();
        }

        /// <summary>
        /// Hands the prob-room death scan to this room's spawner and runs it once.
        ///
        /// <para><b>The provider is resolved per call by the spawner.</b> A land build replaces
        /// <c>RoomTransitionManager.ProbSessions</c>, so the reference handed over here must be a
        /// getter rather than the object — see <see cref="RoomUnitSpawner.CheckDeaths"/>.</para>
        /// </summary>
        private void ReportProbRoomDeaths()
        {
            if (roomUnitSpawner == null) return;

            if (roomUnitSpawner.ProbSessionsProvider == null)
            {
                roomUnitSpawner.ProbSessionsProvider = () =>
                    PFE.Systems.Map.Streaming.RoomTransitionManager.Instance?.ProbSessions;
            }

            roomUnitSpawner.CheckDeaths();
        }

        /// <summary>
        /// The prob room's wave timer, one call per room step — AS3 <c>Location.step</c>'s
        /// <c>if(this.prob) this.prob.step()</c> (<c>Location.as:3355-3358</c>).
        ///
        /// <para><b>Bound onto <see cref="RoomInstance.ProbStepHook"/>, not driven from here.</b> See the
        /// hook's own remarks: the countdown is in frames at 30 fps and this component's
        /// <c>LateUpdate</c> is per rendered frame. The room is the port's one 30 Hz step.</para>
        ///
        /// <para><b>Guarded on "is this still my room".</b> The hook is a single slot on the room and the
        /// controller is re-initialised on every transition, so a room that has been parked as a
        /// background simulation would otherwise keep calling the controller that now presents a
        /// different room. AS3 steps exactly one location's prob, so answering "not mine" is the faithful
        /// answer rather than a defensive one.</para>
        /// </summary>
        private void StepProbRoom(RoomInstance room)
        {
            if (!isInitialized || !ReferenceEquals(room, roomInstance)) return;

            PFE.Systems.Map.Generation.ProbRoomSessions sessions =
                PFE.Systems.Map.Streaming.RoomTransitionManager.Instance?.ProbSessions;

            sessions?.Step(room);
        }

        /// <summary>
        /// The <c>autoclose</c> fire slot, one call per room step for the object whose countdown just
        /// reached 1 — AS3 <c>Interact.step</c>'s <c>this.command("close")</c>
        /// (<c>serv/Interact.as:630-637</c>).
        ///
        /// <para><b>Host-authoritative, and that is the whole multiplayer contract here.</b> Both peers
        /// advance the counter (it is a pure function of the ticks that have passed, so they cannot
        /// disagree), but only the host may <i>act</i> on it. The verb is
        /// <c>command("close")</c>, whose oracle body re-enters the object's <c>allAct</c>
        /// (<c>:1739-1741</c>) — a scripted effect. Running that on a client would apply a scripted
        /// effect twice, once locally and once more when the host's result replicated, which is exactly
        /// the "local-only truth" this port forbids. The client instead sees
        /// <c>runtimeState.isOpen</c> go false through <c>SimRoomDelta.DoorStates</c>.</para>
        ///
        /// <para><b>Guarded on "is this still my room".</b> Same reason as
        /// <see cref="StepProbRoom"/>: the hook is a single slot on the room and this component is
        /// re-initialised on every transition.</para>
        /// </summary>
        private void StepAutoClose(RoomInstance room, ObjectInstance obj)
        {
            if (!isInitialized || !ReferenceEquals(room, roomInstance)) return;

            if (PFE.Core.SimAuthorityContext.PeerRole == PFE.Core.SimPeerRole.Client) return;

            // `ObjectInteractionBroadcast` is the port of `obj.command(verb)` for one target —
            // `RunOn` is `ObjectVerbCommand.Apply` with no broadcast param, so the verb re-enters the
            // object's `allAct` exactly as a bare `command("close")` does in the oracle.
            PFE.Systems.Map.Actions.ObjectInteractionBroadcast.Current?.RunOn(room, obj, "close");
        }

        /// <summary>
        /// The <c>moln</c> fire slot, one call per room step for the plate whose countdown just reached
        /// its period — AS3 <c>Box.as:554-569</c>.
        ///
        /// <para><b>Two halves, two authorities.</b> The <i>bolt</i> is presentation: both peers draw
        /// it, because both step the same counter and it is deterministic. The <i>damage</i> is a write
        /// to authoritative health and only the host may report it — the client learns the number from
        /// <c>SimUnitState.Health</c>, exactly as it learns every other hit. Running the sweep on a
        /// client would apply the plate's damage locally on top of the host's replicated result, which
        /// is the "local-only truth" this port forbids.</para>
        ///
        /// <para><b>Guarded on "is this still my room".</b> Same reason as
        /// <see cref="StepAutoClose"/>: the hook is a single slot on the room and this component is
        /// re-initialised on every transition.</para>
        /// </summary>
        private void StepMoln(RoomInstance room, ObjectInstance plate)
        {
            if (!isInitialized || !ReferenceEquals(room, roomInstance) || plate == null) return;

            // AS3 `vis.gotoAndPlay("moln")` — the bolt drawn on the plate itself. The port's plate
            // visual is a single-frame prop, so the flash is the shared spark particle the hit impacts
            // already use (`UnitHitImpactRules.SparkId`), emitted at the plate's own centre.
            if (particleEmitter != null)
            {
                Rect bounds = plate.GetApproximateBounds();
                Vector2 local = new Vector2(bounds.center.x, bounds.yMax);
                Vector2 origin = WorldCoordinates.RoomOriginPixel(room);
                particleEmitter.Emit(
                    PFE.Systems.Particles.UnitHitImpactRules.SparkId,
                    WorldCoordinates.PixelToUnity(local + origin));
            }

            if (PFE.Core.SimAuthorityContext.PeerRole == PFE.Core.SimPeerRole.Client) return;

            roomUnitSpawner?.ApplyMolnDischarge(room, plate);
        }

        /// <summary>
        /// Append a caller-authored <see cref="UnitInstance"/> to this room and build it now.
        /// </summary>
        /// <remarks>
        /// <para><b>Why this exists rather than a spawn inside the debug overlay.</b> A live unit is not
        /// just a GameObject: <see cref="RoomUnitSpawner"/> is the one place that hands a spawned unit its
        /// damage system, sim clock, tile query, object-physics layer, effect resolver and particle
        /// emitter. A debug tab that built its own GameObject would get a unit that is unarmoured, falls
        /// through the floor and cannot be set on fire — and every one of those failures is silent. So the
        /// tab authors a <i>record</i> and this method hands it to the same producer an authored enemy goes
        /// through; <c>RefreshAll</c> is what actually builds it.</para>
        ///
        /// <para><b>The position is converted here, not by the caller.</b> A <see cref="UnitInstance"/>
        /// carries <b>room-local pixels</b> — the spawner does
        /// <c>localPosition = WorldCoordinates.PixelToUnity(unit.position)</c> under the
        /// physical-object parent — while a debug caller naturally holds a Unity world position. The
        /// conversion goes through that same parent's <c>InverseTransformPoint</c>, so the two cannot
        /// disagree about where the room's origin is. Re-deriving the origin from the land grid instead is
        /// the coordinate-convention mistake this project has made repeatedly.</para>
        ///
        /// <para><b>Returns false rather than guessing.</b> A room that has not been initialised has no
        /// spawner and no physical-object parent; falling back to <c>transform</c> would silently place
        /// the unit at a different point than the one asked for, which is worse than a visible
        /// refusal.</para>
        ///
        /// <para><b>Not on the room's spawn RNG.</b> This deliberately draws nothing from
        /// <c>IRngService</c>: a debug spawn must not shift the seeded stream that generated the room, or
        /// "the room is reproducible from its seed" would stop being true the moment a tester clicked a
        /// button. The caller therefore supplies the facing.</para>
        /// </remarks>
        /// <param name="unit">The record to append. Its <c>position</c> is overwritten.</param>
        /// <param name="worldPosition">Where the unit's feet should land, in Unity world space.</param>
        /// <returns>True when the record was appended and the spawner rebuilt.</returns>
        /// <summary>
        /// Room-local <b>pixel</b> coordinates → Unity world position. The exact inverse of the
        /// conversion inside <see cref="SpawnUnitNow"/>.
        ///
        /// <para><b>Needed by anything that has to place a world-space effect at an object the map
        /// layer only knows in pixels.</b> A room is not at the world origin and its physical-object
        /// parent carries the pixel scale, so adding the room origin by hand gets the position right in
        /// exactly the room the author tested in. Returns the controller's own position when the parent
        /// has not been built yet, so a caller that fires before initialisation lands somewhere visible
        /// rather than at (0,0,0).</para>
        /// </summary>
        public Vector3 RoomPixelToWorld(Vector2 roomPixel)
        {
            if (backgroundPhysicalObjectParent == null)
            {
                return transform.position;
            }

            return backgroundPhysicalObjectParent.TransformPoint(
                WorldCoordinates.PixelToUnity(roomPixel));
        }

        /// <summary>
        /// How much of the fog this room has revealed at a world point, in <c>[0, 1]</c>; <c>false</c>
        /// when nothing is drawn over that point (no fog, no mask, outside the room) — in which case the
        /// caller must treat it as fully visible.
        ///
        /// <para><b>For HUD elements anchored to a world position</b> — the starred-enemy marker is the
        /// first caller. The oracle composites those under the fog mask; this port draws them on the
        /// canvas, so they have to ask. See <see cref="RoomBackdropRenderer.TryGetFogVisibility"/>.</para>
        /// </summary>
        public bool TryGetFogVisibility(Vector3 worldPosition, out float visibility)
        {
            visibility = 1f;
            return roomBackdropRenderer != null &&
                roomBackdropRenderer.TryGetFogVisibility(worldPosition, out visibility);
        }

        /// <summary>
        /// <see cref="TryGetFogVisibility"/> as a nullable — the shape the noise ripple's probe takes,
        /// where <c>null</c> means "no mask to sample" rather than "black". See
        /// <see cref="PFE.Sim.Units.NoiseRippleRules.IsTileVisible"/> for why the two are different.
        /// </summary>
        private float? FogVisibilityForNoiseRipple(Vector3 worldPosition)
        {
            return TryGetFogVisibility(worldPosition, out float visibility) ? visibility : (float?)null;
        }

        /// <summary>
        /// The GameObject a runtime-added <see cref="UnitInstance"/> was built into, or false when the
        /// room has no spawner or the record is not live. See
        /// <see cref="RoomUnitSpawner.TryGetSpawnedObject"/> for why the caller cannot find it itself.
        /// </summary>
        public bool TryGetSpawnedUnit(UnitInstance unit, out GameObject spawned)
        {
            if (roomUnitSpawner != null)
            {
                return roomUnitSpawner.TryGetSpawnedObject(unit, out spawned);
            }

            spawned = null;
            return false;
        }

        /// <summary>
        /// The live controller that owns <paramref name="room"/>, or <c>null</c>.
        ///
        /// <para><b>Needed by anything that spawns a unit from inside the simulation.</b> A brain holds a
        /// <see cref="RoomInstance"/>, not a GameObject — <c>UnitController.Room</c> comes from the tile
        /// query — so it has no way to reach <see cref="SpawnUnitNow"/>, which is where a runtime unit is
        /// actually built. The map bridge's own controller is tried first because that is the room the
        /// player is in; the scene scan is the same fallback <c>SecurityRuntime</c> uses for alarm
        /// reinforcements.</para>
        ///
        /// <para><b>A scene scan per call is acceptable here and would not be per tick.</b> The callers
        /// are a nest's 100-tick emit and a bloat's death split, not a movement path.</para>
        /// </summary>
        public static RoomVisualController FindForRoom(RoomInstance room)
        {
            if (room == null)
            {
                return null;
            }

            var bridge = FindFirstObjectByType<MapBridge>();
            if (bridge != null && bridge.VisualController != null &&
                bridge.VisualController.RoomInstance == room)
            {
                return bridge.VisualController;
            }

            RoomVisualController[] controllers =
                FindObjectsByType<RoomVisualController>(FindObjectsSortMode.None);
            for (int i = 0; i < controllers.Length; i++)
            {
                if (controllers[i] != null && controllers[i].RoomInstance == room)
                {
                    return controllers[i];
                }
            }

            return null;
        }

        public bool SpawnUnitNow(UnitInstance unit, Vector3 worldPosition)
        {
            if (unit == null || roomInstance == null || roomUnitSpawner == null ||
                backgroundPhysicalObjectParent == null)
            {
                return false;
            }

            unit.position = WorldCoordinates.UnityToPixel(
                backgroundPhysicalObjectParent.InverseTransformPoint(worldPosition));

            // Idempotent on purpose. A caller that built the record through
            // `RoomPopulator.CreateUnit` (the prob-wave path, which needs the authored `tr`/`hero`
            // placement handling) already has it in `room.units`; a caller that built one by hand
            // (`BossSummonSpawner`, the debug overlay) does not. Adding it twice would put one record in
            // the list twice, and the next `PruneDeadUnits`/`RefreshAll` walk would meet it twice.
            if (!roomInstance.units.Contains(unit))
            {
                roomInstance.units.Add(unit);
            }

            roomUnitSpawner.RefreshAll();
            return true;
        }

        /// <summary>
        /// Drop a unit record from this room's list and destroy the GameObject built for it.
        /// </summary>
        /// <remarks>
        /// <para>This is the inverse of <see cref="SpawnUnitNow"/> and it goes through the same
        /// <c>RefreshAll</c> on purpose: a record removed from <c>room.units</c> becomes <i>stale</i> to
        /// the spawner, which destroys its GameObject. Destroying the GameObject directly would leave the
        /// record behind, and the next <c>RefreshAll</c> — which every room update calls — would rebuild
        /// the unit, so the button would look like it did nothing.</para>
        /// </remarks>
        /// <returns>True when the record was present and removed.</returns>
        public bool DespawnUnitNow(UnitInstance unit)
        {
            if (unit == null || roomInstance == null || roomUnitSpawner == null)
            {
                return false;
            }

            if (!roomInstance.units.Remove(unit))
            {
                return false;
            }

            roomUnitSpawner.RefreshAll();
            return true;
        }

        /// <summary>
        /// How many unit GameObjects this room's spawner currently has live.
        /// </summary>
        /// <remarks>
        /// Read from the presenter that builds them rather than from <c>room.units</c> — the two numbers
        /// disagree exactly when a spawn has failed, and that disagreement is the finding, so a debug
        /// counter must not collapse them into one.
        /// </remarks>
        public int LiveUnitCount => roomUnitSpawner != null ? roomUnitSpawner.SpawnedCount : 0;

        /// <summary>The number of unit <i>records</i> the room holds, spawned or not.</summary>
        public int UnitRecordCount => roomInstance != null && roomInstance.units != null
            ? roomInstance.units.Count
            : 0;

        private void LateUpdate()
        {
            if (!isInitialized)
            {
                return;
            }

            using (PFE.Core.Profiling.PfeViewMarkers.RoomVisualsLateUpdate.Auto())
            {
            // Moving platforms step BEFORE the presenter sync below, so the frame that advances them is
            // also the frame that draws them at their new position.
            //
            // AS3 reaches this from `Location.step`, which walks the room's object list once per frame and
            // calls each `Interact.step` — whose `if(this.isMove) this.move()` is the only thing that
            // writes a platform's X/Y (Interact.as:620-624). So the oracle's cadence is one step per
            // rendered frame, which is what LateUpdate is; a fixed-rate tick would have been the other
            // defensible choice and is what `SimLoop` is for, but it would have needed a new
            // SimTickOrder slot and a container registration for a system whose whole lifetime is one
            // room's.
            //
            // `Count > 0` rather than an unconditional call: `MovingPlatforms` is lazy, and a room with no
            // `<move>` node — 542 of the 639 imported rooms — should pay a null check, not a list walk.
            PFE.Systems.Map.MovingPlatformSystem platforms = roomInstance?.MovingPlatforms;
            if (platforms != null && platforms.Count > 0)
            {
                platforms.Step();
            }

            using (PFE.Core.Profiling.PfeViewMarkers.ObjectVisuals.Auto())
            {
                roomObjectVisualManager?.UpdateVisuals(Time.deltaTime);
                if (_backgroundSims.Count > 0)
                {
                    foreach (KeyValuePair<RoomInstance, BackgroundRoomSim> entry in _backgroundSims)
                    {
                        BackgroundRoomSim bgSim = entry.Value;
                        if (bgSim == null) continue;
                        bgSim.ObjectManager?.UpdateVisuals(Time.deltaTime);
                        if (bgSim.UnitSpawner != null)
                        {
                            if (bgSim.UnitSpawner.ProbSessionsProvider == null)
                            {
                                bgSim.UnitSpawner.ProbSessionsProvider = () =>
                                    PFE.Systems.Map.Streaming.RoomTransitionManager.Instance?.ProbSessions;
                            }
                            bgSim.UnitSpawner.CheckDeaths();
                        }
                    }
                }
            }

            if (roomBackdropRenderer == null)
            {
                return;
            }

            if (visibilityRevealTargetPlayer == null)
            {
                visibilityRevealTargetPlayer = FindFirstObjectByType<PlayerController>();
            }

            // AS3's light is NOT at the unit's origin: `Location.lighting():3137-3140` defaults to
            // `(gg.X + gg.storona*12, gg.Y1 + gg.stayY*0.247)`, i.e. 12 px in front of the unit and,
            // standing, 75.3 % of the way up its sprite. See FogOcclusionMath.ResolvePlayerLightPixelOffset
            // for why this is load-bearing rather than cosmetic — with the light on the feet the AS3
            // lattice ray sits exactly on a tile boundary, and the pixel↔unit round trip tips it into
            // the tile below. The two-height form matters while crawling: AS3's `scY` halves with the
            // crouch (`Unit.sit():2520`), and feeding the standing height instead parks the light
            // inside the solid tile above a one-tile passage and reveals the tiles overhead.
            Vector3? playerLightWorldPosition = null;
            if (visibilityRevealTargetPlayer != null)
            {
                Vector2 lightOffsetPixels = FogOcclusionMath.ResolvePlayerLightPixelOffset(
                    visibilityRevealTargetPlayer.FacingDirection,
                    visibilityRevealTargetPlayer.FogLightCurrentHeightPixels,
                    visibilityRevealTargetPlayer.SpriteSizePixels.y);
                playerLightWorldPosition = visibilityRevealTargetPlayer.transform.position
                    + WorldCoordinates.PixelToUnity(lightOffsetPixels);
            }

            using (PFE.Core.Profiling.PfeViewMarkers.FogVisibilityMask.Auto())
            {
                roomBackdropRenderer.UpdateVisibilityMask(playerLightWorldPosition);
            }
            }
        }

        /// <summary>
        /// Set visibility of this room.
        /// </summary>
        public void SetVisible(bool visible)
        {
            isVisible = visible;
            gameObject.SetActive(visible);
        }

        /// <summary>
        /// Update a specific tile: say the cell changed. The picture is a function of the tile grid,
        /// so the quarter renderer — which subscribes to <c>TilesMutated</c> — redraws the cell from
        /// that notification, and the chain mirror rebuilds its geometry from the same event; there
        /// are no per-tile objects left to refresh.
        /// </summary>
        public void UpdateTile(Vector2Int coord)
        {
            if (!isInitialized)
                return;

            roomInstance?.NotifyTilesMutated(new RectInt(coord.x - 1, coord.y - 1, 3, 3));
        }

        public void ApplyEditedPreviewTile(TileData editedTile)
        {
            if (editedTile == null || roomInstance == null)
            {
                return;
            }

            TileData targetTile = roomInstance.GetTileAtCoord(editedTile.gridPosition);
            if (targetTile == null)
            {
                return;
            }

            CopyEditedTileFields(editedTile, targetTile);
            UpdateTile(editedTile.gridPosition);
        }

        /// <summary>
        /// Destroy a specific tile: the grid write plus the mutation notification, which is the whole
        /// of it — the terrain renderer redraws from the event and nothing per-tile remains to drop.
        /// </summary>
        public void DestroyTile(Vector2Int coord)
        {
            if (!isInitialized)
                return;

            roomInstance?.NotifyTilesMutated(new RectInt(coord.x - 1, coord.y - 1, 3, 3));
        }

        /// <summary>
        /// Flash a tile (for damage).
        ///
        /// <para><b>A transient quad over the cell, not a recoloured sprite.</b> The quarter renderer's
        /// terrain is a mesh tinted per cell by the <i>material</i>, so there is no per-cell colour to
        /// replace — it draws its own quad instead (<see cref="RoomTerrainRenderer.FlashCell"/>).</para>
        /// </summary>
        public void FlashTile(Vector2Int coord, Color color, float duration = 0.1f)
        {
            if (roomTerrainRenderer != null && roomTerrainRenderer.IsBuilt)
            {
                roomTerrainRenderer.FlashCell(coord, color, duration);
            }
        }

        /// <summary>
        /// Activate this room (show and enable).
        /// </summary>
        public void Activate()
        {
            SetVisible(true);
            if (debugSettings != null && debugSettings.LogRoomRenderingLifecycle)
            {
                Debug.Log($"[RoomVisualController] Activated room at {roomInstance?.landPosition}");
            }
        }

        /// <summary>
        /// Deactivate this room (hide but don't destroy).
        /// </summary>
        public void Deactivate()
        {
            SetVisible(false);
            if (debugSettings != null && debugSettings.LogRoomRenderingLifecycle)
            {
                Debug.Log($"[RoomVisualController] Deactivated room at {roomInstance?.landPosition}");
            }
        }

        /// <summary>
        /// Destroy this room's visuals.
        /// </summary>
        public void DestroyRoom()
        {
            if (roomInstance != null) roomInstance.Decals = null;
            roomBackdropRenderer?.DestroyVisuals();
            roomObjectVisualManager?.DestroyAll();
            roomObjectVisualManager = null;
            roomUnitSpawner?.DestroyAll();
            roomUnitSpawner = null;
            DestroyDroppedItemViews();
            visibilityRevealTargetPlayer = null;

            if (Application.isPlaying)
            {
                Destroy(gameObject);
            }
            else
            {
                DestroyImmediate(gameObject);
            }
        }

        /// <summary>
        /// Refresh sprites (useful after changing asset database).
        /// </summary>
        public void RefreshSprites()
        {
            roomObjectVisualManager?.RefreshAll();
            roomUnitSpawner?.RefreshAll();
            RefreshBackdropVisuals();
        }

        /// <summary>
        /// Get total number of tile objects this room built — zero since Stage D, which is the point:
        /// collision is served from the tile grid and the answer to "how many tile GameObjects exist"
        /// must stay 0 so the question cannot regress unnoticed.
        /// </summary>
        public int GetTileCount()
        {
            return 0;
        }

        public string BuildRoomDebugString(bool longFormat)
        {
            if (roomInstance == null || roomInstance.tiles == null)
            {
                return string.Empty;
            }

            return longFormat
                ? BuildLongDebugString(roomInstance)
                : BuildShortDebugString(roomInstance);
        }

        private void OnDestroy()
        {
            // Detach before the room hierarchy goes, so the pooled sprites are handed back rather than
            // destroyed with it — the pool is owned by the renderer, and a detached renderer can be
            // re-attached to the next room instead of rebuilding its pool from scratch.
            particleRenderer?.Detach();
            if (particleRenderer != null) Destroy(particleRenderer.gameObject);
            particleRenderer = null;
            particleRendererRoomHeightTiles = -1;

            if (roomInstance != null) roomInstance.Decals = null;
            roomBackdropRenderer?.DestroyVisuals();
            roomObjectVisualManager?.DestroyAll();
            roomObjectVisualManager = null;
            roomUnitSpawner?.DestroyAll();
            roomUnitSpawner = null;
            if (areaTriggerSystem != null)
            {
                areaTriggerSystem.Dispose();
                areaTriggerSystem = null;
            }
            if (roomInstance != null && !_backgroundSims.ContainsKey(roomInstance))
            {
                ActiveScriptSystem?.UnregisterObjectHost(roomInstance);
            }
            ClearAllBackgroundRoomSimulations();
            DestroyDroppedItemViews();
            visibilityRevealTargetPlayer = null;
        }

        private void OnValidate()
        {
            ClampBackdropSettings();

            #if UNITY_EDITOR
            // Do NOT schedule the editor preview rebuild while playing.
            //
            // OnValidate fires during play-mode boot (Unity calls it when the component is loaded),
            // and the delayed call below rebuilds the entire backdrop. Measured 2026-09-25: that
            // second CreateVisuals cost ~1418 ms — a full rebuild on top of the one Initialize had
            // already done a few seconds earlier, i.e. ~20% of the 6.9 s boot, entirely wasted.
            // The editor preview is not visible in play mode, and nothing reads a preview there.
            //
            // Verified that OnValidate -> delayCall is the ONLY live path into that rebuild:
            // RoomVisualController.RefreshSprites() (the other caller of RefreshBackdropVisuals)
            // has no call sites anywhere in the project.
            if (Application.isPlaying)
            {
                return;
            }

            UnityEditor.EditorApplication.delayCall -= RefreshBackdropPreviewDelayed;
            UnityEditor.EditorApplication.delayCall += RefreshBackdropPreviewDelayed;
            #endif
        }

        private void RefreshBackdropVisuals()
        {
            if (roomInstance == null || backgroundParent == null)
            {
                return;
            }

            

            EnsureBackgroundTileParent();
            EnsureOverlayParents();
            EnsureObjectParents();
            CleanupLegacyOverlayChildren();
            roomBackdropRenderer?.DestroyVisuals();
            visibilityRevealTargetPlayer = null;
            roomBackdropRenderer = new RoomBackdropRenderer(
                roomInstance,
                tileTextureLookup,
                roomBackgroundLookup,
                roomBackdropSettingsLookup,
                GetCurrentRoomStorageKey(),
                backgroundParent,
                fogOfWarParent,
                backdropTextureScale,
                backdropTextureOffset,
                flipBackdropTextureX,
                flipBackdropTextureY,
                GetCurrentBackdropTintSettings(),
                backdropSharpenStrength,
                GetCurrentBackgroundAssetTintSettings(),
                disableBackdropShadowBakeForDebug);

            // Separate region from room.backdrop.createVisuals on purpose: this path is reached
            // from the editor-preview refresh, NOT from Initialize. When both shared one id the
            // report showed a child (2 calls, 2394 ms) totalling more than its parent (1 call,
            // 1418 ms), which is how the redundant rebuild was found. Keep them distinguishable.
            using (Profiler.Region("backdrop.createVisuals.refresh", "boot: REBUILD path (editor preview / RefreshSprites), not the Initialize path. Should not fire during play"))
            {
                roomBackdropRenderer.CreateVisuals();
                roomBackdropRenderer.SetFogOfWarDisabled(fogOfWarDisabled);
            }
        }

        private void EnsureBackgroundTileParent()
        {
            if (backgroundParent == null)
            {
                return;
            }

            if (backgroundTileParent == null)
            {
                Transform existing = backgroundParent.Find("BackgroundTiles");
                if (existing != null)
                {
                    backgroundTileParent = existing;
                }
                else
                {
                    GameObject tileLayerObject = new GameObject("BackgroundTiles");
                    tileLayerObject.transform.SetParent(backgroundParent, false);
                    backgroundTileParent = tileLayerObject.transform;
                }
            }

            backgroundTileParent.localPosition = BackgroundTileLayerLocalPosition;
            backgroundTileParent.localRotation = Quaternion.identity;
            backgroundTileParent.localScale = Vector3.one;
        }

        private void EnsureOverlayParents()
        {
            lightingParent = EnsureNamedChild(transform, lightingParent, "Lighting");
            fogOfWarParent = EnsureNamedChild(transform, fogOfWarParent, "FogOfWar");
        }

        private void EnsureObjectParents()
        {
            backgroundObjectParent = EnsureNamedChild(transform, backgroundObjectParent, "BackgroundObjects");
            backgroundPhysicalObjectParent = EnsureNamedChild(transform, backgroundPhysicalObjectParent, "BackgroundPhysicalObjects");
        }

        /// <summary>
        /// Creates the room's decal layer if it does not exist yet, and <b>publishes it to the room
        /// being built</b>.
        ///
        /// <para><b>Idempotent, because <c>Initialize</c> is not called once.</b> A land transition
        /// re-enters it on the same controller, and <see cref="ClearVisuals"/> is allowed to have taken
        /// the layer down in between — so the field is the source of truth and the child lookup is only
        /// the fallback, exactly like <see cref="EnsureNamedChild"/>.</para>
        ///
        /// <para><b>The publish must happen on every call, not only when the object is created.</b>
        /// There is <b>one</b> controller for the whole session (<c>RoomTransitionManager</c> holds a
        /// single serialized <c>RoomVisualController</c> and calls <c>Initialize</c> on it for every
        /// room), so the layer object is created exactly once — for the boot room — and every later
        /// room reuses it. Publishing inside the create-only branch therefore left
        /// <see cref="RoomInstance.Decals"/> null on every room after the first, and
        /// <see cref="TileDamageApplicator"/> treats null as the oracle's <c>if(this.active)</c> guard:
        /// walls still took damage and still broke, and <b>no hit ever left a mark</b>. That is
        /// invisible in a fixture (which passes a layer in) and obvious in play.</para>
        /// </summary>
        private void EnsureDecalLayer()
        {
            if (tileDecalLayer == null)
            {
                Transform existing = transform.Find(DecalLayerName);
                if (existing != null)
                {
                    tileDecalLayer = existing.GetComponent<TileDecalLayer>();
                }
            }

            if (tileDecalLayer == null)
            {
                var layerObject = new GameObject(DecalLayerName);
                layerObject.transform.SetParent(transform, false);
                tileDecalLayer = layerObject.AddComponent<TileDecalLayer>();
            }

            tileDecalLayer.transform.localPosition = Vector3.zero;
            tileDecalLayer.transform.localRotation = Quaternion.identity;
            tileDecalLayer.transform.localScale = Vector3.one;

            // Publish the layer to the data side so a hit arriving without this picture path (the
            // headless harness) stamps nothing instead of throwing — the room is the shared object.
            // Unconditional: `roomInstance` is THIS room on every entry, and the layer now draws for
            // it. See the remarks above for what the guarded version cost.
            if (roomInstance != null) roomInstance.Decals = tileDecalLayer;
        }

        private const string DecalLayerName = "TileDecals";

        private static Transform EnsureNamedChild(Transform parent, Transform current, string childName)
        {
            if (parent == null)
            {
                return null;
            }

            if (current == null)
            {
                Transform existing = parent.Find(childName);
                if (existing != null)
                {
                    current = existing;
                }
                else
                {
                    GameObject childObject = new GameObject(childName);
                    childObject.transform.SetParent(parent, false);
                    current = childObject.transform;
                }
            }

            current.localPosition = Vector3.zero;
            current.localRotation = Quaternion.identity;
            current.localScale = Vector3.one;
            return current;
        }

        private void CleanupLegacyOverlayChildren()
        {
            CleanupNamedChildren(backgroundParent, "LightingOverlay", "VisibilityMask");
            CleanupNamedChildren(lightingParent, "LightingOverlay", "VisibilityMask");
            CleanupNamedChildren(fogOfWarParent, "LightingOverlay", "VisibilityMask");
        }

        private static void CleanupNamedChildren(Transform parent, params string[] childNames)
        {
            if (parent == null || childNames == null || childNames.Length == 0)
            {
                return;
            }

            for (int i = parent.childCount - 1; i >= 0; i--)
            {
                Transform child = parent.GetChild(i);
                for (int j = 0; j < childNames.Length; j++)
                {
                    if (!string.Equals(child.name, childNames[j], System.StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (Application.isPlaying)
                    {
                        Destroy(child.gameObject);
                    }
                    else
                    {
                        DestroyImmediate(child.gameObject);
                    }

                    break;
                }
            }
        }

        public string GetCurrentRoomStorageKey()
        {
            if (!string.IsNullOrWhiteSpace(roomInstance?.templateId))
            {
                return roomInstance.templateId;
            }

            return roomInstance?.id ?? string.Empty;
        }

        public RoomBackdropSettingsLookup.BackdropSettings GetCurrentBackdropSettings()
        {
            return new RoomBackdropSettingsLookup.BackdropSettings
            {
                textureScale = backdropTextureScale,
                textureOffset = backdropTextureOffset,
                flipX = flipBackdropTextureX,
                flipY = flipBackdropTextureY,
                overrideGlobalTint = true,
                tint = GetCurrentBackdropTintSettings()
            };
        }

        public RoomBackdropSettingsLookup.TintSettings GetCurrentBackdropTintSettings()
        {
            return new RoomBackdropSettingsLookup.TintSettings
            {
                tint = backdropTint,
                brightness = backdropBrightness
            };
        }

        public RoomBackdropSettingsLookup.TintSettings GetCurrentBackgroundAssetTintSettings()
        {
            return new RoomBackdropSettingsLookup.TintSettings
            {
                tint = backgroundAssetTint,
                brightness = backgroundAssetBrightness
            };
        }

        public void SetBackdropSettingsLookup(RoomBackdropSettingsLookup lookup)
        {
            roomBackdropSettingsLookup = lookup;
        }

        private void ApplyStoredBackdropSettingsIfAvailable(RoomInstance room)
        {
            if (room?.environment == null || string.IsNullOrWhiteSpace(room.environment.backgroundWall))
            {
                return;
            }

            string roomKey = ResolveRoomStorageKey(room);
            if (string.IsNullOrWhiteSpace(roomKey))
            {
                return;
            }

            RoomBackdropSettingsLookup lookup = ResolveBackdropSettingsLookup();
            if (lookup == null || !lookup.TryGetBackdrop(roomKey, out RoomBackdropSettingsLookup.BackdropSettings settings))
            {
                return;
            }

            backdropTextureScale = settings.textureScale;
            backdropTextureOffset = settings.textureOffset;
            flipBackdropTextureX = settings.flipX;
            flipBackdropTextureY = settings.flipY;
            if (settings.overrideGlobalTint)
            {
                ApplyTintSettings(settings.tint, isBackdrop: true);
            }
            ClampBackdropSettings();
        }

        private void ApplyStoredRoomTintSettingsIfAvailable(RoomInstance room)
        {
            string roomKey = ResolveRoomStorageKey(room);
            if (string.IsNullOrWhiteSpace(roomKey))
            {
                return;
            }

            RoomBackdropSettingsLookup lookup = ResolveBackdropSettingsLookup();
            if (lookup == null)
            {
                return;
            }

            if (lookup.TryGetRoomBackdropTint(roomKey, out RoomBackdropSettingsLookup.TintSettings backdropTintSettings))
            {
                ApplyTintSettings(backdropTintSettings, isBackdrop: true);
            }

            if (lookup.TryGetRoomDecorationTint(roomKey, out RoomBackdropSettingsLookup.TintSettings decorationTintSettings))
            {
                ApplyTintSettings(decorationTintSettings, isBackdrop: false);
            }

            ClampBackdropSettings();
        }

        private RoomBackdropSettingsLookup ResolveBackdropSettingsLookup()
        {
            if (roomBackdropSettingsLookup != null)
            {
                return roomBackdropSettingsLookup;
            }

            roomBackdropSettingsLookup = Resources.Load<RoomBackdropSettingsLookup>(RoomBackdropSettingsLookup.ResourcesPath);
            return roomBackdropSettingsLookup;
        }

        private PfeDebugSettings ResolveDebugSettings()
        {
            if (debugSettings != null)
            {
                return debugSettings;
            }

            debugSettings = Resources.Load<PfeDebugSettings>("PfeDebugSettings");
            return debugSettings;
        }

        private void ClampBackdropSettings()
        {
            backdropTextureScale.x = Mathf.Clamp(backdropTextureScale.x, 0.1f, 4f);
            backdropTextureScale.y = Mathf.Clamp(backdropTextureScale.y, 0.1f, 4f);
            backdropTextureOffset.x = Mathf.Clamp(backdropTextureOffset.x, -2f, 2f);
            backdropTextureOffset.y = Mathf.Clamp(backdropTextureOffset.y, -2f, 2f);
            backdropBrightness = Mathf.Clamp(backdropBrightness, 0f, 2.5f);
            backdropSharpenStrength = Mathf.Clamp(backdropSharpenStrength, 0f, 2f);
            backgroundAssetBrightness = Mathf.Clamp(backgroundAssetBrightness, 0f, 2.5f);
        }

        private void ApplyTintSettings(RoomBackdropSettingsLookup.TintSettings settings, bool isBackdrop)
        {
            if (isBackdrop)
            {
                backdropTint = settings.tint;
                backdropBrightness = settings.brightness;
            }
            else
            {
                backgroundAssetTint = settings.tint;
                backgroundAssetBrightness = settings.brightness;
            }
        }

        private static string ResolveRoomStorageKey(RoomInstance room)
        {
            if (!string.IsNullOrWhiteSpace(room?.templateId))
            {
                return room.templateId;
            }

            return room?.id ?? string.Empty;
        }

        private static Color ResolveBackgroundTileTint(RoomInstance room)
        {
            return RoomBackdropRenderer.ResolveBackgroundTileTint(room?.environment);
        }

        #if UNITY_EDITOR
        private void RefreshBackdropPreviewDelayed()
        {
            if (this == null)
            {
                return;
            }

            RefreshBackdropVisuals();
        }
        #endif

        private static void CopyEditedTileFields(TileData source, TileData destination)
        {
            if (source == null || destination == null)
            {
                return;
            }

            destination.physicsType = source.physicsType;
            destination.indestructible = source.indestructible;
            destination.hitPoints = source.hitPoints;
            destination.damageThreshold = source.damageThreshold;
            destination.SetFrontGraphic(source.GetFrontGraphic());
            destination.SetBackGraphic(source.GetBackGraphic());
            destination.SetZadGraphic(source.GetZadGraphic());
            destination.visualId = source.visualId;
            destination.visualId2 = source.visualId2;
            destination.frontRear = source.frontRear;
            destination.vidRear = source.vidRear;
            destination.vid2Rear = source.vid2Rear;
            destination.opacity = source.opacity;
            destination.doorOcclusion = source.doorOcclusion;
            destination.levelTwoSolid = source.levelTwoSolid;
            destination.heightLevel = source.heightLevel;
            destination.slopeType = source.slopeType;
            destination.stairType = source.stairType;
            destination.isLedge = source.isLedge;
            destination.hasWater = source.hasWater;
            destination.lurk = source.lurk;
            destination.kontur1 = source.kontur1;
            destination.kontur2 = source.kontur2;
            destination.kontur3 = source.kontur3;
            destination.kontur4 = source.kontur4;
            destination.pontur1 = source.pontur1;
            destination.pontur2 = source.pontur2;
            destination.pontur3 = source.pontur3;
            destination.pontur4 = source.pontur4;
            destination.material = source.material;
            destination.canPlaceObjects = source.canPlaceObjects;
            destination.doorId = source.doorId;
            destination.trapId = source.trapId;
        }

        /// <summary>
        /// Clear all visual elements for this room, including tiles, backdrops, objects, triggers, and lights.
        /// </summary>
        /// <remarks>
        /// Deliberately NOT inside <c>#if UNITY_EDITOR</c>. <see cref="Initialize"/> calls this at runtime
        /// when re-initializing an already-initialized room, so it must exist in Player builds too. It used
        /// to live inside the editor-only preview block below, which made every Player build fail with
        /// CS0103 "The name 'ClearVisuals' does not exist in the current context" — invisible in the Editor
        /// because <c>UNITY_EDITOR</c> is defined there.
        /// </remarks>
        public void ClearVisuals()
        {
            // The quarter renderer first: it owns Tilemaps, materials and tiles created for this room,
            // and RoomTerrainRenderer.Clear (run from OnDestroy) destroys exactly those. Left behind, it
            // would keep drawing the previous room's terrain through the next room's walls.
            if (roomTerrainRenderer != null)
            {
                // Cleared *before* the GameObject is destroyed, and that ordering is load-bearing:
                // `DestroyObject` is `Destroy` in play mode, which is deferred to the end of the frame,
                // so `OnDestroy` — and therefore the `TilesMutated` unsubscribe inside `Clear` — would
                // not run until after the next room had been built. Clearing here unsubscribes and sets
                // `IsBuilt` false synchronously, so the old renderer cannot service a pending region
                // into a room that is being torn down. `Clear` is idempotent, so the later OnDestroy
                // call is a no-op.
                roomTerrainRenderer.Clear();
                DestroyObject(roomTerrainRenderer.gameObject);
                roomTerrainRenderer = null;
            }

            // Own instance, own subscription — same ordering requirement as the main renderer.
            if (backgroundTerrainRenderer != null)
            {
                backgroundTerrainRenderer.Clear();
                DestroyObject(backgroundTerrainRenderer.gameObject);
                backgroundTerrainRenderer = null;
            }

            roomBackdropRenderer?.DestroyVisuals();
            roomObjectVisualManager?.DestroyAll();

            // AS3 clears every decal at the top of a room redraw — `frontBmp.fillRect(this.allRect, 0)`
            // at `Grafon.as:418` — so a decal's lifetime is the room view's, not the tile's. The layer
            // object survives (EnsureDecalLayer re-finds it); only its stamped marks go.
            tileDecalLayer?.Clear();

            // ...and the room that just left the screen must stop claiming the layer, because the very
            // next `Initialize` hands the same object to a different room. Without this, a hit landing
            // in the old room while it is no longer drawn (a sim room still ticking, a mirrored peer's
            // enemy shooting a wall) would stamp its mark into the NEW room's picture. `roomInstance`
            // is still the OLD room here — Initialize reassigns it after this call.
            if (roomInstance != null) roomInstance.Decals = null;

            roomBackdropRenderer = null;
            roomObjectVisualManager = null;
            roomUnitSpawner?.DestroyAll();
            roomUnitSpawner = null;

            // Floor loot is part of the room view, so it goes with it — and unlike a prop or a unit it
            // is NOT parented to anything under this transform, so destroying the parents below does not
            // reach it. Until this call existed a drop outlived the room that owned it: it stayed as a
            // stray GameObject at the old room's coordinates and `WorldItemPickup.Live` grew for the
            // whole session. The records stay on the room (DestroyView, not Despawn), which is what makes
            // Initialize able to put them back.
            //
            // `roomInstance` is still the OLD room here — Initialize reassigns it after this call — so
            // this is exactly the room whose views must go.
            DestroyDroppedItemViews();

            visibilityRevealTargetPlayer = null;
            isInitialized = false;

            // Drop this room's published `@targ` host — unless it was just parked into background
            // simulation because a remote peer is still occupying it.
            if (roomInstance != null && !_backgroundSims.ContainsKey(roomInstance))
            {
                ActiveScriptSystem?.UnregisterObjectHost(roomInstance);
            }
            // Dispose the leaving room's trigger system (which aborts any mid-flight script, releases
            // its cutscene control lock/dialogue, and unregisters its runner from ScriptSystem). When
            // ParkCurrentRoomIfStillOccupied parked this room into _backgroundSims for a co-op peer,
            // it already nulled `areaTriggerSystem`, so parked rooms stay alive until DestroyBackgroundSim.
            if (areaTriggerSystem != null)
            {
                areaTriggerSystem.Dispose();
                areaTriggerSystem = null;
            }
            _activeBgObjectsGroup = null;
            _activePhysObjectsGroup = null;

            // The room's tile query goes with it. An adapter still holding the old room would convert
            // every later particle against a stale origin — and a stale origin is ZERO in the first
            // room, so the mistake is invisible in exactly the room most likely to be tested.
            particleTileWater?.SetTileQuery(null);
            particleEmitter?.SetTileQuery(null);
            // Nothing is drawn any more, so the room must stop claiming to be visible. Without this
            // IsVisible stayed true after a clear even though every visual had been destroyed.
            isVisible = false;

            DestroyChildren(tileParent);
            DestroyChildren(backgroundParent);
            DestroyChildren(backgroundTileParent);
            DestroyChildren(backgroundObjectParent);
            DestroyChildren(backgroundPhysicalObjectParent);
            DestroyChildren(lightingParent);
            DestroyChildren(fogOfWarParent);

            Transform doorParent = transform.Find("DoorTriggers");
            DestroyChildren(doorParent);
        }

        /// <summary>
        /// Destroy every <see cref="WorldItemPickup"/> view whose record belongs to <see cref="roomInstance"/>,
        /// keeping the records on the room.
        /// </summary>
        /// <remarks>
        /// <para><b>Why this is a named step and not part of <see cref="DestroyChildren"/>.</b> Every other
        /// visual this controller owns is a child of one of its parent transforms, so destroying the
        /// parents sweeps it up. A pickup is a <i>root</i> GameObject — it is built by
        /// <c>new GameObject</c> in <c>WorldItemPickup.SpawnCore</c> and parented to nothing, because it
        /// moves in world space and is found by a cursor probe rather than by hierarchy. The consequence
        /// is that the sweep does not reach it, and the only thing that ever removed one was the F2
        /// overlay's <c>DespawnAll</c>.</para>
        ///
        /// <para><b>Keeping the record is the whole point.</b> <see cref="WorldItemPickup.DestroyView"/>
        /// is the "the view is going, the fact stays" half; <see cref="WorldItemPickup.Despawn"/> is the
        /// other one and is what taking an item calls. Swapping them here would either delete a room's
        /// loot every time the player walked out or duplicate it on re-entry.</para>
        /// </remarks>
        private void DestroyDroppedItemViews()
        {
            WorldItemPickup.DestroyViewsForRoom(roomInstance);
        }

        /// <summary>
        /// <c>Destroy</c> throws in edit mode, and the editor preview path builds rooms outside play
        /// mode. Same seam, and same reason, as <c>TileRenderer.DestroyTile</c> and
        /// <c>RoomTerrainRenderer.DestroyObject</c>.
        /// <para><c>new</c> is required: <c>UnityEngine.Object</c> has a deprecated
        /// <c>DestroyObject</c> of its own, and without it every call here would be a CS0108. The
        /// two sibling helpers above omit it and carry that warning; this one does not have to.</para>
        /// </summary>
        private static new void DestroyObject(UnityEngine.Object target)
        {
            if (target == null)
            {
                return;
            }

            if (Application.isPlaying)
            {
                Destroy(target);
            }
            else
            {
                DestroyImmediate(target);
            }
        }

        private static void DestroyChildren(Transform parent)
        {
            if (parent == null)
            {
                return;
            }

            for (int i = parent.childCount - 1; i >= 0; i--)
            {
                GameObject child = parent.GetChild(i).gameObject;
                if (Application.isPlaying)
                {
                    Destroy(child);
                }
                else
                {
                    DestroyImmediate(child);
                }
            }
        }

        #if UNITY_EDITOR
        public RoomTemplate PreviewTemplate
        {
            get => previewTemplate;
            set => previewTemplate = value;
        }

        public void LoadPreviewRoom()
        {
            if (Application.isPlaying)
            {
                Debug.LogWarning("[RoomVisualController] Preview loading is editor-only. Stop play mode to use it.");
                return;
            }

            if (previewTemplate == null)
            {
                Debug.LogWarning("[RoomVisualController] No preview template selected.");
                return;
            }

            if (tileFormDatabase == null)
            {
                Debug.LogError("[RoomVisualController] TileFormDatabase is required for preview loading.");
                return;
            }

            RoomInstance previewRoom = BuildPreviewRoom(previewTemplate, previewLandPosition);
            if (previewRoom == null)
            {
                Debug.LogError($"[RoomVisualController] Failed to build preview room for template '{previewTemplate.name}'.");
                return;
            }

            ClearPreviewVisuals();
            Initialize(previewRoom);
            UnityEditor.EditorUtility.SetDirty(this);
        }

        public void ClearPreviewRoom()
        {
            if (Application.isPlaying)
            {
                return;
            }

            ClearPreviewVisuals();
            roomInstance = null;
            isInitialized = false;
            UnityEditor.EditorUtility.SetDirty(this);
        }

        private RoomInstance BuildPreviewRoom(RoomTemplate template, Vector3Int landPosition)
        {
            RoomGenerator generator = new RoomGenerator(tileFormDatabase);
            RoomInstance room = generator.GenerateRoom(template, landPosition);
            if (room == null)
            {
                return null;
            }

            // Editor preview builds one room with no neighbours, so no door is ever drawn. Open the whole
            // candidate mask so the preview still shows the room's doorways.
            RoomSetup.ActivateAllCandidateDoors(room);
            RoomSetup.FinalizeRoom(room, template);

            if (!string.IsNullOrEmpty(template.backgroundRoomId))
            {
                RoomTemplate backgroundTemplate = LoadRoomTemplateById(template.backgroundRoomId, template);
                if (backgroundTemplate != null)
                {
                    RoomInstance backgroundRoom = generator.GenerateRoom(backgroundTemplate, landPosition);
                    RoomSetup.ActivateAllCandidateDoors(backgroundRoom);
                    RoomSetup.FinalizeRoom(backgroundRoom, backgroundTemplate);
                    backgroundRoom.roomType = "back";
                    room.backgroundRoom = backgroundRoom;
                    room.hasBackgroundLayer = true;
                }
                else
                {
                    Debug.LogWarning($"[RoomVisualController] Preview background room template '{template.backgroundRoomId}' was not found for '{template.id}'.");
                }
            }

            return room;
        }

        private void ClearPreviewVisuals()
        {
            ClearVisuals();
        }

        private static RoomTemplate LoadRoomTemplateById(string templateId, RoomTemplate context = null)
        {
            if (string.IsNullOrWhiteSpace(templateId))
            {
                return null;
            }

            string[] guids = UnityEditor.AssetDatabase.FindAssets("t:RoomTemplate", new[] { "Assets/_PFE/Data/Resources/Rooms" });
            for (int i = 0; i < guids.Length; i++)
            {
                string path = UnityEditor.AssetDatabase.GUIDToAssetPath(guids[i]);
                RoomTemplate template = UnityEditor.AssetDatabase.LoadAssetAtPath<RoomTemplate>(path);
                if (template != null && template.GetContentId() == templateId)
                {
                    return template;
                }
            }

            if (context != null && !string.IsNullOrWhiteSpace(context.sourceCollectionId))
            {
                for (int i = 0; i < guids.Length; i++)
                {
                    string path = UnityEditor.AssetDatabase.GUIDToAssetPath(guids[i]);
                    RoomTemplate template = UnityEditor.AssetDatabase.LoadAssetAtPath<RoomTemplate>(path);
                    if (template != null &&
                        template.id == templateId &&
                        template.sourceCollectionId == context.sourceCollectionId)
                    {
                        return template;
                    }
                }
            }

            for (int i = 0; i < guids.Length; i++)
            {
                string path = UnityEditor.AssetDatabase.GUIDToAssetPath(guids[i]);
                RoomTemplate template = UnityEditor.AssetDatabase.LoadAssetAtPath<RoomTemplate>(path);
                if (template != null && template.id == templateId)
                {
                    return template;
                }
            }

            return null;
        }
        #endif

        #if UNITY_EDITOR
        private static GUIStyle _debugLabelStyle;

        /// <summary>
        /// Draw room bounds in editor.
        /// </summary>
        private void OnDrawGizmos()
        {
            if (roomInstance == null)
                return;

            // Use transform.position (which is already set to room world position)
            // rather than recalculating, to avoid mismatches
            Vector3 center = transform.position;
            // Use actual room dimensions (may be expanded due to border)
            Vector3 size = WorldCoordinates.PixelToUnity(new Vector2(
                roomInstance.width * WorldConstants.TILE_SIZE,
                roomInstance.height * WorldConstants.TILE_SIZE
            ));

            Gizmos.color = new Color(0, 1, 1, 0.3f);
            Gizmos.DrawWireCube(center, size);

            // Draw room label
            UnityEditor.Handles.Label(center, $"Room {roomInstance.landPosition}\n{roomInstance.roomType}");

            if (!showContourDebugOverlay || roomInstance.tiles == null)
            {
                return;
            }

            DrawContourDebugOverlay();
        }

        private void DrawContourDebugOverlay()
        {
            for (int x = 0; x < roomInstance.width; x++)
            {
                for (int y = 0; y < roomInstance.height; y++)
                {
                    TileData tile = roomInstance.tiles[x, y];
                    if (tile == null)
                    {
                        continue;
                    }

                    string label = BuildDebugLabel(tile);
                    if (string.IsNullOrWhiteSpace(label))
                    {
                        continue;
                    }

                    Vector3 world = transform.position + WorldCoordinates.PixelToUnity(tile.GetBounds().center);
                    UnityEditor.Handles.Label(world, label, GetDebugLabelStyle());
                }
            }
        }

        private string BuildDebugLabel(TileData tile)
        {
            if (tile == null)
            {
                return string.Empty;
            }

            if (tile.physicsType == TilePhysicsType.Wall)
            {
                return $"{SanitizeToken(tile.GetFrontGraphic())}\n{tile.kontur1}{tile.kontur2}\n{tile.kontur3}{tile.kontur4}";
            }

            if (!string.IsNullOrWhiteSpace(tile.GetBackGraphic()))
            {
                return $"{SanitizeToken(tile.GetBackGraphic())}\n{tile.pontur1}{tile.pontur2}\n{tile.pontur3}{tile.pontur4}";
            }

            return string.Empty;
        }

        private static GUIStyle GetDebugLabelStyle()
        {
            if (_debugLabelStyle == null)
            {
                _debugLabelStyle = CreateDebugLabelStyle();
            }

            return _debugLabelStyle;
        }

        private static GUIStyle CreateDebugLabelStyle()
        {
            GUIStyle style = new GUIStyle(UnityEditor.EditorStyles.miniLabel);
            style.alignment = TextAnchor.MiddleCenter;
            style.fontSize = 10;
            style.richText = false;
            style.normal.textColor = new Color(1f, 0.95f, 0.4f, 0.95f);
            return style;
        }
        #endif

        private string BuildShortDebugString(RoomInstance room)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"room={room.id} template={room.templateId} size={room.width}x{room.height} type={room.roomType}");

            for (int y = 0; y < room.height; y++)
            {
                sb.Append("row ");
                sb.Append(y.ToString("D2"));
                sb.Append(": ");

                for (int x = 0; x < room.width; x++)
                {
                    if (x > 0)
                    {
                        sb.Append(' ');
                    }

                    sb.Append(BuildShortTileToken(room.tiles[x, y]));
                }

                sb.AppendLine();
            }

            return sb.ToString();
        }

        private string BuildLongDebugString(RoomInstance room)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine($"room={room.id} template={room.templateId} size={room.width}x{room.height} type={room.roomType}");

            for (int y = 0; y < room.height; y++)
            {
                for (int x = 0; x < room.width; x++)
                {
                    TileData tile = room.tiles[x, y];
                    if (tile == null)
                    {
                        sb.Append('[').Append(x).Append(',').Append(y).AppendLine("] null");
                        continue;
                    }

                    MaterialRenderEntry frontMaterial = materialRenderDb != null ? materialRenderDb.GetFrontMaterial(tile.GetFrontGraphic()) : null;
                    MaterialRenderEntry backMaterial = materialRenderDb != null ? materialRenderDb.GetBackMaterial(tile.GetBackGraphic()) : null;

                    sb.Append('[').Append(x).Append(',').Append(y).Append("] ");
                    sb.Append("phys=").Append(tile.physicsType);
                    sb.Append(" front=").Append(SanitizeToken(tile.GetFrontGraphic()));
                    sb.Append(" back=").Append(SanitizeToken(tile.GetBackGraphic()));
                    sb.Append(" k=").Append(tile.kontur1).Append(tile.kontur2).Append(tile.kontur3).Append(tile.kontur4);
                    sb.Append(" p=").Append(tile.pontur1).Append(tile.pontur2).Append(tile.pontur3).Append(tile.pontur4);
                    sb.Append(" h=").Append(tile.heightLevel);
                    sb.Append(" v1=").Append(tile.visualId);
                    sb.Append(" v2=").Append(tile.visualId2);
                    sb.Append(" frontMask=").Append(SanitizeToken(frontMaterial?.mainMask));
                    sb.Append(" borderMask=").Append(SanitizeToken(frontMaterial?.borderMask));
                    sb.Append(" floorMask=").Append(SanitizeToken(frontMaterial?.floorMask));
                    sb.Append(" backMask=").Append(SanitizeToken(backMaterial?.mainMask));
                    sb.AppendLine();
                }
            }

            return sb.ToString();
        }

        private string BuildShortTileToken(TileData tile)
        {
            if (tile == null)
            {
                return "null";
            }

            if (tile.physicsType == TilePhysicsType.Wall)
            {
                return $"{SanitizeToken(tile.GetFrontGraphic())}[{tile.kontur1}{tile.kontur2}{tile.kontur3}{tile.kontur4}]";
            }

            if (!string.IsNullOrWhiteSpace(tile.GetBackGraphic()))
            {
                return $"{SanitizeToken(tile.GetBackGraphic())}<{tile.pontur1}{tile.pontur2}{tile.pontur3}{tile.pontur4}>";
            }

            return "_";
        }

        private static string SanitizeToken(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? "_" : value.Replace(' ', '_');
        }
    }
}
