using System;
using System.Collections.Generic;
using PFE.Data;
using PFE.Systems.Trade;
using UnityEngine;

namespace PFE.Systems.Map.Serialization
{
    /// <summary>
    /// Root save data structure for the entire world.
    /// Contains all room snapshots, player state, and world metadata.
    /// </summary>
    [Serializable]
    public class WorldSaveData
    {
        // Save metadata
        public string saveId;
        public long timestamp;  // Unix timestamp
        public string saveVersion = "1.0";
        public int saveFormatVersion = 1;
        public int gameVersion;
        public bool isDegraded;

        // World bounds
        public int minX;
        public int minY;
        public int minZ;
        public int maxX;
        public int maxY;
        public int maxZ;

        // Current room
        public int currentRoomX;
        public int currentRoomY;
        public int currentRoomZ;

        // All rooms in the main grid
        public RoomStateSnapshot[] rooms;

        // Special rooms (probation, boss, etc.)
        public SpecialRoomEntry[] specialRooms;

        // Player state
        public PlayerStateSnapshot player;

        // World metadata
        public string worldSeed;
        public bool isRandomWorld;
        public int playTime;  // Seconds

        /// <summary>
        /// The run's difficulty setting — AS3 <c>Game.save</c>'s <c>_loc1_.dif = this.globalDif</c>
        /// (<c>Game.as:99</c>), restored by <c>Game.load</c> (<c>:183-190</c>).
        ///
        /// <para><b><see cref="PFE.Systems.Campaign.GlobalDifficulty.NotSaved"/> means "absent", not
        /// 0.</b> A pre-v2 file has no <c>dif</c> key at all, and 0 is a legitimate Very easy run, so the
        /// default has to be distinguishable from every real value. <c>V1ToV2SaveMigrator</c> resolves
        /// it to Normal the way the oracle's <c>else</c> arm does.</para>
        /// </summary>
        public int dif = PFE.Systems.Campaign.GlobalDifficulty.NotSaved;

        /// <summary>
        /// The run's optional-rule bitset — the six new-game checkboxes
        /// (<c>PFE.UI.MainMenu.NewGameRuleFlags</c>), interpreted by
        /// <see cref="PFE.Systems.Campaign.RunRules"/>.
        ///
        /// <para><b>One integer instead of the oracle's five scattered fields.</b> AS3 persists
        /// <c>hardInv</c> on the world block (<c>World.as:1645</c>) and
        /// <c>hardcore</c>/<c>rndpump</c>/<c>xpDelta</c>/<c>levelSkAdd</c> on the character block
        /// (<c>Pers.as:735-742</c>). All five are decided once at the menu and never change mid-run, so
        /// the port keeps them as one bitset on the world block, where a load can restore them before
        /// the player is built.</para>
        ///
        /// <para><b>No migration needed, and that is not an accident.</b> A save written before the
        /// rules existed has no key here, <c>JsonUtility</c> leaves it at 0, and 0 is
        /// <c>NewGameRuleFlags.None</c> — which is exactly the state such a run was played in. Unlike
        /// <see cref="dif"/>, 0 is not a meaningful choice that has to be told apart from "absent".</para>
        /// </summary>
        public int ruleFlags;

        // ---- Campaign state (AS3 Game.save / LandAct.save, Game.as:86-309 / LandAct.as:267-301) ----
        //
        // Without these the descent is lost on reload: `landStage` resets to 0, every `openland` and
        // `passed` is forgotten, and the checkpoint the player reached stops existing. The DTO already
        // existed on LandRuntimeStateRegistry — it was simply never serialised into a save file.
        //
        // `landStates` is the per-land runtime block (stage / upStage / lastCpCode / access / visited /
        // passed). The trigger table is flattened into parallel arrays because Unity's JsonUtility cannot
        // serialise a Dictionary.
        public PFE.Systems.Campaign.LandRuntimeStateSaveData[] landStates;

        /// <summary>Trigger keys. Parallel to <see cref="triggerValues"/> / <see cref="triggerStrings"/> /
        /// <see cref="triggerKinds"/>.</summary>
        public string[] triggerNames;

