using System.IO;
using System.Runtime.CompilerServices;
using System.Security;
using NUnit.Framework;
using PFE.Data;
using PFE.Data.Definitions;
using PFE.ModAPI;
using PFE.Systems.Inventory;
using PFE.Tests.Editor.Common;
using PFE.Tests.Editor.Core;

namespace PFE.Tests.EditMode.Systems.Inventory
{
    /// <summary>
    /// Pins <see cref="StartingLoadout"/> — the port of <c>Invent.addMin()</c>
    /// (<c>pfe/scripts/fe/unit/Invent.as:1600-1615</c>).
    ///
    /// <para><b>Why a fixture for a data table.</b> The grant itself runs once, from a
    /// <c>MonoBehaviour</c>, at a moment nothing can schedule a test for, so a wrong transcription
    /// would see the console exactly once and then be invisible forever. The table is the whole rule,
    /// so the table is what gets pinned — counts, ids, stack sizes and favourite slots, against the
    /// Oracle.</para>
    ///
    /// <para><b>The last two tests are lints, and they are the ones that earn the fixture.</b> A
    /// transcription can be right and still grant nothing, if the row it names has no asset behind
    /// it. One checks that every grantable row has a file on disk; the other that the four weapons
    /// resolve through <c>ContentType.Weapon</c> and <i>not</i> through a row in the item table, so
    /// the weapon grant keeps working the way the Oracle's disjoint <c>d.weapon</c>/<c>d.item</c>
    /// tables work rather than being "fixed" by making weapons into items.</para>
    /// </summary>
    [TestFixture]
    public sealed class StartingLoadoutTests
    {
        private const string InventMin = "Invent.addMin(), Invent.as:1600-1615";

        /// <summary>
        /// <c>SeedStartingLoadout</c> branches on the "Skip training" rule — <c>Invent.as:102-110</c>
        /// deals <c>addMin()</c> only to a run carrying the <c>propusk</c> permit. Everything else in
        /// this fixture is about the <c>addMin</c> table and the seed that grants it, so the run here is
        /// the skipping one; <see cref="AddBeginIsTheArmourOnly_WhenTheTutorialIsPlayed"/> covers the
        /// other arm.
        /// </summary>
        [SetUp]
        public void SeedTheSkipTrainingRule()
        {
            PFE.Systems.Campaign.RunRules.ResetForTests();
            PFE.Systems.Campaign.RunRules.Seed(
                (int)PFE.UI.MainMenu.NewGameRuleFlags.SkipTraining);
        }

        [TearDown]
        public void ClearTheRule()
        {
            PFE.Systems.Campaign.RunRules.ResetForTests();
        }

        // ── The transcription ────────────────────────────────────────────────

        [Test]
        public void Weapons_AreTheFourAddMinGrantsInTheOraclesOrder()
        {
            Assert.That(StartingLoadout.WeaponIds, Is.EqualTo(new[] { "r32", "rech", "mont", "bat" }),
                "addMin grants r32, rech, mont and bat, and nothing else.");
        }

        [Test]
        public void Armour_IsTheStableBoySuitAddMinAndAddBeginBothGrant()
        {
            Assert.That(StartingLoadout.ArmorIds, Is.EqualTo(new[] { "pip" }),
                "addMin wears 'pip'; addBegin (Invent.as:1618-1622) grants the same one.");
        }

        [Test]
        public void Items_CarryTheOraclesStackSizesInItsOrder()
        {
            int count = StartingLoadout.Items.Length;
            Assert.That(count, Is.EqualTo(4), "addMin sets kol on exactly four item rows.");

            Assert.That(StartingLoadout.Items[0].ItemId, Is.EqualTo("p32"));
            Assert.That(StartingLoadout.Items[0].Quantity, Is.EqualTo(16), "items[\"p32\"].kol = 16");

            Assert.That(StartingLoadout.Items[1].ItemId, Is.EqualTo("pot0"));
            Assert.That(StartingLoadout.Items[1].Quantity, Is.EqualTo(1), "items[\"pot0\"].kol = 1");

            Assert.That(StartingLoadout.Items[2].ItemId, Is.EqualTo("pot1"));
            Assert.That(StartingLoadout.Items[2].Quantity, Is.EqualTo(1), "items[\"pot1\"].kol = 1");

            Assert.That(StartingLoadout.Items[3].ItemId, Is.EqualTo("screwdriver"));
            Assert.That(StartingLoadout.Items[3].Quantity, Is.EqualTo(1), "items[\"screwdriver\"].kol = 1");
        }

