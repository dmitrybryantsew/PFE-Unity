using System;
using System.Collections.Generic;
using UnityEngine;
using PFE.Core.Messages;
using PFE.Core.Rng;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Systems.Campaign;
using PFE.Systems.Combat;
using PFE.Systems.Effects;
using PFE.Systems.Loot;
using PFE.Systems.Items;
using PFE.Systems.RPG.Data;
using PFE.Systems.Weapons;
using PFE.Sim.RPG;

namespace PFE.Systems.RPG
{
    /// <summary>
    /// Core RPG character stats system.
    /// Based on AS3 Pers.as, UnitPlayer.as, and AllData.as.
    /// 
    /// Bridges the RPG progression system with combat UnitStats:
    /// - 16 skills (13 regular capped at 20 + 3 post-game capped at 100)
    /// - 84 perks across 15 categories with prerequisites
    /// - Level-based progression (XP curve, skill points, perk points)
    /// - 5-zone internal organ health (Head, Torso, Legs, Blood, Mana) and trauma stages
    /// - Direct reactive bridge to UnitStats
    /// - Universal AS3 <sk> modifier evaluation via StatModifierApplier
    /// </summary>
    public class CharacterStats : MonoBehaviour, Data.ICharacterStats, IWeaponStatSource, IManaSource, ILootPersFlags,
        PFE.Systems.Inventory.IInventoryMassCaps
    {
        [Header("Base Stats")]
        [SerializeField] private int level = 1;
        [SerializeField] private int xp = 0;
        [SerializeField] private int skillPoints = 0;
        [SerializeField] private int perkPoints = 0;
        [SerializeField] private int perkPointsExtra = 0;

        [Header("Skill Data")]
        [SerializeField] private LevelCurve levelCurve;

        [Header("Definitions")]
        [SerializeField] private SkillDefinitionDatabase skillDatabase;

        // The oracle's exact skill set: 16 ids, seeded from AllData.d.skill (Pers.as:518-533).
        //
        // `life` and `spirit` are NOT skills. They are <perk> entries (AllData.as:5802, :5806)
        // with their own PerkDefinition assets, and they run through the perk channel
        // (SetPerkRank -> RecalculateStats -> GetPerk). Listing them here made GetAllSkillIds()
        // hand 18 ids to every UI, seeded two phantom skillLevels entries, and let the F2 skill
        // sliders advertise a cap the clamp could never reach (IsSkillPost is false for them, so
        // SetSkillLevel clamped to 20 while the header said 100).
        private static readonly string[] AllSkillIds = new string[]
        {
            "tele", "melee", "smallguns", "energy", "explosives", "magic",
            "repair", "medic", "lockpick", "science", "sneak", "barter", "survival",
            "attack", "defense", "knowl"
        };

        public static readonly int[] PostSkTab = new int[] { 5, 11, 18, 26, 35, 45, 56, 68, 82, 100 };

        // Skill levels: skillId -> points
        private readonly Dictionary<string, int> skillLevels = new Dictionary<string, int>();

        // Perk ranks: perkId -> rank
        private readonly Dictionary<string, int> perkRanks = new Dictionary<string, int>();

        /// <summary>
        /// AS3 <c>Pers.addictions</c> (<c>Pers.as:29</c>) — chem id -> accumulated severity, in the same
        /// units as <see cref="ad2"/>/<see cref="ad3"/>.
        ///
        /// <para><b>Empty, and that is the oracle's starting state too</b> — <c>Pers.as:515</c> assigns a
        /// fresh empty array in the constructor and only <c>Invent.usePotion</c> (<c>Invent.as:496-504</c>)
        /// ever writes into it. The port has no chem-use path yet (see
        /// <c>ActiveEffect</c>'s note that the addiction model is unported), so nothing populates this;
        /// the accessor exists so <c>effStr</c> reads the real table rather than a hardcoded 0, and so
        /// the chem path has a destination when it lands.</para>
        /// </summary>
        private readonly Dictionary<string, float> addictions = new Dictionary<string, float>();

        // Weapon skills multipliers: the numeric weapon-skill code (AS3 `<sk tip='weap' id='N'>`,
        // 1..7 = melee/smallguns/repair/energy/explosives/magic/tele) -> multiplier (default 1.0).
        // Keyed by the RAW ATTRIBUTE, exactly as AS3's `weaponSkills[_loc4_.@id]` is — so the key is
        // "2", never "smallguns". See GetWeaponSkillMultiplier for why that distinction bit.
        private readonly Dictionary<string, float> weaponSkills = new Dictionary<string, float>();

        // Damage resistances / vulnerabilities: damageTypeId -> multiplier (default 1.0)
        private readonly Dictionary<int, float> vulnerabilities = new Dictionary<int, float>();

        // UnitStats Bridge
        private UnitStats _unitStats;
        public UnitStats BoundUnitStats => _unitStats;

        // Guards RecalculateStats' own effect replay against re-entrant recomputation.
        private bool _replayingActiveEffects;

        [Header("Derived Vitals")]
        [SerializeField] private float maxHp = 100f;
        [SerializeField] private float inMaxHP = 200f;
        [SerializeField] private float inMaxMana = 400f;
        [SerializeField] private float organMaxHp = 200f;

        /// <summary>
        /// AS3 <c>Unit.maxmana</c> (<c>Unit.as:140</c>, default 1000) — the ceiling of the
        /// <b>magic budget</b>. Serialized fallback used only while no
        /// <see cref="UnitStats"/> is bound; otherwise the live value is
        /// <see cref="UnitStats.MaxMana"/>. See <see cref="MagicMana"/>.
        /// </summary>
        [SerializeField] private float inMaxMagic = 1000f;

        /// <summary>Fallback for <see cref="MagicMana"/> while no <see cref="UnitStats"/> is bound.</summary>
        [SerializeField] private float _magicMana = 1000f;

        // Body parts health (AS3: headHP, torsHP, legsHP, bloodHP, manaHP)
        [HideInInspector] public float headHp = 200f;
        [HideInInspector] public float torsHp = 200f;
        [HideInInspector] public float legsHp = 200f;
        [HideInInspector] public float bloodHp = 200f;
        [SerializeField] private float _manaHp = 400f;

        /// <summary>
        /// AS3 <c>Pers.manaHP</c> (<c>Pers.as:141</c>) — the <b>mana organ</b>, the fifth wound
        /// track alongside <see cref="headHp"/>/<see cref="torsHp"/>/<see cref="legsHp"/>/
        /// <see cref="bloodHp"/>. It is <i>not</i> a spendable pool: it has trauma stages
        /// (<see cref="manaSt"/>) and effectively no regeneration, so it recovers only through
        /// <see cref="HealOrgan"/>.
        ///
        /// <para><b>This used to be a live property over <c>UnitStats.Mana.Value</c>.</b> That
        /// aliasing was wrong: AS3 keeps <c>Pers.manaHP</c> (400) and <c>Unit.mana</c> (1000) as
        /// two separate values with different semantics, and a single pool cannot be both a
        /// regenerating budget and a non-regenerating wound track. See <see cref="MagicMana"/>
        /// for the other half. The setter is deliberately unclamped so that
        /// <see cref="ApplyManaDamage"/> can run AS3's exact floor-then-clamp sequence
        /// (<c>Pers.as:1822-1829</c>).</para>
        /// </summary>
        public float manaHp
        {
            get => _manaHp;
            set => _manaHp = value;
        }

        /// <summary>AS3 <c>Pers.inMaxMana</c> — the organ's ceiling (400), and the denominator of <see cref="manaSt"/>.</summary>
        public float MaxMana => inMaxMana;
        public float maxMana
        {
            get => inMaxMana;
            set => inMaxMana = value;
        }

        // === The magic budget: AS3 Unit.mana / Unit.maxmana ======================
        // Distinct from the organ above. This is the pool the HUD shows, the pool magic
        // spends, the pool teleport pays from, and the only one that regenerates.

        /// <summary>
        /// AS3 <c>Unit.mana</c> (<c>Unit.as:138</c>, default 1000) — the <b>magic budget</b>.
        /// Regenerates every tick via <see cref="TickMana"/>; pays for spellcasting
        /// (<c>WMagic.as:114</c>), teleport (<c>UnitPlayer.as:1712</c>) and the upkeep half of
        /// telekinesis/levitation (<c>UnitPlayer.as:1352</c>).
        /// </summary>
        public float MagicMana
        {
            get => _unitStats != null ? _unitStats.Mana.Value : _magicMana;
            set
            {
                _magicMana = value;
                if (_unitStats != null)
                {
                    _unitStats.Mana.Value = value;
                }
            }
        }

        /// <summary>AS3 <c>Unit.maxmana</c> — the budget's ceiling (1000 by default).</summary>
        public float MaxMagicMana
        {
            get => _unitStats != null ? _unitStats.MaxMana.Value : inMaxMagic;
            set
            {
                inMaxMagic = value;
                if (_unitStats != null)
                {
                    _unitStats.MaxMana.Value = value;
                }
            }
        }

        /// <summary>
        /// The budget as a 0..1 fraction. AS3's HUD shows exactly this: <c>GUI.setMana</c>
        /// (<c>GUI.as:993</c>) prints <c>round(gg.mana / 10) + "%"</c>, and its full-pool
        /// branch tests <c>mana &lt; 995</c> — both only make sense against a ceiling of 1000.
        /// </summary>
        public float MagicManaPercent => MaxMagicMana > 0f ? Mathf.Clamp01(MagicMana / MaxMagicMana) : 0f;

        /// <summary>
        /// AS3 <c>Unit.dmana</c> — the per-frame mana delta, carried across frames because
        /// <c>UnitPlayer.as:1346-1350</c> reads the <i>previous</i> frame's value to build the
        /// idle regen. See <see cref="TickMana"/>.
        ///
        /// <para><b>Initialised to 1, not 0.</b> <c>Unit.as:142</c> declares <c>dmana = 1</c> and
        /// nothing resets it at construction — <c>defaultParams()</c> does not touch it, so a fresh
        /// character's first idle tick computes <c>1 + recMana</c>. Because the carry compounds and
        /// is only cleared inside the upkeep branch, that head start survives forever, so matching it
        /// is free fidelity. It is also never reset by a stat recompute in AS3 — see
        /// <see cref="ResetToDefaults"/>, which does reset it, being the port's "fresh character".</para>
        /// </summary>
        private float _manaDelta = 1f;

        /// <summary>AS3 <c>Unit.dmana</c> read-only view — the HUD's "(Heavy)" check (<c>GUI.as:1004</c>).</summary>
        public float DMana => _manaDelta;

        // Trauma Stages (0 = Healthy, 1 = Minor, 2 = Moderate, 3 = Severe, 4 = Crippled/Fatal)
        [HideInInspector] public int headSt = 0;
        [HideInInspector] public int torsSt = 0;
        [HideInInspector] public int legsSt = 0;
        [HideInInspector] public int bloodSt = 0;
        [HideInInspector] public int manaSt = 0;

        // Organ Minimums & Multipliers
        [HideInInspector] public float headMin = -1f;
        [HideInInspector] public float torsMin = -1f;
        [HideInInspector] public float legsMin = -1f;
        [HideInInspector] public float bloodMin = -1f;
        [HideInInspector] public float manaMin = 0f;
        [HideInInspector] public float organMult = 1.0f;
        [HideInInspector] public float organMultPot = 1.0f;
        [HideInInspector] public float radChild = 0f;

        /// <summary>
        /// AS3 <c>UnitPlayer.radX</c> (<c>UnitPlayer.as:223</c>) — the multiplier applied to every point
        /// of radiation the player absorbs. <b>1 is neutral, 0 is immune, below 1 is resistance.</b>
        ///
        /// <para>Two producers write it, and both are already in the data:</para>
        /// <list type="bullet">
        ///   <item><description>Perk/skill rows — four <c>&lt;sk id='radX' ref='add' v1='-0.2'/&gt;</c>
        ///     entries in <c>AllData.as</c> (plus one <c>vd='-0.05'</c>), applied by
        ///     <see cref="ApplyNamedStat"/> like every other stat.</description></item>
        ///   <item><description>The equipped armour's <c>radVul</c> (<c>Armor.as:250-253</c>,
        ///     <c>1 - @radx</c>), which <c>Pers.setParameters</c> multiplies in
        ///     (<c>Pers.as:2033-2035</c>). That wiring is <b>not</b> done yet — see the radiation
        ///     doc's gap ledger; the field is the destination it needs.</description></item>
        /// </list>
        ///
        /// <para><b>Reset to 1 by <see cref="ResetToDefaults"/>, because the oracle does exactly that</b>
        /// (<c>Pers.as:873</c>, <c>this.gg.radX = 1</c>, inside <c>defaultParams()</c>) — unlike
        /// <see cref="radChild"/>, which <c>defaultParams()</c> never touches.</para>
        /// </summary>
        [HideInInspector] public float radX = 1f;

        /// <summary>
        /// The player's current <c>gg.rad</c>, for the Rad Child perk's organ-damage scaling
        /// (<c>Pers.as:1675-1678</c>). Null when there is no radiation model — an NPC, or a rig with
        /// no player — and then the perk's factor is 1 rather than a guess.
        /// </summary>
        public System.Func<float> RadiationProvider;

        /// <summary>
        /// AS3 <c>Pers.dieDamage</c> (<c>Pers.as:83</c>) — the fraction of max organ HP a
        /// forced-fatal hit deals. AS3 scales it by difficulty (0.15 / 0.25 / 0 on the easier
        /// settings, <c>:766-826</c>); 0.25 is the normal-difficulty default.
        /// </summary>
        [HideInInspector] public float dieDamage = 0.25f;

        // Combat Stats (AS3 Pers.as / Unit.as)
        [HideInInspector] public float allDamMult = 1.0f;
        [HideInInspector] public float allVulnerMult = 1.0f;
        [HideInInspector] public float critCh = 0.05f;
        [HideInInspector] public float critDamMult = 2.0f;

        /// <summary>
        /// AS3 <c>Pers.satsMult</c> (<c>Pers.as:301</c>, 1) — the <b>S.A.T.S. action-point cost</b>
        /// multiplier. <c>Weapon.setPers</c> does <i>not</i> copy it onto the weapon; the cost is
        /// computed at read time as <c>satsCons * consMult / skillConf * satsMult</c>
        /// (<c>PipPage.as:568</c>, <c>Sats.as:241</c>). The <c>mathlogic</c> perk lowers it to
        /// 0.85 / 0.75 (<c>AllData.as:5626</c>, <c>v0='1' v1='0.85' v2='0.75'</c>).
        ///
        /// <para>Resetting it to 1 is faithful: <c>defaultParams()</c> has no line for it, but it is a
        /// pure <c>&lt;sk&gt;</c> target and the recompute re-applies whatever the held perks give, so a
        /// dropped <c>mathlogic</c> must not leave 0.75 behind — the same reasoning as
        /// <c>reloadMult</c>/<c>recoilMult</c>.</para>
        /// </summary>
        [HideInInspector] public float satsMult = 1f;

        // ── Perk-derived weapon stats (AS3 Pers dynamic members) ───────────────
        //
        // AS3's Pers is a dynamic object: `setSkillParam` writes ANY <sk id='X'> as `pers.X`
        // (Pers.as:1522-1525). Weapon.setPers then reads the ones named `<perk><Suffix>` for each
        // perk family the weapon opts into (Weapon.as:1000-1041):
        //
        //     for each perk in weaponPerks:
        //         if(this.opt[perk])                      // the weapon's own root @perk
        //             precMult  *= pers[perk + "Prec"]
        //             consMult  *= pers[perk + "Cons"]
        //             damMult   *= pers[perk + "Dam"]
        //             speedMult *= pers[perk + "Speed"]
        //             damAdd    += pers[perk + "Det"]
        //             pierAdd   += pers[perk + "Pier"]
        //             critchAdd += pers[perk + "Critch"]
        //             otbrosMult*= pers[perk + "Knock"]
        //             devMult   *= pers[perk + "Dev"]
        //             dopDamage += pers[perk + "Stun"]    (and dopEffect = "stun", dopCh = 1)
        //
        // The port models a fixed field set, so these live in one dictionary keyed by the full statId
        // ("pistolPrec"). Before this existed, every one of them hit ApplyNamedStat's `default:` and
        // was dropped with a warning, so the values were in the perk assets and had no reader.

        /// <summary>
        /// The ten perk families <c>Weapon.setPers</c> loops over (<c>Weapon.as:16</c>). A weapon opts
        /// into exactly one through its root <c>perk</c> attribute — <c>opt</c> is written in exactly
        /// one place, <c>opt[node.@perk] = true</c> (<c>Weapon.as:427</c>), so the loop's
        /// <c>if(this.opt[perk])</c> can only ever be true for that single family.
        /// </summary>
        public static readonly string[] WeaponPerkIds =
        {
            "pistol", "shot", "commando", "rifle", "perf", "laser", "plasma", "pyro", "acute", "stunning",
        };

        /// <summary>
        /// The ten suffixes <c>Weapon.setPers</c> reads off Pers for a perk family
        /// (<c>Weapon.as:1000-1041</c>), in the order the oracle reads them.
        /// </summary>
        public static readonly string[] WeaponPerkSuffixes =
        {
            "Prec", "Cons", "Dam", "Speed", "Det", "Pier", "Critch", "Knock", "Dev", "Stun",
        };

        /// <summary>
        /// AS3 <c>pers[perkId + suffix]</c> — the per-perk weapon stats. Not serialised: it is
        /// rebuilt from the held perks on every <see cref="RecalculateStats"/>.
        /// </summary>
        private readonly Dictionary<string, float> weaponPerkStats = new Dictionary<string, float>();

        /// <summary>
        /// The owner's <c>pers[perkId + suffix]</c>, or <paramref name="fallback"/> when absent —
        /// AS3's <c>hasOwnProperty</c> test folded into one call. <paramref name="fallback"/> is the
        /// AS3 declaration default for the member the caller is computing: <b>1</b> for the
        /// multipliers (<c>precMult</c>/<c>consMult</c>/<c>damMult</c>/<c>speedMult</c>/
        /// <c>otbrosMult</c>/<c>devMult</c>) and <b>0</b> for the adders (<c>damAdd</c>/<c>pierAdd</c>/
        /// <c>critchAdd</c>/<c>dopDamage</c>).
        /// </summary>
        public float WeaponPerkStat(string perkId, string suffix, float fallback)
        {
            if (perkId == null || suffix == null) return fallback;
            return weaponPerkStats.TryGetValue(perkId + suffix, out float v) ? v : fallback;
        }

        /// <summary>Whether the owner carries <c>pers[perkId + suffix]</c> at all (AS3 <c>hasOwnProperty</c>).</summary>
        public bool HasWeaponPerkStat(string perkId, string suffix)
        {
            return perkId != null && suffix != null && weaponPerkStats.ContainsKey(perkId + suffix);
        }

        /// <summary>Whether <paramref name="perkId"/> is one of the ten weapon families (<c>Weapon.weaponPerks</c>).</summary>
        public static bool IsWeaponPerkId(string perkId)
        {
            if (string.IsNullOrEmpty(perkId)) return false;
            foreach (string p in WeaponPerkIds)
                if (p == perkId) return true;
            return false;
        }

        /// <summary>
        /// True when <paramref name="statId"/> is <c>&lt;weaponPerk&gt;&lt;Suffix&gt;</c> for one of the
        /// ten families and ten suffixes above.
        ///
        /// <para><b>The match is prefix-exact, and that is load-bearing.</b> A suffix-only test would
        /// swallow <c>owlDam</c>, <c>petDam</c> and <c>teleSpeed</c> — real AllData statIds that end in
        /// a weapon-perk suffix but whose prefix is not a weapon family — so the prefix must be one of
        /// <see cref="WeaponPerkIds"/> and the remainder must be one of
        /// <see cref="WeaponPerkSuffixes"/> with nothing between them.</para>
        /// </summary>
        private static bool IsWeaponPerkStatId(string statId)
        {
            if (string.IsNullOrEmpty(statId)) return false;

            foreach (string perk in WeaponPerkIds)
            {
                if (statId.Length <= perk.Length || !statId.StartsWith(perk, System.StringComparison.Ordinal))
                    continue;

                string suffix = statId.Substring(perk.Length);
                foreach (string s in WeaponPerkSuffixes)
                    if (s == suffix) return true;
            }

            return false;
        }

        /// <summary>
        /// AS3 <c>Unit.critInvis</c> (<c>Unit.as:322</c>, 0) — the <b>stealth-crit</b> probability,
        /// granted by the sneak skill (<c>AllData.as:5280</c>, <c>vd='0.05'</c> per level).
        ///
        /// <para>Read in <c>Unit.damage():3659-3666</c> as a <i>second</i>, independent crit roll that
        /// runs after the ordinary one, and only when the shooter is not the target's current
        /// look-at (<c>this.celUnit != param3.owner</c>) and the target is not a machine
        /// (<c>!this.doop</c>). It doubles the damage again (<c>param1 *= 2</c>) and contributes
        /// <c>+2</c> to the crit flag, so it stacks on top of a normal crit.</para>
        ///
        /// <para><b>Declared on <c>Unit</c>, not on <c>gg</c>.</b> No <c>defaultParams()</c> line
        /// resets it (<c>Pers.as:842-960</c> has none), so like <c>jammedMult</c> and <c>recyc</c> it
        /// keeps whatever the last <c>&lt;sk&gt;</c> left even after the perk is gone. This port
        /// reproduces that: <see cref="ResetToDefaults"/> does reset it to 0, which diverges from the
        /// oracle's non-reset, and is called out in that method's own note rather than silently
        /// "fixed" here.</para>
        /// </summary>
        [HideInInspector] public float critInvis = 0f;

        /// <summary>
        /// AS3 <c>Pers.desintegr</c> (<c>Pers.as:199</c>, 0) — the <b>disintegration</b> probability,
        /// granted by the level-15 <c>desintegr</c> perk (<c>AllData.as:5497-5500</c>,
        /// <c>v0='0' v1='0.05'</c>).
        ///
        /// <para>It is not a crit: it is an <b>overkill</b> proc. <c>Unit.damage():3671-3677</c> fires
        /// it only for <c>D_LASER</c>/<c>D_PLASMA</c>, only against a target whose current HP is at
        /// most ten times the damage about to be dealt (<c>this.hp &lt;= param1 * 10</c>), and then
        /// multiplies the damage by <b>12</b>. That threshold is what makes it a finisher rather than
        /// a damage buff — it can only ever turn an already-surviving-by-a-hair target into ash.</para>
        ///
        /// <para><b>Declared on <c>Pers</c> as a bare field, not on <c>gg</c></b> — which is why
        /// <c>setSkillParam</c> writes it through its generic <c>hasOwnProperty</c> branch rather than
        /// a dedicated one, and why nothing in <c>defaultParams()</c> resets it. AS3 copies it onto the
        /// weapon at <c>Weapon.setPers</c> (<c>Weapon.as:967-970</c>) and from there onto the bullet
        /// (<c>:1525-1527</c>, gated on the perk actually being held — <c>if(param2.desintegr &gt; 0)</c>
        /// only copies <i>upward</i>, so a weapon never loses a value it already had).</para>
        /// </summary>
        [HideInInspector] public float desintegr = 0f;
        [HideInInspector] public float dexter = 1.0f;
        [HideInInspector] public float dodgePlus = 0f;
        /// <summary>
        /// AS3 <c>Pers.dexterNoArmor</c> (<c>Pers.as:375</c>, <c>0.25</c>) — the standing evasion
        /// added to both <c>dexter</c> and <c>dodgePlus</c> when no armour is worn
        /// (<c>Pers.as:2216-2219</c>).
        /// </summary>
        [HideInInspector] public float dexterNoArmor = 0.25f;
        [HideInInspector] public float skin = 0.0f;
        [HideInInspector] public float meleeDamMult = 1.0f;
        [HideInInspector] public float meleeSpdMult = 1.0f;
        [HideInInspector] public float gunsDamMult = 1.0f;
        [HideInInspector] public float spellsDamMult = 1.0f;
        [HideInInspector] public float punchDamMult = 1.0f;

        // Mobility & Physics Stats
        [HideInInspector] public float allSpeedMult = 1.0f;
        [HideInInspector] public float allPrecMult = 1.0f;

        /// <summary>
        /// AS3 <c>Unit.precMultCont</c> (<c>Unit.as:328</c>, default <b>1</b>; reset to 1 by
        /// <c>Pers.defaultParams</c>, <c>Pers.as:886</c>) — the <b>status</b> accuracy multiplier.
        /// Written only by effect rows (<c>&lt;sk id='precMultCont' ref='mult'&gt;</c>):
        /// blindness 0.4, contusion 0.8, drunk 0.9/0.8/0.5/0.2, weak 0.5.
        ///
        /// <para><b>Separate from <see cref="PrecisionMultiplier"/> on purpose.</b> AS3 applies this
        /// inside the base <c>Weapon.resultPrec</c> (<c>Weapon.as:1634</c>) beside the owner's
        /// <c>precMult</c>, but <c>WMagic.resultPrec</c> overrides without it
        /// (<c>WMagic.as:105-108</c>) and <c>WThrow</c> never calls <c>resultPrec</c> at all. Keeping
        /// it as its own channel lets <see cref="DamageContext"/> compose it per weapon class
        /// exactly where the oracle does; folding it into <see cref="PrecisionMultiplier"/> would
        /// wrongly penalise spells and thrown weapons.</para>
        /// </summary>
        [HideInInspector] public float precMultCont = 1.0f;

        /// <summary>
        /// AS3 <c>Pers.runSpeedMult</c> (<c>Pers.as:353</c>, 2) — the run/walk ratio, applied by
        /// <c>setSpeeds</c> (<c>UnitPlayer.as:530</c>) and read by
        /// <c>PlayerLocomotionController.ResolveWalkAndRun</c>.
        ///
        /// <para><b>It replaces the family row's <c>@run</c>, it does not multiply it.</b> The oracle
        /// overwrites <c>runSpeed</c> from the clamped walk speed on every recompute, so a row's own
        /// run value never reaches the player. The <c>potion_speed</c> perk multiplies this by 1.05 per
        /// rank.</para>
        /// </summary>
        [HideInInspector] public float runSpeedMult = 2.0f;

        /// <summary>
        /// AS3 <c>Pers.stamRun</c> (<c>Pers.as:161</c>, 1) — the multiplier on the per-tick stamina
        /// cost of running, dashing and jumping (<c>UnitPlayer.as:1396</c>, <c>:2608</c>,
        /// <c>:2691</c>). The <c>stamina</c> perk sets it to 0.6 and <c>potion_speed</c> lowers it by
        /// 0.05 per rank.
        ///
        /// <para><b>Written but not yet read, and the reason is a missing subsystem, not a missing
        /// call.</b> The oracle's stamina drain is gated on <c>inBattle</c>, which is
        /// <c>World.w.t_battle &gt; 0 || World.w.testBattle</c> (<c>UnitPlayer.as:896</c>) — the port
        /// has no battle timer, so there is no pool to charge and no <c>stam</c> field to charge it
        /// from. Inventing one here would put a resource drain on a state the port cannot compute.
        /// Until the battle timer lands, this row stays inert; it is listed under "stamina" in
        /// <c>docs/RPG_Perk_Wiring_Assessment_2026-10-05.md</c>.</para>
        /// </summary>
        [HideInInspector] public float stamRun = 1.0f;

        /// <summary>AS3 <c>Pers.stamRes</c> (<c>Pers.as:855</c>, 2) — stamina regeneration per tick
        /// (<c>UnitPlayer.as:1404</c>). Same absent-pool caveat as <see cref="stamRun"/>.</summary>
        [HideInInspector] public float stamRes = 2.0f;

        /// <summary>AS3 <c>Pers.maxOd</c> (<c>Pers.as:854</c>, 75) — the <c>action</c> perk's bonus
        /// (<c>AllData.as:…</c>, <c>vd='25'</c>), an AP-style pool the port does not model.</summary>
        [HideInInspector] public float maxOd = 75f;

        /// <summary>
        /// AS3 <c>Pers.modAnalis</c> (<c>Pers.as:407</c>, 0) — the analysis <b>implant</b>, granted by
        /// the <c>mod_analis</c> item's <c>&lt;sk id='modAnalis' v1='1'/&gt;</c>
        /// (<c>AllData.as:4152-4154</c>). It is the only thing that turns the S.A.T.S. hover panel on:
        /// <c>Sats.getUnits</c> builds the level/HP/armour readout only
        /// <c>if(World.w.pers.modAnalis)</c> (<c>Sats.as:503</c>). Without it the mode shows names and
        /// percentages but no stats.
        ///
        /// <para><b>A module, not a perk.</b> The PipBuck's own page gates the same readout on
        /// <c>modAnalis</c> for exactly this reason. Reset to 0 by <see cref="ResetToDefaults"/> because
        /// <c>defaultParams()</c> does (<c>Pers.as:938</c>) — it is a worn implant, and the recompute
        /// re-applies whatever the implant pass carries.</para>
        /// </summary>
        [HideInInspector] public float modAnalis = 0f;

        /// <summary>
        /// AS3 <c>Pers.runPenalty</c> (<c>Pers.as:189</c>) — the accuracy hit for firing while
        /// running. Read at <c>UnitPlayer.as:1185-1187</c> as <c>precMult *= 1 - runPenalty</c>,
        /// applied only when the value is positive <b>and</b> the player is moving faster than
        /// 10 px/tick on either axis.
        ///
        /// <para><b>0.5 is the live default, and it comes from the declaration — not from a
        /// reset.</b> <c>defaultParams()</c> has <i>no</i> line for this field, so the declaration
        /// value survives every recompute. The only other value it can take is <b>0.25</b>, written
        /// by the <c>rungun</c> perk (<c>AllData.as:5516</c>, <c>v0='0.5' v1='0.25'</c>). Contrast
        /// <see cref="recMana"/>, where the declaration is the *unreachable* one; here it is the
        /// live one. See <c>TOPIC_lessons</c> on declaration-defaults.</para>
        /// </summary>
        [HideInInspector] public float runPenalty = 0.5f;

        /// <summary>
        /// AS3 <c>Pers.jumpPenalty</c> (<c>Pers.as:191</c>) — the accuracy hit applied whenever the
        /// player is <b>not</b> on the ground (<c>UnitPlayer.as:1189-1191</c>, gated on
        /// <c>!stay</c>). Note the sense: this is a penalty for *being airborne*, and it fires on
        /// every jump, not only while rising.
        ///
        /// <para>Default <b>0.3</b> from the declaration (no <c>defaultParams()</c> line); the
        /// <c>rungun</c> perk lowers it to <b>0.15</b> (<c>AllData.as:5517</c>).</para>
        /// </summary>
        [HideInInspector] public float jumpPenalty = 0.3f;

        /// <summary>
        /// AS3 <c>Pers.backPenalty</c> (<c>Pers.as:193</c>) — the accuracy hit for firing behind you:
        /// applied when the equipped weapon's facing differs from the body's
        /// (<c>UnitPlayer.as:1197-1199</c>, <c>currentWeapon.storona != storona</c>).
        ///
        /// <para>Default <b>0.4</b> from the declaration; the <c>composure</c> perk lowers it to
        /// <b>0.2</b> (<c>AllData.as:5525</c>).</para>
        /// </summary>
        [HideInInspector] public float backPenalty = 0.4f;

        /// <summary>
        /// AS3 <c>Pers.stayBonus</c> (<c>Pers.as:195</c>) — the accuracy <i>bonus</i> for standing
        /// still: applied as <c>precMult *= 1 + stayBonus</c> when the player is grounded and
        /// nearly stationary (<c>UnitPlayer.as:1193-1195</c>, <c>stay &amp;&amp; |dx| &lt; 1</c>).
        ///
        /// <para>Default <b>0.3</b> from the declaration; the <c>composure</c> perk <i>raises</i> it
        /// to <b>0.45</b> (<c>AllData.as:5526</c>) — the two perks move this and
        /// <see cref="backPenalty"/> in opposite directions, which is why neither may be folded into
        /// the other.</para>
        /// </summary>
        [HideInInspector] public float stayBonus = 0.3f;

        /// <summary>
        /// AS3 <c>Pers.mazilAdd</c> (<c>Pers.as:371</c>) — the "miss radius" bonus, in the same
        /// arbitrary units as <c>Sats</c>' spread model. <c>UnitPlayer.as:1182</c> copies it into
        /// <c>UnitPlayer.mazil</c> every tick; the only consumers are the weapon spread rolls
        /// (<c>Weapon.as:1460</c> for guns, <c>WThrow.as:139</c> for thrown), and <c>Sats.as:343</c>
        /// for the VATS preview.
        ///
        /// <para><b>This is a spread term, not a precision multiplier.</b> It is read here so the
        /// value is live and can be handed to whatever owns spread; the port's launch path does not
        /// yet roll a muzzle angle (see <c>Weapon.as:1460</c>) so nothing consumes it today. Do not
        /// fold it into <c>precMult</c> — that would be a different game.</para>
        ///
        /// <para>Default <b>0</b> (declaration and <c>defaultParams()</c> agree). Written by effects:
        /// <c>+5</c>/<c>+15</c> tiers (<c>AllData.as:5865</c>) and <c>+25</c>
        /// (<c>AllData.as:5965</c>).</para>
        /// </summary>
        [HideInInspector] public float mazilAdd = 0.0f;

        // ── the psy-effect control fields (2026-10-28) ────────────────────────────────────────────
        //
        // `horror`, `vote` and `disorient` are the three outcomes of the alicorn's `alipsy` psy bolt
        // (`UnitPlayer.as:3253-3268`). Between them they write exactly the four fields below; until
        // these existed the three `<eff>` rows were imported and had nowhere to land, so applying
        // `horror` degraded aim and left movement untouched — a half-effect that read as working.
        //
        // They live here rather than on the player controller for the same reason `mazilAdd` does:
        // AS3 puts them on `UnitPlayer`, and `Pers.defaultParams()` resets three of the four
        // (`Pers.as:890-892`), i.e. they take part in the reset-then-replay stat pass. A field on a
        // MonoBehaviour would be invisible to that pass and would survive a recompute.

        /// <summary>
        /// AS3 <c>UnitPlayer.runForever</c> (<c>:85</c>) — while <c>&gt; 0</c> the player runs whether
        /// or not the run key is held: <c>isRun = (possRun || stam &gt; 200) &amp;&amp; ctr.keyRun ||
        /// runForever &gt; 0</c> (<c>:2467</c>). Underwater still cancels it (<c>:2468-2471</c>), and
        /// <c>:2839</c> additionally refuses the sit/stay transition while it is set.
        ///
        /// <para>Written by <c>horror</c> (<c>AllData.as:5963</c>, <c>ref='add' v1='1'</c>). Reset by
        /// <c>defaultParams()</c> (<c>Pers.as:890</c>), so the effect's write is replayed by the
        /// stat pass rather than surviving a recompute.</para>
        /// </summary>
        [HideInInspector] public int runForever = 0;

        /// <summary>
        /// AS3 <c>UnitPlayer.zaput</c> (<c>:93</c>) — <c>1</c> swaps the movement keys:
        /// <c>left = zaput ? keyRight : keyLeft</c> and vice versa (<c>:2085-2086</c>).
        ///
        /// <para>Written by <c>disorient</c> (<c>AllData.as:5960</c>). Reset by <c>defaultParams()</c>
        /// (<c>Pers.as:892</c>).</para>
        /// </summary>
        [HideInInspector] public int zaput = 0;

        /// <summary>
        /// AS3 <c>UnitPlayer.attackForever</c> (<c>:207</c>) — while <c>&gt; 0</c> the player cannot
        /// stop attacking. It does not hold the fire key itself; it drives
        /// <see cref="autoAttack"/>, which is what the fire gate actually reads.
        ///
        /// <para>Three read sites: the aim point scatters 5 % of ticks (<c>:1168-1174</c>), the
        /// <see cref="autoAttack"/> toggle below (<c>:1507-1516</c>), and grenade/magic are locked out
        /// (<c>:2186</c>, <c>:2206</c>). Written by <c>vote</c> (<c>AllData.as:5966</c>). Reset by
        /// <c>defaultParams()</c> (<c>Pers.as:891</c>).</para>
        /// </summary>
        [HideInInspector] public int attackForever = 0;

        /// <summary>
        /// AS3 <c>UnitPlayer.autoAttack</c> (<c>:209</c>) — substitutes for holding the attack key:
        /// <c>if((ctr.keyAttack || autoAttack) &amp;&amp; …)</c> (<c>:2318</c>).
        ///
        /// <para><b>Deliberately NOT reset by <c>defaultParams()</c>.</b> AS3 resets the other three
        /// (<c>Pers.as:890-892</c>) but not this one, because it is derived state rather than a
        /// parameter: <c>:1507-1516</c> re-derives it every tick — while <see cref="attackForever"/>
        /// is set it flips at 10 % per tick, and the moment <c>attackForever</c> clears it is forced
        /// back to <c>0</c>. The <c>vote</c> row's <c>&lt;sk id='autoAttack'&gt;</c> write is therefore
        /// an initial value that the next tick may overwrite; the real driver is
        /// <see cref="attackForever"/>.</para>
        /// </summary>
        [HideInInspector] public int autoAttack = 0;

        /// <summary>
        /// The locomotion inputs <see cref="ComputePrecisionMultiplier"/> needs, published by the
        /// movement layer each tick.
        ///
        /// <para><b>Why this is state on <c>CharacterStats</c> rather than a parameter on the shot.</b>
        /// AS3 reads these off the <i>player</i> (<c>UnitPlayer.control()</c>), not off the weapon, and
        /// the four terms are evaluated once per control tick — before the weapon is ever asked to
        /// fire. The port keeps the same ownership: the locomotion layer writes this struct, the RPG
        /// model composes the multiplier, and the weapon layer reads only the composed result. That
        /// way no weapon controller needs a reference to the movement system, which is the same
        /// separation <c>IWeaponStatSource</c> exists to preserve.</para>
        ///
        /// <para><b>Defaults describe a grounded, motionless player</b> — the state AS3's own
        /// <c>stay = true, dx = 0, dy = 0</c> starts in. That means an un-fed model still produces the
        /// oracle's standing-still multiplier (<c>allPrecMult * (1 + stayBonus)</c>) rather than a
        /// silently different one, and the <c>stayBonus</c> stays visible in the debug readout.</para>
        /// </summary>
        public readonly struct PrecisionState
        {
            /// <summary>AS3 <c>stay</c> — grounded, i.e. not mid-jump.</summary>
            public readonly bool IsGrounded;
            /// <summary>Horizontal speed in tiles/tick (AS3 <c>dx</c>) — the oracle's own unit.</summary>
            public readonly float Dx;
            /// <summary>Vertical speed in tiles/tick (AS3 <c>dy</c>).</summary>
            public readonly float Dy;
            /// <summary>AS3 <c>currentWeapon.storona != storona</c> — weapon faces away from the body.</summary>
            public readonly bool WeaponFacingDiffers;
            /// <summary>AS3 <c>sats.que.length != 0 || lurked</c> — skips all four situational terms.</summary>
            public readonly bool SuppressSituational;

            public PrecisionState(bool isGrounded, float dx, float dy, bool weaponFacingDiffers,
                                  bool suppressSituational = false)
            {
                IsGrounded          = isGrounded;
                Dx                  = dx;
                Dy                  = dy;
                WeaponFacingDiffers = weaponFacingDiffers;
                SuppressSituational = suppressSituational;
            }

            /// <summary>A grounded, motionless player facing the same way as the weapon.</summary>
            public static PrecisionState Standing => new PrecisionState(true, 0f, 0f, false);
        }

        private PrecisionState _precisionState = PrecisionState.Standing;

        /// <summary>
        /// The latest locomotion state, written by the movement layer. See <see cref="PrecisionState"/>.
        /// </summary>
        public PrecisionState CurrentPrecisionState
        {
            get => _precisionState;
            set => _precisionState = value;
        }

        /// <summary>
        /// The composed precision multiplier for the current locomotion state — AS3's
        /// <c>owner.precMult</c> at fire time. This is what a shot should carry into
        /// <c>DamageContext.PrecisionMultiplier</c>.
        /// </summary>
        public float PrecisionMultiplier => ComputePrecisionMultiplier(
            _precisionState.IsGrounded, _precisionState.Dx, _precisionState.Dy,
            _precisionState.WeaponFacingDiffers, _precisionState.SuppressSituational);

        /// <summary>
        /// AS3 <c>Pers.recMana</c> — the magic budget's per-tick regeneration, added to the
        /// carried <c>dmana</c> (see <see cref="TickMana"/>).
        ///
        /// <para><b>0.025, and the declaration lies.</b> <c>Pers.as:231</c> declares
        /// <c>recMana = 0.012</c>, but <c>defaultParams()</c> (<c>:855</c>) immediately overwrites it
        /// with <c>0.025</c>, and <c>setParameters()</c> (<c>:2164</c>) calls <c>defaultParams()</c> on
        /// every stat recompute. No <c>&lt;sk id='recMana'&gt;</c> exists anywhere in AllData, so
        /// <b>0.025 is the value the shipped game always uses</b> and 0.012 is unreachable.
        /// (<c>recManaMin</c>, by contrast, <i>is</i> written by three skills — 0.75/2/5.)</para>
        ///
        /// <para>This port was briefly set to 0.012 during the 2026-10-02 pool split, by reading the
        /// declaration and stopping there. That is the mirror of this project's usual failure: not a
        /// value that went stale, but a value that was never live. When porting a field, grep for what
        /// <i>writes</i> it as well as what reads it.</para>
        /// </summary>
        [HideInInspector] public float recMana = 0.025f;
        /// <summary>AS3 <c>Pers.recManaMin</c> (<c>Pers.as:229</c>, 0) — the regen floor.</summary>
        [HideInInspector] public float recManaMin = 0f;
        /// <summary>AS3 <c>Pers.shtrManaRes</c> (<c>Pers.as:367</c>, 1) — scales both the regen and its floor.</summary>
        [HideInInspector] public float shtrManaRes = 1f;
        /// <summary>
        /// AS3 <c>Pers.manaHPRes</c> (<c>Pers.as:151</c>, 0.1) — the per-frame top-up of the mana
        /// ORGAN, applied only while <c>manaHP &lt; manaMin</c> (<c>UnitPlayer.as:1357-1359</c>).
        /// With the default <c>manaMin</c> of 0 this never fires, which is why the organ
        /// effectively does not regenerate.
        /// </summary>
        [HideInInspector] public float manaHPRes = 0.1f;
        /// <summary>AS3 <c>Pers.portMana</c> (<c>Pers.as:437</c>, 25) — teleport's cost, scaled by <see cref="allDManaMult"/>.</summary>
        [HideInInspector] public float portMana = 25f;
        /// <summary>AS3 <c>Pers.teleMana</c> (<c>Pers.as:87</c>, 1) — scales how much the upkeep wounds the ORGAN.</summary>
        [HideInInspector] public float teleMana = 1f;
        /// <summary>AS3 <c>Pers.teleManaMult</c> (<c>Pers.as:215</c>, 0.04) — the organ-wound multiplier for upkeep.</summary>
        [HideInInspector] public float teleManaMult = 0.04f;
        /// <summary>AS3 <c>Pers.alicornRunMana</c> (<c>Pers.as:469</c>, 5) — the alicorn flight-run drain on the budget.</summary>
        [HideInInspector] public float alicornRunMana = 5f;

        // ---------------------------------------------------------------------------------------
        // The twelve ids that used to fall through ApplyNamedStat's default arm.
        //
        // All twelve are real `Pers` fields — `Pers` is declared `dynamic` (Pers.as:8), so AS3's
        // `this[id] = _loc5_` (Pers.as:1522-1525) lands on the object even for a name it never
        // declares, and every one of them is read back by name somewhere in the oracle. The port
        // had a field for none of them, so `ApplyNamedStat` dropped the modifier and warned once per
        // instance — which, because a fresh CharacterStats is built per test, failed every RPG test
        // that calls Initialize(). Fields first, then the switch cases, then the resets.
        //
        // Where the consumer is not ported yet the field is still the right landing place: the value
        // is what AS3's Pers would hold, TrackFactor already records it, and the consumer reads it
        // when it arrives instead of having to re-derive it from AllData.
        // ---------------------------------------------------------------------------------------

        /// <summary>
        /// AS3 <c>Pers.visiTrap</c> (<c>Pers.as:205</c>, no initialiser → 0) — how far the player
        /// sees traps. Read at <c>UnitPlayer.as:2957</c>. The explosives skill sets it
        /// (<c>AllData.as:5241</c>, <c>v0='1' vd='0.4'</c>) and a perk multiplies it
        /// (<c>AllData.as:6172</c>, <c>ref='mult' v1='10'</c>).
        /// </summary>
        [HideInInspector] public float visiTrap = 0f;
        /// <summary>
        /// AS3 <c>Pers.unitLevitMult</c> (<c>Pers.as:243</c>, 1) — scales the levit budget of a unit
        /// the player is dragging; <c>UnitPlayer.as:1265</c> compares <c>levit_r</c> against
        /// <c>levit_max * unitLevitMult</c>. Set by the tele skill (<c>AllData.as:5216</c>).
        /// </summary>
        [HideInInspector] public float unitLevitMult = 1f;
        /// <summary>
        /// AS3 <c>Pers.teleEnemy</c> (<c>Pers.as:245</c>, 60) — the levit a telekinetically thrown
        /// <i>unit</i> gets, halved outside tier 2 (<c>UnitAlicorn.as:1184</c>); the boss uses it
        /// unhalved (<c>UnitBossAlicorn.as:635</c>). Set by the tele skill (<c>AllData.as:5220</c>)
        /// and multiplied by a perk (<c>AllData.as:6311</c>, <c>ref='mult' v1='0.1'</c>).
        /// </summary>
        [HideInInspector] public float teleEnemy = 60f;
        /// <summary>
        /// AS3 <c>UnitPlayer.teleSpeed</c> (<c>UnitPlayer.as:57</c>, 8) — <b>stored, never read.</b>
        /// The tele skill's <c>&lt;sk id='teleSpeed' v0='8' vd='1.5'/&gt;</c> (<c>AllData.as:5215</c>)
        /// writes <c>pers.teleSpeed</c>, but the drag code reads <c>this.teleSpeed</c> — the
        /// <i>UnitPlayer</i> field — and nothing ever assigns it from Pers. So in the oracle this
        /// modifier is dead data. Kept here because the assignment is real (Pers is dynamic) and the
        /// port should hold what AS3 holds; <see cref="TelekinesisMath.PlayerTeleSpeed"/> stays the
        /// value the drag actually uses.
        /// </summary>
        [HideInInspector] public float teleSpeed = 8f;
        /// <summary>
        /// AS3 <c>UnitPlayer.teleAccel</c> (<c>UnitPlayer.as:59</c>, 1) — dead data for the same
        /// reason as <see cref="teleSpeed"/>: the skill writes <c>pers.teleAccel</c>
        /// (<c>AllData.as:5214</c>), the drag reads the UnitPlayer field.
        /// </summary>
        [HideInInspector] public float teleAccel = 1f;
        /// <summary>
        /// AS3 <c>Pers.medic</c> (<c>Pers.as:261</c>, 0) — the medicine level an item gates on:
        /// <c>Invent.as:179</c> and <c>:351</c> compare a potion's <c>minmed</c> against it, so a
        /// stimpak with <c>minmed='40'</c> needs <c>medic &gt;= 40</c>. Set by the medic skill
        /// (<c>AllData.as:5260</c>, <c>v0='0' vd='1'</c>).
        /// </summary>
        [HideInInspector] public float medic = 0f;
        /// <summary>
        /// AS3 <c>Pers.alicornHeal</c> (<c>Pers.as:461</c>, 2) — the per-tick top-up while in
        /// alicorn mode (<c>UnitPlayer.as:972</c>, <c>hp += pers.alicornHeal</c>). Set by the
        /// alicorn skill (<c>AllData.as:5265</c>).
        /// </summary>
        [HideInInspector] public float alicornHeal = 2f;
        /// <summary>
        /// AS3 <c>Pers.alicornPortMana</c> (<c>Pers.as:465</c>, 500) — the mana a teleport costs in
        /// alicorn mode, and the floor below which teleporting is refused
        /// (<c>UnitPlayer.as:1662</c>, <c>:1685</c>). Set by the alicorn skill
        /// (<c>AllData.as:5270</c>, <c>v0='500' vd='-60'</c>).
        /// </summary>
        [HideInInspector] public float alicornPortMana = 500f;
        /// <summary>
        /// AS3 <c>Pers.alicornFlyMult</c> (<c>Pers.as:471</c>, 1) — multiplies the run speed while
        /// flying (<c>UnitPlayer.as:2506</c>). Set by the tele skill (<c>AllData.as:5223</c>).
        /// </summary>
        [HideInInspector] public float alicornFlyMult = 1f;
        /// <summary>
        /// AS3 <c>Pers.alicornSkin</c> (<c>Pers.as:473</c>, 5) — added to <c>skin</c> by the
        /// alicorn branch of the recompute (<c>Pers.as:2235-2236</c>). Set by the alicorn skill
        /// (<c>AllData.as:5257</c>, <c>v0='10' vd='2'</c>) — the wiki's "Titanium armor (Repair)",
        /// whose damage threshold rises with the Repair tier.
        /// </summary>
        [HideInInspector] public float alicornSkin = 5f;
        /// <summary>
        /// AS3 <c>Pers.alicornDexter</c> (<c>Pers.as:475</c>, 0) — added to <c>dexter</c> by the same
        /// branch (<c>Pers.as:2238-2239</c>). Set by the alicorn skill (<c>AllData.as:5284</c>) —
        /// the wiki's "Shadow veil (Sneak)", 10 % evasion per tier.
        /// </summary>
        [HideInInspector] public float alicornDexter = 0f;
        /// <summary>
        /// AS3 <c>Pers.alicornVulner</c> (<c>Pers.as:477</c>, 0.7) — multiplies
        /// <c>allVulnerMult</c> in the alicorn branch (<c>Pers.as:2241-2242</c>). Set by the alicorn
        /// skill (<c>AllData.as:5291</c>, <c>v0='0.7' vd='-0.04'</c>) — the wiki's "Active defense
        /// (Barter)", 30 % → 50 % external damage resistance.
        /// </summary>
        [HideInInspector] public float alicornVulner = 0.7f;
        /// <summary>
        /// AS3 <c>Pers.alicornManaHeal</c> (<c>Pers.as:463</c>, <b>0.1</b>) — the per-tick magic-organ
        /// top-up while in alicorn mode (<c>UnitPlayer.as:983-989</c>). Unlike its five siblings this
        /// one has no <c>&lt;sk&gt;</c> row in <c>AllData.as</c>, so it is a constant: the armour's
        /// regeneration does not scale with any skill.
        /// </summary>
        [HideInInspector] public float alicornManaHeal = 0.1f;


        // ---------------------------------------------------------------------------------------
        // The twelve perk payload ids that had no destination at all.
        //
        // Same failure class as the block above: `ApplyNamedStat` dropped the modifier and warned
        // once per instance, so eleven of the eighty-four perks silently lost part or all of their
        // payload. Unlike that block these ids are *not* all plain `Pers` members with a reader —
        // some are read by systems the port has not built yet (see each field). The field is still
        // the right landing place: it is what AS3's `Pers` holds, `TrackFactor` records it, and the
        // consumer reads it when it arrives instead of re-deriving it from AllData.
        //
        // Defaults come from the `<sk>` row's `v0`, which is the value AS3 holds *before* the perk
        // (`v0` is the level-0 slot; `v1` is rank 1). That is why `bigsize`'s `bigGunsSlow` starts at
        // 1 and the perk writes 0 — the perk is what removes the slowdown.
        // ---------------------------------------------------------------------------------------

        /// <summary>
        /// AS3 <c>Pers.bigGunsSlow</c> — whether a heavy weapon slows the player down. Default
        /// <b>1</b> (slowed); the <c>bigsize</c> perk sets it to <c>0</c>
        /// (<c>AllData.as</c>, <c>&lt;sk id='bigGunsSlow' v0='1' v1='0'/&gt;</c>).
        ///
        /// <para><b>Applied.</b> <see cref="PFE.Sim.Physics.HeavyWeaponSpeedMath"/> is the consumer,
        /// reached from <c>PlayerLocomotionController.ResolveTargetHorizontalSpeed</c> through its
        /// <c>WeaponMassProvider</c>. The penalty is a <i>running</i> one — AS3's guard is
        /// <c>maxSpeed &gt; walkSpeed</c> — so a walk is never slowed and a player carrying a minigun
        /// still walks normally. See that rule for the boundary tests.</para>
        /// </summary>
        [HideInInspector] public int bigGunsSlow = 1;

        /// <summary>
        /// AS3 <c>Weapon.drotMult</c> (<c>Weapon.as:1094-1145</c>) — a multiplier on the weapon's
        /// rotation step <c>Drot</c>. Default <b>1</b>; <c>bigsize</c> doubles it
        /// (<c>&lt;sk id='drotMult' v0='1' v1='2'/&gt;</c>), which is how a heavy gun is turned
        /// quickly.
        /// </summary>
        [HideInInspector] public float drotMult = 1f;

        /// <summary>
        /// AS3 <c>Pers.grenader</c> — <b>can throw grenades</b>. Default <b>0</b>; the
        /// <c>grenader</c> perk sets it to <c>1</c> (<c>&lt;sk id='grenader' v0='0' v1='1'/&gt;</c>).
        /// Read by <c>WThrow.as:12</c> as the throw count, and seeded from an NPC's
        /// <c>&lt;un grenader&gt;</c> for enemies.
        /// </summary>
        [HideInInspector] public int grenader = 0;

        /// <summary>
        /// AS3 <c>Pers.explRadMult</c> — the explosion <b>radius</b> multiplier. Default <b>1</b>;
        /// the <c>zona</c> perk raises it to <c>1.25</c>
        /// (<c>&lt;sk id='explRadMult' v0='1' v1='1.25'/&gt;</c>).
        /// </summary>
        [HideInInspector] public float explRadMult = 1f;

        /// <summary>
        /// AS3 <c>Pers.sapper</c> — the demolition perk's multiplier. Default <b>1</b>; the
        /// <c>sapper</c> perk raises it to <c>1.25</c>
        /// (<c>&lt;sk id='sapper' v0='1' v1='1.25'/&gt;</c>). <c>WThrow.as:169-173</c> uses
        /// <c>&gt; 1</c> as the "your own mines cannot hurt you" test as well as the damage bonus,
        /// which is why this is a multiplier and not a bool.
        /// </summary>
        [HideInInspector] public float sapper = 1f;

        /// <summary>
        /// AS3 <c>Pers.autoExpl</c> (<c>Pers.as:213</c>, <b>1</b>) — the multiplier on the damage the
        /// player takes from their <b>own</b> explosion. The <c>friendly</c> perk drops it to
        /// <c>0.25</c> (<c>&lt;sk id='autoExpl' v0='1' v1='0.25'/&gt;</c>).
        ///
        /// <para>Read at <c>weapon/Bullet.as:764-786</c>, which the port already models as
        /// <see cref="PFE.Sim.Weapons.FactionRule.ExplosionMultiplier"/>'s <c>autoExpl</c> argument.
        /// Default 1 is therefore "full self-damage", which is the oracle's default, not a gap.</para>
        /// </summary>
        [HideInInspector] public float autoExpl = 1f;

        /// <summary>
        /// AS3 <c>Pers.bitsMult</c> (<c>Pers.as:285</c>, <b>1</b>) — scales <c>bit</c> stacks
        /// (<c>LootGen.as:251</c>). The <c>fortune</c> perk sets 1.5 at rank 1 and 2 at rank 2.
        /// Surfaced to the loot roller through <see cref="PFE.Systems.Loot.ILootPersFlags"/>.
        /// </summary>
        [HideInInspector] public float bitsMult = 1f;

        /// <summary>
        /// AS3 <c>Pers.barahlo</c> — the <c>sparepart</c> perk's "extra components" flag. Default
        /// <b>0</b>; the perk sets <c>1</c> (<c>&lt;sk id='barahlo' v0='0' v1='1'/&gt;</c>). Read by
        /// the <c>wbattle</c> loot branch through <see cref="PFE.Systems.Loot.ILootPersFlags"/>.
        /// </summary>
        [HideInInspector] public int barahlo = 0;

        /// <summary>
        /// AS3 <c>Pers.armorVulner</c> — the multiplier on <b>worn-armour wear</b> from incoming
        /// damage. Default <b>1</b>; the <c>durable</c> perk sets <c>0.8</c>
        /// (<c>&lt;sk id='armorVulner' v0='1' v1='0.8'/&gt;</c>), i.e. armour lasts 25% longer.
        /// Distinct from <see cref="allVulnerMult"/>, which scales <i>health</i> damage.
        /// </summary>
        [HideInInspector] public float armorVulner = 1f;

        /// <summary>
        /// AS3 <c>Pers.himTimeMult</c> — the multiplier on a <c>him</c> drug's <b>duration</b>.
        /// Default <b>1</b>; <c>longtime</c> sets <c>2</c>
        /// (<c>&lt;sk id='himTimeMult' v0='1' v1='2'/&gt;</c>). Only <c>tip == "him"</c> items are
        /// scaled — food and medicine are not.
        /// </summary>
        [HideInInspector] public float himTimeMult = 1f;

        /// <summary>
        /// AS3 <c>Pers.himBadMult</c> — the multiplier on the <b>addiction severity</b> a <c>him</c>
        /// drug rolls. Default <b>1</b>; <c>fightstim</c> sets <c>0.5</c>
        /// (<c>&lt;sk id='himBadMult' v0='1' v1='0.5'/&gt;</c>). Applied next to the difficulty term
        /// (<c>Invent.as:467-500</c>).
        /// </summary>
        [HideInInspector] public float himBadMult = 1f;


        [HideInInspector] public int isDJ = 0;
        [HideInInspector] public int levitOn = 0;
        [HideInInspector] public float levitDMana = 5.0f;
        [HideInInspector] public float levitDManaUp = 20.0f;
        [HideInInspector] public int portPoss = 0;
        [HideInInspector] public int spellsPoss = 1;

        // Skill & Interaction Stats
        [HideInInspector] public int lockPick = 0;
        [HideInInspector] public int possLockPick = 0;
        [HideInInspector] public int lockPickTime = 30;
        /// <summary>
        /// AS3 <c>Pers.unlockMaster</c> (<c>Pers.as:281</c>, 0) — the effective lockpick level at
        /// which a physical lock opens outright. Read by <c>Pers.getLockMaster(1)</c>
        /// (<c>Pers.as:2356</c>); compared against a container's <c>lockLevel</c> in
        /// <c>GUI.as:1379</c> and <c>UnitPlayer.as:1975</c>. Granted by perks (<c>ref='add'</c>,
        /// <c>AllData.as:6034</c>). Unlike <c>lockPick</c>, it ignores the raw skill.
        /// </summary>
        [HideInInspector] public int unlockMaster = 0;
        /// <summary>
        /// AS3 <c>Pers.lockAtt</c> (<c>Pers.as:287</c>, <b>1</b>) — a multiplier on the progress
        /// dealt per lockpicking attempt (<c>Interact.as:1083</c>). <b>Drawback-shaped:</b> higher
        /// deals more lock damage (i.e. fails faster). Granted by the lockpick skill
        /// (<c>AllData.as:5588</c> is <c>pinBreak</c>; see that field for the sibling shape).
        /// </summary>
        [HideInInspector] public float lockAtt = 1f;
        /// <summary>
        /// AS3 <c>Pers.pinBreak</c> (<c>Pers.as:289</c>, <b>1</b>) — probability that a failed
        /// attempt snaps the bobby pin instead of merely failing (<c>Interact.as:1073</c>:
        /// <c>pinBreak &gt;= 1 || random() &lt; pinBreak</c> — so <b>1 means always break</b>).
        /// Default 1 is therefore "always breaks"; the lockpick skill lowers it
        /// (<c>AllData.as:5588</c>, <c>v0='1' v1='0.5'</c>).
        /// </summary>
        [HideInInspector] public float pinBreak = 1f;
        [HideInInspector] public int hacker = 0;
        [HideInInspector] public int hackerMaster = 0;
        /// <summary>
        /// AS3 <c>Pers.hackAtt</c> (<c>Pers.as:299</c>, <b>3</b>) — the number of attempts a
        /// terminal grants before it locks out (<c>Interact.as:1114</c> seeds the container's own
        /// <c>lockAtt</c> from this). Granted by the hacker skill (<c>AllData.as:5608</c>,
        /// <c>v0='3' v1='5'</c>).
        /// </summary>
        [HideInInspector] public int hackAtt = 3;
        /// <summary>
        /// AS3 <c>Pers.security</c> (<c>Pers.as:303</c>, <b>0</b>) — the <b>mode</b> a
        /// <c>hack_robot</c> terminal passes to every unit in the room
        /// (<c>Interact.as:1585</c>: <c>unit.hack(World.w.pers.security)</c>).
        ///
        /// <para><b>It is a mode, not a level.</b> <c>UnitTurret.hack(0)</c> shuts the turret
        /// <i>off</i>; <c>1</c>/<c>2</c> reprogram it to the player
        /// (<c>UnitTurret.as:385-414</c>). The <c>security</c> perk is what moves it from 0 to 1
        /// (<c>AllData.as:5619-5623</c>: <c>&lt;sk id='security' v0='0' v1='1'/&gt;</c>), so the same
        /// terminal is a switch before that perk and a recruitment tool after it.</para>
        ///
        /// <para><b>Missing until now.</b> The field was absent from the port, so
        /// <c>SecurityRuntime.HackUnitsInRoom</c> had no number to pass and the <c>security</c> perk's
        /// <c>&lt;sk&gt;</c> row had nowhere to land.</para>
        /// </summary>
        [HideInInspector] public int security = 0;
        [HideInInspector] public int repair = 0;
        [HideInInspector] public int rep = 0;

        public int Reputation => rep;

        public void AddReputation(int amount)
        {
            rep += amount;
        }

        /// <summary>
        /// AS3 <c>Pers.repairMult</c> (<c>Pers.as:249</c>, <b>0.25</b>) — how much of a component's
        /// worth of durability one repair restores, as a fraction of max hp.
        ///
        /// <para><b>Was declared 1.0 here, which is four times the oracle's number.</b> Nothing read it
        /// until the workbench's repair page landed, so the divergence was invisible; the page prints
        /// <c>rep_eff · 0.25 · repairMult</c> as a percentage, and a weapon repaired four times faster
        /// than the original game is exactly the kind of difference a player notices and a compile
        /// cannot. Raised by <c>&lt;sk ref='mult'&gt;</c> rows, never recomputed from the skill.</para>
        /// </summary>
        [HideInInspector] public float repairMult = 0.25f;

        /// <summary>
        /// AS3 <c>Pers.maxArmorLvl</c> (<c>Pers.as:253</c>, <b>0</b>) — the highest armour upgrade level
        /// the player may reach. Written by the perk row <c>&lt;sk id='maxArmorLvl' v0='0' v1='1'
        /// v2='2'/&gt;</c> (<c>AllData.as:5646</c>) and read only by the workbench's upgrade tab
        /// (<c>PipPageWork.as:166-170</c>), which is why the tab is empty at level 0 — the shipped
        /// behaviour, not a broken list. The field did not exist in the port, so the perk's row had
        /// nowhere to land and the tab could never fill.
        /// </summary>
        [HideInInspector] public int maxArmorLvl = 0;

        /// <summary>
        /// AS3 <c>Pers.potmaster</c> (<c>Pers.as:325</c>, <b>0</b>) — the perk level that doubles a
        /// crafted potion's output (<c>PipPageWork.as:433-436</c>). Read as a boolean, so any level
        /// doubles. Absent from the port until the crafting page needed it.
        /// </summary>
        [HideInInspector] public int potmaster = 0;
        [HideInInspector] public int remine = 0;
        [HideInInspector] public int signal = 0;
        [HideInInspector] public int barterLvl = 0;
        /// <summary>
        /// AS3 <c>Pers.limitBuys</c> (<c>Pers.as:317</c>, <b>1</b>) — multiplies a vendor's
        /// per-item restock cap (<c>Vendor.as:304</c>: <c>lim = ceil(buy.@n * limitBuys)</c>).
        /// The declaration default is 1 and <c>defaultParams()</c> does <b>not</b> reset it, so 1
        /// is the live value; the port previously declared 0, which made every cap
        /// <c>ceil(n * 0) = 0</c> and stopped all restocking.
        /// </summary>
        [HideInInspector] public float limitBuys = 1f;
        /// <summary>
        /// The shared destination for AS3 <c>Pers.capsMult</c> (<c>Pers.as:283</c>, 1, a loot
        /// multiplier — <c>LootGen.as:247</c>) <b>and</b> <c>Pers.barterMult</c>
        /// (<c>Pers.as:313</c>, 1, the vendor price multiplier — <c>PipBuck.as:414</c>). Both
        /// statIds land in this one field (see <c>ApplyNamedStat</c>).
        /// </summary>
        [HideInInspector] public float capsMult = 1.0f;

        /// <summary>
        /// AS3 <c>Pers.difCapsMult</c> (<c>Pers.as:773,787,802,817,834</c>) — the <b>difficulty</b> term on
        /// loot money and bits (<c>LootGen.as:245-252</c>), written by
        /// <c>Pers.setGlobalDif</c> through <see cref="SetGlobalDifficulty"/>.
        ///
        /// <para><b>It is 1 at every difficulty except Super-hard, where it is 0.5.</b> That is Axis A's
        /// only loot effect, and it <i>halves</i> money — the setting does not scale loot quality (that is
        /// <c>locDifLevel</c>/<c>weaponLevel</c>, Axis B). A port that made the setting scale loot quality
        /// would be inventing a feature.</para>
        ///
        /// <para>The field starts at 1 (the oracle's declaration value, <c>Pers.as:773</c>), so a player
        /// who has never had a difficulty applied reads the oracle's own pre-application value rather than
        /// a wrong multiplier.</para>
        /// </summary>
        [HideInInspector] public float difCapsMult = 1.0f;
        [HideInInspector] public float healMult = 0.4f;

        /// <summary>
        /// AS3 <c>Pers.healManaMult</c> (<c>Pers.as:321</c>, default <b>1</b>) — scales a healing item's
        /// mana restore. <c>PipPage.as:794</c> reads it for the <c>healmana</c> line
        /// (<c>Math.round(@hmana * healManaMult)</c>).
        ///
        /// <para><b>Why it is separate from <see cref="healMult"/>.</b> <c>healMult</c> is 0.4 — the
        /// difficulty scalar for <i>health</i> restored — and is applied to <c>@hhp</c>/<c>@hhplong</c>/
        /// <c>@hrad</c>. <c>healManaMult</c> starts at 1 and is applied to <c>@hmana</c> only, and
        /// <c>Pers.defaultParams()</c> resets <c>healMult</c> to 0.4 (<c>Pers.as:915</c>, now mirrored by
        /// <see cref="ResetToDefaults"/>) while never touching <c>healManaMult</c> at all. Reusing one for the other would print every mana potion
        /// at 40% of its declared restore.</para>
        /// </summary>
        [HideInInspector] public float healManaMult = 1.0f;

        [HideInInspector] public float bonusHeal = 0f;

        /// <summary>
        /// AS3 <c>Pers.himLevel</c> (<c>Pers.as:267</c>, default <b>1</b>) — the "chem intensity" stage.
        /// <c>effStr</c> reads it for any effect row carrying <c>him='1'</c>
        /// (<c>PipPage.as:297-300</c>), and <c>Invent</c> stamps it onto an applied effect
        /// (<c>Invent.as:474-476</c>).
        ///
        /// <para><b>Perk-fed, not constant.</b> <c>AllData.as:5679</c> carries
        /// <c>&lt;sk id='himLevel' v0='1' v1='2'/&gt;</c>, so it arrives through
        /// <see cref="ApplyNamedStat"/> like every other named stat; 1 is the declaration value that
        /// applies before any perk.</para>
        /// </summary>
        [HideInInspector] public int himLevel = 1;

        /// <summary>
        /// AS3 <c>Pers.himBadDif</c> (<c>Pers.as:273</c>, default <b>1</b>) — the <b>difficulty</b> half
        /// of the chem-addiction scale, the sibling of <see cref="himBadMult"/>.
        /// </summary>
        /// <remarks>
        /// <para><b>Two multipliers, one product.</b> <c>Invent.as:495</c> reads
        /// <c>… * himBadMult * himBadDif</c>. <see cref="himBadMult"/> is the <c>fightstim</c> perk
        /// (1 → 0.5); this one is <c>Pers.setGlobalDif</c>'s cell — 1 at Very easy/Normal, then 1.3,
        /// 2, 2.5 for Hard/Nightmare/Impossible (<c>Pers.as:773-835</c>). The perk makes chems hook you
        /// <i>less</i>; the difficulty makes them hook you <i>more</i>. Neither replaces the other.</para>
        ///
        /// <para><b>This is the destination <c>PersDifficultyTable.HimBadDif</c> was waiting for.</b>
        /// <c>DifficultyRules</c> records it as "spec only … the port has no destination field for
        /// either yet, so they are carried here so that the day a consumer lands the value is already
        /// correct". <see cref="SetGlobalDifficulty"/> now writes it and
        /// <c>PlayerInventory.RollAddiction</c> reads it, which is that day.</para>
        ///
        /// <para><b>Deliberately NOT in <see cref="ResetToDefaults"/>'s stat re-seed list.</b> It is a
        /// difficulty cell, not a perk target: no <c>&lt;sk&gt;</c> row names it, so a recompute must
        /// not reset it to 1 — that would silently promote every save back to Normal's addiction rate
        /// on the next <c>RecalculateStats</c>. Same reasoning as <c>organMult</c>/<c>dieDamage</c>.</para>
        /// </remarks>
        [HideInInspector] public float himBadDif = 1f;


        /// <summary>
        /// AS3 <c>Pers.ad1</c> (<c>Pers.as:489</c>, default <b>100</b>) — the severity at which the first
        /// addiction warning fires (<c>Invent.as:502-513</c>).
        ///
        /// <para><b>Added with the item-use port, not before it.</b> The two higher thresholds were
        /// already here for the character sheet's effect rows; this one had no reader until
        /// <c>Invent.useItem</c> landed, which is exactly the shape that makes a field look unnecessary
        /// right up until the first chem is used.</para>
        /// </summary>
        [HideInInspector] public int ad1 = 100;

        /// <summary>
        /// AS3 <c>Pers.ad2</c> (<c>Pers.as:491</c>, default <b>250</b>) — the addiction severity at which
        /// a chem's effect steps up to stage 2 (<c>PipPage.as:288</c>, <c>Effect.as:326</c>).
        /// </summary>
        [HideInInspector] public int ad2 = 250;

        /// <summary>
        /// AS3 <c>Pers.admax</c> (<c>Pers.as:495</c>, default <b>750</b>) — the ceiling a chem's severity
        /// is clamped to (<c>Invent.as:498-501</c>). Without it the roll compounds without bound.
        /// </summary>
        [HideInInspector] public int admax = 750;

        /// <summary>
        /// AS3 <c>Pers.ad3</c> (<c>Pers.as:493</c>, default <b>500</b>) — the stage-3 threshold
        /// (<c>PipPage.as:292</c>, <c>Effect.as:330</c>).
        /// </summary>
        [HideInInspector] public int ad3 = 500;
        [HideInInspector] public float reanimHp = 0f;
        [HideInInspector] public float regenFew = 0f;
        [HideInInspector] public float regenMax = 0f;
        [HideInInspector] public float stealthMult = 1.0f;
        [HideInInspector] public float noiseRun = 0f;
        [HideInInspector] public float sneak = 0f;
        [HideInInspector] public float sneakLurk = 0f;
        [HideInInspector] public int eco = 0;
        [HideInInspector] public float kickDestroy = 30f;
        [HideInInspector] public float tormoz = 1.0f;
        [HideInInspector] public float knocked = 1.0f;
        [HideInInspector] public float reloadMult = 1.0f;
        [HideInInspector] public float recoilMult = 1.0f;

        /// <summary>
        /// AS3 <c>Pers.jammedMult</c> (<c>Pers.as:251</c>, 1) — scales the jam and misfire
        /// probabilities (<c>Weapon.as:1429</c>). It is a <b>drawback</b> multiplier: higher means
        /// more jams. Read by <see cref="PFE.Systems.Weapons.IWeaponStatSource"/>.
        /// </summary>
        [HideInInspector] public float jammedMult = 1.0f;

        /// <summary>
        /// AS3 <c>Pers.recyc</c> (<c>Pers.as:201</c>, <b>0</b>) — the chance that firing does not
        /// consume a round, and only for <c>batt</c>/<c>energ</c>/<c>crystal</c> ammo
        /// (<c>Weapon.as:1586</c>). Defaults to 0, i.e. never recycle.
        /// </summary>
        [HideInInspector] public float recyc = 0f;

        /// <summary>
        /// AS3 <c>Pers.meleeRun</c> (<c>Pers.as:175</c>, <b>10</b>) — the melee levitation-run
        /// distance, quadrupled while in the sky (<c>WClub.as:249-252</c>). The melee skill raises it
        /// by 3 per tier (<c>AllData.as:5227</c>: <c>v0='10' vd='3'</c>).
        ///
        /// <para><b>Not reset by <c>defaultParams()</c>.</b> Like <c>jammedMult</c> and
        /// <c>recyc</c>, <c>Pers.as:820-960</c> contains no assignment to it, so a removed melee
        /// skill leaves a stale value behind — that asymmetry is the oracle, and
        /// <see cref="ResetToDefaults"/> reproduces it.</para>
        /// </summary>
        [HideInInspector] public float meleeRun = 10f;

        /// <summary>
        /// AS3 <c>Pers.meleeR</c> (<c>Pers.as:171</c>, <b>100</b>) — the melee reach in Flash pixels:
        /// how far the levitating melee weapon may sit from the hold point (<c>WClub.as:242</c>,
        /// <c>:291</c>). The melee skill raises it by 30 per tier (<c>AllData.as:5226</c>:
        /// <c>v0='100' vd='30'</c>) and the alicorn effect multiplies it by 1.5
        /// (<c>AllData.as:5317</c>).
        ///
        /// <para><b>Not reset by <c>defaultParams()</c></b>, exactly like <c>meleeRun</c> above:
        /// <c>Pers.as:820-960</c> contains no assignment to either, so a removed melee skill leaves
        /// the last value behind.</para>
        /// </summary>
        [HideInInspector] public float meleeR = 100f;
        [HideInInspector] public float jumpdy = 12f;
        [HideInInspector] public float djumpdy = 6f;
        /// <summary>
        /// AS3 <c>Pers.infravis</c> (<c>Pers.as:393</c>, 0) — night vision, set to 1 by
        /// <c>potion_infra</c> (<c>AllData.as:6171</c>) for 30 seconds.
        ///
        /// <para><b>Written, and read by nothing yet — recorded here rather than left to be
        /// rediscovered.</b> The oracle's only reader is <c>Grafon.warShadow()</c>
        /// (<c>Grafon.as:357-369</c>): it swaps the darkness overlay's colour transform to
        /// <c>infraTransform</c> and its blend mode to <c>multiply</c>, i.e. the whole room is tinted
        /// so the player can see in the dark. The port has no <c>visLight</c> sprite at all — its
        /// darkness is a visibility mask composited by <c>RoomBackdropRenderer</c> — so reproducing
        /// this means a tint pass on that composite, not a filter assignment. That is a different
        /// piece of work from the stat plumbing, and a half-tint would be worse than none.</para>
        ///
        /// <para><b>The potion's other half is also short:</b> <c>visiTrap ×10</c> feeds
        /// <c>UnitPlayer.as:2957</c>'s <c>look(…, pers.visiTrap)</c>, and the trap-visibility
        /// perception path is documented as unported in <c>DamagerTrapModule</c>.</para>
        /// </summary>
        [HideInInspector] public int infravis = 0;
        [HideInInspector] public float lastCh = 0f;
        [HideInInspector] public int freel = 0;
        [HideInInspector] public int dropTre = 0;
        /// <summary>
        /// AS3 <c>Pers.upChance</c> (<c>Pers.as:291</c>, 0) — when &gt; 0 the lockpicking roll uses
        /// the better <c>chanceUnlock2</c> table instead of <c>chanceUnlock</c>
        /// (<c>Interact.as:1256</c>). Granted by a skill (<c>AllData.as:4193</c>). Reset to 0 by
        /// <c>defaultParams()</c> (<c>Pers.as:941</c>).
        /// </summary>
        [HideInInspector] public float upChance = 0f;
        [HideInInspector] public int ableFly = 0;
        /// <summary>AS3 <c>Pers.socks</c> (<c>Pers.as:389</c>) — the spoof sock flag, set when the <c>socks</c> armour is worn.</summary>
        [HideInInspector] public bool socks = false;
        [HideInInspector] public float potShad = 0f;

        // ── Five `<sk>` targets the potion effects write that had no destination ─────────────────
        //
        // Every one is authored by an `<eff>` row (the eight potion effects at AllData.as:6148-6200)
        // and every one is applied by the oracle: `Pers.setSkillParam` writes `gg[id]` when the unit
        // owns the property and falls through to a dynamic `this[id]` when it does not
        // (`Pers.as:1525-1575`). The port has no `default` write, so an id with no `case` was dropped
        // and logged — which is what made `potion_shadow` and `potion_swim` inert.
        // Declaration values are `Pers.defaultParams()`'s own (`Pers.as:885-895`, `:917-919`).

        /// <summary>
        /// AS3 <c>Pers.visiMult</c> (<c>Pers.as:305</c>, <b>1</b>) — the armour/perk concealment
        /// multiplier. Scales the demask floor (<c>UnitPlayer.as:1100-1102</c>) and the suspicion a
        /// move contributes (<c>:3124</c>). <c>potion_shadow</c> multiplies it to <b>0</b>, and the
        /// equipped plate folds <c>1 - Armor.sneak</c> into it (<c>Pers.as:2025-2029</c> — see
        /// <see cref="ApplyArmourParameters"/>).
        /// </summary>
        [HideInInspector] public float visiMult = 1f;

        /// <summary>
        /// AS3 <c>gg.showObsInd</c> (<c>UnitPlayer.as:161</c>, reset to <b>false</b> by
        /// <c>Pers.setParameters</c> at <c>:2195</c>) — whether the HUD draws the player's
        /// awareness meter and the <c>(ʘ)</c> "this enemy has noticed you" marker
        /// (<c>GUI.as:973</c>, <c>:1446</c>).
        ///
        /// <para><b>It is a property of the concealment, not a preference.</b> It is cleared at the top
        /// of every param pass and then OR-ed back in by exactly two things: the <c>stealth</c>
        /// effect's <c>&lt;sk id='showObsInd' v0='0' v1='1'/&gt;</c> (<c>AllData.as:5947</c>) and a
        /// worn plate whose <c>&lt;upd&gt;</c> declares <c>@sneak</c>
        /// (<c>Armor.as:269-272</c> → <c>Pers.as:2024</c>). So the meter appears precisely when the
        /// player has a way to be hidden and therefore a reason to watch the budget — never when
        /// unarmoured and uncloaked, where the number would be noise.</para>
        ///
        /// <para>The oracle's field default is <c>true</c>, but <c>setParameters</c> runs before the
        /// first frame and assigns <c>false</c>, so the declaration value is unreachable. Seeded
        /// <c>false</c> here for that reason rather than to match the declaration.</para>
        /// </summary>
        [HideInInspector] public bool showObsInd;

        /// <summary>
        /// AS3 <c>UnitPlayer.atkPoss</c> (<c>UnitPlayer.as:205</c>, <b>1</b>) — "may attack". Reset by
        /// <c>Pers.defaultParams</c> (<c>Pers.as:889</c>), which is what makes it transient:
        /// <c>potion_shadow</c>/<c>potion_rat</c> assign 0 for their duration and the next recompute
        /// restores it. Read by the throw and spell gates (<c>UnitPlayer.as:2186</c>, <c>:2206</c>)
        /// and by <c>Spell.as:203</c>.
        /// </summary>
        [HideInInspector] public int atkPoss = 1;

        /// <summary>
        /// AS3 <c>Pers.h2oPlav</c> (<c>Pers.as:159</c>, <b>1</b>) — breath spent per frame of
        /// swimming (<c>UnitPlayer.as:1367</c>: <c>h2o -= pers.h2oPlav</c>). <c>potion_swim</c>
        /// multiplies it to <b>0</b>, i.e. no drowning.
        /// </summary>
        [HideInInspector] public float h2oPlav = 1f;

        /// <summary>
        /// AS3 <c>Pers.speedPlavMult</c> (<c>Pers.as:357</c>, <b>1</b>) — the swim speed and swim
        /// impulse multiplier (<c>UnitPlayer.as:2486</c>, <c>:2498</c>, <c>:2702</c>).
        /// <c>potion_swim</c> doubles it.
        /// </summary>
        [HideInInspector] public float speedPlavMult = 1f;

        /// <summary>
        /// AS3 <c>UnitPlayer.ddyPlav</c> (<c>Unit.as:246</c>, <b>1</b>) — the gravity scale applied
        /// while swimming: <c>dy += World.ddy * this.ddyPlav</c> (<c>Unit.as:1929</c>,
        /// <c>Box.as:899</c>). <c>potion_swim</c> multiplies it to <b>0</b>, which is what makes a
        /// swimmer weightless instead of merely buoyant.
        ///
        /// <para><b>Why it is not <c>swimGravityScale</c>.</b> That inspector field is the port's
        /// static stand-in for the same product (0.35); this is the per-unit half the oracle
        /// multiplies in. The two compose: the locomotion multiplies its constant by this stat, so
        /// the default 1 leaves today's behaviour untouched and the potion's 0 removes gravity
        /// entirely.</para>
        /// </summary>
        [HideInInspector] public float ddyPlav = 1f;

        /// <summary>
        /// AS3 <c>UnitPlayer.h2o</c> (<c>UnitPlayer.as:87</c>, <b>1000</b>) — the air supply.
        ///
        /// <para><b>Unit-side in the oracle, <c>Pers</c>-side here, deliberately.</b> <c>h2o</c> is
        /// declared on <c>UnitPlayer</c>, not <c>Pers</c>, but it is drained by a <c>Pers</c> stat
        /// (<c>h2oPlav</c>) and reset by <c>Invent.usePotion</c> (<c>Invent.as:302</c>) — so it has
        /// exactly one writer chain and no unit-side reader. <c>CharacterStats</c> already hosts the
        /// other <c>UnitPlayer</c>-declared player-only fields (<c>attackForever</c>,
        /// <c>autoAttack</c>), and putting it here keeps the drain next to the stat that scales it.
        /// </para>
        /// </summary>
        [HideInInspector] public float h2o = PFE.Sim.RPG.BreathRules.MaxBreath;

        /// <summary>
        /// AS3 <c>UnitPlayer.healhp</c> (<c>UnitPlayer.as:225</c>, <b>0</b>) — the banked half of a
        /// health potion: <c>heal(amount, 1)</c> is nothing but <c>this.healhp += param1</c>
        /// (<c>UnitPlayer.as:3169</c>), drained one frame at a time by
        /// <c>UnitPlayer.as:953-962</c>.
        ///
        /// <para><b>This field was missing, and its absence was visible.</b> <c>Invent.usePotion</c>
        /// calls <c>heal(hhp, 0)</c> then <c>heal(hhplong, 1)</c> (<c>Invent.as:408-409</c>); the port
        /// had no bank, so <c>PlayerInventory</c> summed both halves into a single <c>Heal()</c>. A
        /// <c>pot1</c> therefore paid its 16 + 24 in one frame instead of 16 now and 24 over the next
        /// ten seconds — and, worse, a dose drunk near full health lost the whole timed half to the
        /// ceiling clamp instead of banking it. The drain is
        /// <see cref="PFE.Sim.RPG.HealOverTimeRules.Step"/>; the tick is
        /// <see cref="TickHealthRegen"/>.</para>
        ///
        /// <para><b>Unit-side in the oracle, <c>Pers</c>-side here</b> — the same call the neighbouring
        /// <see cref="h2o"/> makes: it is declared on <c>UnitPlayer</c>, but every writer and reader is
        /// <c>Pers</c>-scaled (<c>healMult</c>, <c>metaMult</c>), and <c>CharacterStats</c> already hosts
        /// the other <c>UnitPlayer</c>-declared player-only fields.</para>
        ///
        /// <para><b>Not saved, and cleared on death.</b> The oracle never persists it (it is absent from
        /// <c>Pers.save</c> and <c>UnitPlayer</c>'s save block) and zeroes it on every state change
        /// (<c>UnitPlayer.as:3427</c>, <c>this.healhp = shithp = 0</c>). <see cref="TickHealthRegen"/>
        /// reproduces the death half of that: a corpse's bank is dropped rather than paid out on
        /// respawn.</para>
        /// </summary>
        [HideInInspector] public float healHp = 0f;

        /// <summary>
        /// AS3 <c>Pers.metaMult</c> (<c>Pers.as:265</c>, <b>1</b>) — the chem/metabolism multiplier that
        /// speeds a banked potion heal (<c>UnitPlayer.as:955-956</c>:
        /// <c>healMult / 5 * metaMult</c>).
        ///
        /// <para><b>Separate from <see cref="healMult"/>, and it must stay separate.</b>
        /// <c>healMult</c> (0.4) scales <i>how much</i> a potion restores and is applied when the dose is
        /// drunk; <c>metaMult</c> (1) scales only <i>how fast</i> the banked half pays out. Three rows
        /// write it: the <c>metabol</c> perk <c>1 → 2.5</c> (<c>AllData.as:5659</c>), the
        /// <c>post_chance</c> effect <c>×10</c> (<c>AllData.as:6188</c>) and <c>f_apie</c> <c>+1.5</c>
        /// (<c>AllData.as:6325</c>). Folding it into <c>healMult</c> would make the metabolism perk
        /// enlarge the instant heal as well, which the oracle never does.</para>
        ///
        /// <para><b>Re-seeded by <see cref="ResetToDefaults"/>, like <see cref="healMult"/>.</b>
        /// <c>Pers.as:912</c> has <c>this.metaMult = 1</c> inside <c>defaultParams()</c> — the same
        /// function that seeds <c>shitArmor</c> and <c>activateTrap</c> — so a <c>ref='mult'</c> row
        /// that scaled it must be undone on the next recompute or it compounds.</para>
        /// </summary>
        [HideInInspector] public float metaMult = 1f;

        /// <summary>
        /// AS3 <c>Unit.activateTrap</c> (<c>Unit.as:430</c>, <b>2</b>) — whether this unit sets traps
        /// off at all. <c>Pers.defaultParams</c> seeds the player at 2 (<c>Pers.as:893</c>) and
        /// <c>potion_shadow</c>/<c>potion_rat</c> multiply it to <b>0</b> — the "walks over mines
        /// without arming them" state (<c>Trap.as:156</c>, <c>Mine.as:315</c>).
        /// </summary>
        [HideInInspector] public int activateTrap = 2;

        // Monster/Target Damage Bonuses
        [HideInInspector] public float pipEmpVulner = 3.0f;
        [HideInInspector] public float damPony = 1.0f;
        [HideInInspector] public float damZombie = 1.0f;
        [HideInInspector] public float damRobot = 1.0f;
        [HideInInspector] public float damInsect = 1.0f;
        [HideInInspector] public float damMonster = 1.0f;
        [HideInInspector] public float damAlicorn = 1.0f;

        // Companion Stats
        [HideInInspector] public float petHP = 50f;
        [HideInInspector] public float petDam = 2.0f;
        [HideInInspector] public float petRes = 30f;
        [HideInInspector] public float petSkin = 0f;
        [HideInInspector] public float petVulner = 1.0f;
        [HideInInspector] public float owlHP = 200f;
        [HideInInspector] public float owlDam = 3.0f;
        [HideInInspector] public float owlSkin = 5.0f;
        [HideInInspector] public float owlVulner = 1.0f;

        /// <summary>
        /// The moon's base HP — AS3 <c>Pers.moonHP</c> (<c>Pers.as:439-459</c>, default <c>70</c>).
        ///
        /// <para><b>This pair was missing.</b> <c>petHP</c>/<c>owlHP</c> were declared with the rest of
        /// the companion block but <c>moonHP</c>/<c>moonDam</c> were not, so the third pet had no stats to
        /// scale and <c>UnitPet.setLevel</c>'s moon arm (<c>:219-222</c>) had nothing to read. Both are
        /// the oracle's own defaults.</para>
        /// </summary>
        [HideInInspector] public float moonHP = 70f;

        /// <summary>The moon's base damage — AS3 <c>Pers.moonDam</c>, default <c>15</c>.</summary>
        [HideInInspector] public float moonDam = 15.0f;

        // Ammo/Inventory limits
        //
        // The five ceilings 63 of the 84 perks raise, and the whole reason `invMassParam()` exists.
        // They are read by GameInventory through IInventoryMassCaps (the Pip-Boy's `allmassN` rows)
        // and by InvMassParam below (the speed tiers).

        /// <summary>AS3 <c>Pers.maxmW</c> (<c>Pers.as:868</c>, 7) — physical weapon weight ceiling.
        /// Three absolute steps of 2 over this cost 1, 2 and 3 penalty points
        /// (<c>Pers.as:2090-2102</c>).</summary>
        [HideInInspector] public float maxmW = 7f;

        /// <summary>AS3 <c>Pers.maxmM</c> (<c>Pers.as:869</c>, 3) — magic weapon ceiling. Every point
        /// over it costs 0.25 of the mana regeneration (<c>Pers.as:2143</c>).</summary>
        [HideInInspector] public float maxmM = 3f;

        /// <summary>
        /// AS3 <c>Pers.maxm1</c> (<c>Pers.as:870</c>, 40) — the usable-item ceiling.
        ///
        /// <para><b>It does NOT slow the player down.</b> <c>invMassParam</c> never compares
        /// <c>mass[1]</c>; this cap gates <c>Invent.damageItems()</c> (<c>Invent.as:1470-1500</c>), the
        /// roll that destroys or drops a carried item when the player jumps while over the limit
        /// (<c>UnitPlayer.as:2703</c>). That function is <b>not ported</b>: it picks a victim from
        /// <c>Invent.eqip</c>, the equipped-item list, which the port's bag does not keep. The row is
        /// live only as a Pip-Boy denominator today, and that is recorded rather than faked.</para>
        /// </summary>
        [HideInInspector] public float maxm1 = 40f;

        /// <summary>AS3 <c>Pers.maxm2</c> (<c>Pers.as:871</c>, 1000) — the ammo ceiling; 100 % and
        /// 120 % of it are two penalty points (<c>Pers.as:2104-2110</c>).</summary>
        [HideInInspector] public float maxm2 = 1000f;

        /// <summary>AS3 <c>Pers.maxm3</c> (<c>Pers.as:872</c>, 500) — the stuff ceiling; same two
        /// steps (<c>Pers.as:2112-2118</c>).</summary>
        [HideInInspector] public float maxm3 = 500f;

        // ── Carry weight, the SIX fields invMassParam() writes (Pers.as:2077-2150) ───────────────
        //
        // None of these is a <sk> target: a perk reaches them indirectly, by raising one of the
        // maxm* caps above, and InvMassParam() turns the current mass into a movement penalty. They
        // are declared here rather than on the unit because AS3 writes them on `gg` from `Pers` —
        // the same object boundary this class already straddles for `jumpdy`.
        //
        // `shtrManaRes` is the sixth and already lives above with the mana economy, because its
        // reader (TickMana) predates this port.

        /// <summary>AS3 <c>Pers.maxSpeed</c> (<c>Pers.as:2079</c>, 100) — the ceiling
        /// <c>setSpeeds</c> clamps the walk and run speeds to. 100 is "uncapped" for a pony that
        /// walks at 4; 7 / 3.5 / 0 are the three overload tiers.</summary>
        [HideInInspector] public float maxSpeed = 100f;

        /// <summary>AS3 <c>Pers.accelMult</c> (<c>Pers.as:2080</c>, 1) — scales acceleration only
        /// (<c>UnitPlayer.as:2456</c>), never the top speed.</summary>
        [HideInInspector] public float accelMult = 1f;

        /// <summary>AS3 <c>Pers.speedShtr</c> (<c>Pers.as:2081</c>, 0..7) — how many mass thresholds
        /// are exceeded. 0..2 tune the speed, 3+ is the "you cannot walk" tier; the Pip-Boy prints
        /// the raw count (<c>PipPageInfo.as:405-419</c>) and the travel ladder refuses a land on
        /// <c>&gt;= 3</c> (<c>Game.as:431</c>).</summary>
        [HideInInspector] public int speedShtr = 0;

        /// <summary>AS3 <c>Pers.jumpMult</c> (<c>Pers.as:2082</c>, 1) — multiplies both jump
        /// impulses (<c>UnitPlayer.as:2725</c>, <c>:2755</c>).</summary>
        [HideInInspector] public float jumpMult = 1f;

        /// <summary>AS3 <c>gg.noStairs</c> (<c>Pers.as:2085</c>, false) — the overloaded tier takes
        /// the ladder away (<c>UnitPlayer.as:2839</c>, <c>:2864</c>, <c>:2931</c>).</summary>
        [HideInInspector] public bool noStairs = false;

        // Telekinesis Stats (AS3: Pers.as & AllData.as)
        [HideInInspector] public float maxTeleMassa = 0.6f;
        [HideInInspector] public float teleDist = 360000f;
        [HideInInspector] public float telePorog = 0.1f;
        [HideInInspector] public float teleMult = 2.2f;
        [HideInInspector] public float throwForce = 0.0f;
        [HideInInspector] public float throwDmagic = 200f;
        [HideInInspector] public float throwDmanaMult = 0.05f;
        [HideInInspector] public float throwDmana = 250f;
        [HideInInspector] public float allDManaMult = 1.0f;
        [HideInInspector] public int telemaster = 0;
        [HideInInspector] public float warlockDManaMult = 1.0f;

        // ── Spell-system stats ───────────────────────────────────────────────────────────────────
        //
        // The four fields the supportive-spell path (Spell.as) reads off its owner and Pers. Each is a
        // real statId in the content (magic.asset / tele.asset / science.asset / f_borsch.asset), so
        // before these existed ApplyNamedStat fell through to the `default:` branch and warned
        // "no destination in ApplyNamedStat" — a measured gap, not a hypothetical one.
        //
        // NOTE — deliberately NOT in ResetToDefaults. AS3's defaultParams() resets allDManaMult and
        // warlockDManaMult (Pers.as:902-903) but does NOT touch any of these four; their base value is
        // handled by the modifier engine's v0/vd mechanism (e.g. `<sk id='spellDown' v0='1' vd='-0.1'/>`,
        // AllData.as:5247). Adding a reset here would diverge from the oracle. Cited so a later pass
        // does not "tidy" them in.

        /// <summary>
        /// AS3 <c>Unit.spellPower</c> (<c>Unit.as:316</c>, default 1) — the magnitude multiplier every
        /// spell effect uses (<c>Spell.as:248</c>, <c>this.power = this.owner.spellPower</c>). Raised
        /// by the <c>magic</c> skill and the <c>borsch</c> food; <c>UnitAlicorn</c> hardcodes 2.
        /// </summary>
        [HideInInspector] public float spellPower = 1.0f;

        /// <summary>
        /// AS3 <c>Pers.spellDown</c> (<c>Pers.as:427</c>, default 1) — scales a spell's cooldown
        /// (<c>Spell.as:284</c>, <c>t_culd = Math.round(culd * spellDown)</c>). Lowered by the
        /// <c>magic</c> skill and the <c>potion_mage</c> effect.
        /// </summary>
        [HideInInspector] public float spellDown = 1.0f;

        /// <summary>
        /// AS3 <c>Pers.telePower</c> (<c>Pers.as:247</c>, default 1) — replaces
        /// <see cref="spellPower"/> for a player casting a teleport spell (<c>Spell.as:249-251</c>).
        /// </summary>
        [HideInInspector] public float telePower = 1.0f;

        /// <summary>
        /// AS3 <c>Pers.alicornShitHP</c> (<c>Pers.as:467</c>, default 2000) — the shield HP
        /// <c>sp_mshit</c> grants while in alicorn mode (<c>Spell.as:314</c>). See
        /// <see cref="PFE.Entities.Units.UnitStats.ShitHp"/> for the shield itself.
        /// </summary>
        [HideInInspector] public float alicornShitHP = 2000.0f;

        // Factor tracking for UI
        [System.Serializable]
        public class StatFactor
        {
            public string sourceId;   // e.g., "oak", "medic"
            public string sourceType; // "skill", "perk", "weap", "stat", "min"
            public float value;
            public float result;      // Final stat value after this factor
        }
        private readonly Dictionary<string, List<StatFactor>> statFactors = new Dictionary<string, List<StatFactor>>(StringComparer.OrdinalIgnoreCase);

        // Events
        public event Action<int> onLevelUp;
        public event Action<string, int> onSkillChanged;
        public event Action<string, int> onPerkAdded;
        public event Action<int, int> onTraumaChanged; // bodyPart (1..5), stage (0..4)
        public event Action<int> onXpAdded;
        public event Action onStatsRecalculated;

        /// <summary>
        /// Raised when an organ reaches zero — AS3's <c>Pers.die()</c> call sites inside
        /// <c>damage()</c>, <c>bloodDamage()</c> and <c>manaDamage()</c>.
        ///
        /// <para>Organ trauma used to be unable to kill: the code clamped the organ to 1 and
        /// returned, so the only death path was <c>UnitStats.CurrentHp</c> reaching 0. AS3 has
        /// both, and the head is the fastest way to die in the oracle (<c>Pers.as:1693-1697</c>).</para>
        /// </summary>
        public event Action onDeath;

        // MessagePipe Publishers (optional / injected)
#pragma warning disable CS0649
        [VContainer.Inject] private MessagePipe.IPublisher<PFE.Core.Messages.XpGainedMessage> _xpPublisher;
        [VContainer.Inject] private MessagePipe.IPublisher<PFE.Core.Messages.LevelUpMessage> _levelUpPublisher;
        [VContainer.Inject] private MessagePipe.IPublisher<PFE.Core.Messages.SkillLevelChangedMessage> _skillPublisher;
        [VContainer.Inject] private MessagePipe.IPublisher<PFE.Core.Messages.PerkAddedMessage> _perkPublisher;
        [VContainer.Inject] private MessagePipe.IPublisher<PFE.Core.Messages.TraumaChangedMessage> _traumaPublisher;
#pragma warning restore CS0649

        private void NotifyTraumaChanged(int bodyPart, int stage)
        {
            onTraumaChanged?.Invoke(bodyPart, stage);
            _traumaPublisher?.Publish(new PFE.Core.Messages.TraumaChangedMessage
            {
                BodyPart = bodyPart,
                Stage = stage
            });
        }

        // Public properties
        public int Level => level;
        public int Xp => xp;
        public int SkillPoints => skillPoints;
        public int PerkPoints => perkPoints;
        public int PerkPointsExtra => perkPointsExtra;
        public float MaxHp => maxHp;
        public float InMaxHP => inMaxHP;
        public float OrganMaxHp => organMaxHp;
        public float AllDamMult => allDamMult;
        public float AllVulnerMult => allVulnerMult;
        public float MaxTeleMassa { get => maxTeleMassa; set { maxTeleMassa = value; BumpDerivedStatsVersion(); } }
        public float TeleDist { get => teleDist; set { teleDist = value; BumpDerivedStatsVersion(); } }
        public float TelePorog { get => telePorog; set { telePorog = value; BumpDerivedStatsVersion(); } }
        public float TeleMult { get => teleMult; set { teleMult = value; BumpDerivedStatsVersion(); } }
        public float ThrowForce { get => throwForce; set { throwForce = value; BumpDerivedStatsVersion(); } }
        public float ThrowDmagic { get => throwDmagic; set { throwDmagic = value; BumpDerivedStatsVersion(); } }
        public float ThrowDmanaMult { get => throwDmanaMult; set { throwDmanaMult = value; BumpDerivedStatsVersion(); } }
        public float AllDManaMult { get => allDManaMult; set { allDManaMult = value; BumpDerivedStatsVersion(); } }
        public int Telemaster { get => telemaster; set { telemaster = value; BumpDerivedStatsVersion(); } }
        public float SpellPower { get => spellPower; set { spellPower = value; BumpDerivedStatsVersion(); } }
        public float SpellDown { get => spellDown; set { spellDown = value; BumpDerivedStatsVersion(); } }
        public float TelePower { get => telePower; set { telePower = value; BumpDerivedStatsVersion(); } }
        public float AlicornShitHp { get => alicornShitHP; set { alicornShitHP = value; BumpDerivedStatsVersion(); } }

        // ── Debug-facing views ────────────────────────────────────────────────
        // The console's `rpg` verb has to answer "is the modifier engine actually running, and from
        // what data?" — which means seeing the *resolved assets* and the live skill/perk tables, not
        // just the derived numbers. Without these the only observable is a final stat value, and a
        // wrong value cannot be told apart from an engine that never ran.

        /// <summary>
        /// The modifier database resolved by <see cref="EnsureResources"/>. <b>Null means
        /// <see cref="RecalculateStats"/> is on the fallback path</b> (<see cref="ApplySkillEffectsFallback"/>),
        /// i.e. the 258 imported AllData.as modifiers are not in use at all.
        /// </summary>
        public SkillDefinitionDatabase SkillDatabase => skillDatabase;

        /// <summary>
        /// XP curve in force; null falls back to defaults.
        ///
        /// <para><b>Usually the asset, sometimes a runtime copy of it.</b> The new-game rules
        /// <c>fastxp</c> and <c>hardskills</c> change <c>xpDelta</c> and the skill points per level
        /// (<c>Pers.as:665-676</c>), and the asset is shared by every run in the process — writing to it
        /// would leak the choice into the next game and dirty the asset in the editor.
        /// <see cref="ApplyRunRules"/> therefore clones it once and this property prefers the clone.
        /// Every reader (the level-up, the HUD bar, the Pip-Buck) goes through here, so none of them
        /// has to know the rules exist.</para>
        /// </summary>
        public LevelCurve Curve => _runtimeCurve != null ? _runtimeCurve : levelCurve;

        /// <summary>The run-adjusted copy of <see cref="levelCurve"/>, or null when the asset already
        /// carries the numbers this run needs. Never serialised; see <see cref="ApplyRunRules"/>.</summary>
        private LevelCurve _runtimeCurve;

        /// <summary>The asset <see cref="_runtimeCurve"/> was cloned from, so a swap of
        /// <see cref="levelCurve"/> (a test, or a future difficulty-specific curve) rebuilds the copy
        /// instead of keeping numbers from the old asset.</summary>
        private LevelCurve _runtimeCurveSource;

        /// <summary>AS3 <c>opt.fastxp</c> — <c>this.xpDelta = 3000</c> (<c>Pers.as:665-668</c>). Kept as
        /// a forwarding constant so existing readers do not have to learn a second name.</summary>
        public const int FastXpDelta = LevelCurveRules.FastXpDelta;

        /// <summary>AS3 <c>opt.hardskills</c> — <c>levelSkAdd = 3</c> (<c>Pers.as:673-676</c>).</summary>
        public const int SlowLearnerSkillPoints = LevelCurveRules.SlowLearnerSkillPoints;

        /// <summary>
        /// Whether <b>this character</b> learns slowly — AS3 <c>Pers.levelSkAdd == 3</c>.
        ///
        /// <para><b>Per character, not per run, and the difference matters in co-op.</b> The other
        /// five new-game checkboxes describe the run the host owns; this one describes the person, and
        /// the oracle agrees — <c>levelSkAdd</c> is a <c>Pers</c> field that travels with a character
        /// save. A client brings its own character, so a host that forced this flag would be rewriting
        /// somebody else's sheet.</para>
        ///
        /// <para><b>The checkbox only seeds it.</b> An unseeded body resolves once from
        /// <see cref="PFE.Systems.Campaign.RunRules.SlowLearner"/> — the menu's choice at creation —
        /// and from then on the value comes from the character sheet: <c>ApplyRpgSaveData</c> on a
        /// load, and the peer's own loadout on a co-op join. Same lazy-resolve idiom as
        /// <c>RunRules.Value</c>, for the same reason: a reader that runs before the seed must not
        /// silently answer "no".</para>
        /// </summary>
        public bool SlowLearner
        {
            get
            {
                if (!_slowLearnerResolved)
                {
                    _slowLearner = PFE.Systems.Campaign.RunRules.SlowLearner;
                    _slowLearnerResolved = true;
                }

                return _slowLearner;
            }
            set
            {
                _slowLearner = value;
                _slowLearnerResolved = true;
            }
        }

        private bool _slowLearner;
        private bool _slowLearnerResolved;

        /// <summary>
        /// Rebuild the run-adjusted curve from <see cref="PFE.Systems.Campaign.RunRules"/>.
        ///
        /// <para><b>Called from three places and safe from all of them:</b> <c>Awake</c> (the boot seed
        /// is already in the static), <see cref="Initialize"/> (a caller that supplies its own curve),
        /// and <c>PlayerController</c> on <c>RunRules.Changed</c> (a save restore, or a console
        /// toggle). Idempotent: it rebuilds only when the numbers it wants differ from the ones the
        /// copy already has, so a scene reload does not leak a clone per body.</para>
        ///
        /// <para><b>Why a clone and not two override fields.</b> The curve is read through
        /// <see cref="Curve"/> by the HUD bar and the Pip-Buck, and both ask it for
        /// <c>GetXpForLevel</c> rather than for a raw delta. Overriding the delta in one place and
        /// leaving those readers on the asset would show a bar that fills at the old rate while the
        /// level-up fired at the new one — the exact split-brain the port has hit before with
        /// <c>difCapsMult</c>.</para>
        /// </summary>
        public void ApplyRunRules()
        {
            EnsureResources();
            if (levelCurve == null)
            {
                _runtimeCurve = null;
                _runtimeCurveSource = null;
                return;
            }

            int desiredXpDelta = LevelCurveRules.ResolveXpDelta(
                levelCurve.XpDelta, PFE.Systems.Campaign.RunRules.FasterLevelUps);
            int desiredSkillPoints = LevelCurveRules.ResolveSkillPoints(
                levelCurve.SkillPointsPerLevel, SlowLearner);

            // Nothing to override: the asset already says what this run needs. Dropping the copy keeps
            // `Curve` reference-equal to the asset, which is what a fixture and the inspector expect.
            if (!LevelCurveRules.NeedsOverride(
                    levelCurve.XpDelta,
                    levelCurve.SkillPointsPerLevel,
                    PFE.Systems.Campaign.RunRules.FasterLevelUps,
                    SlowLearner))
            {
                _runtimeCurve = null;
                _runtimeCurveSource = null;
                return;
            }

            if (_runtimeCurve != null &&
                ReferenceEquals(_runtimeCurveSource, levelCurve) &&
                _runtimeCurve.XpDelta == desiredXpDelta &&
                _runtimeCurve.SkillPointsPerLevel == desiredSkillPoints)
            {
                return;
            }

            if (_runtimeCurve == null || !ReferenceEquals(_runtimeCurveSource, levelCurve))
            {
                // `Instantiate` on a ScriptableObject is an in-memory copy: nothing is written to
                // Assets/, and `DontSave` keeps it out of the scene file if this ever runs in edit
                // mode. The original asset is never touched.
                _runtimeCurve = Instantiate(levelCurve);
                _runtimeCurve.name = levelCurve.name + " (run rules)";
                _runtimeCurve.hideFlags = HideFlags.DontSave;
                _runtimeCurveSource = levelCurve;
            }

            _runtimeCurve.xpDelta = desiredXpDelta;
            _runtimeCurve.skillPointsPerLevel = desiredSkillPoints;

            Debug.Log($"[CharacterStats] run rules adjusted the level curve: " +
                      $"xpDelta {levelCurve.XpDelta} -> {desiredXpDelta}, " +
                      $"skillPointsPerLevel {levelCurve.SkillPointsPerLevel} -> {desiredSkillPoints}.");
        }

        /// <summary>Live skill table (skillId → points). Read-only view for debug tooling.</summary>
        public IReadOnlyDictionary<string, int> SkillLevels => skillLevels;

        /// <summary>Live perk table (perkId → rank). Read-only view for debug tooling.</summary>
        public IReadOnlyDictionary<string, int> PerkRanks => perkRanks;

        // ── Derived-stat snapshot blocks ────────────────────────────────────────────────────────
        //
        // LocomotionStatBlock / CombatStatBlock / UtilityStatBlock are immutable snapshots of the
        // derived stat fields, rebuilt lazily whenever the derived-stats version changes. Hot paths
        // (locomotion, damage calc, UI) can read a tight struct copy instead of chasing ~100
        // scattered fields on this heap object. The version is bumped by every write path that
        // changes a derived field: RecalculateStats, ApplyNamedStat, ResetToDefaults, and the
        // teleport/spell property setters below.
        private int _derivedStatsVersion;
        private int _locomotionBlockVersion = -1;
        private int _combatBlockVersion = -1;
        private int _utilityBlockVersion = -1;
        private LocomotionStatBlock _locomotionBlock;
        private CombatStatBlock _combatBlock;
        private UtilityStatBlock _utilityBlock;

        private void BumpDerivedStatsVersion() => _derivedStatsVersion++;

        /// <summary>Snapshot of the movement/physics derived stats; rebuilt after any stat change.</summary>
        public LocomotionStatBlock Locomotion
        {
            get
            {
                if (_locomotionBlockVersion != _derivedStatsVersion)
                {
                    _locomotionBlock = new LocomotionStatBlock(this);
                    _locomotionBlockVersion = _derivedStatsVersion;
                }
                return _locomotionBlock;
            }
        }

        /// <summary>Snapshot of the combat derived stats; rebuilt after any stat change.</summary>
        public CombatStatBlock Combat
        {
            get
            {
                if (_combatBlockVersion != _derivedStatsVersion)
                {
                    _combatBlock = new CombatStatBlock(this);
                    _combatBlockVersion = _derivedStatsVersion;
                }
                return _combatBlock;
            }
        }

        /// <summary>Snapshot of the interaction/economy derived stats; rebuilt after any stat change.</summary>
        public UtilityStatBlock Utility
        {
            get
            {
                if (_utilityBlockVersion != _derivedStatsVersion)
                {
                    _utilityBlock = new UtilityStatBlock(this);
                    _utilityBlockVersion = _derivedStatsVersion;
                }
                return _utilityBlock;
            }
        }

        private void Awake()
        {
            EnsureResources();
            ApplyRunRules();
        }

        // ── Deterministic damage RNG ──────────────────────────────────────────
        //
        // ApplyOrganDamage's 20/40/40 head/torso/legs split and ApplyBloodDamage's bleed roll are the
        // only two places in the RPG path that draw a random number. Both used UnityEngine.Random,
        // which is a process-global, unseeded generator — so the same hit resolved differently on
        // every run, and two peers could never agree on an outcome. Every other random draw in the
        // simulation already goes through IRngService (registered in GameLifetimeScope, seeded from
        // PfeDebugSettings.RngSeedOverride, and already bound into Lua's math.random).
        //
        // Shared static, not per-instance, and that is deliberate: one ordered stream means the
        // sequence is a function of the order damage events occur, which is what makes a replay
        // reproducible. A per-instance stream seeded identically would hand every unit the SAME
        // sequence — correlated rolls, which is worse than either option.
        //
        // The lazy fallback mirrors RoomPopulator.GetSpawnRng: PcgRngService's default constructor
        // takes a fixed seed, so an un-wired scene (a test, a bare scene) is still deterministic
        // rather than merely un-random. GameLifetimeScope pushes the real seeded instance over it.
        private static IRngService s_combatRng;

        /// <summary>
        /// The shared deterministic combat RNG. Set from the container at boot
        /// (<c>GameLifetimeScope</c>); falls back to a fresh <see cref="PcgRngService"/> combat
        /// stream so a scene with no container is still reproducible.
        /// </summary>
        public static IRngService CombatRng
        {
            get => s_combatRng ??= new PcgRngService().GetStream(RngStream.Combat);
            set => s_combatRng = value;
        }

        private void EnsureResources()
        {
            if (levelCurve == null)
            {
                levelCurve = Resources.Load<LevelCurve>("LevelCurve");
            }
            if (skillDatabase == null)
            {
                skillDatabase = Resources.Load<SkillDefinitionDatabase>("SkillDefinitionDatabase");
            }
        }

        /// <summary>
        /// Bind a UnitStats instance to this RPG character block.
        /// Synchronizes HP, Mana, and derived combat properties.
        /// </summary>
        public void BindUnitStats(UnitStats stats)
        {
            _unitStats = stats;
            if (_unitStats != null)
            {
                _unitStats.MaxHp.Value = maxHp;
                _unitStats.CurrentHp.Value = maxHp;
                // The budget pool is seeded from its OWN ceiling, not from the organ. The two
                // used to be the same number because manaHp aliased UnitStats.Mana; AS3 keeps
                // Unit.mana (1000) and Pers.manaHP (400) separate, so seeding MaxMana from
                // inMaxMana would silently re-merge them.
                _unitStats.MaxMana.Value = inMaxMagic;
                _unitStats.Mana.Value = _magicMana;
            }

            // AS3's Pers constructor fills `skills` with every authored id at 0, so
            // setParameters() always evaluates each skill's level-0 modifier. Without this the
            // skills loop in RecalculateStats iterates an empty dictionary and the entire
            // modifier engine is inert — which is what happened in production, because
            // Initialize() (the only other seeder) had no non-test caller.
            SeedSkillIds();

            // The effect host. AS3's player stack is Pers + Unit: the effect set lives on the Unit
            // (`Unit.effects`) but the param replay goes through `Pers.setParameters()`
            // (`Pers.as:2152-2205`), which is this class. So bind here, at the same moment the two
            // halves are joined, and route the <sk> writes into RecalculateStats rather than into the
            // unit's own fields.
            AttachEffectHost();
        }

        /// <summary>
        /// Wire the bound unit's effect system to this class — the port of the <c>Pers</c> half of
        /// AS3's effect stack.
        ///
        /// <para><b>Three separate seams, and all three are needed.</b> <see cref="UnitStats.EffectResetSink"/>
        /// is the reset half of <c>Pers.setParameters</c> (the port's <c>RecalculateStats</c>) — without
        /// it the <c>&lt;sk&gt;</c> replay below compounds on every pass;
        /// <see cref="UnitStats.EffectParamSink"/> carries the <c>&lt;sk&gt;</c> writes, which for the
        /// player belong on this block and not on the unit; <see cref="UnitStats.EffectPayloadSink"/>
        /// carries the payload extension that only exists for the player (the organ heals in
        /// <c>Effect.as:401-403</c>). Without the first, a player effect would write the unit's fields
        /// and be invisible to every RPG stat; without the second, a hydra effect would heal only the HP
        /// bar and never the organs.</para>
        ///
        /// <para>Also switches the unit to <see cref="PersMode.Player"/>, which is the oracle's own
        /// split — <c>Pers.setParameters</c> replays with <c>eff.lvl</c> and <b>skips</b> effects that
        /// are being removed, while <c>Unit.setEffParams</c> replays with a hardcoded 1/0 index and
        /// includes them. Getting the mode wrong would either lose the NPC reset or apply a value the
        /// player path never applies.</para>
        /// </summary>
        private void AttachEffectHost()
        {
            if (_unitStats == null)
            {
                return;
            }

            // The reset half. RecalculateStats is the port's Pers.setParameters: reset -> level ->
            // skills -> perks -> trauma -> replay -> sync. On a direct call the replay restores the
            // active status effects after ResetToDefaults; inside UnitStats.RunEffectParamPass the
            // sink sees EffectParamPassInProgress and skips it, because RunEffectParamPass replays
            // immediately after this returns. Wiring it to ResetToDefaults alone would be wrong —
            // AS3's defaultParams() is step 2 of eight, not the whole thing.
            _unitStats.EffectResetSink = RecalculateStats;
            _unitStats.EffectParamSink = ApplyEffectParam;
            _unitStats.EffectPayloadSink = ApplyEffectPayload;

            // The fourth seam, and the one that is easy to miss: `changeArmor()` runs
            // `Pers.setParameters()` (`UnitPlayer.as:3805-3817`), which is what re-folds the plate's
            // sneak into `visiMult` and clears `showObsInd` when the last sneak-bearing item comes off.
            // `UnitStats.SetArmour` is the port's `changeArmor`, so it raises this and this recomputes.
            // Without it the concealment would only update on a bag mutation or a level-up, because
            // those are the other two paths that reach RecalculateStats.
            _unitStats.ArmourChanged = RecalculateStats;
        }

        /// <summary>
        /// Fold every worn-armour stat into this block — the full port of AS3
        /// <c>Pers.armorParameters()</c> (<c>Pers.as:2011-2075</c>), in the oracle's order.
        ///
        /// <para>Runs inside <see cref="RecalculateStats"/> (whose step 2 resets every target) so the
        /// fold cannot compound across plate swaps, and clears on unequip. The resistance channel is
        /// deliberately <b>not</b> folded into <see cref="vulnerabilities"/> here: the equivalent
        /// <c>gg.vulner[i] *= 1 - resist[i]</c> is applied by <c>UnitStats.RecalculateVulnerabilities</c>
        /// via <c>VulnerabilityData.WithResist</c> on the skill/perk baseline, in the same
        /// after-skills order, so repeating it here would double-fold every resistance.</para>
        /// </summary>
        private void ApplyArmourParameters(bool alicorn)
        {
            // Pers.as:2207-2244 — the whole armour/amulet/held-item branch is skipped under the
            // Alicorn Armor, whose own block replaces it.
            if (alicorn)
            {
                return;
            }

            ArmourState armour = _unitStats != null ? _unitStats.armour : ArmourState.None;

            // Pers.as:2214-2220 — no plate worn adds the standing dexterNoArmor to both evasion
            // fields.
            if (!armour.IsEquipped)
            {
                dexter += dexterNoArmor;
                dodgePlus += dexterNoArmor;
                TrackFactor("dexter", "noArmor", "add", dexterNoArmor, dexter);
                return;
            }

            string armourId = _unitStats.ArmourId.Value;

            // Pers.as:2013-2019 — `gg.dexter += armour.dexter; gg.dodgePlus += armour.dexter`.
            if (armour.dexterity != 0f)
            {
                dexter += armour.dexterity;
                dodgePlus += armour.dexterity;
                TrackFactor("dexter", armourId, "add", armour.dexterity, dexter);
                TrackFactor("dodgePlus", armourId, "add", armour.dexterity, dodgePlus);
            }

            // Pers.as:2020-2023 — `gg.critCh += param1.crit`.
            if (armour.crit != 0f)
            {
                critCh += armour.crit;
                TrackFactor("critCh", armourId, "add", armour.crit, critCh);
            }

            // Pers.as:2024 — `gg.showObsInd || param1.showObsInd`.
            showObsInd |= armour.showObsInd;

            // Pers.as:2025-2029 — `visiMult *= 1 - sneak`.
            if (armour.sneak != 1f)
            {
                visiMult *= 1f - armour.sneak;
                TrackFactor("visiMult", armourId, "mult", 1f - armour.sneak, visiMult);
            }

            // Pers.as:2031-2035 — `gg.radX *= param1.radVul`, gated on radVul != 1.
            if (armour.radVul != 1f)
            {
                radX *= armour.radVul;
                TrackFactor("radX", armourId, "mult", armour.radVul, radX);
            }

            // Pers.as:2037 — unconditional multiply (neutral is 1).
            h2oPlav *= armour.h2oMult;
            TrackFactor("h2oPlav", armourId, "mult", armour.h2oMult, h2oPlav);

            // Pers.as:2038-2043 — `meleeDamMult *= param1.meleeMult`.
            if (armour.meleeMult != 1f)
            {
                meleeDamMult *= armour.meleeMult;
                TrackFactor("meleeDamMult", armourId, "mult", armour.meleeMult, meleeDamMult);
            }

            // Pers.as:2044-2049 — `gunsDamMult *= param1.gunsMult`.
            if (armour.gunsMult != 1f)
            {
                gunsDamMult *= armour.gunsMult;
                TrackFactor("gunsDamMult", armourId, "mult", armour.gunsMult, gunsDamMult);
            }

            // Pers.as:2050-2058 — magic scales BOTH the spell damage multiplier and throwForce.
            if (armour.magicMult != 1f)
            {
                throwForce *= armour.magicMult;
                spellsDamMult *= armour.magicMult;
                TrackFactor("throwForce", armourId, "mult", armour.magicMult, throwForce);
                TrackFactor("spellsDamMult", armourId, "mult", armour.magicMult, spellsDamMult);
            }

            // Pers.as:2059 — `dropTre += param1.tre`.
            if (armour.tre != 0f)
            {
                dropTre += Mathf.RoundToInt(armour.tre);
                TrackFactor("dropTre", armourId, "add", armour.tre, dropTre);
            }

            // Pers.as:2060-2063 — `if(param1.ableFly) this.ableFly = 1`.
            if (armour.ableFly)
            {
                ableFly = 1;
                TrackFactor("ableFly", armourId, "add", 1f, ableFly);
            }

            // Pers.as:2071-2074 — `if(param1.id == "socks") this.socks = true`.
            if (armourId == "socks")
            {
                socks = true;
            }
        }

        /// <summary>
        /// The Alicorn Armor's stat block — the <c>else</c> branch of <c>Pers.setParameters</c>
        /// (<c>Pers.as:2228-2243</c>):
        /// <code>
        /// xml = AllData.d.eff.(@id == "alicorn")[0];
        /// this.setSkillParam(xml,1);
        /// this.setBegFactor("skin",this.gg.skin);  this.gg.skin += this.alicornSkin;  …
        /// this.setBegFactor("dexter",…);           this.gg.dexter += this.alicornDexter; …
        /// this.setBegFactor("allVulnerMult",…);    this.gg.allVulnerMult *= this.alicornVulner; …
        /// </code>
        ///
        /// <para><b>Why the effect row is replayed here instead of being added to the effect set.</b>
        /// The row is data — thirteen <c>&lt;sk&gt;</c> writes covering ×5 damage, ×5 max hp, ×2
        /// accuracy, ×1.8 speed, ×2.5 healing, ×0.75 spell cost, flight, run-forever, 30 shield
        /// armour, a mana-regen floor, ×0.1 knockback and ×1.5 melee reach. Reading it from
        /// <c>AllData</c> is what keeps the armour's numbers in one place; hard-coding them here
        /// would be a second copy of <c>AllData.as:5309-5323</c> that the next balance edit would
        /// miss.</para>
        ///
        /// <para><b>The index is 1, not 0.</b> <c>v0</c> is the "absent" column and every multiplier
        /// is 0 there; <c>setSkillParam(xml, 1)</c> is the oracle's own call, and reading index 0
        /// would apply nothing while looking like it worked.</para>
        ///
        /// <para><b>The three additions are skill-derived, not effect-derived.</b>
        /// <c>alicornSkin</c> (Repair), <c>alicornDexter</c> (Sneak) and <c>alicornVulner</c> (Barter)
        /// are written by the ordinary skill pass above — that is the wiki's "the higher your skill
        /// level, the more…" for Titanium armor, Shadow veil and Active defense. The armour only
        /// spends them, which is why they are added here rather than inside the effect row.</para>
        /// </summary>
        private void ApplyAlicornArmorBlock()
        {
            PFE.Data.Definitions.IEffectTemplate row = AlicornEffectSource?.Invoke();
            if (row?.effects != null)
            {
                for (int i = 0; i < row.effects.Length; i++)
                {
                    ApplyEffectParam(row.effects[i], AlicornArmorRules.EffectLevel, AlicornArmorRules.EffectId);
                }
            }

            // Pers.as:2235-2236 — `setBegFactor("skin", …)` then `gg.skin += pers.alicornSkin`.
            skin += alicornSkin;
            TrackFactor("skin", AlicornArmorRules.EffectId, "effect", alicornSkin, skin);

            // Pers.as:2238-2239 — the Sneak tier's evasion.
            dexter += alicornDexter;
            TrackFactor("dexter", AlicornArmorRules.EffectId, "effect", alicornDexter, dexter);

            // Pers.as:2241-2242 — the Barter tier's damage resistance, a MULTIPLY on the
            // vulnerability multiplier (0.7 at tier 0, 0.5 at tier 5).
            allVulnerMult *= alicornVulner;
            TrackFactor("allVulnerMult", AlicornArmorRules.EffectId, "effect", alicornVulner, allVulnerMult);
        }

        /// <summary>
        /// The <c>Pers.setSkillParam</c> half of an effect's <c>&lt;sk&gt;</c> write
        /// (<c>Pers.as:1468-1573</c>), routed through the same universal sink the skills and perks use.
        ///
        /// <para><b>Why <see cref="ApplyNamedStat"/> and not a switch of its own.</b> AS3's
        /// <c>Pers.setSkillParam</c> is the <i>same function</i> for a skill, a perk, an item and an
        /// effect — only the XML node differs. Duplicating its switch here would be a second
        /// implementation that could drift, which is precisely the "one formula, two copies" shape this
        /// project keeps finding. So the effect path goes through the one sink.</para>
        ///
        /// <para>The <c>index</c> is the oracle's per-level vector index, already resolved by
        /// <see cref="ActiveEffectSet.EnumerateParams"/>; it is passed to
        /// <see cref="EffectParam.ValueForLevel(int)"/> and never recomputed.</para>
        /// </summary>
        private void ApplyEffectParam(EffectParam param, int index, string effectId)
        {
            float value = param.ValueForLevel(index);

            // AS3's `tip == "res"` writes `vulner[id] -= v` on the UNIT's table (Pers.as:1509-1517 and
            // Unit.as:3443 both do this), NOT through the tip='res' dictionary the skills use — the
            // dictionary is the *baseline* builder, and an effect's deduction is transient and must be
            // undone by the replay. So the effect's resistance write goes straight onto the unit's live
            // table, which is what the reset-then-replay pass rebuilds.
            if (param.IsResistance)
            {
                if (int.TryParse(param.id, out int resIndex) &&
                    System.Enum.IsDefined(typeof(DamageType), resIndex))
                {
                    VulnerabilityData live = _unitStats.Vulnerabilities;
                    var dt = (DamageType)resIndex;
                    live.SetVulnerability(dt, live.GetVulnerability(dt) - value);
                    _unitStats.OverrideVulnerabilityBaseline(live);
                    TrackFactor($"eff_res[{resIndex}]", effectId ?? "effect", "effect", value,
                        live.GetVulnerability(dt));
                }
                else
                {
                    _unitStats.Effects.RecordUnmappedName("res:" + param.id);
                }
                return;
            }

            // Everything else is the universal named-stat write, tagged so a factor search can separate
            // an effect's contribution from a skill's.
            ApplyNamedStat(param.id, "", RefTypeFor(param.op), value,
                effectId ?? "effect", "effect");
        }

        /// <summary>
        /// The payload extension the player alone needs — AS3 <c>Effect.as:398-408</c>.
        ///
        /// <para>Hydra heals the HP bar through the unit path (already done by
        /// <c>EffectPayloads.Run</c>) and then, for the player, three more pools: the two organ heals
        /// <c>pers.heal(val, 4)</c>/<c>(val, 5)</c> and the blood. The index vocabulary is
        /// <c>Pers.heal</c>'s own (1=hp, 2..5 = the organ tracks).</para>
        /// </summary>
        private void ApplyEffectPayload(ActiveEffect effect)
        {
            if (effect == null)
            {
                return;
            }

            if (effect.Id == "hydra")
            {
                HealOrgan(effect.Value, organType: 4);
                HealOrgan(effect.Value, organType: 5);
            }
        }

        /// <summary>
        /// AS3's <c>&lt;sk ref&gt;</c> to this class's <c>refType</c> vocabulary — <c>add</c>,
        /// <c>mult</c>, or a plain assign. The default is the dangerous one and is preserved:
        /// <see cref="EffectParamRef.Assign"/> means <i>replace</i>, not "no operation".
        /// </summary>
        private static string RefTypeFor(EffectParamRef op)
        {
            switch (op)
            {
                case EffectParamRef.Add: return "add";
                case EffectParamRef.Mult: return "mult";
                default: return "set";
            }
        }

        /// <summary>
        /// Ensure every authored skill id has an entry, defaulting to 0. Idempotent, and it never
        /// lowers an existing value, so a save loaded later is not clobbered.
        ///
        /// <para>This is what makes the port match AS3's <c>Pers.skills</c>, which is populated at
        /// construction rather than on first use.</para>
        /// </summary>
        public void SeedSkillIds()
        {
            foreach (string skillId in AllSkillIds)
            {
                if (!skillLevels.ContainsKey(skillId))
                    skillLevels[skillId] = 0;
            }
        }

        /// <summary>
        /// Initialize character stats with a level curve.
        /// </summary>
        public void Initialize(LevelCurve curve)
        {
            levelCurve = curve;
            EnsureResources();

            // The run's rules may replace the curve with an adjusted copy; do it before anything reads
            // `Curve` (the organ HP below reads the ASSET, which the rules never change).
            ApplyRunRules();

            SeedSkillIds();

            // Main HP is the difficulty table's (AS3 begHP + (level-1)*lvlHP). Organ HP is NOT: the
            // oracle's inMaxHP is the literal 200 and lvlOrganHp a constant 40 (Pers.as:847,157,2166),
            // so the LevelCurve asset stays the owner of the organ curve and only the organ curve.
            maxHp = DifficultyRules.MaxHpAtLevel(GlobalDifficulty.Value, level);
            inMaxHP = levelCurve != null ? levelCurve.BaseOrganHp : 200f;
            inMaxMana = 400f;
            organMaxHp = inMaxHP;

            headHp = inMaxHP;
            torsHp = inMaxHP;
            legsHp = inMaxHP;
            bloodHp = inMaxHP;
            _manaHp = inMaxMana;

            // The budget pool starts full (AS3 Pers.as:540 does this for manaHP, and
            // Unit.as:138-140 initialises Unit.mana to maxmana).
            // dmana starts at 1, its AS3 declaration value (Unit.as:142) -- see _manaDelta.
            _manaDelta = 1f;
            MagicMana = inMaxMagic;

            RecalculateStats();
        }

        /// <summary>
        /// Add XP and check for level up (AS3 Pers.as:961 expa).
        /// Spawns floating +Xxp text if world position is provided.
        /// </summary>
        public void AddXp(int amount, float worldX = float.NegativeInfinity, float worldY = float.NegativeInfinity)
        {
            if (amount <= 0) return;

            xp += amount;
            onXpAdded?.Invoke(amount);

            Vector3 spawnPos = transform.position;
            if (!float.IsNegativeInfinity(worldX) && !float.IsNegativeInfinity(worldY))
            {
                spawnPos = new Vector3(worldX, worldY, transform.position.z);
            }

            // Spawn floating +Nxp text via DamageEventFeed (AS3 Pers.as:979-984: frame 8, scale 1.5,
            // alpha 0.5 — the cream figure). The colour comes from the frame, not from a literal here:
            // the palette belongs with the sprite it was sampled from.
            DamageEventFeed.Default.ReportText(
                spawnPos + Vector3.up * 0.4f, $"+{amount}xp",
                frame: HitNumberFrame.Xp, scale: DamageEventFeed.XpScale);

            _xpPublisher?.Publish(new PFE.Core.Messages.XpGainedMessage
            {
                Amount = amount,
                TotalXp = xp,
                Position = spawnPos
            });

            EnsureResources();
            // `Curve`, not `levelCurve`: fastxp moves the threshold on the run-adjusted copy, and a
            // reader that went to the asset would level at the normal rate while the HUD bar (which
            // does read `Curve`) filled at the fast one.
            int xpForNextLevel = Curve != null ? Curve.GetXpForLevel(level) : 5000 * level * (level + 1) / 2;
            if (xp >= xpForNextLevel && level < 100)
            {
                UpLevel();
            }
        }

        /// <summary>
        /// Handle level up logic (AS3 Pers.as:1123 upLevel).
        /// </summary>
        public void UpLevel()
        {
            level++;
            EnsureResources();

            int skillPointsGained = Curve != null ? Curve.SkillPointsPerLevel : 5;
            skillPoints += skillPointsGained;
            perkPoints++;

            // AS3 `upLevel` (`Pers.as:1123-1141`): `addSkillPoint(levelSkAdd,false,false)`, then
            // `++perkPoint`, then `if(this.rndpump) this.autoPump();`. The pump is last on purpose —
            // it must see both the points and the perk point already granted, or it would spend
            // yesterday's balance and leave today's sitting there.
            AutoPump();

            onLevelUp?.Invoke(level);
            _levelUpPublisher?.Publish(new PFE.Core.Messages.LevelUpMessage
            {
                NewLevel = level,
                SkillPointsGained = skillPointsGained,
                PerkPointsGained = 1
            });
            RecalculateStats();
        }

        /// <summary>
        /// AS3 <c>Pers.autoPump()</c> (<c>Pers.as:1326-1391</c>) — spend every unspent skill point and
        /// perk point at random. The "Random skills" rule (<c>opt.rndpump</c>).
        ///
        /// <para><b>Gated here, not at the call sites.</b> The oracle tests <c>rndpump</c> at each of
        /// its three callers (<c>upLevel</c>, <c>addSkillPoint</c>, and the load path), which is three
        /// places to forget. One gate on the method means a new caller cannot bypass it, and a run
        /// without the rule pays one static read per level-up.</para>
        ///
        /// <para><b>Authority.</b> This mutates progression, which is host state in a multiplayer run —
        /// the same rule as <c>PlayerController</c>'s hardcore flag. Nothing here originates a level-up
        /// on a client (levels arrive through the save/snapshot path), so the guard is left where the
        /// mutation is born rather than added here.</para>
        /// </summary>
        public void AutoPump()
        {
            if (!PFE.Systems.Campaign.RunRules.RandomSkills) return;

            PumpSkillPoints();
            PumpPerkPoints();
        }

        /// <summary>The skill half of <see cref="AutoPump"/> — <c>Pers.as:1334-1374</c>.</summary>
        private void PumpSkillPoints()
        {
            if (skillPoints <= 0) return;
            EnsureResources();

            IRngService rng = CombatRng;
            var pool = new List<string>();
            int guard = AutoPumpRules.SkillIterationGuard;

            while (skillPoints > 0 && guard-- > 0)
            {
                pool.Clear();
                for (int i = 0; i < AllSkillIds.Length; i++)
                {
                    string id = AllSkillIds[i];
                    if (!IsSkillPost(id) && GetSkillLevel(id) < AutoPumpRules.MaxSkillLevel)
                        pool.Add(id);
                }

                // `:1344` — an empty normal pool falls through to the post pool without drawing a
                // number, and below level 20 the post branch is not reached at all. `UsePostSkillPool`
                // takes the draw lazily for exactly that reason: a number consumed here that the
                // oracle never consumed would shift every later draw in the run.
                if (AutoPumpRules.UsePostSkillPool(level, pool.Count, rng.NextFloat))
                {
                    pool.Clear();
                    for (int i = 0; i < AllSkillIds.Length; i++)
                    {
                        string id = AllSkillIds[i];
                        if (IsSkillPost(id) && GetSkillLevel(id) < AutoPumpRules.MaxPostSkillLevel)
                            pool.Add(id);
                    }

                    if (pool.Count == 0) break;
                }

                string pick = pool[AutoPumpRules.PickIndex(rng.NextFloat(), pool.Count)];
                int amount = AutoPumpRules.RollAmount(rng.NextFloat(), rng.NextFloat());
                int cap = IsSkillPost(pick)
                    ? AutoPumpRules.MaxPostSkillLevel
                    : AutoPumpRules.MaxSkillLevel;

                amount = AutoPumpRules.ClampAmount(skillPoints, amount, GetSkillLevel(pick), cap);
                if (amount <= 0) continue;   // capped between the pick and the grant: draw again

                AddSkill(pick, amount, true);
            }
        }

        /// <summary>
        /// The perk half of <see cref="AutoPump"/> — <c>Pers.as:1378-1391</c>. The pool is
        /// <c>skillDatabase.GetAvailablePerks</c>, which is the oracle's
        /// <c>perkPoss(id) == 1</c> filter (<c>tip == 1</c>, prerequisites met, rank below the cap).
        /// </summary>
        private void PumpPerkPoints()
        {
            if (perkPoints <= 0) return;
            EnsureResources();
            if (skillDatabase == null) return;

            IRngService rng = CombatRng;
            int guard = AutoPumpRules.PerkIterationGuard;

            while (perkPoints > 0 && guard-- > 0)
            {
                Data.PerkDefinition[] available = skillDatabase.GetAvailablePerks(this);
                if (available == null || available.Length == 0) break;

                Data.PerkDefinition pick =
                    available[AutoPumpRules.PickIndex(rng.NextFloat(), available.Length)];

                // Mirrors `addPerk(id, true)`: a refusal (the rank ceiling, reached between the pool
                // build and the grant) costs the iteration, not the whole pump. The guard bounds it,
                // exactly as the oracle's 100 does.
                AddPerk(pick.PerkId, true);
            }
        }

        /// <summary>
        /// Add points to a skill (AS3 Pers.as:1191 addSkill).
        /// </summary>
        public bool AddSkill(string skillId, int points, bool spendPoints = false)
        {
            if (points <= 0) return false;

            int currentLevel = GetSkillLevel(skillId);
            int maxLevel = IsSkillPost(skillId) ? 100 : 20;

            int pointsCanAdd = Mathf.Min(points, maxLevel - currentLevel);
            if (pointsCanAdd <= 0) return false;

            if (spendPoints)
            {
                if (skillPoints < pointsCanAdd) return false;
                skillPoints -= pointsCanAdd;
            }

            skillLevels[skillId] = currentLevel + pointsCanAdd;
            onSkillChanged?.Invoke(skillId, skillLevels[skillId]);
            _skillPublisher?.Publish(new PFE.Core.Messages.SkillLevelChangedMessage
            {
                SkillId = skillId,
                NewLevel = skillLevels[skillId]
            });

            // Check for knowl perk point unlock
            if (skillId == "knowl")
            {
                int tier = GetPostSkillTier(skillLevels[skillId]);
                if (tier > perkPointsExtra)
                {
                    int bonusPerks = tier - perkPointsExtra;
                    perkPoints += bonusPerks;
                    perkPointsExtra = tier;
                }
            }

            RecalculateStats();
            return true;
        }

        /// <summary>
        /// Add skill point (spending from pool).
        /// </summary>
        public bool AddSkillPoint(string skillId, int points = 1)
        {
            return AddSkill(skillId, points, spendPoints: true);
        }

        public int GetSkillLevel(string skillId)
        {
            return skillLevels.TryGetValue(skillId, out int lvl) ? lvl : 0;
        }

        public int GetSkillTier(string skillId)
        {
            int lvl = GetSkillLevel(skillId);
            return IsSkillPost(skillId) ? GetPostSkillTier(lvl) : CalculateSkillTier(lvl);
        }

        public static bool IsSkillPost(string skillId)
        {
            return skillId == "attack" || skillId == "defense" || skillId == "knowl";
        }

        public int CalculateSkillTier(int skillLevel)
        {
            return ComputeSkillTier(skillLevel);
        }

        public static int ComputeSkillTier(int skillLevel)
        {
            if (skillLevel >= 20) return 5;
            if (skillLevel >= 14) return 4;
            if (skillLevel >= 9) return 3;
            if (skillLevel >= 5) return 2;
            if (skillLevel >= 2) return 1;
            return 0;
        }

        public static int GetPostSkillTier(int points)
        {
            if (points < PostSkTab[0]) return 0;
            int tier = 0;
            for (int i = 0; i < PostSkTab.Length; i++)
            {
                if (points >= PostSkTab[i])
                    tier = i + 1;
            }
            return tier;
        }

        /// <summary>
        /// Add a perk by ID, the Oracle's one-argument call — <b>free</b>, because that is the
        /// Oracle's own default (<c>param2 = false</c>).
        /// </summary>
        /// <remarks>
        /// Use this for every <b>grant</b>: a script's <c>perk</c> action, a consumable that confers a
        /// perk, the debug console, a starting bonus. Only the Pip-Boy picker charges, and it says so
        /// explicitly — see <see cref="AddPerk(string, bool)"/>.
        /// </remarks>
        public bool AddPerk(string perkId) => AddPerk(perkId, false);

        /// <summary>
        /// Add a perk by ID — AS3 <c>Pers.addPerk(param1:String, param2:Boolean = false)</c>
        /// (<c>Pers.as:1292-1322</c>).
        /// </summary>
        /// <param name="spendPoint">
        /// The Oracle's <c>minus</c>: when true, deduct one <see cref="PerkPoints"/>. Only
        /// <c>PipPageStat.as:1017</c> passes it — <c>addPerk(this.selectedPerk,true)</c> — and that
        /// call site guards itself with <c>pers.perkPoint &gt; 0</c> on the line above.
        /// </param>
        /// <remarks>
        /// <para><b>What the Oracle does <i>not</i> check, and the bug that came of adding it.</b> This
        /// method used to open with <c>if (perkPoints &lt;= 0) return false;</c> and always decrement,
        /// and it also refused any perk whose <c>CanUnlock</c> was false. Neither is in
        /// <c>Pers.addPerk</c>. The Oracle's only refusal is the rank ceiling —
        /// <c>if(this.perks[id] &gt;= maxlvl) return;</c> (<c>:1297-1302</c>) — and eligibility is the
        /// <b>picker's</b> job, applied by dimming an ineligible row to <c>alpha = 0.4</c>
        /// (<c>PipPageStat.as:550-553</c>) before the click can reach a commit.</para>
        ///
        /// <para><b>The visible consequence was the begin land's double jump.</b>
        /// <c>&lt;s act="perk" val="levitation"/&gt;</c> (<c>GameData.as:1225</c>, inside the
        /// <c>beginLevit</c> script) is the <b>only</b> grant of <c>isDJ</c> in the whole game — the
        /// perk's payload is <c>&lt;sk id='isDJ' v1='1'/&gt;</c> (<c>AllData.as:5327-5330</c>), and
        /// <c>isDJ</c> is what <c>UnitPlayer.as:2655/2672/2770</c> counts air jumps against. The player
        /// has no perk points at level 1, so the old guard refused the grant on every run: the tutorial
        /// announced a perk that never arrived, and the player could not double-jump.</para>
        ///
        /// <para><b>Eligibility is still enforced — where the Oracle enforces it.</b> The picker's two
        /// call sites check <see cref="Data.PerkDefinition.CanUnlock"/> themselves before committing:
        /// <c>PlayerPipStatSource.TryCommitPerk</c> (the write seam — it also refuses a
        /// <c>tip='0'</c> perk and an unknown id) and <c>SkillDefinitionDatabase.GetSelectablePerks</c>
        /// (the list). Keeping a second copy here meant a script could be refused by a rule no script
        /// is subject to.</para>
        ///
        /// <para><b>The five <c>UI/Menus/RPG</c> views that used to be listed here are gone.</b> They
        /// were an unused second implementation of the character sheet — <c>CharacterStatsView</c>,
        /// <c>PerkSelectionView</c>, <c>SkillSelectionView</c>, <c>LevelUpNotificationView</c>,
        /// <c>StatFactorDisplayView</c> and the <c>CharacterStatsViewModel</c> they all shared. Nothing
        /// referenced any of them: no scene, no prefab, no asset, and only comments elsewhere in the
        /// code. They were deleted rather than kept as a stale claim about where eligibility is
        /// checked.</para>
        ///
        /// <para><b>Unknown perks are still accepted.</b> <c>perkDef == null</c> skips the ceiling
        /// entirely, which is what lets a mod or a test grant an id the database has never heard of —
        /// the same latitude the old body had, and the behaviour
        /// <c>AddPerk_UnknownPerk_Succeeds</c> pins.</para>
        /// </remarks>
        public bool AddPerk(string perkId, bool spendPoint)
        {
            if (string.IsNullOrEmpty(perkId)) return false;

            // The picker's own guard, mirrored — `PipPageStat.as:1016` refuses the commit when
            // `perkPoint <= 0`, and a caller that reached here without checking must not mint a perk.
            if (spendPoint && perkPoints <= 0) return false;

            EnsureResources();
            Data.PerkDefinition perkDef = skillDatabase != null ? skillDatabase.GetPerk(perkId) : null;

            int oldRank = GetPerkRank(perkId);

            // The Oracle's ONE refusal: the `<perk lvl='N'>` ceiling, defaulted to 1 when absent
            // (`Pers.as:1294-1299`). This is what used to arrive second-hand through CanUnlock, so it
            // has to be stated here now that CanUnlock is gone from this path.
            if (perkDef != null && oldRank >= Mathf.Max(1, perkDef.MaxRank)) return false;

            perkRanks[perkId] = oldRank + 1;
            if (spendPoint) perkPoints--;

            onPerkAdded?.Invoke(perkId, perkRanks[perkId]);
            _perkPublisher?.Publish(new PFE.Core.Messages.PerkAddedMessage
            {
                PerkId = perkId,
                Rank = perkRanks[perkId]
            });
            RecalculateStats();
            return true;
        }

        /// <summary>
        /// Add a perk from its definition — the one-argument grant, so <b>free</b>.
        /// </summary>
        /// <remarks>
        /// Nothing calls this yet. It delegates to the free form on purpose: a caller holding a
        /// <c>PerkDefinition</c> has resolved the perk from a catalogue, which is a grant, not a pick.
        /// </remarks>
        public bool AddPerk(Data.PerkDefinition perk)
        {
            if (perk == null) return false;
            return AddPerk(perk.PerkId);
        }

        public int GetPerkRank(string perkId)
        {
            return perkRanks.TryGetValue(perkId, out int rank) ? rank : 0;
        }

        // ── The four members of Data.ICharacterStats that are not already public methods ─────────
        //
        // `himLevel`, `ad2` and `ad3` are public FIELDS, and a field does not satisfy an interface
        // PROPERTY — so they need explicit implementations. The interface exists so the Pip-Boy's
        // effect formatter can read the addiction table without referencing a MonoBehaviour; these
        // four are the readers `PipPage.effStr`'s `him` branch needs.
        int Data.ICharacterStats.himLevel => himLevel;
        int Data.ICharacterStats.ad2      => ad2;
        int Data.ICharacterStats.ad3      => ad3;
        float Data.ICharacterStats.Addiction(string chemId) => Addiction(chemId);

        /// <summary>
        /// AS3 <c>Pers.addictions[id]</c> (<c>Pers.as:29</c>) — accumulated severity for one chem, or
        /// <b>0</b> when the chem is not in the table.
        ///
        /// <para>0 is the right absence value rather than a sentinel: AS3 reads the raw
        /// <c>Array</c> slot and compares it against <see cref="ad2"/>/<see cref="ad3"/>, and an absent
        /// slot is <c>undefined</c>, for which both comparisons are false — the same outcome as 0. The
        /// one place AS3 branches on presence instead (<c>PipPageStat.as:271</c>, <c>&gt; 0</c>) also
        /// treats absent and 0 identically.</para>
        /// </summary>
        public float Addiction(string chemId)
        {
            if (string.IsNullOrEmpty(chemId)) return 0f;
            return addictions.TryGetValue(chemId, out float value) ? value : 0f;
        }

        /// <summary>
        /// Record chem severity — the write half of <see cref="Addiction"/>, matching
        /// <c>Invent.as:496-504</c>'s accumulate-and-clamp. Nothing calls it yet: the chem-use path is
        /// unported, so the table stays empty. It exists so <see cref="Addiction"/> reads a real table
        /// and the consumer has a seam to write through.
        /// </summary>
        public void SetAddiction(string chemId, float severity)
        {
            if (string.IsNullOrEmpty(chemId)) return;
            addictions[chemId] = severity;
        }

        /// <summary>
        /// <c>UnitPlayer.clearAddictions()</c> (<c>UnitPlayer.as:3097-3104</c>) — every chem's severity
        /// to zero, keys kept. Called by <c>alicornOn</c> (<c>:3980</c>) right before
        /// <c>endAllEffect()</c>: the armour's medical systems flush the addiction table, so a
        /// chem comedown cannot start while it is worn.
        ///
        /// <para><b>Zeroed, not removed.</b> The oracle writes <c>addictions[id] = 0</c> in a
        /// <c>for..in</c> loop, which leaves the key present — and <c>PipPageStat</c> branches on
        /// presence (<c>&gt; 0</c>), so the two are observationally identical. Clearing the dictionary
        /// would be a different table shape for no gain.</para>
        /// </summary>
        public void ClearAddictions()
        {
            if (addictions.Count == 0) return;

            var keys = new List<string>(addictions.Keys);
            for (int i = 0; i < keys.Count; i++)
            {
                addictions[keys[i]] = 0f;
            }
        }

        public IReadOnlyList<string> GetAllSkillIds() => AllSkillIds;

        public string[] GetAllPerkIds()
        {
            var set = new HashSet<string>(perkRanks.Keys);
            if (skillDatabase != null)
            {
                foreach (var perk in skillDatabase.GetAllPerks())
                {
                    if (perk != null && !string.IsNullOrEmpty(perk.PerkId))
                        set.Add(perk.PerkId);
                }
            }
            var result = new string[set.Count];
            set.CopyTo(result);
            return result;
        }

        public int GetSkillTierForWeapon(int skillCode)
        {
            switch (skillCode)
            {
                case 1: return GetSkillTier("melee");
                case 2: return GetSkillTier("smallguns");
                case 3: return GetSkillTier("repair");
                case 4: return GetSkillTier("energy");
                case 5: return GetSkillTier("explosives");
                case 6: return GetSkillTier("magic");
                case 7: return GetSkillTier("tele");
                default: return 5;
            }
        }

        /// <summary>
        /// The weapon-skill damage multiplier for the weapon whose numeric skill code is
        /// <paramref name="skillCode"/> — AS3 <c>Weapon.setPers</c>:966
        /// <c>weaponSkill = param2.weaponSkills[this.skill]</c>.
        ///
        /// <para><b>Keyed by CODE, not by name.</b> AS3 writes the dictionary as
        /// <c>weaponSkills[_loc4_.@id] = …</c> (<c>Pers.as:1513-1515</c>), i.e. the raw numeric
        /// <c>id</c> attribute of the <c>&lt;sk tip='weap'&gt;</c> row. The importer copies that
        /// attribute verbatim into <c>StatModifier.statId</c>
        /// (<c>SkillAndPerkDataImporter.cs:297-298</c>), so the dictionary holds <c>"2"</c> —
        /// <c>smallguns</c> ships as <c>statId: 2</c> in <c>Resources/Skills/smallguns.asset</c>.
        /// An earlier reader took the skill's <i>name</i>, which always missed and silently
        /// returned the 1.0 default — hence this parameter is an <c>int</c> code.</para>
        ///
        /// <para>Returns 1 when the code was never written (a weapon whose skill has no
        /// <c>&lt;sk tip='weap'&gt;</c> row). AS3's <c>weaponSkills</c> is unset for those too, and
        /// the identity is the only safe reading.</para>
        /// </summary>
        public float GetWeaponSkillMultiplier(int skillCode)
        {
            return weaponSkills.TryGetValue(
                skillCode.ToString(System.Globalization.CultureInfo.InvariantCulture),
                out float mult) ? mult : 1.0f;
        }

        public void SetWeaponSkillMultiplier(int skillCode, float val)
        {
            weaponSkills[skillCode.ToString(System.Globalization.CultureInfo.InvariantCulture)] = val;
        }

        public int GetWeaponSkillTier(string weaponType)
        {
            return GetSkillTier(weaponType);
        }

        public void SetSkillLevel(string skillId, int level)
        {
            int maxLevel = IsSkillPost(skillId) ? 100 : 20;
            skillLevels[skillId] = Mathf.Clamp(level, 0, maxLevel);
            onSkillChanged?.Invoke(skillId, skillLevels[skillId]);
            _skillPublisher?.Publish(new PFE.Core.Messages.SkillLevelChangedMessage
            {
                SkillId = skillId,
                NewLevel = skillLevels[skillId]
            });
            if (skillId == "knowl")
            {
                int tier = GetPostSkillTier(skillLevels[skillId]);
                if (tier > perkPointsExtra)
                {
                    int bonusPerks = tier - perkPointsExtra;
                    perkPoints += bonusPerks;
                    perkPointsExtra = tier;
                }
            }
            RecalculateStats();
        }

        public void SetPerkRank(string perkId, int rank)
        {
            if (string.IsNullOrEmpty(perkId)) return;
            if (rank <= 0)
            {
                perkRanks.Remove(perkId);
            }
            else
            {
                perkRanks[perkId] = rank;
                onPerkAdded?.Invoke(perkId, rank);
                _perkPublisher?.Publish(new PFE.Core.Messages.PerkAddedMessage
                {
                    PerkId = perkId,
                    Rank = rank
                });
            }
            RecalculateStats();
        }

        public void RemovePerk(string perkId)
        {
            SetPerkRank(perkId, 0);
        }

        public void ClearAllPerks()
        {
            perkRanks.Clear();
            RecalculateStats();
        }

        public void SetLevel(int newLevel)
        {
            level = Mathf.Clamp(newLevel, 1, 100);
            RecalculateStats();
            onLevelUp?.Invoke(level);
        }

        public void SetSkillPoints(int points) => skillPoints = Mathf.Max(0, points);
        public void SetPerkPoints(int points) => perkPoints = Mathf.Max(0, points);

        /// <summary>
        /// Rebuilds this character at <paramref name="newLevel"/> after a co-op permadeath — the cost
        /// the rule charges for losing the character rather than the run.
        ///
        /// <para><b>What is reset and why it is all of it.</b> Levels, skills, perks and unspent points
        /// all go, because the new character is a <i>different</i> person at the same level: keeping the
        /// old build would make the reroll a level tax on the same character. What survives is what
        /// belongs to the player rather than to the build — the name, the appearance, and
        /// <see cref="SlowLearner"/>, which is a property of how this character learns and would
        /// otherwise be silently refunded by dying.</para>
        ///
        /// <para><b>The points are granted, not left to be earned.</b> A level-6 character that came
        /// back with no skills at all would be unplayable in the room it died in, so the pool is filled
        /// from the same curve every level-up uses — which is also what makes a slow learner rebuild on
        /// three points a level without a second code path.</para>
        /// </summary>
        public void ApplyCoopReroll(int newLevel)
        {
            level = Mathf.Clamp(newLevel, 1, 100);
            xp = 0;

            skillLevels.Clear();
            perkRanks.Clear();

            int perLevel = Curve != null ? Curve.SkillPointsPerLevel : 0;
            skillPoints = CoopDeathRules.RerollSkillPoints(level, perLevel);
            perkPoints = CoopDeathRules.RerollPerkPoints(level);

            RecalculateStats();

            // The level really did change, and the HUD and the Pip-Buck both listen for it.
            onLevelUp?.Invoke(level);

            // Under the Random skills rule the pool that was just granted must be spent the same way a
            // level-up's would be — otherwise a rerolled character in that run is the only one who gets
            // to choose.
            AutoPump();
        }

        /// <summary>
        /// Grant points into the pool — AS3 <c>Pers.addSkillPoint</c> (<c>Pers.as:1170-1189</c>), whose
        /// tail is <c>if(this.rndpump) this.autoPump();</c>. A skill book, a quest reward and the
        /// debug button all land here, and under the Random skills rule all three must spend what
        /// they granted, exactly as the oracle does.
        /// </summary>
        public void GrantSkillPoints(int amount)
        {
            skillPoints += amount;
            AutoPump();
        }

        public void GrantPerkPoints(int amount) => perkPoints += amount;

        /// <summary>
        /// Reset all derived stats to default values (AS3 Pers.as:842 defaultParams).
        ///
        /// <para><b>Only what the oracle resets.</b> AS3's <c>setParameters()</c> (<c>Pers.as:2154</c>)
        /// calls <c>defaultParams()</c> and then re-applies every skill and perk, so every field the
        /// oracle's <c>defaultParams()</c> touches is safe to re-zero here — it is re-earned by the
        /// <c>&lt;sk&gt;</c>/<c>&lt;p&gt;</c> passes that follow. A field it does <i>not</i> touch is a
        /// <b>declaration default that must survive every recompute</b> (that is exactly what
        /// <c>defaultParams()</c> means for a field it omits). Resetting one of those silently deletes
        /// the value on the first recompute — the failure <c>VendorInventoryTests</c> and
        /// <c>PlayerTelekinesisControllerTests</c> pin.
        /// </para>
        ///
        /// <para>Audited 2026-10-03 with <c>resetdiff.py</c>, which extracts both bodies and diffs
        /// them: the port was writing <b>38</b> fields the oracle never assigns, including
        /// <c>barterLvl</c>/<c>limitBuys</c>/<c>capsMult</c> (<c>Pers.as:283,315,317</c>),
        /// <c>unlockMaster</c>/<c>lockAtt</c>/<c>pinBreak</c>/<c>hackAtt</c> (<c>:281,287,289,299</c>)
        /// and <c>repairMult</c>/<c>remine</c>/<c>signal</c>. The oracle's own text is explicit about
        /// the opposite for several of them: <c>lockAtt</c>/<c>pinBreak</c>/<c>hackAtt</c> are
        /// "raised by <i>spent XP</i>" (<c>:286-299</c>), which all three reset sites destroyed.</para>
        /// </summary>
        public void ResetToDefaults()
        {
            EnsureResources();

            // AS3 defaultParams()'s `gg.maxhp = begHP` (Pers.as:845) — the difficulty table owns the
            // player's main pool. `inMaxHP = 200` right below is the oracle's own literal (Pers.as:847).
            maxHp = DifficultyRules.MaxHpAtLevel(GlobalDifficulty.Value, level);
            inMaxHP = levelCurve != null ? levelCurve.BaseOrganHp : 200f;
            inMaxMana = 400f;
            organMaxHp = inMaxHP;

            allDamMult = 1.0f;
            allVulnerMult = 1.0f;
            // Pers.as:873 — `this.gg.radX = 1` sits in defaultParams(), so every recompute re-seeds the
            // radiation multiplier before the <sk>/armour passes multiply into it.
            radX = 1.0f;
            critCh = 0.05f;
            critDamMult = 2.0f;
            // satsMult is a pure <sk> target (Pers.as:301, written by the mathlogic perk); resetting
            // it is what stops a dropped mathlogic from leaving 0.75 on the AP cost. The perk-suffix
            // table is the same shape one level down — cleared here, refilled by the perk pass below.
            satsMult = 1f;
            weaponPerkStats.Clear();
            // himLevel is the same shape as satsMult one line up: a pure <sk> target (the `fightstim`
            // perk, AllData.as:5677-5679, `<sk id='himLevel' v0='1' v1='2'/>`) whose declaration value
            // is its neutral. AS3's defaultParams() has no line for it, but the recompute re-applies
            // whatever the held perks give — so dropping `fightstim` must not leave the chem stage at 2.
            himLevel = 1;
            // critInvis / isDJ / portPoss / shtrManaRes are reset here even though the oracle's
            // defaultParams() does not name them, and that is deliberate: each is a *modifier target*
            // (a `case` in ApplyNamedStat, driven by a <sk>/<p> modifier or the isDJ perk at
            // ApplyPerkEffectsFallback). Resetting them IS the base-before-re-earn pattern this method
            // exists for — the <sk>/<p> passes that follow put the earned value back. `resetdiff.py`
            // lists them as "not in the oracle" but they are the benign class: a field with a writer
            // downstream, unlike lockAtt/pinBreak/barterLvl/etc., which had none.
            critInvis = 0f;
            dexter = 1.0f;
            dodgePlus = 0f;
            skin = 0.0f;
            // The twelve ids that used to fall through ApplyNamedStat's default arm (see the field
            // block near alicornRunMana). They belong to the "modifier target" class described just
            // above, not the "not in the oracle" class: every one is written by a set-type <sk> row,
            // so seeding the Pers declaration default here reproduces "skill absent → declaration
            // value" exactly, and it stops the ref='mult' perk variants of teleEnemy and visiTrap
            // from compounding a little further on every recompute.
            visiTrap = 0f;
            // The potion-effect targets, seeded from `Pers.defaultParams()` (`Pers.as:885-895`,
            // `:917-919`). Each is a *modifier target*: a set/mult `<sk>` row puts the value back, so
            // resetting is what makes a 120-second potion expire on the next recompute instead of
            // leaving the player permanently invisible, permanently silent or permanently unable to
            // arm a mine. `ableFly`/`potShad` are reset by the oracle too and are now reset here —
            // before this they had no reader, so resetting them would have been inert.
            visiMult = 1f;
            // `Pers.setParameters` opens its tail with `this.gg.showObsInd = false;` (`:2195`) and then
            // lets the effect loop and `armorParameters` OR it back on. Resetting it here is what makes
            // the awareness meter follow the concealment: take the suit off and it disappears on the
            // next recompute instead of staying up because nothing ever wrote a zero.
            showObsInd = false;
            atkPoss = 1;
            activateTrap = 2;
            h2oPlav = 1f;
            speedPlavMult = 1f;
            ddyPlav = 1f;
            stealthMult = 1f;
            ableFly = 0;
            socks = false;
            potShad = 0f;
            unitLevitMult = 1f;
            teleEnemy = 60f;
            teleSpeed = 8f;
            teleAccel = 1f;
            medic = 0f;
            alicornHeal = 2f;
            alicornPortMana = 500f;
            alicornFlyMult = 1f;
            alicornSkin = 5f;
            alicornDexter = 0f;
            alicornVulner = 0.7f;
            alicornManaHeal = 0.1f;
            // AS3 defaultParams() assigns `this.gg.shitArmor = 20` (Pers.as:882) — the shield layer's
            // flat rating. It lives on the UNIT, not on Pers, which is why the reset is a write through
            // to UnitStats: the alicorn row's `<sk id='shitArmor' ref='add' v1='30'/>` is an ADD, so
            // without this line every recompute would stack another 30 onto the previous 50.
            if (_unitStats != null)
            {
                _unitStats.ShitArmor = 20f;
            }

            // The twelve perk payload ids (see the field block near alicornVulner). Same class as
            // the block above: every one is written by a set-type <sk> row, so re-seeding the v0
            // declaration value reproduces "perk absent → AS3's pre-perk value" exactly, and it stops
            // a dropped perk from leaving its value behind on the next recompute. `autoExpl` is the
            // one that matters most in play: without this line, dropping `friendly` would keep the
            // player at 0.25 self-damage forever.
            //
            // `activateTrap` is NOT re-seeded here: it is the thirteenth id but its destination is the
            // unit, and the landed reset above (`activateTrap = 2;`, Pers.as:893) already owns it.
            bigGunsSlow = 1;
            drotMult = 1f;
            grenader = 0;
            explRadMult = 1f;
            sapper = 1f;
            autoExpl = 1f;
            bitsMult = 1f;
            barahlo = 0;
            armorVulner = 1f;
            metaMult = 1f;
            himTimeMult = 1f;
            himBadMult = 1f;

            // Not one of the thirteen, but the same defect and the same function: `Pers.as:915` has
            // `this.healMult = 0.4` inside `defaultParams()`, next to `metaMult` at `:912`. Without this
            // line a `ref='mult'` row that scaled `healMult` would compound a little further on every
            // recompute — the exact failure the twelve above were re-seeded to stop.
            healMult = 0.4f;
            // knocked and tormoz are in defaultParams() proper — Pers.as:881 and :883 both set 1 —
            // so unlike the five "not in the oracle" ids just above they MUST be re-seeded. They
            // were not, and both are ref='mult' targets (AllData.as:5314, :5919), so every recompute
            // multiplied the already-multiplied value: the slowdown compounded instead of resetting.
            knocked = 1f;
            tormoz = 1f;
            meleeDamMult = 1.0f;
            meleeSpdMult = 1.0f;
            gunsDamMult = 1.0f;
            spellsDamMult = 1.0f;
            punchDamMult = 1.0f;
            // AS3 defaultParams() DOES assign modAnalis = 0 (Pers.as:938) — the analysis module is a
            // worn implant, not a perk, and a recompute re-applies whatever the implant pass carries.
            // Resetting it here is what stops a removed mod_analis from leaving the S.A.T.S. info
            // panel on. It was the one field on the Pers.as:941 list with a live reader and no writer.
            modAnalis = 0f;
            // AS3 defaultParams() resets reloadMult and recoilMult to 1 (Pers.as:913-914) on every
            // recompute. They were missing here, so a removed perk left a stale multiplier behind.
            reloadMult = 1.0f;
            recoilMult = 1.0f;
            // jammedMult, recyc, meleeRun, meleeR, drotMult and explRadMult are deliberately NOT
            // reset here, because defaultParams() does not reset them either — the grep over
            // Pers.as:820-960 finds no assignment to any of the six. They therefore keep whatever the
            // last <sk> left, even after the perk that granted it is gone. That looks like an
            // oversight in AS3, but it is the oracle: reproducing it is what keeps a perk-removal
            // recompute identical. (defaultParams() line 853 does set kickDestroy = 30, so that one
            // IS reset; see below.)
            //
            // desintegr joins that "not reset" group for the same reason and by the same grep: it is
            // a bare Pers field (Pers.as:199), not a gg.* param, and defaultParams() never assigns
            // it. So a build that takes the perk once keeps its chance for the session.
            //
            // critInvis above IS reset, and that is a deliberate, recorded divergence: AS3 has no
            // defaultParams() line for it either (it is declared on Unit, Unit.as:322). Resetting it
            // is the safer direction — it cannot leave a stealth-crit chance behind after the sneak
            // perk is dropped — but it is not the oracle, so do not "fix" desintegr to match it.
            allSpeedMult = 1.0f;
            allPrecMult = 1.0f;
            // Pers.as:886 — `this.gg.precMultCont = 1` inside defaultParams(), so every recompute
            // re-seeds the status accuracy multiplier before the effect pass multiplies into it.
            precMultCont = 1.0f;
            runSpeedMult = 2.0f;
            stamRun = 1.0f;
            stamRes = 2.0f;
            maxOd = 75f;
            // AS3 defaultParams() DOES assign mazilAdd = 0 (Pers.as:928) — so it is reset here.
            mazilAdd = 0f;
            // The psy-effect controls: defaultParams() clears three of the four (Pers.as:890-892) and
            // this mirrors that exactly. `autoAttack` is NOT here on purpose — AS3 does not reset it,
            // because :1507-1516 re-derives it every tick from attackForever. Resetting it would look
            // tidier and would be a divergence.
            runForever = 0;
            attackForever = 0;
            zaput = 0;
            // runPenalty / jumpPenalty / backPenalty / stayBonus are DELIBERATELY NOT reset:
            // AS3's defaultParams() has no line for any of them, so their declaration values
            // (0.5 / 0.3 / 0.4 / 0.3) survive every stat recompute, and only the rungun/composure
            // perks ever move them. Resetting them here would silently delete the live defaults on
            // the first recompute. They join the same "not in defaultParams()" group as
            // desintegr/jammedMult/recyc/meleeRun/drotMult/explRadMult — see the note above.
            recMana = 0.025f;
            recManaMin = 0f;
            // AS3 defaultParams() does not assign this — `invMassParam()` does, on every recompute
            // (Pers.as:2084). The reset stays because it is harmless (the same function runs at the
            // tail of RecalculateStats and writes the real value), but the AUTHORITY is InvMassParam:
            // a carried magic weapon lowers it there, and nothing here can leave a stale penalty
            // behind because the next recalc overwrites it either way.
            shtrManaRes = 1f;
            // AS3 defaultParams() DOES assign kickDestroy = 30 (Pers.as:853) — unlike the five
            // multipliers above. It was missing here, so a removed kick-destroy perk left an
            // inflated value behind and a bare kick kept smashing tiles.
            kickDestroy = 30f;
            manaMin = 0f;
            isDJ = 0;
            levitOn = 0;
            levitDMana = 5.0f;
            levitDManaUp = 20.0f;
            portPoss = 0;
            spellsPoss = 1;
            lockPick = 0;
            possLockPick = 0;
            // ── NOT reset here: the oracle's defaultParams() assigns none of these ──────────
            //
            // Every name below was assigned here and is now deliberately left alone. AS3's
            // defaultParams() (Pers.as:842-957) contains no assignment to it, so for each of these the
            // *declaration* value is the default and must survive every recompute — re-zeroing it
            // deletes whatever raised it, which is precisely what several tests pin.
            //
            //   manaHPRes / portMana / teleManaMult / teleDist / telePorog / teleMult
            //   throwForce / throwDmagic / throwDmanaMult / throwDmana / inMaxMagic / sneakLurk
            //   unlockMaster / lockAtt / pinBreak                  (AS3: "raised by spent XP")
            //   hackerMaster / hackAtt / repair
            //   repairMult / remine / signal
            //   barterLvl / limitBuys / capsMult
            //   healMult / bonusHeal / reanimHp / regenFew / regenMax / eco
            //   healManaMult / ad2 / ad3   (added 2026-10-14 — none is a <sk> target, so nothing in the
            //                               modifier engine can ever raise one; the declaration value is
            //                               the default and re-zeroing would only corrupt it. healManaMult
            //                               in particular is 1, not 0.4 like its healMult sibling.)
            //   stealthMult / noiseRun / sneak / maxTeleMassa
            //
            // Three deserve a specific note:
            //
            //  * lockAtt / pinBreak / hackAtt — AS3's own comment (Pers.as:286-299) says these are
            //    "raised by XP you spend". This block destroyed all three on the next recompute, so
            //    every lock attempt read the declaration default instead of what was bought. That is
            //    the failure LockAttemptSystemTests reports, where the whole verb answers "Missed".
            //
            //  * shtrManaRes — the oracle DOES reset it, but in `invMassParam()` (:2084), not in
            //    defaultParams(). `invMassParam()` is now ported (InvMassParam, called at the tail of
            //    RecalculateStats), so the value below is the same constant that function starts from
            //    and the mass-driven penalty is applied on top of it. Before that port this reset was
            //    the only writer and the penalty never applied at all.
            //
            //  * maxTeleMassa — was reset to 0.6 here, but AS3 declares 1 and derives the smaller
            //    value in the telekinesis/perk path. Left at whatever that path set.
            //
            // Verified with .workbuddy-ai/tools/agentverify/wall/resetdiff.py, which diffs this body
            // against Pers.defaultParams(): it reported 38 such fields before this change.
            allDManaMult = 1.0f;
            telemaster = 0;
            warlockDManaMult = 1.0f;
            // AS3 Pers.as:935-943 (defaultParams) also resets freel/dropTre/modAnalis/modTarget/modMetal/
            // upChance/ableFly/socks/potShad here. dropTre, ableFly and socks now have live consumers
            // (loot drop, flight and aggro) and are reset above/beside this line.
            dropTre = 0;
            upChance = 0f;

            weaponSkills.Clear();
            vulnerabilities.Clear();
            statFactors.Clear();

            BumpDerivedStatsVersion();

            // restoreFractionOfHealth is deliberately NOT done here — see RecalculateStats, which
            // restores the fractions AFTER the skill/perk passes, exactly where AS3 does it
            // (setParameters:2186-2190). Doing it here would be undone by those passes.
        }

        /// <summary>
        /// Restore the health pools to the fractions captured before the recompute. AS3
        /// <c>setParameters():2186-2190</c> — <c>manaHP = procMana * inMaxMana</c> and the same for
        /// head/torso/legs/blood. Kept separate from <see cref="ResetToDefaults"/> because the oracle
        /// runs it <i>after</i> the <c>&lt;sk&gt;</c>/<c>&lt;p&gt;</c> passes: those can change
        /// <c>inMaxMana</c>, and the point of the fraction is to survive that change.
        /// </summary>
        private void RestoreHealthFractions(float procHp, float procHead, float procTors,
            float procLegs, float procBlood, float procMana)
        {
            headHp = procHead * inMaxHP;
            torsHp = procTors * inMaxHP;
            legsHp = procLegs * inMaxHP;
            bloodHp = procBlood * inMaxHP;
            manaHp = procMana * inMaxMana;
        }

        // =====================================================================
        //  The difficulty setting — AXIS A (Pers.setGlobalDif, Pers.as:759-839)
        // =====================================================================

        /// <summary>
        /// AS3 <c>Pers.setGlobalDif(param1)</c> (<c>Pers.as:759-839</c>) — apply the difficulty
        /// <b>parameter table</b> to this character.
        ///
        /// <para><b>The table lives in <see cref="DifficultyRules.PersTable"/>, not here</b>, so the five
        /// rows are executed by an offline fixture rather than only by a play-test; this method is the
        /// applier. It writes the cells whose destinations exist and are read in this port —
        /// <see cref="organMult"/>, <see cref="dieDamage"/>, <see cref="teleMana"/> and
        /// <see cref="difCapsMult"/> — and deliberately does not invent fields for the rest. See
        /// <see cref="PersDifficultyTable"/> for which cells are spec-only and why
        /// <c>petRes</c> is never applied.</para>
        ///
        /// <para><b>The oracle does not re-derive the derived block here</b> — it calls
        /// <c>setParameters()</c> as a separate statement (<c>Game.as:327</c>). Use
        /// <see cref="ApplyGlobalDifficulty"/> for the pair, which is what a difficulty change does.</para>
        /// </summary>
        public void SetGlobalDifficulty(int globalDif)
        {
            PersDifficultyTable table = DifficultyRules.PersTable(globalDif);

            organMult = table.OrganMult;
            dieDamage = table.DieDamage;
            teleMana = table.TeleMana;
            difCapsMult = table.DifCapsMult;
            // `Pers.as:773-835` sets `himBadDif` in the same five-branch table as the four above, and
            // `Invent.as:495` multiplies the addiction roll by it. It used to be "spec only" here
            // because no field existed; one does now.
            himBadDif = table.HimBadDif;

            // petRes is deliberately NOT assigned: the oracle's defaultParams() overwrites it with the
            // literal 30 on every setParameters() (Pers.as:861), so the table's per-difficulty value is a
            // dead write. The field already defaults to 30.
        }

        /// <summary>
        /// The oracle's full difficulty change: <c>setGlobalDif(n)</c> then <c>setParameters()</c>
        /// (<c>Game.as:326-327</c>). Safe to call at any time — <c>ResetToDefaults</c> touches none of the
        /// four fields <see cref="SetGlobalDifficulty"/> writes, so the table is not clobbered by the
        /// recompute that follows it.
        /// </summary>
        public void ApplyGlobalDifficulty(int globalDif)
        {
            SetGlobalDifficulty(globalDif);
            RecalculateStats();
        }

        // ── ILootPersFlags — the player's perk/parameter view for the loot tables ─────────────────
        //
        // The roller already asked for this interface (LootContext.cs:51-70) and no type implemented it,
        // so ctx.Pers was null at both sinks: freel/barahlo never added their extra rolls, and money never
        // scaled by capsMult x difCapsMult. Implementing it here rather than in an adapter keeps one
        // storage location per value.

        /// <summary>AS3 <c>pers.freel</c> (<c>Pers.as:257</c>) — the free-loader perk's extra ammo roll.</summary>
        bool ILootPersFlags.Freel => freel != 0;

        /// <summary>
        /// AS3 <c>pers.barahlo</c> — extra component rolls in <c>wbattle</c>, granted by the
        /// <c>sparepart</c> perk (<c>&lt;sk id='barahlo' v0='0' v1='1'/&gt;</c>).
        ///
        /// <para>This used to be a hardcoded <c>false</c> with a note that the port had no field to
        /// read. It has one now, so the flag follows the perk.</para>
        /// </summary>
        bool ILootPersFlags.Barahlo => barahlo != 0;

        /// <summary>AS3 <c>pers.capsMult</c> (<c>Pers.as:283</c>) — scales <c>money</c> stacks.</summary>
        float ILootPersFlags.CapsMult => capsMult;

        /// <summary>
        /// AS3 <c>pers.bitsMult</c> (<c>Pers.as:285</c>) — scales <c>bit</c> stacks. The
        /// <c>fortune</c> perk is the only writer (1.5 at rank 1, 2 at rank 2).
        ///
        /// <para>This used to be a hardcoded <c>1f</c> for the same reason as
        /// <see cref="PFE.Systems.Loot.ILootPersFlags.Barahlo"/>; the field exists now.</para>
        /// </summary>
        float ILootPersFlags.BitsMult => bitsMult;

        /// <summary>
        /// AS3 <c>pers.difCapsMult</c> — the difficulty term on money and bits, written by
        /// <see cref="SetGlobalDifficulty"/>.
        /// </summary>
        float ILootPersFlags.DifCapsMult => difCapsMult;

        /// <summary>AS3 <c>pers.dropTre</c> — the treasure perk's gem chance (<c>Unit.as:4460-4466</c>).</summary>
        float ILootPersFlags.DropTre => dropTre;

        // ── IInventoryMassCaps (AS3 Pers.maxm1..3 / maxmW / maxmM) ───────────────────────────────
        //
        // The bag asks the character for its ceilings rather than copying them, so a perk taken
        // mid-session moves the cap on the next read. `maxm1` is the usable-item cap that gates
        // Invent.damageItems (an item is destroyed on a jump while over it); `maxm2`/`maxm3` are the
        // ammo and stuff ceilings the speed penalty also compares against.

        float PFE.Systems.Inventory.IInventoryMassCaps.CategoryMax(int category)
        {
            switch (category)
            {
                case 1: return maxm1;
                case 2: return maxm2;
                case 3: return maxm3;
                default: return 0f;
            }
        }

        float PFE.Systems.Inventory.IInventoryMassCaps.WeaponMax => maxmW;
        float PFE.Systems.Inventory.IInventoryMassCaps.MagicMax => maxmM;

        /// <summary>
        /// Where the held-item <c>&lt;sk&gt;</c> rows come from (AS3 <c>Pers.setInvParameters</c>'s
        /// inventory argument, <c>Pers.as:2227</c>). Null on any character without an inventory —
        /// NPCs, test rigs — which simply skips step 5.5, the same as an AS3 <c>Pers</c> whose
        /// <c>gg.invent</c> is null.
        ///
        /// <para><b>Wired by <see cref="PFE.Entities.Player.PlayerController.Awake"/></b> to the
        /// player's <c>PlayerInventory</c>, which also raises the recalc on every mutation — the port
        /// of AS3 <c>Invent.take</c> ending in <c>gg.pers.setParameters()</c> (<c>Invent.as:1220</c>).
        /// A character that never gets a source keeps every other stat path working; only
        /// carry-granted stats (the lockpicking tools above all) stay inert.</para>
        /// </summary>
        public IItemSkillSource ItemSkillSource { get; set; }

        /// <summary>
        /// Where the carried MASS comes from — AS3 <c>World.w.invent.massW / mass[2] / mass[3] /
        /// massM</c>, read by <c>Pers.invMassParam()</c> (<c>Pers.as:2090-2143</c>).
        ///
        /// <para><b>Separate from <see cref="ItemSkillSource"/> on purpose.</b> That seam answers
        /// "what does holding this grant", which is a <c>&lt;sk&gt;</c> table; this one answers "how
        /// heavy is the bag", which is arithmetic over the same rows. Folding them together would
        /// make a test fixture that only wants to fake a mass have to fake a skill table too.</para>
        ///
        /// <para><b>Wired by <see cref="PFE.Entities.Player.PlayerController"/></b> to the player's
        /// <c>PlayerInventory</c>. Null leaves <see cref="InvMassParam"/> at its defaults — the same
        /// "no inventory, no penalty" answer the oracle gives a <c>Pers</c> whose <c>gg.invent</c> is
        /// null.</para>
        /// </summary>
        public IInventoryMassSource MassSource { get; set; }

        /// <summary>
        /// AS3 <c>World.w.loc &amp;&amp; !loc.base &amp;&amp; !loc.train &amp;&amp; !World.w.alicorn</c>
        /// (<c>Pers.as:2120</c>) — the location gate on the SPEED tiers of
        /// <see cref="InvMassParam"/>.
        ///
        /// <para><b>Only the speed tiers.</b> The oracle still counts <c>speedShtr</c> and still
        /// charges the magic-mass regeneration penalty inside a base; a player who walks home
        /// overloaded can move again but is still printed as overloaded and still regenerates badly.
        /// Suppressing the whole function would be a different game, and the Pip-Boy page would go
        /// quiet the moment the player reached a safe place to fix it.</para>
        ///
        /// <para><b>Null means "penalties apply".</b> A test rig, an NPC or a character that never
        /// gets this wired behaves as if it were out in the field — the same default the oracle has
        /// when <c>loc</c> exists. Wiring it to a base check is the caller's job because only the
        /// campaign knows what land the player is standing on.</para>
        /// </summary>
        public Func<bool> MassPenaltiesApply { get; set; }

        /// <summary>
        /// AS3 <c>World.w.alicorn</c> — "the player is wearing the Alicorn Armor".
        ///
        /// <para><b>The one flag six subsystems read.</b> <c>Pers.setParameters</c> branches on it
        /// twice (<c>Pers.as:2191</c> skips limb trauma, <c>:2207</c> swaps the armour/skill branch
        /// for the <c>alicorn</c> effect row), <c>invMassParam</c> exempts it from the magic-mass
        /// penalty (<c>:2141</c>), and the inventory, the companion, the spell book and S.A.T.S. each
        /// refuse something while it is set. All of them are read live rather than cached: the armour
        /// arrives mid-campaign and a cached copy would leave the next recompute — a level-up, a
        /// dropped item — applying the ordinary branch again.</para>
        ///
        /// <para><b>Null answers false</b>, which is the oracle's own answer outside the final
        /// sequence. Wired by <see cref="PFE.Entities.Player.PlayerController.Awake"/> to that
        /// controller's <c>IsAlicornForm</c>.</para>
        /// </summary>
        public Func<bool> AlicornFormProvider { get; set; }

        /// <summary>
        /// The <c>alicorn</c> effect ROW — <c>AllData.d.eff.(@id == "alicorn")</c>, which
        /// <c>Pers.setParameters</c> reads and applies with <c>setSkillParam(xml, 1)</c>
        /// (<c>Pers.as:2232</c>).
        ///
        /// <para><b>Not an entry in the live effect set.</b> The row is never added through
        /// <c>addEffect</c>: it has no duration, it is re-applied by every recompute, and
        /// <c>alicornOn</c>'s <c>endAllEffect()</c> must not be able to remove it. That is why this
        /// is a separate seam from <see cref="PFE.Entities.Units.UnitStats.Effects"/> and why the
        /// values arrive through <see cref="ApplyEffectParam"/> with an explicit index of
        /// <c>1</c>.</para>
        ///
        /// <para><b>Null means the block is skipped</b> — a rig with no content registry gets no
        /// multipliers rather than a null-reference, the same tolerance every other provider here
        /// has. Wired by <see cref="PFE.Entities.Player.PlayerController.SetEffectResolver"/>.</para>
        /// </summary>
        public Func<PFE.Data.Definitions.IEffectTemplate> AlicornEffectSource { get; set; }

        /// <summary>AS3 <c>World.w.alicorn</c>, resolved for the current pass.</summary>
        public bool IsAlicornForm => AlicornFormProvider != null && AlicornFormProvider();

        /// <summary>
        /// AS3 <c>Pers.invMassParam()</c> (<c>Pers.as:2077-2150</c>) — turn the carried mass into the
        /// six fields the movement layer reads. Called from the tail of
        /// <see cref="RecalculateStats"/>, which is where the oracle calls it
        /// (<c>Pers.as:2282</c>, the last line of <c>setParameters</c>), and from
        /// <c>Invent.calcMass</c>/<c>calcWeaponMass</c> (<c>:1436</c>, <c>:1459</c>) — both of which
        /// land here through the inventory's recalc event.
        ///
        /// <para><b>Why the mass is read, not pushed.</b> The oracle reads
        /// <c>World.w.invent</c> live. Doing the same through <see cref="MassSource"/> means a stale
        /// mass cannot survive: whatever the inventory says at the instant of the recalc is what the
        /// penalty is computed from, and a mutation that forgets to call this simply keeps the old
        /// numbers instead of inventing new ones.</para>
        ///
        /// <para><b>The alicorn arm is passed, not skipped.</b> The oracle exempts
        /// <c>World.w.alicorn</c> from the magic-mass penalty (<c>:2141</c>) and from the speed tiers
        /// (<c>:2120</c>), which is the wiki's "you can no longer become overloaded". The flag comes
        /// from <see cref="AlicornFormProvider"/>; a character that never wires one answers false,
        /// which is the ordinary out-of-armour rule.</para>
        /// </summary>
        public void InvMassParam()
        {
            CarryWeightRules.Input input = BuildCarryWeightInput();
            CarryWeightRules.Outcome outcome = CarryWeightRules.Evaluate(input);

            speedShtr = outcome.SpeedShtr;
            maxSpeed = outcome.MaxSpeed;
            accelMult = outcome.AccelMult;
            jumpMult = outcome.JumpMult;
            noStairs = outcome.NoStairs;
            shtrManaRes = outcome.ManaResMult;

            // AS3 :2127-2128 prints `overMass` and lights the bulb EVERY time the parameters are
            // recomputed while overloaded. The port recomputes on every inventory mutation, so the
            // same shape would be a log line per pickup. The rising edge is reported instead, which
            // is the information the bulb carries — "you have just become overloaded".
            if (outcome.Overloaded && !_carryWeightOverloaded)
            {
                Debug.LogWarning("[CharacterStats] overMass: carried weight passed the overload " +
                                 $"threshold (speedShtr {speedShtr}); movement is disabled until it " +
                                 "drops. AS3 shows this as the info strip's 'overMass' line.");
            }
            _carryWeightOverloaded = outcome.Overloaded;
        }

        private bool _carryWeightOverloaded;

        /// <summary>
        /// The oracle's six inputs, gathered from <see cref="MassSource"/>.
        ///
        /// <para><b>A missing source is "no hard inventory", not "zero mass".</b> The two differ:
        /// zero mass with <c>hardInv</c> on is a legal, unpenalised state, while a missing source
        /// means there is no bag to measure at all — an NPC, a test rig, or a character whose
        /// inventory has not been built yet. Reporting <c>hardInventory: false</c> keeps every such
        /// character at the oracle's defaults instead of letting a <c>null</c> read as "empty".</para>
        /// </summary>
        private CarryWeightRules.Input BuildCarryWeightInput()
        {
            bool alicorn = IsAlicornForm;
            IInventoryMassSource source = MassSource;
            if (source == null)
            {
                return new CarryWeightRules.Input(
                    hardInventory: false, penaltiesApply: false, alicorn: alicorn,
                    weaponMass: 0f, maxWeaponMass: 0f,
                    ammoMass: 0f, maxAmmoMass: 0f,
                    stuffMass: 0f, maxStuffMass: 0f,
                    magicMass: 0f, maxMagicMass: 0f);
            }

            return new CarryWeightRules.Input(
                hardInventory: source.HardInventory,
                penaltiesApply: MassPenaltiesApply == null || MassPenaltiesApply(),
                alicorn: alicorn,
                weaponMass: source.WeaponMass,
                maxWeaponMass: maxmW,
                ammoMass: source.CategoryMass(2),
                maxAmmoMass: maxm2,
                stuffMass: source.CategoryMass(3),
                maxStuffMass: maxm3,
                magicMass: source.MagicMass,
                maxMagicMass: maxmM);
        }

        /// <summary>
        /// Recalculate all derived stats from skills, perks, and level (AS3 Pers.as:2152 setParameters).
        /// </summary>
        public void RecalculateStats()
        {
            EnsureResources();

            // 1. Calculate proportional healths to preserve fractions across level/stat shifts
            float procHp = (_unitStats != null && _unitStats.MaxHp.Value > 0) ? _unitStats.CurrentHp.Value / _unitStats.MaxHp.Value : 1f;
            float procHead = inMaxHP > 0 ? headHp / inMaxHP : 1f;
            float procTors = inMaxHP > 0 ? torsHp / inMaxHP : 1f;
            float procLegs = inMaxHP > 0 ? legsHp / inMaxHP : 1f;
            float procBlood = inMaxHP > 0 ? bloodHp / inMaxHP : 1f;
            float procMana = inMaxMana > 0 ? manaHp / inMaxMana : 1f;

            // 2. Reset defaults
            ResetToDefaults();

            // The Alicorn Armor flag, read ONCE per pass. `Pers.setParameters` consults
            // `World.w.alicorn` three times (trauma, the armour/skill branch, and `setInvParameters`)
            // and all three must agree within one recompute; a provider that answered differently
            // mid-pass would leave half the block applied.
            bool alicorn = IsAlicornForm;

            // 3. Level scaling (AS3 Pers.as:2165-2166)
            //
            // The two terms have different owners on purpose. Main HP is the difficulty table's
            // (`maxhp += (level - 1) * lvlHP`), so MaxHpAtLevel re-derives the whole value rather than
            // adding to the one ResetToDefaults just wrote — one expression, one place to pin. The organ
            // term is NOT difficulty-dependent: `lvlOrganHp` is the constant 40 and `inMaxHP` starts at
            // the literal 200 (Pers.as:157,847), so it keeps reading the LevelCurve asset.
            int organHpPerLevel = levelCurve != null ? levelCurve.OrganHpPerLevel : 40;
            maxHp = DifficultyRules.MaxHpAtLevel(GlobalDifficulty.Value, level);
            inMaxHP += (level - 1) * organHpPerLevel;
            organMaxHp = inMaxHP;

            // 4. Apply all skills (AS3 Pers.as:2167-2180)
            foreach (var kvp in skillLevels)
            {
                string skillId = kvp.Key;
                int points = kvp.Value;
                int tier = IsSkillPost(skillId) ? GetPostSkillTier(points) : CalculateSkillTier(points);

                // attack / defense / survival / sneak used to be special-cased here, and each
                // replacement diverged from the oracle:
                //   attack    added points*0.05 — AS3's <sk> is v0+vd against the post TIER (0..10),
                //             so points (0..100) made it up to 10x too strong;
                //   defense   compounded *0.97 per point — AS3 multiplies ONCE by (1-0.03*tier);
                //   survival  used points for skin (AS3 uses the tier) and compounded
                //             allVulnerMult (AS3 is linear, 1-0.01*points);
                //   sneak     invented critCh and dexter, which AS3's sneak skill never touches.
                // The imported AllData.as modifiers are now the only source, which is what makes
                // "universal <sk> engine" true rather than aspirational.
                var skillDef = skillDatabase != null ? skillDatabase.GetSkill(skillId) : null;
                if (skillDef != null && skillDef.modifiers != null && skillDef.modifiers.Length > 0)
                {
                    foreach (var mod in skillDef.modifiers)
                    {
                        StatModifierApplier.Apply(this, mod, tier, points, skillId);
                    }
                }
                else
                {
                    ApplySkillEffectsFallback(skillId, points, tier);
                }
            }

            // 5. Apply all perks (AS3 Pers.as:2181-2185)
            foreach (var kvp in perkRanks)
            {
                string perkId = kvp.Key;
                int rank = kvp.Value;
                if (rank <= 0) continue;

                var perkDef = skillDatabase != null ? skillDatabase.GetPerk(perkId) : null;
                if (perkDef != null && perkDef.modifiers != null && perkDef.modifiers.Length > 0)
                {
                    foreach (var mod in perkDef.modifiers)
                    {
                        StatModifierApplier.Apply(this, mod, rank, rank, perkId, "perk");
                    }
                }
                else
                {
                    ApplyPerkEffectsFallback(perkId, rank);
                }
            }

            // 5.4 The equipped armour's contributions — AS3 `Pers.armorParameters()`
            // (`Pers.as:2011-2075`), called from `setParameters` at `:2212`, with the no-armour
            // `dexterNoArmor` fallback right after (`:2214-2220`). It runs AFTER the skill and perk
            // passes because every field it touches is one of their targets (`visiMult` starts at 1,
            // `meleeDamMult` at 1, `dexter` at 1), and BEFORE `setInvParameters` below, which is the
            // order the oracle has. Armour resists are folded through `UnitStats.RecalculateVulnerabilities`
            // on the baseline built in step 7.5 (`Pers.as:2064-2070`).
            ApplyArmourParameters(alicorn);

            // 5.5 Apply held-item <sk> rows (AS3 Pers.setInvParameters, Pers.as:2290-2307).
            // AS3 iterates the "pers" loot group and calls setSkillParam(itemXml, 1) for every item
            // with kol > 0 — this is how carrying the screwdriver sets possLockPick = 1 and how
            // titansd/stethoscope/kogit add to lockPick. The recalc ORDER is load-bearing: this runs
            // after ResetToDefaults (Pers.as:931 zeroes possLockPick) and after skills/perks, exactly
            // where AS3's setInvParameters sits inside setParameters — so dropping the screwdriver
            // removes the grant on the NEXT recalc, and nothing needs an undo path.
            //
            // **Skipped entirely while the Alicorn Armor is worn.** `setInvParameters` sits inside the
            // `else` of `if(World.w.alicorn)` (Pers.as:2207-2244), which is the wiki's "passively
            // boosting equipment (figurines, talismans, modules, augmentations) will no longer work".
            if (AlicornArmorRules.HeldItemParamsApply(alicorn) && ItemSkillSource != null)
            {
                foreach (var held in ItemSkillSource.EnumerateHeldSkillRows())
                {
                    if (held.Value == null) continue;
                    foreach (PersSkillRow row in held.Value)
                    {
                        if (string.IsNullOrEmpty(row.Id)) continue;
                        string refType = row.Op == SkillRowOp.Add ? "add"
                            : row.Op == SkillRowOp.Mult ? "mult"
                            : null;  // AS3's absent ref — ApplyFloatOp assigns, Pers.as:1554-1556
                        ApplyNamedStat(row.Id, row.Tip, refType, row.ValueFor(1), held.Key, "item");
                    }
                }
            }

            // 5.6 The Alicorn Armor's own stat block (AS3 Pers.as:2228-2243, the `else` branch).
            // The armour replaces the armour/amulet/held-item passes with one effect row applied at
            // level 1 plus three skill-derived additions. It runs AFTER skills and perks because the
            // row multiplies values those passes produced (`maxhp` is re-derived from level in step 3,
            // and `allDamMult` starts at 1 in ResetToDefaults).
            if (alicorn)
            {
                ApplyAlicornArmorBlock();
            }

            // 6. Restore organ and vital healths (AS3 Pers.as:2186-2190)
            RestoreHealthFractions(procHp, procHead, procTors, procLegs, procBlood, procMana);

            // 7. Apply limb trauma effects (AS3 Pers.as:2193 traumaParameters)
            //
            // Gated: `if(!World.w.alicorn) this.traumaParameters();` — the armour is a full-body
            // shell, so a broken limb costs nothing while it is worn.
            if (AlicornArmorRules.TraumaApplies(alicorn))
            {
                ApplyTraumaModifiers();
            }

            // 7.5 Replay live status effects — AS3 Pers.setParameters' `for each(eff in this.gg.effects)`
            // loop (Pers.as:2196-2204), which runs after the skill/perk/trauma passes and BEFORE the
            // health write / bridge sync / invMassParam (Pers.as:2245, :2282).
            //
            // ResetToDefaults above restored every effect target (precMultCont, maxhp, dexter, …) to
            // its neutral value. Without this replay any direct RecalculateStats (level-up, armour
            // swap, skill point, inventory mass change, trauma) silently wiped blindness / contusion /
            // drunk / weak and the food buffs until the next effect add/remove triggered a pass.
            // UnitStats.RunEffectParamPass replays right after its reset sink returns, so it is
            // skipped there (`EffectParamPassInProgress`) to avoid applying every write twice — a
            // ×0.4 blindness would compound to ×0.16.
            if (_unitStats != null)
            {
                // Re-seed the skill/perk `tip='res'` baseline first so an effect's own resistance
                // write composes on top of it, matching RunEffectParamPass' reset ->
                // RecalculateVulnerabilities -> replay order. Step 8 below only syncs the mirrored
                // fields (SyncUnitStatsFields), so the effect's deduction survives this pass.
                PushVulnerabilityBaseline();

                if (!_unitStats.EffectParamPassInProgress && !_replayingActiveEffects)
                {
                    _replayingActiveEffects = true;
                    try
                    {
                        _unitStats.ReplayEffectsToSink();
                    }
                    finally
                    {
                        _replayingActiveEffects = false;
                    }
                }
            }

            // 8. Push to UnitStats bridge
            //
            // THE ORDER IS LOAD-BEARING: the ceiling first, the health second. AS3 does the same —
            // `Pers.as:2165` raises `gg.maxhp` and `:2245` only then writes `gg.hp = maxhp * procHP`.
            //
            // Written the other way round (health, then max) every listener of CurrentHp reads MaxHp at
            // the instant the health lands, which is still the OLD ceiling — so the HUD's "85 / 100"
            // readout renders a max that is about to be wrong, and a level-up that only *changed* the
            // max (a full-health player: 100/100 becomes 115/115) never refreshed the text at all,
            // because nothing wrote CurrentHp a second time. That is the "max health lags behind"
            // report: the bar was right and the number beside it was not.
            if (_unitStats != null)
            {
                // The magic budget is deliberately NOT written here. AS3's setParameters
                // (Pers.as:2152+) preserves the ORGAN's fraction across a max change and never
                // touches Unit.mana. This line used to copy the organ value into the budget,
                // which is one of the ways the two pools stayed merged.
                SyncUnitStatsFields();

                _unitStats.CurrentHp.Value = Mathf.Clamp(maxHp * procHp, 0, maxHp);
            }

            // 9. Carry weight (AS3 Pers.as:2282 — the LAST line of setParameters, after every skill,
            // perk and held-item row has been applied). It has to sit here rather than earlier:
            // the caps it compares against are themselves `<sk>` targets, so a perk that raises
            // maxm2 has to have been applied before the mass can be judged against it.
            InvMassParam();

            BumpDerivedStatsVersion();
            onStatsRecalculated?.Invoke();
        }

        /// <summary>
        /// Synchronizes current CharacterStats directly to bound UnitStats.
        /// </summary>
        public void SyncUnitStats()
        {
            if (_unitStats == null) return;
            SyncUnitStatsFields();
            PushVulnerabilityBaseline();
        }

        private void SyncUnitStatsFields()
        {
            _unitStats.MaxHp.Value = maxHp;
            // inMaxMagic, not inMaxMana: this is Unit.maxmana (the 1000 budget), and
            // inMaxMana is Pers.inMaxMana (the 400 organ). Writing the organ's ceiling here
            // would cap the budget at 400 and re-merge the two pools.
            _unitStats.MaxMana.Value = inMaxMagic;
            _unitStats.critChanceBonus = critCh;
            _unitStats.critDamageBonus = critDamMult - 2.0f;
            // The two attacker-side crit channels that reach the hit resolver through DamageContext.
            // AS3 copies both out of Pers onto the weapon/bullet (Weapon.as:1697 for critInvis,
            // :967-970 and :1525-1527 for desintegr); the port carries them on UnitStats and stamps
            // them onto the context at fire time, which is the same mechanism-only divergence the
            // IWeaponStatSource multipliers use.
            //
            // critDamMult is stored as a bonus (+0.0 for 2x) on UnitStats, but critInvis and desintegr
            // are raw probabilities and pass through unscaled.
            _unitStats.critInvisChance = critInvis;
            _unitStats.desintegrChance = desintegr;
            _unitStats.damageMultiplier = allDamMult;
            _unitStats.skinResistance = skin;
            _unitStats.dexterity = dexter;
            _unitStats.dodge = dodgePlus;
        }

        private void PushVulnerabilityBaseline()
        {
            // AS3 folds the skill/perk `tip='res'` deductions into gg.vulner, which is the table
            // Unit.damage() multiplies every hit by (Unit.as:3529). UnitStats owns that table and
            // rebuilds it from a baseline plus armour resists, so the baseline is the correct seam.
            //
            // The previous behaviour wrote a local dictionary that nothing ever read, so all 30
            // authored resistance deductions (oak, reinforced, wild, stonewall, antifire, babah,
            // diel, envir, durable, …) were inert.
            _unitStats.SetVulnerabilityBaseline(BuildVulnerabilityBaseline());
        }

        // ── IWeaponStatSource ────────────────────────────────────────────────────────────────
        // AS3 copies most of these out of Pers onto the weapon instance in Weapon.setParams
        // (Weapon.as:973-977, then the melee override WClub.as:204-205) and the weapon then reads
        // its own copy. The port instead lets the weapon hold a reference to the live stat source,
        // so a mid-fight perk change is picked up without rebuilding the weapon — a deliberate,
        // documented divergence in *mechanism* only; the values and the sites that consume them are
        // identical.
        //
        // Implemented explicitly so the multipliers do not widen CharacterStats' public surface
        // (the fields themselves are already public, with the AS3 lowercase names).
        float IWeaponStatSource.ReloadMult   => reloadMult;
        float IWeaponStatSource.RecoilMult   => recoilMult;
        float IWeaponStatSource.JammedMult   => jammedMult;
        float IWeaponStatSource.Recyc        => recyc;
        float IWeaponStatSource.MeleeDamMult => meleeDamMult;
        float IWeaponStatSource.MeleeSpdMult => meleeSpdMult;
        float IWeaponStatSource.PunchDamMult => punchDamMult;
        float IWeaponStatSource.KickDestroy  => kickDestroy;
        float IWeaponStatSource.MeleeRun     => meleeRun;
        float IWeaponStatSource.MeleeR       => meleeR;

        /// <summary>
        /// AS3 <c>World.w.alicorn</c>, forwarded from the one place the port keeps it — the same
        /// <see cref="IsAlicornForm"/> the locomotion, mana and spell layers already read. The weapon
        /// controllers use it to drop the single-shot tap debounce while the armour is on
        /// (<c>Weapon.as:1299</c>, <c>WMagic.as:23</c>), which is the only way a held trigger streams
        /// the armour's non-<c>auto</c> weapons.
        /// </summary>
        bool IWeaponStatSource.AlicornForm => IsAlicornForm;

        // The two attacker-side hit procs. Unlike the multipliers above, AS3 does not copy these
        // into setParams — it stamps them on the bullet at fire time (Weapon.as:1697 for critInvis,
        // :1525-1527 for desintegr). They are on this interface anyway so the controllers have one
        // place to read every Pers value a shot needs; see IWeaponStatSource.
        float IWeaponStatSource.CritInvis    => critInvis;
        float IWeaponStatSource.Desintegr    => desintegr;

        // The precision channel. These five are read by the *player* rather than copied onto the
        // weapon: AS3's UnitPlayer.control() rebuilds precMult from them every tick and stamps the
        // composed value on the bullet (UnitPlayer.as:1181-1200 -> Weapon.as:1634). See
        // IWeaponStatSource for the full chain, including why mazilAdd is NOT in precMult.
        float IWeaponStatSource.AllPrecMult  => allPrecMult;
        float IWeaponStatSource.PrecMultCont => precMultCont;
        float IWeaponStatSource.RunPenalty   => runPenalty;
        float IWeaponStatSource.JumpPenalty  => jumpPenalty;
        float IWeaponStatSource.BackPenalty  => backPenalty;
        float IWeaponStatSource.StayBonus    => stayBonus;
        float IWeaponStatSource.MazilAdd     => mazilAdd;

        /// <summary>AS3 <c>pers.drotMult</c> — the `bigsize` perk's barrel-tracking rate (1 -> 2).</summary>
        float IWeaponStatSource.WeaponRotationMultiplier => drotMult;

        // The composed value: the five raw fields above through the four locomotion terms of
        // UnitPlayer.as:1181-1200. `PrecisionMultiplier` is the same property the player's own
        // composition publishes, so the weapon side and the debug view can never disagree.
        float IWeaponStatSource.PrecisionMultiplier => PrecisionMultiplier;

        // The weapon-skill channel — AS3 `_loc1_` in Weapon.shoot (see IWeaponStatSource).
        // Read live off the skill levels rather than off a cached copy, because AS3 recomputes
        // `Pers.weaponSkills` in setParameters and `Weapon.setPers` re-copies it on every recalc:
        // taking a perk or spending a point must move the next shot with no re-equip.
        float IWeaponStatSource.WeaponSkillMultiplier(int skillCode) => GetWeaponSkillMultiplier(skillCode);
        int   IWeaponStatSource.OwnerWeaponSkillLevel(int skillCode) => GetSkillTierForWeapon(skillCode);

        // The owner's damage multipliers — Weapon.setPers (:979-983) and WMagic.setPers (:97). They
        // were already real fields on this class (the F2 overlay and the Pip-Boy's info pane read
        // them); the weapon controllers simply had no way to reach them through the interface, so
        // no shot in the game carried them.
        float IWeaponStatSource.AllDamMult    => allDamMult;
        float IWeaponStatSource.GunsDamMult   => gunsDamMult;
        float IWeaponStatSource.SpellsDamMult => spellsDamMult;

        // The creature-family damage multipliers read by Unit.damage():3533-3562 against the
        // target's opt flags. The fields have existed since the perk rows were imported; the shot
        // had no channel to reach them, which is why anatomy/purifier/entomolog/robot/dam_zombie/
        // dam_alicorn were inert in combat.
        float IWeaponStatSource.DamPony    => damPony;
        float IWeaponStatSource.DamZombie  => damZombie;
        float IWeaponStatSource.DamRobot   => damRobot;
        float IWeaponStatSource.DamInsect  => damInsect;
        float IWeaponStatSource.DamMonster => damMonster;
        float IWeaponStatSource.DamAlicorn => damAlicorn;

        // The owner's crit channel — Weapon.setBullet (:1696-1698) reads it off the Unit.
        float IWeaponStatSource.CritCh      => critCh;
        float IWeaponStatSource.CritDamMult => critDamMult;

        // The weapon's perk family — Weapon.setPers's ten-family pass (:999-1041). `WeaponPerkStat`
        // is already public with exactly this signature (the Pip-Boy pane calls it), so the explicit
        // form only routes the interface at it; the identity-per-suffix rule lives at the call sites
        // in DamageContext, not here.
        float IWeaponStatSource.WeaponPerkStat(string family, string stat, float fallback)
            => WeaponPerkStat(family, stat, fallback);

        // ── IManaSource ──────────────────────────────────────────────────────────────────────
        // The live mana the magic weapon path spends. Explicit for the same reason as the block
        // above: `MagicMana` and `manaHp` already exist as public members with exactly these
        // meanings, and re-exposing them implicitly would add nothing but noise.
        //
        // Unlike the IWeaponStatSource multipliers — which AS3 copies onto the weapon instance once
        // — these are read at fire time because the shot mutates them. See IManaSource for why that
        // is a separate seam rather than four more properties on the multiplier interface.
        float IManaSource.MagicMana    => MagicMana;
        float IManaSource.MaxMagicMana => MaxMagicMana;
        float IManaSource.ManaHp       => manaHp;

        // AS3 World.w.pers.spellsPoss (Pers.as:423). Zeroed by the mana organ at trauma stage 4 —
        // ApplyTraumaModifiers, :2387-2392 — and re-derived from the organ by every RecalculateStats,
        // so it is read live rather than cached: a caster whose organ is wrecked mid-fight must be
        // refused on the next attack with no re-equip. See IManaSource for the full chain.
        int IManaSource.SpellsPossible => spellsPoss;

        // AS3 WMagic.setPers (WMagic.as:92-98) scales BOTH halves of the cost by the same product.
        // Read live rather than cached at equip time, matching the rest of this block: a warlock perk
        // taken mid-fight must move the next shot's cost with no re-equip.
        float IManaSource.ManaCostMultiplier => allDManaMult * warlockDManaMult;

        void IManaSource.SpendMana(float poolCost, float organCost)
        {
            // WMagic.shoot() (WMagic.as:110-122):
            //     owner.mana -= dmagic;  owner.dmana = 0;  if(owner.player) World.w.pers.manaDamage(dmana);
            // The budget is clamped at 0 — AS3 relies on Unit.step's own clamp, and a negative
            // budget would otherwise read as "not enough mana" for the pool-full bypass forever.
            MagicMana = Mathf.Max(0f, MagicMana - poolCost);
            ApplyManaDamage(organCost);   // already floors at 0 and fires the trauma/death events
        }

        /// <summary>
        /// AS3 <c>UnitPlayer.control()</c>'s precision block, verbatim
        /// (<c>UnitPlayer.as:1181-1200</c>) — the <b>situational</b> half of <c>precMult</c>.
        ///
        /// <para>This is the value AS3 stamps on the bullet through
        /// <c>Weapon.resultPrec(owner.precMult, …)</c> (<c>Weapon.as:1634</c>, <c>:1531</c>). It is
        /// recomputed <b>every control tick</b>, not on equip, so a shot fired mid-jump or while
        /// backpedalling carries a different multiplier from one fired standing still — which is the
        /// whole point of the four terms.</para>
        ///
        /// <para><b>The gate.</b> AS3 wraps all four in <c>if(sats.que.length == 0 &amp;&amp; !lurked)</c>
        /// — no queued S.A.T.S. shots and not lurking. <see cref="PrecisionState.SuppressSituational"/>
        /// carries the combined condition from the player wiring; when true only <c>allPrecMult</c>
        /// applies.</para>
        /// </summary>
        /// <param name="isGrounded">
        /// AS3 <c>stay</c> — the player's grounded state, <b>not</b> "the player is standing still".
        /// The oracle's <c>stay</c> is set from the jump/ground check, and it is the same flag that
        /// gates the <c>jumpPenalty</c> (<c>!stay</c>) and the <c>stayBonus</c> (<c>stay</c>).
        /// </param>
        /// <param name="dx">
        /// The player's horizontal speed in <b>tiles per tick</b>, which is the unit AS3's
        /// <c>dx</c> is in — so the oracle's literal thresholds (<c>&gt; 10</c>, <c>&lt; 1</c>) are
        /// compared against it unconverted. A caller passing pixels would silently disable every
        /// term, so the name is in the parameter rather than in the body.
        /// </param>
        /// <param name="dy">The player's vertical speed, same unit, for the running test only.</param>
        /// <param name="weaponFacingDiffers">
        /// AS3 <c>currentWeapon.storona != storona</c> — the equipped weapon points the other way
        /// from the body. The caller owns that comparison because it needs both the weapon and the
        /// unit's facing; passing a bool keeps this method from reaching into the weapon layer.
        /// </param>
        /// <returns>
        /// The composed multiplier: <c>allPrecMult</c> times each term that applies. <b>Always
        /// positive</b> — every factor is <c>1 ± a penalty &lt; 1</c>, so it cannot flip the sign and
        /// turn a shot's precision negative.
        /// </returns>
        public float ComputePrecisionMultiplier(bool isGrounded, float dx, float dy,
                                                bool weaponFacingDiffers,
                                                bool suppressSituational = false)
        {
            return ComposePrecisionMultiplier(
                allPrecMult, runPenalty, jumpPenalty, stayBonus, backPenalty,
                isGrounded, dx, dy, weaponFacingDiffers, suppressSituational);
        }

        /// <summary>
        /// The <b>pure</b> form of the AS3 precision block (<c>UnitPlayer.as:1181-1200</c>).
        ///
        /// <para><b>Why static.</b> The rule is arithmetic on nine numbers and has no dependency on
        /// Unity, so keeping it on the <c>MonoBehaviour</c> instance would make it unrunnable in the
        /// offline fixture harness (<c>CharacterStats</c> is a <c>MonoBehaviour</c>, and instantiating
        /// one there throws <c>ECall</c>). A static function is directly testable, which is the only
        /// reason the four terms can be pinned to the oracle at all.</para>
        /// </summary>
        /// <param name="allPrecMult">The owner's standing multiplier (the seed value).</param>
        /// <param name="runPenalty">AS3 <c>Pers.runPenalty</c>, applied only when <b>positive</b>.</param>
        /// <param name="jumpPenalty">AS3 <c>Pers.jumpPenalty</c>, applied when airborne.</param>
        /// <param name="stayBonus">AS3 <c>Pers.stayBonus</c>, added when grounded and near-still.</param>
        /// <param name="backPenalty">AS3 <c>Pers.backPenalty</c>, applied when the weapon faces back.</param>
        /// <param name="isGrounded">AS3 <c>stay</c> — grounded, not "motionless".</param>
        /// <param name="dx">Horizontal speed in <b>px per AS3 frame</b>, the oracle's own unit.</param>
        /// <param name="dy">Vertical speed, same unit.</param>
        /// <param name="weaponFacingDiffers">AS3 <c>currentWeapon.storona != storona</c>.</param>
        public static float ComposePrecisionMultiplier(
            float allPrecMult, float runPenalty, float jumpPenalty, float stayBonus, float backPenalty,
            bool isGrounded, float dx, float dy, bool weaponFacingDiffers,
            bool suppressSituational = false)
        {
            float precMult = allPrecMult;

            // AS3: `if(this.sats.que.length == 0 && !this.lurked)` — all four situational terms
            // sit inside this gate; allPrecMult is assigned before it.
            if (!suppressSituational)
            {
                // `runPenalty > 0` is a real guard, not a formality: the perk sets it to 0.25, but a
                // future `<sk ref='mult'>` could zero it, and AS3 would then skip the term entirely
                // rather than multiplying by 1.
                if (runPenalty > 0f && (dx > 10f || dx < -10f || dy > 10f || dy < -10f))
                {
                    precMult *= 1f - runPenalty;
                }

                // Airborne. Note this is `!stay`, so it fires on *every* jump, not only while rising.
                if (!isGrounded)
                {
                    precMult *= 1f - jumpPenalty;
                }

                // Grounded AND nearly stationary. Mutually exclusive with the jump term by construction
                // (`stay` vs `!stay`), which is why the oracle can write them as two separate ifs.
                if (isGrounded && dx < 1f && dx > -1f)
                {
                    precMult *= 1f + stayBonus;
                }

                // Firing behind yourself.
                if (weaponFacingDiffers)
                {
                    precMult *= 1f - backPenalty;
                }
            }

            return precMult;
        }

        /// <summary>
        /// The AS3 <c>gg.vulner</c> table: <see cref="VulnerabilityData.Neutral"/> (all 1, emp 0 —
        /// AS3's own <c>defaultParams()</c> baseline) with every <c>tip='res'</c> deduction
        /// subtracted.
        ///
        /// <para><see cref="DamageType"/>'s numeric values <i>are</i> AS3's <c>D_*</c> indices, so the
        /// dictionary key casts straight across; the guard drops anything that is not a real damage
        /// type rather than writing a slot by accident.</para>
        /// </summary>
        private VulnerabilityData BuildVulnerabilityBaseline()
        {
            VulnerabilityData table = VulnerabilityData.Neutral;
            foreach (var kvp in vulnerabilities)
            {
                if (!Enum.IsDefined(typeof(DamageType), kvp.Key)) continue;
                table.SetVulnerability((DamageType)kvp.Key, kvp.Value);
            }
            return table;
        }

        /// <summary>
        /// Universal AS3 setSkillParam (Pers.as:1468-1573).
        /// Applies modifiers from skills, perks, items, traumas, and status effects.
        /// </summary>
        /// <param name="sourceType">
        /// What KIND of source this modifier came from — the <see cref="StatFactor.sourceType"/>
        /// vocabulary: <c>"skill"</c>, <c>"perk"</c>, <c>"weap"</c>, <c>"stat"</c>, <c>"min"</c>.
        /// Defaults to <c>"stat"</c> for callers that are not one of those.
        ///
        /// <para><b>Not `refType`.</b> These are different questions: `sourceType` answers "who applied
        /// this" and `refType` answers "how" (add vs mult). Every call site here used to pass
        /// <c>refType</c> straight into the <c>sourceType</c> slot, so the documented vocabulary was
        /// dead and a factor search for sourceType == "skill" could never match.</para>
        /// </param>
        public void ApplyNamedStat(string statId, string tip, string refType, float val,
                                   string sourceId = null, string sourceType = "stat")
        {
            if (string.IsNullOrEmpty(statId)) return;

            BumpDerivedStatsVersion();

            if (tip == "weap")
            {
                weaponSkills[statId] = val;
                TrackFactor(statId, sourceId ?? statId, "weap", val, val);
                return;
            }

            if (tip == "res")
            {
                if (int.TryParse(statId, out int resIndex))
                {
                    float cur = vulnerabilities.TryGetValue(resIndex, out float v) ? v : 1.0f;
                    float updated = cur - val;
                    vulnerabilities[resIndex] = updated;
                    TrackFactor($"res[{resIndex}]", sourceId ?? "res", "min", val, updated);
                }
                else
                {
                    TrackFactor($"res_{statId}", sourceId ?? "res", "min", val, val);
                }
                return;
            }

            // AS3 Pers.as:1522-1525 — `tip="m"` means "add to the Pers member", and it ignores the
            // `ref` attribute entirely (`this[_loc4_.@id] += _loc5_`). 84 entries in AllData.as use
            // it (maxmW/maxm1..3/maxmM), and none of them carries a `ref`, so without this they fell
            // through to the switch as a *set* — or, for the ids with no case, were dropped.
            if (tip == "m")
            {
                refType = "add";
            }

            switch (statId)
            {
                case "maxhp":
                case "maxHp":
                    maxHp = ApplyFloatOp(maxHp, refType, val);
                    TrackFactor("maxHp", sourceId ?? "stat", sourceType, val, maxHp);
                    break;
                case "inMaxMana":
                case "maxMana":
                    inMaxMana = ApplyFloatOp(inMaxMana, refType, val);
                    TrackFactor("inMaxMana", sourceId ?? "stat", sourceType, val, inMaxMana);
                    break;
                case "allDamMult":
                    allDamMult = ApplyFloatOp(allDamMult, refType, val);
                    TrackFactor("allDamMult", sourceId ?? "stat", sourceType, val, allDamMult);
                    break;
                case "allVulnerMult":
                    allVulnerMult = ApplyFloatOp(allVulnerMult, refType, val);
                    TrackFactor("allVulnerMult", sourceId ?? "stat", sourceType, val, allVulnerMult);
                    break;
                case "critCh":
                    critCh = ApplyFloatOp(critCh, refType, val);
                    TrackFactor("critCh", sourceId ?? "stat", sourceType, val, critCh);
                    break;
                case "critDamMult":
                    critDamMult = ApplyFloatOp(critDamMult, refType, val);
                    TrackFactor("critDamMult", sourceId ?? "stat", sourceType, val, critDamMult);
                    break;
                case "satsMult":
                    // AS3 Pers.as:301 / AllData.as:5626 (the mathlogic perk). A pure multiplier the
                    // weapon pane and the S.A.T.S. cost read at use time, never copied onto the weapon.
                    satsMult = ApplyFloatOp(satsMult, refType, val);
                    TrackFactor("satsMult", sourceId ?? "stat", sourceType, val, satsMult);
                    break;
                case "dexter":
                    dexter = ApplyFloatOp(dexter, refType, val);
                    TrackFactor("dexter", sourceId ?? "stat", sourceType, val, dexter);
                    break;
                case "dodgePlus":
                    dodgePlus = ApplyFloatOp(dodgePlus, refType, val);
                    TrackFactor("dodgePlus", sourceId ?? "stat", sourceType, val, dodgePlus);
                    break;
                case "skin":
                    skin = ApplyFloatOp(skin, refType, val);
                    TrackFactor("skin", sourceId ?? "stat", sourceType, val, skin);
                    break;
                case "meleeDamMult":
                    meleeDamMult = ApplyFloatOp(meleeDamMult, refType, val);
                    TrackFactor("meleeDamMult", sourceId ?? "stat", sourceType, val, meleeDamMult);
                    break;
                case "meleeSpdMult":
                    meleeSpdMult = ApplyFloatOp(meleeSpdMult, refType, val);
                    TrackFactor("meleeSpdMult", sourceId ?? "stat", sourceType, val, meleeSpdMult);
                    break;
                case "meleeRun":
                    // Reached from the melee skill (AllData.as:5227, v0=10 vd=3) — a flat stat, not
                    // a multiplier, and the only writer of Pers.meleeRun in the whole oracle.
                    meleeRun = ApplyFloatOp(meleeRun, refType, val);
                    TrackFactor("meleeRun", sourceId ?? "stat", sourceType, val, meleeRun);
                    break;
                case "meleeR":
                    // The melee skill's OTHER row (AllData.as:5226, v0=100 vd=30) and the alicorn
                    // effect's `ref='mult' v1='1.5'` (AllData.as:5317). It reaches the weapon as
                    // `World.w.pers.meleeR` (WClub.as:242) — the spring's radius, i.e. the melee
                    // weapon's RANGE. Until this case existed the row hit `default:`, so a skill point
                    // in melee lengthened nothing: the port's reach came from `dlina` alone.
                    meleeR = ApplyFloatOp(meleeR, refType, val);
                    TrackFactor("meleeR", sourceId ?? "stat", sourceType, val, meleeR);
                    break;
                case "gunsDamMult":
                    gunsDamMult = ApplyFloatOp(gunsDamMult, refType, val);
                    TrackFactor("gunsDamMult", sourceId ?? "stat", sourceType, val, gunsDamMult);
                    break;
                case "spellsDamMult":
                    spellsDamMult = ApplyFloatOp(spellsDamMult, refType, val);
                    TrackFactor("spellsDamMult", sourceId ?? "stat", sourceType, val, spellsDamMult);
                    break;
                case "punchDamMult":
                    punchDamMult = ApplyFloatOp(punchDamMult, refType, val);
                    TrackFactor("punchDamMult", sourceId ?? "stat", sourceType, val, punchDamMult);
                    break;
                case "allSpeedMult":
                    allSpeedMult = ApplyFloatOp(allSpeedMult, refType, val);
                    TrackFactor("allSpeedMult", sourceId ?? "stat", sourceType, val, allSpeedMult);
                    break;
                case "allPrecMult":
                    allPrecMult = ApplyFloatOp(allPrecMult, refType, val);
                    TrackFactor("allPrecMult", sourceId ?? "stat", sourceType, val, allPrecMult);
                    break;
                case "precMultCont":
                    // Unit.as:328 / Pers.as:886 — the status accuracy multiplier written by the
                    // blindness / contusion / drunk / weak effect rows (`ref='mult'`, Unit.as:1634's
                    // `this.owner.precMultCont`). The effect pass resets it to 1 first, then replays.
                    precMultCont = ApplyFloatOp(precMultCont, refType, val);
                    TrackFactor("precMultCont", sourceId ?? "stat", sourceType, val, precMultCont);
                    break;
                case "runSpeedMult":
                    runSpeedMult = ApplyFloatOp(runSpeedMult, refType, val);
                    TrackFactor("runSpeedMult", sourceId ?? "stat", sourceType, val, runSpeedMult);
                    break;
                // ── The precision-penalty quartet (UnitPlayer.as:1185-1199) ──────────────────────
                // All four arrive with NO `ref` (`v0='0.5' v1='0.25'` etc.), so ApplyFloatOp assigns
                // the tier value absolutely — which is correct and is how AS3 reads them: the perk's
                // tier *is* the penalty, not a delta. Do not "fix" these to a mult op.
                case "runPenalty":
                    runPenalty = ApplyFloatOp(runPenalty, refType, val);
                    TrackFactor("runPenalty", sourceId ?? "stat", sourceType, val, runPenalty);
                    break;
                case "jumpPenalty":
                    jumpPenalty = ApplyFloatOp(jumpPenalty, refType, val);
                    TrackFactor("jumpPenalty", sourceId ?? "stat", sourceType, val, jumpPenalty);
                    break;
                case "backPenalty":
                    backPenalty = ApplyFloatOp(backPenalty, refType, val);
                    TrackFactor("backPenalty", sourceId ?? "stat", sourceType, val, backPenalty);
                    break;
                case "stayBonus":
                    stayBonus = ApplyFloatOp(stayBonus, refType, val);
                    TrackFactor("stayBonus", sourceId ?? "stat", sourceType, val, stayBonus);
                    break;
                case "mazilAdd":
                    mazilAdd = ApplyFloatOp(mazilAdd, refType, val);
                    TrackFactor("mazilAdd", sourceId ?? "stat", sourceType, val, mazilAdd);
                    break;
                // The psy-effect controls — `horror`/`vote`/`disorient` (AllData.as:5960-5966). They are
                // ints in AS3, so they round like isDJ/levitOn rather than accumulating fractions: a
                // `ref='add' v1='1'` write must land as exactly 1, not 0.9999.
                case "runForever":
                    runForever = Mathf.RoundToInt(ApplyFloatOp(runForever, refType, val));
                    TrackFactor("runForever", sourceId ?? "stat", sourceType, val, runForever);
                    break;
                case "zaput":
                    zaput = Mathf.RoundToInt(ApplyFloatOp(zaput, refType, val));
                    TrackFactor("zaput", sourceId ?? "stat", sourceType, val, zaput);
                    break;
                case "attackForever":
                    attackForever = Mathf.RoundToInt(ApplyFloatOp(attackForever, refType, val));
                    TrackFactor("attackForever", sourceId ?? "stat", sourceType, val, attackForever);
                    break;
                case "autoAttack":
                    autoAttack = Mathf.RoundToInt(ApplyFloatOp(autoAttack, refType, val));
                    TrackFactor("autoAttack", sourceId ?? "stat", sourceType, val, autoAttack);
                    break;
                case "isDJ":
                    isDJ = Mathf.RoundToInt(ApplyFloatOp(isDJ, refType, val));
                    TrackFactor("isDJ", sourceId ?? "stat", sourceType, val, isDJ);
                    break;
                case "levitOn":
                    levitOn = Mathf.RoundToInt(ApplyFloatOp(levitOn, refType, val));
                    TrackFactor("levitOn", sourceId ?? "stat", sourceType, val, levitOn);
                    break;
                case "levitDMana":
                    levitDMana = ApplyFloatOp(levitDMana, refType, val);
                    TrackFactor("levitDMana", sourceId ?? "stat", sourceType, val, levitDMana);
                    break;
                case "levitDManaUp":
                    levitDManaUp = ApplyFloatOp(levitDManaUp, refType, val);
                    TrackFactor("levitDManaUp", sourceId ?? "stat", sourceType, val, levitDManaUp);
                    break;
                case "telemaster":
                    telemaster = Mathf.RoundToInt(ApplyFloatOp(telemaster, refType, val));
                    TrackFactor("telemaster", sourceId ?? "stat", sourceType, val, telemaster);
                    break;
                case "teleDist":
                    teleDist = ApplyFloatOp(teleDist, refType, val);
                    TrackFactor("teleDist", sourceId ?? "stat", sourceType, val, teleDist);
                    break;
                case "telePorog":
                    telePorog = ApplyFloatOp(telePorog, refType, val);
                    TrackFactor("telePorog", sourceId ?? "stat", sourceType, val, telePorog);
                    break;
                case "teleMult":
                    teleMult = ApplyFloatOp(teleMult, refType, val);
                    TrackFactor("teleMult", sourceId ?? "stat", sourceType, val, teleMult);
                    break;
                case "maxTeleMassa":
                    maxTeleMassa = ApplyFloatOp(maxTeleMassa, refType, val);
                    TrackFactor("maxTeleMassa", sourceId ?? "stat", sourceType, val, maxTeleMassa);
                    break;
                case "throwForce":
                    throwForce = ApplyFloatOp(throwForce, refType, val);
                    TrackFactor("throwForce", sourceId ?? "stat", sourceType, val, throwForce);
                    break;
                case "throwDmagic":
                    throwDmagic = ApplyFloatOp(throwDmagic, refType, val);
                    TrackFactor("throwDmagic", sourceId ?? "stat", sourceType, val, throwDmagic);
                    break;
                case "throwDmanaMult":
                    throwDmanaMult = ApplyFloatOp(throwDmanaMult, refType, val);
                    TrackFactor("throwDmanaMult", sourceId ?? "stat", sourceType, val, throwDmanaMult);
                    break;
                case "throwDmana":
                    throwDmana = ApplyFloatOp(throwDmana, refType, val);
                    TrackFactor("throwDmana", sourceId ?? "stat", sourceType, val, throwDmana);
                    break;
                case "allDManaMult":
                    allDManaMult = ApplyFloatOp(allDManaMult, refType, val);
                    TrackFactor("allDManaMult", sourceId ?? "stat", sourceType, val, allDManaMult);
                    break;
                case "warlockDManaMult":
                    warlockDManaMult = ApplyFloatOp(warlockDManaMult, refType, val);
                    TrackFactor("warlockDManaMult", sourceId ?? "stat", sourceType, val, warlockDManaMult);
                    break;
                case "spellPower":
                    spellPower = ApplyFloatOp(spellPower, refType, val);
                    TrackFactor("spellPower", sourceId ?? "stat", sourceType, val, spellPower);
                    break;
                case "spellDown":
                    spellDown = ApplyFloatOp(spellDown, refType, val);
                    TrackFactor("spellDown", sourceId ?? "stat", sourceType, val, spellDown);
                    break;
                case "telePower":
                    telePower = ApplyFloatOp(telePower, refType, val);
                    TrackFactor("telePower", sourceId ?? "stat", sourceType, val, telePower);
                    break;
                case "alicornShitHP":
                    alicornShitHP = ApplyFloatOp(alicornShitHP, refType, val);
                    TrackFactor("alicornShitHP", sourceId ?? "stat", sourceType, val, alicornShitHP);
                    break;
                case "portPoss":
                    portPoss = Mathf.RoundToInt(ApplyFloatOp(portPoss, refType, val));
                    TrackFactor("portPoss", sourceId ?? "stat", sourceType, val, portPoss);
                    break;
                case "spellsPoss":
                    spellsPoss = Mathf.RoundToInt(ApplyFloatOp(spellsPoss, refType, val));
                    TrackFactor("spellsPoss", sourceId ?? "stat", sourceType, val, spellsPoss);
                    break;
                case "lockPick":
                    lockPick = Mathf.RoundToInt(ApplyFloatOp(lockPick, refType, val));
                    TrackFactor("lockPick", sourceId ?? "stat", sourceType, val, lockPick);
                    break;
                case "possLockPick":
                    possLockPick = Mathf.RoundToInt(ApplyFloatOp(possLockPick, refType, val));
                    TrackFactor("possLockPick", sourceId ?? "stat", sourceType, val, possLockPick);
                    break;
                case "hacker":
                    hacker = Mathf.RoundToInt(ApplyFloatOp(hacker, refType, val));
                    TrackFactor("hacker", sourceId ?? "stat", sourceType, val, hacker);
                    break;
                case "hackerMaster":
                    hackerMaster = Mathf.RoundToInt(ApplyFloatOp(hackerMaster, refType, val));
                    TrackFactor("hackerMaster", sourceId ?? "stat", sourceType, val, hackerMaster);
                    break;
                case "hackAtt":
                    hackAtt = Mathf.RoundToInt(ApplyFloatOp(hackAtt, refType, val));
                    TrackFactor("hackAtt", sourceId ?? "stat", sourceType, val, hackAtt);
                    break;
                case "security":
                    // AS3's `security` perk writes 0 -> 1 (AllData.as:5619-5623). Without this case the
                    // row would parse, apply nothing, and leave every hack_robot terminal in "shut down"
                    // mode — a perk that silently does nothing is worse than one that is missing.
                    security = Mathf.RoundToInt(ApplyFloatOp(security, refType, val));
                    TrackFactor("security", sourceId ?? "stat", sourceType, val, security);
                    break;
                case "unlockMaster":
                    unlockMaster = Mathf.RoundToInt(ApplyFloatOp(unlockMaster, refType, val));
                    TrackFactor("unlockMaster", sourceId ?? "stat", sourceType, val, unlockMaster);
                    break;
                case "lockAtt":
                    lockAtt = ApplyFloatOp(lockAtt, refType, val);
                    TrackFactor("lockAtt", sourceId ?? "stat", sourceType, val, lockAtt);
                    break;
                case "pinBreak":
                    pinBreak = ApplyFloatOp(pinBreak, refType, val);
                    TrackFactor("pinBreak", sourceId ?? "stat", sourceType, val, pinBreak);
                    break;
                case "lockPickTime":
                    lockPickTime = Mathf.RoundToInt(ApplyFloatOp(lockPickTime, refType, val));
                    TrackFactor("lockPickTime", sourceId ?? "stat", sourceType, val, lockPickTime);
                    break;
                case "repair":
                    repair = Mathf.RoundToInt(ApplyFloatOp(repair, refType, val));
                    TrackFactor("repair", sourceId ?? "stat", sourceType, val, repair);
                    break;
                case "repairMult":
                    repairMult = ApplyFloatOp(repairMult, refType, val);
                    TrackFactor("repairMult", sourceId ?? "stat", sourceType, val, repairMult);
                    break;
                case "maxArmorLvl":
                    // AllData.as:5646 — `<sk id='maxArmorLvl' v0='0' v1='1' v2='2'/>` inside the perk
                    // that unlocks armour upgrades. Read only by PipPageWork.as:166-170.
                    maxArmorLvl = Mathf.RoundToInt(ApplyFloatOp(maxArmorLvl, refType, val));
                    TrackFactor("maxArmorLvl", sourceId ?? "stat", sourceType, val, maxArmorLvl);
                    break;
                case "potmaster":
                    // Pers.as:325 — a perk level used as a boolean by PipPageWork.as:433.
                    potmaster = Mathf.RoundToInt(ApplyFloatOp(potmaster, refType, val));
                    TrackFactor("potmaster", sourceId ?? "stat", sourceType, val, potmaster);
                    break;
                case "remine":
                    remine = Mathf.RoundToInt(ApplyFloatOp(remine, refType, val));
                    TrackFactor("remine", sourceId ?? "stat", sourceType, val, remine);
                    break;
                case "signal":
                    signal = Mathf.RoundToInt(ApplyFloatOp(signal, refType, val));
                    TrackFactor("signal", sourceId ?? "stat", sourceType, val, signal);
                    break;
                case "barterLvl":
                    barterLvl = Mathf.RoundToInt(ApplyFloatOp(barterLvl, refType, val));
                    TrackFactor("barterLvl", sourceId ?? "stat", sourceType, val, barterLvl);
                    break;
                case "limitBuys":
                    limitBuys = ApplyFloatOp(limitBuys, refType, val);
                    TrackFactor("limitBuys", sourceId ?? "stat", sourceType, val, limitBuys);
                    break;
                case "capsMult":
                case "barterMult":
                    capsMult = ApplyFloatOp(capsMult, refType, val);
                    TrackFactor("capsMult", sourceId ?? "stat", sourceType, val, capsMult);
                    break;
                case "healMult":
                    healMult = ApplyFloatOp(healMult, refType, val);
                    TrackFactor("healMult", sourceId ?? "stat", sourceType, val, healMult);
                    break;
                // Pers.as:265, neutral 1. The rate multiplier for the banked half of a potion
                // (UnitPlayer.as:955: `healMult / 5 * metaMult`) — `metabol` sets it 1→2.5, the
                // `post_chance` effect ×10, `f_apie` +1.5. Before this case existed every one of those
                // rows fell through to `default:` and the metabolism perk sped nothing up.
                case "metaMult":
                    metaMult = ApplyFloatOp(metaMult, refType, val);
                    TrackFactor("metaMult", sourceId ?? "stat", sourceType, val, metaMult);
                    break;
                // Pers.as:321, neutral 1. Distinct from healMult (0.4) — see the field's own note.
                case "healManaMult":
                    healManaMult = ApplyFloatOp(healManaMult, refType, val);
                    TrackFactor("healManaMult", sourceId ?? "stat", sourceType, val, healManaMult);
                    break;
                // Pers.as:267, neutral 1. Fed by AllData.as:5679 <sk id='himLevel' v0='1' v1='2'/>.
                case "himLevel":
                    himLevel = Mathf.RoundToInt(ApplyFloatOp(himLevel, refType, val));
                    TrackFactor("himLevel", sourceId ?? "stat", sourceType, val, himLevel);
                    break;
                case "bonusHeal":
                    bonusHeal = ApplyFloatOp(bonusHeal, refType, val);
                    TrackFactor("bonusHeal", sourceId ?? "stat", sourceType, val, bonusHeal);
                    break;
                case "reanimHp":
                    reanimHp = ApplyFloatOp(reanimHp, refType, val);
                    TrackFactor("reanimHp", sourceId ?? "stat", sourceType, val, reanimHp);
                    break;
                case "regenFew":
                    regenFew = ApplyFloatOp(regenFew, refType, val);
                    TrackFactor("regenFew", sourceId ?? "stat", sourceType, val, regenFew);
                    break;
                case "regenMax":
                    regenMax = ApplyFloatOp(regenMax, refType, val);
                    TrackFactor("regenMax", sourceId ?? "stat", sourceType, val, regenMax);
                    break;
                case "stealthMult":
                    stealthMult = ApplyFloatOp(stealthMult, refType, val);
                    TrackFactor("stealthMult", sourceId ?? "stat", sourceType, val, stealthMult);
                    break;
                case "noiseRun":
                    noiseRun = ApplyFloatOp(noiseRun, refType, val);
                    TrackFactor("noiseRun", sourceId ?? "stat", sourceType, val, noiseRun);
                    break;
                case "sneak":
                    sneak = ApplyFloatOp(sneak, refType, val);
                    TrackFactor("sneak", sourceId ?? "stat", sourceType, val, sneak);
                    break;
                case "showObsInd":
                    // A flag, not a number: the only row that writes it is `stealth`'s
                    // `<sk id='showObsInd' v0='0' v1='1'/>` (AllData.as:5947), which has no `ref` and
                    // therefore ASSIGNS. Anything non-zero turns the meter on, so a hypothetical
                    // `v1='2'` would too — AS3 stores it in a Boolean field and reads it as truthy.
                    showObsInd = ApplyFloatOp(showObsInd ? 1f : 0f, refType, val) != 0f;
                    TrackFactor("showObsInd", sourceId ?? "stat", sourceType, val, showObsInd ? 1f : 0f);
                    break;
                case "critInvis":
                    critInvis = ApplyFloatOp(critInvis, refType, val);
                    TrackFactor("critInvis", sourceId ?? "stat", sourceType, val, critInvis);
                    break;
                case "desintegr":
                    desintegr = ApplyFloatOp(desintegr, refType, val);
                    TrackFactor("desintegr", sourceId ?? "stat", sourceType, val, desintegr);
                    break;
                case "stamRun":
                    stamRun = ApplyFloatOp(stamRun, refType, val);
                    TrackFactor("stamRun", sourceId ?? "stat", sourceType, val, stamRun);
                    break;
                case "stamRes":
                    stamRes = ApplyFloatOp(stamRes, refType, val);
                    TrackFactor("stamRes", sourceId ?? "stat", sourceType, val, stamRes);
                    break;
                case "maxOd":
                    maxOd = ApplyFloatOp(maxOd, refType, val);
                    TrackFactor("maxOd", sourceId ?? "stat", sourceType, val, maxOd);
                    break;
                case "modAnalis":
                    // AS3 Pers.as:407 / AllData.as:4153 (the mod_analis implant). The only writer of
                    // the field, and the only thing that turns the S.A.T.S. hover panel on
                    // (Sats.as:503). A module, not a perk — the same readout the PipBuck gates on it.
                    modAnalis = ApplyFloatOp(modAnalis, refType, val);
                    TrackFactor("modAnalis", sourceId ?? "stat", sourceType, val, modAnalis);
                    break;
                case "recMana":
                    recMana = ApplyFloatOp(recMana, refType, val);
                    TrackFactor("recMana", sourceId ?? "stat", sourceType, val, recMana);
                    break;
                case "recManaMin":
                    recManaMin = ApplyFloatOp(recManaMin, refType, val);
                    TrackFactor("recManaMin", sourceId ?? "stat", sourceType, val, recManaMin);
                    break;
                case "manaMin":
                    manaMin = ApplyFloatOp(manaMin, refType, val);
                    TrackFactor("manaMin", sourceId ?? "stat", sourceType, val, manaMin);
                    break;
                case "shitArmor":
                    // AS3 `setSkillParam` writes `gg.shitArmor` — a UNIT field, not a Pers one
                    // (`Unit.as:160`). The alicorn row is the only effect that names it
                    // (`AllData.as:5320`, `<sk id='shitArmor' ref='add' v1='30'/>`), and the reset
                    // half is `Pers.defaultParams()`'s `gg.shitArmor = 20` (Pers.as:882) — see
                    // ResetToDefaults. Writing through to UnitStats is the same target the oracle
                    // writes, and it is what makes the Def-key shield (`sp_mshit`) take 30 fewer
                    // points per hit while the armour is worn.
                    if (_unitStats != null)
                    {
                        _unitStats.ShitArmor = ApplyFloatOp(_unitStats.ShitArmor, refType, val);
                        TrackFactor("shitArmor", sourceId ?? "stat", sourceType, val, _unitStats.ShitArmor);
                    }
                    break;
                case "shtrManaRes":
                    shtrManaRes = ApplyFloatOp(shtrManaRes, refType, val);
                    TrackFactor("shtrManaRes", sourceId ?? "stat", sourceType, val, shtrManaRes);
                    break;
                case "manaHPRes":
                    manaHPRes = ApplyFloatOp(manaHPRes, refType, val);
                    TrackFactor("manaHPRes", sourceId ?? "stat", sourceType, val, manaHPRes);
                    break;
                case "portMana":
                    portMana = ApplyFloatOp(portMana, refType, val);
                    TrackFactor("portMana", sourceId ?? "stat", sourceType, val, portMana);
                    break;
                case "teleMana":
                    teleMana = ApplyFloatOp(teleMana, refType, val);
                    TrackFactor("teleMana", sourceId ?? "stat", sourceType, val, teleMana);
                    break;
                case "teleManaMult":
                    teleManaMult = ApplyFloatOp(teleManaMult, refType, val);
                    TrackFactor("teleManaMult", sourceId ?? "stat", sourceType, val, teleManaMult);
                    break;
                case "alicornRunMana":
                    alicornRunMana = ApplyFloatOp(alicornRunMana, refType, val);
                    TrackFactor("alicornRunMana", sourceId ?? "stat", sourceType, val, alicornRunMana);
                    break;
                case "inMaxMagic":
                case "maxmana":
                    // AS3 Unit.maxmana. Reachable by name from a <sk> the same way inMaxMana is.
                    MaxMagicMana = ApplyFloatOp(MaxMagicMana, refType, val);
                    TrackFactor("inMaxMagic", sourceId ?? "stat", sourceType, val, MaxMagicMana);
                    break;
                case "eco":
                    eco = Mathf.RoundToInt(ApplyFloatOp(eco, refType, val));
                    TrackFactor("eco", sourceId ?? "stat", sourceType, val, eco);
                    break;
                case "sneakLurk":
                    sneakLurk = ApplyFloatOp(sneakLurk, refType, val);
                    TrackFactor("sneakLurk", sourceId ?? "stat", sourceType, val, sneakLurk);
                    break;
                // ── Destinations that already had a field but no case, so the modifier was dropped.
                //    Every one of these is referenced by authored content (skills and perks). ──
                case "kickDestroy":
                    kickDestroy = ApplyFloatOp(kickDestroy, refType, val);
                    TrackFactor("kickDestroy", sourceId ?? "stat", sourceType, val, kickDestroy);
                    break;
                case "radChild":
                    radChild = ApplyFloatOp(radChild, refType, val);
                    TrackFactor("radChild", sourceId ?? "stat", sourceType, val, radChild);
                    break;
                case "radX":
                    // AS3 `UnitPlayer.radX` — the radiation absorption multiplier, written by four
                    // `<sk id='radX'>` rows and (once wired) by the equipped armour's radVul. Without
                    // this case the rows were logged as unmodelled and every radiation perk was inert.
                    radX = ApplyFloatOp(radX, refType, val);
                    TrackFactor("radX", sourceId ?? "stat", sourceType, val, radX);
                    break;
                case "organMultPot":
                    organMultPot = ApplyFloatOp(organMultPot, refType, val);
                    TrackFactor("organMultPot", sourceId ?? "stat", sourceType, val, organMultPot);
                    break;
                case "reloadMult":
                    reloadMult = ApplyFloatOp(reloadMult, refType, val);
                    TrackFactor("reloadMult", sourceId ?? "stat", sourceType, val, reloadMult);
                    break;
                case "recoilMult":
                    recoilMult = ApplyFloatOp(recoilMult, refType, val);
                    TrackFactor("recoilMult", sourceId ?? "stat", sourceType, val, recoilMult);
                    break;
                case "jammedMult":
                    jammedMult = ApplyFloatOp(jammedMult, refType, val);
                    TrackFactor("jammedMult", sourceId ?? "stat", sourceType, val, jammedMult);
                    break;
                case "recyc":
                    recyc = ApplyFloatOp(recyc, refType, val);
                    TrackFactor("recyc", sourceId ?? "stat", sourceType, val, recyc);
                    break;
                case "jumpdy":
                    jumpdy = ApplyFloatOp(jumpdy, refType, val);
                    TrackFactor("jumpdy", sourceId ?? "stat", sourceType, val, jumpdy);
                    break;
                case "djumpdy":
                    djumpdy = ApplyFloatOp(djumpdy, refType, val);
                    TrackFactor("djumpdy", sourceId ?? "stat", sourceType, val, djumpdy);
                    break;
                case "freel":
                    freel = Mathf.RoundToInt(ApplyFloatOp(freel, refType, val));
                    TrackFactor("freel", sourceId ?? "stat", sourceType, val, freel);
                    break;
                case "upChance":
                    upChance = ApplyFloatOp(upChance, refType, val);
                    TrackFactor("upChance", sourceId ?? "stat", sourceType, val, upChance);
                    break;
                case "damPony":
                case "damZombie":
                case "damRobot":
                case "damInsect":
                case "damMonster":
                case "damAlicorn":
                    ApplyCreatureDamageMult(statId, refType, val, sourceId, sourceType);
                    break;
                case "petDam":
                    petDam = ApplyFloatOp(petDam, refType, val);
                    TrackFactor("petDam", sourceId ?? "stat", sourceType, val, petDam);
                    break;
                case "petSkin":
                    petSkin = ApplyFloatOp(petSkin, refType, val);
                    TrackFactor("petSkin", sourceId ?? "stat", sourceType, val, petSkin);
                    break;
                case "petVulner":
                    petVulner = ApplyFloatOp(petVulner, refType, val);
                    TrackFactor("petVulner", sourceId ?? "stat", sourceType, val, petVulner);
                    break;
                case "owlDam":
                    owlDam = ApplyFloatOp(owlDam, refType, val);
                    TrackFactor("owlDam", sourceId ?? "stat", sourceType, val, owlDam);
                    break;
                case "owlSkin":
                    owlSkin = ApplyFloatOp(owlSkin, refType, val);
                    TrackFactor("owlSkin", sourceId ?? "stat", sourceType, val, owlSkin);
                    break;
                case "owlVulner":
                    owlVulner = ApplyFloatOp(owlVulner, refType, val);
                    TrackFactor("owlVulner", sourceId ?? "stat", sourceType, val, owlVulner);
                    break;
                // Magazine capacities. AS3 reaches these through the `tip="m"` branch above, which
                // forces an additive application.
                case "maxmW":
                    maxmW = ApplyFloatOp(maxmW, refType, val);
                    TrackFactor("maxmW", sourceId ?? "stat", sourceType, val, maxmW);
                    break;
                case "maxm1":
                    maxm1 = ApplyFloatOp(maxm1, refType, val);
                    TrackFactor("maxm1", sourceId ?? "stat", sourceType, val, maxm1);
                    break;
                case "maxm2":
                    maxm2 = ApplyFloatOp(maxm2, refType, val);
                    TrackFactor("maxm2", sourceId ?? "stat", sourceType, val, maxm2);
                    break;
                case "maxm3":
                    maxm3 = ApplyFloatOp(maxm3, refType, val);
                    TrackFactor("maxm3", sourceId ?? "stat", sourceType, val, maxm3);
                    break;
                case "maxmM":
                    maxmM = ApplyFloatOp(maxmM, refType, val);
                    TrackFactor("maxmM", sourceId ?? "stat", sourceType, val, maxmM);
                    break;

                // The twelve ids that used to reach the default arm and warn. Each is a real Pers
                // field with an oracle consumer — see the field block near alicornRunMana for the
                // line references. All twelve arrive from a *set*-type <sk> row, so ApplyFloatOp
                // still honours the ref='mult' perk variants (teleEnemy, visiTrap) on top.
                case "visiTrap":
                    visiTrap = ApplyFloatOp(visiTrap, refType, val);
                    TrackFactor("visiTrap", sourceId ?? "stat", sourceType, val, visiTrap);
                    break;
                case "unitLevitMult":
                    unitLevitMult = ApplyFloatOp(unitLevitMult, refType, val);
                    TrackFactor("unitLevitMult", sourceId ?? "stat", sourceType, val, unitLevitMult);
                    break;
                case "teleEnemy":
                    teleEnemy = ApplyFloatOp(teleEnemy, refType, val);
                    TrackFactor("teleEnemy", sourceId ?? "stat", sourceType, val, teleEnemy);
                    break;
                case "teleSpeed":
                    teleSpeed = ApplyFloatOp(teleSpeed, refType, val);
                    TrackFactor("teleSpeed", sourceId ?? "stat", sourceType, val, teleSpeed);
                    break;
                case "teleAccel":
                    teleAccel = ApplyFloatOp(teleAccel, refType, val);
                    TrackFactor("teleAccel", sourceId ?? "stat", sourceType, val, teleAccel);
                    break;
                case "medic":
                    medic = ApplyFloatOp(medic, refType, val);
                    TrackFactor("medic", sourceId ?? "stat", sourceType, val, medic);
                    break;
                case "alicornHeal":
                    alicornHeal = ApplyFloatOp(alicornHeal, refType, val);
                    TrackFactor("alicornHeal", sourceId ?? "stat", sourceType, val, alicornHeal);
                    break;
                case "alicornPortMana":
                    alicornPortMana = ApplyFloatOp(alicornPortMana, refType, val);
                    TrackFactor("alicornPortMana", sourceId ?? "stat", sourceType, val, alicornPortMana);
                    break;
                case "alicornFlyMult":
                    alicornFlyMult = ApplyFloatOp(alicornFlyMult, refType, val);
                    TrackFactor("alicornFlyMult", sourceId ?? "stat", sourceType, val, alicornFlyMult);
                    break;
                case "alicornSkin":
                    alicornSkin = ApplyFloatOp(alicornSkin, refType, val);
                    TrackFactor("alicornSkin", sourceId ?? "stat", sourceType, val, alicornSkin);
                    break;
                case "alicornDexter":
                    alicornDexter = ApplyFloatOp(alicornDexter, refType, val);
                    TrackFactor("alicornDexter", sourceId ?? "stat", sourceType, val, alicornDexter);
                    break;
                case "alicornVulner":
                    alicornVulner = ApplyFloatOp(alicornVulner, refType, val);
                    TrackFactor("alicornVulner", sourceId ?? "stat", sourceType, val, alicornVulner);
                    break;

                // Seven more ids that had a FIELD on this class but no case, so the modifier was
                // dropped and the warning fired. Found by diffing every <sk id> in AllData.as against
                // the labels below: a field with no writer is the unambiguous case (unlike the ~30
                // ids that have neither, which need a destination designed first).
                case "ableFly":
                    ableFly = Mathf.RoundToInt(ApplyFloatOp(ableFly, refType, val));
                    TrackFactor("ableFly", sourceId ?? "stat", sourceType, val, ableFly);
                    break;
                case "infravis":
                    infravis = Mathf.RoundToInt(ApplyFloatOp(infravis, refType, val));
                    TrackFactor("infravis", sourceId ?? "stat", sourceType, val, infravis);
                    break;
                case "knocked":
                    knocked = ApplyFloatOp(knocked, refType, val);
                    TrackFactor("knocked", sourceId ?? "stat", sourceType, val, knocked);
                    break;
                case "tormoz":
                    tormoz = ApplyFloatOp(tormoz, refType, val);
                    TrackFactor("tormoz", sourceId ?? "stat", sourceType, val, tormoz);
                    break;
                case "lastCh":
                    lastCh = ApplyFloatOp(lastCh, refType, val);
                    TrackFactor("lastCh", sourceId ?? "stat", sourceType, val, lastCh);
                    break;
                case "pipEmpVulner":
                    pipEmpVulner = ApplyFloatOp(pipEmpVulner, refType, val);
                    TrackFactor("pipEmpVulner", sourceId ?? "stat", sourceType, val, pipEmpVulner);
                    break;
                case "potShad":
                    potShad = ApplyFloatOp(potShad, refType, val);
                    TrackFactor("potShad", sourceId ?? "stat", sourceType, val, potShad);
                    break;
                // ── The five potion-effect ids that had no case at all. `potion_shadow` writes three
                //    of them (atkPoss, visiMult, activateTrap), `potion_swim` two (h2oPlav,
                //    speedPlavMult), so without these the two potions were inert whatever the
                //    consumers did. Values are AS3's: an assign of 0/1 for the flags, a multiplier
                //    for the two rate fields.
                case "atkPoss":
                    atkPoss = Mathf.RoundToInt(ApplyFloatOp(atkPoss, refType, val));
                    TrackFactor("atkPoss", sourceId ?? "stat", sourceType, val, atkPoss);
                    break;
                case "visiMult":
                    visiMult = ApplyFloatOp(visiMult, refType, val);
                    TrackFactor("visiMult", sourceId ?? "stat", sourceType, val, visiMult);
                    break;
                case "activateTrap":
                    // `ref='mult' v1='0'` in both potion rows; 2 is the neutral seed, so this must
                    // stay an int — a 0.999 would still arm a mine (`Mine.as:315` tests == 0).
                    activateTrap = Mathf.RoundToInt(ApplyFloatOp(activateTrap, refType, val));
                    TrackFactor("activateTrap", sourceId ?? "stat", sourceType, val, activateTrap);
                    break;
                case "h2oPlav":
                    h2oPlav = ApplyFloatOp(h2oPlav, refType, val);
                    TrackFactor("h2oPlav", sourceId ?? "stat", sourceType, val, h2oPlav);
                    break;
                case "speedPlavMult":
                    speedPlavMult = ApplyFloatOp(speedPlavMult, refType, val);
                    TrackFactor("speedPlavMult", sourceId ?? "stat", sourceType, val, speedPlavMult);
                    break;

                // `Unit.as:246` — the swim gravity scale, `dy += World.ddy * ddyPlav` at `:1929`.
                // `potion_swim` multiplies it to 0, which is the difference between "buoyant" and
                // "weightless"; the locomotion's own `swimGravityScale` composes with this value.
                case "ddyPlav":
                    ddyPlav = ApplyFloatOp(ddyPlav, refType, val);
                    TrackFactor("ddyPlav", sourceId ?? "stat", sourceType, val, ddyPlav);
                    break;

                // The twelve perk payload ids that used to reach the default arm and warn — see the
                // field block near alicornVulner. Every one arrives from a *set*-type <sk> row (the
                // perk's rank-1 value is `v1`, and `Evaluate` reads it by rank), so `ApplyFloatOp`
                // assigns on the first rank and the ref='mult' variants would still multiply.
                case "bigGunsSlow":
                    bigGunsSlow = Mathf.RoundToInt(ApplyFloatOp(bigGunsSlow, refType, val));
                    TrackFactor("bigGunsSlow", sourceId ?? "stat", sourceType, val, bigGunsSlow);
                    break;
                case "drotMult":
                    drotMult = ApplyFloatOp(drotMult, refType, val);
                    TrackFactor("drotMult", sourceId ?? "stat", sourceType, val, drotMult);
                    break;
                case "grenader":
                    grenader = Mathf.RoundToInt(ApplyFloatOp(grenader, refType, val));
                    TrackFactor("grenader", sourceId ?? "stat", sourceType, val, grenader);
                    break;
                case "explRadMult":
                    explRadMult = ApplyFloatOp(explRadMult, refType, val);
                    TrackFactor("explRadMult", sourceId ?? "stat", sourceType, val, explRadMult);
                    break;
                case "sapper":
                    sapper = ApplyFloatOp(sapper, refType, val);
                    TrackFactor("sapper", sourceId ?? "stat", sourceType, val, sapper);
                    break;
                case "autoExpl":
                    autoExpl = ApplyFloatOp(autoExpl, refType, val);
                    TrackFactor("autoExpl", sourceId ?? "stat", sourceType, val, autoExpl);
                    break;
                case "bitsMult":
                    bitsMult = ApplyFloatOp(bitsMult, refType, val);
                    TrackFactor("bitsMult", sourceId ?? "stat", sourceType, val, bitsMult);
                    break;
                case "barahlo":
                    barahlo = Mathf.RoundToInt(ApplyFloatOp(barahlo, refType, val));
                    TrackFactor("barahlo", sourceId ?? "stat", sourceType, val, barahlo);
                    break;
                case "armorVulner":
                    armorVulner = ApplyFloatOp(armorVulner, refType, val);
                    TrackFactor("armorVulner", sourceId ?? "stat", sourceType, val, armorVulner);
                    break;
                case "himTimeMult":
                    himTimeMult = ApplyFloatOp(himTimeMult, refType, val);
                    TrackFactor("himTimeMult", sourceId ?? "stat", sourceType, val, himTimeMult);
                    break;
                case "himBadMult":
                    himBadMult = ApplyFloatOp(himBadMult, refType, val);
                    TrackFactor("himBadMult", sourceId ?? "stat", sourceType, val, himBadMult);
                    break;

                default:
                    // AS3 Pers is dynamic: a perk's <sk id='pistolPrec'> becomes pers.pistolPrec, which
                    // Weapon.setPers reads back through `pers[perk + "Prec"]` (Weapon.as:1002-1040).
                    // Those have a real consumer, so they are STORED rather than warned about. The
                    // whitelist is prefix-exact on the ten weapon families — see IsWeaponPerkStatId —
                    // which is what keeps the lookalikes out (owlDam / petDam / teleSpeed end in a
                    // suffix but their prefix is not a weapon family, and each has its own case).
                    if (IsWeaponPerkStatId(statId))
                    {
                        float cur = weaponPerkStats.TryGetValue(statId, out float prev) ? prev : 0f;
                        float updated = ApplyFloatOp(cur, refType, val);
                        weaponPerkStats[statId] = updated;
                        TrackFactor(statId, sourceId ?? "perk", sourceType, val, updated);
                        break;
                    }

                    // A stat the content authors reference but this class has no destination for.
                    // AS3 would have applied it (`this[id] = _loc5_` on the Pers object); here it is
                    // recorded for the UI only. Logged once per id so the gap is visible rather than
                    // silently swallowed — see the RPG evaluation's "67 of 155 statIds" finding.
                    WarnUnmappedStat(statId, sourceId);
                    TrackFactor(statId, sourceId ?? "stat", sourceType, val, val);
                    break;
            }
        }

        // One line per unmapped statId, not one per application: a skill or perk is re-evaluated on
        // every RecalculateStats, which happens on every stage change and every level-up.
        private readonly HashSet<string> _warnedUnmappedStats = new HashSet<string>();

        /// <summary>
        /// Every statId that has reached <see cref="ApplyNamedStat"/>'s <c>default</c> arm since this
        /// instance was created, i.e. every modifier the class silently dropped.
        /// </summary>
        /// <remarks>
        /// <para><b>Why the warning alone is not enough.</b> <see cref="WarnUnmappedStat"/> is the
        /// only signal that a stat has no destination, and it is a <c>Debug.LogWarning</c> — a log
        /// line, once per id, that no assertion can read deterministically and that a player never
        /// sees. Twelve perk payloads were dropped this way for the whole life of the port while the
        /// log said so, because nothing ever <i>failed</i>. This property is the same set as data, so
        /// <c>PerkEffectCoverageTests</c> can assert it is empty over all 84 perks at every rank —
        /// which turns a warning nobody read into a red test.</para>
        ///
        /// <para>It is a live view, not a copy: <see cref="ClearUnmappedStatIds"/> exists so a test
        /// can reset between cases without a new instance.</para>
        /// </remarks>
        public IReadOnlyCollection<string> UnmappedStatIds => _warnedUnmappedStats;

        /// <summary>Forgets the recorded ids. For tests that apply several scenarios on one instance.</summary>
        public void ClearUnmappedStatIds() => _warnedUnmappedStats.Clear();

        private void WarnUnmappedStat(string statId, string sourceId)
        {
            if (!_warnedUnmappedStats.Add(statId)) return;
            Debug.LogWarning(
                $"[CharacterStats] '{statId}' (from '{sourceId ?? "?"}') has no destination in " +
                "ApplyNamedStat, so this modifier has no effect. Add a case for it, or drop it " +
                "from AllData.as. Further occurrences of this id are not logged.");
        }

        /// <summary>
        /// The six per-creature-family damage multipliers (AS3 <c>damPony</c>, <c>damZombie</c>,
        /// <c>damRobot</c>, <c>damInsect</c>, <c>damMonster</c>, <c>damAlicorn</c>). Grouped because
        /// they are one behaviour — a damage multiplier keyed by the target's family — and a
        /// per-family case block would be six copies of the same three lines.
        /// </summary>
        private void ApplyCreatureDamageMult(string statId, string refType, float val, string sourceId,
                                            string sourceType = "stat")
        {
            switch (statId)
            {
                case "damPony": damPony = ApplyFloatOp(damPony, refType, val); break;
                case "damZombie": damZombie = ApplyFloatOp(damZombie, refType, val); break;
                case "damRobot": damRobot = ApplyFloatOp(damRobot, refType, val); break;
                case "damInsect": damInsect = ApplyFloatOp(damInsect, refType, val); break;
                case "damMonster": damMonster = ApplyFloatOp(damMonster, refType, val); break;
                case "damAlicorn": damAlicorn = ApplyFloatOp(damAlicorn, refType, val); break;
                default: return;
            }
            TrackFactor(statId, sourceId ?? "stat", sourceType, val, GetCreatureDamageMult(statId));
        }

        private float GetCreatureDamageMult(string statId)
        {
            switch (statId)
            {
                case "damPony": return damPony;
                case "damZombie": return damZombie;
                case "damRobot": return damRobot;
                case "damInsect": return damInsect;
                case "damMonster": return damMonster;
                case "damAlicorn": return damAlicorn;
                default: return 1f;
            }
        }

        private static float ApplyFloatOp(float current, string refType, float val)
        {
            if (refType == "add") return current + val;
            if (refType == "mult") return current * val;
            return val;
        }

        /// <summary>
        /// Applies limb trauma effects from AllData.as trauma perks (AS3 Pers.as:1978 traumaParameters).
        /// </summary>
        private void ApplyTraumaModifiers()
        {
            if (skillDatabase == null) return;

            if (headSt > 0)
            {
                var p = skillDatabase.GetPerk("trauma_head");
                if (p != null && p.modifiers != null)
                {
                    int rank = Mathf.Min(headSt, 3);
                    foreach (var mod in p.modifiers)
                        StatModifierApplier.Apply(this, mod, rank, rank, "trauma_head");
                }
            }

            if (torsSt > 0)
            {
                var p = skillDatabase.GetPerk("trauma_tors");
                if (p != null && p.modifiers != null)
                {
                    int rank = Mathf.Min(torsSt, 3);
                    foreach (var mod in p.modifiers)
                        StatModifierApplier.Apply(this, mod, rank, rank, "trauma_tors");
                }
            }

            if (legsSt > 0)
            {
                var p = skillDatabase.GetPerk("trauma_legs");
                if (p != null && p.modifiers != null)
                {
                    int rank = Mathf.Min(legsSt, 3);
                    foreach (var mod in p.modifiers)
                        StatModifierApplier.Apply(this, mod, rank, rank, "trauma_legs");
                }
            }

            if (bloodSt > 0)
            {
                var p = skillDatabase.GetPerk("trauma_blood");
                if (p != null && p.modifiers != null)
                {
                    int rank = Mathf.Min(bloodSt, 3);
                    foreach (var mod in p.modifiers)
                        StatModifierApplier.Apply(this, mod, rank, rank, "trauma_blood");
                }
            }

            if (manaSt > 0)
            {
                var p = skillDatabase.GetPerk("trauma_mana");
                if (p != null && p.modifiers != null)
                {
                    foreach (var mod in p.modifiers)
                        StatModifierApplier.Apply(this, mod, manaSt, manaSt, "trauma_mana");
                }
            }

            if (manaSt >= 4)
            {
                levitOn = 0;
                isDJ = 0;
                spellsPoss = 0;
            }
        }

        /// <summary>
        /// Apply organ damage according to AS3 distribution (Pers.as:1659 damage):
        /// 20% Head (x2 damage)
        /// 40% Torso (or poison/venom)
        /// 40% Legs
        /// </summary>
        public void ApplyOrganDamage(float damage, int damageType = 0, bool forceFatal = false)
        {
            // AS3 Pers.as:1662-1665 — a forced-fatal hit discards the incoming number and uses a
            // fraction of max organ HP instead.
            if (forceFatal) damage = dieDamage * inMaxHP;

            if (damage <= 0f) return;

            // AS3:1666-1669 — internal and bleeding damage never reach the organ roll at all.
            if (damageType == (int)DamageType.Internal || damageType == (int)DamageType.Bleed) return;

            // AS3:1670-1673 — necrotic is cut to a tenth before the multipliers.
            if (damageType == (int)DamageType.Necrotic) damage *= 0.1f;

            damage *= organMult;
            damage *= organMultPot;

            // AS3:1675-1678 — the Rad Child perk scales every organ hit by the player's remaining
            // health headroom: `param1 *= (this.gg.maxhp - this.gg.rad) / this.gg.maxhp`. With no
            // radiation the factor is 1, so the provider being absent (an NPC, a rig with no player)
            // leaves damage untouched.
            if (radChild > 0f && RadiationProvider != null)
            {
                float maxHp = BoundUnitStats != null ? BoundUnitStats.MaxHp.Value : 0f;
                if (maxHp > 0f)
                {
                    float rad = RadiationProvider();
                    float headroom = (maxHp - rad) / maxHp;
                    if (headroom < 0f) headroom = 0f;
                    damage *= headroom;
                }
            }

            float roll = CombatRng.NextFloat();
            if (roll < 0.2f)
            {
                // Head hit. AS3:1683-1686 — the x2 is skipped on a forced-fatal hit.
                if (!forceFatal) damage *= 2f;
                int oldStage = PFE.Sim.RPG.OrganStageRules.StageFor(headHp, inMaxHP);
                headHp -= damage;
                if (headHp < headMin) headHp = headMin;
                if (headHp <= 0f)
                {
                    headHp = 1f;
                    Die();
                }

                headSt = PFE.Sim.RPG.OrganStageRules.StageFor(headHp, inMaxHP);
                if (headSt != oldStage)
                {
                    NotifyTraumaChanged(1, headSt);
                    RecalculateStats();
                }
            }
            else if (roll < 0.6f
                     || damageType == (int)DamageType.Poison
                     || damageType == (int)DamageType.Venom)
            {
                // AS3:1708 — the torso branch is taken by a roll under 0.6 OR by poison/venom.
                // The port used to test the literal `10`, which is D_ACID in its own DamageType
                // enum; D_POISON is 12 and D_VENOM is 7, so neither ever reached here.
                int oldStage = PFE.Sim.RPG.OrganStageRules.StageFor(torsHp, inMaxHP);
                torsHp -= damage;
                if (torsHp < torsMin) torsHp = torsMin;
                if (torsHp <= 0f)
                {
                    torsHp = 1f;
                    Die();
                }

                torsSt = PFE.Sim.RPG.OrganStageRules.StageFor(torsHp, inMaxHP);
                if (torsSt != oldStage)
                {
                    NotifyTraumaChanged(2, torsSt);
                    RecalculateStats();
                }
            }
            else
            {
                // Legs hit
                int oldStage = PFE.Sim.RPG.OrganStageRules.StageFor(legsHp, inMaxHP);
                legsHp -= damage;
                if (legsHp < legsMin) legsHp = legsMin;
                if (legsHp <= 0f)
                {
                    legsHp = 1f;
                    Die();
                }

                legsSt = PFE.Sim.RPG.OrganStageRules.StageFor(legsHp, inMaxHP);
                if (legsSt != oldStage)
                {
                    NotifyTraumaChanged(3, legsSt);
                    RecalculateStats();
                }
            }
        }

        /// <summary>
        /// AS3 <c>Pers.die()</c> (<c>Pers.as:1756-1769</c>). Raised by every organ that reaches zero.
        /// The caller (<see cref="PFE.Entities.Player.PlayerController"/>) owns what dying means.
        /// </summary>
        private void Die()
        {
            Debug.Log("[CharacterStats] An organ reached zero — dying (AS3 Pers.die()).");
            onDeath?.Invoke();
        }

        /// <summary>
        /// Apply blood damage (AS3 Pers.as:1771 bloodDamage).
        ///
        /// <para><b>Gated on damage type.</b> AS3 wraps the entire body in
        /// <c>if(param2 == D_BLEED || D_BLADE || D_BUL || D_FANG)</c>, so any other type does
        /// nothing; the port applied every call. The amount is also <i>random</i> in AS3
        /// (<c>Math.random() * param1</c>), and bullets and fangs are halved.</para>
        /// </summary>
        public void ApplyBloodDamage(float damage, int damageType = 0)
        {
            if (damage <= 0f) return;

            bool bleeds = damageType == (int)DamageType.Bleed
                          || damageType == (int)DamageType.Blade
                          || damageType == (int)DamageType.PhysicalBullet
                          || damageType == (int)DamageType.Fang;
            if (!bleeds) return;

            damage *= 3f * organMult;
            damage *= CombatRng.NextFloat();
            if (damageType == (int)DamageType.PhysicalBullet || damageType == (int)DamageType.Fang)
            {
                damage *= 0.5f;
            }

            int oldStage = PFE.Sim.RPG.OrganStageRules.StageFor(bloodHp, inMaxHP);
            bloodHp -= damage;
            if (bloodHp < bloodMin) bloodHp = bloodMin;
            if (bloodHp <= 0f)
            {
                bloodHp = 1f;
                Die();
            }

            bloodSt = PFE.Sim.RPG.OrganStageRules.StageFor(bloodHp, inMaxHP);
            if (bloodSt != oldStage)
            {
                NotifyTraumaChanged(4, bloodSt);
                RecalculateStats();
            }
        }

        /// <summary>
        /// Apply mana damage (AS3 Pers.as:1810 manaDamage).
        /// </summary>
        public void ApplyManaDamage(float damage)
        {
            if (damage <= 0f) return;

            int oldStage = PFE.Sim.RPG.OrganStageRules.StageFor(manaHp, inMaxMana);
            manaHp -= damage;

            // AS3:1822-1829 — the difficulty's floor applies first, then the zero clamp. The port
            // used a bare Mathf.Max(0, ...), which dropped the floor (AS3 sets manaMin to 56 under
            // the `nomed` trigger and 0 otherwise).
            if (manaMin > 0f && manaHp < 1f) manaHp = 1f;
            if (manaHp < 0f) manaHp = 0f;

            manaSt = PFE.Sim.RPG.OrganStageRules.StageFor(manaHp, inMaxMana);
            if (manaSt != oldStage)
            {
                NotifyTraumaChanged(5, manaSt);
                RecalculateStats();
            }
        }

        /// <summary>
        /// Everything the per-tick mana block needs to know about the rest of the player.
        /// A struct rather than parameters so the driver cannot silently omit a flag — the
        /// named fields force each one to be considered.
        /// </summary>
        public struct ManaTickState
        {
            /// <summary>AS3 <c>teleObj</c> — a prop is currently held by telekinesis.</summary>
            public bool TelekinesisActive;

            /// <summary>AS3 <c>teleSqrtMassa</c> — the square root of the held prop's mass.</summary>
            public float TelekinesisSqrtMass;

            /// <summary>AS3 <c>levit == 1</c>.</summary>
            public bool Levitating;

            /// <summary>
            /// AS3 <c>levitup</c> — ascending while levitating.
            ///
            /// <para><b>AS3 multiplies this branch by <c>grav</c></b> (<c>UnitPlayer.as:1313</c>,
            /// <c>dmana -= levitDManaUp * grav + levitDMana</c>), and <c>grav</c> is <i>not</i> a
            /// constant 1 — it is the room's gravity, assigned from <c>loc.grav</c> at <c>:785</c> and
            /// zeroed at <c>:789</c> when the room has none. This port has no room-gravity plumbing on
            /// this path yet, so it assumes <c>grav == 1</c>. That is a <b>known, deliberate
            /// simplification</b>, correct for normal-gravity rooms and wrong for a zero-g room, where
            /// AS3 charges only <c>levitDMana</c> (5) to ascend instead of 25. If rooms gain gravity,
            /// add the multiplier here rather than to the caller.</para>
            /// </summary>
            public bool LevitatingUp;
            /// <summary>AS3's alicorn branch: flying, running, and turning (<c>UnitPlayer.as:1333</c>).</summary>
            public bool AlicornRunning;

            /// <summary>
            /// AS3 <c>cryst</c> (<c>UnitPlayer.as:1302</c>) — the crystal state suppresses the
            /// regen path in the same upkeep branch as holding/levitating.
            /// </summary>
            public bool Crystal;

            /// <summary>
            /// Debug infinite-mana switch. When set, the upkeep branch neither drains the budget nor
            /// wounds the mana organ, so a held object is never dropped for want of mana.
            /// </summary>
            public bool InfiniteMana;
        }

        /// <summary>
        /// AS3's affordability test for a budget spend, including the full-pool bypass.
        ///
        /// <para><c>UnitPlayer.as:1633</c> reads
        /// <c>mana &lt; pers.portMana * pers.allDManaMult &amp;&amp; mana &lt; maxmana * 0.99</c> — so a
        /// pool at or above 99% of its ceiling may act <i>regardless of cost</i>. The same shape
        /// appears at <c>:1662</c>, <c>WMagic.as:67</c> and <c>Weapon.as:1845</c>. It looks like a
        /// bug and is almost certainly one, but it is the oracle, so it is preserved rather than
        /// corrected — and it is only reachable because the ceiling is now the correct 1000.</para>
        /// </summary>
        public bool CanAffordMagicMana(float cost)
        {
            return CanAffordMagic(MagicMana, MaxMagicMana, cost);
        }

        /// <summary>
        /// The rule behind <see cref="CanAffordMagicMana"/>, as a static so a caller holding only a
        /// <see cref="UnitStats"/> — which carries the budget but not the organs — can apply the
        /// <i>same</i> rule instead of a second copy of it.
        ///
        /// <para>There is exactly one caller of this shape outside this class:
        /// <c>PlayerLocomotionController.HasManaForTeleport</c>'s fallback, reached when the abilities
        /// component is not a <c>PlayerLocomotionAbilities</c> or has no organs attached. A bare
        /// <c>mana &gt;= cost</c> there would silently drop the bypass, which is precisely the kind of
        /// two-copies-drift the full-pool rule invites.</para>
        /// </summary>
        public static bool CanAffordMagic(float currentMana, float maxMana, float cost)
        {
            return currentMana >= cost || currentMana >= maxMana * 0.99f;
        }

        /// <summary>
        /// One AS3 frame of the mana block — <c>UnitPlayer.as:1302-1361</c>, verbatim.
        ///
        /// <para><b>One call = one tick = one AS3 frame.</b> Per <see cref="PFE.Core.ISimTickable"/>'s
        /// rule, frame counters stay frames: there is deliberately no <c>deltaTime</c> here, and
        /// converting AS3's per-frame constants into per-second ones is the bug this replaces.</para>
        ///
        /// <para><b>Both pools move, with different scalars.</b> The upkeep branch spends the
        /// BUDGET (<c>mana += dmana</c>, scaled by <c>allDManaMult</c>) <i>and</i> wounds the ORGAN
        /// (<c>manaDamage(-dmana * teleMana * teleManaMult)</c>, and a third of that when only
        /// holding a prop). That coupling is the reason the two pools exist at all; a single pool
        /// can only do one of the two.</para>
        ///
        /// <para><b>The <c>dmana</c> carry-over is an oracle quirk, preserved on purpose.</b>
        /// AS3 declares <c>dmana</c> on <c>Unit</c>, resets it only inside the upkeep branch
        /// (<c>:1304</c>), and then the idle branch reads the <i>previous</i> frame's value:
        /// <c>if (dmana &lt; recManaMin*shtrManaRes) dmana = ...; dmana += recMana*shtrManaRes;</c>.
        /// On consecutive idle frames that compounds, so the budget refills quadratically rather
        /// than linearly — which is what makes 0.012/frame a usable regen rate instead of a
        /// 46-minute wait. Reproducing it is a deliberate choice; "fixing" it to a flat
        /// <c>recMana</c> per tick would be a divergence, not a cleanup.</para>
        /// </summary>
        public void TickMana(in ManaTickState state)
        {
            float dmana = _manaDelta;

            if (state.TelekinesisActive || state.Levitating || state.Crystal)
            {
                dmana = 0f;

                if (!state.InfiniteMana)
                {
                    if (state.TelekinesisActive)
                    {
                        dmana -= state.TelekinesisSqrtMass * teleMult;
                    }

                    if (state.Levitating)
                    {
                        // AS3: `dmana -= pers.levitDManaUp * grav + pers.levitDMana` while ascending.
                        dmana -= state.LevitatingUp
                            ? levitDManaUp + levitDMana
                            : levitDMana;
                    }

                    dmana *= allDManaMult;

                    if (teleMana > 0f)
                    {
                        // The organ wound. AS3:1325 uses the full drain while levitating;
                        // AS3:1329 uses a third of it when only a prop is held.
                        float wound = state.Levitating
                            ? -dmana * teleMana * teleManaMult
                            : -dmana / 3f * teleMana * teleManaMult;

                        ApplyManaDamage(wound);
                    }
                }
            }
            else if (state.AlicornRunning)
            {
                dmana = -alicornRunMana;
            }
            else
            {
                if (dmana < recManaMin * shtrManaRes)
                {
                    dmana = recManaMin * shtrManaRes;
                }
                dmana += recMana * shtrManaRes;
            }

            _manaDelta = dmana;

            MagicMana = Mathf.Min(MagicMana + dmana, MaxMagicMana);

            // AS3:1357-1359 — the organ only tops up while it is BELOW manaMin. With the default
            // manaMin of 0 this never fires, which is exactly why the organ has no regeneration.
            if (manaHp < manaMin)
            {
                manaHp += manaHPRes;
            }
        }

        /// <summary>
        /// One frame of passive healing — AS3 <c>UnitPlayer.actions()</c>: the banked potion pool
        /// (<c>:953-962</c>), then the regeneration implant (<c>:963-967</c>), then the Alicorn Armor
        /// (<c>:968-990</c>), <b>in that order</b>. Driven once per authoritative tick by
        /// <c>PlayerHealthRegenTicker</c>.
        ///
        /// <para><b>Why this is a method here and a rule in <c>PFE.Sim</c>.</b> Same split as
        /// <see cref="TickMana"/>: each expression is pinned offline
        /// (<c>PFE.Sim.RPG.HealOverTimeRules</c>, <c>HealthRegenRules</c>, <c>AlicornArmorRules</c>), the
        /// field plumbing lives on the class that owns the fields. The inputs are all already here —
        /// <c>healHp</c>/<c>healMult</c>/<c>metaMult</c> for the bank,
        /// <c>regenFew</c>/<c>regenMax</c> from the held-item <c>&lt;sk&gt;</c> rows, and
        /// <c>BoundUnitStats</c> for the hp.</para>
        ///
        /// <para><b>What this fixes.</b> Two things, and both were the same kind of defect — an
        /// expression with no reader.</para>
        /// <list type="bullet">
        /// <item><c>impl_regen</c> — the doctor's 15 000-cap regeneration implant — writes
        /// <c>regenFew 0.1</c> / <c>regenMax 0.25</c> and, until this method existed, nothing read either
        /// field: the implant was purchasable, visible in the stat dump, and completely inert.</item>
        /// <item><c>@hhplong</c> — the timed half of every health potion — was summed into the instant
        /// <c>Heal()</c> by <c>PlayerInventory</c>, because no pool existed to bank it in. A potion paid
        /// out in one frame instead of over ten to seventy seconds, and the part that did not fit under
        /// the health ceiling was destroyed rather than kept.</item>
        /// </list>
        ///
        /// <para><b>The order is the oracle's and it is load-bearing.</b> All three blocks write
        /// <c>hp</c> in one <c>actions()</c>, so a frame that drains the bank and regenerates pays both.
        /// The previous version of this method put the Alicorn block first and <c>return</c>ed from it,
        /// which meant an alicorn-form player got neither the implant nor the bank — a divergence the
        /// oracle does not have (<c>:968</c> is an <c>if</c>, not an <c>else</c>).</para>
        /// </summary>
        public void TickHealthRegen()
        {
            UnitStats unit = BoundUnitStats;
            if (unit == null) return;

            // AS3's `actions()` is not called for a corpse, and `setSost` zeroes the bank on every
            // state change (`UnitPlayer.as:3427`: `this.healhp = shithp = 0`). The port has no `sost`,
            // so death stands in for the state change: dropping the bank here is what stops a dose
            // drunk before a death from paying out on respawn. Regen's own `hp > 0` guard is inside
            // its rule; the bank's block has none in the oracle, so the gate has to be here.
            if (!unit.IsAlive)
            {
                healHp = 0f;
                return;
            }

            // 1. The banked potion heal — `UnitPlayer.as:953-962`. FIRST, ahead of regen and the
            //    Alicorn block, because that is the order they sit in `actions()`. The health goes
            //    through Heal() rather than a direct write: the oracle clamps this block to
            //    `maxhp - rad` exactly as it clamps `heal()`, and Heal() already owns that ceiling.
            //    The bank is spent even when nothing fits — `HealOverTimeRules` explains why that is
            //    not a bug.
            if (healHp > 0f)
            {
                PFE.Sim.RPG.HealOverTimeStep step =
                    PFE.Sim.RPG.HealOverTimeRules.Step(healHp, healMult, metaMult);

                healHp = step.Pool;
                unit.Heal(step.Heal);
            }

            // 2. The implant — `UnitPlayer.as:963-967`. Guarded rather than early-returned, because
            //    the Alicorn block below runs after it in the oracle (`:968` is an `if`, not an
            //    `else`) and an early return here would silently disable it for a player with no
            //    implant.
            if (regenFew > 0f)
            {
                float maxHp = unit.MaxHp.Value;

                if (maxHp > 0f)
                {
                    float rad = RadiationProvider != null ? RadiationProvider() : 0f;
                    float hp = unit.CurrentHp.Value;

                    float newHp = PFE.Sim.RPG.HealthRegenRules.Step(hp, maxHp, rad, regenFew, regenMax);
                    if (newHp != hp)
                    {
                        // Written directly, not through Heal(): AS3 does `hp += regenFew` on the
                        // unit's own field, and Heal()'s clamp to the radiation ceiling is the *other*
                        // half of the oracle's rule (the `hp < min(...)` guard above), already applied
                        // by the rule.
                        unit.CurrentHp.Value = newHp;
                    }
                }
            }

            // 3. The Alicorn Armor's own regeneration. AS3 `UnitPlayer.as:968-990`:
            //    `if(World.w.alicorn && sost == 1)` tops up hp by `pers.alicornHeal` and the mana ORGAN
            //    by `pers.alicornManaHeal`, every frame, with no `regenFew` gate and no radiation
            //    ceiling. A different block from the implant's, which is why it cannot live inside the
            //    guard above — but it is not an alternative to it either, which is why this is no
            //    longer the `return` it used to be.
            if (IsAlicornForm)
            {
                AlicornRegenStep step = AlicornArmorRules.RegenStep(
                    unit.CurrentHp.Value, unit.MaxHp.Value, alicornHeal,
                    manaHp, inMaxMana, alicornManaHeal);

                if (step.Hp != unit.CurrentHp.Value)
                {
                    unit.CurrentHp.Value = step.Hp;
                }

                if (step.ManaOrgan != manaHp)
                {
                    manaHp = step.ManaOrgan;
                    manaSt = PFE.Sim.RPG.OrganStageRules.StageFor(manaHp, inMaxMana);
                }
            }
        }

        /// <summary>
        /// One frame of the air supply — AS3 <c>UnitPlayer.control()</c>'s <c>isPlav</c> block,
        /// <c>UnitPlayer.as:1362-1389</c>. Returns the drowning damage the caller must apply, and
        /// writes the meter back.
        ///
        /// <para><b>Why the damage is returned rather than applied here.</b> The wound is
        /// <c>damage(maxhp/500, D_INSIDE, null, true)</c> — a unit-level operation with a death
        /// check, a damage number and an armour bypass. <c>CharacterStats</c> owns the pools, not the
        /// unit, so the ticker hands it to <c>UnitController</c>; see <c>PlayerBreathTicker</c>.
        /// <c>TickHealthRegen</c> can write <c>CurrentHp</c> directly because a regeneration is a
        /// pool write, not a hit.</para>
        ///
        /// <para><b><c>submerged</c> is <c>isPlav</c>, not <c>inWater</c>.</b> Only the 75 % sample
        /// drains (<c>Unit.as:2632-2641</c>); a player bobbing at the surface with their head out does
        /// not drown, and the port's <c>IsFullySubmerged</c> is the same sample.</para>
        /// </summary>
        public float TickBreath(bool submerged)
        {
            h2o = BreathRules.Step(h2o, submerged, h2oPlav, maxHp, out float damage);
            return damage;
        }

        /// <summary>
        /// Heal specific organ (AS3 Pers.as:1841 heal).
        /// organType: 1=head, 2=torso, 3=legs, 4=all physical, 5=blood, 6=mana.
        ///
        /// <para><b>0 is a real value, not "unset".</b> <c>Pers.heal(amount, 0)</c> — the default at
        /// every call site that does not name an organ (<c>Invent.usePotion</c>'s
        /// <c>pers.heal(pot.@horgan, norgan)</c> with <c>norgan = 0</c>) — heals the <b>most damaged</b>
        /// organ, and the ladder is the oracle's own (<c>Pers.as:1846-1860</c>): legs only if strictly
        /// below both others, then head if strictly below the torso, else the torso. Ties therefore go
        /// to the torso, then the head. The port used to heal all three here, which made every
        /// <c>firstaid</c>/<c>doctor</c>/<c>surgeon</c> a full-body kit.</para>
        /// </summary>
        public void HealOrgan(float amount, int organType = 4)
        {
            if (amount <= 0f) return;

            // `if(param2 == 0)` — the most-wounded organ, ties broken exactly as above.
            if (organType == 0)
            {
                if (legsHp < headHp && legsHp < torsHp) organType = 3;
                else if (headHp < torsHp) organType = 1;
                else organType = 2;
            }

            if (organType == 1 || organType == 4)
            {
                headHp = Mathf.Min(inMaxHP, headHp + amount);
                headSt = PFE.Sim.RPG.OrganStageRules.StageFor(headHp, inMaxHP);
            }
            if (organType == 2 || organType == 4)
            {
                torsHp = Mathf.Min(inMaxHP, torsHp + amount);
                torsSt = PFE.Sim.RPG.OrganStageRules.StageFor(torsHp, inMaxHP);
            }
            if (organType == 3 || organType == 4)
            {
                legsHp = Mathf.Min(inMaxHP, legsHp + amount);
                legsSt = PFE.Sim.RPG.OrganStageRules.StageFor(legsHp, inMaxHP);
            }
            if (organType == 5)
            {
                bloodHp = Mathf.Min(inMaxHP, bloodHp + amount);
                bloodSt = PFE.Sim.RPG.OrganStageRules.StageFor(bloodHp, inMaxHP);
            }
            if (organType == 6)
            {
                manaHp = Mathf.Min(inMaxMana, manaHp + amount);
                manaSt = PFE.Sim.RPG.OrganStageRules.StageFor(manaHp, inMaxMana);
            }

            RecalculateStats();
        }

        /// <summary>
        /// Fully restore all organs (AS3 Pers.as:1945 healAll).
        /// </summary>
        public void HealAll()
        {
            headHp = inMaxHP;
            torsHp = inMaxHP;
            legsHp = inMaxHP;
            bloodHp = inMaxHP;
            manaHp = inMaxMana;

            headSt = 0;
            torsSt = 0;
            legsSt = 0;
            bloodSt = 0;
            manaSt = 0;

            if (_unitStats != null)
            {
                _unitStats.CurrentHp.Value = maxHp;
                // AS3 healAll (Pers.as:1945) restores the ORGAN tracks only; it does not refill
                // Unit.mana. A full heal therefore leaves the magic budget where it was.
            }

            RecalculateStats();
        }

        /// <summary>
        /// Returns effective skill check value (AS3 Pers.as:2314 getLockTip).
        /// 1=lockpick, 2=hacker, 3=remine, 4=repair weapon, 5=repair armor, 6=signal.
        /// </summary>
        public int GetLockTip(int lockType)
        {
            switch (lockType)
            {
                case 1:
                    return possLockPick > 0 ? lockPick : -100;
                case 2:
                    return hacker;
                case 3:
                    return remine;
                case 4:
                case 5:
                    return repair;
                case 6:
                    return signal;
                default:
                    return 0;
            }
        }

        /// <summary>
        /// AS3 <c>Pers.getLockMaster</c> (<c>Pers.as:2356-2367</c>) — the <b>quality tier</b> the actor
        /// can open, compared against a container's <c>locklevel</c>.
        ///
        /// <para><b>This is a different number from <see cref="GetLockTip"/>.</b> The skill is rolled
        /// against the lock's <i>difficulty</i>; the master is a <i>gate</i>: when
        /// <c>master &lt; lockLevel</c> the attempt is a <b>guaranteed failure</b> no matter how good
        /// the roll (<c>Interact.as:1017-1020</c>). It is raised by the same perks that raise the skill
        /// (<c>AllData.as:6034</c>, <c>:6045</c>), which is why the two are easy to conflate.</para>
        ///
        /// <para>Every tip except a pick and a terminal answers <b>100</b> — the gate never fires for
        /// them.</para>
        /// </summary>
        public int GetLockMaster(int lockType)
        {
            switch (lockType)
            {
                case 1:
                    return unlockMaster;
                case 2:
                    return hackerMaster;
                default:
                    return 100;
            }
        }

        /// <summary>
        /// AS3 <c>Pers.getLockPickTime</c> (<c>Pers.as:2381-2389</c>) — how long one attempt takes, in
        /// ticks, given the lock's difficulty and its tip.
        ///
        /// <para><b>The 0.6 is a skill bonus, not a penalty.</b> <c>if(lock &lt; getLockTip(tip))</c> —
        /// a lock <i>below</i> your rank is worked 40% faster. The comparison is against the
        /// <b>difficulty</b> (<c>param1</c>), not the quality tier.</para>
        /// </summary>
        public int GetLockPickTime(int lockDifficulty, int lockTip)
        {
            int skill = GetLockTip(lockTip);
            return lockDifficulty < skill ? Mathf.RoundToInt(lockPickTime * 0.6f) : lockPickTime;
        }

        private void TrackFactor(string statId, string sourceId, string sourceType, float value, float result)
        {
            if (!statFactors.ContainsKey(statId))
                statFactors[statId] = new List<StatFactor>();

            statFactors[statId].Add(new StatFactor
            {
                sourceId = sourceId,
                sourceType = sourceType,
                value = value,
                result = result
            });
        }

        public List<StatFactor> GetFactorsForStat(string statId)
        {
            return statFactors.TryGetValue(statId, out var list) ? list : new List<StatFactor>();
        }

        /// <summary>
        /// Total factor rows recorded by the most recent <see cref="RecalculateStats"/>. The table is
        /// cleared by <see cref="ResetToDefaults"/> at the top of every recalculation, so this is
        /// per-recalculation and not cumulative.
        ///
        /// <para><b>Zero means the engine ran and found nothing</b> — the skills loop iterated an empty
        /// (or unmapped) table and every modifier was dropped. That is the single number that separates
        /// "the engine is live" from "the engine is inert", which was defect 1: the fixes were correct
        /// and had no effect because nothing seeded the table.</para>
        /// </summary>
        public int FactorCount
        {
            get
            {
                int n = 0;
                foreach (var list in statFactors.Values) n += list.Count;
                return n;
            }
        }

        /// <summary>Stat ids that recorded at least one factor in the most recent recalculation.</summary>
        public IEnumerable<string> TrackedStatIds => statFactors.Keys;

        #region Backwards Compatibility Fallbacks

        private void ApplySkillEffectsFallback(string skillId, int level, int tier)
        {
            if (level <= 0) return;

            switch (skillId)
            {
                case "melee":
                    meleeDamMult += tier * 0.1f;
                    break;
                case "smallguns":
                    gunsDamMult += tier * 0.1f;
                    break;
                case "sneak":
                    critCh += level * 0.05f;
                    dexter += level * 0.15f;
                    break;
                case "survival":
                    skin += level;
                    for (int i = 0; i < level; i++) allVulnerMult *= 0.99f;
                    break;
                case "attack":
                    allDamMult += level * 0.05f;
                    break;
                case "defense":
                    for (int i = 0; i < level; i++) allVulnerMult *= 0.97f;
                    break;
                case "tele":
                {
                    // AS3 AllData.as:5209-5224 — the `tele` skill rows. Rows without dop are indexed
                    // by the post-skill tier (0..5); dop='1' rows are linear in raw skill points.
                    teleMult = 2.2f - 0.1f * level;
                    maxTeleMassa = TeleTier(tier, 0.6f, 1.6f, 3f, 6f, 12f, 25f);
                    telePorog = TeleTier(tier, 0.1f, 0.2f, 0.3f, 0.5f, 0.8f, 1.2f);
                    teleAccel = TeleTier(tier, 1f, 1.1f, 1.2f, 1.35f, 1.6f, 2f);
                    teleSpeed = 8f + 1.5f * tier;
                    unitLevitMult = TeleTier(tier, 0.5f, 1f, 1.3f, 1.6f, 2f, 2.5f);
                    teleEnemy = TeleTier(tier, 90f, 60f, 40f, 30f, 20f, 10f);
                    throwDmana = TeleTier(tier, 250f, 250f, 250f, 200f, 150f, 100f);
                    telePower = 1f + 0.1f * tier;
                    alicornRunMana = TeleTier(tier, 5f, 4f, 3.2f, 2.5f, 2f, 1.6f);
                    alicornFlyMult = 1f + 0.1f * tier;

                    // Baseline perk-owned telekinesis stats; ApplyPerkEffectsFallback overrides these
                    // when telemaster/telethrow are present.
                    teleDist = 360000f;
                    throwForce = 0f;
                    throwDmagic = 200f;
                    break;
                }
            }
        }

        private static float TeleTier(int tier, float v0, float v1, float v2, float v3, float v4, float v5)
        {
            switch (Mathf.Clamp(tier, 0, 5))
            {
                case 0: return v0;
                case 1: return v1;
                case 2: return v2;
                case 3: return v3;
                case 4: return v4;
                default: return v5;
            }
        }

        private void ApplyPerkEffectsFallback(string perkId, int rank)
        {
            switch (perkId)
            {
                case "isDJ":
                    isDJ = 1;
                    break;
                case "levitOn":
                    levitOn = 1;
                    break;
                case "telemaster":
                    telemaster = 1;
                    teleDist = 640000f;
                    break;
                case "telethrow":
                    throwForce = rank >= 2 ? 35f : 25f;
                    throwDmagic = rank >= 2 ? 150f : 200f;
                    break;
            }
        }

        #endregion

        #region Serialization

        /// <summary>
        /// Restore this character from the canonical RPG save DTO. Organ health arrives as absolute
        /// values, exactly as <see cref="RPGSaveData.FromCharacterStats"/> captured them.
        /// </summary>
        public void ApplyRpgSaveData(RPGSaveData data)
        {
            if (data == null) return;

            level = data.level;
            xp = data.xp;
            skillPoints = data.skillPoints;
            perkPoints = data.perkPoints;
            perkPointsExtra = data.perkPointsExtra;
            rep = data.reputation;

            // The character's own learning rate, before anything reads the curve. It is a property of
            // the sheet now, not of the run, so a restored character keeps the trait it was created
            // with even if the run's rule set says otherwise.
            SlowLearner = data.slowLearner;

            skillLevels.Clear();

            // Re-seed before applying, and that is not tidiness. `RPGSaveData.FromCharacterStats`
            // saves only NON-ZERO skills (it is the space optimisation every save format makes), so a
            // cleared dictionary would silently drop every authored skill at level 0 — and a level-0
            // skill is not a no-op: its `<sk>` rows still carry `v0`, the base value the tier ladder
            // starts from. A loaded character therefore came back with a different spread, damage and
            // armour set than the same character had before saving, and nothing anywhere reported it.
            // Seeding first reproduces `Initialize`, which is the state the save was taken in.
            SeedSkillIds();

            if (data.skills != null)
            {
                foreach (var skill in data.skills)
                    skillLevels[skill.skillId] = skill.level;
            }

            perkRanks.Clear();
            if (data.perks != null)
            {
                foreach (var perk in data.perks)
                    perkRanks[perk.perkId] = perk.rank;
            }

            // ── Two passes, and the order is the whole fix ────────────────────────────────────────
            //
            // `RecalculateStats` PRESERVES organ FRACTIONS across the level's `inMaxHP` change
            // (`procHead = headHp / inMaxHP`, then `headHp = procHead * newInMaxHP`), so the absolute
            // organ values can only be written once the ceiling for `data.level` exists — i.e. after a
            // first recalculation. Writing them before it multiplied the saved values by the ratio
            // between this component's born-with ceiling (200) and the character's (200 + 40/level).
            //
            // The second pass is what carries the trauma. `ApplyTraumaModifiers` reads `headSt` and
            // friends, and NOTHING derived those from organ health on this path: a head-injured
            // character loaded back with `headSt = 0`, so `trauma_head`'s `mazilAdd` (+5° at stage 2,
            // +15° at stage 3) vanished. On a multiplayer host that is the peer's whole spread
            // divergence — the client's own sheet kept the perk, the host's simulated body did not.
            // Deriving the stages between the two passes is what makes the second one apply it.
            RecalculateStats();

            headHp = data.headHp;
            torsHp = data.torsHp;
            legsHp = data.legsHp;
            bloodHp = data.bloodHp;
            manaHp = data.manaHp;

            headSt = PFE.Sim.RPG.OrganStageRules.StageFor(headHp, inMaxHP);
            torsSt = PFE.Sim.RPG.OrganStageRules.StageFor(torsHp, inMaxHP);
            legsSt = PFE.Sim.RPG.OrganStageRules.StageFor(legsHp, inMaxHP);
            bloodSt = PFE.Sim.RPG.OrganStageRules.StageFor(bloodHp, inMaxHP);
            manaSt = PFE.Sim.RPG.OrganStageRules.StageFor(manaHp, inMaxMana);

            RecalculateStats();

            // Last, and it must be last: the curve this rebuilds is what `AddXP`/`UpLevel` read, and
            // `SlowLearner` was only just restored above. Without this a loaded character kept the
            // previous body's curve — the same class of bug as the organ ceilings: the sheet said one
            // thing and the arithmetic another.
            ApplyRunRules();
        }

        #endregion
    }

