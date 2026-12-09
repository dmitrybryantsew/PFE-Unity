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
            if (!skipWorldBuild)
                await BuildWorldAsync();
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
            PfeProfiler.Mark("game.save.wired");

            isInitialized = true;
            PfeProfiler.Mark("game.world.ready");
            if (debugSettings.LogGameManagerLifecycle)
                Debug.Log($"[GameManager] Game initialized successfully!");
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

            // QuickLoad restores the map from disk itself, so the in-memory SaveState()/LoadState()
            // snapshot round-trip that used to be here would only be overwritten. LoadState() is
            // still what non-serialised room streaming uses, so it is called for that path.
            bool loaded = SaveManager.Instance.QuickLoad(landMap);

            if (loaded)
            {
                landMap.LoadState();

                // A load is a room swap, and the swap is three steps, not one. RestoreToMap's
                // SwitchRoom only updated the LandMap's own bookkeeping, so RoomStreamingManager
                // still had the OLD room active and the visual controller still drew the OLD room:
                // loading into a different room left the player standing at the new room's
                // coordinates over the old room's tiles, with the new room's units frozen (an
                // inactive RoomInstance does not tick). Deliberately AFTER LoadState() - the
                // re-render reads tile state, so it has to see the restored tiles.
                var transitionManager = RoomTransitionManager.Instance;
                if (transitionManager != null)
                {
                    transitionManager.ApplyRestoredRoom(landMap.currentRoom);
                }
            }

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