        [Test]
        public void EveryGrantedStackIsPositive()
        {
            // The command seam rejects a non-positive quantity, so a transposed 0 would be refused
            // and logged rather than silently granted — but the loadout should state what it means.
            for (int i = 0; i < StartingLoadout.Items.Length; i++)
            {
                Assert.That(StartingLoadout.Items[i].Quantity, Is.GreaterThan(0),
                    $"row {i} ('{StartingLoadout.Items[i].ItemId}') would be refused by " +
                    $"InventoryCommandValidation for {InventMin}");
            }
        }

        [Test]
        public void Money_IsFiftyCaps_AndIsGrantedOntoTheCapsItemRow()
        {
            Assert.That(StartingLoadout.Money, Is.EqualTo(50),
                "items[\"money\"].kol = 50 (Invent.as:1610). One store: GameInventory.Money writes that " +
                "row through ItemDefinitionResolver, so the bag row and the readout cannot disagree. " +
                "The old assertion said the port did not model money as a held item at all, which is " +
                "what let the two numbers drift apart.");
        }

        [Test]
        public void Favourites_BindTheCleaverAndPistolToSlotsOneAndTwo()
        {
            Assert.That(StartingLoadout.Favourites.Length, Is.EqualTo(2),
                "addMin favours exactly two things.");

            Assert.That(StartingLoadout.Favourites[0].ItemId, Is.EqualTo("mont"));
            Assert.That(StartingLoadout.Favourites[0].Slot, Is.EqualTo(1), "favItem(\"mont\", 1)");

            Assert.That(StartingLoadout.Favourites[1].ItemId, Is.EqualTo("r32"));
            Assert.That(StartingLoadout.Favourites[1].Slot, Is.EqualTo(2), "favItem(\"r32\", 2)");
        }

        [Test]
        public void NoIdIsNamedTwice()
        {
            // A repeat would double-grant: AddItem merges into one stack, so a duplicated row would
            // quietly inflate the total, and AddArmor refuses the second outright.
            var seen = new System.Collections.Generic.List<string>();

            foreach (string id in StartingLoadout.WeaponIds) seen.Add(id);
            foreach (string id in StartingLoadout.ArmorIds) seen.Add(id);
            foreach (StartingLoadout.Stack stack in StartingLoadout.Items) seen.Add(stack.ItemId);
            seen.Add("money");

            for (int i = 0; i < seen.Count; i++)
            {
                for (int j = i + 1; j < seen.Count; j++)
                {
                    Assert.That(seen[j], Is.Not.EqualTo(seen[i]),
                        $"'{seen[i]}' is named twice; a doubled row would double the grant.");
                }
            }
        }

        [Test]
        public void TheLoadoutNamesTenIds()
        {
            Assert.That(StartingLoadout.IdCount, Is.EqualTo(10),
                "4 weapons + 1 armour + 4 items + money. A change to any one is a change to addMin.");
        }

        // ── The lints: can the grant actually land? ───────────────────────────

        [Test]
        public void EveryGrantableRowHasAContentAssetOnDisk()
        {
            string root = SourceLint.ProjectRoot();

            foreach (StartingLoadout.Stack stack in StartingLoadout.Items)
            {
                Assert.That(File.Exists(ItemAsset(root, stack.ItemId)), Is.True,
                    $"no item row for '{stack.ItemId}': the grant would be refused and the " +
                    $"inventory would start short by {stack.Quantity} ({InventMin}).");
            }

            foreach (string id in StartingLoadout.ArmorIds)
            {
                Assert.That(File.Exists(ArmorAsset(root, id)), Is.True,
                    $"no armour row for '{id}': the grant would be refused ({InventMin}).");
            }
        }

