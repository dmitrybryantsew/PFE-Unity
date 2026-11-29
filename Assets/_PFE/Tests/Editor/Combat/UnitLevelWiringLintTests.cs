using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Combat
{
    /// <summary>
    /// The <b>wiring</b> guards for the level pass — the half a behavioural fixture cannot see.
    ///
    /// <para><b>Why a lint.</b> The original defect was not a wrong formula: <c>RoomDifficulty.enemyLevel</c>
    /// was computed correctly and read by the weapon roll and trap damage, while the unit itself never
    /// received it. Every rule fixture in <c>UnitLevelRulesTests</c> would have passed against that
    /// build. What was missing was a call site, and a call site is exactly what a refactor drops
    /// silently — the game still runs, every enemy is just level 0 again.</para>
    ///
    /// <para>Each assertion below names the producer or consumer that must exist, plus one absence
    /// guard: the level pass must <i>assign</i> the ceiling rather than multiply it, because
    /// <c>Initialize</c> is re-entered on a pooled unit and a multiplicative pass would compound.</para>
    /// </summary>
    [TestFixture]
    public class UnitLevelWiringLintTests
    {
        const string SpawnerPath = "Systems/Map/Rendering/RoomUnitSpawner.cs";
        const string ControllerPath = "Entities/Units/UnitController.cs";
        const string EnemyPath = "Entities/Enemies/Core/EnemyController.cs";
        const string BossPath = "Entities/Enemies/Bosses/BossController.cs";
        const string DummyPath = "Entities/Units/TrainingDummyController.cs";

        static string Read(string path) => SourceLint.ReadStripped(path);

        static void AssertContains(string source, string required, string why)
        {
            Assert.That(source, Does.Contain(required), why);
        }

        static void AssertLacks(string source, string forbidden, string why)
        {
            Assert.That(source, Does.Not.Contain(forbidden), why);
        }

        /// <summary>
        /// Control for the whole fixture: a needle that cannot fail is not a guard.
        /// </summary>
        [Test]
        public void Control_Assertions_RejectTheWrongSource()
        {
            Assert.Throws<AssertionException>(
                () => AssertContains("void Spawn() { }", "SetSpawnLevel(", "control"),
                "a presence check that cannot fail is not a guard");
            Assert.Throws<AssertionException>(
                () => AssertLacks("x.MaxHp.Value *= 2f;", "MaxHp.Value *=", "control"),
                "an absence check that cannot fail is not a guard");

            Assert.DoesNotThrow(() => AssertContains("u.SetSpawnLevel(3);", "SetSpawnLevel(", "control"));
        }

        [Test]
        public void Spawner_ResolvesTheLevelAndHandsItOverBeforeConstruction()
        {
            string source = Read(SpawnerPath);

            AssertContains(source, "UnitLevelRules.LevelFor(",
                "the spawner is the only place that knows the room's enemyLevel and the entity id");
            AssertContains(source, "SetSpawnLevel(",
                "the level must reach the controller, or every enemy stays level 0");
            AssertContains(source, "ResolveHealthMultiplier(",
                "AS3's per-placement hpmult is the other half of `hp = @hp * hpmult`");
        }

        [Test]
        public void Spawner_HandsTheLevelOverBeforeInitialize()
        {
            string source = Read(SpawnerPath);

            int level = source.IndexOf("SetSpawnLevel(", System.StringComparison.Ordinal);
            int initialize = source.IndexOf("controller.Initialize(definition, stats)", System.StringComparison.Ordinal);

            Assert.GreaterOrEqual(level, 0, "SetSpawnLevel call missing");
            Assert.GreaterOrEqual(initialize, 0, "Initialize call missing — this lint is pinned to its text");
            Assert.Less(level, initialize,
                "the level must be set before Initialize: the armour pool and the weapon mounts read it " +
                "during construction, and a later call leaves both at the un-levelled value");
        }

        [Test]
        public void Controller_AppliesTheLevelAndAssignsTheCeiling()
        {
            string source = Read(ControllerPath);

            AssertContains(source, "UnitLevel = _spawnLevel;",
                "ApplySpawnLevel is the only writer of UnitLevel");
            AssertContains(source, "public int UnitLevel { get; private set; }",
                "a public setter would let gameplay rewrite the spawn's level");
            AssertContains(source, "protected virtual void ApplySpawnLevel()",
                "the pass must be overridable — UnitTrain.setLevel is a no-op in the oracle");

            AssertLacks(source, "MaxHp.Value *=",
                "the level pass assigns the ceiling from the captured base; a multiplicative pass " +
                "compounds when Initialize is re-entered on a pooled unit");

            // The health/skin/crit/observation lines are all recomputes from a captured base or a
            // re-seed, so they are idempotent on their own. Body damage is not: ScaleMeleeDamage
            // multiplies an accumulator shared with the elite and hero tiers, so the once-only latch
            // is the ONLY thing standing between a re-entered Initialize and a squared damage bonus.
            // Pin the order, not the name: the guard must precede the multiply.
            int latch = source.IndexOf("if (_levelApplied)", System.StringComparison.Ordinal);
            int damage = source.IndexOf("ScaleMeleeDamage(UnitLevelRules.DamageScale(", System.StringComparison.Ordinal);

            Assert.GreaterOrEqual(latch, 0, "the once-only latch is missing — a pooled re-entry compounds damage");
            Assert.GreaterOrEqual(damage, 0, "the body-damage factor is missing — this lint is pinned to its text");
            Assert.Less(latch, damage,
                "the latch must sit before ScaleMeleeDamage: every other field in the pass recomputes, " +
                "but this one multiplies");
        }

        [Test]
        public void TrainingDummy_OverridesThePassToNothing()
        {
            string source = Read(DummyPath);

            AssertContains(source, "protected override void ApplySpawnLevel()",
                "UnitTrain.as:78-80 makes setLevel a no-op so a dummy never scales");
        }

        [Test]
        public void EnemyWeapons_TakeTheLevelFactorPerWeapon()
        {
            string source = Read(EnemyPath);

            AssertContains(source, "LevelWeaponDamageScale(",
                "the tip==0 damage factor is per weapon, not a unit-wide field");
            AssertContains(source, "_eliteWeaponDamageMultiplier * LevelWeaponDamageScale(def)",
                "the starred and level factors must compose, not overwrite each other");
        }

        [Test]
        public void Bosses_OwnTheirWeaponScaling()
        {
            string source = Read(BossPath);

            AssertContains(source, "protected override float LevelWeaponDamageScale(WeaponDefinition def) => 1f;",
                "UnitBossAlicorn scales two of four weapons by index; the generic tip==0 rule would " +
                "double-apply the blade and over-scale the rest");
            AssertContains(source, "int NpcLevel => UnitLevel;",
                "the blade's level factor must read the spawn's level, not a constant 0");
        }
    }
}
