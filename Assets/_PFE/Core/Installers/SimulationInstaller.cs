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
/// Audio, the clock, the PRNG, the entity-id service and the unit registries — the runtime substrate
/// every other system is built on, registered in that order.
///
/// <para>One slice of <see cref="GameLifetimeScope.Configure"/>'s body, moved verbatim: the
/// registration order across the six installers is the boot order and is the contract.</para>
/// </summary>
internal static class SimulationInstaller
{
    public static void Install(IContainerBuilder builder, GameLifetimeScope owner)
    {
        // === Audio System ===
        // SoundService is a MonoBehaviour — assign it in the scene and reference here.
        if (owner._soundService != null)
        {
            builder.RegisterComponent(owner._soundService).AsImplementedInterfaces();
        }
        else
            Debug.LogWarning("[GameLifetimeScope] SoundService not assigned — audio will be silent. Add a SoundService component to the scene and assign it.");

        // Wave 2 thread E: the SoundBus.Current static is retired. Every consumer now receives the
        // service through its build chain — the presenters through RoomObjectVisualManager, corpse
        // drops through UnitController.LootDropSoundService, player drops through PlayerInventory —
        // except the room physics layer, which LandMap stamps per heartbeat (see the LandMap block
        // below). A scene without a SoundService leaves every one of those null and the game plays
        // silent, exactly as before.

        if (owner._impactSoundTable != null)
            builder.RegisterInstance(owner._impactSoundTable);
        else
            Debug.LogWarning("[GameLifetimeScope] ImpactSoundTable not assigned — surface impact sounds will be silent. Run PFE/Import/Import Sounds to create the asset.");

        if (owner._musicService != null)
            builder.RegisterComponent(owner._musicService).AsImplementedInterfaces();
        else
            Debug.LogWarning("[GameLifetimeScope] MusicService not assigned — music will be silent. Add a MusicService component to the AudioManager and assign it.");

        // === Time System ===
        builder.Register<ITimeProvider, UnityTimeProvider>(Lifetime.Singleton);

        // === Deterministic PRNG System (P3, extended by Phase D) ===
        // The world seed is world STATE, not a compile-time constant: it must come from the save and
        // be published by the host on join, or two machines only agree by accident of building the
        // same binary. Until the save/join path supplies one, it falls back to the historical
        // constant, and RngSeedOverride stays the operator's way to reproduce a run.
        ulong masterSeed = WorldSeed.DefaultValue;
        if (owner._debugSettings != null && owner._debugSettings.RngSeedOverride != 0)
        {
            masterSeed = (ulong)owner._debugSettings.RngSeedOverride;
        }
        var worldSeed = new WorldSeed(masterSeed);
        builder.RegisterInstance<IWorldSeed>(worldSeed);
        builder.RegisterInstance<IRngService>(new PcgRngService(worldSeed.Value));

        // === Entity Registry (P3) ===
        builder.Register<IEntityRegistry, EntityRegistry>(Lifetime.Singleton);

        // === Entity-id service (Wave 2 thread E) ===
        // Every runtime-id allocation, record registration and lifetime stamp runs on this one
        // instance. Static spawners and AddComponent-built presenters that VContainer cannot reach
        // keep calling the RuntimeEntityIdContext facade; the build callback Bind()s that facade
        // to this singleton, so there is exactly one allocator per run on every path — two
        // allocators would mint colliding runtime ids.
        builder.Register<RuntimeEntityIdService>(Lifetime.Singleton);

        // === Unit view registries (Wave 2 thread E) ===
        // The flat live-view list the snapshot projector projects, brains sweep for targets and S.A.T.S.
        // scans — and its promoted-subset twin the elite nameplate mirrors. Both are plain instance
        // singletons now (they used to be process-wide statics); RoomUnitSpawner and PlayerController
        // receive them down their build chains, so a scene reload or a test fixture can never inherit
        // the previous session's list.
        builder.Register<PFE.Entities.Units.UnitViewRegistry>(Lifetime.Singleton);
        builder.Register<PFE.Entities.Units.EliteEnemyRegistry>(Lifetime.Singleton);

        // === Unit view pool (Wave 3 thread J) ===
        // The pooled "Visual" children RoomUnitSpawner acquires per unit and releases on room
        // teardown. One session singleton so a view released by the room being left is available to
        // the room being entered; gated by PfeDebugSettings.PooledUnitViews at the spawner
        // construction site (RoomVisualController), so the flag-off path never touches it.
        builder.Register<PFE.Entities.Units.UnitViewPool>(Lifetime.Singleton);

        // === Player slot context (F-09 / Phase 2.2) ===
        // The slot-indexed answer to "which player is mine", replacing the single-player global
        // scan in Sim-facing code. Single-player today: exactly one slot. Registered for the
        // container's own factories below, and pushed to SinglePlayerSlotContext.Current so the
        // AddComponent-built consumers (RoomUnitSpawner units, SecurityRuntime) that VContainer
        // never observes can read it back — the same push-at-build shape as SimAuthorityContext.
        // Under multiplayer a different IPlayerSlotContext is pushed and
        // no consumer changes.
        builder.Register<IPlayerSlotContext, SinglePlayerSlotContext>(Lifetime.Singleton);
        builder.RegisterBuildCallback(container =>
        {
            SinglePlayerSlotContext.Current = container.Resolve<IPlayerSlotContext>();

            // Phase 2.4: this process is the host. Pushed once, at the same build-callback moment as
            // the slot context, so every non-tick authoritative write (console, save/load, Awake)
            // stays on the permissive ambient context. A future joined peer pushes
            // SimPeerRole.Client here instead; no consumer changes. See SimAuthorityContext for why
            // the ambient default is the peer role rather than a globally-permissive Host flag.
            SimAuthorityContext.SetPeerRole(SimPeerRole.Host);

            // Phase 3.2 (F-05): push the container's real singletons into the ambient id carrier.
            // Runtime spawners are static classes and the room presenters are AddComponent-built, so
            // neither can be reached by constructor injection; they read RuntimeEntityIdContext
            // instead. Thread E turned the carrier into a facade over the registered
            // RuntimeEntityIdService singleton: Bind() points the facade at that instance BEFORE
            // Configure, so the container's registry and a fresh allocator land on the same object
            // injected consumers receive. Configure also resets the allocator, so a scene reload
            // starts a fresh run rather than inheriting a process-lifetime serial.
            RuntimeEntityIdContext.Bind(container.Resolve<RuntimeEntityIdService>());
            RuntimeEntityIdContext.Configure(
                container.Resolve<IEntityRegistry>(), new RuntimeEntityIdAllocator());

            // Phase 3.3 follow-up: the interned content-id tables that DefinitionId addresses. Pushed
            // as SOURCES, not tables, because the content registry is still empty at build time —
            // GameDatabase's constructor creates it and the mod loader populates it afterwards. Building
            // here would produce two empty tables and every projected DefinitionId would be 0 for the
            // rest of the session. The first access is a spawn path, which cannot run before its
            // definition exists. See ContentInternContext.
            ContentRegistry contentRegistry = container.Resolve<ContentRegistry>();
            // BARE ids, not qualified: every producer that stamps a record reads the bare oracle id
            // off the asset/placement (RoomUnitSpawner stamps unit.unitType, ProjectileFactory and
            // ProjectileSpawner stamp weapon.weaponId), and the client's only consumer resolves the
            // id back through PfeRemoteWeaponCatalog, whose index is keyed by the same bare
            // weapon.weaponId. Keying these tables on GetAllIds (qualified "pfe.base.<id>") made
            // every GetKeyOrDefault miss, so every projected DefinitionId was Uninterned (0) and
            // the client's projectile display could never resolve a weapon — noDef climbing for
            // every round while the wire stayed healthy.
            ContentInternContext.SetSources(
                () => contentRegistry.GetAllBareIds(PFE.ModAPI.ContentType.Unit),
                () => contentRegistry.GetAllBareIds(PFE.ModAPI.ContentType.Weapon));

            // Slice 1 (loot sync): the reverse lookup that turns a replicated drop's interned
            // content hash back into an id, so the client can rebuild the host's floor loot. Same
            // lazy-sources shape as the intern tables above: the registry is empty at build time, so
            // the hash → id map materializes on first use, which is always a drop spawn.
            //
            // BOTH the qualified and the bare form of every id are published. The registry stores
            // qualified keys ("pfe.base.medkit") with bare aliases ("medkit"), and the two producer
            // classes hash whatever the game data carries: loot tables and authored <item> children
            // name the BARE oracle id, while a definition-driven path (an equipped weapon's id, a
            // player drop resolved through the definition) can carry the QUALIFIED one. Keying the
            // map on only one form makes every drop from the other form unresolvable on the peer —
            // the fourth play-test read that as unknownContent growing every snapshot with
            // spawned=0. Each form hashes to its own key; both resolve.
            SimLootHashContext.SetSources(
                () => GameLifetimeScope.IdsInBothForms(contentRegistry, PFE.ModAPI.ContentType.Item),
                () => GameLifetimeScope.IdsInBothForms(contentRegistry, PFE.ModAPI.ContentType.Weapon));
        });

    }
}
