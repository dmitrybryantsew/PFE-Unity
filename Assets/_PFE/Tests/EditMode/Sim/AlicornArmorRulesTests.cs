using NUnit.Framework;
using PFE.Sim.RPG;

namespace PFE.Tests.EditMode.Sim
{
    /// <summary>
    /// Fixtures for <see cref="AlicornArmorRules"/> — the decisions the endgame Alicorn Armor makes.
    ///
    /// <para><b>Why this file exists.</b> The armour is granted by exactly one authored line, the last
    /// script of the campaign (<c>stablePi4</c>: <c>&lt;s act="alicorn" val="1"/&gt;</c>), and until
    /// this pass nothing executed it: <c>ScriptVocabulary</c> listed <c>alicorn</c> under
    /// <c>ReportedCommands</c> and the runner logged "no script hook" instead of granting the armour.
    /// That defect was invisible to every existing fixture because no fixture could reach the script
    /// command at all, and the stats half was invisible because every restriction gate
    /// (<c>PlayerInventory.AlicornProvider</c>, <c>SpellCastRules</c>' alicorn refusal,
    /// <c>CarryWeightRules.Input.Alicorn</c>) already existed and passed <c>false</c> only because
    /// nothing ever produced <c>true</c>. A gate that exists but is never fed is a survivor, not a
    /// guard — so the numbers and the predicates are pinned here, where the wall can execute them.</para>
    ///
    /// <para>Every assertion cites the oracle line it pins, because the failure mode for each of these
    /// is a plausible-looking constant rather than an exception.</para>
    /// </summary>
    [TestFixture]
    public class AlicornArmorRulesTests
    {
        // ── The script command's value (Script.as:510-519) ──────────────────────────────────────

        /// <summary>
        /// <c>if(param1.val &lt;= 0) { alicornOff(); } else { alicornOn(); }</c>
        /// (<c>Script.as:512-518</c>).
        ///
        /// <para><b>The oracle compares <c>val</c>, and the comparison is <c>&lt;= 0</c>.</b> Both
        /// halves are easy to get wrong in the same way: <c>ScriptRunner</c> originally read
        /// <c>NValue(action)</c> — <c>action.n</c>, a different attribute — and the armour would then
        /// never have been granted by <c>stablePi4</c> even after the dispatch existed, because that
        /// row writes <c>value: 1</c> and no <c>n</c>.</para>
        /// </summary>
        [Test]
        public void IsOn_IsStrictlyPositive()
        {
            Assert.IsTrue (AlicornArmorRules.IsOn(1),  "stablePi4 writes value: 1");
            Assert.IsTrue (AlicornArmorRules.IsOn(7),  "any positive value is ON");
            Assert.IsFalse(AlicornArmorRules.IsOn(0),  "`val <= 0` is the OFF branch, so 0 is OFF");
            Assert.IsFalse(AlicornArmorRules.IsOn(-1), "the importer's default for an absent @val is -1");
            Assert.IsFalse(AlicornArmorRules.IsOn(int.MinValue), "the comparison must not overflow");
        }

        // ── The constants the grant depends on ─────────────────────────────────────────────────

        /// <summary>
        /// The five built-in weapons, in <c>alicornOn</c>'s own order
        /// (<c>UnitPlayer.as:3974-3978</c>).
        ///
        /// <para><b>Pinned as an exact sequence, not a set.</b> A "cleanup" that reordered or
        /// deduplicated the array would still equip five weapons and still pass a
        /// <c>Contains</c>-style test, while the trace of what the armour does would no longer be
        /// comparable to the oracle's. The ids are also the only thing tying the grant to the data
        /// rows: a typo in one of them equips nothing and reports success.</para>
        /// </summary>
        [Test]
        public void WeaponIds_AreTheOraclesFiveInOrder()
        {
            Assert.That(AlicornArmorRules.WeaponIds, Is.EqualTo(new[]
            {
                "a_melee", "a_fire", "a_energ", "a_expl", "a_magic",
            }), "UnitPlayer.as:3974-3978, in this order");
        }

