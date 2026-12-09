using System;
using System.IO;
using NUnit.Framework;
using PFE.Entities.Enemies.Archetypes;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Entities.Enemies
{
    /// <summary>
    /// The slime's contact rider — <c>UnitSlime.as:250-260</c>, the only part of the family whose
    /// arithmetic is pure enough to execute here.
    ///
    /// <para><b>The bug this pins.</b> The port had no rider at all: a slime's touch dealt damage and
    /// nothing else, so the acid slime never left <c>chemburn</c> on the player and the cryoslime never
    /// froze anyone. The two arms are <b>not</b> symmetric — <c>addEffect("chemburn", dam / 5)</c>
    /// carries a magnitude and <c>addEffect("freezing")</c> carries none — and a "tidy" refactor that
    /// passed <c>dam / 5</c> to both would be wrong in a way no other fixture would notice.</para>
    /// </summary>
    [TestFixture]
    public sealed class SlimeRulesTests
    {
        // The three variants, as `UnitSlime.as:37-51` composes them after the mine digit is stripped.
        private const int Acid = 0;
        private const int Cryo = 1;
        private const int Pink = 2;

        /// <summary><c>:252-255</c> — <c>if(tr == 0) _loc1_.addEffect("chemburn", dam / 5)</c>.</summary>
        [Test]
        public void TheAcidSlime_AddsChemburn_CarryingAFifthOfItsContactDamage()
        {
            bool has = SlimeRules.TryGetContactEffect(Acid, 40f, out string id, out float value);

            Assert.IsTrue(has, "tr 0 must add a rider — the acid slime is the one the whole arm exists for.");
            Assert.AreEqual("chemburn", id, "tr 0's effect id is the oracle's literal.");
            Assert.AreEqual(8f, value, 1e-4f,
                "`dam / 5` with a contact damage of 40 is 8. A divisor applied to the HIT's damage " +
                "instead of the unit's would still read 8 here — the call site passes " +
                "`MeleeDamage`, which this fixture cannot see; SlimeBrainLintTests pins that.");
        }

        /// <summary>
        /// <c>:256-259</c> — <c>if(tr == 1) _loc1_.addEffect("freezing")</c>, <b>no second argument</b>.
        /// </summary>
        [Test]
        public void TheCryoSlime_AddsFreezing_WithNoMagnitude()
        {
            bool has = SlimeRules.TryGetContactEffect(Cryo, 40f, out string id, out float value);

            Assert.IsTrue(has, "tr 1 must add a rider — the cryoslime's freeze is its whole identity.");
            Assert.AreEqual("freezing", id);
            Assert.AreEqual(0f, value,
                "AS3 passes no magnitude to `freezing`, so the effect receives its default 0. Handing " +
                "it `dam / 5` would make the freeze scale with contact damage — a number the oracle " +
                "never computes. Pinned as a value, not as `value != 40`: the interesting claim is " +
                "that the two arms differ, and only an exact 0 catches a shared-divisor refactor.");
        }

        /// <summary><c>:252-259</c> has no <c>tr == 2</c> arm — the pink slime's contact is bare.</summary>
        [Test]
        public void ThePinkSlime_HasNoRider()
        {
            Assert.IsFalse(SlimeRules.TryGetContactEffect(Pink, 40f, out string id, out float value),
                "The oracle's chain is two `if`s with no third, so tr 2 adds nothing. A rider here " +
                "would be invented behaviour on the variant that authors `tipdam='19'` — the pink " +
                "slime is a damage-type joke, not a status one.");

            Assert.IsNull(id, "A refused rider must not name an id, or a caller that ignores the " +
                              "return value would add an effect the oracle does not.");
            Assert.AreEqual(0f, value);
        }

        /// <summary>
        /// <c>:32-36</c> — <c>if(tr &gt;= 10) { isMine = true; tr -= 10; }</c>. The tens digit is the
        /// bit, which is why <c>tr = 12</c> is a <b>pink mine</b> and not a fourth variant.
        /// </summary>
        [Test]
        public void TheMineBit_IsTheTensDigit()
        {
            Assert.AreEqual(10, SlimeRules.MineBit,
                "`UnitVariantResolver` compares `ParseTr(selector) >= SlimeRules.MineBit` against the " +
                "same `tr` it then composes the id from, so this number is the only thing separating " +
                "`RoomsCanter.as:554`'s `<obj id=\"slime\" tr=\"12\"/>` from a walking pink slime.");
        }

        /// <summary>
        /// The geometry of <c>putLoc</c>/<c>control</c>, pinned as the oracle's literals because every
        /// one of them is a magic number whose sign flips across the Y mirror.
        /// </summary>
        [Test]
        public void TheProbeAndCadenceLiterals_AreTheOracleValues()
        {
            // `:89` `getAbsTile(param2, param3 + 10)` — 10 px below the feet; `:93` `- 50` — 50 above.
            Assert.AreEqual(10f, SlimeRules.GroundProbeBelowPixels);
            Assert.AreEqual(50f, SlimeRules.CeilingProbeAbovePixels);

            // `:217` `setCel(null, X, Y + 100)` — the spit aims 100 px below the feet.
            Assert.AreEqual(100f, SlimeRules.SpitTargetBelowPixels);

            // `:15` `explDist = 80`, compared as `rasst2 < explDist * explDist`.
            Assert.AreEqual(80f, SlimeRules.MineTriggerPixels);

            // `:162` `explosion(dam * 0.8, tipDamage, 200, 20)`.
            Assert.AreEqual(200f, SlimeRules.MineBlastRadiusPixels);
            Assert.AreEqual(20, SlimeRules.MineBlastTilePower);
            Assert.AreEqual(0.8f, SlimeRules.MineBlastDamageScale);

            // `:9` `pluh = 100`; `:219` `Math.floor(Math.random() * 75 + 40)`.
            Assert.AreEqual(100, SlimeRules.FirstSpitDelayTicks);
            Assert.AreEqual(40, SlimeRules.SpitDelayBaseTicks);
            Assert.AreEqual(75, SlimeRules.SpitDelayRollRange);

            // `:242` the contact sweep's `aiN % 5`; `:209` the ceiling re-check's `aiN % 5`.
            Assert.AreEqual(5, SlimeRules.ContactSweepIntervalTicks);
            Assert.AreEqual(5, SlimeRules.CeilingRecheckIntervalTicks);
        }
    }

    /// <summary>
    /// The slime's <b>wiring</b> — the half that cannot be executed here, because every one of these
    /// behaviours needs a spawned unit, a room and a component graph, and this project's offline
    /// harness cannot construct a <c>GameObject</c> (<c>EnemyBrainTests</c> has never run outside the
    /// editor for that reason). See <see cref="SourceLint"/> for the reader and the stripper.
    ///
    /// <para><b>What went wrong, and why each assertion below is a specific defence.</b> The slime was
    /// routed through the generic Idle/Patrol/Alert/Chase machine, so:</para>
    /// <list type="bullet">
    /// <item><description>it <b>chased</b> — and <c>HandleLedgeAhead</c> is a <i>patrol</i> hook, so a
    /// chasing slime walked straight off its platform. The oracle's slime never calls
    /// <c>findCel()</c> and has no chase state at all.</description></item>
    /// <item><description>the ceiling form was <b>decided and then ignored</b> — nothing wrote AS3's
    /// <c>fixed</c> flag, so gravity took the body to the floor and it spat acid from ground
    /// level.</description></item>
    /// <item><description>its acid was <b>not a projectile</b> — the old arm dealt instant damage at the
    /// player's position, so nothing landed on the floor.</description></item>
    /// <item><description>its contact <b>inflicted nothing</b> — no <c>chemburn</c>, no
    /// <c>freezing</c>.</description></item>
    /// <item><description>a mine (<c>tr &gt;= 10</c>) was a <b>walking slime</b> — the bit is not in the
    /// composed id.</description></item>
    /// </list>
    /// </summary>
    [TestFixture]
    public sealed class SlimeBrainLintTests
    {
        private const string BrainPath = "Entities/Enemies/Archetypes/Beast/BeastBrain.cs";
        private const string ControllerPath = "Entities/Enemies/Archetypes/Beast/BeastController.cs";
        private const string ResolverPath = "Systems/Map/UnitVariantResolver.cs";
        private const string ImporterPath = "Editor/Importers/UnitDataImporter.cs";

        /// <summary>
        /// An expression-bodied member's text — from <paramref name="marker"/> through its terminating
        /// <c>;</c>.
        ///
        /// <para>Exists because <see cref="SourceLint.MethodBody"/> needs a <c>{</c> to brace-match, and
        /// <c>BeastController.IsFixed</c> is <c>=&gt; Pinned || base.IsFixed</c>. Without this the lint
        /// would run from the signature to the next <c>{</c> — some other method's body — and then
        /// assert against the wrong text, which is worse than not asserting at all: it would pass on a
        /// file whose <c>IsFixed</c> had been deleted.</para>
        /// </summary>
        private static string ExpressionMember(string source, string marker)
        {
            int at = source.IndexOf(marker + " =>", StringComparison.Ordinal);
            Assert.That(at, Is.GreaterThanOrEqualTo(0),
                "Lint target member not found: `" + marker + " =>`. A rename must update this fixture " +
                "rather than quietly drop the member from coverage.");

            int end = source.IndexOf(';', at);
            Assert.That(end, Is.GreaterThan(at), "No `;` terminating `" + marker + " =>`");

            return source.Substring(at, end - at + 1);
        }

        // ── 1. No perception, therefore no chase ────────────────────────────────────────────────────

        /// <summary>
        /// <c>UpdateSenses</c> must return for a slime <b>before</b> the base call.
        ///
        /// <para>Pinned as an <b>order</b>, not as a containment: the method body names
        /// <c>base.UpdateSenses</c> whether the guard precedes it or follows it, and a guard placed
        /// after the call is exactly the bug — the slime would acquire a target and then be forbidden
        /// from acting on it, which reads as "the slime ignores me" rather than "the slime cannot
        /// see".</para>
        /// </summary>
        [Test]
        public void ASlime_NeverRunsTheSenses_SoItCanNeverAcquireATarget()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(BrainPath), "protected override void UpdateSenses(int tickIndex)");

            int guard = body.IndexOf("BeastKind.Slime", StringComparison.Ordinal);
            int call = body.IndexOf("base.UpdateSenses", StringComparison.Ordinal);

            Assert.That(guard, Is.GreaterThanOrEqualTo(0),
                "The slime guard is gone from UpdateSenses. `UnitSlime.control()` never calls " +
                "`findCel()` (`UnitSlime.as:168-266` has no `cel` read at all), so a slime that runs " +
                "the sensors acquires a target the oracle can never give it.");

            Assert.That(call, Is.GreaterThan(guard),
                "`base.UpdateSenses` must come AFTER the slime guard, or the guard is dead code.");

            string guarded = body.Substring(guard, call - guard);
            Assert.That(guarded, Does.Contain("return"),
                "The slime arm must return, not merely test the kind.");
        }

        /// <summary>
        /// A slime that somehow reaches <c>CombatChase</c> is sent back to <c>Patrol</c> <b>before</b>
        /// the chase body runs.
        ///
        /// <para><b>This is the ledge fall, made unrepeatable.</b> The chase calls
        /// <c>MoveHorizontal</c> with no edge probe — <c>EnemyBrain.HandleLedgeAhead</c> is gated
        /// <c>if (_currentState != EnemyAIState.Patrol) return;</c> — so any path that puts a slime in
        /// the chase walks it off the platform. The assertion is an ordering against
        /// <c>MoveHorizontal</c>, not a containment, because the method body contains both either
        /// way.</para>
        /// </summary>
        [Test]
        public void ASlime_ThatReachesTheChase_IsSentBackBeforeItMoves()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(BrainPath), "protected override void TickCombatChase(int tickIndex)");

            int guard = body.IndexOf("BeastKind.Slime", StringComparison.Ordinal);
            int move = body.IndexOf("MoveHorizontal", StringComparison.Ordinal);

            Assert.That(guard, Is.GreaterThanOrEqualTo(0),
                "The slime guard is gone from TickCombatChase. A slime has no chase state " +
                "(`UnitSlime` never calls `findCel`), so this is the one guard that stops the " +
                "original bug from returning through a future edit.");
            Assert.That(move, Is.GreaterThan(guard),
                "The guard must precede the first `MoveHorizontal` in the chase body.");

            string guarded = body.Substring(guard, move - guard);
            Assert.That(guarded, Does.Contain("EnemyAIState.Patrol"),
                "The slime arm must hand the unit back to Patrol, not merely return — a bare `return` " +
                "leaves it in CombatChase and the next tick runs the same body again.");

            Assert.That(guarded, Does.Not.Contain("_chaseSpeed"),
                "Nothing in the slime arm may drive the body: `_chaseSpeed` on this arm is the " +
                "original ledge fall with a guard in front of it.");
        }

        /// <summary>
        /// <c>TickPatrol</c> delegates to <c>TickSlime</c>, and the base patrol body — with its
        /// quarter-body probe and its 10 % crate hop — is unreachable for the family.
        /// </summary>
        [Test]
        public void ASlime_PatrolsThroughItsOwnTick_NotTheBaseBody()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(BrainPath), "protected override void TickPatrol(int tickIndex)");

            int guard = body.IndexOf("BeastKind.Slime", StringComparison.Ordinal);
            int slimeTick = body.IndexOf("TickSlime(", StringComparison.Ordinal);
            int baseMove = body.IndexOf("MoveHorizontal", StringComparison.Ordinal);

            Assert.That(guard, Is.GreaterThanOrEqualTo(0));
            Assert.That(slimeTick, Is.GreaterThan(guard),
                "The slime arm must call `TickSlime`, which is `UnitSlime.control()`.");
            Assert.That(baseMove, Is.GreaterThan(slimeTick),
                "The base patrol's own `MoveHorizontal` must come after the slime arm, i.e. the arm " +
                "must return first. Otherwise a slime gets two movement commands per tick: its own " +
                "and the zombie's.");
        }

        // ── 2. The edge reaction ────────────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>HandleLedgeAhead</c> for a slime uses the <b>chase</b> threshold (0.5) and no crate hop
        /// — <c>UnitSlime.as:180-192</c>, which is <c>shX1 &gt; 0.5</c> and nothing else.
        /// </summary>
        [Test]
        public void TheSlimeEdgeReaction_UsesTheHalfBodyThreshold_AndNeverHops()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(BrainPath), "protected override void HandleLedgeAhead(int tickIndex)");

            int guard = body.IndexOf("BeastKind.Slime", StringComparison.Ordinal);
            int baseCall = body.IndexOf("base.HandleLedgeAhead", StringComparison.Ordinal);

            Assert.That(guard, Is.GreaterThanOrEqualTo(0));

            // The base hook lives INSIDE the `if (_kind != BeastKind.Slime)` arm, which returns — so
            // "the slime arm must not take it" is an assertion about the early return, not about the
            // base call's offset relative to the guard. Both facts are pinned: the call is in the
            // negated arm, that arm returns, and there is exactly one call site.
            Assert.That(baseCall, Is.GreaterThan(guard),
                "`base.HandleLedgeAhead` must sit inside the `_kind != BeastKind.Slime` arm. Outside " +
                "it — before the guard, or after the early return — every slime gets the zombie's " +
                "quarter-body probe and its crate hop back.");

            int guardReturn = body.IndexOf("return", baseCall, StringComparison.Ordinal);
            Assert.That(guardReturn, Is.GreaterThan(baseCall),
                "The non-slime arm must return, or the slime logic below it runs for every kind.");

            Assert.That(body.IndexOf("base.HandleLedgeAhead", baseCall + 1, StringComparison.Ordinal),
                Is.LessThan(0),
                "Exactly one call site: a second one inside the slime arm would be the base hook " +
                "sneaking back in under a different branch.");

            string slimeArm = body.Substring(guardReturn);

            Assert.That(slimeArm, Does.Contain("UnitOverhangMath.ChaseEdgeThreshold"),
                "`UnitSlime.as:180` turns at `shX1 > 0.5`, which is the chase threshold. The patrol " +
                "threshold (0.25) would turn a slime at a quarter body — visibly early, and it is the " +
                "constant the zombie's hook uses.");

            Assert.That(slimeArm, Does.Not.Contain("PatrolEdgeThreshold"),
                "The slime must not fall back to the patrol threshold.");

            Assert.That(slimeArm, Does.Not.Contain("Jump"),
                "A slime never jumps: `UnitSlime.control()` has no `jump()` call and no " +
                "`getAbsTile(X + storona*80, Y+10)` probe. The base hook's crate hop is the " +
                "zombie's rule.");

            Assert.That(slimeArm, Does.Contain("WallLeft"),
                "`UnitSlime.as:188-192` also takes the wall's own `turnX` from the physics pass; the " +
                "slime arm has to read the motor's wall flags or a slime walks into a wall forever.");
        }

        // ── 3. The ceiling form actually pins the body ──────────────────────────────────────────────

        /// <summary>
        /// The ceiling decision must reach AS3's <c>fixed</c> flag, which is
        /// <c>UnitController.IsFixed</c>, which is what <c>TilePhysicsController</c> gates gravity and
        /// the position write on.
        ///
        /// <para><b>This is the "ceiling slimes fall" bug in one assertion.</b> The old brain computed
        /// <c>_isCeilingHanging</c> and used it only for aim gating, so the body fell on the first
        /// frame. Asserting that the flag is <i>computed</i> would have passed then; asserting that it
        /// is <i>pushed into the pin</i> would not have.</para>
        /// </summary>
        [Test]
        public void TheCeilingDecision_ReachesTheFixedFlag()
        {
            string brain = SourceLint.ReadStripped(BrainPath);

            string resolve = SourceLint.MethodBody(brain, "protected void ResolveSlimePlacement()");
            Assert.That(resolve, Does.Contain("SetPinned(_isCeilingHanging)"),
                "`putLoc`'s ceiling arm (`UnitSlime.as:93-97`) sets `fixed = true`. The pin has to be " +
                "written from the same expression that chose the state, or the two can disagree.");

            string pin = SourceLint.MethodBody(brain, "protected void SetPinned(bool pinned)");
            Assert.That(pin, Does.Contain(".Pinned"),
                "`SetPinned` must write the controller's flag; a local field alone is not read by " +
                "the tile integrator.");

            string isFixed = ExpressionMember(
                SourceLint.ReadStripped(ControllerPath), "public override bool IsFixed");
            Assert.That(isFixed, Does.Contain("Pinned"),
                "`BeastController.IsFixed` must OR the pin in — `TilePhysicsController` reads only " +
                "`Unit.IsFixed`.");
            Assert.That(isFixed, Does.Contain("base.IsFixed"),
                "…and must keep the definition's own `fix` attribute, which is what a placement on a " +
                "`fix='1'` node sets.");
        }

        /// <summary>
        /// The mine arm pins too — <c>putLoc</c> gives <c>aiState = 2</c> to a mine without touching
        /// <c>fixed</c>, but a mine that is not pinned falls to the floor and its
        /// <c>rasst2 &lt; explDist²</c> test then measures from the wrong place.
        /// </summary>
        [Test]
        public void TheMine_IsPinnedAsWell()
        {
            string resolve = SourceLint.MethodBody(
                SourceLint.ReadStripped(BrainPath), "protected void ResolveSlimePlacement()");

            int mineArm = resolve.IndexOf("_isMineSlime", StringComparison.Ordinal);
            Assert.That(mineArm, Is.GreaterThanOrEqualTo(0));

            int ceilingArm = resolve.IndexOf("IsHangingFromCeiling()", StringComparison.Ordinal);
            Assert.That(ceilingArm, Is.GreaterThan(mineArm),
                "`putLoc` tests the mine FIRST (`:83-88` before `:89-97`): a mine is never a ceiling " +
                "form, so its arm has to come before the ceiling probe.");

            Assert.That(resolve.Substring(mineArm, ceilingArm - mineArm), Does.Contain("SetPinned(true)"),
                "A mine must be pinned, or it slides off the ledge it was placed on.");
        }

        /// <summary>
        /// <c>putLoc</c>'s order: the ground probe first, the ceiling probe second
        /// (<c>UnitSlime.as:89-97</c>). A slime standing in a low corridor is under a ceiling too, and
        /// testing the ceiling first would make every one of them a hanger.
        /// </summary>
        [Test]
        public void TheGroundProbe_IsTestedBeforeTheCeilingProbe()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(BrainPath), "protected bool IsHangingFromCeiling()");

            int ground = body.IndexOf("GroundProbeBelowPixels", StringComparison.Ordinal);
            int ceiling = body.IndexOf("CeilingProbeAbovePixels", StringComparison.Ordinal);

            Assert.That(ground, Is.GreaterThanOrEqualTo(0));
            Assert.That(ceiling, Is.GreaterThan(ground),
                "`getAbsTile(X, Y + 10).phis` is asked first and returns `false` (a walker) when it " +
                "is solid. Swapping the two makes every slime in a corridor hang from its ceiling.");
        }

        // ── 4. The spit is a projectile ─────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>:215-218</c> — <c>setCel(null, X, Y + 100); currentWeapon.attack();</c>. The port's
        /// <c>attack()</c> is <c>EnemyWeaponMount.FireOnce</c>, and the acid must be a real projectile
        /// so that it lands, splashes and leaves a decal.
        /// </summary>
        [Test]
        public void TheCeilingSpit_FiresTheMountedWeapon_RatherThanDamagingDirectly()
        {
            string spit = SourceLint.MethodBody(
                SourceLint.ReadStripped(BrainPath), "protected virtual void SpitAcid()");

            Assert.That(spit, Does.Contain("SpitMount"),
                "The spit must go through the definition's own weapon. `slime` and `pinkslime` carry " +
                "`grav='1'`, the splash and the `tipdam`; a hand-built damage call carries none of " +
                "them, which is why the old port left no acid on the floor.");

            Assert.That(spit, Does.Contain("FireOnce"),
                "`currentWeapon.attack()` is a single call, and `FireOnce` is the port's — the press " +
                "and the release both happen inside one mount tick.");

            Assert.That(spit, Does.Not.Contain("TakeDamage"),
                "No direct damage: the droplet has to fall and hit whatever is under it. A direct " +
                "call is the hitscan turret this replaced.");
            Assert.That(spit, Does.Not.Contain("TryContactAttack"),
                "…and it is not a contact attack either.");

            Assert.That(spit, Does.Contain("SpitTargetBelowPixels"),
                "`setCel(null, X, Y + 100)` aims 100 px straight down; a spit aimed at the player " +
                "would make a ceiling slime a homing turret.");
        }

        /// <summary>
        /// The weapon is mounted from the definition's own row, and only for a slime.
        /// </summary>
        [Test]
        public void TheSpitWeapon_IsMountedFromTheDefinitionsOwnRow()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(ControllerPath), "protected void EnsureSpitWeapon()");

            Assert.That(body, Does.Contain("BeastKind.Slime"),
                "A hound and a critter have no spit weapon; mounting one would leave a floating " +
                "weapon on every beast in the family.");
            Assert.That(body, Does.Contain("weapons[0]"),
                "`UnitSlime.as:66` is `getXmlWeapon(param2)` with no difficulty ladder — index 0 of " +
                "the row, not a roll.");
            Assert.That(body, Does.Contain("HasWeaponServices"),
                "Equipping before the services arrive builds an UNARMED mount, and `EquipWeapon`'s " +
                "per-id idempotence then refuses to replace it — the unit stays armed with nothing " +
                "for its whole life. The guard is what makes `OnWeaponServicesReady` the second " +
                "chance.");
        }

        // ── 5. Contact damage and its rider ────────────────────────────────────────────────────────

        /// <summary>
        /// <c>:240-265</c> — the sweep runs on <c>aiN % 5</c>, is gated on <c>enemyAct &gt;= 3</c>,
        /// and adds the variant's rider on a hit.
        /// </summary>
        [Test]
        public void TheContactSweep_IsCadenced_Gated_AndAddsTheRider()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(BrainPath), "protected virtual void SweepSlimeContactIfDue(int tickIndex)");

            Assert.That(body, Does.Contain("ContactSweepIntervalTicks"),
                "`aiN % 5` is the oracle's cadence; a per-tick sweep would hit five times as often.");
            Assert.That(body, Does.Contain("EnemyActivity.Full"),
                "`World.w.enemyAct >= 3` gates the whole loop (`:240`). Sweeping at a lower activity " +
                "would damage the player in rooms where every other enemy is dormant.");
            Assert.That(body, Does.Contain("TryContactAttack"),
                "`attKorp(_loc1_)` is the hit test — overlap, invulnerability window, the spread and " +
                "the momentum exchange all live inside it.");
            Assert.That(body, Does.Contain("AddEffect"),
                "The rider is the whole point of the family: without it the acid slime deals damage " +
                "and nothing else.");

            int gate = body.IndexOf("EnemyActivity.Full", StringComparison.Ordinal);
            int attack = body.IndexOf("TryContactAttack", StringComparison.Ordinal);
            int effect = body.IndexOf("AddEffect", StringComparison.Ordinal);

            Assert.That(attack, Is.GreaterThan(gate), "The activity gate must precede the sweep.");
            Assert.That(effect, Is.GreaterThan(attack),
                "The rider is added only on a landed hit (`if(attKorp(_loc1_))`), never on a miss.");

            Assert.That(body, Does.Contain("TryGetContactEffect"),
                "The id and its magnitude must come from one lookup: taking the id from one arm and " +
                "the value from the other is how `freezing` ends up carrying `dam / 5`.");
            Assert.That(body, Does.Contain("MeleeDamage"),
                "`dam / 5` divides the UNIT's `<comb damage>`, not the hit's.");
        }

        // ── 6. The mine ────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>activate()</c> (<c>:152-166</c>) — <c>explosion(dam * 0.8, tipDamage, 200, 20)</c> then
        /// <c>die()</c>.
        /// </summary>
        [Test]
        public void TheMineDetonation_CarriesTheUnitsOwnDamageType()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(BrainPath), "protected virtual void DetonateSlimeMine()");

            Assert.That(body, Does.Contain("ExplosionTileDamage.Apply"),
                "`explDestroy` is the tile half of `explosion()`.");
            Assert.That(body, Does.Contain("PendingDamage.Explosion"),
                "The bodies half goes through the resolver, so armour and vulnerabilities apply.");
            Assert.That(body, Does.Contain("damageType"),
                "`explosion(dam * 0.8, tipDamage, …)` passes the unit's contact type — D_ACID for " +
                "the base slime. A hardcoded `DamageType.Explosive` here would resolve the blast " +
                "against the wrong vulnerability row.");
            Assert.That(body, Does.Contain("MineBlastDamageScale"),
                "The 0.8 is the oracle's own factor, not a tuning knob.");
        }

        /// <summary>
        /// The mine bit travels from the resolver to the brain — the two halves that make
        /// <c>&lt;obj id="slime" tr="12"/&gt;</c> a pink mine rather than a pink walker.
        /// </summary>
        [Test]
        public void TheMineBit_TravelsFromThePlacementToTheBrain()
        {
            string resolver = SourceLint.MethodBody(
                SourceLint.ReadStripped(ResolverPath), "out bool isSlimeMine,");

            Assert.That(resolver, Does.Contain("SlimeRules.MineBit"),
                "The bit is read against the same `tr` the composition rule consumes; a second, " +
                "separate parse would have to re-take the RNG draw that produced that `tr` and would " +
                "shift every later placement in the room.");
            Assert.That(resolver, Does.Contain("ParseTr(selector)"),
                "…and off `selector` (the placement's `@tr`, else the rolled cid), not off the " +
                "composed id: `tr = 12` and `tr = 2` both compose to `pinkslime`.");

            string apply = SourceLint.MethodBody(
                SourceLint.ReadStripped(ControllerPath), "public override void ApplyPlacement(UnitInstance placement)");

            Assert.That(apply, Does.Contain("placement.isMine"),
                "`UnitInstance.isMine` is the carrier. Without this line the resolver's answer is " +
                "computed and dropped — a producer with no consumer.");
            Assert.That(apply, Does.Contain("ApplySlimePlacement"),
                "…and it has to reach the brain, which is the only thing that can hide the body and " +
                "stop it.");
        }

        // ── 7. The data ────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>&lt;comb tipdam&gt;</c> on the three slime rows — the importer parses it and the assets
        /// must carry the result.
        ///
        /// <para><b>Both halves are asserted because either alone is silent.</b> An importer that
        /// reads the attribute into a field nothing re-imports leaves the old value in the asset; an
        /// asset that carries the value with no parser is unreachable. The port had neither, so a
        /// slime's touch was resolved as D_PHIS (2) against the physical vulnerability row.</para>
        /// </summary>
        [Test]
        public void TheThreeSlimeAssets_CarryTheirOracleContactDamageType()
        {
            Assert.IsTrue(AssetContains("slime", "damageType: 10"),
                "`slime` is `tipdam='10'` — D_ACID. This is the number that makes a slime's touch " +
                "acid and lets `chemburn` read as the same damage type.");
            Assert.IsTrue(AssetContains("cryoslime", "damageType: 11"), "`cryoslime` is `tipdam='11'` — D_CRIO.");
            Assert.IsTrue(AssetContains("pinkslime", "damageType: 19"), "`pinkslime` is `tipdam='19'` — D_PINK.");
        }

        /// <summary>
        /// The importer must still read the attribute, with the word boundary that keeps
        /// <c>damage='</c> from matching inside <c>tipdamage='</c>.
        /// </summary>
        [Test]
        public void TheUnitImporter_StillParsesTipdam_WithItsWordBoundary()
        {
            // Strings kept, because the regex IS the data here — `ReadStripped` would blank it out and
            // the assertion below would pass against an empty string.
            string source = File.ReadAllText(Path.Combine(
                SourceLint.ProjectRoot(), "Assets", "_PFE",
                ImporterPath.Replace('/', Path.DirectorySeparatorChar)));

            Assert.That(source, Does.Contain(@"\btipdam='(\d+)'"),
                "Without the `\\b`, `damage='` (parsed just above) also matches the tail of " +
                "`tipdamage='` if a row ever authors a longer name — and the two would read each " +
                "other's values.");
            Assert.That(source, Does.Contain("\"damageType\""),
                "The parse has to land on the definition's `damageType` field, which is what " +
                "`TryContactAttack` reads as `_stats.damageType`.");
        }

        private static bool AssetContains(string unitId, string needle)
        {
            string path = Path.Combine(SourceLint.ProjectRoot(), "Assets", "_PFE",
                                       "Data", "Resources", "Units", unitId + ".asset");
            Assert.IsTrue(File.Exists(path), "Missing unit asset: " + path);
            return File.ReadAllText(path).Contains(needle);
        }
    }
}
