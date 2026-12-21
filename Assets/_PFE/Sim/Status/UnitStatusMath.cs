using System;
using PFE.Data.Definitions;

namespace PFE.Sim.Status
{
    /// <summary>
    /// Which of AS3's two <i>accumulating</i> wound counters a call is about. <c>stun</c> is not in this
    /// enum on purpose: it is <b>assigned</b>, never added to (<c>Unit.as:3822</c> is
    /// <c>this.stun = param3.weap.dopDamage</c>), so a single "add" verb would be a lie for it.
    /// </summary>
    public enum UnitStatusKind
    {
        /// <summary>AS3 <c>Unit.cut</c> — an open wound. Ticks <c>D_BLEED</c> damage.</summary>
        Cut = 0,

        /// <summary>AS3 <c>Unit.poison</c> — venom. Ticks <c>D_POISON</c> damage.</summary>
        Poison = 1,
    }

    /// <summary>
    /// The three plain counters AS3 keeps beside <c>Unit.effects</c> — <c>cut</c>, <c>poison</c> and
    /// <c>stun</c> — plus the shared damage cadence that drives the first two.
    ///
    /// <para><b>Why these are not effects.</b> AS3's <c>addEffect</c> creates an <c>Effect</c> object with
    /// a definition, a level, a duration and a param pass. <c>cut</c>/<c>poison</c> are <b>float fields
    /// on the unit</b> (<c>Unit.as:128</c>, <c>:130</c>) and <c>stun</c> is an <b>int frame counter</b>
    /// (<c>:390</c>); their behaviour lives in <c>Unit.step</c> (<c>:3160-3206</c>), not in
    /// <c>Effect.step</c>. Funnelling them into <see cref="PFE.Systems.Effects.ActiveEffectSet"/> would
    /// create effects the oracle never creates — with a strip icon, a countdown and a param pass — which
    /// is why the effect set is untouched by this file.</para>
    ///
    /// <para><b>Why the state is a struct in one place.</b> The four fields are always read and written
    /// together: the cadence gate decides whether the two counters tick, and the counters decide whether
    /// the gate is entered at all. Keeping them in one value means the tick is a pure function of the
    /// previous value — the same shape as <see cref="PFE.Sim.Radiation.RadiationMath"/> — and a fixture
    /// can pin thirty frames of bleeding without a scene.</para>
    /// </summary>
    public struct UnitStatusData
    {
        /// <summary>
        /// AS3 <c>Unit.cut</c> (<c>:128</c>). Accumulated by a <c>dopEffect="cut"</c> hit
        /// (<c>:3800-3808</c>), ticked as <c>sqrt(cut)</c> <c>D_BLEED</c> damage every
        /// <see cref="UnitStatusMath.TickIntervalFrames"/> frames, decayed by
        /// <see cref="UnitStatusMath.DecayPerTick"/> per tick, cleared by a bandage's
        /// <c>heal(n, 3)</c> and by death.
        /// </summary>
        public float Cut;

        /// <summary>
        /// AS3 <c>Unit.poison</c> (<c>:130</c>). The same lifecycle as <see cref="Cut"/> with two
        /// differences that matter: it has <b>no</b> <c>!mech</c> guard (a machine can be poisoned by a
        /// venom round if its venom vulnerability is above 0.1) and its cure is <c>heal(n, 4)</c>.
        /// </summary>
        public float Poison;

        /// <summary>
        /// AS3 <c>Unit.stun</c> (<c>:390</c>) — remaining <b>frames</b> of stun, not a magnitude. A
        /// stunned unit's AI is locked (<c>if(stun) { aiState = 0; aiTCh = 3; walk = 0; }</c> at the top
        /// of every archetype's <c>control()</c>) and a spark is emitted every tenth frame. The
        /// <b>player is never movement-locked</b>: <c>UnitPlayer.control()</c> (<c>:2077</c>) has no
        /// <c>stun</c> test at all, and the only reference in that file is the reset at <c>:1468</c>.
        /// </summary>
        public int Stun;

        /// <summary>
        /// AS3 <c>Unit.t_hp</c> — the countdown that gates the wound tick. It is <b>shared</b> by the
        /// bleed tick, the poison tick and the water-damage arm, which is why it is a field rather than a
        /// per-counter timer: a unit bleeding and poisoned takes both hits on the same frame, never on
        /// alternating ones.
        /// </summary>
        public int FramesSinceDamage;

