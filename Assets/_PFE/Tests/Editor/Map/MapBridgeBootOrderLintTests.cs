using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Map
{
    /// <summary>
    /// Pins the boot order that keeps the <c>comein</c> (Z door) action registered.
    ///
    /// <para><b>The bug this exists to make unrepeatable.</b> <c>RoomObjectVisualManager</c> composes the
    /// <c>allact</c> dispatcher while it presents a room's objects — its admission test asks the
    /// dispatcher whether a script has a handler, and <c>ApplyPresenterVisual</c> then hands that same
    /// dispatcher to every <c>DoorPropPresenter</c>. <c>DoorPropPresenter.CreateSceneDispatcher</c>
    /// registers <c>comein</c> off <c>RoomTransitionManager.Instance</c>, and <c>MapBridge</c> creates
    /// that manager at boot. So if the visuals initialize <i>before</i> the manager exists, the
    /// dispatcher is composed with a null transition, left without <c>comein</c>, and cached for the
    /// room's whole lifetime: every Z door dispatches <c>comein</c>, gets <c>Unhandled</c>, falls through
    /// to <c>ToggleOpen()</c> — which a Z door cannot do, because <c>IsDoorBox</c> is false — and does
    /// nothing at all. Nothing threw and every fixture stayed green; the only evidence was a single
    /// warning line, "[ObjectAction] No IRoomLayerTransition is available, so `comein` is not
    /// registered".</para>
    ///
    /// <para><b>Why a source lint and not a behavioural test.</b> The behaviour needs a live scene and a
    /// running boot coroutine, so it cannot execute in this project's offline harness;
    /// <see cref="SourceLint"/> is the one form of guard that can actually fail here. The same reasoning
    /// is spelled out on <c>MotorGroundStateLintTests</c>.</para>
    ///
    /// <para><b>Thread G note.</b> The visuals-Initialize call moved behind
    /// <c>RoomPresentationCoordinator.InitializeRoom</c> in the Wave 2 MapBridge split; the invariant is
    /// unchanged — the transition manager must exist before the room is shown — so the lint's order
    /// assertion now spans the seam, with a forwarding test pinning that
    /// <c>InitializeRoom</c> really reaches <c>RoomVisualController.Initialize</c>.</para>
    /// </summary>
    [TestFixture]
    public sealed class MapBridgeBootOrderLintTests
    {
        /// <summary>The boot coroutine — the only place the dispatcher can be composed before the manager exists.</summary>
        private const string MapBridgePath = "Systems/Map/MapBridge.cs";

        /// <summary>The presentation half the boot coroutine now calls into (Wave 2, thread G).</summary>
        private const string CoordinatorPath = "Systems/Map/Rendering/RoomPresentationCoordinator.cs";

        [Test]
        public void Boot_CreatesTheRoomTransitionManager_BeforeTheVisualsThatComposeTheAllactDispatcher()
        {
            string mapBridge = SourceLint.ReadStripped(MapBridgePath);
            string boot = SourceLint.MethodBody(
                mapBridge, "private IEnumerator WaitForInitialization()");

            const string manager = "RoomTransitionManager.Instance";
            const string visuals = "_presentation.InitializeRoom(";

            // Both anchors must be present, or the order assertion below is satisfied by a -1 and the
            // lint silently becomes a no-op — the "green test that means nothing" this fixture exists
            // to avoid.
            Assert.That(managerAt(boot), Is.GreaterThanOrEqualTo(0),
                "MapBridge.WaitForInitialization no longer resolves RoomTransitionManager.Instance. If " +
                "that moved, move this guard with it; otherwise the order assertion below checks nothing.");

            Assert.That(visualsAt(boot), Is.GreaterThanOrEqualTo(0),
                "MapBridge.WaitForInitialization no longer shows the room through " +
                "RoomPresentationCoordinator.InitializeRoom. If that moved, move this guard with it; " +
                "otherwise the order assertion below checks nothing.");

            Assert.That(managerAt(boot), Is.LessThan(visualsAt(boot)),
                "MapBridge.WaitForInitialization now initializes the room BEFORE it creates the " +
                "RoomTransitionManager. RoomObjectVisualManager composes the `allact` dispatcher during " +
                "that Initialize, and DoorPropPresenter.CreateSceneDispatcher registers `comein` off " +
                "RoomTransitionManager.Instance — so with the manager absent the dispatcher is built " +
                "without `comein` and cached for the room's whole lifetime, and every Z door does " +
                "nothing. Create the manager first; the land-transition path already does.");

            int managerAt(string body) => body.IndexOf(manager, System.StringComparison.Ordinal);
            int visualsAt(string body) => body.IndexOf(visuals, System.StringComparison.Ordinal);
        }

        /// <summary>
        /// The order assertion above is only worth anything if <c>InitializeRoom</c> really forwards to
        /// <c>RoomVisualController.Initialize</c> — otherwise the seam could swallow the show call and
        /// the boot lint would keep passing on a room that never appears.
        /// </summary>
        [Test]
        public void InitializeRoom_ForwardsToTheVisualController()
        {
            string coordinator = SourceLint.ReadStripped(CoordinatorPath);

            string body = SourceLint.MethodBody(coordinator, "public void InitializeRoom(RoomInstance room)");

            // Null-conditional on purpose: the coordinator tolerates an unassigned visual controller
            // (MapBridge.Start reports it), so the forward is `_visuals?.Initialize(` — the lint
            // matches the call as written.
            Assert.That(body, Does.Contain("_visuals?.Initialize("),
                "RoomPresentationCoordinator.InitializeRoom no longer forwards to " +
                "RoomVisualController.Initialize. The boot-order lint in this fixture asserts on the " +
                "coordinator call, so a seam that stopped showing the room would leave that lint " +
                "checking a call that draws nothing — re-point this guard, do not delete it.");
        }

        /// <summary>
        /// A mod land must run the land-construction preamble <b>before</b> its rooms are built.
        ///
        /// <para><b>The bug this exists to make unrepeatable.</b> <c>MapBridge.PerformLandTransition</c>
        /// builds a mod land by handing the provider's blueprints straight to
        /// <c>ProceduralLandBuilder.ApplyBuildResult</c>, which bypasses <c>WorldBuilder.BuildLand</c> —
        /// the port's <c>Land</c> constructor. Everything land-scoped therefore never ran for those
        /// lands: <c>LocationBuildContext</c> (biome, config, <c>landDifLevel</c>), the per-land RNG
        /// stream and the loot statics. The rooms were generated against whatever the <i>previous</i>
        /// land had left on the shared <c>RoomGenerator</c> singleton, or against
        /// <c>LocationBuildContext.None</c> on a fresh boot. Measured consequence in a RandomRooms Mane
        /// land: <c>enemyLevel 0</c> and <c>tipEnemy 1</c> (raider — a plant/stable family) instead of
        /// level 15 and a Mane family, and the same land produced different enemies depending on which
        /// land the player had come from.</para>
        ///
        /// <para><b>Why a source lint.</b> The behaviour needs a live scene, a campaign and a player;
        /// <see cref="SourceLint"/> is the one form of guard that can actually fail in this project's
        /// offline harness. <c>WorldBuilder.BeginExternalLand</c> itself is covered by the difficulty
        /// fixture — this one only pins that it is <i>called</i>, and called in the right place.</para>
        /// </summary>
        [Test]
        public void ModLand_ConfiguresTheLandContext_BeforeItsRoomsAreBuilt()
        {
            string mapBridge = SourceLint.ReadStripped(MapBridgePath);

            // `PerformLandTransition` is only the re-entrancy guard; the build itself lives in
            // `RunLandTransition`. Asserting on the wrapper would find neither anchor and the -1 guards
            // below would be the only thing standing between this lint and a vacuous pass.
            string transition = SourceLint.MethodBody(
                mapBridge, "private IEnumerator RunLandTransition(");

            const string preamble = "worldBuilder.BeginExternalLand(";
            const string build = "ProceduralLandBuilder.ApplyBuildResult(";

            int preambleAt = transition.IndexOf(preamble, System.StringComparison.Ordinal);
            int buildAt = transition.IndexOf(build, System.StringComparison.Ordinal);

            // Both anchors must be present, or the order assertion below is satisfied by a -1 and the
            // lint silently becomes a no-op.
            Assert.That(preambleAt, Is.GreaterThanOrEqualTo(0),
                "MapBridge.PerformLandTransition no longer calls WorldBuilder.BeginExternalLand. A mod " +
                "land's rooms are then built with no land context at all — every enemy at level 0 and " +
                "the wrong tipEnemy family, differing by whichever land the player came from. If the " +
                "preamble moved, move this guard with it.");

            Assert.That(buildAt, Is.GreaterThanOrEqualTo(0),
                "MapBridge.PerformLandTransition no longer builds the mod land through " +
                "ProceduralLandBuilder.ApplyBuildResult. If that moved, move this guard with it; " +
                "otherwise the order assertion below checks nothing.");

            Assert.That(preambleAt, Is.LessThan(buildAt),
                "MapBridge.PerformLandTransition now builds the mod land's rooms BEFORE configuring the " +
                "land context. `Location` reads `biom`, `landConfig` and `locDifLevel` when it is " +
                "CONSTRUCTED, so a context applied afterwards changes nothing: the rooms keep the " +
                "previous land's difficulty. Call BeginExternalLand first.");
        }

        [Test]
        public void Boot_ActivatesInitialRoomThroughStreamingManager_AndLandTransitionClearsPhysicsWorld()
        {
            string mapBridge = SourceLint.ReadStripped(MapBridgePath);

            string boot = SourceLint.MethodBody(mapBridge, "private IEnumerator WaitForInitialization()");
            int subscribeAt = boot.IndexOf("_physicsWorldService.SubscribeToRoomEvents(streamingManager);", System.StringComparison.Ordinal);
            int activateAt = boot.IndexOf("streamingManager.ActivateRoom(currentRoom);", System.StringComparison.Ordinal);

            Assert.That(subscribeAt, Is.GreaterThanOrEqualTo(0),
                "Boot must subscribe PhysicsWorldService to RoomStreamingManager events.");
            Assert.That(activateAt, Is.GreaterThan(subscribeAt),
                "Boot must activate the initial room via streamingManager.ActivateRoom(currentRoom) " +
                "after subscribing PhysicsWorldService so the boot room is tracked and released on transition.");
            Assert.That(boot, Does.Not.Contain("_physicsWorldService.BuildRoomGeometry(currentRoom)"),
                "Bypassing RoomStreamingManager at boot leaks the boot room's chain geometry across land transitions.");

            string transition = SourceLint.MethodBody(mapBridge, "private IEnumerator RunLandTransition(");
            Assert.That(transition, Does.Contain("_physicsWorldService?.ClearAllRoomGeometry();"),
                "RunLandTransition must clear all mirrored physics geometry before building the destination land.");
        }
    }
}
