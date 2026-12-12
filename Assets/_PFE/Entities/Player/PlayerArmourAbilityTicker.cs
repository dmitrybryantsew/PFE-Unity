using UnityEngine;
using UnityEngine.InputSystem;
using PFE.Core;
using PFE.Entities.Units;
using PFE.Systems.Effects;

namespace PFE.Entities.Player
{
    /// <summary>
    /// Drives the equipped armour's <b>active ability</b> — AS3's <c>keyArmor</c> press
    /// (<c>UnitPlayer.as:2450-2454</c>) into <c>armorAbil()</c> (<c>:3873-3896</c>), plus the pool
    /// block at <c>:1424-1445</c>.
    ///
    /// <para><b>The only armour in the shipped data with an ability is <c>astealth</c></b>, whose
    /// <c>abil='stealth_armor'</c> is the cloak: it costs 100 of the suit's 1000 mana to switch on,
    /// drains 1 per tick, restores 1 per tick while off, and drops itself the tick after the pool
    /// empties. That is why this lives beside the stealth work rather than in a generic "abilities"
    /// module — the ability <i>is</i> the stealth armour.</para>
    ///
    /// <para><b>Why its own <see cref="ISimTickable"/>.</b> Same reason as
    /// <see cref="PlayerManaTicker"/>: the player is motor-driven, so <c>UnitController.SimTick</c>
    /// returns early and <c>StepUnit</c> is never reached. The pool must advance at the sim's 30 Hz,
    /// not Unity's fixed step, or a 1000-tick cloak lasts a different number of seconds than the
    /// original's.</para>
    ///
    /// <para><b>Input.</b> The oracle's key is <c>N</c> (<c>inter/Ctr.as:33</c>,
    /// <c>keyArmor</c>). It is polled directly rather than routed through
    /// <see cref="LocalPlayerInputSampler"/> because it is a local, non-replicated toggle — the same
    /// shape the Pip-Buck pages already use for their hotkeys. The effect it applies is local state;
    /// nothing about it is sent to a host.</para>
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class PlayerArmourAbilityTicker : MonoBehaviour, ISimTickable
    {
        private UnitStats _stats;

        /// <summary>
        /// The effect id this ticker last applied, so it can be removed after the plate that granted it
        /// is gone. <see cref="UnitStats.ArmourAbilityId"/> answers the <i>equipped</i> armour's id and
        /// is null the moment the suit comes off — which is precisely when the effect needs unsetting,
        /// so the id has to be remembered rather than re-read.
        /// </summary>
        private string _appliedAbility;

        private SimLoop _loop;
        private bool _registered;
        private bool _warnedLegacy;

        /// <summary>The player's own step — the pool is part of the player's frame in AS3.</summary>
        public int TickOrder => SimTickOrder.PlayerMotor;

        /// <summary>Binds the stats block. Called once by <see cref="PlayerController"/>.</summary>
        /// <remarks>
        /// <b>Only the stats are held, not the effect set.</b> <see cref="UnitStats.Effects"/> is
        /// rebuilt by <c>EnsureEffects</c> every time a resolver is handed over — and the resolver
        /// arrives from VContainer, which Unity does not order against <c>Awake</c>. A cached set would
        /// therefore be silently orphaned by a late injection, and the cloak would be written into an
        /// object nobody ticks. Reading <c>_stats.Effects</c> per tick makes the ticker immune to that
        /// ordering, at the cost of one property read.
        /// </remarks>
        public void Construct(UnitStats stats)
        {
            _stats = stats;
        }

        /// <summary>Puts the pool on the sim clock. Safe to call twice.</summary>
        public void Attach(SimClock clock, SimLoop loop)
        {
            if (loop == null)
            {
                return;
            }

            _loop = loop;
            if (!_registered)
            {
                _loop.Register(this);
                _registered = true;
            }
        }

        public void SimTick(int tickIndex)
        {
            Step();
        }

        private void FixedUpdate()
        {
            if (_registered)
            {
                return;
            }

            if (!_warnedLegacy)
            {
                _warnedLegacy = true;
                Debug.LogWarning(
                    "[PlayerArmourAbilityTicker] No SimLoop attached, so the armour ability pool runs " +
                    "on Unity's FixedUpdate instead of the sim clock. The drain/restore rates will " +
                    "differ from AS3's 30 Hz by the ratio of the fixed step to 1/30 s.");
            }

            Step();
        }

        private void OnDestroy()
        {
            if (_loop != null && _registered)
            {
                _loop.Unregister(this);
                _registered = false;
            }
        }

        /// <summary>
        /// One tick: the pool first, then the key edge — AS3's own order, see the note inside.
        /// </summary>
        private void Step()
        {
            if (_stats == null)
            {
                return;
            }

            string ability = _stats.ArmourAbilityId;
            ActiveEffectSet effects = _stats.Effects;

            // No ability equipped, but the effect is still on: the player swapped or broke the plate.
            // AS3 reaches the same end through `changeArmor()` → `abilActive = false` plus the effect
            // being unset by the equip path (`UnitPlayer.as:3805-3817`). The ticker is the one place
            // that can see both halves, and `_appliedAbility` is the only record of what to unset —
            // `ArmourAbilityId` has already gone null with the plate.
            if (string.IsNullOrEmpty(ability))
            {
                if (!string.IsNullOrEmpty(_appliedAbility))
                {
                    effects.RemoveEffect(_appliedAbility);
                    _appliedAbility = null;
                }

                if (_stats.ArmourAbilityActive)
                {
                    _stats.ClearArmourAbility();
                }

                return;
            }

            // The pool block runs BEFORE the key edge. AS3 has the pool at
            // `UnitPlayer.as:1423-1445` and the `ctr.keyArmor` dispatch at `:2450-2454`, both inside
            // `step()`, so a press lands after that tick's drain or restore has already happened.
            // Doing it the other way round costs one mana per toggle in each direction — invisible at
            // 1000/1/1, but it is a divergence in a counter the player watches.
            if (_stats.TickArmourAbility())
            {
                effects.RemoveEffect(ability);
                _appliedAbility = null;
            }

            if (TogglePressed())
            {
                bool? applied = _stats.ToggleArmourAbility();
                if (applied == true)
                {
                    effects.AddEffect(ability);
                    _appliedAbility = ability;
                }
                else if (applied == false)
                {
                    effects.RemoveEffect(ability);
                    _appliedAbility = null;
                }
            }
        }

        /// <summary>
        /// The <c>N</c> press, once per frame. Reads the New Input System device when one is present
        /// and falls back to the legacy <c>Input</c> class, mirroring
        /// <c>LocalPlayerInputSampler.PollLegacyInteractEdges</c> so a project without the new backend
        /// still responds.
        /// </summary>
        private static bool TogglePressed()
        {
            if (Keyboard.current != null)
            {
                return Keyboard.current.nKey.wasPressedThisFrame;
            }

            return Input.GetKeyDown(KeyCode.N);
        }
    }
}
