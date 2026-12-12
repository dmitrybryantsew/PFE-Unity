using PFE.Data.Definitions;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The zebra's invisibility cloak, as a state record — AS3 <c>UnitZebra</c>'s three fields
    /// <c>shine</c>, <c>shine2</c> and <c>vis.alpha</c> (<c>fe/unit/UnitZebra.as:11-13</c>).
    /// </summary>
    /// <remarks>
    /// <para><b>Why the oracle needs three numbers to say "invisible".</b> <c>shine</c> is a 0..150
    /// <i>opacity × 100</i>, and it is not the drawn value: <c>vis.alpha</c> chases it at 0.1 per tick,
    /// so the body fades rather than popping. <c>shine2</c> is a 20-tick hold that suspends the decay
    /// while the zebra is moving, which is what makes a moving zebra "slightly visible" instead of a
    /// strobe. A port that collapsed this to a boolean would be a different mechanic, not a
    /// simplification of this one.</para>
    /// </remarks>
    public struct ZebraCloakState
    {
        /// <summary>AS3 <c>shine</c> — opacity × 100, 0..150. Above 100 the body is simply opaque.</summary>
        public int Shine;

        /// <summary>AS3 <c>shine2</c> — ticks of "hold" before the decay resumes.</summary>
        public int Shine2;

        /// <summary>
        /// AS3 <c>vis.alpha</c> — the value actually drawn, chasing <c>Shine / 100</c>. <b>Not clamped
        /// to 1</b>: a shot copies a reveal <i>radius</i> (500) into <c>Shine</c>, so the target is 5.0
        /// and the fade passes 1. The presentation seam clamps.
        /// </summary>
        public float Alpha;
    }

    /// <summary>
    /// One tick's inputs to <see cref="ZebraCloakMath.Step"/> — everything the oracle reads from the
    /// unit and the world while it decides how visible a zebra is.
    /// </summary>
    public readonly struct ZebraCloakInputs
    {
        /// <summary>AS3 <c>red</c> — the placement authored <c>red="1"</c>. Skips the whole block.</summary>
        public readonly bool IsRed;

        /// <summary>AS3 <c>World.w.pers.infravis &gt; 0</c> — the player's see-through-cloak perk.</summary>
        public readonly bool Infravis;

        /// <summary>AS3 <c>sost &gt; 1</c> — knocked down, dying or dead.</summary>
        public readonly bool IsDown;

        /// <summary>AS3 <c>isShoot</c> — the unit fired a <i>ranged</i> shot this tick.</summary>
        public readonly bool Fired;

        /// <summary>AS3 <c>currentWeapon.shine</c> — the reveal radius of the weapon that fired.</summary>
        public readonly int WeaponShine;

        /// <summary>AS3 <c>dx</c> — this frame's horizontal movement, pixels.</summary>
        public readonly float Dx;

        /// <summary>AS3 <c>dy</c> — this frame's vertical movement, pixels.</summary>
        public readonly float Dy;

        /// <summary>AS3 <c>showThis()</c> — the player could see this unit (range + occlusion).</summary>
        public readonly bool LineOfSight;

        /// <summary>AS3 <c>aiTCh</c> — the state timer; the increment happens only on <c>% 10 == 5</c>.</summary>
        public readonly int AiTCh;

        /// <summary>AS3 <c>attackerType</c> — 0 means a contact attacker with no weapon to swing.</summary>
        public readonly int AttackerType;

        /// <summary>AS3 <c>aiAttack</c> — the unit is in an attacking state (3, 4, 6 or 8).</summary>
        public readonly bool AttackHeld;

        public ZebraCloakInputs(
            bool isRed, bool infravis, bool isDown, bool fired, int weaponShine,
            float dx, float dy, bool lineOfSight, int aiTCh, int attackerType, bool attackHeld)
        {
            IsRed = isRed;
            Infravis = infravis;
            IsDown = isDown;
            Fired = fired;
            WeaponShine = weaponShine;
            Dx = dx;
            Dy = dy;
            LineOfSight = lineOfSight;
            AiTCh = aiTCh;
            AttackerType = attackerType;
            AttackHeld = attackHeld;
        }
    }

    /// <summary>
    /// The result of one tick: the new cloak state plus the two derived answers, each sampled at the
    /// point the oracle samples it.
    /// </summary>
    public readonly struct ZebraCloakResult
    {
        public readonly ZebraCloakState State;

        /// <summary>
        /// AS3 <c>invis</c> (<c>UnitZebra.as:110</c>) — <b>sampled in <c>control()</c>, i.e. before the
        /// fade advances this tick</b>. This is the flag other units' targeting reads
        /// (<c>Sats.as:464</c>, <c>UnitPet.as:387</c>, <c>UnitTurret.as:549</c>,
        /// <c>UnitNPC.as:449</c>).
        /// </summary>
        public readonly bool IsCloaked;

        public ZebraCloakResult(in ZebraCloakState state, bool isCloaked)
        {
            State = state;
            IsCloaked = isCloaked;
        }
    }

    /// <summary>
    /// <c>UnitZebra</c>'s cloak, transcribed from <c>fe/unit/UnitZebra.as</c> — the one zebra mechanic
    /// that never reached the port.
    /// </summary>
    /// <remarks>
    /// <para><b>The oracle, line by line.</b> <c>control()</c> (<c>:100-112</c>) runs first and only
    /// ever <i>reveals</i>: infra-vision pins <c>shine</c> to 100, <c>sost &gt; 1</c> pins it to 100, and
    /// then <c>invis = shine &lt; 15</c>. <c>animate()</c> (<c>:35-98</c>) then advances the fade. The
    /// split matters because the two answers are sampled on opposite sides of the advance: a zebra whose
    /// <c>shine</c> drops below 15 this tick is <i>not</i> yet <c>invis</c> this tick.</para>
    ///
    /// <para><b>The movement increment is gated four ways</b> (<c>:40-58</c>): <c>shine &lt; 150</c>,
    /// <c>|dx| &gt; 2 || |dy| &gt; 2</c>, <c>aiTCh % 10 == 5</c> and <c>showThis()</c>. It adds 15 when
    /// the unit is moving faster than 10 px/frame and 5 otherwise, and arms the 20-tick hold. A zebra
    /// therefore creeps at a low alpha for a long time and only becomes solid after ~2 s of running.</para>
    ///
    /// <para><b>Firing reveals, and so does closing to contact.</b> <c>:63-67</c> copies the weapon's
    /// <c>shine</c> (a reveal radius, 500 by default) into <c>shine</c> when <c>isShoot</c> is set, which
    /// is why the wiki's assassin is "invisible unless firing". <c>:53-56</c> pins a <i>contact</i>
    /// attacker (<c>attackerType == 0</c>) to 100 while it is in an attacking state, because such a unit
    /// has no weapon to reveal it with. Melee weapons do <b>not</b> set <c>isShoot</c> — <c>WClub.shoot</c>
    /// overrides <c>Weapon.shoot</c> without calling it — so a sword swing alone does not reveal a zebra.</para>
    ///
    /// <para><b>Everything here is a pure function of the numbers.</b> The Unity half — reading the
    /// placement, the perk, the tile query — lives in <see cref="ArmedShooterBrain"/>, so the arithmetic
    /// can be pinned by the offline harness (see <c>ZebraCloakMathTests</c>).</para>
    /// </remarks>
    public static class ZebraCloakMath
    {
        /// <summary>AS3 <c>shine</c> ceiling (<c>UnitZebra.as:40</c> — <c>if(shine &lt; 150)</c>).</summary>
        public const int MaxShine = 150;

        /// <summary>AS3 <c>shine</c> at which the body is fully opaque (<c>shine / 100</c> clamps to 1).</summary>
        public const int FullShine = 100;

        /// <summary>AS3 <c>invis = shine &lt; 15</c> (<c>:110</c>).</summary>
        public const int InvisibleShine = 15;

        /// <summary>
        /// The alpha a body drawn from <see cref="InvisibleShine"/> has — <c>15 / 100</c>. The only
        /// consumer is a replicated mirror, which carries the alpha and not the shine: at and below
        /// this opacity the unit counts as cloaked. Written as the same division <see cref="AlphaFor"/>
        /// performs so the two compare exactly rather than to within a rounding error.
        /// </summary>
        public const float CloakAlphaThreshold = InvisibleShine / 100f;

        /// <summary>AS3 <c>shine2 = 20</c> (<c>:52</c>) — ticks of hold before the decay resumes.</summary>
        public const int HoldTicks = 20;

        /// <summary>AS3 <c>vis.alpha += 0.1</c> (<c>:82</c>).</summary>
        public const float AlphaStep = 0.1f;

        /// <summary>AS3 <c>isVis = vis.alpha &gt; 0.5</c> (<c>:96</c>).</summary>
        public const float BodyVisibleAlpha = 0.5f;

        /// <summary>AS3 <c>1000 * 1000</c> px² range gate in <c>showThis()</c> (<c>:130</c>).</summary>
        public const float MaxSightDistancePixels = 1000f;

        /// <summary>AS3 <c>World.maxdelta</c> (<c>fe/World.as:52</c>) — <c>showThis()</c>'s sample spacing.</summary>
        public const float As3MaxDeltaPixels = 9f;

        /// <summary>AS3 <c>Y - scY * 0.6</c> — the body point <c>showThis()</c> aims at.</summary>
        public const float ChestFraction = 0.6f;

        /// <summary>
        /// AS3 <c>UnitZebra.damage():114-120</c> — <c>param1 * 0.3</c> when the shot's owner is a
        /// <c>fraction='4'</c> (<see cref="FactionType.Robot"/>) unit.
        /// </summary>
        /// <remarks>
        /// <para><b>The other half of <c>UnitZebra</c>, and the reason it lives in this file.</b>
        /// <c>UnitZebra</c> overrides exactly two things: <c>control()</c>/<c>animate()</c> (the cloak)
        /// and <c>damage()</c> (this). Both are answers about the same body, both were un-ported, and
        /// both are pure arithmetic — keeping them together means one file carries the whole of the
        /// oracle's zebra behaviour rather than one greppable half and one lost one.</para>
        ///
        /// <para><b>Why the robots in particular.</b> <c>fraction</c> is the team id
        /// (<c>Unit.as:78-86</c>): the raiders are <c>2</c>, the wildlife <c>1</c>, and the
        /// Enclave's machines <c>4</c> — <c>ranger</c>, <c>encl</c>, <c>hellhound</c>,
        /// <c>sentinel</c>, the <c>dron</c> family. So a zebra shrugs off four fifths of a robot's
        /// fire while a raider's bullet hits it for full value. The player is <c>F_PLAYER = 100</c>
        /// and is <b>not</b> affected: this is a faction vendetta, not a general armour bonus.</para>
        /// </remarks>
        public const float RobotDamageScale = 0.3f;

        /// <summary>
        /// The multiplier <c>UnitZebra.damage()</c> applies to an incoming hit, by the attacking
        /// unit's faction. <c>1</c> for everything but a robot.
        /// </summary>
        /// <remarks>
        /// <b>Neutral is not robot.</b> A <c>DamageContext</c> built with no owner defaults to
        /// <see cref="FactionType.Neutral"/> (<c>Unit.as:454</c>), and the safe direction for a value
        /// that means "somebody hit me" is full damage — an under-damaging hit is invisible, an
        /// over-damaging one is not.
        /// </remarks>
        public static float DamageScaleAgainst(FactionType attackerFaction) =>
            attackerFaction == FactionType.Robot ? RobotDamageScale : 1f;

        /// <summary>AS3 <c>shine</c> after the constructor of a <c>red="1"</c> placement (<c>:26-30</c>).</summary>
        public static ZebraCloakState Opaque => new ZebraCloakState
        {
            Shine = FullShine,
            Shine2 = 0,
            Alpha = 1f,
        };

        /// <summary>AS3 <c>shine / 100</c> — the alpha the fade is chasing.</summary>
        public static float AlphaFor(int shine) => shine / 100f;

        /// <summary>AS3 <c>vis.alpha &gt; 0.5</c> — <c>isVis</c>, the "the body is on screen" answer.</summary>
        public static bool IsBodyVisible(in ZebraCloakState state) => state.Alpha > BodyVisibleAlpha;

        /// <summary>
        /// AS3 <c>invis = shine &lt; 15</c>. Note this reads <c>shine</c>, not <c>alpha</c>: the two
        /// disagree by up to one ramp tick, and the oracle's targeting uses this one.
        /// </summary>
        public static bool IsInvisible(in ZebraCloakState state) => state.Shine < InvisibleShine;

        /// <summary>
        /// AS3 <c>aiAttack</c> (<c>UnitRaider.as:1441-1449</c>) — <c>aiState</c> 3, 4, 6 or 8.
        /// </summary>
        public static bool IsAttacking(int familyState) =>
            familyState == 3 || familyState == 4 || familyState == 6 || familyState == 8;

        /// <summary>
        /// Advance one tick — AS3 <c>UnitZebra.control()</c> followed by <c>UnitZebra.animate()</c>, in
        /// that order because the oracle calls them in that order.
        /// </summary>
        public static ZebraCloakResult Step(in ZebraCloakState state, in ZebraCloakInputs input)
        {
            // `if(Boolean(param3) &amp;&amp; Boolean(param3.@red.length()))` pins `shine` at 100 in the
            // constructor and `animate()` is wrapped in `if(!this.red)`, so `vis.alpha` is never written
            // and keeps its default 1. `control()` still runs, but every branch it has is a no-op on a
            // shine of 100 — `invis` is therefore permanently false. (`:26-30`, `:38`, `:100-112`.)
            if (input.IsRed)
            {
                return new ZebraCloakResult(Opaque, isCloaked: false);
            }

            ZebraCloakState next = state;

            // ── control() — the reveal half, sampled BEFORE the fade advances ──────────────────────
            if (next.Shine < FullShine && input.Infravis)
            {
                next.Shine = FullShine;
            }

            if (input.IsDown)
            {
                next.Shine = FullShine;
            }

            // `invis = this.shine < 15;` — read here, not after the fade.
            bool isCloaked = next.Shine < InvisibleShine;

            // ── animate() — the fade, in the oracle's own line order (`:40-87`) ────────────────────
            //
            // The order is load-bearing three times over: the movement increment arms the hold BEFORE
            // the decay reads it, the shot overwrites `shine` BEFORE the decay walks it back, and
            // `alpha` is derived from the post-decay `shine`. Moving any one of them changes the curve
            // by a tick or by a whole reveal.
            bool moving = input.Dx > 2f || input.Dx < -2f || input.Dy > 2f || input.Dy < -2f;
            if (next.Shine < MaxShine && moving && input.AiTCh % 10 == 5 && input.LineOfSight)
            {
                bool fast = input.Dx > 10f || input.Dx < -10f || input.Dy > 10f || input.Dy < -10f;
                next.Shine += fast ? 15 : 5;
                next.Shine2 = HoldTicks;

                // `if(attackerType == 0 && aiAttack && this.shine < 100) this.shine = 100;`
                if (input.AttackerType == 0 && input.AttackHeld && next.Shine < FullShine)
                {
                    next.Shine = FullShine;
                }
            }

            // `if(sost < 1) shine = 100;` (`:59-62`) is unreachable — `sost` is declared 1 and is only
            // ever raised — so it is not modelled. `control()`'s `sost > 1` arm above is the live one.

            // `if(isShoot && currentWeapon) { shine = currentWeapon.shine; isShoot = false; }` (`:63-67`).
            // `Weapon.shine` is the reveal RADIUS (500 unless the row authors `<vis shine>`), not an
            // alpha, so this pins the body opaque and the decay below walks it back at 1/tick.
            if (input.Fired)
            {
                next.Shine = input.WeaponShine;
            }

            if (next.Shine2 > 0)
            {
                next.Shine2--;
            }
            else if (next.Shine > 0)
            {
                next.Shine--;
            }

            // `if(shine / 100 - vis.alpha < 0.1) vis.alpha = shine / 100; else vis.alpha += 0.1;`
            // Note this is a ramp in BOTH directions: a shot does not snap the body opaque, it walks
            // it up 0.1 per tick from wherever the fade had reached.
            //
            // The oracle does NOT clamp the result, and neither does this: `shine` is a reveal RADIUS
            // after a shot (500 by default), so `shine / 100` is 5.0 and `vis.alpha` legitimately
            // passes 1 on its way to it. Flash clamps when drawing; the port clamps at the same seam
            // (`UnitController.SetStealthAlpha`), which is also where a SpriteRenderer's colour lives.
            // Clamping here instead would make the ramp snap to 1 and stop tracking, and a test that
            // pinned the ramp would then be pinning the clamp rather than the curve.
            float target = AlphaFor(next.Shine);
            next.Alpha = target - next.Alpha < AlphaStep ? target : next.Alpha + AlphaStep;

            return new ZebraCloakResult(next, isCloaked);
        }

        /// <summary>
        /// AS3 <c>showThis()</c>'s sample count (<c>UnitZebra.as:134</c>):
        /// <c>floor(max(|dy|, |dy|) / 9) + 1</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>The oracle passes <c>_loc2_</c> twice, and that is reproduced.</b> The intent is
        /// clearly <c>max(|dx|, |dy|)</c> — every other copy of this walk in the tree
        /// (<c>Unit.as:4619</c>, <c>UnitPlayer.as:2974</c>, <c>Box.as:616</c>, <c>Loot.as:372</c>) passes
        /// the two components separately. This one does not, so a sight line that is nearly horizontal
        /// gets a count of 1, the loop body never runs, and <b>a wall between a zebra and the player does
        /// not stop it fading in</b>. That is the shipped behaviour and the port keeps it: the wall test
        /// only ever matters for steep lines.</para>
        /// </remarks>
        public static int ShowThisStepCount(float dyPixels)
        {
            float magnitude = dyPixels < 0f ? -dyPixels : dyPixels;
            return (int)(magnitude / As3MaxDeltaPixels) + 1;
        }

        /// <summary>
        /// Sample <paramref name="index"/> of <paramref name="count"/> along the line from the zebra's
        /// chest to the player's eye — AS3 <c>X + dx * i / count</c>, <c>Y - scY*0.6 + dy * i / count</c>.
        /// </summary>
        /// <returns>The fraction of the way along the line, 0..1, for the caller to lerp with.</returns>
        public static float ShowThisSampleFraction(int index, int count) =>
            count <= 0 ? 0f : index / (float)count;
    }
}
