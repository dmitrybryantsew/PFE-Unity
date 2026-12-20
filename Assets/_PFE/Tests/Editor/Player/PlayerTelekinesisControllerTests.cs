using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Player;
using PFE.Entities.Units;
using PFE.Entities.Weapons;
using PFE.Systems.Inventory;
using PFE.Systems.Magic;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Physics;
using PFE.Systems.RPG;
using PFE.Systems.RPG.Data;
using PFE.Systems.Telekinesis;
using PFE.Systems.Weapons;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Player
{
    /// <summary>
    /// EditMode tests for <see cref="PlayerTelekinesisController"/>.
    ///
    /// <para>Pins the AS3 telekinesis rules (<c>UnitPlayer.as</c>, <c>Box.as</c>, <c>Pers.as</c>):
    /// <list type="bullet">
    /// <item>Grab refusal on insufficient mana (<c>&lt; 200</c>), excessive mass, unliftable props, distance, or blocked LOS.</item>
    /// <item>Grab acceptance of a prop that is mid-flight (<c>stay</c> is not a gate in AS3).</item>
    /// <item>Grab success and hold state propagation.</item>
    /// <item>Input gesture handling: Q edge grabs settled prop, Q edge while holding drops, Q release is unconsumed.</item>
    /// <item>Hold tick: cursor tracking and mass-scaled mana drain.</item>
    /// <item>Automatic drop on distance (<c>&gt; teleDist * 1.2</c>), mana exhaustion, or lost liftability.</item>
    /// <item>Throw action: unskilled drops, skilled flings with upward bias and mana cost.</item>
    /// </list>
    /// </para>
    /// </summary>
    [TestFixture]
    public class PlayerTelekinesisControllerTests
    {
        private const float Tolerance = 1e-3f;
        private readonly List<GameObject> _spawnedObjects = new List<GameObject>();

        [TearDown]
        public void TearDown()
        {
            for (int i = 0; i < _spawnedObjects.Count; i++)
            {
                if (_spawnedObjects[i] != null)
                {
                    Object.DestroyImmediate(_spawnedObjects[i]);
                }
            }
            _spawnedObjects.Clear();
        }

        private CharacterStats CreateTestStats(GameObject go, float initialMana = 1000f)
        {
            var stats = go.AddComponent<CharacterStats>();
            var levelCurve = ScriptableObject.CreateInstance<LevelCurve>();
            levelCurve.baseHp = 100;
            levelCurve.hpPerLevel = 15;
            levelCurve.organHpPerLevel = 40;
            levelCurve.baseOrganHp = 200;
            levelCurve.skillPointsPerLevel = 5;
            stats.Initialize(levelCurve);
            stats.manaHp = initialMana;
            // Seed BOTH pools to the same value.
            //
            // Telekinesis reads the magic-mana BUDGET (CharacterStats.MagicMana == AS3 Unit.mana),
            // which is what every gate in this fixture's sut compares against: the `mana < 200` grab
            // gate (UnitPlayer.as:1754), the `mana <= 0` drop gate (:1274) and the throw spend
            // (:1856 `if(_loc2_ <= mana)`). manaHp is the WOUND organ -- a different, non-regenerating
            // pool that happens to share the name. Seeding only manaHp left the budget at its own
            // default, so a fixture that set mana to 199 still had budget 1000 and the gate never
            // tripped. Both are seeded so the wound-track tests in this fixture are unaffected.
            stats.MagicMana = initialMana;
            return stats;
        }

        private PlayerTelekinesisController CreatePlayer(
            Vector2 playerPositionPixels,
            float mana = 1000f,
            ITileQueryService tileQueryService = null)
        {
            var go = new GameObject("TestPlayer");
            _spawnedObjects.Add(go);

            var stats = CreateTestStats(go, mana);
            var controller = go.AddComponent<PlayerTelekinesisController>();
            controller.Stats = stats;
            controller.SetPlayerPositionPixels(playerPositionPixels);

            if (tileQueryService != null)
            {
                controller.SetTileQueryService(tileQueryService);
            }

            return controller;
        }

        private RoomInstance CreateRoom(Vector3Int landPosition = default)
        {
            var room = new RoomInstance
            {
                id = "test_room",
                width = WorldConstants.ROOM_WIDTH,
                height = WorldConstants.ROOM_HEIGHT,
                landPosition = landPosition
            };
            room.InitializeTiles();
            return room;
        }

        private ObjectInstance AddProp(
            RoomInstance room,
            Vector2 propPosition,
            string id = "woodbox",
            int size = 1,
            int width = 1,
            float authoredMassa = 25f,
            MapObjectPhysicalCapability capability = MapObjectPhysicalCapability.DynamicTelekinetic)
        {
            var def = ScriptableObject.CreateInstance<MapObjectDefinition>();
            def.objectId = id;
            def.size = size;
            def.width = width;
            def.physicalCapability = capability;
            def.mass = authoredMassa;

            var prop = new ObjectInstance
            {
                objectId = id,
                objectType = "box",
                definition = def,
                definitionId = id,
                position = propPosition,
                runtimeState = new MapObjectRuntimeStateData()
            };
            prop.EnsureStructuredData();
            room.AddObject(prop);
            return prop;
        }

        private RoomInstance CreateRoomWithProp(
            out ObjectInstance prop,
            Vector2 propPosition,
            float massa = 25f,
            bool isLiftable = true,
            bool isAtRest = true,
            MapObjectPhysicalCapability capability = MapObjectPhysicalCapability.DynamicTelekinetic)
        {
            var room = new RoomInstance
            {
                id = "test_room_0_0",
                width = WorldConstants.ROOM_WIDTH,
                height = WorldConstants.ROOM_HEIGHT,
                landPosition = new Vector3Int(0, 0, 0)
            };
            room.InitializeTiles();

            var def = ScriptableObject.CreateInstance<MapObjectDefinition>();
            def.objectId = "woodbox";
            def.size = 1;
            def.width = 1;
            def.physicalCapability = capability;
            def.mass = massa;

            prop = new ObjectInstance
            {
                objectId = "woodbox",
                objectType = "box",
                definition = def,
                definitionId = "woodbox",
                position = propPosition,
                runtimeState = new MapObjectRuntimeStateData()
            };
            prop.EnsureStructuredData();
            prop.runtimeState.dynamicState.levitPoss = isLiftable;
            prop.runtimeState.dynamicState.stay = isAtRest;

            room.AddObject(prop);
            return room;
        }

        // ── Grab Gate Tests: UnitPlayer.as:1754, 1790 ──────────────────────────────────────────

        [Test]
        public void TryGrab_WhenManaBelow200_RefusesGrab()
        {
            // UnitPlayer.as:1754 — `if(mana < 200) return;`
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 199f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            bool grabbed = player.TryGrab();

            Assert.IsFalse(grabbed, "Grab must be refused when mana is strictly below 200.");
            Assert.IsFalse(player.IsHoldingObject);
            Assert.IsNull(player.HeldObject);
        }

        [Test]
        public void TryGrab_WhenMassExceedsMaxTeleMassa_RefusesGrab()
        {
            // Base maxTeleMassa is 0.6f. def.massa = 50f gives AS3 massa = 1.0f > 0.6f.
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f), massa: 50f);
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            bool grabbed = player.TryGrab();

            Assert.IsFalse(grabbed, "Grab must be refused when object mass exceeds player's maxTeleMassa.");
            Assert.IsFalse(player.IsHoldingObject);
        }

        [Test]
        public void TryGrab_WhenPropNotAtRest_StillGrabs()
        {
            // AS3 CAN grab a falling prop. actTele's candidate loop (UnitPlayer.as:1769-1783) filters
            // on levitPoss and massa only — it never reads `stay`; only the HUD hint at GUI.as:1326
            // does, and AS3 CLEARS `stay` on grab (:1831), so it is a consequence of picking a prop up
            // rather than a precondition for it. An earlier version of the port required IsAtRest()
            // here and refused exactly this grab. Removed 2026-10-02.
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f), isAtRest: false);
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            bool grabbed = player.TryGrab();

            Assert.IsTrue(grabbed, "A prop mid-flight must be grabbable — AS3's actTele does not test stay.");
            Assert.AreSame(prop, player.HeldObject);
            Assert.IsFalse(prop.runtimeState.dynamicState.stay,
                "Grabbing must clear stay, as AS3 does at UnitPlayer.as:1831.");
        }

        [Test]
        public void TryGrab_WhenPropAlreadyHeld_RefusesGrab()
        {
            // The port's own guard, replacing what `stay` was accidentally doing. Once the `stay`
            // precondition went away, a held prop would otherwise become a candidate again and could
            // be re-grabbed mid-flight.
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            prop.runtimeState.dynamicState.isHeldByTelekinesis = true;
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            bool grabbed = player.TryGrab();

            Assert.IsFalse(grabbed, "A prop already held by telekinesis must not be a grab candidate.");
            Assert.IsFalse(player.IsHoldingObject);
        }

        [Test]
        public void TryGrab_WhenPropNotLiftable_RefusesGrab()
        {
            // Obj.as:32 / UnitPlayer.as:1790 — levitPoss must be true.
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f), isLiftable: false);
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            bool grabbed = player.TryGrab();

            Assert.IsFalse(grabbed, "Grab must be refused when object is not liftable (levitPoss == false).");
            Assert.IsFalse(player.IsHoldingObject);
        }

        [Test]
        public void TryGrab_WhenDistanceExceedsTeleDist_RefusesGrab()
        {
            // Default teleDist is 360000 px² (600 px). Position prop 700 px away.
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(700f, 100f));
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(700f, 115f));

            bool grabbed = player.TryGrab();

            Assert.IsFalse(grabbed, "Grab must be refused when distance exceeds teleDist.");
            Assert.IsFalse(player.IsHoldingObject);
        }

        [Test]
        public void TryGrab_WhenLineOfSightBlocked_RefusesGrabUnlessTelemaster()
        {
            // UnitPlayer.as:1792 — line of sight is checked when telemaster == 0.
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            var queryService = new UnifiedTileQueryService(room);
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f, tileQueryService: queryService);
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            // Without obstacle, grab succeeds
            bool grabbedClear = player.TryGrab();
            Assert.IsTrue(grabbedClear, "Unobstructed candidate should be grabbed.");
            player.Drop();
            prop.runtimeState.dynamicState.stay = true;

            // Insert a solid wall column between player (x=0) and prop (x=100) at tile column x=1
            // (x: 40..80 px). gridPosition is part of the stamp: TileData.GetBounds() derives its
            // rect from it, and the raycast hit test is against those bounds — a wall whose
            // gridPosition is left default claims to live at tile (0,0) and never stops the ray.
            for (int y = 0; y < room.height; y++)
            {
                room.tiles[1, y] = new TileData { gridPosition = new Vector2Int(1, y), physicsType = TilePhysicsType.Wall };
            }

            Assert.AreEqual(0, player.Stats.Telemaster);
            bool grabbedBlocked = player.TryGrab();
            Assert.IsFalse(grabbedBlocked, "Blocked LOS should prevent telekinesis grab when telemaster == 0.");

            // Unlock telemaster perk (AS3: telemaster = 1 bypasses LOS)
            player.Stats.Telemaster = 1;
            bool grabbedPenetrating = player.TryGrab();
            Assert.IsTrue(grabbedPenetrating, "Telemaster perk allows telekinesis grab through walls/tiles.");
            Assert.IsTrue(player.IsHoldingObject);
        }

        [Test]
        public void TryGrab_WhenAllConditionsMet_SucceedsAndHoldsObject()
        {
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            bool grabbed = player.TryGrab();

            Assert.IsTrue(grabbed, "Valid prop under cursor must be grabbed.");
            Assert.IsTrue(player.IsHoldingObject);
            Assert.AreSame(prop, player.HeldObject);
            Assert.IsTrue(prop.runtimeState.dynamicState.isHeldByTelekinesis);
        }

        // ── Room Source: gameplay gets the room from the LandMap, never from SetRoom ──────────
        //
        // These pin the wiring gap that made grabbing impossible in play-test while every other
        // test here stayed green. Every fixture above calls SetRoom; no gameplay code does. The
        // component is created by PlayerController.Awake via AddComponent, so VContainer never
        // injects it (ExistingComponentProvider injects only the component it was handed, which is
        // the sibling PlayerController), and MapBridge is what hands it the LandMap instead.
        //
        // Nothing went red, because a controller with no room is a legal state for a fixture — it
        // just returns false from every grab. That is the failure mode these four tests exist to
        // make loud.

        [Test]
        public void CurrentRoom_WhenOnlyLandMapIsSet_ResolvesFromLandMap()
        {
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out _, propPosition: new Vector2(100f, 100f));
            var landMap = new LandMap();
            landMap.SetCurrentRoom(room);

            player.SetLandMap(landMap);

            Assert.AreSame(room, player.CurrentRoom,
                "With no SetRoom call the controller must resolve its room from the LandMap — that " +
                "is the only room source gameplay has.");
        }

        [Test]
        public void CurrentRoom_AfterRoomTransition_FollowsTheLandMap()
        {
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var firstRoom = CreateRoomWithProp(out _, propPosition: new Vector2(100f, 100f));
            var secondRoom = CreateRoomWithProp(out _, propPosition: new Vector2(100f, 100f));
            var landMap = new LandMap();
            landMap.SetCurrentRoom(firstRoom);
            player.SetLandMap(landMap);

            landMap.SetCurrentRoom(secondRoom);

            Assert.AreSame(secondRoom, player.CurrentRoom,
                "A door transition goes through RoomTransitionManager -> landMap.SetCurrentRoom and " +
                "never re-enters MapBridge.SpawnPlayer, so a controller that held a room instead of " +
                "the land map would keep grabbing in the room the player left.");
        }

        [Test]
        public void TryGrab_WhenRoomComesOnlyFromLandMap_Succeeds()
        {
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            var landMap = new LandMap();
            landMap.SetCurrentRoom(room);
            player.SetLandMap(landMap);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            bool grabbed = player.TryGrab();

            Assert.IsTrue(grabbed, "A grab must work with the room sourced from the LandMap alone.");
            Assert.AreSame(prop, player.HeldObject);
        }

        [Test]
        public void TryGrab_AfterRoomTransition_GrabsInTheNewRoom()
        {
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var firstRoom = CreateRoomWithProp(out _, propPosition: new Vector2(100f, 100f));
            var secondRoom = CreateRoomWithProp(out ObjectInstance propInSecondRoom,
                propPosition: new Vector2(100f, 100f));
            var landMap = new LandMap();
            landMap.SetCurrentRoom(firstRoom);
            player.SetLandMap(landMap);

            landMap.SetCurrentRoom(secondRoom);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            bool grabbed = player.TryGrab();

            Assert.IsTrue(grabbed, "After a room transition the grab must resolve against the new room.");
            Assert.AreSame(propInSecondRoom, player.HeldObject);
        }

        [Test]
        public void ResolveTileQuery_WithNoOverride_UsesTheCurrentRoom()
        {
            // The LOS ray is only meaningful against the room the player is in. A query handed over
            // once wraps one room, so it must be derived rather than held. An all-air room is the
            // cheapest way to show the derived query exists and answers "nothing in the way".
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            var landMap = new LandMap();
            landMap.SetCurrentRoom(room);
            player.SetLandMap(landMap);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            bool grabbed = player.TryGrab();

            Assert.IsTrue(grabbed,
                "With telemaster == 0 the line-of-sight test runs; on an all-air room it must find " +
                "nothing and let the grab through. A derived query that reported a phantom hit here " +
                "would make every grab fail while looking like a physics problem.");
        }

        // ── Input Gesture Handling: Q Key Press & Release ─────────────────────────────────────

        [Test]
        public void OnTeleportKeyPressed_PressEdge_GrabsObjectAndConsumesEvent()
        {
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            bool consumed = player.OnTeleportKeyPressed(isStarted: true);

            Assert.IsTrue(consumed, "Q press edge grabbing a prop must consume the event to suppress teleport.");
            Assert.IsTrue(player.IsHoldingObject);
        }

        [Test]
        public void OnTeleportKeyPressed_PressEdge_WhenHolding_DropsObjectAndConsumesEvent()
        {
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            player.TryGrab();
            Assert.IsTrue(player.IsHoldingObject);

            bool consumed = player.OnTeleportKeyPressed(isStarted: true);

            Assert.IsTrue(consumed, "Q press edge while holding must drop the prop and consume the event.");
            Assert.IsFalse(player.IsHoldingObject);
            Assert.IsFalse(prop.runtimeState.dynamicState.isHeldByTelekinesis);
        }

        [Test]
        public void OnTeleportKeyPressed_ReleaseEdge_ReturnsFalse()
        {
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);

            bool consumed = player.OnTeleportKeyPressed(isStarted: false);

            Assert.IsFalse(consumed, "Q release edge should not be consumed by telekinesis.");
        }

        // ── Throw Action: UnitPlayer.as:1847-1879 ──────────────────────────────────────────────

        [Test]
        public void TryThrow_WhenUnskilled_DropsObjectInPlace()
        {
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            player.TryGrab();
            Assert.AreEqual(0f, player.Stats.ThrowForce, "Unskilled player has throwForce = 0.");

            bool threw = player.TryThrow();

            Assert.IsTrue(threw);
            Assert.IsFalse(player.IsHoldingObject, "Held object must be released.");
            Assert.IsFalse(prop.runtimeState.dynamicState.isHeldByTelekinesis);
            Assert.IsTrue(prop.runtimeState.dynamicState.isThrown,
                "M-10: an unskilled throw (throwForce == 0) still releases through throwTele's Box branch and sets isThrow = true.");
            Assert.AreEqual(PropThrowGrace.PlayerThrowTicks, prop.runtimeState.dynamicState.throwGraceTicks,
                "M-10: the unskilled throw still stamps t_throw = 2.");
            Assert.AreEqual(Vector2.zero, prop.runtimeState.dynamicState.velocity,
                "The release adds a zero impulse, so the pre-existing velocity (zero here) is preserved.");
            Assert.AreEqual(500f, player.Stats.manaHp, Tolerance, "Unskilled drop costs 0 mana.");
        }

        [Test]
        public void TryThrow_WhenSkilled_ImpartsDirectionalVelocityAndDrainsMana()
        {
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            // Set skilled throw stats (rank 1 telethrow: force 25, dmagic 200)
            player.Stats.ThrowForce = 25f;
            player.Stats.ThrowDmagic = 200f;

            player.TryGrab();
            Assert.IsTrue(player.IsHoldingObject);

            bool threw = player.TryThrow();

            Assert.IsTrue(threw);
            Assert.IsFalse(player.IsHoldingObject, "Object must no longer be held after throw.");
            Assert.IsFalse(prop.runtimeState.dynamicState.isHeldByTelekinesis);
            Assert.IsTrue(prop.runtimeState.dynamicState.isThrown, "Throw must set isThrown flag.");

            // Velocity must have positive X (thrown rightward away from player at X=0 to prop at X=100)
            // and upward bias in Y (due to -10 px AS3 bias mapped to Unity +Y).
            Assert.Greater(prop.runtimeState.dynamicState.velocity.x, 0f, "Should be thrown rightward away from player.");
            Assert.Greater(prop.runtimeState.dynamicState.velocity.y, 0f, "Should have upward vertical throw impulse.");

            // Mana cost: massa = 25 / 50 = 0.5f. cost = 0.5 * 200 * 1.0 = 100 mana.
            // Asserted on the BUDGET pool (MagicMana == AS3 `mana`), which is the field the throw
            // spends (`UnitPlayer.as:1859 mana -= _loc2_`) and the one TestStats now seeds.
            Assert.AreEqual(400f, player.Stats.MagicMana, Tolerance, "Mana must be deducted by throw cost.");
        }

        // ── Hold Loop & Auto-Drop: UnitPlayer.as:1274, 1307 ────────────────────────────────────

        [Test]
        public void UpdateHold_UpdatesTelekineticTargetAndDrainsMana()
        {
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            player.TryGrab();
            Assert.IsTrue(player.IsHoldingObject);

            // Move cursor to new coordinate
            Vector2 newCursor = new Vector2(150f, 180f);
            player.SetCursorWorldPixels(newCursor);

            // Update hold over 1 second (30 AS3 frames)
            player.UpdateHold(1.0f);

            Assert.AreEqual(newCursor, prop.runtimeState.dynamicState.telekineticTarget,
                "Telekinetic target on held object must update to cursor world pixels.");

            // NOTE: UpdateHold deliberately does NOT drain mana, and asserting that it does would
            // re-state the double-charge bug. AS3 has no drain in its hold block; the cost lives in
            // the single per-tick mana block (UnitPlayer.as:1302-1361) as
            // `dmana -= teleSqrtMassa * pers.teleMult`, which PlayerManaTicker.TickMana reproduces.
            // The hold COST is therefore pinned in HoldManaDrain_*DrainsTheBudget below, against
            // that tick, not against this frame-clock call.
            Assert.AreEqual(500f, player.Stats.MagicMana, Tolerance,
                "UpdateHold must not charge mana -- the drain belongs to the sim tick, not this call.");
        }

        [Test]
        public void HoldManaDrain_OneSimTick_DrainsTheBudgetBySqrtMassTimesTeleMult()
        {
            // The hold COST, pinned against the tick that actually charges it -- the replacement for
            // the old "UpdateHold drains" assertion, which could only pass if the drain were charged
            // twice (once per frame here, once per tick in PlayerManaTicker).
            //
            // UnitPlayer.as:1307 `dmana -= this.teleSqrtMassa * this.pers.teleMult`, then (:1331)
            // `dmana *= allDManaMult`. TelekinesisMath.TickManaState does that part; here we drive
            // CharacterStats.TickMana directly, as the ticker does, so no clock is needed.
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));
            player.TryGrab();
            Assert.IsTrue(player.IsHoldingObject);

            float massa = prop.GetAs3Massa();
            Assert.Greater(massa, player.Stats.TelePorog,
                "Fixture precondition: the prop must be heavy enough to cost mana to hold.");

            float before = player.Stats.MagicMana;

            var tick = new CharacterStats.ManaTickState
            {
                TelekinesisActive = true,
                TelekinesisSqrtMass = Mathf.Sqrt(massa),
            };
            player.Stats.TickMana(tick);

            float expectedDrain = Mathf.Sqrt(massa) * player.Stats.TeleMult * player.Stats.AllDManaMult;
            Assert.AreEqual(before - expectedDrain, player.Stats.MagicMana, Tolerance,
                "One tick holding a prop must drain sqrt(massa) * teleMult * allDManaMult from the budget.");
        }

        [Test]
        public void UpdateHold_WhenObjectPastDropDistance_DropsObject()
        {
            // Default teleDist is 360000. Drop threshold is teleDist * 1.2 = 432000 px² (sqrt ≈ 657 px).
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            player.TryGrab();
            Assert.IsTrue(player.IsHoldingObject);

            // Move prop far away beyond 1.2x range (700 px away, 700² = 490000 > 432000)
            prop.position = new Vector2(700f, 100f);

            player.UpdateHold(0.1f);

            Assert.IsFalse(player.IsHoldingObject, "Prop past 1.2x teleDist must be dropped.");
            Assert.IsFalse(prop.runtimeState.dynamicState.isHeldByTelekinesis);
        }

        [Test]
        public void UpdateHold_WhenManaZero_DropsObject()
        {
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            player.TryGrab();
            Assert.IsTrue(player.IsHoldingObject);

            // Exhaust the BUDGET pool -- the drop gate is `mana <= 0` against Unit.mana
            // (UnitPlayer.as:1274), which is MagicMana here, NOT the manaHp wound organ.
            player.Stats.MagicMana = 0f;

            player.UpdateHold(0.1f);

            Assert.IsFalse(player.IsHoldingObject, "Prop must be dropped when mana is exhausted.");
            Assert.IsFalse(prop.runtimeState.dynamicState.isHeldByTelekinesis);
        }

        [Test]
        public void UpdateHold_WhenObjectLosesLevitPoss_DropsObject()
        {
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            player.TryGrab();
            Assert.IsTrue(player.IsHoldingObject);

            // Clear levitPoss at runtime (e.g. from script or object state transition)
            prop.runtimeState.dynamicState.levitPoss = false;

            player.UpdateHold(0.1f);

            Assert.IsFalse(player.IsHoldingObject, "Prop must be dropped if levitPoss becomes false.");
            Assert.IsFalse(prop.runtimeState.dynamicState.isHeldByTelekinesis);
        }

        // ── The mover, not the writer: StepHeldObject through the room heartbeat ────────────────

        /// <summary>
        /// A held prop must actually MOVE when the room is stepped.
        ///
        /// <para><b>Why this test exists, and why nothing else here covers it.</b> Every other test in
        /// this fixture drives <see cref="PlayerTelekinesisController.UpdateHold"/>, which only
        /// <i>writes</i> <c>dynamicState.telekineticTarget</c> and drains mana — it moves nothing.
        /// Moving the prop is <c>RoomObjectPhysicsLayer.StepHeldObject</c>, reached only through
        /// <c>RoomInstance.Update</c>, and <b>no test in this fixture ever called it</b>. So the suite
        /// was green across the whole grab / hold / drop surface while being structurally unable to
        /// notice that a held box never moves: it asserted the writer and never the mover. That is
        /// exactly the play-test symptom — "the probe says the grab would succeed, I press Q, and
        /// nothing happens". <c>UpdateHold_UpdatesTelekineticTargetAndDrainsMana</c> asserts the target
        /// follows the cursor, which is the half that was already working.</para>
        ///
        /// <para>This closes the gap: grab, aim, then step the room the way the heartbeat does and
        /// assert the position changed in the right direction. A failure here is a physics bug; a pass
        /// here means the play-test failure is upstream — the room never ticking
        /// (<c>RoomInstance.isActive</c>) or the heartbeat not being driven.</para>
        /// </summary>
        [Test]
        public void HeldProp_MovesTowardTheCursor_WhenTheRoomIsStepped()
        {
            const float As3Frame = 1f / 30f;

            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 1000f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            player.SetRoom(room);

            // RoomInstance.isActive defaults to FALSE and RoomInstance.Update early-returns on it, so
            // without this the loop below would step nothing and the test would "fail" for a reason
            // that has nothing to do with the physics it is here to check.
            room.isActive = true;

            player.SetCursorWorldPixels(new Vector2(100f, 115f));
            Assert.IsTrue(player.TryGrab(), "precondition: the grab must succeed");
            Assert.IsTrue(prop.IsHeldByTelekinesis(), "precondition: the hold flag must be set");

            // Aim well above the prop so the expected direction is unambiguous, then step.
            player.SetCursorWorldPixels(new Vector2(100f, 200f));

            Vector2 start = prop.position;
            for (int i = 0; i < 30; i++)
            {
                player.UpdateHold(As3Frame);
                room.Update(As3Frame);
            }

            Assert.Greater(prop.position.y, start.y,
                "A held prop must rise toward the cursor once the room is stepped. If this fails, " +
                "StepHeldObject/MoveWithCollision is refusing the move; if it passes, a play-test " +
                "failure is the heartbeat or room activation, not the physics.");
            Assert.AreEqual(100f, prop.position.x, 1f,
                "The cursor did not move horizontally, so the prop must not drift sideways.");
        }

        /// <summary>
        /// The hold step must compare the object's AABB <b>centre</b> to the cursor, not its bottom.
        ///
        /// <para>AS3's hold tick writes <c>teleObj.dy</c> from <c>teleObj.Y - teleObj.scY / 2</c>
        /// against <c>celY</c> (<c>UnitPlayer.as:1255/1259</c>) — the object's vertical <i>middle</i>;
        /// its <c>X</c> is already the horizontal centre. <c>ObjectInstance.position.y</c> is the
        /// <b>bottom</b> (<c>GetApproximateBounds</c> builds <c>Rect(x - w/2, y, w, h)</c>), so
        /// feeding it in raw biases the vertical target by half the object's height — 40 px for the
        /// room's crates, against a 15 px deadzone.</para>
        ///
        /// <para><b>Why the cursor is put level with the centre.</b> The discriminator is whether a
        /// nudge fires at all. With the cursor exactly level with the centre the difference is 0 —
        /// inside the deadzone, so nothing is nudged. Reading the bottom instead puts it 20 px below
        /// the cursor, which is outside the 15 px deadzone, so the object is nudged <b>up</b>. The
        /// two reference points cannot be pushed to opposite <i>signs</i> here (half a 40 px prop is
        /// 20 px, so the two windows overlap), but "no nudge" versus "nudge up" separates them just
        /// as cleanly. Part (b) is the positive control: without it, (a) would also pass if the step
        /// simply never moved anything.</para>
        /// </summary>
        [Test]
        public void HeldProp_ComparesItsCentreToTheCursor_NotItsBottom()
        {
            const float As3Frame = 1f / 30f;

            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 1000f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            player.SetRoom(room);
            room.isActive = true;

            player.SetCursorWorldPixels(new Vector2(100f, 115f));
            Assert.IsTrue(player.TryGrab(), "precondition: the grab must succeed");

            Vector2 center = prop.GetApproximateBounds().center;
            Assert.Greater(center.y - prop.position.y, TelekinesisMath.Deadzone,
                "precondition: half the prop's height must exceed the deadzone, or the two reference " +
                "points fall inside the same no-nudge band and this test cannot tell them apart.");

            // (a) Cursor level with the CENTRE -> difference 0 -> inside the deadzone -> no nudge.
            player.SetCursorWorldPixels(new Vector2(100f, center.y));
            player.UpdateHold(As3Frame);
            room.Update(As3Frame);

            Assert.LessOrEqual(prop.runtimeState.dynamicState.velocity.y, Tolerance,
                "With the cursor level with the prop's CENTRE nothing may be nudged — AS3 compares " +
                "the centre (UnitPlayer.as:1255), so the difference is 0 and the deadzone swallows " +
                "it. A positive velocity here means the step is comparing the prop's BOTTOM, which " +
                "reads as 20 px below the cursor and lies outside the 15 px deadzone.");

            // (b) Positive control: more than a deadzone above the centre must nudge UP.
            Vector2 centerAfterA = prop.GetApproximateBounds().center;
            player.SetCursorWorldPixels(
                new Vector2(100f, centerAfterA.y + TelekinesisMath.Deadzone + 5f));
            player.UpdateHold(As3Frame);
            room.Update(As3Frame);

            Assert.Greater(prop.runtimeState.dynamicState.velocity.y, 0f,
                "Positive control: a cursor more than a deadzone above the centre must nudge the " +
                "prop upward, otherwise (a) proves nothing.");
        }

        /// <summary>
        /// A cleared <c>hasTelekineticTarget</c> must not silently freeze the hold.
        ///
        /// <para><c>StepHeldObject</c> reads
        /// <c>targetPosition = state.hasTelekineticTarget ? state.telekineticTarget : obj.position</c>,
        /// so with the flag false the held object chases <i>its own position</i>: the difference is
        /// always inside the deadzone, velocity stays exactly zero, and the prop hangs motionless with
        /// no error, no refusal and nothing in the trace. Both <c>TryApplyImpulse</c> and
        /// <c>TryReleaseTelekineticHold</c> clear the flag, so a knockback or any impact landing on a
        /// held prop does it in normal play.</para>
        ///
        /// <para>AS3 has no flag to go stale — its player tick writes the object's <c>dx</c>/<c>dy</c>
        /// directly every frame (<c>UnitPlayer.as:1247-1262</c>) — so the hold tick re-asserts it for as
        /// long as the prop is held.</para>
        /// </summary>
        [Test]
        public void HeldProp_WithTargetFlagCleared_StillMoves()
        {
            const float As3Frame = 1f / 30f;

            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 1000f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            player.SetRoom(room);
            room.isActive = true;

            player.SetCursorWorldPixels(new Vector2(100f, 115f));
            Assert.IsTrue(player.TryGrab(), "precondition: the grab must succeed");

            // What an impulse or a release elsewhere would leave behind.
            prop.runtimeState.dynamicState.hasTelekineticTarget = false;

            player.SetCursorWorldPixels(new Vector2(100f, 200f));

            Vector2 start = prop.position;
            for (int i = 0; i < 30; i++)
            {
                player.UpdateHold(As3Frame);
                room.Update(As3Frame);
            }

            Assert.Greater(prop.position.y, start.y,
                "The hold tick must re-assert hasTelekineticTarget while the prop is held. Without it " +
                "StepHeldObject aims the prop at its own position, velocity stays 0, and the prop hangs " +
                "motionless -- a silent freeze with nothing in the trace.");
        }

        // ── Pass 2 regression fixtures ──────────────────────────────────────────────────────────

        [Test]
        public void TryGrab_InNonOriginRoom_LineOfSightUsesWorldPixelsAndBlocksWalls()
        {
            // C-01: room at land (1,0) has origin 48*40 = 1920 px. Raycast takes WORLD pixels; before
            // this fix local coordinates were fed in and the origin was subtracted a second time.
            var room = CreateRoom(new Vector3Int(1, 0, 0));
            Vector2 origin = WorldCoordinates.RoomOriginPixel(room);
            Assert.Greater(origin.x, 0f, "precondition: non-origin room");

            ObjectInstance prop = AddProp(room, new Vector2(100f, 100f), authoredMassa: 25f);
            var queryService = new UnifiedTileQueryService(room);
            var player = CreatePlayer(playerPositionPixels: origin + new Vector2(0f, 100f), mana: 500f,
                tileQueryService: queryService);
            player.SetRoom(room);
            player.SetCursorWorldPixels(origin + new Vector2(100f, 115f));

            Assert.IsTrue(player.TryGrab(), "precondition: clear grab in non-origin room");
            player.Drop();

            for (int y = 0; y < room.height; y++)
            {
                room.tiles[1, y] = new TileData
                {
                    gridPosition = new Vector2Int(1, y),
                    physicsType = TilePhysicsType.Wall
                };
            }

            Assert.IsFalse(player.TryGrab(),
                "C-01: wall between player and prop must block LOS in a non-origin room.");

            player.Stats.Telemaster = 1;
            Assert.IsTrue(player.TryGrab(), "Telemaster bypasses LOS.");
            Assert.AreSame(prop, player.HeldObject);
        }

        [Test]
        public void TryGrab_HeavyDynamicThrowableProp_IsLiftableAtHighTeleMassa()
        {
            // C-03: bigbox @massa=175 -> 3.5; DynamicThrowable must not permanently refuse it.
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            player.Stats.MaxTeleMassa = 6f; // telekinesis tier 3
            var room = CreateRoom();
            ObjectInstance prop = AddProp(room, new Vector2(100f, 100f), "bigbox", size: 3, width: 2,
                authoredMassa: 175f, capability: MapObjectPhysicalCapability.DynamicThrowable);
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            Assert.IsTrue(prop.IsLiftable(), "C-03: a non-wall DynamicThrowable prop is AS3-liftable.");
            Assert.AreEqual(3.5f, prop.GetAs3Massa(), Tolerance);
            Assert.IsTrue(player.TryGrab(), "C-03: mass gate passes at tier 3 (3.5 <= 6).");
            Assert.AreSame(prop, player.HeldObject);
        }

        [Test]
        public void TryGrab_LargePropUnderCursorBeyond50pxCentre_GrabsViaOnCursorSelection()
        {
            // H-09: the cursor is inside the AABB though its centre is >50 px away.
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            player.Stats.MaxTeleMassa = 25f;
            var room = CreateRoom();
            ObjectInstance prop = AddProp(room, new Vector2(100f, 100f), "bigbox", size: 4, width: 4,
                authoredMassa: 0f, capability: MapObjectPhysicalCapability.DynamicThrowable);
            Vector2 centre = prop.GetApproximateBounds().center;
            Vector2 cursor = new Vector2(100f, 110f);
            Assert.Greater((centre - cursor).magnitude, 50f, "precondition: centre outside fallback radius");
            Assert.IsTrue(ContainsInBounds(prop.GetApproximateBounds(), cursor), "precondition: cursor inside AABB");

            player.SetRoom(room);
            player.SetCursorWorldPixels(cursor);

            Assert.IsTrue(player.TryGrab(),
                "H-09: an onCursor AABB hit must be selected even when the centre is beyond 50 px.");
            Assert.AreSame(prop, player.HeldObject);
        }

        [Test]
        public void TryGrab_UnliftableObjectUnderCursor_BlocksNearbyLiftableFallback()
        {
            // H-09: when loc.celObj exists, AS3 does not fall through to the 50px scan.
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            Assert.AreEqual(0.6f, player.Stats.MaxTeleMassa, Tolerance);
            var room = CreateRoom();
            AddProp(room, new Vector2(100f, 100f), "heavy", size: 2, width: 2,
                authoredMassa: 175f, capability: MapObjectPhysicalCapability.DynamicThrowable);
            AddProp(room, new Vector2(140f, 110f), "light", size: 1, width: 1, authoredMassa: 25f);

            Vector2 cursor = new Vector2(100f, 120f);
            player.SetRoom(room);
            player.SetCursorWorldPixels(cursor);

            Assert.IsFalse(player.TryGrab(),
                "The heavy cursor object is celObj and refuses; the nearby liftable prop must not be grabbed instead.");
            Assert.IsFalse(player.IsHoldingObject);
        }

        [Test]
        public void TryGrab_EnemyHeldProp_IsStolenAndRestampedToPlayer()
        {
            // H-09 / stealing from Alicorn: an enemy-held prop is a valid player target.
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoom();
            ObjectInstance prop = AddProp(room, new Vector2(100f, 100f), authoredMassa: 25f);
            prop.runtimeState.dynamicState.isHeldByTelekinesis = true;
            prop.runtimeState.dynamicState.fracLevit = (int)FactionType.Monster;

            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            Assert.IsTrue(player.TryGrab(), "H-09: player grab must be able to steal an enemy-held prop.");
            Assert.AreSame(prop, player.HeldObject);
            Assert.AreEqual((int)FactionType.Player, prop.runtimeState.dynamicState.fracLevit,
                "Grab restamps the holder faction to Player.");
        }

        [Test]
        public void TryGrab_Unit_AlarmsHoldsDrainsManaAndThrowsWith45TickWindow()
        {
            // C-02: unit targeting, hold, levitation/aura, alarm, mana upkeep, throw t_throw=45.
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 1000f);
            var room = CreateRoom();
            var unitGo = new GameObject("TestUnit");
            _spawnedObjects.Add(unitGo);
            var unit = unitGo.AddComponent<AlarmRecordingUnit>();
            var def = ScriptableObject.CreateInstance<UnitDefinition>();
            def.id = "raider";
            def.width = 0.55f;
            def.height = 0.70f;
            def.mass = 25f; // AS3 massa 0.5
            unit.Initialize(def, new UnitStats(500f, 100f));
            unitGo.transform.position = WorldCoordinates.PixelToUnity(new Vector2(100f, 100f));

            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 130f));

            Assert.IsTrue(player.TryGrab(), "Unit under the cursor must be grabbable.");
            Assert.AreSame(unit, player.HeldUnit);
            Assert.IsTrue(player.IsHoldingObject);
            Assert.IsTrue(unit.IsHeldLevitated, "Grab sets levit = 2 (Held).");
            Assert.AreEqual((int)FactionType.Player, unit.FracLevit);
            Assert.IsTrue(unit.IsTelekinesisGlowActive, "Held unit gets the telekinesis aura.");
            Assert.AreEqual(1, unit.AlarmCalls, "UnitPlayer.as:1821-1824 calls alarma on grab.");
            Assert.AreEqual(new Vector2(0f, 100f), unit.LastAlarmSource);

            // Mana upkeep is charged through PlayerManaTicker / CharacterStats.TickMana.
            float before = player.Stats.MagicMana;
            var ticker = player.gameObject.AddComponent<PlayerManaTicker>();
            ticker.Construct(player.Stats, null, player);
            ticker.SimTick(0);
            float expectedDrain = Mathf.Sqrt(unit.Mass) * player.Stats.TeleMult * player.Stats.AllDManaMult;
            Assert.AreEqual(before - expectedDrain, player.Stats.MagicMana, 1e-2f,
                "C-02: held unit mass feeds the same sqrt(massa)*teleMult mana drain.");

            // Hold tick accelerates the unit's centre upward toward the cursor.
            player.SetCursorWorldPixels(new Vector2(100f, 220f));
            player.UpdateHold(1f / 30f);
            Assert.Greater(unit.VelocityPixelsPerFrame.y, 0f,
                "C-02: hold tick accelerates the held unit toward the cursor.");
            Assert.IsTrue(player.IsHoldingObject);

            // Throw: additive impulse, t_throw = 45, hold/glow cleared.
            player.Stats.ThrowForce = 25f;
            player.Stats.ThrowDmagic = 200f;
            Vector2 velocityBefore = unit.VelocityPixelsPerFrame;
            Assert.IsTrue(player.TryThrow());
            Assert.IsFalse(player.IsHoldingObject);
            Assert.IsFalse(unit.IsLevitated);
            Assert.AreEqual(0, unit.FracLevit);
            Assert.IsFalse(unit.IsTelekinesisGlowActive);
            Assert.AreEqual(45, unit.ThrowTicks, "UnitPlayer.as:1873-1876 sets t_throw = 45.");
            Assert.Greater(unit.VelocityPixelsPerFrame.x, velocityBefore.x,
                "C-02: throw impulse is additive to the unit's velocity.");
        }

        [Test]
        public void TeleportEdge_SuppressesChargeOnGrab_ButNotOnQDrop()
        {
            // H-02: AS3 clears ctr.keyTele only when actTele grabs (UnitPlayer.as:1832).
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            var locomotion = player.gameObject.AddComponent<PlayerLocomotionController>();
            var executor = new PlayerCommandExecutor(new FakeCommandContext());
            executor.BindComponents(locomotion, player, null, null, null);

            executor.TeleportEdge(started: true);
            Assert.IsTrue(player.IsHoldingObject, "precondition: Q press grabbed the prop.");
            Assert.IsFalse(locomotion.IsTeleportHeld,
                "H-02: a successful grab cancels teleport charging for the rest of this press.");
            Assert.IsFalse(locomotion.IsTeleporting);

            executor.TeleportEdge(started: false);
            Assert.IsFalse(locomotion.IsTeleportHeld);

            // Second press while holding is a Q-DROP, which AS3 leaves charging.
            executor.TeleportEdge(started: true);
            Assert.IsFalse(player.IsHoldingObject, "Q press while holding drops the prop.");
            Assert.IsTrue(locomotion.IsTeleportHeld,
                "H-02: a Q-drop must NOT suppress the teleport charge (UnitPlayer.as:1749-1753).");

            executor.TeleportEdge(started: false);
            Assert.IsFalse(locomotion.IsTeleportHeld);
        }

        [Test]
        public void Loot_MagnetTowardThenLeavingBand_RestoresIsLiftable()
        {
            // H-03 / Loot.as:323-329: levitPoss=false is temporary while magnetised.
            var room = CreateRoom();
            var itemDef = ScriptableObject.CreateInstance<ItemDefinition>();
            itemDef.itemId = "cog";
            var pickup = WorldItemPickup.Spawn(
                itemDef, 1, WorldCoordinates.PixelToUnity(new Vector2(200f, 50f)),
                autoCollect: false, jump: false, room: room);
            Assert.IsNotNull(pickup, "precondition: pickup spawned");
            _spawnedObjects.Add(pickup.gameObject);

            Assert.IsTrue(pickup.IsLiftable, "precondition: fresh loot is liftable");
            pickup.MagnetToward(new Vector2(0f, 0f));
            Assert.IsFalse(pickup.IsLiftable, "MagnetToward clears levitPoss while magnetised.");
            pickup.EndMagnetToward();
            Assert.IsTrue(pickup.IsLiftable,
                "H-03: leaving the magnet/take band restores levitPoss (Loot.as:323-329).");
        }

        [Test]
        public void TryThrow_WhenSpellsPossZero_DropsInsteadOfThrowing()
        {
            // H-04 / UnitPlayer.as:1842-1846.
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));
            Assert.IsTrue(player.TryGrab());
            player.Stats.ThrowForce = 25f;
            player.Stats.ThrowDmagic = 200f;
            player.Stats.spellsPoss = 0;

            Assert.IsTrue(player.TryThrow());
            Assert.IsFalse(player.IsHoldingObject);
            Assert.IsFalse(prop.runtimeState.dynamicState.isHeldByTelekinesis);
            Assert.IsFalse(prop.runtimeState.dynamicState.isThrown,
                "H-04: spellsPoss <= 0 takes dropTeleObj, not the throw branch.");
        }

        [Test]
        public void HoldWithInfiniteMana_AtZeroBudget_DoesNotDropOrDrain()
        {
            // M-02: the debug switch must cover the mana tick and the drop gate.
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            var abilities = player.gameObject.AddComponent<PlayerLocomotionAbilities>();
            typeof(PlayerLocomotionAbilities)
                .GetField("infiniteMana", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(abilities, true);
            player.Stats.MagicMana = 0f;
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            Assert.IsTrue(player.TryGrab(), "InfiniteMana bypasses the mana >= 200 grab gate.");
            player.UpdateHold(0.1f);
            Assert.IsTrue(player.IsHoldingObject,
                "M-02: InfiniteMana must suppress the mana <= 0 MustDrop.");

            float organBefore = player.Stats.manaHp;
            var tick = new CharacterStats.ManaTickState
            {
                TelekinesisActive = true,
                TelekinesisSqrtMass = Mathf.Sqrt(prop.GetAs3Massa()),
                InfiniteMana = true
            };
            player.Stats.TickMana(tick);
            Assert.AreEqual(0f, player.Stats.MagicMana, Tolerance, "No budget drain under InfiniteMana.");
            Assert.AreEqual(organBefore, player.Stats.manaHp, Tolerance, "No organ wound under InfiniteMana.");
        }

        [Test]
        public void SpellCast_ManaSpell_DropsHeldObject()
        {
            // H-05 / UnitPlayer.as:1710-1719: manaSpell drops the held target.
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));
            Assert.IsTrue(player.TryGrab());

            var caster = player.gameObject.AddComponent<PlayerSpellCaster>();
            typeof(PlayerSpellCaster)
                .GetField("_stats", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(caster, player.Stats);

            ((ISpellCaster)caster).SpendMana(10f, 0f);

            Assert.IsFalse(player.IsHoldingObject, "H-05: a spell cast must drop the held object.");
            Assert.IsFalse(prop.runtimeState.dynamicState.isHeldByTelekinesis);
        }

        [Test]
        public void LifecycleSources_DropHeldObjectOnTeleportDeathDownedAndControlOff()
        {
            // H-05: behavioral drops wired in components that need the full player rig.
            string locomotionSource = SourceLint.ReadStripped("Entities/Player/PlayerLocomotionController.cs");
            Assert.That(locomotionSource, Does.Contain("Telekinesis?.Drop("),
                "PlayerLocomotionController must drop on teleport execution.");

            string controllerSource = SourceLint.ReadStripped("Entities/Player/PlayerController.cs");
            Assert.That(SourceLint.MethodBody(controllerSource, "private void ResolveDeath()"),
                Does.Contain("_telekinesis?.Drop("), "Death must drop the held object.");
            Assert.That(SourceLint.MethodBody(controllerSource, "private void EnterDowned()"),
                Does.Contain("_telekinesis?.Drop("), "Downed must drop the held object.");
            Assert.That(SourceLint.MethodBody(controllerSource, "public bool ScriptControlEnabled"),
                Does.Contain("_telekinesis?.Drop("), "controlOff must drop the held object.");
        }

        // ── Pass 3: held shield deflection, electro metal box, thrown-object targets ───────────

        [Test]
        public void ShieldDeflection_SuccessKnocksHeldProp_DrainsOtbrosTele_AndReportsMaterial()
        {
            // AS3 Bullet.as:584-595 + Box.as:757-772 + UnitPlayer.as:1620-1623.
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f), massa: 25f);
            prop.definition.shield = 1f;
            prop.definition.materialId = 1;
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));
            Assert.IsTrue(player.TryGrab(), "precondition: the shield prop is held");

            player.Stats.TeleMult = 3f;
            player.Stats.AllDManaMult = 7f; // deliberately non-1 to prove otbrosTele ignores it
            player.Stats.MagicMana = 500f;

            int calls = 0;
            System.Func<float> rolls = () =>
            {
                calls++;
                return 0.5f; // first draw chance (0.5 < 1) -> deflect; second draw knock roll
            };

            bool deflected = player.TryDeflectBulletAlongSegment(
                new Vector2(60f, 120f), new Vector2(140f, 120f),
                FactionType.Monster, 10f, Vector2.right,
                rolls, out float hitT, out int material);

            Assert.IsTrue(deflected, "a successful shield roll must deflect and consume the bullet");
            Assert.AreEqual(2, calls, "one roll for bulChance and one for the knock scale (Box.as:759-761)");
            Assert.AreEqual(0.25f, hitT, Tolerance, "segment (60..140) meets the prop AABB at x=80 -> t=0.25");
            Assert.AreEqual(1, material, "Box.udarBullet returns the prop's mat");

            float massa = prop.GetAs3Massa(); // authored 25 / 50 = 0.5
            float expectedScale = TelekinesisMath.ShieldBulletKnockScale(0.5f, massa);
            Assert.AreEqual(2f, expectedScale, Tolerance, "(0.5*0.4+0.8)/0.5 = 2.0");

            MapObjectDynamicStateData state = prop.runtimeState.dynamicState;
            Assert.AreEqual(
                TelekinesisMath.PerFrameVelocityToPerSecond(10f * expectedScale),
                state.velocity.x, 1e-3f,
                "dx += knockx * otbros * _loc3_ (Box.as:767)");
            Assert.IsTrue(state.isHeldByTelekinesis,
                "TryApplyImpulse on a held prop keeps the hold flag (Pass 1 H-01).");

            float expectedCost = 3f * (10f * expectedScale) * 5f;
            Assert.AreEqual(500f - expectedCost, player.Stats.MagicMana, 1e-3f,
                "UnitPlayer.as:1620-1623: mana -= teleMult * param * 5, with no allDManaMult.");
        }

        [Test]
        public void ShieldDeflection_FailedRollAndNonShieldHeldPropsDoNotBlock()
        {
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f), massa: 25f);
            prop.definition.shield = 0.5f;
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));
            Assert.IsTrue(player.TryGrab());

            player.Stats.TeleMult = 3f;
            player.Stats.MagicMana = 500f;

            int calls = 0;
            System.Func<float> failingRoll = () =>
            {
                calls++;
                return 0.75f; // >= 0.5 -> miss
            };

            bool deflected = player.TryDeflectBulletAlongSegment(
                new Vector2(60f, 120f), new Vector2(140f, 120f),
                FactionType.Monster, 10f, Vector2.right,
                failingRoll, out float hitT, out _);

            Assert.IsFalse(deflected, "a failed shield roll does not deflect");
            Assert.That(hitT, Is.GreaterThanOrEqualTo(0f), "overlap is still reported so the bullet marks this prop tested");
            Assert.AreEqual(1, calls, "the knock roll is not drawn on a failed chance roll");
            Assert.AreEqual(0f, prop.runtimeState.dynamicState.velocity.x, Tolerance,
                "no knockback on a failed roll");
            Assert.AreEqual(500f, player.Stats.MagicMana, Tolerance,
                "no telekinetic mana drain on a failed roll");

            // Player-owned bullets are exempt (owner != World.w.gg) even with a perfect shield chance.
            prop.definition.shield = 1f;
            int playerRolls = 0;
            Assert.IsFalse(player.TryDeflectBulletAlongSegment(
                new Vector2(60f, 120f), new Vector2(140f, 120f),
                FactionType.Player, 10f, Vector2.right,
                () => { playerRolls++; return 0f; }, out _, out _));
            Assert.AreEqual(0, playerRolls, "a player-owned bullet never tests the held shield");

            // Non-shield prop: bulChance 0 -> does not block and draws no roll.
            prop.definition.shield = 0f;
            int nonShieldRolls = 0;
            Assert.IsFalse(player.TryDeflectBulletAlongSegment(
                new Vector2(60f, 120f), new Vector2(140f, 120f),
                FactionType.Monster, 10f, Vector2.right,
                () => { nonShieldRolls++; return 0f; }, out float nonShieldHit, out _));
            Assert.AreEqual(0, nonShieldRolls, "a non-shield held prop is not a shield");
            Assert.AreEqual(-1f, nonShieldHit, Tolerance);
            Assert.AreEqual(0f, prop.runtimeState.dynamicState.velocity.x, Tolerance);
            Assert.AreEqual(500f, player.Stats.MagicMana, Tolerance);
        }

        [Test]
        public void Projectile_HeldShieldPureHelpers_MatchBoxAndBulletRules()
        {
            Assert.IsFalse(Projectile.ShouldHeldPropDeflectBullet(FactionType.Player, 1f, 0f),
                "owner == player never deflects");
            Assert.IsTrue(Projectile.ShouldHeldPropDeflectBullet(FactionType.Monster, 0.5f, 0.49f));
            Assert.IsFalse(Projectile.ShouldHeldPropDeflectBullet(FactionType.Monster, 0.5f, 0.5f),
                "strict Math.random() < bulChance");
            Assert.IsFalse(Projectile.ShouldHeldPropDeflectBullet(FactionType.Monster, 0f, 0f),
                "bulChance 0 is not a shield");

            Assert.AreEqual(3f, Projectile.HeldPropDeflectionKnockScale(0.5f, 0.1f), Tolerance,
                "scale is clamped at 3 (Box.as:763-766)");
            Assert.AreEqual(2f, Projectile.HeldPropDeflectionKnockScale(0.5f, 0.5f), Tolerance);
            Assert.IsTrue(TelekinesisMath.SegmentIntersectsRect(
                new Vector2(-10f, 5f), new Vector2(10f, 5f), new Rect(0f, 0f, 5f, 10f)));
            Assert.IsFalse(TelekinesisMath.SegmentIntersectsRect(
                new Vector2(-10f, 5f), new Vector2(-1f, 5f), new Rect(0f, 0f, 5f, 10f)));
        }

        [Test]
        public void TryGrab_MetalBoxInElectroRoom_RefusesGrabAndShocksPlayer()
        {
            // UnitPlayer.as:1797-1801 — a mat == 1 box in a live field shocks and returns.
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            var room = CreateRoomWithProp(out ObjectInstance prop, propPosition: new Vector2(100f, 100f));
            prop.attributes.Add(new MapObjectAttributeData { key = "mat", value = "1" });
            room.electroDamage = 100f;
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 115f));

            bool grabbed = player.TryGrab();

            Assert.IsFalse(grabbed, "the metal box must be refused in a live electric field");
            Assert.IsNull(player.HeldObject);
            Assert.IsFalse(prop.runtimeState.dynamicState.isHeldByTelekinesis);
            Assert.AreEqual(1, player.ElectroDamageEventCount, "electroDamage was triggered before refusing");
            Assert.AreEqual(100f, player.LastElectroDamage, Tolerance);

            // The same box in a dead room is grab-able, so the refusal is the field and not the prop.
            room.electroDamage = 0f;
            Assert.IsTrue(player.TryGrab());
        }

        [Test]
        public void ThrownObject_CanBeGrabbedHeldWithoutGravity_AndThrownAdditively()
        {
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            RoomInstance room = CreateRoom();
            ThrownObject thrown = CreateThrownObject(new Vector2(100f, 100f), velocityPxPerFrame: new Vector2(2f, 0f));
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 100f));

            Assert.IsTrue(player.TryGrab(), "AS3 PhisBullet is a liftable Obj (levitPoss true, massa 0.1)");
            Assert.AreSame(thrown, player.HeldThrown);
            Assert.IsTrue(thrown.IsHeldByTelekinesis);
            Assert.AreEqual(3f, thrown.OnCursorPriority, Tolerance, "PhisBullet.onCursor priority is 3");

            // Hold: move the cursor outside the 15 px deadzone and step one canonical frame.
            player.SetCursorWorldPixels(new Vector2(200f, 100f));
            player.UpdateHold(1f / 30f);
            thrown.SimTick(0);

            ThrownObjectState held = GetThrownState(thrown);
            Assert.Greater(held.PositionPx.x, 100f, "the held throw accelerates toward the cursor");
            Assert.AreEqual(100f, held.PositionPx.y, 1e-4f,
                "levit branch suppresses gravity — a held grenade does not fall (PhisBullet.as:50-54)");

            // Throw: additive velocity impulse, same cost as a prop.
            player.Stats.ThrowForce = 25f;
            player.Stats.ThrowDmagic = 200f;
            player.Stats.MagicMana = 500f;
            ThrownObjectState beforeThrow = GetThrownState(thrown);
            Vector2 objCentre = thrown.RoomLocalPosition(Vector2.zero);
            Vector2 feet = new Vector2(0f, 100f);
            Vector2 playerCentre = feet + new Vector2(0f, TelekinesisMath.PlayerThrowCenterHeightPixels);
            float cost = TelekinesisMath.ThrowCost(thrown.GetAs3Massa(), 25f, 200f, player.Stats.AllDManaMult);
            TelekinesisMath.ThrowImpulse(
                objCentre.x, -objCentre.y, 0f,
                playerCentre.x, -playerCentre.y, 0f,
                25f, 500f, cost,
                out float ix, out float iy);
            Vector2 expectedDeltaPerFrame = new Vector2(ix, -iy);

            Assert.IsTrue(player.TryThrow());
            Assert.IsFalse(player.IsHoldingObject);
            Assert.IsFalse(thrown.IsHeldByTelekinesis);
            ThrownObjectState afterThrow = GetThrownState(thrown);
            Assert.AreEqual(beforeThrow.VelocityPxPerFrame.x + expectedDeltaPerFrame.x,
                afterThrow.VelocityPxPerFrame.x, 1e-3f,
                "throw adds dx += vec.x (UnitPlayer.as:1878-1879)");
            Assert.AreEqual(beforeThrow.VelocityPxPerFrame.y + expectedDeltaPerFrame.y,
                afterThrow.VelocityPxPerFrame.y, 1e-3f,
                "throw adds dy += vec.y (UnitPlayer.as:1878-1879)");
            Assert.AreEqual(500f - cost, player.Stats.MagicMana, 1e-3f);
        }

        [Test]
        public void ThrownObject_FuseExpiry_DropsCleanlyBeforeDetonation()
        {
            var player = CreatePlayer(playerPositionPixels: new Vector2(0f, 100f), mana: 500f);
            RoomInstance room = CreateRoom();
            ThrownObject thrown = CreateThrownObject(new Vector2(100f, 100f));
            player.SetRoom(room);
            player.SetCursorWorldPixels(new Vector2(100f, 100f));
            Assert.IsTrue(player.TryGrab());
            Assert.IsTrue(thrown.IsHeldByTelekinesis);

            SetPrivateField(thrown, "_fuseTicks", 1);
            thrown.SimTick(0);

            Assert.IsFalse(player.IsHoldingObject,
                "PhisBullet.as:116-124: at liv == 3 dropTeleObj runs before the explosion");
            Assert.IsNull(player.HeldThrown);
            Assert.IsFalse(thrown.IsHeldByTelekinesis);
            Assert.IsNull(thrown.OnTelekineticDropRequested, "the drop callback is cleared after use");
            Assert.IsTrue(GetPrivateField<bool>(thrown, "_pendingDetonate"),
                "the explosion itself remains deferred to the view/LateUpdate pass");
        }

        private ThrownObject CreateThrownObject(Vector2 worldPx, Vector2 velocityPxPerFrame = default)
        {
            var go = new GameObject("TestThrownObject");
            _spawnedObjects.Add(go);
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();
            ThrownObject thrown = go.AddComponent<ThrownObject>();

            SetPrivateField(thrown, "_isInitialized", true);
            SetPrivateField(thrown, "_registeredOnSimLoop", true);
            SetPrivateField(thrown, "_probe", new StubThrownProbe());
            SetPrivateField(thrown, "_fuseTicks", 100);
            SetPrivateField(thrown, "_simState", new ThrownObjectState
            {
                PositionPx = worldPx,
                VelocityPxPerFrame = velocityPxPerFrame,
            });
            return thrown;
        }

        private static ThrownObjectState GetThrownState(ThrownObject thrown)
            => GetPrivateField<ThrownObjectState>(thrown, "_simState");

        private static void SetPrivateField(object target, string fieldName, object value)
        {
            FieldInfo field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field, $"missing private field '{fieldName}' on {target.GetType().Name}");
            field.SetValue(target, value);
        }

        private static T GetPrivateField<T>(object target, string fieldName)
        {
            FieldInfo field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field, $"missing private field '{fieldName}' on {target.GetType().Name}");
            return (T)field.GetValue(target);
        }

        private sealed class StubThrownProbe : IThrownTileProbe
        {
            public Rect RoomBoundsPx { get; } = new Rect(0f, 0f, 640f, 640f);
            public bool IsSolidAt(Vector2 worldPx) => false;
            public Rect CellBoundsAt(Vector2 worldPx) => new Rect(0f, 0f, 40f, 40f);
        }

        private static bool ContainsInBounds(Rect bounds, Vector2 point)
        {
            return point.x > bounds.xMin && point.x < bounds.xMax
                && point.y > bounds.yMin && point.y < bounds.yMax;
        }

        private sealed class AlarmRecordingUnit : UnitController
        {
            public int AlarmCalls;
            public Vector2 LastAlarmSource;

            public override void Alarma(float sourceX = -1f, float sourceY = -1f)
            {
                AlarmCalls++;
                LastAlarmSource = new Vector2(sourceX, sourceY);
            }
        }

        private sealed class FakeCommandContext : PlayerCommandExecutor.IPlayerContext
        {
            public GameObject Self => null;
            public float AttackForever => 0f;
            public bool AttackPossible => true;
            public bool SatsHasQueuedShots => false;
            public bool SatsIsActive => false;
            public void InvalidateSats(PFE.Systems.Combat.Sats.SatsInvalidationReason reason) { }
            public bool IsDowned => false;
            public bool ControlActive => true;
            public bool WorldPaused => false;
            public bool IsGrounded => true;
            public bool InBaseRoom => false;
            public bool IsLurked => false;
            public bool IsAlicorn => false;
            public bool ActionHeld => false;
            public PFE.Systems.Interaction.IInteractable FindCursorTarget() => null;
            public PFE.Systems.Interaction.IInteractable FindInteractTarget() => null;
            public bool BeginOrPerformInteract(PFE.Systems.Interaction.IInteractable target) => false;
            public void MirrorLocomotionState(bool isGrounded, bool isRunning) { }
            public void MirrorLegacyGrounded(bool isGrounded) { }
            public void ApplyFallbackMotor(Vector2 processedMoveInput) { }
        }
    }
}
