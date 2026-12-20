using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using PFE.Core.Rng;
using PFE.Data.Definitions;
using PFE.Systems.Combat;
using PFE.Systems.Inventory;
using PFE.Systems.Weapons;
using PFE.Systems.Weapons.Controllers;

namespace PFE.Tests.EditMode.Systems.Weapons
{
    /// <summary>
    /// The three defects behind "weapons arrive empty and unreloadable, and the armour's spell weapon
    /// needs a click per shot".
    ///
    /// <para><b>They are three separate causes, and each has its own oracle line.</b></para>
    ///
    /// <list type="number">
    /// <item><b>A suit-fed weapon could never load.</b> <c>RangedWeaponController.InitReload</c>
    /// refused <c>ammo == "not"</c>, but AS3's <c>initReload</c> never consults the ammo type
    /// (<c>Weapon.as:1899</c> guards only <c>holder &lt;= 0</c>, a full magazine and <c>recharg</c>)
    /// and <c>reloadWeapon()</c>'s else branch fills such a weapon to <c>holder</c> for free
    /// (<c>:1738-1743</c>). That branch is the ONLY way the Alicorn Armor's <c>a_fire</c>,
    /// <c>a_energ</c> and <c>a_expl</c> ever get rounds, because <c>alicornOn</c> adds them with
    /// <c>hold = 0</c> (<c>UnitPlayer.as:3974-3978</c> → <c>Invent.addWeapon</c>, <c>param3</c>
    /// defaulted to 0, <c>Invent.as:760</c>).</item>
    ///
    /// <item><b>The R key refused an empty magazine.</b> <c>StartReload</c> carried
    /// <c>&amp;&amp; !State.NeedsReload</c>, i.e. "only reload if the magazine still holds a shot" —
    /// exactly inverted against <c>Weapon.as:1899</c>, where a <b>full</b> magazine is the refusal.</item>
    ///
    /// <item><b>The alicorn tap-debounce exemption was missing from both controllers.</b>
    /// <c>Weapon.as:1299</c> and <c>WMagic.as:23</c> both read <c>!param1 &amp;&amp; !World.w.alicorn
    /// &amp;&amp; !auto &amp;&amp; t_auto &gt; 0</c>. The port dropped the middle term, so a held trigger
    /// on any non-<c>auto</c> weapon fired once per click — and the armour's own spell weapon
    /// <c>a_magic</c> is exactly that (<c>rapid='8'</c>, no <c>auto</c> attribute,
    /// <c>AllData.as:3731</c>).</item>
    ///
    /// <item><b>The fix for (1) over-corrected into "infinite ammo".</b> Making
    /// <c>InitReload</c> accept <c>"not"</c> was right, but the same round also exempted <c>"not"</c>
    /// from the <i>deplete</i> — and AS3 never does that. <c>shoot()</c>'s consume block is guarded
    /// only by <c>holder &gt; 0 &amp;&amp; hold &gt; 0</c> (<c>Weapon.as:1584</c>); the ammo type appears
    /// inside it solely on the training refund (<c>:1590</c>), and outside it on <c>status()</c>
    /// (<c>:1837</c>) and <c>avail()</c> (<c>:1875</c>), which only stop reporting a suit-fed weapon
    /// as out-of-ammo. So the magazine must burn down to <c>hold &lt; rashod</c>, at which point
    /// <c>attack()</c> reloads (<c>:1311-1314</c>) and the free refill runs. Frozen magazine = the
    /// reload never fires and the guns are simply free — the reported "they have reload but can't be
    /// depleted, just infinite ammo".</item>
    /// </list>
    ///
    /// <para><b>Every test below is paired with its own control.</b> The debounce cases run the same
    /// frames twice, once with <see cref="IWeaponStatSource.AlicornForm"/> false and once true, so the
    /// difference is attributable to the flag and not to the firing cadence. The reload cases assert
    /// the <i>round count that comes out</i> rather than that a method was called, because the defect
    /// was a silent no-op either way.</para>
    ///
    /// <para><b>Built on <see cref="WeaponSpec"/>, not on <c>WeaponDefinition</c>.</b> Both controllers
    /// read the definition only through <see cref="IWeaponStats"/> (<c>_def = state.Def</c>), so the
    /// fixture needs no <c>ScriptableObject</c> — which means it runs offline instead of joining the
    /// <c>SecurityException</c> family the wall has to skip.</para>
    /// </summary>
    [TestFixture]
    public class AlicornWeaponFireTests
    {
        private const float Dt = 1f / 30f;   // one AS3 flash frame

