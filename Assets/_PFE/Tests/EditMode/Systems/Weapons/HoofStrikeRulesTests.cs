using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using PFE.Data.Definitions;
using PFE.Systems.Combat;
using PFE.Systems.Weapons;
using PFE.Systems.Weapons.Controllers;

namespace PFE.Tests.EditMode.Systems.Weapons
{
    /// <summary>
    /// Pins the two bare-hoof strikes against <c>WKick.as</c> — the front punch and the back kick the
    /// player throws with <b>F</b>, and with <b>F + Shift</b>.
    ///
    /// <para><b>Why this fixture exists.</b> The port had an unarmed controller that modelled the
    /// <i>wrong</i> weapon: it reproduced <c>WPunch</c>'s aim-based back-hit (whose gate,
    /// <c>WPunch.zadok</c>, is never assigned anywhere in the oracle — dead code) and fired both
    /// branches at <c>rapid-5</c>. The live rule is <c>WKick</c>'s: a run-key flag, <c>rapid-8</c>, a
    /// fixed horizontal sweep at two heights for the kick and five for the punch, damage ×2 and
    /// <c>Pers.kickDestroy</c> on the kick only. Every number below is copied from the oracle, not
    /// from the port — the two disagreed on all of them.</para>
    ///
    /// <para><b>Order is asserted, not just membership.</b> AS3 feeds each <c>bindMove</c> into the
    /// bullet's waypoint list and the bullet walks it in order, so the first segment is the first tile
    /// it can break. A fixture that compared sets would pass while a low wall stopped the wrong line
    /// first.</para>
    ///
    /// <para>AS3 authority: <c>fe/weapon/WKick.as:24-108</c>; the flag's source
    /// <c>UnitPlayer.as:2379</c>; the weapon's row <c>AllData.as:25-30</c> (<c>rapid='13'</c>,
    /// <c>damage='10'</c>, <c>knock='5'</c>, <c>destroy='4'</c>).</para>
    /// </summary>
    [TestFixture]
    public class HoofStrikeRulesTests
    {
        // A body at a round position so every expected coordinate is exact.
        private const float X      = 1000f;
        private const float FeetY  = 2000f;

        // ── Timing ────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>if(t_attack == rapid - 8)</c> (<c>WKick.as:37</c>). WKick has ONE fire offset; the punch
        /// is not WPunch's <c>rapid - 5</c>.
        /// </summary>
        [Test]
        public void FireFrame_IsEightBeforeTheEnd_ForBothModes()
        {
            Assert.AreEqual(8, HoofStrikeRules.FireFrameOffset,
                "WKick.as:37 fires at t_attack == rapid - 8 — for the front strike too.");

            // The player's punch row is rapid='13' (AllData.as:25), so the strike lands when 5 frames
            // remain. Stated as a number so a change to either side shows up here.
            const int rapid = 13;
            Assert.AreEqual(5, rapid - HoofStrikeRules.FireFrameOffset);
        }

        // ── Front strike ──────────────────────────────────────────────────────

        /// <summary>
        /// The front strike binds <b>five</b> horizontal lines at 60 px reach, from 60 px in to 20 px
        /// in, in the oracle's order: the 30 px line first (bound explicitly), then the 10/20/40/50
        /// ladder with the 30 px rung skipped (<c>WKick.as:91-104</c>).
        /// </summary>
        [Test]
        public void Punch_BindsFiveLines_SixtyToTwenty_InLadderOrder()
        {
            HoofSegment[] segs = HoofStrikeRules.Segments(
                kick: false, overLowTile: false, x: X, feetY: FeetY, storona: 1f);

            Assert.AreEqual(5, segs.Length, "WKick.as:93-104 — five bindMove calls, not one.");

            CollectionAssert.AreEqual(
                new[] { 30f, 10f, 20f, 40f, 50f }, Heights(segs),
                "30 px first, then the ladder skipping the rung it already bound.");

            foreach (HoofSegment s in segs)
            {
                Assert.AreEqual(X + 60f, s.FromX, 0.001f, "Outer end is X + storona*60 (WKick.as:95).");
                Assert.AreEqual(X + 20f, s.ToX,   0.001f, "Inner end is X + storona*20.");
                Assert.AreEqual(s.FromY,  s.ToY,  0.001f, "Every line is horizontal — Y is never varied.");
            }

            // One exact segment, so the pixel arithmetic is pinned and not merely its shape.
            Assert.AreEqual(1060f, segs[0].FromX, 0.001f);
            Assert.AreEqual(1020f, segs[0].ToX,   0.001f);
            Assert.AreEqual(1970f, segs[0].FromY, 0.001f, "Y - 30 with Y down.");
        }

