using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using PFE.Data.Definitions;
// WeaponSpec lives in PFE.Systems.Combat (IWeaponStats.cs); DamageContext lives in
// PFE.Systems.Weapons. Both are imported because the owner-channel group builds a spec while the
// dop group builds a definition.
using PFE.Systems.Combat;
using PFE.Systems.Weapons;

namespace PFE.Tests.EditMode.Systems.Weapons
{
    /// <summary>
    /// Pins that <see cref="DamageContext.FromWeapon"/> carries the weapon's own <c>&lt;dop&gt;</c>
    /// node onto the shot.
    ///
    /// <para><b>Why this fixture exists.</b> The factory read every other fire-time term off the
    /// <see cref="WeaponDefinition"/> and passed three of them as literals —
    /// <c>dopEffect: null, dopDamage: 0f, dopChance: 1f</c>. Nothing else in the port ever populated
    /// <c>DopEffect</c>, so <c>OnHitEffectProducers.ApplyWeaponDop</c> hit its
    /// <c>if (string.IsNullOrEmpty(dopEffect)) return;</c> guard on every hit and no weapon's
    /// status effect ever fired: <c>igni</c> (flamer), <c>ice</c>, <c>blind</c>, <c>acid</c>,
    /// <c>pink</c>. The player's report was "used flamer on dummy — no particles", and it was
    /// indistinguishable from "the flamer simply does not set anything on fire", because a missing
    /// status effect is not a crash and not a warning.</para>
    ///
    /// <para><b>AS3 authority.</b> <c>Weapon.as:693-697</c> — <c>this.dopEffect = param1.@effect;
    /// this.dopDamage = param1.@damage;</c> read straight off the weapon's own node. The importer's
    /// half (<c>WeaponDataImporter.cs:451-453</c>) was already correct and is pinned by
    /// <c>WeaponXmlAttrsTests</c>; this fixture pins the half that was not — the definition reaching
    /// the shot.</para>
    ///
    /// <para><b>Unity-only.</b> <see cref="WeaponDefinition"/> is a <c>ScriptableObject</c>, so every
    /// test that builds one needs the editor: offline they fail with the lesson-#43 ECall
    /// <c>SecurityException</c>, exactly like <c>MeleeOwnerStatTests</c>. They are a known, benign
    /// addition to the offline wall's <c>failed</c> count.</para>
    ///
    /// <para><b>The owner-channel group is the exception, and it is the part that matters.</b> Those
    /// tests build a <see cref="WeaponSpec"/> — a plain <c>IWeaponStats</c> — so they run offline and
    /// are the only half of this fixture the wall can actually judge. Keep them free of
    /// <c>ScriptableObject</c> and <c>AssetDatabase</c>.</para>
    ///
    /// <para>Each unit test is paired: a positive case that sets the three fields, and a control whose
    /// definition carries no <c>&lt;dop&gt;</c> at all, so a factory that hardcoded <i>any</i>
    /// constant would fail one of the two.</para>
    /// </summary>
    [TestFixture]
    public class DamageContextFromWeaponTests
    {
        private const string WeaponsPath = "Assets/_PFE/Data/Resources/Weapons";
        private const string AmmoPath = "Assets/_PFE/Data/Resources/Ammo";

        private readonly List<Object> _spawned = new List<Object>();

        [TearDown]
        public void TearDown()
        {
            foreach (var o in _spawned) Object.DestroyImmediate(o);
            _spawned.Clear();
        }

        private WeaponDefinition MakeDef(string effect, float damage, float chance)
        {
            var def = ScriptableObject.CreateInstance<WeaponDefinition>();
            def.weaponId   = "test_dop";
            def.dopEffect  = effect;
            def.dopDamage  = damage;
            def.dopChance  = chance;
            _spawned.Add(def);
            return def;
        }

        // ── The regression guard ─────────────────────────────────────────────────

        [Test]
        public void FromWeapon_CarriesTheWeaponsDopOntoTheShot()
        {
            // The flamer's own numbers (AllData.as:3147: `<dop effect='igni' damage='4' ch='0.2'/>`),
            // so all three literals the factory used to pass are wrong in a *distinguishable* way:
            // null vs "igni", 0 vs 4, 1 vs 0.2. A single hardcoded constant cannot satisfy this.
            var def = MakeDef("igni", 4f, 0.2f);

            DamageContext ctx = DamageContext.FromWeapon(def);

            Assert.AreEqual("igni", ctx.DopEffect,
                "the weapon's own <dop effect> must reach the shot (Weapon.as:693-697). An empty " +
                "effect makes OnHitEffectProducers.ApplyWeaponDop early-return, so no weapon in the " +
                "game ever applies a status effect.");
            Assert.AreEqual(4f, ctx.DopDamage, 0.0001f,
                "<dop damage> is the payload amount; 0 means the effect applies for nothing.");
            Assert.AreEqual(0.2f, ctx.DopChance, 0.0001f,
                "<dop ch> is the application chance; a hardcoded 1 would make every hit proc.");
        }

        [Test]
        public void FromWeapon_WithNoDopNode_CarriesAnEmptyEffect_SoTheProducerSkipsIt()
        {
            // Control. A weapon with no `<dop>` node must NOT acquire one — this is the half that
            // keeps a "carry the fields" fix from turning into "always apply something".
            var def = MakeDef(null, 0f, 1f);

            DamageContext ctx = DamageContext.FromWeapon(def);

            Assert.IsNull(ctx.DopEffect,
                "a weapon with no <dop> node must carry no effect, so ApplyWeaponDop skips it.");
            Assert.AreEqual(0f, ctx.DopDamage, 0.0001f, "no node, no payload.");
        }

        [Test]
        public void FromWeapon_CarriesASubCertainChance_SoTheProcIsActuallyRolled()
        {
            // Pairs the guard above: the flamer's 0.2 is what makes `dopChance < 1f && !chancePassed`
            // reachable. A factory that clamped or defaulted the chance to 1 would make every flamer
            // hit ignite, which looks like a working feature and is the wrong one.
            var def = MakeDef("igni", 4f, 0.2f);

            DamageContext ctx = DamageContext.FromWeapon(def);

            Assert.Less(ctx.DopChance, 1f,
                "0.2 must survive as a rolled chance, not be normalised to certainty.");
            Assert.Greater(ctx.DopChance, 0f,
                "…and it must not be zeroed either, which would make the proc unreachable.");
        }

