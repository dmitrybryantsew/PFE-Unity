using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Units;
using PFE.Sim.Units;
using PFE.Systems.Map;

namespace PFE.Tests.Editor.Entities.Enemies
{
    /// <summary>
    /// A live <see cref="ArmedShooterBrain"/> with its protected state opened up — the same shape the
    /// module fixtures use, but attached to a real <see cref="EnemyController"/> so
    /// <c>OnDefinitionAssigned</c> (and therefore <c>ApplyDefinitionTuning</c>) runs.
    /// </summary>
    public sealed class Block2ProbeBrain : ArmedShooterBrain
    {
        /// <summary>The last speed this brain commanded through <see cref="EnemyBrain.MoveHorizontal"/>.</summary>
        public float LastCommandedSpeed;

        /// <summary>How many times this brain called <see cref="EnemyBrain.MoveHorizontal"/>.</summary>
        public int HorizontalCommands;

        /// <summary>How many times this brain shouted — i.e. called <see cref="EnemyBrain.Budilo"/>.</summary>
        public int ShoutCalls;

        protected override void MoveHorizontal(float speedPixelsPerFrame)
        {
            LastCommandedSpeed = speedPixelsPerFrame;
            HorizontalCommands++;
            base.MoveHorizontal(speedPixelsPerFrame);
        }

        protected override void Budilo(float radius = NoiseMath.DefaultAlarmRadius)
        {
            ShoutCalls++;
            base.Budilo(radius);
        }

        public int FamilyStateValue
        {
            get => _familyState;
            set => _familyState = value;
        }

        public int AiSpok
        {
            get => _aiSpok;
            set => _aiSpok = value;
        }

        public int MaxSpok => _maxSpok;
        public int StateTimer => _aiTCh;
        public float AlertSpeed => _alertSpeed;
        public float RunSpeed => _runSpeed;
        public float WalkSpeed => _walkSpeed;
        public bool BudgetExhausted => ChaseBudgetExhausted;

        public void SetStateTimer(int ticks) => _aiTCh = ticks;
        public void TickAlertBody(int tickIndex) => TickAlert(tickIndex);
        public void TickIdleBody(int tickIndex) => TickIdle(tickIndex);
        public void TickChaseBody(int tickIndex) => TickCombatChase(tickIndex);
        public void Shout(float radius = NoiseMath.DefaultAlarmRadius) => Budilo(radius);
    }

    /// <summary>
    /// Block 2 of the raider/slaver parity pass — <c>alarma</c>, <c>budilo</c>, the awareness vision
    /// switch and the state-2 speed.
    ///
    /// <para><b>The behaviours, and the reports behind them.</b> (1) An alarmed or wave-spawned raider
    /// used to enter the chase with a zero awareness budget and drop straight back to Alert on its
    /// first tick — <c>RAID-06</c>. (2) A neighbour's shout wrote the sensors directly instead of
    /// calling <c>alarma</c>, so the shouted raider searched for 3 s at 0.6× run and never entered the
    /// chase at all — <c>RAID-07</c>. (3) Raiders never shouted on sighting, on damage or during a
    /// fight — <c>RAID-08</c>. (4) An alerted raider did not gain the oracle's 1.5× sight range —
    /// <c>RAID-05</c>/<c>SLAV-07</c>. (5) A searching raider moved at 0.6× run, which is the zombie's
    /// state-2 speed, not the raider's — <c>RAID-16</c>. (6) Nothing ever set
    /// <c>areaTestTip = "raider"</c> — <c>RAID-27</c>.</para>
    ///
    /// <para><b>Why a live fixture rather than a source lint.</b> Every one of these is a value the
    /// brain writes onto itself or a neighbour in response to a call, so the assertion can be made
    /// directly — no spawned room, no sim loop, no raycasts. The pieces that <i>are</i> arithmetic
    /// (<c>ArmedShooterStateMath.VisionPowerFor</c>) are asserted through the same wiring that uses
    /// them, so a wrong constant and an unwired call site both fail.</para>
    /// </summary>
    [TestFixture]
    public sealed class Block2AlarmAwarenessTests
    {
        private readonly List<GameObject> _spawned = new List<GameObject>();
        private readonly List<UnitDefinition> _definitions = new List<UnitDefinition>();

