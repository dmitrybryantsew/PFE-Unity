using System.Collections.Generic;
using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Systems.Effects;
using PFE.Systems.Map.Scripting;

namespace PFE.Tests.EditMode.Systems.Campaign
{
    /// <summary>
    /// Pins the five <c>Script.as</c> player commands that used to report "no consumer in the port yet".
    ///
    /// <para><b>Why this fixture can exist at all.</b> <c>ScriptPlayerHost</c> takes one provider per
    /// collaborator, and <c>UnitStats</c> is a plain C# class — so <c>eff</c>, <c>remeff</c> and
    /// <c>armor off</c> run here for real, against the same <c>ActiveEffectSet</c> and the same
    /// <c>SetArmour</c> the game uses. The two that need a MonoBehaviour
    /// (<c>take</c> → <c>PlayerInventory</c>, <c>weapch</c> → <c>PlayerWeaponLoadout</c>) are covered
    /// only on their refusal paths, which is where the reporting contract lives; the wiring of their
    /// success arms is asserted by <see cref="KillQuestWiringLintTests"/>.</para>
    ///
    /// <para><b>The report sink is injected in every case.</b> The default sink is
    /// <c>Debug.LogWarning</c>, which is an ECall outside the editor and throws before the first
    /// assertion — so a fixture that left it default would fail for a reason unrelated to what it
    /// tests.</para>
    /// </summary>
    [TestFixture]
    public sealed class ScriptPlayerHostTests
    {
        // ── fakes ─────────────────────────────────────────────────────────────

        /// <summary>A plain-C# effect template — the fixture's stand-in for the ScriptableObject row.</summary>
        private sealed class TestTemplate : IEffectTemplate
        {
            public string effectId { get; set; }
            public EffectType type { get; set; }
            public int durationTicks { get; set; }
            public bool forever { get; set; }
            public float value { get; set; }
            public bool add { get; set; }
            public string afterEffectId { get; set; }
            public int lvl1 { get; set; }
            public int lvl2 { get; set; }
            public int lvl3 { get; set; }
            public string[] deletesOnStart { get; set; }
            public EffectParam[] effects { get; set; }
        }

        private sealed class TestDefinitions : IEffectDefinitionResolver
        {
            private readonly Dictionary<string, IEffectTemplate> _byId = new();

            public TestDefinitions Add(string id, int durationTicks = 30)
            {
                _byId[id] = new TestTemplate
                {
                    effectId = id,
                    type = EffectType.Timed,
                    durationTicks = durationTicks,
                };
                return this;
            }

            public IEffectTemplate Resolve(string effectId)
                => effectId != null && _byId.TryGetValue(effectId, out IEffectTemplate d) ? d : null;
        }

        /// <summary>Collects every report, so "reported once" and "reported at all" are separate.</summary>
        private sealed class Reports
        {
            public readonly List<string> Messages = new();
            public void Add(string message) => Messages.Add(message);
        }

        private static UnitStats StatsWith(string effectId, int durationTicks = 30)
        {
            var stats = new UnitStats(100f, 0f);
            stats.EnsureEffects(new TestDefinitions().Add(effectId, durationTicks), PersMode.Player);
            return stats;
        }

        // ── eff / remeff ──────────────────────────────────────────────────────

        /// <summary>
        /// <c>eff val, opt1, opt2</c> → <c>Unit.addEffect(val, opt1, opt2)</c>: <c>opt1</c> is the
        /// payload and <c>opt2</c> is a duration in <b>seconds</b>, converted at the effect set's own
        /// 30 Hz.
        /// </summary>
        [Test]
        public void AddEffect_ConvertsSecondsToTicksAndCarriesThePayload()
        {
            UnitStats stats = StatsWith("haste");
            var host = new ScriptPlayerHost(report: new Reports().Add, unitStats: () => stats);

            host.AddEffect("haste", opt1: 7, opt2: 3);

            Assert.AreEqual(1, host.EffectsAdded);
            Assert.AreEqual(1, stats.Effects.Count, "the effect must actually be on the unit");
            ActiveEffect effect = stats.Effects.Effects[0];
            Assert.AreEqual("haste", effect.Id);
            Assert.AreEqual(7f, effect.Value, "opt1 is the effect's numeric payload");
            Assert.AreEqual(90, effect.TicksRemaining, "opt2 is seconds: 3 * 30");
        }