        /// <summary>Whether either wound counter is live — one of the two terms of the tick's outer gate.</summary>
        public bool HasWound => Cut > 0f || Poison > 0f;

        /// <summary>
        /// Whether every <b>stored</b> counter is at rest, so a caller can skip the tick.
        ///
        /// <para><b>Not the whole gate.</b> The oracle's third term is
        /// <c>inWater &amp;&amp; loc.wdam &gt; 0</c> (<c>Unit.as:3160</c>), and neither half is stored
        /// here — submersion is a live physics read and <c>wdam</c> belongs to the room. A caller that
        /// used this flag alone would drown nobody, because a unit standing in lava with no wound would
        /// read as idle. The full test is this flag <i>or</i>
        /// <see cref="UnitStatusMath.WaterApplies"/>.</para>
        /// </summary>
        public bool IsIdle => Cut <= 0f && Poison <= 0f && Stun <= 0;

        /// <summary>A unit that has never been hit: every counter at zero.</summary>
        public static UnitStatusData Default => default;
    }

    /// <summary>
    /// The arithmetic of AS3's <c>cut</c>/<c>poison</c>/<c>stun</c> block — the accumulation arms of
    /// <c>Unit.damage()</c> (<c>Unit.as:3794-3827</c>) and the tick at <c>Unit.as:3160-3206</c>.
    ///
    /// <para><b>Pure C#, no Unity.</b> Like <see cref="PFE.Sim.Radiation.RadiationMath"/> this is a
    /// static class over plain numbers, so the whole lifecycle — apply, tick thirty times, heal, die —
    /// is executable in an offline fixture. The unit that owns the state supplies only the damage call
    /// and the emitters.</para>
    ///
    /// <para><b>The third arm is the room's, and it rides the same cadence.</b> AS3's gate is
    /// <c>cut &gt; 0 || poison &gt; 0 || inWater &amp;&amp; loc.wdam &gt; 0</c>, and the water arm
    /// (<c>:3184-3187</c>) shares <c>t_hp</c> with the two wounds — so a bleeding unit standing in
    /// lava takes <b>both</b> hits on the same frame, never on alternating ones. That arm has no
    /// square root and no decay: the room's <c>wdam</c> is a fixed per-second value and
    /// <c>wtipdam</c> is its damage type. It is modelled here rather than in the caller because it is
    /// the same countdown, and splitting the countdown is exactly the defect the shared field exists
    /// to prevent.</para>
    /// </summary>
    public static class UnitStatusMath
    {
        /// <summary>
        /// <c>Unit.as:3164</c> — <c>this.t_hp = 30</c>. The wound tick fires every 30th frame, i.e. once
        /// per second at the oracle's fixed 30 fps.
        /// </summary>
        public const int TickIntervalFrames = 30;

        /// <summary>
        /// <c>Unit.as:132</c> — <c>this.critHeal = 0.2</c>. The flat amount a wound counter loses on
        /// each of its own ticks.
        ///
        /// <para><b>Flat, not a multiplier.</b> The name says "crit heal" and the value looks like a
        /// percentage, but both arms subtract it directly (<c>:3168</c>, <c>:3177</c>). So a
        /// <c>cut</c> of 4 drains in twenty ticks and a <c>cut</c> of 0.2 in one — there is no
        /// exponential decay anywhere in this block, and reading it as <c>cut *= 0.8</c> would make a
        /// deep wound last far longer than the oracle's.</para>
        /// </summary>
        public const float DecayPerTick = 0.2f;

        /// <summary>
        /// <c>Unit.as:3186</c> — <c>if(this.stun % 10 == 0)</c>. The spark cadence: one emitter every ten
        /// frames of stun, evaluated <b>after</b> the decrement, so a one-frame stun still emits.
        /// </summary>
        public const int StunEmitInterval = 10;

        // ── Guards ────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>Unit.as:3794</c> — <c>vulner[D_POISON] &gt; 0.1</c>. <b>No class guard</b>: AS3 lets a
        /// mechanical unit be poisoned, and the port must not add a <c>!mech</c> test here for symmetry
        /// with <see cref="CanReceiveCut"/> — that symmetry is exactly the invention the oracle refuses.
        /// </summary>
        public static bool CanReceivePoison(bool susceptible) => susceptible;