        /// <summary>
        /// The effect row's id and the level index it is applied at.
        ///
        /// <para><b>The level is 1, not 0.</b> <c>Pers.as:2232</c> calls
        /// <c>setSkillParam(xml, 1)</c>, i.e. the <c>v1</c> column of every <c>&lt;sk&gt;</c> child;
        /// the <c>v0</c> column is the "absent" column and is <b>zero</b> for the multipliers, so
        /// reading index 0 applies nothing at all — the armour would equip and change no stat, with
        /// no error anywhere.</para>
        /// </summary>
        [Test]
        public void EffectRow_IsAlicornAtLevelOne()
        {
            Assert.That(AlicornArmorRules.EffectId, Is.EqualTo("alicorn"), "AllData.as:5309");
            Assert.That(AlicornArmorRules.EffectLevel, Is.EqualTo(1),
                "Pers.as:2232 — setSkillParam(xml, 1); index 0 is the zero column");
        }

        /// <summary>
        /// <c>sp_mshit</c> — the Def key's substitute in alicorn mode
        /// (<c>UnitPlayer.as:2232-2237</c>).
        ///
        /// <para>The wiki's "no other defensive spells, but the shield is always available" is these
        /// two facts together: <c>SpellCastRules</c> refuses every spell but this one, and
        /// <c>SpellBook.DefKey</c> reroutes the key onto it. The id is the join between the two, so a
        /// typo here would leave the player with <i>no</i> usable spell at all.</para>
        /// </summary>
        [Test]
        public void ShieldSpell_IsSpMshit()
        {
            Assert.That(AlicornArmorRules.ShieldSpellId, Is.EqualTo("sp_mshit"));
        }

        // ── The presentation half (UnitPlayer.as:3985-3986) ────────────────────────────────────

        /// <summary>
        /// The two presentation calls at the end of <c>alicornOn</c>: <c>newPart("redray", 40)</c> and
        /// <c>Snd.ps("al_armor", X, Y)</c>.
        ///
        /// <para><b>These are pinned because they were skipped on a false premise.</b> The port's
        /// comment claimed there was no <c>redray</c> particle row and no <c>al_armor</c> sample, so
        /// the armour's arrival was invisible and silent. Both exist — <c>ParticleDefinitions.asset</c>
        /// carries <c>Id: redray</c> with <c>Vis: visualRedRay</c>, and <c>SoundCatalog.asset</c>
        /// carries <c>id: al_armor</c> bound to a real clip — so the only thing missing was the call.
        /// </para>
        ///
        /// <para><b>The 40 is <c>kol</c>, not a scale or a duration.</b>
        /// <c>newPart(param1, param2, param3)</c> expands to
        /// <c>Emitter.emit(param1, loc, X, Y - scY/2, {kol: param2, frame: param3})</c>
        /// (<c>Unit.as:2961-2967</c>), so a port that passed 40 as anything but the particle count
        /// would either spawn one ray or forty full-size rays.</para>
        /// </summary>
        [Test]
        public void Presentation_IsTheRedRayBurstAndTheArmourSting()
        {
            Assert.That(AlicornArmorRules.RedRayParticleId, Is.EqualTo("redray"),
                "UnitPlayer.as:3985 — newPart(\"redray\", 40)");
            Assert.That(AlicornArmorRules.RedRayCount, Is.EqualTo(40),
                "Unit.as:2961 — the second argument is `kol`, the particle count");
            Assert.That(AlicornArmorRules.ArmorSoundId, Is.EqualTo("al_armor"),
                "UnitPlayer.as:3986 — Snd.ps(\"al_armor\", X, Y)");
        }

        /// <summary>
        /// The armour's art set — <c>Obj.as:75-90</c>'s <c>if(World.w.alicorn) { aid = "ali"; }</c>.
        ///
        /// <para><b>This is the difference between the armour being worn and being invisible.</b>
        /// <c>alicornOn</c> empties the armour slot (<c>changeArmor("")</c>), and the port derives the
        /// drawn set from that slot, so without the override the player enters the final battle in
        /// their ordinary clothes — the most visible possible way for this feature to fail.</para>
        ///
        /// <para>The id is pinned rather than referenced so a rename in the art pipeline is caught
        /// here instead of showing up as a silently unarmoured player:
        /// <c>ArmorFrameInheritanceTests</c> asserts <c>GetArmorSet("ali")</c> resolves.</para>
        /// </summary>
        [Test]
        public void ArmorVisual_IsTheAliSet()
        {
            Assert.That(AlicornArmorRules.ArmorVisualId, Is.EqualTo("ali"),
                "Obj.as:81 — `else if(World.w.alicorn) { aid = \"ali\"; }`");
        }