        // ── Harness ───────────────────────────────────────────────────────────

        private sealed class Rig : System.IDisposable
        {
            public readonly WeaponSpec Def;
            public readonly WeaponRuntimeState State;
            public readonly RangedWeaponController Ctrl;

            public Rig(WeaponSpec def, IAmmoSource ammo = null, IWeaponStatSource stats = null)
            {
                Def   = def;
                State = new WeaponRuntimeState(def);
                Ctrl  = new RangedWeaponController(State, null, ammo, new FixedRng(0f), stats);
            }

            public void Dispose() => Ctrl.Dispose();
        }

        private sealed class FixedRng : IRngService
        {
            private readonly float _value;
            public FixedRng(float value) => _value = value;
            public uint  NextUInt() => 0u;
            public float NextFloat() => _value;
            public int   NextInt(int maxExclusive) => 0;
            public int   Range(int minInclusive, int maxExclusive) => minInclusive;
            public float Range(float min, float max) => min;
            public bool  Chance(float probability) => _value < probability;
            public void  Shuffle<T>(IList<T> list) { }
            public IRngService GetStream(RngStream stream, int? salt = null) => this;
        }

        /// <summary>
        /// <see cref="IWeaponStatSource"/> at the AS3 <c>Pers</c> declaration defaults, with the one
        /// member these fixtures move: <see cref="AlicornForm"/>. Everything else is the identity, so
        /// the only thing a test can be measuring is the debounce exemption.
        /// </summary>
        private sealed class Stats : IWeaponStatSource
        {
            public bool AlicornForm { get; set; }

            public float ReloadMult => 1f;
            public float RecoilMult => 1f;
            public float JammedMult => 1f;
            public float Recyc => 0f;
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
            public float PrecMultCont => 1f;
            public float WeaponSkillMultiplier(int skillCode) => 1f;
            public int   OwnerWeaponSkillLevel(int skillCode) => HitAvoidance.UnknownOwnerSkillLevel;

            // Owner damage multipliers (`Weapon.as:979-983`, `WMagic.as:97`) and the crit channel
            // (`Weapon.as:1696-1698`), all at the AS3 Pers/UnitPlayer declaration defaults. These
            // fixtures count SHOTS, so the numbers only have to be inert: 1 leaves the damage
            // untouched and a 0 crit chance keeps the crit roll out of the RNG stream, which is
            // what makes the shot counts independent of how much damage a bolt carries.
            public float AllDamMult    => 1f;
            public float GunsDamMult   => 1f;
            public float SpellsDamMult => 1f;
            public float CritCh        => 0f;
            public float CritDamMult   => 2f;
            public float DamPony       => 1f;
            public float DamZombie     => 1f;
            public float DamRobot      => 1f;
            public float DamInsect     => 1f;
            public float DamMonster    => 1f;
            public float DamAlicorn    => 1f;

            /// <summary>
            /// No perk family: every lookup misses and returns the caller's fallback. These fixtures
            /// count shots, and a family would only change what a shot carries, never how many.
            /// </summary>
            public float WeaponPerkStat(string family, string stat, float fallback) => fallback;
        }

        /// <summary>One ammo bucket, so a test can say exactly how many rounds the bag holds.</summary>
        private sealed class Bag : IAmmoSource
        {
            private readonly string _type;
            public int Rounds;

            public Bag(string type, int rounds)
            {
                _type  = type;
                Rounds = rounds;
            }

            public int GetAmmoCount(string ammoType) => ammoType == _type ? Rounds : 0;

            public int ConsumeAmmo(string ammoType, int amount)
            {
                if (ammoType != _type) return 0;
                int taken  = Mathf.Min(amount, Rounds);
                Rounds    -= taken;
                return taken;
            }
        }