        /// <summary>
        /// <c>Unit.as:3800</c> — <c>vulner[D_BLEED] &gt; 0.1 &amp;&amp; !this.mech</c>. A machine has no
        /// blood to lose, so the class guard is a second test on top of the vulnerability one.
        /// </summary>
        public static bool CanReceiveCut(bool susceptible, bool isMechanical)
            => susceptible && !isMechanical;

        /// <summary>
        /// <c>Unit.as:3810-3827</c> — <c>!this.mech &amp;&amp; this.opt &amp;&amp; !this.opt.robot &amp;&amp;
        /// Math.random() &lt; param1 / this.maxhp &amp;&amp; this.sost == 1</c>.
        ///
        /// <para><b>The caller passes the broader <c>mech || opt.robot</c> answer.</b> Both oracle
        /// terms are <c>!mech</c> and <c>!opt.robot</c>, so either class refuses the stun; the two are
        /// modelled separately on the definition now (<c>isMech</c> and <c>isMechanical</c>) and
        /// <c>UnitController.IsMechanical</c> folds them for exactly this kind of guard. The one rule
        /// that must NOT use the fold is the electrical arm below, which reads <c>opt.robot</c>
        /// only.</para>
        ///
        /// <para><b>The probability roll is the caller's.</b> <c>Math.random() &lt; param1 / maxhp</c> is
        /// consumed on the same stream as the armour, crit and knockback draws, so it is taken by
        /// <c>DamageSystem</c> and passed in as a boolean — see
        /// <see cref="PFE.Systems.Combat.OnHitEffectProducers.Apply"/>. This method decides only the
        /// <i>class</i> half, which needs no random.</para>
        /// </summary>
        public static bool CanReceiveStun(bool isMechanical, bool isAlive)
            => !isMechanical && isAlive;

        /// <summary>
        /// The <b>inverse</b> class test for the electrical arm — <c>Unit.as:3751</c>:
        /// <c>this.opt &amp;&amp; this.opt.robot &amp;&amp; this.sost == 1</c>.
        ///
        /// <para><b>A <i>robot</i> is the only thing an EMP can knock out — not a <c>mech</c>.</b> The
        /// two stun producers have opposite class gates: the weapon's <c>dopEffect</c> refuses
        /// <c>mech || opt.robot</c>, while the electrical hit requires <c>opt.robot</c> alone. The
        /// parameter is named <paramref name="isRobot"/> for that reason — passing the broader
        /// <c>IsMechanical</c> would let an EMP stun <c>thunderhead</c>, <c>mwall</c>, <c>scythe</c> and
        /// the traps, none of which is Robot-family in the data.</para>
        /// </summary>
        public static bool CanReceiveElectricalStun(bool isRobot, bool isAlive)
            => isRobot && isAlive;

        /// <summary>
        /// The third term of the gate at <c>Unit.as:3160</c> — <c>inWater &amp;&amp; loc.wdam &gt; 0</c>
        /// — and the arm's own re-test at <c>:3184</c>.
        ///
        /// <para><b>One predicate, because the oracle uses it twice</b> (the outer gate and the arm's
        /// own <c>if</c>). The two halves are deliberately not folded into one field: a port that kept
        /// only the room's value would drown a unit standing on dry floor in a room that has a flooded
        /// pit somewhere else, and a port that kept only the submersion flag would drown it in plain
        /// water.</para>
        /// </summary>
        public static bool WaterApplies(bool inWater, float waterDamage)
            => inWater && waterDamage > 0f;

        /// <summary>
        /// <c>loc.wtipdam</c> → the port's <see cref="DamageType"/>. The two numberings are the same
        /// sequence (<c>Unit.as:28-70</c>: <c>D_BUL = 0</c> … <c>D_PINK = 19</c>, <c>D_INSIDE = 100</c>,
        /// <c>D_FRIEND = 101</c>), so this is a cast and not a table.
        ///
        /// <para><b>Named rather than inline</b> because the room's default is <c>7</c> —
        /// <c>D_VENOM</c> — which reads like an accident unless the mapping is visible somewhere.
        /// Measured in the oracle's data, every damaging room authors <c>wtipdam="19"</c>
        /// (<c>D_PINK</c>): <c>jump</c>, <c>podval</c>, <c>sphera</c> and <c>zaput</c> all do, and the
        /// two lands that inherit a hazard (<c>canter</c>, <c>minst</c>) do too.</para>
        /// </summary>
        public static DamageType WaterDamageType(int wTipDam) => (DamageType)wTipDam;

