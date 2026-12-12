using System;
using NUnit.Framework;
using PFE.Tests.Editor.Common;
using PFE.UI.PipBuck;

namespace PFE.Tests.EditMode.UI
{
    /// <summary>
    /// Pins the <b>wiring</b> of the vault page and its persistence — which call the save path makes,
    /// and in which order — for the parts a behavioural fixture cannot reach.
    ///
    /// <para><b>Why lints and not behavioural tests.</b> <c>PipBuckBootstrapper</c> and
    /// <c>SaveManager</c> are <c>MonoBehaviour</c>s reached only through a live scene, and both
    /// <c>JsonUtility</c> and <c>Debug.Log</c> are ECalls outside the editor, so nothing in them runs
    /// headlessly. The transforms that CAN run offline are covered by <see cref="PipVaultListTests"/>,
    /// <c>PipVaultLogicTests</c>, <c>VaultStorageTests</c> and <c>VaultSaveCodecTests</c>; what is left,
    /// and what these lints pin, is the seams: the stub replacement, the terminal's page-9 branch, and
    /// the save/load calls — a missing or reordered call, which no codec test can see.</para>
    /// </summary>
    [TestFixture]
    public sealed class PipVaultWiringLintTests
    {
        private const string BootstrapperPath = "UI/PipBuck/PipBuckBootstrapper.cs";
        private const string SaveManagerPath = "Systems/Map/Serialization/SaveManager.cs";
        private const string WorldSaveDataPath = "Systems/Map/Serialization/WorldSaveData.cs";
        private const string GameManagerPath = "Core/GameManager.cs";
        private const string TerminalActionsPath = "Systems/Map/Actions/TerminalActions.cs";
        private const string VaultViewPath = "UI/PipBuck/Pages/PipPageVaultView.cs";

        private static int IndexOf(string source, string needle)
        {
            int at = source.IndexOf(needle, StringComparison.Ordinal);
            Assert.IsTrue(at >= 0, $"expected to find `{needle}`, and did not");
            return at;
        }

        // ── Page 9: the real page, not a stub ────────────────────────────────

        /// <summary>
        /// Page 9 must be the real <c>PipPageVaultView</c>. The stub's whole job was to say "not
        /// implemented" — this pins that the replacement happened and the transfer handlers are wired
        /// where the stub used to be registered.
        /// </summary>
        [Test]
        public void PageNine_IsTheVaultPageWithItsHandlersWired()
        {
            string stripped = SourceLint.ReadStripped(BootstrapperPath);
            string registration = SourceLint.MethodBody(stripped, "private void RegisterPages()");

            Assert.That(registration, Does.Contain("new PipPageVaultView"),
                "page 9 is not the vault page any more");
            Assert.That(registration, Does.Not.Contain("RegisterStub(9"),
                "page 9 is still registered as a stub, so the vault page is never shown");
            Assert.That(registration, Does.Contain("RowActivated = ActivateVaultRow"),
                "the row clicks have no host, so clicking a vault row moves nothing");
            Assert.That(registration, Does.Contain("DumpClicked = DumpToVault"),
                "the to-vault dump button has no host");
            Assert.That(registration, Does.Contain("TransferCommitted ="),
                "the Oracle's tail — pip.snd(1) and pip.setRPanel() — is not wired, so the status " +
                "monitor and the weight display never refresh after a transfer");
            Assert.That(registration, Does.Contain("vaultPage.Build("),
                "the page was registered but never built, so opening page 9 draws nothing");
        }

        /// <summary>
        /// The device's transfer tail must refresh the right-hand status monitor — the Oracle's
        /// <c>pip.setRPanel()</c> (<c>PipPageVault.as:231-233</c>) — which is the only surface that
        /// shows the bag's new weight without leaving the page.
        /// </summary>
        [Test]
        public void VaultTransfer_RefreshesTheStatusMonitor()
        {
            string registration = SourceLint.MethodBody(
                SourceLint.ReadStripped(BootstrapperPath), "private void RegisterPages()");

            string tail = registration.Substring(
                IndexOf(registration, "TransferCommitted ="));
            Assert.That(tail, Does.Contain("_monitor?.Refresh()"),
                "the monitor is not refreshed on a committed transfer, so the weight row goes stale " +
                "until the player leaves the page");
        }

        // ── The terminal's vault branch ──────────────────────────────────────

