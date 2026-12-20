using UnityEngine;
using UnityEngine.InputSystem;
using System;
using R3;
using MessagePipe;
using PFE.Core;
using PFE.Core.Messages;


namespace PFE.Core.Input
{
    /// <summary>
    /// Input system wrapper using Unity's new Input System.
    /// Replaces Ctr.as from ActionScript which used Keyboard.KEY polling.
    /// Uses Reactive Properties (R3) for UI binding and MessagePipe for gameplay logic.
    ///
    /// Advantages over original AS3:
    /// - No more manual key polling every frame
    /// - Automatic rebinding support
    /// - Works with gamepad, keyboard, mouse simultaneously
    /// - Reactive properties for UI (no Update() loops needed)
    /// - MessagePipe for decoupled event communication
    /// </summary>
    public class InputReader : IDisposable
    {
        private InputActionMap _gameplayMap;

        // Actions
        public InputAction Move { get; private set; }
        public InputAction Jump { get; private set; }
        public InputAction Attack { get; private set; }
        public InputAction Interact { get; private set; }
        public InputAction Dash { get; private set; }
        public InputAction Teleport { get; private set; }
        public InputAction Reload { get; private set; }

        // Save/load. These are polled by SaveHotkeys rather than published as messages: saving is
        // not gameplay state, so it has no business on the sim's message bus.
        public InputAction QuickSave { get; private set; }
        public InputAction QuickLoad { get; private set; }

        // ---- Spells (AS3 Ctr.as:24-25, :62-65) ----

        /// <summary>
        /// <c>C</c> — AS3 <c>keyDef</c>: the <b>supportive-spell</b> cast button
        /// (<c>UnitPlayer.as:2226-2247</c>). Held, and the consumer writes the held state back when the
        /// cast clears it — see <see cref="SpellCastMessage"/>.
        /// </summary>
        public InputAction Defend { get; private set; }

        /// <summary>
        /// <c>T</c> — AS3 <c>keyMagic</c>: the assault <b>magic-weapon</b> button
        /// (<c>UnitPlayer.as:2207-2223</c>). A different button from <see cref="Defend"/> on purpose.
        /// </summary>
        public InputAction MagicWeapon { get; private set; }

        /// <summary>
        /// <c>G</c> — AS3 <c>keyGrenad</c>: throws the player's <c>throwWeapon</c>
        /// (<c>UnitPlayer.as:2188-2204</c>, key default at <c>Ctr.as:25</c>). A separate slot from the
        /// weapon in hand, which is why it needs its own button. See <see cref="GrenadeMessage"/>.
        /// </summary>
        public InputAction Grenade { get; private set; }

        /// <summary>
        /// <c>F</c> — AS3 <c>keyPunch</c>: the bare-hoof strike (<c>UnitPlayer.as:2377-2385</c>, key
        /// default at <c>Ctr.as:23</c>). Separate from <see cref="Attack"/> because AS3 keeps the
        /// punch weapon <i>alongside</i> whatever is in hand: you can hoof something with a rifle
        /// equipped. See <see cref="PunchMessage"/>.
        /// </summary>
        public InputAction Punch { get; private set; }

        /// <summary>
        /// The four favourite-spell slots — AS3 <c>keySpell1..4</c>. Slots 1-2 default to <c>Z</c>/<c>X</c>;
        /// slots 3-4 are <b>unbound</b>, exactly as in the oracle (<c>Ctr.as:64-65</c>).
        /// </summary>
        public InputAction[] SpellHotkeys { get; private set; }

        /// <summary>Number of favourite-spell slots — AS3 <c>World.kolQS</c> (<c>World.as:62</c>).</summary>
        public const int SpellHotkeySlots = 4;

        // ---- PipBuck device hotkeys (AS3 Ctr.as:32-42) ----
        //
        // Seven actions, polled rather than published as messages. The PipBuck is interface state,
        // not simulation state: it has no business on the sim's message bus, and it must be readable
        // while the world is suspended — which is exactly when a published message would already have
        // been dropped. Same reasoning as QuickSave/QuickLoad above.
        //
        // The defaults are the Oracle's own keys, and three of the seven are NOT what a player would
        // guess:
        //   * `PipMedicine` is L and opens the character sheet's sub-page 5 (self-treatment), NOT a
        //     medical page — `World.as:1353-1359` maps it to `pip.onoff(1,5)`. There is no hotkey for
        //     page 6; that page is the doctor NPC's contextual modal.
        //   * `PipQuests` is J and opens info sub-page 2, and `PipMap` is M opening sub-page 1
        //     (`World.as:1361-1376`).
        //   * `PipStatus` (O) and `PipSkills` (K) both open page 1, at sub-pages 1 and 2.

