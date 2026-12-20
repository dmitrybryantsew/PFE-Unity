using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Player;
using PFE.Entities.Units;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;

namespace PFE.Tests.Editor.Map
{
    /// <summary>
    /// Pins the AS3 prop-physics constants and the room heartbeat's step rate.
    ///
    /// <para><b>Why these exist.</b> <c>RoomObjectPhysicsLayer</c> had a gravity value 2× too strong
    /// (1800 vs AS3's 900 px/s²), a substep limit of 8 against AS3's 9, no terminal-velocity clamp at
    /// all, an invented air-drag force AS3 does not have, and — the real defect — it was stepped once
    /// per <i>rendered frame</i> with a hardcoded 1/60, so simulated time advanced by (fps / 60) per
    /// real second: correct only at exactly 60 fps, 2.4× fast at 144 fps and 2× <i>slow</i> at 30 fps.
    /// None of those numbers was asserted anywhere, which is exactly how they
    /// coexisted. Every assertion names the wrong value it guards against.</para>
    ///
    /// <para>AS3 authority: <c>fe/loc/Box.as</c> (props) and <c>fe/World.as</c> (constants).</para>
    /// </summary>
    [TestFixture]
    public class RoomObjectPhysicsLayerTests
    {
        private const float Tolerance = 1e-3f;

        /// <summary>One AS3 frame. The step that makes velocity and displacement match AS3.</summary>
        private static readonly float As3Frame = 1f / SimClock.CanonicalTicksPerSecond;

        // ── The constants, against their AS3 lines ───────────────────────────────────────────

        [Test]
        public void Gravity_IsWorldDdyScaledToPixelsPerSecond()
        {
            // World.ddy = 1 px/frame² (World.as:46), applied once per 30 Hz frame (Box.as:895).
            Assert.AreEqual(900f, RoomObjectPhysicsLayer.GravityPixelsPerSecond, Tolerance,
                "1 px/frame² × 30² = 900 px/s².");

            Assert.That(RoomObjectPhysicsLayer.GravityPixelsPerSecond, Is.Not.EqualTo(1800f).Within(Tolerance),
                "1800 was the shipped value: exactly 2× too strong, the same doubling as the divergent " +
                "ddy literals reconciled in the projectile census.");
        }

        [Test]
        public void TerminalFallSpeed_IsWorldMaxdyScaledToPixelsPerSecond()
        {
            // Box.as:893 gates the integrator on `dy < World.maxdy`; World.maxdy = 20 px/frame.
            Assert.AreEqual(600f, RoomObjectPhysicsLayer.MaxFallSpeedPixelsPerSecond, Tolerance,
                "20 px/frame × 30 = 600 px/s.");

            Assert.That(RoomObjectPhysicsLayer.MaxFallSpeedPixelsPerSecond,
                Is.Not.EqualTo(float.PositiveInfinity).Within(Tolerance),
                "The port had no clamp at all, so a long fall exceeded AS3's terminal velocity.");
        }

        [Test]
        public void GroundFriction_MatchesTheAs3LandingRule()
        {
            // Box.as:1078-1085: `dx *= 0.92`, and `dx = 0` when |dx| < 5 px/frame.
            Assert.AreEqual(0.92f, RoomObjectPhysicsLayer.GroundFriction, Tolerance,
                "AS3 damps horizontal speed by 8% per frame on landing.");
            Assert.AreEqual(5f, RoomObjectPhysicsLayer.GroundStopPixelsPerFrame, Tolerance);
            Assert.AreEqual(150f, RoomObjectPhysicsLayer.GroundStopPixelsPerSecond, Tolerance,
                "5 px/frame × 30 = 150 px/s.");

            Assert.That(RoomObjectPhysicsLayer.GroundFriction, Is.Not.EqualTo(0.5f).Within(Tolerance),
                "The old GroundDrag/AirDrag model damped far harder and had no AS3 counterpart.");
        }

        [Test]
        public void SubstepDistance_IsWorldMaxdelta()
        {
            // World.as:52 — maxdelta = 9. The port used 8.
            Assert.AreEqual(9f, RoomObjectPhysicsLayer.SubstepDistancePixels, Tolerance);

            Assert.That(RoomObjectPhysicsLayer.SubstepDistancePixels, Is.Not.EqualTo(8f).Within(Tolerance),
                "8 was the shipped value; AS3's World.maxdelta is 9.");
        }

        [Test]
        public void LegacyPerFrameDeltaTime_IsTheSixtiethStep_NotTheSimStep()
        {
            // The two drivers must not be confused: the legacy per-frame path keeps 1/60, while the
            // sim-driven heartbeat steps by SimClock.SimDt (1/30).
            Assert.AreEqual(1f / 60f, RoomObjectPhysicsLayer.LegacyPerFrameDeltaTime, 1e-6f);
            Assert.That(RoomObjectPhysicsLayer.LegacyPerFrameDeltaTime,
                Is.Not.EqualTo(As3Frame).Within(1e-6f),
                "If these ever coincide the rate fix has been silently reverted.");
        }

        // ── SubstepCount: Box.as:610-620 ─────────────────────────────────────────────────────

        [Test]
        public void SubstepCount_MatchesAs3FloorPlusOne()
        {
            // AS3: floor(max / maxdelta) + 1. Note it already yields 1 below the limit, which is why
            // AS3 needs no separate small-move branch.
            Assert.AreEqual(1, RoomObjectPhysicsLayer.SubstepCount(0f));
            Assert.AreEqual(1, RoomObjectPhysicsLayer.SubstepCount(8.9f));
            Assert.AreEqual(2, RoomObjectPhysicsLayer.SubstepCount(9f));
            Assert.AreEqual(2, RoomObjectPhysicsLayer.SubstepCount(17f));
            Assert.AreEqual(3, RoomObjectPhysicsLayer.SubstepCount(18f));
            Assert.AreEqual(4, RoomObjectPhysicsLayer.SubstepCount(27f));
        }

