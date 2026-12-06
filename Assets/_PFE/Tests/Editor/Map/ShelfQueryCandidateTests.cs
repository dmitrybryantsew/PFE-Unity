using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using PFE.Data.Definitions;
using PFE.Systems.Map;

namespace PFE.Tests.Editor.Map
{
    /// <summary>
    /// The shelf queries answer from a <b>pre-resolved candidate array</b> that is rebuilt on change
    /// rather than every tick. These fixtures pin the two things that change can break:
    ///
    /// <list type="number">
    /// <item><b>Freshness.</b> The array caches `shelf` and the pixel size — both immutable — but must
    /// read the <i>position</i> live and re-test the flags a telekinesis grab can flip mid-tick. A cache
    /// that quietly answered from a snapshot would keep a grabbed crate a floor, and would report a
    /// moved crate at where it used to be.</item>
    /// <item><b>Order.</b> The first match must still be the first prop in `_dynamicObjects` order, which
    /// is `loc.objs` order — that is what decides which of two overlapping crates a unit stands on.</item>
    /// <item><b>The impact list's own freshness.</b> It is gated on <c>velocity</c>, which is written
    /// from <i>outside</i> this layer (a unit landing on a prop, a save restore), so it cannot share a
    /// dirty flag with the shelf array. See the two tests at the end of this file.</item>
    /// </list>
    ///
    /// <para><b>Every prop here is built from instance attributes, with no
    /// <see cref="MapObjectDefinition"/>.</b> That is deliberate: allocating a <c>ScriptableObject</c> is
    /// an ECall, so a fixture that does it cannot run outside the editor (see
    /// <c>MovingPlatformStandingTests</c>, whose `ScriptableObject.CreateInstance` makes the whole file
    /// editor-only). The instance-side resolvers read the same authored data either way
    /// (<c>ObjectInstance.GetResolvedPhysicalCapability</c> / <c>IsShelf</c>), so these assertions run on
    /// the same code the game does and can be executed by the offline harness.</para>
    /// </summary>
    [TestFixture]
    public class ShelfQueryCandidateTests
    {
        private const float Tolerance = 1e-3f;

        /// <summary>AS3's <c>TileQueryConstants.PorogGrounded</c>, inlined so this file needs no extra using.</summary>
        private const float Porog = 10f;

        /// <summary>One AS3 frame — the step the sim-driven heartbeat passes.</summary>
        private static readonly float As3Frame = 1f / PFE.Core.SimClock.CanonicalTicksPerSecond;

        /// <summary>
        /// A crate: 40 × 40 px (one tile, so it passes <c>Box.as:269</c>'s `scX &lt; 40` clear rule),
        /// `tip=box`, 1×1 footprint — which the classifier resolves to
        /// <see cref="MapObjectPhysicalCapability.DynamicTelekinetic"/>, i.e. tracked and liftable.
        /// </summary>
        private static ObjectInstance CreateCrate(Vector2 position, int extraShelf = 0)
        {
            var attributes = new List<MapObjectAttributeData>
            {
                new MapObjectAttributeData { key = "tip", value = "box" },
                new MapObjectAttributeData { key = "size", value = "1" },
                new MapObjectAttributeData { key = "wid", value = "1" },
                new MapObjectAttributeData { key = "scx", value = "40" },
                new MapObjectAttributeData { key = "scy", value = "40" }
            };

            if (extraShelf > 0)
            {
                // A 3-tile platform that authors `shelf` and `wall`: `wall > 0` makes it Static (so the
                // layer never integrates it) and the authored `shelf` puts it back as a surface
                // (Box.as:269-274). This is the `platform2`/`platform3` shape, without the asset.
                attributes.Add(new MapObjectAttributeData { key = "wall", value = "1" });
                attributes.Add(new MapObjectAttributeData { key = "shelf", value = "1" });
                attributes.Add(new MapObjectAttributeData { key = "size", value = "3" });
                attributes.Add(new MapObjectAttributeData { key = "scx", value = "120" });
            }

            return new ObjectInstance
            {
                objectId = extraShelf > 0 ? "platform2" : "woodbox",
                objectType = "box",
                definitionId = extraShelf > 0 ? "platform2" : "woodbox",
                position = position,
                isActive = true,
                attributes = attributes,
                runtimeState = new MapObjectRuntimeStateData()
            };
        }

        private static RoomInstance CreateRoom()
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

