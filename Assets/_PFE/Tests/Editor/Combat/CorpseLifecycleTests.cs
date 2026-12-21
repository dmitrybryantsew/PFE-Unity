using System.Collections.Generic;
using System.Reflection;
using Type = System.Type;
using NUnit.Framework;
using UnityEngine;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Enemies.Bosses;
using PFE.Entities.Units;
using PFE.Sim.State;
using PFE.Sim.Units;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Map.Rendering;

namespace PFE.Tests.Editor.Combat
{
    /// <summary>
    /// Pins AS3's <c>sost == 3</c> вЂ” a dead unit is a <b>body in the world</b>, not a no-op.
    ///
    /// <para><b>What was broken, so a future reader knows what these assertions are defending.</b>
    /// The port had no <c>sost</c> at all and used <c>IsAlive</c> as the stand-in for two different
    /// oracle states: <c>sost &gt;= 3</c> ("not a valid target") and <c>sost == 4</c> ("removed from
    /// the world"). Every damage source gated on it, so a corpse could not be damaged, could not be
    /// penetrated, and вЂ” because the projectile's stop path is unconditional вЂ” ate an unlimited
    /// number of rounds. The single predicate is now two: <see cref="UnitController.IsAlive"/> for
    /// behaviour and <see cref="UnitController.CanBeHit"/> for "may a round interact with this".
    /// See <c>docs/AUDIT_corpse_damage_and_piercing_2026-10-18.md</c>.</para>
    ///
    /// <para><b>Why these are EditMode tests and not pure math.</b> The overkill arithmetic is pinned
    /// separately in <see cref="CorpseDamageMathTests"/>; what is left here is the <i>state machine</i>
    /// вЂ” who leaves a body, what a body answers to a damage source, and when it stops answering. That
    /// lives on <c>UnitController</c>, so the fixture has to build one. <c>Awake</c>/<c>OnEnable</c> do
    /// not run for <c>AddComponent</c> in EditMode, which is why <see cref="UnitController.Initialize"/>
    /// is called explicitly and why the rigidbody and collider are added by hand: <c>Initialize</c>
    /// resolves them and dereferences the rigidbody without a null check.</para>
    /// </summary>
    [TestFixture]
    public class CorpseLifecycleTests
    {
        private GameObject _go;
        private TestUnit _unit;
        private UnitStats _stats;
        private UnitDefinition _definition;
        private Collider2D _collider;

        [SetUp]
        public void SetUp()
        {
            _go = new GameObject("CorpseLifecycleTestUnit");

            // Initialize() -> ResolvePhysicsComponents() writes _rb.bodyType unconditionally, so a
            // bare GameObject would throw in setup rather than in an assertion.
            _go.AddComponent<Rigidbody2D>();
            _collider = _go.AddComponent<BoxCollider2D>();

            _unit = _go.AddComponent<TestUnit>();

            _stats = new UnitStats(100f, 0f);

            _definition = ScriptableObject.CreateInstance<UnitDefinition>();
            _definition.bloodType = BloodType.Red;
            _definition.leavesCorpse = true;

            _unit.Initialize(_definition, _stats);
        }

        [TearDown]
        public void TearDown()
        {
            if (_go != null) Object.DestroyImmediate(_go);
            if (_definition != null) Object.DestroyImmediate(_definition);
        }

        /// <summary>
        /// A <c>UnitController</c> that can be driven without a scene: no loot table (so the drop path
        /// never reaches <c>AllData</c>), a death counter, and a switch for the player's game-over path.
        /// </summary>
        private sealed class TestUnit : UnitController
        {
            public int DeathCalls;
            public bool AsPlayer;

            public override bool IsPlayer => AsPlayer;

            // The loot path resolves through LootRuntime -> Resources/AllData, which is a different
            // subsystem with its own fixture. Dropping it here keeps a corpse test from failing on a
            // loot-table parse.
            protected override bool DropsLootOnDeath => false;

            protected override void OnDeath()
            {
                DeathCalls++;
                base.OnDeath();
            }
        }

        /// <summary>
        /// Kills the unit with exactly its max HP, so the death blow itself carries <b>zero</b> overkill
        /// (<c>Unit.as:3699</c>: <c>hp -= param1</c> lands on 0, not below it). That is the ordinary
        /// case: a body is left behind.
        /// </summary>
        private void KillUnit() => _unit.TakeDamage(_stats.MaxHp.Value);

