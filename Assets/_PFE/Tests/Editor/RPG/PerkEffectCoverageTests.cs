using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using PFE.Systems.RPG;
using PFE.Systems.RPG.Data;
using UnityEngine;

namespace PFE.Tests.Editor.RPG
{
    /// <summary>
    /// The exhaustive guard over the whole perk table: <b>every statId any perk can write, at every rank
    /// that perk has, must reach a destination in <c>CharacterStats.ApplyNamedStat</c>.</b>
    /// </summary>
    /// <remarks>
    /// <para><b>The defect this exists to make impossible.</b> A perk's entire payload is its
    /// <c>&lt;sk&gt;</c> rows, and AS3 applies them by assigning a property on a dynamic <c>Pers</c>
    /// object — so <i>any</i> id in the content worked by construction. The port replaced that with a
    /// <c>switch</c>, and a <c>switch</c> has a <c>default:</c> arm. Twelve ids
    /// (<c>bigGunsSlow</c>, <c>drotMult</c>, <c>grenader</c>, <c>explRadMult</c>, <c>sapper</c>,
    /// <c>autoExpl</c>, <c>bitsMult</c>, <c>barahlo</c>, <c>armorVulner</c>, <c>metaMult</c>,
    /// <c>himTimeMult</c>, <c>himBadMult</c>) fell into that arm for the life of the port. Every one of
    /// them is a whole perk's payload, so the perks were purchasable, listed in the Pip-Boy, and
    /// <b>inert</b>. The only signal was a <c>Debug.LogWarning</c> per id, which nothing read.</para>
    ///
    /// <para><b>Why this is a sweep and not twelve assertions.</b> Twelve assertions would have caught
    /// these twelve and nothing else — the next <c>&lt;sk&gt;</c> row the content adds would be equally
    /// invisible. Sweeping the database means the guard is exhaustive <i>by construction</i>: it fails
    /// for the thirteenth id, on the day it is authored, without anyone remembering to extend a
    /// list.</para>
    ///
    /// <para><b>Ranks are swept, not just rank 1.</b> A multi-rank perk's <c>&lt;sk v0/v1/v2&gt;</c>
    /// row can name a different id per rank — <c>bigsize</c> writes <c>bigGunsSlow</c> and
    /// <c>drotMult</c> from the same row — and <c>PerkRankEffect</c> can carry its own modifier array
    /// that the flat <c>modifiers</c> field does not contain. Both are read.</para>
    ///
    /// <para><b>Where this runs.</b> In Unity's EditMode runner. It cannot run in the offline wall: the
    /// database is a <c>ScriptableObject</c> behind <c>Resources.Load</c> and <c>CharacterStats</c> is a
    /// <c>MonoBehaviour</c>, both of which are ECalls outside the editor. That is a real hole in the
    /// fast loop and it is named rather than papered over — <c>PerkStatIdCoverageTests</c> is the
    /// offline half, and it pins the twelve ids by name against the source text so a regression in the
    /// <i>specific</i> class this fixture was written for still fails in seconds.</para>
    /// </remarks>
    [TestFixture]
    public class PerkEffectCoverageTests
    {
        /// <summary>The shipped perk count — <c>AllData.as</c> has 84 <c>&lt;perk&gt;</c> rows.</summary>
        private const int ShippedPerkCount = 84;

        /// <summary>
        /// The twelve ids that used to reach <c>ApplyNamedStat</c>'s <c>default</c> arm. Named here so
        /// the sweep's coverage of them is asserted, not assumed: an empty unmapped set proves nothing
        /// if the sweep visited no perks.
        /// </summary>
        private static readonly string[] PreviouslyUnmappedStatIds =
        {
            "bigGunsSlow", "drotMult", "grenader", "explRadMult", "sapper", "autoExpl",
            "bitsMult", "barahlo", "armorVulner", "metaMult", "himTimeMult", "himBadMult",
        };

        private SkillDefinitionDatabase _database;
        private CharacterStats _stats;
        private GameObject _host;

        [SetUp]
        public void SetUp()
        {
            _database = Resources.Load<SkillDefinitionDatabase>("SkillDefinitionDatabase");
            Assert.IsNotNull(_database,
                "Resources/SkillDefinitionDatabase must load or this fixture tests nothing. " +
                "A null here outside Unity's EditMode runner is the environment, not a data problem.");

            var curve = ScriptableObject.CreateInstance<LevelCurve>();
            curve.baseHp = 100;
            curve.hpPerLevel = 15;
            curve.baseOrganHp = 200;
            curve.organHpPerLevel = 40;

            _host = new GameObject("PerkCoverageStats");
            _stats = _host.AddComponent<CharacterStats>();
            _stats.Initialize(curve);
        }

        [TearDown]
        public void TearDown()
        {
            if (_host != null) Object.DestroyImmediate(_host);
        }

