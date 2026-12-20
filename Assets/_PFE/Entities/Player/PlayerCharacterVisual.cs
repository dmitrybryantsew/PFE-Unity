using System;
using PFE.Character;
using PFE.Character.Animation;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Sim.Units;
using PFE.Systems.Magic;
using R3;
using UnityEngine;

namespace PFE.Entities.Player
{
    /// <summary>
    /// Bootstraps the CharacterQuadAssembler on the player GameObject at game-scene start.
    ///
    /// Reads CharacterAppearance from GameBootData (set by the main-menu new-game flow)
    /// and calls assembler.Setup() so the player looks correct from frame 1.
    ///
    /// Also provides runtime API for equipping armor and granting wings (potion effect).
    ///
    /// <para><b>Armour is driven from <c>UnitStats</c>, not called by hand.</b> <see cref="Start"/>
    /// resolves the <c>PlayerController</c> and binds <see cref="UnitStats.ArmourId"/>, so equipping,
    /// unequipping, swapping and breaking armour all update the sprite with no call site to remember.
    /// Before this existed, <see cref="SetArmor"/> had exactly one caller — an Editor preview tool —
    /// so armour could be equipped in the data layer while the character never changed.</para>
    ///
    /// Execution order -150: runs in Awake before CharacterAnimationDriver.Start() (-50).
    ///
    /// Setup (add to the player GameObject):
    ///   1. Assign _definition  → PlayerAnimationDefinition asset
    ///   2. Assign _styleData   → PlayerStyleData asset
    ///   3. CharacterQuadAssembler is found automatically via RequireComponent.
    /// </summary>
    [DefaultExecutionOrder(-150)]
    [RequireComponent(typeof(CharacterQuadAssembler))]
    [DisallowMultipleComponent]
    public sealed class PlayerCharacterVisual : MonoBehaviour
    {
        [Header("Animation assets")]
        [SerializeField] internal CharacterAnimationDefinition _definition;
        [SerializeField] internal CharacterStyleData           _styleData;

        [Header("Armour binding")]
        [Tooltip("Auto-resolved from this GameObject or a parent when left empty.")]
        [SerializeField] PlayerController _player;

        CharacterQuadAssembler _assembler;
        CharacterVisualContext   _context = CharacterVisualContext.Default;

        /// <summary>
        /// An appearance pushed in from outside (the player's character, a loaded save) that must win
        /// over the boot hand-off.
        ///
        /// <para><b>Why it is held instead of only being written to the assembler.</b>
        /// <c>CharacterQuadAssembler.Setup</c> assigns its own <c>_appearance</c> unconditionally, so a
        /// push that lands <i>before</i> this component's <c>Awake</c> would be overwritten a frame
        /// later and the character would silently revert. Keeping the value here makes the push
        /// order-independent, which is what lets a spawner hand the character over at any point in the
        /// load sequence.</para>
        /// </summary>
        CharacterAppearance _appearanceOverride;

        UnitStats _stats;
        CompositeDisposable _disposables;

        /// <summary>Stops <c>Start</c> rebinding a stats source that was already bound explicitly.</summary>
        bool _bound;

        /// <summary>
        /// The last shield visibility this view pushed, so <see cref="Update"/> can tell a rise from a
        /// fall. Held here rather than read back off the context because the context is a struct copied
        /// into the assembler — reading it back would report the assembler's state, not this view's last
        /// decision.
        /// </summary>
        bool _shieldVisible;

        /// <summary>
        /// The last wing visibility this view pushed — the same rise/fall memo as
        /// <see cref="_shieldVisible"/>, for the same reason (the context is a struct copied into the
        /// assembler, so reading it back reports the assembler's state rather than this view's last
        /// decision).
        /// </summary>
        bool _wingsVisible;

        /// <summary>
        /// Whether the Alicorn Armor's art set is forced on — <c>World.w.alicorn</c>'s visual half
        /// (<c>Obj.as:81</c>). Kept here rather than read from a provider because
        /// <see cref="ApplyArmour"/> is the only method that decides which armour set is drawn, and it
        /// must be re-runnable from <see cref="SetAlicornArmour"/> at the moment the armour is granted.
        /// </summary>
        bool _alicornArmour;

