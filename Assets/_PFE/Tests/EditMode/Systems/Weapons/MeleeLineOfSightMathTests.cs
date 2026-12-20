using System;
using System.Collections.Generic;
using NUnit.Framework;
using PFE.Systems.Weapons;
using PFE.Tests.Editor.Common;
using UnityEngine;

namespace PFE.Tests.EditMode.Systems.Weapons
{
    /// <summary>
    /// <see cref="MeleeLineOfSightMath"/> — AS3 <c>Location.isLine</c> (<c>Location.as:2368-2388</c>),
    /// the gate that stops a swing reaching through a wall (<c>WClub.as:161-162</c> sets
    /// <c>checkLine</c>; <c>Bullet.as:515-519</c> applies it).
    ///
    /// <para><b>Why the arithmetic is separated from the wiring.</b> The consumer is
    /// <c>MeleeHitVolume</c>, a <c>MonoBehaviour</c>: every fixture that touches one dies with
    /// <c>SecurityException: ECall methods must be packaged into a system module</c> before reaching an
    /// assertion, so the binding is play-test-only by construction. This fixture is what can actually
    /// fail offline, and <c>MeleeLineOfSightWiringLintTests</c> pins that the volume still calls it.</para>
    /// </summary>
    [TestFixture]
    public sealed class MeleeLineOfSightMathTests
    {
        /// <summary>Collects the sample positions so the sub-step layout can be asserted directly.</summary>
        private static Func<float, float, bool> Record(List<float> xs, bool answer)
        {
            return (x, y) =>
            {
                xs.Add(x);
                return answer;
            };
        }

        /// <summary>
        /// <c>World.maxdelta</c> (<c>World.as:52</c>) is <b>9</b>. Pinned as a literal because it is the
        /// one number the sample count depends on, and a changed step silently changes which cells are
        /// ever asked about.
        /// </summary>
        [Test]
        public void TheSubStepIsNinePixels()
        {
            Assert.AreEqual(9f, UnitSweepMath.MaxDeltaPx, 1e-6f,
                "AS3 `World.maxdelta` is the literal 9 (World.as:52). The gate samples at this step, so " +
                "a different value asks about different cells — a divergence with no exception and no log.");
        }

        /// <summary>
        /// <c>n = floor(max(|dx|,|dy|)/maxdelta) + 1</c>, and the loop runs <c>1 .. n-1</c>: the
        /// <b>origin and the far end are both excluded</b>.
        /// </summary>
        [Test]
        public void TheEndpointsAreNotSampled()
        {
            var xs = new List<float>();

            MeleeLineOfSightMath.IsBlocked(0f, 0f, 90f, 0f, Record(xs, false));

            // 90 / 9 + 1 = 11 sub-steps, so 10 interior samples at i/11 of the way.
            Assert.AreEqual(10, xs.Count,
                "A 90 px segment is 11 sub-steps (floor(90/9)+1), and `for (i = 1; i < n; i++)` asks " +
                "about the 10 interior ones.");

            Assert.AreEqual(90f / 11f, xs[0], 1e-4f,
                "The first sample is one sub-step in, not at the origin — the origin is the wielder's " +
                "own cell and blocking on it would cancel every point-blank swing.");

            Assert.Less(xs[xs.Count - 1], 90f,
                "The far end is the blade tip, and its own tile contact is the separate `tilehit` path " +
                "(MeleeTileSweepMath). Sampling it here would double-report the same wall.");
        }

        /// <summary>
        /// A segment shorter than one sub-step is never blocked — <c>n == 1</c>, the loop body does not
        /// run. This is the oracle's own answer and it is what keeps a swing at a unit standing in the
        /// wielder's own cell from being cancelled.
        /// </summary>
        [Test]
        public void ASubStepSegmentIsNeverBlocked()
        {
            Assert.IsFalse(
                MeleeLineOfSightMath.IsBlocked(0f, 0f, 8.9f, 0f, (x, y) => true),
                "8.9 px is one sub-step (floor(8.9/9)+1 == 1), so nothing is sampled. Blocking here " +
                "would make melee unusable at contact range.");

            Assert.IsTrue(
                MeleeLineOfSightMath.IsBlocked(0f, 0f, 9f, 0f, (x, y) => true),
                "9.0 px is two sub-steps — the same boundary AS3 switches branches on.");
        }