        [Test]
        public void FromWeapon_LeavesTheChanceAtItsDefinitionDefault_WhenTheAttributeIsAbsent()
        {
            // WeaponDefinition.dopChance defaults to 1f (an absent `ch` attribute is CERTAIN, not 0 —
            // see the field's own doc). The old hardcoded 1f happened to match this case, which is
            // exactly why the defect hid: the *only* case anyone would notice was the one the
            // literal got right.
            var def = ScriptableObject.CreateInstance<WeaponDefinition>();
            def.weaponId = "test_no_ch";
            def.dopEffect = "stun";
            _spawned.Add(def);

            DamageContext ctx = DamageContext.FromWeapon(def);

            Assert.AreEqual(1f, ctx.DopChance, 0.0001f,
                "an absent <dop ch> is certain (Unit.as:3771: `dopCh >= 1 || Math.random() < dopCh`).");
            Assert.AreEqual("stun", ctx.DopEffect,
                "control: the effect still rides even though the chance was left at its default.");
        }

        // ── The owner-channel group: what a shot is worth ────────────────────────
        //
        // Every test below builds a WeaponSpec rather than a WeaponDefinition, so all of them run
        // offline. They exist because a magic weapon dealt its row's damage no matter what the owner
        // had: the reported symptom was "alicorn cheat on, 20 levels in magic — still 38".
        //
        // The numbers are a_magic's own row (baseDamage 38, weaponLevel 0, skillLevel 6,
        // critChance 0.1, critMultiplier 2), so a reader can check any expected value against the
        // asset without translating.

        /// <summary>
        /// a_magic's row, as a pure spec. <c>weaponLevel 0</c> and <c>skillLevel 6</c> are load
        /// bearing: a tier-0 weapon can never be under-skilled, and 6 is the magic code.
        /// </summary>
        private static WeaponSpec MakeMagic(float baseDamage = 38f, int weaponLevel = 0)
        {
            return new WeaponSpec
            {
                weaponId     = "test_a_magic",
                weaponType   = WeaponType.Magic,
                baseDamage   = baseDamage,
                rapid        = 8f,
                weaponLevel  = weaponLevel,
                skillLevel   = 6,
                critChance   = 0.1f,
                critMultiplier = 2f,
                damageType   = DamageType.Astral,
            };
        }

        /// <summary>Same numbers, but the base ranged class — the control for every magic branch.</summary>
        private static WeaponSpec MakeGun(float baseDamage = 38f, int weaponLevel = 0)
        {
            return new WeaponSpec
            {
                weaponId     = "test_gun",
                weaponType   = WeaponType.Guns,
                baseDamage   = baseDamage,
                rapid        = 8f,
                weaponLevel  = weaponLevel,
                skillLevel   = 2,
                critChance   = 0.1f,
                critMultiplier = 2f,
                damageType   = DamageType.PhysicalBullet,
            };
        }

        [Test]
        public void FromWeapon_ScalesAMagicShotsDamageByTheWeaponSkillMultiplier()
        {
            // THE reported defect. `WMagic.resultDamage` takes `_loc1_` as a plain factor
            // (WMagic.as:100-103), and `_loc1_` is `Pers.weaponSkills[6]` = 1 + 0.05*points, so 20
            // points of magic skill is x2.0 — 38 becomes 76.
            //
            // Both halves are asserted: a factory that hardcoded 1 fails the first, and one that
            // applied some other factor fails the second. The old code passed every default, so the
            // context carried 38 in both cases, which is exactly what the player saw.
            DamageContext unskilled = DamageContext.FromWeapon(MakeMagic(), weaponSkillMultiplier: 1f);
            DamageContext capped    = DamageContext.FromWeapon(MakeMagic(), weaponSkillMultiplier: 2f);

            Assert.AreEqual(38f, unskilled.BaseDamage, 0.001f,
                "control: no points in magic leaves the row's own 38.");
            Assert.AreEqual(76f, capped.BaseDamage, 0.001f,
                "20 points of magic skill (x2.0) must double the bolt. A shot that ignores it is the " +
                "reported 'gave myself 20 levels in magic skill — still 38'.");
        }

        [Test]
        public void FromWeapon_AppliesTheOwnerDamageMultipliersToAMagicShot()
        {
            // `WMagic.setPers` builds damMult as `Pers.allDamMult` (Weapon.as:979) times
            // `Pers.spellsDamMult` (WMagic.as:97). The Alicorn Armor's own effect row raises
            // allDamMult to 5, and the spell-damage perks raise spellsDamMult — neither reached a
            // bullet before, so the armour's headline x5 was invisible on its own weapon.
            //
            // 38 x 5 x 2 = 380 is the number the Pip-Boy prints for a_magic at magic 20 with the
            // armour on, which is the value this must agree with.
            DamageContext bare   = DamageContext.FromWeapon(MakeMagic());
            DamageContext scaled = DamageContext.FromWeapon(
                MakeMagic(), ownerDamageMultiplier: 5f * 2f);

            Assert.AreEqual(38f, bare.BaseDamage, 0.001f,
                "control: an owner with no multipliers leaves the row's 38.");
            Assert.AreEqual(380f, scaled.BaseDamage, 0.001f,
                "allDamMult x spellsDamMult must multiply the bolt (Weapon.as:979, WMagic.as:97). " +
                "Both terms are folded into the one argument, so this also pins that the caller " +
                "multiplies rather than picks one.");
        }

        [Test]
        public void FromWeapon_MagicIgnoresSkillPlusDamage_WhileRangedAppliesIt()
        {
            // WMagic overrides resultDamage as `(p1 + damAdd) * damMult * p2` (WMagic.as:100-103) —
            // no `skillPlusDam`. The base Weapon's version multiplies by
            // `1 - gap*0.1` for a weapon whose `lvl` exceeds the owner's tier (:1629, :984-992).
            //
            // Same inputs, both classes: weapon lvl 0, owner tier 5, gap -5. The gun gets x1.5 and
            // the spell stays at x1.0. Asserting both is what makes this a test of the TYPE branch
            // rather than of a constant — a factory that applied skillPlusDamage to everything
            // passes the gun half and fails the spell half, and vice versa.
            const int ownerTier5 = 5;

            DamageContext gun   = DamageContext.FromWeapon(
                MakeGun(),  ownerWeaponSkillLevel: ownerTier5);
            DamageContext spell = DamageContext.FromWeapon(
                MakeMagic(), ownerWeaponSkillLevel: ownerTier5);

            Assert.AreEqual(57f, gun.BaseDamage, 0.001f,
                "control: a ranged shot 5 tiers over-qualified gets x1.5 (Weapon.as:1629).");
            Assert.AreEqual(38f, spell.BaseDamage, 0.001f,
                "a magic shot must NOT get skillPlusDamage — WMagic.resultDamage omits the term " +
                "(WMagic.as:100-103). Applying it printed 570 where the oracle deals 380.");
        }

