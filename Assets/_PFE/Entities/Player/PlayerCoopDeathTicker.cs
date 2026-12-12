using UnityEngine;
using PFE.Core;
using PFE.Systems.Campaign;

namespace PFE.Entities.Player
{
    /// <summary>
    /// Runs the co-op bleedout: one tick of countdown and one clamp of the downed body's health, per
    /// authoritative tick.
    ///
    /// <para><b>Why this is its own component, like <see cref="PlayerRadiationTicker"/>.</b>
    /// <c>UnitController.SimTick</c> returns immediately for a motor-driven unit, which the player is,
    /// and <c>PlayerLocomotionController</c> runs on <c>FixedUpdate</c>, whose rate is a project setting
    /// rather than the sim's 30 Hz — so a ten-second window counted there would be ten seconds of
    /// <i>render</i> time. The bleedout is a rule, so it counts sim ticks.</para>
    ///
    /// <para><b>Why the clamp lives here rather than in the damage path.</b> Four drains can take a
    /// body below zero — a hit, radiation, drowning, a wound — and each has its own entry point. One
    /// clamp on the tick is the only version a fifth one cannot slip past.</para>
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class PlayerCoopDeathTicker : MonoBehaviour, ISimTickable
    {
        private PlayerController _player;
        private SimLoop _loop;
        private bool _registered;

        /// <summary>Binds the body this ticker drives. Called once, by the controller's Awake.</summary>
        public void Construct(PlayerController player)
        {
            _player = player;
        }

        /// <summary>Joins the sim loop. An unregistered tickable silently never runs, which presents as
        /// "the bleedout never expires".</summary>
        public void Attach(SimClock clock, SimLoop loop)
        {
            if (loop == null) return;

            _loop = loop;
            if (_registered) return;

            _loop.Register(this);
            _registered = true;
        }

        /// <summary>
        /// <see cref="SimTickOrder.PlayerMotor"/>, the same slot as the other player vitals blocks.
        ///
        /// <para><b>Deliberately before <see cref="SimTickOrder.Damage"/>.</b> A hit that puts the player
        /// down resolves at the damage slot, which is <i>after</i> this one — so the countdown cannot
        /// spend a tick on the same frame the player fell, and the window is a full
        /// <see cref="CoopDeathRules.BleedoutTicks"/> rather than one short.</para>
        /// </summary>
        public int TickOrder => SimTickOrder.PlayerMotor;

        public void SimTick(int tickIndex)
        {
            if (_player == null) return;
            _player.TickCoopDowned();
        }

        private void OnDestroy()
        {
            if (_loop != null && _registered)
            {
                _loop.Unregister(this);
                _registered = false;
            }
        }
    }
}