        /// <summary><c>Tab</c> — AS3 <c>keyPip</c>: toggle the device (<c>World.as:1321-1329</c>).</summary>
        public InputAction PipToggle { get; private set; }

        /// <summary><c>I</c> — AS3 <c>keyInvent</c>: inventory, page 2 (<c>World.as:1331-1339</c>).</summary>
        public InputAction PipInventory { get; private set; }

        /// <summary><c>O</c> — AS3 <c>keyStatus</c>: character sheet, page 1 sub-page 1.</summary>
        public InputAction PipStatus { get; private set; }

        /// <summary><c>K</c> — AS3 <c>keySkills</c>: character sheet, page 1 sub-page 2 (skills).</summary>
        public InputAction PipSkills { get; private set; }

        /// <summary>
        /// <c>L</c> — AS3 <c>keyMed</c>: character sheet, page 1 <b>sub-page 5</b> (self-treatment).
        /// <b>Not</b> page 6 — see the block comment above.
        /// </summary>
        public InputAction PipMedicine { get; private set; }

        /// <summary><c>M</c> — AS3 <c>keyMap</c>: info page 3 sub-page 1 (local map).</summary>
        public InputAction PipMap { get; private set; }

        /// <summary><c>J</c> — AS3 <c>keyQuest</c>: info page 3 <b>sub-page 2</b> (quest log).</summary>
        public InputAction PipQuests { get; private set; }

        /// <summary>
        /// <c>V</c> or the middle mouse button — AS3 <c>keySats</c>
        /// (<c>Ctr.as:34</c>: <c>def={Keyboard.V} alt='mmb'</c>): toggle S.A.T.S.
        /// (<c>World.as:1377-1384</c>).
        ///
        /// <para><b>Not gated here, gated at the consumer.</b> The Oracle's gate is a condition on the
        /// handler — <c>ggControl &amp;&amp; !pip.active &amp;&amp; gg &amp;&amp; gg.pipOff &lt;= 0 &amp;&amp;
        /// !catPause</c> — not on the key. Putting it on the action would make an EMP'd PipBuck unable
        /// to re-enable its own lockout, and would hide from the mode the fact that it was asked for.</para>
        /// </summary>
        public InputAction SatsToggle { get; private set; }

        // Reactive Properties (for UI binding with R3)
        public readonly ReactiveProperty<Vector2> MoveInput = new(Vector2.zero);
        public readonly ReactiveProperty<bool> IsJumping = new(false);
        public readonly ReactiveProperty<bool> IsAttacking = new(false);
        public readonly ReactiveProperty<bool> IsDashing = new(false);

        /// <summary>
        /// Whether the Def key is down. Exposed for the HUD's spell indicator the way
        /// <see cref="IsAttacking"/> is for the weapon readout — the gameplay path is the message.
        /// </summary>
        public readonly ReactiveProperty<bool> IsDefending = new(false);

        // MessagePipe Publishers (for gameplay logic)
        private readonly IPublisher<JumpMessage> _jumpPublisher;
        private readonly IPublisher<AttackMessage> _attackPublisher;
        private readonly IPublisher<InteractMessage> _interactPublisher;
        private readonly IPublisher<DashMessage> _dashPublisher;
        private readonly IPublisher<TeleportMessage> _teleportPublisher;
        private readonly IPublisher<ReloadMessage> _reloadPublisher;
        private readonly IPublisher<SpellCastMessage> _spellCastPublisher;
        private readonly IPublisher<MagicWeaponMessage> _magicWeaponPublisher;
        private readonly IPublisher<GrenadeMessage> _grenadePublisher;
        private readonly IPublisher<PunchMessage> _punchPublisher;
        private readonly IPublisher<SpellHotkeyMessage> _spellHotkeyPublisher;
        private readonly PfeDebugSettings _debugSettings;