        /// <summary>
        /// <c>if(this.t_hp &gt; 0) --this.t_hp;</c> (<c>Unit.as:3206-3209</c>) — one frame off the
        /// shared countdown.
        ///
        /// <para><b>This runs on EVERY frame, outside the gate.</b> The oracle's block is
        /// <c>if(cut || poison || water) { if(t_hp &lt;= 0) {...} }</c> followed by the decrement at the
        /// same level as that <c>if</c>, not inside it — so a unit that stops bleeding still lets the
        /// countdown reach zero, and the <i>next</i> wound ticks on the frame it lands. A port that
        /// only decremented while the gate was open would freeze a partial remainder and make a wound
        /// applied a second later wait it out; the water arm makes that far more visible, because a
        /// room's hazard starts and stops the gate several times a second.</para>
        ///
        /// <para>Clamped at zero, which is what makes <c>t_hp &lt;= 0</c> the "ready" test rather than
        /// a signed countdown.</para>
        /// </summary>
        public static int CoolDown(int framesSinceDamage)
            => framesSinceDamage > 0 ? framesSinceDamage - 1 : 0;

        // ── Application ───────────────────────────────────────────────────────

        /// <summary>
        /// <c>Unit.as:92</c> — <c>internal static const robotKZ:* = 75</c>. The fixed duration an
        /// electrical hit knocks a machine out for, in frames (2.5 s at 30 fps). It is a <b>constant</b>,
        /// not the hit's damage: a spark pistol and a tesla coil both stun for exactly 75 frames.
        /// </summary>
        public const int RobotStunFrames = 75;

        /// <summary>
        /// <c>Unit.as:3751-3758</c> — <c>if((param2 == D_SPARK || param2 == D_EMP) &amp;&amp; opt &amp;&amp;
        /// opt.robot &amp;&amp; sost == 1 &amp;&amp; Math.random() &lt; param1 / maxhp) { if(stun &lt;
        /// robotKZ) stun = robotKZ; }</c>.
        ///
        /// <para><b>Raise-only, unlike the weapon's stun.</b> The <c>dopEffect</c> arm <i>assigns</i>
        /// (<c>:3822</c>), so a weak stun overwrites a strong one; this arm only ever lifts the counter
        /// to 75. Both exist, and merging them into one "set" verb would make a spark hit shorten a
        /// 300-frame stun from a spell.</para>
        ///
        /// <para>The class gate is <c>opt.robot</c> — the <i>only</i> place in the damage path that
        /// asks for robot specifically rather than the broader <c>mech</c>. The port's single
        /// <c>isMechanical</c> covers it; see <see cref="CanReceiveStun"/> for why that is one flag and
        /// not two.</para>
        /// </summary>
        public static int RaiseStun(int current, int frames)
            => current < frames ? frames : current;

        /// <summary>
        /// Whether a hit of this damage type is the electrical pair the robot-stun arm tests —
        /// <c>D_SPARK</c> or <c>D_EMP</c> (<c>:3751</c>). A helper rather than an inline <c>||</c> so the
        /// two producers that need it (the draw and the application) cannot disagree.
        /// </summary>
        public static bool IsElectrical(DamageType type)
            => type == DamageType.Spark || type == DamageType.EMP;

        /// <summary>
        /// The accumulation itself — <c>this.poison += dopDamage</c> / <c>this.cut += dopDamage</c>
        /// (<c>:3806</c>, <c>:3814</c>). No clamp at the top: AS3 has none, and a wound of 400 is a
        /// legal state that simply ticks for 20 damage.
        /// </summary>
        public static float Accumulate(float current, float amount) => current + amount;

        /// <summary><c>celUnit.cut += dam / 3</c> — the bloodwing dive's bleed divisor (<c>UnitBat.as:287</c>).</summary>
        public const float BatDiveBleedDivisor = 3f;

        /// <summary>The bleed a landed bloodwing dive adds — <c>dam / 3</c> (<c>UnitBat.as:287</c>).</summary>
        public static float BatDiveBleed(float unitDamage) => unitDamage / BatDiveBleedDivisor;

        /// <summary><c>if(attKorp(celUnit, 2) &amp;&amp; !celUnit.invulner)</c> (<c>UnitBat.as:285</c>).</summary>
        public static bool BatDiveBleedApplies(bool contactLanded, bool targetInvulnerable)
            => contactLanded && !targetInvulnerable;

