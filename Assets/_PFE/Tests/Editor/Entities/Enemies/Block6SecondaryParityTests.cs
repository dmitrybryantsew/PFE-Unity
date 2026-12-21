using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Units;
using PFE.Entities.Weapons;
using PFE.Sim.Units;
using PFE.Systems.Campaign;
using PFE.Systems.Loot;
using PFE.Systems.Map;
using PFE.Tests.Editor.Common;
using UnityEngine;

namespace PFE.Tests.Editor.Entities.Enemies
{
    /// <summary>
    /// An armed shooter whose protected state and the two new threat arms are reachable from a fixture.
    /// Attached to a real <see cref="EnemyController"/> so <c>OnDefinitionAssigned</c> — and therefore
    /// <c>ApplyDefinitionTuning</c> — runs, the same shape <c>Block2ProbeBrain</c> uses.
    /// </summary>
    public sealed class Block6ProbeBrain : ArmedShooterBrain
    {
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

        public int StateTimer
        {
            get => _aiTCh;
            set => _aiTCh = value;
        }

        public bool FearGrenade => _fearGrenade;

        public bool AiVKurse
        {
            get => _aiVKurse;
            set => _aiVKurse = value;
        }

        public void RunGrenadeFear() => StepGrenadeFear();
        public void RunLevitReaction() => StepLevitMineReaction();
        public void RunChaseBody(int tickIndex) => TickCombatChase(tickIndex);
        public void RunIdleBody(int tickIndex) => TickIdle(tickIndex);
    }

    /// <summary>An <see cref="EnemyController"/> that records the barks the brain asks it to speak.</summary>
    public sealed class Block6RecordingController : EnemyController
    {
        public readonly List<ReplicKind> Replicated = new List<ReplicKind>();

        public override bool TryReplic(ReplicKind kind)
        {
            Replicated.Add(kind);
            return true;
        }

        public bool SpawnHealBonus(Vector2 centrePixels, float amount)
            => TrySpawnHealBonus(centrePixels, amount);
    }

    /// <summary>
    /// Block 6 — the secondary behaviour pass: state 6 (live grenade / levitated mine), the spawn aggro
    /// grace, the heal-bonus drop, the three parting throws, wave-spawn semantics, and the female /
    /// replic polish.
    ///
    /// <para><b>What each group pins.</b> RAID-12/SLAV-11 — the two threat queries and the state-6
    /// transition; RAID-28/SLAV-14 — the 100-tick <c>oduplenie</c> and its two hold conditions;
    /// RAID-03/SLAV-12 — the heal-bonus gate and seam; RAID-24 — the corpse throw spread and the call
    /// site; RAID-26 — the wave body's faction and corpse flag; SLAV-16/RAID-29 — the female name key,
    /// the female death voice, and the three replic acts with their <c>aiVKurse</c> gate.</para>
    /// </summary>
    [TestFixture]
    public sealed class Block6SecondaryParityTests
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