        [TearDown]
        public void TearDown()
        {
            for (int i = 0; i < _spawned.Count; i++)
            {
                if (_spawned[i] != null) Object.DestroyImmediate(_spawned[i]);
            }

            _spawned.Clear();

            for (int i = 0; i < _definitions.Count; i++)
            {
                if (_definitions[i] != null) Object.DestroyImmediate(_definitions[i]);
            }

            _definitions.Clear();
        }

        // ── Fixture ──────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Spawn a live armed shooter: a definition, a rigid body (the controller requires one), an
        /// <see cref="EnemyController"/> and the probe brain. Adding the brain after the controller is
        /// deliberate — <c>EnemyController.Awake</c> runs with no brain, and its
        /// <c>Initialize</c> is the seam that re-resolves one (and hands it the definition).
        /// </summary>
        private Block2ProbeBrain Spawn(
            string name,
            string unitId,
            string parentId,
            FactionType faction,
            float moveSpeed = 4f,
            float maxHp = 500f,
            float vision = 1f,
            bool unres = false)
        {
            var definition = ScriptableObject.CreateInstance<UnitDefinition>();
            definition.id = unitId;
            definition.parentId = parentId;
            definition.fraction = faction;
            definition.moveSpeed = moveSpeed;
            definition.runMultiplier = 2f;
            definition.vision = vision;
            definition.ear = 1f;
            _definitions.Add(definition);

            var go = new GameObject(name);
            _spawned.Add(go);
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();

            var controller = go.AddComponent<EnemyController>();
            var brain = go.AddComponent<Block2ProbeBrain>();
            controller.Initialize(definition, new UnitStats(maxHp, 0f));

            Assert.That(brain.Controller, Is.SameAs(controller),
                name + ": the brain must be driving the controller it was spawned with");

            if (unres)
            {
                var placement = new UnitInstance { unitId = unitId };
                placement.attributes.Add(new MapObjectAttributeData { key = "unres", value = "1" });
                controller.ApplyPlacement(placement);
                Assert.That(controller.IsUnresponsiveToShouts, Is.True,
                    name + ": precondition — unres=\"1\" must be read off the placement");
            }

            return brain;
        }

        private Block2ProbeBrain SpawnRaider(string name, bool unres = false, float vision = 1f)
            => Spawn(name, "raider1", "raider", FactionType.Raider, vision: vision, unres: unres);

        private static void MoveTo(Block2ProbeBrain brain, float x)
        {
            brain.transform.position = new Vector3(x / 100f, 0f, 0f);
        }

        private static void AssertChasing(Block2ProbeBrain brain, string who)
        {
            Assert.That(brain.FamilyState, Is.GreaterThanOrEqualTo(3),
                who + ": `aiState` must be 3 (CombatChase), not a calm or alerted state");
            Assert.That(brain.CurrentState, Is.EqualTo(EnemyAIState.CombatChase),
                who + ": the brain's state must be CombatChase");
            Assert.That(brain.Blackboard.AlertTimerTicks,
                Is.GreaterThanOrEqualTo(EnemyAwarenessMath.ChaseThresholdTicks),
                who + ": the awareness budget must clear ChaseThresholdTicks, or the chase aborts on " +
                "the very next TickCombatChase (`ChaseBudgetExhausted`) — RAID-06's symptom");
        }

        // ── RAID-06: alarma ──────────────────────────────────────────────────────────────────────

        [Test]
        public void Alarma_ArmsFullAwareness_AndThePromotionSurvivesTheNextTick()
        {
            Block2ProbeBrain raider = SpawnRaider("AlarmedRaider");
            Assert.That(raider.CurrentState, Is.EqualTo(EnemyAIState.Idle), "precondition: calm");

            raider.Alarma();

            AssertChasing(raider, "Alarma");
            Assert.That(raider.Blackboard.AlertTimerTicks,
                Is.EqualTo(EnemyAwarenessMath.FullAwarenessTicks),
                "`aiSpok = maxSpok + 10` is FullAwarenessTicks (400), not the 90-tick local alarm");
            Assert.That(raider.AiSpok, Is.EqualTo(raider.MaxSpok + 10),
                "`aiSpok = maxSpok + 10` (UnitRaider.as:491)");
            Assert.That(raider.Controller.AreaTestTip, Is.EqualTo(ArmedShooterBrain.RaiderAreaTip),
                "`areaTestTip = \"raider\"` (UnitRaider.as:494) — RAID-27");
            Assert.That(raider.Blackboard.ShockTimerTicks, Is.InRange(5, 19),
                "`shok = floor(rand * 15 + 5)` (UnitRaider.as:493)");

            // The regression this test exists for: the old Alarma armed only `_aiSpok`, so the chase
            // ended on the first `TickCombatChase` because `ChaseBudgetExhausted` reads AlertTimerTicks.
            raider.TickChaseBody(0);

            Assert.That(raider.CurrentState, Is.EqualTo(EnemyAIState.CombatChase),
                "one tick of the chase must not drop an alarmed raider to Alert");
            Assert.That(raider.BudgetExhausted, Is.False,
                "the budget must still be inside the chase band after a tick");
        }

