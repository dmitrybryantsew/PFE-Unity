using System.IO;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.EditMode.Systems.Campaign
{
    /// <summary>
    /// Pins the <b>wires</b> of the campaign core: the kill-quest/bestiary write, the persistent
    /// <c>@trig</c> latch, the <c>over</c>/<c>out</c>/box event names, and the five player commands.
    ///
    /// <para><b>Why lints and not behavioural tests.</b> Most of this is unreachable offline for a
    /// reason that has nothing to do with the logic: <c>CampaignManager.SetTrigger</c> logs, and
    /// <c>UnityEngine.Debug</c> is an ECall outside the editor, so a fixture that drove
    /// <c>OnUnitKilled</c> through a real campaign would throw <c>SecurityException</c> before its first
    /// assertion. The arithmetic itself is asserted behaviourally in
    /// <see cref="KillProgressRulesTests"/> and <see cref="QuestKillProgressTests"/>; what is left —
    /// "is the call there at all, in the right order, with the right arguments" — is exactly the class
    /// of defect that a missing call produces and no formula test can see.</para>
    ///
    /// <para><b>Two readers, deliberately.</b> <see cref="SourceLint.ReadStripped"/> blanks comments
    /// <i>and</i> string literals, which is what stops a comment from satisfying a lint that names a
    /// call. The event-name lints need the literals (<c>"over"</c> is the thing being asserted), so they
    /// use <see cref="SourceLint.StripCommentsKeepStrings"/> instead — still comment-free, so a
    /// <c>// TODO: handle "over"</c> cannot pass them.</para>
    /// </summary>
    [TestFixture]
    public sealed class KillQuestWiringLintTests
    {
        private const string AreaTriggerPath = "Systems/Map/Scripting/AreaTriggerSystem.cs";
        private const string SpawnerPath = "Systems/Map/Rendering/RoomUnitSpawner.cs";
        private const string RunnerPath = "Systems/Map/Scripting/ScriptRunner.cs";
        private const string PlayerHostPath = "Systems/Map/Scripting/ScriptPlayerHost.cs";
        private const string VisualControllerPath = "Systems/Map/Rendering/RoomVisualController.cs";
        private const string VerbCommandPath = "Systems/Map/Actions/ObjectVerbCommand.cs";
        private const string InstallerPath = "Core/Installers/CampaignAndScriptingInstaller.cs";
        private const string CampaignPath = "Systems/Campaign/CampaignManager.cs";
        private const string QuestRulesPath = "Systems/Campaign/QuestRules.cs";
        private const string InventoryPath = "Systems/Inventory/PlayerInventory.cs";

        /// <summary>Comment-free source that still contains its string literals.</summary>
        private static string ReadKeepingStrings(string relativePath)
        {
            string fullPath = Path.Combine(
                SourceLint.ProjectRoot(), "Assets", "_PFE",
                relativePath.Replace('/', Path.DirectorySeparatorChar));

            Assert.IsTrue(File.Exists(fullPath),
                "Lint target missing: " + fullPath + ". If the file moved, this fixture must be updated " +
                "rather than left to fail as a missing-path error that reads like a broken lint.");

            string text = SourceLint.StripCommentsKeepStrings(File.ReadAllText(fullPath));

            // Same anti-vacuity control the stripped reader carries: if the stripper stopped working,
            // every assertion below would be satisfiable by a comment.
            Assert.That(text, Does.Not.Contain("///"), "the comment stripper did not strip");

            return text;
        }

        private static int IndexOf(string source, string needle)
        {
            int at = source.IndexOf(needle, System.StringComparison.Ordinal);
            Assert.IsTrue(at >= 0, $"expected to find `{needle}` in the shipping source, and did not");
            return at;
        }

        // ── The kill write ────────────────────────────────────────────────────

        /// <summary>
        /// The death latch must call BOTH halves: the authored death script (room) and the campaign
        /// progress (quests + bestiary). Before this only the script half existed, so every
        /// <c>qid</c>-tagged enemy counted for nothing and the Bestiary was permanently empty.
        /// </summary>
        [Test]
        public void Spawner_OnUnitDied_CallsBothHalvesOfTheDeath()
        {
            string source = SourceLint.ReadStripped(SpawnerPath);
            string body = SourceLint.MethodBody(source, "void OnUnitDied(");

            Assert.That(body, Does.Contain("_deathScripts?.OnUnitDestroyed(_room, unit)"));
            Assert.That(body, Does.Contain("_deathScripts?.OnUnitKilled(_room, unit"));

            // AS3 runs `runScript()` then `incStat()` (`Unit.as:4392-4394`), and the script half must
            // not run after the campaign has already been told the unit is gone.
            Assert.Less(body.IndexOf("OnUnitDestroyed", System.StringComparison.Ordinal),
                        body.IndexOf("OnUnitKilled", System.StringComparison.Ordinal),
                "the death script must run before the campaign progress write");
        }

        /// <summary>
        /// <c>OnUnitKilled</c> must resolve through the pure rules rather than re-deriving the guards,
        /// and must write the count it produced — not the one it read.
        /// </summary>
        [Test]
        public void OnUnitKilled_ResolvesThroughTheRulesAndWritesTheNewCount()
        {
            string source = SourceLint.ReadStripped(AreaTriggerPath);
            string body = SourceLint.MethodBody(source, "public void OnUnitKilled(");

            Assert.That(body, Does.Contain("KillProgressRules.Resolve("),
                "the guards belong in the pure rules, not duplicated here");
            Assert.That(body, Does.Contain("campaign.SetTrigger(progress.BestiaryTrigger, progress.BestiaryCount)"),
                "the bestiary trigger must be written with the NEXT count, not the stored one");
            Assert.That(body, Does.Contain("IncQuests(progress.QuestId)"),
                "the placement's qid arm is missing");
            Assert.That(body, Does.Contain("IncQuests(progress.KillWeaponQuestId)"),
                "the kill_<weapon> arm is missing");
        }

        /// <summary>
        /// <c>Game.incQuests</c> is <c>inc</c>-then-<c>check</c> (<c>Game.as:653-664</c>), and the
        /// <c>check</c> recomputes each sub from the inventory. <b>Both</b> probes must travel: without
        /// <c>hasItem</c> the re-check resets a kill sub to zero in the same call that incremented it.
        /// </summary>
        [Test]
        public void AreaTriggerSystem_IncQuests_PassesBothInventoryProbes()
        {
            string source = SourceLint.ReadStripped(AreaTriggerPath);
            string body = SourceLint.MethodBody(source, "void IncQuests(string itemId)");

            Assert.That(body, Does.Contain("campaign.IncQuests(itemId, 1, CountOf, HasItem)"),
                "the count probe alone is not enough — the presence probe is what keeps a kill sub alive");
        }

        /// <summary>
        /// And the presence probe must reach <c>QuestRules.Check</c> from the manager, or the guard is
        /// accepted and dropped one layer down.
        /// </summary>
        [Test]
        public void Campaign_IncQuests_ForwardsThePresenceProbeToCheck()
        {
            string source = SourceLint.ReadStripped(CampaignPath);
            string body = SourceLint.MethodBody(source, "public void IncQuests(");

            Assert.That(body, Does.Contain("QuestRules.Check(facts, pair.Value, countOf, itemId, hasItem)"));

            // The declaration wraps across two lines, so it cannot be matched as one flat substring.
            // Take the region between the signature and the body's opening brace instead — that is the
            // only place a parameter can be declared, and it is formatting-tolerant.
            int signature = source.IndexOf("public void IncQuests(", System.StringComparison.Ordinal);
            int bodyStart = source.IndexOf(body, System.StringComparison.Ordinal);
            Assert.Greater(signature, -1, "the manager's IncQuests declaration must still be found");
            Assert.Greater(bodyStart, signature, "the body must follow the declaration");

            Assert.That(source.Substring(signature, bodyStart - signature),
                Does.Contain("Func<string, bool> hasItem"),
                "the parameter must exist on the manager, not only on the rules");
        }

        /// <summary>The guard itself must gate the recompute, and must still clamp outside it.</summary>
        [Test]
        public void QuestRules_Check_GatesTheRecomputeOnPresence()
        {
            string source = SourceLint.ReadStripped(QuestRulesPath);
            string body = SourceLint.MethodBody(source, "public static string Check(");

            Assert.That(body, Does.Contain("if (hasItem == null || hasItem(factsSub.Collect))"),
                "the recompute must be skipped when the inventory has no row for the id");
            Assert.Less(body.IndexOf("hasItem(factsSub.Collect)", System.StringComparison.Ordinal),
                        body.IndexOf("if (sub.Est > factsSub.Kol)", System.StringComparison.Ordinal),
                "the clamp is outside the oracle's presence test (Quest.as:357-360)");
        }

        /// <summary>
        /// <c>PlayerInventory</c> must expose the presence probe, and must read presence rather than a
        /// non-zero count — a stack spent to zero is still a row.
        /// </summary>
        [Test]
        public void PlayerInventory_HasItem_ReadsTheRowNotTheCount()
        {
            string source = SourceLint.ReadStripped(InventoryPath);
            string body = SourceLint.MethodBody(source, "public bool HasItem(");

            Assert.That(body, Does.Contain("GetItem(itemId) != null"),
                "presence is the row, not `Quantity > 0`");
        }

        // ── The persistent @trig latch ────────────────────────────────────────

        /// <summary>
        /// <c>@trig</c> must live in the campaign's trigger table. A per-room <c>HashSet</c> is rebuilt
        /// on every stream-in, so a one-shot area forgot it had fired as soon as the player left the
        /// room — and the <c>killBloats</c> area would stage its quest again on every re-entry.
        /// </summary>
        [Test]
        public void OneShotTrigger_LivesInTheCampaignTable()
        {
            string source = SourceLint.ReadStripped(AreaTriggerPath);

            Assert.That(source, Does.Not.Contain("_firedOneShotTriggers"),
                "the transient set must be gone, not merely unused");

            string body = SourceLint.MethodBody(source, "private bool IsOneShotAlreadyFired(");
            Assert.That(body, Does.Contain("campaign.GetTrigger(uid).EqualsInt(1)"),
                "AS3's `triggers[uid] != 1` is a loose comparison, so a stored \"1\" counts as spent");
            Assert.That(body, Does.Contain("campaign.SetTrigger(uid, 1)"));
        }

        /// <summary>
        /// <b><c>uid</c> is a placement field, not an attribute.</b>
        /// <c>ParseLegacyParameters</c> routes <c>uid</c>/<c>code</c> to out-params, so
        /// <c>GetAttribute("uid")</c> answers <c>""</c> for every object in every room — which made the
        /// gate unreachable from the day it was written.
        /// </summary>
        [Test]
        public void OneShotTrigger_ReadsTheUidFieldNotJustTheAttribute()
        {
            string source = SourceLint.ReadStripped(AreaTriggerPath);
            string body = SourceLint.MethodBody(source, "private bool IsOneShotAlreadyFired(");

            Assert.That(body, Does.Contain("trigger.uid"),
                "the placement field is the only place an area's uid actually is");
        }

        // ── The event names ───────────────────────────────────────────────────

        /// <summary>
        /// AS3 <c>Area.as:141</c> fills <c>scrOver</c> from <c>eve == null || eve == "over"</c> — so
        /// "over" is the enter event's own name. Two shipped areas author it and both are quest
        /// critical: <c>RoomsProb</c> (1,4) stages <c>killBloats</c> and adds <c>killAnthills</c>.
        /// </summary>
        [Test]
        public void OnPlayerEnter_RunsTheOverEvent()
        {
            string source = ReadKeepingStrings(AreaTriggerPath);
            string body = SourceLint.MethodBody(source, "public void OnPlayerEnter(");

            Assert.That(body, Does.Contain("\"over\""),
                "an area authored `eve=\"over\"` must run on entry, not be dropped");
        }

        /// <summary>AS3 <c>Area.as:145</c>/<c>:369-372</c> — <c>eve == "out"</c> is the exit event.</summary>
        [Test]
        public void OnPlayerExit_RunsTheOutEvent()
        {
            string source = ReadKeepingStrings(AreaTriggerPath);
            string body = SourceLint.MethodBody(source, "public void OnPlayerExit(");

            Assert.That(body, Does.Contain("\"out\""));
        }

        /// <summary>
        /// <c>Box.as:330-333</c> fills <c>scrTouch</c>, and <c>Interact.as:899-905</c> runs it
        /// <b>before</b> everything else and returns — so a touch script must not fall through into the
        /// ordinary interact arm on the same press.
        /// </summary>
        [Test]
        public void OnObjectInteracted_RunsTheTouchScriptFirstAndReturns()
        {
            string source = ReadKeepingStrings(AreaTriggerPath);
            string body = SourceLint.MethodBody(source, "public void OnObjectInteracted(");

            int touch = body.IndexOf("\"touch\"", System.StringComparison.Ordinal);
            int interact = body.IndexOf("\"interact\"", System.StringComparison.Ordinal);

            Assert.Greater(touch, 0, "`eve=\"touch\"` must be handled");
            Assert.Less(touch, interact, "the touch arm must come before the interact arm");
            Assert.That(body.Substring(touch), Does.Contain("return;"),
                "the touch arm must return, or the same press also runs the object's ordinary action");
        }

        /// <summary>
        /// <c>Box.as:322-328</c> fills <c>scrOpen</c>/<c>scrClose</c>, started from
        /// <c>Interact.as:1296-1305</c>. Both shipped users are load-bearing: the generator's
        /// <c>eve="open"</c> is the only thing that enables the <c>genA1</c> area, whose own script runs
        /// <c>robots</c>.
        /// </summary>
        [Test]
        public void DoorScripts_AreBoundAndFiredOnARealTransition()
        {
            string verb = SourceLint.ReadStripped(VerbCommandPath);
            string setOpen = SourceLint.MethodBody(verb, "private void SetOpen(");

            Assert.That(setOpen, Does.Contain("_host.RunDoorScript?.Invoke(room, obj, open)"));
            Assert.That(setOpen, Does.Contain("bool changed = obj.runtimeState.isOpen != open"),
                "AS3's script sits inside `this.open = !this.open`, so only a real transition fires it");

            string area = SourceLint.ReadStripped(AreaTriggerPath);
            Assert.That(area, Does.Contain("RunDoorScript = OnObjectDoorStateChanged"),
                "the slot must be bound at the composition site, or it is null in every room");
        }

        // ── goto ──────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>goto x y</c> is <c>Land.gotoXY</c> — a <b>room</b> coordinate, not a pixel position
        /// (<c>Land.as:1277-1301</c>: clamp to the grid, <c>ativateLoc</c>, <c>setGGToSpawnPoint</c>).
        /// </summary>
        [Test]
        public void GotoXY_ParsesARoomCoordinateAndHasASubscriber()
        {
            string source = SourceLint.ReadStripped(AreaTriggerPath);
            string body = SourceLint.MethodBody(source, "public void GotoXY(");

            Assert.That(body, Does.Contain("TryParseRoomCoordinate(x, out int roomX)"),
                "the pair must be coerced the way AS3's implicit String -> int does");
            Assert.That(body, Does.Contain("OnGotoXY?.Invoke(roomX, roomY)"));

            string controller = SourceLint.ReadStripped(VisualControllerPath);
            Assert.That(controller, Does.Contain("areaTriggerSystem.OnGotoXY += HandleGotoRoom"),
                "the event had no subscriber, so every authored `goto` was a silent no-op");
            Assert.That(controller, Does.Contain("transitions.TransitionToRoom("),
                "the port's ativateLoc + setGGToSpawnPoint pair");
        }

        // ── take's n default ──────────────────────────────────────────────────

        /// <summary>
        /// <c>Script.analiz</c> initialises <c>n</c> to <c>"-1"</c> (<c>Script.as:70</c>), which is why
        /// <c>take</c>'s first test is <c>if(param1.n &lt; 0)</c>: a bare
        /// <c>&lt;s act="take" val="x"/&gt;</c> <b>withdraws one</b>. Reading the absence as <c>0</c>
        /// sent it down the add branch with a quantity of zero.
        /// </summary>
        [Test]
        public void ScriptRunner_NValue_DefaultsToMinusOne()
        {
            string source = SourceLint.ReadStripped(RunnerPath);
            string body = SourceLint.MethodBody(source, "private static int NValue(");

            Assert.That(body, Does.Contain("return -1;"),
                "an absent `n` is the oracle's -1, not 0");
        }

        // ── The five player commands ──────────────────────────────────────────

        /// <summary>
        /// The blanket <c>ReportUnconsumed</c> is gone: every one of the five commands now reaches a
        /// real seam instead of reporting that it has none.
        /// </summary>
        [Test]
        public void PlayerHost_NoCommandStillReportsItselfUnconsumed()
        {
            string source = SourceLint.ReadStripped(PlayerHostPath);

            Assert.That(source, Does.Not.Contain("ReportUnconsumed"),
                "the stub that named the oracle site instead of doing the work must be gone");
        }

        /// <summary>Each command calls the seam its oracle counterpart calls.</summary>
        [Test]
        public void PlayerHost_EachCommandReachesItsSeam()
        {
            string source = SourceLint.ReadStripped(PlayerHostPath);

            Assert.That(SourceLint.MethodBody(source, "public void TakeItem("),
                Does.Contain("inventory.Submit("), "take must mutate through the inventory command seam");

            Assert.That(SourceLint.MethodBody(source, "public void ChangeArmor("),
                Does.Contain("stats.EquipArmour(new GameArmorInstance(definition))"),
                "armor must equip a real instance, not set a field");

            Assert.That(SourceLint.MethodBody(source, "public void AddEffect("),
                Does.Contain("effects.AddEffect(effectId, opt1, durationTicks)"));

            Assert.That(SourceLint.MethodBody(source, "public void RemoveEffect("),
                Does.Contain("effects.RemoveEffect(effectId)"));

            Assert.That(SourceLint.MethodBody(source, "public void ChangeWeapon("),
                Does.Contain("loadout.Equip(definition)"));
        }

        /// <summary>
        /// <c>eff</c>'s <c>opt2</c> is a duration in <b>seconds</b> (<c>Unit.as:3356-3359</c>:
        /// <c>t = param3 * World.fps</c>), so it must be converted at the effect set's canonical rate
        /// rather than passed through as ticks.
        /// </summary>
        [Test]
        public void PlayerHost_AddEffect_ConvertsSecondsToTicks()
        {
            string source = SourceLint.ReadStripped(PlayerHostPath);
            string body = SourceLint.MethodBody(source, "public void AddEffect(");

            Assert.That(body, Does.Contain("opt2 * ActiveEffectSet.CanonicalTicksPerSecond"));
            Assert.That(body, Does.Contain("opt2 > 0"),
                "a non-positive opt2 means 'no duration', not zero ticks");
        }

        /// <summary>
        /// The installer must supply every provider. VContainer resolves every constructor parameter
        /// and never consults a <c>= null</c> default, so a missing <c>WithParameter</c> is a throw at
        /// container build — and one that only appears when a script command first runs.
        /// </summary>
        [Test]
        public void Installer_SuppliesEveryPlayerHostProvider()
        {
            string source = SourceLint.ReadStripped(InstallerPath);

            Assert.That(source, Does.Contain("WithParameter<Func<PFE.Entities.Units.UnitStats>>"));
            Assert.That(source, Does.Contain("WithParameter<Func<PFE.Systems.Inventory.PlayerInventory>>"));
            Assert.That(source, Does.Contain("WithParameter<Func<PFE.Systems.Weapons.PlayerWeaponLoadout>>"));
            Assert.That(source, Does.Contain("WithParameter<Func<PFE.Data.GameDatabase>>"));
        }
    }
}
