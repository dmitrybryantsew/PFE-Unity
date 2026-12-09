using PFE.Data.Definitions;
using PFE.Sim.Status;
using PFE.Systems.Effects;

namespace PFE.Systems.Combat
{
    /// <summary>
    /// AS3's on-hit status-effect producers, extracted from <c>Unit.damage()</c> so they can be
    /// exercised without a live unit.
    ///
    /// <para><b>Four channels, and two of them are not effects at all.</b> The oracle's block runs inside
    /// <c>damage()</c>, <i>after</i> the damage arithmetic and <i>before</i> the caller's
    /// <c>otbros()</c>:</para>
    /// <list type="number">
    /// <item><b>electrical stun</b> — <c>D_SPARK</c>/<c>D_EMP</c> on a machine raises <c>stun</c> to
    /// <c>robotKZ</c> (<c>:3751-3758</c>). First in the oracle and first here; see
    /// <see cref="ApplyElectricalStun"/>.</item>
    /// <item><b><c>contusion</c></b> — an explosive hit can stun regardless of the weapon's
    /// <c>dopEffect</c> (<c>:3763-3766</c>).</item>
    /// <item><b><c>weap.dopEffect</c></b> — the weapon's own on-hit status, mapped from a short code to
    /// an effect id for five of the eight, and to a plain counter for <c>poison</c>, <c>cut</c> and
    /// <c>stun</c> (<c>:3769-3827</c>) — see <see cref="ApplyWeaponDop"/>.</item>
    /// <item><b><c>weap.ammoFire</c></b> — the loaded round burns. Always <c>burning</c>, with the
    /// ammo's <c>fire</c> attribute as the per-second damage (<c>:3830-3832</c>).</item>
    /// </list>
    ///
    /// <para><b>Why the order matters.</b> The four run in the oracle's source order, and the
    /// damage-type susceptibility guard (<c>vulner[D_X] &gt; 0.1</c>) is evaluated per branch against
    /// the target's <i>current</i> table. Applying them out of order would not change the outcome for
    /// the data in this build (no producer here modifies vulnerability), but it is kept in order so a
    /// future vulnerability-writing effect cannot silently change which guard passes. The <i>draws</i>
    /// are the caller's and are taken in the same order — see
    /// <c>DamageSystem.ApplyOnHitEffects</c>.</para>
    /// </summary>
    public static class OnHitEffectProducers
    {
        /// <summary>
        /// Run every on-hit producer for a landed hit.
        /// </summary>
        /// <param name="receiver">The target, or <c>null</c> for a target that carries no effects.</param>
        /// <param name="weaponDopEffect">AS3 <c>weap.dopEffect</c> — may be null/empty.</param>
        /// <param name="weaponDopDamage">AS3 <c>weap.dopDamage</c>.</param>
        /// <param name="weaponDopChance">AS3 <c>weap.dopCh</c> — <c>&gt;= 1</c> means certain.</param>
        /// <param name="dopChancePassed">
        /// The result of the <c>dopCh</c> roll for a chance below 1. Ignored — and the roll is treated
        /// as passed — when <paramref name="weaponDopChance"/> is <c>&gt;= 1</c>, because AS3 short-
        /// circuits that case (<c>dopCh &gt;= 1 || Math.random() &lt; dopCh</c>) and spends no draw.
        /// The draw itself is the caller's, so the combat RNG stream has exactly one owner: a roll
        /// taken here would be taken in a different order from the oracle's and would desynchronise
        /// every later draw in the tick.
        /// </param>
        /// <param name="ammoFireDamage">AS3 <c>weap.ammoFire</c> — the ammo's <c>fire</c> attribute.</param>
        /// <param name="damageType">The damage type of the hit that landed.</param>
        /// <param name="isExplosiveHit">
        /// <c>true</c> when the hit's damage type is <see cref="DamageType.Explosive"/>. The contusion
        /// branch is gated on the type, not on the weapon.
        /// </param>
        /// <param name="wouldDie">
        /// The contusion branch's <c>Math.random() &lt; param1 / maxhp</c> gate needs a draw. Passed in
        /// rather than rolled here so the RNG stream stays owned by the caller — the project's standing
        /// rule that a draw consumed in the wrong order desynchronises every later draw in the tick.
        /// <c>true</c> when the roll passed.
        /// </param>
        /// <param name="targetIsImmuneToContusion">
        /// <c>true</c> when the target is a robot, mech or <c>doop</c> — AS3's
        /// <c>!this.opt.robot &amp;&amp; !this.mech &amp;&amp; !this.doop</c> guard.
        /// </param>
        /// <param name="stunRollPassed">
        /// The result of the <c>dopEffect == "stun"</c> branch's own draw —
        /// <c>Math.random() &lt; param1 / this.maxhp</c> (<c>Unit.as:3812</c>). Like
        /// <paramref name="wouldDie"/> it is the caller's draw, taken where the oracle takes it: inside
        /// the <c>dopEffect</c> block, after the <c>dopCh</c> roll, and <b>only</b> when the class guard
        /// passed. <c>false</c> is the honest default — it means "the roll failed", never "stun is
        /// unconditional".
        /// </param>
        /// <param name="targetIsAlive">
        /// <c>this.sost == 1</c>. Separate from <paramref name="stunRollPassed"/> because the oracle
        /// evaluates it <b>after</b> the draw (<c>:3812</c>): a corpse still consumes the random number
        /// and then fails the branch, which is why the draw cannot be skipped on a dead target.
        /// </param>
        /// <param name="robotStunRolled">
        /// The electrical arm's draw — <c>Math.random() &lt; param1 / maxhp</c> at <c>:3751</c>, which is
        /// the <b>first</b> of the three rolls the oracle takes in <c>damage()</c>. Same ownership rule
        /// as the other two: taken by the caller, passed in. <c>false</c> means the roll failed.
        /// </param>
        public static void Apply(
            IEffectReceiver receiver,
            string weaponDopEffect,
            float weaponDopDamage,
            float weaponDopChance,
            bool dopChancePassed,
            float ammoFireDamage,
            DamageType damageType,
            bool isExplosiveHit,
            bool wouldDie,
            bool targetIsImmuneToContusion,
            bool stunRollPassed = false,
            bool targetIsAlive = true,
            bool robotStunRolled = false)
        {
            if (receiver == null)
            {
                return;
            }

            // The electrical arm runs FIRST, because the oracle's block order is
            // `D_SPARK/D_EMP` (:3751) → `contusion` (:3763) → `dopEffect` (:3769) → `ammoFire` (:3830).
            ApplyElectricalStun(receiver, damageType, robotStunRolled, targetIsAlive);
            ApplyWeaponDop(receiver, weaponDopEffect, weaponDopDamage, weaponDopChance, dopChancePassed,
                stunRollPassed, targetIsAlive);
            ApplyContusion(receiver, isExplosiveHit, wouldDie, targetIsImmuneToContusion);
            ApplyAmmoFire(receiver, ammoFireDamage);
        }