        [Test]
        public void FromWeapon_AMagicShotNeverAcquiresTheUnderSkillMissChance()
        {
            // `b.miss = 1 - skillConf` (Weapon.as:1523), and skillConf is set in ONE place —
            // `checkAvail()`. WMagic overrides attack() and hard-codes `skillConf = 1` before it
            // looks at anything (WMagic.as:27), so a spell either fires or is refused; it never
            // fires and then misses.
            //
            // This is a guard, not a nicety: the magic controller now passes the owner's real tier
            // (it needs it for the refuse gate), so a factory that always computed MissChance would
            // give a gap-2 spell a 40% miss the oracle never applies. Gap 2 is chosen because it is
            // the largest gap that still fires, i.e. the worst case a player can actually reach.
            DamageContext gun   = DamageContext.FromWeapon(MakeGun(weaponLevel: 2),   ownerWeaponSkillLevel: 0);
            DamageContext spell = DamageContext.FromWeapon(MakeMagic(weaponLevel: 2), ownerWeaponSkillLevel: 0);

            Assert.AreEqual(0.4f, gun.MissChance, 0.0001f,
                "control: a gap-2 ranged shot misses 40% of the time (Weapon.as:1377-1381).");
            Assert.AreEqual(0f, spell.MissChance, 0.0001f,
                "a magic shot's miss chance is always 0 (WMagic.as:27 sets skillConf = 1). A non-zero " +
                "value here means the bolt is being judged by the ranged under-skill rule.");
        }

        [Test]
        public void FromWeapon_MagicPrecisionDropsTheHalvedSkillTerm_WhileRangedKeepsIt()
        {
            // `resultPrec` differs by class too: the base is
            // `precision * precMult * (1 + (_loc1_-1)*0.5) * p1` (:1634) and WMagic's is
            // `precision * precMult * p1` (WMagic.as:105-108). At x2.0 skill that is x1.5 versus x1.
            DamageContext gun   = DamageContext.FromWeapon(MakeGun(),   weaponSkillMultiplier: 2f);
            DamageContext spell = DamageContext.FromWeapon(MakeMagic(), weaponSkillMultiplier: 2f);

            Assert.AreEqual(1.5f, gun.PrecisionMultiplier, 0.0001f,
                "control: a ranged shot's precision tightens by the halved term, x1.5 at x2.0 skill.");
            Assert.AreEqual(1f, spell.PrecisionMultiplier, 0.0001f,
                "WMagic.resultPrec has no weapon-skill term, so the multiplier stays 1 — note this " +
                "is the OPPOSITE of the damage channel above, where magic keeps the full factor.");
        }

        [Test]
        public void FromWeapon_AddsTheOwnersCritChannelToTheShot()
        {
            // Weapon.setBullet:1696-1698:
            //   b.critCh      = weapon.critCh + owner.critCh + critchAdd
            //   b.critDamMult = owner.critDamMult + critDamPlus
            // The owner's critCh is UnitPlayer's 0.05 (:357), so a_magic's 10% is really 15% — the
            // number the Pip-Boy prints. Neutral faction here so the player-only `critDamPlus`
            // (±0.2, Weapon.as:580-590) stays out of the multiplier assertion.
            DamageContext ctx = DamageContext.FromWeapon(
                MakeMagic(),
                ownerFaction:        FactionType.Neutral,
                ownerCritChance:     0.05f,
                ownerCritMultiplier: 2.5f);

            Assert.AreEqual(0.15f, ctx.CritChance, 0.0001f,
                "the owner's crit chance adds to the weapon's (Weapon.as:1696). Without it a " +
                "player's shots roll 10% where the Pip-Boy prints 15%.");
            Assert.AreEqual(2.5f, ctx.CritMultiplier, 0.0001f,
                "the owner's crit DAMAGE multiplier wins when supplied (Weapon.as:1698).");
        }

        [Test]
        public void FromWeapon_KeepsTheDefinitionsCritMultiplier_WhenTheOwnerHasNoStats()
        {
            // Control for the test above, and the enemy case: no owner stats means no override, so
            // the weapon's own row value must survive untouched rather than collapsing to 0.
            DamageContext ctx = DamageContext.FromWeapon(MakeMagic());

            Assert.AreEqual(2f, ctx.CritMultiplier, 0.001f,
                "a null owner crit multiplier keeps the definition's 2 (the Unit default it stands in for).");
            Assert.AreEqual(0.1f, ctx.CritChance, 0.0001f,
                "…and a 0 owner crit chance leaves the row's own 10% alone.");
        }

        [Test]
        public void FromWeapon_ScalesExplosionDamageBySkillAndOwner_ButNotByAmmo()
        {
            // Weapon.as:1520 `b.damageExpl = resultDamage(this.damageExpl, _loc1_)` — the same
            // resultDamage shape as the direct hit, and deliberately WITHOUT the `* ammoDamage` the
            // direct hit carries at :1516. Explosion damage rode unscaled for as long as the field
            // existed, so a grenade's blast ignored both the skill and the owner's multipliers.
            //
            // x2 skill, x3 owner: 10 -> 60. The ammo half is covered by passing none, so the
            // assertion is about the two terms that were missing.
            var def = MakeGun(baseDamage: 5f);
            def.explosionDamage = 10f;

            DamageContext bare   = DamageContext.FromWeapon(def);
            DamageContext scaled = DamageContext.FromWeapon(
                def, weaponSkillMultiplier: 2f, ownerDamageMultiplier: 3f);

            Assert.AreEqual(10f, bare.ExplosionDamage, 0.001f,
                "control: the row's own blast value with no owner terms.");
            Assert.AreEqual(60f, scaled.ExplosionDamage, 0.001f,
                "explosion damage takes the same resultDamage factors as the direct hit " +
                "(Weapon.as:1520), so 10 x 2 x 3 = 60.");
        }