        [Test]
        public void SubstepCount_DiffersFromTheOldCeilOverEight_InTheBandWhereItMattered()
        {
            // The old form was ceil(max / 8) with a floor of 1. It agrees at small distances and
            // diverges in bands; 17 px is the smallest discriminating case (old 3, AS3 2). Asserting
            // the difference keeps the formula from being "simplified" back to the old one.
            Assert.AreEqual(2, RoomObjectPhysicsLayer.SubstepCount(17f),
                "ceil(17/8) = 3, so a regression to the old formula shows up here.");
            Assert.AreEqual(3, RoomObjectPhysicsLayer.SubstepCount(25f),
                "ceil(25/8) = 4, AS3 gives 3.");
        }

        // ── IntegrateFallSpeed: Box.as:893-899 ───────────────────────────────────────────────

        [Test]
        public void IntegrateFallSpeed_OneAs3Frame_IsOnePixelPerFrame()
        {
            // 900 px/s² × 1/30 s = 30 px/s, which is exactly 1 px/frame — the AS3 `dy += 1`.
            Assert.AreEqual(-30f, RoomObjectPhysicsLayer.IntegrateFallSpeed(0f, As3Frame), Tolerance);

            Assert.That(RoomObjectPhysicsLayer.IntegrateFallSpeed(0f, As3Frame),
                Is.Not.EqualTo(-60f).Within(Tolerance),
                "-60 is what the old 1800 px/s² produced: 2 px/frame.");
        }

        [Test]
        public void IntegrateFallSpeed_ClampsAtTerminalVelocity_AndStaysThere()
        {
            float vy = 0f;
            for (int i = 0; i < 40; i++)
            {
                vy = RoomObjectPhysicsLayer.IntegrateFallSpeed(vy, As3Frame);
            }

            Assert.AreEqual(-600f, vy, Tolerance, "20 px/frame is AS3's ceiling (World.maxdy).");

            // Already at the ceiling: must not accelerate further.
            Assert.AreEqual(-600f, RoomObjectPhysicsLayer.IntegrateFallSpeed(vy, As3Frame), Tolerance);
        }

        [Test]
        public void IntegrateFallSpeed_VelocityIsStepSizeIndependent()
        {
            // Same wall time, two step sizes: velocity must agree. (Displacement does NOT agree — this
            // is semi-implicit Euler, and matching AS3's displacement is the whole reason the sim
            // path uses 1/30 rather than 1/60.)
            float oneFrame = RoomObjectPhysicsLayer.IntegrateFallSpeed(0f, As3Frame);
            float twoHalves = RoomObjectPhysicsLayer.IntegrateFallSpeed(
                RoomObjectPhysicsLayer.IntegrateFallSpeed(0f, As3Frame * 0.5f), As3Frame * 0.5f);

            Assert.AreEqual(oneFrame, twoHalves, Tolerance);
        }

        // ── ApplyGroundFriction: Box.as:1078-1085 ────────────────────────────────────────────

        [Test]
        public void ApplyGroundFriction_StopsOutrightBelowTheThreshold()
        {
            Assert.AreEqual(0f, RoomObjectPhysicsLayer.ApplyGroundFriction(0f, As3Frame), Tolerance);
            Assert.AreEqual(0f, RoomObjectPhysicsLayer.ApplyGroundFriction(149f, As3Frame), Tolerance);

            // Exactly at the threshold is NOT below it, so it is damped rather than zeroed.
            Assert.AreEqual(150f * 0.92f, RoomObjectPhysicsLayer.ApplyGroundFriction(150f, As3Frame),
                Tolerance);
        }

        [Test]
        public void ApplyGroundFriction_DampsEightPercentPerAs3Frame()
        {
            Assert.AreEqual(184f, RoomObjectPhysicsLayer.ApplyGroundFriction(200f, As3Frame), Tolerance);
            Assert.AreEqual(-184f, RoomObjectPhysicsLayer.ApplyGroundFriction(-200f, As3Frame), Tolerance,
                "Friction is symmetric — it must not push a left-moving prop right.");
        }

        [Test]
        public void ApplyGroundFriction_IsRateIndependentOverOneAs3Frame()
        {
            float oneFrame = RoomObjectPhysicsLayer.ApplyGroundFriction(200f, As3Frame);
            float twoHalves = RoomObjectPhysicsLayer.ApplyGroundFriction(
                RoomObjectPhysicsLayer.ApplyGroundFriction(200f, As3Frame * 0.5f), As3Frame * 0.5f);

            Assert.AreEqual(oneFrame, twoHalves, Tolerance,
                "The rate is expressed as Pow(0.92, dt × 30) precisely so both drivers decay alike.");
        }
    }

    /// <summary>
    /// The room heartbeat's rate, asserted through the real <see cref="RoomInstance"/> the layer is
    /// stepped from — the pure tests above cannot catch the layer being handed the wrong delta.
    /// </summary>
    [TestFixture]
    public class RoomPropStepRateTests
    {
        private const float Tolerance = 1e-3f;
        private static readonly float As3Frame = 1f / SimClock.CanonicalTicksPerSecond;