        /// <summary>
        /// With a low obstacle in front the high line is bound <b>first</b> and the ladder drops its
        /// 50 px rung — still five lines, different order (<c>WKick.as:91-104</c>).
        /// </summary>
        [Test]
        public void Punch_OverLowTile_BindsTheHighLineFirst_AndStillFiveLines()
        {
            HoofSegment[] segs = HoofStrikeRules.Segments(
                kick: false, overLowTile: true, x: X, feetY: FeetY, storona: 1f);

            Assert.AreEqual(5, segs.Length);
            CollectionAssert.AreEqual(new[] { 50f, 30f, 10f, 20f, 40f }, Heights(segs));
        }

        // ── Back strike ───────────────────────────────────────────────────────

        /// <summary>
        /// The kick binds <b>two</b> lines at 70 px reach, on the side <i>opposite</i> the body's
        /// facing (<c>storona = -owner.storona</c>, <c>WKick.as:59</c>), low line first.
        /// </summary>
        [Test]
        public void Kick_BindsTwoLines_SeventyToTwenty_BehindTheBody()
        {
            HoofSegment[] segs = HoofStrikeRules.Segments(
                kick: true, overLowTile: false, x: X, feetY: FeetY, storona: 1f);

            Assert.AreEqual(2, segs.Length, "WKick.as:73-79 — two bindMove calls.");
            CollectionAssert.AreEqual(new[] { 30f, 50f }, Heights(segs));

            foreach (HoofSegment s in segs)
            {
                Assert.AreEqual(X - 70f, s.FromX, 0.001f,
                    "Facing right, the kick reaches LEFT: storona is mirrored at WKick.as:59.");
                Assert.AreEqual(X - 20f, s.ToX, 0.001f);
            }
        }

        /// <summary>The kick's two lines swap order on the probe (<c>WKick.as:71-80</c>).</summary>
        [Test]
        public void Kick_OverLowTile_SwapsTheTwoLines()
        {
            HoofSegment[] segs = HoofStrikeRules.Segments(
                kick: true, overLowTile: true, x: X, feetY: FeetY, storona: 1f);

            Assert.AreEqual(2, segs.Length);
            CollectionAssert.AreEqual(new[] { 50f, 30f }, Heights(segs));
        }

        /// <summary>The kick reaches 10 px further than the punch — 70 vs 60 (<c>:73</c> vs <c>:95</c>).</summary>
        [Test]
        public void Kick_ReachesTenPixelsFurtherThanThePunch()
        {
            Assert.AreEqual(70f, HoofStrikeRules.KickReachPx);
            Assert.AreEqual(60f, HoofStrikeRules.PunchReachPx);
            Assert.AreEqual(20f, HoofStrikeRules.InsetPx, "Both end at X + storona*20.");
        }

        /// <summary>Facing left mirrors every segment; the kick stays behind, i.e. to the right.</summary>
        [Test]
        public void Segments_MirrorWithFacing_AndTheKickStaysBehind()
        {
            HoofSegment[] punch = HoofStrikeRules.Segments(false, false, X, FeetY, -1f);
            HoofSegment[] kick  = HoofStrikeRules.Segments(true,  false, X, FeetY, -1f);

            Assert.AreEqual(X - 60f, punch[0].FromX, 0.001f, "Punch follows the body's facing.");
            Assert.AreEqual(X + 70f, kick[0].FromX,  0.001f, "Kick is always the opposite side.");
        }

        // ── The probe ─────────────────────────────────────────────────────────

        /// <summary>
        /// <c>Boolean(_loc2_) &amp;&amp; Boolean(_loc3_) &amp;&amp; _loc3_.thre &lt; _loc2_.thre</c>
        /// (<c>WKick.as:62</c>, <c>:87</c>): both tiles must exist, and the comparison is strict.
        /// </summary>
        [Test]
        public void OverLowTile_NeedsBothTiles_AndAStrictlyWeakerTop()
        {
            Assert.IsTrue(HoofStrikeRules.OverLowTile(true, true, 10f, 5f),
                "A weaker top over a solid body is the case this exists for.");

            Assert.IsFalse(HoofStrikeRules.OverLowTile(true, true, 10f, 10f),
                "Equal thresholds take the normal path — the oracle compares with <, not <=.");
            Assert.IsFalse(HoofStrikeRules.OverLowTile(true, true, 5f, 10f),
                "A stronger top is not a low obstacle.");
            Assert.IsFalse(HoofStrikeRules.OverLowTile(false, true, 10f, 5f),
                "No tile at the lower probe ⇒ no flag (Boolean(_loc2_)).");
            Assert.IsFalse(HoofStrikeRules.OverLowTile(true, false, 10f, 5f),
                "No tile at the upper probe ⇒ no flag (Boolean(_loc3_)).");
        }