        /// <summary>The numeric payload of each trigger. Retained for the legacy format (a save written
        /// before <see cref="triggerKinds"/> existed has only names + values) and for the int arm.</summary>
        public int[] triggerValues;

        /// <summary>
        /// Per-trigger kind: <c>0</c> unset, <c>1</c> int, <c>2</c> string. <b>Null means a legacy save</b>
        /// written when the table was int-only, in which case every entry reads as
        /// <c>TriggerValue.FromInt(triggerValues[i])</c>. This is the <see cref="hasCheckpoint"/> pattern:
        /// an older save must read as a coherent old state, not as a new state full of zeroes.
        /// </summary>
        public int[] triggerKinds;

        /// <summary>The string payload of each trigger (<c>""</c> for a non-string entry). Added because
        /// the oracle's table stores <c>"wait"</c> and quest <c>@set</c> values
        /// (<c>NPC.as:591</c>, <c>Quest.as:332</c>) that an <c>int[]</c> cannot carry.</summary>
        public string[] triggerStrings;

        public string campaignLandId;
        public string campaignMissionId;

        /// <summary>
        /// Quest runtime states — added in format v3. Before it a reload forgot every quest, so an
        /// objective the player had finished came back active and a finished quest could be re-offered.
        /// </summary>
        public List<QuestSaveEntry> quests;

        /// <summary>
        /// Vendor stock — added in format v3. Before it every trader restocked from scratch on load, so
        /// anything bought came back and anything sold vanished.
        /// </summary>
        public List<VendorSaveEntry> vendors;

        // The current checkpoint — AS3 pers.currentCP / currentCPCode. A flat set of fields rather than the
        // CampaignManager.CheckpointRecord struct so an older save without it reads back as "no checkpoint"
        // rather than as a struct of zeros that would look like a real checkpoint at (0,0,0).
        public bool hasCheckpoint;
        public string checkpointLandId;
        public int checkpointRoomX;
        public int checkpointRoomY;
        public int checkpointRoomZ;
        public string checkpointCode;

        // Mod tracking - records which mods were active when this save was created
        public ModSaveMetadata modMetadata;

        /// <summary>
        /// The camp vault's weapon and armour instances — <see cref="VaultSaveData"/>. <c>null</c>
        /// means the save predates the vault (a pre-feature file has no key here, and
        /// <c>JsonUtility</c> leaves the absent key at null), in which case a load must leave the live
        /// box alone; the stackable half of the vault rides the inventory snapshot as per-item
        /// <c>vaultQuantity</c> counts, exactly as in the Oracle's <c>Invent.save</c>
        /// (<c>Invent.as:1795-1833</c>).
        /// </summary>
        public VaultSaveData vault;