    /// <summary>
    /// The inventory side of AS3 <c>Pers.setInvParameters(inv)</c> (<c>Pers.as:2290-2307</c>):
    /// enumerates the held items whose definitions carry <c>&lt;sk&gt;</c> rows.
    ///
    /// <para><b>The AS3 gate is <c>kol &gt; 0</c></b> — an item at zero quantity grants nothing, even
    /// though its row still exists in the bag — so an implementation must filter on the live quantity,
    /// not on presence in the dictionary. AS3's iteration set is <c>LootGen.arr["pers"]</c>
    /// (<c>LootGen.as:94-95</c>: every item with <c>tip='art'</c>, <c>tip='impl'</c>, or any
    /// <c>&lt;sk&gt;</c> child); the port's equivalent filter is "the definition's
    /// <c>skillRowsSource</c> parses to at least one row", which covers the same rows that have an
    /// effect — the art/impl rows without children would only have reached the
    /// <c>AllData.d.eff</c> fallback, and no shipped row lands there.</para>
    ///
    /// <para>Implemented by <c>PlayerInventory</c>; consumed only by
    /// <see cref="CharacterStats.RecalculateStats"/> step 5.5.</para>
    /// </summary>
    public interface IItemSkillSource
    {
        /// <summary>
        /// Every held item's parsed <c>&lt;sk&gt;</c> rows, keyed by item id. Rows may be shared
        /// instances — the consumer must not mutate them.
        /// </summary>
        IEnumerable<KeyValuePair<string, PersSkillRow[]>> EnumerateHeldSkillRows();
    }