        /// <summary>The gate itself: a solid sample anywhere in the middle cancels the swing.</summary>
        [Test]
        public void ASurfaceInTheMiddleBlocks()
        {
            // A 40 px wall centred on x = 45, i.e. the samples around x = 40.9 and 49.1.
            bool blocked = MeleeLineOfSightMath.IsBlocked(
                0f, 0f, 90f, 0f, (x, y) => x >= 40f && x <= 50f);

            Assert.IsTrue(blocked,
                "The club must not reach a unit on the far side of a wall between them. This is the " +
                "whole defect: the port damaged any overlapping IDamageable with no line test at all.");
        }

        /// <summary>A clear line is clear — the gate must not block an ordinary swing.</summary>
        [Test]
        public void AClearLineIsNotBlocked()
        {
            Assert.IsFalse(MeleeLineOfSightMath.IsBlocked(0f, 0f, 90f, 0f, (x, y) => false),
                "A gate whose wrong answer blocks a legitimate hit is worse than the bug it fixes.");
        }

        /// <summary>
        /// The sub-step is taken on the <b>larger</b> axis, so a diagonal segment is sampled at the same
        /// 9 px spacing rather than being under-sampled along its dominant direction.
        /// </summary>
        [Test]
        public void TheStepFollowsTheDominantAxis()
        {
            var xs = new List<float>();
            var ys = new List<float>();

            MeleeLineOfSightMath.IsBlocked(0f, 0f, 90f, 45f, (x, y) =>
            {
                xs.Add(x);
                ys.Add(y);
                return false;
            });

            Assert.AreEqual(10, xs.Count,
                "max(|dx|,|dy|) is 90, so the sample count is the same as the horizontal case.");

            Assert.AreEqual(45f / 11f, ys[0], 1e-4f,
                "Both axes advance by delta/n, so the samples stay on the segment.");
        }

        /// <summary>
        /// No tile lookup is not a block. A volume with no room (a bare test spawn, or a world being torn
        /// down) must degrade to "nothing in the way" — the same answer
        /// <c>Projectile.TryTileContact</c> gives for a missing physics world, and for the same reason:
        /// an invisible wall is a much louder failure than a shot that flies on.
        /// </summary>
        [Test]
        public void AMissingLookupIsNotABlock()
        {
            Assert.IsFalse(MeleeLineOfSightMath.IsBlocked(0f, 0f, 900f, 0f, null),
                "A null predicate must fail OPEN. Failing closed would make every swing in a room-less " +
                "scene miss.");
        }

        /// <summary>
        /// The sample is a <b>point</b>, so a surface that merely touches the line's ends does not count —
        /// the reason AS3's inner test is `phX1 &lt;= x &lt;= phX2` on the sample, not a swept box.
        /// </summary>
        [Test]
        public void ASurfaceBeyondTheFarSampleDoesNotBlock()
        {
            // The last sample is at 81.8; a wall starting at 85 is past it.
            Assert.IsFalse(MeleeLineOfSightMath.IsBlocked(0f, 0f, 90f, 0f, (x, y) => x >= 85f),
                "A surface between the last sample and the tip is not seen by `isLine` — the tip's own " +
                "tile contact owns that case.");
        }

        private static Func<Vector2, bool> SolidTile(int tx, int ty, float heightScale = 1f)
        {
            return p => ProjectilePhysicsMath.IsPointInsideSolidTileBounds(tx, ty, heightScale, p);
        }

        [Test]
        public void InteractionEyePointIsSeventyFivePercentAboveTheFeet()
        {
            Assert.AreEqual(0.75f, MeleeLineOfSightMath.InteractionEyeHeightFraction, 1e-6f,
                "AS3 UnitPlayer.as:1931 starts the sight line at `Y - scY * 0.75`.");

            Vector2 eye = MeleeLineOfSightMath.InteractionEyePointPx(new Vector2(120f, 80f), 100f);

            Assert.AreEqual(120f, eye.x, 1e-4f);
            Assert.AreEqual(155f, eye.y, 1e-4f,
                "Y-up mirror of `Y - scY * 0.75`: feet + bodyHeight * 0.75.");
        }