        /// <summary>
        /// Create save data from a LandMap.
        /// </summary>
        public static WorldSaveData CreateFromMap(LandMap landMap, PlayerStateSnapshot playerState)
        {
            if (landMap == null)
            {
                Debug.LogError("Cannot create save data from null map");
                return null;
            }

            var saveData = new WorldSaveData
            {
                saveId = Guid.NewGuid().ToString(),
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                gameVersion = 1,  // TODO: Get from game config
                minX = landMap.minBounds.x,
                minY = landMap.minBounds.y,
                minZ = landMap.minBounds.z,
                maxX = landMap.maxBounds.x,
                maxY = landMap.maxBounds.y,
                maxZ = landMap.maxBounds.z,
                currentRoomX = landMap.GetCurrentPosition().x,
                currentRoomY = landMap.GetCurrentPosition().y,
                currentRoomZ = landMap.GetCurrentPosition().z,
                player = playerState,

                // worldSeed / isRandomWorld / playTime are world metadata rather than map content, and
                // this static cannot see the seed service or the clock. SaveManager stamps them in
                // CaptureWorldMetadata on the way out. They used to be literals here ("" / true / 0),
                // which is why a reload always reported a fresh world.

                // AS3 Game.as:99 — `_loc1_.dif = this.globalDif`. Stamped here rather than at the call
                // site so every writer (named slot, quick save, checkpoint autosave) carries it.
                dif = PFE.Systems.Campaign.GlobalDifficulty.Value,

                // The six optional rules, stamped for the same reason: every writer (named slot, quick
                // save, checkpoint autosave, the hardcore death save) must carry the run's rules, or a
                // reload would come back with a normal death and a normal bag.
                ruleFlags = PFE.Systems.Campaign.RunRules.Value,

                // A save is written in the CURRENT format. Without this the field would keep its declared
                // 1 and every fresh save would be run through the v1→v2 migrator on load, which would
                // overwrite the real difficulty with the migration default.
                saveFormatVersion = SaveMigrationChain.CurrentFormatVersion
            };

            // Serialize all rooms
            var allRooms = new List<RoomStateSnapshot>();
            foreach (var room in landMap.GetAllRooms())
            {
                var snapshot = RoomStateSnapshot.CreateFromRoom(room);
                if (snapshot != null)
                {
                    allRooms.Add(snapshot);
                }
            }
            saveData.rooms = allRooms.ToArray();

            // Special (prob) rooms live in their own store, keyed by prob id, and used to be dropped
            // here — a probation room's tiles, loot and opened state reset on every reload while the
            // main grid came back. The store is two dictionaries deep, so it is flattened to one entry
            // per room; the position travels inside the room snapshot.
            var specialEntries = new List<SpecialRoomEntry>();
            landMap.ForEachSpecialRoom((probId, position, room) =>
            {
                RoomStateSnapshot snapshot = RoomStateSnapshot.CreateFromRoom(room);
                if (snapshot == null) return;
                specialEntries.Add(new SpecialRoomEntry { probId = probId, room = snapshot });
            });
            saveData.specialRooms = specialEntries.ToArray();

            return saveData;
        }

        /// <summary>
        /// Restore a LandMap from this save data.
        /// Note: This requires an initialized LandMap and will populate it with saved data.
        /// </summary>
        public void RestoreToMap(LandMap landMap)
        {
            if (landMap == null)
            {
                Debug.LogError("Cannot restore save data to null map");
                return;
            }

            // Set bounds
            landMap.Initialize(
                new Vector3Int(minX, minY, minZ),
                new Vector3Int(maxX, maxY, maxZ)
            );

            // Restore all rooms
            if (rooms != null)
            {
                foreach (var roomSnapshot in rooms)
                {
                    if (roomSnapshot != null)
                    {
                        // Create or update room at position
                        RoomInstance room = landMap.GetRoom(roomSnapshot.landPosition);
                        if (room == null)
                        {
                            room = new RoomInstance
                            {
                                id = roomSnapshot.roomId,
                                templateId = roomSnapshot.templateId,
                                landPosition = roomSnapshot.landPosition
                            };
                            room.InitializeTiles();
                            landMap.AddRoom(room, roomSnapshot.landPosition);
                        }

                        roomSnapshot.RestoreToRoom(room);
                    }
                }
            }

            // Restore current room
            Vector3Int currentPos = new Vector3Int(currentRoomX, currentRoomY, currentRoomZ);
            landMap.SwitchRoom(currentPos);

            // Special rooms come back into their own store rather than the main grid: a prob room
            // shares a coordinate with the cell the door was in, and adding it as a normal room would
            // make the incumbent win and drop it (see LandMap.AddRoom).
            if (specialRooms != null)
            {
                foreach (SpecialRoomEntry entry in specialRooms)
                {
                    if (entry == null || entry.room == null || string.IsNullOrEmpty(entry.probId)) continue;

                    Vector3Int position = entry.room.landPosition;
                    var room = new RoomInstance
                    {
                        id = entry.room.roomId,
                        templateId = entry.room.templateId,
                        landPosition = position
                    };
                    room.InitializeTiles();
                    landMap.AddSpecialRoom(entry.probId, room, position);
                    entry.room.RestoreToRoom(room);
                }
            }
        }