        // ── Damage ────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>b.damage *= 2</c>, <c>b.otbros *= 1.5</c> on the kick only (<c>WKick.as:67-68</c>), and
        /// the stun payload each branch carries (<c>:55</c>, <c>:70</c>).
        /// </summary>
        [Test]
        public void Kick_DoublesDamage_AndThePunchDoesNot()
        {
            Assert.AreEqual(2f,   HoofStrikeRules.KickDamageScale,     0.0001f);
            Assert.AreEqual(1.5f, HoofStrikeRules.KickKnockbackScale,  0.0001f);
            Assert.AreEqual(60f,  HoofStrikeRules.KickStunDamage,      0.0001f);
            Assert.AreEqual(30f,  HoofStrikeRules.PunchStunDamage,     0.0001f);

            // The punch's own multipliers are the oracle's silence: it writes neither, so the weapon's
            // row values stand (damage 10, knock 5 — AllData.as:26).
            Assert.AreEqual(10f * HoofStrikeRules.KickDamageScale, 20f, 0.0001f,
                "The player's 10-damage punch row becomes 20 on a kick.");
        }

        /// <summary>
        /// The two sounds are distinct in the oracle — <c>m_big</c> for the kick, <c>m_med</c> for the
        /// punch (<c>WKick.as:81</c>, <c>:105</c>) — and a single shared cue would make the back strike
        /// silent-but-wrong rather than obviously different.
        /// </summary>
        [Test]
        public void TheTwoStrikes_CarryDifferentSounds()
        {
            Assert.AreEqual("m_big", HoofStrikeRules.KickSound);
            Assert.AreEqual("m_med", HoofStrikeRules.PunchSound);
        }

        // ── Press cadence (the ~40% dropped-press fix) ────────────────────────

        /// <summary>
        /// AS3 runs its flash frame at 30 Hz, while Unity's <c>FixedUpdate</c> runs at 50 Hz. With
        /// <c>dt = 0.02f</c> the accumulator advances 0.6 frames per tick, so a tick processes
        /// <b>zero</b> flash frames on two of every five. The old <c>TickPunch</c> cleared
        /// <c>_punchRequested</c> unconditionally and dropped the press on exactly those ticks.
        ///
        /// <para>This drives the real hold-until-<c>ProcessedFlashFrame</c> loop from every one of the
        /// five accumulator phases and requires a strike from all five — the "0% dropped" claim is
        /// only true if the residue does not decide the outcome.</para>
        /// </summary>
        [Test]
        public void A50HzFixedUpdate_FiresEveryPress_AcrossAllFiveCadencePhases()
        {
            int fired = 0;

            for (int phase = 0; phase < 5; phase++)
            {
                if (RunOnePressWithCadenceResidue(phase) > 0) fired++;
            }

            Assert.AreEqual(5, fired,
                "Every one of the five 50 Hz→30 Hz accumulator phases must produce a strike. " +
                "Clearing `_punchRequested` on a zero-frame tick is the ~40% dropped-press report.");
        }

        /// <summary>
        /// The other half of the AS3 gate: while a strike is in flight the hooves are busy
        /// (<c>t_attack &gt; 0</c> / the sweep's waypoints), so a new press must be refused rather
        /// than queued. <c>PlayerWeaponLoadout.Punch</c> reads exactly this property.
        /// </summary>
        [Test]
        public void IsBusy_IsTrueDuringAStrike_AndFalseOnceTheSweepFinishes()
        {
            UnarmedWeaponController ctrl = NewController();
            Vector2 hold = Vector2.zero;

            Assert.IsFalse(ctrl.IsBusy, "an idle pair of hooves must accept a press");

            ctrl.BeginAttack();
            ctrl.Tick(1f / 30f, hold, hold, Vector2.right);

            Assert.IsTrue(ctrl.IsBusy,
                "the first flash frame arms t_attack, so a second press in the same window is refused");

            ctrl.EndAttack();
            for (int i = 0; i < 40; i++) ctrl.Tick(1f / 30f, hold, hold, Vector2.right);

            Assert.IsFalse(ctrl.IsBusy,
                "after the strike window and its five-line sweep are spent the hooves are idle again");
        }

        /// <summary>
        /// <c>WKick.attack()</c> has no <c>t_auto</c> click debounce (<c>WKick.as:110-117</c>): it
        /// sets <c>t_attack = rapid</c> whenever <c>t_attack &lt;= 0</c> and never calls the base
        /// <c>Weapon.attack()</c>. The port's removed branch refreshed <c>t_auto</c> and returned, so
        /// a held trigger could never fire at all. Seeding <c>TAuto</c> high pins its absence.
        /// </summary>
        [Test]
        public void ATAutoCooldown_DoesNotSwallowAFreshStrike()
        {
            WeaponRuntimeState state = NewState();
            state.TAuto = 999;   // the removed debounce would refresh this forever and never fire

            var ctrl = new UnarmedWeaponController(state);
            Vector2 hold = Vector2.zero;

            ctrl.BeginAttack();
            for (int i = 0; i < 16; i++) ctrl.Tick(1f / 30f, hold, hold, Vector2.right);

            Assert.GreaterOrEqual(state.ShotsFired, 1,
                "a positive t_auto is the base Weapon.attack() debounce; WKick overrides attack() " +
                "and never runs it, so the hoof must still strike");
        }

