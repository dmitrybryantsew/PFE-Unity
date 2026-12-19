using VContainer;
using VContainer.Unity;
using Cysharp.Threading.Tasks;
using UnityEngine;
using PFE.Systems.Map;
using PFE.Systems.Map.Serialization;
using PFE.Systems.Map.Streaming;
using PFE.Systems.Campaign;
using PFE.Data;
using PFE.Core.Profiling;
using System;
using System.Collections.Generic;

namespace PFE.Core
{
    /// <summary>
    /// GameManager - Orchestrates game state and map system.
    /// Integrates WorldBuilder, LandMap, and game initialization.
    /// This is separate from GameLoopManager which handles the low-level tick.
    /// </summary>
    public class GameManager :  IStartable
    {
        private readonly LandMap landMap;
        private readonly RoomGenerator roomGenerator;
        private readonly WorldBuilder worldBuilder;
        private readonly GameDatabase gameDatabase;
        private readonly PfeDebugSettings debugSettings;
        private readonly PFE.Systems.Combat.IProjectileFactory projectileFactory;
        private List<RoomTemplate> loadedRoomTemplates = new List<RoomTemplate>();

        // Game configuration
        private bool isInitialized = false;
        private int currentStage = 1;

        /// <summary>
        /// AS3 has no "prototype mode": <c>Land.newRandomLoc</c> requires <c>_loc8_.kol &gt; 0</c> at
        /// <c>Land.as:907</c> and decrements it after every draw (<c>:937</c>), so a room can be drawn
        /// at most <c>kol</c> times per land. Turning that off made every draw uniform over the whole
        /// eligible pool, forever — the same handful of rooms filling every cell of the grid.
        ///
        /// <para>It is safe to turn off because <c>RoomGenerator</c> now ports AS3's exhaustion
        /// fallback too (<c>Land.as:926-935</c>): when every eligible room has spent its <c>kol</c>,
        /// AS3 re-pools on <c>rnd</c> alone rather than leaving a cell empty.</para>
        /// </summary>
        private readonly bool prototypeMapGeneration = false;
        private bool skipWorldBuild = false;

        /// <summary>
        /// Which builder produced the boot map: <c>BuildRandomWorld</c> draws from every template,
        /// <c>BuildSpecificWorld</c> from one named collection. Reported to the save path so a file knows
        /// whether anything but the seed can rebuild its map. See
        /// <c>SaveManager.SetWorldContext</c>.
        /// </summary>
        private bool worldBuiltAtRandom;

        /// <summary>The run's generation root, handed to the save path beside the map.</summary>
        private readonly PFE.Core.Rng.IWorldSeed worldSeed;

        [Inject]
        public GameManager(
            LandMap landMap,
            RoomGenerator roomGenerator,
            WorldBuilder worldBuilder,
            GameDatabase gameDatabase,
            PfeDebugSettings debugSettings,
            PFE.Core.Rng.IWorldSeed worldSeed,
            PFE.Systems.Combat.IProjectileFactory projectileFactory = null)
        {
            this.landMap = landMap;
            this.roomGenerator = roomGenerator;
            this.worldBuilder = worldBuilder;
            this.gameDatabase = gameDatabase;
            this.debugSettings = debugSettings;
            this.worldSeed = worldSeed;
            this.projectileFactory = projectileFactory;
        }