        /// <summary>
        /// The opacity this view last pushed, so the stealth edge is a comparison rather than a
        /// per-frame context rebuild. 1 = opaque, <see cref="StealthAlpha"/> = cloaked.
        /// </summary>
        float _stealthAlpha = 1f;

        /// <summary>
        /// The <c>f_shad</c> state this view last pushed, so the shadow edge is a comparison rather
        /// than a per-frame context rebuild. See <see cref="UpdateShadowForm"/>.
        /// </summary>
        bool _shadowForm;

        /// <summary>
        /// AS3's cloaked body opacity — <c>vis.alpha = 0.5</c> (<c>UnitPlayer.as:4133</c>), a literal
        /// in the oracle and therefore a literal here.
        /// </summary>
        const float StealthAlpha = 0.5f;

        /// <summary>
        /// Levitation source for the horn aura. Resolved lazily and allowed to be null: a player rig
        /// without a locomotion controller still draws, it just never reaches the aura's 100 state.
        /// </summary>
        PlayerLocomotionController _locomotion;
        bool _locomotionResolved;

        /// <summary>Telekinesis source for the horn aura's held-mass target. Lazy; null is legal.</summary>
        PlayerTelekinesisController _telekinesis;
        bool _telekinesisResolved;

        /// <summary>
        /// The aura's current charge, 0..100 — AS3 <c>aMC</c> (<c>UnitPlayer.as:287</c>, which
        /// initialises it to 50 so the glow fades <i>in</i> at spawn rather than snapping). Ramped
        /// here rather than in the renderer so the renderer stays a thing that draws a number.
        /// </summary>
        float _hornAuraLevel = HornAura.LevelWeaponDrawn;

        // ── Unity lifecycle ──────────────────────────────────────────────────

        void Awake()
        {
            _assembler = GetComponent<CharacterQuadAssembler>();

            if (_definition == null || _styleData == null)
            {
                Debug.LogError(
                    "[PlayerCharacterVisual] _definition or _styleData not assigned. " +
                    "Drag the PlayerAnimationDefinition and PlayerStyleData assets in the Inspector.",
                    this);
                return;
            }

            // Read appearance from the new-game boot data (set in main menu).
            // PeekPendingNewGame does NOT consume the settings — the game-scene bootstrapper
            // (or save system) is responsible for consuming them.
            //
            // A character pushed in from outside wins over the hand-off: PlayerController owns who is
            // being played (the menu's settings are only the seed for the first character, and a
            // loaded save must beat them), and this component runs before the controller's Awake.
            CharacterAppearance appearance =
                _appearanceOverride
                ?? GameBootData.PeekPendingNewGame()?.appearance
                ?? CharacterAppearance.CreateDefault();

            _assembler.Setup(_definition, _styleData, appearance, _context);
        }

        // Bound in Start, not Awake, deliberately: this component runs at -150, but PlayerController
        // has no execution order and creates its UnitStats in its own Awake (order 0). Binding from
        // Awake here would read a null Stats on every scene load.
        void Start()
        {
            if (_bound)
            {
                return;
            }

            if (_player == null)
            {
                _player = GetComponentInParent<PlayerController>();
            }

            if (_player == null || _player.Stats == null)
            {
                Debug.LogWarning(
                    "[PlayerCharacterVisual] No PlayerController/UnitStats found, so equipped armour " +
                    "will not show on the character. Equipping and damage still work; only the sprite " +
                    "is affected.", this);
                return;
            }

            BindToStats(_player.Stats);
        }

        void OnDestroy() => _disposables?.Dispose();