        /// <summary>The feet rect: 20 px wide, its bottom edge at <paramref name="feetY"/>.</summary>
        private static Rect FeetRect(float feetY)
        {
            return new Rect(120f, feetY, 20f, 40f);
        }

        // ── 1. the array is built on demand, and a quiet tick does not empty it ──────────────────

        [Test]
        public void Candidates_AreBuiltOnDemand_ForAFixtureThatNeverTicksTheLayer()
        {
            RoomInstance room = CreateRoom();
            ObjectInstance crate = CreateCrate(new Vector2(120f, 120f));

            Assert.AreEqual(MapObjectPhysicalCapability.DynamicTelekinetic,
                crate.GetResolvedPhysicalCapability(),
                "Precondition: the crate must be a tracked, liftable prop or nothing below means anything.");
            Assert.IsTrue(crate.IsShelf(), "Precondition: a 40 px crate is a shelf (Box.as:269 is `< 40`).");

            room.AddObject(crate);

            // No room.Update() anywhere in this fixture — the array must still be there, because these
            // queries are public API and the fixtures drive them directly.
            Assert.AreEqual(1, room.ObjectPhysicsLayer.ShelfCandidateCount);

            Assert.IsTrue(room.ObjectPhysicsLayer.TryFindGroundPropUnder(
                    FeetRect(160f), Porog, out ObjectInstance support, out float surfaceY),
                "A crate whose top is exactly at the feet is what the unit is standing on.");
            Assert.AreSame(crate, support);
            Assert.AreEqual(160f, surfaceY, Tolerance, "position.y 120 + scy 40.");
        }

        [Test]
        public void Candidates_SurviveASteadyStateTick_WhereNothingMoves()
        {
            // A crate genuinely at rest, on a genuine floor: `RoomInstance.Update` early-returns unless
            // the room is active, and this room's tiles are all air until one is made solid — so a
            // version of this test that skipped either would "settle" a crate that never fell and
            // "tick" a room that never stepped. Both were true of the first draft.
            RoomInstance room = CreateRoom();
            room.tiles[2, 0].physicsType = TilePhysicsType.Wall;
            room.tiles[3, 0].physicsType = TilePhysicsType.Wall;

            ObjectInstance crate = CreateCrate(new Vector2(120f, 40f));
            room.AddObject(crate);
            room.Activate();

            for (int i = 0; i < 6; i++)
            {
                room.Update(As3Frame);
            }

            Assert.AreEqual(0f, crate.runtimeState.dynamicState.velocity.y, Tolerance,
                "Precondition: the crate has settled on the floor tile at row 0 — if it is still moving, " +
                "this test is not testing a quiet tick.");

            // `position` is the prop's BOTTOM left, so resting on the row-0 tile (top at y = 40) puts the
            // crate at y = 40 and its own top — the surface a unit stands on — at 80. Getting this wrong
            // is the easy way to write a fixture that asserts nothing.
            Assert.AreEqual(40f, crate.position.y, Tolerance, "Precondition: resting on the tile top.");

            Assert.AreEqual(1, room.ObjectPhysicsLayer.ShelfCandidateCount,
                "The shelf array must not be emptied by a tick in which nothing moved.");
            Assert.AreEqual(0, room.ObjectPhysicsLayer.ImpactCandidateCount,
                "and nothing is moving, so the impact list stays empty.");

            Assert.IsTrue(room.ObjectPhysicsLayer.TryFindGroundPropUnder(
                    FeetRect(80f), Porog, out ObjectInstance support, out float surfaceY),
                "A crate resting on the floor is still a surface after a quiet tick.");
            Assert.AreSame(crate, support);
            Assert.AreEqual(80f, surfaceY, Tolerance);
        }

        // ── 2. the flags a grab can flip are re-tested per call, not baked in ────────────────────

        [Test]
        public void AGrabbedProp_StopsBeingAFloor_WithoutARebuild()
        {
            RoomInstance room = CreateRoom();
            ObjectInstance crate = CreateCrate(new Vector2(120f, 120f));
            room.AddObject(crate);

            Assert.IsTrue(room.ObjectPhysicsLayer.TryFindGroundPropUnder(
                    FeetRect(160f), Porog, out ObjectInstance support, out _));
            Assert.AreSame(crate, support);

            // Grabbed outside any tick: nothing has marked the arrays dirty, so this passes only if the
            // query re-tests `isHeldByTelekinesis` per call — the `!levit` half of Unit.as:2719.
            Assert.IsTrue(room.ObjectPhysicsLayer.TrySetTelekineticHold(
                crate, new Vector2(120f, 200f), 8f, 1f));

            Assert.IsFalse(room.ObjectPhysicsLayer.TryFindGroundPropUnder(
                    FeetRect(160f), Porog, out support, out _),
                "A crate floating in mid-air is not a platform. Caching `levit` into the array would keep " +
                "it one until the next rebuild, which is a whole tick of standing on nothing.");
            Assert.IsNull(support);
        }

