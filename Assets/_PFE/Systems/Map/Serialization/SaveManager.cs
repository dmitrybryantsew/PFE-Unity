using System;
using System.Collections.Generic;
using UnityEngine;

namespace PFE.Systems.Map.Serialization
{
    /// <summary>
    /// High-level save/load API for the world.
    /// Manages save slots, auto-save, and quick save/load.
    ///
    /// <para><b>Why the self-creating static survived thread E.</b> Thread E evaluated moving this to
    /// the container and rejected it: the MAIN MENU scene has no lifetime scope (its bootstrapper is
    /// a bare <c>MonoBehaviour</c>), and it is where <c>GetAllSaves()</c> runs — so a menu-born
    /// instance must persist into the game scene via <c>DontDestroyOnLoad</c> and be ADOPTED there,
    /// not duplicated by a container registration (a second instance self-destructs in
    /// <c>Awake</c>, leaving the container's singleton a destroyed object). The developer console
    /// also relies on the self-creating property for save commands in scenes with no save host.
    /// Game-scene consumers that could take it by injection were migrated to prefer a handed-down
    /// instance where one exists; everything else reads <see cref="Instance"/>.</para>
    /// </summary>
    public class SaveManager : MonoBehaviour
    {
        // Singleton instance
        private static SaveManager _instance;
        public static SaveManager Instance
        {
            get
            {
                if (_instance == null)
                {
                    GameObject go = new GameObject("SaveManager");
                    _instance = go.AddComponent<SaveManager>();
                    DontDestroyOnLoad(go);
                }
                return _instance;
            }
        }

        // Current save slot
        private string currentSaveId;

        // Reference to the world map (set by game manager)
        private LandMap currentLandMap;

        // Auto-save settings
        [SerializeField] private bool autoSaveEnabled = true;
        [SerializeField] private float autoSaveInterval = 300f;  // 5 minutes
        private float autoSaveTimer;

        // Quick save slot
        private const string QuickSaveSlot = "quicksave";
        private const string AutoSaveSlot = "autosave";

        /// <summary>
        /// The run's generation root, handed in by <c>GameManager</c> at the same point it hands over the
        /// map. The seed is world <i>state</i>, not a build constant — the container picks it and
        /// <c>WorldSaveData.worldSeed</c> records it, so a reload can tell that the live world was built
        /// from a different root than the file says.
        /// </summary>
        private PFE.Core.Rng.IWorldSeed _worldSeed;

        /// <summary>Whether the live map came from the boot-time random builder rather than an authored
        /// campaign land. Written to <see cref="WorldSaveData.isRandomWorld"/>.</summary>
        private bool _isRandomWorld;

        /// <summary>
        /// Play time already banked by the save this session loaded, plus what this session has run.
        /// Kept apart so a load can resume a clock instead of restarting it, and so a save taken right
        /// after a load does not lose the hours the file already carried.
        /// </summary>
        private int _playTimeBaseSeconds;
        private float _sessionPlayTimeSeconds;

        /// <summary>
        /// Hand the world-level facts to the save path. Called from <c>GameManager</c> beside
        /// <see cref="SetLandMap"/>, because that is the one place that runs before a save is possible and
        /// the only place that knows which builder produced the map.
        /// </summary>
        public void SetWorldContext(PFE.Core.Rng.IWorldSeed worldSeed, bool isRandomWorld)
        {
            _worldSeed = worldSeed;
            _isRandomWorld = isRandomWorld;
        }

        /// <summary>
        /// The content registry, so the save can record which mods produced it and a load can report
        /// which of them are missing.
        ///
        /// <para><b>Handed in like <see cref="SetLandMap"/>, not injected.</b> This component is created
        /// by its own static <see cref="Instance"/> and is not in the container, so a
        /// <c>[Inject]</c> field would never be filled. <c>GameManager</c> owns the
        /// <c>GameDatabase</c> and its <c>Registry</c>, and is the one place guaranteed to run before a
        /// save is possible.</para>
        /// </summary>
        public void SetContentRegistry(PFE.Data.ContentRegistry registry)
        {
            _contentRegistry = registry;
        }

        private PFE.Data.ContentRegistry _contentRegistry;

        /// <summary>
        /// The camp vault's instance storage — the box page 9 of the PipBuck transfers into and out
        /// of. Owned here (rather than by the player) because the vault is a piece of world furniture
        /// in the Oracle (<c>AllData.as:5022</c>, <c>allact='vault'</c>), one box per world, and this
        /// manager is the one world-level object that already survives scene loads and already writes
        /// the save the box must round-trip through. Created in <see cref="Awake"/> so it exists
        /// before any boot path can touch it; the stackable half of the vault lives per-item on the
        /// player's <see cref="PFE.Systems.Inventory.GameItemInstance.VaultQuantity"/> and needs no
        /// owner here.
        /// </summary>
        public PFE.Systems.Inventory.VaultStorage Vault { get; private set; }

        /// <summary>
        /// Slot id that <see cref="QuickSave"/> and <see cref="QuickLoad"/> address. Public so the
        /// developer console (and tests) can name the slot without duplicating the literal.
        /// </summary>
        public const string QuickSaveSlotId = QuickSaveSlot;

        /// <summary>
        /// Slot id the checkpoint save uses. AS3 <c>World.saveGame(-1)</c> resolves <c>-1</c> to
        /// <c>autoSaveN</c> (<c>World.as:1666-1668</c>), i.e. the autosave slot — that is what a checkpoint
        /// writes. Public for the same reason <see cref="QuickSaveSlotId"/> is: so no caller retypes the
        /// literal.
        /// </summary>
        public const string AutoSaveSlotId = AutoSaveSlot;

        // Events
        public event Action<string> OnGameSaved;
        public event Action<string> OnGameLoaded;
        public event Action<string> OnSaveFailed;

        /// <summary>
        /// Set the current land map (call this from game manager).
        /// </summary>
        public void SetLandMap(LandMap landMap)
        {
            currentLandMap = landMap;
        }

        /// <summary>
        /// Get the current land map.
        /// </summary>
        public LandMap GetLandMap()
        {
            return currentLandMap;
        }