        private static WeaponSpec MakeDef(
            string weaponId = "test_rifle", int magazineSize = 30, float rapid = 10f,
            string ammoType = null, float reloadTime = 0f, int projectilesPerShot = 1,
            int maxDurability = 100)
        {
            return new WeaponSpec
            {
                weaponId           = weaponId,
                weaponType         = WeaponType.Guns,
                baseDamage         = 20f,
                rapid              = rapid,
                magazineSize       = magazineSize,
                maxDurability      = maxDurability,
                projectilesPerShot = projectilesPerShot,
                burstCount         = 0,
                reloadTime         = reloadTime,
                deviation          = 0f,
                ammoType           = ammoType,
                rechargeFrames     = 0,
                // lvl 0 against any tier is a gap of at most 0, so checkAvail never refuses and the
                // fixtures measure the reload/trigger rules rather than the skill gate.
                weaponLevel        = 0,
                skillLevel         = 0,
            };
        }

        private static int TickFrames(Rig rig, int frames)
        {
            Vector2 hold = Vector2.zero;
            int plans = 0;
            for (int i = 0; i < frames; i++)
            {
                rig.Ctrl.Tick(Dt, hold, hold, hold);
                plans += rig.Ctrl.FlushShotPlans().Count;
            }
            return plans;
        }

        /// <summary>Hold the trigger for <paramref name="frames"/> frames and count the shots.</summary>
        private static int HoldFrames(Rig rig, int frames)
        {
            rig.Ctrl.BeginAttack();
            int plans = TickFrames(rig, frames);
            rig.Ctrl.EndAttack();
            return plans;
        }

        // ── 1. A suit-fed weapon loads ─────────────────────────────────────────

        [Test]
        public void SuitFedWeapon_BornEmpty_StartsAReloadOnTheFirstTriggerPull()
        {
            // a_fire's row: <ammo holder='90' reload='60'/> <a>not</a> (AllData.as:3704-3711).
            using var rig = new Rig(MakeDef(magazineSize: 90, rapid: 2f, ammoType: "not", reloadTime: 60f));
            rig.State.CurrentAmmo = 0;   // what `alicornOn`'s addWeapon(id) leaves behind

            int plans = HoldFrames(rig, 1);

            Assert.AreEqual(0, plans, "An empty magazine cannot fire — AS3 refuses before weaponAttack().");
            Assert.IsTrue(rig.State.IsReloading,
                "It must start the reload instead (Weapon.as:1311-1313). Refusing `not` here left the " +
                "armour's three ranged weapons permanently empty: they can neither fire nor load.");
            // round(60 * 1) armed by initReload, less the same frame's countdown: TickOneFlashFrame
            // runs RunAttack (which arms it) before RunActions (which ticks it).
            Assert.AreEqual(59, rig.State.TReload, "t_reload armed at 60 and decremented once.");
        }

        [Test]
        public void SuitFedWeapon_Reload_FillsToTheHolderForFree_WithoutTouchingTheBag()
        {
            // The oracle's else branch: `reloadWeapon` skips the inventory for `ammo == "not"` and
            // assigns `this.hold = this.holder` (Weapon.as:1738-1743). A bag that holds zero rounds of
            // "not" must not matter — and must not be consulted, because "not" is not an item row.
            var bag = new Bag("not", rounds: 0);
            using var rig = new Rig(MakeDef(magazineSize: 90, ammoType: "not", reloadTime: 0f), ammo: bag);
            rig.State.CurrentAmmo = 0;

            rig.Ctrl.StartReload();

            Assert.AreEqual(90, rig.State.CurrentAmmo,
                "A suit-fed weapon fills to its holder with no inventory behind it.");
            Assert.AreEqual(0, bag.Rounds, "…and draws nothing from the bag, which has nothing to give.");
        }

        [Test]
        public void SuitFedWeapon_EachShotBurnsOneRound()
        {
            // a_fire: holder 90, rapid 2 → IsAuto, so a held trigger streams one round per 2 frames.
            // The control for the "frozen magazine" defect: the count that comes OUT must equal the
            // count that went IN, or the gun is not really firing a magazine at all.
            using var rig = new Rig(MakeDef(magazineSize: 90, rapid: 2f, ammoType: "not", reloadTime: 60f));

            int plans = HoldFrames(rig, 7);

            Assert.GreaterOrEqual(plans, 2, "The fixture needs several shots to say anything about depletion.");
            Assert.AreEqual(90 - plans * rig.Def.ammoPerShot, rig.State.CurrentAmmo,
                "Every shot costs its ammoPerShot (Weapon.as:1584-1595 has no ammo-type exemption).");
        }