        /// <summary>
        /// Drives the shield graphic off <c>shithp</c> — AS3 <c>UnitPlayer.as:4916-4924</c>.
        ///
        /// <para><b>Polled, not subscribed, and that is the oracle's shape rather than laziness.</b>
        /// <c>shithp</c> is a plain field on <see cref="UnitStats"/>, not a <c>ReactiveProperty</c>:
        /// three of its four producers are <i>not</i> the spell system (four bosses set it directly), so
        /// there is no single write to hook. AS3 reads it every frame in the player's vis update, and so
        /// does this — a view may poll; the sim may not.</para>
        ///
        /// <para>Only the two edges are pushed into the context. Pushing the level every frame would
        /// rebuild the sprite composition 60 times a second for a value that changes on a cast and on a
        /// break.</para>
        /// </summary>
        void Update()
        {
            if (_stats == null) return;

            float shitHp = _stats.ShitHp;

            if (SpellShield.ShouldShow(shitHp, _shieldVisible))
            {
                SetShieldVisible(true);
            }
            else if (SpellShield.ShouldHide(shitHp, _shieldVisible))
            {
                SetShieldVisible(false);
            }

            UpdateHornAura();
            UpdateWings();
            UpdateStealthAlpha();
            UpdateShadowForm();
        }

        /// <summary>
        /// The cloak's opacity — AS3 <c>UnitPlayer.as:4127-4138</c>:
        /// <c>if(f_stealth) { filters.push(stealthFilter); vis.alpha = 0.5; } else vis.alpha = 1;</c>,
        /// with <c>f_stealth = stealthMult &lt; 1</c> (<c>:1070</c>).
        ///
        /// <para><b>This is what <c>potion_shadow</c> and the <c>stealth</c> field effect look
        /// like.</b> Before this, the port had <see cref="SetTransparent"/> — an all-or-nothing flag
        /// with no callers — so a cloaked player was either fully drawn or fully gone, and the shadow
        /// potion drew nothing at all. AS3 dims to half and keeps the player visible to
        /// <i>themselves</i>, which is the only way stealth is playable.</para>
        ///
        /// <para><b>The blur is not reproduced.</b> The oracle also pushes
        /// <c>BlurFilter(3,3)</c> (<c>:4129</c>, constructed at <c>:374</c>). The port draws the
        /// character as one mesh with one vertex-coloured material, so a blur is a shader change
        /// rather than a filter assignment — a different piece of work from this one, and inventing a
        /// half-blur would be worse than the honest dim. Recorded here rather than silently
        /// dropped.</para>
        /// </summary>
        void UpdateStealthAlpha()
        {
            var stats = _player != null ? _player.CharacterStats : null;
            if (stats == null)
            {
                return;
            }

            // `stealthMult < 1` is the oracle's own test — a STRICT comparison, so the default 1 is
            // fully opaque and only a real concealment value dims. potion_shadow writes 0.01.
            float wanted = stats.stealthMult < 1f ? StealthAlpha : 1f;
            if (Mathf.Approximately(wanted, _stealthAlpha))
            {
                return;
            }

            _stealthAlpha = wanted;
            _context.alpha = wanted;
            PushContext();
        }

        /// <summary>
        /// Push AS3's <c>f_shad</c> — the <c>potion_shadow</c> silhouette (<c>Effect.as:260</c>/
        /// <c>:360</c>, consumed at <c>UnitPlayer.as:4119-4122</c>).
        ///
        /// <para><b>Derived from the live effect set, not stored.</b> The oracle keeps a mutable
        /// <c>f_shad</c> and must clear it in <c>visDeEff</c>; a missed clear leaves the player
        /// permanently silhouetted. <c>ActiveEffectSet</c> already knows what is live, so the flag is
        /// read back each time the set could have changed rather than remembered.</para>
        ///
        /// <para><b>Why the id walk instead of a list.</b> <see cref="ShadowFormRules.IsShadowForm"/>
        /// takes ids, and the port's effects carry an <c>Id</c>; looping the live list with
        /// <see cref="ShadowFormRules.IsShadowFormId"/> keeps this per-frame check allocation-free.
        /// Only the two edges push, because pushing every frame rebuilds the sprite composition.</para>
        /// </summary>
        void UpdateShadowForm()
        {
            var stats = _player != null ? _player.Stats : null;
            if (stats == null)
            {
                return;
            }

            var effects = stats.Effects.Effects;
            bool wants = false;
            for (int i = 0; i < effects.Count; i++)
            {
                if (ShadowFormRules.IsShadowFormId(effects[i].Id))
                {
                    wants = true;
                    break;
                }
            }

            if (wants == _shadowForm)
            {
                return;
            }

            _shadowForm = wants;
            _context.shadowForm = wants;
            PushContext();
        }