        [Test]
        public void TheFourStartingWeaponsResolveThroughTheWeaponTable_AndNotThroughAnItemRow()
        {
            // The four `addWeapon` grants in SeedStartingLoadout resolve through ContentType.Weapon, so
            // each id needs a Resources/Weapons asset or the grant is refused at boot. Without the asset
            // the failure would be DATA rather than model, and the error log would be naming the wrong
            // thing to fix.
            //
            // The second assertion guards the tempting wrong fix. Adding a Resources/Items/r32.asset would
            // make ResolveItem answer for the id — but it would produce an item-shaped weapon: a stackable
            // row with a weight and no condition, magazine or respect state. The Oracle keeps the two
            // tables disjoint (AllData.d.weapon vs AllData.d.item) and so must the port.
            string root = SourceLint.ProjectRoot();

            foreach (string id in StartingLoadout.WeaponIds)
            {
                Assert.That(File.Exists(WeaponAsset(root, id)), Is.True,
                    $"no weapon definition for '{id}': GameInventory.AddWeapon resolves through " +
                    $"ContentType.Weapon, so the starting grant would be refused for a missing asset.");

                Assert.That(File.Exists(ItemAsset(root, id)), Is.False,
                    $"'{id}' has an item row. A weapon must resolve through ContentType.Weapon — an item " +
                    $"row would make it a stackable item with a weight and no condition or magazine. " +
                    $"Delete Resources/Items/{id}.asset.");
            }
        }

        // ── The seed versus a load ───────────────────────────────────────────

        /// <summary>
        /// The reported defect, end to end: <b>a restored save must not be topped up with the starting
        /// kit.</b>
        ///
        /// <para>Death → "Load last save" reloads the game scene, so a fresh
        /// <see cref="PlayerInventory"/> starts its seed retry loop while the loader restores the save
        /// into that same component. The restore wins; the seed then granted <c>addMin</c> a second
        /// time. Three separate losses, all silent except one: the caps row was overwritten with 50,
        /// the item rows were added on top of the saved stacks, and the weapons were <i>replaced</i>
        /// (<see cref="GameInventory.AddWeapon"/> overwrites the dictionary entry, so a battered gun
        /// came back pristine and unloaded). The one line that did surface was
        /// <c>Starting armour 'pip' was refused</c> — the refusal is the symptom, not the bug.</para>
        ///
        /// <para><b>The first four assertions are the positive control.</b> Without them the test would
        /// pass on a registry that resolved nothing: the seed would grant nothing, the save would
        /// restore an empty bag, and the re-seed would have nothing to collide with. So the kit has to
        /// be demonstrably there before the restore happens.</para>
        /// </summary>
        [Test]
        public void ARestoredSaveIsNotToppedUpWithTheStartingKit()
        {
            ContentRegistry registry = BuildStartingKitRegistry();

            // ── A new game: the kit lands ────────────────────────────────────────────────
            //
            // An UNINITIALISED shell, not `new GameObject().AddComponent<PlayerInventory>()`: the
            // GameObject constructor is an ECall, and that is what would keep this fixture out of the
            // offline wall — a guard that only runs when someone drives the editor is how a regression
            // comes back. The seed, the restore and the latch touch managed state only (the same
            // argument DifficultyRulesTests makes for `CharacterStats`); if that ever stops being true
            // this test dies with a SecurityException naming the new Unity call.
            PlayerInventory newGame = FreshPlayerInventory(registry);
            newGame.SeedStartingLoadout();
            GameInventory live = newGame.Inventory;

            Assert.That(live.Money, Is.EqualTo(StartingLoadout.Money),
                "the seed did not run, so nothing below can collide with it — the registry resolved " +
                "no rows and the rest of this test would pass for the wrong reason");
            Assert.That(live.GetArmor("pip") != null, Is.True, "addMin wears 'pip'");
            Assert.That(live.GetItem("p32").Quantity, Is.EqualTo(16), "items[\"p32\"].kol = 16");
            Assert.That(live.GetWeapon("r32") != null, Is.True, "addWeapon grants r32");

            // ── Play, then save ─────────────────────────────────────────────────────────
            live.Money = 480;
            live.AddItem(live.GetItem("p32").Definition, 8);
            GameInventorySaveData save = live.CreateSaveData();

            // ── Death → "Load last save" ─────────────────────────────────────────────────
            //
            // A SECOND component, and that is the whole point: the load is a scene reload, so the
            // PlayerInventory that takes the restore is a fresh one whose latch is still false. Reusing
            // the instance above would model nothing — it seeded a minute ago, so its own early-out
            // would make any assertion here pass no matter what the loader did.
            PlayerInventory reloaded = FreshPlayerInventory(registry);
            try
            {
                reloaded.Inventory.RestoreFromSaveData(
                    save,
                    id => registry.Get<ItemDefinition>(ContentType.Item, id),
                    id => registry.Get<WeaponDefinition>(ContentType.Weapon, id));
            }
            catch (SecurityException)
            {
                // The failure mode when the weapon table is NOT consulted: every weapon row falls back
                // to a synthetic item shell, and building one is `ScriptableObject.CreateInstance` — an
                // ECall that throws wherever the native engine is absent. Named here rather than left to
                // surface as a bare "ECall methods must be packaged into a system module", which reads
                // as a broken harness instead of as the missing resolver it is. (In the editor the same
                // defect fails the assertion below instead, because CreateInstance works there.)
                Assert.Fail("restoring a weapon row fell back to a synthetic item shell, so the weapon " +
                            "table was not consulted: the restored gun carries no WeaponDefinition and " +
                            "SaveManager leaves the player empty-handed");
            }

            // Captured AFTER the restore: the restore builds new instances, so this is the one the
            // seed must leave alone.
            //
            // `!= null` rather than `Is.Not.Null`: NUnit's null constraint reflects into UnityEngine to
            // ask whether the value is a GameObject, and that reflection is an ECall — it throws in the
            // very environment this fixture is written to run in.
            GameInventory restored = reloaded.Inventory;
            GameWeaponInstance restoredGun = restored.GetWeapon("r32");
            Assert.That(restoredGun?.WeaponDefinition != null, Is.True,
                "the restored weapon carries no WeaponDefinition, so SaveManager cannot equip it and " +
                "the player loads empty-handed with the gun still listed in the Pip-Buck — the item " +
                "resolver answers null for a weapon id, so the weapon table has to be handed over too");

            // The loader's half of the contract, then the seed's own frame-driven retry.
            reloaded.SkipStartingLoadout();
            reloaded.SeedStartingLoadout();

            Assert.That(restored.Money, Is.EqualTo(480),
                "the boot kit overwrote the saved caps with 50 — a load that silently costs the " +
                "player every cap they had");
            Assert.That(restored.GetItem("p32").Quantity, Is.EqualTo(24),
                "the boot kit added its 16 rounds on top of the saved stack");
            Assert.That(restored.GetWeapon("r32"), Is.SameAs(restoredGun),
                "the boot kit replaced the weapon instance, which throws away the saved condition and " +
                "loaded rounds (AddWeapon overwrites the row)");
        }