        /// <summary>
        /// <b>The guard.</b> Every perk, at every rank it has, through both its flat modifier array and
        /// its per-rank effect array: no statId may reach the default arm.
        /// </summary>
        [Test]
        public void EveryPerkAtEveryRank_HasADestinationForEveryStat()
        {
            var unmapped = new List<string>();
            var visited = new HashSet<string>(System.StringComparer.Ordinal);
            int perks = 0, applications = 0;

            foreach (PerkDefinition perk in _database.Perks)
            {
                if (perk == null || string.IsNullOrEmpty(perk.PerkId)) continue;
                perks++;

                int maxRank = Mathf.Max(1, perk.maxRank);
                for (int rank = 1; rank <= maxRank; rank++)
                {
                    // The flat array is what RecalculateStats applies (CharacterStats.cs step 5).
                    applications += ApplyAll(perk, perk.modifiers, rank, visited, unmapped);

                    // …and the per-rank array is a second place a statId can hide: PipPage.effStr
                    // reads `<textvar>`/`<eff>` per rank, and a row that authored them separately has
                    // no entry in the flat array at all.
                    PerkRankEffect effects = perk.GetEffectsForRank(rank);
                    if (effects != null)
                        applications += ApplyAll(perk, effects.modifiers, rank, visited, unmapped);
                }
            }

            Assert.AreEqual(ShippedPerkCount, perks,
                "The sweep must visit every shipped perk; a database that loaded 3 of 84 would make " +
                "the assertion below vacuous.");

            Assert.Greater(applications, 0,
                "Zero modifier applications means the sweep found nothing to check — the same " +
                "vacuous-pass failure as zero perks.");

            CollectionAssert.IsEmpty(unmapped,
                "These statIds have no destination in CharacterStats.ApplyNamedStat, so the perk " +
                "payload that writes them does nothing. Add a case (and a consumer), or drop the id " +
                "from AllData.as: " + string.Join(", ", unmapped.OrderBy(u => u)));

            // The coverage control: an empty `unmapped` is only meaningful if the ids that used to
            // fail are among the ones the sweep actually reached.
            foreach (string id in PreviouslyUnmappedStatIds)
                CollectionAssert.Contains(visited, id,
                    $"'{id}' is written by no perk the sweep reached — either the content changed or " +
                    "the sweep is not reading the array that carries it.");
        }

        /// <summary>
        /// The negative control. A fabricated statId must be reported, or <see cref="CharacterStats
        /// .UnmappedStatIds"/> is a field that is always empty and the guard above is decoration.
        /// </summary>
        [Test]
        public void AnInventedStatId_IsReportedAsUnmapped()
        {
            _stats.ClearUnmappedStatIds();

            _stats.ApplyNamedStat("no_such_stat_anywhere", null, "add", 1f, "test", "perk");

            CollectionAssert.Contains(_stats.UnmappedStatIds.ToList(), "no_such_stat_anywhere",
                "ApplyNamedStat's default arm must record the id; if this fails, the guard above " +
                "cannot fail either.");

            // …and a real one must NOT be recorded, so the control is a difference rather than a
            // detector that fires on everything.
            _stats.ClearUnmappedStatIds();
            _stats.ApplyNamedStat("bigGunsSlow", null, null, 0f, "bigsize", "perk");
            CollectionAssert.IsEmpty(_stats.UnmappedStatIds.ToList(),
                "a mapped id must not be reported — otherwise the guard fails on every perk.");
        }