        /// <summary>
        /// The bleed immunity guard for a non-weapon cut source: AS3's <c>vulner[D_BLEED] &gt; 0.1</c>,
        /// <c>!mech</c> and <c>blood == 0</c> rules leave a bloodless body with <c>vulner[D_BLEED] = 0</c>
        /// (<c>Unit.as:1417-1425</c>), so the <c>sqrt(cut)</c> tick multiplies to zero damage
        /// (<c>:3527-3530</c>).
        /// </summary>
        public static bool CanApplyCut(bool susceptible, bool isMechanical, bool hasBlood)
            => CanReceiveCut(susceptible, isMechanical) && hasBlood;

        /// <summary>
        /// <c>this.stun = param3.weap.dopDamage</c> (<c>:3822</c>) — an <b>assignment</b> to an <c>int</c>
        /// field, so a fractional <c>dopDamage</c> truncates toward zero exactly as AS3's implicit
        /// <c>Number → int</c> coercion does. A second stun hit therefore <i>replaces</i> the remaining
        /// duration rather than extending it: a 2-frame stun overwrites a 25-frame one, which is the
        /// oracle's behaviour and the opposite of what "stun" usually means.
        /// </summary>
        public static int StunFramesFor(float dopDamage) => (int)dopDamage;

        // ── Cures ─────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>heal(amount, 3)</c> — <c>UnitPlayer.as:3180-3186</c>: <c>cut -= amount; if(cut &lt; 0)
        /// cut = 0;</c>. Floored at zero, with no early-out on the sign, so a non-positive amount is a
        /// no-op through the clamp rather than a special case.
        /// </summary>
        public static float HealCut(float cut, float amount)
        {
            float after = cut - amount;
            return after > 0f ? after : 0f;
        }

        /// <summary>
        /// <c>heal(amount, 4)</c> — <c>UnitPlayer.as:3188-3201</c>. <b>The two arms differ.</b> A
        /// positive amount subtracts and clamps at zero; a <b>non-positive</b> amount subtracts without
        /// clamping, i.e. it <i>adds</i> poison. That asymmetry is the oracle's, and it is how a
        /// poison-damage item can exist at all.
        /// </summary>
        public static float HealPoison(float poison, float amount)
        {
            float after = poison - amount;
            if (amount <= 0f)
            {
                return after;
            }

            return after > 0f ? after : 0f;
        }

        // ── Tick ──────────────────────────────────────────────────────────────

        /// <summary>One frame of the status block.</summary>
        public struct TickInput
        {
            /// <summary>The counters as they stood after the previous frame.</summary>
            public UnitStatusData State;

            /// <summary>
            /// AS3 <c>this.inWater</c> — the <b>per-unit</b> half of the third term of the gate
            /// (<c>Unit.as:3160</c>). Deliberately <i>not</i> a field on
            /// <see cref="UnitStatusData"/>: it is a live read of the body's submersion, re-answered
            /// every frame by the physics, and a copy in the counters would be a second answer that
            /// could disagree with it.
            /// </summary>
            public bool InWater;

            /// <summary>
            /// AS3 <c>loc.wdam</c> — the <b>room</b> half of the same term, and live for the same
            /// reason: walking out of the water must stop the damage on the next frame, not on the
            /// next tick.
            ///
            /// <para><b>Per tick, not per frame.</b> The oracle applies the whole value once per
            /// <see cref="TickIntervalFrames"/>-frame cadence, so <c>wdam="30"</c> is 30 damage a
            /// second at 30 fps — not 30 damage a frame, which is what a port that read the option's
            /// name as "per frame" would deal.</para>
            /// </summary>
            public float WaterDamage;
        }

        /// <summary>What one frame did — the damage the caller must apply, and the flags it must draw.</summary>
        public struct TickResult
        {
            /// <summary>The counters after the frame. Write this back <b>before</b> applying damage.</summary>
            public UnitStatusData State;

            /// <summary>
            /// <c>sqrt(cut)</c> as <c>D_BLEED</c> (<c>:3166</c>), or 0 when the wound did not tick.
            /// The square root is the oracle's: a wound of 4 deals 2, and a wound of 100 deals 10 — so
            /// stacking a wound is strongly sub-linear in damage but linear in how long it lasts.
            /// </summary>
            public float BleedDamage;

            /// <summary><c>sqrt(poison)</c> as <c>D_POISON</c> (<c>:3175</c>), or 0.</summary>
            public float PoisonDamage;

