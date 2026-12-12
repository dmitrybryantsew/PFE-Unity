using System;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.EditMode.Systems.Map.Serialization
{
    /// <summary>
    /// Pins the <b>wiring</b> of the save/load path: which call the loader makes, and in which order.
    ///
    /// <para><b>Why lints and not behavioural tests.</b> <c>SaveManager</c> is a <c>MonoBehaviour</c>
    /// reached only through a live scene, and both <c>JsonUtility</c> and <c>Debug.Log</c> are ECalls
    /// outside the editor, so nothing in it can run headlessly — a fixture that reached it would throw
    /// <c>SecurityException</c> before its first assertion. The transforms that <i>can</i> be tested
    /// offline live in <c>PlayerRuntimeSaveCodec</c> and are covered by
    /// <c>PlayerRuntimeSaveCodecTests</c>. What is left, and what these lints pin, is the wiring: a
    /// missing or reordered call, which no codec test can see.</para>
    ///
    /// <para><b>Every assertion is an ORDER, not a presence, wherever order is the contract.</b> The
    /// recurring defect in this area is not a deleted call but a call left in the wrong place: the
    /// weapon restore before the equip (which silently drops ammo, because the runtime restore is
    /// guarded on the loadout having a weapon), the room re-render before the player restore (which
    /// pans the camera to where the player used to be), the mod check after the restore (which reports
    /// the absence of content the player has already lost). A presence check passes in all three.</para>
    /// </summary>
    [TestFixture]
    public sealed class SaveRuntimeWiringLintTests
    {
        private const string SaveManagerPath = "Systems/Map/Serialization/SaveManager.cs";
        private const string GameManagerPath = "Core/GameManager.cs";
        private const string MenuPath = "UI/MainMenu/MainMenuSceneBootstrapper.cs";
        private const string DeserializerPath = "Systems/Map/Serialization/WorldDeserializer.cs";

        private static string LoadGameBody()
        {
            return SourceLint.MethodBody(
                SourceLint.ReadStripped(SaveManagerPath),
                "public bool LoadGame(string saveId, LandMap landMap = null)");
        }

        private static string SaveGameBody()
        {
            return SourceLint.MethodBody(
                SourceLint.ReadStripped(SaveManagerPath),
                "public bool SaveGame(string saveId = null, LandMap landMap = null)");
        }

        private static string RestorePlayerBody()
        {
            return SourceLint.MethodBody(
                SourceLint.ReadStripped(SaveManagerPath),
                "private void RestorePlayerState(PlayerStateSnapshot playerState)");
        }

        private static int IndexOf(string source, string needle)
        {
            int at = source.IndexOf(needle, StringComparison.Ordinal);
            Assert.IsTrue(at >= 0, $"expected to find `{needle}`, and did not");
            return at;
        }

        // ── The player snapshot ───────────────────────────────────────────────

        /// <summary>
        /// The three runtime blocks must all be restored. Each one is a separate defect when missing:
        /// no radiation restore leaves <c>rad</c> at 0, which is a permanent hp-ceiling BUFF; no status
        /// restore heals every wound; no effect restore deletes every timed effect.
        /// </summary>
        [Test]
        public void RestorePlayerState_RestoresRadiationStatusAndEffects()
        {
            string body = RestorePlayerBody();

            Assert.That(body, Does.Contain("Radiation.Restore("),
                "radiation was not restored, so a reload cures the player's permanent hp loss");
            Assert.That(body, Does.Contain("RestoreStatus("),
                "the cut/poison/stun counters were not restored, so a reload heals every wound");
            Assert.That(body, Does.Contain("RestoreEffects("),
                "the active timed effects were not restored, so a reload deletes every buff and DoT");
        }

        /// <summary>
        /// The weapon must be in the hand <b>before</b> its runtime is restored.
        ///
        /// <para><c>weaponRuntime.RestoreTo(loadout.Current.State)</c> is guarded on
        /// <c>loadout.Current?.State != null</c>. Without the equip, <c>Current</c> is null, the guard
        /// skips the restore, and the player loses the weapon AND its ammo, durability and fire mode —
        /// silently, because a skipped guarded call logs nothing.</para>
        /// </summary>
        [Test]
        public void RestorePlayerState_EquipsTheWeaponBeforeRestoringItsRuntime()
        {
            string body = RestorePlayerBody();

            Assert.Less(
                IndexOf(body, "loadout.Equip("),
                IndexOf(body, "weaponRuntime.RestoreTo("),
                "the runtime restore is guarded on `loadout.Current` being non-null, so equipping " +
                "afterwards drops the saved ammo, durability and fire mode with no error anywhere");
        }

        /// <summary>
        /// The plate is restored from the inventory row, not rebuilt from a definition: the row carries
        /// the saved condition, so rebuilding would restore the armour and quietly repair it.
        /// </summary>
        [Test]
        public void RestorePlayerState_RestoresThePlateFromTheInventoryRow()
        {
            string body = RestorePlayerBody();

            Assert.That(body, Does.Contain("Armors.TryGetValue("),
                "the armour was not looked up in the restored inventory, so a battered plate comes " +
                "back repaired — a load that is a free buff");
            Assert.That(body, Does.Contain("EquipArmour("),
                "the restored armour row was never put on the player");
        }

        /// <summary>
        /// The boot-time starting kit must not be dealt on top of a restored save.
        ///
        /// <para><b>The defect.</b> A load is a scene reload, so the <c>PlayerInventory</c> that takes
        /// the restore is a fresh component whose starting-loadout latch is false; its seed retries
        /// from <c>Update</c> until the registry is populated, and by then the bag is full. It then
        /// granted <c>addMin</c> again: armour <c>pip</c> refused as <c>Already have armor</c> (the red
        /// error reported after death → "Load last save"), the item rows added on top of the saved
        /// stacks, the weapons replaced by fresh instances, and the caps row overwritten with 50.</para>
        ///
        /// <para><b>Why the order and not just the presence.</b> The skip has to describe the inventory
        /// this method filled, so it belongs after <c>RestoreFromSaveData</c>, inside the branch that
        /// ran it — an unconditional call at the top of the method would also suppress the kit for a
        /// save that carries no inventory block, where dealing it is the only sensible recovery.</para>
        /// </summary>
        [Test]
        public void RestorePlayerState_SuppressesTheBootKitAfterRestoringTheInventory()
        {
            string body = RestorePlayerBody();

            Assert.Less(
                IndexOf(body, "RestoreFromSaveData("),
                IndexOf(body, "SkipStartingLoadout("),
                "the starting kit was not suppressed after the restore, so a load re-dealt addMin on " +
                "top of the save: caps reset to 50, ammo doubled, weapons replaced, 'pip' refused");
        }

        // ── The load funnel ───────────────────────────────────────────────────

        /// <summary>
        /// The room re-render must come <b>after</b> the player restore: <c>ApplyRestoredRoom</c> snaps
        /// the camera to the player, so refreshing first pans the view to wherever the player was
        /// standing before the load.
        /// </summary>
        [Test]
        public void LoadGame_RefreshesTheRoomAfterRestoringThePlayer()
        {
            string body = LoadGameBody();

            Assert.Less(
                IndexOf(body, "RestorePlayerState("),
                IndexOf(body, "RefreshRestoredRoom("),
                "ApplyRestoredRoom snaps the camera to the player, so refreshing before the player " +
                "is restored pans the view to the pre-load position");
        }

        /// <summary>
        /// The refresh must be reachable from <c>SaveManager.LoadGame</c> and not only from
        /// <c>GameManager.LoadGame</c>. A load started from the main menu boots the game scene and calls
        /// this method directly, never passing through <c>GameManager.LoadGame</c>, so a refresh that
        /// lived only there drew the wrong room on every menu load.
        /// </summary>
        [Test]
        public void RefreshRestoredRoom_RebuildsLayersBeforeRendering()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(SaveManagerPath),
                "private static void RefreshRestoredRoom(LandMap map)");

            Assert.Less(
                IndexOf(body, "map.LoadState()"),
                IndexOf(body, "ApplyRestoredRoom("),
                "LoadState rebuilds ObjectPhysicsLayer and the moving platforms; rendering first " +
                "leaves a door restored as closed still non-solid");
        }

        /// <summary>
        /// The mod check runs <b>before</b> anything is restored, so the warning sits in the log ahead
        /// of the effects and weapons it explains the absence of.
        /// </summary>
        [Test]
        public void LoadGame_ValidatesModMetadataBeforeRestoringAnything()
        {
            string body = LoadGameBody();

            Assert.Less(
                IndexOf(body, "ValidateModMetadata("),
                IndexOf(body, "RestoreToMap("),
                "a missing-mod report that lands after the restore describes a loss the player has " +
                "already suffered, with nothing before it to explain the gap");
        }

        /// <summary>
        /// A cross-land load must be reported. The land rebuild is asynchronous
        /// (<c>TransitionToLand</c> publishes a build request), so the load cannot repair it — but
        /// writing one land's room coordinates into another's map in silence is the failure that
        /// actually shipped.
        /// </summary>
        [Test]
        public void LoadGame_ReportsACrossLandLoad()
        {
            string body = LoadGameBody();

            Assert.Less(
                IndexOf(body, "WarnOnCrossLandLoad("),
                IndexOf(body, "RestoreToMap("),
                "the mismatch has to be named before the coordinates are written, not after");
        }

        [Test]
        public void SaveGame_RecordsTheModSet()
        {
            Assert.That(SaveGameBody(), Does.Contain("CaptureModMetadata("),
                "the save's mod metadata was never written, so a load has no way to know which " +
                "content the file expected");
        }

        // ── Boot ──────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>GameManager</c> owns the <c>GameDatabase</c> and is the only place guaranteed to run
        /// before a save is possible, so it is what has to hand the registry over.
        /// </summary>
        [Test]
        public void GameManager_HandsTheContentRegistryToSaveManager()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(GameManagerPath), "public async void Start()");

            Assert.That(body, Does.Contain("SetContentRegistry("),
                "nothing ever called SetContentRegistry, so every save would record no mods at all " +
                "and every load would report nothing missing");
        }

        /// <summary>
        /// The pending load must be consumed <b>after</b> the world exists and SaveManager holds the
        /// map — a load restores room coordinates and a player position, and writing those into an
        /// empty map that the build then overwrites loses the save entirely.
        /// </summary>
        [Test]
        public void GameManager_ConsumesThePendingLoadAfterTheWorldIsBuilt()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(GameManagerPath), "public async void Start()");

            Assert.Less(
                IndexOf(body, "SetLandMap("),
                IndexOf(body, "HasPendingLoad"),
                "the pending load was read before SaveManager had the map");
            Assert.Less(
                IndexOf(body, "HasPendingLoad"),
                IndexOf(body, "LoadGame("),
                "the pending save id was read but never handed to LoadGame");
        }

        // ── Main menu ─────────────────────────────────────────────────────────

        /// <summary>
        /// Continue means "resume where I was". It used to open the Load panel, which made it identical
        /// to Load game and left the player one extra click from what they asked for.
        /// </summary>
        [Test]
        public void MainMenu_ContinueStartsALoadInsteadOfOpeningTheList()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(MenuPath), "void OnContinuePressed()");

            Assert.That(body, Does.Contain("StartLoad("),
                "Continue no longer starts a load, so the newest save is unreachable in one click");
            Assert.That(body, Does.Not.Contain("ShowLoadGame()"),
                "Continue still opens the Load panel, which is what Load game already does");
        }

        /// <summary>
        /// The choice is recorded <b>before</b> the scene changes: the game scene shares no object with
        /// the menu, so a request written after the transition would have no reader.
        /// </summary>
        [Test]
        public void MainMenu_LoadRecordsTheChoiceBeforeChangingScene()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(MenuPath), "void StartLoad(string saveId, string landId)");

            Assert.Less(
                IndexOf(body, "SetPendingLoad("),
                IndexOf(body, "LoadSceneAsync("),
                "the hand-off must be written before the scene load, or the game scene boots with " +
                "no idea which save to open");
        }

        /// <summary>
        /// A load must not inherit a LAN request or a new-game draft: the first would turn the boot into
        /// a host/client start, and the second would dress the loaded character in an abandoned draft's
        /// name and body.
        /// </summary>
        [Test]
        public void MainMenu_LoadClearsTheOtherHandOffs()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(MenuPath), "void StartLoad(string saveId, string landId)");

            Assert.That(body, Does.Contain("PfeNetLaunchData.ClearPending()"),
                "a failed Connect request would be consumed by the session watcher and turn this " +
                "load into a host/client boot");
            Assert.That(body, Does.Contain("GameBootData.ClearPendingNewGame()"),
                "the new-game draft would seed the loaded character's name and body");
        }

        /// <summary>
        /// The Load panel must build clickable cards. The defect this replaces was a single text block
        /// ending in a TODO: it listed saves and nothing in it could be clicked, so Load game was a
        /// dead end.
        /// </summary>
        [Test]
        public void MainMenu_LoadPanelBuildsClickableCards()
        {
            string stripped = SourceLint.ReadStripped(MenuPath);

            string build = SourceLint.MethodBody(stripped, "CanvasGroup BuildLoadPanel(RectTransform parent)");

            // Pinned as CODE, not as the object's name: `ReadStripped` blanks string literals, so
            // `Does.Contain("LoadListContent")` could never match — the GameObject name lives inside
            // quotes. The assignment and the ScrollRect wiring are what actually say "this is a list".
            Assert.That(build, Does.Contain("_loadListContainer = MakeRect("),
                "the panel has no list container, so the cards have nowhere to go");
            Assert.That(build, Does.Contain("scrollRect.content = _loadListContainer"),
                "the list container is not the scroll view's content, so it cannot scroll");

            string populate = SourceLint.MethodBody(stripped, "void PopulateLoadPanel()");
            Assert.That(populate, Does.Contain("MakeSaveCard("),
                "the panel still renders text instead of slot cards");

            string card = SourceLint.MethodBody(stripped,
                "SaveSlotCardView MakeSaveCard(RectTransform parent, SaveMetadata save, bool isNewest,");
            Assert.That(card, Does.Contain("onClick.AddListener("),
                "the card has no click handler, so it is decoration rather than a slot");
            Assert.That(card, Does.Contain("StartLoad("),
                "clicking a card does not start a load");
        }

        /// <summary>
        /// The metadata the cards display has to actually be populated, or every card reads
        /// "Unknown wanderer — unknown land".
        /// </summary>
        [Test]
        public void SaveMetadata_CarriesTheFieldsTheCardsShow()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(DeserializerPath),
                "public static SaveMetadata GetSaveMetadata(string saveId)");

            Assert.That(body, Does.Contain("playerName ="),
                "the character name was not read out of the save, so every card is anonymous");
            Assert.That(body, Does.Contain("landId ="),
                "the land was not read out of the save, so a card cannot say where it was made");
            Assert.That(body, Does.Contain("playTime ="),
                "the played time was not read out of the save");
        }
    }
}