        /// <summary>
        /// The <c>vault</c> allact must still route to page 9 — <c>Interact.as:1660</c>'s
        /// <c>World.w.pip.onoff(9)</c>. The page existing is not enough if the terminal branch no
        /// longer names it.
        /// </summary>
        [Test]
        public void TerminalAction_Vault_OpensPageNine()
        {
            // The id literal IS the contract here, so this one lint reads the source with strings
            // kept — the same exception StripCommentsKeepStrings exists for. ReadStripped would
            // blank "vault" and the assertion could never match.
            string registerAll = SourceLint.MethodBody(
                SourceLint.StripCommentsKeepStrings(
                    System.IO.File.ReadAllText(System.IO.Path.Combine(
                        SourceLint.ProjectRoot(), "Assets", "_PFE", "Systems", "Map", "Actions",
                        "TerminalActions.cs"))),
                "public static void RegisterAll(ObjectActionDispatcher dispatcher, TerminalActionHost host)");

            Assert.That(registerAll, Does.Contain("TerminalAction(\"vault\""),
                "the vault allact is not registered, so the camp box opens nothing");
            Assert.That(registerAll, Does.Contain("page: 9"),
                "the vault allact no longer names page 9 (Interact.as:1660's pip.onoff(9))");
        }

        // ── The save path ────────────────────────────────────────────────────

        [Test]
        public void SaveGame_CapturesTheVault()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(SaveManagerPath),
                "public bool SaveGame(string saveId = null, LandMap landMap = null)");