        /// <summary>
        /// The other arm of <c>Invent.as:102-110</c>: a run that plays the tutorial gets
        /// <c>addBegin()</c> — the Stable-boy armour, worn, and nothing else. The <c>begin</c> land
        /// supplies the weapons and the supplies as world pickups, so granting them here as well is
        /// the double-kit bug this branch exists to prevent.
        /// </summary>
        [Test]
        public void AddBeginIsTheArmourOnly_WhenTheTutorialIsPlayed()
        {
            PFE.Systems.Campaign.RunRules.ResetForTests();
            PFE.Systems.Campaign.RunRules.Seed((int)PFE.UI.MainMenu.NewGameRuleFlags.None);

            PlayerInventory newGame = FreshPlayerInventory(BuildStartingKitRegistry());
            newGame.SeedStartingLoadout();
            GameInventory bag = newGame.Inventory;

            Assert.That(bag.GetArmor("pip") != null, Is.True, "addBegin wears 'pip'");
            Assert.That(bag.CurrentArmorId, Is.EqualTo("pip"), "addBegin sets cArmorId = \"pip\"");
            Assert.That(bag.Money, Is.EqualTo(0), "addBegin sets no caps");
            Assert.That(bag.GetWeapon("r32") == null, Is.True, "addBegin grants no weapon");
            Assert.That(bag.HasItem("p32"), Is.False, "addBegin grants no rounds");
            Assert.That(bag.HasItem("pot0"), Is.False, "addBegin grants no potions");
        }

        private static PlayerInventory FreshPlayerInventory(ContentRegistry registry)
        {
            var inventory = (PlayerInventory)RuntimeHelpers.GetUninitializedObject(typeof(PlayerInventory));
            inventory.Construct(registry);
            return inventory;
        }

