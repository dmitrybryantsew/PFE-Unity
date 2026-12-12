using System;
using System.Text.RegularExpressions;
using NUnit.Framework;
using PFE.Entities.Units;
using PFE.Systems.Map.TileQuery;
using PFE.Tests.Editor.Common;
using UnityEngine;

namespace PFE.Tests.Editor.Entities.Units
{
    /// <summary>
    /// Pins <see cref="UnitCollisionBoxMath"/> — the one conversion between the two conventions a
    /// unit's body size is stored in.
    ///
    /// <para><b>Why this fixture exists.</b> <c>RoomUnitSpawner</c> fed
    /// <c>UnitDefinition.Width</c>/<c>Height</c> (world units: <c>0.55</c>/<c>0.70</c>) straight into
    /// <c>TilePhysicsController.ConfigureCollisionSize</c>, whose parameters are pixels and whose values
    /// reach <c>TileCollisionMath.CheckTileCollisionAt</c> — which divides by
    /// <c>WorldConstants.TILE_SIZE</c> to get tile coordinates. So every motored unit collided against a
    /// box 100x too small while its <c>BoxCollider2D</c>, and therefore the box the collider debug
    /// overlay draws, was correct. Nothing threw; the unit just ignored walls.</para>
    ///
    /// <para><b>Why it is a pure fixture and not a spawner test.</b> The natural test —
    /// <c>UnitMotorReHomeTests.Spawner_WithUnitMotorOn_GivesTheUnitAMotorSizedFromItsDefinition</c> —
    /// needs a <c>GameObject</c>, and this project's offline harness cannot construct one
    /// (<c>SecurityException: ECall methods must be packaged into a system module</c>), so that fixture
    /// only runs inside the Unity editor. The arithmetic lives here instead, where it runs anywhere.
    /// The editor-only fixture still asserts the call site is wired to this helper.</para>
    /// </summary>
    [TestFixture]
    public sealed class UnitCollisionBoxMathTests
    {
        private const float Tolerance = 0.0001f;

        /// <summary>
        /// <c>zombie0</c>'s real authored size: <c>&lt;phis sX='55' sY='70'&gt;</c>, stored by
        /// <c>XMLConverter</c> as <c>sX / 100f</c>.
        /// </summary>
        [Test]
        public void Zombie0_ConvertsToItsAuthoredPixelSize()
        {
            Assert.That(UnitCollisionBoxMath.PixelsFromWorldUnits(0.55f), Is.EqualTo(55f).Within(Tolerance),
                "AS3 sX='55' is stored as 0.55 world units and must reach the motor as 55 px.");

            Assert.That(UnitCollisionBoxMath.PixelsFromWorldUnits(0.70f), Is.EqualTo(70f).Within(Tolerance),
                "AS3 sY='70' is stored as 0.70 world units and must reach the motor as 70 px.");
        }

        /// <summary>
        /// The negative control, stated as an assertion rather than left implicit: the converted value
        /// must NOT equal the raw one. Without this, a fixture that only asserted "0.55 in, 55 out"
        /// would still pass if the helper were changed to a no-op that returned its input and the test
        /// values were quietly changed to match — which is exactly how the original bug survived a test
        /// named "…SizedFromItsDefinition".
        /// </summary>
        [Test]
        public void TheConvertedValueIsNotTheRawValue()
        {
            Assert.That(UnitCollisionBoxMath.PixelsFromWorldUnits(0.55f), Is.Not.EqualTo(0.55f),
                "0.55 world units must not be handed to a pixel parameter unchanged — that is the " +
                "100x-too-small box this helper exists to prevent.");
        }