        /// <summary>
        /// Get save file name for this save data.
        /// </summary>
        public string GetSaveFileName()
        {
            return $"save_{saveId}.json";
        }

        /// <summary>
        /// Get display name for this save.
        /// </summary>
        public string GetDisplayName()
        {
            DateTime saveTime = DateTimeOffset.FromUnixTimeSeconds(timestamp).LocalDateTime;
            return $"Save {saveId.Substring(0, 8)} - {saveTime:yyyy-MM-dd HH:mm}";
        }
    }

    /// <summary>
    /// Entry for special rooms (probation, boss, etc.).
    /// </summary>
    [Serializable]
    public class SpecialRoomEntry
    {
        public string probId;
        public RoomStateSnapshot room;
    }

    /// <summary>
    /// Player state snapshot.
    /// </summary>
    [Serializable]
    public class PlayerStateSnapshot
    {
        // Position
        public float posX;
        public float posY;
        public int roomX;
        public int roomY;
        public int roomZ;

        // State
        public float health;
        public float maxHealth;
        public int level;
        public float experience;

        // RPG progression and stats
        public PFE.Systems.RPG.RPGSaveData rpgStats;

        // Inventory state
        public PFE.Systems.Inventory.GameInventorySaveData inventory;

        // Equipped items
        public string equippedWeaponId = "";
        public string equippedArmorId = "";

        // Equipped weapon runtime state (integer ticks!)
        public PFE.Systems.Weapons.WeaponRuntimeSaveData weaponRuntime;

        /// <summary>
        /// The companion — AS3 <c>Pers</c>'s <c>pet</c> and <c>owlhp</c> fields (<c>Pers.as:753-755</c>,
        /// <c>:617-620</c>) plus <c>gg.currentPet</c>/<c>gg.noPet</c>/<c>gg.retPet</c>.
        ///
        /// <para><b>Null means "no pet system in this save", not "no pet out".</b> A save written before
        /// the pets landed has no key here, and the loader must leave the companion at its defaults
        /// rather than overwrite a live pet with an empty record. An <i>empty</i>
        /// <see cref="PFE.Entities.Pets.PetSaveData"/> is the "nothing summoned" answer.</para>
        /// </summary>
        public PFE.Entities.Pets.PetSaveData pets;

        /// <summary>
        /// The name the player was given. Added after format v3, so a save written before this has no
        /// key and the loader sees <c>null</c> — which it must treat as "this save knows no name",
        /// not as "the name is empty".
        ///
        /// <para><b>Why a string and not part of <c>rpgStats</c>.</b> The name is not progression: it
        /// never changes with a level, it belongs to the character rather than to the run, and the
        /// roster split will move it into its own file. Keeping it at the snapshot's top level is the
        /// shape that survives that move.</para>
        /// </summary>
        public string characterName;

        /// <summary>
        /// The body the player chose. <c>null</c> means the save predates identity (or the character
        /// was never customised), and the loader must leave the live appearance alone rather than
        /// stamping a default over a pony the player is already wearing.
        ///
        /// <para><b>These two fields do NOT bump <c>SaveMigrationChain.CurrentFormatVersion</c>.</b>
        /// Saves are <c>JsonUtility</c>, which leaves an absent key at its type default, so a v3 save
        /// loads with both fields null and the loader reads that as "no identity recorded" — exactly
        /// the state a migrator would have produced. Bumping the version instead would require a
        /// <c>V3ToV4</c> migrator that does nothing, and <c>SaveMigrationChain.Migrate</c> <i>throws</i>
        /// on a version with no registered migrator, so an unregistered bump turns every existing save
        /// into a load failure.</para>
        /// </summary>
        public PFE.Character.CharacterAppearanceSaveData appearance;