        // Constructor with dependency injection for MessagePipe publishers
        public InputReader(
            IPublisher<JumpMessage> jumpPublisher,
            IPublisher<AttackMessage> attackPublisher,
            IPublisher<InteractMessage> interactPublisher,
            IPublisher<DashMessage> dashPublisher,
            IPublisher<TeleportMessage> teleportPublisher,
            IPublisher<ReloadMessage> reloadPublisher,
            IPublisher<SpellCastMessage> spellCastPublisher,
            IPublisher<MagicWeaponMessage> magicWeaponPublisher,
            IPublisher<GrenadeMessage> grenadePublisher,
            IPublisher<PunchMessage> punchPublisher,
            IPublisher<SpellHotkeyMessage> spellHotkeyPublisher,
            PfeDebugSettings debugSettings,
            PfeInputSettings settings = null)
        {
            _jumpPublisher = jumpPublisher;
            _attackPublisher = attackPublisher;
            _interactPublisher = interactPublisher;
            _dashPublisher = dashPublisher;
            _teleportPublisher = teleportPublisher;
            _reloadPublisher = reloadPublisher;
            _spellCastPublisher = spellCastPublisher;
            _magicWeaponPublisher = magicWeaponPublisher;
            _grenadePublisher = grenadePublisher;
            _punchPublisher = punchPublisher;
            _spellHotkeyPublisher = spellHotkeyPublisher;
            _debugSettings = debugSettings;

            _gameplayMap = new InputActionMap("Gameplay");

            BuildBindings(settings);
            SetupEventSubscriptions();
            _gameplayMap.Enable();
        }

