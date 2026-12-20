using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using PFE.Data.Definitions;
using PFE.Systems.Combat;
using PFE.Systems.Weapons;
using PFE.Systems.Weapons.Controllers;
using PFE.Tests.Editor.Common;
using PFE.Tests.Editor.Core;

namespace PFE.Tests.EditMode.Systems.Weapons
{
    /// <summary>
    /// Pins weapon recoil parity with AS3 <c>Weapon.as</c>: <c>&lt;phis recoil&gt;</c> import
    /// (<c>recoilFrames</c>, <c>recoilLift = recoil/2</c>), variant override application, the
    /// Unity Y-up RotUp lift direction in both ranged and magic controllers, the non-player x0.2
    /// recoil scale, and WMagic applying <c>recoilMult</c> plus the &gt;3 floor.
    ///
    /// <para><b>Built on <see cref="WeaponSpec"/>, not on <c>WeaponDefinition</c>, for the controller
    /// fixtures.</b> Both controllers read the definition only through <see cref="IWeaponStats"/>, so
    /// they need no <c>ScriptableObject</c> and run offline. The variant write
    /// (<c>WeaponVariantStats.ApplyTo</c>) still takes a <c>WeaponDefinition</c>; that one allocation
    /// goes through <see cref="OfflineScriptableObject"/> so it is also clear of the editor ECall.</para>
    /// </summary>
    [TestFixture]
    public class WeaponRecoilTests
    {
        private const float Dt = 1f / 30f;

        private sealed class FakeWeaponStats : IWeaponStatSource
        {
            public float RecoilMult = 1f;

            public float ReloadMult => 1f;
            public float JammedMult => 1f;
            public float Recyc => 0f;
            public bool AlicornForm => false;
            public float MeleeDamMult => 1f;
            public float MeleeSpdMult => 1f;
            public float PunchDamMult => 1f;
            public float KickDestroy => 30f;
            public float MeleeRun => 10f;
            public float MeleeR => 100f;
            public float CritInvis => 0f;
            public float Desintegr => 0f;
            public float AllPrecMult => 1f;
            public float RunPenalty => 0.5f;
            public float JumpPenalty => 0.3f;
            public float BackPenalty => 0.4f;
            public float StayBonus => 0.3f;
            public float MazilAdd => 0f;
            public float WeaponRotationMultiplier => 1f;
            public float PrecisionMultiplier => 1f;
            public float WeaponSkillMult => 1f;
            public int OwnerSkillLevel = HitAvoidance.UnknownOwnerSkillLevel;
            public float AllDamMult => 1f;
            public float GunsDamMult => 1f;
            public float SpellsDamMult => 1f;
            public float CritCh => 0f;
            public float CritDamMult => 2f;

            public float WeaponSkillMultiplier(int skillCode) => WeaponSkillMult;
            public int OwnerWeaponSkillLevel(int skillCode) => OwnerSkillLevel;
            public float WeaponPerkStat(string family, string stat, float fallback) => fallback;

            float IWeaponStatSource.ReloadMult => 1f;
            float IWeaponStatSource.RecoilMult => RecoilMult;
            float IWeaponStatSource.JammedMult => JammedMult;
            float IWeaponStatSource.Recyc => Recyc;
            bool IWeaponStatSource.AlicornForm => AlicornForm;
            float IWeaponStatSource.MeleeDamMult => MeleeDamMult;
            float IWeaponStatSource.MeleeSpdMult => MeleeSpdMult;
            float IWeaponStatSource.PunchDamMult => PunchDamMult;
            float IWeaponStatSource.KickDestroy => KickDestroy;
            float IWeaponStatSource.MeleeRun => MeleeRun;
            float IWeaponStatSource.MeleeR => MeleeR;
            float IWeaponStatSource.CritInvis => CritInvis;
            float IWeaponStatSource.Desintegr => Desintegr;
            float IWeaponStatSource.AllPrecMult => AllPrecMult;
            float IWeaponStatSource.RunPenalty => RunPenalty;
            float IWeaponStatSource.JumpPenalty => JumpPenalty;
            float IWeaponStatSource.BackPenalty => BackPenalty;
            float IWeaponStatSource.StayBonus => StayBonus;
            float IWeaponStatSource.MazilAdd => MazilAdd;
            float IWeaponStatSource.WeaponRotationMultiplier => WeaponRotationMultiplier;
            float IWeaponStatSource.PrecisionMultiplier => PrecisionMultiplier;
            float IWeaponStatSource.PrecMultCont => 1f;
            float IWeaponStatSource.AllDamMult => AllDamMult;
            float IWeaponStatSource.GunsDamMult => GunsDamMult;
            float IWeaponStatSource.SpellsDamMult => SpellsDamMult;
            float IWeaponStatSource.CritCh => CritCh;
            float IWeaponStatSource.CritDamMult => CritDamMult;
            float IWeaponStatSource.DamPony => 1f;
            float IWeaponStatSource.DamZombie => 1f;
            float IWeaponStatSource.DamRobot => 1f;
            float IWeaponStatSource.DamInsect => 1f;
            float IWeaponStatSource.DamMonster => 1f;
            float IWeaponStatSource.DamAlicorn => 1f;
        }