        /// <summary>
        /// The conversion is the inverse of the canonical constant, so it cannot drift from the rest of
        /// the port by someone re-deriving 100.
        /// </summary>
        [Test]
        public void ConversionRoundTripsThroughTheCanonicalConstant()
        {
            Assert.That(TileQueryConstants.PixelToUnit, Is.EqualTo(0.01f).Within(Tolerance),
                "TileQueryConstants.PixelToUnit is the port's one 0.01, and this helper divides by it " +
                "rather than by a literal 100.");

            foreach (float worldUnits in new[] { 0.5f, 0.55f, 0.7f, 1f, 2f })
            {
                float pixels = UnitCollisionBoxMath.PixelsFromWorldUnits(worldUnits);
                Assert.That(pixels * TileQueryConstants.PixelToUnit, Is.EqualTo(worldUnits).Within(Tolerance),
                    $"{worldUnits} world units -> {pixels} px must multiply back to {worldUnits}.");
            }
        }

        /// <summary>
        /// A definition that authors no size keeps the motor's serialized default.
        /// <c>ConfigureCollisionSize</c> ignores non-positive values, so this helper has to return the
        /// <c>0</c> sentinel rather than a negative box.
        /// </summary>
        [Test]
        public void NonPositiveStaysTheSentinelRatherThanGoingNegative()
        {
            Assert.That(UnitCollisionBoxMath.PixelsFromWorldUnits(0f), Is.EqualTo(0f),
                "0 must stay 0 so ConfigureCollisionSize keeps the serialized default.");
            Assert.That(UnitCollisionBoxMath.PixelsFromWorldUnits(-0.55f), Is.EqualTo(0f),
                "A negative world size must not become a negative collision box.");
        }

        /// <summary>
        /// <c>UnitController.ApplyDefinitionToBody</c> must write <b>three</b> things from the
        /// definition: the collider's size, its feet-anchored offset, and the tile motor's pixel size.
        ///
        /// <para><b>Why a lint.</b> The behavioural form of this needs a <c>GameObject</c> with a
        /// <c>BoxCollider2D</c>, a <c>Rigidbody2D</c> and a <c>TilePhysicsController</c>, which this
        /// project's offline harness cannot construct (<c>SecurityException: ECall methods must be
        /// packaged into a system module</c>) — see <c>UnitMotorReHomeTests</c>'s neighbours.
        /// <c>UnitBodyAnchorTests</c> asserts the real <c>bounds.min.y</c> inside the editor; this is the
        /// half that can go red anywhere.</para>
        ///
        /// <para><b>The defect this pins, exactly.</b> The method wrote <c>size</c> only. Every other
        /// construction path set the offset by hand (<c>RoomUnitSpawner</c>, <c>PlayerRigBuilder</c>), so
        /// the one unit that never did — the prefab player — shipped with its 0.70-tall collider centred
        /// on its feet: 35 px of it inside the floor tile, and the head 35 px outside the box that
        /// projectiles and <c>CollisionBoxesOverlap</c> test against. The motor was never sized at all
        /// outside <c>RoomUnitSpawner</c>, so the player collided as 30×50 while AS3's <c>littlepip</c> is
        /// 50×70. All four writes are checked here because dropping any one of them restores part of the
        /// bug, silently.</para>
        /// </summary>
        [Test]
        public void ApplyDefinitionToBody_WritesSizeOffsetAndMotorSize()
        {
            string source = SourceLint.ReadStripped("Entities/Units/UnitController.cs");
            string body = SourceLint.MethodBody(source, "protected void ApplyDefinitionToBody()");

            Assert.That(body, Does.Contain("boxCollider.offset ="),
                "ApplyDefinitionToBody no longer writes the collider's offset, so the body box is " +
                "centred on the feet again — half of it inside the floor (AS3 Unit.as:1872-1881 puts " +
                "the whole box above the origin: Y1 = Y - scY, Y2 = Y).");

            Assert.That(body, Does.Contain("Height * 0.5f"),
                "The collider offset must be HALF the body height, so that the box's bottom edge lands " +
                "on the feet. A full height, a negative half, or a hardcoded value all put the box " +
                "somewhere other than on the feet.");

            Assert.That(body, Does.Contain("ConfigureCollisionSize("),
                "ApplyDefinitionToBody no longer sizes the tile motor, so any unit built outside " +
                "RoomUnitSpawner (the prefab player above all) collides as the motor's serialized " +
                "30x50 default instead of its definition's box.");

            Assert.That(body, Does.Contain("PixelsFromWorldUnits("),
                "The motor size must go through PixelsFromWorldUnits — the definition is in world " +
                "units and the motor is in pixels, and handing it the raw value is a silent 100x " +
                "error that still compiles.");

            // AS3's crouch height is `sitY` (default `stayY / 2`, Unit.as:1037-1044) and it replaces
            // `scY` while crouching (:2519-2520) — so it is authored data, not a prefab tunable. The
            // motor prefers its serialized `crouchedCollisionHeight` over the definition, which makes
            // it the one body dimension a prefab could still shadow after the offset and size were
            // fixed. Dropping this argument silently restores that shadow.
            Assert.That(body, Does.Contain("sitHeight"),
                "ApplyDefinitionToBody no longer hands the motor the crouch height, so a prefab that " +
                "serialized a stale crouchedCollisionHeight crouches to that instead of the " +
                "definition's sitHeight (AS3 sitY).");
        }

