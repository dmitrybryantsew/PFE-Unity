using System;
using System.Collections.Generic;
using NUnit.Framework;
using PFE.Systems.Weapons;
using PFE.Tests.Editor.Common;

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

        /// <summary>
        /// The gate must sit inside <c>OnTriggerEnter2D</c>, <b>before</b> the damage report — a check
        /// that runs after the hit has been reported is a log line, not a gate.
        /// </summary>
        [Test]
        public void TheTriggerAsksTheLineQuestionBeforeItDamages()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(VolumePath), "private void OnTriggerEnter2D(Collider2D other)");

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
    }
}