        // ── Synchronous fire-frame sweep (HOOF-02) ────────────────────────────

        private sealed class RecordingHitVolume : IMeleeHitVolume
        {
            public readonly List<string> Events = new List<string>();
            public readonly List<(Vector2 from, Vector2 to)> Binds = new List<(Vector2, Vector2)>();
            public readonly List<bool> Toggles = new List<bool>();

            public void SetDamageContext(DamageContext ctx) => Events.Add("context");

            public void SetActive(bool active)
            {
                Toggles.Add(active);
                Events.Add(active ? "on" : "off");
            }

            public void BindMove(Vector2 prevTip, Vector2 currTip)
            {
                Binds.Add((prevTip, currTip));
                Events.Add("bind");
            }
        }

        /// <summary>
        /// <c>WKick.actions()</c> calls every <c>bindMove</c> in one pass (<c>WKick.as:71-104</c>) and
        /// <c>Bullet.bindMove</c> (<c>Bullet.as:280-309</c>) runs each immediately. The port must not
        /// defer the five front-hoof lines to later frames: the volume opens, binds all five in order,
        /// and closes on the single fire frame, and the plan carries <c>MakeNoise == false</c> because
        /// hoof noise is impact-only.
        /// </summary>
        [Test]
        public void Punch_BindsAllFiveLines_SynchronouslyOnTheSingleFireFrame()
        {
            RecordingHitVolume vol = RunSingleStrike(kick: false, out ShotPlan plan);

            Assert.AreEqual(5, vol.Binds.Count,
                "WKick.as:91-104 binds five lines; all of them must run on the fire frame.");
            CollectionAssert.AreEqual(new[] { true, false }, vol.Toggles,
                "the volume opens and closes on the same fire frame.");
            CollectionAssert.AreEqual(
                new[] { "context", "on", "bind", "bind", "bind", "bind", "bind", "off" },
                vol.Events,
                "all five lines must be bound between SetActive(true) and SetActive(false) on one frame.");
            Assert.IsFalse(plan.Cues.MakeNoise,
                "hoof noise fires on tile/door impact (Unit.crash), never on an empty swing.");
        }

        /// <summary>The back kick binds its two lines synchronously in the same way.</summary>
        [Test]
        public void Kick_BindsBothLines_SynchronouslyOnTheSingleFireFrame()
        {
            RecordingHitVolume vol = RunSingleStrike(kick: true, out ShotPlan plan);

            Assert.AreEqual(2, vol.Binds.Count,
                "WKick.as:73-79 binds two lines; both must run on the fire frame.");
            CollectionAssert.AreEqual(new[] { true, false }, vol.Toggles,
                "the volume opens and closes on the same fire frame.");
            CollectionAssert.AreEqual(
                new[] { "context", "on", "bind", "bind", "off" },
                vol.Events,
                "both lines must be bound between SetActive(true) and SetActive(false) on one frame.");
            Assert.IsFalse(plan.Cues.MakeNoise,
                "the kick's noise is impact-only as well.");
        }

        // ── HOOF-04: WPunch (scorpion punch) ───────────────────────────────────