        /// <summary>
        /// The corpse record this no-world fixture writes вЂ” the unit's local fallback slot, read the
        /// same way <c>UnitWorldCorpseTests</c> reads it.
        /// </summary>
        private static UnitCorpseData CorpseOf(UnitController unit)
        {
            FieldInfo field = typeof(UnitController).GetField(
                "_localCorpse", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(field, "the local fallback corpse record must exist");
            return (UnitCorpseData)field.GetValue(unit);
        }

        /// <summary>
        /// The raw overkill accumulator, bypassing the <see cref="UnitStats.Overkill"/> getter's
        /// positive-HP self-clear вЂ” the only way to prove a revive actually reset it.
        /// </summary>
        private static float RawOverkill(UnitStats stats)
        {
            FieldInfo field = typeof(UnitStats).GetField(
                "_overkill", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(field, "the overkill accumulator must exist");
            return (float)field.GetValue(stats);
        }

        private static Material DesintegrMaterialOf(UnitController unit)
        {
            FieldInfo field = typeof(UnitController).GetField(
                "_desintegrMaterial", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(field, "the per-body dissolve material field must exist");
            return (Material)field.GetValue(unit);
        }

        private static ZombieController CreateZombie(
            out GameObject go, out UnitStats stats, out ZombieBrain brain)
        {
            go = new GameObject("CorpseLifecycleZombie");
            var zombie = go.AddComponent<ZombieController>();
            brain = go.GetComponent<ZombieBrain>();
            stats = new UnitStats(100f, 0f);
            zombie.Initialize(null, stats);
            return zombie;
        }

        private void TickUntilRemoved()
        {
            for (int i = 0; i < CorpseDamageMath.DissolveFrames; i++)
            {
                _unit.TickCorpse();
            }
        }

        // в”Ђв”Ђ What a death leaves behind (Unit.as:4302-4368) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        /// <summary>
        /// <see cref="UnitController.Died"/> is the seam a room's death-script latch listens on
        /// (<c>AreaTriggerSystem.OnUnitDestroyed</c>, which is AS3 <c>die()</c>'s <c>runScript()</c> at
        /// <c>Unit.as:4392</c>). It has to be <b>once per death</b>: a death script is a cutscene вЂ”
        /// <c>megabossDie</c> fades the screen and <c>goto</c>s to another room вЂ” so a second raise
        /// replays it over the player.
        ///
        /// <para>The corpse hit is the case that would break it. AS3 re-enters <c>die()</c> on every hit
        /// that lands on a body (<c>:3713-3745</c>) and survives that because the tail is guarded by
        /// <c>lootIsDrop</c>; the port's equivalent guard is <c>_deathRaised</c>. If the event were
        /// raised outside that latch, every round into a corpse would restart the room's script.</para>
        /// </summary>
        [Test]
        public void Died_FiresOncePerDeath_AndNotOnAHitToTheBody()
        {
            int fired = 0;
            _unit.Died += _ => fired++;

            _unit.TakeDamage(40f);
            Assert.That(fired, Is.EqualTo(0),
                "a wounded unit has not died, so no death script may start");

            KillUnit();
            Assert.That(fired, Is.EqualTo(1),
                "the killing blow must raise Died exactly once вЂ” this is what starts `scrDie`");

            _unit.TakeDamage(10f);
            Assert.That(fired, Is.EqualTo(1),
                "a hit on the body re-enters die() in the oracle but its tail runs once; a second " +
                "raise here would replay the death script for every round that lands on the corpse");
        }

        [Test]
        public void Death_LeavesATargetableBody()
        {
            KillUnit();

            Assert.That(_unit.IsAlive, Is.False, "max HP of damage has to kill it");
            Assert.That(_unit.IsCorpse, Is.True, "trup defaults true, so an ordinary unit leaves a body");

            // THE assertion the whole fix hangs on. AS3's bullet filter tests `sost == 4` and nothing
            // else (Bullet.as:513); `sost == 3` passes it. While CanBeHit was IsAlive, every damage
            // source skipped the body entirely.
            Assert.That(_unit.CanBeHit, Is.True,
                "a corpse is sost == 3, which is inside the oracle's sost == 4 filter вЂ” a round must " +
                "still be able to hit it.");

            Assert.That(_unit.IsInWorld, Is.True, "sost < 4 вЂ” still in loc.units and still drawn");
        }

        [Test]
        public void Corpse_AccumulatesOverkill_ButStaysABody()
        {
            KillUnit();
            _unit.TakeDamage(60f);

            // AS3's hp is unclamped, so this would read -60 there. The port keeps the bar at 0 and
            // banks the part below the line separately вЂ” the two are equivalent for the only question
            // the code asks (`hp > -maxhp * 2`).
            Assert.That(_stats.CurrentHp.Value, Is.EqualTo(0f).Within(1e-3f),
                "the bar itself must not go negative; nothing in the port renders a negative HP");
            Assert.That(_stats.Overkill, Is.EqualTo(60f).Within(1e-3f),
                "every point of a hit on a body is body damage");

            Assert.That(_unit.IsCorpse, Is.True, "60 < 2 x 100, so the body is still there");
            Assert.That(_unit.CanBeHit, Is.True);
        }

        [Test]
        public void OverkillPastTwiceMaxHp_StartsTheDissolve()
        {
            KillUnit();
            _unit.TakeDamage(CorpseDamageMath.DestroyOverkillFactor * 100f);

            Assert.That(_stats.CorpseDestroyed, Is.True, "exactly 2 x maxhp reaches the threshold");

            // BloodType.Red, so die() takes `initBurn(4 + blood)` вЂ” a 40-frame burn, not an instant
            // removal. It is still a corpse on this frame, which is the part that looks like a bug
            // until you read Unit.as:4347-4353.
            Assert.That(_unit.IsCorpse, Is.True);
            Assert.That(_unit.IsCorpseRemoved, Is.False);
        }

        [Test]
        public void Dissolve_KeepsTheBodySolid_ThenRemovesIt()
        {
            KillUnit();
            _unit.TakeDamage(200f);

            int half = CorpseDamageMath.DissolveFrames / 2;
            for (int i = 0; i < half; i++) _unit.TickCorpse();

            // `initBurn` changes nothing about `sost` or `X1..X2` in the oracle: a burning body is
            // still solid and still shootable for its 40 frames.
            Assert.That(_unit.CanBeHit, Is.True, "a dissolving body is still sost == 3");
            Assert.That(_collider.enabled, Is.True, "and it is still a physics body");

            for (int i = half; i < CorpseDamageMath.DissolveFrames; i++) _unit.TickCorpse();

            // Unit.as:1839-1843 вЂ” `burn.vse` true -> exterminate().
            Assert.That(_unit.IsCorpseRemoved, Is.True);
            Assert.That(_unit.CanBeHit, Is.False, "sost == 4 is the state every damage filter excludes");
            Assert.That(_unit.IsInWorld, Is.False);
            Assert.That(_collider.enabled, Is.False,
                "exterminate() -> loc.remObj(this); the port has no unit list, so the collider going " +
                "off is what 'removed' means here.");
        }

        [Test]
        public void BloodlessBody_IsRemovedTheFrameItIsDestroyed()
        {
            _definition.bloodType = BloodType.None;

            KillUnit();
            _unit.TakeDamage(200f);

            // `trup && blood > 0` fails, so die() falls through to `expl(); exterminate()` вЂ” no burn,
            // no 40 frames, gone on the spot.
            Assert.That(_unit.IsCorpseRemoved, Is.True);
            Assert.That(_unit.CanBeHit, Is.False);
        }

        [Test]
        public void UnitThatLeavesNoCorpse_IsRemovedAtDeath()
        {
            // `trup='0'` вЂ” rat, tarakan, ant (AllData.as). AS3: expl(); exterminate() on the death
            // blow itself, with no body and no death row.
            _definition.leavesCorpse = false;

            KillUnit();

            Assert.That(_unit.IsCorpse, Is.False, "there is no body to shoot");
            Assert.That(_unit.IsCorpseRemoved, Is.True);
            Assert.That(_unit.CanBeHit, Is.False);
        }

        [Test]
        public void PlayerLeavesNoCorpse_AndKeepsItsCollider()
        {
            _unit.AsPlayer = true;

            KillUnit();

            // UnitPlayer.die() is the game-over path, not a body. This is also the trap the fix had
            // to avoid in the other direction: ApplyCorpseDamage must not treat "dead but not a body"
            // as a corpse, or a stray round after death would disable the player's collider.
            Assert.That(_unit.IsCorpse, Is.False);
            Assert.That(_unit.IsCorpseRemoved, Is.False, "the player's death is not an extermination");
            Assert.That(_unit.CanBeHit, Is.False, "and nothing may hit a dead player");
            Assert.That(_collider.enabled, Is.True);
        }

        // в”Ђв”Ђ The once-only death reaction (latent bug the fix would have activated) в”Ђв”Ђ

        [Test]
        public void OnDeath_IsRaisedOnce_AcrossManyCorpseHits()
        {
            KillUnit();
            Assert.That(_unit.DeathCalls, Is.EqualTo(1));

            // AS3 re-enters die() on every hit that lands on a corpse (Unit.as:3713-3745). The port's
            // OnDeath awards XP with no guard of its own вЂ” loot was guarded by `_lootDropped`, the XP
            // award was not вЂ” so enabling corpse damage without this latch would have paid the player
            // again for every round that hit a body.
            for (int i = 0; i < 10; i++) _unit.TakeDamage(5f);

            Assert.That(_unit.DeathCalls, Is.EqualTo(1),
                "a body that re-raises death re-awards XP on every hit");
            Assert.That(_unit.IsCorpse, Is.True, "50 overkill is well under the 200 threshold");
        }

        // в”Ђв”Ђ The resolved-outcome path (what DamageSystem actually calls) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void ApplyDamage_OnACorpse_SpendsOnlyTheHpHalf()
        {
            KillUnit();

            bool broke = _unit.ApplyDamage(new DamageOutcome(
                hpDamage: 60f,
                armourIntegrityDamage: 25f,
                armourBroke: true));

            Assert.That(broke, Is.False, "a body has no armour left to break");
            Assert.That(_stats.Overkill, Is.EqualTo(60f).Within(1e-3f),
                "only HpDamage reaches a corpse; re-running the wear path would write condition onto " +
                "an item the body is no longer holding");
        }

        // в”Ђв”Ђ Post-death hits re-enter die() with the hit's own damage type (Unit.as:3713-3745) в”Ђв”Ђ

        [TestCase(DamageType.Plasma)]
        [TestCase(DamageType.Acid)]
        public void CorpseHit_WithPlasmaOrAcid_StartsPlasmaDissolveImmediately(DamageType type)
        {
            KillUnit();
            Assert.That(_stats.Overkill, Is.EqualTo(0f).Within(1e-3f), "precondition: no overkill yet");
            Assert.That(CorpseOf(_unit).State, Is.EqualTo(CorpseState.Corpse));

            _unit.TakeDamage(10f, type);

            UnitCorpseData record = CorpseOf(_unit);
            Assert.That(record.State, Is.EqualTo(CorpseState.Dissolving),
                "plasma/acid dissolves unconditionally вЂ” no 2x maxhp overkill is needed");
            Assert.That(record.Tip, Is.EqualTo(DesintegrTip.Plasma));
            Assert.That(record.LastDamageType, Is.EqualTo(type));
            Assert.That(_unit.IsCorpse, Is.True);
            Assert.That(_unit.IsCorpseRemoved, Is.False);
        }

        [Test]
        public void CorpseHit_WithCryo_StartsCryoDissolveImmediately()
        {
            KillUnit();
            _unit.TakeDamage(10f, DamageType.Cryo);

            UnitCorpseData record = CorpseOf(_unit);
            Assert.That(record.State, Is.EqualTo(CorpseState.Dissolving));
            Assert.That(record.Tip, Is.EqualTo(DesintegrTip.Cryo));
            Assert.That(record.LastDamageType, Is.EqualTo(DamageType.Cryo));
        }

        [Test]
        public void CorpseHit_ThroughResolvedOutcome_CarriesTheOutcomeDamageType()
        {
            KillUnit();

            _unit.ApplyDamage(new DamageOutcome(hpDamage: 10f, damageType: DamageType.Plasma));

            UnitCorpseData record = CorpseOf(_unit);
            Assert.That(record.State, Is.EqualTo(CorpseState.Dissolving));
            Assert.That(record.Tip, Is.EqualTo(DesintegrTip.Plasma));
            Assert.That(record.LastDamageType, Is.EqualTo(DamageType.Plasma));
        }

        [TestCase(DamageType.Plasma, DesintegrTip.Plasma)]
        [TestCase(DamageType.Acid, DesintegrTip.Plasma)]
        [TestCase(DamageType.Cryo, DesintegrTip.Cryo)]
        public void BloodlessCorpse_WithElementalHit_EntersDissolving_NotRemoved(
            DamageType type, DesintegrTip expectedTip)
        {
            _definition.bloodType = BloodType.None;
            KillUnit();

            _unit.TakeDamage(10f, type);

            UnitCorpseData record = CorpseOf(_unit);
            Assert.That(record.State, Is.EqualTo(CorpseState.Dissolving),
                "the damage-type arm outranks the bloodless destroy arm вЂ” a plasma/acid/cryo hit " +
                "starts the dissolve instead of exterminating the body");
            Assert.That(record.Tip, Is.EqualTo(expectedTip));
            Assert.That(_unit.IsCorpseRemoved, Is.False);
        }

        [Test]
        public void CorpseHit_WithPhysicalBullet_StaysCorpseUntilTwiceMaxHp_ThenUsesBloodPreset()
        {
            KillUnit();

            _unit.TakeDamage(100f, DamageType.PhysicalBullet);
            Assert.That(CorpseOf(_unit).State, Is.EqualTo(CorpseState.Corpse),
                "a bullet has no damage-type tip, so only overkill can destroy the body");
            Assert.That(CorpseOf(_unit).Tip, Is.EqualTo(DesintegrTip.None));
            Assert.That(_unit.IsCorpse, Is.True);

            _unit.TakeDamage(100f, DamageType.PhysicalBullet);
            Assert.That(CorpseOf(_unit).State, Is.EqualTo(CorpseState.Dissolving));
            Assert.That(CorpseOf(_unit).Tip, Is.EqualTo(DesintegrTip.BloodRed),
                "at 2x maxhp the blood-colour arm picks 4 + blood");
        }

        [Test]
        public void CorpseHit_WithFire_StaysCorpseBelowThreeTimesMaxHp()
        {
            KillUnit();

            _unit.TakeDamage(100f, DamageType.Fire);

            Assert.That(CorpseOf(_unit).State, Is.EqualTo(CorpseState.Corpse),
                "fire below 3x maxhp does not burn; 100 is also below the 2x destroy threshold");
            Assert.That(CorpseOf(_unit).Tip, Is.EqualTo(DesintegrTip.None));
        }

        [Test]
        public void CorpseHit_WithHeavyFire_CrossingThreeTimesMaxHp_StartsBurnNotBlood()
        {
            KillUnit();

            _unit.TakeDamage(300f, DamageType.Fire);

            UnitCorpseData record = CorpseOf(_unit);
            Assert.That(record.State, Is.EqualTo(CorpseState.Dissolving));
            Assert.That(record.Tip, Is.EqualTo(DesintegrTip.Burn),
                "the damage-type arm outranks the blood-colour arm even though 3x maxhp is past 2x");
        }

        [Test]
        public void CorpseHit_WithFire_AtTwiceMaxHp_FallsThroughToBloodPreset()
        {
            KillUnit();

            _unit.TakeDamage(200f, DamageType.Fire);

            UnitCorpseData record = CorpseOf(_unit);
            Assert.That(record.State, Is.EqualTo(CorpseState.Dissolving));
            Assert.That(record.Tip, Is.EqualTo(DesintegrTip.BloodRed),
                "fire only asks for a burn at 3x; at 2x the overkill blood arm is what destroys the body");
        }

        [Test]
        public void DissolvingCorpse_IsNotRestartedOrRetippedByAnotherDamageType()
        {
            KillUnit();
            _unit.TakeDamage(10f, DamageType.Plasma);
            Assert.That(CorpseOf(_unit).State, Is.EqualTo(CorpseState.Dissolving));

            _unit.TickCorpse();
            _unit.TickCorpse();
            Assert.That(CorpseOf(_unit).DissolveFrames, Is.EqualTo(2f).Within(1e-3f));

            _unit.TakeDamage(500f, DamageType.Cryo);

            UnitCorpseData record = CorpseOf(_unit);
            Assert.That(record.State, Is.EqualTo(CorpseState.Dissolving));
            Assert.That(record.Tip, Is.EqualTo(DesintegrTip.Plasma),
                "the already-running dissolve keeps its preset вЂ” a later weapon type cannot switch it");
            Assert.That(record.DissolveFrames, Is.EqualTo(2f).Within(1e-3f),
                "the dissolve must not restart");
            Assert.That(record.LastDamageType, Is.EqualTo(DamageType.Plasma),
                "the dissolving guard leaves the record alone");
            Assert.That(_stats.Overkill, Is.EqualTo(510f).Within(1e-3f),
                "the hit still banks overkill on the body");
        }

        [Test]
        public void LivingPlasmaHit_ThenUntypedLethalBlow_DoesNotInheritPlasma()
        {
            _unit.ApplyDamage(new DamageOutcome(hpDamage: 30f, damageType: DamageType.Plasma));
            Assert.That(CorpseOf(_unit).LastDamageType, Is.EqualTo(DamageType.Plasma),
                "precondition: the living hit recorded Plasma");

            _unit.TakeDamage(200f);

            UnitCorpseData record = CorpseOf(_unit);
            Assert.That(_unit.IsAlive, Is.False);
            Assert.That(record.State, Is.EqualTo(CorpseState.Corpse),
                "an untyped killing blow is a bullet-equivalent hit and must not inherit the earlier Plasma");
            Assert.That(record.Tip, Is.EqualTo(DesintegrTip.None));
            Assert.That(record.LastDamageType, Is.EqualTo(DamageType.PhysicalBullet));
        }

        [Test]
        public void TypedKillingBlow_OnALivingUnit_StartsTheTypedDissolveOnDeath()
        {
            _unit.TakeDamage(100f, DamageType.Cryo);

            Assert.That(_unit.IsAlive, Is.False);
            UnitCorpseData record = CorpseOf(_unit);
            Assert.That(record.State, Is.EqualTo(CorpseState.Dissolving));
            Assert.That(record.Tip, Is.EqualTo(DesintegrTip.Cryo));
        }

        [TestCase(DamageType.Plasma, DesintegrTip.Plasma)]
        [TestCase(DamageType.Cryo, DesintegrTip.Cryo)]
        public void Phoenix_KilledByTypedApplyDamage_DissolvesWithThatPreset(
            DamageType damageType, DesintegrTip expectedTip)
        {
            var go = new GameObject("CorpseLifecyclePhoenix");
            UnitDefinition definition = ScriptableObject.CreateInstance<UnitDefinition>();
            try
            {
                var phoenix = go.AddComponent<FlyerController>();
                definition.id = "phoenix";
                definition.bloodType = BloodType.Red;
                definition.leavesCorpse = true;
                phoenix.Initialize(definition, new UnitStats(500f, 100f));

                bool broke = phoenix.ApplyDamage(new DamageOutcome(hpDamage: 1f, damageType: damageType));

                Assert.That(phoenix.IsAlive, Is.False, "the phoenix still dies to a single typed hit");
                Assert.That(broke, Is.False, "the one-shot kill breaks no armour");
                UnitCorpseData record = CorpseOf(phoenix);
                Assert.That(record.State, Is.EqualTo(CorpseState.Dissolving));
                Assert.That(record.Tip, Is.EqualTo(expectedTip));
                Assert.That(record.LastDamageType, Is.EqualTo(damageType));
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(definition);
            }
        }

        // в”Ђв”Ђ Getting back up (boss second life, zombie resurrect) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void ReviveFromCorpse_UndoesTheRemoval()
        {
            KillUnit();
            _unit.TakeDamage(200f);
            TickUntilRemoved();

            Assert.That(_unit.CanBeHit, Is.False, "precondition: the body is gone");

            // The order the two real callers use (UnitZombie.as:495-524, UnitBossNecr.as:571-584):
            // write HP, then put the unit back. Heal pays the overkill debt before the bar, so 400
            // clears 200 of grave and fills the 100-point bar.
            _stats.Heal(400f);
            Assert.That(_stats.CurrentHp.Value, Is.EqualTo(100f).Within(1e-3f));
            Assert.That(_stats.CorpseDestroyed, Is.False,
                "Overkill clears itself once HP is positive, so no revive caller has to reset it");

            _unit.ReviveFromCorpse();

            Assert.That(_unit.IsAlive, Is.True);
            Assert.That(_unit.CanBeHit, Is.True,
                "a revive that only wrote HP would leave an invisible, intangible unit that every " +
                "damage source skips вЂ” the same bug as the corpse, one state over");
            Assert.That(_collider.enabled, Is.True);
            Assert.That(_unit.IsInWorld, Is.True);
        }

        [Test]
        public void ReviveFromCorpse_IsANoOpOnALivingUnit()
        {
            // Guards the guard: the method early-returns on CorpseState.None, so calling it from a
            // spawn path cannot resurrect-enable something that was never dead.
            _unit.ReviveFromCorpse();

            Assert.That(_unit.IsAlive, Is.True);
            Assert.That(_unit.IsCorpse, Is.False);
            Assert.That(_collider.enabled, Is.True);
        }

        // в”Ђв”Ђ Fix 3: revive resets, no mid-dissolve resurrection, shader-less tip reset в”Ђв”Ђ

        [Test]
        public void ReviveFromCorpse_ClearsDeathLatchAndOverkill_SoASecondDeathRaisesAndLeavesABody()
        {
            int died = 0;
            _unit.Died += _ => died++;

            KillUnit();
            _unit.TakeDamage(150f);
            Assert.That(died, Is.EqualTo(1), "precondition: the first death raised Died once");
            Assert.That(CorpseOf(_unit).State, Is.EqualTo(CorpseState.Corpse));
            Assert.That(RawOverkill(_stats), Is.EqualTo(150f).Within(1e-3f),
                "precondition: the first body carries 150 overkill");

            // The order ZombieController.Resurrect uses: write HP, then put the unit back on its feet.
            _stats.CurrentHp.Value = _stats.MaxHp.Value;
            _unit.ReviveFromCorpse();

            Assert.That(_unit.IsAlive, Is.True);
            Assert.That(CorpseOf(_unit).State, Is.EqualTo(CorpseState.None));
            Assert.That(RawOverkill(_stats), Is.EqualTo(0f).Within(1e-3f),
                "reviving must clear the stored overkill before any getter read");

            // Second death: 160 damage takes the 100 HP and adds 60 overkill. With the stale 150
            // still banked, the sum (210) crosses the 2x maxhp destroy threshold and the body would
            // be burnt/removed instead of becoming a corpse. The latch would also swallow the raise.
            _unit.TakeDamage(160f);

            Assert.That(died, Is.EqualTo(2),
                "the second lethal blow must raise Died вЂ” a stale death latch hides it");
            Assert.That(CorpseOf(_unit).State, Is.EqualTo(CorpseState.Corpse),
                "the second death must leave an ordinary corpse, not inherit the first body's overkill");
            Assert.That(RawOverkill(_stats), Is.EqualTo(60f).Within(1e-3f),
                "only the second death's own overkill is banked");

            // Subsequent corpse hits must still work against the new body.
            _unit.TakeDamage(10f);
            Assert.That(RawOverkill(_stats), Is.EqualTo(70f).Within(1e-3f));
            Assert.That(CorpseOf(_unit).State, Is.EqualTo(CorpseState.Corpse));
            Assert.That(died, Is.EqualTo(2), "a corpse hit must not re-raise Died");
        }

        [Test]
        public void ReviveFromCorpse_ClearsTheDissolveTip_WithoutADissolveMaterial()
        {
            _unit.TakeDamage(100f, DamageType.Cryo);

            UnitCorpseData before = CorpseOf(_unit);
            Assert.That(before.State, Is.EqualTo(CorpseState.Dissolving));
            Assert.That(before.Tip, Is.EqualTo(DesintegrTip.Cryo));
            Assert.That(DesintegrMaterialOf(_unit), Is.Null,
                "fixture precondition: this headless unit never allocated a dissolve material");

            _stats.CurrentHp.Value = _stats.MaxHp.Value;
            _unit.ReviveFromCorpse();

            UnitCorpseData after = CorpseOf(_unit);
            Assert.That(after.State, Is.EqualTo(CorpseState.None));
            Assert.That(after.Tip, Is.EqualTo(DesintegrTip.None),
                "ReleaseDesintegrMaterial must clear the tip even when there is no material to release");
            Assert.That(_unit.IsDissolvingCorpse, Is.False);
        }

        [Test]
        public void ExterminateCorpse_ClearsTheDissolveTip_WithoutADissolveMaterial()
        {
            _unit.TakeDamage(100f, DamageType.Plasma);
            Assert.That(CorpseOf(_unit).State, Is.EqualTo(CorpseState.Dissolving));
            Assert.That(CorpseOf(_unit).Tip, Is.EqualTo(DesintegrTip.Plasma));
            Assert.That(DesintegrMaterialOf(_unit), Is.Null,
                "fixture precondition: this headless unit never allocated a dissolve material");

            TickUntilRemoved();

            UnitCorpseData record = CorpseOf(_unit);
            Assert.That(record.State, Is.EqualTo(CorpseState.Removed));
            Assert.That(record.Tip, Is.EqualTo(DesintegrTip.None),
                "removal calls ReleaseDesintegrMaterial, which must clear the preset even with no material");
        }

        [Test]
        public void Zombie_RevivesThenDiesASecondTime_EntersCorpseAgain()
        {
            GameObject go = null;
            try
            {
                ZombieController zombie = CreateZombie(out go, out UnitStats stats, out ZombieBrain brain);
                Assert.IsNotNull(brain, "RequireComponent must add the ZombieBrain");
                zombie.SetCanResurrect(true, timer: 2);

                int died = 0;
                zombie.Died += _ => died++;

                zombie.TakeDamage(100f);
                Assert.That(zombie.IsAlive, Is.False);
                Assert.That(died, Is.EqualTo(1));
                Assert.That(CorpseOf(zombie).State, Is.EqualTo(CorpseState.Corpse));

                zombie.Resurrect();
                Assert.That(zombie.IsAlive, Is.True);
                Assert.That(CorpseOf(zombie).State, Is.EqualTo(CorpseState.None));

                zombie.TakeDamage(100f);
                Assert.That(zombie.IsAlive, Is.False);
                Assert.That(died, Is.EqualTo(2),
                    "the second death must raise Died вЂ” ReviveFromCorpse must clear the death latch");
                Assert.That(CorpseOf(zombie).State, Is.EqualTo(CorpseState.Corpse),
                    "the second death must enter a fresh corpse");
                Assert.That(zombie.CanBeHit, Is.True);

                zombie.TakeDamage(25f);
                Assert.That(CorpseOf(zombie).State, Is.EqualTo(CorpseState.Corpse));
                Assert.That(stats.Overkill, Is.EqualTo(25f).Within(1e-3f),
                    "a corpse hit on the new body must still bank overkill");
                Assert.That(died, Is.EqualTo(2));
            }
            finally
            {
                if (go != null) Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void Zombie_ReviveClearsOverkill_SoFireOnSecondDeathDoesNotBurnEarly()
        {
            GameObject go = null;
            try
            {
                ZombieController zombie = CreateZombie(out go, out UnitStats stats, out _);
                zombie.SetCanResurrect(true, timer: 2);

                // 250 damage against 100 max HP leaves 150 overkill and still an ordinary corpse
                // (150 < 2 x 100), so the revival path is reachable.
                zombie.TakeDamage(250f);
                Assert.That(zombie.IsAlive, Is.False);
                Assert.That(CorpseOf(zombie).State, Is.EqualTo(CorpseState.Corpse));
                Assert.That(RawOverkill(stats), Is.EqualTo(150f).Within(1e-3f));

                zombie.Resurrect();
                Assert.That(zombie.IsAlive, Is.True);
                Assert.That(RawOverkill(stats), Is.EqualTo(0f).Within(1e-3f),
                    "ReviveFromCorpse must call ResetOverkill, not rely on a getter read that never happens");

                // Second death: another 250 leaves 150 overkill. If the first death's 150 were still
                // banked, the total 300 would equal 3 x maxhp and Fire would start a Burn dissolve.
                zombie.TakeDamage(250f, DamageType.Fire);
                Assert.That(RawOverkill(stats), Is.EqualTo(150f).Within(1e-3f),
                    "only this death's overkill is banked");
                Assert.That(stats.CorpseDestroyed, Is.False,
                    "150 overkill is below the 2x maxhp destroy threshold");
                Assert.That(CorpseOf(zombie).State, Is.EqualTo(CorpseState.Corpse),
                    "a stale 150 from the first death would push fire to 3x maxhp and burn the body");
                Assert.That(CorpseOf(zombie).Tip, Is.EqualTo(DesintegrTip.None),
                    "no dissolve preset should have been chosen");
            }
            finally
            {
                if (go != null) Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void Zombie_InDissolvingCorpse_DoesNotResurrect_AndCountdownDoesNotRun()
        {
            GameObject go = null;
            try
            {
                ZombieController zombie = CreateZombie(out go, out UnitStats stats, out ZombieBrain brain);
                zombie.SetCanResurrect(true, timer: 2);

                zombie.TakeDamage(100f, DamageType.Plasma);
                Assert.That(zombie.IsAlive, Is.False);
                Assert.That(CorpseOf(zombie).State, Is.EqualTo(CorpseState.Dissolving));
                Assert.That(zombie.IsDissolvingCorpse, Is.True);

                int timer = zombie.ResurrectTimer;
                for (int tick = 0; tick < 5; tick++)
                {
                    brain.SimTick(tick + 1);
                    zombie.UpdateResurrectTick();
                }

                Assert.That(zombie.IsAlive, Is.False,
                    "a zombie burning in a dissolve must not stand back up");
                Assert.That(zombie.ResurrectTimer, Is.EqualTo(timer),
                    "the resurrection countdown must not advance while dissolving");
                Assert.That(CorpseOf(zombie).State, Is.EqualTo(CorpseState.Dissolving));

                zombie.Resurrect();
                Assert.That(zombie.IsAlive, Is.False,
                    "Resurrect() must be a no-op while the corpse is dissolving");
                Assert.That(stats.CurrentHp.Value, Is.EqualTo(0f).Within(1e-3f),
                    "the guarded Resurrect must not write HP");
                Assert.That(CorpseOf(zombie).State, Is.EqualTo(CorpseState.Dissolving));
            }
            finally
            {
                if (go != null) Object.DestroyImmediate(go);
            }
        }

        /// <summary>
        /// A zombie whose body has been dissolved away must stay gone. The brain is never unregistered
        /// on death, so `EnemyBrain.SimTick`'s Dead branch keeps calling `UpdateAnimation`, and
        /// `ZombieBrain.UpdateAnimation` re-asserts `SetVisible(_currentState != Buried)` every tick.
        /// `Dead` is not `Buried`, so that call un-hid the body one tick after `ExterminateCorpse` hid
        /// it вЂ” the reported "the ghoul disintegrates and then its corpse reappears".
        /// </summary>
        [Test]
        public void Zombie_RemovedCorpse_StaysHiddenAfterABrainTick()
        {
            GameObject go = null;
            try
            {
                ZombieController zombie = CreateZombie(out go, out UnitStats stats, out ZombieBrain brain);

                // A plasma kill picks the dissolve arm, so the body is burned away rather than left
                // as an ordinary corpse.
                zombie.TakeDamage(100f, DamageType.Plasma);
                Assert.That(zombie.IsAlive, Is.False);
                Assert.That(CorpseOf(zombie).State, Is.EqualTo(CorpseState.Dissolving),
                    "precondition: a plasma death starts a dissolve");

                for (int i = 0; i < CorpseDamageMath.DissolveFrames; i++)
                {
                    zombie.TickCorpse();
                }

                Assert.That(CorpseOf(zombie).State, Is.EqualTo(CorpseState.Removed),
                    "precondition: the dissolve ran to completion and removed the body");
                Assert.That(zombie.IsVisible, Is.False,
                    "precondition: ExterminateCorpse hides the body");

                brain.SimTick(1);

                Assert.That(zombie.IsVisible, Is.False,
                    "a removed corpse must not be shown again by the brain's visibility re-assert");
                Assert.That(CorpseOf(zombie).State, Is.EqualTo(CorpseState.Removed),
                    "the brain tick must not resurrect the corpse state either");
            }
            finally
            {
                if (go != null) Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void Boss_SecondLifeRevive_ClearsStaleOverkill()
        {
            var go = new GameObject("CorpseLifecycleBoss");
            try
            {
                var boss = go.AddComponent<BossNecrController>();
                var brain = go.GetComponent<BossNecrBrain>();
                var stats = new UnitStats(100f, 0f);
                boss.Initialize(null, stats);

                // Alert keeps the revive's CombatChase transition from firing a death-alarm shout at
                // whatever else happens to be in the edit-mode scene.
                brain.SetState(EnemyAIState.Alert);

                boss.TakeDamage(150f);

                Assert.That(boss.IsAlive, Is.True, "BossNecr's first death must revive into phase 2");
                Assert.That(stats.CurrentHp.Value, Is.EqualTo(BossNecrRules.HpAfterRevive(100f)).Within(1e-3f));
                Assert.That(RawOverkill(stats), Is.EqualTo(0f).Within(1e-3f),
                    "the second-life revive must clear the first death's 50 overkill");
                Assert.That(CorpseOf(boss).State, Is.EqualTo(CorpseState.None));
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }
    }

    [TestFixture]
    public sealed class StealthAlphaAndDeathCleanupTests
    {
        private sealed class TestUnit : UnitController
        {
            protected override bool DropsLootOnDeath => false;
        }

        private readonly List<Object> _cleanup = new List<Object>();
        private GameObject _root;
        private TestUnit _unit;
        private UnitStats _stats;
        private UnitDefinition _definition;
        private SpriteRenderer _renderer;

        [SetUp]
        public void SetUp()
        {
            SimAuthorityContext.Reset();

            _root = new GameObject("StealthAlphaTestUnit");
            _cleanup.Add(_root);
            _root.AddComponent<Rigidbody2D>();
            _root.AddComponent<BoxCollider2D>();

            var visual = new GameObject("Visual");
            visual.transform.SetParent(_root.transform, false);
            _renderer = visual.AddComponent<SpriteRenderer>();
            _renderer.color = Color.white;

            _unit = _root.AddComponent<TestUnit>();
            _definition = ScriptableObject.CreateInstance<UnitDefinition>();
            _definition.bloodType = BloodType.Red;
            _definition.leavesCorpse = true;
            _cleanup.Add(_definition);
            _stats = new UnitStats(100f, 100f);

            _unit.SetVisualRenderer(_renderer);
            _unit.Initialize(_definition, _stats);
        }

        [TearDown]
        public void TearDown()
        {
            for (int i = _cleanup.Count - 1; i >= 0; i--)
            {
                if (_cleanup[i] != null) Object.DestroyImmediate(_cleanup[i]);
            }
            _cleanup.Clear();
            SimAuthorityContext.Reset();
        }

        private static FieldInfo FieldOf(Type type, string name)
        {
            FieldInfo field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field, "Missing private field " + type.Name + "." + name);
            return field;
        }

        private static T GetPrivate<T>(Type type, object target, string name)
            => (T)FieldOf(type, name).GetValue(target);

        private static void SetPrivate(Type type, object target, string name, object value)
            => FieldOf(type, name).SetValue(target, value);

        private static void InvokePrivate(Type type, object target, string name, params object[] args)
        {
            MethodInfo method = type.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(method, "Missing private method " + type.Name + "." + name);
            method.Invoke(target, args);
        }

        [Test]
        public void SetStealthAlpha_RestoresRendererAlphaToOne()
        {
            _unit.SetStealthAlpha(0.2f);
            Assert.AreEqual(0.2f, _unit.StealthAlpha, 1e-4f);
            Assert.AreEqual(0.2f, _renderer.color.a, 1e-4f);

            _unit.SetStealthAlpha(1f);
            Assert.AreEqual(1f, _unit.StealthAlpha, 1e-4f);
            Assert.AreEqual(1f, _renderer.color.a, 1e-4f,
                "restoring stealth alpha to 1 must write alpha 1 back onto the renderer");
        }

        [Test]
        public void SetStealthAlphaAtFull_DoesNotClobberUnrelatedRendererAlpha()
        {
            _renderer.color = new Color(1f, 0.5f, 0.25f, 0.4f);
            _unit.SetStealthAlpha(1f);

            Assert.AreEqual(0.4f, _renderer.color.a, 1e-4f,
                "full stealth alpha with no fade applied must remain a no-op");
        }

        [Test]
        public void SetStealthAlpha_OnDeadUnit_StaysOpaque()
        {
            _unit.SetStealthAlpha(0.2f);
            _unit.TakeDamage(100f);
            Assert.IsFalse(_unit.IsAlive);

            _unit.SetStealthAlpha(0.1f);

            Assert.AreEqual(1f, _unit.StealthAlpha, 1e-4f, "a corpse must not be cloaked");
            Assert.AreEqual(1f, _renderer.color.a, 1e-4f);
        }

        [Test]
        public void OnDeath_ClearsTelekinesisGlow()
        {
            Color baseColor = _renderer.color;
            _unit.SetTelekinesisGlow(true);
            Assert.IsTrue(_unit.IsTelekinesisGlowActive);
            Assert.AreNotEqual(baseColor.r, _renderer.color.r);

            _unit.TakeDamage(100f);

            Assert.IsFalse(_unit.IsAlive);
            Assert.IsFalse(_unit.IsTelekinesisGlowActive, "death must clear the telekinetic aura");
            Assert.AreEqual(baseColor.r, _renderer.color.r, 1e-4f);
            Assert.AreEqual(baseColor.g, _renderer.color.g, 1e-4f);
            Assert.AreEqual(baseColor.b, _renderer.color.b, 1e-4f);
            Assert.AreEqual(1f, _renderer.color.a, 1e-4f);
        }

        [Test]
        public void EnterCorpse_ClearsShieldPoolAndVulnerabilityMultiplier()
        {
            _stats.ShitHp = 300f;
            _unit.AllVulnerabilityMultiplier = 0.6f;

            _unit.TakeDamage(100f);

            Assert.IsFalse(_unit.IsAlive);
            Assert.AreEqual(0f, _stats.ShitHp, 1e-4f, "a corpse must not keep a shield pool");
            Assert.AreEqual(0f, _unit.ShieldHp, 1e-4f);
            Assert.AreEqual(1f, _unit.AllVulnerabilityMultiplier, 1e-4f,
                "shield resistance must not outlive the shield");
            Assert.IsTrue(_unit.IsCorpse);
        }

        [Test]
        public void ApplyDissolveFrame_ShaderPathUsesFullAlpha_EvenWithStaleStealthAlpha()
        {
            _unit.SetStealthAlpha(0.2f);
            _unit.TakeDamage(100f, DamageType.Plasma);

            Assert.IsFalse(_unit.IsAlive);
            Assert.IsTrue(_unit.IsDissolvingCorpse, "plasma death starts a dissolve");
            Assert.AreEqual(1f, _unit.StealthAlpha, 1e-4f, "death clears the cloak opacity");
            Assert.AreEqual(1f, _renderer.color.a, 1e-4f);

            Material material = GetPrivate<Material>(typeof(UnitController), _unit, "_desintegrMaterial");
            if (material == null)
            {
                Shader shader = Shader.Find("PFE/UnitDissolve");
                if (shader != null)
                {
                    material = new Material(shader);
                    _cleanup.Add(material);
                    SetPrivate(typeof(UnitController), _unit, "_desintegrMaterial", material);
                }
            }
            else
            {
                _cleanup.Add(material);
            }

            SetPrivate(typeof(UnitController), _unit, "_stealthAlpha", 0.05f);
            InvokePrivate(typeof(UnitController), _unit, "ApplyDissolveFrame", 0);

            Assert.AreEqual(1f, _renderer.color.a, 1e-4f,
                "the shader dissolve path must use full alpha regardless of a stale stealth alpha");
        }
    }

    [TestFixture]
    public sealed class HiddenEnemyDeathVisibilityTests
    {
        private sealed class TestAlicornController : AlicornController
        {
            protected override bool DropsLootOnDeath => false;
        }

        private sealed class TestBossNecrController : BossNecrController
        {
            protected override bool DropsLootOnDeath => false;
        }

        private sealed class TestBossAlicornController : BossAlicornController
        {
            protected override bool DropsLootOnDeath => false;
        }

        private sealed class TestBeastController : BeastController
        {
            protected override bool DropsLootOnDeath => false;
        }

        private readonly List<Object> _cleanup = new List<Object>();
        private bool _originalLandIsAlarmed;

        [SetUp]
        public void SetUp()
        {
            SimAuthorityContext.Reset();
            _originalLandIsAlarmed = AlicornBrain.LandIsAlarmed;
        }

        [TearDown]
        public void TearDown()
        {
            AlicornBrain.LandIsAlarmed = _originalLandIsAlarmed;
            for (int i = _cleanup.Count - 1; i >= 0; i--)
            {
                if (_cleanup[i] != null) Object.DestroyImmediate(_cleanup[i]);
            }
            _cleanup.Clear();
            SimAuthorityContext.Reset();
        }

        private T Track<T>(T asset) where T : Object
        {
            _cleanup.Add(asset);
            return asset;
        }

        private GameObject NewUnitObject(string name)
        {
            var go = Track(new GameObject(name));
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();
            return go;
        }

        private UnitDefinition NewDefinition(string id, BloodType bloodType = BloodType.Red)
        {
            var definition = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            definition.id = id;
            definition.health = 100;
            definition.leavesCorpse = true;
            definition.bloodType = bloodType;
            return definition;
        }

        private static FieldInfo FieldOf(Type type, string name)
        {
            FieldInfo field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field, "Missing private field " + type.Name + "." + name);
            return field;
        }

        [Test]
        public void CloakedAlicorn_BecomesVisibleBeforeCorpseOnDeath()
        {
            GameObject go = NewUnitObject("Alicorn");
            var brain = go.AddComponent<AlicornBrain>();
            var controller = go.AddComponent<TestAlicornController>();
            var definition = NewDefinition("alicorn1");
            var stats = new UnitStats(100f, 100f);
            controller.Initialize(definition, stats);

            MethodInfo superSila = typeof(AlicornBrain).GetMethod(
                "SuperSila", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(superSila, "AlicornBrain.SuperSila must exist");
            superSila.Invoke(brain, null);

            Assert.IsTrue(brain.IsSuperCloaked, "precondition: tr1 cloak is active");
            Assert.IsFalse(controller.IsVisible, "precondition: the cloaked alicorn is hidden");

            controller.TakeDamage(100f);

            Assert.IsFalse(controller.IsAlive);
            Assert.IsTrue(controller.IsVisible, "death must unhide the alicorn before EnterCorpse");
            Assert.IsFalse(brain.IsSuperCloaked);
            Assert.IsTrue(controller.IsCorpse);
        }

        [Test]
        public void HiddenBossNecr_BecomesVisibleOnFinalDeathBeforeCorpse()
        {
            GameObject go = NewUnitObject("BossNecr");
            var brain = go.AddComponent<BossNecrBrain>();
            var controller = go.AddComponent<TestBossNecrController>();
            var definition = NewDefinition("bossnecr");
            var stats = new UnitStats(100f, 100f);
            controller.Initialize(definition, stats);
            brain.SetState(EnemyAIState.Alert);

            controller.TakeDamage(100000f);
            Assert.IsTrue(controller.IsAlive, "first death revives into phase 2");
            Assert.AreEqual(2, brain.PhaseIndex);

            FieldOf(typeof(BossNecrBrain), "_superInvis").SetValue(brain, true);
            FieldOf(typeof(BossNecrBrain), "_isShadow").SetValue(brain, true);
            FieldOf(typeof(BossNecrBrain), "_protTicks").SetValue(brain, 60);
            controller.SetVisible(false);

            Assert.IsTrue(brain.IsSuperInvisible, "precondition: invisible defence form active");
            Assert.IsTrue(brain.IsProtectActive, "precondition: protection timer active");
            Assert.IsFalse(controller.IsVisible, "precondition: hidden by the defence form");

            controller.TakeDamage(100000f);

            Assert.IsFalse(controller.IsAlive);
            Assert.IsTrue(controller.IsVisible, "final death must restore visibility before EnterCorpse");
            Assert.IsFalse(brain.IsSuperInvisible);
            Assert.IsFalse(brain.IsShadow);
            Assert.IsFalse(brain.IsProtectActive);
        }

        [Test]
        public void HiddenBossAlicorn_BecomesVisibleOnFinalDeathBeforeCorpse()
        {
            GameObject go = NewUnitObject("BossAlicorn");
            var brain = go.AddComponent<BossAlicornBrain>();
            var controller = go.AddComponent<TestBossAlicornController>();
            var definition = NewDefinition("bossalicorn");
            var stats = new UnitStats(100f, 100f);
            controller.Initialize(definition, stats);
            brain.SetState(EnemyAIState.Alert);

            Assert.IsTrue(brain.IsShit, "precondition: phase-1 dome intact");
            controller.TakeDamage(100000f);
            Assert.IsTrue(controller.IsAlive, "first lethal hit breaks the dome and revives");
            Assert.AreEqual(2, brain.PhaseIndex);
            Assert.IsFalse(brain.IsShit);

            FieldOf(typeof(BossAlicornBrain), "_superInvis").SetValue(brain, true);
            controller.SetVisible(false);
            Assert.IsTrue(brain.IsSuperInvisible, "precondition: phase-2 invisibility active");
            Assert.IsFalse(controller.IsVisible, "precondition: boss is hidden");

            controller.TakeDamage(100000f);

            Assert.IsFalse(controller.IsAlive);
            Assert.IsTrue(controller.IsVisible, "final death must leave invisibility before EnterCorpse");
            Assert.IsFalse(brain.IsSuperInvisible);
        }

        [Test]
        public void MineSlime_StaysHiddenWhileAlive_ButBecomesVisibleOnDeath()
        {
            GameObject go = NewUnitObject("MineSlime");
            var brain = go.AddComponent<BeastBrain>();
            var controller = go.AddComponent<TestBeastController>();
            var definition = NewDefinition("pinkslime");
            var stats = new UnitStats(100f, 100f);
            controller.Initialize(definition, stats);

            Assert.AreEqual(BeastKind.Slime, brain.Kind, "precondition: pinkslime resolves to the slime body");

            controller.ApplyPlacement(new UnitInstance { unitId = "pinkslime", isMine = true });

            Assert.IsTrue(brain.IsMineSlime, "precondition: the mine bit reached the brain");
            Assert.IsTrue(controller.IsAlive);
            Assert.IsFalse(controller.IsVisible, "an alive mine slime stays hidden");

            controller.TakeDamage(stats.MaxHp.Value);

            Assert.IsFalse(controller.IsAlive);
            Assert.IsTrue(controller.IsVisible, "death must unhide a mine slime before EnterCorpse");
        }

        [Test]
        public void NpcRevealAlpha_DoesNotClobberRendererAfterDeath()
        {
            GameObject go = NewUnitObject("Npc");
            var visual = Track(new GameObject("Visual"));
            visual.transform.SetParent(go.transform, false);
            var renderer = visual.AddComponent<SpriteRenderer>();
            go.AddComponent<UnitNpcBrain>();
            var controller = go.AddComponent<UnitNPCController>();
            controller.SetVisualRenderer(renderer);
            controller.Initialize(null, new UnitStats(100f, 100f));

            controller.TakeDamage(100f);
            Assert.IsFalse(controller.IsAlive);

            Color sentinel = new Color(0.2f, 0.4f, 0.6f, 0.75f);
            renderer.color = sentinel;

            controller.Show();

            Assert.AreEqual(sentinel.a, renderer.color.a, 1e-4f,
                "ApplyRevealAlpha must not overwrite the renderer of a dead NPC");
            Assert.AreEqual(sentinel.r, renderer.color.r, 1e-4f);
            Assert.AreEqual(sentinel.g, renderer.color.g, 1e-4f);
            Assert.AreEqual(sentinel.b, renderer.color.b, 1e-4f);
        }
    }

    [TestFixture]
    public sealed class ShieldOverlayLifecycleTests
    {
        private sealed class TestUnit : UnitController
        {
            protected override bool DropsLootOnDeath => false;
        }

        private readonly List<Object> _cleanup = new List<Object>();
        private UnitShieldOverlayDefinition _overlayDefinition;
        private GameObject _root;
        private GameObject _visual;
        private TestUnit _owner;
        private UnitStats _stats;
        private UnitDefinition _definition;
        private SpriteRenderer _body;

        [SetUp]
        public void SetUp()
        {
            SimAuthorityContext.Reset();

            _overlayDefinition = Track(ScriptableObject.CreateInstance<UnitShieldOverlayDefinition>());
            Sprite[] frames = { MakeSprite(), MakeSprite(), MakeSprite() };
            _overlayDefinition.normal = MakeClip("shit", frames);
            _overlayDefinition.large = MakeClip("shit2", frames);
            _overlayDefinition.boss = MakeClip("shit3", frames);

            SetStaticField(typeof(UnitShieldOverlay), "_definition", _overlayDefinition);
            SetStaticField(typeof(UnitShieldOverlay), "_definitionProbed", true);
        }

        [TearDown]
        public void TearDown()
        {
            UnitShieldOverlay.ResetDefinitionCache();
            for (int i = _cleanup.Count - 1; i >= 0; i--)
            {
                if (_cleanup[i] != null) Object.DestroyImmediate(_cleanup[i]);
            }
            _cleanup.Clear();
            SimAuthorityContext.Reset();
        }

        private T Track<T>(T asset) where T : Object
        {
            _cleanup.Add(asset);
            return asset;
        }

        private Sprite MakeSprite()
        {
            var texture = Track(new Texture2D(4, 4));
            var sprite = Track(Sprite.Create(texture, new Rect(0f, 0f, 4f, 4f), new Vector2(0.5f, 0.5f)));
            return sprite;
        }

        private static CharacterOverlayDefinition MakeClip(string name, Sprite[] frames)
        {
            return new CharacterOverlayDefinition
            {
                overlayName = name,
                frames = frames,
                localPosition = Vector2.zero,
                localScale = 1f,
                loopMode = AnimationLoopMode.ClampForever,
            };
        }

        private static FieldInfo StaticFieldOf(Type type, string name)
        {
            FieldInfo field = type.GetField(name, BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(field, "Missing private static field " + type.Name + "." + name);
            return field;
        }

        private static void SetStaticField(Type type, string name, object value)
            => StaticFieldOf(type, name).SetValue(null, value);

        private static void TickOverlay(UnitShieldOverlay overlay)
        {
            MethodInfo update = typeof(UnitShieldOverlay).GetMethod(
                "Update", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(update, "UnitShieldOverlay.Update must exist");
            update.Invoke(overlay, null);
        }

        private static SpriteRenderer DomeRendererOf(UnitShieldOverlay overlay)
        {
            Transform dome = overlay.transform.Find(UnitShieldOverlay.DomeObjectName);
            Assert.IsNotNull(dome, "Initialize must create the dome child");
            return dome.GetComponent<SpriteRenderer>();
        }

        private void CreateOwner(BloodType bloodType, bool leavesCorpse)
        {
            _root = Track(new GameObject("ShieldOwner"));
            _root.AddComponent<Rigidbody2D>();
            _root.AddComponent<BoxCollider2D>();

            _visual = Track(new GameObject("Visual"));
            _visual.transform.SetParent(_root.transform, false);
            _body = _visual.AddComponent<SpriteRenderer>();

            _owner = _root.AddComponent<TestUnit>();
            _definition = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            _definition.bloodType = bloodType;
            _definition.leavesCorpse = leavesCorpse;
            _stats = new UnitStats(100f, 100f);
            _owner.SetVisualRenderer(_body);
            _owner.Initialize(_definition, _stats);
        }

        private UnitShieldOverlay CreateOverlay(int tier, bool boss, bool passOwner)
        {
            var overlay = _visual.AddComponent<UnitShieldOverlay>();
            bool built = passOwner
                ? overlay.Initialize(_stats, tier, boss, _body, _owner)
                : overlay.Initialize(_stats, tier, boss, _body);
            Assert.IsTrue(built, "fixture precondition: synthetic dome clip must resolve");
            return overlay;
        }

        [Test]
        public void PoolDome_HidesWhenOwnerHidden_AndResumesWhenVisible()
        {
            CreateOwner(BloodType.None, leavesCorpse: true);
            _stats.ShitHp = 100f;
            UnitShieldOverlay overlay = CreateOverlay(tier: 1, boss: false, passOwner: true);

            TickOverlay(overlay);
            Assert.IsTrue(overlay.IsShown, "a living visible unit with a pool shows its dome");
            Assert.IsTrue(DomeRendererOf(overlay).enabled);

            _owner.SetVisible(false);
            TickOverlay(overlay);
            Assert.IsFalse(overlay.IsShown, "a cloaked/hidden owner must hide the pool dome");
            Assert.IsFalse(DomeRendererOf(overlay).enabled);

            _owner.SetVisible(true);
            TickOverlay(overlay);
            Assert.IsTrue(overlay.IsShown, "a visible living owner with a pool resumes its dome");
            Assert.IsTrue(DomeRendererOf(overlay).enabled);
        }

        [Test]
        public void PoolDome_HidesWhenOwnerDies_AndShitHpIsCleared()
        {
            CreateOwner(BloodType.None, leavesCorpse: true);
            _stats.ShitHp = 100f;
            UnitShieldOverlay overlay = CreateOverlay(tier: 1, boss: false, passOwner: false);

            TickOverlay(overlay);
            Assert.IsTrue(overlay.IsShown);

            _owner.TakeDamage(100f);

            Assert.IsFalse(_owner.IsAlive);
            Assert.AreEqual(0f, _stats.ShitHp, 1e-4f, "EnterCorpse must clear the shield pool");

            TickOverlay(overlay);
            Assert.IsFalse(overlay.IsShown, "a dead owner must hide the pool dome");
            Assert.IsFalse(DomeRendererOf(overlay).enabled);

            _stats.ShitHp = 50f;
            TickOverlay(overlay);
            Assert.IsFalse(overlay.IsShown, "!IsAlive alone must suppress the dome");
        }

        [Test]
        public void OneShotDome_KeepsIntactAndBreakOnceBehaviour()
        {
            CreateOwner(BloodType.None, leavesCorpse: true);
            UnitShieldOverlay overlay = CreateOverlay(tier: 3, boss: true, passOwner: true);

            Assert.IsTrue(overlay.IsOneShotDome);
            Assert.IsTrue(overlay.IsShown);
            Assert.IsTrue(overlay.IsIntact);
            Assert.IsTrue(DomeRendererOf(overlay).enabled);
            Assert.AreEqual(0, overlay.CurrentFrame);

            TickOverlay(overlay);
            Assert.IsTrue(overlay.IsIntact, "a one-shot dome must not be hidden by the zero pool poll");

            overlay.BreakOnce();
            Assert.IsTrue(overlay.IsBreaking);
            Assert.IsFalse(overlay.IsIntact);
            Assert.IsTrue(overlay.IsShown);
            Assert.AreEqual(1, overlay.CurrentFrame, "the break starts on frame 2 (index 1)");
            Assert.IsTrue(DomeRendererOf(overlay).enabled);

            overlay.BreakOnce();
            Assert.AreEqual(1, overlay.CurrentFrame, "BreakOnce is idempotent while the break plays");
        }

        [Test]
        public void OneShotDome_StaysShownOnNonRemovedCorpse_AndHidesWhenOwnerRemoved()
        {
            CreateOwner(BloodType.None, leavesCorpse: true);
            UnitShieldOverlay overlay = CreateOverlay(tier: 3, boss: true, passOwner: true);
            Assert.IsTrue(overlay.IsIntact);

            _owner.TakeDamage(100f);
            Assert.IsTrue(_owner.IsCorpse);
            Assert.IsFalse(_owner.IsCorpseRemoved);

            TickOverlay(overlay);
            Assert.IsTrue(overlay.IsShown, "only IsCorpseRemoved may hide a one-shot dome");
            Assert.IsTrue(overlay.IsIntact);

            _owner.TakeDamage(200f);
            Assert.IsTrue(_owner.IsCorpseRemoved);

            TickOverlay(overlay);
            Assert.IsFalse(overlay.IsShown, "the one-shot dome hides once the owner is removed");
            Assert.IsFalse(overlay.IsIntact);
            Assert.IsFalse(DomeRendererOf(overlay).enabled);
        }
    }

    /// <summary>
    /// Pins Fix 6 (dissolve replication): the host stamps the corpse dissolve onto
    /// <see cref="SimUnitState"/> and a mirrored client turns those fields back into the same
    /// view-only dissolve вЂ” without ever entering the authoritative corpse state machine, raising a
    /// second death, or mutating its own <c>CorpseData</c>.
    /// </summary>
    [TestFixture]
    public sealed class MirroredDissolveReplicationTests
    {
        private sealed class TestUnit : UnitController
        {
            public int DeathCalls;

            protected override bool DropsLootOnDeath => false;

            protected override void OnDeath()
            {
                DeathCalls++;
                base.OnDeath();
            }
        }

        private readonly List<Object> _cleanup = new List<Object>();
        private GameObject _root;
        private TestUnit _unit;
        private UnitStats _stats;
        private UnitDefinition _definition;
        private SpriteRenderer _renderer;

        [SetUp]
        public void SetUp()
        {
            SimAuthorityContext.Reset();

            _root = new GameObject("MirroredDissolveTestUnit");
            _cleanup.Add(_root);
            _root.AddComponent<Rigidbody2D>();
            _root.AddComponent<BoxCollider2D>();

            var visual = new GameObject("Visual");
            visual.transform.SetParent(_root.transform, false);
            _renderer = visual.AddComponent<SpriteRenderer>();
            _renderer.color = Color.white;
            Material presenter = SpritePresenterMaterial.Get();
            if (presenter != null) _renderer.sharedMaterial = presenter;

            _unit = _root.AddComponent<TestUnit>();
            _definition = ScriptableObject.CreateInstance<UnitDefinition>();
            _definition.bloodType = BloodType.Red;
            _definition.leavesCorpse = true;
            _cleanup.Add(_definition);
            _stats = new UnitStats(100f, 0f);

            _unit.SetVisualRenderer(_renderer);
            _unit.Initialize(_definition, _stats);
        }

        [TearDown]
        public void TearDown()
        {
            for (int i = _cleanup.Count - 1; i >= 0; i--)
            {
                if (_cleanup[i] != null) Object.DestroyImmediate(_cleanup[i]);
            }
            _cleanup.Clear();
            SimAuthorityContext.Reset();
        }

        private static FieldInfo FieldOf(Type type, string name)
        {
            FieldInfo field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field, "Missing private field " + type.Name + "." + name);
            return field;
        }

        private static T GetPrivate<T>(Type type, object target, string name)
            => (T)FieldOf(type, name).GetValue(target);

        private static UnitCorpseData CorpseOf(UnitController unit)
            => GetPrivate<UnitCorpseData>(typeof(UnitController), unit, "_localCorpse");

        private static Material DesintegrMaterialOf(UnitController unit)
            => GetPrivate<Material>(typeof(UnitController), unit, "_desintegrMaterial");

        private static SimUnitState DissolvingRecord(DesintegrTip tip, float progress)
        {
            return new SimUnitState
            {
                EntityHash = 0xABCDEF01UL,
                Generation = 1,
                ControllerSlot = SimUnitState.HostAiControllerSlot,
                FacingDirection = 1,
                HasRuntimeHealth = true,
                Health = 0f,
                MaxHealth = 100f,
                IsDead = true,
                IsDissolving = true,
                DissolveProgress = progress,
                DissolveTip = (byte)tip,
                CloakAlpha = SimUnitState.EncodeCloakAlpha(1f),
            };
        }

        private void ApplyMirror(in SimUnitState state)
        {
            // Copy out of the `in` parameter: a lambda cannot capture a by-ref parameter.
            SimUnitState record = state;
            using (SimAuthorityContext.EnterSnapshotApplication())
            {
                Assert.DoesNotThrow(() => _unit.ApplyMirroredState(record),
                    "a mirrored client applying host state must never trip HostWriteGuard");
            }
        }

        // в”Ђв”Ђ Host half: the record carries the corpse lifecycle в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void HostProjection_StampsDeadAndDissolveFields_AndClearsWhenRemoved()
        {
            _unit.SyncUnitRecordForProjection();
            SimUnitState alive = _unit.UnitState;
            Assert.That(alive.IsDead, Is.False, "a living unit is not dead");
            Assert.That(alive.IsDissolving, Is.False);
            Assert.That(alive.DissolveProgress, Is.EqualTo(0f));
            Assert.That(alive.DissolveTip, Is.EqualTo((byte)DesintegrTip.None));

            _unit.TakeDamage(100f, DamageType.Plasma);

            _unit.SyncUnitRecordForProjection();
            SimUnitState atStart = _unit.UnitState;
            Assert.That(atStart.IsDead, Is.True, "a dissolving corpse is dead");
            Assert.That(atStart.IsDissolving, Is.True);
            Assert.That(atStart.DissolveProgress, Is.EqualTo(0f).Within(1e-4f));
            Assert.That(atStart.DissolveTip, Is.EqualTo((byte)DesintegrTip.Plasma),
                "the host must stamp the preset the dissolve is actually drawing with");
            Assert.That(atStart.IsHidden, Is.False, "the body is still drawn while it dissolves");

            for (int i = 0; i < 10; i++) _unit.TickCorpse();
            _unit.SyncUnitRecordForProjection();
            SimUnitState mid = _unit.UnitState;
            Assert.That(mid.IsDead, Is.True);
            Assert.That(mid.IsDissolving, Is.True);
            Assert.That(mid.DissolveProgress,
                Is.EqualTo(10f / CorpseDamageMath.DissolveFrames).Within(1e-4f),
                "DissolveProgress is the host's countdown over the 40-frame burn");
            Assert.That(mid.DissolveTip, Is.EqualTo((byte)DesintegrTip.Plasma));
            Assert.That(mid.IsHidden, Is.False);

            for (int i = 10; i < CorpseDamageMath.DissolveFrames; i++) _unit.TickCorpse();
            _unit.SyncUnitRecordForProjection();
            SimUnitState removed = _unit.UnitState;
            Assert.That(removed.IsDead, Is.True);
            Assert.That(removed.IsDissolving, Is.False, "the dissolve ends when the body is removed");
            Assert.That(removed.DissolveProgress, Is.EqualTo(0f));
            Assert.That(removed.DissolveTip, Is.EqualTo((byte)DesintegrTip.None),
                "a released corpse carries no preset");
            Assert.That(removed.IsHidden, Is.True,
                "the host hides the body on removal, so the client hides it once the dissolve finishes");
        }

        // в”Ђв”Ђ Client half: the record drives a view-only dissolve в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        [Test]
        public void MirroredClient_RendersHostDissolve_WithoutStartingItsOwnCorpse()
        {
            SimAuthorityContext.SetPeerRole(SimPeerRole.Client);
            _unit.EnableReplicatedMirror();

            SimUnitState dissolving = DissolvingRecord(DesintegrTip.Plasma, 0.5f);
            ApplyMirror(in dissolving);

            Assert.That(_unit.DeathCalls, Is.EqualTo(0),
                "applying host corpse truth must not run this machine's death path");
            Assert.That(_unit.IsAlive, Is.False, "Health 0 in the record must mirror into UnitStats");
            Assert.That(_unit.IsDissolvingCorpse, Is.False,
                "a mirrored client never enters the authoritative dissolve state");
            Assert.That(CorpseOf(_unit).State, Is.EqualTo(CorpseState.None),
                "the mirrored dissolve is view-only; CorpseData stays untouched");
            Assert.That(CorpseOf(_unit).Tip, Is.EqualTo(DesintegrTip.None));

            Assert.That(GetPrivate<bool>(typeof(UnitController), _unit, "_mirrorDissolving"), Is.True);
            Assert.That(GetPrivate<DesintegrTip>(typeof(UnitController), _unit, "_mirrorDissolveTip"),
                Is.EqualTo(DesintegrTip.Plasma));

            Material material = DesintegrMaterialOf(_unit);
            if (material != null)
            {
                Assert.That(_renderer.sharedMaterial, Is.SameAs(material),
                    "the renderer must draw with the dissolve material the client created");
                Assert.That(_renderer.color.a, Is.EqualTo(1f).Within(1e-4f),
                    "the shader erosion owns the fade; the body stays at full alpha");
            }
            else
            {
                // Headless fallback: the pre-existing alpha fade at progress 0.5.
                Assert.That(_renderer.color.a, Is.EqualTo(0.5f).Within(1e-3f),
                    "without a dissolve shader the fallback fade must follow DissolveProgress");
            }

            Assert.That(_unit.UnitState.IsDissolving, Is.True,
                "the mirrored record carries the host's IsDissolving");
            Assert.That(_unit.UnitState.DissolveProgress, Is.EqualTo(0.5f).Within(1e-4f));
            Assert.That(_unit.UnitState.DissolveTip, Is.EqualTo((byte)DesintegrTip.Plasma));

            // The client's per-tick projection sync runs on mirrored units too; it must not wipe
            // the host's corpse truth with this machine's dormant corpse store.
            _unit.SyncUnitRecordForProjection();
            Assert.That(_unit.UnitState.IsDissolving, Is.True,
                "the mirror's record sync must preserve host-stamped dissolve state");
            Assert.That(_unit.UnitState.DissolveTip, Is.EqualTo((byte)DesintegrTip.Plasma));
        }

        [Test]
        public void MirroredClient_ReleasesTheDissolveMaterial_WhenRemovalOrReviveClearsDissolving()
        {
            SimAuthorityContext.SetPeerRole(SimPeerRole.Client);
            _unit.EnableReplicatedMirror();

            SimUnitState dissolving = DissolvingRecord(DesintegrTip.Cryo, 0.75f);
            ApplyMirror(in dissolving);

            Material dissolveMaterial = DesintegrMaterialOf(_unit);
            Assert.That(GetPrivate<bool>(typeof(UnitController), _unit, "_mirrorDissolving"), Is.True,
                "precondition: the mirrored dissolve is active");

            // Host finishes the dissolve: IsDissolving clears and IsHidden turns the body off.
            SimUnitState removed = dissolving;
            removed.IsDissolving = false;
            removed.DissolveProgress = 0f;
            removed.DissolveTip = (byte)DesintegrTip.None;
            removed.IsHidden = true;
            ApplyMirror(in removed);

            Assert.That(DesintegrMaterialOf(_unit) == null, Is.True,
                "removal must release the per-body dissolve material");
            Assert.That(dissolveMaterial == null || dissolveMaterial != _renderer.sharedMaterial, Is.True,
                "the renderer must not keep the released dissolve material");
            Material presenter = SpritePresenterMaterial.Get();
            if (presenter != null)
            {
                Assert.That(_renderer.sharedMaterial, Is.SameAs(presenter),
                    "the renderer must be handed back the shared presenter material");
            }
            Assert.That(_renderer.enabled, Is.False, "IsHidden = true must hide the body renderer");
            Assert.That(GetPrivate<bool>(typeof(UnitController), _unit, "_mirrorDissolving"), Is.False);
            Assert.That(CorpseOf(_unit).State, Is.EqualTo(CorpseState.None));

            // Host revives the body (a resurrecting zombie): dead and dissolve both clear.
            SimUnitState revived = dissolving;
            revived.IsDead = false;
            revived.IsDissolving = false;
            revived.DissolveProgress = 0f;
            revived.DissolveTip = (byte)DesintegrTip.None;
            revived.IsHidden = false;
            revived.Health = _stats.MaxHp.Value;
            ApplyMirror(in revived);

            Assert.That(_unit.IsAlive, Is.True);
            Assert.That(_renderer.enabled, Is.True);
            Assert.That(DesintegrMaterialOf(_unit) == null, Is.True,
                "a revived mirrored body keeps no dissolve material");
            Assert.That(_renderer.color.a, Is.EqualTo(1f).Within(1e-4f),
                "a revive must restore the body's captured base tint");
            Assert.That(GetPrivate<bool>(typeof(UnitController), _unit, "_mirrorDissolving"), Is.False);
        }

        [Test]
        public void MirroredClient_WithoutAStampedTip_FallsBackToAVisiblePreset()
        {
            SimAuthorityContext.SetPeerRole(SimPeerRole.Client);
            _unit.EnableReplicatedMirror();

            // A partially populated record: dissolving, but DissolveTip left at 0 (None).
            SimUnitState dissolving = DissolvingRecord(DesintegrTip.None, 0.5f);
            ApplyMirror(in dissolving);

            Assert.That(GetPrivate<DesintegrTip>(typeof(UnitController), _unit, "_mirrorDissolveTip"),
                Is.EqualTo(DesintegrTip.BloodRed),
                "an unstamped tip must fall back to the red-blood overkill preset so the dissolve " +
                "is still visible rather than silently skipped");
            Assert.That(GetPrivate<bool>(typeof(UnitController), _unit, "_mirrorDissolving"), Is.True);
        }
    }
}