        /// <summary>
        /// A room with one dynamic prop in mid-air. Mirrors the setup in <c>RoomInstanceTests</c>; kept
        /// local so this fixture reads on its own.
        /// </summary>
        /// <remarks>
        /// <b>The prop carries attributes, not a <see cref="MapObjectDefinition"/>.</b> It used to be
        /// built with <c>ScriptableObject.CreateInstance</c>, and that single call made every fixture
        /// in this class <i>unrunnable outside the editor</i>: creating a ScriptableObject is an ECall
        /// into the engine, so the offline runner died with
        /// <c>SecurityException: ECall methods must be packaged into a system module</c> before any
        /// assertion ran. The instance-side resolver reads the same authored data either way
        /// (<c>RoomInstance.GetResolvedPhysicalCapability</c>), and <c>tip=box</c> with a 1×1
        /// footprint resolves to <c>DynamicTelekinetic</c> — asserted below so a classifier change
        /// cannot quietly turn these props into something the layer refuses to step.
        /// </remarks>
        private static RoomInstance CreateRoomWithProp(out ObjectInstance prop, Vector2 position)
        {
            RoomInstance room = new RoomInstance
            {
                id = "test_room_0_0",
                width = WorldConstants.ROOM_WIDTH,
                height = WorldConstants.ROOM_HEIGHT,
                landPosition = new Vector3Int(0, 0, 0)
            };
            room.InitializeTiles();

            prop = new ObjectInstance
            {
                objectId = "woodbox",
                objectType = "box",
                definitionId = "woodbox",
                position = position,
                attributes = new System.Collections.Generic.List<MapObjectAttributeData>
                {
                    new MapObjectAttributeData { key = "size", value = "1" },
                    new MapObjectAttributeData { key = "wid", value = "1" },
                    new MapObjectAttributeData { key = "tip", value = "box" }
                },
                runtimeState = new MapObjectRuntimeStateData()
            };
            prop.runtimeState.dynamicState.velocity = Vector2.zero;

            Assert.AreEqual(MapObjectPhysicalCapability.DynamicTelekinetic,
                prop.GetResolvedPhysicalCapability(),
                "Precondition: the prop must resolve to the capability every test in this class " +
                "assumes. Without a definition the classifier decides, and 'tip=box' + a 1x1 " +
                "footprint is the DynamicTelekinetic case.");

            room.objects.Add(prop);
            room.Activate();
            return room;
        }

        [Test]
        public void Update_ExplicitAs3Step_AdvancesExactlyOneAs3Frame()
        {
            RoomInstance room = CreateRoomWithProp(out ObjectInstance prop, new Vector2(120f, 120f));

            room.Update(As3Frame);

            Assert.AreEqual(-30f, prop.runtimeState.dynamicState.velocity.y, Tolerance,
                "One AS3 frame of gravity is 1 px/frame, i.e. 30 px/s.");
            Assert.AreEqual(119f, prop.position.y, Tolerance,
                "Semi-implicit Euler moves 1 px in the first frame, matching AS3 exactly.");
        }

        [Test]
        public void Update_DefaultStep_IsStillTheLegacySixtieth()
        {
            RoomInstance room = CreateRoomWithProp(out ObjectInstance prop, new Vector2(120f, 120f));

            room.Update();

            Assert.AreEqual(-15f, prop.runtimeState.dynamicState.velocity.y, Tolerance,
                "The no-argument overload keeps the historical 1/60 step so the per-frame driver's " +
                "behaviour is unchanged; only the sim-driven path passes 1/30.");
        }

        [Test]
        public void Update_VelocityAfterOneAs3Frame_IsStepSizeIndependent()
        {
            RoomInstance oneFrame = CreateRoomWithProp(out ObjectInstance a, new Vector2(120f, 120f));
            RoomInstance twoHalves = CreateRoomWithProp(out ObjectInstance b, new Vector2(120f, 120f));

            oneFrame.Update(As3Frame);
            twoHalves.Update(As3Frame * 0.5f);
            twoHalves.Update(As3Frame * 0.5f);

            Assert.AreEqual(a.runtimeState.dynamicState.velocity.y,
                b.runtimeState.dynamicState.velocity.y, Tolerance,
                "Same wall time must give the same velocity whichever driver ran — this is the " +
                "property the per-frame 1/60 step violated.");
        }

        [Test]
        public void Update_GroundedProp_AppliesAs3GroundFriction()
        {
            RoomInstance room = CreateRoomWithProp(out ObjectInstance prop, new Vector2(120f, 120f));

            // Force contact, then give it horizontal speed above the stop threshold.
            prop.runtimeState.dynamicState.isGrounded = true;
            prop.runtimeState.dynamicState.velocity = new Vector2(200f, 0f);

            room.Update(As3Frame);

            Assert.AreEqual(184f, prop.runtimeState.dynamicState.velocity.x, Tolerance,
                "200 px/s × 0.92 = 184 px/s after one AS3 frame in contact.");
        }

        // ── fracLevit: the thrower's immunity, and where it ends ─────────────────────────────
        //
        // AS3 `Obj.fracLevit` (Obj.as:34) is stamped by the three grab sites
        // (UnitBossAlicorn.as:632, UnitAlicorn.as:1181, UnitPlayer.as:1830), read by `Box.attDrop`
        // (Box.as:924) to spare the throwing side, and cleared in exactly one place — the
        // `stay = true` branch of the free-prop landing (Box.as:1104). The three fixtures below pin
        // the stamp, the clear, and the fact that the clear is gated on `stay` rather than on "not
        // held". The query-side half of the gate is in MapObjectShelfRuleTests.

        [Test]
        public void TrySetTelekineticHold_StampsTheHoldersFactionOnTheProp()
        {
            RoomInstance room = CreateRoomWithProp(out ObjectInstance prop, new Vector2(120f, 120f));

            // 16 / 4 px per frame is UnitAlicorn.as:65-67's teleSpeed / teleAccel.
            Assert.IsTrue(room.ObjectPhysicsLayer.TrySetTelekineticHold(
                prop, new Vector2(120f, 200f), 16f, 4f, (int)FactionType.Monster));

            Assert.AreEqual((int)FactionType.Monster, prop.runtimeState.dynamicState.fracLevit,
                "`this.teleObj.fracLevit = fraction;` — the holder's own faction rides on the prop, " +
                "which is what lets Box.as:924 spare her. Without this line the boss's throw hits " +
                "the boss.");

            // The room-level wrapper forwards it too. It has no live caller today, and that is
            // precisely why it would be easy to leave dropping the argument.
            RoomInstance other = CreateRoomWithProp(out ObjectInstance prop2, new Vector2(120f, 120f));
            Assert.IsTrue(other.TryHoldObject(prop2, new Vector2(120f, 200f), (int)FactionType.Player));
            Assert.AreEqual((int)FactionType.Player, prop2.runtimeState.dynamicState.fracLevit);
        }

