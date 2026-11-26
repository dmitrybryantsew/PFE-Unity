using System;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Map.Rendering
{
    /// <summary>
    /// Pins the <b>room height</b> the particle view mirrors against — the one number that decides
    /// where every particle in the room is drawn.
    ///
    /// <para><b>The bug this exists to make unrepeatable.</b> <c>ParticleState.Y</c> is AS3's downward
    /// axis; the port's room-local Y is upward with row 0 at the floor, so the renderer mirrors about
    /// the room's height (<c>WorldCoordinates.As3YToUnityLocalY</c>). The height was taken once, at
    /// <c>AttachTo</c>, and <c>EnsureParticleRenderer</c> then returned early for ever. But the
    /// renderer is created by <c>MapBridge</c>'s constructor — <c>ConfigureVisualServices</c> →
    /// <c>SetParticleWorld</c> — <b>before any <see cref="PFE.Systems.Map.RoomInstance"/> exists</b>,
    /// and <c>ClearVisuals</c> deliberately keeps it alive across rooms. So the mirror was frozen at
    /// <c>WorldConstants.ROOM_HEIGHT</c> (25) for the whole session.</para>
    ///
    /// <para><b>Why nobody saw it for so long, and why a big room made it obvious.</b> The offset is
    /// <c>2 × (room.height − 25) × 0.4</c> units: zero in the authored 48x25 campaign, 2.8 units in
    /// RandomRooms' default 32-tile canvas, and <b>30 units — three quarters of the room — at
    /// 200x100</b>. Reported as "explosion far away from impact point" in large random rooms, with the
    /// wall correctly destroyed at the aim point: damage is tile data, the blast's flash is a particle,
    /// and only the particle path carries the mirror.</para>
    ///
    /// <para><b>Why a source lint.</b> The defect is wiring, not arithmetic: the mirror formula is
    /// exercised offline already, and what no fixture can see is <i>which room's height is passed</i>
    /// and <i>whether it is passed again when the room changes</i>. <c>RoomVisualController</c> is a
    /// scene <c>MonoBehaviour</c>, so arranging it needs a <c>GameObject</c>, which throws
    /// <c>SecurityException: ECall methods must be packaged into a system module</c> in this project's
    /// offline harness — a test whose arrange cannot run proves nothing.</para>
    ///
    /// <para><b>Guards that can fail.</b> The predicate below is a function, so it is asserted against
    /// the real source (must pass) <i>and</i> against the exact body this bug shipped with (must fail).
    /// The positive control on <c>AttachTo</c> keeps the destination name honest: if the field is
    /// renamed, the lint fails loudly instead of checking a dead name.</para>
    /// </summary>
    [TestFixture]
    public sealed class ParticleRoomHeightWiringLintTests
    {
        private const string VisualPath = "Systems/Map/Rendering/RoomVisualController.cs";
        private const string RendererPath = "Systems/Particles/Rendering/ParticleRenderer.cs";

        private const string EnsureSignature = "private void EnsureParticleRenderer()";
        private const string AttachCall = "particleRenderer.AttachTo(transform, roomHeightTiles);";
        private const string HeightCacheField = "private int particleRendererRoomHeightTiles = -1;";
        private const string HeightGuard = "if (roomHeightTiles == particleRendererRoomHeightTiles) return;";

        /// <summary>
        /// The predicate the whole fixture rests on: a body that re-reads the height and re-attaches
        /// when it changes. Kept as a function so the mutation control can run it on the bug's own
        /// shape — a presence check that cannot fail is not a guard.
        /// </summary>
        private static bool ReattachesOnHeightChange(string body)
        {
            // The regression, verbatim: "already created" meant "already correct".
            if (body.Contains("if (particleRenderer != null) return;")) return false;

            return body.Contains(AttachCall)
                   && body.Contains(HeightGuard)
                   && body.Contains("roomInstance.height");
        }

        [Test]
        public void EnsureParticleRenderer_ReattachesWhenTheRoomsHeightChanges()
        {
            string visual = SourceLint.ReadStripped(VisualPath);
            string renderer = SourceLint.ReadStripped(RendererPath);

            // ── Positive control on the destination. ──────────────────────────────────────────────
            string attach = SourceLint.MethodBody(renderer, "public void AttachTo(Transform roomRoot, int roomHeightTiles)");
            Assert.That(attach, Does.Contain("_roomHeightTiles = roomHeightTiles > 0 ? roomHeightTiles : WorldConstants.ROOM_HEIGHT;"),
                "ParticleRenderer.AttachTo no longer stores the room height, so the mirror has no input " +
                "and every assertion here would be checking a name that does nothing.");

            Assert.That(visual, Does.Contain(HeightCacheField),
                "RoomVisualController no longer caches the height it attached the particle view with, " +
                "so nothing can tell whether a re-attach is needed.");

            string body = SourceLint.MethodBody(visual, EnsureSignature);

            Assert.That(ReattachesOnHeightChange(body), Is.True,
                "EnsureParticleRenderer creates the particle view once and then skips the attach. The " +
                "renderer is built by MapBridge's constructor, before any room exists, and ClearVisuals " +
                "keeps it across rooms — so the AS3->port Y mirror is frozen at the 25-tile default and " +
                "every particle in a taller room is drawn 2 x (height - 25) x 0.4 units off (30 units " +
                "at 200x100). Re-read roomInstance.height and re-attach when it changes.");
        }

        [Test]
        public void TheBugThisGuardExistsFor_IsRejected()
        {
            // The body as it shipped: a single early return after creation, and the height read only
            // on the creation path. Same call, same variable names — so a lint that merely looked for
            // "AttachTo" and "roomInstance.height" would pass on it. This is the control that proves
            // the assertion above is not vacuous.
            const string shipped =
                "{\n" +
                "    if (particleWorld == null || particleCatalog == null) return;\n" +
                "    if (particleRenderer != null) return;\n" +
                "    var rendererObject = new GameObject(\"__ParticleRenderer\");\n" +
                "    particleRenderer = rendererObject.AddComponent<ParticleRenderer>();\n" +
                "    int roomHeightTiles = roomInstance != null ? roomInstance.height : WorldConstants.ROOM_HEIGHT;\n" +
                "    particleRenderer.AttachTo(transform, roomHeightTiles);\n" +
                "}\n";

            Assert.That(ReattachesOnHeightChange(shipped), Is.False,
                "the predicate accepts the shipped body, so it would not have caught this bug");

            // And the fixed body is accepted, so the predicate is not simply "always false".
            const string fixedBody =
                "{\n" +
                "    if (particleWorld == null || particleCatalog == null) return;\n" +
                "    int roomHeightTiles = roomInstance != null ? roomInstance.height : WorldConstants.ROOM_HEIGHT;\n" +
                "    if (roomHeightTiles == particleRendererRoomHeightTiles) return;\n" +
                "    particleRenderer.AttachTo(transform, roomHeightTiles);\n" +
                "    particleRendererRoomHeightTiles = roomHeightTiles;\n" +
                "}\n";

            Assert.That(ReattachesOnHeightChange(fixedBody), Is.True,
                "the predicate rejects the fixed body, so it would fail on correct code");
        }

        /// <summary>
        /// The room build has to sync the height too, not leave it to the next <c>UpdateVisuals</c>:
        /// a room whose population emits (a scripted unlock's <c>shine()</c>, a spawn puff) would be
        /// drawn with the previous room's mirror on the frame it is built.
        /// </summary>
        [Test]
        public void Initialize_SyncsTheParticleViewAfterTheRoomIsAssigned()
        {
            string visual = SourceLint.ReadStripped(VisualPath);

            string init = SourceLint.MethodBody(visual, "public void Initialize(RoomInstance room)");

            int assigned = init.IndexOf("roomInstance = room;", StringComparison.Ordinal);
            int sync = init.IndexOf("EnsureParticleRenderer();", StringComparison.Ordinal);

            Assert.That(assigned, Is.GreaterThanOrEqualTo(0),
                "RoomVisualController.Initialize no longer assigns roomInstance, so this link is " +
                "checking a dead name — re-point it.");
            Assert.That(sync, Is.GreaterThanOrEqualTo(0),
                "Initialize no longer syncs the particle view, so the first room built after a land " +
                "transition draws its effects with the previous room's height mirror.");
            Assert.That(sync, Is.GreaterThan(assigned),
                "Initialize syncs the particle view before roomInstance is assigned, so it re-attaches " +
                "with the previous room's height — the same bug, one call earlier.");
        }
    }
}