        [Test]
        public void SuitFedWeapon_WhenTheMagazineEmpties_ReloadsForFreeAndKeepsFiring()
        {
            // The whole shape of a suit-fed weapon: `holder` rounds, then a real reload that costs
            // nothing. The bag is seeded with rounds of its own so that "filled for free" and "filled
            // from the bag" are distinguishable — a reload that consulted the source would drain it.
            //
            // reloadTime is 30, not 10: the reload completes when `t_reload == round(10 * reloadMult)`
            // (`Weapon.as:1272`), so a row authored at 10 decrements past its own completion value and
            // never fills — true in the oracle as well, which is why every real row is 30/60/90.
            //
            // maxDurability is huge on purpose. `Breaking()` is 0 at or above half durability
            // (`WeaponWearMath.Breaking`), and the jam roll below it is `rnd < breaking/20` with the
            // fixture's rng pinned at 0 — so a normally-wearing gun jams on its second shot, calls
            // InitReload and stops shooting. That would make this test measure the jam path instead of
            // the magazine cycle.
            var bag = new Bag("not", rounds: 999);
            using var rig = new Rig(MakeDef(magazineSize: 3, rapid: 2f, ammoType: "not", reloadTime: 30f,
                                            maxDurability: 1_000_000),
                                    ammo: bag);

            rig.Ctrl.BeginAttack();
            int plans = 0;
            int minAmmo = rig.State.CurrentAmmo;
            bool sawReload = false;
            for (int i = 0; i < 200; i++)
            {
                rig.Ctrl.Tick(Dt, Vector2.zero, Vector2.zero, Vector2.zero);
                plans += rig.Ctrl.FlushShotPlans().Count;
                sawReload |= rig.State.IsReloading;
                minAmmo = Mathf.Min(minAmmo, rig.State.CurrentAmmo);
            }
            rig.Ctrl.EndAttack();

            Assert.AreEqual(0, minAmmo,
                "The magazine must actually run dry — an exempt one sits at the holder forever.");
            Assert.Greater(plans, 3,
                "More shots than the holder means it was refilled after running dry.");
            Assert.IsTrue(sawReload,
                "It must go through the reload cycle (Weapon.as:1311-1314), which is the visible " +
                "behaviour the armour's guns lost.");
            Assert.AreEqual(999, bag.Rounds,
                "The refill is `hold = holder` (Weapon.as:1738-1743), not a withdrawal from the bag.");
        }

        // ── 2. The reload key works on an empty magazine ───────────────────────

        [Test]
        public void ReloadKey_OnAnEmptyMagazine_StartsTheReloadAndFillsFromTheBag()
        {
            var bag = new Bag("556", rounds: 30);
            using var rig = new Rig(MakeDef(magazineSize: 10, ammoType: "556", reloadTime: 60f), ammo: bag);
            rig.State.CurrentAmmo = 0;

            Assert.IsTrue(rig.State.NeedsReload, "The state under test: a magazine with no shot left.");

            rig.Ctrl.StartReload();

            Assert.AreEqual(60, rig.State.TReload,
                "AS3's initReload refuses only a FULL magazine (Weapon.as:1899). Refusing an empty one " +
                "is the reported \"unreloadable\" — the gun you most need to load was the one it skipped.");

            TickFrames(rig, 60);

            Assert.AreEqual(10, rig.State.CurrentAmmo, "The reload completes and the bag pays for it.");
            Assert.AreEqual(20, bag.Rounds, "Exactly the ten missing rounds were drawn.");
        }

        [Test]
        public void ReloadKey_OnAFullMagazine_IsStillARefusal()
        {
            // The control for the test above: removing the inverted guard must not remove the real
            // one. AS3 refuses a full magazine (Weapon.as:1899: `hold == holder`).
            var bag = new Bag("556", rounds: 30);
            using var rig = new Rig(MakeDef(magazineSize: 10, ammoType: "556", reloadTime: 60f), ammo: bag);
            rig.State.CurrentAmmo = 10;

            rig.Ctrl.StartReload();

            Assert.AreEqual(0, rig.State.TReload, "A full magazine never starts a reload.");
            Assert.AreEqual(30, bag.Rounds, "…and never charges the bag.");
        }