        [Test]
        public void StepHeldProp_KeepsTheFactionStampForTheWholeCarry()
        {
            RoomInstance room = CreateRoomWithProp(out ObjectInstance prop, new Vector2(120f, 300f));

            Assert.IsTrue(room.ObjectPhysicsLayer.TrySetTelekineticHold(
                prop, new Vector2(120f, 300f), 16f, 4f, (int)FactionType.Monster));

            for (int i = 0; i < 10; i++)
            {
                room.Update(As3Frame);
            }

            Assert.AreEqual((int)FactionType.Monster, prop.runtimeState.dynamicState.fracLevit,
                "Box.as:1104's clear lives in the free-prop branch, and StepHeldObject returns " +
                "before it — so a carried prop stays immune for as long as it is carried, which is " +
                "the entire window in which the boss waves a crate at the player.");
        }

        [Test]
        public void StepFreeProp_ClearsTheFactionStampOnlyWhenItComesToRest()
        {
            // Bottom edge half a pixel above the room floor: one AS3 frame of gravity moves it 1 px
            // down, the room bound refuses that, and the prop is grounded and at rest on the very
            // first step.
            RoomInstance room = CreateRoomWithProp(out ObjectInstance landed, new Vector2(120f, 0.5f));
            landed.runtimeState.dynamicState.fracLevit = (int)FactionType.Monster;

            room.Update(As3Frame);

            Assert.IsTrue(landed.runtimeState.dynamicState.isGrounded, "precondition: it landed.");
            Assert.IsTrue(landed.runtimeState.dynamicState.stay, "precondition: it is at rest.");
            Assert.AreEqual(0, landed.runtimeState.dynamicState.fracLevit,
                "`if(!levit && (!isPlav || ddyPlav > 0)) { stay = true; isThrow = false; " +
                "fracLevit = 0; }` (Box.as:1104) — the immunity ends the moment the prop stops.");

            // The absent control: same prop, same stamp, still in the air. If the clear were written
            // as "clear whenever the prop is free" instead of "clear when it is at rest", the two
            // fixtures would be indistinguishable and a thrown crate would be harmless to everyone
            // from the instant it left her grip — which is the opposite failure to the one being
            // fixed, and equally invisible from outside.
            RoomInstance air = CreateRoomWithProp(out ObjectInstance falling, new Vector2(120f, 300f));
            falling.runtimeState.dynamicState.fracLevit = (int)FactionType.Monster;

            air.Update(As3Frame);

            Assert.IsFalse(falling.runtimeState.dynamicState.isGrounded, "precondition: still falling.");
            Assert.AreEqual((int)FactionType.Monster, falling.runtimeState.dynamicState.fracLevit,
                "A prop still in the air from her own throw must stay immune to her all the way down.");
        }
    }

    /// <summary>
    /// The heartbeat's position in the tick order. Cheap to assert and load-bearing: the room must be
    /// stepped before the player motor, or the motor collides against a room that has not moved yet.
    /// </summary>
    [TestFixture]
    public class RoomHeartbeatTickOrderTests
    {
        [Test]
        public void GameLoopManager_Heartbeat_RunsBeforeThePlayerMotor()
        {
            // Only TickOrder is touched, so the null dependencies are never dereferenced.
            var heartbeat = new GameLoopManager(null, null, null, null, null, null, null);

            Assert.AreEqual(SimTickOrder.RoomState, heartbeat.TickOrder);
            Assert.Less(heartbeat.TickOrder, SimTickOrder.PlayerMotor,
                "Room state must be established before anything moves inside it.");
        }
    }

    /// <summary>
    /// Pass 1 parity guards for the shared prop physics layer — AS3 <c>Box.as:570-1142</c> and
    /// <c>UnitAlicorn</c>/<c>UnitBossAlicorn</c> telekinetic release.
    /// </summary>
    [TestFixture]
    public class RoomObjectPhysicsLayerPass1Tests
    {
        private const float As3Frame = 1f / 30f;
        private const float Tolerance = 1e-3f;

        static RoomInstance MakeRoom()
        {
            var room = new RoomInstance
            {
                id = "test_room_0_0",
                width = WorldConstants.ROOM_WIDTH,
                height = WorldConstants.ROOM_HEIGHT,
                landPosition = new Vector3Int(0, 0, 0)
            };
            room.InitializeTiles();
            return room;
        }

        static ObjectInstance MakeProp(Vector2 position, string size = "1", string wid = "1")
        {
            var prop = new ObjectInstance
            {
                objectId = "woodbox",
                objectType = "box",
                position = position,
                attributes = new List<MapObjectAttributeData>
                {
                    new MapObjectAttributeData { key = "size", value = size },
                    new MapObjectAttributeData { key = "wid", value = wid },
                    new MapObjectAttributeData { key = "tip", value = "box" },
                },
                runtimeState = new MapObjectRuntimeStateData()
            };
            prop.InitializeDynamicRuntimeState();
            return prop;
        }

        static RoomInstance MakeRoomWithProp(Vector2 position, out ObjectInstance prop, string size = "1", string wid = "1")
        {
            RoomInstance room = MakeRoom();
            prop = MakeProp(position, size, wid);
            room.AddObject(prop);
            return room;
        }

        [Test]
        public void Grab_PreservesVelocityAndThrowFlags_AndDropPreservesMomentum()
        {
            RoomInstance room = MakeRoomWithProp(new Vector2(120f, 200f), out ObjectInstance prop);
            RoomObjectPhysicsLayer layer = room.ObjectPhysicsLayer;
            MapObjectDynamicStateData state = prop.runtimeState.dynamicState;
            state.velocity = new Vector2(300f, -150f);
            state.isThrown = true;
            state.throwGraceTicks = 4;

            Assert.IsTrue(layer.TrySetTelekineticHold(prop, new Vector2(200f, 240f), 16f, 4f, (int)FactionType.Monster));

            Assert.AreEqual(300f, state.velocity.x, Tolerance, "AS3 upTeleObj never zeroes dx/dy.");
            Assert.AreEqual(-150f, state.velocity.y, Tolerance);
            Assert.IsTrue(state.isThrown, "grabbing must not clobber Box.isThrow");
            Assert.AreEqual(4, state.throwGraceTicks, "grabbing must not clobber Box.t_throw");
            Assert.IsFalse(state.isGrounded);
            Assert.IsTrue(state.isHeldByTelekinesis);
            Assert.AreEqual((int)FactionType.Monster, state.fracLevit);

            Assert.IsTrue(layer.TryReleaseTelekineticHold(prop, Vector2.zero, treatAsThrow: false));
            Assert.AreEqual(300f, state.velocity.x, Tolerance, "a plain drop preserves momentum");
            Assert.AreEqual(-150f, state.velocity.y, Tolerance);
            Assert.IsFalse(state.isHeldByTelekinesis);
            Assert.IsFalse(state.hasTelekineticTarget);
        }