        // ── The perk-family group (Weapon.setPers:999-1041) ─────────────────────
        //
        // A weapon's root `@perk` selects ONE of ten families, and setPers folds that family's Pers
        // fields into the weapon. 86 shipped weapons opt into one. The port resolved the family for
        // the Pip-Boy but never for a shot, so every one of those stats was printed and ignored.
        //
        // The fake below is deliberately a real IWeaponStatSource rather than a stub: `FromWeapon`
        // takes the interface, and the point of these tests is that it asks the OWNER for the values
        // (they are Pers fields) rather than inventing them.

        /// <summary>
        /// Owner stats at the AS3 declaration defaults, with only the perk-family dictionary live.
        /// Every other member returns its identity, so a test that sets one perk field is measuring
        /// that field and nothing else.
        /// </summary>
        private sealed class PerkSource : IWeaponStatSource
        {
            /// <summary>Keyed exactly as AS3 concatenates: <c>family + suffix</c>.</summary>
            public readonly Dictionary<string, float> Perks = new Dictionary<string, float>();

            public float WeaponPerkStat(string family, string stat, float fallback)
                => family != null && stat != null && Perks.TryGetValue(family + stat, out float v)
                    ? v
                    : fallback;

            public float ReloadMult => 1f;
            public float RecoilMult => 1f;
            public float JammedMult => 1f;
            public float Recyc => 0f;
            public bool  AlicornForm => false;
            public float MeleeDamMult => 1f;
            public float MeleeSpdMult => 1f;
            public float PunchDamMult => 1f;
            public float KickDestroy => 30f;
            public float MeleeRun => 10f;
            public float MeleeR => 100f;
            public float CritInvis => 0f;
            public float Desintegr => 0f;
            public float AllPrecMult { get; set; } = 1f;
            public float PrecMultCont { get; set; } = 1f;
            public float RunPenalty => 0.5f;
            public float JumpPenalty => 0.3f;
            public float BackPenalty => 0.4f;
            public float StayBonus => 0.3f;
            public float MazilAdd => 0f;
            public float WeaponRotationMultiplier => 1f;
            public float PrecisionMultiplier => 1f;
            public float WeaponSkillMultiplier(int skillCode) => 1f;
            public int   OwnerWeaponSkillLevel(int skillCode) => HitAvoidance.UnknownOwnerSkillLevel;
            public float AllDamMult => 1f;
            public float GunsDamMult => 1f;
            public float SpellsDamMult => 1f;
            public float CritCh => 0f;
            public float CritDamMult => 2f;
            public float DamPony { get; set; } = 1f;
            public float DamZombie { get; set; } = 1f;
            public float DamRobot { get; set; } = 1f;
            public float DamInsect { get; set; } = 1f;
            public float DamMonster { get; set; } = 1f;
            public float DamAlicorn { get; set; } = 1f;
        }

        [Test]
        public void FromWeapon_StampsAllSixOwnerFamilyDamageMultipliers()
        {
            // AS3 Unit.damage():3533-3562 reads these six Pers fields off the bullet's owner; the
            // shot carries them from fire time on DamageContext.FamilyDamage.
            var owner = new PerkSource
            {
                DamPony = 1.15f,
                DamZombie = 1.2f,
                DamRobot = 1.25f,
                DamInsect = 1.4f,
                DamMonster = 1.5f,
                DamAlicorn = 1.6f,
            };

            DamageContext ctx = DamageContext.FromWeapon(MakeGun(), ownerStats: owner);

            Assert.AreEqual(1.15f, ctx.FamilyDamage.For(UnitFamily.Pony), 1e-5f);
            Assert.AreEqual(1.2f, ctx.FamilyDamage.For(UnitFamily.Zombie), 1e-5f);
            Assert.AreEqual(1.25f, ctx.FamilyDamage.For(UnitFamily.Robot), 1e-5f);
            Assert.AreEqual(1.4f, ctx.FamilyDamage.For(UnitFamily.Insect), 1e-5f);
            Assert.AreEqual(1.5f, ctx.FamilyDamage.For(UnitFamily.Monster), 1e-5f);
            Assert.AreEqual(1.6f, ctx.FamilyDamage.For(UnitFamily.Alicorn), 1e-5f);
            Assert.AreEqual(1f, ctx.FamilyDamage.For(UnitFamily.None), 1e-5f);

            DamageContext noOwner = DamageContext.FromWeapon(MakeGun());
            Assert.AreEqual(1f, noOwner.FamilyDamage.For(UnitFamily.Pony), 1e-5f,
                "A shot with no owner stats carries the identity, like a Pers with no perks.");
        }

        [Test]
        public void FromWeapon_AppliesThePerkFamilysDamMultiplier()
        {
            // `pyro` weapons author `pyroDam`; the family pass multiplies it into damMult
            // (Weapon.as:1008), which resultDamage then applies to every shot.
            var owner = new PerkSource();
            owner.Perks["pyroDam"] = 1.5f;

            DamageContext noFamily = DamageContext.FromWeapon(
                MakeGun(), ownerStats: owner, perkFamily: null);
            DamageContext family   = DamageContext.FromWeapon(
                MakeGun(), ownerStats: owner, perkFamily: "pyro");

            Assert.AreEqual(38f, noFamily.BaseDamage, 0.001f,
                "control: no family means no perk stats — the row's own 38.");
            Assert.AreEqual(57f, family.BaseDamage, 0.001f,
                "`pyroDam` 1.5 must scale the shot (Weapon.as:1008). 86 weapons carry a family, and " +
                "the pane printed these values while the game ignored them.");
        }

        [Test]
        public void FromWeapon_AddsThePerkFamilysDetBeforeTheMultipliers()
        {
            // `commando` authors `commandoDet`, a FLAT addend applied inside resultDamage:
            //     (p1 + damAdd) * damMult * p2 * ...
            // (Weapon.as:1022, :1629). ORDER is the whole assertion: (38 + 10) * 2 = 96, whereas
            // applying the addend after the multiplier gives 38*2 + 10 = 86. Pinning only the sum
            // would let a wrong-order implementation pass.
            var owner = new PerkSource();
            owner.Perks["commandoDet"] = 10f;

            DamageContext ctx = DamageContext.FromWeapon(
                MakeGun(), weaponSkillMultiplier: 2f, ownerStats: owner, perkFamily: "commando");

            Assert.AreEqual(96f, ctx.BaseDamage, 0.001f,
                "damAdd is added to the weapon's damage BEFORE damMult and the skill factor " +
                "(Weapon.as:1629). 96, not 86 — the addend must not be multiplied.");
        }