        /// <summary>
        /// <c>WPunch.actions()</c> (<c>WPunch.as:24-64</c>): decrements <c>t_attack</c>, fires at
        /// <c>rapid - 5</c>, emits a standard <c>Bullet</c> via <c>Weapon.shoot()</c>, then stamps
        /// <c>b.liv = 5</c>, <c>b.probiv = 1</c>, <c>b.retDam = true</c> and plays <c>"m_med"</c>.
        /// </summary>
        [Test]
        public void PunchWeaponController_FiresAtRapidMinusFive_WithAs3OverridesAndSound()
        {
            Assert.AreEqual(5, PunchWeaponController.FireFrameOffset, "WPunch.as:28 — rapid - 5");
            Assert.AreEqual(5, PunchWeaponController.BulletLifetimeFrames, "WPunch.as:46 — b.liv = 5");
            Assert.AreEqual(1f, PunchWeaponController.BulletPenetration, "WPunch.as:62 — b.probiv = 1");
            Assert.AreEqual("m_med", PunchWeaponController.StrikeSoundId, "WPunch.as:60 — Snd.ps(\"m_med\")");

            const float rapid = 15f;
            WeaponRuntimeState state = NewScorpPunchState(rapid);
            var ctrl = new PunchWeaponController(state);

            Vector2 hold = new Vector2(2f, 1.5f);
            Vector2 aim  = new Vector2(4f, 3f);

            ctrl.BeginAttack();

            // rapid=15: tick 1 decrements 15→14 … tick 5 decrements 11→10 == rapid - 5.
            for (int i = 0; i < 4; i++)
            {
                ctrl.Tick(1f / 30f, hold, hold, aim);
                Assert.AreEqual(0, state.ShotsFired,
                    $"the punch must not fire before t_attack == rapid - 5 (after tick {i + 1} t_attack={state.TAttack}).");
            }

            ctrl.Tick(1f / 30f, hold, hold, aim);

            Assert.AreEqual(1, state.ShotsFired, "WPunch.as:28 fires at t_attack == rapid - 5.");
            Assert.AreEqual((int)rapid - PunchWeaponController.FireFrameOffset, state.TAttack,
                "after the fire frame t_attack is still counting down from rapid - 5.");

            IReadOnlyList<ShotPlan> plans = ctrl.FlushShotPlans();
            Assert.AreEqual(1, plans.Count, "one punch emits one projectile plan.");

            ShotPlan plan = plans[0];
            Assert.AreEqual(ShotKind.Projectile, plan.Kind,
                "WPunch calls the inherited Weapon.shoot(), emitting a standard Bullet — not a MeleeSweep.");
            Assert.AreEqual(ShotOrigin.HoldPoint, plan.Origin);
            Assert.AreEqual(hold, plan.WorldPosition);
            Assert.AreEqual(Mathf.Atan2(aim.y - hold.y, aim.x - hold.x), plan.AngleRad, 1e-4f,
                "WPunch.as:32-39 aims the punch at the cursor.");
            Assert.AreEqual(5, plan.LifetimeFramesOverride, "WPunch.as:46 writes b.liv = 5.");
            Assert.AreEqual(1f, plan.PenetrationOverride, "WPunch.as:62 writes b.probiv = 1.");
            Assert.IsFalse(plan.Cues.PlayShootSound,
                "the strike audio is the controller's hard-coded m_med, not the row's sndShoot.");
            Assert.IsFalse(plan.Cues.SpawnShellCasing);
            Assert.IsFalse(plan.Cues.SpawnMuzzleFlash);
            Assert.IsFalse(plan.Cues.MakeNoise,
                "scorppunch* author no <snd noise>: noiseRadius is 0, so the punch is silent.");
            Assert.AreEqual(0, plan.Cues.ShineRadius);

            Assert.AreEqual("m_med", ctrl.ConsumeStrikeSound(), "WPunch.as:60 plays m_med on the fire frame.");
            Assert.IsNull(ctrl.ConsumeStrikeSound(), "the strike sound is readable once.");

            ctrl.Dispose();
        }

        /// <summary>
        /// <c>WPunch.attack()</c> overrides the base method and never calls it
        /// (<c>WPunch.as:67-74</c>): <c>t_attack = rapid; return true;</c>. The base
        /// <c>Weapon.attack()</c> <c>t_auto</c> click debounce therefore must not swallow a punch.
        /// </summary>
        [Test]
        public void PunchWeaponController_HasNoTAutoClickDebounce()
        {
            WeaponRuntimeState state = NewScorpPunchState(15f);
            state.TAuto = 999;   // the base Weapon.attack() debounce would refresh this forever

            var ctrl = new PunchWeaponController(state);
            Vector2 hold = Vector2.zero;

            ctrl.BeginAttack();
            for (int i = 0; i < 6; i++) ctrl.Tick(1f / 30f, hold, hold, Vector2.right);

            Assert.GreaterOrEqual(state.ShotsFired, 1,
                "a positive t_auto must not block WPunch.attack() (WPunch.as:67-74 overrides it).");
            ctrl.Dispose();
        }

        /// <summary>
        /// The 30 Hz flash cadence against a 50 Hz <c>FixedUpdate</c>: a tick can process zero
        /// canonical frames. <see cref="PunchWeaponController.ProcessedFlashFrame"/> reports whether
        /// one ran, and a held trigger still fires once the frames accumulate.
        /// </summary>
        [Test]
        public void PunchWeaponController_RespectsProcessedFlashFrame_At50Hz()
        {
            WeaponRuntimeState state = NewScorpPunchState(15f);
            var ctrl = new PunchWeaponController(state);

            // 0.02 s × 30 Hz = 0.6 canonical frames — no frame on this tick.
            ctrl.Tick(0.02f, Vector2.zero, Vector2.zero, Vector2.right);
            Assert.IsFalse(ctrl.ProcessedFlashFrame, "0.6 frames accumulated — no canonical frame ran.");
            Assert.AreEqual(0, state.TAttack, "a zero-frame tick must not advance t_attack.");

            ctrl.BeginAttack();
            int zeroFrameTicks = 0;

            for (int i = 0; i < 20 && state.ShotsFired == 0; i++)
            {
                ctrl.Tick(0.02f, Vector2.zero, Vector2.zero, Vector2.right);
                if (!ctrl.ProcessedFlashFrame) zeroFrameTicks++;
            }

            Assert.Greater(zeroFrameTicks, 0, "control: the 50 Hz cadence really produces zero-frame ticks.");
            Assert.AreEqual(1, state.ShotsFired,
                "the held trigger still fires on the canonical frame where t_attack == rapid - 5.");
            ctrl.Dispose();
        }