        private void BuildBindings(PfeInputSettings s)
        {
            var m = s?.move;

            // Movement: WASD + Arrow keys + Gamepad left stick
            Move = _gameplayMap.AddAction("Move", InputActionType.Value);
            Move.AddCompositeBinding("2DVector")
                .With("Up",    m?.kbUp    ?? "<Keyboard>/w")
                .With("Down",  m?.kbDown  ?? "<Keyboard>/s")
                .With("Left",  m?.kbLeft  ?? "<Keyboard>/a")
                .With("Right", m?.kbRight ?? "<Keyboard>/d");
            Move.AddCompositeBinding("2DVector")
                .With("Up",    m?.altUp    ?? "<Keyboard>/upArrow")
                .With("Down",  m?.altDown  ?? "<Keyboard>/downArrow")
                .With("Left",  m?.altLeft  ?? "<Keyboard>/leftArrow")
                .With("Right", m?.altRight ?? "<Keyboard>/rightArrow");
            Move.AddCompositeBinding("2DVector")
                .With("Up",    "<Gamepad>/leftStick/up")
                .With("Down",  "<Gamepad>/leftStick/down")
                .With("Left",  "<Gamepad>/leftStick/left")
                .With("Right", "<Gamepad>/leftStick/right");

            // Single-button actions
            Jump = BuildButtonAction("Jump", s?.jump,
                "<Keyboard>/space", "<Keyboard>/ctrl", "<Gamepad>/buttonSouth");

            Attack = BuildButtonAction("Attack", s?.attack,
                "<Mouse>/leftButton", "", "<Gamepad>/buttonRightShoulder");

            Interact = BuildButtonAction("Interact", s?.interact,
                "<Keyboard>/e", "", "<Gamepad>/buttonWest");

            Dash = BuildButtonAction("Dash", s?.dash,
                "<Keyboard>/leftShift", "", "<Gamepad>/buttonEast");

            // AS3 `Ctr.as:19` binds `keyRun` to `Keyboard.SHIFT`, which is BOTH shift keys. The
            // configured `dash` binding is the primary (Left Shift by default); Right Shift is added
            // here unconditionally so an already-serialized settings asset — or a rebind — cannot
            // leave the back-hoof kick unreachable from the right side of the keyboard.
            AddBindingIfMissing(Dash, PfeInputSettings.RightShiftBindingPath);

            // AS3 `Ctr.as:31` — `<key id='keyTele' def={Keyboard.Q} alt='rmb'/>`. The right mouse
            // button is the alternate telekinesis/teleport key; it is NOT an Interact binding.
            Teleport = BuildButtonAction("Teleport", s?.teleport,
                "<Keyboard>/q", "<Mouse>/rightButton", "<Gamepad>/leftShoulder");

            // R — AS3's own keyReload default (inter/Ctr.as:24). See ReloadMessage for what it drives.
            Reload = BuildButtonAction("Reload", s?.reload,
                "<Keyboard>/r", "", "<Gamepad>/buttonNorth");

            // ---- Spells ----
            //
            // The four keys AS3 binds to magic, and the defaults are the oracle's own (Ctr.as:24-25,
            // :62-65). Two things are load-bearing here:
            //
            // 1. `Defend` (C) and `MagicWeapon` (T) are SEPARATE actions. AS3 keeps the supportive
            //    spells and the magic weapons on different keys, and merging them would make the nine
            //    spells and the assault weapons compete for one button.
            // 2. Slots 3 and 4 are added but left UNBOUND, matching Ctr.as:64-65. Dropping them would
            //    make the slot count disagree with World.kolQS (4) and with `invent.fav`'s indexing
            //    (kolHK * 2 + slot), which is what the hotkey message carries.
            Defend = BuildButtonAction("Defend", s?.defend,
                "<Keyboard>/c", "", "<Gamepad>/rightTrigger");

            MagicWeapon = BuildButtonAction("MagicWeapon", s?.magicWeapon,
                "<Keyboard>/t", "", "<Gamepad>/leftTrigger");

            // G — `keyGrenad` (Ctr.as:25). A third spell-adjacent action, and separate from both of
            // the above because AS3 fires a different object from it: `throwWeapon`, the player's own
            // grenade slot (UnitPlayer.as:2188-2204). See GrenadeMessage.
            Grenade = BuildButtonAction("Grenade", s?.grenade,
                "<Keyboard>/g", "", "<Gamepad>/rightStick");

            // F — `keyPunch` (Ctr.as:23). Its own button, because AS3's punchWeapon is a second
            // weapon slot that exists beside the one in hand (UnitPlayer.as:431-433). See PunchMessage.
            Punch = BuildButtonAction("Punch", s?.punch,
                "<Keyboard>/f", "", "<Gamepad>/buttonLeft");

            SpellHotkeys = new InputAction[SpellHotkeySlots];
            ButtonBinding[] spellBindings =
            {
                s?.spell1, s?.spell2, s?.spell3, s?.spell4,
            };
            string[] spellDefaults =
            {
                "<Keyboard>/z", "<Keyboard>/x", "", "",
            };
            string[] spellGamepad =
            {
                "<Gamepad>/dpadLeft", "<Gamepad>/dpadRight", "", "",
            };
            for (int i = 0; i < SpellHotkeySlots; i++)
            {
                SpellHotkeys[i] = BuildButtonAction(
                    "Spell" + (i + 1), spellBindings[i], spellDefaults[i], "", spellGamepad[i]);
            }

            QuickSave = BuildButtonAction("QuickSave", s?.quickSave,
                "<Keyboard>/f5", "", "<Gamepad>/select");

            // f11, not f9 — see the comment on PfeInputSettings.quickLoad: F9 belongs to the
            // door-collider debug overlay, which reads it through the legacy Input class.
            QuickLoad = BuildButtonAction("QuickLoad", s?.quickLoad,
                "<Keyboard>/f11", "", "<Gamepad>/start");

            // ---- PipBuck device (AS3 Ctr.as:32-42) ----
            //
            // No gamepad bindings: the Oracle binds these to the keyboard only, and inventing a
            // pad mapping would make a controller able to open a page the original cannot reach.
            // The device is keyboard-driven in this game by design.
            PipToggle = BuildButtonAction("PipToggle", s?.pipToggle, "<Keyboard>/tab", "", "");
            PipInventory = BuildButtonAction("PipInventory", s?.pipInventory, "<Keyboard>/i", "", "");
            PipStatus = BuildButtonAction("PipStatus", s?.pipStatus, "<Keyboard>/o", "", "");
            PipSkills = BuildButtonAction("PipSkills", s?.pipSkills, "<Keyboard>/k", "", "");
            PipMedicine = BuildButtonAction("PipMedicine", s?.pipMedicine, "<Keyboard>/l", "", "");
            PipMap = BuildButtonAction("PipMap", s?.pipMap, "<Keyboard>/m", "", "");
            PipQuests = BuildButtonAction("PipQuests", s?.pipQuests, "<Keyboard>/j", "", "");

            // ---- S.A.T.S. (AS3 Ctr.as:34) ----
            // `def={Keyboard.V} alt='mmb'` — the only interface key whose alternate is a mouse button.
            SatsToggle = BuildButtonAction("SatsToggle", s?.satsToggle,
                "<Keyboard>/v", "<Mouse>/middleButton", "");
        }

