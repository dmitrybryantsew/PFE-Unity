using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.EditMode.Entities.Player
{
    /// <summary>
    /// Pins the dev-console <c>god</c> / F2 "Full Invulnerability" cheat where it lives.
    ///
    /// <para><b>Why a source lint and not a behavioural test.</b> <c>PlayerController</c> is a
    /// <c>MonoBehaviour</c>: instantiating one offline throws at the first Unity ECall, so the
    /// fixture wall cannot construct the object the cheat acts on. What can silently regress is the
    /// <i>wiring</i> — an early return dropped from one damage entry point, a death path left open,
    /// the console verb falling back to the old <c>SetHealth(float.MaxValue)</c> heal, or the F2 tab
    /// forgetting to call the setter. Each test below pins one of those seams.</para>
    ///
    /// <para><b>What "full invulnerability" means here.</b> The cheat bit folds into
    /// <c>PlayerController.IsInvulnerable</c>, so every existing reader of that flag (enemy target
    /// selection, pet targeting, knockback, the radiation ticker) sees it for free; and the damage
    /// and death entry points refuse the hit outright:
    /// <list type="bullet">
    ///   <item><description><c>TakeDamage</c> / <c>ApplyDamage</c> — the raw and resolved paths.</description></item>
    ///   <item><description><c>IDamageContextSink.OnDamageContext</c> — refuses the hit before
    ///     <c>DamageSystem</c> wears armour, rolls crit, applies on-hit effects, sprays blood or
    ///     throws knockback.</description></item>
    ///   <item><description><c>ReportEffectDamage</c> — effect ticks, drowning and radiation
    ///     elemental damage, including the no-<c>DamageSystem</c> fallback.</description></item>
    ///   <item><description><c>OnDeath</c>, <c>OnCharacterDeath</c>, <c>KillFromRadiation</c> — the
    ///     death funnels, including a direct HP write from outside the pipeline.</description></item>
    /// </list></para>
    /// </summary>
    [TestFixture]
    public sealed class GodModeCheatWiringLintTests
    {
        private const string PlayerControllerPath = "Entities/Player/PlayerController.cs";
        private const string ConsoleCommandsPath = "Core/Scripting/DevConsoleCommands.cs";
        private const string ConsoleServicePath = "Core/Scripting/DeveloperConsoleService.cs";
        private const string OverlayPath = "Core/Scripting/PlayerDebugEditorOverlay.cs";
        private const string RadiationTickerPath = "Entities/Player/PlayerRadiationTicker.cs";

        private static string Player() => SourceLint.ReadStripped(PlayerControllerPath);

        // ── The flag ──────────────────────────────────────────────────────────

        [Test]
        public void IsInvulnerable_IncludesTheCheatFlag()
        {
            string source = Player();

            Assert.That(source, Does.Contain("private bool _cheatInvulnerable;"),
                "PlayerController no longer declares the cheat's backing bit.");
            Assert.That(source,
                Does.Contain("public override bool IsInvulnerable => _cheatInvulnerable || base.IsInvulnerable;"),
                "IsInvulnerable must OR the cheat bit into the base answer — enemy targeting, knockback " +
                "and the radiation ticker all read that property.");
        }

        [Test]
        public void SetCheatInvulnerable_WritesTheFlag_AndStandsUpADownedBody()
        {
            string body = SourceLint.MethodBody(Player(), "public void SetCheatInvulnerable(bool active)");

            Assert.That(body, Does.Contain("_cheatInvulnerable = active;"),
                "SetCheatInvulnerable must write the flag.");
            Assert.That(body, Does.Contain("_coopPhase = CoopDownedPhase.Alive;"),
                "Turning the cheat on while downed must stand the body back up — the bleedout timer " +
                "is not a damage path and would otherwise still resolve the death.");
            Assert.That(body, Does.Contain("_bleedoutTicksLeft = 0;"),
                "The bleedout countdown must be cancelled with the revive.");
        }

        // ── The damage entry points ───────────────────────────────────────────

        [Test]
        public void TakeDamage_RefusesTheHitBeforeAnyStateIsWritten()
        {
            string body = SourceLint.MethodBody(Player(), "public override void TakeDamage(float damage)");

            int guard = body.IndexOf("if (IsInvulnerable) return;", System.StringComparison.Ordinal);
            int baseCall = body.IndexOf("base.TakeDamage(damage);", System.StringComparison.Ordinal);
            int organ = body.IndexOf("_characterStats.ApplyOrganDamage(", System.StringComparison.Ordinal);
            int debt = body.IndexOf("CreditDebt(", System.StringComparison.Ordinal);

            Assert.That(guard, Is.GreaterThanOrEqualTo(0),
                "TakeDamage must return early for an invulnerable player (AS3 Unit.damage():3519).");
            Assert.That(guard, Is.LessThan(baseCall), "The guard must precede base.TakeDamage.");
            Assert.That(guard, Is.LessThan(organ), "The guard must precede organ damage.");
            Assert.That(guard, Is.LessThan(debt), "The guard must precede Debt credit.");
        }

        [Test]
        public void ApplyDamage_RefusesTheHitBeforeAnyStateIsWritten()
        {
            string body = SourceLint.MethodBody(Player(),
                "public override bool ApplyDamage(in DamageOutcome outcome)");

            int guard = body.IndexOf("if (IsInvulnerable) return false;", System.StringComparison.Ordinal);
            int baseCall = body.IndexOf("base.ApplyDamage(outcome);", System.StringComparison.Ordinal);
            int organ = body.IndexOf("_characterStats.ApplyOrganDamage(", System.StringComparison.Ordinal);

            Assert.That(guard, Is.GreaterThanOrEqualTo(0),
                "ApplyDamage must return false for an invulnerable player — the resolved path every " +
                "weapon hit takes.");
            Assert.That(guard, Is.LessThan(baseCall), "The guard must precede base.ApplyDamage.");
            Assert.That(guard, Is.LessThan(organ), "The guard must precede organ damage.");
        }

        [Test]
        public void OnDamageContext_RefusesTheWholeHitWhenInvulnerable()
        {
            string body = SourceLint.MethodBody(Player(),
                "bool IDamageContextSink.OnDamageContext(in DamageContext context)");

            Assert.That(body, Does.Contain("if (!_cheatInvulnerable && PsyEffectRules.IsPsyHit(context.DopEffect))"),
                "The cheat must refuse the psy effect too; the scripted invulnerability keeps AS3's " +
                "psy-before-super.damage order.");
            Assert.That(body, Does.Contain("if (IsInvulnerable) return true;"),
                "Refusing through the context sink is what stops armour wear, crit, on-hit status " +
                "effects, blood, the floating number and knockback in one place.");
            Assert.That(body.IndexOf("if (IsInvulnerable) return true;", System.StringComparison.Ordinal),
                Is.LessThan(body.IndexOf("_lastHitFromBoss = IsBossAttacker(context.OwnerId);",
                    System.StringComparison.Ordinal)),
                "A refused hit must not arm the Debt's one-shot boss flag.");
        }

        [Test]
        public void ReportEffectDamage_Override_GatesOnInvulnerable()
        {
            string body = SourceLint.MethodBody(Player(),
                "protected override void ReportEffectDamage(float damage, PFE.Data.Definitions.DamageType type)");

            int guard = body.IndexOf("if (IsInvulnerable) return;", System.StringComparison.Ordinal);
            int call = body.IndexOf("base.ReportEffectDamage(damage, type);", System.StringComparison.Ordinal);

            Assert.That(guard, Is.GreaterThanOrEqualTo(0),
                "Effect payloads (bleed/poison/burn, drowning, radiation elemental) must be refused " +
                "before they reach DamageSystem or its raw-HP fallback.");
            Assert.That(guard, Is.LessThan(call), "The guard must precede the base call.");
        }

        // ── The death funnels ─────────────────────────────────────────────────

        [Test]
        public void DeathPaths_AreClosedByTheCheat()
        {
            string source = Player();

            string onDeath = SourceLint.MethodBody(source, "protected override void OnDeath()");
            Assert.That(onDeath, Does.Contain("if (_cheatInvulnerable)"),
                "OnDeath must have a cheat safety net for a direct HP write from outside the pipeline.");
            Assert.That(onDeath.IndexOf("if (_cheatInvulnerable)", System.StringComparison.Ordinal),
                Is.LessThan(onDeath.IndexOf("ResolveDeath();", System.StringComparison.Ordinal)),
                "The safety net must return before ResolveDeath announces the run's end.");
            Assert.That(onDeath, Does.Contain("stats.CurrentHp.Value = 1f;"),
                "The safety net must leave the body alive so RaiseDeath releases its once-only latch.");

            string onCharacterDeath = SourceLint.MethodBody(source, "private void OnCharacterDeath()");
            Assert.That(onCharacterDeath, Does.Contain("if (_cheatInvulnerable) return;"),
                "An organ hitting zero must not kill a cheat-invulnerable player.");

            string killRadiation = SourceLint.MethodBody(source, "public void KillFromRadiation()");
            Assert.That(killRadiation, Does.Contain("if (IsInvulnerable) return;"),
                "KillFromRadiation must refuse an invulnerable player directly, not only via the ticker.");
            Assert.That(killRadiation.IndexOf("if (IsInvulnerable) return;", System.StringComparison.Ordinal),
                Is.LessThan(killRadiation.IndexOf("CurrentHp.Value = 0f;", System.StringComparison.Ordinal)),
                "The radiation-death guard must precede the HP zeroing.");
        }

        // ── The console verb and the F2 tab ───────────────────────────────────

        [Test]
        public void Console_God_DrivesFullInvulnerability_NotTheOldHeal()
        {
            string commands = SourceLint.ReadStripped(ConsoleCommandsPath);
            string godSet = SourceLint.MethodBody(commands, "public string God(bool enabled)");
            string godToggle = SourceLint.MethodBody(commands, "public string God()");

            Assert.That(godSet, Does.Contain("player.SetCheatInvulnerable(enabled);"),
                "The console's god setter must drive PlayerController.SetCheatInvulnerable.");
            Assert.That(godToggle, Does.Contain("God(!player.IsCheatInvulnerable)"),
                "Bare `god` must toggle the cheat bit.");

            // `case "god":` is a string literal, so the string-stripping reader would blank it and the
            // needle could never match. Read with comments stripped but literals kept: the verb name is
            // the data here, while a comment naming `god` still cannot satisfy the assertion.
            string service = ReadKeepStrings(ConsoleServicePath);
            string shortcuts = SourceLint.MethodBody(service,
                "private bool TryRunDebugShortcut(string trimmed, out string result)");

            int godCase = shortcuts.IndexOf("case \"god\":", System.StringComparison.Ordinal);
            int godCall = shortcuts.IndexOf("_playerCommands.God(", System.StringComparison.Ordinal);

            Assert.That(godCase, Is.GreaterThanOrEqualTo(0), "The `god` verb must stay registered.");
            Assert.That(godCall, Is.GreaterThan(godCase),
                "The `god` arm must call God(...), not SetHealth.");
            Assert.That(shortcuts, Does.Not.Contain("_playerCommands.SetHealth(float.MaxValue)"),
                "The old `god` arm was a heal clamped to the HP ceiling, not invulnerability.");
        }

        /// <summary>
        /// Reads a source file with comments blanked but string/char literals kept — the instrument for
        /// lints that must read a literal such as <c>case "god":</c>. Mirrors
        /// <see cref="SourceLint.ReadStripped"/>'s missing-file guard and stripper positive control.
        /// </summary>
        private static string ReadKeepStrings(string relativePath)
        {
            string fullPath = System.IO.Path.Combine(
                SourceLint.ProjectRoot(),
                "Assets",
                "_PFE",
                relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));

            Assert.IsTrue(System.IO.File.Exists(fullPath), "Lint target missing: " + fullPath);

            string kept = SourceLint.StripCommentsKeepStrings(System.IO.File.ReadAllText(fullPath));

            Assert.That(kept, Does.Not.Contain("///"),
                "The comment stripper did not strip — a comment naming `god` could then satisfy the lint.");
            return kept;
        }

        [Test]
        public void CheatsTab_DrawsTheGodToggle()
        {
            string overlay = SourceLint.ReadStripped(OverlayPath);
            string tab = SourceLint.MethodBody(overlay, "private void DrawCheatsTab(PlayerController player)");
            string card = SourceLint.MethodBody(overlay, "private void DrawGodCheat(PlayerController player)");

            Assert.That(tab, Does.Contain("DrawGodCheat(player);"),
                "The F2 Cheats tab must draw the full-invulnerability card.");
            Assert.That(tab.IndexOf("DrawGodCheat(player);", System.StringComparison.Ordinal),
                Is.LessThan(tab.IndexOf("DrawAlicornCheat(player, stats);", System.StringComparison.Ordinal)),
                "The god card is drawn before the Alicorn card so it is visible without scrolling past it.");
            Assert.That(card, Does.Contain("player.SetCheatInvulnerable(!on)"),
                "The F2 toggle must write the same bit the console verb does.");
        }

        [Test]
        public void RadiationTicker_FeedsTheGodModeArm()
        {
            string ticker = SourceLint.ReadStripped(RadiationTickerPath);

            Assert.That(ticker, Does.Contain("godMode: _controller != null && _controller.IsCheatInvulnerable"),
                "The radiation ticker must feed the cheat into RadiationMath's godMode guard as well as " +
                "the invulnerable guard.");
        }
    }
}
