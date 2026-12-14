using NUnit.Framework;
using UnityEngine;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Systems.Inventory;
using PFE.Systems.RPG;
using PFE.Systems.Weapons;
using PFE.Systems.Weapons.Controllers;

namespace PFE.Tests.EditMode.Entities.Player
{
    /// <summary>
    /// The two halves of the dev-console <c>alicorn</c> cheat that a play-test flagged, pinned where
    /// they live:
    ///
    /// <para><b>1. The built-in weapons never run dry.</b> The five armour weapons name
    /// <c>ammoType "not"</c> (a nonexistent item id — the suit feeds them, per the armour's own PipBuck
    /// page: "special weapons that don't require ammunition"). AS3's <c>Weapon.status()</c> exempts
    /// <c>"not"</c> from the empty-magazine check (<c>ammo != "recharg" &amp;&amp; ammo != "not"</c>,
    /// pinned in <see cref="PFE.Sim.Combat.Sats.SatsWeaponStatus"/>), and the port's own
    /// <c>InitReload</c> calls the type "infinite-ammo weapon — never reloads". For those two to agree,
    /// the magazine must not deplete in <c>Shoot()</c> — otherwise the weapon fires exactly one
    /// holder's worth and then refuses to fire or reload forever, which is the reported "the weapons
    /// it gives can't be loaded".</para>
    ///
    /// <para><b>2. Turning the armour on grants flight.</b> The wings the player expects are the
    /// <c>ableFly</c> half of the <c>alicorn</c> effect row
    /// (<c>&lt;sk id='ableFly' v1='1'/&gt;</c>, <c>AllData.as:5310</c>), replayed by
    /// <c>RecalculateStats</c> while the flag is on. This fixture pins the block against the SHIPPED
    /// <c>Effects/alicorn.asset</c>, so a data edit that drops the row is caught here. (The
    /// PlayerCharacterVisual half — polling <c>ableFly &gt; 0</c> into <c>showWings</c> — needs the
    /// frame loop and is covered by the PlayMode fixture of the same name.)</para>
    /// </summary>
    [TestFixture]
    public class AlicornArmorCheatTests
    {
        private const float Dt = 1f / 30f;   // one AS3 flash frame

        // ── Harness (same shape as RangedWeaponCycleTests) ────────────────────

        private sealed class Rig : System.IDisposable
        {
            public readonly WeaponDefinition Def;
            public readonly WeaponRuntimeState State;
            public readonly RangedWeaponController Ctrl;

            public Rig(WeaponDefinition def, IAmmoSource ammo = null)
            {
                Def   = def;
                State = new WeaponRuntimeState(def);
                Ctrl  = new RangedWeaponController(State, null, ammo);
            }

            public void Dispose()
            {
                Ctrl.Dispose();
                Object.DestroyImmediate(Def);
            }
        }