        [Test]
        public void Alarma_OnAnUnawareRaider_DoesNotShoutAgain()
        {
            Block2ProbeBrain neighbour = SpawnRaider("AlarmaNeighbour");
            MoveTo(neighbour, 100f);
            Block2ProbeBrain shouter = SpawnRaider("AlarmaShouter");

            shouter.Alarma();

            AssertChasing(shouter, "Alarma");
            Assert.That(shouter.ShoutCalls, Is.Zero,
                "`alarma()` is not `budilo()` — the oracle's UnitRaider.alarma never calls it, and " +
                "routing the promotion through CommandChase's Idle arm would make a shout re-shout");
            Assert.That(neighbour.FamilyState, Is.EqualTo(0),
                "an alarm addressed to this unit must not propagate to its neighbours");
            Assert.That(neighbour.Blackboard.AlertTimerTicks, Is.Zero);
        }

        [Test]
        public void Alarma_IgnoresACorpse()
        {
            Block2ProbeBrain corpse = Spawn("CorpseRaider", "raider1", "raider", FactionType.Raider, maxHp: 0f);
            Assert.That(corpse.Controller.IsAlive, Is.False, "precondition: no HP means no `sost == 1`");

            corpse.Alarma();

            Assert.That(corpse.FamilyState, Is.EqualTo(0),
                "`if(sost == 1 && aiState <= 1)` — a dead unit is never promoted");
            Assert.That(corpse.Blackboard.AlertTimerTicks, Is.Zero);
            Assert.That(corpse.Controller.AreaTestTip, Is.Empty);
        }

        [Test]
        public void CalmTick_ClearsTheRaiderAreaTip()
        {
            Block2ProbeBrain raider = SpawnRaider("AreaTipRaider");
            raider.Alarma();
            Assert.That(raider.Controller.AreaTestTip, Is.EqualTo(ArmedShooterBrain.RaiderAreaTip),
                "precondition: the alarm stamped the tip");

            // `if(aiSpok == 0) { … areaTestTip = ""; }` (UnitRaider.as:737) — the clear is gated on
            // the awareness counter, so the budget has to be down too for a calm tick to take it.
            raider.AiSpok = 0;
            raider.Blackboard.AlertTimerTicks = 0;
            raider.TickIdleBody(0);

            Assert.That(raider.Controller.AreaTestTip, Is.Empty,
                "a calm raider must stop satisfying a tip=\"raider\" Area");
        }

        // ── RAID-07: budilo propagation ─────────────────────────────────────────────────────────

        [Test]
        public void Budilo_WakesASameFactionArmedShooterIntoTheChase()
        {
            Block2ProbeBrain receiver = SpawnRaider("BudiloReceiver");
            MoveTo(receiver, 250f);
            Block2ProbeBrain shouter = SpawnRaider("BudiloShouter");

            Assert.That(receiver.CurrentState, Is.EqualTo(EnemyAIState.Idle), "precondition: calm");

            shouter.Shout();

            Assert.That(shouter.ShoutCalls, Is.EqualTo(1));
            AssertChasing(receiver, "Budilo receiver");
            Assert.That(receiver.Blackboard.AlertTimerTicks,
                Is.EqualTo(EnemyAwarenessMath.FullAwarenessTicks),
                "the receiver is promoted by its own `alarma()`, so it gets the raider's full " +
                "`maxSpok + 10` budget, not the 90-tick search `RaiseAlarm` used to write");
            Assert.That(receiver.ShoutCalls, Is.Zero,
                "`alarma()` does not shout back — the chain must terminate after one hop");
        }

        [Test]
        public void Budilo_SkipsAnUnresNeighbour()
        {
            Block2ProbeBrain deaf = SpawnRaider("UnresReceiver", unres: true);
            MoveTo(deaf, 250f);
            Block2ProbeBrain shouter = SpawnRaider("UnresShouter");

            shouter.Shout();

            Assert.That(deaf.FamilyState, Is.EqualTo(0),
                "`! _loc2_.unres` (Unit.as:4279) — a set-piece placement must stay asleep");
            Assert.That(deaf.Blackboard.AlertTimerTicks, Is.Zero);
            Assert.That(deaf.Controller.AreaTestTip, Is.Empty);
        }