        public async void Start()
        {
            // Closes the span opened by PfeProfiler.HookAfterSceneLoad. Whatever that region reports
            // as self time is the 485.8 ms hole run 17 found between AfterSceneLoad and this point
            // that no region was covering. Must stay the FIRST statement so it measures the gap and
            // not our own startup work.
            PfeProfiler.CloseSpan();

            if (debugSettings.LogGameManagerLifecycle)
                Debug.Log("[GameManager] Initializing game...");

            // Initialize database first
            using (PfeProfiler.Region("game.db.init", "boot: MEASURED 3493ms (2026-09-25) — the single largest boot item, bigger than all tile rendering. Eleven Resources.LoadAll<T> calls; split per type in BuiltInContentSource"))
            {
                gameDatabase.Initialize();
            }
            PfeProfiler.Mark("game.db.init.done");

            // The content-derived indexes were built lazily, and 3.5 seconds is a wide enough window
            // for a spawn path to have reached one of them first: a scene bootstrapped from the menu,
            // a remote body built on the first snapshot, a projectile spawned during the load. Any
            // such access built a table from a partly-filled registry and cached it, after which every
            // projected DefinitionId was 0 for the rest of the session — the client sent weapon key 0,
            // the host armed nothing, and every projectile definition resolved to null, all with a
            // healthy wire. The tables now reject an empty build on their own; this makes the rebuild
            // certain and immediate rather than up to one retry window late.
            PFE.Core.ContentInternContext.Invalidate();
            PFE.Sim.State.SimLootHashContext.Invalidate();
            PfeProfiler.Mark("game.db.derived.invalidate");

            // The loot pools are a one-time ~43 ms / 1.75 MiB build: Resources.Load of Loot/AllData,
            // a full XML parse, then LootPoolSet + LootItemCatalogXml. It used to happen on the FIRST
            // KILL or the first chest opened — inside the sim tick, mid-combat. Measured on the frame
            // a beast died: `DamageSystem max=42.635 ms` and `gc=1,740.6 KiB`, in every single run,
            // because nothing ever warmed it. Boot is the only place this cost is invisible, and it
            // is the same work either way.
            //
            // Deliberately NOT fatal. LootRuntime reports its own failure (a loud LogError plus
            // IsReady=false) and a run with no loot still plays; aborting boot here would hide the
            // reason. The lazy path inside TryEnsureLoaded stays for offline fixtures and for any
            // caller that reaches loot before this line.
            using (PfeProfiler.Region("game.loot.init",
                "boot: prewarm AllData loot pools and catalog so the first kill/chest does not hitch ~43ms / 1.7MB mid-combat"))
            {
                PFE.Systems.Loot.LootRuntime.TryEnsureLoaded(out _);
            }
            PfeProfiler.Mark("game.loot.init.done",
                $"ready={PFE.Systems.Loot.LootRuntime.IsReady}");

            // Same reasoning, combat side. The projectile template, the first pool (which
            // synchronously instantiates 20 GameObjects) and the `visualBullet` fallback load used to
            // happen on the FIRST SHOT — fired from inside an enemy's brain tick. Measured: a
            // 40.44 ms frame with UnitBrainDriveSystem max=24.956 ms. Null only in a container built
            // without EngineWiringInstaller; the factory's lazy paths still cover that.
            using (PfeProfiler.Region("game.projectiles.prewarm",
                "boot: build the projectile template, warm the default pool (20 instances) and resolve the visualBullet fallback so the first shot does not hitch ~25ms in a brain tick"))
            {
                projectileFactory?.Prewarm();
            }
            PfeProfiler.Mark("game.projectiles.prewarm.done");

            // AS3 Game.globalDif (Game.as:41) — the difficulty SETTING, seeded once from the new-game
            // choice before any land is built, because `Land.setLocDif` reads it per room
            // (Land.as:988-995). Seeding here rather than at the read site means the value is fixed for
            // the whole run and the readers stay pure reads.
            //
            // `Seed` (not `Change`) because a new game at Normal must still apply Normal's parameter
            // table — the oracle applies `setGlobalDif` unconditionally at Pers construction
            // (Pers.as:517-528), whereas `changeDif`'s no-change early return would skip it.
            GlobalDifficulty.Seed(GameBootData.PendingDifficultyIndex(GlobalDifficulty.Default));
            if (debugSettings.LogGameManagerLifecycle)
                Debug.Log($"[GameManager] globalDif = {GlobalDifficulty.Value} (0..4, Normal = 2).");

            // The six optional rules (MainMenu.as:822-830) are seeded at the same moment and for the
            // same reason: the first land build already reads them (the start land is chosen below,
            // the carry-weight table and the vendors are built from them), so a seed that ran later
            // would be a seed that arrived after the thing it decides. A load overwrites this in
            // `SaveManager.LoadGame` from the save's own bits.
            PFE.Systems.Campaign.RunRules.Seed(GameBootData.PendingRuleFlags());
            if (debugSettings.LogGameManagerLifecycle)
                Debug.Log($"[GameManager] runRules = " +
                          $"{(PFE.UI.MainMenu.NewGameRuleFlags)PFE.Systems.Campaign.RunRules.Value}.");

            // AS3 World.w.enemyAct (World.as:170) — a fresh `World` per run starts at 3, but a C# static
            // outlives the run, so a console freeze from the previous session would otherwise carry
            // over. Reset here, at the same point the other run-wide knobs are seeded.
            EnemyActivity.Reset();

            // Load room templates
            List<RoomTemplate> roomTemplates;
            using (PfeProfiler.Region("game.rooms.load", "boot: 556 templates, believed trivial"))
            {
                roomTemplates = LoadRoomTemplates();
            }
            loadedRoomTemplates = roomTemplates;
            PfeProfiler.Mark("game.rooms.load.done", $"count={roomTemplates?.Count ?? 0}");

            if (roomTemplates == null || roomTemplates.Count == 0)
            {
                Debug.LogError("[GameManager] No room templates loaded! Cannot build world.");
                PFE.UI.Loading.LoadingScreenController.ClearSceneLoadWait();
                return;
            }

            // Initialize systems.
            //
            // `excludeSpecialTypesInRandom: false` — AS3's only "may this room be drawn at random" test
            // is `Room.rnd` (Land.as:907: `param5 == null && _loc8_.rnd`), and that is what
            // `RoomTemplate.allowRandom` already is. The special-type list is AS3's `Room.nornd`
            // (Room.as:7) — the *input* to `rnd`, not a second gate on top of it, so filtering on it
            // again is a duplicate rule that only ever removes rooms.
            //
            // It stopped being harmless when `AS3ToUnityConverter.GetRoomType` started writing
            // `type: "pass"` for the 40 of 55 `rooms_plant` rooms whose AS3 `tip` is empty or absent
            // (AS3 leaves `Room.tip` empty for those and `rnd` stays true — `Room.as:44-74`). Every one
            // of them is then excluded as "special", collapsing the plant's pool from 16 to 3 at
            // landStage 0. Measured: 27 of 29 room collections had a pool of **0**.
            roomGenerator.ConfigureGenerationMode(
                usePrototypeMode: prototypeMapGeneration,
                excludeSpecialTypesInRandom: false);
            roomGenerator.Initialize(roomTemplates);
            worldBuilder.Initialize(landMap, roomGenerator, roomTemplates, debugSettings);
            PfeProfiler.Mark("game.generators.ready");

            // Build the world (skipped when a debug room override is active)
            //
            // A pending load names the land it was saved in, and restoring into the wrong land is not
            // a cosmetic problem: the save's room coordinates belong to that land's grid, so they land
            // on cells the boot world does not have. The saved land is therefore BUILT first and the
            // default world is only built when there is nothing to honour — see
            // TryBuildPendingSaveLandAsync for the rule and the citations.
            if (!skipWorldBuild)
            {
                bool builtSavedLand = await TryBuildPendingSaveLandAsync();
                if (!builtSavedLand)
                {
                    await BuildWorldAsync();
                }
            }
            else if (debugSettings.LogGameManagerLifecycle)
                Debug.Log("[GameManager] Skipping full world generation (room override active).");

            // Hand the freshly built map to SaveManager. P3 built the serialiser, the migration
            // chain and its tests; nothing had ever called SetLandMap, so SaveManager.currentLandMap
            // stayed null and every SaveGame() would have failed with "No LandMap available".
            // Touching SaveManager.Instance here also creates its host GameObject, which is not in
            // any scene — this is the one place that is guaranteed to run before a save is possible.
            SaveManager.Instance.SetLandMap(landMap);

            // The world-level facts the save file needs. Same seam and same reason as SetLandMap above:
            // this is the one place guaranteed to run before a save is possible, and the only place that
            // knows which builder produced the map and which seed the container chose.
            SaveManager.Instance.SetWorldContext(worldSeed, worldBuiltAtRandom);

            // The content registry, so a save can record which mods produced it
            // (ModSaveMetadata.FromCurrentState) and a load can say which of them are gone
            // (ValidateCompatibility). Same seam and same reason as the two calls above: this is the
            // one place guaranteed to run before a save or load is possible, and the only place that
            // has the registry. Handed in rather than resolved from a static so a headless harness
            // and a modded build can pass different registries through the same code.
            SaveManager.Instance.SetContentRegistry(gameDatabase.Registry);
            PfeProfiler.Mark("game.save.wired");

            // A boot with no pending load is a fresh world, and the camp vault is world furniture:
            // without this, a second new game in the same session inherits the previous run's box —
            // SaveManager survives the return-to-menu scene load, so scene teardown does not clear
            // it. A pending load does NOT reset here: its vault arrives with RestoreVault.
            if (!GameBootData.HasPendingLoad)
            {
                SaveManager.Instance.ResetVault();
            }

            isInitialized = true;
            PfeProfiler.Mark("game.world.ready");

            // The menu's other hand-off: `Continue` / `Load game` asked for a specific slot. This is
            // the only place that can honour it, because it is the only place that runs after the
            // world exists AND after SaveManager has been given the map.
            //
            // The order is not cosmetic. A load restores room coordinates and a player position, so it
            // needs a built LandMap and a wired SaveManager; running it before `BuildWorldAsync` would
            // write into an empty map that the build then overwrites, and the player would arrive at
            // the new game's start with the save's progress bolted on.
            //
            // Consumed rather than peeked: the boot happens once per scene load, and leaving the
            // request standing would reopen the same save on every later boot in this process.
            if (GameBootData.HasPendingLoad)
            {
                try
                {
                    string pendingSaveId = GameBootData.ConsumePendingLoad();

                    // The load restores the PLAYER as well as the map, and `RestorePlayerState` finds the
                    // player by type. `MapBridge` spawns it from its own `Start` — a plain MonoBehaviour
                    // Start, which races this IStartable Start with no defined order. Without this wait a
                    // menu load could restore the map and the campaign, find no player, silently skip the
                    // whole snapshot (`RestorePlayerState` returns on `player == null`), and drop the
                    // player at the spawn point wearing the save's quests and none of its health.
                    bool playerReady = await WaitForPlayerAsync();

                    bool loaded = SaveManager.Instance.LoadGame(pendingSaveId, landMap);

                    if (loaded && !playerReady)
                    {
                        // Map and campaign are in, the body is not. Named, because the symptom — a player
                        // at the spawn point with the right quests and the wrong health — reads as a
                        // save-corruption bug rather than an ordering one.
                        Debug.LogWarning("[GameManager] loaded the save before a player existed, so the " +
                                         "player snapshot was not applied. The map and campaign state did load.");
                    }

                    if (loaded)
                    {
                        Debug.Log($"[GameManager] Booted into save '{pendingSaveId}'.");
                    }
                    else
                    {
                        // Named, and loud: the player picked a save and got a fresh world instead. Silent
                        // fallback here is the failure that reads as "the save was deleted".
                        Debug.LogError($"[GameManager] the menu asked to load save '{pendingSaveId}', but " +
                                       "the load failed. The world was built fresh; the save is still on disk.");
                    }
                }
                finally
                {
                    PFE.UI.Loading.LoadingScreenController.NotifyPendingSaveLoadComplete();
                }
            }
            else
            {
                PFE.UI.Loading.LoadingScreenController.NotifyPendingSaveLoadComplete();
            }

            if (debugSettings.LogGameManagerLifecycle)
                Debug.Log($"[GameManager] Game initialized successfully!");
        }

