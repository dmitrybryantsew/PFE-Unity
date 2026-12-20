using System;
using UnityEngine;
using MessagePipe;
using R3;
using PFE.Core;
using PFE.Core.Input;
using PFE.Core.Messages;
using PFE.Data;
using PFE.Data.Definitions;
using PFE.Entities.Player;
using PFE.Entities.Units;
using PFE.ModAPI;
using PFE.Systems.Audio;
using PFE.Systems.Inventory;
using PFE.Systems.Map;
using PFE.Systems.Map.Rendering;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.RPG;
using PFE.Systems.Weapons;

namespace PFE.Systems.Magic
{
    /// <summary>
    /// The live player spell caster — the port of AS3 <c>UnitPlayer</c>'s spell half: the
    /// <c>invent.spells</c> collection, the per-tick <c>step()</c> sweep, and the two cast triggers in
    /// <c>control()</c> (<c>UnitPlayer.as:1613-1616</c>, <c>:2226-2247</c>, <c>:2252-2284</c>).
    ///
    /// <para><b>This is the component that makes the spell subsystem reachable.</b> Everything it calls
    /// was written and proved offline in earlier passes — <see cref="Spell"/> (the cast prologue),
    /// <see cref="SpellCastRules"/> (the gates), <see cref="SpellBook"/> (the triggers),
    /// <see cref="LiveSpellHost"/> (the adapter). None of it ran in the game, because nothing owned a
    /// <see cref="SpellBook"/> or fed it a key. That is what this class is.</para>
    ///
    /// <para><b>Why a separate <see cref="ISimTickable"/> at <see cref="SimTickOrder.PlayerMotor"/>.</b>
    /// The same reason as <see cref="PFE.Entities.Player.PlayerManaTicker"/>, and the same hook: the
    /// player is motor-driven, so <c>UnitController.SimTick</c> returns early for it and there is no
    /// other per-tick call site. AS3 puts both blocks in the player's own frame; the port gives the
    /// player its own tick and this registers on it. Registering is <b>not</b> optional — an
    /// unregistered tickable silently never runs, which presents as "C does nothing" rather than as an
    /// error.</para>
    ///
    /// <para><b>It sits at the same <see cref="SimTickOrder"/> as the mana ticker and deliberately
    /// behind it.</b> <see cref="PlayerController"/> attaches the mana ticker first, so at equal order
    /// the mana block runs before this one and a cast spends from a pool that already regenerated this
    /// tick — which is the AS3 order (<c>step()</c>'s mana block precedes <c>control()</c>).</para>
    ///
    /// <para><b>No Unity type appears in <see cref="ISpellCaster"/>/<see cref="ISpellWorld"/></b>, so
    /// the mapping below is the only part of this class that cannot be proved offline — which is why it
    /// is a straight read of public fields, one per oracle site, with no branching of its own.</para>
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class PlayerSpellCaster : MonoBehaviour, ISpellCaster, ISimTickable
    {
        /// <summary>
        /// AS3 <c>World.kolHK</c> (<c>World.as:60</c>) — the number of <b>weapon</b> hotkey slots. The
        /// favourite table is indexed <c>kolHK * 2 + slot</c> (<c>UnitPlayer.as:2263</c>), so this
        /// constant is what converts a spell hotkey number into a favourite index.
        /// </summary>
        public const int FavouriteWeaponSlots = 12;

        /// <summary>
        /// AS3 <c>World.kolQS</c> (<c>World.as:62</c>) — the number of favourite-<b>spell</b> slots.
        /// Taken from <see cref="InputReader.SpellHotkeySlots"/> so the key bindings and the favourite
        /// indexing cannot drift apart.
        /// </summary>
        public const int HotkeySlots = InputReader.SpellHotkeySlots;

        // ── Collaborators ────────────────────────────────────────────────────────────────────────────

        private CharacterStats _stats;
        private UnitStats _unitStats;
        private WeaponMounts _mounts;
        private LandMap _landMap;
        private ISoundService _sound;
        private ContentRegistry _registry;
        private GameInventory _inventory;

        /// <summary>
        /// The cast target, in the same space as <see cref="ISpellCaster.MagicX"/>/<c>MagicY</c> —
        /// AS3's <c>World.w.celX</c>/<c>celY</c>. A delegate rather than a captured vector because the
        /// aim moves every frame and the caster must read the <i>current</i> one at cast time.
        /// </summary>
        private Func<Vector2> _aimProvider;

        /// <summary>
        /// Optional room provider for a remote body: its current room is the peer's room, not the
        /// host's <c>_landMap.currentRoom</c>. Null for the local rig (uses the land map).
        /// </summary>
        private Func<RoomInstance> _roomProvider;

        private bool _remoteMode;
        private bool _remoteHeld;
        private string _remoteSpellId;
        private Func<string, bool> _ownsRemoteSpell;

        // ── The seam ─────────────────────────────────────────────────────────────────────────────────

        private LiveSpellWorld _world;
        private LiveSpellHost _host;
        private SpellBook _book;

        // ── Held key state — AS3 ctr.keyDef / ctr.keySpell1..4 ───────────────────────────────────────
        //
        // Held booleans, and the cast WRITES THEM BACK: a failed cast or a non-prod spell clears the key
        // (UnitPlayer.as:2237-2244, :2268-2276). That is the whole prod rule, and it is why the input
        // messages carry both edges instead of a press event.
        private bool _defHeld;
        private readonly bool[] _hotkeyHeld = new bool[HotkeySlots];

        // ── The three AS3 `gg` fields the port has no home for ───────────────────────────────────────

        /// <summary>
        /// AS3 <c>gg.rat</c> (<c>UnitPlayer.as:311</c>, default 0) — the rat-potion transformation.
        /// <b>No producer in the port yet</b>: AS3 sets it from the <c>potion_rat</c> effect
        /// (<c>:4018</c>). Left as a field with a public setter so the effect path can write it when it
        /// lands, rather than making the whole gate unreachable.
        /// </summary>
        private int _rat;

        /// <summary>
        /// AS3 <c>gg.atkPoss</c> (<c>UnitPlayer.as:205</c>) — <b>defaults to 1 (true) and must.</b> Only
        /// the two <c>&lt;sk id='atkPoss' v1='0'/&gt;</c> rows zero it, and 7 of the 9 spells require it;
        /// a default of <c>false</c> would refuse them outright. Slice 5 is the producer that writes it.
        /// </summary>
        private bool _atkPoss = true;

        /// <summary>
        /// AS3 <c>gg.t_cryst</c> (<c>UnitPlayer.as:147</c>) — the <c>sp_cryst</c> window. Per-player, not
        /// per-spell, which is exactly why it cannot live on <see cref="Spell"/>: a second crystal cast
        /// inside the window is the one that downgrades to <c>est = 2</c>.
        /// </summary>
        private int _crystCooldown;

        /// <summary>
        /// AS3 <c>gg.cryst</c> (<c>UnitPlayer.as:149, 1446-1466</c>) — the crystal state is active for
        /// the <c>t_cryst</c> window. Exposed so <c>PlayerManaTicker</c> can pass it to
        /// <c>CharacterStats.TickMana</c>, where AS3 suppresses regen in the same branch as holding.
        /// </summary>
        public bool IsCrystalActive => _crystCooldown > 0;

        // ── Room-derived line-of-sight query ─────────────────────────────────────────────────────────

        private RoomInstance _derivedRoom;
        private UnifiedTileQueryService _derivedTileQuery;

        // ── Sim registration ─────────────────────────────────────────────────────────────────────────

        private SimLoop _loop;
        private bool _registered;
        private bool _warnedLegacy;

        private CompositeDisposable _disposables;

        // ── Public surface ───────────────────────────────────────────────────────────────────────────

        /// <summary>The player's spell collection. Never null once <see cref="Construct"/> has run.</summary>
        public SpellBook Book => _book;

        /// <summary>How many spells the player currently owns — AS3's <c>invent.spells</c> count.</summary>
        public int SpellCount => _book?.Count ?? 0;

        /// <summary>The spell the Def key will cast — AS3's <c>currentSpell</c>.</summary>
        public Spell Selected => _book?.Current;

        /// <summary>Whether the Def cast key is currently held (post-write-back).</summary>
        public bool DefHeld => _defHeld;

        /// <summary>The spell id the Def key currently names, including the alicorn substitution.</summary>
        public string DefSpellId
        {
            get
            {
                if (_book == null) return null;
                if (AlicornFlag)
                {
                    return _book.TryGet(SpellBook.AlicornSpellId, out Spell shield) ? shield.Id : null;
                }
                return Selected?.Id;
            }
        }

        /// <summary>Resolve the first held favourite-spell hotkey to its spell id, if any.</summary>
        public bool TryGetHeldHotkeySpellId(out string spellId)
        {
            for (int i = 0; i < _hotkeyHeld.Length; i++)
            {
                if (!_hotkeyHeld[i]) continue;
                spellId = ResolveFavouriteSpellId(i + 1);
                return true;
            }
            spellId = null;
            return false;
        }

        /// <summary>
        /// Host-side remote cast entry: the peer's command names the spell id and whether the cast
        /// trigger is held. The normal <see cref="Step"/> then runs the spell book exactly as the
        /// local rig does (prod repeat, cooldown, mana).
        /// </summary>
        public void SetRemoteSpellIntent(bool held, string spellId)
        {
            _remoteMode = true;
            _remoteHeld = held;
            _remoteSpellId = spellId;
        }

        /// <summary>Host-side remote ownership validator: answers whether the peer actually owns the
        /// spell id their command named. Null means "book lookup only", never "grant anything".</summary>
        public void SetRemoteSpellOwnership(Func<string, bool> ownsSpell)
        {
            _ownsRemoteSpell = ownsSpell;
        }

        private RoomInstance ResolveRoom()
        {
            if (_roomProvider != null) return _roomProvider();
            return _landMap != null ? _landMap.currentRoom : null;
        }

        /// <summary>The player's own step. See the class remarks for why it shares the mana ticker's order.</summary>
        public int TickOrder => SimTickOrder.PlayerMotor;

        // ── Wiring ───────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Binds every collaborator. Called once by <see cref="PlayerController"/> from <c>Construct</c>,
        /// because this component is added at runtime and VContainer only injects registered components —
        /// the same constraint <see cref="PFE.Entities.Player.PlayerManaTicker.Construct"/> documents.
        /// </summary>
        public void Construct(
            CharacterStats stats,
            UnitStats unitStats,
            WeaponMounts mounts,
            LandMap landMap,
            ISoundService sound,
            ContentRegistry registry,
            Func<Vector2> aimProvider,
            Func<RoomInstance> roomProvider = null)
        {
            _stats = stats;
            _unitStats = unitStats;
            _mounts = mounts;
            _landMap = landMap;
            _sound = sound;
            _registry = registry;
            _aimProvider = aimProvider;
            _roomProvider = roomProvider;

            // The world is built once: it holds no state, and its own room tracking is the Func below.
            // `alicorn` is a provider because the armour is put on mid-run by the `alicorn` script
            // command — see `LiveSpellWorld`'s own note.
            _world = new LiveSpellWorld(
                ResolveTileQuery,
                _sound,
                () => _stats != null && _stats.IsAlicornForm);
            _host = new LiveSpellHost(this, _world);

            // AS3 `Invent.spells` is a string-keyed collection built lazily as items are used
            // (Invent.addSpell, :1018-1037). The factory is the port's AllData lookup: an id with no
            // item row, or a row whose spellData was never populated, is simply not a spell — and
            // SpellBook.GetOrAdd returns null for it rather than conjuring a phantom.
            _book = new SpellBook(CreateSpell);
        }

        /// <summary>
        /// Hands over the inventory, which is the producer for two things: the favourite-spell hotkeys
        /// (<c>invent.fav</c>) and the <c>respect == 1</c> refusal. <b>Optional, and null today in
        /// production</b> — the port has no production <see cref="GameInventory"/> yet, so the hotkeys
        /// resolve to nothing and the respect gate never fires. The Def key does not depend on it.
        /// </summary>
        public void SetInventory(GameInventory inventory) => _inventory = inventory;

        /// <summary>
        /// Subscribes to the spell input messages. Called by <see cref="PlayerController"/>.
        ///
        /// <para><b>Only the two keys this component owns.</b> <c>T</c> (<c>keyMagic</c>) is deliberately
        /// absent: it fires the equipped magic <i>weapon</i>, which has its own controller
        /// (<c>MagicWeaponController</c>) and its own gate — a different slice. Its message and broker
        /// exist (the input plumbing is complete), but subscribing here would mean storing a held state
        /// nothing reads, which is the "inert fix" shape this project keeps paying for.</para>
        /// </summary>
        public void BindInput(
            ISubscriber<SpellCastMessage> spellCastSubscriber,
            ISubscriber<SpellHotkeyMessage> spellHotkeySubscriber)
        {
            // Construct is called once per injection, and the player GameObject is injected twice in the
            // shipped scene (RegisterComponent AND autoInjectGameObjects). Dispose before re-subscribing
            // or every key press arrives twice — see PlayerController.Construct for the full story.
            _disposables?.Dispose();
            _disposables = new CompositeDisposable();

            // C — AS3 ctr.keyDef. Both edges: the cast clears the key, so the release edge must reach us
            // to avoid latching a stale "held" across a release.
            spellCastSubscriber.Subscribe(message => _defHeld = message.IsHeld).AddTo(_disposables);

            // Z/X — AS3 ctr.keySpell1/2 (slots 3-4 are unbound).
            spellHotkeySubscriber.Subscribe(message =>
            {
                if (message.Slot < 1 || message.Slot > HotkeySlots) return;
                _hotkeyHeld[message.Slot - 1] = message.IsHeld;
            }).AddTo(_disposables);
        }

        /// <summary>Puts the spell tick on the sim clock. Safe to call twice.</summary>
        public void Attach(SimClock clock, SimLoop loop)
        {
            if (loop == null) return;

            _loop = loop;
            if (!_registered)
            {
                _loop.Register(this);
                _registered = true;
            }
        }

        // ── Public API (for the inventory UI and the developer console) ──────────────────────────────

        /// <summary>
        /// AS3 <c>Invent.addSpell</c> — put a spell in the player's collection. Returns the existing
        /// instance for an id already known, or null when the id is not a spell.
        /// </summary>
        public Spell LearnSpell(string spellId) => _book?.GetOrAdd(spellId);

        /// <summary>
        /// AS3 <c>UnitPlayer.changeSpell</c> (<c>:3850-3863</c>) — <b>a toggle</b>: selecting the spell
        /// already selected clears it. This is what the inventory's <c>useItem</c> dispatch calls.
        /// </summary>
        public Spell SelectSpell(string spellId) => _book?.Select(spellId);

        // ── ISimTickable ─────────────────────────────────────────────────────────────────────────────

        public void SimTick(int tickIndex) => Step();

        private void FixedUpdate()
        {
            if (_registered) return;

            if (!_warnedLegacy)
            {
                _warnedLegacy = true;
                Debug.LogWarning(
                    "[PlayerSpellCaster] No SimLoop attached, so the spell sweep and the cast triggers " +
                    "run on Unity's FixedUpdate instead of the sim clock. Cooldowns and the cast cadence " +
                    "will differ from AS3's 30 Hz by the ratio of the fixed step to 1/30 s.");
            }

            Step();
        }

        private void OnDestroy()
        {
            _disposables?.Dispose();
            _disposables = null;

            // Without this SimLoop keeps a reference to a dead MonoBehaviour and ticks it forever, which
            // presents as "the sim gets slower the longer the session runs".
            if (_loop != null && _registered)
            {
                _loop.Unregister(this);
                _registered = false;
            }
        }

        /// <summary>
        /// One tick of AS3's spell half: the sweep, then the two triggers — <b>in that order</b>, because
        /// AS3's <c>step()</c> (cooldowns, <c>:1613-1616</c>) runs before <c>control()</c> (the keys,
        /// <c>:2226-2284</c>). Reversing them would let a spell be cast on the same tick its cooldown
        /// expired by one frame less than the oracle allows.
        /// </summary>
        private void Step()
        {
            // AS3's shield bleed (UnitPlayer.as:1298-1300: `if(shithp > 0) { shithp -= 0.05; }`).
            // It belongs to UnitPlayer.step(), which is this tick, and it runs BEFORE the sweep and the
            // triggers because AS3 puts it at :1298 — above both the sweep (:1613) and control()
            // (:2226). That ordering is observable: a shield cast this tick is therefore not decayed on
            // its own cast tick, only from the next one.
            //
            // Player-only, and the caster is only ever on the player, so the rate is the player's. The
            // four bosses that also set shithp keep theirs until destroyed — see SpellShield.Decay.
            //
            // Above the book guard on purpose: the bleed is a player rule, not a spell rule. Gating it
            // on `_book != null` would make an unwired caster leave a live shield decaying nowhere —
            // exactly the "permanent shield" shape this call was added to fix.
            if (_unitStats != null)
            {
                _unitStats.ShitHp = SpellShield.Decay(_unitStats.ShitHp);
            }

            if (_book == null) return;

            _book.StepAll();

            float aimX = 0f, aimY = 0f;
            if (_aimProvider != null)
            {
                Vector2 aim = _aimProvider();
                aimX = aim.x;
                aimY = aim.y;
            }

            if (_remoteMode)
            {
                StepRemote(aimX, aimY);
                return;
            }

            // A joined client never executes spells locally — the host's copy does — and its held
            // key bits must survive until PlayerController.Update samples them into the command.
            if (SimAuthorityContext.PeerRole == SimPeerRole.Client) return;

            StepDefKey(aimX, aimY);
            StepHotkeys(aimX, aimY);
        }

        private void StepRemote(float aimX, float aimY)
        {
            if (_book == null || !_remoteHeld || string.IsNullOrEmpty(_remoteSpellId)) return;

            if (!_book.TryGet(_remoteSpellId, out Spell spell))
            {
                if (_ownsRemoteSpell == null || !_ownsRemoteSpell(_remoteSpellId))
                {
                    _remoteHeld = false;
                    return;
                }

                spell = _book.GetOrAdd(_remoteSpellId);
                if (spell == null)
                {
                    _remoteHeld = false;
                    return;
                }
            }

            SpellTriggerOutcome outcome = _book.Hotkey(true, _remoteSpellId, aimX, aimY);
            _remoteHeld = outcome.KeyStaysHeld;
        }

        /// <summary>
        /// The Def key — AS3 <c>UnitPlayer.as:2226-2247</c>. The guard and the alicorn substitution live
        /// in <see cref="SpellBook.DefKey"/>; what is here is only the port of the two things the oracle
        /// does <i>around</i> it: reading <c>World.w.alicorn</c>, and writing the key back.
        /// </summary>
        private void StepDefKey(float aimX, float aimY)
        {
            SpellTriggerOutcome outcome = _book.DefKey(_defHeld, _rat, AlicornFlag, aimX, aimY);

            // `this.ctr.keyDef = false;` — the cast failed, the spell has no prod, or there was no spell.
            // Written back unconditionally, because the oracle assigns it in every one of those branches.
            _defHeld = outcome.KeyStaysHeld;
        }

        /// <summary>
        /// The favourite-spell hotkeys — AS3 <c>UnitPlayer.as:2252-2284</c>. Note the two asymmetries the
        /// oracle has and this must not "unify": <b>no <c>rat</c> guard</b> (the loop sits outside the
        /// <c>if(this.rat == 0)</c> block that opens at <c>:2391</c>) and <b>no alicorn substitution</b>.
        /// </summary>
        private void StepHotkeys(float aimX, float aimY)
        {
            for (int i = 0; i < _hotkeyHeld.Length; i++)
            {
                if (!_hotkeyHeld[i]) continue;

                // `invent.fav[World.kolHK * 2 + _loc3_]` — a lookup, and a null favourite clears the key
                // (SpellBook.Hotkey does that half, given a null id).
                SpellTriggerOutcome outcome = _book.Hotkey(true, ResolveFavouriteSpellId(i + 1), aimX, aimY);
                _hotkeyHeld[i] = outcome.KeyStaysHeld;
            }
        }

        /// <summary>
        /// The id the slot's favourite points at, or null when the slot is unbound.
        ///
        /// <para>AS3 indexes <c>invent.fav</c> directly; the port keeps the same table as
        /// <see cref="GameInventory.FavoriteSlots"/>, which is keyed <i>id → slot</i>, so this is a
        /// reverse lookup. With no inventory (today's production state) every slot is unbound and the
        /// hotkeys are inert — the Def key is the working path.</para>
        /// </summary>
        private string ResolveFavouriteSpellId(int slot)
        {
            if (_inventory == null) return null;

            int favouriteIndex = FavouriteWeaponSlots * 2 + slot;
            foreach (var pair in _inventory.FavoriteSlots)
            {
                if (pair.Value == favouriteIndex) return pair.Key;
            }
            return null;
        }

        /// <summary>
        /// The world's alicorn flag, read once per tick rather than per member so the caster and the
        /// host cannot disagree within a tick. See <see cref="LiveSpellWorld.Alicorn"/> — it forwards
        /// the player's <c>IsAlicornForm</c>, i.e. the endgame Alicorn Armor.
        /// </summary>
        private bool AlicornFlag => _world != null && ((ISpellWorld)_world).Alicorn;

        /// <summary>
        /// The <c>AllData</c> lookup behind <see cref="SpellBook"/>'s factory — AS3's
        /// <c>invent.spells[id] = new Spell(...)</c> reads the row's attributes at construction.
        /// </summary>
        private Spell CreateSpell(string id)
        {
            if (_registry == null) return null;

            ItemDefinition def = _registry.Get<ItemDefinition>(ContentType.Item, id);
            if (def == null || !def.spellData.IsPopulated) return null;

            return new Spell(id, def.spellData, _host);
        }

        /// <summary>
        /// The tile query for the room the player is actually in — the same derivation
        /// <c>PlayerTelekinesisController.ResolveTileQuery</c> uses, and for the same reason: AS3's
        /// <c>loc.isLine</c> reads the <i>current</i> <c>loc</c>, which is swapped on every room
        /// transition, so a query captured once would freeze on the room the caster was built in.
        /// </summary>
        private ITileQueryService ResolveTileQuery()
        {
            RoomInstance room = ResolveRoom();
            if (room == null) return null;

            if (_derivedTileQuery == null || !ReferenceEquals(_derivedRoom, room))
            {
                _derivedRoom = room;
                _derivedTileQuery = new UnifiedTileQueryService(room);
            }

            return _derivedTileQuery;
        }

        // ── ISpellCaster — the oracle→port mapping, one member per line ──────────────────────────────
        //
        // Every member below is a read or a write of a public port field. There is no arithmetic and no
        // branching here on purpose: the rules live in SpellCastRules, which is proved offline, and this
        // is the only layer that knows which port member answers which AS3 read.

        /// <summary>
        /// AS3 <c>Spell.player</c> (<c>Spell.as:76-81</c>) — true when the owner is the player. This
        /// component only ever exists on the player, so it is a constant <c>true</c>. An NPC caster would
        /// need its own <see cref="ISpellCaster"/>, which is the point of the interface.
        /// </summary>
        bool ISpellCaster.IsPlayer => true;

        /// <inheritdoc/>
        int ISpellCaster.Rat => _rat;

        /// <summary>AS3 <c>World.w.pers.spellsPoss</c> (<c>Pers.as:423</c>).</summary>
        int ISpellCaster.SpellsPossible => _stats != null ? _stats.spellsPoss : 1;

        /// <inheritdoc/>
        bool ISpellCaster.AtkPossible => _atkPoss;

        /// <summary>
        /// AS3 <c>gg.invent.weapons[id].respect == 1</c> (<c>Spell.as:198</c>) — the spell's matching
        /// weapon is hidden. <c>1</c> is <see cref="WeaponRespect.Hidden"/>, which is the value the
        /// oracle's literal means (see the enum's own numbering).
        ///
        /// <para><b>False when there is no inventory or no such weapon</b>, which is the correct
        /// fallback: AS3 reaches this only for a weapon the player owns, and a missing row would throw
        /// there. The port's production state has no inventory at all, so the gate is currently inert —
        /// recorded, not silently different.</para>
        /// </summary>
        bool ISpellCaster.WeaponRespect(string spellId)
        {
            if (_inventory == null || string.IsNullOrEmpty(spellId)) return false;
            if (!_inventory.Weapons.TryGetValue(spellId, out GameWeaponInstance weapon) || weapon == null)
                return false;
            return weapon.Respect == WeaponRespect.Hidden;
        }

        /// <summary>AS3 <c>owner.mana</c> (<c>Unit.as:138</c>) — the regenerating budget.</summary>
        float ISpellCaster.Mana => _stats != null ? _stats.MagicMana : 0f;

        /// <summary>AS3 <c>World.w.pers.manaHP</c> (<c>Pers.as:141</c>) — the mana organ, not the budget.</summary>
        float ISpellCaster.ManaHp => _stats != null ? _stats.manaHp : 0f;

        /// <summary>AS3 <c>Pers.allDManaMult</c> (<c>Pers.as:227</c>, default 1).</summary>
        float ISpellCaster.AllDManaMult => _stats != null ? _stats.allDManaMult : 1f;

        /// <summary>
        /// AS3 <c>gg.pers.warlockDManaMult</c> (<c>Pers.as:323</c>, default 1). Read <b>only</b> at the
        /// spend, never in the check — see <see cref="SpellCastRules.ManaSpend"/>.
        /// </summary>
        float ISpellCaster.WarlockDManaMult => _stats != null ? _stats.warlockDManaMult : 1f;

        /// <summary>AS3 <c>Pers.spellDown</c> (<c>Pers.as:427</c>, default 1) — scales the cooldown.</summary>
        float ISpellCaster.SpellDown => _stats != null ? _stats.spellDown : 1f;

        /// <summary>AS3 <c>Unit.spellPower</c> (<c>Unit.as:316</c>, default 1).</summary>
        float ISpellCaster.SpellPower => _stats != null ? _stats.spellPower : 1f;

        /// <summary>AS3 <c>Pers.telePower</c> (<c>Pers.as:247</c>, default 1) — replaces the above for a player's tele spell.</summary>
        float ISpellCaster.TelePower => _stats != null ? _stats.telePower : 1f;

        /// <summary>
        /// Both halves of AS3 <c>UnitPlayer.manaSpell</c> (<c>:1710-1719</c>), forwarded to the port's
        /// existing <c>IManaSource.SpendMana</c> — the same seam the magic-weapon path already uses, so
        /// there is one mana-spend implementation rather than two. <see cref="LiveSpellHost"/> sends each
        /// half with a zero in the other, and a zero half is a no-op there.
        /// </summary>
        void ISpellCaster.SpendMana(float poolCost, float organCost)
        {
            if (_stats != null)
            {
                ((IManaSource)_stats).SpendMana(poolCost, organCost);
            }

            // AS3 `UnitPlayer.manaSpell` (`:1710-1719`): every successful player spell cast drops the
            // held telekinesis target. `Spell.as:283` reaches it after the effect succeeds; magic
            // weapons use the same spend path.
            Telekinesis?.Drop("manaSpell");
        }

        private PlayerTelekinesisController _telekinesis;

        /// <summary>The player's telekinesis controller on this GameObject, or null in a bare fixture.</summary>
        private PlayerTelekinesisController Telekinesis =>
            _telekinesis != null ? _telekinesis : (_telekinesis = GetComponent<PlayerTelekinesisController>());

        /// <summary>
        /// AS3 <c>owner.magicX</c> (<c>Unit.as:340</c>) — the horn/magic mount point, in <b>Unity
        /// units</b>.
        ///
        /// <para><b>Unity units, not pixels, and that is deliberate.</b> This is the same quantity
        /// <c>MagicWeaponController</c> assigns to <c>State.X</c> from the same mount
        /// (<c>WeaponMounts.MagicHoldPoint</c>), so the two magic paths agree on their space. The one
        /// consumer that needs pixels — the line-of-sight ray — converts at its own boundary; see
        /// <see cref="LiveSpellWorld.IsBlocked"/>.</para>
        /// </summary>
        float ISpellCaster.MagicX => _mounts != null ? _mounts.MagicHoldPoint.x : 0f;

        /// <inheritdoc cref="ISpellCaster.MagicX"/>
        float ISpellCaster.MagicY => _mounts != null ? _mounts.MagicHoldPoint.y : 0f;

        /// <summary>
        /// AS3 <c>owner.addEffect(id, value)</c> — forwarded to the port's existing
        /// <c>UnitStats.Effects.AddEffect</c>, which is where <c>sp_slow</c>'s <c>inhibitor</c> already
        /// lands. The duration/announce defaults are the port's own, which is the honest choice: AS3's
        /// <c>addEffect</c> overloads differ and the spell path passes only two arguments.
        /// </summary>
        void ISpellCaster.AddEffect(string effectId, float value)
        {
            _unitStats?.Effects.AddEffect(effectId, value);
        }

        /// <summary>AS3 <c>owner.shithp = value</c> (<c>Spell.as:314-318</c>).</summary>
        void ISpellCaster.SetShitHp(float value)
        {
            if (_unitStats != null) _unitStats.ShitHp = value;
        }

        /// <summary>AS3 <c>World.w.pers.alicornShitHP</c> (<c>Pers.as:467</c>, default 2000).</summary>
        float ISpellCaster.AlicornShitHp => _stats != null ? _stats.alicornShitHP : 2000f;

        /// <summary>
        /// AS3 <c>cast_blast</c> (<c>Spell.as:371-418</c>) — the <c>sp_blast</c> pulse, centred on the
        /// player's own feet.
        ///
        /// <para><b>The player's cast differs from the alicorn's in one line:</b>
        /// <c>if(this.owner.player) this.loc.budilo(X, Y, 500)</c> (<c>:406-409</c>), so
        /// <c>alertRoom</c> is <c>true</c> here and <c>false</c> from the alicorn reflex. A player's blast
        /// is heard; a monster's is not.</para>
        ///
        /// <para>The controller is resolved lazily and not cached: this component and the player's
        /// <c>UnitController</c> are both on the player root, and <c>GetComponent</c> here runs once per
        /// <c>sp_blast</c> cast — a spell with a 10-second cooldown — rather than per tick.</para>
        /// </summary>
        void ISpellCaster.ApplyRadialBlast(float radius, float damage, float power)
        {
            UnitController unit = GetComponent<UnitController>();
            if (unit == null)
            {
                Debug.LogWarning(
                    "[PlayerSpellCaster] sp_blast cast but no UnitController is on this GameObject, " +
                    "so the pulse has no centre and no room. Nothing moved.");
                return;
            }

            SpellBlastExecutor.Execute(unit, radius, damage, power, alertRoom: true);
        }

        /// <summary>
        /// AS3 <c>gg.t_cryst</c> (<c>UnitPlayer.as:147</c>). <b>Per-player state, not per-spell</b> — the
        /// second crystal cast inside the window is the one that sets <c>est = 2</c>, which is why it
        /// cannot live on <see cref="Spell"/>.
        /// </summary>
        int ISpellCaster.CrystalCooldown
        {
            get => _crystCooldown;
            set => _crystCooldown = value;
        }

        /// <summary>
        /// AS3 <c>cast_moon</c> (<c>Spell.as:428-440</c>) — forward to the player's companion manager.
        ///
        /// <para><b>Resolved lazily, not cached in a field.</b> <c>PlayerController.Awake</c> adds the
        /// companion, and Unity does not order that against this component's <c>Awake</c> — the same
        /// hazard <see cref="PFE.Systems.Inventory.PlayerInventory"/> documents. A one-shot
        /// <c>GetComponent</c> here would be a null field on an unlucky load order, presenting as
        /// "sp_moon does nothing".</para>
        /// </summary>
        void ISpellCaster.CastMoonPet()
        {
            var companion = GetComponentInParent<PFE.Entities.Pets.PetCompanion>();
            if (companion == null)
            {
                Debug.LogWarning("[PlayerSpellCaster] sp_moon cast but no PetCompanion is on the " +
                                 "player, so the moon could not be summoned.");
                return;
            }

            companion.CastMoon();
        }

        // ── The four late effects (Spell.as:299-483) ────────────────────────────────────────────────
        //
        // Every member below is the last hop: the rule lives in SpellEffectMath or in the executor it
        // names, and this class only resolves the live object the rule needs. The aim arrives in
        // **Unity units** (see ISpellCaster.MagicX), so each adapter converts at its own boundary.

        /// <summary>100 px per Unity unit — see <see cref="ISpellCaster.PixelsPerHostUnit"/>.</summary>
        float ISpellCaster.PixelsPerHostUnit => TileQueryConstants.UnitToPixel;

        /// <summary>
        /// AS3 <c>loc.levitOn</c> (<c>Location.as:203</c>) — <b>true unless the room authors
        /// <c>&lt;options levitoff/&gt;</c></b>. A missing room answers true, the oracle's default; a
        /// dash with no room has nowhere to go anyway.
        /// </summary>
        bool ISpellCaster.LevitationAllowed
        {
            get
            {
                RoomInstance room = ResolveRoom();
                return room == null || room.environment == null || !room.environment.levitationOff;
            }
        }

        /// <summary>AS3 <c>pers.bloodHP</c> — the blood organ's pool.</summary>
        float ISpellCaster.BloodHp => _stats != null ? _stats.bloodHp : 0f;

        /// <summary>
        /// AS3 <c>pers.bloodDamage(dam, Unit.D_BLEED)</c>. <c>ApplyBloodDamage</c> already applies the
        /// oracle's <c>×3 × organMult × random</c>, so this forwards the raw <c>dam</c> unchanged —
        /// exactly what the oracle passes.
        /// </summary>
        void ISpellCaster.DamageBlood(float amount)
        {
            if (_stats == null || amount <= 0f) return;
            _stats.ApplyBloodDamage(amount, (int)DamageType.Bleed);
        }

        /// <summary>
        /// AS3 <c>cast_kdash</c> (<c>Spell.as:335-369</c>) — the impulse is measured <b>from the
        /// caster's head to the aim</b> (<c>cy - Y + scY</c> in the oracle's y-down space), clamped to
        /// the row's speed, and added to the caster's velocity. <c>kdash_t</c> is armed so the motor
        /// holds the dash and ignores gravity for its duration.
        /// </summary>
        void ISpellCaster.ApplyDash(float targetX, float targetY, float damage, float power)
        {
            UnitController unit = GetComponent<UnitController>();
            if (unit == null)
            {
                Debug.LogWarning("[PlayerSpellCaster] sp_kdash cast but no UnitController is on this " +
                                 "GameObject, so the dash has no body. Nothing moved.");
                return;
            }

            float ppu = TileQueryConstants.UnitToPixel;
            Vector2 targetPx = new Vector2(targetX, targetY) * ppu;
            Vector2 feetPx = (Vector2)unit.transform.position * ppu;

            // AS3 `dx = cx - X; dy = cy - Y + scY`, with `Y` the feet and `+scY` moving the origin to
            // the HEAD (y-down). The port's y runs up, so the same origin is feet + scY and the delta
            // is `aim - head`.
            float dx = targetPx.x - feetPx.x;
            float dy = targetPx.y - feetPx.y - unit.SpriteSizePixels.y;

            float speed = SpellEffectMath.KdashSpeed(damage, power);
            float distance = Mathf.Sqrt(dx * dx + dy * dy);
            int frames = SpellEffectMath.KdashFrames(speed, distance);

            SpellEffectMath.ClampIncrement(ref dx, ref dy, speed);
            unit.ApplySpellDash(new Vector2(dx, dy), frames);
        }

        /// <summary>
        /// AS3 <c>cast_mwall</c> (<c>Spell.as:299-308</c>) — spawn a <c>mwall</c> below the aim with
        /// <paramref name="hp"/> health and the caster's faction.
        ///
        /// <para><b>The spawn goes through the room's view, not a raw <c>Instantiate</c>.</b>
        /// <c>RoomVisualController.SpawnUnitNow</c> is the port's <c>loc.createUnit</c>: it writes the
        /// record into <c>room.units</c> and rebuilds the view, so the wall is replicated and saved like
        /// any other unit. The faction copy is AS3's <c>_loc1_.fraction = owner.fraction</c>.</para>
        /// </summary>
        bool ISpellCaster.SpawnMagicWall(float targetX, float targetY, float hp)
        {
            RoomInstance room = ResolveRoom();
            RoomVisualController view = RoomVisualController.FindForRoom(room);
            if (room == null || view == null)
            {
                Debug.LogWarning("[PlayerSpellCaster] sp_mwall cast but the current room has no " +
                                 "RoomVisualController, so the wall could not be spawned.");
                return false;
            }

            var instance = new UnitInstance
            {
                entityId = PFE.Core.RuntimeEntityIdContext.AllocateRuntimeId().ToString(),
                unitId = "mwall",
                unitType = "mwall",
                isDead = false,
                maxHealth = hp,
                currentHealth = hp,
                hasRuntimeHealth = true,
                controllerId = string.Empty,
                attributes = new System.Collections.Generic.List<MapObjectAttributeData>(),
                facingDirection = 1,
                digger = 0,
            };

            // AS3 `createUnit("mwall", cx, cy + 60, …)` — 60 px toward the FLOOR. The oracle's y runs
            // down, so `+60` is `-60` in the port's y-up world.
            var world = new Vector3(
                targetX,
                targetY - SpellEffectMath.MagicWallDropPixels / TileQueryConstants.UnitToPixel,
                0f);

            if (!view.SpawnUnitNow(instance, world))
            {
                Debug.LogWarning("[PlayerSpellCaster] sp_mwall: SpawnUnitNow refused (no spawner or " +
                                 "no physical parent in the room). The cast is spent with no wall.");
                return false;
            }

            if (view.TryGetSpawnedUnit(instance, out GameObject spawned) && spawned != null &&
                spawned.TryGetComponent(out UnitController wall))
            {
                UnitController caster = GetComponent<UnitController>();
                if (caster != null) wall.SetRuntimeFaction(caster.Faction);
            }

            return true;
        }

        /// <summary>AS3 <c>cast_gwall</c> (<c>Spell.as:441-466</c>) — three ghost tiles around the aim.</summary>
        int ISpellCaster.PlaceGhostWalls(float targetX, float targetY, int seconds)
        {
            RoomInstance room = ResolveRoom();
            if (room == null) return 0;

            Vector2 worldPx = new Vector2(targetX, targetY) * TileQueryConstants.UnitToPixel;

            // The player's own body, so `testTile` can refuse a wall stamped into the caster. AS3 gets
            // this for free: `Location.addPlayer` puts the player in `loc.units` (`Location.as:345`),
            // which is the list `testTile` walks. The port's `room.units` is the spawner's record list
            // and has no player in it, so the body is handed over explicitly.
            UnitController unit = GetComponent<UnitController>();
            Vector2 selfPx = new Vector2(transform.position.x, transform.position.y)
                             * TileQueryConstants.UnitToPixel;

            return GhostWallPlacer.Place(
                room, worldPx, seconds,
                // `Emitter.emit("gwall", this.loc, …)` — the creation flash, per probe cell.
                onProbe: cell => unit?.EmitParticle(GhostWallPlacer.ParticleId, cell),
                playerWorldPixels: selfPx);
        }

        // ── Test / debug seams for the three fields the port has no producer for ─────────────────────
        //
        // Exposed as methods rather than public fields so the mapping above stays read-only where the
        // oracle reads. These are the hooks slices 5 (atkPoss) and the rat-potion effect will call.

        /// <summary>Sets AS3 <c>gg.rat</c>. Producer owed — see the field's remarks.</summary>
        public void SetRat(int rat)
        {
            _rat = rat;
            // AS3 `UnitPlayer.ratOn` (`:4008`) drops the held telekinetic target.
            if (rat > 0) Telekinesis?.Drop("ratOn");
        }

        /// <summary>Sets AS3 <c>gg.atkPoss</c>. Producer owed — see the field's remarks.</summary>
        public void SetAtkPossible(bool possible) => _atkPoss = possible;
    }
}