        [Test]
        public void ThrowRelease_AddsReleaseVelocity_AndSetsIsThrownForAnyProp()
        {
            RoomInstance room = MakeRoomWithProp(new Vector2(120f, 200f), out ObjectInstance prop);
            RoomObjectPhysicsLayer layer = room.ObjectPhysicsLayer;
            MapObjectDynamicStateData state = prop.runtimeState.dynamicState;
            state.velocity = new Vector2(300f, -150f);
            layer.TrySetTelekineticHold(prop, new Vector2(200f, 240f), 16f, 4f, (int)FactionType.Monster);

            Assert.IsTrue(layer.TryReleaseTelekineticHold(
                prop, new Vector2(600f, 30f), treatAsThrow: true, throwGraceTicks: 0));

            Assert.AreEqual(900f, state.velocity.x, Tolerance,
                "AS3 `teleObj.dx += vec.x` is additive, not a replace");
            Assert.AreEqual(-120f, state.velocity.y, Tolerance);
            Assert.IsTrue(state.isThrown);
            Assert.AreEqual(0, state.throwGraceTicks);

            // M-07: AS3 sets isThrow = true for a Box regardless of capability. A large prop resolves
            // to DynamicPassive, for which CanBeThrown() is false.
            RoomInstance passiveRoom = MakeRoomWithProp(new Vector2(120f, 200f), out ObjectInstance passive, size: "6", wid: "6");
            Assert.IsFalse(passive.CanBeThrown(), "precondition: DynamicPassive is not CanBeThrown()");
            Assert.IsTrue(passiveRoom.ObjectPhysicsLayer.TryReleaseTelekineticHold(
                passive, new Vector2(600f, 0f), treatAsThrow: true, throwGraceTicks: 0));
            Assert.IsTrue(passive.runtimeState.dynamicState.isThrown,
                "a telekinetic throw must set isThrown unconditionally, matching `if(teleObj is Box) isThrow = true`");
        }

        [Test]
        public void TryApplyImpulse_DoesNotClearTheHeldFlagOrTarget()
        {
            RoomInstance room = MakeRoomWithProp(new Vector2(120f, 200f), out ObjectInstance prop);
            RoomObjectPhysicsLayer layer = room.ObjectPhysicsLayer;
            Assert.IsTrue(layer.TrySetTelekineticHold(prop, new Vector2(200f, 240f), 16f, 4f, (int)FactionType.Monster));
            MapObjectDynamicStateData state = prop.runtimeState.dynamicState;
            Assert.IsTrue(state.isHeldByTelekinesis);
            Assert.IsTrue(state.hasTelekineticTarget);

            Assert.IsTrue(layer.TryApplyImpulse(prop, new Vector2(600f, 0f), treatAsThrow: false));

            Assert.IsTrue(state.isHeldByTelekinesis, "Box.as:767-769 adds dx/dy without clearing levit.");
            Assert.IsTrue(state.hasTelekineticTarget, "the hold target must survive an impulse on a held prop");
            Assert.AreEqual(600f, state.velocity.x, Tolerance);
        }

        [Test]
        public void HorizontalWallHit_ReboundsAtPointTwo_AndClearsIsThrown()
        {
            RoomInstance room = MakeRoom();
            room.tiles[4, 7] = new TileData
            {
                gridPosition = new Vector2Int(4, 7),
                physicsType = TilePhysicsType.Wall
            };
            ObjectInstance prop = MakeProp(new Vector2(130f, 300f));
            room.AddObject(prop);
            MapObjectDynamicStateData state = prop.runtimeState.dynamicState;
            state.velocity = new Vector2(330f, 0f);
            state.isThrown = true;

            room.ObjectPhysicsLayer.Update(room, As3Frame);

            Assert.AreEqual(-66f, state.velocity.x, Tolerance,
                "AS3 Box.as:1019-1022: dx > 10 rebounds as -dx * 0.2 (330 * -0.2)");
            Assert.IsFalse(state.isThrown, "a wall collision clears isThrow (Box.as:1029)");
        }

        [Test]
        public void HorizontalWallHit_AtOrBelowTenPixelsPerFrame_StopsDead()
        {
            RoomInstance room = MakeRoom();
            room.tiles[4, 7] = new TileData
            {
                gridPosition = new Vector2Int(4, 7),
                physicsType = TilePhysicsType.Wall
            };
            ObjectInstance prop = MakeProp(new Vector2(141f, 300f));
            room.AddObject(prop);
            MapObjectDynamicStateData state = prop.runtimeState.dynamicState;
            state.velocity = new Vector2(300f, 0f); // 10 px/frame — not > 10

            room.ObjectPhysicsLayer.Update(room, As3Frame);

            Assert.AreEqual(0f, state.velocity.x, Tolerance,
                "AS3 Box.as:1019-1026: dx > 10 strict, so exactly 10 px/frame stops dead");
        }