        /// <summary>
        /// Wait, bounded, until a player body exists. Returns <c>false</c> if none appeared.
        ///
        /// <para><b>Bounded, not unbounded.</b> A headless or override boot can legitimately have no
        /// player at all, and an unbounded wait there would hang boot forever instead of finishing with
        /// a report. The frame cap is generous enough to cover a land build and short enough that a
        /// broken spawn does not look like a freeze.</para>
        /// </summary>
        private static async UniTask<bool> WaitForPlayerAsync(int maxFrames = 600)
        {
            for (int i = 0; i < maxFrames; i++)
            {
                if (UnityEngine.Object.FindFirstObjectByType<PFE.Entities.Player.PlayerController>() != null)
                {
                    return true;
                }

                await UniTask.Yield();
            }

            return false;
        }

        /// <summary>
        /// Builds the land a pending load was saved in, instead of the default boot world.
        ///
        /// <para><b>Why this exists.</b> Before it, every boot built the same default world
        /// (<c>BuildRandomWorld(currentStage)</c>, a synthetic land id) and a load from the main menu
        /// then restored the save's rooms into it. The restore did not fail — it produced a land whose
        /// grid bounds came from the save but whose land id, backdrop, config and difficulty came from
        /// the default world, and <c>SaveManager.WarnOnCrossLandLoad</c> said so in the log while
        /// nothing acted on it.</para>
        ///
        /// <para><b>The three inputs that decide the map.</b> A procedural land's layout is
        /// <c>WorldRng.ForLand(seed, landId, stage)</c> — <c>WorldBuilder.BuildLand</c>'s own words —
        /// so rebuilding at the wrong stage produces a different map, not the same one. The stage and
        /// the <c>visited</c> flag therefore come from the save header
        /// (<see cref="SaveMetadata.landStage"/>, <see cref="SaveMetadata.landVisited"/>), and the run
        /// difficulty from the saved player level, exactly as a live land entry would.</para>
        ///
        /// <para><b>Returns false for every reason it cannot act</b>, and each reason is logged. False
        /// is not an error: a save with no campaign land, a world with no campaign, an unknown land id
        /// or an empty template collection all mean the default world is the only thing that can be
        /// built, and boot must still finish.</para>
        /// </summary>
        private async UniTask<bool> TryBuildPendingSaveLandAsync()
        {
            if (!GameBootData.HasPendingLoad) return false;

            string saveId = GameBootData.PeekPendingLoadSaveId();
            if (string.IsNullOrEmpty(saveId)) return false;

            SaveMetadata metadata = WorldDeserializer.GetSaveMetadata(saveId);
            if (metadata == null)
            {
                Debug.LogWarning($"[GameManager] the pending load names save '{saveId}', but its header " +
                                 "could not be read, so the default world is being built. The load will " +
                                 "then fail and say so.");
                return false;
            }

            BootLandPlan plan = BootLoadLandRules.Resolve(metadata);
            if (!plan.UseSavedLand)
            {
                // A pre-campaign save: it records no land, so there is nothing to build.
                return false;
            }

            CampaignManager campaign = CampaignManager.Current;
            if (campaign == null)
            {
                Debug.LogWarning($"[GameManager] save '{saveId}' was made in land '{plan.LandId}', but no " +
                                 "CampaignManager exists to resolve it. Building the default world; the " +
                                 "load will restore into it.");
                return false;
            }

            var session = new LandSessionService();
            string collectionName = session.ResolveCollectionName(plan.LandId);
            List<RoomTemplate> templates = GetTemplatesForCollection(collectionName);
            if (templates == null || templates.Count == 0)
            {
                Debug.LogWarning($"[GameManager] save '{saveId}' was made in land '{plan.LandId}' " +
                                 $"(collection '{collectionName}'), which has no room templates. Building " +
                                 "the default world instead; the load will restore into it.");
                return false;
            }

            // The same decision a live land entry makes, so the rebuilt land's difficulty and entry
            // cell are the ones the save was made under rather than a level-1 assumption.
            LandEntryPlan entry = session.BuildEntryPlan(
                plan.LandId, templates, campaign, plan.PlayerLevel, targetPosition: null);

            bool success;
            using (PfeProfiler.Region("game.boot.buildSavedLand",
                "boot: build the land a pending load was saved in, before restoring into it"))
            {
                if (entry.Land != null && entry.Land.isProcedural)
                {
                    success = worldBuilder.BuildLand(
                        entry.Land, templates, plan.LandStage, plan.Visited,
                        forceRegenerate: false,
                        mbaseVisited: campaign.GetTrigger("mbase_visited").IsGreaterThanZero(),
                        runDifficulty: entry.RunDifficulty);
                }
                else
                {
                    // Authored land (or one the catalogue does not know): its rooms carry their own
                    // coordinates, so the entry cell is the land's declared one.
                    success = worldBuilder.BuildSpecificWorld(
                        templates, entry.StartPos, worldBuilder.EnterLand(entry.Land, entry.RunDifficulty));
                }
            }

            if (!success)
            {
                Debug.LogError($"[GameManager] failed to build land '{plan.LandId}' for save '{saveId}'. " +
                               "Building the default world; the load will restore into it and the land " +
                               "will not match the save.");
                return false;
            }

            // Deterministic from the seed and the land id, not drawn from every template — which is
            // what SetWorldContext records so a later save knows whether anything but the seed can
            // rebuild its map.
            worldBuiltAtRandom = false;

            Debug.Log($"[GameManager] built saved land '{plan.LandId}' for the pending load " +
                      $"({plan}) — the save is restored into it.");

            // The build path is synchronous apart from this yield, kept for the same reason
            // BuildWorldAsync yields: a loading screen needs a frame between the build and the load.
            await UniTask.Yield();
            return true;
        }