        [Test]
        public void Budilo_SkipsADifferentFactionNeighbour()
        {
            Block2ProbeBrain other = Spawn("ZombieFactionReceiver", "zombie1", "zombie",
                FactionType.Zombie);
            MoveTo(other, 250f);
            Block2ProbeBrain shouter = SpawnRaider("FactionShouter");

            shouter.Shout();

            Assert.That(other.FamilyState, Is.EqualTo(0),
                "`_loc2_.fraction == this.fraction` — a shout is a faction channel");
            Assert.That(other.Blackboard.AlertTimerTicks, Is.Zero);
        }

        // ── RAID-08: the three shout sites ───────────────────────────────────────────────────────

        [Test]
        public void StateFivePromotion_StampsTheRaiderAreaTip_AndShouts()
        {
            Block2ProbeBrain receiver = SpawnRaider("PromotionReceiver");
            MoveTo(receiver, 300f);
            Block2ProbeBrain spotter = SpawnRaider("PromotionSpotter");

            // State 5 with its timer expired and a committed target: the promotion at
            // UnitRaider.as:698-715.
            spotter.FamilyStateValue = 5;
            spotter.SetState(EnemyAIState.Alert);
            spotter.SetStateTimer(0);
            spotter.Blackboard.TargetUnit = receiver.Controller;
            spotter.Blackboard.AlertTimerTicks = EnemyAwarenessMath.FullAwarenessTicks;

            spotter.TickAlertBody(0);

            Assert.That(spotter.FamilyState, Is.EqualTo(3), "`aiState = 3` on the state-5 expiry");
            Assert.That(spotter.CurrentState, Is.EqualTo(EnemyAIState.CombatChase));
            Assert.That(spotter.Controller.AreaTestTip, Is.EqualTo(ArmedShooterBrain.RaiderAreaTip),
                "`areaTestTip = \"raider\"` (UnitRaider.as:709) — the second writer");
            Assert.That(spotter.ShoutCalls, Is.EqualTo(1),
                "the sighting promotion is one of the oracle's shout moments (RAID-08)");
            AssertChasing(receiver, "PromotionReceiver");
        }

        [Test]
        public void DamageToAnUnawareRaider_Shouts()
        {
            Block2ProbeBrain receiver = SpawnRaider("DamageReceiver");
            MoveTo(receiver, 200f);
            Block2ProbeBrain victim = SpawnRaider("DamageVictim");

            victim.Controller.TakeDamage(1f);

            Assert.That(victim.ShoutCalls, Is.EqualTo(1),
                "`if(sost == 1) if(aiState <= 1) budilo();` (UnitRaider.as:1455-1466)");
            AssertChasing(receiver, "DamageReceiver");
        }

        [Test]
        public void DamageToAnAlreadyAlertedRaider_DoesNotShout()
        {
            Block2ProbeBrain victim = SpawnRaider("AlertedDamageVictim");
            victim.FamilyStateValue = 3;
            victim.SetState(EnemyAIState.CombatChase);

            victim.Controller.TakeDamage(1f);

            Assert.That(victim.ShoutCalls, Is.Zero,
                "the damage shout is gated on `aiState <= 1` — a chasing raider does not re-shout");
        }

        // ── RAID-05 / SLAV-07: the 1× / 1.5× vision switch ──────────────────────────────────────