        /// <summary>
        /// Show or hide the wing parts off <c>pers.ableFly</c> — AS3 <c>UnitPlayer.as:4853-4915</c>.
        ///
        /// <para><b>The oracle's gate is <c>ableFly</c>, not <c>isFly</c>.</b> A player who drinks
        /// <c>potion_fly</c> grows wings for the whole 120 seconds and only the <i>flap</i> follows
        /// the flight toggle: <c>:4882-4892</c> plays the wing clip when <c>isFly &amp;&amp; !stay</c>
        /// and parks it on frame 1 otherwise. The port draws a static wing part — the flap needs a
        /// two-frame clip the character atlas does not carry — so this method drives the visibility
        /// half only, which is the half that makes the potion visible at all.</para>
        ///
        /// <para><b>Polled, like the shield and the horn.</b> <c>ableFly</c> is a plain field on
        /// <c>CharacterStats</c> whose only writers are the effect replay and
        /// <c>Pers.defaultParams</c>, so there is no single write to subscribe to. Only the two edges
        /// are pushed, because pushing every frame would rebuild the sprite composition 60 times a
        /// second.</para>
        /// </summary>
        void UpdateWings()
        {
            var stats = _player != null ? _player.CharacterStats : null;
            if (stats == null)
            {
                return;
            }

            bool wants = stats.ableFly > 0;
            if (wants == _wingsVisible)
            {
                return;
            }

            _wingsVisible = wants;
            SetWingsVisible(wants);
        }

        /// <summary>
        /// Walks the horn's glow toward its target — AS3 <c>aMC</c> chasing <c>aMagic</c>
        /// (<c>UnitPlayer.as:1478-1486</c>), written out at <c>:4851-4852</c> as
        /// <c>alpha = aMC / 100</c>. See <see cref="HornAura"/> for the whole rule.
        ///
        /// <para><b>All three states are wired.</b> Holding a telekinetic target gives 50 and a
        /// heavy target (<c>massa &gt;= 1</c>) or levitation gives 100 (<c>:1232-1238, :1284</c>);
        /// an incapacitated player (<c>sost &gt; 1</c>) forces 0 (<c>:1286-1289</c>). The ramp scales
        /// with <c>Time.deltaTime * 30</c>, so it is not frame-rate dependent.</para>
        ///
        /// <para><b>Polled, like the shield.</b> Locomotion and telekinesis are plain components that
        /// own their updates, and the ramp has to run every frame anyway — so there is no edge to
        /// subscribe to.</para>
        /// </summary>
        void UpdateHornAura()
        {
            if (_assembler == null)
            {
                return;
            }

            if (!_locomotionResolved)
            {
                _locomotionResolved = true;
                _locomotion = GetComponentInParent<PlayerLocomotionController>();
            }

            if (!_telekinesisResolved)
            {
                _telekinesisResolved = true;
                _telekinesis = _player != null
                    ? _player.Telekinesis
                    : GetComponentInParent<PlayerTelekinesisController>();
            }

            bool levitating = _locomotion != null && _locomotion.IsLevitating;
            bool incapacitated = (_player != null && _player.IsDowned) ||
                                 (_stats != null && _stats.CurrentHp.Value <= 0f);

            bool holding = _telekinesis != null && _telekinesis.IsHoldingObject;
            float heldMassa = 0f;
            if (_telekinesis != null)
            {
                if (_telekinesis.HeldObject != null)
                {
                    heldMassa = _telekinesis.HeldObject.GetAs3Massa();
                }
                else if (_telekinesis.HeldUnit != null)
                {
                    heldMassa = _telekinesis.HeldUnit.Mass;
                }
                else if (_telekinesis.HeldLoot != null)
                {
                    heldMassa = _telekinesis.HeldLoot.GetAs3Massa();
                }
                else if (_telekinesis.HeldThrown != null)
                {
                    heldMassa = _telekinesis.HeldThrown.GetAs3Massa();
                }
            }

            float target = HornAura.ResolveTarget(incapacitated, levitating, holding, heldMassa);

            float next = HornAura.StepLevel(_hornAuraLevel, target, Time.deltaTime);
            if (Mathf.Approximately(next, _hornAuraLevel))
            {
                return;
            }

            _hornAuraLevel = next;
            _assembler.HornAuraLevel = next;
        }