        /// <summary>
        /// AS3 <c>Weapon.create()</c> dispatches <c>punch &gt; 0 → WPunch</c> (<c>Weapon.as:383-385</c>).
        /// That is the scorpions' projectile punch, distinct from the player's <c>WKick</c>
        /// <see cref="UnarmedWeaponController"/> that <c>PlayerWeaponLoadout</c> builds directly.
        /// </summary>
        [Test]
        public void WeaponControllerFactory_RoutesPunchGreaterThanZero_ToPunchWeaponController()
        {
            WeaponDefinition def = PFE.Tests.Editor.Core.OfflineScriptableObject.Create<WeaponDefinition>();
            def.weaponId   = "scorppunch";
            def.weaponType = WeaponType.Internal;
            def.punch      = 1;
            def.rapid      = 15f;
            def.baseDamage = 12f;

            var factory = new WeaponControllerFactory();
            IWeaponController controller = factory.Create(def);

            Assert.IsInstanceOf<PunchWeaponController>(controller,
                "punch > 0 is AS3 WPunch — not the player's WKick UnarmedWeaponController.");
            controller.Dispose();
        }

        // ── HOOF-03: stun proc, RetDam, WPunch retDam ──────────────────────────

        /// <summary>
        /// <c>WKick.as:52-54</c> — the stun chance is <c>punchDamMult - 1</c> only when the multiplier
        /// exceeds 1; at or below 1 the constructor's <c>dopCh = 0</c> stands.
        /// </summary>
        [Test]
        public void StunChance_IsZeroAtOrBelowOne_AndPunchMultMinusOneAbove()
        {
            Assert.AreEqual(0f, HoofStrikeRules.StunChance(1f), 1e-6f);
            Assert.AreEqual(0f, HoofStrikeRules.StunChance(0.5f), 1e-6f);
            Assert.AreEqual(1f, HoofStrikeRules.StunChance(2f), 1e-6f);
            Assert.AreEqual(0.5f, HoofStrikeRules.StunChance(1.5f), 1e-6f);
        }

        [Test]
        public void StunDamage_IsThirtyOnThePunch_AndSixtyOnTheKick()
        {
            Assert.AreEqual(30f, HoofStrikeRules.StunDamage(kick: false), 1e-6f, "WKick.as:55 — punch dopDamage = 30.");
            Assert.AreEqual(60f, HoofStrikeRules.StunDamage(kick: true), 1e-6f, "WKick.as:70 — kick dopDamage = 60.");
        }

        /// <summary>
        /// Without a <c>powerkick</c>/<c>buck</c> perk (<c>punchDamMult &lt;= 1</c>) the strike still
        /// carries <c>b.retDam = true</c> (<c>WKick.as:39</c>) but stamps no stun effect: the oracle's
        /// <c>dopCh</c> stays at its constructor value of 0 (<c>WKick.as:19, 52-56</c>).
        /// </summary>
        [Test]
        public void UnarmedStrike_StampsRetDam_AndNoStunProc_WhenPunchDamMultIsOne()
        {
            RunSingleStrike(kick: false, out ShotPlan punch);
            Assert.IsTrue(punch.Damage.RetDam, "WKick.as:39 — b.retDam = true on the front punch.");
            Assert.IsNull(punch.Damage.DopEffect, "WKick.as:52 — punchDamMult <= 1 stamps no stun effect.");
            Assert.AreEqual(0f, punch.Damage.DopChance, 1e-6f);
            Assert.AreEqual(0f, punch.Damage.DopDamage, 1e-6f);

            RunSingleStrike(kick: true, out ShotPlan kick);
            Assert.IsTrue(kick.Damage.RetDam, "WKick.as:39 — b.retDam = true on the back kick too.");
            Assert.IsNull(kick.Damage.DopEffect);
            Assert.AreEqual(0f, kick.Damage.DopChance, 1e-6f);
            Assert.AreEqual(0f, kick.Damage.DopDamage, 1e-6f);
        }

        /// <summary>
        /// With <c>powerkick</c>/<c>buck</c> (<c>punchDamMult &gt; 1</c>) the strike stamps
        /// <c>dopEffect = "stun"</c>, <c>dopCh = punchDamMult - 1</c> and <c>dopDamage = 30</c> on the
        /// punch / <c>60</c> on the kick (<c>WKick.as:52-56, 70</c>).
        /// </summary>
        [Test]
        public void UnarmedStrike_WithPowerkick_StampsTheStunProc()
        {
            var stats = new PunchStats { PunchDamMult = 1.6f };

            RunSingleStrike(kick: false, out ShotPlan punch, stats);
            Assert.IsTrue(punch.Damage.RetDam);
            Assert.AreEqual("stun", punch.Damage.DopEffect, "WKick.as:20, 54 — the front strike stuns.");
            Assert.AreEqual(0.6f, punch.Damage.DopChance, 1e-5f, "dopCh = punchDamMult - 1 (WKick.as:54).");
            Assert.AreEqual(30f, punch.Damage.DopDamage, 1e-5f, "WKick.as:55 — punch dopDamage = 30.");

            RunSingleStrike(kick: true, out ShotPlan kick, stats);
            Assert.IsTrue(kick.Damage.RetDam);
            Assert.AreEqual("stun", kick.Damage.DopEffect);
            Assert.AreEqual(0.6f, kick.Damage.DopChance, 1e-5f);
            Assert.AreEqual(60f, kick.Damage.DopDamage, 1e-5f, "WKick.as:70 — the kick overwrites dopDamage = 60.");
        }

