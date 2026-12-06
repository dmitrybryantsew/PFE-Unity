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
                Debug.LogError($"Exception during save: {e.Message}");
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

                // Use provided map or current map
                LandMap map = landMap ?? currentLandMap;
                if (map == null)
                {
                    Debug.LogError("No LandMap available for load");
                    return false;
                }

                // Restore save data to map
                saveData.RestoreToMap(map);

                // Campaign state must come back before the player is placed: the entry cell and the
                // checkpoint the player returns to are derived from landStage / the checkpoint record.
                RestoreWorldMetadata(saveData);
                RestoreCampaignState(saveData);

                // AS3 Game.load's difficulty arm (Game.as:181-190) — restore the run's setting BEFORE the
                // player snapshot, so the Pers parameter table (organMult/dieDamage/teleMana/difCapsMult)
                // is already the saved difficulty's when the snapshot's own HP/level land on top of it.
                // Seed, not Change: a save at Normal must still re-apply Normal's table, and Seed is what
                // fires GlobalDifficulty.Changed → PlayerController → CharacterStats.
                PFE.Systems.Campaign.GlobalDifficulty.SeedFromSave(saveData.dif);
                Debug.Log($"[SaveManager] restored globalDif = " +
                          $"{PFE.Systems.Campaign.GlobalDifficulty.Value} (saved dif = {saveData.dif}).");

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

                // Update current save ID
                currentSaveId = saveId;

                Debug.Log($"Game loaded successfully: {saveId}");
                OnGameLoaded?.Invoke(saveId);
                return true;
            }
            catch (Exception e)
            {
                Debug.LogError($"Exception during load: {e.Message}");
                return false;
            }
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
                var inv = player.GetComponent<PFE.Systems.Inventory.PlayerInventory>()?.Inventory
                          ?? (loadout?.AmmoSource as PFE.Systems.Inventory.GameInventory)
                          ?? CurrentInventory;
                if (inv != null && playerState.inventory != null)
                {
                    inv.RestoreFromSaveData(playerState.inventory);
                }

                if (loadout != null && playerState.weaponRuntime != null && loadout.Current?.State != null)
                {
                    playerState.weaponRuntime.RestoreTo(loadout.Current.State);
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