        private static WeaponSpec MakeSpec(
            WeaponType type = WeaponType.Guns,
            int recoilFrames = 0, float recoilLift = 0f,
            float rapid = 10f, int magazineSize = 30,
            int projectilesPerShot = 1, float deviation = 0f)
        {
            // WeaponSpec is the pure IWeaponStats the controllers actually read, so no
            // ScriptableObject ECall sits between the fixture and the code under test.
            return new WeaponSpec
            {
                weaponId           = "recoil_test",
                weaponType         = type,
                baseDamage         = 10f,
                rapid              = rapid,
                magazineSize       = magazineSize,
                maxDurability      = 100,
                projectilesPerShot = projectilesPerShot,
                burstCount         = 0,
                prepFrames         = 0,
                reloadTime         = 0f,
                deviation          = deviation,
                critChance         = 0f,
                skillLevel         = 0,
                weaponLevel        = 0,
                ammoPerShot        = 1,
                recoilFrames       = recoilFrames,
                recoilLift         = recoilLift,
                magicPoolCost      = 0f,
                manaHealthCost     = 0f,
            };
        }

        private static void FireRangedOnce(WeaponRuntimeState state,
            RangedWeaponController ctrl, Vector2 aim, float rotUp)
        {
            state.X = 0f;
            state.Y = 0f;
            state.RotUp = rotUp;
            ctrl.BeginAttack();
            ctrl.Tick(Dt, Vector2.zero, Vector2.zero, aim);
            ctrl.EndAttack();
        }

        private static void FireMagicOnce(WeaponRuntimeState state,
            MagicWeaponController ctrl, Vector2 aim, float rotUp)
        {
            state.X = 0f;
            state.Y = 0f;
            state.RotUp = rotUp;
            ctrl.BeginAttack();
            ctrl.Tick(Dt, Vector2.zero, Vector2.zero, aim);
            ctrl.EndAttack();
        }

        // ── Data / import contract ────────────────────────────────────────────

        [Test]
        public void ImportedContent_RecoilFramesAndLiftMatchAllData()
        {
            // p10mm: <phis recoil='5'> -> 5 frames, lift 2 (int 5/2 truncates toward zero).
            Assert.AreEqual(5, AssetScalar("p10mm", "recoilFrames"));
            Assert.AreEqual(2, AssetScalar("p10mm", "recoilLift"));

            // p308c: recoil='6' -> lift 3.
            Assert.AreEqual(6, AssetScalar("p308c", "recoilFrames"));
            Assert.AreEqual(3, AssetScalar("p308c", "recoilLift"));

            // minigun: recoil='1' -> int 1/2 = 0 (not 0.5).
            Assert.AreEqual(1, AssetScalar("minigun", "recoilFrames"));
            Assert.AreEqual(0, AssetScalar("minigun", "recoilLift"));

            // a_fire: recoil='3' -> int 3/2 = 1 (not 1.5).
            Assert.AreEqual(3, AssetScalar("a_fire", "recoilFrames"));
            Assert.AreEqual(1, AssetScalar("a_fire", "recoilLift"));
        }

        /// <summary>
        /// The integer value of one scalar field on a shipped weapon asset, read as text rather than
        /// through <c>Resources.Load</c> — the latter is an ECall and throws outside the editor, so the
        /// data contract would otherwise be unexercised in the offline harness.
        /// </summary>
        private static int AssetScalar(string weaponId, string field)
        {
            string root = SourceLint.ProjectRoot();
            string path = Path.Combine(root, "Assets", "_PFE", "Data", "Resources", "Weapons",
                                       weaponId + ".asset");
            Assert.IsTrue(File.Exists(path), "Weapon asset missing: " + path);

            var match = Regex.Match(
                File.ReadAllText(path),
                @"(?m)^\s*" + field + @":\s*(\d+)\s*$");
            Assert.IsTrue(match.Success, path + " has no integer '" + field + "' line");
            return int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        }