        /// <summary>
        /// The electrical arm — <c>Unit.as:3751-3758</c>:
        /// <c>if((param2 == D_SPARK || param2 == D_EMP) &amp;&amp; this.opt &amp;&amp; this.opt.robot &amp;&amp;
        /// this.sost == 1 &amp;&amp; Math.random() &lt; param1 / this.maxhp) { if(this.stun &lt; robotKZ)
        /// this.stun = robotKZ; }</c>.
        ///
        /// <para><b>This is what makes <c>stun</c> reachable in play.</b> No weapon in <c>AllData.as</c>
        /// authors <c>dopEffect="stun"</c> — the eight codes in use are <c>igni</c>, <c>cut</c>,
        /// <c>blind</c>, <c>poison</c>, <c>ice</c>, <c>psy</c>, <c>acid</c> and <c>pink</c> — so without
        /// this arm the counter, the tick and the AI lock would all be dead code. A tesla weapon's
        /// <c>tipdam='9'</c> (<c>D_SPARK</c>) is the path that fires it.</para>
        ///
        /// <para><b>Raise, not assign.</b> See <see cref="IEffectReceiver.RaiseStun"/>: a spark hit only
        /// ever lifts the counter to <see cref="UnitStatusMath.RobotStunFrames"/>, so it cannot cancel a
        /// longer stun from elsewhere.</para>
        /// </summary>
        private static void ApplyElectricalStun(
            IEffectReceiver receiver,
            DamageType damageType,
            bool rollPassed,
            bool targetIsAlive)
        {
            if (!UnitStatusMath.IsElectrical(damageType) ||
                !UnitStatusMath.CanReceiveElectricalStun(receiver.IsMechanical, targetIsAlive) ||
                !rollPassed)
            {
                return;
            }

            receiver.RaiseStun(UnitStatusMath.RobotStunFrames);
        }