        // ── Public runtime API ───────────────────────────────────────────────

        /// <summary>
        /// Drive the armour sprite from a stats source — the port of AS3
        /// <c>UnitPlayer.changeArmor()</c>'s visual half, which writes <c>Appear.ggArmorId</c> and
        /// <c>Appear.hideMane</c> and then calls <c>refreshVis()</c> (<c>UnitPlayer.as:3809-3819</c>).
        ///
        /// <para>Subscribes to <see cref="UnitStats.ArmourId"/> rather than
        /// <see cref="UnitStats.HasArmour"/> because a swap between two armours leaves a bool
        /// unchanged and would raise no notification. <c>ReactiveProperty</c> replays on subscribe,
        /// so armour equipped before the bind is picked up without a separate initial read.</para>
        /// </summary>
        public void BindToStats(UnitStats stats)
        {
            if (stats == null) throw new ArgumentNullException(nameof(stats));

            // Replace, don't accumulate — the HUD views' rule, and the same leak applies here.
            _disposables?.Dispose();
            _disposables = new CompositeDisposable();

            _stats = stats;
            _bound = true;

            stats.ArmourId.Subscribe(_ => ApplyArmour()).AddTo(_disposables);
        }

        /// <summary>
        /// Push the currently-equipped armour onto the sprite. Reads <c>ArmourItem</c> rather than
        /// taking it as a parameter because it is the source of truth for
        /// <see cref="IArmourItem.HideMane"/>, and it is already consistent with
        /// <see cref="UnitStats.ArmourId"/> by the time the notification arrives — both are written
        /// in <c>UnitStats.SetArmour</c>.
        /// </summary>
        void ApplyArmour()
        {
            string id = _stats != null ? _stats.ArmourId.CurrentValue : string.Empty;
            IArmourItem item = _stats != null ? _stats.ArmourItem : null;

            // AS3 picks the sprite's armour id by precedence, not from the worn slot alone
            // (Obj.as:75-90): pip preview, then the armour bench, then `World.w.alicorn` → "ali",
            // and only then the equipped id. The alicorn branch is the one that matters here because
            // `alicornOn` deliberately empties the slot (`changeArmor("")`), so without this override
            // the endgame armour — the whole point of the last sequence — renders as no armour at all.
            if (_alicornArmour)
            {
                id = PFE.Sim.RPG.AlicornArmorRules.ArmorVisualId;
            }

            SetArmor(id);

            // A broken plate arrives here as empty id + null item, because UnitStats.ApplyDamage
            // unequips on break — which is how the sprite comes off, the job AS3 gives
            // changeArmor("off") inside Armor.damage() (Armor.as:331-334).
            SetHideMane(item != null && item.HideMane);
        }

        /// <summary>
        /// Draw the Alicorn Armor's art on or off, independently of the worn slot —
        /// <c>Obj.as:81</c>'s <c>if(World.w.alicorn) aid = "ali"</c>.
        ///
        /// <para><b>Why a flag here rather than a provider read.</b> The visual must re-render at the
        /// exact moment the armour is granted, and <see cref="ApplyArmour"/> only runs when
        /// <c>UnitStats.ArmourId</c> changes. The alicorn sequence changes that id too (it empties it),
        /// but it also has to work on a save load, where the slot was <i>already</i> empty and no
        /// notification fires. An explicit setter covers both, and keeps the precedence rule in the one
        /// method that already owns "which armour set is drawn".</para>
        /// </summary>
        public void SetAlicornArmour(bool on)
        {
            if (_alicornArmour == on) return;
            _alicornArmour = on;
            ApplyArmour();
        }

