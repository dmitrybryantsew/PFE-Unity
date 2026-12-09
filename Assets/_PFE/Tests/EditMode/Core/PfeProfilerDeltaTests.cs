using System.Collections.Generic;
using NUnit.Framework;
using PFE.Core.Profiling;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace PFE.Tests.EditMode.Core
{
    /// <summary>
    /// The arithmetic behind the steady-state-only region table.
    ///
    /// <para><b>Why differencing and not a reset.</b> The frame-series recorder stores these cumulative
    /// totals and first-differences them per frame, so resetting the profiler at steady-state start
    /// would appear as one enormous negative delta in the CSV. Differencing a snapshot is the only way
    /// to get a window-only table without corrupting the series — and a cumulative table is what let
    /// the phase-21 entry spike (1.35 s) sit inside every "steady state" number in the 2026-12-08
    /// report, where a region that ran once at room entry outranked everything the run measured.</para>
    ///
    /// <para>These tests pin the three things a reader has to trust: only the window's calls appear,
    /// a region that went silent is absent rather than zero, and the ranking is by self time.</para>
    /// </summary>
    public class PfeProfilerDeltaTests
    {
        [SetUp]
        public void SetUp()
        {
            // Enabled is normally resolved through an engine call; offline that resolves to false and
            // caches it, so the setter is the only way in. It is also the only thing this fixture
            // touches — no scene, no assets.
            PfeProfiler.Enabled = true;
            PfeProfiler.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            PfeProfiler.Reset();
            PfeProfiler.Enabled = false;
        }

        /// <summary>Burns wall time so a region records a measurable span.</summary>
        private static void Spin(double ms)
        {
            long start = Stopwatch.GetTimestamp();
            long target = (long)(ms / 1000.0 * Stopwatch.Frequency);
            while (Stopwatch.GetTimestamp() - start < target)
            {
                // spin
            }
        }

        [Test]
        public void DeltaSince_ReportsOnlyTheCallsMadeInsideTheWindow()
        {
            using (PfeProfiler.Region("delta.repeat", "epoch 1")) { Spin(0.5); }
            using (PfeProfiler.Region("delta.repeat", "epoch 1")) { Spin(0.5); }

            List<PfeProfiler.RegionSnapshot> before = PfeProfiler.SnapshotTotals();

            using (PfeProfiler.Region("delta.repeat", "epoch 2")) { Spin(0.5); }

            List<PfeProfiler.RegionSnapshot> window = PfeProfiler.DeltaSince(before);

            Assert.AreEqual(1, window.Count, "only the region that ran in the window should appear");
            Assert.AreEqual("delta.repeat", window[0].Id);
            Assert.AreEqual(1, window[0].Calls, "the two calls before the snapshot belong to the other epoch");
            Assert.That(window[0].SelfMs, Is.GreaterThan(0.0));
        }

        [Test]
        public void DeltaSince_DropsARegionThatWentSilentInsteadOfReportingZero()
        {
            using (PfeProfiler.Region("delta.entry", "phase 21 only")) { Spin(0.5); }

            List<PfeProfiler.RegionSnapshot> before = PfeProfiler.SnapshotTotals();

            // Nothing runs in the window. A zero-cost row would rank as "cheap"; absent is the truth —
            // the same distinction the physics layer makes between an unbound unit and a skipped one.
            using (PfeProfiler.Region("delta.steady", "every tick")) { Spin(0.5); }

            List<PfeProfiler.RegionSnapshot> window = PfeProfiler.DeltaSince(before);

            Assert.AreEqual(1, window.Count);
            Assert.AreEqual("delta.steady", window[0].Id);
        }

        [Test]
        public void DeltaSince_RanksBySelfTimeNotTotal()
        {
            // A wrapper whose total is dominated by its child must rank below the child.
            using (PfeProfiler.Region("delta.wrapper", "wraps the child"))
            {
                using (PfeProfiler.Region("delta.child", "the real work")) { Spin(2.0); }
            }
            using (PfeProfiler.Region("delta.sibling", "half the work")) { Spin(1.0); }

            List<PfeProfiler.RegionSnapshot> window = PfeProfiler.DeltaSince(null);

            Assert.AreEqual(3, window.Count);
            Assert.AreEqual("delta.child", window[0].Id, "the leaf that owns the time must rank first");
            Assert.AreEqual("delta.sibling", window[1].Id);
            Assert.AreEqual("delta.wrapper", window[2].Id, "a wrapper has almost no self time");
            Assert.That(window[2].SelfMs, Is.LessThan(window[0].SelfMs * 0.5));
        }

        [Test]
        public void DeltaSince_OnAnEmptyWindow_ReturnsNothing()
        {
            List<PfeProfiler.RegionSnapshot> before = PfeProfiler.SnapshotTotals();

            List<PfeProfiler.RegionSnapshot> window = PfeProfiler.DeltaSince(before);

            Assert.AreEqual(0, window.Count, "an empty window is not a list of zero-cost rows");
        }

        [Test]
        public void DeltaSince_NeverReportsNegativeTime()
        {
            // Clock skew on a nested span can make a difference marginally negative. A region that
            // "saved" time is a report bug, not a result.
            using (PfeProfiler.Region("delta.skew", "one call")) { Spin(0.2); }
            List<PfeProfiler.RegionSnapshot> before = PfeProfiler.SnapshotTotals();
            using (PfeProfiler.Region("delta.skew", "one call")) { Spin(0.2); }

            List<PfeProfiler.RegionSnapshot> window = PfeProfiler.DeltaSince(before);

            foreach (PfeProfiler.RegionSnapshot r in window)
            {
                Assert.That(r.TotalMs, Is.GreaterThanOrEqualTo(0.0), r.Id + " total must not be negative");
                Assert.That(r.SelfMs, Is.GreaterThanOrEqualTo(0.0), r.Id + " self must not be negative");
            }
        }

        [Test]
        public void SnapshotTotals_IsACopyAndNotAffectedByLaterCalls()
        {
            using (PfeProfiler.Region("delta.copy", "first")) { Spin(0.2); }
            List<PfeProfiler.RegionSnapshot> snapshot = PfeProfiler.SnapshotTotals();

            using (PfeProfiler.Region("delta.copy", "second")) { Spin(0.2); }

            Assert.AreEqual(1, snapshot[0].Calls, "the snapshot must not track the live region");
            Assert.IsTrue(PfeProfiler.TryGetRegionTotals("delta.copy", out int liveCalls, out _, out _));
            Assert.AreEqual(2, liveCalls);
        }
    }
}