        [Test]
        public void FromWeapon_AddsThePerkFamilysCritch()
        {
            // `:1698  b.critCh = critCh + owner.critCh + critchAdd` — `rifleCritch` is the one family
            // stat the shipped data authors for crit chance.
            var owner = new PerkSource();
            owner.Perks["rifleCritch"] = 0.1f;

            DamageContext ctx = DamageContext.FromWeapon(
                MakeGun(), ownerStats: owner, perkFamily: "rifle");

            Assert.AreEqual(0.2f, ctx.CritChance, 0.0001f,
                "critchAdd is ADDED to the row's 0.1 (Weapon.as:1698).");
        }

        [Test]
        public void FromWeapon_AddsThePerkFamilysPier()
        {
            // `:1672  b.pier = pier + pierAdd + ammoPier` — `shotPier`/`acutePier`/`perfPier` in the data.
            var owner = new PerkSource();
            owner.Perks["shotPier"] = 3f;

            DamageContext ctx = DamageContext.FromWeapon(
                MakeGun(), ownerStats: owner, perkFamily: "shot");

            Assert.AreEqual(3f, ctx.Piercing, 0.0001f,
                "pierAdd is ADDED to the row's piercing (Weapon.as:1672).");
        }

        [Test]
        public void FromWeapon_ScalesKnockbackByThePerkFamilysKnock()
        {
            // `:1671  b.otbros = otbros * otbrosMult * ammoOtbros` — `shotKnock`/`stunningKnock`.
            // A MULTIPLIER, unlike Det/Pier/Critch: 5 x 1.5 = 7.5, and an implementation that added
            // it would land on 6.5.
            var owner = new PerkSource();
            owner.Perks["shotKnock"] = 1.5f;

            var def = MakeGun();
            def.knockback = 5f;

            DamageContext ctx = DamageContext.FromWeapon(
                def, ownerStats: owner, perkFamily: "shot");

            Assert.AreEqual(7.5f, ctx.Knockback, 0.0001f,
                "Knock MULTIPLIES the row's knockback (Weapon.as:1671) — 5 x 1.5, not 5 + 1.5.");
        }

        [Test]
        public void FromWeapon_TheStunningFamilyForcesAStunDop()
        {
            // `stunning` is the one family that writes the dop channel (Weapon.as:1041):
            //     dopEffect = 'stun'; dopDamage += Stun; dopCh = 1
            // It runs in setPers, AFTER the row's own <dop> was read, so it overrides both the effect
            // and the chance. `dopDamage` ACCUMULATES rather than replacing.
            var owner = new PerkSource();
            owner.Perks["stunningStun"] = 2f;

            var def = MakeGun();
            def.dopEffect = "igni";
            def.dopDamage = 4f;
            def.dopChance = 0.2f;

            DamageContext ctx = DamageContext.FromWeapon(
                def, ownerStats: owner, perkFamily: "stunning");

            Assert.AreEqual("stun", ctx.DopEffect,
                "the family replaces the row's effect (Weapon.as:1041).");
            Assert.AreEqual(6f, ctx.DopDamage, 0.0001f,
                "dopDamage ACCUMULATES — 4 from the row plus 2 from the family.");
            Assert.AreEqual(1f, ctx.DopChance, 0.0001f,
                "a stun family is certain: `dopCh = 1` (Weapon.as:1041), not the row's 0.2.");
        }

        [Test]
        public void FromWeapon_WithNoOwnerStatsOrNoFamily_LeavesThePerkChannelAtIdentity()
        {
            // Two controls, because there are two ways to have no perks and both must be inert:
            // a family with no stat source, and a stat source with no family. A blanket "perk
            // defaults" of 0 would zero the damage of all 86 perk weapons in the first case.
            var owner = new PerkSource();
            owner.Perks["pyroDam"] = 1.5f;
            owner.Perks["commandoDet"] = 10f;

            DamageContext noSource = DamageContext.FromWeapon(
                MakeGun(), ownerStats: null, perkFamily: "pyro");
            DamageContext noFamily = DamageContext.FromWeapon(
                MakeGun(), ownerStats: owner, perkFamily: null);

            Assert.AreEqual(38f, noSource.BaseDamage, 0.001f,
                "no stat source means no perk values — the row's 38, not 0.");
            Assert.AreEqual(38f, noFamily.BaseDamage, 0.001f,
                "no family means no lookups at all, even with a live source.");
        }

        // ── The thrown shape (WThrow.shoot:185-186) ─────────────────────────────

        private static WeaponSpec MakeThrown(float baseDamage = 38f)
        {
            return new WeaponSpec
            {
                weaponId     = "test_gren",
                weaponType   = WeaponType.Thrown,
                baseDamage   = baseDamage,
                rapid        = 10f,
                weaponLevel  = 0,
                skillLevel   = 5,
                damageType   = DamageType.Explosive,
            };
        }

        [Test]
        public void FromWeapon_ThrownHalvesTheSkillBonus_WhileRangedAppliesItInFull()
        {
            // WThrow does not call resultDamage — it inlines its own expression (WThrow.as:185-186):
            //     b.damage = (damage + damAdd) * damMult * (1 + (_loc1_ - 1) * 0.5)
            // so at x2.0 skill a grenade gets x1.5 where a bullet gets x2.0. Same inputs, both
            // classes: a fixture that only checked the grenade would pass an implementation that
            // halved everything.
            DamageContext gun    = DamageContext.FromWeapon(MakeGun(),    weaponSkillMultiplier: 2f);
            DamageContext grenade = DamageContext.FromWeapon(MakeThrown(), weaponSkillMultiplier: 2f);

            Assert.AreEqual(76f, gun.BaseDamage, 0.001f,
                "control: the base Weapon applies the full x2.0 (Weapon.as:1629).");
            Assert.AreEqual(57f, grenade.BaseDamage, 0.001f,
                "a thrown weapon takes HALF the skill bonus — 38 x 1.5, not x2.0 (WThrow.as:185).");
        }