        /// <summary>
        /// The twelve ids are <b>destinations</b>, not merely accepted ids: applying the perk's own
        /// authored rank-1 value must change the field it names. Without this, a <c>case</c> that
        /// assigns nothing — or assigns to the wrong field — passes the sweep above.
        /// </summary>
        /// <remarks>
        /// <para>Every value below is the <c>v1</c> of the perk's own <c>&lt;sk&gt;</c> row in
        /// <c>Resources/Loot/AllData.txt</c>, quoted beside the assertion. They are written as literals
        /// on purpose: a test that recomputed them from the same table would agree with itself after a
        /// content edit that broke the port's default.</para>
        ///
        /// <para><b>Each of the twelve is a whole perk's payload</b>, which is why the dead-field bug
        /// was so quiet — the perk existed, cost a point, showed a description, and changed nothing:
        /// <c>bigsize</c>, <c>grenader</c>, <c>zona</c>, <c>sapper</c>, <c>friendly</c>,
        /// <c>fortune</c>, <c>sparepart</c>, <c>durable</c>, <c>metabol</c>, <c>longtime</c>,
        /// <c>fightstim</c> — and <c>bigsize</c> twice, since it writes two of them.</para>
        /// </remarks>
        [Test]
        public void TheTwelveIds_ReachTheFieldTheyName()
        {
            _stats.ClearUnmappedStatIds();

            // bigsize: <sk id='bigGunsSlow' v0='1' v1='0'/> — removes the heavy-weapon run penalty.
            _stats.ApplyNamedStat("bigGunsSlow", null, null, 0f, "bigsize", "perk");
            Assert.AreEqual(0, _stats.bigGunsSlow);

            // bigsize: <sk id='drotMult' v0='1' v1='2'/> — twice the weapon tracking.
            _stats.ApplyNamedStat("drotMult", null, null, 2f, "bigsize", "perk");
            Assert.AreEqual(2f, _stats.drotMult, 1e-4f);

            // grenader: <sk id='grenader' v0='0' v1='1'/> — thrown grenades gain the proximity fuse.
            _stats.ApplyNamedStat("grenader", null, null, 1f, "grenader", "perk");
            Assert.AreEqual(1, _stats.grenader);

            // zona: <sk id='explRadMult' v0='1' v1='1.25'/> — a quarter more blast radius.
            _stats.ApplyNamedStat("explRadMult", null, null, 1.25f, "zona", "perk");
            Assert.AreEqual(1.25f, _stats.explRadMult, 1e-4f);

            // sapper: <sk id='sapper' v0='1' v1='1.25'/> — own mines hit a quarter harder and stop
            // hurting you. This is the field MineObject.SetExplosionProof is gated on.
            _stats.ApplyNamedStat("sapper", null, null, 1.25f, "sapper", "perk");
            Assert.AreEqual(1.25f, _stats.sapper, 1e-4f);

            // friendly: <sk id='autoExpl' v0='1' v1='0.25'/> — friendly fire's explosion multiplier.
            _stats.ApplyNamedStat("autoExpl", null, null, 0.25f, "friendly", "perk");
            Assert.AreEqual(0.25f, _stats.autoExpl, 1e-4f);

            // fortune: <sk id='bitsMult' v0='1' v1='1.5' v2='2'/> — rank 1 is 1.5.
            _stats.ApplyNamedStat("bitsMult", null, null, 1.5f, "fortune", "perk");
            Assert.AreEqual(1.5f, _stats.bitsMult, 1e-4f);

            // sparepart: <sk id='barahlo' v0='0' v1='1'/> — extra component rolls.
            _stats.ApplyNamedStat("barahlo", null, null, 1f, "sparepart", "perk");
            Assert.AreEqual(1, _stats.barahlo);

            // durable: <sk id='armorVulner' v0='1' v1='0.8'/> — plate wears 20% slower.
            _stats.ApplyNamedStat("armorVulner", null, null, 0.8f, "durable", "perk");
            Assert.AreEqual(0.8f, _stats.armorVulner, 1e-4f);

            // metabol: <sk id='metaMult' v0='1' v1='2.5'/> — the heal pool drains 2.5× faster.
            _stats.ApplyNamedStat("metaMult", null, null, 2.5f, "metabol", "perk");
            Assert.AreEqual(2.5f, _stats.metaMult, 1e-4f);

            // longtime: <sk id='himTimeMult' v0='1' v1='2'/> — chems last twice as long.
            _stats.ApplyNamedStat("himTimeMult", null, null, 2f, "longtime", "perk");
            Assert.AreEqual(2f, _stats.himTimeMult, 1e-4f);

            // fightstim: <sk id='himBadMult' v0='1' v1='0.5'/> — half the addiction chance.
            _stats.ApplyNamedStat("himBadMult", null, null, 0.5f, "fightstim", "perk");
            Assert.AreEqual(0.5f, _stats.himBadMult, 1e-4f);

            CollectionAssert.IsEmpty(_stats.UnmappedStatIds.ToList(),
                "none of the twelve may be reported — that is the whole point.");

            // The two that also answer ILootPersFlags are read through the interface as well: a case
            // that wrote a private field and left the interface member returning a constant would pass
            // the field assertions above and still leave LootGen reading the wrong number.
            var loot = (PFE.Systems.Loot.ILootPersFlags)_stats;
            Assert.AreEqual(1.5f, loot.BitsMult, 1e-4f, "ILootPersFlags.BitsMult must read the field.");
            Assert.IsTrue(loot.Barahlo, "ILootPersFlags.Barahlo must read the field, not a constant.");
        }

        private int ApplyAll(PerkDefinition perk, StatModifier[] modifiers, int rank,
                             HashSet<string> visited, List<string> unmapped)
        {
            if (modifiers == null) return 0;

            int applied = 0;
            foreach (StatModifier mod in modifiers)
            {
                if (mod == null || string.IsNullOrEmpty(mod.statId)) continue;
                applied++;
                visited.Add(mod.statId);

                _stats.ClearUnmappedStatIds();
                StatModifierApplier.Apply(_stats, mod, rank, rank, perk.PerkId, "perk");

                foreach (string id in _stats.UnmappedStatIds)
                    if (!unmapped.Contains(id)) unmapped.Add(id);
            }
            return applied;
        }
    }
}
