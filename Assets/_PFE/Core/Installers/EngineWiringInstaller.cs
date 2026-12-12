using System;
using VContainer;
using VContainer.Unity;
using MessagePipe;
using PFE.Core;
using PFE.Core.Input;
using PFE.Core.Messages;
using PFE.Core.Time;
using PFE.Systems.Audio;
using PFE.Systems.Combat;
using PFE.Data.Definitions;
using PFE.Data.Definitions.Campaign;
using PFE.Systems.Map;
using PFE.Systems.Map.Rendering;
using PFE.Systems.Map.Scripting;
using PFE.Systems.Physics;
using PFE.Systems.Particles;
using PFE.Systems.Particles.Adapters;
using PFE.Systems.Particles.Rendering;
using PFE.Data;
using PFE.Entities.Player;
using PFE.Entities.Units;
using PFE.Systems.Weapons;
using PFE.Core.Rng;
using PFE.Core.Ids;
using PFE.Core.Scripting;
using PFE.Sim.State;
using PFE.Systems.Campaign;
using PFE.Systems.Trade;
using PFE.UI.Common;
using PFE.UI.PipBuck;
using UnityEngine;

/// <summary>
/// The physics world, the factories, the scene MonoBehaviours that need injection, the input system,
/// the simulation clock, the particle adapters, the unit drive lanes and the data tables.
///
/// <para>One slice of <see cref="GameLifetimeScope.Configure"/>'s body, moved verbatim: the
/// registration order across the six installers is the boot order and is the contract.</para>
/// </summary>
internal static class EngineWiringInstaller
{
    public static void Install(IContainerBuilder builder, GameLifetimeScope owner)
    {
        // === LowLevelPhysics2D World (Stage B) ===
        builder.Register<IPhysicsWorldService, PhysicsWorldService>(Lifetime.Singleton).AsSelf();

        // === Factory Pattern ===
        // ProjectileFactory builds its own template in code (ProjectileTemplateBuilder), so there is no
        // prefab or registry to assign here. It used to warn when a ProjectilePrefabRegistry asset was
        // unassigned; that asset and this field are both gone.
        builder.Register<IProjectileFactory, ProjectileFactory>(Lifetime.Singleton);

        // === Scene MonoBehaviours that need injection ===
        var playerController = UnityEngine.Object.FindFirstObjectByType<PlayerController>(FindObjectsInactive.Include);
        if (playerController != null)
            builder.RegisterComponent(playerController);
        else
            Debug.LogWarning("[GameLifetimeScope] No PlayerController found in scene.");

        var weaponLoadout = UnityEngine.Object.FindFirstObjectByType<PlayerWeaponLoadout>(FindObjectsInactive.Include);
        if (weaponLoadout != null)
            builder.RegisterComponent(weaponLoadout);
        else
            Debug.LogWarning("[GameLifetimeScope] No PlayerWeaponLoadout found in scene — IProjectileFactory will not be injected into it.");

        // === Input System ===
        var inputSettings = owner._inputSettings
            ?? Resources.Load<PfeInputSettings>("PfeInputSettings")
            ?? ScriptableObject.CreateInstance<PfeInputSettings>();
        builder.RegisterInstance(inputSettings);
        builder.Register<InputReader>(Lifetime.Singleton);

        if (owner._debugSettings != null)
        {
            builder.RegisterInstance(owner._debugSettings).As<PFE.Data.IGameDatabaseDebugSettings>().AsSelf();
        }
        else
        {
            var runtimeDebugSettings = Resources.Load<PfeDebugSettings>("PfeDebugSettings");
            builder.RegisterInstance(runtimeDebugSettings != null
                ? runtimeDebugSettings
                : ScriptableObject.CreateInstance<PfeDebugSettings>())
                .As<PFE.Data.IGameDatabaseDebugSettings>().AsSelf();
        }

        // Resolve once into a local: the simulation clock below needs the configured tick rate, and
        // re-loading here would risk handing SimClock a different instance than the one registered.
        var resolvedGameSettings = owner._gameSettings;
        if (resolvedGameSettings == null)
        {
            resolvedGameSettings = Resources.Load<GameSettings>("GameSettings");
            if (resolvedGameSettings == null)
            {
                resolvedGameSettings = ScriptableObject.CreateInstance<GameSettings>();
            }
        }

        builder.RegisterInstance(resolvedGameSettings);

        // Adopt the player's persisted settings BEFORE anything reads them. Two reasons the order is
        // load-bearing rather than tidy:
        //
        //   * `SimClock` is constructed from `SimulationTicksPerSecond` a few lines below, so a load
        //     after that point would leave the clock on the asset's default for the whole session.
        //   * `AudioVolumeSync` polls the settings object and force-applies on its first tick, so
        //     loading here is what makes the saved volume audible from frame one instead of the
        //     defaults playing for a moment and then jumping.
        //
        // `SettingsRuntime` also mirrors `MatureContentFilter` into `PipTextTable`, which is the static
        // the text readers actually consult.
        PFE.UI.Common.SettingsRuntime.Load(resolvedGameSettings);

        // === Simulation Clock (P1) ===
        // The canonical constants (30 Hz, px-per-frame units) are compile-time values on SimClock.
        // The tick rate is per-match state rather than process state, so it is a registered
        // instance and not a static: a multiplayer session agrees one rate, instead of every peer
        // mutating a shared global. 30 Hz is replica-exact; 60/90/120 mirror the community build's
        // experimental multi-FPS mode.
        var simClock = new SimClock(resolvedGameSettings.SimulationTicksPerSecond);
        builder.RegisterInstance(simClock);

        // Registered but with no ISimTickable consumers attached yet, so this driver only advances
        // its own counters. Consumers move across in Stage C.
        //
        // AsSelf() is LOAD-BEARING, not readability. An earlier version of this comment claimed the
        // opposite, on the reasoning that the `As*` family *appends* rather than replaces — which is
        // true and is only half the mechanism. The half it missed:
        //
        //   RegistrationBuilder.AddInterfaceType (:138-147) appends, so the `As<>` calls stack.
        //   BUT Registry.Build (Registry.cs:27-44) registers the implementation type only in its
        //   *else* branch — i.e. only while `InterfaceTypes` is still null. As soon as any `As<>`
        //   has run, it instead inserts a deliberately **null** entry under the implementation-type
        //   key ("Mark the ImplementationType with a guard because we need to check if it exists
        //   later"), and Registry.TryGet (:112-115) returns false for a null registration.
        //
        // So: `Register<T>()` with no `As<>` is resolvable as T; `Register<T>().As<I>()` is NOT.
        // That is what makes `.AsSelf()` required above, and it is also why every RegisterEntryPoint
        // in this file carries one — RegisterEntryPoint supplies IStartable/ITickable as service
        // types, so the self binding is already gone by the time it returns. MapBridge's
        // [Inject] Construct takes several of these types CONCRETELY, so a missing AsSelf is not a
        // subtle degradation: Awake throws and the scene never bootstraps. Found 2026-10-04, when
        // MapBridge failed to resolve ParticleWorld.
        //
        // Singleton still matters, and for a real reason: the instance handed to MapBridge must be the
        // very same one being ticked, or the motor would register on a SimLoop that never runs.
        builder.RegisterEntryPoint<SimLoop>().AsSelf();

        // === Particle / effect visuals (the 118 <part> rows) ===
        //
        // Both data assets are null-tolerant on purpose: a fresh clone that has not run the two
        // importers yet must still boot and simply draw nothing, rather than fail to start. Each miss
        // is named in the log together with the menu item that fixes it, because "particles do not
        // appear" is otherwise indistinguishable from "the data was never imported".
        ParticleDefinitionAsset particleDefinitions =
            Resources.Load<ParticleDefinitionAsset>("ParticleDefinitions");
        if (particleDefinitions == null)
        {
            Debug.LogWarning(
                "[GameLifetimeScope] ParticleDefinitions.asset not found in Resources — run " +
                "PFE/Data/Import Particles from AllData.as. No particle will resolve; every emit " +
                "will be reported as an unknown id.");
        }

        builder.RegisterInstance<ParticleDefinitionTable>(
            particleDefinitions != null ? particleDefinitions.Table : ParticleDefinitionTable.Empty);

        ParticleSpriteCatalogAsset particleSprites =
            Resources.Load<ParticleSpriteCatalogAsset>("ParticleSprites");
        if (particleSprites == null)
        {
            Debug.LogWarning(
                "[GameLifetimeScope] ParticleSprites.asset not found in Resources — run " +
                "PFE/Art/Import Particle Sprites. Particles will spawn with zero frames and " +
                "therefore draw nothing.");
        }

        // ONE catalogue, registered under two service types. `ParticleWorld` only needs the
        // `IParticleSpriteFrames` seam (an int-returning frame count, so the world stays Unity-free),
        // while `ParticleRenderer` needs `FrameAt` to get an actual Sprite. Registering the same instance
        // twice is what keeps those from becoming two independent dictionaries that can disagree.
        ParticleSpriteCatalog particleCatalog = new ParticleSpriteCatalog(particleSprites);
        builder.RegisterInstance(particleCatalog);
        builder.RegisterInstance<IParticleSpriteFrames>(particleCatalog);

        // Room-scoped by nature, and registered as the concrete type as well so the room can push the
        // current ITileQueryService into *this* instance (the adapter's own docs explain why it is
        // pushed rather than injected). Until a room pushes one the answer is dry, which is honest:
        // only 6 of the 118 rows read water at all.
        // AsSelf() is REQUIRED, not decoration: MapBridge's [Inject] Construct takes this type
        // CONCRETELY (it pushes the current room's tile query into *this* instance), and any `As<>`
        // call drops the implicit self-registration — see the note above SimLoop for the mechanism.
        builder.Register<TileQueryParticleWater>(Lifetime.Singleton)
            .AsSelf()
            .As<IParticleTileWater>();

        // The world takes only seams, so it stays constructible from a bare `new` in the offline
        // fixtures. As<IAutoRegisteredSimTickable> is what puts it on SimLoop — SimTickRegistrar reads
        // that marker, so nothing has to remember to register it.
        // AsSelf() is REQUIRED: MapBridge hands the CONCRETE ParticleWorld to RoomVisualController
        // (SetParticleWorld), because the view needs more than the IParticleWorld seam. Without it,
        // Resolve(typeof(ParticleWorld)) throws at Awake and the whole scene fails to bootstrap.
        builder.Register<ParticleWorld>(Lifetime.Singleton)
            .AsSelf()
            .As<IParticleWorld>()
            .As<IAutoRegisteredSimTickable>();

        // The Unity-side emit seam: gameplay hands it a Unity world position and it does the
        // room-origin subtraction and the AS3 Y mirror once, for every call site. Registered as the
        // concrete type — there is one implementation, and the part worth pinning (the conversion) is
        // pinned by WorldCoordinates' fixtures rather than by a mock. Like the water adapter it takes
        // the current room's tile query by push, from the same place, so a room change cannot leave it
        // converting against the previous room's origin.
        builder.Register<RoomParticleEmitter>(Lifetime.Singleton);

        // The single place every always-on tickable is attached to SimLoop. This replaces the
        // per-system `IStartable` driver that ParticleWorld used to need.
        builder.RegisterEntryPoint<SimTickRegistrar>();

        // === Unit drive lanes (thread J, Phase 2: batch dispatch) ===
        //
        // The three per-population batch tickables replace per-entity SimLoop registration for
        // units, brains and unit-owned motors: one ISimTickable per order bucket ticks the whole
        // population, so spawning or despawning a unit no longer churns the loop's dispatch order
        // or the TickableCostTable rows. As<IAutoRegisteredSimTickable> is what puts each lane on
        // SimLoop; AsSelf() follows the rule above — an `As<>` drops the implicit self binding.
        builder.Register<UnitBrainDriveSystem>(Lifetime.Singleton)
            .AsSelf()
            .As<IAutoRegisteredSimTickable>();
        builder.Register<UnitMotorDriveSystem>(Lifetime.Singleton)
            .AsSelf()
            .As<IAutoRegisteredSimTickable>();
        builder.Register<UnitStepDriveSystem>(Lifetime.Singleton)
            .AsSelf()
            .As<IAutoRegisteredSimTickable>();
        builder.Register<UnitDriveLanes>(Lifetime.Singleton);

        // The unit sim-state store (thread J, Phase 2): the stealth/noise/suspicion record and the
        // domains that follow it. Singleton because every unit on the loop must name slots in the
        // same world — two worlds would be two truths about who is how suspicious of whom.
        //
        // Explicit factory, NOT Register<UnitWorld>(Lifetime.Singleton): the class has two
        // constructors (`()` and `(int capacity)`, the latter kept for the offline fixtures), and
        // VContainer picks the greediest one when no [Inject] mark exists — it would try to
        // resolve `int` from the container and the throw would escape Build() with no entry point
        // starting (the LootVendorItemSource registration above records the same trap).
        builder.Register<PFE.Sim.Units.UnitWorld>(_ => new PFE.Sim.Units.UnitWorld(), Lifetime.Singleton);

        // The motor store (thread J, Phase 2): the movement record's own slot array, separate from
        // UnitWorld because its tenants are the TilePhysicsControllers rather than the controllers.
        // Registered through an explicit factory for the same reason as UnitWorld above — the class
        // has a `()` and an `(int capacity)` constructor and VContainer would try to resolve `int`.
        builder.Register<PFE.Sim.Units.MotorWorld>(_ => new PFE.Sim.Units.MotorWorld(), Lifetime.Singleton);

        // The lanes and the store reach the entities with the loop: units, brains and motors are built
        // with AddComponent and reach the loop only through AttachSimulation(clock, loop), so both are
        // constructor parameters of SimLoop and travel with it. When a loop is built without a
        // container (every fixture, every offline harness) both are null and the entities fall back to
        // registering directly on the loop and keeping their records in local fields — that fallback
        // is the contract documented on SimLoop.UnitDrives and SimLoop.UnitWorld.

        // The view→world stamping pass the projector drives at the top of its tick (thread J,
        // Phase 3): once per tick it stamps every live unit's view-derived fields and room
        // attribution into the UnitWorld slot array, so the projector reads dense records instead
        // of walking live views. A plain singleton, NOT an IAutoRegisteredSimTickable — the
        // projector calls it, which keeps the sync-then-read order structural instead of resting
        // on registration-order luck inside the ViewAligned bucket.
        builder.Register<PFE.Systems.Replication.UnitRecordSyncSystem>(Lifetime.Singleton);

        // Phase 3.3 (F-05 closure): the host-side snapshot producer, and the first shipping reader of
        // the entity registry — via the thread-E RuntimeEntityIdService it now takes instead of the
        // ambient static. AsSelf() so the debug overlay and the offline lint can
        // resolve the concrete type for its counters; As<IAutoRegisteredSimTickable> is what puts it on
        // SimLoop — without that marker it would be constructed, injected and never ticked, which is
        // the silent failure SimTickRegistrar exists to prevent.
        builder.Register<PFE.Systems.Replication.SimProjectileSnapshotProjector>(Lifetime.Singleton)
            .AsSelf()
            .As<IAutoRegisteredSimTickable>();

        // Syncs GameSettings audio sliders → ISoundService / IMusicService each tick
        builder.RegisterEntryPoint<AudioVolumeSync>();

        // === Data System ===
        //
        // ONE registry, not two — and the container's copy is GameDatabase's own.
        //
        // This used to be `builder.Register<ContentRegistry>(Lifetime.Singleton)` next to
        // `builder.Register<GameDatabase>(Lifetime.Singleton)`, which built TWO independent
        // registries: GameDatabase's ctor does `Registry = new ContentRegistry()`, and the
        // container's singleton was a second, empty table. GameManager calls
        // `gameDatabase.Initialize()` (GameManager.cs:64), which populates **GameDatabase.Registry**
        // — so the populated table was invisible to every consumer that takes `ContentRegistry` from
        // the container, and the container's copy stayed empty for the whole session.
        //
        // The consumers are the two id→row resolvers, and both fail silently by design:
        //   PlayerWeaponLoadout.Construct → ContentRegistryAmmoResolver → Resolve(ammoId) = null
        //   MapBridge/PlayerController.Construct → ContentRegistryEffectDefinitionResolver = null
        // A null ammo row is AS3's "неправильный патрон" branch — every ammo term stays at its
        // identity — so the ammo ballistics fold (damage ×, pierce +, armour ×, knock ×, prec ×,
        // probiv, tipdam, det) was inert on the live fire path while the F2 ammo dropdown, which
        // loads AmmoDefinitions from Resources itself, showed the round's real numbers. Selecting
        // armour-piercing p5_1 therefore changed nothing: `piercing` stayed 0 and a 20-armour target
        // kept taking 0 from the 7-damage minigun. Registering the database first and handing out
        // ITS registry makes `Registry.Initialize(sources)` (GameDatabase.cs:320) the single table
        // every consumer sees, which is what the resolver comments already claimed was happening.
        builder.Register<ModLoader>(_ => new ModLoader(), Lifetime.Singleton);
        builder.Register<ProceduralLandRegistry>(
            container => container.Resolve<ModLoader>().ProceduralLands, Lifetime.Singleton);
        builder.Register<GameDatabase>(
            container => new GameDatabase(
                container.Resolve<IGameDatabaseDebugSettings>(),
                container.Resolve<ModLoader>(),
                container.Resolve<CampaignCatalog>()),
            Lifetime.Singleton);
        builder.Register<ContentRegistry>(
            container => container.Resolve<GameDatabase>().Registry, Lifetime.Singleton);

        // === Visual Systems ===
        builder.Register<FloatingTextManager>(Lifetime.Singleton);

    }
}