        /// <summary>
        /// The <c>dopEffect</c> channel — <c>Unit.as:3769-3827</c>.
        ///
        /// <para><b>Eight codes, and they land in two different places.</b> Five become effects
        /// (<c>igni</c>, <c>ice</c>, <c>blind</c>, <c>acid</c>, <c>pink</c>); three accumulate onto
        /// <b>plain unit counters</b> — <c>Unit.poison</c>, <c>Unit.cut</c> and <c>Unit.stun</c> — which
        /// are not effects in the oracle's model but counters with their own tick in <c>Unit.step</c>
        /// (<c>:3160-3206</c>, ported in <see cref="UnitStatusMath"/>). Those three go through
        /// <see cref="IEffectReceiver.AccumulateWound"/> and <see cref="IEffectReceiver.SetStun"/>; they
        /// are <b>not</b> turned into effects, because an effect would give them a strip icon, a
        /// countdown and a param pass that the oracle never gives them.</para>
        ///
        /// <para><b>The three guards are deliberately asymmetric, and the asymmetry is the rule.</b>
        /// <c>poison</c> tests only <c>vulner[D_POISON] &gt; 0.1</c>; <c>cut</c> adds <c>!this.mech</c>;
        /// <c>stun</c> replaces the vulnerability test with <c>!mech &amp;&amp; !opt.robot &amp;&amp;
        /// sost == 1</c> plus a probability draw. A "consistent" rewrite that gave all three the same
        /// guard would let a machine bleed and a full-health target be poisoned by a weapon whose data
        /// says it cannot.</para>
        ///
        /// <para>Measured census of <c>&lt;dop effect&gt;</c> in <c>AllData.as</c>: <c>igni</c> 19,
        /// <c>cut</c> 17, <c>blind</c> 15, <c>poison</c> 5, <c>ice</c> 3, <c>psy</c> 2,
        /// <c>acid</c> 2, <c>pink</c> 1 — and <b>16 <c>&lt;dop&gt;</c> rows with no <c>effect</c> at
        /// all</b>, which is why the null check is first rather than a fall-through to a default.</para>
        /// </summary>
        private static void ApplyWeaponDop(
            IEffectReceiver receiver,
            string dopEffect,
            float dopDamage,
            float dopChance,
            bool chancePassed,
            bool stunRollPassed,
            bool targetIsAlive)
        {
            if (string.IsNullOrEmpty(dopEffect))
            {
                return;
            }

            // The chance gate. AS3: `dopCh >= 1 || Math.random() < dopCh` (Unit.as:3771) — so a chance
            // of exactly 1 is CERTAIN and spends no draw. That is not a micro-optimisation: 62 of the
            // 80 rows carry ch='1', and a port that rolled anyway would shift the RNG stream for every
            // later hit in the tick.
            if (dopChance < 1f && !chancePassed)
            {
                return;
            }

            string effectId;
            DamageType susceptibility;
            switch (dopEffect)
            {
                case "igni":
                    effectId = "burning";
                    susceptibility = DamageType.Fire;
                    break;
                case "ice":
                    effectId = "freezing";
                    susceptibility = DamageType.Cryo;
                    break;
                case "blind":
                    effectId = "blindness";
                    susceptibility = DamageType.Laser;
                    break;
                case "acid":
                    effectId = "chemburn";
                    susceptibility = DamageType.Acid;
                    break;
                case "pink":
                    effectId = "pinkcloud";
                    susceptibility = DamageType.Pink;
                    break;

                // ── The three plain-counter arms (`Unit.as:3794-3827`) ──────────────
                //
                // These do NOT create effects. Each one accumulates onto a unit counter that
                // `Unit.step` ticks on its own cadence, so they are handled here and return.

                // :3794-3799 — `vulner[D_POISON] > 0.1` and nothing else. Note the ABSENCE of a `!mech`
                // test: a mechanical unit can be poisoned, which is why this arm is not grouped with
                // the cut arm below.
                case "poison":
                    if (!UnitStatusMath.CanReceivePoison(receiver.IsSusceptibleTo(DamageType.Poison)))
                    {
                        return;
                    }

                    receiver.AccumulateWound(UnitStatusKind.Poison, dopDamage);
                    return;

                // :3800-3808 — the same vulnerability test PLUS `!this.mech`. A machine has no blood.
                case "cut":
                    if (!UnitStatusMath.CanReceiveCut(
                            receiver.IsSusceptibleTo(DamageType.Bleed), receiver.IsMechanical))
                    {
                        return;
                    }

                    receiver.AccumulateWound(UnitStatusKind.Cut, dopDamage);
                    return;

                // :3810-3827 — `!mech && opt && !opt.robot && Math.random() < param1/maxhp && sost==1`,
                // then `this.stun = dopDamage`. Two of those terms are the caller's: the draw
                // (`stunRollPassed`) and the liveness (`targetIsAlive`), because the oracle consumes the
                // random number BEFORE it tests `sost`.
                case "stun":
                    if (!UnitStatusMath.CanReceiveStun(receiver.IsMechanical, targetIsAlive) ||
                        !stunRollPassed)
                    {
                        return;
                    }

                    receiver.SetStun(UnitStatusMath.StunFramesFor(dopDamage));
                    return;

                // `psy` is NOT in the group above, and grouping it there was a mistake worth recording.
                // AS3 `UnitPlayer.damage():3253-3268` turns this id into one of three real effects —
                // `horror` / `vote` / `disorient` (`PsyEffectRules`).
                //
                // It is handled in the PLAYER's damage hook rather than here, and that placement is the
                // oracle's: the branch lives in `UnitPlayer.damage()`, not in `Unit.damage()`, above
                // the `loc.train || loc.base` return, with no `vulner` test and no `dopCh` re-roll.
                // Adding it here would put a susceptibility gate and an extra RNG draw on it, and would
                // apply it to NPCs — which the oracle never does.
                //
                // So silence is CORRECT for a non-player receiver: the base `Unit.damage()` has no psy
                // arm, so an NPC struck by `psy` receives nothing. That is why this case records no
                // unmapped name any more — the earlier version did, and the diagnostic then reported a
                // gap that no longer existed.
                case "psy":
                    return;

                default:
                    receiver.Effects.RecordUnmappedName("dopEffect:" + dopEffect);
                    return;
            }

            if (!receiver.IsSusceptibleTo(susceptibility))
            {
                return;
            }

            // `ice` and `blind` carry extra target-class guards in the oracle — `!this.mech` for both,
            // plus `!this.doop` for blindness (Unit.as:3780-3787). The port folds those into
            // IsSusceptibleTo, because "may I receive this effect" is the same question.
            receiver.Effects.AddEffect(effectId, dopDamage);
        }