        [Test]
        public void LightPropFloorLanding_BouncesAtPointTwo_WhileHeavyPropStopsDead()
        {
            RoomInstance room = MakeRoom();
            room.tiles[2, 2] = new TileData
            {
                gridPosition = new Vector2Int(2, 2),
                physicsType = TilePhysicsType.Wall
            };
            ObjectInstance light = MakeProp(new Vector2(100f, 126f));
            light.runtimeState.dynamicState.velocity = new Vector2(0f, -300f);
            room.AddObject(light);

            room.ObjectPhysicsLayer.Update(room, As3Frame);

            Assert.AreEqual(66f, light.runtimeState.dynamicState.velocity.y, Tolerance,
                "falling 10 px/frame + 1 gravity = 11 px/frame > 5; massa 1 -> dy *= -0.2 (66 px/s up)");
            Assert.IsTrue(light.runtimeState.dynamicState.isGrounded);

            RoomInstance heavyRoom = MakeRoom();
            heavyRoom.tiles[2, 2] = new TileData
            {
                gridPosition = new Vector2Int(2, 2),
                physicsType = TilePhysicsType.Wall
            };
            ObjectInstance heavy = MakeProp(new Vector2(100f, 126f));
            heavy.attributes.Add(new MapObjectAttributeData { key = "massa", value = "100" }); // 2.0 > 1
            heavy.InitializeDynamicRuntimeState();
            heavy.runtimeState.dynamicState.velocity = new Vector2(0f, -300f);
            heavyRoom.AddObject(heavy);

            heavyRoom.ObjectPhysicsLayer.Update(heavyRoom, As3Frame);

            Assert.AreEqual(0f, heavy.runtimeState.dynamicState.velocity.y, Tolerance,
                "Box.as:1082-1085: massa > 1 stops dead");
        }

        [Test]
        public void RoomBoundary_LeftAndRight_ClampAndReverseHorizontalVelocity()
        {
            RoomInstance leftRoom = MakeRoomWithProp(new Vector2(25f, 300f), out ObjectInstance left);
            left.runtimeState.dynamicState.velocity = new Vector2(-300f, 0f);
            leftRoom.ObjectPhysicsLayer.Update(leftRoom, As3Frame);

            Assert.AreEqual(20f, left.position.x, Tolerance, "X = scX/2");
            Assert.Greater(left.runtimeState.dynamicState.velocity.x, 0f,
                "AS3 Box.as:974-978: dx = Math.abs(dx)");
            Assert.AreEqual(300f, left.runtimeState.dynamicState.velocity.x, Tolerance);

            RoomInstance rightRoom = MakeRoomWithProp(new Vector2(1890f, 300f), out ObjectInstance right);
            right.runtimeState.dynamicState.velocity = new Vector2(300f, 0f);
            rightRoom.ObjectPhysicsLayer.Update(rightRoom, As3Frame);

            const float roomWidthPixels = WorldConstants.ROOM_WIDTH * WorldConstants.TILE_SIZE;
            Assert.AreEqual(roomWidthPixels - 1f - 20f, right.position.x, Tolerance,
                "AS3 Box.as:979-983: X = spaceX*tileX - 1 - scX/2");
            Assert.Less(right.runtimeState.dynamicState.velocity.x, 0f);
            Assert.AreEqual(-300f, right.runtimeState.dynamicState.velocity.x, Tolerance);
        }

        [Test]
        public void Water_CancelsGravityAndDampsAtPointSixFive()
        {
            RoomInstance room = MakeRoomWithProp(new Vector2(100f, 200f), out ObjectInstance prop);
            room.tiles[2, 5].hasWater = true;
            MapObjectDynamicStateData state = prop.runtimeState.dynamicState;
            state.velocity = new Vector2(300f, -150f);

            room.ObjectPhysicsLayer.Update(room, As3Frame);

            Assert.AreEqual(195f, state.velocity.x, Tolerance, "300 * 0.65");
            Assert.AreEqual(-97.5f, state.velocity.y, Tolerance,
                "gravity is cancelled in water (not -180 * 0.65) and dy is damped by 0.65");
        }

        [Test]
        public void WaterDamping_TakesPrecedenceOverLevitDamping_OnAHeldProp()
        {
            RoomInstance room = MakeRoomWithProp(new Vector2(100f, 200f), out ObjectInstance prop);
            room.tiles[2, 5].hasWater = true;
            RoomObjectPhysicsLayer layer = room.ObjectPhysicsLayer;
            Vector2 centre = prop.GetApproximateBounds().center;
            Assert.IsTrue(layer.TrySetTelekineticHold(prop, centre, 8f, 1f, 0));
            MapObjectDynamicStateData state = prop.runtimeState.dynamicState;
            state.velocity = new Vector2(300f, 0f);

            layer.Update(room, As3Frame);

            Assert.AreEqual(195f, state.velocity.x, Tolerance,
                "Box.as:902-911: water's 0.65 replaces the levit 0.8 damping (which would leave 240)");
        }
    }

    /// <summary>
    /// Pass 1 guards for the unit side of the prop wiring, thrown-unit wall damage and the object
    /// physics layer fallback.
    /// </summary>
    [TestFixture]
    public class UnitObjectPhysicsLayerPass1Tests
    {
        private const float Tolerance = 1e-3f;

        static RoomInstance MakeRoomWithProp(Vector2 propPosition, out ObjectInstance prop)
        {
            var room = new RoomInstance
            {
                id = "test_room_0_0",
                width = WorldConstants.ROOM_WIDTH,
                height = WorldConstants.ROOM_HEIGHT,
                landPosition = new Vector3Int(0, 0, 0)
            };
            room.InitializeTiles();
            prop = new ObjectInstance
            {
                objectId = "woodbox",
                objectType = "box",
                position = propPosition,
                attributes = new List<MapObjectAttributeData>
                {
                    new MapObjectAttributeData { key = "size", value = "1" },
                    new MapObjectAttributeData { key = "wid", value = "1" },
                    new MapObjectAttributeData { key = "tip", value = "box" },
                },
                runtimeState = new MapObjectRuntimeStateData()
            };
            prop.InitializeDynamicRuntimeState();
            room.AddObject(prop);
            return room;
        }

        static UnitDefinition MakeDefinition()
        {
            var def = ScriptableObject.CreateInstance<UnitDefinition>();
            def.id = "littlepip";
            def.width = 0.5f;
            def.height = 0.7f;
            def.mass = 50f;
            def.damage = 10;
            return def;
        }

