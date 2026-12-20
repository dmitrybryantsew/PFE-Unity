using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using PFE.Data;
using PFE.Data.Definitions;
using PFE.ModAPI;          // ContentType lives here, not in PFE.Data (ContentRegistry implements IContentRegistry)
using PFE.Systems.Audio;
using PFE.Systems.Campaign;
using PFE.Systems.Items;
using PFE.Systems.Loot;
using PFE.Systems.Magic;
using PFE.Systems.RPG;
using PFE.Systems.Weapons;

namespace PFE.Systems.Inventory
{
    /// <summary>
    /// The player's own inventory, and the one place gameplay reaches it.
    ///
    /// <para><b>Per-player, not per-process — and that is a multiplayer decision, not a style one.</b>
    /// This is a component on the player object rather than a <c>GameLifetimeScope</c> singleton
    /// precisely so that a second player gets a second inventory. A singleton would compile, run, and
    /// be discovered only when two players in co-op started sharing one ammo pool — the exact kind of
    /// stale-belief bug this project keeps paying for. The same reasoning is why
    /// <c>PlayerSpellCaster</c> and <c>PlayerManaTicker</c> are components too.</para>
    ///
    /// <para><b>Mutations go through the command seam.</b> This class implements
    /// <see cref="IAmmoSource"/> so a weapon controller can keep holding the interface it already
    /// knows, but its <see cref="ConsumeAmmo"/> is routed through <see cref="IInventoryCommandSink"/>
    /// rather than calling <see cref="GameInventory"/> directly. Ammo consumption is the most frequent
    /// inventory mutation in the game, so leaving it outside the seam would have left the seam
    /// decorative. Reads (<see cref="GetAmmoCount"/>) stay direct and cheap.</para>
    ///
    /// <para><b>Created by <see cref="PFE.Entities.Player.PlayerController"/>, like the spell caster.</b>
    /// A scene/prefab edit would be needed to add it by hand, and the player is already assembled in
    /// <c>Awake</c> from components the controller adds — so it is created the same way, and wired
    /// through the same "apply from whichever of Construct/Awake runs second" pattern, because Unity
    /// does not order a scene component's <c>Awake</c> against the container's injection.</para>
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class PlayerInventory : MonoBehaviour, IAmmoSource, IItemSkillSource,
        PFE.Systems.RPG.IInventoryMassSource
    {
        /// <summary>The live inventory. Null until <see cref="Construct"/> has run.</summary>
        public GameInventory Inventory => _inventory;

        /// <summary>
        /// The mutation entry point. Null only in a rig that never supplied a content registry, in
        /// which case <see cref="Submit"/> rejects with a stated reason rather than throwing.
        /// </summary>
        public IInventoryCommandSink Commands => _commands;

        /// <summary>Whether the inventory exists. <c>Construct</c> runs from two places; this is the tell.</summary>
        public bool IsReady => _inventory != null;

        private GameInventory _inventory;

        /// <summary>Whether the collect-objective hook is on <see cref="_inventory"/>. See Construct.</summary>
        private bool _questCollectSubscribed;
        private IInventoryCommandSink _commands;

        /// <summary>
        /// Id → item row, kept from <see cref="Construct"/> so <see cref="DropItem"/> can build a world
        /// pickup's icon and display name without re-deriving the lookup. Null until a registry arrives.
        /// </summary>
        private Func<string, ItemDefinition> _itemResolver;

        /// <summary>
        /// Id → weapon row, kept from <see cref="Construct"/> for <see cref="ResolveWeapon"/> — the same
        /// reason <see cref="_itemResolver"/> is kept for <see cref="ResolveItem"/>. Null until a registry
        /// arrives.
        ///
        /// <para>Kept separately rather than derived, because the two tables are disjoint: a weapon id
        /// answered by the item resolver is <c>null</c>, always, and the weapon gap existed for as long as
        /// nothing held the other half of that fact.</para>
        /// </summary>
        private Func<string, WeaponDefinition> _weaponResolver;

        /// <summary>
        /// The content registry, kept so the F2 pickers can <i>enumerate</i> items rather than only
        /// resolve an id they were already given. Null until a registry arrives.
        /// </summary>
        private ContentRegistry _registry;

        /// <summary>
        /// The service a dropped item's landing sample plays through — thread E, replacing the retired
        /// <c>SoundBus.Current</c>. Arrives with the registry from <c>PlayerController</c>'s wire;
        /// null is the legitimate soundless-scene answer.
        /// </summary>
        private ISoundService _soundService;

        /// <summary>
        /// The campaign the take-quest check reads — thread E, replacing a bare
        /// <c>CampaignManager.Current</c> read. Arrives from <c>PlayerController</c>'s wire; a null
        /// (no container) falls back to the tracked static at the read site.
        /// </summary>
        private PFE.Systems.Campaign.CampaignManager _campaign;

        /// <summary>
        /// Cached result of <see cref="AvailableItemIds"/>. The overlay draws every frame and would
        /// otherwise re-materialise and re-sort all ~500 ids per repaint; the registry is populated once
        /// at boot, so one cache is enough. Cleared by <see cref="InvalidateAvailableItems"/>.
        /// </summary>
        private List<string> _availableItemIds;

        private PlayerWeaponLoadout _loadout;
        private PlayerSpellCaster _caster;

        /// <summary>
        /// Build (or re-build) the inventory and its command sink against the content registry.
        ///
        /// <para><b>Called from both <c>Construct</c> and <c>Awake</c>, in either order, so it must be
        /// safe to call twice.</b> The inventory is created once and kept; the sink is rebuilt whenever
        /// a registry is supplied, because the first call may legitimately have none (Awake ran before
        /// injection) and a sink with null resolvers would reject every id forever.</para>
        ///
        /// <para><b>Only the registry <i>object</i> is needed, not its contents.</b> The resolvers close
        /// over the registry and are invoked later, so it is fine that
        /// <c>GameDatabase.Initialize()</c> has not populated it yet at boot.</para>
        /// </summary>
        public void Construct(ContentRegistry registry, ISoundService soundService = null,
                              PFE.Systems.Campaign.CampaignManager campaign = null)
        {
            // Same non-wiping rule as the registry below: Construct runs from both sides of the
            // Construct/Awake ordering, and a later null must not erase a service that already arrived.
            if (soundService != null)
            {
                _soundService = soundService;
            }

            // Same non-wiping rule again — thread E's campaign rides the same two-sided wire.
            if (campaign != null)
            {
                _campaign = campaign;
            }

            if (_inventory == null)
            {
                _inventory = new GameInventory();
            }

            // AS3 `World.w.hardInv` is world state, not bag state: `newGame1` sets it from the save
            // (`World.as:899-909`) and from the new-game choice (`:907-910`) before the `Invent` is
            // built. The port has no World object, so `RunRules` carries it and this is the moment the
            // bag learns it. Written here rather than at each consumer because `CarryWeightRules`,
            // the vendor's `hardinv` rows and `ItemUseRules` all read the same property.
            //
            // A load restores `RunRules` before the player snapshot, and `PlayerController` re-asserts
            // this on `RunRules.Changed`; the write is idempotent, so whichever path runs first the
            // bag ends up agreeing with the run.
            _inventory.HardInventory = PFE.Systems.Campaign.RunRules.LimitedInventory;

            // AS3 `Invent.take`'s tail — `res = World.w.game.checkQuests(l.id)` (`Invent.as:1305`) —
            // runs on the ITEM-ADD path, so the hook belongs to the inventory that owns that path.
            //
            // <b>Why nothing did this before.</b> `CampaignManager.CheckQuests` was written, tested and
            // had exactly one production caller: the vendor's sell side. So a collect objective was
            // computed once when the quest was granted and never again — the reported "picking up a
            // cogwheel leaves the counter at 0/20", with the quest row itself present and correct.
            //
            // <b>Why `ItemQuantityAdded` and not `OnItemAdded`.</b> The latter fires only when a NEW
            // stack appears, so the second cogwheel onwards would still have been invisible. The land's
            // `eve='take'` scripts want that first-appearance meaning and keep it; a counter wants every
            // arrival.
            //
            // Guarded because `Construct` is called twice on the normal path (once by injection before
            // the registry arrives, once with it), and a doubled subscription would run the check twice
            // per pickup. Harmless — `QuestRules.Check` recomputes `Est` from the held count rather than
            // incrementing — but it is still not a thing to leave in by accident.
            if (!_questCollectSubscribed)
            {
                _questCollectSubscribed = true;
                _inventory.ItemQuantityAdded += OnItemQuantityAdded;
            }

            if (registry == null)
            {
                // No registry yet: the inventory exists so save/load and the spell caster have an
                // object to hold, but every command is rejected with a reason until a real one
                // arrives. Guessing a lookup table here would be worse than saying "not yet".
                return;
            }

            // Kept for enumeration only — deliberately NOT assigned before the null check above, so a
            // second Construct(null) cannot wipe a registry that already arrived.
            _registry = registry;
            _availableItemIds = null;   // the new registry may hold a different set

            // The item resolver is AS3's AllData.d.item. The armour resolver is deliberately the
            // narrower d.armor: it filters on IsArmour, because GameDatabase.GetItem searches every
            // item row and would happily build an "armour" out of a potion — the same trap
            // GameInventory.ArmorDefinitionResolver documents.
            Func<string, ItemDefinition> itemResolver =
                id => string.IsNullOrEmpty(id) ? null : registry.Get<ItemDefinition>(ContentType.Item, id);

            Func<string, ItemDefinition> armorResolver = id =>
            {
                ItemDefinition definition = itemResolver(id);
                return definition != null && definition.IsArmour ? definition : null;
            };

            _inventory.ArmorDefinitionResolver = armorResolver;

            // The item table AS3's `AllData.d.item` — the resolver `GameInventory.Money` needs. Caps are
            // an ordinary item row in the Oracle (`Invent.money` is `items["money"]`,
            // Invent.as:41-43), and the first write to `Money` has to be able to create that row:
            // `addMin` writes `items["money"].kol = 50` (Invent.as:1610) as its last line, before the
            // player has ever picked a cap up.
            _inventory.ItemDefinitionResolver = itemResolver;

            // The weapon resolver is AS3's AllData.d.weapon — a separate table from the item one, and
            // separate here for the same reason. Without it GameInventory.AddWeapon had no lookup that
            // could ever succeed, which is the model gap the whole weapon path was stuck behind.
            Func<string, WeaponDefinition> weaponResolver =
                id => string.IsNullOrEmpty(id) ? null : registry.Get<WeaponDefinition>(ContentType.Weapon, id);

            _inventory.WeaponDefinitionResolver = weaponResolver;
            _commands = new LocalInventoryCommandSink(_inventory, itemResolver, armorResolver, weaponResolver);
            _itemResolver = itemResolver;
            _weaponResolver = weaponResolver;

            // ...and the same two lookups, published for the one caller that has no player to ask:
            // rebuilding a room's floor loot. `WorldItemPickup.RestoreForRoom` runs from
            // `RoomVisualController.Initialize`, which is a room-build step and therefore has no
            // GameObject to GetComponent an inventory off — the container presenters all have the
            // interacting player in hand, so they never needed this. Without it a saved or re-entered
            // room's drops would resolve no definition and stay invisible-but-recorded.
            WorldItemPickup.ItemDefinitionResolver = itemResolver;
            WorldItemPickup.WeaponDefinitionResolver = weaponResolver;

            if (_caster != null)
            {
                _caster.SetInventory(_inventory);
            }
        }

        /// <summary>
        /// <c>World.w.game.checkQuests(itemId)</c> on every item arrival — the collect-objective half of
        /// <c>Invent.take</c> (<c>Invent.as:1305</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>The count is read from the inventory, not from the event.</b> <c>QuestRules.Check</c>
        /// sets <c>Est = held + Gived</c>, so it is a recomputation and is safe to run on every pickup;
        /// passing the delta would make it an increment and double-count when a quest is granted while
        /// the items are already held (<c>AddQuest</c> runs the same check).</para>
        ///
        /// <para><b>What is still not wired, named.</b> The two other AS3 call sites —
        /// <c>Consol.as:361</c> (the debug <c>give</c>) and <c>PipPageWork.as:502</c> (crafting). The
        /// <c>incQuests</c> family is <b>not</b> here and does not belong here: it is the <b>kill</b>
        /// counter (<c>Unit.as:4495-4503</c>, <c>UnitCaptive.as:133</c>, <c>UnitPhoenix.as:112</c>) and
        /// fires on a unit's death, so it lives on <c>AreaTriggerSystem.OnUnitKilled</c> and reaches this
        /// component only for its <see cref="CountOf"/> / <see cref="HasItem"/> probes.</para>
        /// </remarks>
        void OnItemQuantityAdded(GameItemInstance item, int quantity)
        {
            if (quantity <= 0) return;

            string itemId = item?.Definition != null ? item.Definition.itemId : null;
            if (string.IsNullOrEmpty(itemId)) return;

            CampaignManager campaign = _campaign ?? CampaignManager.Current;

            // `HasItem` rather than the null default: this fires on an ADD, so the row is by definition
            // present, and saying so is cheaper than letting `Check` fall back to "assume present". The
            // probe exists for the kill path, where the answer is genuinely "no row".
            campaign?.CheckQuests(CountOfItem, itemId, HasItem);
        }

        /// <summary>
        /// Whether the inventory holds a <b>row</b> for <paramref name="itemId"/> at all, even one whose
        /// quantity has fallen to zero — AS3 <c>World.w.invent.items[id] != null</c>.
        ///
        /// <para><b>Why "present" is not "count &gt; 0".</b> <c>QuestRules.Check</c> has to tell a kill
        /// sub's <c>collect</c> (a <i>unit</i> id such as <c>antF1</c>, which never has a row) from an
        /// item sub whose stack has been spent down to nothing (which does). The oracle's own guard is
        /// the row test, and it is what keeps <c>Quest.inc</c>'s kill increment from being overwritten by
        /// the re-check <c>Game.incQuests</c> runs immediately after it.</para>
        /// </summary>
        public bool HasItem(string itemId)
        {
            if (string.IsNullOrEmpty(itemId)) return false;
            return _inventory != null && _inventory.GetItem(itemId) != null;
        }

        /// <summary>How many of an item the player holds — the <c>countOf</c> seam of the quest check.</summary>
        int CountOfItem(string itemId)
        {
            GameItemInstance row = _inventory?.GetItem(itemId);
            return row != null ? row.Quantity : 0;
        }

        /// <summary>
        /// How many of an item the player holds, for callers outside this component.
        ///
        /// <para><b>Needed because the security layer is a count consumer, not an inventory owner.</b>
        /// AS3 reads <c>World.w.invent.items["pin"].kol</c> directly from <c>Interact</c>
        /// (<c>:1071</c>), and the port's equivalent — the lock rules — must not reach into
        /// <c>GameInventory</c> through a private field. Same answer as <see cref="CountOfItem"/>, one
        /// seam.</para>
        /// </summary>
        public int CountOf(string itemId) => CountOfItem(itemId);

        /// <summary>
        /// Point the weapon loadout at this inventory. <b>Must happen before
        /// <c>PlayerWeaponLoadout.Start</c> equips the starting weapon</b> — the setter rebuilds the
        /// controller factory, and a weapon equipped before that keeps the factory it was built with,
        /// so it would reload from a null source (infinite ammo) for the rest of its life.
        /// </summary>
        public void BindLoadout(PlayerWeaponLoadout loadout)
        {
            _loadout = loadout;
            if (_loadout != null)
            {
                // `this`, not `_inventory`: the loadout must consume through the command seam, or the
                // most frequent mutation in the game would bypass it.
                _loadout.AmmoSource = this;
                BindThrowSlotFromFavourites();
            }
        }

        /// <summary>AS3 `UnitPlayer.as:434-439` — `throwWeapon = invent.weapons[fav[29]]`.</summary>
        private void BindThrowSlotFromFavourites()
        {
            if (_loadout == null || _inventory == null) return;

            foreach (KeyValuePair<string, int> favourite in _inventory.FavoriteSlots)
            {
                if (favourite.Value == 29 && !string.IsNullOrEmpty(favourite.Key) &&
                    _loadout.EquipThrowById(favourite.Key))
                {
                    return;
                }
            }
        }

        /// <summary>
        /// Hand the inventory to the spell caster, which needs it as the producer for the favourite-spell
        /// hotkeys and the <c>respect == 1</c> refusal (see <c>PlayerSpellCaster.SetInventory</c>).
        /// Tolerates being called before <see cref="Construct"/>: the caster is re-notified then.
        /// </summary>
        public void BindSpellCaster(PlayerSpellCaster caster)
        {
            _caster = caster;
            if (_caster != null && _inventory != null)
            {
                _caster.SetInventory(_inventory);
            }
        }

        /// <summary>Submit a command, or reject it with a reason when no sink exists yet.</summary>
        public InventoryCommandResult Submit(InventoryCommand command)
            => _commands != null
                ? _commands.Submit(command)
                : InventoryCommandResult.Fail("the inventory has no command sink (no content registry was injected)");

        // ── The starting inventory ────────────────────────────────────────────

        /// <summary>
        /// How many frames <see cref="SeedStartingLoadout"/> keeps retrying before it gives up.
        /// Ten seconds at 60 Hz is long enough for <c>GameManager.Start</c> to run
        /// <c>GameDatabase.Initialize()</c> (profiled at 3.5 s, the largest single boot item) and short
        /// enough that a broken grant reports itself instead of leaving an empty PipBuck that looks
        /// like a broken inventory page.
        /// </summary>
        private const int SeedRetryLimit = 600;

        private bool _loadoutSeeded;
        private int _seedFrames;

        /// <summary>
        /// Grants the <c>addMin</c> starting kit — <c>Invent.as:1600-1615</c>. Called from
        /// <see cref="Update"/> until it succeeds, and safe to call from a test or from the console.
        ///
        /// <para><b>Why it is deferred and not done in <see cref="Construct"/>.</b> The grant resolves
        /// every id through the content registry, which <c>GameDatabase.Initialize()</c> fills — from
        /// <c>GameManager.Start</c>. Unity does not order that call against this component's own
        /// <c>Awake</c>, and a seed that ran first would resolve nothing and report a data bug that is
        /// really an ordering bug. Retrying costs one registry enumerator per frame for at most a
        /// second.</para>
        ///
        /// <para><b>It goes through <see cref="Submit"/>.</b> Items, armour and weapons are real
        /// mutations, so they take the seam the rest of the port takes; only favourites have no
        /// <see cref="InventoryCommandKind"/> and are set directly, which is noted where they are
        /// granted.</para>
        ///
        /// <para><b>It is a NEW-GAME step, and the loader says so with
        /// <see cref="SkipStartingLoadout"/>.</b> The seed is not once-per-process: a scene reload
        /// (death → "Load last save") builds a fresh component whose latch is false, while the save
        /// restore runs into that same inventory. Without the loader's latch the kit is dealt twice —
        /// see <see cref="SkipStartingLoadout"/> for what that costs.</para>
        /// </summary>
        public void SeedStartingLoadout()
        {
            if (_loadoutSeeded) return;

            if (_inventory == null || _commands == null || _itemResolver == null || !RegistryPopulated())
            {
                if (++_seedFrames > SeedRetryLimit)
                {
                    // Latched, so the error is one line rather than one per frame forever.
                    _loadoutSeeded = true;
                    Debug.LogError("[PlayerInventory] The starting inventory was never granted: the " +
                                   "content registry was still empty at frame " + _seedFrames + ". An " +
                                   "empty PipBuck inventory at boot is normally this, not a broken " +
                                   "inventory page — see StartingLoadout for what should have been " +
                                   "granted (Invent.as:1600-1615).");
                }

                return;
            }

            // Latched before the grants: a retry after a partial failure would double-grant the rows
            // that already landed, and each failure below already says which row and why.
            _loadoutSeeded = true;

            // ── addMin or addBegin ────────────────────────────────────────────────────────────────
            //
            // AS3 `Invent.as:102-110`: a fresh game calls `addMin()` when it carries the `propusk`
            // permit and `addBegin()` otherwise — and `propusk` IS the "Skip training" flag. The
            // direction is counter-intuitive and deliberate: the `begin` land hands out the pistol, the
            // cleaver, the rounds and the screwdriver as world pickups (its `eve='take'` scripts,
            // `GameData.as:27-45`), so the run that PLAYS the tutorial must not also be given them,
            // and the run that SKIPS it is the one that needs the full kit.
            //
            // `addBegin` (`:1618-1622`) is the Stable-boy armour and nothing else — no caps, no
            // weapons, no favourites.
            if (!PFE.Systems.Campaign.RunRules.SkipTraining)
            {
                SeedBeginLoadout();
                return;
            }

            // Caps first, so a page opened on the very next frame already has a balance. AS3
            // `items["money"].kol = 50` is the last line of addMin (Invent.as:1610); the order is
            // immaterial here because nothing reads caps until an interaction, and the value is a
            // constant. This lands on the caps ITEM row — `GameInventory.Money` creates it through the
            // item resolver — which is the one store the Oracle has, and the reason the bag row and the
            // `Caps: N` readout can no longer show different numbers.
            _inventory.Money = StartingLoadout.Money;

            // AS3's order, verbatim (Invent.as:1602-1615): weapons first, then armour, then the item
            // rows, then the two favourites — which are weapons, so they can only be bound after the
            // weapons exist. Keeping the oracle's order rather than a convenient one is what makes the
            // favourites step meaningful.
            foreach (string id in StartingLoadout.WeaponIds) GrantWeapon(id);
            foreach (string id in StartingLoadout.ArmorIds) GrantArmour(id);
            foreach (StartingLoadout.Stack stack in StartingLoadout.Items) GrantItem(stack);
            foreach (StartingLoadout.Favourite favourite in StartingLoadout.Favourites) GrantFavourite(favourite);
            BindThrowSlotFromFavourites();
        }

        /// <summary>
        /// <c>addBegin()</c> — <c>Invent.as:1618-1622</c>: the Stable-boy armour, worn, and nothing
        /// else. The run that plays the tutorial land collects its weapons and supplies there.
        ///
        /// <para><b>The wear is the oracle's own line.</b> <c>cArmorId = "pip"</c> follows
        /// <c>addArmor("pip")</c> in both <c>addMin</c> and <c>addBegin</c>. The port's <c>addMin</c>
        /// path has never set it (a pre-existing gap, left alone here so a normal new game does not
        /// change behaviour it was not asked about), but <c>addBegin</c> grants nothing BUT the armour,
        /// so a bag that lists it and does not wear it would make this rule strictly worse than doing
        /// nothing.</para>
        /// </summary>
        private void SeedBeginLoadout()
        {
            foreach (string id in StartingLoadout.ArmorIds) GrantArmour(id);

            if (StartingLoadout.ArmorIds.Length > 0)
            {
                _inventory.CurrentArmorId = StartingLoadout.ArmorIds[0];
            }

            Debug.Log("[PlayerInventory] addBegin: Stable-boy armour only — the begin land supplies the " +
                      "weapons and the supplies (Invent.as:1618-1622).");
        }

        /// <summary>
        /// Latch the starting loadout as done <b>without granting it</b> — the save loader's half of
        /// <see cref="SeedStartingLoadout"/>'s contract.
        ///
        /// <para><b>The defect this closes, reported from play.</b> Death → "Load last save" reloads
        /// the game scene, so a fresh <see cref="PlayerInventory"/> begins its seed retry loop while
        /// <c>GameManager</c> restores the pending save into that same component. The restore wins the
        /// race — the editor log reads <c>Game loaded successfully</c> a few hundred lines before the
        /// refusal — and the seed then deals <c>addMin</c> a second time on top of a full inventory:
        /// armour <c>pip</c> is refused (<c>Already have armor: pip</c>) and reported as a red error,
        /// the four item rows are added on top of the saved stacks, the four weapons are
        /// <i>replaced</i> by fresh instances (<see cref="GameInventory.AddWeapon"/> overwrites the
        /// dictionary entry, so the saved condition and loaded rounds are lost), and
        /// <c>items["money"].kol = 50</c> overwrites the saved caps. A load is not a new game: the save
        /// is the authority for what the player owns.</para>
        ///
        /// <para><b>Why a latch and not "skip when the bag is non-empty".</b> A bag can legitimately be
        /// empty — a player who sold or dropped everything — and that heuristic would hand them a fresh
        /// suit of armour on every load, which is the same class of silent buff. The loader knows the
        /// answer exactly: it is the one caller that has just restored a save.</para>
        /// </summary>
        public void SkipStartingLoadout()
        {
            _loadoutSeeded = true;
        }

        private void GrantItem(StartingLoadout.Stack stack)
        {
            InventoryCommandResult result = Submit(InventoryCommand.AddItem(stack.ItemId, stack.Quantity));
            if (result.Applied) return;

            Debug.LogError("[PlayerInventory] Starting item '" + stack.ItemId + "' x" + stack.Quantity +
                           " was refused: " + result.Reason + " (Invent.as:1600-1615).");
        }

        private void GrantArmour(string id)
        {
            InventoryCommandResult result = Submit(InventoryCommand.AddArmor(id));
            if (result.Applied) return;

            Debug.LogError("[PlayerInventory] Starting armour '" + id + "' was refused: " +
                           result.Reason + " (Invent.as:1600-1615).");
        }

        /// <summary>
        /// <c>addWeapon(id)</c> — <c>Invent.as:1602-1605</c>. The four ids are <c>r32</c>, <c>rech</c>,
        /// <c>mont</c> and <c>bat</c>, and this used to be a warning loop instead of a grant: the port's
        /// weapons are <c>WeaponDefinition</c> assets with no item row, <c>GameInventory.AddWeapon</c>
        /// resolved through the item table and so could never succeed, and the Weapons sub-page stayed
        /// empty. It now resolves through <c>ContentType.Weapon</c> like the Oracle's <c>d.weapon</c>, so
        /// this is the same three-line grant the other two types use.
        ///
        /// <para><b>An error here means the registry, not this loop.</b> <see cref="SeedStartingLoadout"/>
        /// only runs once <see cref="RegistryPopulated"/> sees a non-empty <c>ContentType.Item</c> table,
        /// and <c>ContentRegistry.Initialize</c> fills every content type in one pass
        /// (<c>GameDatabase.Initialize</c> → eleven <c>Resources.LoadAll</c> calls), so there is no window
        /// in which items exist and weapons do not. A refusal therefore names a genuinely absent weapon
        /// asset, which is what <c>StartingLoadoutTests</c> pins.</para>
        /// </summary>
        private void GrantWeapon(string id)
        {
            InventoryCommandResult result = Submit(InventoryCommand.AddWeapon(id));
            if (result.Applied) return;

            Debug.LogError("[PlayerInventory] Starting weapon '" + id + "' was refused: " +
                           result.Reason + " (Invent.as:1600-1615).");
        }

        /// <summary>
        /// Binds a favourite. There is no <see cref="InventoryCommandKind"/> for this, so it is the
        /// one starting-grant step that does not take the seam — recorded rather than worked around
        /// by stretching an existing kind to mean something new.
        ///
        /// <para><b>Both of addMin's favourites are weapons, and both are still skipped — but for a
        /// narrower reason than before.</b> Weapons now <i>are</i> in the inventory
        /// (<see cref="GrantWeapon"/> runs first, as the Oracle's order has it), so "the inventory cannot
        /// hold a weapon" is no longer true. What is still true is that
        /// <c>GameInventory.SetFavorite</c> resolves through the <i>item</i> dictionary and its storage is
        /// a <c>GameItemInstance[]</c> — an item-typed slot cannot hold a <c>GameWeaponInstance</c>
        /// without the union the Oracle gets for free by keeping one <c>Item</c> class. So the remaining
        /// gap is the favourites array's element type, not the weapon path. Skipping with a stated reason
        /// keeps the console honest; an error would read as "the favourite code is broken". The same code
        /// binds them the moment the slot type is widened.</para>
        /// </summary>
        private void GrantFavourite(StartingLoadout.Favourite favourite)
        {
            if (!_inventory.HasItem(favourite.ItemId))
            {
                Debug.Log("[PlayerInventory] Favourite '" + favourite.ItemId + "' (slot " +
                          favourite.Slot + ") was not bound: it names a weapon, and " +
                          "GameInventory.SetFavorite resolves through the item dictionary " +
                          "(GameInventory.cs:477-483). It binds as soon as the port can hold a " +
                          "weapon (Invent.as:1613-1614).");
                return;
            }

            if (_inventory.SetFavorite(favourite.ItemId, favourite.Slot)) return;

            Debug.LogError("[PlayerInventory] Could not bind favourite '" + favourite.ItemId +
                           "' to slot " + favourite.Slot + " (Invent.as:1613-1614).");
        }

        /// <summary>
        /// Whether the content registry has been filled yet. Probing for <b>any</b> item id rather
        /// than for one of the starting ids keeps "not initialised yet" and "that row is missing"
        /// as different answers — the first retries, the second is a data bug worth an error.
        /// </summary>
        private bool RegistryPopulated()
        {
            if (_registry == null) return false;

            System.Collections.Generic.IEnumerable<string> ids = _registry.GetAllBareIds(ContentType.Item);
            if (ids == null) return false;

            using (System.Collections.Generic.IEnumerator<string> cursor = ids.GetEnumerator())
            {
                return cursor.MoveNext();
            }
        }

        private void Update()
        {
            SeedStartingLoadout();
        }

        // ── Reads for the debug overlay ───────────────────────────────────────

        /// <summary>
        /// Everything held in the item dictionary, for the F2 inventory tab. Read-only: the overlay must
        /// mutate through <see cref="Submit"/>, and handing out the live dictionary is how that gets
        /// bypassed by accident. Null before <see cref="Construct"/>.
        /// </summary>
        public IReadOnlyDictionary<string, GameItemInstance> Items => _inventory?.Items;

        /// <summary>Id → item row, or null when the id is unknown. For the overlay's pickers and labels.</summary>
        public ItemDefinition ResolveItem(string itemId)
            => string.IsNullOrEmpty(itemId) ? null : _itemResolver?.Invoke(itemId);

        /// <summary>
        /// Id → weapon row, or null when the id is unknown or is not a weapon — the counterpart to
        /// <see cref="ResolveItem"/> for the other content type.
        ///
        /// <para><b>Why a caller has to be able to ask this at all.</b> A loot roll carries an id and a
        /// tip, and the container presenters used to ask only <c>ResolveItem</c>, so every weapon roll
        /// came back <c>null</c> and was dropped with a warning. <c>ResolveItem</c> cannot answer for a
        /// weapon id — not "cannot yet", but <i>cannot</i>: <c>ContentType.Weapon</c> and
        /// <c>ContentType.Item</c> are disjoint tables in the Oracle too (<c>d.weapon</c> vs
        /// <c>d.item</c>), so no widening of the item resolver would ever help.</para>
        /// </summary>
        public WeaponDefinition ResolveWeapon(string weaponId)
            => string.IsNullOrEmpty(weaponId) ? null : _weaponResolver?.Invoke(weaponId);

        /// <summary>
        /// Every item id the content registry knows, ordinal-sorted so the debug list has a stable order
        /// between repaints. Empty (never null) before <see cref="Construct"/>.
        ///
        /// <para><b>This is the enumeration <c>ResolveItem</c> could not provide.</b> A resolver answers
        /// "what is id X?"; a picker needs "what ids exist?" — the two are different queries and the
        /// overlay needed the second one to stop making the user type ids from memory. It is read-only
        /// and cached: the overlay must still mutate through <see cref="Submit"/>.</para>
        ///
        /// <para>Weapons are <b>not</b> here, and that is a content-type fact rather than a gap: this
        /// enumerates <c>ContentType.Item</c>, and a weapon id lives in <c>ContentType.Weapon</c>. It is
        /// still spawnable — <see cref="ResolveWeapon"/> answers for it and <c>WorldItemPickup.Spawn</c>
        /// takes a weapon row — it simply is not offered by a picker built from this list. Armour rows
        /// <i>are</i> item rows (they carry <c>ItemType.Equipment</c>), so they appear — on the Misc page,
        /// which is where the page partition puts <c>Equipment</c>.</para>
        /// </summary>
        public IReadOnlyList<string> AvailableItemIds
        {
            get
            {
                if (_registry == null) return System.Array.Empty<string>();

                if (_availableItemIds == null)
                {
                    // new List<T>(IEnumerable<T>) rather than .ToList(), so this file needs no LINQ.
                    _availableItemIds = new List<string>(_registry.GetAllBareIds(ContentType.Item));
                    _availableItemIds.Sort(StringComparer.Ordinal);
                }

                return _availableItemIds;
            }
        }

        /// <summary>
        /// Drop the <see cref="AvailableItemIds"/> cache. For the debug picker's refresh button: the
        /// registry is filled once at boot, so a list that looks short usually means
        /// <c>GameDatabase.Initialize()</c> has not run yet rather than a stale cache — but a mod can
        /// legitimately register more content later.
        /// </summary>
        public void InvalidateAvailableItems() => _availableItemIds = null;

        // ── Dropping ─────────────────────────────────────────────────────────

        /// <summary>
        /// Drop <paramref name="quantity"/> of <paramref name="itemId"/> into the world at
        /// <paramref name="position"/>, so the player — or, later, a co-op peer — can pick it up again.
        /// AS3 <c>Invent.drop()</c>.
        ///
        /// <para><b>Two halves, in the order that cannot lose an item.</b> AS3 spawns the <c>Loot</c> and
        /// then calls <c>minusItem</c> (<c>:1544-1548</c>). The port has to route the removal through the
        /// command seam so the netcode can own it, which opens a window between the two halves — so the
        /// order here is <b>spawn → submit → despawn on rejection</b>. That makes the failure mode "the
        /// item never left the bag", never "the item is gone from both the bag and the world".</para>
        ///
        /// <para><b>AS3's guards.</b> <c>drop()</c> refuses at base and as Alicorn (<c>:1537-1540</c>).
        /// Neither is modelled here: the port has no "at base" location flag on this path, and Alicorn is
        /// a spell/race state with no player-side accessor. Both are noted rather than silently skipped —
        /// a drop that works where AS3 refuses is a divergence someone will eventually report as a bug in
        /// the opposite direction.</para>
        /// </summary>
        /// <param name="itemId">Item id to drop.</param>
        /// <param name="quantity">How many; clamped to what is held, as AS3 does.</param>
        /// <param name="position">Where it lands. AS3 uses <c>owner.X, owner.Y - owner.scY / 2</c>.</param>
        /// <param name="error">Stated reason on failure; null on success.</param>
        /// <summary>
        /// Client-side multiplayer hook: when set, dropping an item removes it from the client's local
        /// inventory and sends a reliable <c>DropItemRequest</c> to the host so the floor drop spawns
        /// authoritatively and replicates to all peers.
        /// Signature: <c>(itemId, isWeapon, quantity, variant, condition, worldPosition) =&gt; sent</c>.
        /// </summary>
        public static Func<string, bool, int, int, float, Vector3, bool> ReplicatedDropHandler { get; set; }

        public bool DropItem(string itemId, int quantity, Vector3 position, out string error)
        {
            error = null;

            if (string.IsNullOrEmpty(itemId)) { error = "no item id"; return false; }
            if (quantity <= 0) { error = $"quantity must be positive (was {quantity})"; return false; }
            if (_inventory == null) { error = "the inventory does not exist yet"; return false; }

            GameItemInstance held = _inventory.GetItem(itemId);
            int heldCount = held?.Quantity ?? 0;
            if (heldCount <= 0) { error = $"nothing to drop: no '{itemId}' held"; return false; }

            // AS3 clamps rather than refusing: `if (param2 > this.items[param1].kol) param2 = kol`.
            int amount = Math.Min(quantity, heldCount);

            // A pickup with no definition has no icon, no name and no sound. Refuse rather than spawn a
            // blank square the player cannot identify.
            ItemDefinition definition = _itemResolver?.Invoke(itemId);
            if (definition == null)
            {
                error = $"no item row for '{itemId}', so the drop would have no icon or name";
                return false;
            }

            // Multiplayer client path: forward the drop to the host so the floor item is created
            // authoritatively and replicated back, rather than spawning an orphaned local pickup.
            Func<string, bool, int, int, float, Vector3, bool> replicatedDrop = ReplicatedDropHandler;
            if (replicatedDrop != null)
            {
                InventoryCommandResult netResult = Submit(InventoryCommand.DropItem(itemId, amount));
                if (!netResult.Applied)
                {
                    error = netResult.Reason;
                    return false;
                }
                if (!replicatedDrop(itemId, false, amount, 0, 1f, position))
                {
                    // Restore to local inventory if the network send failed.
                    Submit(InventoryCommand.AddItem(itemId, amount));
                    error = "failed to send drop request to host";
                    return false;
                }
                return true;
            }

            // autoCollect: false is the oracle's own value, not a default chosen here. AS3's
            // `Invent.drop()` passes `nauto = false` (Invent.as:1550), so a dropped item must be picked up
            // deliberately — dropping something and having the walk-over magnet drag it straight back
            // would be absurd. The parameter is written out so the mapping is visible rather than implied
            // by an omitted argument.
            //
            // `jump: true` is the oracle's other argument on that same line: `new Loot(..., true, false,
            // false)` is (jump, krit, auto). A dropped item is *thrown* — it arcs up and sideways and
            // then falls to the floor, playing its `sndFall` when it lands. Spawning it at rest is why a
            // player's drop used to appear already lying down.
            WorldItemPickup pickup = WorldItemPickup.Spawn(
                definition, amount, position, autoCollect: false, jump: true,
                room: WorldItemPickup.RoomProvider?.Invoke(),
                fallSoundId: FallSoundForItem(definition),
                soundService: _soundService);
            if (pickup == null) { error = "the world refused the pickup"; return false; }

            InventoryCommandResult result = Submit(InventoryCommand.DropItem(itemId, amount));
            if (!result.Applied)
            {
                // The seam is the authority on what left the bag. If it said no, the world must not be
                // left holding a copy — that would be a duplication bug wearing a rejection's clothes.
                pickup.Despawn();
                error = result.Reason;
                return false;
            }

            return true;
        }

        /// <summary>
        /// The landing sample for a dropped item — AS3 <c>Loot.sndFall</c> over the item's own row
        /// (<see cref="LootFallRules.ResolveFallSoundId"/>).
        ///
        /// <para><b>Not the pickup sound.</b> Those are two different samples on two different events:
        /// <c>sndFall</c> fires when the item hits the floor and is what "dropping on the floor has a
        /// sound" means; <c>ItemDefinition.pickupSound</c> fires when it is taken. This method answers the
        /// first.</para>
        /// </summary>
        private static string FallSoundForItem(ItemDefinition definition)
        {
            if (definition == null) return LootFallRules.DefaultFallSound;

            return LootFallRules.ResolveFallSoundId(
                LootRuntime.Catalog, isWeapon: false, definition.legacyTip, definition.itemId);
        }

        // ── Item use (AS3 Invent.useItem) ─────────────────────────────────────

        /// <summary>
        /// AS3 <c>World.w.t_battle &gt; 0</c> — the post-combat lockout that forbids reading, eating and
        /// drinking. <b>Not ported</b>: nothing in the port counts battle frames yet, so this reads
        /// false and every combat-guarded branch behaves as if the fight is over. Left as a seam rather
        /// than hard-coded so landing the counter is one assignment, not an edit here.
        /// </summary>
        public Func<bool> InBattleProvider { get; set; }

        /// <summary>
        /// AS3 <c>World.w.loc.base</c> — the two hard-inventory gates read it
        /// (<c>Invent.as:643, :656</c>). Defaults to <c>false</c>, which is the stricter answer: outside
        /// a base is where the Oracle refuses.
        /// </summary>
        public Func<bool> AtBaseProvider { get; set; }

        /// <summary>
        /// AS3 <c>World.w.alicorn</c> — the end-game state in which food, spells, pets and stealth are
        /// all refused.
        ///
        /// <para><b>Wired</b>: <c>PlayerController.WireInventoryIfReady</c> sets this to
        /// <c>() => _isAlicornForm</c>, so every refusal below becomes reachable the moment the
        /// <c>alicorn</c> script command runs. A provider rather than a bool because the armour is put
        /// on and taken off mid-run. <c>null</c> means "not an alicorn", the honest answer for a bare
        /// fixture.</para>
        /// </summary>
        public Func<bool> AlicornProvider { get; set; }

        /// <summary>
        /// <c>Invent.useItem(id)</c> (<c>Invent.as:546-731</c>) — use one unit of an item from the bag.
        ///
        /// <para><b>This is the missing half of "F2 gives, the PipBuck uses".</b> The inventory page
        /// had no command to call, so every click on a potion, a spell, a book or a skill orb logged
        /// <c>"the port has no inventory command for it"</c> and did nothing. The branch ladder itself
        /// lives in <see cref="ItemUseRules"/> (pure, offline-testable); this method only carries out
        /// the answer, because carrying out means touching the unit, the spell book and the effects.</para>
        ///
        /// <para><b>Reads the raw <c>&lt;item&gt;</c> row, not the imported asset.</b> Exactly as the
        /// inventory page's info pane does: <see cref="ItemDefinition"/> carries none of
        /// <c>@hhp</c>/<c>@hmana</c>/<c>@effect</c>/<c>@ad</c>/<c>@perk</c>, which are the whole payload
        /// of a potion. The row is read from <c>Resources/Loot/AllData</c> and cached.</para>
        ///
        /// <para><b>What is deliberately not carried out, and why.</b> The pet summons (<c>@pet</c>),
        /// weapon painting (<c>@paint</c>), the readable-document dialog (<c>@text</c>) and the three
        /// crafting benches have no ported subsystem behind them. Each one is <i>named</i> at the line
        /// where it would run and returns false rather than pretending: a potion that silently healed
        /// nothing is indistinguishable from a broken potion. Radiation (<c>@hrad</c>) used to be on
        /// that list and is no longer — it lands on <see cref="Radiation"/>. The poison/cut tracks
        /// (<c>@hpoison</c>/<c>@hcut</c>) have left it too: they land on
        /// <see cref="WoundProvider"/>'s unit.</para>
        /// </summary>
        /// <param name="itemId">The item id, variant suffix already stripped.</param>
        /// <returns>True when the Oracle's branch ran (whether or not the item was consumed).</returns>
        public bool UseItem(string itemId, int organIndex = 0)
        {
            if (string.IsNullOrEmpty(itemId)) return false;
            if (_inventory == null)
            {
                Debug.LogWarning("[PlayerInventory] UseItem: the inventory does not exist yet.");
                return false;
            }

            // Invent.as:576-583 — the stack check comes BEFORE the row lookup, and a stack at zero is a
            // silent false: the row still exists in `items` after being used up.
            GameItemInstance held = _inventory.GetItem(itemId);
            if (held == null || held.Quantity <= 0) return false;

            ItemDefinition definition = _itemResolver?.Invoke(itemId);
            string attrs = ItemRowAttributes(itemId);

            // The tip the ladder branches on is the row's own `@tip` (Invent.as:583 reads `xml.@tip`).
            // The asset's `legacyTip` is the same string when the importer read it; the raw row wins,
            // because that is what the Oracle reads and an older asset may predate the field.
            string tip = Attr(attrs, "tip");
            if (string.IsNullOrEmpty(tip) && definition != null) tip = definition.legacyTip;

            bool hasPaint = AttrPresent(attrs, "paint");
            bool hasText = AttrPresent(attrs, "text");
            bool hasPet = AttrPresent(attrs, "pet");
            bool hasDifficulty = AttrPresent(attrs, "chdif");

            bool inBattle = InBattleProvider != null && InBattleProvider();
            bool atBase = AtBaseProvider != null && AtBaseProvider();
            bool hardInventory = _inventory.HardInventory;
            bool alicorn = AlicornProvider != null && AlicornProvider();

            ItemUseDecision decision = ItemUseRules.Decide(itemId, tip, hasPaint, hasText, hasPet,
                hasDifficulty, inBattle, atBase, hardInventory, alicorn);

            if (decision.IsRefused)
            {
                // The Oracle prints the key through `gui.infoText`; the port has no info strip on the
                // inventory page, so the refusal is logged with the key intact — the same treatment
                // `PipPageInvView.OnRowClicked` already gives `noAct`.
                Debug.Log(decision.RefusalKey != null
                    ? $"[PlayerInventory] '{itemId}' refused ({decision.RefusalKey})."
                    : $"[PlayerInventory] '{itemId}' has no use in this build (AS3 useItem falls through).");
                return false;
            }

            var stats = GetComponentInParent<PFE.Systems.RPG.CharacterStats>();
            bool ran;

            switch (decision.Outcome)
            {
                case ItemUseOutcome.Spell:
                    // Invent.as:634-638 — `gg.changeSpell(id)`, a SELECTION. The cast happens later, on
                    // the Def key (UnitPlayer.as:2226-2284), which PlayerSpellCaster already drives.
                    ran = SelectSpellItem(itemId);
                    break;

                case ItemUseOutcome.Potion:
                    ran = UsePotion(itemId, attrs, tip, stats, organIndex);
                    break;

                case ItemUseOutcome.Book:
                    ran = ReadSkillBook(itemId, attrs, stats);
                    break;

                case ItemUseOutcome.SkillPoint:
                    // Invent.as:654-661 — `pers.addSkillPoint(1,true)`. The port's `GrantSkillPoints`
                    // is the same write; the second argument is the Oracle's "announce" flag.
                    if (stats == null)
                    {
                        Debug.LogWarning("[PlayerInventory] No CharacterStats, so the skill point from " +
                                         $"'{itemId}' cannot be granted.");
                        ran = false;
                        break;
                    }
                    stats.GrantSkillPoints(1);
                    ran = true;
                    break;

                case ItemUseOutcome.RepairWeapon:
                    ran = RepairHeldWeapon(itemId);
                    break;

                case ItemUseOutcome.Stealth:
                    ran = ApplyItemEffect("stealth");
                    break;

                case ItemUseOutcome.Difficulty:
                    Debug.Log($"[PlayerInventory] '{itemId}' changes the difficulty to '{Attr(attrs, "chdif")}'. " +
                              "AS3 `game.changeDif` is not ported, so the tier is unchanged; the item is " +
                              "NOT consumed, because a refused change must not cost the player a token.");
                    return false;

                case ItemUseOutcome.Workshop:
                    // Invent.as:561-571 — `pip.workTip = id; pip.onoff(7)`. The three portable benches
                    // are named by id there, and `mworklab`/`mworkexpl` are rewritten to `lab`/`expl` by
                    // the page itself (PipPageWork.as:40-47), so the raw id is what goes in.
                    //
                    // The battle refusal is the oracle's own (`if(World.w.t_battle > 0)`, :563-567) and
                    // comes BEFORE the page opens. `false` is returned so the item is not consumed —
                    // the oracle's `return false` for all three (:570), which is also why a bench is
                    // never used up.
                    if (inBattle)
                    {
                        Debug.Log($"[PlayerInventory] '{itemId}' refused: AS3 refuses a portable bench in " +
                                  "battle (`noUseCombat`, Invent.as:563-567). The item is not consumed.");
                        return false;
                    }

                    Debug.Log($"[PlayerInventory] '{itemId}' opens the workbench (pip.onoff(7)).");
                    PFE.Core.PipPageRouter.Open(7, 0, itemId);
                    return false;

                case ItemUseOutcome.Reading:
                    // Invent.as:590-604 — the `@text` branch, in the oracle's order:
                    //
                    //    if(World.w.t_battle > 0) { infoText("noUseCombat"); return false; }   // the ladder
                    //    World.w.pip.onoff(-1);
                    //    World.w.gui.dialog(_loc2_.@text);
                    //    if(_loc2_.@perk.length()) this.gg.pers.addPerk(_loc2_.@perk);
                    //    return true;
                    //
                    // The `noUseCombat` refusal is already the ladder's (`ItemUseRules` returns Refused
                    // with that key), so it is not repeated here.
                    //
                    // ── The perk grant, which this branch used to drop ────────────────────────────
                    //
                    // `diary` is the only row in AllData with both `text` and `perk`
                    // (`<item id='diary' tip='note' us='1' text='diaryText' perk='dam_zombie'/>`,
                    // AllData.as:4269), so `dam_zombie` was the one perk in the game with no reachable
                    // grant path: the book branch reads `@perk` but a note is not a book, and this
                    // branch returned before looking. The perk was defined, registered, selectable by
                    // id and completely unobtainable in play.
                    //
                    // ── Why it returns true, not false ───────────────────────────────────────────
                    //
                    // The oracle's `return true` is a successful use that skips `minusItem` at :721 —
                    // the note stays in the bag. The port returned false ("could not use"), which
                    // read as a failure in the HUD and suppressed the log line's own premise. The
                    // item is still not consumed: `ItemUseRules.ConsumesItem(Reading)` is false.
                    string readablePerk = Attr(attrs, "perk");
                    if (!string.IsNullOrEmpty(readablePerk))
                    {
                        if (stats != null)
                        {
                            stats.AddPerk(readablePerk);
                            Debug.Log($"[PlayerInventory] '{itemId}' granted the '{readablePerk}' perk " +
                                      "(AS3 `pers.addPerk` in the `@text` branch).");
                        }
                        else
                        {
                            Debug.LogWarning($"[PlayerInventory] '{itemId}' should grant the " +
                                             $"'{readablePerk}' perk, but this inventory has no " +
                                             "CharacterStats bound — the grant was lost.");
                        }
                    }
                    else
                    {
                        Debug.Log($"[PlayerInventory] '{itemId}' carries a readable document (AS3 " +
                                  "`gui.dialog(@text)`), which the port has no dialog host for. The " +
                                  "item is not consumed — the Oracle returns before `minusItem`.");
                    }

                    return true;

                case ItemUseOutcome.Pet:
                    // Invent.as:695-707 — `gg.callPet(xml.@pet)`, and `alicorn` was already refused by
                    // the ladder above (`:695-700`), matching `callPet`'s own `World.w.alicorn` gate.
                    // The item is NOT consumed: `ItemUseRules.ConsumesItem` answers false for Pet,
                    // which is the oracle's own `return false` — the whistle and the owl are reusable.
                    ran = SummonPet(Attr(attrs, "pet"));
                    break;

                case ItemUseOutcome.Paint:
                    Debug.Log($"[PlayerInventory] '{itemId}' paints the held weapon '{Attr(attrs, "paint")}'. " +
                              "Weapon paint is not ported; the item is not consumed.");
                    return false;

                default:
                    return false;
            }

            if (!ran) return false;

            // Invent.as:721 — `minusItem`. Five branches return before this line; see
            // ItemUseRules.ConsumesItem, which is the single place that list is written down.
            if (ItemUseRules.ConsumesItem(decision.Outcome))
            {
                InventoryCommandResult removed = Submit(InventoryCommand.RemoveItem(itemId, 1));
                if (!removed.Applied)
                {
                    Debug.LogWarning($"[PlayerInventory] '{itemId}' was used but could not be consumed: " +
                                     removed.Reason);
                }
            }

            // Invent.as:722-726 — the hotkey strip and the mass total are both stale after a use.
            _inventory.CalculateMass();
            return true;
        }

        // ── The auto-selectors ───────────────────────────────────────────────
        //
        // AS3 has three entry points that CHOOSE a medicine instead of naming one:
        // `usePotion()` with no id (`Invent.as:231-260`), `usePotion("mana")` (`:268-296`) and
        // `getMed(1|2|3)` (`:152-196`). All three are called from the character sheet's Health rows
        // (`PipPageStat.as:900-951`), which is why the port's rows used to answer "no command".
        //
        // The choice itself is `PFE.Sim.RPG.PotionChoiceRules` — Unity-free, so the tie-break and the
        // organ selector's `+25` bias have an offline fixture. These three methods only gather the
        // inputs and hand the answer to `UseItem`, so a potion chosen here is consumed, guarded and
        // reported by exactly the same code as one clicked in the bag.

        /// <summary>
        /// <c>Invent.usePotion()</c> with no id — pick the health potion closest to what the player is
        /// missing and drink it.
        ///
        /// <para><b>The refusal comes first and counts the bank.</b> <c>need2 = maxhp - hp - rad -
        /// healhp</c> (<c>:219-220</c>); below 1 the oracle prints <c>noHeal</c> — plus <c>useAntirad</c>
        /// when radiation is what is holding the bar down — and consumes nothing. A bank that is already
        /// draining counts as health the player is about to get, so the auto-selector does not stack a
        /// second potion on top of it.</para>
        /// </summary>
        public bool UseBestHealthPotion()
        {
            PFE.Systems.RPG.CharacterStats stats = GetComponentInParent<PFE.Systems.RPG.CharacterStats>();
            if (stats == null)
            {
                Debug.LogWarning("[PlayerInventory] No CharacterStats, so no potion can be chosen.");
                return false;
            }

            float maxHp = stats.BoundUnitStats != null ? stats.BoundUnitStats.MaxHp.Value : stats.MaxHp;
            float hp = stats.BoundUnitStats != null ? stats.BoundUnitStats.CurrentHp.Value : 0f;
            float rad = Radiation != null ? Radiation.Rad : 0f;

            float need = PFE.Sim.RPG.PotionChoiceRules.HealthNeed(maxHp, hp, rad, stats.healHp);

            if (!PFE.Sim.RPG.PotionChoiceRules.CanAutoHeal(need))
            {
                // Invent.as:223-229 — `infoText("noHeal")`, then `infoText("useAntirad")` when the bar is
                // being held down by exposure rather than by wounds.
                Debug.Log($"[PlayerInventory] No potion chosen (noHeal): {need:0.##} hp missing, and the " +
                          "potion bank is already covering it.");
                if (rad > 1f)
                {
                    Debug.Log("[PlayerInventory] noHeal also suggests a rad remover (useAntirad): " +
                              $"{rad:0.#} of the missing health is radiation.");
                }

                return false;
            }

            string itemId = PFE.Sim.RPG.PotionChoiceRules.Nearest(
                BuildPotionCandidates(), PFE.Sim.RPG.PotionNeed.Health, need,
                stats.healMult, (int)stats.medic);

            if (string.IsNullOrEmpty(itemId))
            {
                Debug.Log("[PlayerInventory] No suitable potion (noSuitablePot): nothing carried is close " +
                          $"to the {need:0.##} hp missing.");
                return false;
            }

            return UseItem(itemId);
        }

        /// <summary>
        /// <c>Invent.usePotion("mana")</c> — pick the mana cell closest to the mana organ's deficit.
        ///
        /// <para><b>The value is bare <c>@hmana</c>.</b> Unlike the health selector, the oracle does not
        /// scale by <c>healMult</c> <i>or</i> by <c>healManaMult</c> here (<c>:286</c>), so the pick is
        /// made in the item's own units. A full organ refuses before choosing (<c>:271-273</c>).</para>
        /// </summary>
        public bool UseBestManaPotion()
        {
            PFE.Systems.RPG.CharacterStats stats = GetComponentInParent<PFE.Systems.RPG.CharacterStats>();
            if (stats == null)
            {
                Debug.LogWarning("[PlayerInventory] No CharacterStats, so no mana cell can be chosen.");
                return false;
            }

            float need = stats.MaxMana - stats.manaHp;
            if (need < 1f)
            {
                // Invent.as:271-273 — `if(need1 < 1) return false;`, silently: no info key in the oracle.
                Debug.Log("[PlayerInventory] No mana cell chosen: the mana organ is already full.");
                return false;
            }

            string itemId = PFE.Sim.RPG.PotionChoiceRules.Nearest(
                BuildPotionCandidates(), PFE.Sim.RPG.PotionNeed.Mana, need,
                stats.healMult, (int)stats.medic);

            if (string.IsNullOrEmpty(itemId))
            {
                Debug.Log("[PlayerInventory] No suitable mana cell (noSuitablePot).");
                return false;
            }

            return UseItem(itemId);
        }

        /// <summary>
        /// <c>Invent.getMed(1|2|3)</c> — the medicine for a named organ, then drink it against that
        /// organ. <paramref name="organ"/> is AS3's own numbering: 1 head, 2 torso, 3 legs.
        ///
        /// <para><b>The <c>+25</c> bias is the point.</b> <c>getMed</c> prefers a kit that heals
        /// <i>slightly less</i> than the deficit (<c>|horgan - need + 25|</c>, <c>:179</c>), so a nearly
        /// whole organ does not burn the 1000-point surgeon kit. It also gates on <c>@minmed</c> against
        /// the player's Medic level, which is why a low-Medic character is offered a field bandage
        /// rather than nothing.</para>
        ///
        /// <para><b>The organ index is carried into the use.</b> <c>usePotion(id, 1|2|3)</c> is what
        /// makes the stim heal the organ the row was about; without it
        /// <c>pers.heal(pot.@horgan, norgan)</c> would fall back to "most wounded", which is a
        /// different organ whenever the player is hurt somewhere worse.</para>
        /// </summary>
        public bool UseBestMedicine(int organ)
        {
            if (organ < 1 || organ > 3)
            {
                Debug.LogWarning($"[PlayerInventory] getMed takes 1|2|3, not {organ}.");
                return false;
            }

            PFE.Systems.RPG.CharacterStats stats = GetComponentInParent<PFE.Systems.RPG.CharacterStats>();
            if (stats == null)
            {
                Debug.LogWarning("[PlayerInventory] No CharacterStats, so no medicine can be chosen.");
                return false;
            }

            float wound = organ == 1 ? stats.headHp : organ == 2 ? stats.torsHp : stats.legsHp;
            float need = stats.InMaxHP - wound;

            string itemId = PFE.Sim.RPG.PotionChoiceRules.Nearest(
                BuildPotionCandidates(), PFE.Sim.RPG.PotionNeed.Organ, need,
                stats.healMult, (int)stats.medic);

            if (string.IsNullOrEmpty(itemId))
            {
                Debug.Log($"[PlayerInventory] No suitable medicine (noSuitablePot) for organ {organ}.");
                return false;
            }

            return UseItem(itemId, organ);
        }

        /// <summary>
        /// Every <c>&lt;item&gt;</c> row as a <see cref="PFE.Sim.RPG.PotionCandidate"/>, in document
        /// order — the order the selectors tie-break on.
        ///
        /// <para>Only <c>@heal</c>-bearing rows are kept, and only the three healing families are
        /// carried: a rad remover or an antidote is never auto-chosen for health, which is the oracle's
        /// own <c>@heal == "hp"</c> test.</para>
        /// </summary>
        private List<PFE.Sim.RPG.PotionCandidate> BuildPotionCandidates()
        {
            var candidates = new List<PFE.Sim.RPG.PotionCandidate>();

            foreach (PFE.Systems.Items.ItemXmlRow row in AllItemRows)
            {
                string heal = Attr(row.Attrs, "heal");
                if (heal != "hp" && heal != "mana" && heal != "organ") continue;

                GameItemInstance held = _inventory != null ? _inventory.GetItem(row.Id) : null;

                candidates.Add(new PFE.Sim.RPG.PotionCandidate(
                    row.Id,
                    heal,
                    AttrF(row.Attrs, "hhp"),
                    AttrF(row.Attrs, "hhplong"),
                    AttrF(row.Attrs, "hmana"),
                    AttrF(row.Attrs, "horgan"),
                    (int)AttrF(row.Attrs, "minmed"),
                    held != null ? held.Quantity : 0));
            }

            return candidates;
        }

        /// <summary>
        /// The player's radiation state, bound by <c>PlayerController</c> once its ticker exists.
        ///
        /// <para><b>Nullable on purpose.</b> The inventory is constructed in its own <c>Awake</c> and
        /// can be exercised without a player (tests, the editor's item browser); a null state means
        /// "no radiation model here", which the two call sites report rather than throw.</para>
        /// </summary>
        public PFE.Entities.Player.PlayerRadiationState Radiation { get; set; }

        /// <summary>
        /// The player's unit — the owner of <c>gg.cut</c> and <c>gg.poison</c>, and therefore the only
        /// thing that can carry out an antidote's or a bandage's <c>heal(n, 3|4)</c>
        /// (<c>Invent.as:423-429</c>).
        ///
        /// <para><b>Why a provider and not a state object.</b> The two counters are mutated in place by
        /// a hit and by a cure, and the cure has to go through the same clamps the tick uses. Handing
        /// the inventory a copy of the numbers would make every bandage a no-op. Null is legal and
        /// named at each call site: an inventory used outside the player (a fixture, a vendor) simply
        /// has nothing to heal.</para>
        /// </summary>
        public Func<PFE.Entities.Units.UnitController> WoundProvider { get; set; }

        /// <summary>
        /// <c>usePotion</c>'s healing block (<c>Invent.as:390-500</c>) plus its guards
        /// (<c>:300-350</c>).
        ///
        /// <para><b>The two multipliers are different fields, and that is the Oracle's.</b>
        /// <c>healMult</c> (default <b>0.4</b>) scales <c>@hhp</c>/<c>@hhplong</c>/<c>@hrad</c>;
        /// <c>healManaMult</c> (default 1) scales <c>@hmana</c> only. Using one for both would make every
        /// stim heal 2.5× its listed amount or a mana cell heal a fifth of it.</para>
        /// </summary>
        private bool UsePotion(string itemId, string attrs, string tip, PFE.Systems.RPG.CharacterStats stats, int organIndex = 0)
        {
            if (stats == null)
            {
                Debug.LogWarning($"[PlayerInventory] No CharacterStats, so '{itemId}' cannot heal anything.");
                return false;
            }

            // Invent.as:300-303 — `if(ci == "potion_swim") this.gg.h2o = 1000;`.
            //
            // Deliberately FIRST, ahead of every refusal below. The oracle refills the lung at :300,
            // before the `pot.length()` lookup (:304), the alicorn refusal (:309), the
            // "nothing to heal" guards (:317+) and the `minmed` check (:337) — so a dose that is then
            // refused still leaves the meter full. Moving this below the guards would be tidier and
            // would diverge: the player would surface on a lung that is still empty and drown before
            // reaching the surface.
            if (itemId == "potion_swim")
            {
                stats.h2o = PFE.Sim.RPG.BreathRules.MaxBreath;
            }

            // Invent.as:337-345 — `minmed`: a stim above the player's Medic skill is refused outright.
            int minMedic = (int)AttrF(attrs, "minmed", 0f);
            if (minMedic > 0 && stats.GetSkillLevel("medic") < minMedic)
            {
                Debug.Log($"[PlayerInventory] '{itemId}' needs Medic {minMedic}, the player has " +
                          $"{stats.GetSkillLevel("medic")} (AS3 `needSkill`).");
                return false;
            }

            // Invent.as:342-350 — `if (pot.@heal == "pet") pet = gg.pets[pot.@pet]; if (pet == null ||
            // pet.maxhp - pet.hp < 1) { infoText("noMedic"); return; }`. A radcookie at full pet HP (or
            // with no such pet) is refused and NOT consumed.
            string heal = Attr(attrs, "heal");
            PFE.Entities.Pets.PetCompanion companion = GetComponentInParent<PFE.Entities.Pets.PetCompanion>();
            PFE.Systems.Pets.PetKind petHealKind = PFE.Systems.Pets.PetKind.Phoenix;
            if (heal == "pet")
            {
                string petId = Attr(attrs, "pet");
                if (companion == null
                    || !PFE.Systems.Pets.PetIds.TryParse(petId, out petHealKind)
                    || !companion.TryGetPetInfo(petHealKind, out float petHp, out float petMaxHp, out _, out _, out _)
                    || petMaxHp - petHp < 1f)
                {
                    Debug.Log($"[PlayerInventory] '{itemId}' refused (noMedic): the pet is missing or already full.");
                    return false;
                }
            }

            // Invent.as:310-336 — the "nothing to heal" refusals. Each is a real guard, not politeness:
            // a stim used at full health is NOT consumed in the Oracle.
            if (heal == "organ" && stats.headHp >= stats.InMaxHP && stats.torsHp >= stats.InMaxHP &&
                stats.legsHp >= stats.InMaxHP)
            {
                Debug.Log($"[PlayerInventory] '{itemId}' refused (noHeal): every organ is already whole.");
                return false;
            }
            if (heal == "blood" && stats.InMaxHP - stats.bloodHp < 1f)
            {
                Debug.Log($"[PlayerInventory] '{itemId}' refused: blood is already full.");
                return false;
            }
            if (heal == "mana" && stats.MaxMana - stats.manaHp < 1f)
            {
                Debug.Log($"[PlayerInventory] '{itemId}' refused: the mana organ is already full.");
                return false;
            }
            // :317-320 — `if(pot.@heal == "rad" && gg.rad < 1) infoText("noMedic")`. A RadAway at zero
            // exposure is NOT consumed in the oracle. With no radiation state bound there is nothing to
            // test, so the guard is skipped rather than refusing a dose the port cannot measure.
            if (heal == "rad" && Radiation != null && Radiation.Rad < 1f)
            {
                Debug.Log($"[PlayerInventory] '{itemId}' refused (noMedic): the player has no radiation.");
                return false;
            }
            // :322-326 — `if(pot.@heal == "poison" && gg.poison < 0.1) infoText("noMedic")`. An antidote
            // taken with no venom in the blood is NOT consumed in the oracle. Skipped when no wound
            // counter is bound, rather than refusing a dose the port cannot measure.
            if (heal == "poison")
            {
                PFE.Entities.Units.UnitController wounds = WoundProvider?.Invoke();
                if (wounds != null && wounds.Status.Poison < 0.1f)
                {
                    Debug.Log($"[PlayerInventory] '{itemId}' refused (noMedic): the player has no poison.");
                    return false;
                }
            }

            float healMult = stats.healMult;              // Pers.as:321, default 0.4
            float healManaMult = stats.healManaMult;      // Pers.as:321, default 1

            // :390-405 — `gg.heal(hhp, 0, false)` then `gg.heal(hhplong, 1, false)`. These are NOT the
            // same heal, and summing them was a real defect: `heal(x, 0)` is instant, but
            // `heal(x, 1)` is `this.healhp += x` (`UnitPlayer.as:3169`) — a bank the player drains at
            // `healMult / 5 * metaMult` per frame (`:953-962`), i.e. 2.4 hp/s for a starting character.
            // A `pot1` is 16 hp now and 24 over the next ten seconds, not 40 at once; `pot3` banks 160,
            // which takes 67 seconds.
            //
            // The difference is not cosmetic. `Heal()` clamps to `maxhp - rad`, so a dose drunk near
            // full health used to destroy the whole timed half. Banked, it survives the clamp and pays
            // out as the player takes damage — which is the entire point of the oracle's split.
            float hhp = AttrF(attrs, "hhp") * healMult;
            float hhplong = AttrF(attrs, "hhplong") * healMult;
            if (hhp != 0f) stats.BoundUnitStats?.Heal(hhp);
            if (hhplong != 0f) stats.healHp += hhplong;

            // :406-419 — organ tracks. `pers.heal(amount, tip)` is HealOrgan; the tip numbers are AS3's
            // (0 = most wounded, 1 head, 2 torso, 3 legs, 4 all physical, 5 blood, 6 mana).
            //
            // **The singular and plural attributes take DIFFERENT tips, and that is the oracle's.**
            // `pers.heal(pot.@horgan, norgan)` (`:433`) uses the caller's organ index — 0 for a plain
            // inventory use, 1/2/3 from the character sheet's organ rows — while
            // `pers.heal(pot.@horgans, 4)` (`:437`) is hard-coded to all three. The port used to pass 4
            // for both, which turned every `firstaid`/`doctor`/`surgeon` (singular `horgan`) into a
            // full-body kit and made `getMed`'s whole selection pointless.
            float horgan = AttrF(attrs, "horgan");
            if (horgan > 0f) stats.HealOrgan(horgan, organIndex);

            float horgans = AttrF(attrs, "horgans");
            if (horgans > 0f) stats.HealOrgan(horgans, 4);

            float hblood = AttrF(attrs, "hblood");
            if (hblood > 0f) stats.HealOrgan(hblood, 5);

            float hmana = AttrF(attrs, "hmana");
            if (hmana > 0f) stats.HealOrgan(hmana * healManaMult, 6);

            // :423-429 — `gg.heal(pot.@hpoison, 4, false)` then `gg.heal(pot.@hcut, 3, false)`. Two
            // details are the oracle's: the order is poison-then-cut, and neither amount is scaled by
            // `healMult` (unlike `@hhp`/`@hrad`).
            //
            // **The sign is load-bearing.** `UnitPlayer.heal` branches on it for track 4: a positive
            // amount subtracts poison and clamps at zero, a non-positive one subtracts without
            // clamping, i.e. it ADDS poison (`UnitPlayer.as:3188-3201`, reproduced by
            // `UnitStatusMath.HealPoison`). The port used to gate both calls on `> 0`, which silently
            // dropped the negative arm — and exactly one authored item uses it: `potion_stim`'s
            // `hpoison='-10'` (`AllData.as:3890`). A combat stimulant that costs you ten points of
            // poison was being handed out as a free heal.
            float hpoison = AttrF(attrs, "hpoison");
            float hcut = AttrF(attrs, "hcut");
            if (hpoison != 0f || hcut != 0f)
            {
                PFE.Entities.Units.UnitController wounds = WoundProvider?.Invoke();
                if (wounds == null)
                {
                    // Reachable only before the player's controller exists. Named rather than silent,
                    // because the failure mode is a bandage that is consumed and cures nothing.
                    Debug.Log($"[PlayerInventory] '{itemId}' heals cut/poison damage, but this inventory " +
                              "has no player unit bound (WoundProvider is null). Nothing was cured.");
                }
                else
                {
                    if (hpoison != 0f)
                    {
                        wounds.HealWound(PFE.Sim.Status.UnitStatusKind.Poison, hpoison);
                    }

                    if (hcut != 0f)
                    {
                        wounds.HealWound(PFE.Sim.Status.UnitStatusKind.Cut, hcut);
                    }
                }
            }

            // :430-433 — `@hrad`, scaled by healMult like every other heal. `heal(amount, 2)` in AS3 is
            // `rad -= amount` floored at zero (UnitPlayer.as:3173-3178), so the state owns the clamp and
            // returns what it actually removed.
            float hrad = AttrF(attrs, "hrad");
            if (hrad > 0f)
            {
                if (Radiation != null)
                {
                    Radiation.RemoveRad(hrad * healMult);
                }
                else
                {
                    // Only reachable before the player's radiation ticker exists (a hand-built rig, or
                    // an inventory used outside the player). Named rather than silent, because the
                    // failure mode is a RadAway that is consumed and does nothing.
                    Debug.Log($"[PlayerInventory] '{itemId}' removes radiation, but this inventory has no " +
                              "PlayerRadiationState bound — the dose was lost.");
                }
            }

            // :460-464 — `if (pot.@hpet.length()) { pet = gg.pets[pot.@pet]; pet.heal(pot.@hpet, 0); }`.
            float hpet = AttrF(attrs, "hpet");
            if (hpet > 0f && companion != null && PFE.Systems.Pets.PetIds.TryParse(Attr(attrs, "pet"), out petHealKind))
            {
                companion.HealPet(petHealKind, hpet);
            }

            // :447-459 — `@hpurif`. THREE things happen there, and the port did only the third:
            //
            //   for each(eff in owner.effects) if(eff.tip == 4) eff.unsetEff(false,true,false);
            //   this.gg.remEffect("curse");
            //   World.w.game.triggers["curse"] = 0;
            //
            // The bulk loop is the actual potion: every `tip=4` effect is *purgeable* by definition
            // (`EffectType.Purgeable`, 11 authored rows), and `potion_purif` is the only thing in the
            // game that clears them. Only removing `curse` left the potion curing nothing but a
            // single tip=0 flag — the effect it was named for was untouched.
            //
            // `RemoveAllPurgeable` is the set's own method rather than a loop here, because `unsetEff`
            // is not a list splice: it marks `vse`, replays the params so the write is undone now, and
            // honours a `post` retarget.
            if (AttrF(attrs, "hpurif") > 0f)
            {
                PFE.Systems.Effects.ActiveEffectSet effects =
                    GetComponentInParent<PFE.Entities.Units.UnitController>()?.Effects;
                if (effects != null)
                {
                    effects.RemoveAllPurgeable();
                }

                // `remEffect("curse")` plus the trigger reset. The trigger table half lives in
                // ApplyItemEffect's caller-side rule for the same reason it always did: the port has
                // one trigger store and this is the only potion that writes it.
                ApplyItemEffect(null, "curse");
            }

            // :446-449 — `@perk`.
            string perk = Attr(attrs, "perk");
            if (!string.IsNullOrEmpty(perk) && stats != null) stats.AddPerk(perk);

            // :450-462 — `@effect`, with the `him` level/time scaling applied to the duration.
            //
            // `tip == "him"` is the ITEM's attribute, not an effect type: a chem is the only item
            // class the oracle applies `himLevel`/`himTimeMult` to. Both multipliers belong to perks —
            // `fightstim` raises `himLevel` to 2 and halves `himBadMult`, `longtime` doubles
            // `himTimeMult` — which is why they are read here rather than baked into the effect table.
            string effect = Attr(attrs, "effect");
            if (!string.IsNullOrEmpty(effect))
                ApplyItemEffect(effect, himItem: Attr(attrs, "tip") == "him", stats: stats);

            // :463-466 — `@alc` adds the `drunk` effect for `alc * 10` ticks.
            float alc = AttrF(attrs, "alc");
            if (alc > 0f) ApplyItemEffect("drunk", null, alc * 10f);

            // :467-500 — the addiction roll. `n = round(random * (admax - admin) + admin)`, scaled by
            // the two him multipliers, then accumulated and clamped to `admax`.
            string chem = Attr(attrs, "ad");
            if (!string.IsNullOrEmpty(chem)) RollAddiction(stats, chem, attrs);

            return true;
        }

        /// <summary>
        /// <c>@ad</c> — one addiction roll (<c>Invent.as:467-500</c>).
        ///
        /// <para>The three thresholds (<c>ad1</c>/<c>ad2</c>/<c>ad3</c>) each print a warning exactly once,
        /// on the roll that crosses them — which is why the "before" value is captured rather than
        /// compared after the write.</para>
        /// </summary>
        private static void RollAddiction(PFE.Systems.RPG.CharacterStats stats, string chem, string attrs)
        {
            float min = AttrF(attrs, "admin");
            float max = AttrF(attrs, "admax");

            // AS3 `Invent.as:495` — `n = Math.round(Math.random() * (n2 - n1) + n1)
            //                                * this.gg.pers.himBadMult * this.gg.pers.himBadDif;`
            //
            // Two DIFFERENT multipliers, and both were missing:
            //   * `himBadMult` is the `fightstim` perk (1 -> 0.5), i.e. "chems hook you less".
            //   * `himBadDif` is the DIFFICULTY cell (1 / 1.3 / 2 / 2.5 for levels 0..4), i.e. "chems
            //     hook you harder on Nightmare". `PersDifficultyTable.HimBadDif` carried the value but
            //     had no destination field, so this is also the consumer that closes that note.
            //
            // `Math.round` is applied to the RAW roll, before the scaling — that is the oracle's
            // parenthesis: `Math.round(...) * mult`, not `Math.round(... * mult)`. It matters at the
            // boundary, where a 0.5 scale on a rounded 1 gives 0.5 (stored, then clamped) rather than
            // rounding back to 1.
            float rolled = UnityEngine.Mathf.Round(UnityEngine.Random.Range(min, max))
                           * stats.himBadMult * stats.himBadDif;

            float before = stats.Addiction(chem);
            float after = Mathf.Min(before + rolled, stats.admax);
            stats.SetAddiction(chem, after);

            if (before < stats.ad3 && after >= stats.ad3)
                Debug.Log($"[PlayerInventory] Addiction to '{chem}' reached level 3 ({after:0}).");
            else if (before < stats.ad2 && after >= stats.ad2)
                Debug.Log($"[PlayerInventory] Addiction to '{chem}' reached level 2 ({after:0}).");
            else if (before < stats.ad1 && after >= stats.ad1)
                Debug.Log($"[PlayerInventory] Addiction to '{chem}' reached level 1 ({after:0}).");
        }

        /// <summary>
        /// <c>tip == "book"</c> (<c>Invent.as:639-653</c>) — a skill book or a perk book, and the
        /// <c>lbook</c> it always yields.
        ///
        /// <para><b>The book is consumed and a <c>lbook</c> appears.</b> AS3 does
        /// <c>++this.items["lbook"].kol</c> on the same frame it calls <c>minusItem</c>, so the pair
        /// reads as "one read book" — which is a crafting component, not a duplicate.</para>
        /// </summary>
        private bool ReadSkillBook(string itemId, string attrs, PFE.Systems.RPG.CharacterStats stats)
        {
            if (stats == null)
            {
                Debug.LogWarning($"[PlayerInventory] No CharacterStats, so '{itemId}' cannot teach anything.");
                return false;
            }

            string perk = Attr(attrs, "perk");
            if (!string.IsNullOrEmpty(perk))
            {
                stats.AddPerk(perk);
            }
            else if (!stats.AddSkill(itemId, 1))
            {
                // `pers.upSkill(id)` — the item's own id IS the skill id for a skill book, and the raise
                // does NOT spend the point pool (Pers.as:1191 `addSkill(id, n)` with spendPoints false).
                Debug.LogWarning($"[PlayerInventory] '{itemId}' is a book with no @perk and no skill of " +
                                 "that id, so reading it taught nothing (AS3 `pers.upSkill` would no-op).");
            }

            // The read-book counter. `plusItem` would be the general path, but this row must exist even
            // when the player has never held one, so it is created on demand.
            ItemDefinition lbook = _itemResolver?.Invoke("lbook");
            if (lbook != null) _inventory.AddItem(lbook, 1);

            return true;
        }

        /// <summary>
        /// <c>gg.callPet(xml.@pet)</c> (<c>Invent.as:695-707</c>) — the pet whistle / owl summon.
        ///
        /// <para><b>All of the gates live in <see cref="PFE.Systems.Pets.PetRules.DecideCall"/>, not
        /// here.</b> The item path is only a source of the request: cooldowns, the alicorn lock, the
        /// owl-dead case and the same-pet toggle-off are the same ladder the spell path uses, so
        /// duplicating any of them here would give two answers to one question. This method resolves
        /// the companion and forwards the id — nothing more.</para>
        ///
        /// <para><b>Returns false when the pet is absent, not when it is refused.</b> The Oracle's
        /// <c>useItem</c> answers <c>true</c> for a pet item regardless of what <c>callPet</c> did
        /// (the item is not consumed either way — see <see cref="ItemUseRules.ConsumesItem"/>), so a
        /// refusal must not read as "the item did nothing". A missing companion is the only honest
        /// false: there is no game object for the pet to attach to.</para>
        /// </summary>
        private bool SummonPet(string petId)
        {
            PFE.Entities.Pets.PetCompanion companion = GetComponentInParent<PFE.Entities.Pets.PetCompanion>();
            if (companion == null)
            {
                Debug.LogWarning($"[PlayerInventory] pet item '{petId}' used but no PetCompanion is " +
                                 "attached to the player, so nothing could be summoned.");
                return false;
            }

            if (!PFE.Systems.Pets.PetIds.TryParse(petId, out PFE.Systems.Pets.PetKind kind))
            {
                Debug.LogWarning($"[PlayerInventory] pet item names '{petId}', which is not one of " +
                                 $"'{PFE.Systems.Pets.PetIds.Phoenix}', '{PFE.Systems.Pets.PetIds.Owl}' or " +
                                 $"'{PFE.Systems.Pets.PetIds.Moon}' — refused.");
                return false;
            }

            return companion.CallPet(kind);
        }

        /// <summary>
        /// <c>id == "rep"</c> (<c>Invent.as:665-670</c>) — the weapon repair kit, which repairs the
        /// <b>held</b> weapon and is refused when there is nothing to repair.
        /// </summary>
        private bool RepairHeldWeapon(string itemId)
        {
            string held = _inventory.CurrentWeaponId;
            if (string.IsNullOrEmpty(held))
            {
                Debug.Log($"[PlayerInventory] '{itemId}' refused: no weapon is held to repair.");
                return false;
            }

            if (!_inventory.Weapons.TryGetValue(held, out GameWeaponInstance weapon) || weapon == null)
            {
                Debug.Log($"[PlayerInventory] '{itemId}' refused: the held weapon '{held}' is not in the bag.");
                return false;
            }

            if (weapon.CurrentHealth >= weapon.MaxHealth)
            {
                Debug.Log($"[PlayerInventory] '{itemId}' refused: '{held}' is already at full condition.");
                return false;
            }

            weapon.Repair(weapon.MaxHealth);
            return true;
        }

        /// <summary>
        /// <c>gg.changeSpell(id)</c> — select the spell, or toggle the selection off.
        ///
        /// <para><b>Learn first, then select.</b> <c>Select</c> is a lookup, so an id the book has never
        /// seen is treated as "unknown" and <i>clears</i> the selection — the Oracle relies on that for
        /// the deselect case (<c>Invent.as:849-852</c>). The item in the bag is what proves ownership:
        /// <c>invent.spells[id]</c> is populated by <c>addSpell</c> when the item is taken, before
        /// <c>useItem</c> can be reached.</para>
        /// </summary>
        private bool SelectSpellItem(string itemId)
        {
            if (_caster == null) _caster = GetComponentInParent<PlayerSpellCaster>();
            if (_caster == null)
            {
                Debug.LogWarning($"[PlayerInventory] '{itemId}' is a spell but no PlayerSpellCaster is " +
                                 "attached, so it cannot be selected.");
                return false;
            }

            _caster.LearnSpell(itemId);
            Spell selected = _caster.SelectSpell(itemId);

            Debug.Log(selected != null
                ? $"[PlayerInventory] '{itemId}' selected as the current spell (AS3 changeSpell) — " +
                  "cast it with the Def key."
                : $"[PlayerInventory] '{itemId}' toggled OFF (AS3 changeSpell is a toggle).");
            return true;
        }

        /// <summary>
        /// Apply one effect to the player's unit, optionally removing another first.
        ///
        /// <para>Returns false when there is no unit to apply it to, which is the honest answer: an
        /// effect with nowhere to live is not an effect.</para>
        /// </summary>
        /// <param name="himItem">
        /// True when the item that asked for this effect has <c>tip='him'</c> — a chem. AS3 gates the
        /// <c>himLevel</c>/<c>himTimeMult</c> block on exactly that attribute (<c>Invent.as:474-480</c>),
        /// so a food or a potion must not pick the scaling up even if it happens to name a chem effect.
        /// </param>
        private bool ApplyItemEffect(string effectId, string removeId = null, float durationTicks = 0f,
                                     bool himItem = false,
                                     PFE.Systems.RPG.CharacterStats stats = null)
        {
            var unit = GetComponentInParent<PFE.Entities.Units.UnitController>();
            PFE.Systems.Effects.ActiveEffectSet effects = unit != null ? unit.Effects : null;
            if (effects == null)
            {
                Debug.LogWarning($"[PlayerInventory] no effect set on the player, so " +
                                 $"'{effectId ?? removeId}' could not be applied.");
                return false;
            }

            if (!string.IsNullOrEmpty(removeId)) effects.RemoveEffect(removeId);
            if (string.IsNullOrEmpty(effectId)) return true;

            // `gg.addEffect(id, 0, ticks)` — a zero duration means "the template's own duration", which
            // is how the effect table's `@t` is honoured.
            PFE.Systems.Effects.ActiveEffect added =
                effects.AddEffect(effectId, 0f, (int)Math.Round(durationTicks));

            // AS3 `Invent.as:474-480`, the `tip == "him"` block, in the oracle's order:
            //
            //    if(pot.@tip == "him")
            //    {
            //       if(this.gg.pers.himLevel > 0)
            //       {
            //          eff.lvl = this.gg.pers.himLevel;
            //          this.gg.pers.setParameters();
            //       }
            //       eff.t *= this.gg.pers.himTimeMult;
            //    }
            //
            // `himLevel` is the chem's INTENSITY — it selects which `<sk>` column the effect replays —
            // and `himTimeMult` is its DURATION. `fightstim` raises the first to 2, `longtime` doubles
            // the second. Both were mapped as stat destinations with no reader before this, so both
            // perks silently did nothing.
            if (himItem && added != null && stats != null)
            {
                if (stats.himLevel > 0)
                {
                    added.Level = stats.himLevel;
                    // `setParameters()` — the effect's own `<sk>` writes are replayed at the new level,
                    // which is why the recompute sits between the level write and the duration scale
                    // rather than after both.
                    stats.RecalculateStats();
                }

                // `eff.t *= himTimeMult` scales the effect's OWN duration, so the template's `@t` has
                // to be read back off the instance the set just built — that is why this is not an
                // argument to AddEffect.
                added.TicksRemaining = Mathf.RoundToInt(added.TicksRemaining * stats.himTimeMult);
            }

            return true;
        }

        // ── Raw item row access ───────────────────────────────────────────────

        /// <summary>The AllData source text, read once per process. Null when the asset is absent.</summary>
        private static string s_allData;
        private static bool s_allDataRead;

        /// <summary>
        /// <c>&lt;item&gt;</c> rows by id, built once from <see cref="s_allData"/>. The whole row is
        /// kept, not just its attribute run, because two consumers need two halves of it: the
        /// attribute readers below want <see cref="PFE.Systems.Items.ItemXmlRow.Attrs"/>, and the
        /// <c>&lt;sk&gt;</c> resolver wants <see cref="PFE.Systems.Items.ItemXmlRow.Body"/>.
        /// </summary>
        private static Dictionary<string, PFE.Systems.Items.ItemXmlRow> s_itemRows;

        /// <summary>The same rows in document order — see <see cref="AllItemRows"/>.</summary>
        private static List<PFE.Systems.Items.ItemXmlRow> s_itemRowOrder;

        /// <summary>
        /// The whole <c>AllData.as</c> mirror, read once per process.
        ///
        /// <para><b>Why this is public.</b> The crafting recipe table is built from the same document
        /// (<see cref="PFE.Systems.Crafting.CraftingRecipeTable.Build"/>) and its <c>&lt;craft&gt;</c>
        /// children are already in the text this class reads for <c>&lt;sk&gt;</c> rows. A second
        /// <c>Resources.Load</c> in the PipBuck bootstrapper would be a second path to the same file and
        /// a second chance for one of them to be renamed. Null offline, which every caller already
        /// treats as "no row".</para>
        /// </summary>
        public static string AllDataText
        {
            get
            {
                EnsureAllDataRead();
                return s_allData;
            }
        }

        /// <summary>
        /// The lazy <c>AllData</c> read, shared by both row tables. Runs once per process; the
        /// <see cref="s_allDataRead"/> guard is what keeps a failed read from retrying every frame.
        /// </summary>
        private static void EnsureAllDataRead()
        {
            if (s_allDataRead) return;
            s_allDataRead = true;

            try
            {
                TextAsset asset = Resources.Load<TextAsset>("Loot/AllData");
                s_allData = asset != null ? asset.text : null;
            }
            catch (Exception)
            {
                // Offline (the test wall) there is no Resources system. An empty table is the
                // honest answer there: every item then behaves as "no row", which the callers
                // already report.
                s_allData = null;
            }
        }

        /// <summary>
        /// The <c>&lt;item&gt;</c> row for an id. False when the id is absent or the mirror is
        /// unavailable (offline test wall, or the TextAsset was not shipped).
        /// </summary>
        private static bool TryGetItemRow(string itemId, out PFE.Systems.Items.ItemXmlRow row)
        {
            row = default;
            if (string.IsNullOrEmpty(itemId)) return false;

            EnsureItemTables();
            if (s_itemRows == null) return false;

            return s_itemRows.TryGetValue(itemId, out row);
        }

        /// <summary>
        /// Every <c>&lt;item&gt;</c> row in <b>document order</b> — the order the medicine selectors
        /// iterate, and therefore the order that decides their ties
        /// (<c>PotionChoiceRules.Nearest</c> takes the first row of equal distance).
        ///
        /// <para><b>Why a list beside the dictionary.</b> The lookup table is keyed by id and a
        /// <c>Dictionary</c> has no contractual order, so a selector reading it would break ties
        /// differently between runs and hand out a different potion. The list is filled from the same
        /// single parse, with the same skip rules (no id, no duplicate), so the two tables cannot
        /// disagree about which rows exist.</para>
        /// </summary>
        public static IReadOnlyList<PFE.Systems.Items.ItemXmlRow> AllItemRows
        {
            get
            {
                EnsureItemTables();
                return s_itemRowOrder ?? (IReadOnlyList<PFE.Systems.Items.ItemXmlRow>)Array.Empty<PFE.Systems.Items.ItemXmlRow>();
            }
        }

        /// <summary>
        /// Builds both item tables from one parse, once per process. Null offline — every caller
        /// already treats a null <c>s_itemRows</c> as "no rows".
        /// </summary>
        private static void EnsureItemTables()
        {
            EnsureAllDataRead();
            if (s_allData == null) return;
            if (s_itemRows != null) return;

            s_itemRows = new Dictionary<string, PFE.Systems.Items.ItemXmlRow>(StringComparer.Ordinal);
            s_itemRowOrder = new List<PFE.Systems.Items.ItemXmlRow>();

            foreach (PFE.Systems.Items.ItemXmlRow parsed in PFE.Systems.Items.ItemXmlRows.Parse(s_allData))
            {
                if (string.IsNullOrEmpty(parsed.Id) || s_itemRows.ContainsKey(parsed.Id)) continue;

                s_itemRows[parsed.Id] = parsed;
                s_itemRowOrder.Add(parsed);
            }
        }

        /// <summary>
        /// The root attribute run of the <c>&lt;weapon&gt;</c> row for an id, or empty when the id is
        /// absent. <b>Weapons only</b> — see <see cref="WeaponRowMess"/> for why the two tables cannot
        /// be read through one lookup.
        /// </summary>
        private static string WeaponRowAttributes(string weaponId)
        {
            if (string.IsNullOrEmpty(weaponId)) return string.Empty;

            EnsureAllDataRead();
            if (s_allData == null) return string.Empty;

            // `AllDataElements` already exists, is depth-aware and is offline-testable — the port has
            // had a `<weapon>` row reader since before this call site. Reaching for `AllDataElements`
            // rather than a second regex is the whole point of that class's existence.
            return PFE.Systems.Weapons.AllDataElements.TryGet(s_allData, "weapon", weaponId, out var element)
                ? element.Attrs
                : string.Empty;
        }

        /// <summary>
        /// The raw attribute run of an <c>&lt;item&gt;</c> row, or empty when the id is absent.
        ///
        /// <para><b>Why the runtime reads the XML at all.</b> <see cref="ItemDefinition"/> carries the
        /// identity of an item and none of its effect payload — <c>@hhp</c>, <c>@effect</c>,
        /// <c>@ad</c>, <c>@perk</c>, <c>@alc</c>. The Oracle reads <c>inv.items[id].xml</c>, i.e. the
        /// element itself, so this reads the same element from the port's mirror of the file. The
        /// inventory page's info pane does exactly this already; this is the second reader, and it is
        /// kept here rather than shared so the page stays a pure view.</para>
        /// </summary>
        private static string ItemRowAttributes(string itemId)
            => TryGetItemRow(itemId, out PFE.Systems.Items.ItemXmlRow row) ? row.Attrs : string.Empty;

        /// <summary>
        /// The <c>&lt;item&gt;</c> row's attribute run for an id, or <b>null</b> when the mirror has no
        /// such row (or no mirror at all). Public for the same reason <see cref="ItemRowMess"/> is: the
        /// vendor page needs it and is not the inventory.
        ///
        /// <para><b>Null, not empty — the distinction is the price.</b>
        /// <see cref="PFE.Systems.Items.ItemPriceRules"/> treats "no row" as "fall back to the asset"
        /// and "row present without <c>@price</c>" as AS3's 0 (<c>Item.as:352-372</c> coerces an absent
        /// attribute to 0, and <c>PipPageVend.as:141</c> then skips the row). Collapsing the two into an
        /// empty string would price <c>money</c>/<c>bit</c>/<c>gem1..3</c> — 75 rows with no
        /// <c>@price</c> — at the asset placeholder of 10.</para>
        /// </summary>
        public static string ItemRowAttrsOrNull(string itemId)
            => TryGetItemRow(itemId, out PFE.Systems.Items.ItemXmlRow row) ? row.Attrs : null;

        /// <summary>One raw attribute value, or empty when absent.</summary>
        private static string Attr(string attrs, string name)
            => string.IsNullOrEmpty(attrs) ? string.Empty : PFE.Systems.Weapons.WeaponXmlAttrs.Attr(attrs, name);

        /// <summary>Whether the attribute is present at all — the Oracle's <c>@x.length()</c> test.</summary>
        private static bool AttrPresent(string attrs, string name)
            => !string.IsNullOrEmpty(Attr(attrs, name));

        /// <summary>
        /// AS3 <c>@mess</c> for an item id, read from the shipped row — the tutorial-popup key
        /// (<c>Invent.as:1293-1300</c>). Empty when the row has none, which is the common case.
        ///
        /// <para><b>Public, and the only accessor on this class that is.</b> Its caller is the pickup
        /// feedback path (<c>ItemPickupFeedback.ResolveMessKey</c>), which is not the inventory: the
        /// popup is fired from <c>Invent.take</c> in the Oracle, but the port's take path lives on
        /// <c>WorldItemPickup</c> and has no inventory instance in hand. Exposing the row reader is
        /// cheaper than moving the whole AllData mirror out of this class, and it keeps exactly one
        /// parse of the file — which is the reason the mirror is here at all.</para>
        ///
        /// <para><b>Why the fallback exists.</b> <see cref="ItemDefinition.mess"/> is empty on every
        /// asset until the item import runs, and the popup must not depend on that — the same
        /// arrangement that made <c>possLockPick</c> work without a re-import.</para>
        /// </summary>
        public static string ItemRowMess(string itemId) => Attr(ItemRowAttributes(itemId), "mess");

        /// <summary>
        /// AS3 <c>@mess</c> for a <b>weapon</b> id, read from the shipped <c>&lt;weapon&gt;</c> row —
        /// the tutorial-popup key for a weapon pickup (<c>Invent.as:1293-1300</c>). Empty when the row
        /// has none, which is 209 of the 213 carried rows.
        ///
        /// <para><b>A second public accessor, and it is not a duplicate of
        /// <see cref="ItemRowMess"/>.</b> The Oracle's weapon take path reads a different XMLList:
        /// <c>Invent.take</c>'s <c>if(l.tip == Item.L_WEAPON)</c> branch indexes
        /// <c>AllData.d.weapon</c> (and calls <c>addWeapon</c> at <c>:1101</c>), not
        /// <c>AllData.d.item</c>. A single item-first lookup would be wrong, not merely incomplete:
        /// measured, <b>32 ids exist in both tables</b> (<c>bomb</c>, <c>cryogr</c>, <c>dinamit</c>,
        /// <c>fgren</c> …), so a fallback chain would resolve those from whichever table it happened to
        /// try first. Table-explicit is the only shape that cannot.</para>
        ///
        /// <para><b>Public for the same reason <see cref="ItemRowMess"/> is:</b> its caller is the
        /// pickup-feedback path on <c>WorldItemPickup</c>, which has no inventory instance in hand.
        /// The mirror stays in this class so there is still exactly one parse of the file.</para>
        ///
        /// <para><b>Why the fallback exists.</b> <see cref="PFE.Data.Definitions.WeaponDefinition.mess"/>
        /// is empty on every asset until the weapon import runs, and the popup must not depend on that
        /// — the same arrangement that made <c>possLockPick</c> work without a re-import.</para>
        /// </summary>
        public static string WeaponRowMess(string weaponId) => Attr(WeaponRowAttributes(weaponId), "mess");

        /// <summary>
        /// A raw attribute as a float. <b>Absent reads 0, not NaN</b> — the Oracle's own arithmetic on an
        /// absent attribute coerces the empty list to <c>""</c>, and <c>"" * 0.4</c> is 0.
        /// </summary>
        private static float AttrF(string attrs, string name, float fallback = 0f)
            => string.IsNullOrEmpty(attrs)
                ? fallback
                : PFE.Systems.Weapons.WeaponXmlAttrs.AttrF(attrs, name, fallback);

        // ── IAmmoSource ───────────────────────────────────────────────────────

        /// <summary>Read-only and local: no authority is consulted to count what is held.</summary>
        public int GetAmmoCount(string ammoType)
            => _inventory != null ? _inventory.GetAmmoCount(ammoType) : 0;

        /// <summary>
        /// Draw up to <paramref name="amount"/> rounds, through the command seam, and report how many
        /// were actually drawn. A weapon asking for 12 with 5 held gets 5 — which is why the sink
        /// returns the count and this method forwards it rather than echoing the request.
        /// </summary>
        public int ConsumeAmmo(string ammoType, int amount)
        {
            if (amount <= 0) return 0;

            InventoryCommandResult result = Submit(InventoryCommand.ConsumeAmmo(ammoType, amount));
            return result.Applied ? result.Amount : 0;
        }

        // ── IInventoryMassSource ──────────────────────────────────────────────
        // The four numbers Pers.invMassParam() reads off World.w.invent (Pers.as:2090-2143). Read
        // live from the bag on every call: a cached copy would let a mass change that skipped the
        // recalc event survive as a stale penalty, and the whole point of the seam is that the
        // oracle reads the inventory rather than being told about it.

        bool PFE.Systems.RPG.IInventoryMassSource.HardInventory =>
            _inventory != null && _inventory.HardInventory;

        float PFE.Systems.RPG.IInventoryMassSource.WeaponMass =>
            _inventory != null ? _inventory.WeaponMass : 0f;

        float PFE.Systems.RPG.IInventoryMassSource.MagicMass =>
            _inventory != null ? _inventory.MagicMass : 0f;

        float PFE.Systems.RPG.IInventoryMassSource.CategoryMass(int category) =>
            _inventory != null ? _inventory.GetCategoryMass(category) : 0f;

        // ── IItemSkillSource ──────────────────────────────────────────────────
        // The CharacterStats side of AS3 Pers.setInvParameters (Pers.as:2290-2307): the stat rows a
        // holder gains by CARRYING an item. Consumed only by CharacterStats.RecalculateStats step 5.5;
        // the pickup→recalc trigger is PlayerController's event subscription, not this read.

        /// <summary>
        /// Parsed <c>&lt;sk&gt;</c> rows per item id, cached. The definitions are static content, so
        /// a parse result never goes stale; an item with no row is cached as null so the resolver is
        /// not re-run on every recalc for the 468 rows that have nothing to grant.
        /// </summary>
        private readonly Dictionary<string, PersSkillRow[]> _skillRowCache = new Dictionary<string, PersSkillRow[]>();

        public IEnumerable<KeyValuePair<string, PersSkillRow[]>> EnumerateHeldSkillRows()
        {
            if (_inventory == null) yield break;

            foreach (KeyValuePair<string, GameItemInstance> held in _inventory.Items)
            {
                // AS3's gate is `kol > 0` (Pers.as:2294) — a spent stack grants nothing. Reading the
                // live Quantity rather than the dictionary key is the whole point: the row can exist
                // at Quantity 0 after a partial consume.
                if (held.Value == null || held.Value.Quantity <= 0) continue;

                PersSkillRow[] rows = ResolveSkillRows(held.Key);
                if (rows != null && rows.Length > 0)
                    yield return new KeyValuePair<string, PersSkillRow[]>(held.Key, rows);
            }
        }

        /// <summary>
        /// The parsed rows for one item id, or null when the item grants nothing. Cached.
        ///
        /// <para><b>Two sources, in order, because the first one can legitimately be empty.</b>
        /// <see cref="ItemDefinition.skillRowsSource"/> is the importer's stored run and is the fast
        /// path. But it only exists on assets written <b>after</b> that field landed — measured
        /// 2026-10-18: <b>0 of 500</b> item assets carry it, so on the shipped asset set the fast path
        /// is empty for every item and the lockpick stays a dead keychain. The fallback reads the
        /// same <c>&lt;item&gt;</c> body out of the runtime mirror of <c>AllData.as</c>
        /// (<c>Resources/Loot/AllData</c>, the text <c>LootRuntime</c> already loads and
        /// <see cref="TryGetItemRow"/> already indexes), parsed by the same
        /// <see cref="ItemXmlRows.ParseSkillRows"/>. Verified in sync with the oracle file: both
        /// carry 508 <c>&lt;sk</c> rows and the screwdriver's <c>possLockPick</c> row.</para>
        ///
        /// <para><b>A miss is not cached while the registry is still absent.</b> Caching null when
        /// <see cref="_itemResolver"/> has not been bound yet would poison this id for the rest of the
        /// session — the resolver is a DI seam and the first recalc can precede it.</para>
        /// </summary>
        private PersSkillRow[] ResolveSkillRows(string itemId)
        {
            if (_skillRowCache.TryGetValue(itemId, out PersSkillRow[] cached)) return cached;

            PersSkillRow[] rows = null;

            ItemDefinition definition = _itemResolver?.Invoke(itemId);
            if (definition != null && !string.IsNullOrEmpty(definition.skillRowsSource))
                rows = ItemXmlRows.ParseSkillRows(definition.skillRowsSource).ToArray();

            // The asset set predates `skillRowsSource` (see the class comment): read the row's body
            // from the mirror instead. An item with no `<sk>` children yields an empty body here and
            // stays a null result, which is the honest "grants nothing".
            if (rows == null || rows.Length == 0)
            {
                if (TryGetItemRow(itemId, out PFE.Systems.Items.ItemXmlRow row) &&
                    !string.IsNullOrEmpty(row.Body))
                {
                    List<PersSkillRow> parsed = ItemXmlRows.ParseSkillRows(row.Body);
                    if (parsed.Count > 0) rows = parsed.ToArray();
                }
            }

            if (rows == null && _itemResolver == null) return null;

            _skillRowCache[itemId] = rows;
            return rows;
        }
    }
}