        /// <summary>
        /// Replace the player's visual appearance (e.g. after loading a save, or when the character is
        /// established by <c>PlayerController.ApplyCharacter</c>).
        ///
        /// <para>Safe to call before <c>Awake</c> — an inactive or not-yet-awoken rig would otherwise
        /// dereference a null assembler — and safe to call before the rig is assembled, because the
        /// value is remembered and <c>Setup</c> reads it.</para>
        /// </summary>
        public void ApplyAppearance(CharacterAppearance appearance)
        {
            if (appearance == null) return;

            _appearanceOverride = appearance.Clone();

            if (_assembler == null)
            {
                _assembler = GetComponent<CharacterQuadAssembler>();
            }

            if (_assembler == null) return;

            // Stored by the assembler when it is not assembled yet, re-drawn when it is.
            _assembler.Appearance = appearance.Clone();
        }

        /// <summary>
        /// Force the horn aura's charge, 0..100 — see <see cref="HornAura"/>.
        ///
        /// <para>Exists because <see cref="UpdateHornAura"/> can only reach two of the original's
        /// three states: levitation (100) and nothing (0). The third, "a weapon whose <c>vis</c> is
        /// visible is drawn" (50), needs a signal the port does not have yet, so until it does this is
        /// the seam a caller can drive instead of the rule being invented here.</para>
        /// </summary>
        public void SetHornAuraLevel(float level)
        {
            _hornAuraLevel = Mathf.Clamp(level, HornAura.LevelIdle, HornAura.LevelMax);
            if (_assembler != null)
            {
                _assembler.HornAuraLevel = _hornAuraLevel;
            }
        }

        /// <summary>Equip or unequip an armor set by its ID.</summary>
        public void SetArmor(string armorId)
        {
            _context.armorId = armorId ?? string.Empty;
            PushContext();
        }

        /// <summary>
        /// Grant or revoke the wing-flight ability.
        /// Wings are acquired in-game via a potion — not part of base appearance.
        /// </summary>
        public void SetWingsVisible(bool visible)
        {
            _context.showWings = visible;
            PushContext();
        }

        /// <summary>Hide or show the mane (e.g. certain helmets hide it).</summary>
        public void SetHideMane(bool hide)
        {
            _context.hideMane = hide;
            PushContext();
        }

        /// <summary>
        /// Show or hide the spell shield — AS3's <c>vis.shit.visible</c> plus its
        /// <c>gotoAndPlay(1)</c>/<c>gotoAndStop(1)</c>.
        ///
        /// <para>Called from <see cref="Update"/> on the two edges
        /// <see cref="SpellShield.ShouldShow"/>/<see cref="SpellShield.ShouldHide"/> decide, so the
        /// rule stays in the tested class and this method stays a setter. Pushing the context is the
        /// whole of its job: <c>vis.shit</c> is an <b>overlay clip</b>, not a body part, and
        /// <see cref="CharacterQuadAssembler"/> owns that clip's playhead — it restarts on the rise
        /// edge and resets on the fall edge, which is exactly <c>gotoAndPlay(1)</c>/<c>gotoAndStop(1)</c>.
        /// So nothing here advances frames, and nothing here needs to.</para>
        /// </summary>
        public void SetShieldVisible(bool visible)
        {
            _shieldVisible = visible;
            _context.showShield = visible;
            PushContext();
        }

        /// <summary>Make the character fully transparent (e.g. stealth effect).</summary>
        public void SetTransparent(bool transparent)
        {
            _context.transparent = transparent;
            PushContext();
        }

        /// <summary>
        /// Record the change on the context and hand it to the assembler. The context is written even
        /// when the assembler is missing, and the null guard matters: <see cref="Awake"/> returns
        /// early — after logging an error — when the animation assets are unassigned, and these
        /// setters are reachable from <see cref="BindToStats"/> before anyone notices.
        /// </summary>
        void PushContext()
        {
            if (_assembler != null)
            {
                _assembler.VisualContext = _context;
            }
        }
    }
}