        /// <summary>
        /// Row 0.3's acceptance is not "a rule exists" — it is that the <b>shipping collision path</b>
        /// resolves the box through that rule, so every peer computes the same three numbers from the
        /// same content. <c>UnitBodyBoxRules</c> had zero production callers when the content half was
        /// fixed; a rule nobody calls cannot prevent a host/client divergence.
        ///
        /// <para><b>Why the arguments are inspected rather than just the call.</b> A bare
        /// <c>Does.Contain("UnitBodyBoxRules.Resolve(")</c> would go green if the resolved box were
        /// computed and then ignored — the exact shape of an "available but not load-bearing" rule.
        /// The three values that reach <c>ConfigureCollisionSize</c> must be the resolved box's fields.
        /// </para>
        /// </summary>
        [Test]
        public void ApplyDefinitionToBody_FeedsTheMotorTheResolvedBox()
        {
            string source = SourceLint.ReadStripped("Entities/Units/UnitController.cs");
            string body = SourceLint.MethodBody(source, "protected void ApplyDefinitionToBody()");

            Assert.That(body, Does.Contain("UnitBodyBoxRules.Resolve("),
                "ApplyDefinitionToBody must resolve the body box through the one shared rule. Reading " +
                "width/height/sitHeight straight off the definition makes each consumer its own " +
                "authority, which is the peer divergence row 0.3 exists to prevent.");

            Match call = Regex.Match(body, @"ConfigureCollisionSize\(([^)]*)\)", RegexOptions.Singleline);
            Assert.IsTrue(call.Success,
                "ApplyDefinitionToBody no longer calls ConfigureCollisionSize at all.");

            string args = call.Groups[1].Value;
            Assert.That(args, Does.Contain("bodyBox.WidthPx")
                              .And.Contain("bodyBox.HeightPx")
                              .And.Contain("bodyBox.SitHeightPx"),
                "The motor must receive the RESOLVED box's three fields. Computing a UnitBodyBox and " +
                "then handing ConfigureCollisionSize the raw conversions leaves the rule decorative: " +
                "a peer with a stale crouchedCollisionHeight still crouches to the wrong height.");
        }