        /// <summary>
        /// Save the current game state.
        /// </summary>
        public bool SaveGame(string saveId = null, LandMap landMap = null)
        {
            try
            {
                // Use provided map or current map
                LandMap map = landMap ?? currentLandMap;
                if (map == null)
                {
                    Debug.LogError("No LandMap available for save");
                    OnSaveFailed?.Invoke(saveId);
                    return false;
                }

                // Use current save ID if not specified
                if (string.IsNullOrEmpty(saveId))
                {
                    saveId = currentSaveId;
                }

                if (string.IsNullOrEmpty(saveId))
                {
                    Debug.LogError("No save ID specified and no current save slot");
                    OnSaveFailed?.Invoke(saveId);
                    return false;
                }

                // Create player state snapshot
                PlayerStateSnapshot playerState = CreatePlayerStateSnapshot();

                // Create save data
                WorldSaveData saveData = WorldSaveData.CreateFromMap(map, playerState);

                if (saveData == null)
                {
                    Debug.LogError("Failed to create save data");
                    OnSaveFailed?.Invoke(saveId);
                    return false;
                }

                // World metadata and campaign state. AS3's Game.save writes both (Game.as:86-309); the
                // port's save used to carry only the current land's rooms and the player, so a reload
                // silently reset the descent and forgot every quest and every shelf. The campaign goes
                // first because `isRandomWorld` is decided by whether a land id came back with it.
                CaptureCampaignState(saveData);
                CaptureWorldMetadata(saveData);
                CaptureModMetadata(saveData);

                // The camp vault's weapon/armour instances — AS3's Invent.save writes the vault
                // block beside the inventory (Invent.as:1795-1833); the port's stackable half rides
                // the inventory snapshot, and this is the instance half that cannot.
                CaptureVault(saveData);

                // Set save ID
                saveData.saveId = saveId;
                currentSaveId = saveId;

                // Serialize to file
                bool success = WorldSerializer.SerializeWorld(saveData, saveId);

                if (success)
                {
                    Debug.Log($"Game saved successfully: {saveId}");
                    OnGameSaved?.Invoke(saveId);
                    return true;
                }
                else
                {
                    Debug.LogError($"Failed to save game: {saveId}");
                    OnSaveFailed?.Invoke(saveId);
                    return false;
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"Exception during save: {e}");
                OnSaveFailed?.Invoke(saveId);
                return false;
            }
        }

        /// <summary>
        /// Load a saved game.
        /// </summary>
        public bool LoadGame(string saveId, LandMap landMap = null)
        {
            try
            {
                if (string.IsNullOrEmpty(saveId))
                {
                    Debug.LogError("Save ID cannot be null or empty");
                    return false;
                }

                // Check if save exists
                if (!WorldSerializer.SaveExists(saveId))
                {
                    Debug.LogError($"Save not found: {saveId}");
                    return false;
                }

                // Deserialize save data
                WorldSaveData saveData = WorldDeserializer.DeserializeWorld(saveId);

                if (saveData == null)
                {
                    Debug.LogError($"Failed to load save: {saveId}");
                    return false;
                }

                // Report a missing-mod save BEFORE anything is restored, so the warning is in the log
                // ahead of the effects/weapons it explains the absence of.
                ValidateModMetadata(saveData);

                // Use provided map or current map
                LandMap map = landMap ?? currentLandMap;
                if (map == null)
                {
                    Debug.LogError("No LandMap available for load");
                    return false;
                }

                // A save records the land it was made in; the live map holds exactly one land. Say so
                // before the room coordinates are written, because a mismatch is what turns the
                // restore below into a player standing at coordinates in a land they are not in.
                WarnOnCrossLandLoad(saveData);

                // Restore save data to map
                saveData.RestoreToMap(map);

                // Campaign state must come back before the player is placed: the entry cell and the
                // checkpoint the player returns to are derived from landStage / the checkpoint record.
                RestoreWorldMetadata(saveData);
                RestoreCampaignState(saveData);

                // The vault block restores independently of the player: the box is world furniture,
                // and a save written before the vault existed has no block here — which must leave
                // the live box alone, not clear it (VaultSaveCodec.Restore's null arm).
                RestoreVault(saveData);

                // AS3 Game.load's difficulty arm (Game.as:181-190) — restore the run's setting BEFORE the
                // player snapshot, so the Pers parameter table (organMult/dieDamage/teleMana/difCapsMult)
                // is already the saved difficulty's when the snapshot's own HP/level land on top of it.
                // Seed, not Change: a save at Normal must still re-apply Normal's table, and Seed is what
                // fires GlobalDifficulty.Changed → PlayerController → CharacterStats.
                PFE.Systems.Campaign.GlobalDifficulty.SeedFromSave(saveData.dif);
                Debug.Log($"[SaveManager] restored globalDif = " +
                          $"{PFE.Systems.Campaign.GlobalDifficulty.Value} (saved dif = {saveData.dif}).");

                // The run's optional rules, restored before the player snapshot for the same reason the
                // difficulty is: `hardcore` decides what the death path does, `hardinv` decides whether
                // the bag is measured, and `fastxp`/`hardskills` change the very curve the snapshot's
                // level lands on. Seeded here rather than inside `RestorePlayerState` so the
                // `RunRules.Changed` listeners (PlayerController → CharacterStats) have already run
                // when the snapshot's own numbers are applied on top.
                PFE.Systems.Campaign.RunRules.SeedFromSave(saveData.ruleFlags);
                Debug.Log($"[SaveManager] restored runRules = " +
                          $"{(PFE.UI.MainMenu.NewGameRuleFlags)PFE.Systems.Campaign.RunRules.Value} " +
                          $"(saved flags = {saveData.ruleFlags}).");

                // A load is not a new game, so the menu's new-game hand-off must stop seeding identity.
                //
                // MapBridge.SpawnPlayer seeds the character from GameBootData.PeekPendingNewGame() on
                // every land load, and that static is never consumed anywhere in production — so
                // without this, starting (and abandoning) a new game and then loading a save in the
                // same session would dress the loaded pony in the abandoned draft's name and body.
                // Cleared BEFORE the player state is restored, so the save is the only writer that can
                // win; difficulty is unaffected, it is seeded from the save directly above.
                PFE.Core.GameBootData.ClearPendingNewGame();

                // Restore player state
                RestorePlayerState(saveData.player);

                // ── Re-render the restored room ──────────────────────────────────────────────────────
                //
                // `WorldSaveData.RestoreToMap` ends with `LandMap.SwitchRoom`, which only flips the
                // LandMap's own bookkeeping: `RoomStreamingManager` still has the previous room active
                // and `RoomVisualController` is still drawing it. The result is a player standing at
                // the loaded room's coordinates over the OLD room's tiles, with the loaded room's units
                // frozen — an inactive `RoomInstance` does not tick.
                //
                // Deliberately LAST, after `RestorePlayerState`: `ApplyRestoredRoom` snaps the camera
                // to the player, so refreshing first would pan the view to wherever the player happened
                // to be before the load.
                //
                // Until this existed the refresh lived only in `GameManager.LoadGame`, which meant a
                // load from the main menu — a path that never goes through GameManager — came back with
                // the wrong room drawn.
                RefreshRestoredRoom(map);

                // Update current save ID
                currentSaveId = saveId;

                Debug.Log($"Game loaded successfully: {saveId}");
                OnGameLoaded?.Invoke(saveId);
                return true;
            }
            catch (Exception e)
            {
                // `e` (not `e.Message`): the message alone hid where inside the restore the throw came
                // from — the room-tile resize bug logged only "Index was outside the bounds of the array"
                // with the stack pointing at this catch. The stack is what names the failing step.
                Debug.LogError($"Exception during load: {e}");
                return false;
            }
        }

