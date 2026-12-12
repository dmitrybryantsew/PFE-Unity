using System;
using System.Collections.Generic;
using UnityEngine;
using PFE.Character.Animation;
using PFE.Core;
using PFE.Entities.Units;
using PFE.Sim.Units;
using PFE.Systems.Map;

namespace PFE.Entities.Player
{
    /// <summary>
    /// The lurk (take-cover) verb — AS3 <c>UnitPlayer.lurk()</c>/<c>unlurk()</c>
    /// (<c>unit/UnitPlayer.as:2992-3055</c>), its tap-Up trigger (<c>:2892-2917</c>), the per-tick
    /// peek drive and auto-exit (<c>:1030-1056</c>).
    ///
    /// <para><b>Why the verb matters more than it looks.</b> <c>lurked</c> is the strongest single
    /// lever in the whole stealth model: <c>StealthMath.Visibility</c> halves it and
    /// <c>StealthMath.Detecting</c> zeroes the point-blank bubble outright, so cover is the only way to
    /// be unseen by an enemy standing next to you. Crouching (<c>isSit</c>) does neither — it is a
    /// fifth of <c>sneakLurk</c> and nothing else. Without this component <c>lurked</c> is never true
    /// and both of those branches are dead.</para>
    ///
    /// <para><b>The geometry is in <see cref="LurkMath"/>, and this class does not re-derive any of
    /// it.</b> The scan (strictly-inside on four edges, chest-height probe, first-wins on ties), the
    /// grade-2 edge snap, the tile fallback, the .NET-vs-AS3 rounding trap and the three exit
    /// conditions all live there with their own fixtures. What is here is the part that needs a live
    /// player: the held-Up counter, the work timer, the peek drive and the animation.</para>
    ///
    /// <para><b>Coordinates.</b> <see cref="LurkMath"/> speaks AS3: pixels, with <b>Y running down</b>.
    /// The port's world is Unity units with Y up, so the caller hands in a position already converted
    /// (see <see cref="Construct"/>) and nothing in this class mirrors anything. Getting that wrong
    /// produces a probe point 10 px below the feet, which still returns an answer for any box big
    /// enough — it would not look like a bug.</para>
    ///
    /// <para><b>Why it ticks at <see cref="SimTickOrder.PlayerMotor"/>.</b> Same reason as
    /// <see cref="PlayerManaTicker"/>: the player is motor-driven, so <c>UnitController.SimTick</c>
    /// returns early for it. The <c>t_up</c> counter is a frame count in AS3 (7 frames ≈ 0.23 s), so
    /// running it on Unity's fixed step would move the tap window with a project setting.</para>
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class PlayerLurkController : MonoBehaviour, ISimTickable
    {
        // ── AS3's constants (UnitPlayer.as:2892-2917) ────────────────────────────────────────────

        /// <summary>
        /// The longest held-Up that still counts as a tap — AS3's <c>if(this.t_up &gt; 0 &amp;&amp;
        /// this.t_up &lt;= 7)</c>. Past it the press is an aim-up, not a lurk.
        /// </summary>
        public const int MaxTapTicks = 7;

        /// <summary>
        /// AS3's <c>t_work</c> for the entry (<c>:3017</c>) and the exit (<c>:3046</c>). The timer is
        /// what makes the drift test stand down while the entry animation is still playing.
        /// </summary>
        public const int LurkWorkTicks = 20;

        /// <inheritdoc cref="LurkWorkTicks"/>
        public const int UnlurkWorkTicks = 10;

        private const string WorkLurk = "lurk";
        private const string WorkUnlurk = "unlurk";

        // ── Collaborators ────────────────────────────────────────────────────────────────────────

        private Func<bool> _stay;
        private Func<Vector2> _positionAs3;
        private Func<float, float, bool> _tileIsLurk;
        private Func<IList<LurkBox>> _boxes;
        private PlayerLocomotionController _locomotion;
        private CharacterAnimationDriver _animation;

        private SimLoop _loop;
        private bool _registered;
        private bool _warnedLegacy;

        // ── AS3 state ────────────────────────────────────────────────────────────────────────────

        /// <summary>AS3 <c>t_up</c> — held-Up frames, reset on release.</summary>
        private int _upTicks;

        private bool _upHeld;

        /// <summary>AS3 <c>work</c> — "" or the two work names. Never a third value.</summary>
        private string _work = string.Empty;

        /// <summary>AS3 <c>t_work</c>.</summary>
        private int _workTicks;

        /// <summary>AS3 <c>lurkBox</c>, as an index into the provider's list, or the LurkMath sentinels.</summary>
        private int _boxIndex = LurkMath.Nothing;

        // ── Public readout ───────────────────────────────────────────────────────────────────────

        /// <summary>AS3 <c>UnitPlayer.lurked</c> — the flag <c>StealthMath</c> reads.</summary>
        public bool IsLurked { get; private set; }

        /// <summary>AS3 <c>lurkTip</c> — the winning cover grade, 0 when not lurking.</summary>
        public int LurkTip { get; private set; }

        /// <summary>AS3 <c>lurkX</c> — where the verb put the player horizontally.</summary>
        public float LurkX { get; private set; }

        /// <summary>AS3 <c>work == "lurk"</c> — the entry animation is still driving the snap.</summary>
        public bool InLurkWork => _work == WorkLurk;

        /// <summary>
        /// The horizontal intent the peek drive imposes this tick, or <c>null</c> when it imposes none.
        ///
        /// <para>AS3 writes <c>dx</c> directly (<c>±4</c> px/frame, deadbanded at 3) inside
        /// <c>UnitPlayer</c>'s own frame. The port's motor owns velocity and is <c>sealed</c>, so the
        /// seam is the <i>intent</i> instead: <c>PlayerController</c> replaces
        /// <c>moveInput.x</c> with this before handing it to the motor. The player therefore walks to
        /// the snap point at walk speed rather than at a fixed 4 px/frame — a real difference, and the
        /// reason the value is clamped to a direction rather than pretending to be a velocity.</para>
        ///
        /// <para><c>0</c> is a meaningful answer (inside the deadband: stand still), so the "no
        /// opinion" case is <c>null</c> and not zero.</para>
        /// </summary>
        public float? DriveInputX
        {
            get
            {
                if (!InLurkWork)
                {
                    return null;
                }

                float drive = LurkMath.LurkDriveDx(As3X(), LurkX, inLurkWork: true);
                return drive > 0f ? 1f : drive < 0f ? -1f : 0f;
            }
        }

        // ── Wiring ──────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Binds the environment. Called once by <see cref="PlayerController"/>, which is the only
        /// object that can answer all four questions.
        /// </summary>
        /// <param name="stay">AS3 <c>stay</c> — grounded and not on a ladder. The oracle's own gate,
        /// so a mid-air tap does nothing.</param>
        /// <param name="positionAs3">
        /// The player's position in <b>AS3 pixels with Y down</b> — the caller negates Y and multiplies
        /// by <c>TileQueryConstants.UnitToPixel</c>. Converted once, outside, so this class never
        /// mirrors.
        /// </param>
        /// <param name="tileIsLurk">
        /// "Is the tile at this absolute AS3 pixel position lurk floor" — AS3's
        /// <c>loc.getAbsTile(x, y).lurk</c>. Absolute, not room-local: <see cref="RoomInstance"/>
        /// indexes room-local, so the provider adds the room origin.
        /// </param>
        /// <param name="boxes">
        /// Every lurk-capable box in the room, in the room's own iteration order. That order is
        /// load-bearing — <see cref="LurkMath.BestLurkBox"/> keeps the <i>first</i> box of a given
        /// grade. May return an empty list: no shipped room authors a lurk box, and the tile fallback
        /// is the path that fires in practice.
        /// </param>
        public void Construct(
            Func<bool> stay,
            Func<Vector2> positionAs3,
            Func<float, float, bool> tileIsLurk,
            Func<IList<LurkBox>> boxes,
            PlayerLocomotionController locomotion)
        {
            _stay = stay;
            _positionAs3 = positionAs3;
            _tileIsLurk = tileIsLurk;
            _boxes = boxes;
            _locomotion = locomotion;
        }

        /// <summary>Puts the verb on the sim clock. Safe to call twice.</summary>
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

        public int TickOrder => SimTickOrder.PlayerMotor;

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
                    "[PlayerLurkController] No SimLoop attached, so the tap-Up window and the work " +
                    "timers run on Unity's FixedUpdate instead of the sim clock. The 7-frame tap window " +
                    "will differ from AS3's by the ratio of the fixed step to 1/30 s.");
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