            Assert.That(body, Does.Contain("CaptureVault("),
                "the save never writes the vault block, so a reload loses every stashed weapon and " +
                "armour (the stackable half rides the inventory snapshot; the instance half does not)");
        }

        [Test]
        public void LoadGame_RestoresTheVault()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(SaveManagerPath),
                "public bool LoadGame(string saveId, LandMap landMap = null)");

            Assert.That(body, Does.Contain("RestoreVault("),
                "the load never reads the vault block back, so the box comes back empty no matter " +
                "what the save carried");
        }

        /// <summary>
        /// The empty-writes-null discipline — a clean box produces no block, so a <c>null</c> block
        /// keeps meaning "this save predates the vault". Collapsing the two would make every post-
        /// feature save look like a legacy one.
        /// </summary>
        [Test]
        public void CaptureVault_WritesNullForAnEmptyBox()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(SaveManagerPath), "private void CaptureVault(WorldSaveData saveData)");

            Assert.That(body, Does.Contain("VaultSaveCodec.Capture("),
                "the capture does not go through the codec");
            Assert.That(body, Does.Contain("VaultSaveCodec.IsEmpty("),
                "the empty block is written as a block, so the absent-field legacy signal is lost");
            Assert.That(body, Does.Contain("? null :"),
                "an empty box must produce a null block (the PlayerRuntimeSaveCodec discipline)");
        }

        /// <summary>
        /// A <c>null</c> block is the pre-feature answer and must leave the live box alone — the
        /// alternative, treating "no block" as "empty box", silently deletes a stash when a legacy
        /// save is loaded.
        /// </summary>
        [Test]
        public void RestoreVault_NullBlockLeavesTheLiveBoxAlone()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(SaveManagerPath), "private void RestoreVault(WorldSaveData saveData)");

            Assert.That(body, Does.Contain("vault == null"),
                "the null block is not tested, so a pre-feature save would clear the live box");
            Assert.That(body, Does.Contain("VaultSaveCodec.Restore("),
                "the restore does not go through the codec");
        }

        /// <summary>The vault block must exist on the save root with the null-means-absent
        /// documentation — JsonUtility leaves an absent key null, which is the legacy signal.</summary>
        [Test]
        public void WorldSaveData_CarriesTheVaultBlock()
        {
            string stripped = SourceLint.ReadStripped(WorldSaveDataPath);

            Assert.That(stripped, Does.Contain("public VaultSaveData vault;"),
                "the save root has no vault field, so the block has nowhere to live");
        }

        // ── The equipped-gear guard's two halves ─────────────────────────────

        /// <summary>
        /// The guard's rule is pure (<see cref="PipVaultLogic.IsEquippedGear"/>) and tested offline;
        /// this pins that both PUT sites actually CALL it — a guard that exists but is not consulted
        /// is the wiring defect lints exist for.
        /// </summary>
        [Test]
        public void VaultStorage_BothPutSites_ConsultTheEquippedGuard()
        {
            string stripped = SourceLint.ReadStripped("Systems/Inventory/VaultStorage.cs");

            string putWeapon = SourceLint.MethodBody(stripped,
                "public bool PutWeapon(GameInventory bag, string weaponId)");
            Assert.That(putWeapon, Does.Contain("PipVaultLogic.IsEquippedGear("),
                "PutWeapon lost the equipped guard — the gun in the hand can be stashed, and the " +
                "loadout and the bag disagree about what is worn");

            string putArmor = SourceLint.MethodBody(stripped,
                "public bool PutArmor(GameInventory bag, string armorId)");
            Assert.That(putArmor, Does.Contain("PipVaultLogic.IsEquippedGear("),
                "PutArmor lost the equipped guard — the plate on the body can be stashed");
        }

        /// <summary>
        /// A fresh boot (no pending load) must empty the box: <c>SaveManager</c> survives the
        /// return-to-menu scene load, so without this a second new game inherits the previous run's
        /// stash. A pending load must NOT reset here — its vault arrives through RestoreVault — so
        /// the reset has to sit behind the same HasPendingLoad gate the load consumes.
        /// </summary>
        [Test]
        public void GameManager_ResetsTheVaultOnlyOnAFreshBoot()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(GameManagerPath), "public async void Start()");

            // The gate: a pending load must NOT reset — its vault arrives through RestoreVault inside
            // LoadGame, and resetting first would wipe the block the load is about to apply.
            Assert.That(body, Does.Contain("!GameBootData.HasPendingLoad"),
                "the vault reset lost its fresh-boot gate — a pending load's vault would be wiped " +
                "before RestoreVault applies it");

            // The ordering belt-and-braces: even if the gate were ever removed, the reset still runs
            // before the load path, so a loaded vault is re-applied afterwards rather than cleared
            // after the fact.
            Assert.Less(
                IndexOf(body, "ResetVault("),
                IndexOf(body, "LoadGame("),
                "the vault reset must run before the pending-load branch consumes the save");
        }

        // ── The header row: the Oracle titles four columns, not five ─────────

        /// <summary>
        /// <c>HeaderCaptions</c> must fill only the columns the model actually carries.
        ///
        /// <para><b>What this catches, and why it is not a style nit.</b> The vault page draws five
        /// columns, but the Oracle titles four (<c>PipPageVault.as:51-55</c> — <c>ii2</c> nazv,
        /// <c>ii7</c> kol, <c>ii8</c> mass, <c>ii9</c> mass2) and hides the rest
        /// (<c>:50</c> — <c>statHead.ns/id/cat.visible = false</c>); the fifth column is the
        /// NumericStepper, which has no caption. <see cref="PipVaultList.HeaderKeys"/> is pinned to
        /// those four by <c>PipVaultListTests.HeaderKeys_AreTheOraclesFourColumns</c>.</para>
        ///
        /// <para>Filling to <c>ColumnCount</c> therefore read <c>keys[4]</c>/<c>labels[4]</c> past
        /// the end of a four-element array. The throw surfaced in <c>PipBuckBootstrapper.Start</c>,
        /// i.e. a <b>boot abort</b>, not a cosmetic glitch: on 2026-12-11 it drove the netcheck run
        /// to 18/42 because the player died before the replication session ever opened, and every
        /// replication assertion went red for a reason unrelated to replication.</para>
        /// </summary>
        [Test]
        public void VaultHeaderCaptions_ClampToTheOraclesFourColumns()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(VaultViewPath), "private string[] HeaderCaptions()");

            Assert.That(body, Does.Contain("Math.Min(ColumnCount, Math.Min(keys.Length, labels.Length))"),
                "the caption fill is not clamped to the key arrays — the stepper's fifth column " +
                "indexes past them and throws IndexOutOfRangeException during boot");

            Assert.That(body, Does.Contain("captions[column] = string.Empty;"),
                "the column past the Oracle's four is not explicitly blank, so it either crashes " +
                "or inherits a null caption");
        }

        /// <summary>
        /// The two caption arrays must stay parallel. A mismatch does not throw — the clamp keeps
        /// the read in bounds — so it would instead <b>mislable a column</b>, which no fixture
        /// would notice. Worth a pin precisely because it fails silently.
        /// </summary>
        [Test]
        public void VaultHeaderArrays_StayParallel()
        {
            Assert.AreEqual(PipVaultList.HeaderKeys.Length, PipVaultList.HeaderLabels.Length,
                "HeaderKeys and HeaderLabels have different lengths, so one column's key and its " +
                "readable fallback belong to different columns");
        }
    }
}