        /// <summary>
        /// Load room templates from the content pipeline (GameDatabase → ContentRegistry).
        /// All room templates come through the mod-aware content source system.
        /// </summary>
        private List<RoomTemplate> LoadRoomTemplates()
        {
            var templates = new List<RoomTemplate>(gameDatabase.GetAllRoomTemplates());

            if (templates.Count == 0)
            {
                Debug.LogError("[GameManager] CRITICAL: No room templates found! " +
                    "Content pipeline returned zero templates. " +
                    "Ensure RoomTemplate ScriptableObjects exist in a Resources folder.");
                return templates;
            }

            if (debugSettings.LogRoomTemplateLoadSummary)
            {
                Debug.Log($"[GameManager] Loaded {templates.Count} room templates from content pipeline");
            }

            if (debugSettings.LogLoadedRoomTemplateList)
            {
                foreach (var template in templates)
                {
                    if (template != null)
                    {
                        Debug.Log($"[GameManager] Room template: {template.name} (ID: {template.id})");
                    }
                }
            }

            if (debugSettings.LogMapIntegrityDiagnostics)
            {
                var rawResourceTemplates = Resources.LoadAll<RoomTemplate>("Rooms");
                MapIntegrityDiagnostics.LogTemplateRegistryIntegrity(templates, rawResourceTemplates, debugSettings);
            }

            return templates;
        }