        // ── 3. the position is read live, not frozen at rebuild time ─────────────────────────────

        [Test]
        public void AMovedProp_IsFoundAtItsNewPosition_NotWhereTheArrayWasBuilt()
        {
            RoomInstance room = CreateRoom();
            ObjectInstance crate = CreateCrate(new Vector2(120f, 120f));
            room.AddObject(crate);

            Assert.IsTrue(room.ObjectPhysicsLayer.TryFindGroundPropUnder(
                    FeetRect(160f), Porog, out _, out _),
                "Precondition: it is a surface where it was built.");

            // Moved by something that does not touch this layer — the same way MovingPlatformSystem
            // writes a platform's position in LateUpdate.
            crate.position = new Vector2(120f, 100f); // top 140, i.e. 20 px below the feet

            Assert.IsFalse(room.ObjectPhysicsLayer.TryFindGroundPropUnder(
                    FeetRect(160f), Porog, out _, out _),
                "The array caches the SIZE, never the position: a prop that moved must be tested where it " +
                "is now. Freezing positions would make a falling crate land on where its support used to be.");

            Assert.IsTrue(room.ObjectPhysicsLayer.TryFindGroundPropUnder(
                    FeetRect(140f), Porog, out ObjectInstance support, out float surfaceY),
                "and it is findable at its new top, which is what proves the first assertion was not just " +
                "a candidate being dropped.");
            Assert.AreSame(crate, support);
            Assert.AreEqual(140f, surfaceY, Tolerance);
        }

        // ── 4. first-match order, which decides which crate a unit stands on ─────────────────────

        [Test]
        public void OverlappingShelves_ReturnTheFirstTrackedProp_NotTheNearest()
        {
            RoomInstance room = CreateRoom();
            ObjectInstance first = CreateCrate(new Vector2(120f, 120f));   // x [100, 140]
            ObjectInstance second = CreateCrate(new Vector2(130f, 120f));  // x [110, 150]
            room.AddObject(first);
            room.AddObject(second);

            Assert.AreEqual(2, room.ObjectPhysicsLayer.ShelfCandidateCount);

            Assert.IsTrue(room.ObjectPhysicsLayer.TryFindGroundPropUnder(
                    FeetRect(160f), Porog, out ObjectInstance support, out _));
            Assert.AreSame(first, support,
                "`loc.objs` order decides. A spatial index or a reordered array that returned `second` " +
                "would still pass every geometry assertion above — this is the one that catches it.");

            // The control: ask from a position only the second crate covers.
            Assert.IsTrue(room.ObjectPhysicsLayer.TryFindGroundPropUnder(
                    new Rect(145f, 160f, 4f, 40f), Porog, out support, out _),
                "x [145,149] overlaps only the second crate.");
            Assert.AreSame(second, support);
        }

        // ── 5. the prop-side scan (Box/Loot.checkShelf) answers from the same array ──────────────

        [Test]
        public void AFallingProp_LandsOnACrate_WithoutReParsingShelfPerCandidate()
        {
            RoomInstance room = CreateRoom();
            ObjectInstance supportCrate = CreateCrate(new Vector2(120f, 120f)); // top 160
            ObjectInstance falling = CreateCrate(new Vector2(120f, 165f));      // bottom 165
            room.AddObject(supportCrate);
            room.AddObject(falling);

            supportCrate.runtimeState.dynamicState.stay = true;

            Assert.IsTrue(room.ObjectPhysicsLayer.TryFindSupportProp(
                    falling, -10f, out ObjectInstance support, out float surfaceY),
                "Box.checkShelf: the falling crate's bottom is above the support's top and this step's " +
                "fall takes it below.");
            Assert.AreSame(supportCrate, support);
            Assert.AreEqual(160f, surfaceY, Tolerance);
        }