        [Test]
        public void FromWeapon_ThrownIgnoresSkillPlusDamage()
        {
            // WThrow's expression has no `skillPlusDam` term at all, so an over-qualified thrower gets
            // nothing extra. Paired against the ranged control so the type branch is what is measured.
            const int ownerTier5 = 5;

            DamageContext gun     = DamageContext.FromWeapon(
                MakeGun(),    ownerWeaponSkillLevel: ownerTier5);
            DamageContext grenade = DamageContext.FromWeapon(
                MakeThrown(), ownerWeaponSkillLevel: ownerTier5);

            Assert.AreEqual(57f, gun.BaseDamage, 0.001f,
                "control: a ranged shot 5 tiers over-qualified gets x1.5.");
            Assert.AreEqual(38f, grenade.BaseDamage, 0.001f,
                "WThrow.shoot has no skillPlusDam term (WThrow.as:185-186).");
        }

        [Test]
        public void FromWeapon_ThrownKeepsTheRowsOwnPrecision()
        {
            // WThrow never calls resultPrec; it goes through setBullet, which writes
            // `b.precision = precision * ammoPrec` (Weapon.as:1676). So neither the owner's precMult
            // nor the halved skill term reaches a thrown weapon.
            DamageContext gun     = DamageContext.FromWeapon(
                MakeGun(),    weaponSkillMultiplier: 2f, precisionMultiplier: 1.5f);
            DamageContext grenade = DamageContext.FromWeapon(
                MakeThrown(), weaponSkillMultiplier: 2f, precisionMultiplier: 1.5f);

            Assert.AreEqual(2.25f, gun.PrecisionMultiplier, 0.0001f,
                "control: 1.5 owner x (1 + (2-1)*0.5) skill = 2.25 for a ranged shot.");
            Assert.AreEqual(1f, grenade.PrecisionMultiplier, 0.0001f,
                "a thrown weapon's precision is the row's own — setBullet applies neither term.");
        }

        // ── Prec composition (Weapon.resultPrec, Weapon.as:1634) ────────────────

        [Test]
        public void FromWeapon_ComposesAllPrecMultTwice_WeaponHalfAndOwnerHalf()
        {
            // AS3 builds `weapon.precMult = allPrecMult * familyPrec` in setPers (Weapon.as:976,
            // :1006) and `owner.precMult = allPrecMult * situational` every tick
            // (UnitPlayer.as:1181-1200); resultPrec multiplies both (:1634). The owner's half is
            // the `precisionMultiplier` argument, the weapon's half comes off the owner stats here,
            // so `allPrecMult` composes with itself: 2 x 2 = 4.
            var owner = new PerkSource { AllPrecMult = 2f };

            DamageContext noOwner = DamageContext.FromWeapon(
                MakeGun(), precisionMultiplier: 2f);
            DamageContext bothHalves = DamageContext.FromWeapon(
                MakeGun(), precisionMultiplier: 2f, ownerStats: owner);

            Assert.AreEqual(2f, noOwner.PrecisionMultiplier, 0.0001f,
                "control: with no stats source only the owner-half argument applies.");
            Assert.AreEqual(4f, bothHalves.PrecisionMultiplier, 0.0001f,
                "allPrecMult sits in BOTH halves (weapon.precMult and owner.precMult) so it must " +
                "multiply twice — 2 x 2 = 4, matching Weapon.as:976/:1634 + UnitPlayer.as:1181.");
        }

        [Test]
        public void FromWeapon_AppliesPrecMultContOnlyToTheBaseResultPrecPath()
        {
            // `resultPrec` folds `owner.precMultCont` (Weapon.as:1634) for the base Weapon.
            // WMagic overrides resultPrec without it (WMagic.as:105-108) and WThrow never calls
            // resultPrec at all (setBullet only), so blindness/contusion must not touch them.
            var owner = new PerkSource { PrecMultCont = 0.4f };   // blindness

            DamageContext gun = DamageContext.FromWeapon(
                MakeGun(), precisionMultiplier: 1f, ownerStats: owner);
            DamageContext spell = DamageContext.FromWeapon(
                MakeMagic(), precisionMultiplier: 1f, ownerStats: owner);
            DamageContext grenade = DamageContext.FromWeapon(
                MakeThrown(), precisionMultiplier: 1f, ownerStats: owner);

            Assert.AreEqual(0.4f, gun.PrecisionMultiplier, 0.0001f,
                "a gun's precision takes owner.precMultCont (Weapon.as:1634) — blindness scales " +
                "accuracy to 0.4.");
            Assert.AreEqual(1f, spell.PrecisionMultiplier, 0.0001f,
                "WMagic.resultPrec omits precMultCont (WMagic.as:105-108).");
            Assert.AreEqual(1f, grenade.PrecisionMultiplier, 0.0001f,
                "WThrow never calls resultPrec, so it never reads precMultCont either.");
        }

        [Test]
        public void FromWeapon_AmmoPrecIsOverwrittenByResultPrec_ExceptForThrown()
        {
            // Weapon.as:1522 calls setBullet (which writes `b.precision = precision * ammoPrec`,
            // :1675) and then :1531 overwrites `b.precision` with resultPrec — so a round's `prec`
            // is DISCARDED for every weapon that calls resultPrec. A thrown weapon calls setBullet
            // only (WThrow.shoot), so it keeps `ammoPrec`.
            var ammo = new AmmoSpec { ammoId = "test_prec_round", precisionMultiplier = 0.5f };

            DamageContext gun = DamageContext.FromWeapon(MakeGun(), ammo: ammo);
            DamageContext grenade = DamageContext.FromWeapon(MakeThrown(), ammo: ammo);

            Assert.AreEqual(1f, gun.PrecisionMultiplier, 0.0001f,
                "ammo prec must be discarded for a resultPrec gun: setBullet (:1675) is overwritten " +
                "by :1531.");
            Assert.AreEqual(0.5f, grenade.PrecisionMultiplier, 0.0001f,
                "WThrow keeps setBullet's precision * ammoPrec because it never calls resultPrec.");
        }