        /// <summary>
        /// <c>WPunch.as:63</c> — the scorpion punch stamps <c>b.retDam = true</c> on its bullet.
        /// </summary>
        [Test]
        public void PunchWeaponController_StampsRetDam()
        {
            WeaponRuntimeState state = NewScorpPunchState(15f);
            var ctrl = new PunchWeaponController(state);
            Vector2 hold = Vector2.zero;

            ctrl.BeginAttack();
            for (int i = 0; i < 6 && state.ShotsFired == 0; i++)
                ctrl.Tick(1f / 30f, hold, hold, Vector2.right);

            Assert.AreEqual(1, state.ShotsFired);
            ShotPlan plan = ctrl.FlushShotPlans()[0];
            Assert.IsTrue(plan.Damage.RetDam, "WPunch.as:63 — b.retDam = true.");
            ctrl.Dispose();
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        /// <summary>
        /// A punch row as data, not a <c>ScriptableObject</c>: this fixture runs in the offline
        /// harness, where <c>ScriptableObject.CreateInstance</c> throws an ECall <c>SecurityException</c>
        /// before the first assertion. <c>WeaponSpec</c> is the pure-C# implementation of the same
        /// interface the controller reads.
        /// </summary>
        private static WeaponRuntimeState NewState()
        {
            var spec = new WeaponSpec
            {
                weaponId   = "test_punch",
                weaponType = WeaponType.Internal,
                punch      = 1,
                rapid      = 13f,
                baseDamage = 10f,
                knockback  = 5f,
            };

            return new WeaponRuntimeState(spec);
        }

        private static UnarmedWeaponController NewController() => new UnarmedWeaponController(NewState());

        /// <summary>
        /// Minimal <see cref="IWeaponStatSource"/> for the HOOF-03 stun tests — every multiplier is
        /// the AS3 <c>Pers</c> declaration default except <see cref="PunchDamMult"/>.
        /// </summary>
        private sealed class PunchStats : IWeaponStatSource
        {
            public float PunchDamMult { get; set; } = 1f;

            float IWeaponStatSource.ReloadMult => 1f;
            float IWeaponStatSource.RecoilMult => 1f;
            float IWeaponStatSource.JammedMult => 1f;
            float IWeaponStatSource.Recyc => 0f;
            bool IWeaponStatSource.AlicornForm => false;
            float IWeaponStatSource.MeleeDamMult => 1f;
            float IWeaponStatSource.MeleeSpdMult => 1f;
            float IWeaponStatSource.PunchDamMult => PunchDamMult;
            float IWeaponStatSource.KickDestroy => 30f;
            float IWeaponStatSource.MeleeRun => 10f;
            float IWeaponStatSource.MeleeR => 100f;
            float IWeaponStatSource.CritInvis => 0f;
            float IWeaponStatSource.Desintegr => 0f;
            float IWeaponStatSource.AllPrecMult => 1f;
            float IWeaponStatSource.RunPenalty => 0.5f;
            float IWeaponStatSource.JumpPenalty => 0.3f;
            float IWeaponStatSource.BackPenalty => 0.4f;
            float IWeaponStatSource.StayBonus => 0.3f;
            float IWeaponStatSource.MazilAdd => 0f;
            float IWeaponStatSource.WeaponRotationMultiplier => 1f;
            float IWeaponStatSource.PrecisionMultiplier => 1f;
            float IWeaponStatSource.PrecMultCont => 1f;
            float IWeaponStatSource.WeaponSkillMultiplier(int skillCode) => 1f;
            int IWeaponStatSource.OwnerWeaponSkillLevel(int skillCode) => HitAvoidance.UnknownOwnerSkillLevel;
            float IWeaponStatSource.AllDamMult => 1f;
            float IWeaponStatSource.GunsDamMult => 1f;
            float IWeaponStatSource.SpellsDamMult => 1f;
            float IWeaponStatSource.CritCh => 0f;
            float IWeaponStatSource.CritDamMult => 2f;
            float IWeaponStatSource.DamPony => 1f;
            float IWeaponStatSource.DamZombie => 1f;
            float IWeaponStatSource.DamRobot => 1f;
            float IWeaponStatSource.DamInsect => 1f;
            float IWeaponStatSource.DamMonster => 1f;
            float IWeaponStatSource.DamAlicorn => 1f;
            float IWeaponStatSource.WeaponPerkStat(string family, string stat, float fallback) => fallback;
        }

        private static WeaponRuntimeState NewScorpPunchState(float rapid)
        {
            var spec = new WeaponSpec
            {
                weaponId   = "scorppunch",
                weaponType = WeaponType.Internal,
                punch      = 1,
                rapid      = rapid,
                baseDamage = 12f,
                knockback  = 16f,
                noiseRadius = 0f,
            };

            return new WeaponRuntimeState(spec);
        }

        /// <summary>
        /// One press, starting from a chosen accumulator phase, driven exactly as
        /// <c>PlayerWeaponLoadout.TickPunch</c> drives a real controller: hold <c>BeginAttack</c>
        /// until a flash frame was processed, then release. Returns the strikes that actually fired.
        /// </summary>
        private static int RunOnePressWithCadenceResidue(int idleTicks)
        {
            UnarmedWeaponController ctrl = NewController();
            Vector2 hold = Vector2.zero;
            Vector2 aim  = Vector2.right;

            // Walk the 50 Hz accumulator to the requested phase before the press lands.
            for (int i = 0; i < idleTicks; i++) ctrl.Tick(0.02f, hold, hold, aim);

            ctrl.BeginAttack();
            bool requested = true;

            // Ticks until the press was seen AND the strike's fire frame has run. The request is
            // released on a processed frame; the timer then carries the strike to impact on its own.
            for (int i = 0; i < 64 && (requested || ctrl.State.ShotsFired == 0); i++)
            {
                ctrl.Tick(0.02f, hold, hold, aim);

                if (requested && ctrl.ProcessedFlashFrame)
                {
                    requested = false;
                    ctrl.EndAttack();
                }
            }

            int shots = ctrl.State.ShotsFired;
            ctrl.Dispose();
            return shots;
        }

        private static float[] Heights(HoofSegment[] segs)
        {
            var heights = new float[segs.Length];
            for (int i = 0; i < segs.Length; i++) heights[i] = segs[i].HeightAboveFeet(FeetY);
            return heights;
        }

        /// <summary>
        /// Drive one press until the strike fires, capture the plan, then keep ticking with the
        /// trigger released to prove nothing was deferred to a later flash frame.
        /// </summary>
        private static RecordingHitVolume RunSingleStrike(bool kick, out ShotPlan plan,
                                                         IWeaponStatSource stats = null)
        {
            plan = default;

            UnarmedWeaponController ctrl = new UnarmedWeaponController(NewState(), stats);
            var vol = new RecordingHitVolume();
            ctrl.HitVolume = vol;

            Vector2 hold = Vector2.zero;
            ctrl.Kick = kick;
            ctrl.BeginAttack();

            bool fired = false;
            for (int i = 0; i < 16 && !fired; i++)
            {
                ctrl.Tick(1f / 30f, hold, hold, Vector2.right);
                fired = ctrl.State.ShotsFired > 0;
            }

            Assert.IsTrue(fired, "control: the strike must fire within 16 flash frames.");

            IReadOnlyList<ShotPlan> plans = ctrl.FlushShotPlans();
            Assert.AreEqual(1, plans.Count, "one strike publishes one MeleeSweep plan.");
            plan = plans[0];

            ctrl.EndAttack();
            for (int i = 0; i < 10; i++) ctrl.Tick(1f / 30f, hold, hold, Vector2.right);
            ctrl.Dispose();
            return vol;
        }
    }