        [TestCase("raider1", "raider")]
        [TestCase("slaver1", "slaver")]
        public void AwarenessVision_SwitchesOneTimesToFifteen_WithoutCompounding(string unitId, string parentId)
        {
            Block2ProbeBrain brain = Spawn("VisionShooter", unitId, parentId, FactionType.Raider,
                vision: 0.8f);

            Assert.That(brain.Sensors.VisionPower, Is.EqualTo(0.8f).Within(1e-4f),
                "precondition: the row's `<comb vision>` reaches the sensors");

            brain.ApplyAwarenessVision();
            Assert.That(brain.Sensors.VisionPower, Is.EqualTo(0.8f).Within(1e-4f),
                "a calm unit keeps `vision = 1 * visionMult`");

            brain.AiSpok = brain.MaxSpok;
            brain.ApplyAwarenessVision();
            Assert.That(brain.Sensors.VisionPower, Is.EqualTo(0.8f * 1.5f).Within(1e-4f),
                "`vision = 1.5 * visionMult` once aiSpok is non-zero (UnitRaider.as:1007)");

            // The compounding trap: a `*=` would climb to 0.8 * 1.5 * 1.5 * … every alerted tick.
            brain.ApplyAwarenessVision();
            brain.ApplyAwarenessVision();
            Assert.That(brain.Sensors.VisionPower, Is.EqualTo(0.8f * 1.5f).Within(1e-4f),
                "repeating the per-tick sync must be idempotent, not multiplicative");

            brain.AiSpok = 0;
            brain.Blackboard.AlertTimerTicks = EnemyAwarenessMath.SoundOnlyAwarenessTicks;
            brain.ApplyAwarenessVision();
            Assert.That(brain.Sensors.VisionPower, Is.EqualTo(0.8f * 1.5f).Within(1e-4f),
                "the shared awareness budget also counts as `aiSpok != 0` while it is non-zero");

            brain.Blackboard.AlertTimerTicks = 0;
            brain.ApplyAwarenessVision();
            Assert.That(brain.Sensors.VisionPower, Is.EqualTo(0.8f).Within(1e-4f),
                "a drained budget restores `vision = 1 * visionMult`");
        }

        [Test]
        public void AwarenessVision_OneAndAHalfIsTheOraclesConstant()
        {
            Assert.That(ArmedShooterStateMath.AlertVisionMultiplier, Is.EqualTo(1.5f),
                "UnitRaider.as:1007 — not a tuned value");
            Assert.That(ArmedShooterStateMath.VisionPowerFor(1f, aware: false), Is.EqualTo(1f));
            Assert.That(ArmedShooterStateMath.VisionPowerFor(1f, aware: true), Is.EqualTo(1.5f));
        }

        // ── RAID-16 / SLAV-07: state 2 runs at the run speed ────────────────────────────────────

        [TestCase("raider1", "raider", 4f)]
        [TestCase("slaver1", "slaver", 4f)]
        [TestCase("slaver5", "slaver", 3.5f)]
        public void AlertSpeed_IsTheRunSpeed_ForDurakRaidersAndSlavers(
            string unitId, string parentId, float moveSpeed)
        {
            Block2ProbeBrain brain = Spawn("AlertSpeedShooter", unitId, parentId, FactionType.Raider,
                moveSpeed: moveSpeed);

            Assert.That(brain.RunSpeed, Is.EqualTo(moveSpeed * 2f).Within(1e-4f),
                "`runSpeed = maxSpeed * 2` (UnitRaider.as:160)");
            Assert.That(brain.AlertSpeed, Is.EqualTo(brain.RunSpeed).Within(1e-4f),
                "`durak` is true for raider and slaver, so `aiState == 2` takes the run speed " +
                "(UnitRaider.as:1013-1021) — not the zombie's 0.6 × run");
            Assert.That(brain.AlertSpeed, Is.GreaterThan(brain.WalkSpeed),
                "a searching raider moves faster than it patrols");
        }

        [Test]
        public void AlertTick_CommandsTheRunSpeed_WhileSearching()
        {
            Block2ProbeBrain brain = SpawnRaider("AlertMoveShooter");

            brain.SetState(EnemyAIState.Alert);
            brain.FamilyStateValue = 2;
            brain.SetStateTimer(50);

            // A committed sound well to the right — `celX` in the oracle's terms.
            brain.Blackboard.HasHeardNoise = true;
            brain.Blackboard.LastHeardNoisePosition = new Vector2(1000f, 0f);
            brain.Blackboard.AlertTimerTicks = EnemyAwarenessMath.SoundOnlyAwarenessTicks;

            brain.TickAlertBody(50);

            Assert.That(brain.HorizontalCommands, Is.GreaterThan(0),
                "a searching raider with a goal has to move");
            Assert.That(brain.LastCommandedSpeed, Is.EqualTo(brain.RunSpeed).Within(1e-4f),
                "the state-2 body runs at `_alertSpeed`, which is `_runSpeed` for a durak raider");
            Assert.That(brain.CurrentState, Is.EqualTo(EnemyAIState.Alert),
                "the search does not end while the budget is alive");
            Assert.That(brain.Blackboard.AlertTimerTicks, Is.GreaterThan(0));
        }
    }
}