        [Test]
        public void AFallingProp_DoesNotLandOnASupportThatIsStillSettling()
        {
            // The control for the test above: `stay` is the gate that makes a crate still in the air
            // not yet a floor (Box.as:1198). If the prop-side scan stopped reading it, the test above
            // would still pass and this one would fail.
            RoomInstance room = CreateRoom();
            ObjectInstance supportCrate = CreateCrate(new Vector2(120f, 120f));
            ObjectInstance falling = CreateCrate(new Vector2(120f, 165f));
            room.AddObject(supportCrate);
            room.AddObject(falling);

            supportCrate.runtimeState.dynamicState.stay = false;

            Assert.IsFalse(room.ObjectPhysicsLayer.TryFindSupportProp(
                falling, -10f, out _, out _));
        }

        // ── 6. the non-dynamic shelves, which are not in the array ───────────────────────────────

        [Test]
        public void AStaticPlatform_IsASurface_AndIsCountedSeparately()
        {
            RoomInstance room = CreateRoom();
            ObjectInstance platform = CreateCrate(new Vector2(120f, 120f), extraShelf: 1);

            Assert.AreEqual(MapObjectPhysicalCapability.Static, platform.GetResolvedPhysicalCapability(),
                "Precondition: `wall=1` makes it Static, so the layer never integrates it — that is what " +
                "puts it in the static list rather than the candidate array.");
            Assert.IsTrue(platform.IsShelf(), "Precondition: the authored `shelf` restores it.");

            room.AddObject(platform);

            Assert.AreEqual(1, room.ObjectPhysicsLayer.StaticShelfCount);
            Assert.AreEqual(1, room.ObjectPhysicsLayer.ShelfCandidateCount,
                "counted as a surface even though it is not a candidate-array entry.");

            Assert.IsTrue(room.ObjectPhysicsLayer.TryFindGroundPropUnder(
                    FeetRect(160f), Porog, out ObjectInstance support, out float surfaceY),
                "A platform is a floor for a unit.");
            Assert.AreSame(platform, support);
            Assert.AreEqual(160f, surfaceY, Tolerance);
        }

        [Test]
        public void AStaticPlatformThatRoseThisTick_IsFoundOnlyWithItsCarry()
        {
            // The definition-free port of `MovingPlatformStandingTests.PlatformThatRoseThisTick_…`,
            // which cannot run outside the editor: its arrange step allocates a `MapObjectDefinition`,
            // and `ScriptableObject.CreateInstance` is an ECall. This fixture builds the same geometry
            // from instance attributes, so the static-shelf branch — the one this change rewrote — has
            // an offline guard for AS3's `param2` as well.
            RoomInstance room = CreateRoom();
            ObjectInstance platform = CreateCrate(new Vector2(120f, 123.8f), extraShelf: 1); // top 163.8
            room.AddObject(platform);

            Assert.IsFalse(room.ObjectPhysicsLayer.TryFindGroundPropUnder(
                    FeetRect(160f), Porog, out _, out _),
                "The un-shifted band stops at the feet, so a surface above them is invisible — the lift " +
                "overtakes the rider.");

            Assert.IsTrue(room.ObjectPhysicsLayer.TryFindGroundPropUnder(
                    FeetRect(160f), Porog, out ObjectInstance support, out float surfaceY, carryPixels: 3.8f),
                "AS3's param2 shifts both ends of the band by the support's own displacement " +
                "(Unit.as:2720, osndy from :2014-2026).");
            Assert.AreSame(platform, support);
            Assert.AreEqual(163.8f, surfaceY, Tolerance);
        }

        // ── 7. a throw applied outside the tick reaches the impact sweep ─────────────────────────
        [Test]
        public void APropThrownOutsideTheTick_IsSeenByTheImpactSweepImmediately()
        {
            RoomInstance room = CreateRoom();
            ObjectInstance crate = CreateCrate(new Vector2(120f, 120f));
            room.AddObject(crate);

            Assert.AreEqual(0, room.ObjectPhysicsLayer.ImpactCandidateCount,
                "Precondition: nothing is moving.");

            // Ask once BEFORE the throw. That builds the arrays and clears the dirty flag, so the
            // assertion below cannot be satisfied by the flag that `Register` set — it can only pass if
            // the throw itself marks the arrays. Without this line the test passes with the mark
            // removed, which is exactly how a guard becomes decoration.
            Assert.IsFalse(room.ObjectPhysicsLayer.TryFindImpactingPropFor(
                    new Rect(100f, 100f, 60f, 80f), out _, out _),
                "Precondition: an empty sweep.");

            Assert.IsTrue(room.ObjectPhysicsLayer.TryApplyImpulse(crate, new Vector2(0f, -400f)));

            // The per-tick trigger only fires on a zero-velocity boundary crossed INSIDE the step loop,
            // so a throw has to mark the arrays itself. Without that mark the sweep below would answer
            // from the list built while the crate was still at rest — and find nothing.
            Assert.IsTrue(room.ObjectPhysicsLayer.TryFindImpactingPropFor(
                    new Rect(100f, 100f, 60f, 80f), out ObjectInstance prop, out _),
                "400 px/s is 13.3 px/frame, past both Box.as:632 and :918 — and the crate must be in the " +
                "impact list without waiting for a tick.");
            Assert.AreSame(crate, prop);

            Assert.AreEqual(1, room.ObjectPhysicsLayer.ImpactCandidateCount,
                "and the list it came from holds exactly the one prop that is moving.");
        }

