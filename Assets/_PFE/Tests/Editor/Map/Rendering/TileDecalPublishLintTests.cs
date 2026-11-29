using System;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Map.Rendering
{
    /// <summary>
    /// Pins the one link between a room's tile damage and its picture: <c>RoomInstance.Decals</c> must
    /// name the <c>TileDecalLayer</c> of the room that is <b>currently drawn</b>.
    ///
    /// <para><b>The bug this exists to make unrepeatable.</b> There is a single
    /// <c>RoomVisualController</c> for the whole session (<c>RoomTransitionManager</c> holds one
    /// serialized field and calls <c>Initialize</c> on it per room), and
    /// <c>ClearVisuals</c> deliberately keeps the decal layer object alive across rooms. So the layer is
    /// created once — for the boot room — and every later room reuses it. The publish
    /// (<c>roomInstance.Decals = tileDecalLayer</c>) sat <i>after</i> an early return on
    /// "layer already exists", so it ran exactly once per session. Every room after the first had
    /// <c>Decals == null</c>, and <c>TileDamageApplicator</c> reads null as the oracle's
    /// <c>if(this.active)</c> guard — walls took damage and broke normally, and <b>no hit left any
    /// mark</b>: no bullet hole, no punch mark, no plasma burn, no death scar.</para>
    ///
    /// <para><b>Why a source lint rather than a fixture.</b> The defect is wiring, not arithmetic: every
    /// rule table in <c>TileDecalRules</c> is already pinned offline, and the per-layer stamping is
    /// pinned by <c>TileDecalLayerTests</c>. What no fixture can see is <i>which room object receives
    /// the layer</i>, because arranging a real <c>RoomVisualController</c> needs a <c>GameObject</c> —
    /// an ECall that throws <c>SecurityException</c> in this project's offline harness, so the test could
    /// never run where it matters.</para>
    ///
    /// <para><b>Guards that can fail.</b> The predicate below runs against the real source (must pass)
    /// <i>and</i> against the body this bug shipped with (must fail), so it is not a presence check that
    /// a comment could satisfy.</para>
    /// </summary>
    [TestFixture]
    public sealed class TileDecalPublishLintTests
    {
        private const string VisualPath = "Systems/Map/Rendering/RoomVisualController.cs";

        private const string EnsureSignature = "private void EnsureDecalLayer()";
        private const string ClearSignature = "public void ClearVisuals()";

        private const string Publish = "roomInstance.Decals = tileDecalLayer;";
        private const string Release = "roomInstance.Decals = null;";

        /// <summary>
        /// The property the whole fixture rests on: <c>EnsureDecalLayer</c> reaches the publish on
        /// <b>every</b> entry, i.e. it has no path that returns before it.
        ///
        /// <para>An early <c>return</c> is not forbidden in general — it is forbidden <i>before the
        /// publish</i>, which in this method is the last statement. Testing "the body has no return at
        /// all" is the honest form of that: the method is four guards and one assignment, and any return
        /// added to it is a new way to skip the publish.</para>
        /// </summary>
        private static bool PublishesOnEveryEntry(string body)
        {
            if (!body.Contains(Publish)) return false;

            // A return before the publish is exactly the regression.
            int publish = body.IndexOf(Publish, StringComparison.Ordinal);
            int earlyReturn = body.IndexOf("return;", StringComparison.Ordinal);
            if (earlyReturn >= 0 && earlyReturn < publish) return false;

            return true;
        }

        [Test]
        public void EnsureDecalLayer_PublishesTheLayerToTheRoomBeingBuilt()
        {
            string visual = SourceLint.ReadStripped(VisualPath);
            string body = SourceLint.MethodBody(visual, EnsureSignature);

            Assert.That(PublishesOnEveryEntry(body), Is.True,
                "RoomVisualController.EnsureDecalLayer no longer publishes the layer on every entry. " +
                "Only the boot room would get RoomInstance.Decals set, and every room reached by a " +
                "door or a land transition would silently draw no decal at all — while still taking " +
                "tile damage, which is what makes the defect read as 'decals are broken' rather than " +
                "'this room is broken'.");
        }

        /// <summary>
        /// The predicate must reject the shape this bug shipped with, or the assertion above is
        /// vacuous. Verbatim from the commit that introduced the publish.
        /// </summary>
        [Test]
        public void PublishesOnEveryEntry_RejectsTheShippedBug()
        {
            const string buggyBody =
                "{\n" +
                "    if (tileDecalLayer != null)\n" +
                "    {\n" +
                "        tileDecalLayer.transform.localPosition = Vector3.zero;\n" +
                "        return;\n" +
                "    }\n" +
                "\n" +
                "    Transform existing = transform.Find(DecalLayerName);\n" +
                "    if (existing != null)\n" +
                "    {\n" +
                "        tileDecalLayer = existing.GetComponent<TileDecalLayer>();\n" +
                "    }\n" +
                "\n" +
                "    if (tileDecalLayer == null)\n" +
                "    {\n" +
                "        var layerObject = new GameObject(DecalLayerName);\n" +
                "        layerObject.transform.SetParent(transform, false);\n" +
                "        tileDecalLayer = layerObject.AddComponent<TileDecalLayer>();\n" +
                "    }\n" +
                "\n" +
                "    tileDecalLayer.transform.localPosition = Vector3.zero;\n" +
                "    tileDecalLayer.transform.localRotation = Quaternion.identity;\n" +
                "    tileDecalLayer.transform.localScale = Vector3.one;\n" +
                "\n" +
                "    if (roomInstance != null) roomInstance.Decals = tileDecalLayer;\n" +
                "}\n";

            Assert.That(PublishesOnEveryEntry(buggyBody), Is.False,
                "the predicate accepts the shipped body, so it would pass on the bug");
        }

        /// <summary>
        /// The layer is reused by the next room, so the room leaving the screen must stop claiming it.
        /// Without this a hit that lands in the old room (a sim room still ticking, a mirrored peer's
        /// enemy shooting a wall) stamps its mark into the new room's picture.
        /// </summary>
        [Test]
        public void ClearVisuals_ReleasesTheLayerBeforeTheNextRoomTakesIt()
        {
            string visual = SourceLint.ReadStripped(VisualPath);
            string body = SourceLint.MethodBody(visual, ClearSignature);

            Assert.That(body, Does.Contain("tileDecalLayer?.Clear();"),
                "ClearVisuals no longer clears the decal layer, so the previous room's marks survive " +
                "into the next room — the oracle wipes them with `frontBmp.fillRect` on every redraw.");

            Assert.That(body, Does.Contain(Release),
                "ClearVisuals no longer releases RoomInstance.Decals. The layer object is reused by the " +
                "next room, so the old room would keep stamping into a picture it no longer owns.");
        }
    }

    /// <summary>
    /// Pins <b>when</b> a hit's mark is stamped: before the outcome is discarded, not after.
    ///
    /// <para><b>The bug this exists to make unrepeatable.</b> <c>TileHitRules</c> answers five
    /// outcomes and sets <c>DrawDecal</c> on three of them — <c>Damaged</c>, <c>Refused</c> (a wall
    /// whose <c>thre</c> or <c>indestruct</c> turned the hit away) and <c>VisualOnly</c> (a
    /// <c>desoff</c> room above 500 hp). <c>TileDamageApplicator.ApplyHit</c> returned on
    /// <c>Refused</c> and <c>VisualOnly</c> <i>before</i> consulting that flag, so the two branches
    /// that draw AS3's "blocked" mark drew nothing. Those are the common case: a concrete wall's
    /// <c>thre</c> is 100 and metal's is 1200, so most weapons land in <c>Refused</c> — the round
    /// stops on the wall, the impact sound plays, and the wall stays pristine.</para>
    ///
    /// <para><b>Why a source lint.</b> The rule table is already pinned offline, and the defect is
    /// ordering inside a method whose two other inputs (<c>RoomInstance</c>, <c>TileDecalLayer</c>)
    /// are a data class and a <c>MonoBehaviour</c> — the second cannot be constructed in this
    /// project's offline harness, so no fixture can observe whether a stamp happened.</para>
    /// </summary>
    [TestFixture]
    public sealed class TileDecalStampOrderLintTests
    {
        private const string ApplicatorPath = "Systems/Map/Rendering/TileDamageApplicator.cs";
        private const string ApplySignature = "public static bool ApplyHit(";

        private const string StampCall = "StampDecal(tile, room, decals, decision";
        private const string OutcomeGate = "TileHitOutcome.Ignored";

        /// <summary>
        /// True when the stamp happens before the branch that returns on a non-damaging outcome.
        /// </summary>
        private static bool StampsBeforeDiscardingTheOutcome(string body)
        {
            int stamp = body.IndexOf(StampCall, StringComparison.Ordinal);
            if (stamp < 0) return false;

            int gate = body.IndexOf(OutcomeGate, StringComparison.Ordinal);
            if (gate < 0) return false;

            return stamp < gate;
        }

        [Test]
        public void ApplyHit_StampsTheMarkBeforeItDiscardsARefusedOrVisualOnlyHit()
        {
            string applicator = SourceLint.ReadStripped(ApplicatorPath);
            string body = SourceLint.MethodBody(applicator, ApplySignature);

            Assert.That(StampsBeforeDiscardingTheOutcome(body), Is.True,
                "TileDamageApplicator.ApplyHit discards the outcome before it stamps the mark, so " +
                "`Refused` (thre/indestruct) and `VisualOnly` (desoff) hits leave no decal even though " +
                "TileHitRules sets DrawDecal for both — AS3 stamps a blocked mark at Location.as:2517 " +
                "and :2569. A weapon that cannot breach a wall then leaves the wall spotless, which is " +
                "reported as 'there are no decals'.");
        }

        /// <summary>
        /// The predicate must reject the shape this bug shipped with.
        /// </summary>
        [Test]
        public void StampsBeforeDiscardingTheOutcome_RejectsTheShippedBug()
        {
            const string buggyBody =
                "{\n" +
                "    if (decision.Outcome == TileHitOutcome.Ignored ||\n" +
                "        decision.Outcome == TileHitOutcome.Refused ||\n" +
                "        decision.Outcome == TileHitOutcome.VisualOnly)\n" +
                "    {\n" +
                "        return false;\n" +
                "    }\n" +
                "\n" +
                "    if (decision.DrawDecal)\n" +
                "    {\n" +
                "        StampDecal(tile, room, decals, decision, impactPointWorldUnits);\n" +
                "    }\n" +
                "\n" +
                "    if (!decision.ShouldDie) return true;\n" +
                "}\n";

            Assert.That(StampsBeforeDiscardingTheOutcome(buggyBody), Is.False,
                "the predicate accepts the shipped body, so it would pass on the bug");
        }
    }
}
