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
/// The Lua console, the debug instruments, the PipBuck device and S.A.T.S. — everything the player
/// reads state through rather than acts with.
///
/// <para>One slice of <see cref="GameLifetimeScope.Configure"/>'s body, moved verbatim: the
/// registration order across the six installers is the boot order and is the contract.</para>
/// </summary>
internal static class UiAndHudInstaller
{
    public static void Install(IContainerBuilder builder, GameLifetimeScope owner)
    {
        // === Lua Scripting Engine & Developer Console ===
        // The Lua engine stays unguarded: LuaTriggerBridge drives authored triggers at runtime.
        builder.Register<ILuaEngine, MoonSharpScriptEngine>(Lifetime.Singleton);
#if UNITY_EDITOR || DEVELOPMENT_BUILD || PFE_DEV_TOOLS
        builder.Register<DeveloperConsoleService>(Lifetime.Singleton).AsSelf();
        builder.RegisterComponentOnNewGameObject<DeveloperConsoleController>(Lifetime.Singleton, "DeveloperConsole");
#endif

        // === Instruments (Phase 1) ===
        // Both are built at runtime rather than authored into the scene. Neither exists in
        // SampleScene today, and both need data that only exists at runtime (the player's UnitStats,
        // the loadout's equipped controller), so there is nothing to author.
        builder.RegisterComponentOnNewGameObject<SaveHotkeys>(Lifetime.Singleton, "SaveHotkeys");
        builder.RegisterComponentOnNewGameObject<HudBootstrapper>(Lifetime.Singleton, "Hud");

        // RegisterComponentOnNewGameObject is LAZY, and that is not obvious from its name.
        // RegisterComponent<T>(instance) and RegisterComponentInHierarchy both call
        // RegisterBuildCallback internally ("Force inject execution", ContainerBuilderUnityExtensions
        // lines 130/150); RegisterComponentOnNewGameObject does not. A registration nothing depends
        // on is therefore never constructed — no GameObject, no Awake, no Start.
        //
        // Nothing injects any of these three, so none of them existed: the HUD never built
        // ("[HudBootstrapper] HUD built" is absent from Editor.log) and F5/F9 did nothing. The
        // console was the tell — it renders only because DeveloperConsoleController carries its own
        // [RuntimeInitializeOnLoadMethod] self-install hook, and that instance is created with
        // AddComponent, so [Inject] never runs and its _resolver stays null. That is exactly why
        // `room 2 1` answered "LandMap not available" while `damage 100` worked: the damage path has
        // a FindFirstObjectByType fallback, the LandMap path does not, and the console had no
        // container wiring at all — no LandMap, no SimClock, no Lua engine.
        //
        // Resolving them here gives each one its injection, and makes the console's own hook a
        // no-op (it checks Instance != null first). These callbacks are registered before the
        // player/loadout registrations below, and that is fine: ContainerBuilder.Build() completes
        // the whole registry before EmitCallbacks runs it, so registration order cannot affect what
        // is resolvable from inside a callback.
#if UNITY_EDITOR || DEVELOPMENT_BUILD || PFE_DEV_TOOLS
        builder.RegisterBuildCallback(container => container.Resolve<DeveloperConsoleController>());
#endif
        builder.RegisterBuildCallback(container => container.Resolve<SaveHotkeys>());
        builder.RegisterBuildCallback(container => container.Resolve<HudBootstrapper>());

        // === PipBuck device (Items I7 / I8 / I9) ===
        //
        // A second runtime-built canvas, for the same reasons as the HUD: SampleScene has no PipBuck
        // object, and the device needs data that only exists at runtime (the composition asset, the
        // player's inventory, the equipped weapon's condition).
        //
        // The view model is a plain class, not a MonoBehaviour, so it is constructor-injected rather
        // than attached to the canvas: the shell subscribes to it and every page writes into it, and
        // neither needs it to be a component.
        builder.Register<PipBuckViewModel>(Lifetime.Singleton);

        // World.allStat (World.as:1385). A singleton so that every interface which can freeze the world
        // shares ONE holder set — the whole reason the gate counts holders instead of holding a bool.
        // PipBuckManager acquires it; SimLoop reads it.
        builder.Register<InterfacePauseGate>(Lifetime.Singleton);
        builder.RegisterBuildCallback(container =>
            PFE.UI.Loading.LoadingScreenController.BindPauseGate(container.Resolve<InterfacePauseGate>()));

        // UiSoundService's constructor takes ISoundService, and SoundService is an OPTIONAL scene
        // reference (see the Audio System block above). VContainer resolves every constructor parameter
        // and never consults a `= null` default, so on a scene with no SoundService the container would
        // throw here — and because EntryPointDispatcher resolves the whole collection eagerly, that
        // throw escapes Build() and NO entry point starts at all (the same trap CampaignCatalog is
        // registered to avoid, see the Campaign Progression block). The factory makes the missing
        // service a null instead, which UiSoundService is explicitly written to tolerate: "silence is a
        // degraded interface; an exception out of a UI callback is a broken one."
        builder.Register<UiSoundService>(Lifetime.Singleton)
            .WithParameter<ISoundService>(resolver =>
                resolver.TryResolve<ISoundService>(out ISoundService sound) ? sound : null);

        // AsSelf() is REQUIRED, not decoration: PipBuckBootstrapper's [Inject] Construct takes this type
        // CONCRETELY, and any `As<>` call drops the implicit self-registration (see the note above
        // SimLoop for the mechanism). As<IAutoRegisteredSimTickable> is what puts it on SimLoop —
        // SimTickRegistrar reads that marker — so the device's page animation advances on the tick
        // clock without anyone having to remember a Register call.
        builder.Register<PipBuckManager>(Lifetime.Singleton)
            .AsSelf()
            .As<IAutoRegisteredSimTickable>();

        builder.RegisterComponentOnNewGameObject<PipBuckBootstrapper>(Lifetime.Singleton, "PipBuck");

        // === S.A.T.S. (Item I14) ===
        //
        // The controller is a plain class for the same reason PipBuckManager is: its state machine has
        // to be constructible in a fixture, and a MonoBehaviour is not. It is a SINGLETON, not scoped —
        // its action-point pool is per-session state that survives a room change, exactly like the
        // Oracle's `World.sats.od`.
        //
        // AsSelf() is required for the FOUR consumers that take it concretely (PlayerController,
        // PlayerWeaponLoadout, PipBuckBootstrapper, SatsBootstrapper). NOT marked
        // IAutoRegisteredSimTickable: the bootstrapper registers it on the loop itself, because a
        // controller with no canvas and no player bound must not start ticking during a test or a
        // scene with no UI.
        //
        // The bootstrapper must INJECT this instance, not build its own. A second controller holds
        // the input, the pause and the queued cells while the loadout asks this one to fire them —
        // the mode opens, queues and accepts, and never shoots. See SatsRuntimeWiringLintTests.
        builder.Register<PFE.Systems.Combat.Sats.SatsController>(Lifetime.Singleton);

        builder.RegisterComponentOnNewGameObject<PFE.Systems.Combat.Sats.SatsBootstrapper>(
            Lifetime.Singleton, "Sats");

        // Same laziness trap as the HUD and the PipBuck: nothing injects the bootstrapper, so without
        // an explicit resolve no GameObject is created and S.A.T.S. simply never exists.
        builder.RegisterBuildCallback(container =>
            container.Resolve<PFE.Systems.Combat.Sats.SatsBootstrapper>());

        // Same laziness trap as the HUD above: nothing injects PipBuckBootstrapper, so without an
        // explicit resolve no GameObject is created and the device simply never exists.
        builder.RegisterBuildCallback(container => container.Resolve<PipBuckBootstrapper>());

        // === Game over / endgame ===
        //
        // The overlay is the ONLY writer of GameOverFlow.Sink, and it registers itself there in
        // OnEnable rather than in Awake — a component that exists but is disabled must not be handed a
        // death it will not draw. It needs the forced resolve for the same reason every bootstrapper
        // above does: PlayerController and ScriptRunner reach it through a static hub, so nothing in
        // the container graph asks for it and VContainer would never construct it.
        builder.RegisterComponentOnNewGameObject<PFE.UI.Endgame.GameOverOverlay>(
            Lifetime.Singleton, "GameOver");

        builder.RegisterBuildCallback(container =>
            container.Resolve<PFE.UI.Endgame.GameOverOverlay>());

        // The pause gate and the entity-id service are constructor parameters of SimLoop, so the
        // container hands the loop its instance at construction time and the loop holds it before the
        // first tick. A loop built without a container (every fixture) gets null for both: nothing is
        // ever paused, and tick ids fall back to the ambient RuntimeEntityIdContext facade, which the
        // build callback in SimulationInstaller already points at the same singleton.

        // Push the seeded combat RNG into CharacterStats. Its two damage rolls (ApplyOrganDamage's
        // head/torso/legs split and ApplyBloodDamage's bleed roll) were drawing from
        // UnityEngine.Random — unseeded and process-global, so the same hit resolved differently every
        // run. Set here rather than resolved because CharacterStats is created with AddComponent by
        // PlayerController and has no constructor to inject into; this is the one static in the RPG
        // path, and it is what makes RngSeedOverride actually govern damage.
        builder.RegisterBuildCallback(container => PFE.Systems.RPG.CharacterStats.CombatRng = container.Resolve<IRngService>());

    }
}