        [Test]
        public void FromWeapon_PerkFamilyPrecMultipliesIntoTheWeaponHalf()
        {
            // Weapon.setPers:1006 — `this.precMult *= param2[perk + "Prec"]`, alongside allPrecMult.
            var owner = new PerkSource();
            owner.Perks["pistolPrec"] = 1.5f;

            DamageContext noFamily = DamageContext.FromWeapon(
                MakeGun(), ownerStats: owner, perkFamily: null);
            DamageContext family = DamageContext.FromWeapon(
                MakeGun(), ownerStats: owner, perkFamily: "pistol");

            Assert.AreEqual(1f, noFamily.PrecisionMultiplier, 0.0001f,
                "control: no family means no perk precision factor.");
            Assert.AreEqual(1.5f, family.PrecisionMultiplier, 0.0001f,
                "pistolPrec multiplies the weapon half (Weapon.as:1006).");
        }

        // ── Ammo damage-type override (Weapon.as:1686-1691) ──────────────────────
        //
        // `ammoMod`/`tipdam` is -1 for "no override" in AS3. The port carries that gate as
        // `IAmmoStats.hasDamageTypeOverride`; an ammo row without `tipdam` must leave a non-bullet
        // weapon's own type intact instead of overwriting it with the PhysicalBullet default.

        [TestCase(DamageType.Laser)]
        [TestCase(DamageType.Plasma)]
        [TestCase(DamageType.Fire)]
        [TestCase(DamageType.Cryo)]
        [TestCase(DamageType.Acid)]
        public void FromWeapon_AmmoWithoutOverride_PreservesNonBulletWeaponDamageType(DamageType weaponType)
        {
            var def = MakeGun();
            def.damageType = weaponType;
            def.knockback = 5f;
            def.destroyTiles = 30f;

            var ammo = new AmmoSpec { ammoId = "default_round" };

            Assert.IsFalse(ammo.hasDamageTypeOverride,
                "control: AmmoSpec defaults to no override, like an ammo row with no tipdam.");
            Assert.AreEqual(DamageType.PhysicalBullet, ammo.damageTypeOverride,
                "control: the sentinel enum value is the PhysicalBullet default.");

            DamageContext ctx = DamageContext.FromWeapon(def, ammo: ammo);

            Assert.AreEqual(weaponType, ctx.DamageType,
                "an ammo row without tipdam (hasDamageTypeOverride == false) must not clobber the " +
                "weapon's damage type to PhysicalBullet; AS3 gates the override on ammoMod >= 0.");
            Assert.AreEqual(5f, ctx.Knockback, 0.0001f,
                "a non-EMP default round leaves the weapon's knockback untouched.");
            Assert.AreEqual(30f, ctx.DestroyTiles, 0.0001f,
                "a non-EMP default round leaves the weapon's tile destruction untouched.");
        }

        [Test]
        public void FromWeapon_ExplicitOverride_ReplacesTheWeaponDamageType()
        {
            var def = MakeGun();
            def.damageType = DamageType.Laser;
            var ammo = new AmmoSpec
            {
                ammoId = "plasma_round",
                hasDamageTypeOverride = true,
                damageTypeOverride = DamageType.Plasma,
            };

            DamageContext ctx = DamageContext.FromWeapon(def, ammo: ammo);

            Assert.AreEqual(DamageType.Plasma, ctx.DamageType,
                "hasDamageTypeOverride == true is ammoMod >= 0: the round replaces the weapon's type.");
        }

        [Test]
        public void FromWeapon_ExplicitPhysicalBulletOverride_ReplacesANonBulletWeapon()
        {
            var def = MakeGun();
            def.damageType = DamageType.Fire;
            var ammo = new AmmoSpec
            {
                ammoId = "bullet_round",
                hasDamageTypeOverride = true,
                damageTypeOverride = DamageType.PhysicalBullet,
            };

            DamageContext ctx = DamageContext.FromWeapon(def, ammo: ammo);

            Assert.AreEqual(DamageType.PhysicalBullet, ctx.DamageType,
                "an explicit tipdam='0' override must still replace the weapon's Fire type — the " +
                "flag, not a value difference, decides whether the override applies.");
        }

        [Test]
        public void FromWeapon_ExplicitEmpOverride_ZeroesKnockbackAndTileDestruction()
        {
            var def = MakeGun();
            def.damageType = DamageType.Laser;
            def.knockback = 5f;
            def.destroyTiles = 30f;
            var ammo = new AmmoSpec
            {
                ammoId = "emp_round",
                hasDamageTypeOverride = true,
                damageTypeOverride = DamageType.EMP,
                knockbackMultiplier = 1.5f,
            };

            DamageContext ctx = DamageContext.FromWeapon(def, ammo: ammo);

            Assert.AreEqual(DamageType.EMP, ctx.DamageType,
                "an EMP round replaces the shot's damage type (Weapon.as:1686-1691).");
            Assert.AreEqual(0f, ctx.Knockback, 0.0001f,
                "ammoMod == 8 (D_EMP) zeroes otbros AFTER the ammo knock multiplier (Weapon.as:1671).");
            Assert.AreEqual(0f, ctx.DestroyTiles, 0.0001f,
                "ammoMod == 8 (D_EMP) also zeroes destroy.");
        }

        // ── HOOF-03: WithDop / WithRetDam and RetDam preservation ────────────────

        [Test]
        public void WithRetDam_SetsTheFlag_AndLeavesEveryOtherFieldAlone()
        {
            DamageContext baseCtx = DamageContext.FromWeapon(MakeGun(), ownerWeaponSkillLevel: 4);
            Assert.IsFalse(baseCtx.RetDam, "control: FromWeapon leaves RetDam at false.");

            DamageContext flagged = baseCtx.WithRetDam();
            Assert.IsTrue(flagged.RetDam, "WithRetDam() defaults to true (WKick.as:39 / WPunch.as:63).");
            Assert.AreEqual(baseCtx.BaseDamage, flagged.BaseDamage, 1e-4f);
            Assert.AreEqual(baseCtx.Knockback, flagged.Knockback, 1e-4f);
            Assert.AreEqual(baseCtx.OwnerFaction, flagged.OwnerFaction);
            Assert.IsFalse(flagged.WithRetDam(false).RetDam, "WithRetDam(false) clears it.");
        }