        // ── The four gates that switch OFF ─────────────────────────────────────────────────────

        /// <summary>
        /// The four "this parameter pass is skipped" predicates, which are all the same rule seen from
        /// four call sites: trauma, held-item <c>&lt;sk&gt;</c> rows, equipment rows, and the magic-mass
        /// penalty.
        ///
        /// <para><b>They are asserted together because they are one <c>else</c> in the oracle.</b>
        /// <c>Pers.setParameters</c> wraps <c>traumaParameters()</c> (<c>:2191</c>) and the whole
        /// <c>setInvParameters</c> / armour / amulet block (<c>:2207-2244</c>) in
        /// <c>if(!World.w.alicorn)</c>; <c>Pers.as:2141</c> does the same for <c>massM</c>. A port that
        /// wired three of the four would still pass three individual fixtures while leaving one of the
        /// wiki's restrictions silently inoperative — which is why the table is walked in one test
        /// with a positive control per row.</para>
        /// </summary>
        [Test]
        public void EveryParameterPassIsSkippedInTheArmour()
        {
            Assert.IsFalse(AlicornArmorRules.TraumaApplies(alicorn: true),
                "Pers.as:2191 — `if(!World.w.alicorn) traumaParameters()`");
            Assert.IsFalse(AlicornArmorRules.HeldItemParamsApply(alicorn: true),
                "Pers.as:2207-2244 — setInvParameters is inside the else");
            Assert.IsFalse(AlicornArmorRules.EquipmentParamsApply(alicorn: true),
                "Pers.as:2214-2226 — armour and amulet, the same else");
            Assert.IsFalse(AlicornArmorRules.MassPenaltyApplies(penaltiesApply: true, alicorn: true),
                "Pers.as:2141 — `if(massM > maxmM && !World.w.alicorn)`");

            // Positive controls: with the armour off every pass must still run, or the four
            // assertions above would also pass in a port where nothing ever applied.
            Assert.IsTrue(AlicornArmorRules.TraumaApplies(alicorn: false));
            Assert.IsTrue(AlicornArmorRules.HeldItemParamsApply(alicorn: false));
            Assert.IsTrue(AlicornArmorRules.EquipmentParamsApply(alicorn: false));
            Assert.IsTrue(AlicornArmorRules.MassPenaltyApplies(penaltiesApply: true, alicorn: false));
        }

        /// <summary>
        /// The mass-penalty gate has <b>two</b> terms, and the location half must survive.
        /// <c>CarryWeightRules.PenaltiesApply</c> already suppresses the speed tiers in a base, a train
        /// or during the alicorn fight; <see cref="AlicornArmorRules.MassPenaltyApplies"/> adds the
        /// alicorn term on top. Collapsing them into one flag would either make a base camp overload
        /// the player or make the armour do nothing.
        /// </summary>
        [Test]
        public void MassPenalty_StillHonoursTheLocationGate()
        {
            Assert.IsFalse(AlicornArmorRules.MassPenaltyApplies(penaltiesApply: false, alicorn: false),
                "Pers.as:2120 — `World.w.loc && !loc.base && !loc.train && !World.w.alicorn`");
            Assert.IsFalse(AlicornArmorRules.MassPenaltyApplies(penaltiesApply: false, alicorn: true));
            Assert.IsTrue (AlicornArmorRules.MassPenaltyApplies(penaltiesApply: true,  alicorn: false));
        }

        // ── The armour's damage immunity for the organ pool (UnitPlayer.as:3337-3341) ──────────