        [Test]
        public void AClearCorridorDoesNotBlockInteraction()
        {
            bool blocked = MeleeLineOfSightMath.IsInteractionBlocked(
                new Vector2(100f, 0f), 70f, new Vector2(260f, 20f), px => false);

            Assert.IsFalse(blocked,
                "An unobstructed line from the player's eye (52.5 px) to a button or chest must pass.");
        }

        [Test]
        public void AOneTileWallBetweenPlayerAndTargetBlocksInteraction()
        {
            bool blocked = MeleeLineOfSightMath.IsInteractionBlocked(
                new Vector2(100f, 0f), 70f, new Vector2(260f, 20f), SolidTile(4, 0));

            Assert.IsTrue(blocked,
                "A solid wall tile between the player and a chest must reject the interaction, as " +
                "AS3 Location.isLine does before actAction runs.");
        }

        [Test]
        public void ARaisedWallBelowTheEyeLineDoesNotBlockInteraction()
        {
            Vector2 feet = new Vector2(100f, 0f);
            Vector2 target = new Vector2(260f, 20f);

            Assert.IsFalse(
                MeleeLineOfSightMath.IsInteractionBlocked(feet, 70f, target, SolidTile(4, 0, 0.5f)),
                "A heightLevel-2 tile only fills the lower half of the cell, below the sight line.");

            Assert.IsTrue(
                MeleeLineOfSightMath.IsInteractionBlocked(feet, 70f, target, SolidTile(4, 0, 1f)),
                "A full-height tile does cross the same line — the bounds test, not the cell, decides.");
        }

        [Test]
        public void ATargetDoorsOwnCellIsExemptButAnInterveningWallStillBlocks()
        {
            Vector2 feet = new Vector2(100f, 0f);
            Vector2 doorCentre = new Vector2(220f, 20f);

            Func<Vector2, bool> closedDoor = SolidTile(5, 0);
            Assert.IsTrue(MeleeLineOfSightMath.IsInteractionBlocked(feet, 70f, doorCentre, closedDoor),
                "Pre-condition: a closed door's own solid cell would block a raw isLine.");

            Func<Vector2, bool> exemptOwnDoor = p =>
                !(p.x >= 200f && p.x <= 240f) && closedDoor(p);

            Assert.IsFalse(
                MeleeLineOfSightMath.IsInteractionBlocked(feet, 70f, doorCentre, exemptOwnDoor),
                "AS3 Location.as:2380 skips a tile whose `door == param5`, so a closed door does not " +
                "block interacting with itself.");

            Func<Vector2, bool> wallPlusExemptDoor = p =>
                (p.x >= 160f && p.x <= 200f && p.y >= 0f && p.y <= 40f) || exemptOwnDoor(p);

            Assert.IsTrue(
                MeleeLineOfSightMath.IsInteractionBlocked(feet, 70f, doorCentre, wallPlusExemptDoor),
                "Only the target door's own cells are exempt: a wall between player and door still blocks.");
        }

        [Test]
        public void AShortInteractionSegmentIsNeverBlocked()
        {
            Assert.IsFalse(
                MeleeLineOfSightMath.IsInteractionBlocked(
                    new Vector2(100f, 0f), 70f, new Vector2(105f, 50f), px => true),
                "n == 1 for a segment shorter than one 9 px sub-step: the loop does not run (AS3).");
        }

        // ── ClampAimToFirstWall — AS3 WClub.lineCel() / UnitPlayer.lineCel() ──

        [Test]
        public void ClampAim_NullPredicateReturnsTheAimUnchanged()
        {
            var origin = new Vector2(0f, 20f);
            var aim = new Vector2(160f, 40f);

            Vector2 result = MeleeLineOfSightMath.ClampAimToFirstWall(origin, aim, null);

            Assert.AreEqual(aim.x, result.x, 1e-5f);
            Assert.AreEqual(aim.y, result.y, 1e-5f);
        }