        /// <summary>
        /// Add a binding path to <paramref name="action"/> unless it is already there. Used for the
        /// second Shift that AS3's single <c>Keyboard.SHIFT</c> covers: the configured primary may
        /// already name it, and a duplicate would hold two controls for one action.
        /// </summary>
        private static void AddBindingIfMissing(InputAction action, string path)
        {
            if (action == null || string.IsNullOrEmpty(path)) return;

            foreach (InputBinding binding in action.bindings)
            {
                if (string.Equals(binding.path, path, StringComparison.OrdinalIgnoreCase))
                    return;
            }

            action.AddBinding(path);
        }

        private InputAction BuildButtonAction(string name, ButtonBinding b,
            string defaultKb, string defaultAlt, string defaultGp)
        {
            var action = _gameplayMap.AddAction(name, InputActionType.Button);

            string kb  = !string.IsNullOrEmpty(b?.keyboard)    ? b.keyboard    : defaultKb;
            string alt = !string.IsNullOrEmpty(b?.altKeyboard) ? b.altKeyboard : defaultAlt;
            string gp  = !string.IsNullOrEmpty(b?.gamepad)     ? b.gamepad     : defaultGp;

            if (!string.IsNullOrEmpty(kb))  action.AddBinding(kb);
            if (!string.IsNullOrEmpty(alt)) action.AddBinding(alt);
            if (!string.IsNullOrEmpty(gp))  action.AddBinding(gp);

            return action;
        }