        /// <summary>
        /// Build world asynchronously.
        /// </summary>
        private async UniTask BuildWorldAsync()
        {
            if (debugSettings.LogGameManagerLifecycle)
                Debug.Log("[GameManager] Building world...");

            string specificCollection = debugSettings.DebugSpecificRoomCollection;
            bool success;

            if (!string.IsNullOrWhiteSpace(specificCollection))
            {
                var specificTemplates = loadedRoomTemplates.FindAll(template =>
                    template != null &&
                    string.Equals(template.sourceCollectionId, specificCollection, StringComparison.OrdinalIgnoreCase));

                if (debugSettings.LogMapIntegrityDiagnostics)
                {
                    Debug.Log(
                        $"[GameManager] BuildWorldAsync is using BuildSpecificWorld for collection '{specificCollection}' " +
                        $"({specificTemplates.Count} templates).");
                }

                worldBuiltAtRandom = false;
                success = worldBuilder.BuildSpecificWorld(specificTemplates);
            }
            else
            {
                if (debugSettings.LogMapIntegrityDiagnostics)
                {
                    Debug.Log("[GameManager] BuildWorldAsync is using BuildRandomWorld(currentStage).");
                }

                worldBuiltAtRandom = true;
                success = worldBuilder.BuildRandomWorld(currentStage);
            }

            if (!success)
            {
                Debug.LogError("[GameManager] Failed to build world!");
                return;
            }

            // Simulate async loading (for future use with loading screens)
            await UniTask.Delay(100);

            if (debugSettings.LogGameManagerLifecycle)
                Debug.Log($"[GameManager] World built with {landMap.GetRoomCount()} rooms");
        }