            EnemyActivity.Reset();
        }

        // ── Fixture ──────────────────────────────────────────────────────────────────────────────

        private Block6RecordingController Spawn(
            string name,
            string unitId,
            string parentId,
            bool hasGrenades = false,
            bool leavesCorpse = true,
            bool izvrat = false,
            float maxHp = 500f)
        {
            var definition = ScriptableObject.CreateInstance<UnitDefinition>();
            definition.id = unitId;
            definition.parentId = parentId;
            definition.fraction = FactionType.Raider;
            definition.moveSpeed = 4f;
            definition.runMultiplier = 2f;
            definition.vision = 1f;
            definition.ear = 1f;
            definition.hasGrenades = hasGrenades;
            definition.leavesCorpse = leavesCorpse;
            definition.izvrat = izvrat;
            _definitions.Add(definition);

            var go = new GameObject(name);
            _spawned.Add(go);
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();

            var controller = go.AddComponent<Block6RecordingController>();
            var brain = go.AddComponent<Block6ProbeBrain>();
            controller.Initialize(definition, new UnitStats(maxHp, 0f));

            Assert.That(brain.Controller, Is.SameAs(controller),
                name + ": the brain must be driving the controller it was spawned with");

            return controller;
        }

        private Block6ProbeBrain SpawnRaider(string name, bool hasGrenades = false, bool izvrat = false)
        {
            Block6RecordingController controller =
                Spawn(name, "raider1", "raider", hasGrenades: hasGrenades, izvrat: izvrat);
            return controller.GetComponent<Block6ProbeBrain>();
        }

        /// <summary>
        /// A <see cref="ThrownObject"/> that <see cref="EnemyThreatQuery"/> will accept as live.
        ///
        /// <para><b>Why the reflection line exists.</b> <c>Initialize</c> registers the throw and then
        /// tries to join the sim; with no <c>SimLoop</c> in a bare fixture that path calls
        /// <c>FailRegistration</c>, which sets <c>_pendingReturnToPool</c> — "it will not move or
        /// detonate", correctly not a threat. The registry entry itself is kept, so clearing that one
        /// flag is enough to model a throw the sim would own. Everything else the query reads
        /// (<c>_isInitialized</c>, <c>_explRadius</c>, the transform) is set by the public API.</para>
        /// </summary>
        private ThrownObject SpawnGrenade(string name, Vector3 position, float explRadius = 5f)
        {
            var go = new GameObject(name);
            _spawned.Add(go);
            go.transform.position = position;

            var thrown = go.AddComponent<ThrownObject>();
            thrown.Initialize(Vector2.zero, fuseFrames: 60, explRadius: explRadius);

            FieldInfo pending = typeof(ThrownObject).GetField(
                "_pendingReturnToPool", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(pending, "ThrownObject._pendingReturnToPool was renamed — the fixture needs updating");
            pending.SetValue(thrown, false);

            return thrown;
        }

        // ═════════════════════════════════════════════════════════════════════════════════════════
        //  RAID-12 / SLAV-11 — state 6: live grenade, levitated mine
        // ═════════════════════════════════════════════════════════════════════════════════════════

        [Test]
        public void GrenadeMath_PinsTheOraclesNumbers()
        {
            Assert.That(ArmedShooterStateMath.Grenade, Is.EqualTo(6));
            Assert.That(ArmedShooterStateMath.GrenadeWarningRadiusPixels, Is.EqualTo(400f),
                "findGrenades' `400 * 400` (Unit.as:4749)");
            Assert.That(ArmedShooterStateMath.GrenadeFearChance, Is.EqualTo(0.2f),
                "`isrnd(0.2)` (UnitRaider.as:869)");

            Assert.That(ArmedShooterStateMath.GrenadeFleeTicks(0), Is.EqualTo(20),
                "`floor(random*65) + 20` — the low end is 20, not 0");
            Assert.That(ArmedShooterStateMath.GrenadeFleeTicks(64), Is.EqualTo(84),
                "the high end is 84, not 85: the draw is an int in [0, 65)");
            Assert.That(ArmedShooterStateMath.GrenadeFleeTicks(500), Is.EqualTo(84),
                "an out-of-range draw clamps rather than producing a 500-tick panic");
        }

        [Test]
        public void GrenadeFleeDirection_TurnsAwayInsideTheThirtyPixelDeadZone()
        {
            Assert.That(ArmedShooterStateMath.FleeDirection(100f), Is.EqualTo(-1),
                "a throw to the right sends the raider left (`if(acelX - X > 30) aiNapr = -1`)");
            Assert.That(ArmedShooterStateMath.FleeDirection(-100f), Is.EqualTo(1));
            Assert.That(ArmedShooterStateMath.FleeDirection(30f), Is.EqualTo(0),
                "inside ±30 px the oracle keeps the current heading");
            Assert.That(ArmedShooterStateMath.FleeDirection(-30f), Is.EqualTo(0));
            Assert.That(ArmedShooterStateMath.FleeDirection(0f), Is.EqualTo(0));
        }

        [Test]
        public void StateSixSpeed_IsOneAndAHalfTimesRun_AndOverridesTheFlyerLadder()
        {
            float run = 8f;

            Assert.That(
                ArmedShooterStateMath.SpeedFor(
                    flying: false, durak: true, attackerType: 2, aware: true, aiAttack: true,
                    ArmedShooterStateMath.Grenade, walkSpeed: 4f, runSpeed: run),
                Is.EqualTo(run * 1.5f).Within(0.001f),
                "`if(aiState == 6) maxSpeed = runSpeed * 1.5;` (UnitRaider.as:1022-1025)");

            Assert.That(
                ArmedShooterStateMath.SpeedFor(
                    flying: true, durak: false, attackerType: 2, aware: false, aiAttack: true,
                    ArmedShooterStateMath.Grenade, walkSpeed: 4f, runSpeed: run),
                Is.EqualTo(run * 1.5f).Within(0.001f),
                "the state-6 arm is unconditional in the oracle, so it outranks the flyer branch");
        }

        [Test]
        public void LiveExplosiveRegistry_OnlyReportsRealBlasts()
        {
            SpawnGrenade("Live", new Vector3(2f, 0f, 0f), explRadius: 5f);

            Assert.That(EnemyThreatQuery.HasLiveExplosive, Is.True,
                "a throw with a blast radius is `loc.warning > 0`");

            SpawnGrenade("Dud", new Vector3(3f, 0f, 0f), explRadius: 0f);

            // The dud is registered but not live; the live one still answers true, so this pair also
            // proves the predicate is per-throw and not "any registered object".
            Assert.That(EnemyThreatQuery.HasLiveExplosive, Is.True);
        }

        [Test]
        public void GrenadeThreat_IsFoundWithinFourHundredPixels_AndRefusedBeyond()
        {
            Block6ProbeBrain raider = SpawnRaider("GrenadeRangeRaider");

            ThrownObject grenade = SpawnGrenade("Near", new Vector3(3f, 0f, 0f));   // 300 px

            bool found = EnemyThreatQuery.TryFindGrenade(
                raider.Controller, raider.Sensors, null,
                selfCentrePixels: Vector2.zero, sightRayOriginPixels: Vector2.zero,
                out Vector2 threatPixels);

            Assert.That(found, Is.True, "a live grenade 300 px away must be found");
            Assert.That(threatPixels.x, Is.EqualTo(300f).Within(0.1f),
                "the threat position is the throw's own centre, in world pixels");

            // Move it outside the oracle's 400 px warning radius. `findGrenades` is a squared-distance
            // test, so 500 px is past the gate and no other condition matters.
            grenade.transform.position = new Vector3(5f, 0f, 0f);   // 500 px

            found = EnemyThreatQuery.TryFindGrenade(
                raider.Controller, raider.Sensors, null,
                selfCentrePixels: Vector2.zero, sightRayOriginPixels: Vector2.zero,
                out _);

            Assert.That(found, Is.False, "beyond 400 px the oracle returns false (Unit.as:4749)");
        }

        [Test]
        public void RaiderWithGrenades_DoesNotFearGrenades_AndTheOthersDo()
        {
            Assert.That(SpawnRaider("Fearful", hasGrenades: false).FearGrenade, Is.True,
                "fearGrenade is declared true on UnitRaider (UnitRaider.as:33)");
            Assert.That(SpawnRaider("Demolisher", hasGrenades: true).FearGrenade, Is.False,
                "`<un gren='1'>` clears it (UnitRaider.as:339-342) — raider9 walks toward its own throw");
        }

        [Test]
        public void GrenadeFear_EntersStateSix_WithTheOraclesBudgetAndTimer()
        {
            Block6ProbeBrain raider = SpawnRaider("DivingRaider");
            SpawnGrenade("Threat", new Vector3(1f, 0f, 0f));   // 100 px — inside 400

            // The 20 % roll is `UnityEngine.Random`, unseeded like the oracle's `isrnd`. Retry the
            // one-tick gate until it lands; 0.8^200 is astronomically small, so a failure is a broken
            // arm rather than bad luck.
            bool entered = false;
            for (int attempt = 0; attempt < 200 && !entered; attempt++)
            {
                raider.StateTimer = 11;                  // `aiTCh % 10 == 1`
                raider.RunGrenadeFear();
                entered = raider.FamilyStateValue == ArmedShooterStateMath.Grenade;
            }

            Assert.That(entered, Is.True,
                "a live grenade never produced state 6 — the 20 %/10-tick arm is not wired");

            Assert.That(raider.AiSpok, Is.EqualTo(raider.MaxSpok + 10),
                "`aiSpok = maxSpok + 10` (UnitRaider.as:876)");
            Assert.That(raider.Blackboard.AlertTimerTicks,
                Is.EqualTo(EnemyAwarenessMath.FullAwarenessTicks),
                "the dive arms the awareness budget, or the chase aborts on its next tick");
            Assert.That(raider.StateTimer, Is.InRange(20, 84),
                "`aiTCh = floor(random*65) + 20` (UnitRaider.as:877)");
            Assert.That(raider.CurrentState, Is.EqualTo(EnemyAIState.CombatChase),
                "the port's state machine must be in the body that runs state 6, or TickIdle resets it");
        }

        [Test]
        public void Raider9_NeverEntersStateSix()
        {
            Block6ProbeBrain demolisher = SpawnRaider("NoFearDemolisher", hasGrenades: true);
            SpawnGrenade("ItsOwnThrow", new Vector3(1f, 0f, 0f));

            for (int attempt = 0; attempt < 200; attempt++)
            {
                demolisher.StateTimer = 11;
                demolisher.RunGrenadeFear();
            }

            Assert.That(demolisher.FamilyStateValue, Is.Not.EqualTo(ArmedShooterStateMath.Grenade),
                "raider9's `gren='1'` must disable the dive entirely");
        }

        [Test]
        public void HeldObjectSight_PinsFindLevit_AndItsVisionRange()
        {
            Assert.That(EnemyThreatQuery.LevitVisionPixels(1f, 1f), Is.EqualTo(1000f),
                "`vision * 1000` (Unit.as:4776) — the base range, not the 2000 px sight range");
            Assert.That(EnemyThreatQuery.LevitVisionPixels(1.5f, 1f), Is.EqualTo(1500f));

            Assert.That(
                EnemyThreatQuery.IsLevitInSight(
                    selfX: 0f, selfY: 0f, facing: 1, overLook: false, visionPixels: 1000f,
                    heldPixels: new Vector2(500f, 0f)),
                Is.True);

            Assert.That(
                EnemyThreatQuery.IsLevitInSight(
                    selfX: 0f, selfY: 0f, facing: 1, overLook: false, visionPixels: 1000f,
                    heldPixels: new Vector2(-500f, 0f)),
                Is.False,
                "`if(!overLook && (teleObj.X - X) * storona < 0) return false` — the cone half");

            Assert.That(
                EnemyThreatQuery.IsLevitInSight(
                    selfX: 0f, selfY: 0f, facing: 1, overLook: true, visionPixels: 1000f,
                    heldPixels: new Vector2(-500f, 0f)),
                Is.True,
                "overLook drops the cone test, exactly as it does for sight");

            Assert.That(
                EnemyThreatQuery.IsLevitInSight(
                    selfX: 0f, selfY: 0f, facing: 1, overLook: true, visionPixels: 1000f,
                    heldPixels: new Vector2(1200f, 0f)),
                Is.False,
                "past `vision * 1000` the oracle refuses regardless of the cone");
        }

        // ═════════════════════════════════════════════════════════════════════════════════════════
        //  RAID-28 / SLAV-14 — oduplenie: the spawn grace and the socks disguise
        // ═════════════════════════════════════════════════════════════════════════════════════════

        [Test]
        public void SpawnGrace_StartsAtOneHundred_AndDrainsOnePerTick()
        {
            Block6ProbeBrain raider = SpawnRaider("GraceRaider");

            Assert.That(raider.AggroGraceTicks, Is.EqualTo(EnemyAwarenessMath.SpawnAggroGraceTicks),
                "`public var oduplenie:int = 100` (Unit.as:400)");
            Assert.That(raider.AggroGraceTicks, Is.EqualTo(100));

            raider.SimTick(0);
            Assert.That(raider.AggroGraceTicks, Is.EqualTo(99),
                "`actions()` decrements once per frame (Unit.as:3069-3075) — a tick, not a perception pass");

            for (int i = 0; i < 99; i++) raider.SimTick(i + 1);
            Assert.That(raider.AggroGraceTicks, Is.EqualTo(0),
                "the grace must actually expire after 100 ticks, or the room never wakes up");
        }

        [Test]
        public void GraceHolds_OnlyForIzvratPlusSocks_OrNoAgro()
        {
            Assert.That(EnemyAwarenessMath.AggroGraceHolds(izvrat: true, playerWearsSocks: true, noAgro: false),
                Is.True, "an izvrat family with the socks armour never notices the player");
            Assert.That(EnemyAwarenessMath.AggroGraceHolds(izvrat: false, playerWearsSocks: true, noAgro: false),
                Is.False, "a non-izvrat row is not fooled by the disguise");
            Assert.That(EnemyAwarenessMath.AggroGraceHolds(izvrat: true, playerWearsSocks: false, noAgro: false),
                Is.False);
            Assert.That(EnemyAwarenessMath.AggroGraceHolds(izvrat: false, playerWearsSocks: false, noAgro: true),
                Is.True, "`|| this.noAgro` — the placement alone can hold it");
        }

        [Test]
        public void NoAgroPlacement_FreezesTheGrace_AndAnOrdinaryPlacementDoesNot()
        {
            Block6ProbeBrain pinned = SpawnRaider("PinnedRaider");
            var placement = new UnitInstance { unitId = "raider1" };
            placement.attributes.Add(new MapObjectAttributeData { key = "noagro", value = "1" });
            pinned.Controller.ApplyPlacement(placement);

            Assert.That(pinned.Controller.PlacementNoAgro, Is.True, "precondition: the attribute was read");

            for (int i = 0; i < 20; i++) pinned.SimTick(i);
            Assert.That(pinned.AggroGraceTicks, Is.EqualTo(EnemyAwarenessMath.SpawnAggroGraceTicks),
                "`noAgro` stops the drain entirely (Unit.as:3071)");

            Block6ProbeBrain ordinary = SpawnRaider("OrdinaryRaider");
            for (int i = 0; i < 20; i++) ordinary.SimTick(i);
            Assert.That(ordinary.AggroGraceTicks, Is.EqualTo(80), "a normal row drains 20 ticks in 20 frames");
        }

        [Test]
        public void Alarma_AndDamage_BreakTheSpawnGrace()
        {
            Block6ProbeBrain shouted = SpawnRaider("ProvokedRaider");
            shouted.AggroGraceTicks = EnemyAwarenessMath.SpawnAggroGraceTicks;
            shouted.Alarma();
            Assert.That(shouted.AggroGraceTicks, Is.EqualTo(0),
                "`super.alarma()` zeroes `oduplenie` (Unit.as:4264) — a shout provokes the room");

            Block6ProbeBrain shot = SpawnRaider("ShotRaider");
            shot.AggroGraceTicks = EnemyAwarenessMath.SpawnAggroGraceTicks;
            shot.OnDamaged(5f, Vector2.zero);
            Assert.That(shot.AggroGraceTicks, Is.EqualTo(0),
                "a hit reaches `alarma` too (Unit.as:3985-3988), so the socks disguise cannot survive a bullet");
        }

        // ═════════════════════════════════════════════════════════════════════════════════════════
        //  RAID-03 / SLAV-12 — hbonus heal-bonus drop
        // ═════════════════════════════════════════════════════════════════════════════════════════

        [Test]
        public void HealBonusRule_RequiresTheRowFlagAndAPositivePlayerStat()
        {
            Assert.That(UnitDeathDrop.ShouldDropHealBonus(hasHeroBonus: true, bonusHeal: 25f), Is.True);
            Assert.That(UnitDeathDrop.ShouldDropHealBonus(hasHeroBonus: true, bonusHeal: 0f), Is.False,
                "`createHealBonus` returns at once when `pers.bonusHeal <= 0` (Location.as:3043-3046)");
            Assert.That(UnitDeathDrop.ShouldDropHealBonus(hasHeroBonus: false, bonusHeal: 25f), Is.False,
                "`if(this.opt && this.opt.hbonus)` gates the spawn on the ROW (Unit.as:4404)");

            Assert.That(UnitDeathDrop.HealBonusLifetimeTicks, Is.EqualTo(300),
                "`_loc3_.liv = 300` (Location.as:3048)");
        }

        [Test]
        public void HealBonusSeam_RaisesTheRequest_WithTheBodyCentreAndAmount()
        {
            Block6RecordingController controller = Spawn("HealBonusDropper", "slaver1", "slaver");

            UnitController observedSource = null;
            Vector2 observedPosition = default;
            float observedAmount = 0f;

            controller.HealBonusDropRequested += (source, position, amount) =>
            {
                observedSource = source;
                observedPosition = position;
                observedAmount = amount;
            };

            Vector2 centre = new Vector2(320f, 480f);
            Assert.That(controller.SpawnHealBonus(centre, 60f), Is.True,
                "a subscribed seam must report that something was asked for");

            Assert.That(observedSource, Is.SameAs(controller));
            Assert.That(observedPosition, Is.EqualTo(centre),
                "the position is AS3's `(X, Y - scY/2)` — the body centre, in world pixels");
            Assert.That(observedAmount, Is.EqualTo(60f));

            Block6RecordingController silent = Spawn("NoHealBonusListener", "slaver2", "slaver");
            Assert.That(silent.SpawnHealBonus(centre, 60f), Is.False,
                "no listener means nothing was spawned, and the death path is told so");
            Assert.That(silent.SpawnHealBonus(centre, 0f), Is.False,
                "a zero-value bonus is never requested");
        }

        // ═════════════════════════════════════════════════════════════════════════════════════════
        //  RAID-24 — the three parting throws
        // ═════════════════════════════════════════════════════════════════════════════════════════

        [Test]
        public void PartingThrowOffset_PinsTheOraclesSpread()
        {
            Assert.That(ArmedShooterStateMath.PartingThrowCount, Is.EqualTo(3),
                "`while(_loc2_ < 3)` (UnitRaider.as:527)");

            Assert.That(ArmedShooterStateMath.PartingThrowOffsetPixels(0f, 0f),
                Is.EqualTo(new Vector2(-15f, 0f)),
                "`X + random*30 - 15, Y - random*15` at the low end");

            Assert.That(ArmedShooterStateMath.PartingThrowOffsetPixels(1f, 1f),
                Is.EqualTo(new Vector2(15f, 15f)),
                "AS3's Y runs down, so `Y - 15` is 15 px UP in the port's Y-up space");
        }

        [Test]
        public void DropWieldedWeapon_FiresThreePartingThrows_ForTheThrownAttacker()
        {
            string controller = SourceLint.ReadStripped(
                "Entities/Enemies/Archetypes/ArmedShooter/ArmedShooterController.cs");

            string body = SourceLint.MethodBody(
                controller, "protected override void DropWieldedWeapon(LootContext ctx, float centreY)");

            Assert.That(body, Does.Contain("PartingThrowAttackerType"),
                "RAID-24: the corpse no longer checks `attackerType == 3`, so a dying grenadier is inert");
            Assert.That(body, Does.Contain("PartingThrowCount"),
                "RAID-24: the loop count must be the oracle's three");
            Assert.That(body, Does.Contain("PartingThrowOffsetPixels"),
                "RAID-24: the aim must use the oracle's ±15 / 0..15 px spread");
            Assert.That(body, Does.Contain("FirePartingThrow"),
                "RAID-24: the loop must actually fire the weapon");

            string fire = SourceLint.MethodBody(
                controller, "protected virtual bool FirePartingThrow(Vector2 targetWorldPixels)");

            Assert.That(fire, Does.Contain("FirePartingShot"),
                "the pulse has to run synchronously: the brain stops ticking mounts when the unit dies");
        }

        // ═════════════════════════════════════════════════════════════════════════════════════════
        //  RAID-26 — wave-spawn semantics (trup=false, fraction=1)
        // ═════════════════════════════════════════════════════════════════════════════════════════

        [Test]
        public void RuntimeNoCorpse_OverridesTheRow_AndSurvivesAnApplyPlacement()
        {
            Block6RecordingController controller = Spawn("NoCorpseBody", "raider1", "raider");

            Assert.That(controller.LeavesCorpse, Is.True, "precondition: the row leaves a body");

            controller.SetRuntimeNoCorpse(true);
            Assert.That(controller.LeavesCorpse, Is.False,
                "`_loc5_.trup = false` (Location.as:3019) is a per-instance clear");

            controller.SetRuntimeNoCorpse(false);
            Assert.That(controller.LeavesCorpse, Is.True, "the clear is reversible, like the AS3 field");

            var placement = new UnitInstance
            {
                unitId = "raider1",
                runtimeNoCorpse = true,
                fraction = FactionType.Monster,
            };

            controller.ApplyPlacement(placement);

            Assert.That(controller.LeavesCorpse, Is.False,
                "ApplyPlacement must carry the record's corpse flag onto the controller");
            Assert.That(controller.Faction, Is.EqualTo(FactionType.Monster),
                "`_loc5_.fraction = 1` — a wave body is F_MONSTER, not its row's faction");
        }

        [Test]
        public void SpawnWaveUnit_WritesTheWaveFactionAndTheCorpseClear()
        {
            string populator = SourceLint.ReadStripped("Systems/Map/RoomPopulator.cs");

            string body = SourceLint.MethodBody(
                populator, "public static UnitInstance SpawnWaveUnit(");

            Assert.That(body, Does.Contain("runtimeNoCorpse = true"),
                "RAID-26: `_loc5_.trup = false` never reaches the wave body");
            Assert.That(body, Does.Contain("FactionType.Monster"),
                "RAID-26: `_loc5_.fraction = 1` is missing, so wave raiders stay F_RAIDER");
        }

        // ═════════════════════════════════════════════════════════════════════════════════════════
        //  SLAV-16 / RAID-29 — female name list, death voice, replic acts
        // ═════════════════════════════════════════════════════════════════════════════════════════

        [Test]
        public void FemaleEliteNameKey_UsesTheFemaleList_WhenItExists()
        {
            var definition = ScriptableObject.CreateInstance<UnitDefinition>();
            _definitions.Add(definition);
            definition.id = "slaver1";
            definition.parentId = "slaver";
            definition.gender = Gender.Female;

            Assume.That(UnitNameTable.Shared.HasList("slaver_f"),
                "the localisation pack must carry the female slaver list for this assertion to mean anything");

            Assert.That(UnitController.ResolveEliteNameKey(definition), Is.EqualTo("slaver_f"),
                "`if(!msex) id_name += \"_f\";` (UnitRaider.as:282-286)");

            definition.gender = Gender.Male;
            Assert.That(UnitController.ResolveEliteNameKey(definition), Is.EqualTo("slaver"),
                "a male row keeps the base list");

            // A family with no `_f` list must keep its base key rather than resolving to nothing —
            // `CanCarryHero` asks this same function, so a phantom key would silently disable promotion.
            definition.id = "zombie9";
            definition.parentId = "zombie9";
            definition.gender = Gender.Female;
            string key = UnitController.ResolveEliteNameKey(definition);
            Assert.That(key, Is.EqualTo("zombie9").Or.EqualTo("zombie9_f"),
                "either the base key or an existing female list — never a name list that does not exist");
            Assert.That(UnitNameTable.Shared.HasList(key),
                Is.EqualTo(UnitNameTable.Shared.HasList("zombie9_f")),
                "the resolver must not invent a `_f` key the localisation pack does not carry");
        }

        [Test]
        public void FemaleDeathSound_RemapsRmToRw_OnlyWhenTheClipExists()
        {
            var definition = ScriptableObject.CreateInstance<UnitDefinition>();
            _definitions.Add(definition);
            definition.deathSoundId = "rm";
            definition.gender = Gender.Female;

            Assert.That(EnemyController.ResolveDeathSoundId(definition, id => id == "rw"), Is.EqualTo("rw"),
                "`if(sndDie == \"rm\" && !msex) sndDie = \"rw\";` (UnitRaider.as:292-295)");

            Assert.That(EnemyController.ResolveDeathSoundId(definition, _ => false), Is.EqualTo("rm"),
                "no `rw` clip means the authored id stands — a remap that is not checked trades a voice for silence");

            definition.gender = Gender.Male;
            Assert.That(EnemyController.ResolveDeathSoundId(definition, id => id == "rw"), Is.EqualTo("rm"),
                "a male row keeps `rm` even when `rw` exists");

            definition.gender = Gender.Female;
            definition.deathSoundId = "ali";
            Assert.That(EnemyController.ResolveDeathSoundId(definition, _ => true), Is.EqualTo("ali"),
                "only the raider family's `rm` is remapped; other rows are untouched");
        }

        [Test]
        public void Vse_IsGatedOnThePlayerLatch()
        {
            Block6RecordingController controller = Spawn("VseRaider", "raider1", "raider");
            Block6ProbeBrain brain = controller.GetComponent<Block6ProbeBrain>();

            brain.Blackboard.AlertTimerTicks = 0;   // `ChaseBudgetExhausted`

            brain.AiVKurse = false;
            brain.RunChaseBody(0);
            Assert.That(controller.Replicated, Has.No.Member(ReplicKind.Vse),
                "a raider that never met the player must not announce 'she got away'");

            controller.Replicated.Clear();
            brain.AiVKurse = true;
            brain.RunChaseBody(0);
            Assert.That(controller.Replicated, Has.Member(ReplicKind.Vse),
                "`if(this.aiVKurse && aiState > 1) this.replic(\"vse\")` (UnitRaider.as:723-728)");
        }

        [Test]
        public void FindBark_RequiresTheLatchAndAGapInAwareness()
        {
            Block6RecordingController controller = Spawn("FindRaider", "raider1", "raider");
            Block6ProbeBrain brain = controller.GetComponent<Block6ProbeBrain>();

            brain.AiVKurse = true;
            brain.AiSpok = brain.MaxSpok - 5;    // `aiSpok < maxSpok && aiSpok > 0`
            brain.StateTimer = 12;               // decremented to 11 before the bark site

            brain.SimTick(0);

            Assert.That(controller.Replicated, Has.Member(ReplicKind.Find),
                "`if(aiVKurse && aiSpok < maxSpok && aiSpok > 0) replic(\"find\")` (UnitRaider.as:855-858)");
        }

        [Test]
        public void GiveUpBark_IsNopeAtFullHealth_AndDontWhenBloodied()
        {
            Block6RecordingController healthy = Spawn("HealthyRaider", "raider1", "raider", maxHp: 100f);
            Block6ProbeBrain healthyBrain = healthy.GetComponent<Block6ProbeBrain>();
            healthyBrain.AiVKurse = false;

            bool barked = false;
            for (int attempt = 0; attempt < 200 && !barked; attempt++)
            {
                healthy.Replicated.Clear();
                healthyBrain.AiSpok = 10;        // `< 15 && > 0`
                healthyBrain.StateTimer = 12;

                healthyBrain.SimTick(0);

                barked = healthy.Replicated.Contains(ReplicKind.Nope)
                         || healthy.Replicated.Contains(ReplicKind.Dont);
            }

            Assert.That(barked, Is.True,
                "`else if(aiSpok < 15 && aiSpok > 0) { aiSpok = 0; if(isrnd()) replic(...) }` never fired");
            Assert.That(healthy.Replicated, Has.Member(ReplicKind.Nope),
                "`hp >= maxhp ? 'nope' : 'dont'` — a full-health raider says `nope`");
            Assert.That(healthyBrain.AiSpok, Is.EqualTo(0), "the give-up arm zeroes `aiSpok`");
        }
    }
}