        /// <summary>
        /// While the armour is worn, <c>Pers.damage</c> and <c>Pers.bloodDamage</c> are not called:
        /// <c>else if(!World.w.alicorn) { this.pers.damage(_loc6_,param2); this.pers.bloodDamage(...); }</c>
        /// (<c>UnitPlayer.as:3337-3341</c>).
        ///
        /// <para><b>Why this predicate is pinned here.</b> The organ pools are sized from
        /// <c>inMaxHP</c> (200 + 40/level), not from the armour's ×5 <c>maxhp</c>. A port that still
        /// rolls organ damage in alicorn form kills the player through <c>Pers.die()</c> long before
        /// the 1500-point health bar empties — the reported "GAME OVER at 1050 / 1500". The positive
        /// control is the other half: outside the armour the organ pools must still take damage, or
        /// the gate would have been "fixed" by disabling organ damage everywhere.</para>
        /// </summary>
        [Test]
        public void OrganDamage_IsSkippedOnlyInTheArmour()
        {
            Assert.IsFalse(AlicornArmorRules.OrganDamageApplies(alicorn: true),
                "UnitPlayer.as:3337 — `else if(!World.w.alicorn)` guards pers.damage and bloodDamage");
            Assert.IsTrue(AlicornArmorRules.OrganDamageApplies(alicorn: false),
                "outside the armour the organ pool is still damaged on every hit");
        }

        // ── The armour's own regeneration (UnitPlayer.as:968-990) ─────────────────────────────

        /// <summary>
        /// Both pools move, and both clamp at their own ceiling.
        ///
        /// <para><b>Two differences from the regeneration implant, and both are the point.</b> The hp
        /// arm has <b>no radiation ceiling</b> — the implant's
        /// <c>hp &lt; Math.min(maxhp * regenMax, maxhp - rad)</c> is not repeated — and the mana arm
        /// tops up the <b>organ</b> (<c>manaHP</c>/<c>inMaxMana</c>), not the magic budget. A port that
        /// reused <c>HealthRegenRules.Step</c> would clamp hp to <c>maxhp - rad</c> and never move the
        /// organ at all, so the armour's "Healing power" would heal nothing above the radiation line.
        /// </para>
        /// </summary>
        [Test]
        public void RegenStep_MovesBothPoolsAndClampsAtTheirOwnCeilings()
        {
            AlicornRegenStep step = AlicornArmorRules.RegenStep(
                hp: 50f, maxHp: 100f, healPerTick: 3f,
                manaOrgan: 40f, maxManaOrgan: 100f, manaPerTick: 0.1f);

            Assert.That(step.Hp,        Is.EqualTo(53f).Within(0.0001f), "hp += alicornHeal");
            Assert.That(step.ManaOrgan, Is.EqualTo(40.1f).Within(0.0001f), "manaHP += alicornManaHeal");

            // Clamping is per-pool and independent: hp near its ceiling must not affect the organ.
            AlicornRegenStep clamped = AlicornArmorRules.RegenStep(
                hp: 99f, maxHp: 100f, healPerTick: 3f,
                manaOrgan: 10f, maxManaOrgan: 100f, manaPerTick: 0.1f);

            Assert.That(clamped.Hp,        Is.EqualTo(100f).Within(0.0001f), "hp clamps at maxhp");
            Assert.That(clamped.ManaOrgan, Is.EqualTo(10.1f).Within(0.0001f),
                "and the organ is unaffected by the hp clamp");

            AlicornRegenStep fullOrgan = AlicornArmorRules.RegenStep(
                hp: 10f, maxHp: 100f, healPerTick: 3f,
                manaOrgan: 100f, maxManaOrgan: 100f, manaPerTick: 0.1f);

            Assert.That(fullOrgan.ManaOrgan, Is.EqualTo(100f).Within(0.0001f),
                "manaHP clamps at inMaxMana");
            Assert.That(fullOrgan.Hp,        Is.EqualTo(13f).Within(0.0001f));
        }

        /// <summary>
        /// A pool already at its ceiling is left alone rather than being topped up past it — the
        /// oracle's two arms are both <c>if(x &lt; max)</c>, not <c>x += ...</c> followed by a clamp.
        /// The distinction is observable: an unconditional add would keep re-writing a full pool every
        /// tick and any "did it change" check downstream would fire forever.
        /// </summary>
        [Test]
        public void RegenStep_LeavesAFullPoolExactlyWhereItIs()
        {
            AlicornRegenStep step = AlicornArmorRules.RegenStep(
                hp: 100f, maxHp: 100f, healPerTick: 3f,
                manaOrgan: 100f, maxManaOrgan: 100f, manaPerTick: 0.1f);

            Assert.That(step.Hp,        Is.EqualTo(100f).Within(0f));
            Assert.That(step.ManaOrgan, Is.EqualTo(100f).Within(0f));
        }
    }
}