        [Test]
        public void ClampAim_OpenCorridorReturnsTheAimUnchanged()
        {
            var origin = new Vector2(0f, 20f);
            var aim = new Vector2(260f, 45f);

            Vector2 result = MeleeLineOfSightMath.ClampAimToFirstWall(origin, aim, px => false);

            Assert.AreEqual(aim.x, result.x, 1e-5f,
                "An unobstructed path leaves the aim cell exactly at the cursor, as UnitPlayer.lineCel() does.");
            Assert.AreEqual(aim.y, result.y, 1e-5f);
        }

        [Test]
        public void ClampAim_OneTileWallClampsAtOrBeforeTheWall_NeverPastItsFarFace()
        {
            var origin = new Vector2(0f, 20f);
            var aim = new Vector2(160f, 20f);

            Vector2 result = MeleeLineOfSightMath.ClampAimToFirstWall(origin, aim, SolidTile(2, 0));

            Assert.That(result.x, Is.GreaterThanOrEqualTo(80f),
                "The aim must reach the wall's near face (x = 80) so a swing can damage the tile.");
            Assert.That(result.x, Is.LessThanOrEqualTo(120f),
                "The blade must never land past the wall's far face (x = 120).");
            Assert.That(result.x, Is.LessThan(aim.x),
                "The raw cursor beyond the wall must be clamped back.");
        }

        [Test]
        public void ClampAim_MultiTileWallStopsAtTheFirstWall()
        {
            var origin = new Vector2(0f, 20f);
            var aim = new Vector2(300f, 20f);

            Vector2 result = MeleeLineOfSightMath.ClampAimToFirstWall(
                origin, aim,
                px => px.x >= 80f && px.x <= 160f && px.y >= 0f && px.y <= 40f);

            Assert.That(result.x, Is.LessThan(120f),
                "The clamp stops inside the first wall tile (80..120), not past the second (up to 160).");
            Assert.That(result.x, Is.GreaterThanOrEqualTo(80f),
                "The clamped sample lies on the first wall.");
        }

        [Test]
        public void ClampAim_ReturnsTheFirstBlockingSample()
        {
            // 90 px is 11 sub-steps of 90/11. The samples are 8.18, 16.36, 24.55, 32.73, 40.91...
            // The wall begins at 40, so the fifth sample is the first blocker.
            var origin = new Vector2(0f, 0f);
            var aim = new Vector2(90f, 0f);

            Vector2 result = MeleeLineOfSightMath.ClampAimToFirstWall(origin, aim, px => px.x >= 40f);

            Assert.AreEqual(90f * 5f / 11f, result.x, 1e-4f,
                "UnitPlayer.lineCel() leaves celX/celY at the blocking sample itself.");
            Assert.AreEqual(0f, result.y, 1e-4f);
        }
    }

    /// <summary>
    /// The wiring: <c>MeleeHitVolume</c> must actually ask the question, and must ask it the way the
    /// oracle does — <c>phis == 1</c> only.
    ///
    /// <para><b>Why a source lint rather than a behavioural test.</b> The volume is a
    /// <c>MonoBehaviour</c>; the trigger callback needs a collider pair and a physics step, so nothing
    /// here can run outside the editor. The lint reads the shipping text at run time, which is the one
    /// form of guard that fails in the offline harness.</para>
    /// </summary>
    [TestFixture]
    public sealed class MeleeLineOfSightWiringLintTests
    {
        private const string VolumePath = "Entities/Weapons/MeleeHitVolume.cs";
        private const string PlayerControllerPath = "Entities/Player/PlayerController.cs";
        private const string PlayerActionInteractorPath = "Entities/Player/PlayerActionInteractor.cs";
        private const string MeleeControllerPath = "Sim/Weapons/Controllers/MeleeWeaponController.cs";
        private const string PlayerLoadoutPath = "Systems/Weapons/PlayerWeaponLoadout.cs";
        private const string EnemyMountPath = "Systems/Weapons/EnemyWeaponMount.cs";