        [Test]
        public void ObjectPhysicsLayer_FallsBackToTheRoomsLayer_WhenNoSpawnerStampRan()
        {
            RoomInstance room = MakeRoomWithProp(new Vector2(100f, 100f), out _);
            var go = new GameObject("UnstampedUnit");
            try
            {
                go.AddComponent<Rigidbody2D>();
                go.AddComponent<BoxCollider2D>();
                var unit = go.AddComponent<UnitController>();
                Assert.IsNull(unit.GetComponent<UnitController>().ObjectPhysicsLayer,
                    "precondition: no tile query / stamp means no layer yet");

                unit.SetTileQuery(new UnifiedTileQueryService(room));

                Assert.IsNotNull(room.ExistingObjectPhysicsLayer);
                Assert.AreSame(room.ExistingObjectPhysicsLayer, unit.ObjectPhysicsLayer,
                    "C-01: ObjectPhysicsLayer must fall back to Room.ExistingObjectPhysicsLayer " +
                    "so a scene-prefab unit still sweeps props and traps.");
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void PlayerTarget_WithOnlyRoomFallback_TakesDamageAndKnockbackFromAFastProp()
        {
            RoomInstance room = MakeRoomWithProp(new Vector2(100f, 100f), out ObjectInstance prop);
            var go = new GameObject("UnstampedPlayerTarget");
            UnitDefinition def = MakeDefinition();
            try
            {
                go.SetActive(false);
                go.AddComponent<Rigidbody2D>().bodyType = RigidbodyType2D.Kinematic;
                go.AddComponent<BoxCollider2D>();
                go.AddComponent<PlayerController>();
                go.SetActive(true);
                go.transform.position = new Vector3(1f, 1f, 0f); // room-local feet (100, 100) px

                var player = go.GetComponent<PlayerController>();
                player.Initialize(def, new UnitStats(500f, 100f));
                player.SetTileQuery(new UnifiedTileQueryService(room));

                Assert.AreSame(room.ExistingObjectPhysicsLayer, player.ObjectPhysicsLayer,
                    "precondition: the fallback is what is being exercised");

                prop.runtimeState.dynamicState.velocity = new Vector2(0f, -450f); // 15 px/frame
                float hpBefore = player.CurrentHealth;

                player.SweepPropImpacts();

                Assert.Less(player.CurrentHealth, hpBefore,
                    "the fast overlapping prop must deal prop-impact damage (C-01)");
                Assert.Greater(player.VelocityPixelsPerFrame.sqrMagnitude, 0f,
                    "the momentum exchange must knock the player back");
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(def);
            }
        }

        [Test]
        public void TelekineticHoldState_StampsLevitationFracLevitAndGlow_AndLandingClearsFracLevit()
        {
            var go = new GameObject("HeldUnitState");
            try
            {
                go.AddComponent<Rigidbody2D>();
                var unit = go.AddComponent<UnitController>();

                unit.SetTelekineticHoldState(30, FactionType.Monster, showAura: true);

                Assert.AreEqual(30, unit.LevitationTicks);
                Assert.IsTrue(unit.IsLevitated);
                Assert.IsTrue(unit.IsHeldLevitated);
                Assert.IsFalse(unit.IsSelfLevitated);
                Assert.AreEqual((int)FactionType.Monster, unit.FracLevit);
                Assert.IsTrue(unit.IsTelekinesisGlowActive);

                unit.SetGrounded(true);
                Assert.AreEqual(0, unit.FracLevit, "a landing clears AS3 fracLevit (Unit.as:2383)");
                Assert.AreEqual(30, unit.LevitationTicks, "the landing itself does not zero levit");

                unit.ClearTelekineticHoldState();
                Assert.AreEqual(0, unit.LevitationTicks);
                Assert.IsFalse(unit.IsLevitated);
                Assert.AreEqual(0, unit.FracLevit);
                Assert.IsFalse(unit.IsTelekinesisGlowActive);
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void ThrowState_WallSlamGateThresholds_AndDamageFormula_MatchAs3()
        {
            Assert.IsTrue(UnitController.IsWallSlamImpact(
                UnitController.WallSideRight, 30, 10f, new Vector2(12.1f, 0f)));
            Assert.IsFalse(UnitController.IsWallSlamImpact(
                UnitController.WallSideRight, 30, 10f, new Vector2(12f, 0f)),
                "damWallSpeed is a strict comparison (dx > 12)");
            Assert.IsTrue(UnitController.IsWallSlamImpact(
                UnitController.WallSideLeft, 30, 10f, new Vector2(-12.1f, 0f)));
            Assert.IsTrue(UnitController.IsWallSlamImpact(
                UnitController.WallSideFloor, 30, 10f, new Vector2(0f, -12.1f)),
                "AS3 falling dy > 12 maps to Unity vy < -12");
            Assert.IsTrue(UnitController.IsWallSlamImpact(
                UnitController.WallSideCeiling, 30, 10f, new Vector2(0f, 12.1f)),
                "AS3 rising dy < -12 maps to Unity vy > 12");
            Assert.IsFalse(UnitController.IsWallSlamImpact(
                UnitController.WallSideRight, 0, 10f, new Vector2(20f, 0f)),
                "t_throw must be positive");

            Assert.AreEqual(20f, UnitController.WallSlamDamage(10f, new Vector2(24f, 0f)), Tolerance,
                "sqrt(dx²+dy²) / 12 * damWall");

            Assert.AreEqual(29, UnitController.TickThrowTicks(30));
            Assert.AreEqual(0, UnitController.TickThrowTicks(1));
            Assert.AreEqual(0, UnitController.TickThrowTicks(0), "countdown floors at zero");
        }

        [Test]
        public void NoBoxUnit_IgnoresFastPropImpacts()
        {
            // AS3 Unit.as:4213 — `if(this.neujaz > 0 || this.noBox || ...) return 0;`.
            RoomInstance room = MakeRoomWithProp(new Vector2(100f, 100f), out ObjectInstance prop);
            UnitDefinition def = MakeDefinition();
            def.immuneToBoxes = true;
            var go = new GameObject("NoBoxTarget");
            try
            {
                go.AddComponent<Rigidbody2D>();
                go.AddComponent<BoxCollider2D>();
                var unit = go.AddComponent<UnitController>();
                unit.Initialize(def, new UnitStats(200f, 100f));
                unit.SetTileQuery(new UnifiedTileQueryService(room));
                go.transform.position = new Vector3(1f, 1f, 0f);

                prop.runtimeState.dynamicState.velocity = new Vector2(0f, -450f); // 15 px/frame
                float hpBefore = unit.CurrentHealth;
                Vector2 unitVelocityBefore = unit.VelocityPixelsPerFrame;

                unit.SweepPropImpacts();

                Assert.AreEqual(hpBefore, unit.CurrentHealth, Tolerance,
                    "a noBox unit takes no prop-impact damage");
                Assert.AreEqual(unitVelocityBefore, unit.VelocityPixelsPerFrame,
                    "a noBox unit does not exchange momentum with the prop");
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(def);
            }
        }

        [Test]
        public void MolnProp_ZapsUnitAsLightningAndSkipsMomentumExchange()
        {
            // AS3 Unit.as:4217-4221 — `if(param1.molnDam > 0) { this.damage(param1.molnDam, D_SPARK);
            // return 1; }`. No momentum exchange and no contact invulnerability grant.
            RoomInstance room = MakeRoomWithProp(new Vector2(100f, 100f), out ObjectInstance prop);
            prop.attributes.Add(new MapObjectAttributeData { key = "moln", value = "40" });
            UnitDefinition def = MakeDefinition();
            var go = new GameObject("MolnTarget");
            try
            {
                go.AddComponent<Rigidbody2D>();
                go.AddComponent<BoxCollider2D>();
                var unit = go.AddComponent<UnitController>();
                unit.Initialize(def, new UnitStats(200f, 100f));
                unit.SetTileQuery(new UnifiedTileQueryService(room));
                go.transform.position = new Vector3(1f, 1f, 0f);

                prop.runtimeState.dynamicState.velocity = new Vector2(0f, -450f);
                float hpBefore = unit.CurrentHealth;
                Vector2 unitVelocityBefore = unit.VelocityPixelsPerFrame;
                Vector2 propVelocityBefore = prop.runtimeState.dynamicState.velocity;

                unit.SweepPropImpacts();

                Assert.AreEqual(hpBefore - 40f, unit.CurrentHealth, Tolerance,
                    "the moln prop deals its authored D_SPARK damage instead of crushing");
                Assert.AreEqual(unitVelocityBefore, unit.VelocityPixelsPerFrame,
                    "the moln arm returns before the momentum exchange");
                Assert.AreEqual(propVelocityBefore, prop.runtimeState.dynamicState.velocity,
                    "the prop is not slowed by the exchange either");
                Assert.IsFalse(unit.IsContactInvulnerable,
                    "a bolt does not grant neujaz (Unit.as:4219 returns before :4222)");
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(def);
            }
        }

        [Test]
        public void PlayerHitByMetalPropInElectroRoom_TakesElectroDamageAfterExchange()
        {
            // AS3 UnitPlayer.as:3374-3382 — udarBox override shocks itself when the normal exchange
            // path (result 2) ran, loc.electroDam is live, and the box is mat == 1.
            RoomInstance room = MakeRoomWithProp(new Vector2(100f, 100f), out ObjectInstance prop);
            prop.attributes.Add(new MapObjectAttributeData { key = "mat", value = "1" });
            room.electroDamage = 100f;
            UnitDefinition def = MakeDefinition();
            var go = new GameObject("ElectroPlayerTarget");
            try
            {
                go.SetActive(false);
                go.AddComponent<Rigidbody2D>().bodyType = RigidbodyType2D.Kinematic;
                go.AddComponent<BoxCollider2D>();
                go.AddComponent<PlayerController>();
                go.SetActive(true);
                go.transform.position = new Vector3(1f, 1f, 0f);

                var player = go.GetComponent<PlayerController>();
                player.Initialize(def, new UnitStats(500f, 100f));
                player.SetTileQuery(new UnifiedTileQueryService(room));

                prop.runtimeState.dynamicState.velocity = new Vector2(0f, -450f);
                float hpBefore = player.CurrentHealth;

                player.SweepPropImpacts();

                Assert.Greater(hpBefore - player.CurrentHealth, 100f,
                    "the player takes the prop impact plus the 100-point electro shock");
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(def);
            }
        }

        [Test]
        public void UnitController_ThrowTicksAndWallDamage_ApplyAndClearOnWallImpact()
        {
            var go = new GameObject("ThrownWallSlamTarget");
            UnitDefinition def = MakeDefinition();
            try
            {
                go.AddComponent<Rigidbody2D>();
                go.AddComponent<BoxCollider2D>();
                var unit = go.AddComponent<UnitController>();
                unit.Initialize(def, new UnitStats(200f, 100f));
                unit.SetThrowState(AlicornVariantRules.ThrownPlayerThrowTicks, 10f);

                Assert.AreEqual(30, unit.ThrowTicks);
                Assert.AreEqual(10f, unit.WallDamage, Tolerance);
                float hpBefore = unit.CurrentHealth;

                // 24 px/frame > 12; total magnitude 24 -> 24/12 * 10 = 20 damage.
                unit.ApplyThrowWallImpact(UnitController.WallSideRight, new Vector2(24f, 0f));

                Assert.AreEqual(0, unit.ThrowTicks, "damageWall zeroes t_throw (Unit.as:3997)");
                Assert.AreEqual(hpBefore - 20f, unit.CurrentHealth, Tolerance,
                    "Unit.as:4000-4001 physical wall damage");

                unit.SetThrowState(5, 10f);
                unit.ApplyThrowWallImpact(UnitController.WallSideRight, new Vector2(12f, 0f));
                Assert.AreEqual(5, unit.ThrowTicks, "below the threshold nothing lands and t_throw is untouched");
                Assert.AreEqual(hpBefore - 20f, unit.CurrentHealth, Tolerance);
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(def);
            }
        }
    }
}