        /// <summary>
        /// <c>opt2 &lt;= 0</c> means "no duration", not "zero ticks" — the oracle's guard is
        /// <c>if(param3 &gt; 0)</c> and leaves <c>t</c> alone, which is what makes the effect permanent
        /// until <c>remeff</c>. The definition's own duration is what survives.
        /// </summary>
        [Test]
        public void AddEffect_WithoutADuration_LeavesTheDefinitionsDuration()
        {
            UnitStats stats = StatsWith("blessing", durationTicks: 45);
            var host = new ScriptPlayerHost(report: new Reports().Add, unitStats: () => stats);

            host.AddEffect("blessing", opt1: 0, opt2: 0);

            Assert.AreEqual(45, stats.Effects.Effects[0].TicksRemaining,
                "a non-positive opt2 must not overwrite the definition's duration");
        }

        /// <summary>
        /// <c>remeff val</c> → <c>Unit.remEffect</c>, which marks the effect <c>vse</c> rather than
        /// splicing it — the removal is deferred so its stat writes can be undone by the replay.
        /// </summary>
        [Test]
        public void RemoveEffect_MarksTheEffectForRemoval()
        {
            UnitStats stats = StatsWith("haste");
            var host = new ScriptPlayerHost(report: new Reports().Add, unitStats: () => stats);

            host.AddEffect("haste", 0, 0);
            host.RemoveEffect("haste");

            Assert.AreEqual(1, host.EffectsRemoved);
            Assert.AreEqual(1, stats.Effects.Count, "removal is deferred, so the slot is still there");
            Assert.IsTrue(stats.Effects.Effects[0].IsBeingUnset,
                "the effect must be marked for unset, which is what the next param pass acts on");
        }

        /// <summary>
        /// Removing an id that is not present is a silent no-op in the oracle (<c>remEffect</c> walks the
        /// array and finds nothing), so it must not report.
        /// </summary>
        [Test]
        public void RemoveEffect_ForAnAbsentId_IsSilent()
        {
            UnitStats stats = StatsWith("haste");
            var reports = new Reports();
            var host = new ScriptPlayerHost(report: reports.Add, unitStats: () => stats);

            host.RemoveEffect("never_applied");

            Assert.AreEqual(0, reports.Messages.Count);
            Assert.AreEqual(0, stats.Effects.Count);
        }

        // ── armor ─────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>armor "off"</c> is the oracle's own sentinel (<c>changeArmor("off")</c> prints
        /// <c>brokenArmor</c> and equips nothing) — the arm <c>Armor.damage()</c> takes when a plate
        /// breaks. The port's equivalent is <c>UnequipArmour</c>.
        /// </summary>
        [Test]
        public void ChangeArmor_Off_Unequips()
        {
            UnitStats stats = StatsWith("haste");
            var host = new ScriptPlayerHost(report: new Reports().Add, unitStats: () => stats);

            host.ChangeArmor("off");

            Assert.AreEqual(1, host.ArmourChangesApplied);
            Assert.IsFalse(stats.HasArmour.CurrentValue, "nothing may be equipped after `armor off`");
        }

