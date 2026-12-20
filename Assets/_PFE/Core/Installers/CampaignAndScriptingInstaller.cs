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
/// Combat dispatch, campaign progression, world transitions and the map-script interpreter. These sit
/// together because they are one slice of the boot order: a script command resolves the campaign, and
/// the campaign publishes the land transition that builds the next map.
///
/// <para>One slice of <see cref="GameLifetimeScope.Configure"/>'s body, moved verbatim: the
/// registration order across the six installers is the boot order and is the contract.</para>
/// </summary>
internal static class CampaignAndScriptingInstaller
{
    public static void Install(IContainerBuilder builder, GameLifetimeScope owner)
    {
        // === Combat Systems ===
        builder.Register<ICombatCalculator, CombatCalculator>(Lifetime.Singleton);
        builder.Register<IDamageCalculator, DamageCalculator>(Lifetime.Singleton);
        builder.Register<ICriticalHitSystem, CriticalHitSystem>(Lifetime.Singleton);
        builder.Register<IDurabilitySystem, DurabilitySystem>(Lifetime.Singleton);

        // Single point of damage resolution. RegisterEntryPoint (not Register) so IStartable actually
        // runs — DamageSystem.Start puts itself on SimLoop at SimTickOrder.Damage. AsSelf for the same
        // reason as SimLoop above: RegisterEntryPoint supplies IStartable/ITickable as the service
        // types, so the impl-type binding is never added (see the note above SimLoop), and without it
        // the four sources could not [Inject] the concrete type.
        builder.RegisterEntryPoint<DamageSystem>().AsSelf();

        // === Campaign Progression & World Transitions ===
        // CampaignManager's constructor takes a CampaignCatalog, and VContainer resolves EVERY
        // constructor parameter: ResolveOrParameter never consults ParameterInfo.HasDefaultValue, so the
        // `= null` default on that parameter is not optional to the container — the same trap the note
        // above DamageSystem records. Leaving it unregistered does not fail just this one service.
        // EntryPointDispatcher.Dispatch resolves the whole IInitializable collection eagerly, so the
        // throw is raised before the per-item try/catch and escapes Build()/Awake(): NO entry point
        // starts at all. SimLoop and GameManager are registered after this line, so the observed
        // symptom was no sim clock (tickables=0, tick=-1) and no map (props=<no room>).
        var campaignCatalog = Resources.Load<CampaignCatalog>("CampaignCatalog");
        if (campaignCatalog != null)
        {
            builder.RegisterInstance(campaignCatalog);
        }
        else
        {
            builder.RegisterInstance(ScriptableObject.CreateInstance<CampaignCatalog>());
            Debug.LogWarning("[GameLifetimeScope] CampaignCatalog asset is missing from Resources. Created an empty runtime catalog.");
        }
        // The bus is a plain singleton, not an entry point: it holds no per-frame work, only the
        // dispatch-depth guard, and constructing it eagerly keeps "the guard exists" independent of
        // whether a subscriber ever registers.
        //
        // The `Action<string> report` parameter is NOT optional just because it has a `= null` default:
        // VContainer resolves EVERY constructor parameter and never consults a default
        // (`ReflectionInjector.CreateInstance` -> `ResolveOrParameter` -> `Resolve`, which throws
        // `No such registration of type: System.Action`1[System.String]`). The four `IPublisher<>`
        // parameters above resolve because their brokers are registered; this one has no registration to
        // find, so without the line below the throw escapes `ContainerBuilder.Build()` inside
        // `EntryPointDispatcher.Dispatch()` and **no entry point starts at all** — which reads as
        // "CampaignManager was never created", not as "the bus is missing its reporter".
        builder.Register<CampaignEventBus>(Lifetime.Singleton)
            .WithParameter<Action<string>>(_ => null);

        // The quest payout. `IQuestRewardHost` used to be a null factory here, which made every
        // completed quest log "owes N xp, but no IQuestRewardHost is wired, so the payout was dropped" —
        // 19 quests carry @xp, 3 carry @sp, 40 carry @rep and 77 `<reward>` rows exist in the shipped
        // data, so a whole progression axis was reading as "these quests pay nothing".
        //
        // Both lookups are `Func<>`s and not values, for the reason the ScriptPlayerHost block above
        // gives: CharacterStats/PlayerInventory are components on a scene object that a respawn, a room
        // rebuild or a scene reload replaces. Resolving once would leave quests paying a destroyed
        // object, which throws nothing and changes nothing. The lookup body resolves the player
        // through the slot context (SinglePlayerSlotContext.Current) — the F-09 seam that replaced
        // the lazy FindFirstObjectByType the rest of the Sim-facing codebase used to make.
        //
        // `IQuestScriptHost` stays a null factory, and that is now a measured answer rather than an
        // assumption: `endscr` occurs ZERO times across every `<quest>` in GameData.as, so the seam has
        // no quest-side caller to serve. CampaignManager already reports by name when an `endscr` does
        // not run, so a future authored one cannot go silent.
        builder.Register<IQuestFeedbackHost>(_ => new QuestFeedbackHost(
                PFE.UI.Common.PfeTextTableProvider.Shared), Lifetime.Singleton);
        builder.Register<IQuestDialogueHost>(_ => new ScriptQuestDialogueHost(), Lifetime.Singleton);

        builder.Register<QuestRewardHost>(Lifetime.Singleton)
            .As<IQuestRewardHost>()
            .WithParameter<Func<PFE.Systems.RPG.CharacterStats>>(_ => () =>
            {
                PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
                return player != null ? player.CharacterStats : null;
            })
            .WithParameter<Func<PFE.Systems.Inventory.PlayerInventory>>(_ => () =>
            {
                PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
                return player != null ? player.GetComponent<PFE.Systems.Inventory.PlayerInventory>() : null;
            })
            .WithParameter<Action<string>>(_ => null)
            .WithParameter<IQuestFeedbackHost>(resolver =>
                resolver.TryResolve<IQuestFeedbackHost>(out IQuestFeedbackHost feedback) ? feedback : null)
            .WithParameter<PFE.UI.PipBuck.PipTextTable>(resolver =>
                PFE.UI.Common.PfeTextTableProvider.Shared);

        // The vendor stocking seam — AS3's `LootGen.getRandom` + `Item` table lookup, both reached
        // through the port's existing loot roller and item catalog rather than reimplemented.
        //
        // Registered with an explicit factory, NOT `Register<IVendorItemSource, LootVendorItemSource>`:
        // that class has two constructors (`()` and `(Func<LootContext>)`), and VContainer picks by
        // "most resolvable parameters", so a stray `Func<LootContext>` registration elsewhere would
        // silently switch which one the container builds. Naming the constructor here removes the
        // question.
        //
        // This is the registration whose absence made every trader report "the campaign has no such
        // vendor": `CampaignManager.InitializeVendors` needs an item source and an RNG, had neither
        // injected, and was never called, so `CampaignManager.Vendors` stayed empty while the
        // catalogue's 13 vendor assets sat there correctly referenced.
        builder.Register<IVendorItemSource>(_ => new LootVendorItemSource(), Lifetime.Singleton);

        builder.RegisterEntryPoint<CampaignManager>()
            .As<ICampaignManager>()
            .AsSelf()
            .WithParameter<IQuestRewardHost>(resolver =>
                resolver.TryResolve<IQuestRewardHost>(out IQuestRewardHost rewards) ? rewards : null)
            .WithParameter<IQuestScriptHost>(_ => null)
            .WithParameter<IQuestDialogueHost>(resolver =>
                resolver.TryResolve<IQuestDialogueHost>(out IQuestDialogueHost dialogue) ? dialogue : null)
            .WithParameter<IQuestFeedbackHost>(resolver =>
                resolver.TryResolve<IQuestFeedbackHost>(out IQuestFeedbackHost feedback) ? feedback : null);

        // The vendor restock inputs — AS3 `Pers.limitBuys` (`Pers.as:317`, default 1) and
        // `Pers.barterLvl` (`Pers.as:315`, default 0), read by `Game.refillVendors` (`Game.as:508-525`)
        // through `Vendor.refill` (`Vendor.as:300-312`).
        //
        // Both were declared as `Func<>` properties on CampaignManager and assigned **nowhere**, so
        // every refill used the field defaults and a perk that raised `barterLvl` changed nothing about
        // what a shop restocked. That is the same shape as the missing `InitializeVendors` caller two
        // blocks above: the consumer was written, the producer was not — and unlike a missing
        // registration, a missing `Func` assignment throws nothing and logs nothing.
        //
        // Lazy lookups, not values, for the reason the `IQuestRewardHost` block above gives: the player
        // is assembled in `PlayerController.Awake`, which Unity does not order against this build
        // callback. Resolving once would leave the vendors restocking against a destroyed object.
        //
        // Resolving an entry point inside a build callback is already the pattern here — the SimLoop
        // gate above does exactly this, and `RegisterEntryPoint` supplies `AsSelf` for the concrete
        // type only when asked, which the registration above does.
        builder.RegisterBuildCallback(container =>
        {
            CampaignManager campaign = container.Resolve<CampaignManager>();

            campaign.VendorLimitBuysProvider = () =>
            {
                PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
                return player != null && player.CharacterStats != null
                    ? player.CharacterStats.limitBuys
                    : 1f;
            };

            campaign.VendorBarterLevelProvider = () =>
            {
                PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
                return player != null && player.CharacterStats != null
                    ? player.CharacterStats.barterLvl
                    : 0;
            };

            // AS3 `UnitNPC` hands its constructor's `ndif` — the room's `locDifLevel` — to a generated
            // vendor's `setRndBuys` (UnitNPC.as:95, Vendor.as:103). The live room carries that number on
            // `difficulty.enemyLevel`.
            campaign.VendorLevelProvider = _ =>
            {
                PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
                PFE.Systems.Map.RoomInstance room = player != null ? player.CurrentRoom : null;
                return room != null && room.difficulty != null
                    ? (int)room.difficulty.enemyLevel
                    : 1;
            };

            // AS3 CheckPoint.activate() (:191-201): heal(pers.manaCPres, 6) THEN expa(loc.unXp * 3).
            // A lazy lookup, like the two vendors above — the player is rebuilt on respawn and on
            // room change, so resolving CharacterStats once would pay a destroyed object. The
            // CampaignManager owns WHEN and HOW MUCH (CheckpointRules); this owns WHO receives it.
            campaign.CheckpointRestoreBonusApplier = bonus =>
            {
                PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
                PFE.Systems.RPG.CharacterStats stats = player != null ? player.CharacterStats : null;
                if (stats == null)
                {
                    Debug.LogWarning($"[CheckpointBonus] a fresh checkpoint owes {bonus.xp} xp and " +
                                     $"{bonus.manaHeal} mana, but no player CharacterStats is reachable; " +
                                     "the payout was dropped.");
                    return;
                }

                // organType 6 is mana — the port of Pers.heal(amount, 6). AddXp's default world
                // coords are -inf, which is AS3 expa's own default: the "+Nxp" text spawns ON the
                // player (Pers.as:961-984), not at an invented world point.
                stats.HealOrgan(bonus.manaHeal, PFE.Sim.Campaign.CheckpointRules.ManaOrganIndex);
                stats.AddXp(bonus.xp);
            };
        });

        // === Map-script interpreter (CampaignControl C2) ===
        //
        // Four registrations, and every one of them needs an explicit parameter for the same reason:
        // VContainer resolves EVERY constructor parameter and never consults a `= null` default. So a
        // class written to tolerate a missing collaborator — which these are, deliberately, because the
        // offline fixtures construct them with a bare `new` — still throws on the container path unless
        // the parameter is supplied. The CampaignCatalog block above documents the same trap.
        //
        // The probe is a singleton because its two latches ARE the seam: the per-frame half writes them
        // (ScriptSystem.Tick) and the per-tick half reads them (ScriptRunner.Step). Two instances would
        // be a cutscene that never advances, with nothing red anywhere.
        builder.Register<ScriptInputProbe>(Lifetime.Singleton)
            .WithParameter<InputReader>(resolver =>
                resolver.TryResolve<InputReader>(out InputReader reader) ? reader : null)
            // `readMouse` is a `bool` with a `= true` default, and VContainer resolves value-type
            // parameters exactly like reference ones — it does not fall back to the default. Left out,
            // this registration throws on `bool` after the InputReader line above has already succeeded,
            // which is a confusing place to fail. `true` is the shipping value: AS3 reads the right
            // mouse button for `keyPressed2` (Ctr.as:582-588), and only the offline fixtures pass false.
            .WithParameter<bool>(true);

        // The presentation host is the only writer of `mess`/`dial`/`dialog`/`inform`/`control`/`gui`/
        // `black`/`dblack`/`landlevel`. The text table is loaded lazily from Resources, so a scene with
        // no localisation still constructs — it resolves no text and reports each missing id once.
        //
        // Registered as its own type, not as the interface: the interpreter must hold the RELAY (below),
        // while the client's replayer must hold this one directly so a replayed line cannot be
        // re-broadcast. Two consumers, two different objects, one implementation.
        builder.Register<ScriptPresentationHost>(Lifetime.Singleton)
            .WithParameter<PipTextTable>(_ => PFE.UI.Common.PfeTextTableProvider.Shared)
            .WithParameter<Action<string>>(_ => null)
            // `music` / `music_rep` play through the scene's MusicService. Resolved lazily because
            // the installer runs before the scene's AudioManager is registered in some fixtures.
            .WithParameter<PFE.Systems.Audio.IMusicService>(resolver =>
                resolver.TryResolve<PFE.Systems.Audio.IMusicService>(out var music) ? music : null)
            // `landlevel`'s two numbers — AS3 `game.lands[val].dif` and `pers.level`
            // (Script.as:288-292). A factory for the same reason `stats` below is one: the land comes
            // from the campaign and the level from a scene MonoBehaviour, and neither may exist when
            // the container is built. Returning `null` for an unknown land is the oracle's own
            // `Boolean(lands[val])` guard, not a fallback — the panel then shows the name only.
            .WithParameter<Func<string, LandLevelFacts?>>(resolver => landId =>
            {
                // Thread E: resolved from the container rather than read off the static — the
                // factory's own resolver is in hand, so no ambient lookup is needed.
                PFE.Systems.Campaign.CampaignManager campaign =
                    resolver.Resolve<PFE.Systems.Campaign.CampaignManager>();
                PFE.Data.Definitions.Campaign.LandDefinition land =
                    campaign != null && campaign.Catalog != null
                        ? campaign.Catalog.GetLand(landId)
                        : null;

                if (land == null) return (LandLevelFacts?)null;

                PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
                int playerLevel = player != null && player.CharacterStats != null
                    ? player.CharacterStats.Level
                    : 1;

                return new LandLevelFacts(land.baseDifficulty, playerLevel);
            });

        // The interpreter's view of "something is shown": apply locally, then — if this process owns the
        // campaign and a peer is connected — put it on the wire as a `ScriptPresentation`. See the relay's
        // remarks for why this is a decorator rather than a call inside `ScriptRunner`: the presentation
        // host is already the single funnel for all fourteen verbs, so wrapping it means a verb added
        // later replicates without touching the interpreter.
        //
        // **`IScriptPresentationHost` means THE RELAY in this container** (that is what the view-layer
        // consumers — `ScriptSystem`, `GameOverOverlay` — must receive, or their verbs never reach a
        // peer). The plain host stays registered as its own type only, for the client's replayer.
        //
        // **Why the interface is registered through a Func and not `.As<IScriptPresentationHost>()`.**
        // VContainer's build-time circular check walks CONSTRUCTOR PARAMETER TYPES through the registry
        // and never consults `WithParameter` overrides (TypeAnalyzer.CheckCircularDependencyRecursive,
        // `registry.TryGet(x.ParameterType, ...)` — VContainer 1.x, Runtime/Internal/TypeAnalyzer.cs).
        // The relay's own ctor takes an `IScriptPresentationHost`, so mapping the interface to the relay
        // is a self-edge in that static graph: the container refused to build with
        // "Circular dependency detected! [1] ScriptPresentationRelay..ctor(inner) --> ScriptPresentationRelay"
        // even though runtime resolution was already correct (the override below hands the ctor the
        // plain host). A Func registration has no injectable constructor, so the walk stops there — and
        // the checker exempts a `FuncInstanceProvider` explicitly anyway (same file, a few lines above
        // the TryGet). The lazy hop it inserts is the literal truth: the interface resolves to the
        // relay, and the relay's ctor gets the plain host.
        //
        // Dropping `.As<>` is also required by that Func, which resolves the relay by its CONCRETE
        // type: a registration that carries interface mappings marks its own implementation type with a
        // NULL registry entry (Registry.Build), so `Resolve<ScriptPresentationRelay>()` answers "not
        // registered" for as long as `.As<IScriptPresentationHost>()` is in place.
        builder.Register<ScriptPresentationRelay>(Lifetime.Singleton)
            .WithParameter<IScriptPresentationHost>(
                resolver => resolver.Resolve<ScriptPresentationHost>());

        builder.Register<IScriptPresentationHost>(
            resolver => resolver.Resolve<ScriptPresentationRelay>(), Lifetime.Singleton);

        // The player-facing half (`perk`, `xp`, `item`, `armor`, `effect`, `weapon`). `stats` is a
        // factory and not a value: CharacterStats is a scene MonoBehaviour that may not exist yet when
        // the container is built, and the vocabulary that touches it is rare enough that resolving it
        // per call is cheaper than making the container depend on scene load order.
        //
        // **It was a null factory, and that silently disabled every perk grant in the game.** The
        // comment above describes the intent; the line below passed `_ => null`, so
        // `ScriptPlayerHost._stats` was null and `AddPerk` took its "no CharacterStats is reachable"
        // branch — reported once as a LogWarning and then dropped. The visible consequence was the
        // begin land's double jump: `beginLevit` runs `<s act="perk" val="levitation"/>`
        // (GameData.as:1225), the only grant of `isDJ` in the whole game, and the player got the
        // dialogue line, the `perkLevit` toast, and no perk. `AddPerk` itself was correct — it was
        // simply never reached. Same shape as the `IQuestRewardHost` null factory fixed above, and the
        // reason the lookup below is written out rather than left as `_ => null`.
        builder.Register<ScriptPlayerHost>(Lifetime.Singleton)
            .As<IScriptPlayerHost>()
            .WithParameter<Func<PFE.Systems.RPG.CharacterStats>>(_ => () =>
            {
                PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
                return player != null ? player.CharacterStats : null;
            })
            .WithParameter<Action<string>>(_ => null)
            // The other four player commands (`take`, `armor`, `eff`/`remeff`, `weapch`) need
            // components rather than stats. Same lazy shape and the same reason: the player is assembled
            // in `PlayerController.Awake`, which Unity does not order against this build callback, and a
            // respawn replaces the whole object. Holding the first one found would hand a cutscene a
            // destroyed inventory — the exact defect the `stats` factory above was fixed for.
            .WithParameter<Func<PFE.Entities.Units.UnitStats>>(_ => () =>
            {
                PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
                return player != null ? player.Stats : null;
            })
            .WithParameter<Func<PFE.Systems.Inventory.PlayerInventory>>(_ => () =>
            {
                PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
                return player != null ? player.GetComponent<PFE.Systems.Inventory.PlayerInventory>() : null;
            })
            .WithParameter<Func<PFE.Systems.Weapons.PlayerWeaponLoadout>>(_ => () =>
            {
                PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
                return player != null
                    ? player.GetComponent<PFE.Systems.Weapons.PlayerWeaponLoadout>()
                    : null;
            })
            // `armor` is the one command that must turn an id into a definition before it can act
            // (`Script.as:317-320` -> `gg.changeArmor(val, true)`, which indexes `invent.armors[val]`).
            // Resolved lazily through the container for the same ordering reason, and tolerant of a
            // missing database so the offline fixtures can construct this type with a bare `new`.
            .WithParameter<Func<PFE.Data.GameDatabase>>(resolver => () =>
                resolver.TryResolve<PFE.Data.GameDatabase>(out PFE.Data.GameDatabase database)
                    ? database
                    : null)
            // `alicorn` — `gg.alicornOn()/alicornOff()` (`Script.as:510-519`). The component is created
            // in `PlayerController.Awake` (the player is assembled there, and `Construct` is not
            // ordered against it), so this is the same lazy lookup as the four above.
            .WithParameter<Func<IAlicornArmorHost>>(_ => () =>
            {
                PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
                return player != null
                    ? player.GetComponent<PFE.Entities.Player.PlayerAlicornArmor>()
                    : null;
            });

        // The clock and the registry. AsSelf() is REQUIRED, not decoration: SimTickRegistrar reads the
        // IAutoRegisteredSimTickable marker to put it on SimLoop, and the AddComponent-built consumers
        // reach the system through RoomVisualController's pushed resolver — which hands it to the
        // AreaTriggerSystem it constructs and registers each room's @targ host with it directly
        // (thread E), falling back to the ScriptSystem.Current static only on the containerless path.
        // As<IAutoRegisteredSimTickable> is what makes "the interpreter advances at 30 Hz" a
        // declaration instead of a line someone must remember.
        builder.RegisterEntryPoint<ScriptSystem>()
            .AsSelf()
            .As<IAutoRegisteredSimTickable>()
            .WithParameter<Action<string>>(_ => null);

        // The consumer for `control off` / `control on`. A separate component rather than a twelfth
        // parameter on PlayerController.Construct, which is called directly by the offline fixtures —
        // and it resolves the player lazily, so a respawn that replaces the controller is picked up and
        // the held lock value is re-applied to the new one.
        builder.RegisterComponentOnNewGameObject<PlayerScriptControlLock>(Lifetime.Singleton, "ScriptControl");

        // Same laziness trap as HudBootstrapper and PipBuckBootstrapper above: nothing injects this, so
        // without an explicit resolve no GameObject is created and the lock has no subscriber — which
        // reads as "the player can walk around during the opening cutscene".
        builder.RegisterBuildCallback(container => container.Resolve<PlayerScriptControlLock>());

    }
}