        /// <summary>
        /// Start new game at specific stage.
        /// </summary>
        public void NewGame(int stage = 1)
        {
            if (isInitialized)
            {
                Debug.LogWarning("[GameManager] Game already initialized. Use RestartGame() to start over.");
                return;
            }

            currentStage = stage;
            if (debugSettings.LogGameManagerLifecycle)
                Debug.Log($"[GameManager] Starting new game at stage {stage}");
        }

        /// <summary>
        /// Restart the game.
        /// </summary>
        public void RestartGame()
        {
            if (debugSettings.LogGameManagerLifecycle)
                Debug.Log("[GameManager] Restarting game...");

            // Clear existing world
            landMap.Clear();
            roomGenerator.ResetUsageCounts();

            // Rebuild
            BuildWorldAsync().Forget();

            if (debugSettings.LogGameManagerLifecycle)
                Debug.Log("[GameManager] Game restarted");
        }

        /// <summary>
        /// Go to next stage.
        /// </summary>
        public void NextStage()
        {
            currentStage++;
            if (debugSettings.LogGameManagerLifecycle)
                Debug.Log($"[GameManager] Advancing to stage {currentStage}");

            // Clear and rebuild
            landMap.Clear();
            roomGenerator.ResetUsageCounts();

            BuildWorldAsync().Forget();
        }