        /// <summary>
        /// Say so when a save belongs to a different land than the one currently built.
        ///
        /// <para><b>This is a report, not a repair, and that is deliberate.</b> Rebuilding a land is
        /// <c>CampaignManager.TransitionToLand</c> → <c>LandBuildRequestMessage</c> → <c>MapBridge</c>,
        /// i.e. an asynchronous build that replaces the whole <see cref="LandMap"/>. Issuing that from
        /// inside a load would destroy the very map the load is about to write into, and there is no
        /// synchronous land build to call instead. So the load cannot fix a cross-land save from here —
        /// but it can refuse to be silent about it, which is the failure mode that actually shipped:
        /// room coordinates from one land written into another, with nothing in the log.</para>
        ///
        /// <para><b>Where a cross-land load is genuinely handled</b> is boot: the main menu records the
        /// save's land in <c>GameBootData</c> before loading the game scene, and
        /// <c>GameManager</c> builds that land before calling into this method. So in the shipped
        /// flow this warning should not fire; when it does, something restored a save into a live
        /// world of the wrong land and the player needs to know.</para>
        /// </summary>
        private void WarnOnCrossLandLoad(WorldSaveData saveData)
        {
            if (saveData == null || string.IsNullOrEmpty(saveData.campaignLandId)) return;

            PFE.Systems.Campaign.CampaignManager campaign = PFE.Systems.Campaign.CampaignManager.Current;
            string liveLandId = campaign?.CurrentLandId?.CurrentValue;
            if (string.IsNullOrEmpty(liveLandId)) return;

            if (string.Equals(liveLandId, saveData.campaignLandId, StringComparison.OrdinalIgnoreCase)) return;

            Debug.LogWarning(
                $"[SaveManager] cross-land load: save '{saveData.saveId}' was made in land " +
                $"'{saveData.campaignLandId}', but the live world is land '{liveLandId}'. Its room " +
                "coordinates refer to rooms this land does not have. The land has to be rebuilt " +
                "before this save can be restored faithfully.");
        }

        /// <summary>
        /// Make the restored room the live one: rebuild its runtime layers, then hand it to the
        /// streaming manager and the visual controller.
        ///
        /// <para><b>Why this is here and not in <c>GameManager.LoadGame</c>.</b> It used to live only
        /// there, which meant the only path that ever re-rendered a load was the in-game one. A load
        /// started from the main menu never goes through <c>GameManager.LoadGame</c> at all — it boots
        /// the game scene and calls <see cref="LoadGame"/> directly — so it restored the right room
        /// into the map and then drew, ticked and collided against whatever room had been built at
        /// boot. Putting it in the single funnel that every load passes through is the only version of
        /// this that cannot be bypassed.</para>
        ///
        /// <para><b>Order is load-bearing.</b> <c>LoadState</c> first: it calls
        /// <c>RebuildRuntimeLayers</c>, which rebuilds <c>ObjectPhysicsLayer</c> and the moving
        /// platforms from the restored object list. Without it a door restored as closed stays
        /// non-solid and a platform restored mid-run keeps its pre-load position. Then the re-render,
        /// because <c>RoomVisualController.Initialize</c> reads the room's tile state.</para>
        /// </summary>
        private static void RefreshRestoredRoom(LandMap map)
        {
            if (map == null) return;

            RoomInstance room = map.currentRoom;
            if (room == null)
            {
                // Reachable when the save's room coordinates are outside the live map's grid — the
                // symptom of a cross-land load. Reported rather than silently skipped, because the
                // alternative is a player standing at coordinates in a room that is not drawn.
                Debug.LogWarning("[SaveManager] the loaded save has no room in the live map at its " +
                                 "saved coordinates; the room was not re-rendered. This normally means " +
                                 "the save belongs to a different land than the one that is built.");
                return;
            }

            map.LoadState();

            PFE.Systems.Map.Streaming.RoomTransitionManager transition =
                PFE.Systems.Map.Streaming.RoomTransitionManager.Instance;
            if (transition == null)
            {
                Debug.LogWarning("[SaveManager] no RoomTransitionManager is wired; the restored room " +
                                 "is live in the map but was not re-rendered.");
                return;
            }

            transition.ApplyRestoredRoom(room);
        }

        /// <summary>
        /// Quick save to dedicated slot.
        /// </summary>
        public bool QuickSave(LandMap landMap = null)
        {
            Debug.Log("Performing quick save...");
            return SaveGame(QuickSaveSlot, landMap);
        }

        /// <summary>
        /// Quick load from dedicated slot.
        /// </summary>
        public bool QuickLoad(LandMap landMap = null)
        {
            if (!WorldSerializer.SaveExists(QuickSaveSlot))
            {
                Debug.Log("No quick save found");
                return false;
            }

            Debug.Log("Performing quick load...");
            return LoadGame(QuickSaveSlot, landMap);
        }

        /// <summary>
        /// Suppresses checkpoint auto-saves while a client applies a host-driven land rebuild.
        /// Without this the rebuild's entry checkpoint writes the intermediate client state over
        /// the player's real autosave on disk.
        /// </summary>
        public static bool SuppressCheckpointSave { get; set; }

        /// <summary>
        /// AS3 <c>World.w.saveGame()</c> as a checkpoint calls it (<c>CheckPoint.as:247</c>): an autosave
        /// into the autosave slot, not a named slot.
        ///
        /// <para><b>Divergence, recorded.</b> AS3 throttles this with
        /// <c>if(t_save &lt; 100 &amp;&amp; param1 == -1 &amp;&amp; !hardcore) return;</c>
        /// (<c>World.as:1661-1664</c>) — a frame-counter guard tied to its own tick, and a
        /// <c>pip.noAct</c> guard. The port has neither counter nor Pip-Boy state, so every activation
        /// writes. That is more writes than the oracle, never fewer, and a missed save costs a run.</para>
        /// </summary>
        public bool RequestCheckpointSave()
        {
            if (SuppressCheckpointSave)
            {
                Debug.Log("[SaveManager] checkpoint save suppressed during remote-sync land rebuild.");
                return false;
            }

            bool ok = SaveGame(AutoSaveSlot);
            Debug.Log(ok
                ? "[SaveManager] checkpoint save written to the autosave slot."
                : "[SaveManager] checkpoint save FAILED (no LandMap, or the serializer refused).");
            return ok;
        }