        private void SetupEventSubscriptions()
        {
            // Movement - continuous value
            Move.performed += ctx =>
            {
                Vector2 input = ctx.ReadValue<Vector2>();
                MoveInput.Value = input;
            };
            Move.canceled += ctx =>
            {
                MoveInput.Value = Vector2.zero;
            };

            // Jump - started/canceled
            Jump.started += _ =>
            {
                IsJumping.Value = true;
                _jumpPublisher.Publish(new JumpMessage { IsStarted = true });
            };
            Jump.canceled += _ =>
            {
                IsJumping.Value = false;
                _jumpPublisher.Publish(new JumpMessage { IsStarted = false });
            };

            // Attack - started/canceled
            Attack.started += _ =>
            {
                IsAttacking.Value = true;
                if (_debugSettings?.LogInputActionEvents == true)
                    Debug.Log("[InputReader] Attack started — publishing AttackMessage.");
                _attackPublisher.Publish(new AttackMessage { IsStarted = true });
            };
            Attack.canceled += _ =>
            {
                IsAttacking.Value = false;
                if (_debugSettings?.LogInputActionEvents == true)
                    Debug.Log("[InputReader] Attack canceled — publishing AttackMessage.");
                _attackPublisher.Publish(new AttackMessage { IsStarted = false });
            };

            // Interact - hold to act, release to abandon (AS3: keyAction, Keyboard.E)
            //
            // Both edges are published because the action is a *hold*: AS3 reads keyAction as a held
            // boolean (set in Ctr.onKeyboardDownEvent:699, cleared in onKeyboardUpEvent:797), and
            // UnitPlayer.as:2115-2135 uses the false edge to null actionObj — releasing the key
            // abandons the action part-way. Publishing only the press made that unreachable.
            Interact.performed += _ =>
            {
                _interactPublisher.Publish(new InteractMessage { IsPressed = true });
            };
            Interact.canceled += _ =>
            {
                _interactPublisher.Publish(new InteractMessage { IsPressed = false });
            };

            // Dash - pressed
            Dash.started += _ =>
            {
                IsDashing.Value = true;
                _dashPublisher.Publish(new DashMessage { IsStarted = true });
            };
            Dash.canceled += _ =>
            {
                IsDashing.Value = false;
            };

            // Teleport - hold to charge, release to execute (AS3: keyTele)
            //
            // Both edges are recorded to the telekinesis flight log, with the control that produced
            // them. This is the layer that decides whether a single physical press is one event or two,
            // and until it was recorded that question could only be guessed at from the far end.
            Teleport.started += ctx =>
            {
                PFE.Entities.Player.TelekinesisRecorder.Write(
                    $"[INPUT] Teleport.started   control={ctx.control?.path}");
                _teleportPublisher.Publish(new TeleportMessage { IsStarted = true });
            };
            Teleport.canceled += ctx =>
            {
                PFE.Entities.Player.TelekinesisRecorder.Write(
                    $"[INPUT] Teleport.canceled  control={ctx.control?.path}");
                _teleportPublisher.Publish(new TeleportMessage { IsStarted = false });
            };

            // Reload - press edge only. Both consumers are edge-triggered at the far end and the
            // detonator consumes the key itself in AS3; see ReloadMessage for the citations.
            Reload.started += _ =>
            {
                if (_debugSettings?.LogInputActionEvents == true)
                    Debug.Log("[InputReader] Reload started — publishing ReloadMessage.");
                _reloadPublisher.Publish(new ReloadMessage { IsStarted = true });
            };

            // ---- Spells ----
            //
            // All three publish BOTH edges, and that is not symmetry for its own sake: `keyDef` and
            // `keySpell*` are held booleans in AS3, and the cast itself clears the key when it fails or
            // when the spell has no `prod` (UnitPlayer.as:2237-2244, :2268-2276). The consumer writes
            // the held state back, so a press-only message would leave the whole `prod` rule — the one
            // thing that distinguishes sp_cryst from the other eight — unreachable.
            Defend.started += _ =>
            {
                IsDefending.Value = true;
                _spellCastPublisher.Publish(new SpellCastMessage { IsHeld = true });
            };
            Defend.canceled += _ =>
            {
                IsDefending.Value = false;
                _spellCastPublisher.Publish(new SpellCastMessage { IsHeld = false });
            };

            MagicWeapon.started += _ =>
                _magicWeaponPublisher.Publish(new MagicWeaponMessage { IsHeld = true });
            MagicWeapon.canceled += _ =>
                _magicWeaponPublisher.Publish(new MagicWeaponMessage { IsHeld = false });

            Grenade.started += _ =>
                _grenadePublisher.Publish(new GrenadeMessage { IsHeld = true });
            Grenade.canceled += _ =>
                _grenadePublisher.Publish(new GrenadeMessage { IsHeld = false });

            Punch.started += _ =>
                _punchPublisher.Publish(new PunchMessage { IsHeld = true });
            Punch.canceled += _ =>
                _punchPublisher.Publish(new PunchMessage { IsHeld = false });

            for (int i = 0; i < SpellHotkeys.Length; i++)
            {
                // Fresh local per iteration, so the closure captures this slot and not the loop variable.
                int slot = i + 1;
                SpellHotkeys[i].started += _ =>
                    _spellHotkeyPublisher.Publish(new SpellHotkeyMessage { Slot = slot, IsHeld = true });
                SpellHotkeys[i].canceled += _ =>
                    _spellHotkeyPublisher.Publish(new SpellHotkeyMessage { Slot = slot, IsHeld = false });
            }
        }

        /// <summary>
        /// Cleanup - disable and dispose input actions.
        /// </summary>
        public void Dispose()
        {
            _gameplayMap.Disable();
            _gameplayMap.Dispose();

            // Clean up reactive properties
            MoveInput.Dispose();
            IsJumping.Dispose();
            IsAttacking.Dispose();
            IsDashing.Dispose();
            IsDefending.Dispose();
        }

        // Helper properties for polling if needed (though events are preferred)

        /// <summary>
        /// Current movement input vector.
        /// </summary>
        public Vector2 CurrentMoveInput => MoveInput.Value;

        /// <summary>
        /// Is the attack button being held down?
        /// </summary>
        public bool IsAttackHeld => IsAttacking.Value;

        /// <summary>
        /// Is the jump button being pressed?
        /// </summary>
        public bool IsJumpHeld => IsJumping.Value;
    }
}