        private static string ReadNet(string fileName)
        {
            string fullPath = System.IO.Path.Combine(
                SourceLint.ProjectRoot(), "Assets", "PfeNet", fileName);
            Assert.IsTrue(System.IO.File.Exists(fullPath),
                "Lint target missing: " + fullPath + ". If the file moved, this fixture must be updated.");
            return SourceLint.StripCommentsAndStrings(System.IO.File.ReadAllText(fullPath));
        }

        /// <summary>
        /// The gate must sit inside <c>OnTriggerEnter2D</c>, <b>before</b> the damage report — a check
        /// that runs after the hit has been reported is a log line, not a gate.
        /// </summary>
        [Test]
        public void TheTriggerAsksTheLineQuestionBeforeItDamages()
        {
            string source = SourceLint.ReadStripped(VolumePath);

            string trigger = SourceLint.MethodBody(source, "private void OnTriggerEnter2D(Collider2D other)");
            Assert.That(trigger, Does.Contain("TryApplyUnitHit(other)"),
                "the trigger and the synchronous segment sweep must share the one unit-hit path.");

            string body = SourceLint.MethodBody(source, "private void TryApplyUnitHit(Collider2D other)");

            Assert.That(body, Does.Contain("IsLineBlockedTo(other)"),
                "AS3 cancels the swing outright (`this.off = true; return`, Bullet.as:517-519) — the " +
                "volume must consult the line gate in the trigger.");

            int gate = body.IndexOf("IsLineBlockedTo(other)", StringComparison.Ordinal);
            int report = body.IndexOf("_damageSystem.Report(", StringComparison.Ordinal);

            Assert.GreaterOrEqual(gate, 0, "The gate call is missing from the trigger body.");
            Assert.GreaterOrEqual(report, 0, "The damage report moved; this lint is pinning a stale shape.");
            Assert.Less(gate, report,
                "The gate must precede the damage report. A `Does.Contain` alone would pass with the " +
                "call placed after the hit — the order IS the rule.");
        }

        /// <summary>
        /// <c>phis == 1</c> only. The classification seam already splits AS3's <c>phis</c>; the port's
        /// <c>TilePhysicsType.Wall</c> collapses <c>phis == 2</c> into <c>Wall</c>, so a predicate written
        /// on it would make a club bounce off a closed grate that the oracle swings straight through.
        /// </summary>
        [Test]
        public void ThePredicateAsksForSolidOnly_NotThePhysicsType()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(VolumePath), "private bool IsLineBlockingAtPixel(float px, float py)");

            Assert.That(body, Does.Contain("SurfaceKind.Solid"),
                "`Location.isLine` tests `phis == 1`; SurfaceKind.Solid is that, and only that.");