        /// <summary>
        /// The feet-anchored box built from the definition alone, which is what a unit without a
        /// <c>Collider2D</c> answers with.
        ///
        /// <para><b>Why this fixture exists at all.</b> The host's peer body
        /// (<c>PfeRemoteBody</c>) was built with no collider, and
        /// <c>TriggerTrapModule.ScanRoom</c> asks <c>UnitController.RoomLocalBoundsPixels</c> for
        /// <b>every</b> unit in <c>UnitViewRegistry.Live</c> — a list the peer body joins. The read
        /// threw <c>MissingComponentException</c> out of <c>SimLoop.StepOnce</c>, which aborts the
        /// tick: the host's world stopped while the peer stood in a room containing a plate, a
        /// tripwire or a laser.</para>
        ///
        /// <para><b>Why the definition is the right fallback.</b> AS3 computes <c>X1/X2/Y1/Y2</c>
        /// from the row's <c>sX</c>/<c>sY</c> (<c>Obj.as:287-294</c>) and has no physics collider at
        /// all, so this is the oracle's own rule rather than a substitute for it.</para>
        /// </summary>
        [Test]
        public void FeetBoundsPixels_StandsTheBoxOnTheFeetAndCentresItOnX()
        {
            // zombie0's authored 55x70 body, feet at world pixel (100, 200), in a room whose origin
            // is (40, 90) — non-zero so the subtraction cannot be omitted and still pass.
            Rect rect = UnitCollisionBoxMath.FeetBoundsPixels(
                0.55f, 0.70f, new Vector2(100f, 200f), new Vector2(40f, 90f));

            Assert.That(rect.width, Is.EqualTo(55f).Within(Tolerance),
                "The width must reach the box as PIXELS — the definition is in world units.");
            Assert.That(rect.height, Is.EqualTo(70f).Within(Tolerance),
                "The height must reach the box as PIXELS.");

            Assert.That(rect.xMin, Is.EqualTo(32.5f).Within(Tolerance),
                "X1 = X - sX/2, room-local: 100 - 27.5 - 40 = 32.5. A box hung off the right of the " +
                "origin, or one that forgot the room origin, trips an area the body is not in.");

            Assert.That(rect.y, Is.EqualTo(110f).Within(Tolerance),
                "Rect.y IS yMin, and the feet are the anchor: Y1 = Y - scY, room-local: 200 - 90.");

            Assert.That(rect.yMax, Is.EqualTo(180f).Within(Tolerance),
                "Y2 = Y: the head is exactly one body height above the feet. 110 + 70.");

            // The negative control, and the reason it is stated: a box CENTRED on the feet — the
            // shipped state of Player.prefab before ApplyDefinitionToBody's offset — puts half the
            // body under the floor and reads as y == 75 here. Without this line, "y == 110" would
            // also pass for a box that had simply been shifted by half a body in the other direction.
            Assert.That(rect.y, Is.Not.EqualTo(75f).Within(Tolerance),
                "A box centred on the feet buries half the body in the floor tile.");
        }

        /// <summary>
        /// <c>RoomLocalFeetBoundsPixels</c> must answer from the definition when there is no collider,
        /// and it must do so <b>before</b> it measures one.
        ///
        /// <para><b>Why a lint rather than a behavioural test.</b> The behavioural form needs a
        /// <c>GameObject</c> and a <c>UnitController</c>, which this project's offline harness cannot
        /// construct (<c>SecurityException: ECall methods must be packaged into a system module</c>),
        /// so it would add a permanently red fixture to the wall instead of a guard. The arithmetic
        /// itself is pinned by the pure test above; this pins the wiring that reaches it.</para>
        /// </summary>
        [Test]
        public void RoomLocalFeetBoundsPixels_FallsBackToTheDefinitionWhenThereIsNoCollider()
        {
            string source = SourceLint.ReadStripped("Entities/Units/UnitController.cs");
            string body = SourceLint.MethodBody(source, "protected Rect RoomLocalFeetBoundsPixels()");

            Assert.That(body, Does.Contain("if (_collider == null)"),
                "The null-collider branch is gone. A unit without a body box — the host's peer body " +
                "was exactly that — then throws out of a room-wide sweep, which aborts SimLoop.StepOnce " +
                "instead of skipping one candidate.");

            int fallback = body.IndexOf("UnitCollisionBoxMath.FeetBoundsPixels(", StringComparison.Ordinal);
            int measure = body.IndexOf("_collider.bounds", StringComparison.Ordinal);

            Assert.That(fallback, Is.GreaterThanOrEqualTo(0),
                "The branch must answer from the definition, not from a zero rect: AS3's own rule " +
                "reads sX/sY (Obj.as:287-294), and the port's collider is a second source for it.");

            Assert.That(measure, Is.GreaterThan(fallback),
                "The fallback must RETURN before the collider is measured. Computing the definition " +
                "box and then dereferencing the missing collider anyway leaves the guard decorative.");
        }
    }
}
