using PFE.Entities.Units;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The locomotion collaborator of <see cref="ArmedShooterBrain"/> — the flyer half of AS3
    /// <c>UnitRaider.control()</c> (<c>:938</c> arm-on-target-above, <c>:955-971</c> arm-after-fall,
    /// <c>:974-980</c> the bob, <c>:1288-1334</c> steer/hover/land), the jump request
    /// (<c>:1179-1182</c>), the drop-through decision, and the chase's ground reactions (the ledge
    /// half-hop <c>:1372-1375</c>, the <c>turnX</c> wall turn-or-jump <c>:1379-1414</c>), extracted
    /// from the fused brain by thread K. Behavior is identical to the fused methods it replaced;
    /// only the unit surface they touched moved behind <see cref="IArmedShooterModuleHost"/>.
    ///
    /// <para><b>The steering is the oracle's shape, not its arithmetic.</b> AS3 accumulates into
    /// <c>dx</c>/<c>dy</c> and lets <c>forces()</c> damp the result; the port's brain seam is a
    /// <i>desired speed</i> (<see cref="IArmedShooterModuleHost.MoveHorizontal"/>) and a <i>desired
    /// velocity</i> (<see cref="IArmedShooterModuleHost.SetVerticalSpeed"/>), because the motor owns
    /// the velocity's storage. So the current velocity is read back, the thrust vector is computed
    /// the same way — normalised, capped at <c>accel</c>, scaled down by <c>dist²/10000</c> inside
    /// 100 px — and the two are added, exactly as <c>dx += spd.x</c> does. The 0.85 hover damping is
    /// applied to the same read-back velocity rather than replaced by a hard stop.</para>
    /// </summary>
    public sealed class ArmedShooterLocomotionModule : IArmedShooterLocomotionModule
    {
        /// <summary>
        /// <c>UnitRaider.as:974-980</c> — <c>t_float += 0.0512</c> per frame, then
        /// <c>floatX = sin(t_float)</c>, <c>floatY = cos(t_float) * 2</c>. The constant is the oracle's,
        /// not a tuning knob.
        /// </summary>
        const float FloatPhaseStep = 0.0512f;

        /// <summary>How long a flying unit must stay in floor contact before it lands (<c>:1313-1327</c>).</summary>
        const int LandingTicks = 20;

        /// <summary>
        /// <c>UnitRaider.as:1293-1294</c> — <c>dx *= 0.85; dy *= 0.85;</c>, the hover's per-frame damping.
        /// The oracle <b>bleeds</b> a hovering flyer's velocity; it does not stop it. Stopping it is
        /// what made a griffin look pinned in place instead of coasting to a halt inside its stand-off
        /// radius.
        /// </summary>
        const float HoverDamping = 0.85f;

        /// <summary>Airborne ticks before <c>isFly</c> arms (<c>UnitRaider.as:955-966</c>, <c>t_fall &gt; 6</c>).</summary>
        const int FlyAfterFallTicks = 6;

        /// <summary>The target's height above the unit that arms flight outright (<c>:938</c>, 80 px).</summary>
        const float FlyOnTargetAbovePixels = 80f;

        readonly IArmedShooterModuleHost _host;

        /// <summary>
        /// AS3 <c>Unit.isFly</c> (<c>Unit.as:284</c>) — the runtime flight state, as opposed to the
        /// host's <c>IsFlyer</c> capability.
        ///
        /// <para><b>Two writers, both from <c>UnitRaider.control()</c>:</b>
        /// <c>:938</c> (<c>if(flyer &amp;&amp; celDY &lt; -80) isFly = true</c> — the target is well
        /// above) and <c>:955-971</c> (six airborne ticks), and one clearer, <c>:1313-1331</c> (twenty
        /// ticks of floor contact). The port's <c>TargetDeltaY</c> is the negation of the oracle's
        /// <c>celDY</c> because the port's Y grows upward, so the oracle's <c>&lt; -80</c> is
        /// <c>&gt; 80</c> here — the same flip the drop-through decision already relies on.</para>
        /// </summary>
        bool _isFly;

        /// <summary>AS3 <c>t_fall</c> (<c>UnitRaider.as:955-966</c>) — consecutive airborne ticks.</summary>
        int _tFall;

        /// <summary>AS3 <c>t_landing</c> (<c>UnitRaider.as:1313-1327</c>) — consecutive grounded ticks.</summary>
        int _tLanding;

        /// <summary>AS3 <c>t_float</c> (<c>UnitRaider.as:974-980</c>) — the hover bob's phase.</summary>
        float _tFloat;

        /// <summary>
        /// AS3 <c>aiTTurn</c> (<c>Unit.as:352</c>, declared <c>10</c>) — how many more blocked ticks the
        /// unit will try to <i>jump</i> before it commits to going around. Only the wall reaction reads
        /// it; every refusal costs <see cref="ArmedShooterStateMath.WallTurnPenalty"/>.
        /// </summary>
        int _turnTimer = ArmedShooterStateMath.WallTurnInitialTicks;

        public ArmedShooterLocomotionModule(IArmedShooterModuleHost host)
        {
            _host = host;
        }

        /// <summary>
        /// Whether this unit is airborne <i>under its own power</i> right now — the module's answer to
        /// AS3 <c>isFly</c>.
        ///
        /// <para><b>Read by <see cref="ArmedShooterController.IsFlying"/>, which is what turns gravity
        /// off.</b> That link is the whole reason the flag has to be public: <c>UnitFlyPhysics</c> and
        /// <c>TilePhysicsController</c>'s flyer branch were ported and correct, and unreachable, because
        /// no enemy controller ever answered <c>true</c>.</para>
        /// </summary>
        public bool IsFlying => _isFly;

        /// <summary>
        /// The flyer half of <c>UnitRaider.control()</c> — <c>:938</c> (arm on a target well above),
        /// <c>:955-971</c> (arm after six airborne ticks), <c>:974-980</c> (the bob) and
        /// <c>:1288-1334</c> (steer, hover, land).
        ///
        /// <para><b>Both halves of the bob are applied, and the goal is recomputed every tick.</b> The
        /// previous version dropped <c>floatX</c> (a horizontal bob "fighting the motor's
        /// <c>MoveTowards</c>") and steered on <c>EnemyBlackboard.TargetDeltaX/Y</c>. Those deltas are
        /// written <b>only on a sighting commit</b> (<c>EnemySensors.cs:699-700</c>), so they are frozen
        /// the moment line of sight breaks and are <b>zero</b> for a unit that was only ever alerted by
        /// sound — which is a griffin that thrusts at nothing and just bobs up and down in place. The
        /// oracle rewrites <c>celX</c>/<c>celY</c> every frame through <c>setCel</c>; see
        /// <see cref="IArmedShooterModuleHost.TryResolveCelPixels"/>.</para>
        /// </summary>
        public void TickFlight()
        {
            if (!_host.IsFlyer || _host.Controller == null || !_host.Controller.IsAlive)
            {
                _isFly = false;
                return;
            }

            // ── Acquisition ─────────────────────────────────────────────────────────────────────────
            // `if(this.flyer && celDY < -80) isFly = true;` (:938). The port's Y grows upward, so the
            // oracle's negative delta is a positive one here.
            if (_host.Blackboard.HasLastKnownTargetPosition
                && _host.Blackboard.TargetDeltaY > FlyOnTargetAbovePixels)
            {
                _isFly = true;
            }

            // `if(flyer) { if(stay) t_fall = 0; else { ++t_fall; if(t_fall > 6) isFly = true; } }`
            // (:955-971). `stay` is the oracle's grounded flag.
            //
            // ── The landing rule needs a PUSH into the floor, not mere contact ───────────────────
            // `:1313-1331` counts frames in which `turnY < 0`, and `turnY` is written by `run()` when a
            // DOWNWARD move is blocked by the floor. A flyer that merely rests on the floor with
            // `dy == 0` never sets it and therefore never lands. The port's `IsGrounded` is a proximity
            // probe ("is there a tile 2 px under the feet"), which a resting flyer satisfies every
            // tick — so the old test dismounted a griffin the instant it touched down, and a
            // dismounted mercenary is a `sniper` with `moving == false`, i.e. one that stands still for
            // the rest of the fight. A strictly downward velocity is the port's closest equivalent of
            // `turnY < 0`: the unit is driving itself into the floor.
            if (_host.Controller.IsGrounded)
            {
                _tFall = 0;

                bool pressingDown = _host.Controller.VelocityPixelsPerFrame.y < 0f;
                if (_isFly && pressingDown)
                {
                    if (++_tLanding > LandingTicks)
                    {
                        _isFly = false;
                        _tLanding = 0;
                    }
                }
                else
                {
                    // Consecutive contact only: a griffin that touches down, lifts off the floor on
                    // the next bob tick and touches down again has not been pressing into it for
                    // twenty frames.
                    _tLanding = 0;
                }
            }
            else
            {
                _tLanding = 0;
                if (++_tFall > FlyAfterFallTicks) _isFly = true;
            }

            if (!_isFly) return;

            // ── The bob, `:974-980` ─────────────────────────────────────────────────────────────────
            _tFloat += FloatPhaseStep;
            float floatX = Mathf.Sin(_tFloat);
            float floatY = Mathf.Cos(_tFloat) * 2f;

            // ── The goal, AS3 `celX`/`celY` ─────────────────────────────────────────────────────────
            bool hasGoal = _host.TryResolveCelPixels(out Vector2 goalPx, out bool goalIsLiveTarget);

            Vector2 selfCenterPx = EnemySensors.GetUnitCenterPixels(_host.Controller);
            Vector2 delta = hasGoal ? goalPx - selfCenterPx : Vector2.zero;

            // `aiNapr`/`tstor` follow `celDX` in `control()`, and the whole body sprite — the weapon's
            // parent — mirrors on `storona`. Without this a griffin that lost its target never turned,
            // so its gun stayed on the side it was born facing.
            if (hasGoal && Mathf.Abs(delta.x) > 5f)
            {
                _host.ApplyFacing(delta.x > 0f ? 1 : -1);
            }

            // The oracle accumulates into `dx`/`dy` and lets `forces()` damp the result; the port's
            // seam is a desired velocity, so the current one is read back and the thrust added to it.
            // That is what keeps the 0.7 speed cap and the `brake` deadzone in `ApplyFlightBrake`
            // meaningful: they are what stop an accumulating thrust from growing for ever.
            Vector2 velocity = _host.Controller.VelocityPixelsPerFrame;

            // `if(Boolean(celUnit) && rasst2 < this.stalkDist * this.stalkDist)` (:1291-1299) — close
            // enough to a target it can actually SEE: hold station. `celUnit` is a live committed
            // target, not "has ever seen one" — a griffin hunting a last-known position must keep
            // flying to it, which is the whole reason the two cases are separate in the oracle.
            if (goalIsLiveTarget && delta.sqrMagnitude < _host.StalkDistance * _host.StalkDistance)
            {
                // `dx *= 0.85; dx += floatX; dy += floatY;`
                //
                // The horizontal half coasts to rest and then sways on the spot. It is written this
                // way rather than as one `dx * 0.85 + floatX` because the measured velocity already
                // contains last tick's `floatX`, and feeding the bob back through a 0.85 filter
                // integrates it: `v = 0.85 v + 1` settles at 6.7 px/frame, a griffin sliding sideways
                // across the room. The oracle is safe from that only because `brake = 1` absorbs a
                // bob of 0.5 (`UnitFlyPhysics` documents the pairing for `UnitNPC`); `UnitRaider`'s
                // bob is 2, four times the value the deadzone was sized for.
                float hoverX = velocity.x * HoverDamping;
                if (Mathf.Abs(hoverX) < 1f)
                {
                    hoverX = floatX;
                }

                _host.MoveHorizontal(hoverX);
                _host.SetVerticalSpeed(floatY);
                return;
            }

            // `else { spd.x = celX - X; spd.y = celY - (Y - scY/2); norma(spd, min(accel,
            // accel * dist² / 10000)); dx += spd.x + floatX; dy += spd.y + floatY; }` (:1300-1325).
            float accel = _host.Controller.Definition != null && _host.Controller.Definition.acceleration > 0f
                ? _host.Controller.Definition.acceleration
                : 2f;

            float distSq = delta.sqrMagnitude;
            float thrust = Mathf.Min(accel, accel * distSq / 10000f);

            Vector2 step;
            if (distSq > 0.0001f)
            {
                step = delta * (thrust / Mathf.Sqrt(distSq));
            }
            else
            {
                step = Vector2.zero;
            }

            // Horizontal accumulates (momentum toward the goal, capped by the flyer brake); vertical
            // is commanded outright. The vertical bob is deliberately NOT fed back into the command —
            // same integration argument as the hover above, and on this axis it would be a slow climb
            // to the ceiling rather than a sway.
            _host.MoveHorizontal(velocity.x + step.x);
            _host.SetVerticalSpeed(step.y + floatY);
        }

        /// <summary>
        /// The drop-through decision — a combat-state unit whose target is well below drops through
        /// one-way platforms, unless it is already near the room floor.
        /// </summary>
        public void TickDropThrough()
        {
            if (_host.Controller == null) return;
            if (_host.FamilyState == 2 || _host.FamilyState == 3 || _host.FamilyState == 4)
            {
                bool targetBelow = _host.Blackboard.HasLastKnownTargetPosition && _host.Blackboard.TargetDeltaY > 80f;
                bool nearFloor = _host.TileQuery != null && UnitDropThroughMath.IsNearRoomFloor(
                    _host.Controller.transform.position.y * 100f, _host.TileQuery.OriginPixel.y);
                _host.SetDropThroughPlatforms(targetBelow && !nearFloor);
            }
            else
            {
                _host.SetDropThroughPlatforms(false);
            }
        }

        /// <summary>
        /// AS3 <c>UnitRaider.control()</c>'s jump request (<c>:1179-1182</c>) — <c>aiVNapr &lt; 0 &amp;&amp;
        /// this.aiJump &lt;= 0 &amp;&amp; aiTCh % 2 == 1 &amp;&amp; this.checkJump()</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>This method never fired, and the proof is arithmetic.</b> The old body had two gates
        /// that cannot both hold:</para>
        /// <list type="bullet">
        /// <item><description><c>_blackboard.TargetDeltaY &lt; -40f</c> — and <c>TargetDeltaY</c> is
        /// <i>target centre minus this unit's eye</i> (<c>EnemySensors.cs:713</c>), where the eye is the
        /// body's centre (<c>GetEyePositionPixels</c>). For two 70 px bodies that reduces to
        /// <i>feet − feet</i>, so the test means <b>"the target is 40 px BELOW me"</b>.</description></item>
        /// <item><description><c>UnitJumpMath.ShouldJump(feet + 30, LastKnownTargetPosition.y)</c> — and
        /// the stored position is the target's <b>feet</b> (<c>EnemySensors.cs:710</c>), so this means
        /// <b>"the target's feet are 70 px ABOVE mine"</b>.</description></item>
        /// </list>
        /// <para>A body that must be simultaneously 40 px below and 70 px above is dead code, which is why
        /// no raider has ever jumped in this port — and why a 40 px lip, which the motor's 10 px step-up
        /// cannot take, left them pushing at the geometry.</para>
        ///
        /// <para><b>The oracle's four terms, restored one for one:</b></para>
        /// <list type="number">
        /// <item><b>the state</b> — <c>aiState == 2 || 3 || 6 || 8</c>. The port has no state 6 (its
        /// grenade arm is not a movement state), so 2, 3 and 8.</item>
        /// <item><b>the cooldown</b> — <c>aiJump &lt;= 0</c>, armed by every <c>jump()</c> call.</item>
        /// <item><b>the parity gate</b> — <c>aiTCh % 2 == 1</c>. Read from the state timer rather than
        /// from the tick index, because this brain <i>has</i> the oracle's counter: it is decremented
        /// every tick exactly as <c>:692-695</c> does and re-armed every 100..199 ticks by the chase
        /// re-roll, so its parity is the oracle's.</item>
        /// <item><b>the target overhead</b> — <c>aiVNapr &lt; 0</c>, i.e. <c>celDY &lt; -40</c>, i.e.
        /// <see cref="UnitJumpMath.ShouldJump"/> on the two quantities the oracle compares: the
        /// <b>target's centre</b> against this unit's <b>top</b>. Both are recovered from the blackboard's
        /// own centre-to-centre delta, which is what <c>ZombieBrain.UpdateJump</c> already does — no
        /// second position definition, and no dependence on the feet-stored last-known position.</item>
        /// <item><b>grounded + headroom</b> — <c>jump()</c>'s <c>if(stay)</c> and
        /// <c>checkJump()</c>'s four probes, the same <see cref="IArmedShooterModuleHost.HasJumpHeadroom"/>
        /// the zombie uses.</item>
        /// </list>
        /// </remarks>
        public void TickJump(int tickIndex)
        {
            if (_host.Controller == null || !_host.Controller.IsGrounded) return;
            if (_host.JumpCooldownTicks > 0) return;

            if (_host.FamilyState != 2 && _host.FamilyState != 3 && _host.FamilyState != 8) return;

            // AS3 `aiTCh % 2 == 1` — every other tick.
            if (_host.StateTimer % 2 != 1) return;

            // `aiVNapr < 0`: the target's centre is more than 40 px above this unit's top.
            if (!IsTargetAbove()) return;

            if (_host.Controller.Stats == null || _host.Controller.Stats.JumpForce <= 0f) return;
            if (!_host.HasJumpHeadroom()) return;

            JumpScaled(1f);
        }

        /// <summary>
        /// <c>aiVNapr &lt; 0</c> (<c>:930-932</c>) — is the target above this unit's top by more than
        /// 40 px?
        ///
        /// <para><b>Why the centre and not the feet.</b> AS3 compares <c>celY</c> (the target's centre,
        /// <c>setCel</c>: <c>param1.Y - param1.scY/2</c>) against <c>Y1 = Y - scY</c> (this unit's top).
        /// The blackboard carries the same difference in centre-to-centre form, so both ends are
        /// recovered from it rather than from a stored feet position — the two agree by construction with
        /// <c>ZombieBrain.UpdateJump</c>, which reads the identical pair.</para>
        /// </summary>
        bool IsTargetAbove()
        {
            if (!_host.Blackboard.HasLastKnownTargetPosition) return false;

            Vector2 eyePx = _host.GetEyePositionPixels();
            float halfHeightPx = UnitHeightPixels * 0.5f;
            float unitTopPx = eyePx.y + halfHeightPx;
            float targetCentrePx = eyePx.y + _host.Blackboard.TargetDeltaY;

            return UnitJumpMath.ShouldJump(unitTopPx, targetCentrePx);
        }

        /// <summary><c>aiVNapr == 1</c> — the target's centre is more than 40 px <b>below</b> this unit's
        /// top. The mirror of <see cref="IsTargetAbove"/>, on the same measurement.</summary>
        bool IsTargetBelow()
        {
            if (!_host.Blackboard.HasLastKnownTargetPosition) return false;

            Vector2 eyePx = _host.GetEyePositionPixels();
            float unitTopPx = eyePx.y + UnitHeightPixels * 0.5f;
            float targetCentrePx = eyePx.y + _host.Blackboard.TargetDeltaY;

            return ArmedShooterStateMath.IsTargetBelow(
                unitTopPx, targetCentrePx, UnitJumpMath.TargetAboveJumpPixels);
        }

        /// <summary><c>celDY &gt; 100</c> — the target is far enough below that a jump would carry this
        /// unit away from it. Read by the wall reaction (<c>:1392</c>).</summary>
        bool IsTargetWellBelow()
        {
            if (!_host.Blackboard.HasLastKnownTargetPosition) return false;

            Vector2 eyePx = _host.GetEyePositionPixels();
            float unitTopPx = eyePx.y + UnitHeightPixels * 0.5f;
            float targetCentrePx = eyePx.y + _host.Blackboard.TargetDeltaY;

            return ArmedShooterStateMath.IsTargetBelow(
                unitTopPx, targetCentrePx, ArmedShooterStateMath.WallJumpTargetBelowPixels);
        }

        /// <summary>This unit's body height in pixels, for the two <c>celDY</c> comparisons.</summary>
        float UnitHeightPixels => (_host.Controller != null && _host.Controller.Stats != null)
            ? _host.Controller.Stats.Height * 100f
            : 70f;

        /// <summary>
        /// AS3 <c>UnitRaider.jump(param1)</c> (<c>:574-601</c>) — an impulse of <c>jumpdy * magnitude</c>
        /// plus the forward shove, and the cooldown the call itself arms.
        /// </summary>
        /// <remarks>
        /// <para><b>The cooldown belongs to <c>jump()</c>, not to its callers.</b>
        /// <c>aiJump = Math.floor(30 + Math.random() * 50)</c> is the first line of the oracle's function,
        /// before the <c>if(stay)</c> that applies the impulse — so <i>every</i> jump site arms it, and a
        /// ledge hop therefore suppresses the next overhead jump. Arming it at one call site (as the port
        /// did) would leave the other three sites free to re-jump every tick.</para>
        ///
        /// <para><b>The shove is real and it is what makes a raider look lively.</b>
        /// <c>if(aiNapr == -1) dx *= 0.8; else dx += storona * accel * 2;</c> — a jump carries the unit
        /// two acceleration units in its facing direction. <c>AddForce</c> is the port's <c>dx +=</c>
        /// (both are px/frame against the motor's <c>dx</c>), and the <c>* 0.8</c> damping on the
        /// leftward case is <b>not</b> modelled: the seam offers a desired speed, not a velocity, so there
        /// is nothing to scale. Recorded rather than faked, because the asymmetry is the oracle's own
        /// (it is a `if`/`else`, not a mirror) and reproducing half of it would be worse than reproducing
        /// none.</para>
        /// </remarks>
        public void JumpScaled(float magnitude)
        {
            // `this.aiJump = Math.floor(30 + Math.random() * 50);` — the oracle's FIRST line, before the
            // `if(stay)` that applies the impulse. So a jump attempted in mid-air still costs the
            // cooldown, and arming it after the grounded test would let a falling raider re-arm every
            // tick and land with a full cooldown instead of a spent one.
            //
            // An int draw: the float overload is inclusive of its upper bound and can produce 80, one
            // tick longer than the oracle can ever give.
            _host.JumpCooldownTicks = UnitJumpMath.CooldownTicks(
                UnityEngine.Random.Range(0, UnitJumpMath.CooldownRollRange));

            float jumpForce = (_host.Controller != null && _host.Controller.Stats != null)
                ? _host.Controller.Stats.JumpForce
                : 0f;

            // `Unit.as:1890`'s `jumpdy <= 0` refusal — `bigrobot` carries 0, so "cannot jump" is a real
            // data property and not a missing value.
            if (jumpForce <= 0f) return;

            // `jump()`'s `if(stay)`. Every caller checks grounded too, but this is the gate the oracle
            // puts inside the function and it is the only one that cannot be forgotten by a new caller.
            if (_host.Controller == null || !_host.Controller.IsGrounded) return;

            _host.JumpVertical(jumpForce * magnitude);

            if (_host.Motor != null)
            {
                float accel = _host.Controller.Stats != null ? _host.Controller.Stats.Acceleration : 0f;
                if (accel > 0f)
                {
                    int facing = _host.Controller.FacingDirection >= 0 ? 1 : -1;
                    _host.Motor.AddForce(new Vector2(facing * accel * 2f, 0f));
                }
            }
        }

        /// <summary>
        /// AS3's <c>dx = …</c> — <b>assign</b> the horizontal velocity — expressed through a seam that
        /// only offers an acceleration-limited target speed.
        /// </summary>
        /// <remarks>
        /// <para><b>Why the plain seam is not enough.</b> <see cref="IArmedShooterModuleHost.MoveHorizontal"/>
        /// sets the motor's <i>desired</i> speed and the motor walks <c>dx</c> toward it at its own
        /// acceleration, so a target of −2·runSpeed held for a single tick moves <c>dx</c> by one
        /// acceleration step and never reverses it. The oracle's state-4 flinch <i>assigns</i>
        /// <c>dx</c>, so the unit leaves at −2·runSpeed instantly and then spends several frames being
        /// pulled back by <c>dx += accel</c> — which is what reads as a hop backwards rather than as a
        /// stutter. Doing it with a target speed produces a vertical jump with no visible retreat, i.e.
        /// the animation without the behaviour.</para>
        ///
        /// <para><b>How it is expressed.</b> <c>AddForce</c> is the seam's <c>dx +=</c>, so adding
        /// <c>v − dx</c> <i>is</i> <c>dx = v</c> — exact, and it leaves the subsequent decay to the
        /// motor's own <c>MoveTowards</c> on the next ticks, which is the same shape as the oracle's
        /// per-frame <c>dx += accel</c>. The desired speed is set too, so a motor-less brain (the
        /// <c>UnitController</c> path) still gets the intent.</para>
        /// </remarks>
        public void SetHorizontalVelocity(float speedPixelsPerFrame)
        {
            if (_host.Motor == null)
            {
                _host.MoveHorizontal(speedPixelsPerFrame);
                return;
            }

            _host.Motor.AddForce(new Vector2(speedPixelsPerFrame - _host.Motor.State.Velocity.x, 0f));
            _host.Motor.SetDesiredHorizontalSpeed(speedPixelsPerFrame);
        }

        /// <summary>
        /// The chase's two ground reactions — the ledge half-hop (<c>:1372-1375</c>) and the
        /// <c>turnX</c> wall turn-or-jump (<c>:1379-1414</c>).
        /// </summary>
        /// <returns>
        /// The direction to move this tick. Usually <paramref name="moveDir"/>; flipped when the wall
        /// reaction decides to turn away.
        /// </returns>
        /// <remarks>
        /// <para><b>Where <c>turnX</c> comes from, since the port has no physics latch.</b> AS3's
        /// collision pass sets <c>turnX = -sign(dx)</c> when a horizontal move is blocked
        /// (<c>Unit.as:2070</c>, <c>:2080</c>) and the state body consumes it on the next frame. The
        /// motor's <c>WallLeft</c>/<c>WallRight</c> are that same fact, kept per step
        /// (<c>TilePhysicsController.MoveSingleStep</c>) — so the module reads the flag the physics pass
        /// just set instead of a latch, which is the same information one frame earlier.</para>
        ///
        /// <para><b>The two branches of the wall reaction are not symmetric.</b>
        /// <c>if(celDX * aiNapr &lt; 0)</c> — the wall is <i>behind</i> the target, so turning away from
        /// it also turns away from the target — is taken immediately and refreshes the patience timer.
        /// The other branch, where the wall is <i>between</i> the unit and its target, tries to jump:
        /// 10 % of frames, a ceiling, a target far below, or no headroom each refuse, and a refusal
        /// costs ten ticks of the timer. Two refusals force the turn. So a blocked raider hops about
        /// once and then commits to going around, rather than bouncing in place.</para>
        ///
        /// <para><b>Both are gated on the unit being grounded, and neither runs for a flyer</b> — the
        /// caller has already excluded <c>isFly</c>, and AS3's <c>stay</c> tests sit inside the
        /// non-flying branch of the movement ladder.</para>
        /// </remarks>
        public int HandleChaseObstacles(int moveDir)
        {
            if (_host.Controller == null || _host.TileQuery == null || _host.TileQuery.Room == null) return moveDir;
            if (!_host.Controller.IsGrounded) return moveDir;

            // ── `if(stay && isrnd(0.5) && aiVNapr <= 0 && (shX1 > 0.5 && aiNapr < 0 || shX2 > 0.5 &&
            // aiNapr > 0)) _loc2_ = 0.5;` — the chase's only ledge reaction.
            bool atEdge = UnitOverhangMath.IsAtEdgeToward(
                moveDir,
                _host.Controller.OverhangLeft,
                _host.Controller.OverhangRight,
                UnitOverhangMath.ChaseEdgeThreshold);

            if (ArmedShooterStateMath.ShouldHopAtLip(
                    grounded: true,
                    roll: UnityEngine.Random.value,
                    targetBelow: IsTargetBelow(),
                    atEdgeTowardDirection: atEdge))
            {
                JumpScaled(ArmedShooterStateMath.ChaseLipHopMagnitude);
            }

            if (_host.Motor == null) return moveDir;

            // `turnX` — the direction that turns away from the wall.
            bool wallAhead = moveDir < 0 ? _host.Motor.State.WallLeft : _host.Motor.State.WallRight;
            if (!wallAhead) return moveDir;

            int turnX = moveDir < 0 ? 1 : -1;

            // `if(celDX * aiNapr < 0) { aiNapr = this.tstor = turnX; aiTTurn = floor(rand*20) + 5; }`
            if (_host.Blackboard.TargetDeltaX * moveDir < 0f)
            {
                _host.MoveDirection = turnX;
                _host.ApplyFacing(turnX);
                _turnTimer = ArmedShooterStateMath.WallTurnTicks(
                    UnityEngine.Random.Range(0, ArmedShooterStateMath.WallTurnRollRange));
                return turnX;
            }

            // `--aiTTurn; if(refused) aiTTurn -= 10; else _loc2_ = 1;`
            _turnTimer--;

            if (ArmedShooterStateMath.ShouldJumpAtWall(
                    hitCeiling: _host.Motor.State.HitCeiling,
                    targetWellBelow: IsTargetWellBelow(),
                    hasHeadroom: _host.HasJumpHeadroom(),
                    roll: UnityEngine.Random.value))
            {
                JumpScaled(1f);
            }
            else
            {
                _turnTimer -= ArmedShooterStateMath.WallTurnPenalty;
            }

            // `if(aiTTurn < 0 && stay) { aiNapr = this.tstor = turnX; aiTTurn = …; }`
            if (ArmedShooterStateMath.ShouldTurnAtWall(_turnTimer, _host.Controller.IsGrounded))
            {
                _turnTimer = ArmedShooterStateMath.WallTurnTicks(
                    UnityEngine.Random.Range(0, ArmedShooterStateMath.WallTurnRollRange));
                _host.MoveDirection = turnX;
                _host.ApplyFacing(turnX);
                return turnX;
            }

            return moveDir;
        }
    }
}