        /// <summary>
        /// An empty value takes the same arm as <c>"off"</c> — <c>changeArmor()</c>'s signature defaults
        /// <c>param1</c> to <c>""</c> and the oracle's first test is <c>param1 != ""</c>, so a bare
        /// <c>armor</c> removes rather than equips.
        /// </summary>
        [Test]
        public void ChangeArmor_WithNoValue_AlsoUnequips()
        {
            UnitStats stats = StatsWith("haste");
            var host = new ScriptPlayerHost(report: new Reports().Add, unitStats: () => stats);

            host.ChangeArmor("");

            Assert.AreEqual(1, host.ArmourChangesApplied);
            Assert.IsFalse(stats.HasArmour.CurrentValue);
        }

        // ── the refusal paths, which is where the reporting contract lives ────

        /// <summary>
        /// Every command reports once — not per call — when its collaborator is missing, and none of
        /// them throws. This is the contract that replaced the blanket "no consumer in the port yet".
        /// </summary>
        [Test]
        public void EveryCommand_WithNoProviders_ReportsOnceAndChangesNothing()
        {
            var reports = new Reports();
            var host = new ScriptPlayerHost(report: reports.Add);

            host.TakeItem("pin", 1);
            host.TakeItem("pin", 1);
            host.ChangeArmor("metal");
            host.ChangeArmor("metal");
            host.AddEffect("haste", 0, 0);
            host.AddEffect("haste", 0, 0);
            host.RemoveEffect("haste");
            host.RemoveEffect("haste");
            host.ChangeWeapon("rifle");
            host.ChangeWeapon("rifle");

            Assert.AreEqual(5, reports.Messages.Count,
                "one report per command, deduped across repeats — five commands, five messages");

            // The dedupe key must be per *command*, not per collaborator. `eff` and `remeff` share the
            // effect set and `perk`/`xp`/`armor` share the stats block, so a key derived from the
            // collaborator makes the second command's diagnostic unreachable — it is swallowed by the
            // first, and the only symptom is a message that never appears.
            foreach (string command in new[] { "`take ", "`armor ", "`eff ", "`remeff ", "`weapch " })
            {
                int matches = 0;
                foreach (string message in reports.Messages)
                {
                    if (message.Contains(command)) matches++;
                }

                Assert.AreEqual(1, matches,
                    $"exactly one report must name {command.Trim()}; a shared dedupe key would drop it");
            }

            Assert.AreEqual(0, host.ItemCommandsApplied);
            Assert.AreEqual(0, host.ArmourChangesApplied);
            Assert.AreEqual(0, host.EffectsAdded);
            Assert.AreEqual(0, host.EffectsRemoved);
            Assert.AreEqual(0, host.WeaponChangesApplied);
        }

        /// <summary>
        /// <c>weapch "not"</c> is the oracle's DISARM, and it must be reported as that rather than as an
        /// unknown weapon — the two are different data problems and the message is the only place a
        /// reader learns which one happened.
        /// </summary>
        [Test]
        public void ChangeWeapon_Not_IsReportedAsADisarmNotAnUnknownId()
        {
            var reports = new Reports();
            var host = new ScriptPlayerHost(report: reports.Add);

            host.ChangeWeapon("not");

            Assert.AreEqual(1, reports.Messages.Count);
            Assert.That(reports.Messages[0], Does.Contain("DISARM"));
            Assert.AreEqual(0, host.WeaponChangesApplied);
        }

        /// <summary>
        /// A withdrawal of something the player does not hold is silent — the oracle's guard is
        /// <c>if(World.w.invent.items[val])</c> with no else. Reached through the missing-inventory arm
        /// here because the inventory itself is a MonoBehaviour; the point asserted is that no
        /// "unknown item" report is produced for a withdrawal.
        /// </summary>
        [Test]
        public void TakeItem_WithNegativeCount_DoesNotReportAnUnknownId()
        {
            var reports = new Reports();
            var host = new ScriptPlayerHost(report: reports.Add);

            host.TakeItem("pin", -1);

            Assert.AreEqual(1, reports.Messages.Count);
            Assert.That(reports.Messages[0], Does.Contain("no PlayerInventory"),
                "the only reason to report here is the missing inventory, not the id");
        }
    }
}