        /// <summary>
        /// The contusion branch — <c>Unit.as:3763-3766</c>:
        /// <c>if(param2 == D_EXPL &amp;&amp; this.opt &amp;&amp; !this.opt.robot &amp;&amp; !this.mech &amp;&amp;
        /// !this.doop &amp;&amp; this.sost == 1 &amp;&amp; Math.random() &lt; param1 / this.maxhp)
        /// this.addEffect("contusion")</c>.
        ///
        /// <para><b>No payload.</b> <c>contusion</c> has no <c>val</c> — the effect id alone is the
        /// payload. It is one of three producers with a <i>probability</i> rather than a flat
        /// application (the others are the electrical stun and the weapon's <c>dopEffect</c> stun), which
        /// is why each roll is a caller parameter: the draws belong to one stream, in the oracle's
        /// order.</para>
        /// </summary>
        private static void ApplyContusion(
            IEffectReceiver receiver,
            bool isExplosiveHit,
            bool wouldDie,
            bool targetIsImmune)
        {
            if (!isExplosiveHit || targetIsImmune || !wouldDie)
            {
                return;
            }

            receiver.Effects.AddEffect("contusion");
        }

        /// <summary>
        /// The <c>ammoFire</c> channel — <c>Unit.as:3830-3832</c>:
        /// <c>if(param3.weap.ammoFire) this.addEffect("burning", param3.weap.ammoFire)</c>.
        ///
        /// <para><b>Unconditional — no chance roll and no susceptibility guard.</b> Unlike the
        /// <c>dopEffect</c> <c>igni</c> branch, which tests <c>vulner[D_FIRE] &gt; 0.1</c>, this one
        /// just checks that the amount is non-zero. That asymmetry is the oracle's, and it means a
        /// fire-immune target can still be set burning by an incendiary round. Ported as-is.</para>
        ///
        /// <para>The value is the ammo's <c>fire</c> attribute, parsed into
        /// <c>AmmoDefinition.fireDamage</c> by <c>AmmoDataImporter</c>. This is the consumer that work
        /// left dangling.</para>
        /// </summary>
        private static void ApplyAmmoFire(IEffectReceiver receiver, float ammoFireDamage)
        {
            if (ammoFireDamage == 0f)
            {
                return;
            }

            receiver.Effects.AddEffect("burning", ammoFireDamage);
        }
    }
}