        /// <summary>
        /// Write the world-level facts: the generation root, whether the map was built at random, and how
        /// long the run has been played. Separate from the campaign block because none of it belongs to
        /// the campaign — a bare world save carries it too.
        ///
        /// <para><b><see cref="WorldSaveData.isRandomWorld"/> means "nothing but the seed can rebuild this
        /// map".</b> A save with a <c>campaignLandId</c> can be rebuilt from that land, so the flag is
        /// false there even though the boot map was drawn at random.</para>
        /// </summary>
        private void CaptureWorldMetadata(WorldSaveData saveData)
        {
            if (saveData == null) return;

            if (_worldSeed != null)
            {
                saveData.worldSeed = _worldSeed.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            saveData.isRandomWorld = _isRandomWorld && string.IsNullOrEmpty(saveData.campaignLandId);
            saveData.playTime = _playTimeBaseSeconds + (int)_sessionPlayTimeSeconds;
        }

        /// <summary>
        /// Read the world-level facts back.
        ///
        /// <para><b>The seed cannot rebuild a world that is already standing</b> — the map in memory was
        /// built before the file was opened — so a mismatch is <i>reported</i> rather than applied. That is
        /// still worth doing: it is the only signal that the live procedural layout does not match the
        /// saved one, and without it the divergence shows up as a player standing inside a wall.</para>
        /// </summary>
        private void RestoreWorldMetadata(WorldSaveData saveData)
        {
            if (saveData == null) return;

            _playTimeBaseSeconds = saveData.playTime > 0 ? saveData.playTime : 0;
            _sessionPlayTimeSeconds = 0f;

            if (string.IsNullOrEmpty(saveData.worldSeed) || _worldSeed == null) return;

            if (!ulong.TryParse(saveData.worldSeed, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out ulong saved))
            {
                Debug.LogWarning($"[SaveManager] the save's worldSeed '{saveData.worldSeed}' is not a number; " +
                                 "the live world cannot be checked against it.");
                return;
            }

            if (_worldSeed.Value != saved)
            {
                Debug.LogWarning($"[SaveManager] world seed mismatch: the save was generated from {saved}, the " +
                                 $"live world from {_worldSeed.Value}. Procedural rooms will not match the saved " +
                                 "layout.");
            }
        }

        /// <summary>
        /// Record which mods produced this save — <c>ModSaveMetadata.FromCurrentState</c>.
        ///
        /// <para><b>Why this is worth a field.</b> A save made with a mod that added a weapon, an effect
        /// or a room template is <i>not</i> the same save once that mod is gone: rows resolve to nothing
        /// and the player silently loses whatever they carried. The metadata is the only record that
        /// can tell a load "this file expected content you do not have", and the field on
        /// <see cref="WorldSaveData"/> had existed since the format was written without anything ever
        /// filling it.</para>
        ///
        /// <para><b>A no-op without a registry</b>, which is the console/test case: writing an empty
        /// metadata block would claim "no mods were active", which is a stronger statement than
        /// "nobody told me".</para>
        /// </summary>
        private void CaptureModMetadata(WorldSaveData saveData)
        {
            if (saveData == null || _contentRegistry == null) return;

            saveData.modMetadata = PFE.Data.ModSaveMetadata.FromCurrentState(_contentRegistry);
        }

        /// <summary>
        /// Report the saved mod set against the live one — <c>ModSaveMetadata.ValidateCompatibility</c>.
        ///
        /// <para><b>A warning, never a refusal.</b> The oracle has no mods and so has no rule here; the
        /// port's only defensible behaviour is to load the save and say what is missing. Refusing would
        /// strand a player whose cosmetic load order changed, and a missing non-cosmetic mod usually
        /// costs them a weapon rather than the run.</para>
        /// </summary>
        private void ValidateModMetadata(WorldSaveData saveData)
        {
            if (saveData?.modMetadata == null || _contentRegistry == null) return;

            System.Collections.Generic.List<string> warnings =
                saveData.modMetadata.ValidateCompatibility(_contentRegistry);

            if (warnings == null || warnings.Count == 0) return;

            Debug.LogWarning(
                $"[SaveManager] save '{saveData.saveId}' was written with " +
                $"{saveData.modMetadata.activeMods?.Count ?? 0} active mod(s); " +
                $"{warnings.Count} are missing or incompatible. Content from them will not resolve.");

            for (int i = 0; i < warnings.Count; i++)
            {
                Debug.LogWarning("[SaveManager] " + warnings[i]);
            }
        }

        /// <summary>
        /// Write the campaign block into <paramref name="saveData"/> — AS3's <c>Game.save</c> payload
        /// (<c>Game.as:86-309</c>) plus the per-land <c>LandAct.save</c> block (<c>LandAct.as:267-301</c>).
        /// A no-op when there is no campaign (a bare world save, or a test).
        /// </summary>
        private void CaptureCampaignState(WorldSaveData saveData)
        {
            if (saveData == null) return;

            PFE.Systems.Campaign.CampaignManager campaign = PFE.Systems.Campaign.CampaignManager.Current;
            if (campaign == null) return;

            saveData.landStates = campaign.LandStates.ToSaveData();
            saveData.campaignLandId = campaign.CurrentLandId.CurrentValue ?? string.Empty;
            saveData.campaignMissionId = campaign.MissionId ?? string.Empty;

            // The trigger table goes through TriggerTableCodec rather than being flattened here, so the
            // string arm and the legacy int-only read are exercised by an offline fixture. SaveManager
            // itself is unreachable offline (JsonUtility is an ECall), which is exactly why the transform
            // lives in a Unity-free class.
            PFE.Systems.Campaign.TriggerTableCodec.Flatten(
                campaign.Triggers,
                out saveData.triggerNames,
                out saveData.triggerValues,
                out saveData.triggerStrings,
                out saveData.triggerKinds);

            if (campaign.CurrentCheckpoint.HasValue)
            {
                PFE.Systems.Campaign.CampaignManager.CheckpointRecord cp = campaign.CurrentCheckpoint.Value;
                saveData.hasCheckpoint = true;
                saveData.checkpointLandId = cp.landId;
                saveData.checkpointRoomX = cp.roomX;
                saveData.checkpointRoomY = cp.roomY;
                saveData.checkpointRoomZ = cp.roomZ;
                saveData.checkpointCode = cp.code;
            }
            else
            {
                saveData.hasCheckpoint = false;
            }

            // Format v3. Both were missing outright, so a reload reset every quest to unstarted and
            // restocked every trader from scratch — the two things a player notices first.
            saveData.quests = campaign.CaptureQuestSave();
            saveData.vendors = campaign.CaptureVendorSave();
        }

        /// <summary>Push the campaign block of a loaded save back into the live campaign. The mirror of
        /// <see cref="CaptureCampaignState"/>; a no-op without a campaign.</summary>
        private void RestoreCampaignState(WorldSaveData saveData)
        {
            if (saveData == null) return;

            PFE.Systems.Campaign.CampaignManager campaign = PFE.Systems.Campaign.CampaignManager.Current;
            if (campaign == null) return;

            // Land and mission first: a quest's completion test can read the land it belongs to, and the
            // vendors are built per definition with the saved rows applied on top.
            campaign.RestoreLandAndMission(saveData.campaignLandId, saveData.campaignMissionId);
            campaign.RestoreQuestSave(saveData.quests);
            campaign.RestoreVendorSave(saveData.vendors);

            campaign.LandStates.LoadFromSaveData(saveData.landStates);

            campaign.LoadTriggers(PFE.Systems.Campaign.TriggerTableCodec.Rebuild(
                saveData.triggerNames,
                saveData.triggerValues,
                saveData.triggerStrings,
                saveData.triggerKinds));

            campaign.RestoreCheckpoint(
                saveData.hasCheckpoint,
                saveData.checkpointLandId,
                saveData.checkpointRoomX,
                saveData.checkpointRoomY,
                saveData.checkpointRoomZ,
                saveData.checkpointCode);
        }

        /// <summary>
        /// Write the camp vault into <paramref name="saveData"/> — the instance half only; stackable
        /// vault counts ride the inventory snapshot the player block already carries.
        ///
        /// <para><b>Empty writes null, on purpose.</b> An empty box produces no block, so a
        /// <c>null</c> <see cref="WorldSaveData.vault"/> keeps meaning "this save predates the
        /// vault" rather than "every save written since the feature landed" — the same discipline
        /// as <see cref="PlayerRuntimeSaveCodec.IsEmpty"/>.</para>
        /// </summary>
        private void CaptureVault(WorldSaveData saveData)
        {
            if (saveData == null) return;

            VaultSaveData captured = VaultSaveCodec.Capture(Vault);
            saveData.vault = VaultSaveCodec.IsEmpty(captured) ? null : captured;
        }

        /// <summary>
        /// Push a loaded save's vault block back into the live box — the mirror of
        /// <see cref="CaptureVault"/>. A <c>null</c> block (a pre-feature save) is a no-op by
        /// contract; a present block overwrites, and any row whose definition no longer resolves is
        /// reported rather than rebuilt as a phantom.
        /// </summary>
        private void RestoreVault(WorldSaveData saveData)
        {
            if (saveData?.vault == null) return;

            int restored = VaultSaveCodec.Restore(Vault, saveData.vault,
                VaultWeaponResolver,
                VaultArmorResolver);

            int expected = (saveData.vault.weapons?.Count ?? 0) + (saveData.vault.armors?.Count ?? 0);
            if (restored != expected)
            {
                // The ids-with-no-definition case: a save written with a mod and loaded without it.
                // Named, because the symptom is otherwise a stash that silently shrinks on load.
                Debug.LogWarning(
                    $"[SaveManager] restored {restored} of {expected} vaulted weapon/armour row(s); " +
                    "the rest have no definition in the current content registry (a missing mod, or a " +
                    "renamed row).");
            }
        }

        /// <summary>The vault's weapon rows — AS3's <c>AllData.d.weapon</c>, read off the same
        /// content registry the mod metadata is recorded from. Null-safe so a save host built
        /// without one (a fixture) restores into an empty box instead of throwing.</summary>
        private PFE.Data.Definitions.WeaponDefinition VaultWeaponResolver(string id)
        {
            if (string.IsNullOrEmpty(id) || _contentRegistry == null) return null;
            return _contentRegistry.Get<PFE.Data.Definitions.WeaponDefinition>(
                PFE.ModAPI.ContentType.Weapon, id);
        }

        /// <summary>The vault's armour rows — the armour-only filter, for the same reason
        /// <c>PlayerInventory</c> keeps a separate resolver: a general item lookup would happily
        /// build an "armour" out of a potion.</summary>
        private PFE.Data.Definitions.ItemDefinition VaultArmorResolver(string id)
        {
            if (string.IsNullOrEmpty(id) || _contentRegistry == null) return null;
            PFE.Data.Definitions.ItemDefinition definition =
                _contentRegistry.Get<PFE.Data.Definitions.ItemDefinition>(
                    PFE.ModAPI.ContentType.Item, id);
            return definition != null && definition.IsArmour ? definition : null;
        }

        /// <summary>
        /// Empty the camp vault — the new-game half of the vault lifecycle. A load never calls this
        /// (its vault arrives through <see cref="RestoreVault"/>); only a boot that is building a
        /// fresh world does, via <c>GameManager</c>.
        /// </summary>
        public void ResetVault()
        {
            Vault?.Clear();
        }

        /// <summary>
        /// Delete a save file.
        /// </summary>
        public bool DeleteSave(string saveId)
        {
            bool success = WorldSerializer.DeleteSave(saveId);

            if (success && saveId == currentSaveId)
            {
                currentSaveId = null;
            }

            return success;
        }

        /// <summary>
        /// Get all save metadata.
        /// </summary>
        public List<SaveMetadata> GetAllSaves()
        {
            List<SaveMetadata> saves = new List<SaveMetadata>();

            string[] saveIds = WorldSerializer.GetAllSaveIds();
            foreach (string saveId in saveIds)
            {
                SaveMetadata metadata = WorldDeserializer.GetSaveMetadata(saveId);
                if (metadata != null)
                {
                    saves.Add(metadata);
                }
            }

            // Sort by timestamp (newest first)
            saves.Sort((a, b) => b.timestamp.CompareTo(a.timestamp));

            return saves;
        }

        /// <summary>
        /// Get current save ID.
        /// </summary>
        public string GetCurrentSaveId()
        {
            return currentSaveId;
        }

        /// <summary>
        /// Check if quick save exists.
        /// </summary>
        public bool HasQuickSave()
        {
            return WorldSerializer.SaveExists(QuickSaveSlot);
        }

        /// <summary>
        /// Set auto-save enabled state.
        /// </summary>
        public void SetAutoSaveEnabled(bool enabled)
        {
            autoSaveEnabled = enabled;
        }

        /// <summary>
        /// Set auto-save interval in seconds.
        /// </summary>
        public void SetAutoSaveInterval(float seconds)
        {
            autoSaveInterval = seconds;
        }

        /// <summary>
        /// Trigger auto-save immediately.
        /// </summary>
        public bool TriggerAutoSave()
        {
            if (!autoSaveEnabled)
            {
                return false;
            }

            return SaveGame(AutoSaveSlot);
        }

        // Unity lifecycle
        private void Update()
        {
            // Play time is accumulated here rather than read from a clock at save time: the only clock the
            // engine offers restarts with the scene, and a save has to carry the whole run. `deltaTime`
            // (not `unscaledDeltaTime`) on purpose — a paused game is not played, so the clock stops with
            // it, exactly like the auto-save timer below.
            _sessionPlayTimeSeconds += Time.deltaTime;

            // Auto-save timer
            if (autoSaveEnabled)
            {
                autoSaveTimer += Time.deltaTime;
                if (autoSaveTimer >= autoSaveInterval)
                {
                    TriggerAutoSave();
                    autoSaveTimer = 0f;
                }
            }
        }

        private void Awake()
        {
            // Singleton pattern
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }
            _instance = this;
            DontDestroyOnLoad(gameObject);

            // The camp vault exists from the moment the save host does, so every boot path — a new
            // game, a load, a debug room that never saves — holds the same empty box rather than
            // whichever path happened to create it.
            Vault = new PFE.Systems.Inventory.VaultStorage();
        }

