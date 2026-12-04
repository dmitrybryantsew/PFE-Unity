using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using PFE.Data;
using PFE.Data.Definitions;
using PFE.Systems.Inventory;
using PFE.Systems.Map;
using PFE.Systems.Map.Serialization;
using PFE.Systems.RPG;
using PFE.Systems.Weapons;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Map.Serialization
{
    [TestFixture]
    public class P3SaveLoadTests
    {
        [Test]
        public void SaveLoad_RoundTrip_PreservesAllState()
        {
            var original = new WorldSaveData
            {
                saveId = "test_roundtrip",
                timestamp = 1700000000L,
                saveVersion = "1.0",
                saveFormatVersion = 1,
                minX = 0, minY = 0, minZ = 0,
                maxX = 5, maxY = 5, maxZ = 0,
                currentRoomX = 2, currentRoomY = 3, currentRoomZ = 0,
                player = new PlayerStateSnapshot
                {
                    posX = 120.5f,
                    posY = 240.0f,
                    roomX = 2,
                    roomY = 3,
                    roomZ = 0,
                    health = 85f,
                    maxHealth = 120f,
                    level = 5,
                    experience = 1450f,
                    equippedWeaponId = "pistol_10mm",
                    equippedArmorId = "vault_suit",
                    rpgStats = new RPGSaveData
                    {
                        level = 5,
                        xp = 1450,
                        skillPoints = 3,
                        perkPoints = 1,
                        maxHp = 120f,
                        maxMana = 80f,
                        organMaxHp = 100f,
                        headHp = 95f,
                        torsHp = 110f,
                        legsHp = 105f,
                        bloodHp = 100f,
                        manaHp = 80f,
                        skills = new List<RPGSaveData.SkillSaveData>
                        {
                            new RPGSaveData.SkillSaveData("small_guns", 45),
                            new RPGSaveData.SkillSaveData("lockpick", 30)
                        },
                        perks = new List<RPGSaveData.PerkSaveData>
                        {
                            new RPGSaveData.PerkSaveData("quick_reload", 1)
                        }
                    },
                    inventory = new GameInventorySaveData
                    {
                        currentWeaponId = "pistol_10mm",
                        currentArmorId = "vault_suit",
                        categoryMass = new float[] { 0f, 2.5f, 5.0f, 10.0f },
                        weapons = new List<GameWeaponSaveData>
                        {
                            new GameWeaponSaveData
                            {
                                weaponId = "pistol_10mm",
                                currentHealth = 90f,
                                currentAmmo = 8,
                                loadedAmmoType = "ammo_10mm",
                                respect = 0,
                                variant = 1
                            }
                        },
                        armors = new List<GameArmorSaveData>
                        {
                            new GameArmorSaveData
                            {
                                armorId = "vault_suit",
                                currentHealth = 100f,
                                level = 0
                            }
                        },
                        items = new List<GameItemSaveData>
                        {
                            new GameItemSaveData
                            {
                                itemId = "ammo_10mm",
                                quantity = 50,
                                condition = 1f,
                                variant = 0,
                                healthMultiplier = 1f,
                                newStatus = 0,
                                acquisitionTimestamp = 1700000000000L,
                                vaultQuantity = 0
                            }
                        },
                        favoriteSlots = new List<GameInventorySaveData.FavoriteSlotSaveEntry>
                        {
                            new GameInventorySaveData.FavoriteSlotSaveEntry { itemId = "pistol_10mm", slot = 0 }
                        }
                    },
                    weaponRuntime = new WeaponRuntimeSaveData
                    {
                        weaponId = "pistol_10mm",
                        currentAmmo = 8,
                        currentDurability = 90,
                        jammed = false,
                        kolShoot = 12,
                        tAttack = 0,
                        tReload = 30, // Mid-reload tick count
                        tPrep = 0,
                        tRet = 2,
                        tRech = 0,
                        tRel = 0,
                        tShoot = 0,
                        tAuto = 0,
                        pow = 0,
                        rotUp = 1.5f
                    }
                }
            };

            string json = WorldSerializer.SerializeToJson(original);
            Assert.IsNotNull(json);

            var loaded = WorldDeserializer.DeserializeFromJson(json);
            Assert.IsNotNull(loaded);

            Assert.AreEqual(original.saveId, loaded.saveId);
            // The original is deliberately written as a v1 file, but DeserializeFromJson runs the
            // migration chain — a loaded save always comes back at CurrentFormatVersion. The literal
            // 1 here pinned the pre-v2 contract and broke the moment v2 landed (same lesson as
            // SaveMigration_V0ToV1 below).
            Assert.AreEqual(SaveMigrationChain.CurrentFormatVersion, loaded.saveFormatVersion);
            Assert.AreEqual(original.player.posX, loaded.player.posX);
            Assert.AreEqual(original.player.posY, loaded.player.posY);
            Assert.AreEqual(original.player.equippedWeaponId, loaded.player.equippedWeaponId);
            Assert.AreEqual(original.player.equippedArmorId, loaded.player.equippedArmorId);

            // RPG stats verification
            Assert.IsNotNull(loaded.player.rpgStats);
            Assert.AreEqual(5, loaded.player.rpgStats.level);
            Assert.AreEqual(1450, loaded.player.rpgStats.xp);
            Assert.AreEqual(2, loaded.player.rpgStats.skills.Count);
            Assert.AreEqual("small_guns", loaded.player.rpgStats.skills[0].skillId);
            Assert.AreEqual(45, loaded.player.rpgStats.skills[0].level);

            // Inventory verification
            Assert.IsNotNull(loaded.player.inventory);
            Assert.AreEqual(1, loaded.player.inventory.weapons.Count);
            Assert.AreEqual("pistol_10mm", loaded.player.inventory.weapons[0].weaponId);
            Assert.AreEqual(8, loaded.player.inventory.weapons[0].currentAmmo);
            Assert.AreEqual(1, loaded.player.inventory.armors.Count);
            Assert.AreEqual(1, loaded.player.inventory.items.Count);
            Assert.AreEqual(50, loaded.player.inventory.items[0].quantity);

            // Weapon runtime tick timers
            Assert.IsNotNull(loaded.player.weaponRuntime);
            Assert.AreEqual(30, loaded.player.weaponRuntime.tReload);
            Assert.AreEqual(2, loaded.player.weaponRuntime.tRet);
            Assert.AreEqual(8, loaded.player.weaponRuntime.currentAmmo);
            Assert.AreEqual(1.5f, loaded.player.weaponRuntime.rotUp);
        }

        [Test]
        public void WeaponReloadExploit_PreservesReloadTicksAcrossSave()
        {
            // Scenario: Player begins reload (45 ticks remaining at 30 Hz).
            // Saves mid-reload.
            var runtimeData = new WeaponRuntimeSaveData
            {
                weaponId = "shotgun",
                currentAmmo = 0,
                currentDurability = 100,
                tReload = 45, // 45 frames left
                jammed = false
            };

            var save = new WorldSaveData
            {
                saveId = "reload_exploit_test",
                timestamp = 1000,
                saveFormatVersion = 1,
                minX = 0, minY = 0, minZ = 0, maxX = 1, maxY = 1, maxZ = 0,
                player = new PlayerStateSnapshot
                {
                    weaponRuntime = runtimeData
                }
            };

            string json = WorldSerializer.SerializeToJson(save);
            var loaded = WorldDeserializer.DeserializeFromJson(json);

            Assert.IsNotNull(loaded.player.weaponRuntime);
            Assert.AreEqual(45, loaded.player.weaponRuntime.tReload, "Reload ticks MUST NOT be cleared on save/load");
            Assert.AreEqual(0, loaded.player.weaponRuntime.currentAmmo, "Ammo MUST NOT be prematurely refilled");
        }

        [Test]
        public void DestroyedTiles_PersistAndRestore()
        {
            var room = new RoomInstance
            {
                id = "r_01_01",
                templateId = "test_room",
                width = 10,
                height = 10
            };
            room.InitializeTiles();

            // Place a solid wall tile at (3, 4)
            room.tiles[3, 4] = new TileData
            {
                gridPosition = new Vector2Int(3, 4),
                physicsType = TilePhysicsType.Wall,
                indestructible = false,
                hitPoints = 100
            };

            // Destroy it
            room.tiles[3, 4].Destroy();
            Assert.IsTrue(room.tiles[3, 4].IsDestroyed());
            Assert.AreEqual(TilePhysicsType.Air, room.tiles[3, 4].physicsType);

            // Snapshot
            var snapshot = RoomStateSnapshot.CreateFromRoom(room);
            Assert.IsNotNull(snapshot.destroyedTiles);
            Assert.IsTrue(Array.Exists(snapshot.destroyedTiles, c => c == new Vector2Int(3, 4)));

            // Fresh room with same template
            var freshRoom = new RoomInstance
            {
                id = "r_01_01",
                templateId = "test_room",
                width = 10,
                height = 10
            };
            freshRoom.InitializeTiles();
            freshRoom.tiles[3, 4] = new TileData
            {
                gridPosition = new Vector2Int(3, 4),
                physicsType = TilePhysicsType.Wall,
                indestructible = false,
                hitPoints = 100
            };

            // Restore snapshot
            snapshot.RestoreToRoom(freshRoom);

            Assert.AreEqual(TilePhysicsType.Air, freshRoom.tiles[3, 4].physicsType);
            Assert.IsTrue(freshRoom.tiles[3, 4].IsDestroyed());
        }

        [Test]
        public void TolerantModLoading_MissingModLogsWarning_DoesNotCrash()
        {
            var meta = new ModSaveMetadata
            {
                gameVersion = "1.0",
                contentSchemaVersion = 1,
                activeMods = new List<ModSaveMetadata.ModSaveEntry>
                {
                    new ModSaveMetadata.ModSaveEntry
                    {
                        modId = "heavy_weapons_pack",
                        version = "1.2.0",
                        isCosmeticOnly = false,
                        contentHash = "hash123"
                    }
                }
            };

            var emptyRegistry = new ContentRegistry();
            var warnings = meta.ValidateCompatibility(emptyRegistry);

            Assert.AreEqual(1, warnings.Count);
            StringAssert.Contains("Missing mod: heavy_weapons_pack", warnings[0]);
        }

        [Test]
        public void SaveMigration_V0ToV1()
        {
            var legacyV0Save = new WorldSaveData
            {
                saveId = "legacy_save",
                timestamp = 500,
                saveFormatVersion = 0, // Unversioned legacy
                minX = 0, minY = 0, minZ = 0, maxX = 1, maxY = 1, maxZ = 0,
                player = new PlayerStateSnapshot
                {
                    level = 3,
                    experience = 450f,
                    health = 80f,
                    maxHealth = 100f
                }
            };

            var chain = new SaveMigrationChain();
            var migrated = chain.Migrate(legacyV0Save);

            // The chain runs to the CURRENT format, not one step. Asserting the literal 1 here pinned
            // the wrong thing: it broke the moment v2 landed, and it never said which version the chain
            // was supposed to reach.
            Assert.AreEqual(SaveMigrationChain.CurrentFormatVersion, migrated.saveFormatVersion);
            Assert.IsNotNull(migrated.player.rpgStats);
            Assert.AreEqual(3, migrated.player.rpgStats.level);
            Assert.AreEqual(450, migrated.player.rpgStats.xp);
            Assert.IsNotNull(migrated.player.inventory);
        }

        /// <summary>
        /// A save written before <c>dif</c> existed must come back at <b>Normal</b> — AS3's
        /// <c>else globalDif = 2</c> arm (<c>Game.as:183-190</c>) — and specifically <b>not</b> at Very
        /// easy, which is what a plain <c>int</c> default of 0 would have produced.
        /// </summary>
        [Test]
        public void SaveMigration_V1ToV2_GivesAnAbsentDifficultyNormal()
        {
            var v1Save = new WorldSaveData
            {
                saveId = "v1_save",
                timestamp = 700,
                saveFormatVersion = 1,
                minX = 0, minY = 0, minZ = 0, maxX = 1, maxY = 1, maxZ = 0,
                player = new PlayerStateSnapshot { level = 1, health = 100f, maxHealth = 100f }
            };

            // A v1 file cannot carry dif at all, so the field holds its sentinel.
            Assert.AreEqual(PFE.Systems.Campaign.GlobalDifficulty.NotSaved, v1Save.dif);

            var migrated = new SaveMigrationChain().Migrate(v1Save);

            // The chain runs to the CURRENT format, not one step — asserting the literal 2 here broke
            // the moment v3 landed and said nothing about what the chain was supposed to reach.
            Assert.AreEqual(SaveMigrationChain.CurrentFormatVersion, migrated.saveFormatVersion);
            Assert.AreEqual(PFE.Systems.Campaign.GlobalDifficulty.Default, migrated.dif);
            Assert.AreEqual(2, migrated.dif, "Normal is 2 — an absent dif must not become Very easy (0).");
        }

        /// <summary>
        /// v2 predates the quest table, the vendor shelves and the special-room store. A migrated file
        /// must come out with those blocks <b>present and empty</b> rather than null: an empty block is
        /// the "nothing was recorded" answer the load path acts on, while a null one means "this file is
        /// from a version that did not have the feature" and leaves the loader to guess.
        /// </summary>
        [Test]
        public void SaveMigration_V2ToV3_GivesTheNewBlocksEmptyDefaults()
        {
            var v2Save = new WorldSaveData
            {
                saveId = "v2_save",
                timestamp = 900,
                saveFormatVersion = 2,
                dif = PFE.Systems.Campaign.GlobalDifficulty.Default,
            };

            var migrated = new SaveMigrationChain().Migrate(v2Save);

            Assert.AreEqual(3, migrated.saveFormatVersion);
            Assert.IsNotNull(migrated.quests, "the quest block is null after migration");
            Assert.AreEqual(0, migrated.quests.Count);
            Assert.IsNotNull(migrated.vendors, "the vendor block is null after migration");
            Assert.AreEqual(0, migrated.vendors.Count);
            Assert.IsNotNull(migrated.specialRooms, "the special-room store is null after migration");
            Assert.AreEqual(0, migrated.specialRooms.Length);
        }

        /// <summary>
        /// A quest the player had started must come back with the same state and the same per-objective
        /// flags. Before v3 nothing carried them, so a reload re-offered finished quests.
        /// </summary>
        [Test]
        public void QuestSave_RoundTripsThroughTheDtos()
        {
            var manager = new PFE.Systems.Campaign.CampaignManager();

            var saved = new List<QuestSaveEntry>
            {
                new QuestSaveEntry
                {
                    questId = "quest_a",
                    state = 1,
                    subs = new[]
                    {
                        new QuestSubSaveEntry { subId = "kill_3", state = 2, est = 1, gived = 3, invis = true },
                        new QuestSubSaveEntry { subId = "talk", state = 0, est = 0, gived = 0, invis = false },
                    }
                },
                new QuestSaveEntry { questId = "quest_done", state = 3, subs = Array.Empty<QuestSubSaveEntry>() },
            };

            manager.RestoreQuestSave(saved);
            List<QuestSaveEntry> captured = manager.CaptureQuestSave();

            Assert.AreEqual(2, captured.Count);

            QuestSaveEntry questA = captured.Find(e => e.questId == "quest_a");
            Assert.NotNull(questA, "quest_a did not survive the round trip");
            Assert.AreEqual(1, questA.state);
            Assert.AreEqual(2, questA.subs.Length);
            Assert.AreEqual("kill_3", questA.subs[0].subId);
            Assert.AreEqual(2, questA.subs[0].state);
            Assert.AreEqual(3, questA.subs[0].gived);
            Assert.IsTrue(questA.subs[0].invis, "a hidden sub-objective came back visible");

            Assert.IsTrue(manager.TryGetQuestRuntime("quest_done", out PFE.Systems.Campaign.QuestRuntimeState done));
            Assert.AreEqual(3, done.State);
        }

        /// <summary>
        /// The control for the round trip: a quest that is live but absent from the file must not
        /// survive the load. Without this the test above would pass for a restore that merely merged.
        /// </summary>
        [Test]
        public void QuestSave_RestoreDropsAQuestTheFileDoesNotCarry()
        {
            var manager = new PFE.Systems.Campaign.CampaignManager();
            manager.RestoreQuestSave(new List<QuestSaveEntry>
            {
                new QuestSaveEntry { questId = "stale", state = 1 }
            });
            Assert.IsTrue(manager.TryGetQuestRuntime("stale", out _), "fixture: the stale quest never landed");

            manager.RestoreQuestSave(new List<QuestSaveEntry>
            {
                new QuestSaveEntry { questId = "fresh", state = 1 }
            });

            Assert.IsFalse(manager.TryGetQuestRuntime("stale", out _),
                "a quest absent from the save survived the load");
            Assert.IsTrue(manager.TryGetQuestRuntime("fresh", out _));
        }

        /// <summary>
        /// A probation room lives in <see cref="LandMap"/>'s second store, keyed by prob id. The save used
        /// to drop that store entirely — the main grid came back and every prob room's tiles, doors and
        /// loot reset, which reads as a room that was never visited.
        /// </summary>
        [Test]
        public void WorldSaveData_SpecialRooms_SurviveTheRoundTrip()
        {
            var sourceMap = new LandMap();
            sourceMap.Initialize(new Vector3Int(0, 0, 0), new Vector3Int(5, 5, 2));

            var probRoom = new RoomInstance
            {
                id = "prob_room_1",
                templateId = "template_prob",
                landPosition = new Vector3Int(1, 1, 1)
            };
            probRoom.InitializeTiles();
            probRoom.tiles[3, 3].physicsType = TilePhysicsType.Wall;
            sourceMap.AddSpecialRoom("prob_door_a", probRoom, probRoom.landPosition);

            WorldSaveData saveData = WorldSaveData.CreateFromMap(sourceMap, new PlayerStateSnapshot());

            Assert.NotNull(saveData.specialRooms);
            Assert.AreEqual(1, saveData.specialRooms.Length, "the prob room never reached the save file");
            Assert.AreEqual("prob_door_a", saveData.specialRooms[0].probId);

            var newMap = new LandMap();
            newMap.Initialize(new Vector3Int(0, 0, 0), new Vector3Int(5, 5, 2));
            saveData.RestoreToMap(newMap);

            RoomInstance restored = newMap.GetSpecialRoom("prob_door_a", new Vector3Int(1, 1, 1));
            Assert.NotNull(restored, "the prob room did not come back into the special-room store");
            Assert.AreEqual("prob_room_1", restored.id);
            Assert.AreEqual(TilePhysicsType.Wall, restored.tiles[3, 3].physicsType,
                "the prob room came back empty — its tiles were not restored");
        }

        /// <summary>
        /// A trader's shelf must reach the save file with its rows and its stock counts. The registry
        /// keys shelves by id, which JsonUtility cannot carry, so the file holds a flat list — this is
        /// that mapping, both directions.
        ///
        /// <para>It runs over the payload rather than over a live <c>VendorRuntime</c> because
        /// <c>VendorDefinition</c> is a <c>ScriptableObject</c>, and constructing one is an ECall that the
        /// offline wall cannot make. The mapping is what loses rows when it is wrong.</para>
        /// </summary>
        [Test]
        public void VendorSave_FlatteningKeepsEveryShelfAndItsRows()
        {
            var payload = new Dictionary<string, List<PFE.Systems.Trade.VendorStockSave>>
            {
                ["trader_a"] = new List<PFE.Systems.Trade.VendorStockSave>
                {
                    new PFE.Systems.Trade.VendorStockSave { id = "pistol_10mm", tip = "weapon", kol = 4 },
                    new PFE.Systems.Trade.VendorStockSave { id = "stimpak", tip = "med", kol = 7 },
                },
                ["trader_b"] = new List<PFE.Systems.Trade.VendorStockSave>(),
            };

            List<VendorSaveEntry> entries = VendorSaveTable.Flatten(payload);

            Assert.AreEqual(2, entries.Count, "a shelf was dropped on the way into the save");
            VendorSaveEntry traderA = entries.Find(e => e.vendorId == "trader_a");
            Assert.NotNull(traderA);
            Assert.AreEqual(2, traderA.rows.Length);
            Assert.AreEqual("pistol_10mm", traderA.rows[0].id);
            Assert.AreEqual(4, traderA.rows[0].kol, "the stock count did not survive the flattening");

            Dictionary<string, List<PFE.Systems.Trade.VendorStockSave>> rebuilt =
                VendorSaveTable.Unflatten(entries);

            Assert.AreEqual(2, rebuilt.Count);
            Assert.AreEqual(2, rebuilt["trader_a"].Count);
            Assert.AreEqual(7, rebuilt["trader_a"][1].kol);
            Assert.AreEqual(0, rebuilt["trader_b"].Count, "an empty shelf must come back empty, not absent");
        }

        /// <summary>
        /// A current-format save keeps the difficulty it was written with — the migration must not
        /// stamp Normal over a real value, and Very easy (0) is the case that proves the sentinel is
        /// doing the work.
        /// </summary>
        [Test]
        public void SaveMigration_CurrentFormat_KeepsEveryDifficultyIncludingZero()
        {
            for (int dif = 0; dif <= 4; dif++)
            {
                var save = new WorldSaveData
                {
                    saveId = $"v2_save_{dif}",
                    timestamp = 800,
                    saveFormatVersion = SaveMigrationChain.CurrentFormatVersion,
                    dif = dif
                };

                var migrated = new SaveMigrationChain().Migrate(save);

                Assert.AreEqual(dif, migrated.dif, $"dif {dif} was rewritten by the migration chain.");
                Assert.AreEqual(SaveMigrationChain.CurrentFormatVersion, migrated.saveFormatVersion);
            }
        }

        [Test]
        public void SaveMigration_RejectsFutureVersions()
        {
            var futureSave = new WorldSaveData
            {
                saveId = "future_save",
                timestamp = 9999999,
                saveFormatVersion = 999 // Future version
            };

            var chain = new SaveMigrationChain();
            Assert.Throws<InvalidOperationException>(() => chain.Migrate(futureSave));
        }
    }

    /// <summary>
    /// The save path's wiring lints.
    ///
    /// <para><b>Why this is a lint and not a test.</b> Everything in the fixture above executes the DTO
    /// transforms, and every one of them can pass while <c>SaveManager</c> never calls them — which is the
    /// exact defect this format version fixes: <c>worldSeed</c>, <c>playTime</c> and <c>isRandomWorld</c>
    /// were declared on the save, carried through the serializer, and written by nobody, so the round trip
    /// "worked" and the data was still lost. <c>SaveManager</c> is a <c>MonoBehaviour</c> and cannot run
    /// in this harness, so source text is the only place the call itself is visible.</para>
    /// </summary>
    [TestFixture]
    public class SavePersistenceWiringLintTests
    {
        private const string SaveManagerPath = "Systems/Map/Serialization/SaveManager.cs";
        private const string GameManagerPath = "Core/GameManager.cs";

        private static string Read(string path) => SourceLint.ReadStripped(path);

        private static void AssertContains(string source, string needle, string why)
        {
            Assert.That(source, Does.Contain(needle), why);
        }

        /// <summary>
        /// The control. A lint that cannot report a missing call is not a guard, and the stripper is the
        /// part that fails silently: it removes comments, and every one of those comments names the very
        /// calls asserted below.
        /// </summary>
        [Test]
        public void Control_TheLintCanActuallyFail()
        {
            Assert.Throws<AssertionException>(
                () => AssertContains(Read(SaveManagerPath), "campaign.CaptureNothingSave()", "control"),
                "A lint that cannot report a missing call is not a guard.");
        }

        [Test]
        public void Capture_WritesTheQuestAndVendorBlocks()
        {
            string source = Read(SaveManagerPath);

            AssertContains(source, "saveData.quests = campaign.CaptureQuestSave();",
                "a save no longer records the quest table, so a reload re-offers finished quests.");
            AssertContains(source, "saveData.vendors = campaign.CaptureVendorSave();",
                "a save no longer records the shelves, so every trader restocks on load.");
        }

        [Test]
        public void Restore_AppliesTheLandMissionQuestsAndVendors()
        {
            string source = Read(SaveManagerPath);

            AssertContains(source,
                "campaign.RestoreLandAndMission(saveData.campaignLandId, saveData.campaignMissionId);",
                "a load no longer puts the saved land and mission back.");
            AssertContains(source, "campaign.RestoreQuestSave(saveData.quests);",
                "a load no longer puts the quest table back.");
            AssertContains(source, "campaign.RestoreVendorSave(saveData.vendors);",
                "a load no longer puts the shelves back.");
        }

        /// <summary>
        /// The world metadata must be stamped, and the campaign must be captured <b>first</b>:
        /// <c>isRandomWorld</c> is decided by whether a land id came back with it.
        /// </summary>
        [Test]
        public void WorldMetadata_IsStampedAfterTheCampaignBlock()
        {
            string source = Read(SaveManagerPath);

            AssertContains(source, "saveData.worldSeed = _worldSeed.Value.ToString(",
                "the run's generation root is no longer written to the save.");
            AssertContains(source, "saveData.playTime = _playTimeBaseSeconds + (int)_sessionPlayTimeSeconds;",
                "play time is no longer written to the save.");

            int campaign = source.IndexOf("CaptureCampaignState(saveData);", StringComparison.Ordinal);
            int metadata = source.IndexOf("CaptureWorldMetadata(saveData);", StringComparison.Ordinal);
            Assert.That(campaign, Is.GreaterThanOrEqualTo(0), "the campaign block is no longer captured.");
            Assert.That(metadata, Is.GreaterThanOrEqualTo(0), "the world metadata is no longer captured.");
            Assert.That(campaign, Is.LessThan(metadata),
                "isRandomWorld reads campaignLandId, so the campaign block must be captured first.");
        }

        [Test]
        public void GameManager_HandsTheSeedToTheSavePath()
        {
            AssertContains(Read(GameManagerPath),
                "SaveManager.Instance.SetWorldContext(worldSeed, worldBuiltAtRandom);",
                "nothing wires the seed into the save path, so worldSeed stays empty in every file.");
        }
    }
}