        // ── The tick ────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// AS3's order inside <c>control()</c>: the per-tick exit block first (<c>:1038-1055</c>), then
        /// the held-Up counter and its release test (<c>:2892-2917</c>).
        ///
        /// <para><b>Why the exit runs first.</b> The exit block is at the top of the movement code and
        /// the tap test is further down, so a tap on the same tick the player walked out of cover reads
        /// the <i>cleared</i> flag — i.e. it lurks again from the new position rather than toggling off
        /// the stale one. Reversing them would make a tap while drifting silently unlurk.</para>
        /// </summary>
        private void Step()
        {
            TickWorkTimer();
            TickExit();
            TickTapUp();
        }

        private void TickWorkTimer()
        {
            if (_workTicks <= 0)
            {
                _work = string.Empty;
                return;
            }

            _workTicks--;
            if (_workTicks <= 0)
            {
                _work = string.Empty;
            }
        }

        private void TickExit()
        {
            if (!IsLurked)
            {
                return;
            }

            bool stay = _stay != null && _stay();
            IList<LurkBox> boxes = _boxes != null ? _boxes() : null;

            if (LurkMath.ShouldExitLurk(boxes, _boxIndex, stay, As3X(), LurkX, InLurkWork))
            {
                Lurked(false);
            }
        }