        /// <summary>
        /// The live counters — radiation, the wound/stun state and the active timed effects.
        ///
        /// <para><b><c>null</c> means "this save carries no runtime state", not "the player was
        /// clean".</b> A file written before this block existed has no key here, and the loader must
        /// leave the live player alone rather than curing their radiation on load. An <i>empty</i>
        /// <see cref="PlayerRuntimeSaveData"/> is the "nothing was active" answer, and
        /// <see cref="PlayerRuntimeSaveCodec.IsEmpty"/> is what keeps a save from writing the block for
        /// a player who has nothing to record — otherwise the two cases would be indistinguishable the
        /// moment the feature shipped.</para>
        /// </summary>
        public PlayerRuntimeSaveData runtime;

        /// <summary>
        /// Create snapshot from player controller.
        /// TODO: Implement when player controller exists.
        /// </summary>
        public static PlayerStateSnapshot CreateFromPlayer()
        {
            return new PlayerStateSnapshot
            {
                posX = 0,
                posY = 0,
                roomX = 0,
                roomY = 0,
                roomZ = 0,
                health = 100,
                maxHealth = 100,
                level = 1,
                experience = 0
            };
        }

        /// <summary>
        /// Get position as Vector2.
        /// </summary>
        public Vector2 GetPosition()
        {
            return new Vector2(posX, posY);
        }

        /// <summary>
        /// Get room position as Vector3Int.
        /// </summary>
        public Vector3Int GetRoomPosition()
        {
            return new Vector3Int(roomX, roomY, roomZ);
        }
    }

    /// <summary>One quest's runtime state, as saved. Added in format v3.</summary>
    [Serializable]
    public class QuestSaveEntry
    {
        public string questId;
        public int state;
        public QuestSubSaveEntry[] subs;
    }

    /// <summary>One sub-objective of a saved quest. Added in format v3.</summary>
    [Serializable]
    public class QuestSubSaveEntry
    {
        public string subId;
        public int state;
        public int est;
        public int gived;
        public bool invis;
    }

    /// <summary>
    /// One vendor's stock rows, as saved. The registry keys vendors by id, which JsonUtility cannot
    /// serialise, so the map is flattened to a list of these.
    /// </summary>
    [Serializable]
    public class VendorSaveEntry
    {
        public string vendorId;
        public VendorStockSave[] rows;
    }

    /// <summary>
    /// The vendor block's mapping: <see cref="PFE.Systems.Trade.VendorRegistry"/> keys its shelves by id,
    /// which JsonUtility cannot carry, so the file holds a flat list instead.
    ///
    /// <para><b>Why it lives here and not in <c>CampaignManager</c>.</b> The same reason
    /// <c>TriggerTableCodec</c> does: a shelf cannot be built offline — <c>VendorDefinition</c> is a
    /// <c>ScriptableObject</c> — so a transform buried in the manager would never be exercised by a test,
    /// and the flattening is exactly the part that silently loses rows.</para>
    /// </summary>
    public static class VendorSaveTable
    {
        /// <summary>Flatten the registry's payload into the file's list form.</summary>
        public static List<VendorSaveEntry> Flatten(Dictionary<string, List<VendorStockSave>> payload)
        {
            var entries = new List<VendorSaveEntry>();
            if (payload == null) return entries;

            foreach (KeyValuePair<string, List<VendorStockSave>> pair in payload)
            {
                entries.Add(new VendorSaveEntry
                {
                    vendorId = pair.Key,
                    rows = pair.Value != null ? pair.Value.ToArray() : Array.Empty<VendorStockSave>(),
                });
            }

            return entries;
        }

        /// <summary>Rebuild the registry's payload from the file's list form.</summary>
        public static Dictionary<string, List<VendorStockSave>> Unflatten(List<VendorSaveEntry> entries)
        {
            var payload = new Dictionary<string, List<VendorStockSave>>(StringComparer.Ordinal);
            if (entries == null) return payload;

            for (int i = 0; i < entries.Count; i++)
            {
                VendorSaveEntry entry = entries[i];
                if (entry == null || string.IsNullOrEmpty(entry.vendorId)) continue;

                payload[entry.vendorId] = entry.rows != null
                    ? new List<VendorStockSave>(entry.rows)
                    : new List<VendorStockSave>();
            }

            return payload;
        }
    }
}
