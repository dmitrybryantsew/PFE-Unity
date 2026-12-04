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
/// The map, its renderers, the game managers and the game loop — the last registrations of the boot,
/// after everything they resolve already exists.
///
/// <para>One slice of <see cref="GameLifetimeScope.Configure"/>'s body, moved verbatim: the
/// registration order across the six installers is the boot order and is the contract.</para>
/// </summary>
internal static class WorldAndPresentationInstaller
{
    public static void Install(IContainerBuilder builder, GameLifetimeScope owner)
    {
        // === Map System ===
        builder.Register<LandMap>(Lifetime.Singleton);
        // Wave 2 thread E (SoundBus retirement): LandMap stamps the active room's physics layer with
        // the sound service each heartbeat. TryResolve, not a constructor parameter, because the
        // service is optional — a scene without a SoundService must still boot silent rather than
        // fail the whole container (the UiSoundService block above documents the same trap).
        builder.RegisterBuildCallback(container =>
        {
            if (container.TryResolve<PFE.Systems.Audio.ISoundService>(out PFE.Systems.Audio.ISoundService soundService))
            {
                container.Resolve<LandMap>().SoundService = soundService;
            }

#if UNITY_EDITOR || DEVELOPMENT_BUILD || PFE_DEV_TOOLS
            var debugOverlay = PFE.Core.Scripting.PlayerDebugEditorOverlay.Instance != null
                ? PFE.Core.Scripting.PlayerDebugEditorOverlay.Instance
                : UnityEngine.Object.FindFirstObjectByType<PFE.Core.Scripting.PlayerDebugEditorOverlay>();
            if (debugOverlay != null)
            {
                debugOverlay.SetModServices(
                    container.Resolve<ModLoader>(),
                    container.Resolve<ProceduralLandRegistry>());
                debugOverlay.SetContentRegistry(container.Resolve<ContentRegistry>());
            }
#endif
        });
        builder.Register<RoomGenerator>(Lifetime.Singleton);
        builder.Register<WorldBuilder>(Lifetime.Singleton);
        if (owner._tileFormDatabase != null)
        {
            builder.RegisterInstance(owner._tileFormDatabase);
        }
        else
        {
            var runtimeFormDb = ScriptableObject.CreateInstance<TileFormDatabase>();
            runtimeFormDb.Initialize();
            builder.RegisterInstance(runtimeFormDb);
            Debug.LogWarning("[GameLifetimeScope] TileFormDatabase is not assigned. Created empty runtime database.");
        }
        builder.RegisterInstance(owner._materialRenderDb);
        if (owner._roomBackgroundLookup != null)
        {
            builder.RegisterInstance(owner._roomBackgroundLookup);
        }
        else
        {
            var runtimeBackgroundLookup = ScriptableObject.CreateInstance<RoomBackgroundLookup>();
            builder.RegisterInstance(runtimeBackgroundLookup);
            Debug.LogWarning("[GameLifetimeScope] RoomBackgroundLookup is not assigned. Created empty runtime lookup.");
        }

        // Wave 2 thread G — the MapBridge split. The render lookups travel as ONE injected bundle
        // (built from the instances registered above; VContainer resolves both constructor
        // parameters from those registrations), and the authoritative land-transition decisions
        // (entry plan, checkpoint activation, the visited/firstroom campaign writes) live on a
        // constructible service instead of inside the scene bridge. MapBridge's [Inject] Construct
        // takes both CONCRETELY — see the AsSelf() note above SimLoop for why any `As<>` on these
        // would break the scene bootstrap.
        // The bundle's two ScriptableObject slots are deliberately container-UNREGISTERED:
        // TileTextureLookup stays scene-serialized on RoomVisualController (the backdrop reader)
        // and TileMaskLookup belongs to the per-tile pipeline thread C retires. But VContainer
        // resolves EVERY constructor parameter and never consults a `= null` default (the note
        // above DamageSystem documents the mechanism) — without the two explicit nulls the throw
        // escapes LifetimeScope.Awake's AutoInjectAll and NO entry point starts, which reads as
        // "[MapBridge] GameManager was never injected" and an unseeded starting inventory, not as
        // "the bundle is missing a lookup". When a slot gains a real owner, replace the matching
        // line with a registration and drop the WithParameter.
        builder.Register<RoomRenderAssetBundle>(Lifetime.Singleton)
            .WithParameter<TileTextureLookup>(_ => null)
            .WithParameter<TileMaskLookup>(_ => null);
        builder.Register<LandSessionService>(Lifetime.Singleton);
        // === Game Managers ===
        //builder.Register<GameManager>(Lifetime.Singleton);
        //builder.RegisterEntryPoint<GameManager>();
        builder.RegisterEntryPoint<GameManager>(Lifetime.Singleton).AsSelf();

        // === Game Loop ===
        // AsSelf for the same reason as SimLoop above. Nothing injects GameLoopManager today, so
        // this is currently a no-op — but C3 of the P1 plan (and any pause UI) will inject it to
        // call Pause()/Resume(), and it would fail with the same "No such registration" otherwise.
        builder.RegisterEntryPoint<GameLoopManager>().AsSelf();

        // === Map Rendering ===
        // Check if MapBridge exists in scene, if not we'll create it at runtime
        var existingMapBridge = UnityEngine.Object.FindFirstObjectByType<MapBridge>();
        if (existingMapBridge != null)
        {
            builder.RegisterComponent(existingMapBridge);
            Debug.Log("[GameLifetimeScope] Registered existing MapBridge");
        }
        else
        {
            var existingMapRendererBootstrapper = UnityEngine.Object.FindFirstObjectByType<MapRendererBootstrapper>(FindObjectsInactive.Include);
            if (existingMapRendererBootstrapper != null)
            {
                builder.RegisterComponent(existingMapRendererBootstrapper);
                Debug.Log("[GameLifetimeScope] Registered existing MapRendererBootstrapper");
            }
            else
            {
                Debug.LogWarning("[GameLifetimeScope] No MapBridge found in scene! Map rendering will not work.");
                Debug.LogWarning("[GameLifetimeScope] Please create a GameObject named 'MapRenderer' with MapBridge and RoomVisualController components.");
            }
        }
    }
}