        [Test]
        public void WithDop_ReplacesTheThreeDopFields_AndPreservesRetDam()
        {
            DamageContext ctx = DamageContext.FromWeapon(MakeGun())
                .WithRetDam(true)
                .WithDop("stun", 0.5f, 30f);

            Assert.AreEqual("stun", ctx.DopEffect);
            Assert.AreEqual(0.5f, ctx.DopChance, 1e-6f);
            Assert.AreEqual(30f, ctx.DopDamage, 1e-6f);
            Assert.IsTrue(ctx.RetDam, "WithDop must carry RetDam through.");

            DamageContext cleared = ctx.WithDop(null, 0f, 0f);
            Assert.IsNull(cleared.DopEffect);
            Assert.AreEqual(0f, cleared.DopChance, 1e-6f);
            Assert.AreEqual(0f, cleared.DopDamage, 1e-6f);
            Assert.IsTrue(cleared.RetDam);
        }

        [Test]
        public void EveryWithBuilder_PreservesRetDam()
        {
            DamageContext ctx = DamageContext.FromWeapon(MakeGun()).WithRetDam(true);

            Assert.IsTrue(ctx.WithScaledDamage(2f, 1.5f).RetDam, "WithScaledDamage");
            Assert.IsTrue(ctx.WithOwner(default).RetDam, "WithOwner");
            Assert.IsTrue(ctx.WithOwnerFaction(FactionType.Raider).RetDam, "WithOwnerFaction");
            Assert.IsTrue(ctx.WithScaledExplosionDamage(0.5f).RetDam, "WithScaledExplosionDamage");
            Assert.IsTrue(ctx.WithAutoExplosionMultiplier(0.25f).RetDam, "WithAutoExplosionMultiplier");
            Assert.IsTrue(ctx.WithDestroyTiles(30f).RetDam, "WithDestroyTiles");
            Assert.IsTrue(ctx.WithDop("stun", 1f, 60f).RetDam, "WithDop");
        }

        // ── The content contract ─────────────────────────────────────────────────

        [Test]
        public void TheRealFlamerAsset_CarriesItsDopIntoTheShot()
        {
            // The end-to-end half: reads the actual imported asset, so this fails if either the
            // importer stops reading <dop> or the factory stops carrying it. Mirrors the last test in
            // WeaponDispatchTests — a guard in only one assembly cannot see the other half.
            var def = AssetDatabase.LoadAssetAtPath<WeaponDefinition>(
                WeaponsPath + "/flamer.asset");

            Assert.IsNotNull(def, "flamer.asset must exist at " + WeaponsPath + ".");
            Assert.AreEqual("flamer", def.weaponId, "control: this is the weapon under test.");

            DamageContext ctx = DamageContext.FromWeapon(def);

            Assert.AreEqual("igni", ctx.DopEffect,
                "AllData.as:3147 gives the flamer `<dop effect='igni'/>`; the shot must carry it.");
            Assert.AreEqual(4f, ctx.DopDamage, 0.0001f, "…with damage='4'.");
            Assert.AreEqual(0.2f, ctx.DopChance, 0.0001f,
                "…and ch='0.2', so one hit in five ignites — the value the player was watching for.");
        }

        [Test]
        public void AtLeastOneWeaponInTheGameActuallyCarriesADopEffect()
        {
            // A guard on the *data* as a whole. If a future import run dropped the <dop> attribute
            // everywhere, every per-weapon test would still pass as long as one asset kept it — this
            // asserts the population is non-empty and reports how large it is.
            int withDop = 0;
            foreach (string guid in AssetDatabase.FindAssets("t:WeaponDefinition", new[] { WeaponsPath }))
            {
                var def = AssetDatabase.LoadAssetAtPath<WeaponDefinition>(
                    AssetDatabase.GUIDToAssetPath(guid));
                if (def != null && !string.IsNullOrEmpty(def.dopEffect)) withDop++;
            }

            Assert.Greater(withDop, 0,
                "no imported weapon carries a <dop> effect — the importer or the data has regressed.");
            Assert.Greater(withDop, 5,
                "expected a meaningful population of dop weapons (igni/ice/blind/acid/pink); got " +
                withDop + ", which suggests the attribute stopped being read.");
        }

        // ── The ammo override contract ───────────────────────────────────────────

        [TestCase("energ")]
        [TestCase("fuel")]
        [TestCase("pcryo")]
        [TestCase("acid")]
        public void TheRealNonOverrideAmmoAssets_AreNotFlaggedAsOverrides(string id)
        {
            var ammo = AssetDatabase.LoadAssetAtPath<AmmoDefinition>(AmmoPath + "/" + id + ".asset");

            Assert.IsNotNull(ammo, id + ".asset must exist at " + AmmoPath + ".");
            Assert.IsFalse(ammo.hasDamageTypeOverride,
                id + " has no tipdam attribute in AllData.as, so hasDamageTypeOverride must be false; " +
                "otherwise every elemental weapon firing it gets its damage type clobbered to PhysicalBullet.");
        }

        [TestCase("p556_5", DamageType.Plasma)]
        [TestCase("p12_5", DamageType.Plasma)]
        [TestCase("gren40_8", DamageType.Plasma)]
        [TestCase("gren40_9", DamageType.EMP)]
        public void TheRealOverrideAmmoAssets_CarryTheirExplicitDamageTypeOverride(string id, DamageType expected)
        {
            var ammo = AssetDatabase.LoadAssetAtPath<AmmoDefinition>(AmmoPath + "/" + id + ".asset");

            Assert.IsNotNull(ammo, id + ".asset must exist at " + AmmoPath + ".");
            Assert.IsTrue(ammo.hasDamageTypeOverride,
                id + " authors a tipdam attribute in AllData.as, so hasDamageTypeOverride must be true.");
            Assert.AreEqual(expected, ammo.damageTypeOverride,
                id + "'s tipdam value must survive as its damageTypeOverride.");
        }

        [Test]
        public void EveryAmmoAssetWithANonZeroDamageTypeOverride_IsFlaggedAsAnOverride()
        {
            foreach (string guid in AssetDatabase.FindAssets("t:AmmoDefinition", new[] { AmmoPath }))
            {
                var ammo = AssetDatabase.LoadAssetAtPath<AmmoDefinition>(
                    AssetDatabase.GUIDToAssetPath(guid));
                if (ammo == null || ammo.damageTypeOverride == DamageType.PhysicalBullet) continue;

                Assert.IsTrue(ammo.hasDamageTypeOverride,
                    ammo.ammoId + " carries damageTypeOverride=" + ammo.damageTypeOverride +
                    " but hasDamageTypeOverride is false, so the override would silently be ignored.");
            }
        }
    }
}