            /// <summary>
            /// <c>loc.wdam</c> as the room's own <c>loc.wtipdam</c> (<c>:3186</c>), or 0 when the
            /// cadence did not fire or the unit is not in damaging water.
            ///
            /// <para><b>No square root and no decay</b>, unlike the two wounds: the hazard is a fixed
            /// per-tick value and the oracle passes it to <c>damage()</c> verbatim. It also does not
            /// touch <see cref="UnitStatusData.Cut"/> or <see cref="UnitStatusData.Poison"/> — water
            /// neither heals a wound nor deepens one, so this arm is the only one of the three that
            /// leaves the counters exactly as it found them.</para>
            /// </summary>
            public float WaterDamage;

            /// <summary>
            /// Whether the poison emitter fires this frame (<c>:3179</c>). It is tied to the damage, not
            /// to the counter: AS3 emits inside the same <c>if(poison &gt; 0)</c> that damages.
            /// </summary>
            public bool PoisonTick;

            /// <summary>
            /// Whether this frame is a spark frame — <c>stun % 10 == 0</c> after the decrement
            /// (<c>:3186</c>). The <i>kind</i> of spark is the caller's decision: a robot discharges
            /// and sparks, everything else emits <c>stun</c>.
            /// </summary>
            public bool StunTick;
        }

        /// <summary>
        /// Runs <c>Unit.as:3160-3206</c> for one frame.
        ///
        /// <para><b>The order is the oracle's and all three parts of it are observable.</b></para>
        /// <list type="number">
        /// <item>The gate is entered while <i>either</i> wound counter is live <b>or</b> the unit is in
        /// damaging water, but the arms only fire when <c>t_hp &lt;= 0</c> — so the frame after a
        /// wound lands is silent, and the first tick is the frame the counter is set (because
        /// <c>t_hp</c> starts at 0).</item>
        /// <item>The bleed arm decays <c>cut</c> <i>after</i> damaging with the pre-decay value, so the
        /// last tick of a 1.0 wound deals <c>sqrt(0.2)</c> and not <c>sqrt(0)</c>.</item>
        /// <item>The three arms fire in the oracle's order — cut, poison, water — and the water arm
        /// re-tests its own predicate rather than trusting the gate, exactly as <c>:3184</c> does.
        /// That re-test is not redundant: it is what keeps a unit that steps out of the water on a
        /// tick frame from taking one last hit.</item>
        /// <item><c>t_hp</c> is decremented <b>after</b> the block that may have just reset it, which is
        /// why a 30-frame cadence is 30 frames and not 31.</item>
        /// </list>
        /// </summary>
        public static TickResult Tick(in TickInput input)
        {
            UnitStatusData state = input.State;
            var result = default(TickResult);

            bool water = WaterApplies(input.InWater, input.WaterDamage);

            if ((state.HasWound || water) && state.FramesSinceDamage <= 0)
            {
                state.FramesSinceDamage = TickIntervalFrames;

                if (state.Cut > 0f)
                {
                    result.BleedDamage = (float)Math.Sqrt(state.Cut);
                    state.Cut -= DecayPerTick;
                    if (state.Cut < 0f)
                    {
                        state.Cut = 0f;
                    }
                }

                if (state.Poison > 0f)
                {
                    result.PoisonDamage = (float)Math.Sqrt(state.Poison);
                    result.PoisonTick = true;
                    state.Poison -= DecayPerTick;
                    if (state.Poison < 0f)
                    {
                        state.Poison = 0f;
                    }
                }

                // :3184-3187 — `if(this.inWater && loc.wdam > 0) this.damage(loc.wdam, loc.wtipdam,
                // null, true);`. The oracle re-tests rather than reusing the gate, so the predicate is
                // re-evaluated here too: `water` was computed from the same two inputs, and a rewrite
                // that hoisted it into the gate as `true` would apply water to a unit that is dry.
                if (WaterApplies(input.InWater, input.WaterDamage))
                {
                    result.WaterDamage = input.WaterDamage;
                }
            }

            if (state.Stun > 0)
            {
                state.Stun--;
                if (state.Stun % StunEmitInterval == 0)
                {
                    result.StunTick = true;
                }
            }

            if (state.FramesSinceDamage > 0)
            {
                state.FramesSinceDamage = CoolDown(state.FramesSinceDamage);
            }

            result.State = state;
            return result;
        }
    }
}