        // ── 3. The armour drops the tap debounce (ranged) ──────────────────────

        [Test]
        public void HeldTrigger_OnANonAutoWeapon_TapsWithoutTheArmour_AndStreamsWithIt()
        {
            // rapid 10 > 6 with autoMode absent, so IsAuto is false: the trigger is a tap unless the
            // armour exempts it. 40 frames is four rapid periods, so the difference is unambiguous.
            Assert.AreEqual(1, ShotsWhileHeld(alicorn: false),
                "Without the armour the debounce stands: one click, one shot (Weapon.as:1299).");
            Assert.GreaterOrEqual(ShotsWhileHeld(alicorn: true), 2,
                "With `World.w.alicorn` set the debounce is skipped, so a held trigger streams.");
        }

        private static int ShotsWhileHeld(bool alicorn)
        {
            var stats = new Stats { AlicornForm = alicorn };
            using var rig = new Rig(MakeDef(magazineSize: 30, rapid: 10f, ammoType: "556"),
                                    ammo: new Bag("556", 100), stats: stats);
            Assert.IsFalse(rig.Def.IsAuto, "The fixture only means something for a non-auto weapon.");
            return HoldFrames(rig, 40);
        }

        // ── 4. The armour's spell weapon (a_magic) ─────────────────────────────

        [Test]
        public void AlicornSpellWeapon_TapsWithoutTheArmour_AndStreamsWithIt()
        {
            // a_magic: tip 5, rapid 8, no `auto` attribute (AllData.as:3731) — the exact weapon the
            // report is about. rapid 8 > 6, so IsAuto is false and the debounce applies.
            Assert.AreEqual(1, MagicShotsWhileHeld(alicorn: false),
                "WMagic keeps the 3-frame tap lockout while the armour is off (WMagic.as:23).");
            Assert.GreaterOrEqual(MagicShotsWhileHeld(alicorn: true), 2,
                "`!World.w.alicorn` is the term that makes the armour's spell weapon automatic — " +
                "without it a held trigger needed one click per bolt.");
        }

        private static int MagicShotsWhileHeld(bool alicorn)
        {
            var def = new WeaponSpec
            {
                weaponId           = "a_magic",
                weaponType         = WeaponType.Magic,
                rapid              = 8f,
                prepFrames         = 0,
                burstCount         = 0,
                projectilesPerShot = 1,
                deviation          = 0f,
                magicPoolCost      = 0f,   // the mana gate is not what this test measures
                manaHealthCost     = 0f,
                maxDurability      = 100,
                weaponLevel        = 0,
                skillLevel         = 6,
            };

            var state = new WeaponRuntimeState(def);
            var stats = new Stats { AlicornForm = alicorn };
            var ctrl  = new MagicWeaponController(state, manaSource: null, statSource: stats);
            try
            {
                Assert.IsFalse(def.IsAuto,
                    "The fixture only means something for a non-auto weapon; a_magic has no `auto`.");

                ctrl.BeginAttack();
                int plans = 0;
                for (int i = 0; i < 40; i++)
                {
                    ctrl.Tick(Dt, Vector2.zero, Vector2.zero, new Vector2(1f, 0f));
                    plans += ctrl.FlushShotPlans().Count;
                }
                ctrl.EndAttack();
                return plans;
            }
            finally
            {
                ctrl.Dispose();
            }
        }

        // ── The muzzle deviation (Weapon.as:1460) ────────────────────────────────
        //
        // WMagic reaches the shot through `super.shoot()`, so it inherits the base method's random
        // deviation draw. The controller used to emit straight down `State.Rot` with only the pellet
        // fan, which made `a_magic`'s `deviation='10'` inert — the port was MORE accurate than the
        // oracle, never less.

