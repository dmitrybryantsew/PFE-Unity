using UnityEngine;
using PFE.Core;
using PFE.Systems.RPG;

namespace PFE.Entities.Player
{
    /// <summary>
    /// Drives <see cref="CharacterStats.TickBreath"/> — AS3's <c>isPlav</c> block,
    /// <c>UnitPlayer.as:1362-1389</c> — once per authoritative tick.
    ///
    /// <para><b>Why this is its own component.</b> Exactly the reason
    /// <see cref="PlayerManaTicker"/>, <see cref="PlayerRadiationTicker"/> and
    /// <see cref="PlayerHealthRegenTicker"/> are: AS3 runs the block inside <c>UnitPlayer.control()</c>,
    /// and the port has no player tick to hang it on — <c>UnitController.SimTick</c> returns early for
    /// a motor-driven unit, and <see cref="PlayerLocomotionController"/> is sealed and runs on Unity's
    /// fixed step rather than the sim's 30 Hz. One block, one ticker is the family's convention.</para>
    ///
    /// <para><b>Why it exists at all.</b> The port had no air supply: <c>h2o</c> was absent and
    /// <c>h2oPlav</c> was written by <c>potion_swim</c> into a field nothing read, which is what made
    /// that potion inert. The meter is the reader, and <c>h2oPlav ×0</c> is the potion's whole
    /// payload.</para>
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class PlayerBreathTicker : MonoBehaviour, ISimTickable
    {
        private CharacterStats _stats;
        private PlayerController _unit;

        private SimLoop _loop;
        private bool _registered;
        private bool _warnedLegacy;

        /// <summary>
        /// The player's own step, beside the mana block. AS3's breath test sits immediately after the
        /// mana block in <c>control()</c> (<c>:1362</c> follows <c>:1361</c>), and the two share the
        /// same per-frame cadence, so this belongs at <see cref="SimTickOrder.PlayerMotor"/> rather
        /// than with the generic units.
        /// </summary>
        public int TickOrder => SimTickOrder.PlayerMotor;

        /// <summary>
        /// Binds the two collaborators. <paramref name="unit"/> is the player's own controller — the
        /// <c>isPlav</c> sample lives on the motor's state, which the unit exposes as
        /// <see cref="UnitController.IsFullySubmerged"/>.
        /// </summary>
        public void Construct(CharacterStats stats, PlayerController unit)
        {
            _stats = stats;
            _unit = unit;
        }

        /// <summary>Puts the block on the sim clock. Safe to call twice.</summary>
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
                    "[PlayerBreathTicker] No SimLoop attached, so the air supply runs on Unity's " +
                    "FixedUpdate instead of the sim clock. The lung will drain and refill at a rate " +
                    "set by the fixed step rather than AS3's 30 Hz.");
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

        private void Step()
        {
            if (_stats == null)
            {
                return;
            }

            // `isPlav`, not `inWater` (`Unit.as:2632-2641`): only the 75 % sample drains the lung, so
            // a player standing in the shallows with their head out does not drown. The port's
            // IsFullySubmerged is that same sample.
            bool submerged = _unit != null && _unit.IsFullySubmerged;

            float damage = _stats.TickBreath(submerged);

            if (damage > 0f && _unit != null)
            {
                // Through the player's guarded entry, not `UnitStats.Damage`: AS3's
                // `damage(maxhp/500, D_INSIDE, null, true)` is the same pipeline a burn tick uses, so
                // the death check, the damage number and the vulnerabilities all apply. D_INSIDE is
                // the oracle's own type for "you are being hurt from inside".
                _unit.ApplyDrownDamage(damage);
            }
        }
    }
}