        /// <summary>
        /// Load specific level.
        /// </summary>
        public void LoadLevel(string levelId)
        {
            if (debugSettings.LogGameManagerLifecycle)
                Debug.Log($"[GameManager] Loading level: {levelId}");

            // TODO: Implement specific level loading
            // This would load pre-defined room layouts instead of procedural generation
        }

        /// <summary>
        /// Save game state to the quick-save slot.
        ///
        /// <para>Two mechanisms, and both are needed. <c>landMap.SaveState()</c> snapshots each
        /// <c>RoomInstance</c>'s own state; <c>SaveManager.QuickSave()</c> then serialises the whole
        /// <c>LandMap</c> (rooms, doors, fog, player) to disk through P3's
        /// <c>WorldSerializer</c> + migration chain. Dropping the first would save whatever the rooms
        /// last snapshotted rather than what they look like now.</para>
        /// </summary>
        public bool SaveGame()
        {
            if (debugSettings.LogGameManagerLifecycle)
                Debug.Log("[GameManager] Saving game...");

            landMap.SaveState();

            bool saved = SaveManager.Instance.QuickSave(landMap);

            if (debugSettings.LogGameManagerLifecycle)
                Debug.Log(saved ? "[GameManager] Game saved" : "[GameManager] Game save FAILED");

            return saved;
        }

        /// <summary>
        /// Load game state from the quick-save slot.
        /// </summary>
        public bool LoadGame()
        {
            if (debugSettings.LogGameManagerLifecycle)
                Debug.Log("[GameManager] Loading game...");

            // Everything the load needs — the map restore, the player snapshot, the room re-render
            // (`LoadState` then `ApplyRestoredRoom`) — happens inside SaveManager.LoadGame now.
            //
            // It used to be split: QuickLoad restored the map and this method re-rendered the room
            // afterwards. That made the re-render reachable only from in-game loads, because a load
            // started from the main menu boots the scene and calls SaveManager.LoadGame directly,
            // never passing through here. The refresh moved into the funnel so no caller can miss it;
            // doing it again here would only re-activate a room that is already active.
            bool loaded = SaveManager.Instance.QuickLoad(landMap);

            if (debugSettings.LogGameManagerLifecycle)
                Debug.Log(loaded ? "[GameManager] Game loaded" : "[GameManager] Game load FAILED (no quick save?)");

            return loaded;
        }

        /// <summary>
        /// Get current land map (for other systems to access).
        /// </summary>
        public LandMap GetLandMap()
        {
            return landMap;
        }

        public WorldBuilder GetWorldBuilder()
        {
            return worldBuilder;
        }

        public RoomGenerator GetRoomGenerator()
        {
            return roomGenerator;
        }

        public IReadOnlyList<RoomTemplate> GetLoadedRoomTemplates()
        {
            return loadedRoomTemplates;
        }

        public List<RoomTemplate> GetTemplatesForCollection(string collectionId)
        {
            if (string.IsNullOrWhiteSpace(collectionId))
                return new List<RoomTemplate>();

            var templates = loadedRoomTemplates.FindAll(t =>
                t != null && string.Equals(t.sourceCollectionId, collectionId, StringComparison.OrdinalIgnoreCase));

            if (templates.Count == 0)
            {
                // Try reloading if newly imported or not yet cached
                ReloadRoomTemplates();
                templates = loadedRoomTemplates.FindAll(t =>
                    t != null && string.Equals(t.sourceCollectionId, collectionId, StringComparison.OrdinalIgnoreCase));
            }

            return templates;
        }

        public void ReloadRoomTemplates()
        {
            loadedRoomTemplates = LoadRoomTemplates();
        }

        /// <summary>
        /// Get current room.
        /// </summary>
        public RoomInstance GetCurrentRoom()
        {
            return landMap.currentRoom;
        }

        /// <summary>
        /// Check if game is initialized.
        /// </summary>
        /// <summary>
        /// Called by MapBridge during injection (before Start) when a debug room override
        /// is active, so full world generation is skipped.
        /// </summary>
        public void SetSkipWorldBuild(bool skip)
        {
            skipWorldBuild = skip;
        }

        public bool IsInitialized()
        {
            return isInitialized;
        }
    }
}
