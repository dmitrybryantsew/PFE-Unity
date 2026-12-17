using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Entities.Player
{
    /// <summary>
    /// Pins the three flight fixes that made the potion/Alicorn feel broken in play:
    ///
    /// <list type="number">
    ///   <item><description><b>The hover pulled the player up constantly.</b> <c>PlayerController.IsFlying</c>
    ///     was a <c>public bool</c> that SHADOWED <c>UnitController.IsFlying</c> (a <c>protected virtual</c>)
    ///     instead of overriding it, so <c>UnitController.IsFlyingUnit</c> was <c>false</c> for the player:
    ///     the motor's flyer arm never ran, nothing damped <c>dy</c>, and the hover bob
    ///     (<c>dy += sin(t_fly)/5</c>, <c>UnitPlayer.as:754</c>) accumulated into a steady climb. The
    ///     player's arm is a pure damp (<c>:734-756</c>), NOT the NPC cap-and-deadzone of
    ///     <c>Unit.as:1934-1952</c>.</description></item>
    ///   <item><description><b>The Thunder Head arena was slow and narrow.</b> AS3 forces flight in a
    ///     sky room (<c>UnitPlayer.as:1607-1610</c>, <c>Land.as:1267-1272</c>), multiplies the flying
    ///     ceiling (<c>:2463-2466</c>, boost <c>:2507-2510</c>) and fits the whole 144×75 room on one
    ///     screen (<c>Camera.setZoom(2)</c>). The port had none of the three.</description></item>
    /// </list>
    ///
    /// <para><b>Why lints and not behavioural fixtures.</b> Each gate lives on a <c>MonoBehaviour</c>
    /// that needs a motor, a collider and a live room to reach a single assertion — <c>SecurityException</c>
    /// territory in the offline wall. The decisions themselves are pinned as whole expressions, in
    /// order, so a dropped <c>override</c>, a flipped ternary or a removed sky term fails here.</para>
    /// </summary>
    [TestFixture]
    public sealed class FlightWiringLintTests
    {
        private const string PlayerPath = "Entities/Player/PlayerController.cs";
        private const string LocomotionPath = "Entities/Player/PlayerLocomotionController.cs";
        private const string UnitPath = "Entities/Units/UnitController.cs";
        private const string MotorPath = "Systems/Physics/TilePhysicsController.cs";
        private const string CameraPath = "Core/CameraFollow.cs";
        private const string TransitionPath = "Systems/Map/Streaming/RoomTransitionManager.cs";
        private const string OverlayPath = "Core/Scripting/PlayerDebugEditorOverlay.cs";
        private const string DevConsolePath = "Core/Scripting/DevConsoleCommands.cs";

        private static string Normalise(string text) => text.Replace("\r\n", "\n");

        // ══ 1. the flyer flag reaches the physics ════════════════════════════════════════════════════

        /// <summary>
        /// <c>PlayerController.IsFlying</c> must be the <c>override</c> of the base virtual, and no
        /// longer the shadowing <c>public bool</c>. A shadow compiles cleanly and makes
        /// <c>IsFlyingUnit</c> answer <c>false</c> for the player, which is the whole drift bug.
        /// </summary>
        [Test]
        public void PlayerIsFlyingOverridesTheBaseVirtualInsteadOfShadowingIt()
        {
            string player = Normalise(SourceLint.ReadStripped(PlayerPath));

            Assert.That(player,
                Does.Contain("protected override bool IsFlying => _locomotion != null && _locomotion.IsFlying;"),
                "PlayerController.IsFlying is no longer the override of UnitController.IsFlying. A " +
                "shadowing member leaves IsFlyingUnit false for the player, the motor's flyer arm " +
                "never runs and the hover bob climbs for ever.");

            Assert.That(player, Does.Not.Contain("public bool IsFlying =>"),
                "a second, shadowing IsFlying is back on PlayerController — the base virtual and this " +
                "one would disagree about whether the player is flying.");

            // The one out-of-class reader has to go through the public forwarder now that the
            // property is protected. Strings are KEPT here: the readout is an interpolated string,
            // and ReadStripped blanks the whole literal including the `{…}` expression.
            Assert.That(Normalise(SourceLint.StripCommentsKeepStrings(
                    System.IO.File.ReadAllText(System.IO.Path.Combine(
                        SourceLint.ProjectRoot(), "Assets", "_PFE",
                        DevConsolePath.Replace('/', System.IO.Path.DirectorySeparatorChar))))),
                Does.Contain("player.IsFlyingUnit"),
                "the dev console's flight readout must use UnitController.IsFlyingUnit; IsFlying is " +
                "protected on UnitController now.");
        }

        /// <summary>
        /// The player's flyer arm is damp-only and lives in the overridable core behind the public
        /// seam, so both drivers (the motor and the motor-less path) get it. The base seam keeps its
        /// exact signature — <c>MotorGroundStateLintTests</c> pins it — and forwards to the core.
        /// </summary>
        [Test]
        public void PlayerFlightDampingIsDampOnlyAndReachesBothDrivers()
        {
            string unit = Normalise(SourceLint.ReadStripped(UnitPath));
            string player = Normalise(SourceLint.ReadStripped(PlayerPath));

            string seam = SourceLint.MethodBody(unit,
                "public Vector2 ApplyFlightBrakeToPixels(Vector2 velocityPixelsPerFrame, float rateFrames)");
            Assert.That(seam, Does.Contain("ApplyFlightBrakeCore(velocityPixelsPerFrame, rateFrames)"),
                "the public flight-brake seam no longer delegates to the virtual core, so a subclass " +
                "override is bypassed on one of the two drivers.");

            Assert.That(unit, Does.Contain("protected virtual Vector2 ApplyFlightBrakeCore("),
                "ApplyFlightBrakeCore is no longer virtual — PlayerController cannot supply the " +
                "player's damp-only arm.");

            string core = SourceLint.MethodBody(player,
                "protected override Vector2 ApplyFlightBrakeCore(Vector2 velocityPixelsPerFrame, float rateFrames)");
            Assert.That(core,
                Does.Contain("velocityPixelsPerFrame.y *= FlightMath.DampOverFrames(_locomotion.IsRunHeld, rateFrames);"),
                "the player's flyer arm no longer damps dy by FlightMath.DampOverFrames(keyRun, rate): " +
                "UnitPlayer.as:736-745 is `dy *= 0.96` with the run key held, `* 0.9` otherwise.");
            Assert.That(core, Does.Not.Contain("UnitFlyPhysics"),
                "the player's arm must not go through UnitFlyPhysics.ApplyBrake — that is the NPC " +
                "cap-and-deadzone (Unit.as:1934-1952); the player arm is a pure damp.");
        }

        // ══ 2. the sky room forces flight and multiplies the ceiling ═════════════════════════════════

        /// <summary>
        /// <c>InSkyRoom</c> reads the live room's <c>hasSky</c> through the motor, like
        /// <c>LevitationAllowed</c> reads <c>levitationOff</c>.
        /// </summary>
        [Test]
        public void SkyPredicateReadsTheLiveRoomFlag()
        {
            string loco = Normalise(SourceLint.ReadStripped(LocomotionPath));

            Assert.That(loco, Does.Contain("private bool InSkyRoom\n        {"),
                "PlayerLocomotionController lost its sky-room predicate.");
            Assert.That(loco,
                Does.Contain("return room != null && room.environment != null && room.environment.hasSky;"),
                "InSkyRoom no longer answers from the live room's hasSky flag behind both null guards.");
        }

        /// <summary>
        /// <c>if(loc.sky) isFly = true;</c> — every frame (<c>UnitPlayer.as:1607-1610</c>) and in the
        /// toggle (<c>:2716-2719</c>), with no <c>ableFly</c> needed (<c>Land.as:1267</c>).
        /// </summary>
        [Test]
        public void SkyRoomForcesFlightEveryFrameAndInTheToggle()
        {
            string loco = Normalise(SourceLint.ReadStripped(LocomotionPath));

            string update = SourceLint.MethodBody(loco, "private void UpdateFlight(MovementMotorState state)");
            Assert.That(update,
                Does.Contain("if (InSkyRoom && !state.IsFullySubmerged)\n" +
                             "            {\n" +
                             "                _isFlying = true;\n" +
                             "            }"),
                "UpdateFlight no longer forces isFly in a sky room (UnitPlayer.as:1607-1610).");
            Assert.That(update,
                Does.Contain("if (InSkyRoom)\n" +
                             "            {\n" +
                             "                return;\n" +
                             "            }"),
                "UpdateFlight must let a sky room keep flight without the ableFly grant (Land.as:1267) " +
                "— otherwise the arena ends flight on the first frame after it starts.");

            string toggle = SourceLint.MethodBody(loco, "private void ToggleFlight()");
            Assert.That(toggle,
                Does.Contain("if (InSkyRoom)\n" +
                             "            {\n" +
                             "                _isFlying = true;\n" +
                             "            }"),
                "ToggleFlight no longer forces isFly back on in a sky room (UnitPlayer.as:2716-2719).");
        }

        /// <summary>
        /// The sky ceiling: <c>walkSpeed * 1.3 * 3</c> for the potion, and the Alicorn boost replaces
        /// it with <c>runSpeed * alicornFlyMult * 2</c> (<c>UnitPlayer.as:2463-2466</c>,
        /// <c>:2503-2510</c>). The ×3 must not compound with the boost's ×2.
        /// </summary>
        [Test]
        public void SkyRoomMultipliesTheFlyingCeiling()
        {
            string loco = Normalise(SourceLint.ReadStripped(LocomotionPath));
            string speed = SourceLint.MethodBody(loco,
                "private float ResolveTargetHorizontalSpeed(MovementMotorState state)");

            Assert.That(speed,
                Does.Contain(": FlightMath.FlyingCeiling(\n" +
                             "                        walkSpeed,\n" +
                             "                        runSpeed,\n" +
                             "                        running: (_runHeld || RunForced) && state.IsGrounded,\n" +
                             "                        inSky: InSkyRoom);"),
                "the flying ceiling no longer goes through FlightMath.FlyingCeiling(walk, run, running, sky) " +
                "(UnitPlayer.as:2463-2466 sky x3, :2472-2474 run assignment, :2500-2502 isFly x1.3).");
            Assert.That(speed,
                Does.Not.Contain("speed = walkSpeed * FlightMath.SpeedMultiplier\n" +
                                 "                    * (InSkyRoom ? FlightMath.SkySpeedMultiplier : 1f);"),
                "the flat walkSpeed * 1.3 flying ceiling is back — it drops the run key, so holding Shift " +
                "does nothing for as long as isFly is set (a grounded flyer must get runSpeed * 1.3).");
            Assert.That(speed,
                Does.Contain("speed = FlightMath.AlicornFlySpeed(flyRunSpeed, _characterStats.alicornFlyMult)\n" +
                             "                        * (InSkyRoom ? FlightMath.SkyBoostMultiplier : 1f);"),
                "the Alicorn boost no longer applies its own x2 in a sky room (UnitPlayer.as:2507-2510).");

            // The boost predicate feeds BOTH the ceiling and the acceleration ramp (accel, not half).
            Assert.That(speed, Does.Contain("if (AlicornBoostActive)"),
                "the speed block no longer reads the shared AlicornBoostActive predicate.");
            string fixedUpdate = SourceLint.MethodBody(loco, "private void FixedUpdate()");
            Assert.That(fixedUpdate, Does.Contain("FlightMath.AccelMultiplierFor(AlicornBoostActive)"),
                "FixedUpdate no longer restores the full acceleration ramp during the Alicorn boost " +
                "(UnitPlayer.as:2505 `_loc4_ = accel`).");
        }

        /// <summary>
        /// The run key must survive flight: <c>if(isRun &amp;&amp; stay) maxSpeed = runSpeed;</c>
        /// (<c>UnitPlayer.as:2472-2474</c>) is assigned before the <c>isFly</c> multiply
        /// (<c>:2500-2502</c>), so a grounded flyer holding Shift runs at <c>runSpeed * 1.3</c>.
        /// The port's flying branch used to ignore the run key entirely, which is the "can't sprint"
        /// regression once the flight state actually engaged.
        /// </summary>
        [Test]
        public void FlyingCeilingReadsTheRunKeyWhileGrounded()
        {
            string loco = Normalise(SourceLint.ReadStripped(LocomotionPath));
            string speed = SourceLint.MethodBody(loco,
                "private float ResolveTargetHorizontalSpeed(MovementMotorState state)");

            Assert.That(speed, Does.Contain("running: (_runHeld || RunForced) && state.IsGrounded,"),
                "the flying ceiling no longer passes the run key gated on stay (IsGrounded) — " +
                "UnitPlayer.as:2472 `if(isRun && stay) maxSpeed = runSpeed;`.");
            Assert.That(speed, Does.Contain("? walkSpeed * Mathf.Clamp(crouchSpeedMultiplier, 0.1f, 1f) * FlightMath.SpeedMultiplier"),
                "a crouching flyer no longer keeps the crouch speed times the 1.3 (isSit sits after " +
                "isRun in the oracle's ladder and overwrites it, :2476-2478, then :2502 multiplies).");
        }

        /// <summary>
        /// The bob's phase advances by the canonical frames the motor step covers — the same factor
        /// the motor scales the impulse by — so the bob frequency does not double at a 60 Hz sim.
        /// </summary>
        [Test]
        public void FlightBobPhaseAdvancesByTheMotorsRateFrames()
        {
            string loco = Normalise(SourceLint.ReadStripped(LocomotionPath));
            string motor = Normalise(SourceLint.ReadStripped(MotorPath));

            Assert.That(motor, Does.Contain("public float CanonicalRateFramesPerStep => RateFramesPerStep;"),
                "TilePhysicsController no longer exposes its rate-frames read.");

            string impulse = SourceLint.MethodBody(loco, "private void ApplyFlightImpulse()");
            Assert.That(impulse, Does.Contain("tileMotor.CanonicalRateFramesPerStep"),
                "ApplyFlightImpulse no longer reads the motor's rate frames.");
            Assert.That(impulse, Does.Contain("FlightMath.AdvanceFlightTime(_flightTime, rateFrames)"),
                "ApplyFlightImpulse no longer advances t_fly by the step's frames.");
        }

        // ══ 3. the oversized room is shown whole ═════════════════════════════════════════════════════

        /// <summary>
        /// The camera fits the whole oversized SKY room (AS3 <c>setZoom(2)</c> in a sky room, never a
        /// large non-sky procedural room) and parks on its centre — in <c>LateUpdate</c> and in both
        /// transition snaps, so no frame shows the player-centred view at the old ortho size. The fit
        /// is gated by the F2 Camera tab's <c>AutoFitOversizedSkyRooms</c> toggle.
        /// </summary>
        [Test]
        public void OversizedRoomsAreFittedWholeAndCentred()
        {
            string camera = Normalise(SourceLint.ReadStripped(CameraPath));
            string transition = Normalise(SourceLint.ReadStripped(TransitionPath));
            string overlay = Normalise(SourceLint.ReadStripped(OverlayPath));

            Assert.That(camera,
                Does.Contain("public static bool AutoFitOversizedSkyRooms { get; set; } = true;"),
                "CameraFollow lost its AutoFitOversizedSkyRooms toggle (default ON).");

            string needs = SourceLint.MethodBody(camera, "public static bool NeedsWholeRoomFit(RoomInstance room)");
            Assert.That(needs,
                Does.Contain("if (!AutoFitOversizedSkyRooms) return false;"),
                "NeedsWholeRoomFit no longer honours the AutoFitOversizedSkyRooms toggle.");
            Assert.That(needs,
                Does.Contain("bool isSkyRoom = room.environment != null && room.environment.hasSky;"),
                "NeedsWholeRoomFit no longer requires the room to be a sky room (Land.as:1267-1272).");
            Assert.That(needs,
                Does.Contain("return isSkyRoom && (room.width > WorldConstants.ROOM_WIDTH || room.height > WorldConstants.ROOM_HEIGHT);"),
                "NeedsWholeRoomFit no longer requires the room to be sky AND bigger than the authored 48x25 grid.");

            string fit = SourceLint.MethodBody(camera,
                "public static float GetRoomFitOrthoSize(RoomInstance room, float aspect)");
            Assert.That(fit,
                Does.Contain("return Mathf.Max(heightUnits * 0.5f, widthUnits * 0.5f / Mathf.Max(0.1f, aspect));"),
                "GetRoomFitOrthoSize no longer fits the room on the limiting axis " +
                "(Camera.as:125 scaleV = min(screenX/maxsx, screenY/maxsy)).");

            string late = SourceLint.MethodBody(camera, "private void LateUpdate()");
            Assert.That(late, Does.Contain("RoomInstance fitRoom = ResolveFitRoom();"),
                "CameraFollow.LateUpdate no longer resolves the oversized room.");
            Assert.That(late, Does.Contain("Vector3 fitCenter = GetRoomFitCenter(fitRoom);"),
                "CameraFollow.LateUpdate no longer centres the camera on the fitted room.");
            Assert.That(late, Does.Contain("float roomFit = GetRoomFitOrthoSize(fitRoom, cam.aspect);"),
                "CameraFollow.LateUpdate no longer applies the whole-room ortho size.");

            Assert.That(transition, Does.Contain("NeedsWholeRoomFit(room)"),
                "ApplyRestoredRoom no longer snaps to the whole-room fit.");
            Assert.That(transition, Does.Contain("NeedsWholeRoomFit(toRoom)"),
                "PerformTransition no longer snaps to the whole-room fit.");

            string tab = SourceLint.MethodBody(overlay,
                "private void DrawCameraTab(PlayerController player)");
            Assert.That(tab, Does.Contain("PFE.Core.CameraFollow.AutoFitOversizedSkyRooms"),
                "the F2 Camera tab no longer exposes AutoFitOversizedSkyRooms.");
            Assert.That(tab, Does.Contain("PFE.Core.CameraFollow.AutoFitOversizedSkyRooms = nextAutoFitSky;"),
                "the F2 Camera tab no longer writes the AutoFitOversizedSkyRooms toggle.");

            string overlayWithStrings = Normalise(SourceLint.StripCommentsKeepStrings(
                System.IO.File.ReadAllText(System.IO.Path.Combine(
                    SourceLint.ProjectRoot(), "Assets", "_PFE",
                    OverlayPath.Replace('/', System.IO.Path.DirectorySeparatorChar)))));
            Assert.That(overlayWithStrings, Does.Contain("\"Auto-fit oversized sky rooms\""),
                "the F2 Camera tab lost the Auto-fit oversized sky rooms label.");
            Assert.That(overlayWithStrings, Does.Contain("\"sky-room whole fit\""),
                "the F2 Camera tab mode readout no longer reports sky-room whole fit.");
            Assert.That(overlayWithStrings, Does.Contain("\"static (whole room)\""),
                "the F2 Camera tab mode readout no longer reports static (whole room).");
            Assert.That(overlayWithStrings, Does.Contain("\"follow player\""),
                "the F2 Camera tab mode readout no longer reports follow player.");
        }
    }
}