        // Active inventory reference
        public PFE.Systems.Inventory.GameInventory CurrentInventory { get; set; }

        // Private helper methods

        private PlayerStateSnapshot CreatePlayerStateSnapshot()
        {
            var snapshot = PlayerStateSnapshot.CreateFromPlayer();

            var player = FindFirstObjectByType<PFE.Entities.Player.PlayerController>();
            if (player != null)
            {
                var pos = player.transform.position;
                snapshot.posX = pos.x;
                snapshot.posY = pos.y;
                snapshot.health = player.CurrentHealth;
                snapshot.maxHealth = player.MaxHealth;

                // Which room the save belongs to. The fields existed but were never written, so
                // every save carried (0,0,0) - and a load had no way to tell the motor which tile
                // grid to resolve against. Taken from the map because that is exactly what
                // WorldSaveData.RestoreToMap puts back via SwitchRoom, keeping the two symmetric.
                if (currentLandMap != null)
                {
                    Vector3Int coord = currentLandMap.GetCurrentPosition();
                    snapshot.roomX = coord.x;
                    snapshot.roomY = coord.y;
                    snapshot.roomZ = coord.z;
                }

                // RPG Stats
                var stats = player.GetComponent<PFE.Systems.RPG.CharacterStats>();
                if (stats != null)
                {
                    snapshot.rpgStats = PFE.Systems.RPG.RPGSaveData.FromCharacterStats(stats);
                    snapshot.level = stats.Level;
                    snapshot.experience = stats.Xp;
                }

                // Weapon loadout & Ammo source
                var loadout = player.GetComponent<PFE.Systems.Weapons.PlayerWeaponLoadout>();

                // The player's own inventory first, and it has to be explicit rather than left to the
                // `as GameInventory` arm: `PlayerWeaponLoadout.AmmoSource` is now the PlayerInventory
                // (which routes mutations through the command seam), not the GameInventory itself, so
                // that cast yields null. Left alone, the inventory would be written empty and read back
                // empty with no error anywhere — the silent-data-loss shape this project keeps hitting.
                // The other two arms stay for a rig that has no PlayerInventory component.
                var inv = player.GetComponent<PFE.Systems.Inventory.PlayerInventory>()?.Inventory
                          ?? (loadout?.AmmoSource as PFE.Systems.Inventory.GameInventory)
                          ?? CurrentInventory;
                if (inv != null)
                {
                    snapshot.inventory = inv.CreateSaveData();
                    snapshot.equippedWeaponId = inv.CurrentWeaponId;
                    snapshot.equippedArmorId = inv.CurrentArmorId;
                }

                if (loadout != null && loadout.Current?.State != null)
                {
                    snapshot.weaponRuntime = PFE.Systems.Weapons.WeaponRuntimeSaveData.FromRuntimeState(loadout.Current.State);
                    if (string.IsNullOrEmpty(snapshot.equippedWeaponId) && loadout.Current.State.Def != null)
                    {
                        snapshot.equippedWeaponId = loadout.Current.State.Def.weaponId;
                    }
                }

                // The companion. `Pers.as:753-755` saves `owlhp` as a FRACTION of the owl's maximum,
                // because the maximum is a function of the player's level and their own pet stats — an
                // absolute number would be wrong the moment the player levelled up between save and
                // load. `CreateSaveData` is that fraction for all three pets, plus the cooldown.
                if (player.Pets != null)
                {
                    snapshot.pets = player.Pets.CreateSaveData();
                }

                // Identity. Until this existed, a save carried position, hp, progression, gear and the
                // pet — everything except who the player was: the name lived only in the menu's boot
                // hand-off (which a load does not have) and the appearance was never written at all,
                // so every load drew the default body under a fallback name. Written only when the
                // player really has a character, so a save from a rig with none stays honest instead
                // of recording a default as if it were a choice.
                if (player.HasCharacter)
                {
                    snapshot.characterName = player.Character.DisplayName;
                    snapshot.appearance = player.Character.Appearance?.ToSaveData();
                }

                // The live counters — radiation, wounds/stun, active timed effects.
                //
                // Written only when there is something to write. `IsEmpty` returning true leaves the
                // field null, which is the same shape a pre-feature save has, so the loader's "no block
                // means leave the player alone" rule keeps working for a clean player instead of
                // quietly becoming "the block exists and says everything is zero".
                PlayerRuntimeSaveData runtime = PlayerRuntimeSaveCodec.Capture(
                    player.Radiation != null ? player.Radiation.Rad : 0f,
                    player.Radiation != null ? player.Radiation.Drad2 : 0f,
                    player.Status,
                    player.Effects,
                    // `World.w.alicorn`. Its own regeneration keeps a player in the armour perfectly
                    // clean, so this is the only term that can make the block worth writing in the
                    // endgame — see `PlayerRuntimeSaveCodec.IsEmpty`.
                    alicorn: player.IsAlicornForm);

                snapshot.runtime = PlayerRuntimeSaveCodec.IsEmpty(runtime) ? null : runtime;
            }

            return snapshot;
        }

