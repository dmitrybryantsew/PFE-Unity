using UnityEngine;
using PFE.Core;
using PFE.Systems.Physics;
using PFE.Systems.RPG;

namespace PFE.Entities.Player
{
    /// <summary>
    /// Drives <see cref="CharacterStats.TickMana"/> — AS3's mana block, <c>UnitPlayer.as:1302-1361</c> —
    /// once per authoritative tick.
    ///
    /// <para><b>Why this is its own component.</b> AS3 puts the block in <c>UnitPlayer.step()</c>, the
    /// player's own frame. The port has no player tick to hang it on:</para>
    /// <list type="bullet">
    ///   <item><description><see cref="PFE.Entities.Units.UnitController.SimTick"/> is not virtual
    ///     <i>and</i> returns immediately when <c>_hasTilePhysics</c> is set — which it is for the
    ///     player, who is motor-driven. So the player never runs that method at all.</description></item>
    ///   <item><description><see cref="PFE.Entities.Units.UnitController.StepUnit"/> is the documented
    ///     hook for "extra work in this unit's step", but it is only reached from the two drivers that
    ///     a motor-driven unit skips.</description></item>
    ///   <item><description><see cref="PlayerLocomotionController"/> is the obvious alternative, but it
    ///     is <c>sealed</c> and runs on Unity's <c>FixedUpdate</c>, whose rate is not the sim's
    ///     30 Hz — so hanging mana regen there would make the rate depend on a project setting.</description></item>
    /// </list>
    ///
    /// <para>So it is a separate <see cref="ISimTickable"/> at
    /// <see cref="SimTickOrder.PlayerMotor"/> — the player's own step — registered through the same
    /// <c>AttachSimulation(clock, loop)</c> idiom as <c>PlayerActionInteractor</c>. Registering is
    /// <b>not</b> optional: an unregistered tickable silently never runs, which presents as "mana
    /// does not regenerate" rather than as an error.</para>
    ///
    /// <para><b>Legacy fallback.</b> With no <see cref="SimLoop"/> attached the sim owns nothing, so
    /// the block runs from <c>FixedUpdate</c> and says so once. The rate is then Unity's fixed step
    /// rather than AS3's 30 Hz, which makes regen and upkeep faster or slower than the oracle in
    /// proportion — the same trade <c>PlayerActionInteractor</c> documents for its hold timers.</para>
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class PlayerManaTicker : MonoBehaviour, ISimTickable
    {
        private CharacterStats _stats;
        private PlayerLocomotionController _locomotion;
        private PlayerTelekinesisController _telekinesis;
        private PlayerLocomotionAbilities _abilities;
        private PFE.Systems.Magic.PlayerSpellCaster _spellCaster;

        private SimLoop _loop;
        private bool _registered;
        private bool _warnedLegacy;

        /// <summary>
        /// The player's own step. Mana is part of the player's frame in AS3, so it belongs at
        /// <see cref="SimTickOrder.PlayerMotor"/> and not with the generic units at
        /// <c>UnitsAndAi</c> — a pool the motor spends must be decremented before the motor reads
        /// it, not after.
        /// </summary>
        public int TickOrder => SimTickOrder.PlayerMotor;

        /// <summary>Binds the three collaborators. Called once by <see cref="PlayerController"/>.</summary>
        public void Construct(CharacterStats stats, PlayerLocomotionController locomotion,
                              PlayerTelekinesisController telekinesis)
        {
            _stats = stats;
            _locomotion = locomotion;
            _telekinesis = telekinesis;
        }

        /// <summary>Puts the mana block on the sim clock. Safe to call twice.</summary>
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
                    "[PlayerManaTicker] No SimLoop attached, so the mana block runs on Unity's " +
                    "FixedUpdate instead of the sim clock. Regen and upkeep rates will differ from " +
                    "AS3's 30 Hz by the ratio of the fixed step to 1/30 s.");
            }

            Step();
        }

        private void OnDestroy()
        {
            // Without this SimLoop keeps a reference to a dead MonoBehaviour and ticks it forever,
            // which presents as "the sim gets slower the longer the session runs".
            if (_loop != null && _registered)
            {
                _loop.Unregister(this);
                _registered = false;
            }
        }

        /// <summary>
        /// Gathers this tick's state and hands it to the model. All the arithmetic lives in
        /// <see cref="CharacterStats.TickMana"/>; this method only answers "what is the player doing".
        /// </summary>
        private void Step()
        {
            if (_stats == null)
            {
                return;
            }

            var state = new CharacterStats.ManaTickState();

            if (_abilities == null)
            {
                _abilities = GetComponent<PlayerLocomotionAbilities>()
                             ?? GetComponentInParent<PlayerLocomotionAbilities>();
            }
            state.InfiniteMana = _abilities != null && _abilities.InfiniteMana;

            if (_spellCaster == null)
            {
                _spellCaster = GetComponent<PFE.Systems.Magic.PlayerSpellCaster>();
            }
            state.Crystal = _spellCaster != null && _spellCaster.IsCrystalActive;

            // A hold is ONE `teleObj` in AS3, and its cost is `sqrt(massa)` above `telePorog` whatever
            // the target happens to be (UnitPlayer.as:1807-1813). This block used to read `HeldObject`
            // only, so a carried pickup was never charged at all -- invisible today purely because
            // `WorldItemPickup.As3Massa` is 0.1 and `CharacterStats.telePorog` is 0.1, i.e. exactly ON
            // the free threshold (`massa > telePorog` is false). Lower the threshold by a hundredth and
            // the port would carry a cogwheel for nothing while the oracle charges for it. Reading both
            // halves makes the cost depend on the rule instead of on that coincidence.
            if (_telekinesis != null && _telekinesis.IsHoldingObject)
            {
                bool hasSubject = false;
                float massa = 0f;

                if (_telekinesis.HeldObject != null)
                {
                    massa = _telekinesis.HeldObject.GetAs3Massa();
                    hasSubject = true;
                }
                else if (_telekinesis.HeldLoot != null)
                {
                    // `HeldLoot` stays non-null for a pickup that was DESTROYED (taken) until the
                    // controller clears it, and Unity's `!= null` is false for a destroyed object --
                    // so this arm correctly skips a hold that has nothing left to charge for.
                    massa = _telekinesis.HeldLoot.GetAs3Massa();
                    hasSubject = true;
                }
                else if (_telekinesis.HeldUnit != null)
                {
                    // AS3 one `teleObj` covers units too (`Unit extends Obj`); `Unit.massa` is the
                    // AS3-scale Mass (already ÷50).
                    massa = _telekinesis.HeldUnit.Mass;
                    hasSubject = true;
                }
                else if (_telekinesis.HeldThrown != null)
                {
                    // PhisBullet.massa = 0.1 (PhisBullet.as:35), same AS3 scale as loot.
                    massa = _telekinesis.HeldThrown.GetAs3Massa();
                    hasSubject = true;
                }

                if (hasSubject)
                {
                    state.TelekinesisActive = true;

                    // AS3's teleSqrtMassa is sqrt(massa) above telePorog and 0 at or below it
                    // (UnitPlayer.as:1807-1813), so an object light enough to be under the threshold
                    // is free to hold. TelekinesisMath.HoldManaDrain applies the same rule; it is
                    // re-derived here rather than called because that helper folds in teleMult and
                    // this struct wants the raw term.
                    state.TelekinesisSqrtMass =
                        massa > _stats.TelePorog ? Mathf.Sqrt(Mathf.Max(0f, massa)) : 0f;
                }
            }

            if (_locomotion != null && _locomotion.IsLevitating)
            {
                state.Levitating = true;
                state.LevitatingUp = _locomotion.IsLevitatingUpward;
            }

            // AS3's third branch (UnitPlayer.as:1333):
            //   else if(World.w.alicorn && isFly && this.ctr.keyRun &&
            //           (this.ctr.keyLeft || this.ctr.keyRight || this.ctr.keyBeUp))
            // Note what is NOT in it: no mana floor. The `mana > 20` gate belongs to the SPEED boost
            // (:2503), not to the drain — so an alicorn at 5 mana still pays the full `alicornRunMana`
            // and simply flies at the slow ceiling. Charging the floor here as well would let the
            // player stop draining at 20 and then free-fly, which is the opposite of the oracle.
            //
            // The branch is `else if` after the telekinesis/levitation arm, so a levitating or
            // holding alicorn is charged the levitation price instead of this one. That ordering is
            // reproduced by `CharacterStats.TickMana`, which is why this only has to answer the
            // predicate and not also "am I levitating".
            state.AlicornRunning =
                _stats.IsAlicornForm
                && _locomotion != null
                && _locomotion.IsFlying
                && _locomotion.IsRunHeld
                && FlightMath.HasFlightDirection(_locomotion.MoveInput.x, _locomotion.MoveInput.y);

            _stats.TickMana(state);
        }
    }
}