    /// <summary>
    /// Pins the beast family's scorpion <c>WPunch</c> mounting table — AS3
    /// <c>UnitMonstrik.as:45-65</c> gives each scorpion its own punch weapon id.
    /// </summary>
    [TestFixture]
    public class BeastScorpionPunchTests
    {
        [Test]
        public void ScorpionPunchWeaponId_MapsOnlyTheThreeScorpions()
        {
            Assert.AreEqual("scorppunch",
                PFE.Entities.Enemies.Archetypes.BeastController.ScorpionPunchWeaponId("scorp1"),
                "UnitMonstrik.as:49 — scorp1 mounts new WPunch(this, \"scorppunch\").");
            Assert.AreEqual("scorp2punch",
                PFE.Entities.Enemies.Archetypes.BeastController.ScorpionPunchWeaponId("scorp2"),
                "UnitMonstrik.as:56 — scorp2 mounts scorp2punch.");
            Assert.AreEqual("scorp3punch",
                PFE.Entities.Enemies.Archetypes.BeastController.ScorpionPunchWeaponId("scorp3"),
                "UnitMonstrik.as:63 — scorp3 mounts scorp3punch.");

            foreach (string id in new[] { "rat", "molerat", "tarakan", "scorp", "scorp4", "", null })
            {
                Assert.IsNull(
                    PFE.Entities.Enemies.Archetypes.BeastController.ScorpionPunchWeaponId(id),
                    $"'{id}' is not one of the three scorpion ids (UnitMonstrik.as:45-65).");
            }
        }
    }
}