        // ── 4. the impact list must not miss a velocity written outside Update ───────────────────

        /// <summary>
        /// The impact list used to be rebuilt only when a prop crossed the zero-velocity boundary
        /// <i>inside</i> <c>StepDynamicObject</c>. But velocity is written from outside this layer:
        /// <c>TilePhysicsController.RegisterSupportProp</c> sets it when a unit lands on a prop (the
        /// momentum share), and a save restore sets it wholesale. Neither produces an edge the step loop
        /// can see, so the prop stayed <b>absent from the sweep</b> — and therefore harmless — until it
        /// stopped and started again.
        ///
        /// <para>This is the shape that failed: at rest, then pushed from outside, then ticked. The
        /// crate is airborne on purpose, so no ground contact can zero the velocity before the
        /// assertion.</para>
        /// </summary>
        [Test]
        public void APropPushedFromRestOutsideUpdate_IsInTheImpactSweepOnTheNextTick()
        {
            RoomInstance room = CreateRoom();
            ObjectInstance crate = CreateCrate(new Vector2(120f, 200f));
            room.AddObject(crate);
            room.Activate();

            // Ask the QUERY, not the counter. The counter rebuilds unconditionally (it is a
            // diagnostic), so it would answer correctly even if the tick had refreshed nothing — a
            // version of this test that read it passed with the tick's refresh removed, which is
            // exactly how a guard becomes decoration. This query is flag-driven, so it can only see
            // what `Update` actually left behind.
            Assert.IsFalse(room.ObjectPhysicsLayer.TryFindImpactingPropFor(
                    new Rect(80f, 100f, 100f, 200f), out _, out _),
                "Precondition: at rest, so the sweep finds nothing.");

            // The outside write. No dirty flag, no query — exactly what RegisterSupportProp does.
            crate.runtimeState.dynamicState.velocity = new Vector2(0f, -400f);

            room.Update(As3Frame);

            Assert.IsTrue(room.ObjectPhysicsLayer.TryFindImpactingPropFor(
                    new Rect(80f, 100f, 100f, 200f), out ObjectInstance prop, out _),
                "a velocity written outside Update must reach the sweep on the next tick, or a prop " +
                "pushed by a landing unit is harmless for as long as it keeps moving");
            Assert.AreSame(crate, prop);
        }

        /// <summary>
        /// <see cref="RoomObjectPhysicsLayer.ImpactCandidateCount"/> is read beside
        /// <see cref="RoomObjectPhysicsLayer.TrackedDynamicObjectCount"/> in the <c>phys</c> dev-console
        /// line, and it used to return the cached list without rebuilding — so a count taken right after
        /// an outside velocity write reported the previous tick's number.
        ///
        /// <para>No <c>Update</c> here at all: this isolates the counter from the rebuild trigger, so the
        /// two defects cannot hide behind each other.</para>
        /// </summary>
        [Test]
        public void ImpactCandidateCount_IsFresh_RightAfterAnOutsideWrite()
        {
            RoomInstance room = CreateRoom();
            ObjectInstance crate = CreateCrate(new Vector2(120f, 200f));
            room.AddObject(crate);

            // Build the list once, while the crate is at rest, so it is cached and clean.
            Assert.AreEqual(0, room.ObjectPhysicsLayer.ImpactCandidateCount,
                "Precondition: nothing is moving.");

            crate.runtimeState.dynamicState.velocity = new Vector2(0f, -300f);

            Assert.AreEqual(1, room.ObjectPhysicsLayer.ImpactCandidateCount,
                "the count must rebuild rather than report the cached list");
        }
    }
}