        /// <summary>
        /// Fires one shot from an <c>a_magic</c> shaped spec and returns
        /// <c>angleRad - State.Rot</c> — the deviation alone, with the aim angle factored out so the
        /// assertion measures the term under test rather than the controller's rotation math.
        /// </summary>
        private static float FireOneMagicShotAndMeasureDeviation(
            float deviation, float random01, out int shotCount)
        {
            var def = new WeaponSpec
            {
                weaponId           = "a_magic",
                weaponType         = WeaponType.Magic,
                rapid              = 8f,
                prepFrames         = 0,
                burstCount         = 0,
                projectilesPerShot = 1,
                deviation          = deviation,
                magicPoolCost      = 0f,
                manaHealthCost     = 0f,
                maxDurability      = 100,
                weaponLevel        = 0,
                skillLevel         = 6,
            };

            var state = new WeaponRuntimeState(def);
            var stats = new Stats { AlicornForm = true };
            var ctrl  = new MagicWeaponController(
                state, manaSource: null, statSource: stats, rng: new FixedRng(random01));
            try
            {
                ctrl.BeginAttack();
                ShotPlan first = default;
                shotCount = 0;
                for (int i = 0; i < 40 && shotCount == 0; i++)
                {
                    ctrl.Tick(Dt, Vector2.zero, Vector2.zero, new Vector2(1f, 0f));
                    foreach (ShotPlan plan in ctrl.FlushShotPlans())
                    {
                        if (shotCount == 0) first = plan;
                        shotCount++;
                    }
                }
                ctrl.EndAttack();

                Assert.Greater(shotCount, 0, "control: the rig must actually fire, or nothing is measured.");
                return first.AngleRad - state.Rot;
            }
            finally
            {
                ctrl.Dispose();
            }
        }

        [Test]
        public void MagicShot_CarriesTheMuzzleDeviation_RatherThanFiringDeadStraight()
        {
            // `a_magic`'s own numbers: deviation 10, magic 0 -> `_loc1_` 1. The draw is pinned to 1.0,
            // the top of the range, so the expected offset is the whole half-cone:
            //     (1 - 0.5) * (10 * 1 / 1 / (1 + 0.01) + 0) * 3.1415/180
            // `breaking` is 0 (tip 5 never wears, Weapon.as:1596) and `skillConf` is 1
            // (WMagic.as:27), which is why neither appears as a variable here.
            float deviation = FireOneMagicShotAndMeasureDeviation(10f, 1f, out int shots);

            float expected = 0.5f * (10f / 1.01f) * WeaponSpreadMath.OraclePi / 180f;
            Assert.AreEqual(1, shots, "control: exactly one shot.");
            Assert.AreEqual(expected, deviation, 1e-4f,
                "a spell's muzzle angle must carry the Weapon.as:1460 draw. Firing exactly down " +
                "State.Rot makes a_magic's deviation='10' inert and the port more accurate than the oracle.");
        }

        [Test]
        public void MagicShot_AtTheDrawMidpoint_AddsNoDeviation()
        {
            // Control for the test above: the SAME weapon and the same fixed rig, but the draw lands on
            // 0.5, the centre of (rand - 0.5). If the offset were a constant rather than the draw,
            // this would still show one.
            float deviation = FireOneMagicShotAndMeasureDeviation(10f, 0.5f, out int shots);

            Assert.AreEqual(1, shots, "control: exactly one shot.");
            Assert.AreEqual(0f, deviation, 1e-5f,
                "at random01 = 0.5 the (rand - 0.5) factor is 0, so the shot is dead straight — " +
                "this is what proves the offset above comes from the draw and not from a constant.");
        }

        [Test]
        public void MagicShot_WithNoAuthoredDeviation_AddsNoDeviation()
        {
            // Second control: a weapon that authors deviation='0' (every spell but a_magic) must not
            // acquire jitter from the draw. Together with the two above this pins the whole formula:
            // the draw matters, the midpoint cancels it, and the weapon's own value scales it.
            float deviation = FireOneMagicShotAndMeasureDeviation(0f, 1f, out int shots);

            Assert.AreEqual(1, shots, "control: exactly one shot.");
            Assert.AreEqual(0f, deviation, 1e-5f,
                "deviation 0 leaves the term at 0 whatever the draw — `mazil` is 0 on this rig.");
        }
    }
}
