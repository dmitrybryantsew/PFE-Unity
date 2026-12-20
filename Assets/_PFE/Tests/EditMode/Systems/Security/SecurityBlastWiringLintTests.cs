using System.IO;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.EditMode.Systems.Security
{
    /// <summary>
    /// Pins the <b>routing</b> of the security trap blast — the arm a mined safe takes when a defusal
    /// goes wrong.
    ///
    /// <para><b>Why a lint and not a behavioural test.</b> <c>DetonateTrap</c> needs a live
    /// <c>RoomVisualController</c> to turn a room pixel into a world position, and <c>Physics2D</c> to
    /// find the bodies — neither exists offline. What the fixture can see is the one fact that a
    /// missing call destroys and no formula test catches: <i>which</i> damage path the blast takes.</para>
    ///
    /// <para><b>The defect this exists for.</b> The blast called <c>IDamageable.TakeDamage</c>, which
    /// is documented as bypassing armour and every modifier. <c>Interact.explosion()</c>
    /// (<c>:1413-1428</c>) builds <c>new Bullet(...).iExpl(damage, destroy, explRadius)</c> instead, and
    /// <c>explRun</c> damages bodies through <c>unit.damage()</c> with the bullet's own tip —
    /// <c>D_EXPL</c>. So a mined safe ignored the victim's explosive vulnerability and its plate: a
    /// <c>vulner[8] = 0</c> robot took full damage from a blast the oracle says cannot hurt it.</para>
    /// </summary>
    [TestFixture]
    public sealed class SecurityBlastWiringLintTests
    {
        private const string RuntimePath = "Systems/Security/SecurityRuntime.cs";
        private const string DetonateSignature = "private static void DetonateTrap(";

        /// <summary>
        /// The blast body, comment- and string-free.
        ///
        /// <para><b><see cref="SourceLint.ReadStripped"/> is load-bearing here.</b> The method carries a
        /// comment that names <c>ExplosionTileDamage.Apply</c> while explaining why the port must
        /// <i>not</i> call it, and another that quotes <c>TakeDamage</c>. A reader that kept comments
        /// would satisfy both the negative and the ordering assertion below out of prose.</para>
        /// </summary>
        private static string BlastBody()
        {
            string fullPath = Path.Combine(
                SourceLint.ProjectRoot(), "Assets", "_PFE",
                RuntimePath.Replace('/', Path.DirectorySeparatorChar));

            Assert.IsTrue(File.Exists(fullPath), "Lint target missing: " + fullPath);

            string source = SourceLint.ReadStripped(fullPath);
            Assert.That(source, Does.Not.Contain("///"), "the comment stripper did not strip");

            string body = SourceLint.MethodBody(source, DetonateSignature);
            Assert.IsNotEmpty(body,
                "DetonateTrap's body could not be located — the signature changed, so this fixture " +
                "must be updated rather than left to pass on an empty string.");
            return body;
        }

        private static int IndexOf(string source, string needle)
        {
            int at = source.IndexOf(needle, System.StringComparison.Ordinal);
            Assert.IsTrue(at >= 0, $"expected to find `{needle}` in the blast, and did not");
            return at;
        }

        /// <summary>
        /// The bodies arm must build an explosive context and report through the resolver — the
        /// <c>iExpl</c> shape — rather than calling <c>TakeDamage</c> directly.
        /// </summary>
        [Test]
        public void TheBlast_ReportsThroughTheResolverWithAnExplosiveContext()
        {
            string body = BlastBody();

            Assert.That(body, Does.Contain("DamageContext.Blast("),
                "`iExpl` builds the bullet from an explosion context, not a contact one");
            Assert.That(body, Does.Contain("DamageType.Explosive"),
                "`Interact.explosion` damages with the bullet's tip, `D_EXPL`");
            Assert.That(body, Does.Contain("PendingDamage.Explosion("),
                "the blast is an explosion hit, so the resolver must see `IsExplosion`");
            Assert.That(body, Does.Contain("DamageSystem.Report("),
                "the resolver owns the maths; a direct write bypasses armour and vulnerability");
        }

        /// <summary>
        /// <c>TakeDamage</c> survives only as the no-resolver fallback, which means it must appear
        /// <b>after</b> the report. Ordering is the assertion: presence alone would pass with the old
        /// unconditional call left in place next to a dead report.
        /// </summary>
        [Test]
        public void TakeDamage_IsOnlyTheHeadlessFallback()
        {
            string body = BlastBody();

            Assert.Less(IndexOf(body, "DamageSystem.Report("), IndexOf(body, "TakeDamage("),
                "the raw write must sit in the else arm, never on the primary path");
        }

        /// <summary>
        /// <c>iExpl</c> sets <c>otbros = 10</c> and leaves <c>explTip</c> at 1 (a blast shape), so the
        /// trap blast must carry both onto the pending hit — without them the resolver skips the
        /// radial throw (<c>ApplyBlastKnockback</c>) for every victim.
        /// </summary>
        [Test]
        public void TheBlast_CarriesTheIExplThrow()
        {
            string body = BlastBody();

            Assert.That(body, Does.Contain("blastKnockback: SecurityRules.TrapBlastOtbros"),
                "`Bullet.iExpl()` sets `otbros = 10` (Bullet.as:697)");
            Assert.That(body, Does.Contain("isBlastShape: true"),
                "`iExpl` leaves `explTip` at 1 — the blast shape, not gas");
        }

        /// <summary>
        /// A mined safe must not destroy tiles: <c>explDestroy</c> is gated on <c>destroy &gt; 0</c>,
        /// <c>Interact.destroy</c> defaults to 0 (<c>:64</c>), and the only assignment is
        /// <c>@destroy</c> inside <c>if(this.expl &gt; 0)</c> — an attribute the mine path never
        /// requires. A tile sweep here would let a defusal accident tunnel through a vault.
        /// </summary>
        [Test]
        public void TheBlast_DoesNotSweepTiles()
        {
            string body = BlastBody();

            Assert.That(body, Does.Not.Contain("ExplosionTileDamage"),
                "a mined safe blows up inside the wall without opening it, in the oracle too");
        }

        /// <summary>
        /// One hit per <b>target</b>, not per collider. AS3's <c>explBlast</c> walks <c>loc.units</c>
        /// (one entry per unit) while <c>OverlapCircleAll</c> returns one entry per <i>collider</i>, so
        /// a body with a separate hurtbox would be damaged twice.
        /// </summary>
        [Test]
        public void TheBlast_HitsEachTargetOnce()
        {
            string body = BlastBody();

            Assert.Less(IndexOf(body, "ContainsReference("), IndexOf(body, "struck.Add("),
                "the membership test must gate the add, or the dedupe is decoration");
        }
    }
}