        /// <summary><c>a_fire</c>'s data row (<c>AllData.as:3704-3711</c>): holder 90, reload 60,
        /// rapid 2 (auto), ammo <c>"not"</c>, durability 100000 (no jamming — the count stays exact).</summary>
        private static WeaponDefinition MakeBuiltInDef(string weaponId = "a_fire")
        {
            var def = ScriptableObject.CreateInstance<WeaponDefinition>();
            def.weaponId           = weaponId;
            def.weaponType         = WeaponType.Guns;
            def.baseDamage         = 11f;
            def.rapid              = 2f;
            def.magazineSize       = 90;
            def.maxDurability      = 100000;
            def.projectilesPerShot = 1;
            def.reloadTime         = 60f;
            def.ammoType           = "not";
            return def;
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

        // ── 1. The built-in weapons never run dry ─────────────────────────────

        /// <summary>
        /// A <c>"not"</c>-ammo weapon with NO ammo source fires far past its holder's capacity and
        /// ends with the magazine exactly where it started — the suit feeds it
        /// (<c>a_fire</c> would otherwise die silent after 90 rounds, which is the "can't be loaded"
        /// report).
        /// </summary>
        [Test]
        public void BuiltInWeapon_FiresFarPastItsHolder_WithoutAnyAmmoSource()
        {
            using var rig = new Rig(MakeBuiltInDef(), ammo: null);

            rig.Ctrl.BeginAttack();
            int plans = TickFrames(rig, 600);   // ten holders' worth of held trigger
            rig.Ctrl.EndAttack();

            Assert.GreaterOrEqual(plans, 250,
                "600 held frames at rapid 2 is ~300 shots; fewer means the weapon ran dry — the suit " +
                "is supposed to feed it forever.");
            Assert.AreEqual(rig.Def.magazineSize, rig.State.CurrentAmmo,
                "A 'not'-ammo weapon's magazine must never deplete (AS3: ammo != \"not\" exempts it " +
                "from the empty-magazine status).");
            Assert.IsFalse(rig.State.NeedsReload, "An infinite-ammo weapon never owes a reload.");
        }

        /// <summary>The positive control for the fixture above: a ballistic weapon with an empty
        /// reserve still stops at its holder and asks for ammo — the "not" exemption must not leak
        /// onto ordinary guns.</summary>
        [Test]
        public void BallisticWeapon_WithAnEmptyReserve_DriesUpAsBefore()
        {
            var def = ScriptableObject.CreateInstance<WeaponDefinition>();
            def.weaponId           = "test_rifle";
            def.weaponType         = WeaponType.Guns;
            def.baseDamage         = 20f;
            def.rapid              = 2f;
            def.magazineSize       = 90;
            def.maxDurability      = 100000;
            def.projectilesPerShot = 1;
            def.reloadTime         = 60f;
            def.ammoType           = "p32";
            using var rig = new Rig(def, ammo: new EmptyAmmoSource("p32"));

            rig.Ctrl.BeginAttack();
            int plans = TickFrames(rig, 600);
            rig.Ctrl.EndAttack();

            Assert.LessOrEqual(plans, 90, "One holder and no reserve is at most 90 rounds.");
        }

        private sealed class EmptyAmmoSource : IAmmoSource
        {
            private readonly string _type;
            public EmptyAmmoSource(string type) => _type = type;
            public int GetAmmoCount(string ammoType) => 0;
            public int ConsumeAmmo(string ammoType, int amount) => 0;
        }

        // ── 2. Turning the armour on grants flight ────────────────────────────

        /// <summary>
        /// With the flag provider answering true and the SHIPPED <c>alicorn</c> effect row as the
        /// source, one <c>RecalculateStats</c> must write <c>ableFly = 1</c> — that field is the whole
        /// wings signal the visual polls — alongside the block's headline multipliers. A failure here
        /// with <c>ableFly == 0</c> is exactly "the armour is on and the wings never came".
        /// </summary>
        [Test]
        public void AlicornBlock_FromTheShippedEffectAsset_SetsAbleFly()
        {
            var alicorn = Resources.Load<EffectDefinition>("Effects/alicorn");
            Assert.NotNull(alicorn, "The shipped Effects/alicorn asset must exist (carries the " +
                                    "<sk id='ableFly' v1='1'/> row).");

            var go = new GameObject("alicorn_stats_probe");
            try
            {
                var unitStats = new UnitStats();
                var stats = go.AddComponent<CharacterStats>();
                stats.BindUnitStats(unitStats);
                stats.AlicornFormProvider = () => true;
                stats.AlicornEffectSource = () => alicorn;

                stats.RecalculateStats();

                Assert.AreEqual(1, stats.ableFly,
                    "ableFly is the wings: PlayerCharacterVisual shows them iff ableFly > 0.");
                Assert.Greater(stats.allDamMult, 4.9f, "The block's x5 damage must apply with it.");
                Assert.Greater(stats.MaxHp, 100f, "The block's x5 max hp must apply with it.");
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        /// <summary>The same probe with the flag OFF is the negative control: no provider-truth, no
        /// block — <c>ableFly</c> stays 0 and the multipliers stay at their defaults.</summary>
        [Test]
        public void WithoutTheFlag_TheBlockDoesNotApply()
        {
            var alicorn = Resources.Load<EffectDefinition>("Effects/alicorn");
            var go = new GameObject("alicorn_stats_probe");
            try
            {
                var stats = go.AddComponent<CharacterStats>();
                stats.BindUnitStats(new UnitStats());
                stats.AlicornFormProvider = () => false;
                stats.AlicornEffectSource = () => alicorn;

                stats.RecalculateStats();

                Assert.AreEqual(0, stats.ableFly);
                Assert.AreEqual(1f, stats.allDamMult);
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }
    }
}