        [Test]
        public void AllShippedWeaponAssets_RecoilLiftIsIntegerHalfOfFrames()
        {
            string dir = Path.Combine(SourceLint.ProjectRoot(),
                "Assets", "_PFE", "Data", "Resources", "Weapons");
            Assert.IsTrue(Directory.Exists(dir), "Weapon asset directory missing: " + dir);

            int checkedAssets = 0;
            foreach (string path in Directory.GetFiles(dir, "*.asset"))
            {
                string text = File.ReadAllText(path);
                Match framesMatch = Regex.Match(text, @"(?m)^\s*recoilFrames:\s*(-?\d+)\s*$");
                Match liftMatch   = Regex.Match(text, @"(?m)^\s*recoilLift:\s*(-?[\d.]+)\s*$");
                if (!framesMatch.Success || !liftMatch.Success) continue;

                int frames = int.Parse(framesMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                double lift = double.Parse(liftMatch.Groups[1].Value, CultureInfo.InvariantCulture);

                Assert.AreEqual((double)(frames / 2), lift, 1e-9,
                    Path.GetFileName(path) + ": recoilLift must equal integer recoilFrames / 2 " +
                    "(AS3 Weapon.as:569 `recoilUp = recoil / 2` truncates toward zero).");
                checkedAssets++;
            }

            Assert.Greater(checkedAssets, 100,
                "control: the scan must actually find the shipped weapon assets.");
        }

        [Test]
        public void VariantRecoilOverride_UpdatesBothFramesAndLift()
        {
            var def = OfflineScriptableObject.Create<WeaponDefinition>();
            def.recoilFrames = 4;
            def.recoilLift = 2f;

            // A variant <phis> is the SECOND <phis> run at the same index (WeaponVariantXml.Read).
            var data = WeaponVariantXml.Read(
                "<char maxhp='100'/><char maxhp='200'/>" +
                "<phis speed='150'/><phis speed='150' recoil='10'/>", 1);
            var o = WeaponVariantOverrides.Parse(data);
            Assert.IsNotNull(o);

            WeaponVariantStats.ApplyTo(def, o);
            Assert.AreEqual(10, def.recoilFrames);
            Assert.AreEqual(5f, def.recoilLift, 1e-5f);

            // An authored recoil='0' is a real override to zero, including the derived lift.
            var zero = WeaponVariantOverrides.Parse(WeaponVariantXml.Read(
                "<char maxhp='100'/><char maxhp='200'/>" +
                "<phis recoil='4'/><phis recoil='0'/>", 1));
            WeaponVariantStats.ApplyTo(def, zero);
            Assert.AreEqual(0, def.recoilFrames);
            Assert.AreEqual(0f, def.recoilLift, 1e-5f);

            // Absent variant recoil inherits the existing frames and lift.
            def.recoilFrames = 7;
            def.recoilLift = 3f;
            var absent = WeaponVariantOverrides.Parse(WeaponVariantXml.Read(
                "<char maxhp='100'/><char maxhp='200'/>" +
                "<phis recoil='7'/><phis speed='1'/>", 1));
            WeaponVariantStats.ApplyTo(def, absent);
            Assert.AreEqual(7, def.recoilFrames);
            Assert.AreEqual(3f, def.recoilLift, 1e-5f);
        }

        [Test]
        public void VariantRecoilOverride_OddRecoil_LiftTruncatesTowardZero()
        {
            var def = OfflineScriptableObject.Create<WeaponDefinition>();

            var five = WeaponVariantOverrides.Parse(WeaponVariantXml.Read(
                "<char maxhp='100'/><char maxhp='200'/><phis recoil='1'/><phis recoil='5'/>", 1));
            Assert.IsNotNull(five);
            WeaponVariantStats.ApplyTo(def, five);
            Assert.AreEqual(5, def.recoilFrames);
            Assert.AreEqual(2f, def.recoilLift, 1e-5f, "5 / 2 truncates to 2 in AS3 int division.");

            var one = WeaponVariantOverrides.Parse(WeaponVariantXml.Read(
                "<char maxhp='100'/><char maxhp='200'/><phis recoil='1'/><phis recoil='1'/>", 1));
            Assert.IsNotNull(one);
            WeaponVariantStats.ApplyTo(def, one);
            Assert.AreEqual(1, def.recoilFrames);
            Assert.AreEqual(0f, def.recoilLift, 1e-5f, "1 / 2 truncates to 0 in AS3 int division.");
        }

        [Test]
        public void ImportAndVariant_RecoilLiftUsesIntegerDivision()
        {
            string importer = SourceLint.ReadStripped("Editor/Importers/WeaponDataImporter.cs");
            Assert.That(Regex.IsMatch(importer, @"def\.recoilLift\s*=\s*def\.recoilFrames\s*/\s*2\s*;"),
                "The importer must compute recoilLift with integer division: AS3 Weapon.as:569 " +
                "`recoilUp = recoil / 2` truncates toward zero.");

            string definition = SourceLint.ReadStripped("Data/Definitions/WeaponDefinition.cs");
            Assert.That(Regex.IsMatch(definition, @"target\.recoilLift\s*=\s*o\.Recoil\s*/\s*2\s*;"),
                "A variant recoil override must recompute lift with the same integer division.");
        }

        // ── Ranged RotUp direction (Unity Y-up) ──────────────────────────────

        [Test]
        public void Ranged_RecoilLift_MovesMuzzleUpFacingRight()
        {
            var def = MakeSpec();
            var state = new WeaponRuntimeState(def);
            state.OwnerFaction = FactionType.Player;
            var ctrl = new RangedWeaponController(state);
            FireRangedOnce(state, ctrl, new Vector2(10f, 0f), rotUp: 50f);
            var plans = ctrl.FlushShotPlans();
            ctrl.Dispose();

            Assert.AreEqual(1, plans.Count);
            // State.Rot = 0, facing right: AS3 -rotUp*storona/50 -> Unity +rotUp/50 = +1 rad.
            Assert.AreEqual(1f, plans[0].AngleRad, 1e-4f,
                "Facing right, positive (CCW/UP) lift must be ADDED to the muzzle angle.");
        }

        [Test]
        public void Ranged_RecoilLift_MovesMuzzleUpFacingLeft()
        {
            var def = MakeSpec();
            var state = new WeaponRuntimeState(def);
            state.OwnerFaction = FactionType.Player;
            var ctrl = new RangedWeaponController(state);
            FireRangedOnce(state, ctrl, new Vector2(-10f, 0f), rotUp: 50f);
            var plans = ctrl.FlushShotPlans();
            ctrl.Dispose();

            Assert.AreEqual(1, plans.Count);
            // State.Rot = pi, facing left: subtracting rotUp/50 moves to pi - 1, whose
            // Y-up sine is positive (UP).
            Assert.That(plans[0].AngleRad, Is.EqualTo(Mathf.PI - 1f).Within(1e-4f),
                "Facing left, the lift must SUBTRACT from pi so the muzzle still rises.");
            Assert.Greater(Mathf.Sin(plans[0].AngleRad), 0f);
        }

        [Test]
        public void Ranged_RecoilLift_AimingStraightVertical_UsesMinusOneFacingSign()
        {
            var def = MakeSpec();

            var upState = new WeaponRuntimeState(def);
            upState.OwnerFaction = FactionType.Player;
            var upCtrl = new RangedWeaponController(upState);
            FireRangedOnce(upState, upCtrl, new Vector2(0f, 10f), rotUp: 50f);
            var upPlans = upCtrl.FlushShotPlans();
            upCtrl.Dispose();

            Assert.AreEqual(1, upPlans.Count);
            // State.X == aim.x, so AS3 storona = -1 (Weapon.as:1060-1067), NOT Mathf.Sign(0)'s +1.
            Assert.That(upPlans[0].AngleRad, Is.EqualTo(Mathf.PI / 2f - 1f).Within(1e-4f),
                "A straight-up aim has State.X == aim.x and must use facingSign = -1.");

            var downState = new WeaponRuntimeState(def);
            downState.OwnerFaction = FactionType.Player;
            var downCtrl = new RangedWeaponController(downState);
            FireRangedOnce(downState, downCtrl, new Vector2(0f, -10f), rotUp: 50f);
            var downPlans = downCtrl.FlushShotPlans();
            downCtrl.Dispose();

            Assert.AreEqual(1, downPlans.Count);
            Assert.That(downPlans[0].AngleRad, Is.EqualTo(-Mathf.PI / 2f - 1f).Within(1e-4f),
                "A straight-down aim has State.X == aim.x and must use facingSign = -1.");
        }

        [Test]
        public void Ranged_RotUpDecay_MatchesWeaponAsThresholds()
        {
            // > 5 multiplies by 0.9; > 0.5 subtracts 0.5; <= 0.5 clamps to zero (Weapon.as:1206-1214).
            Assert.That(DecayOnceRanged(10f), Is.EqualTo(9f).Within(1e-5f));
            Assert.That(DecayOnceRanged(5f), Is.EqualTo(4.5f).Within(1e-5f),
                "5 is not > 5: the subtract branch runs.");
            Assert.That(DecayOnceRanged(5.1f), Is.EqualTo(4.59f).Within(1e-4f),
                "5.1 > 5: multiply by 0.9.");
            Assert.That(DecayOnceRanged(0.6f), Is.EqualTo(0.1f).Within(1e-5f));
            Assert.AreEqual(0f, DecayOnceRanged(0.5f), "0.5 is not > 0.5: clamps to zero.");
            Assert.AreEqual(0f, DecayOnceRanged(0.4f));

            // Multi-frame progression: five multiply ticks, then the subtract branch takes over.
            var state = new WeaponRuntimeState(MakeSpec());
            state.RotUp = 10f;
            var ctrl = new RangedWeaponController(state);
            try
            {
                for (int i = 0; i < 5; i++)
                    ctrl.Tick(Dt, Vector2.zero, Vector2.zero, Vector2.zero);
                Assert.That(state.RotUp, Is.EqualTo(10f * Mathf.Pow(0.9f, 5)).Within(1e-3f),
                    "Five frames above 5 decay multiplicatively: 10 -> 9 -> 8.1 -> 7.29 -> 6.561 -> 5.9049.");

                for (int i = 0; i < 3; i++)
                    ctrl.Tick(Dt, Vector2.zero, Vector2.zero, Vector2.zero);
                Assert.That(state.RotUp, Is.EqualTo(4.282969f).Within(1e-3f),
                    "5.9049 -> 5.31441 -> 4.782969 (*0.9) -> 4.282969 (-0.5).");
            }
            finally
            {
                ctrl.Dispose();
            }
        }

        [Test]
        public void Ranged_RapidShots_AccumulateRotUpBeforeSameFrameDecay()
        {
            // rapid 1 → one shot per frame while held; recoil 20 → lift 10 per shot.
            var def = MakeSpec(rapid: 1f, recoilFrames: 20, recoilLift: 10f);
            var state = new WeaponRuntimeState(def);
            state.OwnerFaction = FactionType.Player;
            var ctrl = new RangedWeaponController(state);
            try
            {
                ctrl.BeginAttack();

                ctrl.Tick(Dt, Vector2.zero, Vector2.zero, new Vector2(10f, 0f));
                Assert.AreEqual(1, ctrl.FlushShotPlans().Count);
                Assert.That(state.RotUp, Is.EqualTo(9f).Within(1e-4f),
                    "Shot adds 10, then the same frame's decay takes 10 * 0.9 = 9.");

                ctrl.Tick(Dt, Vector2.zero, Vector2.zero, new Vector2(10f, 0f));
                Assert.AreEqual(1, ctrl.FlushShotPlans().Count);
                ctrl.EndAttack();

                Assert.That(state.RotUp, Is.EqualTo(17.1f).Within(1e-4f),
                    "The second shot accumulates onto the decayed 9: (9 + 10) * 0.9 = 17.1.");
            }
            finally
            {
                ctrl.Dispose();
            }
        }

        [Test]
        public void Ranged_RecoilMultiplierAndFloor_MatchWeaponAs1612()
        {
            // recoilFrames 10, mult 2 -> TRet 20 (19 observed after the same-frame decrement).
            var def = MakeSpec(recoilFrames: 10, recoilLift: 5f);
            var stats = new FakeWeaponStats { RecoilMult = 2f };
            var state = new WeaponRuntimeState(def);
            state.OwnerFaction = FactionType.Player;
            var ctrl = new RangedWeaponController(state, statSource: stats);
            FireRangedOnce(state, ctrl, new Vector2(10f, 0f), rotUp: 0f);
            Assert.AreEqual(19, state.TRet,
                "AS3 Weapon.as:1612 scales the recoil window by recoilMult.");
            Assert.AreEqual(5f * 2f * 0.9f, state.RotUp, 1e-4f,
                "AS3 Weapon.as:1617 scales the angular lift by recoilMult, then the same-frame decay runs.");
            ctrl.Dispose();

            // Floor: authored 10 > 3 and round(10 * 0.1) = 1 < 3 -> 3, then decremented -> 2.
            var floorDef = MakeSpec(recoilFrames: 10, recoilLift: 5f);
            var floorStats = new FakeWeaponStats { RecoilMult = 0.1f };
            var floorState = new WeaponRuntimeState(floorDef);
            floorState.OwnerFaction = FactionType.Player;
            var floorCtrl = new RangedWeaponController(floorState, statSource: floorStats);
            FireRangedOnce(floorState, floorCtrl, new Vector2(10f, 0f), rotUp: 0f);
            Assert.AreEqual(2, floorState.TRet,
                "Authored recoil > 3 must floor the window at 3 before the same-frame decrement.");
            floorCtrl.Dispose();

            // recoilFrames == 3 is not > 3: no floor, round(3 * 0.1) = 0.
            var threeDef = MakeSpec(recoilFrames: 3, recoilLift: 1f);
            var threeState = new WeaponRuntimeState(threeDef);
            threeState.OwnerFaction = FactionType.Player;
            var threeCtrl = new RangedWeaponController(threeState, statSource: floorStats);
            FireRangedOnce(threeState, threeCtrl, new Vector2(10f, 0f), rotUp: 0f);
            Assert.AreEqual(0, threeState.TRet,
                "Authored recoil == 3 must not be floored (the guard is > 3).");
            threeCtrl.Dispose();

            // recoil 2 is not > 3: no floor, round(2 * 0.1) = 0.
            var lowDef = MakeSpec(recoilFrames: 2, recoilLift: 1f);
            var lowStats = new FakeWeaponStats { RecoilMult = 0.1f };
            var lowState = new WeaponRuntimeState(lowDef);
            lowState.OwnerFaction = FactionType.Player;
            var lowCtrl = new RangedWeaponController(lowState, statSource: lowStats);
            FireRangedOnce(lowState, lowCtrl, new Vector2(10f, 0f), rotUp: 0f);
            Assert.AreEqual(0, lowState.TRet);
            lowCtrl.Dispose();
        }

        [Test]
        public void Ranged_NonPlayerOwner_ScalesRecoilLiftByPointTwo()
        {
            var def = MakeSpec(recoilFrames: 10, recoilLift: 10f);

            var playerState = new WeaponRuntimeState(def);
            playerState.OwnerFaction = FactionType.Player;
            var playerCtrl = new RangedWeaponController(playerState);
            FireRangedOnce(playerState, playerCtrl, new Vector2(10f, 0f), rotUp: 0f);
            float playerLift = playerState.RotUp;
            playerCtrl.Dispose();

            var enemyState = new WeaponRuntimeState(def);
            enemyState.OwnerFaction = FactionType.Robot;
            var enemyCtrl = new RangedWeaponController(enemyState);
            FireRangedOnce(enemyState, enemyCtrl, new Vector2(10f, 0f), rotUp: 0f);
            float enemyLift = enemyState.RotUp;
            enemyCtrl.Dispose();

            // Both have already decayed once in the same frame the shot fired:
            // player 10 -> 9, enemy (int)(10 * 0.2) = 2 -> 1.5.
            Assert.AreEqual(9f, playerLift, 1e-4f);
            Assert.AreEqual(1.5f, enemyLift, 1e-4f,
                "Non-player owners scale recoilUp by 0.2 with AS3 int truncation (Weapon.as:570-573).");
        }

        [Test]
        public void NonPlayerOwner_RecoilLiftPointTwo_UsesAs3IntTruncation()
        {
            // (int)(4 * 0.2) = (int)0.8 = 0: a non-player firing a lift-4 weapon gets no lift at all.
            var fourDef = MakeSpec(recoilFrames: 8, recoilLift: 4f);

            var rangedState = new WeaponRuntimeState(fourDef);
            rangedState.OwnerFaction = FactionType.Robot;
            var rangedCtrl = new RangedWeaponController(rangedState);
            FireRangedOnce(rangedState, rangedCtrl, new Vector2(10f, 0f), rotUp: 0f);
            rangedCtrl.Dispose();
            Assert.AreEqual(0f, rangedState.RotUp, 1e-5f,
                "AS3 `recoilUp *= 0.2` is int-typed (Weapon.as:188, 570-573), so lift 4 truncates to 0.");

            var magicState = new WeaponRuntimeState(MakeSpec(WeaponType.Magic, recoilFrames: 8, recoilLift: 4f));
            magicState.OwnerFaction = FactionType.Robot;
            var magicCtrl = new MagicWeaponController(magicState);
            FireMagicOnce(magicState, magicCtrl, new Vector2(10f, 0f), rotUp: 0f);
            magicCtrl.Dispose();
            Assert.AreEqual(0f, magicState.RotUp, 1e-5f,
                "Magic inherits the same non-player 0.2 int truncation through super.shoot().");

            // lift 10 -> (int)(10 * 0.2) = 2; the same-frame decay takes 2 - 0.5 = 1.5.
            var tenDef = MakeSpec(recoilFrames: 20, recoilLift: 10f);
            var enemyState = new WeaponRuntimeState(tenDef);
            enemyState.OwnerFaction = FactionType.Robot;
            var enemyCtrl = new RangedWeaponController(enemyState);
            FireRangedOnce(enemyState, enemyCtrl, new Vector2(10f, 0f), rotUp: 0f);
            enemyCtrl.Dispose();
            Assert.AreEqual(1.5f, enemyState.RotUp, 1e-4f,
                "lift 10 -> (int)(10 * 0.2) = 2, then the same-frame 0.5 decay leaves 1.5.");
        }

        private static float DecayOnceRanged(float from)
        {
            var state = new WeaponRuntimeState(MakeSpec());
            state.RotUp = from;
            var ctrl = new RangedWeaponController(state);
            ctrl.Tick(Dt, Vector2.zero, Vector2.zero, Vector2.zero);
            ctrl.Dispose();
            return state.RotUp;
        }

        private static float DecayOnceMagic(float from)
        {
            var state = new WeaponRuntimeState(MakeSpec(WeaponType.Magic));
            state.RotUp = from;
            var ctrl = new MagicWeaponController(state);
            ctrl.Tick(Dt, Vector2.zero, Vector2.zero, Vector2.zero);
            ctrl.Dispose();
            return state.RotUp;
        }

        // ── MagicWeaponController recoil ─────────────────────────────────────

        [Test]
        public void Magic_RecoilLift_MovesMuzzleUpBothFacings()
        {
            var def = MakeSpec(WeaponType.Magic);
            var rightState = new WeaponRuntimeState(def);
            rightState.OwnerFaction = FactionType.Player;
            var rightCtrl = new MagicWeaponController(rightState);
            FireMagicOnce(rightState, rightCtrl, new Vector2(10f, 0f), rotUp: 50f);
            var rightPlans = rightCtrl.FlushShotPlans();
            rightCtrl.Dispose();

            Assert.AreEqual(1, rightPlans.Count);
            Assert.AreEqual(1f, rightPlans[0].AngleRad, 1e-4f,
                "Magic shots must inherit AS3 Weapon.as:1496's recoil term: facing right +rotUp/50.");

            var leftState = new WeaponRuntimeState(def);
            leftState.OwnerFaction = FactionType.Player;
            var leftCtrl = new MagicWeaponController(leftState);
            FireMagicOnce(leftState, leftCtrl, new Vector2(-10f, 0f), rotUp: 50f);
            var leftPlans = leftCtrl.FlushShotPlans();
            leftCtrl.Dispose();

            Assert.AreEqual(1, leftPlans.Count);
            Assert.That(leftPlans[0].AngleRad, Is.EqualTo(Mathf.PI - 1f).Within(1e-4f));
            Assert.Greater(Mathf.Sin(leftPlans[0].AngleRad), 0f);
        }

        [Test]
        public void Magic_RecoilLift_AimingStraightVertical_UsesMinusOneFacingSign()
        {
            var def = MakeSpec(WeaponType.Magic);

            var upState = new WeaponRuntimeState(def);
            upState.OwnerFaction = FactionType.Player;
            var upCtrl = new MagicWeaponController(upState);
            FireMagicOnce(upState, upCtrl, new Vector2(0f, 10f), rotUp: 50f);
            var upPlans = upCtrl.FlushShotPlans();
            upCtrl.Dispose();

            Assert.AreEqual(1, upPlans.Count);
            Assert.That(upPlans[0].AngleRad, Is.EqualTo(Mathf.PI / 2f - 1f).Within(1e-4f),
                "A straight-up magic shot has State.X == aim.x and must use facingSign = -1.");

            var downState = new WeaponRuntimeState(def);
            downState.OwnerFaction = FactionType.Player;
            var downCtrl = new MagicWeaponController(downState);
            FireMagicOnce(downState, downCtrl, new Vector2(0f, -10f), rotUp: 50f);
            var downPlans = downCtrl.FlushShotPlans();
            downCtrl.Dispose();

            Assert.AreEqual(1, downPlans.Count);
            Assert.That(downPlans[0].AngleRad, Is.EqualTo(-Mathf.PI / 2f - 1f).Within(1e-4f),
                "A straight-down magic shot has State.X == aim.x and must use facingSign = -1.");
        }

        [Test]
        public void Magic_RotUpDecay_MatchesWeaponAsThresholds()
        {
            Assert.That(DecayOnceMagic(10f), Is.EqualTo(9f).Within(1e-5f));
            Assert.That(DecayOnceMagic(5f), Is.EqualTo(4.5f).Within(1e-5f),
                "5 is not > 5: the subtract branch runs.");
            Assert.That(DecayOnceMagic(5.1f), Is.EqualTo(4.59f).Within(1e-4f));
            Assert.That(DecayOnceMagic(0.6f), Is.EqualTo(0.1f).Within(1e-5f));
            Assert.AreEqual(0f, DecayOnceMagic(0.5f), "0.5 is not > 0.5: clamps to zero.");
            Assert.AreEqual(0f, DecayOnceMagic(0.4f));
        }

        [Test]
        public void Magic_RapidShots_AccumulateRotUpBeforeSameFrameDecay()
        {
            // rapid 1 → one cast per frame while held; recoil 20 → lift 10 per cast.
            var def = MakeSpec(WeaponType.Magic, recoilFrames: 20, recoilLift: 10f, rapid: 1f);
            var state = new WeaponRuntimeState(def);
            state.OwnerFaction = FactionType.Player;
            var ctrl = new MagicWeaponController(state);
            try
            {
                ctrl.BeginAttack();

                ctrl.Tick(Dt, Vector2.zero, Vector2.zero, new Vector2(10f, 0f));
                Assert.AreEqual(1, ctrl.FlushShotPlans().Count);
                Assert.That(state.RotUp, Is.EqualTo(9f).Within(1e-4f));

                ctrl.Tick(Dt, Vector2.zero, Vector2.zero, new Vector2(10f, 0f));
                Assert.AreEqual(1, ctrl.FlushShotPlans().Count);
                ctrl.EndAttack();

                Assert.That(state.RotUp, Is.EqualTo(17.1f).Within(1e-4f),
                    "Each cast adds its lift before the same-frame decay: (9 + 10) * 0.9 = 17.1.");
            }
            finally
            {
                ctrl.Dispose();
            }
        }

        [Test]
        public void Magic_RecoilMultiplierAndFloor_MatchWeaponAs1612()
        {
            // recoilFrames 10, mult 2 -> TRet 20 (19 observed after same-frame decrement).
            var def = MakeSpec(WeaponType.Magic, recoilFrames: 10, recoilLift: 5f);
            var stats = new FakeWeaponStats { RecoilMult = 2f };
            var state = new WeaponRuntimeState(def);
            state.OwnerFaction = FactionType.Player;
            var ctrl = new MagicWeaponController(state, null, stats);
            FireMagicOnce(state, ctrl, new Vector2(10f, 0f), rotUp: 0f);
            Assert.AreEqual(19, state.TRet,
                "WMagic inherits recoilMult scaling from Weapon.as:1612.");
            Assert.AreEqual(5f * 2f * 0.9f, state.RotUp, 1e-4f,
                "recoilMult also scales the angular lift (Weapon.as:1617).");
            ctrl.Dispose();

            // Floor: authored recoil 10 > 3 and round(10 * 0.1) = 1 < 3 -> 3, then decremented -> 2.
            var floorDef = MakeSpec(WeaponType.Magic, recoilFrames: 10, recoilLift: 5f);
            var floorStats = new FakeWeaponStats { RecoilMult = 0.1f };
            var floorState = new WeaponRuntimeState(floorDef);
            floorState.OwnerFaction = FactionType.Player;
            var floorCtrl = new MagicWeaponController(floorState, null, floorStats);
            FireMagicOnce(floorState, floorCtrl, new Vector2(10f, 0f), rotUp: 0f);
            Assert.AreEqual(2, floorState.TRet,
                "Authored recoil > 3 must floor the window at 3 before the same-frame decrement.");
            floorCtrl.Dispose();

            // recoil 2 is not > 3: no floor, round(2 * 0.1) = 0.
            var lowDef = MakeSpec(WeaponType.Magic, recoilFrames: 2, recoilLift: 1f);
            var lowStats = new FakeWeaponStats { RecoilMult = 0.1f };
            var lowState = new WeaponRuntimeState(lowDef);
            lowState.OwnerFaction = FactionType.Player;
            var lowCtrl = new MagicWeaponController(lowState, null, lowStats);
            FireMagicOnce(lowState, lowCtrl, new Vector2(10f, 0f), rotUp: 0f);
            Assert.AreEqual(0, lowState.TRet);
            lowCtrl.Dispose();
        }

        [Test]
        public void Magic_NonPlayerOwner_ScalesRecoilLiftByPointTwo()
        {
            var def = MakeSpec(WeaponType.Magic, recoilFrames: 10, recoilLift: 10f);

            var playerState = new WeaponRuntimeState(def);
            playerState.OwnerFaction = FactionType.Player;
            var playerCtrl = new MagicWeaponController(playerState);
            FireMagicOnce(playerState, playerCtrl, new Vector2(10f, 0f), rotUp: 0f);
            float playerLift = playerState.RotUp;
            playerCtrl.Dispose();

            var enemyState = new WeaponRuntimeState(def);
            enemyState.OwnerFaction = FactionType.Robot;
            var enemyCtrl = new MagicWeaponController(enemyState);
            FireMagicOnce(enemyState, enemyCtrl, new Vector2(10f, 0f), rotUp: 0f);
            float enemyLift = enemyState.RotUp;
            enemyCtrl.Dispose();

            Assert.AreEqual(9f, playerLift, 1e-4f);
            Assert.AreEqual(1.5f, enemyLift, 1e-4f);
        }
    }
}