    /// <summary>
    /// The carried-mass side of <c>Pers.invMassParam()</c> (<c>Pers.as:2077-2150</c>): the three
    /// weight buckets the oracle reads off <c>World.w.invent</c>.
    ///
    /// <para><b>The four numbers, and where each comes from.</b> <see cref="WeaponMass"/> is
    /// <c>inv.massW</c> (<c>Invent.calcWeaponMass</c>, <c>:1445-1457</c>: melee, guns and big guns
    /// with <c>respect</c> 0 or 2); <see cref="MagicMass"/> is <c>inv.massM</c> (the same loop's
    /// <c>tip == 5</c> arm); <see cref="CategoryMass"/> answers <c>inv.mass[cat]</c>
    /// (<c>Invent.calcMass</c>, <c>:1430-1440</c>: items summed by <c>invCat</c>). The oracle only
    /// ever asks for categories <b>2</b> (ammo) and <b>3</b> (stuff) here — category 1, usable items,
    /// is gated by <c>maxm1</c> in <c>Invent.damageItems</c> instead and deliberately does not slow
    /// the player down.</para>
    ///
    /// <para><b>Implemented by <c>PlayerInventory</c></b>, which delegates to its
    /// <c>GameInventory</c>. The interface exists so a fixture can hand
    /// <see cref="CharacterStats.InvMassParam"/> a mass without building a bag, and so the stats
    /// assembly keeps no compile-time dependency on the inventory's internals.</para>
    /// </summary>
    public interface IInventoryMassSource
    {
        /// <summary>AS3 <c>World.w.hardInv</c> — the master switch. False means
        /// <c>invMassParam</c> returns the defaults and no mass is even measured.</summary>
        bool HardInventory { get; }

        /// <summary>AS3 <c>inv.massW</c> — physical weapon weight.</summary>
        float WeaponMass { get; }

        /// <summary>AS3 <c>inv.massM</c> — magic weapon weight.</summary>
        float MagicMass { get; }

        /// <summary>AS3 <c>inv.mass[cat]</c>, for category 2 (ammo) and 3 (stuff). Out-of-range
        /// reads 0, matching the "no bucket" answer the oracle's array gives.</summary>
        float CategoryMass(int category);
    }
}