        /// <summary>
        /// The two halves of the latch, pinned in source: the seed must stay gated on
        /// <c>_loadoutSeeded</c>, and <see cref="PlayerInventory.SkipStartingLoadout"/> must be what
        /// sets it.
        ///
        /// <para><b>Why the early-out is pinned as a whole line.</b> A <c>Does.Contain("_loadoutSeeded")</c>
        /// would be satisfied by the assignments alone, so a deleted guard would still read as
        /// guarded. The statement has to be matched in its standalone form.</para>
        /// </summary>
        [Test]
        public void TheSeedStaysLatched_AndALoadIsWhatSetsTheLatch()
        {
            string source = SourceLint.ReadStripped("Systems/Inventory/PlayerInventory.cs");

            string seed = SourceLint.MethodBody(source, "public void SeedStartingLoadout()");
            Assert.That(System.Text.RegularExpressions.Regex.IsMatch(seed, @"(?m)^\s*if \(_loadoutSeeded\) return;\s*$"),
                Is.True,
                "SeedStartingLoadout lost its early-out, so it would grant the kit every frame — and " +
                "on a load, on top of the restored save");

            string skip = SourceLint.MethodBody(source, "public void SkipStartingLoadout()");
            Assert.That(skip, Does.Contain("_loadoutSeeded = true;"),
                "SkipStartingLoadout no longer sets the latch, so the loader's call would do nothing");
        }

        // ── Paths ────────────────────────────────────────────────────────────

        /// <summary>Where the port's <c>ContentType.Item</c> rows for consumables live.</summary>
        private static string ItemAsset(string root, string itemId)
            => Path.Combine(root, "Assets", "_PFE", "Data", "Resources", "Items", itemId + ".asset");

        /// <summary>Where armour rows live. They register as <c>ContentType.Item</c> too.</summary>
        private static string ArmorAsset(string root, string armorId)
            => Path.Combine(root, "Assets", "_PFE", "Data", "Resources", "Armor", armorId + ".asset");

        /// <summary>Where weapon definitions live — the table <c>GameInventory.AddWeapon</c> resolves
        /// through, and the table a weapon id must NOT also appear in as an item row.</summary>
        private static string WeaponAsset(string root, string weaponId)
            => Path.Combine(root, "Assets", "_PFE", "Data", "Resources", "Weapons", weaponId + ".asset");

        /// <summary>
        /// A registry holding exactly the ten <c>addMin</c> rows. The ids come from
        /// <see cref="StartingLoadout"/> rather than from a second hand-written list, so a change to the
        /// table cannot leave this fixture testing a stale kit.
        ///
        /// <para><b>Stubs, not <c>Resources.Load</c>.</b> Reading the shipped assets would tie the test to
        /// the editor's asset database (an ECall offline); <see cref="OfflineScriptableObject"/> allocates
        /// a definition that works in both. The real assets are already pinned by
        /// <see cref="EveryGrantableRowHasAContentAssetOnDisk"/>, which is the test that should fail when
        /// a row loses its file.</para>
        /// </summary>
        private static ContentRegistry BuildStartingKitRegistry()
        {
            var registry = new ContentRegistry();
            var baseGame = new ModManifest { modId = "pfe.base", loadOrder = 0 };

            foreach (string id in StartingLoadout.WeaponIds)
            {
                WeaponDefinition weapon = OfflineScriptableObject.Create<WeaponDefinition>();
                weapon.weaponId = id;
                registry.Register(baseGame, weapon);
            }

            foreach (string id in StartingLoadout.ArmorIds)
            {
                ItemDefinition armor = MakeItem(id);

                // `IsArmour` is `armourLevels.Length > 0`, and that flag is what the armour resolver
                // filters on — a stub without it would be refused as "no armour row".
                armor.armourLevels = new EquipmentData[1];
                registry.Register(baseGame, armor);
            }

            foreach (StartingLoadout.Stack stack in StartingLoadout.Items)
            {
                registry.Register(baseGame, MakeItem(stack.ItemId));
            }

            // The caps row. `addMin`'s last line writes it, and the defect this fixture covers is
            // precisely that write landing on a restored balance.
            registry.Register(baseGame, MakeItem("money"));

            return registry;
        }

        private static ItemDefinition MakeItem(string id)
        {
            ItemDefinition item = OfflineScriptableObject.Create<ItemDefinition>();
            item.itemId = id;
            return item;
        }
    }
}