            Assert.That(body, Does.Not.Contain("TilePhysicsType"),
                "A TilePhysicsType test would fold phis == 2 (a closed grate) into the blocker set, " +
                "which is the opposite of the oracle. The sibling IsSurfaceAtPixel may use it — this " +
                "method may not.");
        }

        /// <summary>
        /// A closed door must block too: AS3 stamps a door's cells <c>phis == 1</c>
        /// (<c>Box.as:666</c>), and the port has no tile on those cells, so the door prop is the
        /// stand-in — the same substitution the tile sweep already makes.
        /// </summary>
        [Test]
        public void AClosedDoorIsPartOfThePredicate()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(VolumePath), "private bool IsLineBlockingAtPixel(float px, float py)");

            Assert.That(body, Does.Contain("DoorPropAtPixel(px, py)"),
                "Without the door probe the swing passes through a shut door exactly as a bullet did.");
        }

        [Test]
        public void IsSurfaceAtPixel_ExcludesLadders_BecauseLaddersArePhisZero()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(VolumePath), "private bool IsSurfaceAtPixel(float px, float py)");

            Assert.That(body, Does.Contain("tile.physicsType != TilePhysicsType.Wall"),
                "Melee surface hit test must require TilePhysicsType.Wall (phis 1 or 2).");
            Assert.That(body, Does.Not.Contain("TilePhysicsType.Stair"),
                "Ladders carry phis == 0 in AS3 and must not consume a melee swing's tile-hit budget.");
        }

        [Test]
        public void PlayerController_FiltersCursorAndInteractThroughTheInteractionLineGate()
        {
            string source = SourceLint.ReadStripped(PlayerControllerPath);

            string cursor = SourceLint.MethodBody(source, "private IInteractable FindCursorTarget()");
            Assert.That(cursor, Does.Contain("HasInteractionLineOfSight(hit, cursorInteractable)"),
                "AS3 UnitPlayer.as:1931 rejects a cursor target when `!loc.isLine(...)` — the HUD " +
                "prompt, [E] interact and LMB click-interact all hang off FindCursorTarget.");

            string interact = SourceLint.MethodBody(source,
                "private bool BeginOrPerformInteract(IInteractable target)");
            Assert.That(interact, Does.Contain("HasInteractionLineOfSight("),
                "The direct interact path must not bypass the cursor's line-of-sight filter.");
            Assert.That(interact, Does.Contain("return false;"),
                "A blocked interact must refuse the target rather than fall through to Interact().");

            string helper = SourceLint.MethodBody(source,
                "private bool HasInteractionLineOfSight(Vector3 targetWorldPos, IInteractable target, Collider2D targetCollider)");
            Assert.That(helper, Does.Contain("MeleeLineOfSightMath.IsInteractionBlocked("),
                "The helper delegates to the shared 9 px isLine arithmetic.");

            string predicate = SourceLint.MethodBody(source,
                "private static bool IsInteractionBlockingAtPx(");
            Assert.That(predicate, Does.Contain("SurfaceKind.Solid"),
                "`Location.isLine` tests `phis == 1`; SurfaceKind.Solid is that and only that.");
            Assert.That(predicate, Does.Contain("TileData.NoDoorOcclusion"),
                "A target door's own stamped cell is exempt (AS3 tile.door != param5).");
        }

        [Test]
        public void PlayerActionInteractor_HoldContinuationChecksTheInteractionLineGate()
        {
            string source = SourceLint.ReadStripped(PlayerActionInteractorPath);

            string canContinue = SourceLint.MethodBody(source, "private bool CanContinueHold(HoldTarget target)");
            Assert.That(canContinue, Does.Contain("HasHoldLineOfSight(target)"),
                "A hold must be abandoned when a wall or closing door comes between actor and target.");

            string helper = SourceLint.MethodBody(source, "private static bool HasHoldLineOfSight(HoldTarget target)");
            Assert.That(helper, Does.Contain("MeleeLineOfSightMath.IsInteractionBlocked("),
                "The hold guard uses the same isLine arithmetic as the source gate.");
        }

        [Test]
        public void PfeInteractSink_ValidatesHostInteractionsThroughTheLineGate()
        {
            string sink = ReadNet("PfeInteractSink.cs");

            Assert.That(sink, Does.Contain("MeleeLineOfSightMath.IsInteractionBlocked("),
                "The host must not apply a peer's interact edge through a solid wall or closed door.");

            string apply = SourceLint.MethodBody(sink,
                "public void Apply(uint peerId, byte slot, in SimInteractRequest request)");
            Assert.That(apply, Does.Contain("HasObjectInteractionLineOfSight(room, body, obj, null)"),
                "The container open path must consult the line gate.");

            string door = SourceLint.MethodBody(sink, "private void ApplyDoor(");
            Assert.That(door, Does.Contain("HasObjectInteractionLineOfSight("),
                "The door toggle path must consult the line gate.");

            string world = SourceLint.MethodBody(sink, "private void ApplyWorldObject(");
            Assert.That(world, Does.Contain("HasObjectInteractionLineOfSight("),
                "The non-door world object path must consult the line gate.");

            string unit = SourceLint.MethodBody(sink, "private void ApplyUnit(");
            Assert.That(unit, Does.Contain("HasUnitInteractionLineOfSight("),
                "The unit-target (NPC) path must consult the line gate.");

            string helper = SourceLint.MethodBody(sink, "private static bool HasObjectInteractionLineOfSight(");
            Assert.That(helper, Does.Contain("MeleeLineOfSightMath.IsInteractionBlocked("),
                "The host helper delegates to the shared isLine arithmetic.");
            Assert.That(helper, Does.Contain("IsDoorBox()"),
                "Only a door box's own cells are exempt from blocking its own interaction.");
        }

        [Test]
        public void MeleeWeaponController_ExposesIsSolidWallAtWorld_AndClampsAimThroughTheLine()
        {
            string source = SourceLint.ReadStripped(MeleeControllerPath);

            Assert.That(source, Does.Contain("public Func<Vector2, bool> IsSolidWallAtWorld"),
                "The rigs need a property to hand the lineCel() tile lookup to the controller.");

            string aim = SourceLint.MethodBody(source, "private void UpdateAimCell(");
            Assert.That(aim, Does.Contain("MeleeLineOfSightMath.ClampAimToFirstWall("),
                "AS3 WClub.as:258 / :276 clamps celX/celY through lineCel(); without this call the " +
                "blade aim still crosses a wall.");
            Assert.That(aim, Does.Contain("IsSolidWallAtWorld"),
                "The clamp must use the rig-supplied wall probe.");
        }

        [Test]
        public void PlayerWeaponLoadout_AndEnemyWeaponMount_WireIsSolidWallAtWorld()
        {
            string loadout = SourceLint.ReadStripped(PlayerLoadoutPath);
            Assert.That(loadout, Does.Contain("IsSolidWallAtWorld = IsSolidTileAtWorld"),
                "The player's melee controller must receive the solid-tile probe WALL-01 added.");

            string mount = SourceLint.ReadStripped(EnemyMountPath);
            Assert.That(mount, Does.Contain("IsSolidWallAtWorld = IsSolidTileAtWorld"),
                "The enemy's melee controller must receive a TileQuery-backed wall probe.");
            Assert.That(mount, Does.Contain("private bool IsSolidTileAtWorld(Vector2 worldUnits)"),
                "The enemy probe must be backed by the owner's TileQuery with a null-safe fallback.");
        }

        [Test]
        public void MeleeHitVolume_IsLineBlockedTo_UsesUpperTorsoAndBothSegments()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(VolumePath), "private bool IsLineBlockedTo(Collider2D target)");

            Assert.That(body, Does.Contain("InteractionEyePointPx("),
                "The isLine origin is the upper torso (AS3 `Y - scY * 0.75`), not the unit's feet.");
            Assert.That(body, Does.Not.Contain("(Vector2)_ownerUnit.transform.position *"),
                "The old feet-origin segment let a swing pass over a low wall.");
            Assert.That(body, Does.Contain("FeetWorldY"),
                "The eye point is built from the feet plus body height * 0.75.");
            Assert.That(body, Does.Contain("target.bounds.center"),
                "The torso-to-target segment must still be checked.");
            Assert.That(body, Does.Contain("bladePosPx"),
                "AS3 also checks the torso-to-blade segment (`Weapon.isLine(bullet.X, bullet.Y)`).");
        }

        [Test]
        public void MeleeHitVolume_TilePredicates_UseRaisedTileBounds()
        {
            string source = SourceLint.ReadStripped(VolumePath);

            string linePredicate = SourceLint.MethodBody(source, "private bool IsLineBlockingAtPixel(float px, float py)");
            Assert.That(linePredicate, Does.Contain("ProjectilePhysicsMath.IsPointInsideSolidTileBounds("),
                "A heightLevel tile's hollow upper air must not block a swing.");

            string surfacePredicate = SourceLint.MethodBody(source, "private bool IsSurfaceAtPixel(float px, float py)");
            Assert.That(surfacePredicate, Does.Contain("ProjectilePhysicsMath.IsPointInsideSolidTileBounds("),
                "A swing must not damage the hollow upper air of a heightLevel tile.");
        }
    }
}
