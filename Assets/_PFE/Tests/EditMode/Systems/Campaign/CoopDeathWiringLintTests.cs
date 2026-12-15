using System.IO;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.EditMode.Systems.Campaign
{
    /// <summary>
    /// Proves the co-op death model is wired into the player's death path — and, more importantly, that
    /// it is wired <b>in the right order</b>.
    ///
    /// <para><b>Why a lint and not a behavioural test.</b> Every step of this feature needs a live
    /// scene: a <c>PlayerController</c> is assembled by a spawner, the party size comes from the net
    /// layer, and the death announcement goes through a UI sink. None of that runs in the offline wall.
    /// What a lint can prove is the part that would silently regress: that the co-op branch is consulted
    /// <i>before</i> the ordinary death, that the downed guard sits before the damage is applied, and
    /// that each constant the rules expose has a caller.</para>
    ///
    /// <para><b>Why the ORDER assertions matter more than the presence ones.</b> A branch that exists
    /// but runs after <c>ResolveDeath()</c> compiles, reads correctly, and never fires — the player dies
    /// as they always did and nothing in the log says why. The same is true of the damage guard: after
    /// <c>base.TakeDamage</c> the body is already a corpse.</para>
    /// </summary>
    [TestFixture]
    public sealed class CoopDeathWiringLintTests
    {
        private const string PlayerControllerPath = "Entities/Player/PlayerController.cs";
        private const string UnitControllerPath = "Entities/Units/UnitController.cs";
        private const string SimUnitStatePath = "Sim/State/SimUnitState.cs";
        private const string CharacterStatsPath = "Systems/RPG/CharacterStats.cs";
        private const string MapBridgePath = "Systems/Map/MapBridge.cs";
        private const string SessionPath = "PfeNet/PfeReplicationSession.cs";
        private const string RevivePath = "Entities/Player/ReviveInteractable.cs";
        private const string TickerPath = "Entities/Player/PlayerCoopDeathTicker.cs";
        private const string HudPath = "Core/HudBootstrapper.cs";
        private const string LiquidationPath = "Systems/Inventory/CoopRerollLiquidation.cs";

        private static string Player() => SourceLint.ReadStripped(PlayerControllerPath);

        /// <summary>
        /// Reads a file that is <b>outside</b> <c>Assets/_PFE</c> — the net layer lives in
        /// <c>Assets/PfeNet</c>, and <see cref="SourceLint.ReadStripped"/> is rooted at the former.
        /// Same stripper, so a call named in a comment still cannot satisfy an assertion.
        /// </summary>
        private static string ReadUnderAssets(string relativeToAssets)
        {
            string full = Path.Combine(
                SourceLint.ProjectRoot(),
                "Assets",
                relativeToAssets.Replace('/', Path.DirectorySeparatorChar));

            Assert.IsTrue(File.Exists(full),
                "Lint target missing: " + full + ". If the file moved, this fixture must be updated " +
                "rather than left to fail as a missing-path error that reads like a broken lint.");

            return SourceLint.StripCommentsAndStrings(File.ReadAllText(full));
        }

        [Test]
        public void TheCoopBranchIsConsultedBeforeTheOrdinaryDeath()
        {
            string body = SourceLint.MethodBody(Player(), "protected override void OnDeath()");

            int downedGuard = body.IndexOf("_coopPhase == CoopDownedPhase.Downed", System.StringComparison.Ordinal);
            int coopBranch = body.IndexOf("TryEnterCoopDowned()", System.StringComparison.Ordinal);
            int ordinary = body.IndexOf("ResolveDeath();", System.StringComparison.Ordinal);

            Assert.That(downedGuard, Is.GreaterThanOrEqualTo(0),
                "a body already on the floor must not re-enter the downed branch");
            Assert.That(coopBranch, Is.GreaterThan(downedGuard),
                "the already-downed guard comes first: a second zero is the bleedout's business");
            Assert.That(ordinary, Is.GreaterThan(coopBranch),
                "the co-op decision has to run BEFORE the ordinary death, or it can never win");
        }

        [Test]
        public void ADownedBodyTakesNoDamageInEitherEntryPoint()
        {
            string take = SourceLint.MethodBody(Player(), "public override void TakeDamage(float damage)");
            string apply = SourceLint.MethodBody(Player(),
                "public override bool ApplyDamage(in DamageOutcome outcome)");

            Assert.That(take.IndexOf("_coopPhase == CoopDownedPhase.Downed", System.StringComparison.Ordinal),
                Is.GreaterThanOrEqualTo(0));
            Assert.That(take.IndexOf("_coopPhase == CoopDownedPhase.Downed", System.StringComparison.Ordinal),
                Is.LessThan(take.IndexOf("base.TakeDamage", System.StringComparison.Ordinal)),
                "after `base.TakeDamage` the body is already a corpse — the guard must come first");

            Assert.That(apply.IndexOf("_coopPhase == CoopDownedPhase.Downed", System.StringComparison.Ordinal),
                Is.GreaterThanOrEqualTo(0));
            Assert.That(apply.IndexOf("_coopPhase == CoopDownedPhase.Downed", System.StringComparison.Ordinal),
                Is.LessThan(apply.IndexOf("base.ApplyDamage", System.StringComparison.Ordinal)));

            // The Debt pays for hits taken while downed, which is the only reason the guard is not a
            // bare `return`.
            Assert.That(take, Does.Contain("CreditDebt("),
                "a hit on a downed body still pays into the Debt");
        }

        [Test]
        public void ThePartySizeAndTheOtherPlayersComeFromTheSession()
        {
            string body = SourceLint.MethodBody(Player(), "private bool TryEnterCoopDowned()");

            Assert.That(body, Does.Contain("CoopPartyTotal"),
                "the party size decides whether this is a co-op run at all");
            Assert.That(body, Does.Contain("CoopOtherPlayersDownedOrDead"),
                "the all-downed arm needs to know how many teammates are already out");
            Assert.That(body, Does.Contain("CoopDeathRules.ResolveDowned("),
                "the decision must come from the pure rules, not be re-derived here");

            Assert.That(body, Does.Contain("CoopDownedOutcome.BleedOut"));
            Assert.That(body, Does.Contain("CoopDownedOutcome.Reroll"));
            Assert.That(body, Does.Contain("CoopDownedOutcome.PartyRespawn"));
            Assert.That(body, Does.Contain("CoopDownedOutcome.PartyWipe"));
        }

        [Test]
        public void EveryConstantTheRulesExposeHasACaller()
        {
            string player = Player();

            Assert.That(SourceLint.MethodBody(player, "private void EnterDowned()"),
                Does.Contain("CoopDeathRules.BleedoutTicks"),
                "the window has to come from the rules, or tuning it changes nothing");

            Assert.That(SourceLint.MethodBody(player, "private void HoldDownedBody()"),
                Does.Contain("CoopDeathRules.DownedHp"),
                "the clamp is what keeps a drain from finishing a downed player off");

            string revive = SourceLint.MethodBody(player, "public bool TryRevive()");
            Assert.That(revive, Does.Contain("CoopDeathRules.ReviveHealth("),
                "a revive must restore a fraction of max hp through the shared rule, not a flat number");
            Assert.That(revive, Does.Contain("BeginDebt()"),
                "permadeath charges the revive — without this the two modes are the same game");
            Assert.That(revive, Does.Contain("HasDebt"),
                "a character still carrying a Debt cannot be picked up again");

            string debt = SourceLint.MethodBody(player, "private void CreditDebt(float damage, bool fromBoss)");
            Assert.That(debt, Does.Contain("CoopDeathRules.DebtCredit("));
            Assert.That(debt, Does.Contain("CoopDeathRules.DebtCleared("));

            string reroll = SourceLint.MethodBody(player, "private void ApplyCoopReroll()");
            Assert.That(reroll, Does.Contain("CoopDeathRules.RerollLevel("));
        }

        [Test]
        public void TheBleedoutIsResolvedThroughThePureRules()
        {
            string body = SourceLint.MethodBody(Player(), "private void ResolveBleedoutExpiry()");

            Assert.That(body, Does.Contain("CoopDeathRules.ResolveBleedoutExpiry("),
                "a missed bleedout is respawn-or-reroll, and that split is the rule");
            Assert.That(body, Does.Contain("BeginRerolledDeath()"),
                "the permadeath arm has to reach the reroll, not the ordinary respawn");
            Assert.That(body, Does.Contain("AnnounceCoopDeath("));
        }

        [Test]
        public void TheDeathAnnouncementLeavesTheDownedPhaseFirst()
        {
            string body = SourceLint.MethodBody(Player(), "private void AnnounceCoopDeath(bool coopReroll, bool partyWipe)");

            int leaveDowned = body.IndexOf("_coopPhase = CoopDownedPhase.Resolving",
                System.StringComparison.Ordinal);
            int clearFlag = body.IndexOf("IsDownedState = false", System.StringComparison.Ordinal);
            int raise = body.IndexOf("RaiseDeath()", System.StringComparison.Ordinal);

            Assert.That(leaveDowned, Is.GreaterThanOrEqualTo(0));
            Assert.That(clearFlag, Is.GreaterThan(leaveDowned),
                "the record flag and the local phase must not disagree for a frame");
            Assert.That(raise, Is.GreaterThan(clearFlag),
                "raising the death while still Downed would put the body straight back on the floor");
        }

        [Test]
        public void TheDownedFlagAndTheDebtRideTheSnapshot()
        {
            string state = SourceLint.ReadStripped(SimUnitStatePath);

            string write = SourceLint.MethodBody(state,
                "public readonly void WriteTo(System.IO.BinaryWriter writer)");
            Assert.That(write, Does.Contain("writer.Write(DebtProgress)"),
                "the Debt has to reach the wire or a client cannot know a body is un-revivable");

            string read = SourceLint.MethodBody(state,
                "public static SimUnitState ReadFrom(System.IO.BinaryReader reader)");
            Assert.That(read, Does.Contain("DebtProgress = reader.ReadByte()"),
                "a writer without a reader is a field that costs a byte and says nothing");

            string unit = SourceLint.ReadStripped(UnitControllerPath);
            Assert.That(unit, Does.Contain("protected bool IsDownedState"),
                "the player writes the downed flag through one named seam, not through the record");
            Assert.That(unit, Does.Contain("protected byte DebtProgressState"));
        }

        [Test]
        public void TheTickerAndTheReviveVerbAreCreatedOnTheBody()
        {
            string player = Player();

            Assert.That(player, Does.Contain("AddComponent<PlayerCoopDeathTicker>"),
                "the bleedout counts sim ticks, so it needs the tick component");
            Assert.That(player, Does.Contain("AddComponent<ReviveInteractable>"),
                "the verb has to exist on the body before anyone can point at it");

            string attach = SourceLint.MethodBody(player,
                "public override void AttachSimulation(PFE.Core.SimClock clock, PFE.Core.SimLoop loop)");
            Assert.That(attach, Does.Contain("_coopDeathTicker.Attach(clock, loop)"),
                "an unregistered tickable never runs, which presents as a bleedout that never expires");

            string ticker = SourceLint.ReadStripped(TickerPath);
            Assert.That(ticker, Does.Contain("SimTickOrder.PlayerMotor"),
                "registered before the damage slot, so a hit that downs the player cannot spend a tick " +
                "of the window on the same frame");
            Assert.That(ticker, Does.Contain("TickCoopDowned()"));

            string revive = SourceLint.ReadStripped(RevivePath);
            Assert.That(revive, Does.Contain("TryRevive()"),
                "the verb must reach the body's own revive, not re-implement it");

            string can = SourceLint.MethodBody(revive, "public bool CanInteract(GameObject user)");
            Assert.That(can, Does.Contain("IsDowned"),
                "a standing body offers no revive prompt");

            string interact = SourceLint.MethodBody(revive, "public void Interact(GameObject user)");
            Assert.That(interact, Does.Contain("SimPeerRole.Client"),
                "a joined client cannot run the revive locally — it has to send the press");
            Assert.That(interact, Does.Contain("RaiseRevive()"),
                "the client's press becomes the command bit the host resolves");
            Assert.That(interact, Does.Contain("TryRevive()"),
                "the host runs the one authoritative revive");
        }

        [Test]
        public void TheRerollRebuildsTheSheetRatherThanTaxingTheOldOne()
        {
            string stats = SourceLint.ReadStripped(CharacterStatsPath);
            string body = SourceLint.MethodBody(stats, "public void ApplyCoopReroll(int newLevel)");

            Assert.That(body, Does.Contain("skillLevels.Clear()"),
                "keeping the old skills would make the reroll a level tax on the same character");
            Assert.That(body, Does.Contain("perkRanks.Clear()"));
            Assert.That(body, Does.Contain("CoopDeathRules.RerollSkillPoints("));
            Assert.That(body, Does.Contain("CoopDeathRules.RerollPerkPoints("));
            Assert.That(body, Does.Contain("RecalculateStats()"),
                "the derived stats must be rebuilt or the new level is cosmetic");
            Assert.That(body, Does.Contain("AutoPump()"),
                "under the Random skills rule a rerolled character spends its pool like everyone else");
        }

        [Test]
        public void TheRerollLiquidatesTheBagBeforeItRebuildsTheSheet()
        {
            string player = Player();
            string reroll = SourceLint.MethodBody(player, "private void ApplyCoopReroll()");

            int liquidate = reroll.IndexOf("CoopRerollLiquidation.Liquidate(",
                System.StringComparison.Ordinal);
            int rebuild = reroll.IndexOf("_characterStats.ApplyCoopReroll(",
                System.StringComparison.Ordinal);

            Assert.That(liquidate, Is.GreaterThanOrEqualTo(0),
                "a reroll that keeps the old bag is a level tax, not a lost character");
            Assert.That(rebuild, Is.GreaterThan(liquidate),
                "the bag belongs to the character being replaced — value it before the sheet changes " +
                "under it");
            Assert.That(reroll, Does.Contain("PlayerInventory.ItemRowAttrsOrNull"),
                "the valuation has to read the same @sell table the vendor's Sell page reads");
        }

        [Test]
        public void TheLiquidationSellsOnlyWhatTheVendorWouldBuy()
        {
            string body = SourceLint.MethodBody(SourceLint.ReadStripped(LiquidationPath),
                "public static int Liquidate(GameInventory inventory, Func<string, string> rowAttrs)");

            // Snapshot, then mutate. Walking a live dictionary while removing from it is the defect
            // that shows up on the third row of a real bag and never in a one-row fixture.
            int snapshot = body.IndexOf("new List<string>(inventory.Items.Keys)",
                System.StringComparison.Ordinal);
            int firstRemoval = body.IndexOf("inventory.RemoveItem(", System.StringComparison.Ordinal);

            Assert.That(snapshot, Is.GreaterThanOrEqualTo(0), "the key set must be copied before removal");
            Assert.That(firstRemoval, Is.GreaterThan(snapshot));

            // The wallet is an item row, so the money guard has to come before the removal loop can
            // reach it — otherwise the liquidation sells the caps into itself.
            int moneyGuard = body.IndexOf("GameInventory.MoneyItemId", System.StringComparison.Ordinal);
            Assert.That(moneyGuard, Is.GreaterThanOrEqualTo(0));
            Assert.That(moneyGuard, Is.LessThan(firstRemoval));

            // A scheme weapon is downgraded rather than removed by `RemoveWeapon`, so selling it would
            // credit caps for a weapon still in the bag. The guard is the `s_` lookup.
            Assert.That(body, Does.Contain("inventory.HasItem("),
                "a scheme-held weapon cannot be removed, so it must not be sold either");

            Assert.That(body, Does.Contain("CoopDeathRules.RerollCaps(value)"),
                "the two-thirds conversion is the rule's, not a number repeated here");
            Assert.That(body, Does.Contain("inventory.AddMoney(credit)"),
                "a liquidation that computes caps and never credits them is a silent item sink");
        }

        [Test]
        public void TheSessionPublishesAndClearsThePartyCounts()
        {
            string session = ReadUnderAssets(SessionPath);

            Assert.That(session, Does.Contain("CoopPartyTotal = () =>"),
                "the count has to be a live read: peers join and drop mid-run");
            Assert.That(session, Does.Contain("CoopOtherPlayersDownedOrDead = CountOtherPlayersOut"));
            Assert.That(session, Does.Contain("MapBridge.CoopPartyTotal = null"),
                "a torn-down session must not leave a stale party size behind");
            Assert.That(session, Does.Contain("MapBridge.CoopOtherPlayersDownedOrDead = null"));

            string bridge = SourceLint.ReadStripped(MapBridgePath);
            Assert.That(bridge, Does.Contain("public static System.Func<int> CoopPartyTotal"));
            Assert.That(bridge, Does.Contain("public static System.Func<int> CoopOtherPlayersDownedOrDead"));
        }

        [Test]
        public void TheBannerHasAConsumer()
        {
            string hud = SourceLint.ReadStripped(HudPath);

            Assert.That(hud, Does.Contain("CoopDeathFeedback.MessageShown +="),
                "a producer with no consumer is absent — the downed countdown has to reach the label");
            Assert.That(hud, Does.Contain("CoopDeathFeedback.MessageShown -="),
                "a rebuilt HUD that only subscribes draws every banner twice");
        }
    }
}