        private void RestorePlayerState(PlayerStateSnapshot playerState)
        {
            if (playerState == null)
            {
                return;
            }

            var player = FindFirstObjectByType<PFE.Entities.Player.PlayerController>();
            if (player != null)
            {
                var worldPos = new Vector3(
                    playerState.posX,
                    playerState.posY,
                    player.transform.position.z);

                // Position must go through the motor, not the transform.
                // TilePhysicsController owns its own pixel position (posX/posY) and WRITES
                // transform.position from it every tick via SyncUnityPosition, so a raw transform
                // assignment is overwritten on the next tick - the player appeared not to move at
                // all, which reads as "load did not restore position".
                var motor = player.GetComponent<PFE.Systems.Physics.TilePhysicsController>();

                RoomInstance room = null;
                if (currentLandMap != null)
                {
                    room = currentLandMap.GetRoom(
                        new Vector3Int(playerState.roomX, playerState.roomY, playerState.roomZ));
                }

                if (motor != null && room != null)
                {
                    // RepositionForRoom sets the room BEFORE the position, which the motor requires:
                    // it resolves tiles against its current room, so a stale room means colliding
                    // against the old grid at the new coordinates. It also clears velocity, matching
                    // AS3, where a unit is rebuilt on every location change.
                    motor.RepositionForRoom(room, worldPos);
                }
                else if (motor != null)
                {
                    motor.SetUnityPosition(worldPos);
                }
                else
                {
                    player.transform.position = worldPos;
                }

                // The Alicorn Armor, restored BEFORE the stats. `stablePi4` runs once, so a reload
                // inside the final sequence has nothing left to grant the armour — without this the
                // player walks into the endgame with none of the stats, weapons or flight the
                // cutscene just described, and no error anywhere.
                //
                // Position matters twice over. It must be before `ApplyRpgSaveData` below, whose
                // final `RecalculateStats()` is what applies the alicorn stat row; and it must be
                // `RestoreOnLoad` rather than `TurnOn`, because the teardown half has already
                // happened before the save was written and re-running it would re-grant five weapons
                // over the restored ones, heal the player to full and clear the effects this method
                // is about to restore.
                if (playerState.runtime != null && playerState.runtime.alicorn)
                {
                    player.AlicornArmor?.RestoreOnLoad();
                }

                // Health. UnitController.CurrentHealth is a read-only expression over
                // Stats.CurrentHp (see UnitController.cs), so there is nothing to assign on the
                // controller - which is why this was captured on save and then silently dropped.
                // MaxHp first: CurrentHp is clamped against it.
                var unitStats = player.Stats;
                if (unitStats != null)
                {
                    if (playerState.maxHealth > 0f)
                    {
                        unitStats.MaxHp.Value = playerState.maxHealth;
                    }

                    unitStats.CurrentHp.Value = Mathf.Clamp(playerState.health, 0f, unitStats.MaxHp.Value);
                }

                // The live counters — radiation, wounds/stun, active timed effects.
                //
                // A null block means the save predates this feature, and the live player is left exactly
                // as the spawn path left them. That is the OLD behaviour, deliberately: the alternative
                // — treating "no block" as "clean" — would cure a pre-feature save's radiation on load,
                // which is a silent buff.
                //
                // Order matters inside the block. Radiation first (it is a ceiling, independent of the
                // rest), then the status counters, then the effects: `RestoreEffects` clears the set
                // before rebuilding it, so anything that had applied an effect earlier in this method
                // would be wiped.
                if (playerState.runtime != null)
                {
                    if (player.Radiation != null)
                    {
                        player.Radiation.Restore(playerState.runtime.rad, playerState.runtime.drad2);
                    }

                    player.RestoreStatus(PlayerRuntimeSaveCodec.RestoreStatus(playerState.runtime));

                    int restoredEffects = PlayerRuntimeSaveCodec.RestoreEffects(player.Effects, playerState.runtime);
                    if (restoredEffects != playerState.runtime.effects?.Length)
                    {
                        // An id with no definition is the "save made with a mod, loaded without it"
                        // case. Named rather than silent, because the symptom is otherwise a buff the
                        // player simply does not have any more.
                        Debug.LogWarning(
                            $"[SaveManager] restored {restoredEffects} of " +
                            $"{playerState.runtime.effects?.Length ?? 0} active effects; the rest have no " +
                            "definition in the current content registry (a missing mod, or a renamed row).");
                    }
                }

                var stats = player.GetComponent<PFE.Systems.RPG.CharacterStats>();
                if (stats != null && playerState.rpgStats != null)
                {
                    PFE.Systems.RPG.CharacterStatsExtensions.LoadSaveData(stats, playerState.rpgStats);
                }

                var loadout = player.GetComponent<PFE.Systems.Weapons.PlayerWeaponLoadout>();

                // The player's own inventory first, and it has to be explicit rather than left to the
                // `as GameInventory` arm: `PlayerWeaponLoadout.AmmoSource` is now the PlayerInventory
                // (which routes mutations through the command seam), not the GameInventory itself, so
                // that cast yields null. Left alone, the inventory would be written empty and read back
                // empty with no error anywhere — the silent-data-loss shape this project keeps hitting.
                // The other two arms stay for a rig that has no PlayerInventory component.
                var playerInventory = player.GetComponent<PFE.Systems.Inventory.PlayerInventory>();
                var inv = playerInventory?.Inventory
                          ?? (loadout?.AmmoSource as PFE.Systems.Inventory.GameInventory)
                          ?? CurrentInventory;
                if (inv != null && playerState.inventory != null)
                {
                    // Both tables, and the reason is not symmetry: a weapon row lives in
                    // `ContentType.Weapon`, which the item resolver cannot answer for. Handing it only
                    // the item resolver built every weapon from a synthetic item shell, so the row was
                    // listed but carried no `WeaponDefinition` — and the equip below, which resolves
                    // through `inv.GetWeapon(id).WeaponDefinition`, found nothing and left the player
                    // empty-handed (logged, and reported from play). `ResolveItem`/`ResolveWeapon` are
                    // the same two lookups `PlayerInventory.Construct` hands its command sink.
                    inv.RestoreFromSaveData(
                        playerState.inventory,
                        playerInventory != null ? playerInventory.ResolveItem : (Func<string, PFE.Data.Definitions.ItemDefinition>)null,
                        playerInventory != null ? playerInventory.ResolveWeapon : (Func<string, PFE.Data.Definitions.WeaponDefinition>)null);

                    // The bag's limits are run state, not bag state — `RunRules` was restored above, so
                    // this is the authoritative re-assert. `PlayerController` does the same on
                    // `RunRules.Changed`; doing it here as well makes the load independent of whether
                    // that subscription had been established yet (a load into a scene that has not
                    // finished spawning the player would otherwise leave the bag unlimited).
                    inv.HardInventory = PFE.Systems.Campaign.RunRules.LimitedInventory;

                    // ── ...and the boot kit must NOT be dealt on top of it ─────────────────────────
                    //
                    // A load is a scene reload, so the PlayerInventory running this restore is a fresh
                    // component whose starting-loadout latch is false: `SeedStartingLoadout` retries
                    // from `Update` until the registry is populated, and by then this method has
                    // already filled the bag. The seed then granted `addMin` a second time — armour
                    // `pip` refused as "Already have armor" (the red error a player reported after
                    // death → "Load last save"), the four item rows added on top of the saved stacks,
                    // the four weapons REPLACED by fresh instances (saved condition and loaded rounds
                    // gone), and `items["money"].kol = 50` overwriting the saved caps. Ordering is
                    // load-bearing: after the restore, so the skip can only ever describe an inventory
                    // this method actually filled.
                    playerInventory?.SkipStartingLoadout();
                }

                // ── Put the weapon back in the hand, before the runtime state ────────────────────────
                //
                // `GameInventory.RestoreFromSaveData` restores `CurrentWeaponId` — the inventory's
                // bookkeeping of what is equipped — and nothing else. `PlayerWeaponLoadout` is a
                // separate object that only learns of a weapon when `Equip` is called, so without this
                // the player reloaded bare-handed while the Pip-Buck happily highlighted the saved gun.
                //
                // The order is load-bearing: `weaponRuntime.RestoreTo(loadout.Current.State)` needs
                // `loadout.Current` to exist, and the guard below (`loadout.Current?.State != null`)
                // silently SKIPS the restore when it does not. So a missing equip did not just lose the
                // weapon — it also dropped the saved ammo, durability and fire-mode on the floor with
                // no error anywhere.
                if (loadout != null)
                {
                    string weaponId = !string.IsNullOrEmpty(playerState.equippedWeaponId)
                        ? playerState.equippedWeaponId
                        : inv?.CurrentWeaponId;

                    // Resolved through the INVENTORY ROW, not through a content resolver. Two reasons:
                    // the row is what the player actually owns, so a save whose weapon row no longer
                    // resolves (a mod removed it, or the item was dropped before the save) must not
                    // conjure one from a definition; and the row carries the saved condition, so the
                    // equip below starts from the weapon the player had rather than a fresh one.
                    PFE.Data.Definitions.WeaponDefinition weapon =
                        inv?.GetWeapon(weaponId)?.WeaponDefinition;

                    if (weapon != null)
                    {
                        loadout.Equip(weapon);
                    }
                    else if (!string.IsNullOrEmpty(weaponId))
                    {
                        Debug.LogWarning(
                            $"[SaveManager] the save's equipped weapon '{weaponId}' has no row in the " +
                            "restored inventory, so the player loads empty-handed. A missing mod, a " +
                            "renamed weapon row, or an inventory that lost it before the save.");
                    }
                }

                if (loadout != null && playerState.weaponRuntime != null && loadout.Current?.State != null)
                {
                    playerState.weaponRuntime.RestoreTo(loadout.Current.State);
                }

                // ── And the plate ───────────────────────────────────────────────────────────────────
                //
                // Equipped FROM THE INVENTORY ROW rather than from a fresh definition: the row is a
                // `GameArmorInstance` that already carries the saved condition, so a battered plate
                // comes back battered. Building a new instance from the item definition would restore
                // the armour and quietly repair it — the same "load is a free buff" shape as the
                // radiation loss above. This is the path the Pip-Buck's own wear action takes
                // (`PipBuckBootstrapper.WearArmourRow`).
                if (player.Stats != null
                    && inv != null
                    && !string.IsNullOrEmpty(playerState.equippedArmorId)
                    && inv.Armors != null
                    && inv.Armors.TryGetValue(playerState.equippedArmorId, out var restoredArmour)
                    && restoredArmour != null)
                {
                    player.Stats.EquipArmour(restoredArmour);
                }

                // The companion. Restored BEFORE the room is entered would be wrong (the pet is
                // spawned against the player's room), so this only records the state: the pet itself
                // is built on the next sim tick by `PetCompanion.SimTick` -> `EnsureSpawned`, at the
                // player, with the saved fraction. `null` means the save predates the pets and the
                // companion keeps its defaults.
                if (player.Pets != null && playerState.pets != null)
                {
                    player.Pets.RestoreFromSaveData(playerState.pets);
                }

                // Identity. Last, because the push re-draws the rig and anything that re-creates the
                // body afterwards would undo it — the same ordering trap the pet above documents.
                //
                // `overwrite: true` is deliberate: on a load the save IS the authority, and the spawn
                // path may already have seeded a character from the menu's hand-off, so the first-
                // writer-wins rule that protects a loaded character from a land change would here
                // protect the seed from the save. The two halves are tested separately because a save
                // written before this landed carries a name and no appearance (or neither) and must
                // not have a default stamped over the live body.
                if (!string.IsNullOrEmpty(playerState.characterName) || playerState.appearance != null)
                {
                    var character = PFE.Character.CharacterProfile.CreateDefault();
                    character.DisplayName = playerState.characterName ?? string.Empty;

                    if (playerState.appearance != null)
                    {
                        character.Appearance.LoadFromSaveData(playerState.appearance);
                    }

                    player.ApplyCharacter(character, overwrite: true);
                }
            }

            // Report what the player actually has, not just what the snapshot asked for. The
            // previous version echoed the snapshot back, so it read identically whether the restore
            // worked or the motor immediately undid it - which is precisely the bug fixed above.
            var restored = FindFirstObjectByType<PFE.Entities.Player.PlayerController>();
            string actualPos = restored != null ? restored.transform.position.ToString() : "n/a";
            var restoredStats = restored != null ? restored.Stats : null;
            string actualHp = restoredStats != null
                ? $"{restoredStats.CurrentHp.Value}/{restoredStats.MaxHp.Value}"
                : "n/a";

            // Read the character back off the player, for the same reason as the position: echoing
            // the snapshot cannot tell "restored" from "silently dropped", and a wrong-looking pony is
            // otherwise indistinguishable from a save that never carried one.
            string actualCharacter = "none";
            if (restored != null && restored.HasCharacter)
            {
                var restoredCharacter = restored.Character;
                actualCharacter =
                    $"{restoredCharacter.DisplayNameOrFallback()} " +
                    $"hair={restoredCharacter.Appearance.hairStyle} " +
                    $"eyes={restoredCharacter.Appearance.eyeStyle}";
            }

            Debug.Log(
                $"Player state restore: saved pos=({playerState.posX}, {playerState.posY}) " +
                $"room=({playerState.roomX}, {playerState.roomY}, {playerState.roomZ}) " +
                $"hp={playerState.health}/{playerState.maxHealth} -> " +
                $"actual pos={actualPos} hp={actualHp} character={actualCharacter}");
        }
    }
}