        private void TickTapUp()
        {
            bool upHeld = _locomotion != null && _locomotion.MoveInput.y > 0.5f;
            bool stay = _stay != null && _stay();

            if (stay && upHeld)
            {
                // AS3 increments t_up unconditionally while Up is held on the ground; the `> 10`
                // branch above it is `weapUp` (aim up), which is a different verb and already exists
                // elsewhere in the port — so the counter is kept whole here and only the release
                // decides what the press meant.
                _upTicks++;
                _upHeld = true;
                return;
            }

            if (_upHeld && _upTicks > 0 && _upTicks <= MaxTapTicks && !HorizontalHeld())
            {
                // `_loc1_ || _loc2_` in the oracle is the left/right key pair — a tap-Up *while
                // steering* is a jump-direction input, not a lurk. `rat == 0` is the rat-potion guard;
                // the port has no rat transformation state, so that conjunct is always true and is
                // omitted rather than faked with a seam nothing can answer.
                TryLurk();
            }

            if (!upHeld)
            {
                _upTicks = 0;
                _upHeld = false;
            }
        }

        private bool HorizontalHeld()
        {
            if (_locomotion == null)
            {
                return false;
            }

            Vector2 move = _locomotion.MoveInput;
            return move.x > 0.5f || move.x < -0.5f;
        }

        // ── The verb ────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// AS3 <c>lurk()</c> — scan, snap, and either take cover or unlurk.
        ///
        /// <para><b>A failed scan un-lurks rather than doing nothing.</b> The oracle's
        /// <c>else { this.armorAbil(); }</c> is the armour-ability toggle; the port's equivalent is
        /// <see cref="PlayerArmourAbilityTicker"/>, which polls <c>N</c> itself, so nothing is needed
        /// there. What <i>is</i> needed is the other half of the oracle's shape: pressing the lurk key
        /// while already lurked has to get you out, and the oracle reaches that through
        /// <c>unlurk()</c> on the same key. A scan that finds nothing while lurked is therefore an
        /// exit, not a no-op.</para>
        /// </summary>
        private void TryLurk()
        {
            if (IsLurked)
            {
                Lurked(false);
                return;
            }

            Vector2 pos = _positionAs3 != null ? _positionAs3() : Vector2.zero;
            LurkPlacement placement = LurkMath.TryLurk(
                _boxes != null ? _boxes() : null,
                _tileIsLurk,
                pos.x,
                pos.y);

            if (!placement.Lurked)
            {
                return;
            }

            IsLurked = true;
            LurkTip = placement.LurkTip;
            LurkX = placement.LurkX;
            _boxIndex = placement.BoxIndex;
            _work = WorkLurk;
            _workTicks = LurkWorkTicks;

            // The animation variant is the cover grade, which is what picks lurk1/lurk2/lurk3 out of
            // the player's definition — the three are distinct CLIPS in the shipped asset, not frames
            // (see RemoteAnimStateIds).
            Play(AnimationAction.Lurk, Mathf.Max(0, placement.LurkTip - 1));
        }

        /// <summary>AS3 <c>unlurk()</c> plus the <c>lurked = false</c> every exit path shares.</summary>
        private void Lurked(bool value)
        {
            if (!value)
            {
                if (IsLurked)
                {
                    _work = WorkUnlurk;
                    _workTicks = UnlurkWorkTicks;
                    Play(AnimationAction.Unlurk, 0);
                }

                IsLurked = false;
                LurkTip = 0;
                _boxIndex = LurkMath.Nothing;
                return;
            }

            IsLurked = true;
        }

        private void Play(AnimationAction action, int variant)
        {
            if (_animation == null)
            {
                // On the player's own root, put there by PlayerRigBuilder. Fetched lazily because the
                // rig is built in the same frame this component is added, and not always before it.
                _animation = GetComponent<CharacterAnimationDriver>();
            }

            _animation?.TriggerAction(action, variant);
        }

        private float As3X()
        {
            return _positionAs3 != null ? _positionAs3().x : 0f;
        }
    }
}
