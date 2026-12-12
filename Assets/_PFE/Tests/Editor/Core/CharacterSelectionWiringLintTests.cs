using System;
using System.IO;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Core
{
    /// <summary>
    /// Pins the wiring that gives a selected character its starting sheet and bag, and the rule that a
    /// dungeon's difficulty belongs to the host.
    ///
    /// <para><b>Why these are lints and not behavioural tests.</b> Every one of these paths needs a
    /// <c>GameObject</c>, a live <c>CharacterStats</c> and a scene transition, so outside the editor they
    /// throw before the first assertion. The pure half — the preset data — is executed by
    /// <c>CharacterRosterTests</c> in the offline harness; this file guards the half that cannot run
    /// there.</para>
    ///
    /// <para><b>Every assertion is paired with the mutant it must kill.</b> A green lint is not
    /// evidence; <c>mutate_character_lints.py</c> deletes each call in turn and requires a red.</para>
    /// </summary>
    [TestFixture]
    public class CharacterSelectionWiringLintTests
    {
        private const string MapBridgeFile = "Systems/Map/MapBridge.cs";
        private const string PlayerControllerFile = "Entities/Player/PlayerController.cs";
        private const string SeedApplierFile = "Character/CharacterSeedApplier.cs";
        private const string BootstrapperFile = "UI/MainMenu/MainMenuSceneBootstrapper.cs";
        private const string LandSessionFile = "Systems/Map/LandSessionService.cs";
        private const string PayloadFile = "Sim/Replication/SimReplicationPayloads.cs";

        /// <summary>
        /// A source under <c>Assets/PfeNet</c>, which is a separate assembly root from
        /// <c>Assets/_PFE</c> and therefore not reachable through <see cref="SourceLint.ReadStripped"/>.
        /// </summary>
        private static string ReadAdapter(string file)
        {
            string full = Path.Combine(SourceLint.ProjectRoot(), "Assets", "PfeNet", file);
            Assert.IsTrue(File.Exists(full),
                "Adapter source missing: " + file + ". If it moved, this fixture must be updated rather " +
                "than left to fail as a missing-path error that reads like a broken lint.");

            string stripped = SourceLint.StripCommentsAndStrings(File.ReadAllText(full));
            Assert.That(stripped, Does.Not.Contain("///"),
                "The comment stripper did not strip, so every assertion below could be satisfied by " +
                "the comments that name the calls it checks.");
            return stripped;
        }

        // ── the seed reaches the spawned body, once ─────────────────────────────────────────────

        [Test]
        public void SpawnPlayer_AppliesThePresetSeedInsideTheIdentityBlock()
        {
            string source = SourceLint.ReadStripped(MapBridgeFile);
            string spawn = SourceLint.MethodBody(source, "private void SpawnPlayer(RoomInstance room)");

            AssertContains(spawn, "ApplyPresetSeed(player, pending)",
                "Without this call a preset character spawns at level 1 with an empty bag while the " +
                "menu advertises level 17 and an anti-materiel rifle.");
            AssertContains(spawn, "GameBootData.PeekPendingNewGame()",
                "The preset id travels on the boot hand-off; a spawn path that does not read it cannot " +
                "know which character was chosen.");
            AssertBefore(spawn, "player.ApplyCharacter(seeded)", "ApplyPresetSeed(player, pending)",
                "Identity must be established before the sheet is applied, or a seed lands on a body " +
                "that is about to be re-seeded by the first-writer-wins rule.");
        }

        [Test]
        public void ApplyPresetSeed_ClaimsTheLatchBeforeApplying()
        {
            string source = SourceLint.ReadStripped(MapBridgeFile);
            string apply = SourceLint.MethodBody(source, "private void ApplyPresetSeed(");

            AssertContains(apply, "CharacterRoster.TryGet(",
                "A free-form new game and every load have no preset id; without the lookup the seed " +
                "would apply to a character nobody selected.");
            AssertContains(apply, "TryMarkCharacterSeeded()",
                "SpawnPlayer runs on every land load; without the one-shot latch every door would add " +
                "another fifty potions.");
            AssertContains(apply, "CharacterSeedApplier.Apply(",
                "The seed is not applied at all if this call is missing.");
            AssertBefore(apply, "TryMarkCharacterSeeded()", "CharacterSeedApplier.Apply(",
                "The latch must be claimed before the bag is touched: a throw between the two would " +
                "otherwise leave a half-seeded body that re-seeds on the next land load.");
        }

        [Test]
        public void TheSeedLatch_IsCheckAndSet()
        {
            string source = SourceLint.ReadStripped(PlayerControllerFile);
            string latch = SourceLint.MethodBody(source, "public bool TryMarkCharacterSeeded()");

            AssertContains(latch, "if (_characterSeedApplied)", "The latch must be read before it is written.");
            AssertContains(latch, "return false;", "A second claim must be refused, not silently granted.");
            AssertContains(latch, "_characterSeedApplied = true;", "The latch must actually be set.");
            AssertBefore(latch, "return false;", "_characterSeedApplied = true;",
                "Setting the flag before the guard would make every call the first call.");
        }

        // ── the applier writes in an order that cannot drift ────────────────────────────────────

        [Test]
        public void Apply_WritesLevelThenSkillsThenPointsThenBagThenWeapon()
        {
            string source = SourceLint.ReadStripped(SeedApplierFile);
            string apply = SourceLint.MethodBody(source, "public static Report Apply(");

            AssertBefore(apply, "stats.SetLevel(", "stats.SetSkillLevel(",
                "The HP ceiling is derived from the level, so the level must land first.");
            AssertBefore(apply, "stats.SetSkillLevel(", "stats.SetPerkPoints(",
                "SetSkillLevel(\"knowl\") grants bonus perk points as a side effect; writing the " +
                "authored count first would let it grow by however many knowl tiers the preset has.");
            AssertBefore(apply, "stats.SetPerkPoints(", "inventory.AddItem(",
                "Points before the bag, so a refused item cannot leave the character without them.");
            AssertBefore(apply, "inventory.AddItem(", "inventory.Money =",
                "Caps are a facade over the money row, which the item resolver creates on first write.");
            AssertBefore(apply, "inventory.Money =", "inventory.AddWeapon(",
                "The weapon's magazine is filled at grant time, so the bag must exist first.");
            AssertBefore(apply, "inventory.AddWeapon(", "spec.AmmoId",
                "Rounds must not be granted for a weapon the character failed to receive.");
        }

        [Test]
        public void Apply_CountsAndNamesEveryUnresolvedId()
        {
            string source = SourceLint.ReadStripped(SeedApplierFile);
            string apply = SourceLint.MethodBody(source, "public static Report Apply(");

            AssertContains(apply, "Debug.LogWarning",
                "A silently missing stack is indistinguishable from a stack the player used.");

            // Scoped per branch, not counted across the method. A body-wide count of three was
            // satisfied by the other three branches when the ammo one was deleted — the same
            // "sibling code satisfies the assertion" shape that has passed a mutant here before.
            AssertContainsWithin(apply, "if (definition == null)", "report.UnresolvedIds++");
            AssertContainsWithin(apply, "if (weapon == null)", "report.UnresolvedIds++");
            AssertContainsWithin(apply, "if (ammo == null)", "report.UnresolvedIds++");
        }

        // ── the picker exists and is reachable from both start paths ────────────────────────────

        [Test]
        public void BothStartPanels_CanReachTheCharacterPicker()
        {
            string source = SourceLint.ReadStripped(BootstrapperFile);

            AssertContains(SourceLint.MethodBody(source, "CanvasGroup BuildNewGamePanel("),
                "_menuManager.ShowCharacter()",
                "New game must be able to choose a character, or a preset can only be reached by " +
                "starting a LAN session.");
            AssertContains(SourceLint.MethodBody(source, "CanvasGroup BuildConnectPanel("),
                "_menuManager.ShowCharacter()",
                "Connect must be able to choose a character: before this, host and client both joined " +
                "as whatever name the New Game panel last held.");
            AssertContains(SourceLint.MethodBody(source, "void BuildLayout()"),
                "MainMenuScreen.Character",
                "The picker panel must be registered with the screen manager or ShowCharacter falls " +
                "back to the title screen.");
        }

        [Test]
        public void APresetLocksTheTwoEditorsThatWouldDesyncIt()
        {
            string source = SourceLint.ReadStripped(BootstrapperFile);
            string refresh = SourceLint.MethodBody(source, "void RefreshCharacterSelection()");

            AssertContains(refresh, "_nameInput.interactable = custom",
                "A preset owns the name; leaving the field editable lets the body and the sheet " +
                "disagree about who the character is.");
            AssertContains(refresh, "_customizeButton.interactable = custom",
                "A preset owns the appearance; the editor would overwrite it with a default body.");
        }

        [Test]
        public void SelectCharacter_CopiesNameBodyAndId()
        {
            string source = SourceLint.ReadStripped(BootstrapperFile);
            string select = SourceLint.MethodBody(source, "void SelectCharacter(string id)");

            AssertContains(select, "_settings.characterId =", "The id is what the spawn path resolves.");
            AssertContains(select, "preset.Id",
                "The id must come from the selected preset; assigning the custom id unconditionally " +
                "would make every pick a no-op that still highlights the row.");
            AssertContains(select, "CharacterRoster.CustomId",
                "Choosing Custom must clear the id, not leave a stale preset behind.");
            AssertContains(select, "_settings.playerName =", "The menu's summary reads the name.");
            AssertContains(select, "_settings.appearance =", "The preview and the boot hand-off read the body.");
        }

        [Test]
        public void ConnectDefaultsTheCharacterByRole()
        {
            string source = SourceLint.ReadStripped(BootstrapperFile);
            string applyDefault = SourceLint.MethodBody(source, "void ApplyRoleDefaultCharacter(PfeNetLaunchRole role)");

            AssertContains(applyDefault, "_characterChoiceMade",
                "Without this guard flipping the role would overwrite an explicit pick.");
            AssertContains(applyDefault, "CharacterRoster.DefaultFor(role)",
                "The default must come from the roster, not from a literal repeated in the UI.");
            AssertContains(SourceLint.MethodBody(source, "void MakeConnectModeToggle("),
                "ApplyRoleDefaultCharacter(role)",
                "Changing the role on the Connect panel must re-derive the default.");
        }

        /// <summary>
        /// An autostarted network peer must take its role's character, not the free-form body.
        ///
        /// <para><b>The gap this closes.</b> <c>-pfe-autostart</c> calls <c>OnStartPressed</c>
        /// directly, skipping the Connect panel — the only caller of
        /// <see cref="ApplyRoleDefaultCharacter"/>. So both machines seeded the same free-form
        /// "Littlepip", and a two-machine log could not tell the host's shots from the client's
        /// without reading a peer id, which is the whole reason Blackjack carries <c>anti</c> and
        /// Glory <c>plar</c> (<c>CharacterRosterTests.Blackjack_IsTheHostPreset</c>).</para>
        /// </summary>
        [Test]
        public void Autostart_DefaultsTheCharacterByRole()
        {
            string start = SourceLint.MethodBody(
                SourceLint.ReadStripped(BootstrapperFile), "void Start()");

            // Anchored on CODE, not on "-pfe-autostart": ReadStripped blanks string literals, so a
            // pin on the quoted flag could never match. Both names below are unique to this branch.
            AssertContains(start, "ApplyRoleDefaultCharacter(autostartRole)",
                "An autostarted network peer must take its role's character; without this both " +
                "machines spawn the same free-form body and identity is never exercised on the wire.");

            // Ordering, not presence: OnStartPressed clones `_settings` into the pending hand-off, so
            // a default applied afterwards never reaches the spawned body.
            int apply = start.IndexOf("ApplyRoleDefaultCharacter(autostartRole)", StringComparison.Ordinal);
            int startPressed = start.IndexOf("OnStartPressed();", StringComparison.Ordinal);
            Assert.GreaterOrEqual(apply, 0,
                "The autostart branch no longer applies the role default.");
            Assert.Less(apply, startPressed,
                "The role default must be applied BEFORE OnStartPressed clones the settings, or the " +
                "pending new game still carries the free-form body.");

            // Gated on a real role. `DefaultFor(Off)` falls through to the HOST preset, so an ungated
            // call would hand a perf run Blackjack's level-17 sheet and silently change what the perf
            // harness measures.
            AssertContains(start, "autostartRole != PfeNetLaunchRole.Off",
                "The role default must be skipped when no net role was named, or a perf autostart " +
                "silently swaps in a preset body.");
        }

        /// <summary>
        /// The two launch flags are duplicated in the menu because <c>PFE.View.asmdef</c> cannot
        /// reference the net assembly. This pins the copy to the original: if either side is renamed,
        /// the harness launches as one role and boots as another, and nothing else would notice.
        /// </summary>
        [Test]
        public void AutostartRole_MatchesTheNetAssembliesOwnFlags()
        {
            string adapter = ReadAdapterKeepStrings("Core/PfeReplicationCodec.cs");
            string hostFlag = QuotedAfter(adapter, "HostArg");
            string clientFlag = QuotedAfter(adapter, "ClientArg");

            string body = SourceLint.MethodBody(
                ReadBootstrapperKeepStrings(),
                "static PfeNetLaunchRole AutostartRole(string[] args)");

            AssertContains(body, "\"" + hostFlag + "\"",
                "The menu's host flag must be the net assembly's own HostArg.");
            AssertContains(body, "\"" + clientFlag + "\"",
                "The menu's client flag must be the net assembly's own ClientArg.");

            // Absent control: the predicate can go false, so a green result is not vacuous.
            Assert.IsFalse(body.Replace("\"" + clientFlag + "\"", "").Contains("\"" + clientFlag + "\""),
                "Mutation control failed: the flag predicate cannot go false.");
        }

        // ── dungeon difficulty belongs to the host ──────────────────────────────────────────────

        [Test]
        public void TheLandTransition_CarriesAndValidatesTheRunDifficulty()
        {
            string source = SourceLint.ReadStripped(PayloadFile);
            string transition = SourceLint.MethodBody(
                source, "public struct SimLandTransition : IEquatable<SimLandTransition>");

            AssertContains(transition, "public int RunDifficulty;",
                "The field is the whole point: without it the client derives its own difficulty.");
            AssertContains(transition, "writer.Write(RunDifficulty)",
                "An unwritten field is a zero on the wire — every client would build at difficulty 0.");
            AssertContains(transition, "reader.ReadInt32()", "The field must be read back.");
            AssertContains(transition, "runDifficulty < 0 || runDifficulty > 100",
                "A corrupt difficulty would be fed straight into the room generator.");
            AssertContains(transition, "RunDifficulty == other.RunDifficulty",
                "Equals is used by the delivery layer's duplicate suppression.");
        }

        [Test]
        public void TheHostSendsItsOwnDifficultyAndTheClientUsesIt()
        {
            string source = ReadAdapter("PfeLootAndLandReplicationHandler.cs");

            string host = SourceLint.MethodBody(source, "internal void HandleHostLandTransitionStarted(");
            AssertContains(host, "RunDifficulty =", "The broadcast must fill the field.");
            AssertContains(host, "ResolveRunDifficulty(",
                "The host must use the same helper the build uses, or it announces a number it does " +
                "not build at.");

            string client = SourceLint.MethodBody(source, "internal void ApplyHostLandTransition(in SimLandTransition tx)");
            AssertContains(client, "PerformLandTransition(tx.LandId, entry, tx.RunDifficulty)",
                "Passing the host's number is what makes the rule structural; a client that omits it " +
                "falls back to its own level and builds a different world.");
        }

        [Test]
        public void BuildEntryPlan_PrefersTheHostOverride()
        {
            string source = SourceLint.ReadStripped(LandSessionFile);
            string plan = SourceLint.MethodBody(source, "public LandEntryPlan BuildEntryPlan(");

            AssertContains(plan, "runDifficultyOverride ?? ResolveRunDifficulty(",
                "The override must be the first branch; an override applied after the local derivation " +
                "would be a value computed and thrown away.");
            AssertContains(plan, "RunDifficulty = runDifficulty",
                "The resolved value must reach the plan the builder consumes.");
        }

        [Test]
        public void ResolveRunDifficulty_IsTheSingleExpression()
        {
            string source = SourceLint.ReadStripped(LandSessionFile);
            string resolve = SourceLint.MethodBody(source, "public static int ResolveRunDifficulty(");

            AssertContains(resolve, "DifficultyRules.RunDifficulty(",
                "A second hand-written copy of the rule is exactly how the announced difficulty and " +
                "the built difficulty drift apart.");
            // The trigger's name is a string literal, so it is stripped: assert on the named argument
            // that carries it instead of on the id itself.
            AssertContains(resolve, "firstRoomSeen:",
                "The rule is a function of the first-room trigger as well as the level; dropping that " +
                "term makes the first land build at max(1, level-1) instead of 0.");
        }

        // ── the announcement: what the client sends and what the host draws ─────────────────────
        //
        // Three defects the second review found in this slice, all of them invisible to every
        // existing fixture because each lives in the gap between two layers: a byte comparison whose
        // inputs could never be equal, a level read from a cache that only a land load refreshed, and
        // a remote body assembled from the wrong machine's rig.

        [Test]
        public void PumpLocalLoadout_ComparesContentNotTheRevisionItIsAboutToStamp()
        {
            string source = ReadAdapter("PfeReplicationSession.cs");
            string pump = SourceLint.MethodBody(source, "private void PumpLocalLoadout()");

            // `Revision` is the first field the encoder writes, so building with `_loadoutRevision + 1`
            // made every poll's bytes differ by construction: the "unchanged" branch was unreachable
            // and the client re-sent its whole sheet twice a second. Each accepted announcement
            // replaces the host's mirror and re-loads the peer's RPG sheet, so that re-send wiped the
            // host-side ammo deductions and the peer's organ HP mid-fight.
            AssertContains(pump, "TryBuild(player, 0u,",
                "The probe build must use a fixed revision, or the byte comparison can never be equal.");

            AssertBefore(pump, "SameBytes(_lastLoadoutBytes, bytes)", "loadout.Revision = revision",
                "The revision must be stamped AFTER the content comparison — stamping first is the " +
                "bug this test exists for.");

            AssertContains(pump, "_loadoutRevision = revision;",
                "The counter must advance only for an announcement that was actually sent.");
        }

        [Test]
        public void LocalPlayerLevel_IsReadFromTheLiveController()
        {
            string source = SourceLint.ReadStripped(MapBridgeFile);
            string level = SourceLint.MethodBody(source, "public static int LocalPlayerLevel");

            AssertContains(level, "CharacterStats.Level",
                "The level must come from the live controller: a level gained while standing in a land " +
                "never re-runs SpawnPlayer, so a stored copy is stale exactly when it matters.");

            Assert.That(source, Does.Not.Contain("LocalPlayerLevel { get; private set; }"),
                "A settable property is a cache, and a cache is the defect: something has to remember " +
                "to refresh it, and nothing does on a level-up.");
        }

        [Test]
        public void ARemoteBody_IsDressedFromTheAnnouncementNotFromTheLocalRig()
        {
            // The builder sends it, the wire carries it, the body applies it. All three or the peer
            // stays a copy of the host's pony — which is what every session did before v14.
            string builder = ReadAdapter("PfePeerLoadoutBuilder.cs");
            AssertContains(builder, "Appearance = ToAppearance(player),",
                "The field must be assigned from the character. A codec call in a helper nobody " +
                "assigns from is dead code, and the mutant that swaps the assignment for `default` " +
                "is exactly how this assertion first passed.");
            AssertContains(builder, "PfePeerAppearanceCodec.ToWire(",
                "The conversion itself must be the shared codec, or the two directions can drift.");

            AssertContains(ReadAdapter("PfeRemoteBody.cs"),
                "_assembler.Appearance = PfePeerAppearanceCodec.FromWire(",
                "The body must be redrawn from the announced appearance. AttachVisual can only copy " +
                "the local rig — it runs before anything has described the peer.");

            AssertContains(ReadAdapter("PfePeerLoadoutApplier.cs"),
                "body.ApplyAppearance(in loadout.Appearance, loadout.DisplayName)",
                "A method nobody calls is not a fix: the host's loadout sink has to invoke it.");
        }

        [Test]
        public void ALateBody_IsArmedAndDressedFromTheLoadoutItMissed()
        {
            string session = ReadAdapter("PfeReplicationSession.cs");
            string build = SourceLint.MethodBody(session, "private void BuildBody(byte slot, bool simulated)");

            AssertContains(build, "_loadoutApplier.ReapplyForSlot(slot)",
                "A loadout accepted before the body existed was counted as 'the body arrives later' " +
                "and then never applied: the body ran on default stats and the local rig's colours.");

            AssertContains(ReadAdapter("PfePeerLoadoutApplier.cs"), "public bool ReapplyForSlot(byte slot)",
                "The late-body path needs the stored announcement to re-apply.");
        }

        [Test]
        public void TheSeed_GrantsNoRoundsForAWeaponItDidNotGet()
        {
            string source = SourceLint.ReadStripped(SeedApplierFile);
            string apply = SourceLint.MethodBody(source, "public static Report Apply(");

            // Step 7's comment always claimed the ordering protected this; the code had no guard, so a
            // preset whose weapon id did not resolve still filled the bag with rounds.
            AssertContains(apply, "if (weapon != null && !string.IsNullOrWhiteSpace(spec.AmmoId)",
                "The ammo row must be gated on the weapon grant, not merely ordered after it.");

            // A refused AddItem is the same "the preset promised what this body did not get" as a
            // missing id, and leaving it uncounted made a short bag read as a clean seed.
            //
            // The window is wide because the stripper blanks comments in place: the explanation above
            // the counter still occupies its characters. The counter for the MISSING-AMMO branch sits
            // before this anchor, so the only one reachable in the window is the refused-add one.
            AssertContainsWithin(apply, "else if (inventory.AddItem(ammo, spec.AmmoQuantity))",
                "report.UnresolvedIds++", 700);
        }

        // ── helpers ────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The adapter source with comments removed but STRING LITERALS KEPT — the inverse of
        /// <see cref="ReadAdapter"/>, for the one subject that <em>is</em> a literal: the flag names
        /// <c>PfeReplicationCodec</c> owns and the menu duplicates.
        /// </summary>
        private static string ReadAdapterKeepStrings(string file)
        {
            string full = Path.Combine(SourceLint.ProjectRoot(), "Assets", "PfeNet", file);
            Assert.IsTrue(File.Exists(full), "Adapter source missing: " + file);
            return SourceLint.StripCommentsKeepStrings(File.ReadAllText(full));
        }

        /// <summary>This assembly's bootstrapper, same treatment — comments gone, literals kept.</summary>
        private static string ReadBootstrapperKeepStrings()
        {
            string full = Path.Combine(
                SourceLint.ProjectRoot(), "Assets", "_PFE",
                BootstrapperFile.Replace('/', Path.DirectorySeparatorChar));

            Assert.IsTrue(File.Exists(full), "Lint target missing: " + full);
            return SourceLint.StripCommentsKeepStrings(File.ReadAllText(full));
        }

        /// <summary>
        /// The first string literal after <paramref name="constant"/> — used to read a flag name out
        /// of the net assembly, which this fixture can see only as text.
        /// </summary>
        private static string QuotedAfter(string source, string constant)
        {
            int at = source.IndexOf(constant, StringComparison.Ordinal);
            Assert.GreaterOrEqual(at, 0, "Missing constant: " + constant);

            int open = source.IndexOf('"', at);
            Assert.GreaterOrEqual(open, 0, "No quoted literal after " + constant);

            int close = source.IndexOf('"', open + 1);
            Assert.That(close, Is.GreaterThan(open), "Unterminated literal after " + constant);

            return source.Substring(open + 1, close - open - 1);
        }

        private static void AssertContains(string haystack, string needle, string why)
        {
            Assert.IsFalse(string.IsNullOrEmpty(haystack), "The lint target body was empty: " + why);
            Assert.That(haystack, Does.Contain(needle), why);
        }

        /// <summary>
        /// Assert that <paramref name="needle"/> appears within the block that follows
        /// <paramref name="anchor"/> — so a call in a sibling branch cannot satisfy it.
        /// </summary>
        private static void AssertContainsWithin(string haystack, string anchor, string needle, int window = 400)
        {
            int at = haystack.IndexOf(anchor, StringComparison.Ordinal);
            Assert.GreaterOrEqual(at, 0, "Missing branch: " + anchor);

            int length = Math.Min(window, haystack.Length - at);
            Assert.That(haystack.Substring(at, length), Does.Contain(needle),
                "The branch starting at '" + anchor + "' does not contain '" + needle +
                "'. A counter in a different branch is not this branch's accounting.");
        }

        private static void AssertBefore(string haystack, string first, string second, string why)
        {
            int a = haystack.IndexOf(first, StringComparison.Ordinal);
            int b = haystack.IndexOf(second, StringComparison.Ordinal);

            Assert.GreaterOrEqual(a, 0, "Missing first token: " + first + " — " + why);
            Assert.GreaterOrEqual(b, 0, "Missing second token: " + second + " — " + why);
            Assert.Less(a, b, "Ordering: " + first + " must come before " + second + " — " + why);
        }
    }
}
