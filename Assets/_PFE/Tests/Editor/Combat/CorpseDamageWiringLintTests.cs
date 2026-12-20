using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Combat
{
    /// <summary>
    /// Pins the <b>wiring</b> of the corpse fix — the one-word predicate each damage source gates on.
    ///
    /// <para><b>Why a source lint and not a behavioural test.</b> The bug lived in five call sites, and
    /// every one of them needs a <c>GameObject</c>, a collider and a physics step to exercise:
    /// <c>Projectile.HandleImpact</c> needs a round in flight, <c>Detonate</c> needs an overlap query,
    /// <c>StepMotor</c> needs a motor-driven unit. Outside the editor those throw before reaching an
    /// assertion, so a behavioural guard would be red for reasons unrelated to the fix — and the
    /// regression being guarded is textual: <c>IsAlive</c> where the oracle says <c>sost == 4</c>.
    /// <see cref="SourceLint"/> strips comments and strings first, so a comment that <i>names</i> the
    /// call cannot satisfy a presence check, and cannot break an absence check.</para>
    ///
    /// <para><b>Every assertion is paired.</b> A presence check alone passes on a body extracted from
    /// the wrong place; an absence check alone passes on an empty string. So each lint asserts the
    /// needle it wants <i>and</i> a known-present token proving the extracted region is the right one.
    /// <see cref="MethodBody_ScopesToTheNamedMethod"/> is the control for the extractor itself.</para>
    /// </summary>
    [TestFixture]
    public class CorpseDamageWiringLintTests
    {
        private const string ProjectilePath = "Entities/Weapons/Projectile.cs";
        private const string DamageSystemPath = "Systems/Combat/DamageSystem.cs";

        private static string Projectile() => SourceLint.ReadStripped(ProjectilePath);

        // ── The control: the extractor must scope, or every lint below is vacuous ──

        [Test]
        public void MethodBody_ScopesToTheNamedMethod()
        {
            string projectile = Projectile();

            string homing = SourceLint.MethodBody(projectile, "private void ApplyHoming(float dt, Vector2 selfPosition)");

            Assert.That(homing, Does.Contain("Physics2D.OverlapCircle("), "the extractor must find ApplyHoming");
            Assert.That(homing, Does.Not.Contain("ApplyDirectDamage"),
                "if MethodBody returned the whole file, every scoped assertion in this fixture would " +
                "pass or fail for the wrong reason. ApplyDirectDamage is called from HandleImpact and " +
                "nowhere near ApplyHoming, so finding it here means the scoping is broken.");
        }

        // ── Projectile: the site where both symptoms were born ──────────────────

        [Test]
        public void HandleImpact_GatesOnCanBeHit_NotIsAlive()
        {
            string body = SourceLint.MethodBody(Projectile(), "private bool HandleImpact(Collider2D other, Vector3 impactPos)");

            Assert.That(body, Does.Contain("ApplyDirectDamage"),
                "positive control: this has to be HandleImpact's real body");
            Assert.That(body, Does.Contain("damageable.CanBeHit"),
                "a corpse must reach the damage block — sost == 3 passes the oracle's sost == 4 filter");

            // The exact regression. Gating the block on IsAlive skipped the damage AND the whole
            // `_penetration` block below it, which is why one bug produced both "infinite bullets"
            // and "piercing does not work on corpses".
            Assert.That(body, Does.Not.Contain("damageable.IsAlive"),
                "HandleImpact must not gate on IsAlive: that is the bug, and it silently takes the " +
                "penetration block with it.");
        }

        [Test]
        public void Detonate_GatesOnCanBeHit_NotIsAlive()
        {
            string detonate = SourceLint.MethodBody(Projectile(), "private void Detonate(Vector3 centre)");
            Assert.That(detonate, Does.Contain("RunExplosionPulse("),
                "Detonate delegates each pulse's blast loop to RunExplosionPulse.");

            string body = SourceLint.MethodBody(Projectile(), "private void RunExplosionPulse(Vector3 centre, int pulseIndex)");

            Assert.That(body, Does.Contain("OverlapCircleAll"), "positive control for the blast loop");
            Assert.That(body, Does.Contain("damageable.CanBeHit"),
                "AS3's blast loop tests sost == 4 too (Bullet.as:756, :809)");
            Assert.That(body, Does.Not.Contain("damageable.IsAlive"));
        }

        [Test]
        public void Homing_StillIgnoresCorpses()
        {
            // The deliberate divergence from a blanket find-and-replace: a weapon must not lock onto
            // a body. If someone "fixes" every IsAlive in the file, homing rounds start steering into
            // corpses, which is worse than the bug being fixed.
            string homing = SourceLint.MethodBody(Projectile(), "private void ApplyHoming(float dt, Vector2 selfPosition)");

            Assert.That(homing, Does.Contain("dmg.IsAlive"),
                "target acquisition is a different question from targetability: a corpse is shootable " +
                "but must not be tracked.");
        }

        // ── DamageSystem: the authority every projectile and blast reports through ──

        [Test]
        public void DamageSystem_GatesBothReportAndApplyOnCanBeHit()
        {
            string source = SourceLint.ReadStripped(DamageSystemPath);

            string report = SourceLint.MethodBody(source, "public DamageVerdict Report(in PendingDamage hit)");
            Assert.That(report, Does.Contain("!target.CanBeHit"));
            Assert.That(report, Does.Not.Contain("!target.IsAlive"),
                "the report-time gate is the one that used to drop every corpse hit before it was " +
                "even rolled against");

            string apply = SourceLint.MethodBody(source, "private DamageVerdict Apply(in PendingDamage hit, IRngService rng)");
            Assert.That(apply, Does.Contain("!target.CanBeHit"));
            Assert.That(apply, Does.Not.Contain("!target.IsAlive"),
                "the drain-time gate: a target killed by an earlier hit in the same drain is a body, " +
                "not a removal");
        }

        [Test]
        public void DamageSystem_StillWithholdsNumbersFromCorpses()
        {
            // The counterpart, and the reason a blanket replacement would be wrong: AS3 only shows a
            // floating number while `sost == 1 || sost == 2` (Unit.as:3683), so the number feed must
            // keep reading IsAlive even though the damage gate no longer does.
            string source = SourceLint.ReadStripped(DamageSystemPath);

            Assert.That(source, Does.Contain("showsDamageNumber = target.IsAlive"),
                "a body takes damage but must not print a damage number");
        }

        // ── The other three damage sources ──────────────────────────────────────

        [Test]
        public void MeleeContact_GatesOnCanBeHit()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped("Entities/Weapons/MeleeHitVolume.cs"),
                "private void OnTriggerEnter2D(Collider2D other)");

            Assert.That(body, Does.Contain("damageable.CanBeHit"),
                "AS3's contact attack reaches udarUnit (Unit.as:4125), which has no sost test at all");
        }

        [Test]
        public void ThrownObjectBlast_GatesOnCanBeHit()
        {
            // The loop is in RunPulse, not Detonate: Detonate is the entry point and delegates the
            // damage to RunPulse(0) (and to further pulses for a sustained blast). Targeting Detonate
            // would extract a body that never contained the loop and assert against nothing.
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped("Entities/Weapons/ThrownObject.cs"),
                "private void RunPulse(int pulseIndex)");

            Assert.That(body, Does.Contain("OverlapCircleAll"), "positive control for the blast loop");
            Assert.That(body, Does.Contain("damageable.CanBeHit"),
                "a grenade blast damages a body, like every other blast");
        }

        [Test]
        public void MineBlast_GatesOnCanBeHit_ButArmingDoesNot()
        {
            string source = SourceLint.ReadStripped("Entities/Weapons/MineObject.cs");

            Assert.That(source, Does.Contain("damageable.CanBeHit"),
                "the blast loop must damage a corpse");

            // The control that the replacement was targeted, not blanket: a mine must not ARM on a
            // corpse, and that check is a different question from the blast's.
            Assert.That(source, Does.Contain("!unit.IsAlive"),
                "a dead unit must not trigger a mine — arming reads IsAlive deliberately");
        }

        // ── The predicate itself ────────────────────────────────────────────────

        [Test]
        public void CanBeHit_IsADisjunction_NotIsAlive()
        {
            string source = SourceLint.ReadStripped("Entities/Units/UnitController.cs");

            Assert.That(source, Does.Contain("CanBeHit => IsAlive || IsCorpse"),
                "CanBeHit must answer for both sost == 1 and sost == 3. If it collapses back to " +
                "IsAlive, every damage source silently skips corpses again and nothing else goes red.");
            Assert.That(source, Does.Contain("IsInWorld => IsAlive || IsCorpse"),
                "IsInWorld is the sost < 4 question and must agree");
        }

        [Test]
        public void IDamageable_DeclaresCanBeHit()
        {
            string source = SourceLint.ReadStripped("Sim/Combat/Interfaces/IDamageable.cs");

            // Stripped, so the interface's long remarks naming the member cannot satisfy this.
            Assert.That(source, Does.Contain("bool CanBeHit"),
                "the member has to be on the interface, or a caller resolving IDamageable cannot ask " +
                "the question and falls back to IsAlive by omission");
        }

        // ── The dual-driver trap ────────────────────────────────────────────────

        [Test]
        public void DissolveIsTickedByBothUnitDrivers()
        {
            // A motor-driven unit never reaches UnitController.StepUnit — TilePhysicsController.
            // StepMotor owns its step. A dissolve ticked from only one of them freezes for every
            // spawned enemy in the shipped configuration (unitMotor: 1), and nothing goes red.
            //
            // Both drivers now run the same pre-move sequence, so the assertion moved with the call:
            // the sequence must tick the corpse, and BOTH drivers must run the sequence. Pinning
            // TickCorpse on StepUnit alone would now pass against a StepUnit that had lost every pass.
            string unit = SourceLint.ReadStripped("Entities/Units/UnitController.cs");

            string shared = SourceLint.MethodBody(unit,
                "internal void RunPreMoveLifecyclePasses(bool isGrounded, Vector2 velocityPixelsPerFrame)");

            Assert.That(shared, Does.Contain("TickEffects"), "positive control: this is the shared body");
            Assert.That(shared, Does.Contain("TickCorpse"),
                "the shared sequence must tick the dissolve, or no unit's body ever finishes");

            foreach (var (driver, body) in new[]
                     {
                         ("UnitController.StepUnit",
                             SourceLint.MethodBody(unit, "protected virtual void StepUnit()")),
                         ("TilePhysicsController.StepMotor",
                             SourceLint.MethodBody(
                                 SourceLint.ReadStripped("Systems/Physics/TilePhysicsController.cs"),
                                 "private void StepMotor()")),
                     })
            {
                Assert.That(body, Does.Contain("RunPreMoveLifecyclePasses("),
                    driver + " no longer runs the shared pre-move sequence. Motor-driven units are the " +
                    "shipped default, so a driver that skips it leaves their bodies dissolving forever " +
                    "— and the other half of the units with it.");
            }
        }

        // ── The dissolve itself (AS3 `serv/Desintegr.as`) ──────────────────────────────────────

        [Test]
        public void TickCorpse_DrivesTheEffectAndNotJustACountdown()
        {
            // The regression this guards: `TickCorpse` used to advance a counter and fade the renderer's
            // alpha, so a body "dissolved" by standing still for 40 frames and then blinking out — the
            // reported "they just simply disappear". The oracle's step is three effects read off one
            // frame number (`Desintegr.as:112-135`).
            //
            // Thread J Phase 4 moved that body into CorpseDissolvePass, so this lint now pins the
            // composition: TickCorpse must DRIVE the pass (a countdown-only body fails the dispatch
            // pin), and the pass must still carry all three effects — which CorpseDissolvePassTests
            // and CorpseDissolvePassWiringLintTests guard separately.
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped("Entities/Units/UnitController.cs"),
                "public void TickCorpse()");

            Assert.That(body, Does.Contain("CorpseDissolvePass.Tick"),
                "positive control: this is TickCorpse's body, and it must drive the dissolve pass");

            string pass = SourceLint.ReadStripped("Sim/Units/CorpseDissolvePass.cs");

            Assert.That(pass, Does.Contain("ApplyDissolveFrame"),
                "the tint, the erosion and the glow have to be pushed every frame, or the body just " +
                "waits 40 frames and vanishes");

            Assert.That(pass, Does.Contain("EmitsParticles"),
                "the particle gate is the oracle's (Desintegr.as:119-128), not a fixed interval");

            Assert.That(pass, Does.Contain("ExterminateCorpse"),
                "the removal has to ride the same frame count, or the body outlives its effect");
        }

        [Test]
        public void ExterminateCorpse_KeepsTheBurstAndTheDissolveApart()
        {
            // Two different removals: `expl(); exterminate()` on the non-burning arms, and a bare
            // `exterminate()` when the burn has already played. Collapsing them either sprays blood out
            // of a body that just crumbled or removes a rat silently.
            string source = SourceLint.ReadStripped("Entities/Units/UnitController.cs");

            Assert.That(source, Does.Contain("private void ExterminateCorpse(bool bloodBurst)"),
                "the flag is the whole distinction; a no-argument overload would let a caller pick the " +
                "wrong arm by accident");

            Assert.That(source, Does.Contain("ExterminateCorpse(bloodBurst: true)"),
                "the non-burning arms must burst");

            // Thread J Phase 4: the dissolve's bare removal moved into CorpseDissolvePass with the
            // rest of the dissolve body; the invariant is unchanged — the bare call must exist
            // somewhere the dissolve path reaches, and only the non-burning arms burst.
            string pass = SourceLint.ReadStripped("Sim/Units/CorpseDissolvePass.cs");
            Assert.That(pass, Does.Contain("ExterminateCorpse(bloodBurst: false)"),
                "and the completed dissolve must not — its particles were the effect");
        }

        [Test]
        public void EverySpawnedUnitIsHandedItsRenderer()
        {
            // The bug this pins: `SetVisualRenderer` sat inside the `npc` branch, so an enemy's
            // `_visualRenderer` was null for its whole life. `SetVisible` still worked (it reaches the
            // animator by search) but every renderer-driven effect — the dissolve's fade, and now its
            // material — wrote to nothing, and the failure was silent.
            //
            // The positive control used to be `ApplySprite(renderer` — the sprite application moved
            // into UnitView.Configure with the thread-J pooled-view split — so the control is the
            // definition resolution that opens Spawn. The invariant this lint exists for is
            // unchanged: the renderer HANDOVER is still here in Spawn, still before the npc branch.
            string spawn = SourceLint.MethodBody(
                SourceLint.ReadStripped("Systems/Map/Rendering/RoomUnitSpawner.cs"),
                "GameObject Spawn(UnitInstance unit)");

            Assert.That(spawn, Does.Contain("TryGetUnit(unit.unitId"),
                "positive control: this is Spawn's body");

            int handover = spawn.IndexOf("controller.SetVisualRenderer(renderer)");
            int npcBranch = spawn.IndexOf("controller is UnitNPCController");

            Assert.That(handover, Is.GreaterThanOrEqualTo(0),
                "the renderer has to reach the controller at all");
            Assert.That(npcBranch, Is.GreaterThanOrEqualTo(0),
                "control: the npc branch is still there, so the index comparison below is meaningful");
            Assert.That(handover, Is.LessThan(npcBranch),
                "the handover must be unconditional — before the npc branch, not inside it. Inside, " +
                "every enemy in the game has a null renderer and no effect that draws on one works.");
        }

        [Test]
        public void EnterCorpse_AsksTheDamageTypeBeforeTheCorpseArm()
        {
            // AS3's arm order (`Unit.as:4317-4367`): `noDestr`, then `param1 > 0`, then the two `trup`
            // arms, then `expl(); exterminate()`. So the damage-type burn outranks the corpse — a rat
            // (`trup='0'`) killed by fire burns away instead of bursting, and a body killed by plasma
            // never becomes a corpse at all. Putting this arm anywhere lower silently disables it for
            // every unit that leaves a body, which is almost all of them.
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped("Entities/Units/UnitController.cs"),
                "private void EnterCorpse()");

            Assert.That(body, Does.Contain("TipForDamageType"),
                "positive control: this is EnterCorpse's body and it consults the damage-type table");

            int damageArm = body.IndexOf("TipForDamageType");
            int corpseArm = body.IndexOf("leavesCorpse");

            Assert.That(corpseArm, Is.GreaterThanOrEqualTo(0),
                "control: the `trup='0'` arm is still in this method");
            Assert.That(damageArm, Is.LessThan(corpseArm),
                "the damage-type arm has to come FIRST — AS3 tests `param1 > 0` before `trup`");

            Assert.That(body, Does.Contain("BeginDissolve(damageTip)"),
                "a decided tip must reach the one dissolve entry point, not a copy of it");
        }

        [Test]
        public void ApplyDamage_RecordsTheKillingTypeBeforeTheDeathRuns()
        {
            // The type is only useful if it is written down before `RaiseDeath()` can read it. The
            // ordering is the whole content of this lint: assigning it after the death branch would be
            // a silent no-op that still compiles and still looks right in a diff.
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped("Entities/Units/UnitController.cs"),
                "public virtual bool ApplyDamage(in DamageOutcome outcome)");

            int record = body.IndexOf("CorpseData.LastDamageType = outcome.DamageType");
            int apply = body.IndexOf("_unitStats.ApplyDamage(outcome)");
            int raise = body.IndexOf("RaiseDeath");

            Assert.That(record, Is.GreaterThanOrEqualTo(0),
                "the outcome carries the type; ApplyDamage is the only place it can be kept");
            Assert.That(apply, Is.GreaterThanOrEqualTo(0), "control: this is the apply path");
            Assert.That(raise, Is.GreaterThanOrEqualTo(0), "control: the death trigger is in this body");

            Assert.That(record, Is.LessThan(apply),
                "recorded before the pool is spent, as AS3 reads `param2` at the same line it subtracts");
            Assert.That(record, Is.LessThan(raise),
                "and before the death branch table asks which preset the killing blow wanted");
        }

        [Test]
        public void BeginDissolve_IsTheOnlyPlaceADissolveStarts()
        {
            // Two arms now choose a tip — blood (`BeginCorpseDestroy`) and damage type (`EnterCorpse`).
            // They must converge on ONE setup, or the second one grows its own copy of the material
            // swap, the glow radius and the sound, and the two drift.
            string source = SourceLint.ReadStripped("Entities/Units/UnitController.cs");

            Assert.That(source, Does.Contain("private void BeginDissolve(DesintegrTip tip)"),
                "the shared entry point exists");

            Assert.That(source, Does.Contain("BeginDissolve(tip)"),
                "the blood arm calls it");
            Assert.That(source, Does.Contain("BeginDissolve(damageTip)"),
                "the damage-type arm calls it");

            int transitions = CountOccurrences(source, "CorpseData.State = CorpseState.Dissolving");
            Assert.AreEqual(1, transitions,
                "exactly one assignment puts a body into the dissolving state — a second one is a " +
                "duplicated setup path, and `CorpseState.Dissolving` is what makes the dissolve tick");
        }

        [Test]
        public void ApplyCorpseDamage_TakesDamageType_AndAsksTheTableBeforeTheBloodArm()
        {
            // AS3's `Unit.damage()` has no `sost` guard (Unit.as:3713-3745): every hit on a corpse
            // re-enters `die()` with the hit's own `param2`, so the disintegration table runs again on a
            // body and its `param1 > 0` arm still outranks the overkill blood arm. Without this a body
            // could only ever dissolve from accumulated overkill, never from the weapon shooting it.
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped("Entities/Units/UnitController.cs"),
                "private void ApplyCorpseDamage(float damage, DamageType damageType = DamageType.PhysicalBullet)");

            int damage = body.IndexOf("_unitStats.Damage(damage)", System.StringComparison.Ordinal);
            int guard = body.IndexOf("CorpseData.State == CorpseState.Dissolving", System.StringComparison.Ordinal);
            int table = body.IndexOf("TipForDamageType", System.StringComparison.Ordinal);
            int blood = body.IndexOf("BeginCorpseDestroy()", System.StringComparison.Ordinal);
            int dissolve = body.IndexOf("BeginDissolve(damageTip)", System.StringComparison.Ordinal);

            Assert.That(damage, Is.GreaterThanOrEqualTo(0),
                "positive control: this is the corpse damage body and the hit must bank overkill first");
            Assert.That(guard, Is.GreaterThanOrEqualTo(0),
                "the non-resetting guard must exist: an already dissolving body keeps its preset and countdown");
            Assert.That(table, Is.GreaterThanOrEqualTo(0),
                "a corpse hit has to consult the damage-type table, like the killing blow does");
            Assert.That(blood, Is.GreaterThanOrEqualTo(0),
                "control: this is the corpse body's overkill destroy arm");

            Assert.That(damage, Is.LessThan(guard),
                "the hit banks overkill before the already-dissolving early return");
            Assert.That(guard, Is.LessThan(table),
                "a dissolving body returns before the damage-type table can pick a new preset");
            Assert.That(table, Is.LessThan(blood),
                "the damage-type arm outranks the overkill destroy, as `param1 > 0` outranks `hp <= -maxhp*2`");
            Assert.That(dissolve, Is.GreaterThan(table),
                "the decided tip must go through the one dissolve entry point");
        }

        [Test]
        public void EnterCorpse_DrawsTheDisintegrationRollOnlyForLaser()
        {
            // `TipForDamageType` reads `rnd01` only for `DamageType.Laser`. Drawing `Random.value` for
            // every death consumes from the shared stream for no consumer.
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped("Entities/Units/UnitController.cs"),
                "private void EnterCorpse()");

            Assert.That(body,
                Does.Contain("CorpseData.LastDamageType == DamageType.Laser ? Random.value : 0f"),
                "the roll must be conditional on Laser so a non-laser death consumes no random value");
        }

        private static int CountOccurrences(string haystack, string needle)
        {
            int count = 0;
            int at = haystack.IndexOf(needle, System.StringComparison.Ordinal);
            while (at >= 0)
            {
                count++;
                at = haystack.IndexOf(needle, at + needle.Length, System.StringComparison.Ordinal);
            }

            return count;
        }
    }
}
