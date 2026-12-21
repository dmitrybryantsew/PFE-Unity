using System.Collections.Generic;
using UnityEngine;
using VContainer.Unity;
using MessagePipe;
using PFE.Core;
using PFE.Core.Messages;
using PFE.Core.Profiling;
using PFE.Core.Rng;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Sim.Status;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Magic;
using PFE.Systems.Particles;
using PFE.Systems.Particles.Adapters;
using PFE.Systems.Weapons;

namespace PFE.Systems.Combat
{
    /// <summary>
    /// The one place final damage numbers are computed, and the one place they are applied.
    ///
    /// <para><b>Shape.</b> A damage source <i>reports</i> a hit (<see cref="Report"/>); this system
    /// resolves it against the target's armour at <see cref="SimTickOrder.Damage"/> вЂ” after every
    /// source has finished moving for the tick. It replaces the static
    /// <c>DamageResolver</c>, which had three faults worth recording: it hardcoded
    /// <c>armour = 0f</c> so armour never applied, it treated <c>Piercing</c> as a 0..1 fraction
    /// (<c>armour * (1 - clamp01(piercing))</c>) where AS3 subtracts it flatly, and it owned a static
    /// mutable fallback RNG (<c>s_fallbackCombatRng</c>) that is exactly the hidden global singleton a
    /// lockstep peer cannot reproduce.</para>
    ///
    /// <para><b>It also owns whether a hit happens at all, and how hard.</b> Before any damage term runs,
    /// <see cref="HitAvoidance.RollsHit"/> ports AS3's four-term <c>udarBullet</c> conjunction вЂ”
    /// the attacker's under-skill <c>miss</c>, then the target's evasion, which is
    /// <i>accuracy vs dexterity</i> for a projectile and a <i>dodge</i> probability for a melee swing.
    /// A miss resolves to nothing (no wear, no crit) and is published as
    /// <c>DamageDealtMessage.isMiss</c>. A hit that lands is then spread by
    /// <see cref="DamageVariance"/>, AS3's <c>Г— (0.7 .. 1.3)</c> (<c>Unit.as:4085</c>). Blasts skip both,
    /// as they do in AS3.</para>
    ///
    /// <para><b>Timing is a flag; the decision is not.</b> <c>PfeDebugSettings.SimTickDamage</c>
    /// chooses <i>when</i> a reported hit is <i>applied</i> вЂ” at the drain, or immediately at report
    /// time. It does not choose the formula, and it does not choose when the hit is <i>decided</i>:
    /// the <see cref="HitAvoidance"/> roll is taken at report time in both modes, because its answer is
    /// the bit a projectile needs to know whether to keep flying. Deferring only the application is
    /// what makes tick mode safe for a projectile; deferring the decision is what made an evaded round
    /// stop dead. The two modes are therefore <b>not</b> numerically identical вЂ” they draw from
    /// different streams, so a tick-mode burst and an immediate-mode burst assign different numbers to
    /// the same rolls. That is a property of batching, not a defect, and it is why the flag is a
    /// determinism switch rather than a free toggle.</para>
    ///
    /// <para><b>One formula term is separately switchable, and that one does change the numbers.</b>
    /// <c>PfeDebugSettings.ApplyVulnerabilities</c> gates the target's vulnerability multiply (AS3
    /// <c>Unit.damage():3527-3530</c>) and defaults <b>off</b>. It is not a timing choice like the flag
    /// above: switching it on applies AS3's baseline, which carries <c>emp = 0</c>, so every unit becomes
    /// EMP-immune until a <c>&lt;vulner&gt;</c> element grants it back (25 of 94 do). That is a real
    /// gameplay change, so it follows step 4's precedent вЂ” land behind a flag, default off, play-test
    /// before it becomes the default.</para>
    ///
    /// <para><b>Never queues when nothing will drain it.</b> If the sim is not dispatching
    /// (<c>SimTickEnabled</c> off) or this system never made it onto <see cref="SimLoop"/>, a queued hit
    /// would never resolve вЂ” so <see cref="Report"/> resolves immediately instead. A queue that only
    /// exists when a drainer exists is the difference between "damage lands a tick late" and "damage
    /// silently stops working".</para>
    ///
    /// <para><b>RNG.</b> In tick mode the stream is salted with the tick index
    /// (<c>GetStream(RngStream.Combat, tickIndex)</c>), so a tick's rolls are a pure function of the
    /// tick and its inputs. It is created <b>once per tick</b> and shared by every roll in it, because
    /// <c>PcgRngService.GetStream(stream, salt)</c> constructs a fresh generator per call вЂ” fetching
    /// per roll would hand every roll in the tick an identical stream, and therefore identical crit
    /// rolls. Since the avoidance roll now runs at report time and the damage rolls at the drain, that
    /// one generator is memoized across both halves of the tick rather than fetched at the drain. See
    /// <see cref="TickRng"/>. In immediate mode there is no tick index to salt with, so the persistent
    /// <c>Combat</c> child stream is used.</para>
    /// </summary>
    public sealed class DamageSystem : IStartable, ISimTickable
    {
        private readonly IDamageCalculator _calculator;
        private readonly IRngService _rngService;
        private readonly IPublisher<DamageDealtMessage> _publisher;
        private readonly PfeDebugSettings _debugSettings;
        private readonly SimLoop _simLoop;

        /// <summary>
        /// The Unity-side "emit a particle here" seam, for the blood spray. Optional: a host without the
        /// particle registrations still resolves damage and simply draws no blood, which is the honest
        /// failure вЂ” the alternative would be a null check at every emit or a hard dependency from the
        /// damage pipeline to the view.
        /// </summary>
        private readonly RoomParticleEmitter _particleEmitter;

        /// <summary>
        /// Scratch list for <see cref="EmitBloodSpray"/> вЂ” filled by <see cref="BloodSprayRules.Plan"/>
        /// and drained immediately, so it is reused rather than reallocated on every hit.
        /// </summary>
        private readonly List<ParticleEmit> _bloodEmits = new(4);

        /// <summary>
        /// The <b>presentation</b> stream, resolved once. Not the combat stream, and that is a decision
        /// rather than a detail вЂ” see <see cref="EmitBloodSpray"/>.
        /// </summary>
        private IRngService _presentationRng;

        /// <summary>Hits awaiting the next <see cref="SimTick"/>.</summary>
        private List<PendingDamage> _pending = new();

        /// <summary>Hits being drained. Swapped with <see cref="_pending"/> so reports made during a
        /// drain (a death that spawns something) cannot mutate the list under iteration.</summary>
        private List<PendingDamage> _draining = new();

        private IRngService _immediateRng;
        private bool _registeredOnSimLoop;

        /// <summary>
        /// The combat stream for the tick currently being built, memoized so that the report-time
        /// avoidance rolls and the drain-time damage rolls of one tick draw from a single sequence.
        /// See <see cref="TickRng"/>.
        /// </summary>
        private IRngService _tickRng;
        private int _tickRngIndex = int.MinValue;

        public DamageSystem(
            IDamageCalculator calculator,
            IRngService rngService,
            IPublisher<DamageDealtMessage> publisher,
            PfeDebugSettings debugSettings,
            SimLoop simLoop,
            // Optional for direct construction (the fixtures build one with five arguments), but NOT
            // optional for the container: VContainer's ResolveOrParameter never consults
            // ParameterInfo.HasDefaultValue, so this is resolved like any other dependency and the
            // default only spares a hand-built instance. RoomParticleEmitter is registered, so a scene
            // gets the real one.
            RoomParticleEmitter particleEmitter = null)
        {
            _calculator = calculator;
            _rngService = rngService;
            _publisher = publisher;
            _debugSettings = debugSettings;
            _simLoop = simLoop;
            _particleEmitter = particleEmitter;
        }

        /// <summary>
        /// After every damage source has moved. A hit is resolved against the position the tick left
        /// behind, not the position the source had when it reported.
        /// </summary>
        public int TickOrder => SimTickOrder.Damage;

        /// <summary>Hits queued and not yet drained. Always 0 in immediate mode.</summary>
        public int PendingCount => _pending.Count;

        /// <summary>Hits whose outcome was applied. Excludes hits skipped because the target was gone.</summary>
        public int ResolvedCount { get; private set; }

        /// <summary>
        /// Hits dropped because the target died or was destroyed before the drain. Not an error вЂ” a
        /// bullet that lands on a corpse and one that lands on an already-despawned unit are both
        /// normal вЂ” but a number that should be small, so it is worth being able to see.
        /// </summary>
        public int SkippedCount { get; private set; }

        /// <summary>
        /// Hits that reached a live target and were <b>evaded</b> вЂ” the
        /// <see cref="HitAvoidance.RollsHit"/> conjunction returned false.
        ///
        /// <para>Distinct from <see cref="SkippedCount"/>, which counts hits that found nothing to land
        /// on. This one counts hits that landed on something and were dodged, so it is the observable
        /// that proves the evasion path is live rather than inert: if it stays 0 while shooting at a
        /// high-<c>dexter</c> target, the roll is not running.</para>
        /// </summary>
        public int MissedCount { get; private set; }

        /// <summary>
        /// Hits a target <b>refused</b> through <see cref="IDamageContextSink"/> вЂ” today only the
        /// <c>tr2</c> alicorn's <c>osob</c> escape (<c>UnitAlicorn.as:422-427</c>, whose branch ends in
        /// <c>return 0</c>).
        ///
        /// <para>Worth counting because the alternative is indistinguishable from a bug: a player who
        /// empties a magazine into an alicorn that teleports on the first hit sees "no damage numbers"
        /// and no explanation. This counter says the refusal happened.</para>
        /// </summary>
        public int RefusedCount { get; private set; }

        /// <summary>
        /// True when a reported hit will actually be drained: the flag is on <b>and</b> this system is
        /// on the loop <b>and</b> the loop is dispatching. All three, or <see cref="Report"/> resolves
        /// inline.
        /// </summary>
        public bool IsTickAligned =>
            _registeredOnSimLoop
            && _debugSettings != null
            && _debugSettings.SimTickEnabled
            && _debugSettings.SimTickDamage;

        public void Start()
        {
            if (_simLoop == null)
            {
                Debug.LogWarning(
                    "[DamageSystem] No SimLoop; damage will resolve immediately at report time.");
                return;
            }

            _simLoop.Register(this);
            _registeredOnSimLoop = true;
        }

        /// <summary>
        /// Records a hit and answers what became of it.
        ///
        /// <para><b>The avoidance decision is made here, in both modes; only the application is ever
        /// deferred.</b> In immediate mode the two are the same instant, which is AS3's shape. In tick
        /// mode the damage terms wait for the drain but the <see cref="HitAvoidance"/> roll does not вЂ”
        /// because its answer is not only a damage input, it is the bit that tells a projectile whether
        /// to keep flying (AS3 <c>weapon/Bullet.as:535</c>). A round that only learned it had missed a
        /// tick after the contact would have travelled up to a full tick past the target by then, and
        /// straight through whatever stood behind it.</para>
        ///
        /// <para><b>The caller does not learn the damage</b> вЂ” a source reports, it does not read back a
        /// number. The verdict is not the damage. It is the single bit a projectile needs to decide
        /// whether to stop, and it is produced <i>here</i> rather than by the caller precisely so that
        /// the avoidance roll is not duplicated: AS3's bullet reads that bit straight off
        /// <c>udarBullet</c>'s return (<c>weapon/Bullet.as:535</c>), and the port moved the roll into
        /// this system, so this is where the bit has to come back out. See <see cref="DamageVerdict"/>.</para>
        /// </summary>
        public DamageVerdict Report(in PendingDamage hit)
        {
            IDamageable target = hit.Target;

            // A null target is a caller fault, not a skipped hit вЂ” see SkippedCount.
            if (target == null)
                return DamageVerdict.Ignored;

            // Liveness is checked here as well as at the drain, and the two checks exist for different
            // reasons. This one keeps a roll from being spent on a target that is already gone: the
            // oracle tests `sost == 4 || disabled` before it calls `udarBullet` at all
            // (`weapon/Bullet.as:513`). The drain-time check catches a target that an earlier hit in
            // the same drain killed.
            //
            // `CanBeHit`, NOT `IsAlive`. The oracle's gate is `sost == 4` вЂ” "removed" вЂ” and a corpse
            // is `sost == 3`, which passes it and DOES get `udarBullet` called on it, avoidance roll
            // and all. This used to read `!IsAlive`, which is `sost >= 3`; that one-word difference is
            // why a body absorbed infinite rounds and could never be shot apart. See
            // docs/AUDIT_corpse_damage_and_piercing_2026-10-18.md.
            if (IsGone(target) || !target.CanBeHit)
            {
                SkippedCount++;
                return DamageVerdict.Ignored;
            }

            bool tickAligned = IsTickAligned;

            // The stream has to be picked BEFORE the roll, and the tick index is only knowable from the
            // loop вЂ” a report arrives from inside the tick being dispatched, so `TickIndex` is already
            // this tick's. In immediate mode there is no tick to salt with.
            IRngService rng = tickAligned ? TickRng(_simLoop.TickIndex) : ImmediateRng();

            if (!RollsHit(hit, rng))
                return DamageVerdict.Evaded;

            if (tickAligned)
            {
                _pending.Add(hit);
                return DamageVerdict.Queued;
            }

            return Apply(hit, rng);
        }

        /// <summary>
        /// Draw the <b>contact-attack damage spread</b> вЂ” AS3 <c>Unit.udarUnit()</c>'s
        /// <c>_loc3_ = Math.random() * 0.4 + 0.8</c> (<c>Unit.as:4149</c>), i.e. <c>Г—0.8..1.2</c>.
        ///
        /// <para><b>Why the caller cannot just roll its own.</b> The stream's owner is here. A roll taken
        /// off <c>UnityEngine.Random</c> вЂ” which is what the enemy code currently does for its reaction
        /// timers вЂ” would make a melee's damage depend on frame pacing and be unreproducible across
        /// peers, and the whole point of <see cref="RngStream.Combat"/> is that it is not.</para>
        ///
        /// <para><b>Why it is not folded into the resolver.</b> It is the one combat roll the oracle takes
        /// <i>before</i> it calls <c>damage()</c>, so it belongs to the caller вЂ” and the resolver's own
        /// spread is a different one: <c>udarBullet</c>'s <c>Г—0.7..1.3</c> (<c>:4085</c>), which a
        /// contact hit does not take at all (<see cref="PendingDamage.SkipsDamageVariance"/>). Folding
        /// this in would silently apply it to prop impacts and explosions too, since they share the
        /// <c>Contact</c> shape.</para>
        ///
        /// <para>Returns <c>1</c> when there is no RNG service, which leaves the hit unspread rather than
        /// zeroing it вЂ” a wrong-but-finite damage is easier to notice than a hit that does nothing.</para>
        /// </summary>
        public float RollContactAttackVariance()
        {
            IRngService rng = IsTickAligned ? TickRng(_simLoop.TickIndex) : ImmediateRng();
            return rng != null ? rng.NextFloat() * 0.4f + 0.8f : 1f;
        }

        public void SimTick(int tickIndex)
        {
            if (_pending.Count == 0)
                return;

            // Measured, because it was invisible. The uncapped profile (`20261208_232734`) put
            // 69.6 ms of the run into `sim.tick` self time with nothing to attribute it to, and this
            // drain is where a burst of simultaneous hits goes: every Apply below can kill a unit,
            // which cascades into loot, ragdoll and messages. The early-out stays OUTSIDE the scope
            // on purpose вЂ” an idle tick reports no call at all rather than a cheap one, so the
            // per-call figure is the cost of a draining tick and never gets diluted by quiet ones.
            using (PfeProfiler.Region("combat.damage.tick",
                "sim: drain the tick's reported hits (armour, crit, kill cascade) -- was hiding in sim.tick self"))
            {
                // Swap first: anything reported during the drain below must land in the fresh list.
                (_draining, _pending) = (_pending, _draining);
                _pending.Clear();

                // The same generator this tick's reports already drew their avoidance rolls from.
                // Fetching a fresh one here would restart the sequence, handing the armour and crit
                // rolls the same numbers the avoidance rolls just used. See TickRng.
                IRngService rng = TickRng(tickIndex);

                int count = _draining.Count;
                for (int i = 0; i < count; i++)
                {
                    Apply(_draining[i], rng);
                }

                _draining.Clear();
            }
        }

        // в”Ђв”Ђ Resolution в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        /// <summary>
        /// The hit-avoidance decision, and the miss report that goes with a failed one. Returns
        /// <c>true</c> when the hit lands.
        /// </summary>
        /// <remarks>
        /// Two exclusions, both the oracle's:
        /// <list type="bullet">
        ///   <item><description>anything that reaches <c>Unit.damage()</c> without a bullet never rolls
        ///     вЂ” a blast (<c>Bullet.explRun</c> calls <c>unit.damage()</c> directly) and a prop impact
        ///     (<c>Unit.udarBox</c>, <c>Unit.as:4237</c>, likewise), so
        ///     <c>miss</c>/<c>precision</c>/<c>dodge</c> do not apply to either. That is
        ///     <see cref="PendingDamage.ReachedDamageWithoutUdarBullet"/>, which is a fact about the call
        ///     path and not about blasts.</description></item>
        ///   <item><description>the roll uses the same per-tick stream as the armour and crit rolls, in
        ///     the oracle's order. <see cref="HitAvoidance.RollsHit"/> reproduces AS3's short-circuits
        ///     exactly, so a shot with <c>miss = 0</c> against a non-evading target consumes no roll
        ///     here and the crit stream stays where AS3 would leave it.</description></item>
        /// </list>
        /// </remarks>
        private bool RollsHit(in PendingDamage hit, IRngService rng)
        {
            if (hit.ReachedDamageWithoutUdarBullet
                || HitAvoidance.RollsHit(hit.Context, hit.Target.Evasion, hit.TravelDistancePixels, rng))
            {
                return true;
            }

            MissedCount++;

            // Published as a miss rather than silence: AS3 shows a "miss" number
            // (`Unit.as:4103-4117`, `txtMiss`), and this message is the only hook the presentation
            // layer has for it.
            _publisher?.Publish(new DamageDealtMessage
            {
                damage     = 0f,
                position   = hit.ImpactPosition,
                isCritical = false,
                isMiss     = true,
            });

            // The floating-damage overlay's feed. Written unconditionally and gated at the view, so
            // the overlay can be switched on mid-burst without having missed the hits that led up to
            // it вЂ” a diagnostic that only records from the moment you enable it cannot show you the
            // shot you enabled it to catch.
            //
            // The target key is what makes a burst ADD UP instead of printing a column of figures:
            // AS3 keeps one `hitPart` per unit and sums into it (`Unit.as:3940-3958`). Without a key
            // every hit is its own figure, which is the per-hit mode.
            DamageEventFeed.Default.Report(
                hit.ImpactPosition, amount: 0f, isCritical: false, isMiss: true,
                targetKey: TargetKeyOf(hit.Target), frame: HitNumberFrame.Miss);

            // AS3 returns -1 here, and that -1 is what keeps the round alive: `Bullet.run` only
            // calls `popadalo()` (the sole setter of the stop flag) when the return is >= 0.
            return false;
        }

        /// <summary>
        /// Publish the <b>miss</b> feedback for a shot a target <i>deflected</i> before it was ever
        /// reported вЂ” AS3 <c>UnitDron.udarBullet()</c>'s <c>numbEmit.cast(вЂ¦ txtMiss вЂ¦)</c>
        /// (<c>UnitDron.as:336-346</c>): the shot was on target, the drone slipped off it, and the
        /// oracle returns <c>-1</c> (no damage, no avoidance roll вЂ” see
        /// <see cref="PFE.Systems.Combat.IProjectileDeflector"/>).
        ///
        /// <para><b>Same two presentation feeds as an avoided hit</b> (<see cref="RollsHit"/>): the
        /// <see cref="DamageDealtMessage"/> the floating text subscribes to, and the overlay's
        /// <see cref="DamageEventFeed"/>. Both are written unconditionally and gated at the view,
        /// exactly like the miss path above вЂ” a caller only checks the oracle's own
        /// <c>param1.flame == 0</c> gate before calling.</para>
        /// </summary>
        public void PublishDeflectedMiss(IDamageable target, Vector3 impactPosition)
        {
            _publisher?.Publish(new DamageDealtMessage
            {
                damage     = 0f,
                position   = impactPosition,
                isCritical = false,
                isMiss     = true,
            });

            DamageEventFeed.Default.Report(
                impactPosition, amount: 0f, isCritical: false, isMiss: true,
                targetKey: TargetKeyOf(target), frame: HitNumberFrame.Miss);
        }

        /// <summary>
        /// Applies a hit whose avoidance decision has already been made, and reports what became of it.
        /// The verdict is the <b>only</b> thing a caller gets back вЂ” not the damage, which stays here.
        /// </summary>
        private DamageVerdict Apply(in PendingDamage hit, IRngService rng)
        {
            IDamageable target = hit.Target;

            // Re-checked at drain time, not just at report time: an earlier hit in this same drain may
            // have killed it, and the GameObject may be gone entirely. `CanBeHit`, for the same reason
            // as the report-time check above вЂ” a body killed by the previous hit in this drain is still
            // a legal target, and the oracle keeps damaging it.
            if (IsGone(target) || !target.CanBeHit)
            {
                SkippedCount++;
                return DamageVerdict.Ignored;
            }

            DamageContext ctx = hit.Context;

            float incoming = hit.IsExplosion
                ? ExplosionDamageFor(ctx, hit, target)
                : ctx.BaseDamage;

            // AS3 `if(param1.damage > 0)` wraps the whole hit block and falls through to `return 0` when
            // it does not hold вЂ” and 0 is >= 0, so the round still stops. A bullet that carries no
            // damage is absorbed, not passed through.
            if (incoming <= 0f)
                return DamageVerdict.Landed;

            // в”Ђв”Ђ Contact retaliation вЂ” AS3 `Unit.as:4079-4085` в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            // Inside `udarBullet`, AFTER the hit-avoidance roll passed and `param1.damage > 0`, and
            // BEFORE the damage-spread roll:
            //     if(this.retDamage && param1.retDam && Boolean(param1.owner))
            //        param1.owner.udarUnit(this);
            // `param1.owner.udarUnit(this)` is called directly, without `attKorp`'s AABB overlap test:
            // a hoof kick or scorpion punch can land from 0.6-0.7 m away with the body boxes apart.
            // The target's `TryRetaliateContactAttack` still applies its own `neujaz > 0` gate, grants
            // the contact window, rolls the 0.8..1.2 contact variance, exchanges momentum and reports a
            // `PendingDamage.Contact` hit back through this system.
            if (!hit.ReachedDamageWithoutUdarBullet
                && ctx.RetDam
                && target is IContactRetaliator retaliator
                && retaliator.RetaliatesOnContact)
            {
                object attacker = hit.Attacker;
                if (attacker == null && ctx.OwnerId.IsValid)
                {
                    PFE.Core.Ids.IEntityRegistry registry = PFE.Core.RuntimeEntityIdContext.Registry;
                    if (registry != null)
                    {
                        registry.TryGetEntity<object>(ctx.OwnerId, out attacker);
                    }
                }

                if (attacker != null && !ReferenceEquals(attacker, target))
                {
                    retaliator.TryRetaliateContactAttack(attacker);
                }
            }

            // в”Ђв”Ђ Damage spread в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            // AS3 `Unit.as:4085` вЂ” `_loc4_ = param1.damage * (Math.random() * 0.6 + 0.7)`, inside the
            // `if (param1.damage > 0)` block, so it sits AFTER that gate (hence below, not above) and
            // BEFORE `this.damage()`, whose body applies vulnerability then armour then crit. So the
            // spread lands on the pre-armour number, and crit amplifies the spread value вЂ” the
            // oracle's order.
            //
            // AS3 has the spread at TWO sites with this same shape: `udarBullet():4085` and
            // `explGas():763`. A blast reaches `unit.damage()` without `udarBullet`, so it skips the
            // first вЂ” and takes the second. An `explTip 1` blast takes a `udarBullet` spread anyway,
            // through the child bullet `explBullet()` spawns. So the ONLY path in the oracle with no
            // spread anywhere is a prop impact (`udarBox`), and that is what SkipsDamageVariance
            // encodes.
            //
            // This used to read the call-path flag, on the reading that "no udarBullet" meant "no
            // spread" вЂ” which made every blast do its falloff value exactly, when the oracle gives it
            // the same Г—0.7..1.3 a bullet gets. See PendingDamage.SkipsDamageVariance for the
            // citations.
            //
            // The draw happens even under the testDam debug toggle вЂ” `DamageVariance.Roll` takes the
            // roll first and only then decides whether to report it вЂ” because the combat stream is
            // shared with the armour-reliability and crit rolls below. Skipping the draw would shift
            // every later roll in the same tick, which is a replication bug, not a debug convenience.
            if (!hit.SkipsDamageVariance)
            {
                incoming *= DamageVariance.Roll(rng, _debugSettings != null && _debugSettings.TestDamage);
            }

            // в”Ђв”Ђ The target's last look at the SHOT в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            // AS3 `UnitAlicorn.damage():415-429` and `UnitPlayer.damage():3253-3268` are overrides that
            // run at the TOP of `damage()` вЂ” after `udarBullet` has spread the hit, before the base
            // body's vulnerability, armour and crit вЂ” and they can `return 0`, which refuses the hit
            // outright. Two of their behaviours are gated on facts that exist only on the shot (the
            // weapon's tip, the owner being the player, the weapon's `dopEffect`), so they cannot be
            // expressed through `DamageOutcome`. This is the seam: an optional interface, asked only
            // when the target implements it.
            //
            // **It must be asked BEFORE the vulnerability multiply, and that is not a stylistic
            // ordering.** `super.damage()` applies `param1 *= vulner[param2]` and then returns 0 at
            // `:3563` when the result is zero вЂ” but the override has already run by then. The case
            // this decides is the alicorn's psy bolt: `alipsy2` carries `tipdam='8'` (`D_EMP`) and the
            // player's table is AS3's baseline, which is 0 for EMP, so the hit is nullified and its
            // status effect is the *only* thing it was ever going to deliver. Asked after the
            // multiply, the red circles are completely inert: no damage (correct) and no
            // horror/vote/disorient (wrong).
            //
            // `Refused` is deliberately not `Landed`: nothing is subtracted, worn, critted or thrown.
            // The round still stops, which is the one thing it shares with a landed hit вЂ” AS3's `return
            // 0` is `>= 0` to `udarBullet`'s caller.
            if (target is IDamageContextSink contextSink && contextSink.OnDamageContext(in ctx))
            {
                RefusedCount++;
                return DamageVerdict.Refused;
            }

            // в”Ђв”Ђ The target's own multiplier on the shot в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            // AS3 `UnitZebra.damage():114-120` вЂ” `if(param3 && param3.owner && param3.owner.fraction
            // == 4) return super.damage(param1 * 0.3, вЂ¦)`. Today that is the only implementation, and
            // it is why a zebra shrugs off four fifths of a robot's fire.
            //
            // **Here, and not folded into `AllVulnerabilityMultiplier`, because of the flat armour
            // term.** `param1 * 0.3` happens in the override, i.e. before `super.damage()` subtracts
            // the target's armour rating (`:3629-3637`); `allVulner` is applied at `:3681`, after it.
            // On a 0.3 hit against 5 points of armour the two orders differ by 3.5 points of damage
            // per shot, so this is a real difference and not a stylistic one.
            //
            // It also has to sit AFTER the spread draw for the same reason the sink does: the
            // oracle's `param1` here is already the spread value (`udarBullet():4085`), and moving
            // the call above `DamageVariance.Roll` would consume the tick's rolls in a different
            // order вЂ” a replication bug, not a rounding one.
            if (target is IIncomingDamageScaler scaler)
            {
                incoming *= scaler.IncomingDamageScale(in ctx);
            }

            // в”Ђв”Ђ Vulnerability в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            // AS3 `Unit.damage():3527-3530` вЂ” `if(param2 < kolVulners) param1 *= this.vulner[param2]`.
            // It is the FIRST term applied, and that ordering is load-bearing: the armour pool block
            // reads param1 at `:3580` (`_loc9_ = param1`), so the wear is computed from the
            // post-vulnerability damage, not the raw hit. Applying this after the wear would give a
            // resistant target armour that lasts longer than the oracle's.
            incoming *= VulnerabilitiesFor(target).GetVulnerability(ctx.DamageType);

            // в”Ђв”Ђ Creature-family multiplier вЂ” AS3 `Unit.damage():3533-3562` в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            //     if(param3)
            //        if(param3.owner && param3.owner.player && Boolean(this.opt)) {
            //           if(this.opt.pony)    param1 *= owner.pers.damPony;
            //           if(this.opt.zombie)  param1 *= owner.pers.damZombie;
            //           ... robot / insect / monster / alicorn ...
            //        }
            // Gated on `param3` (a bullet): melee (`udarUnit`) and blasts reach `damage()` with no
            // bullet and never take it. The owner-side player check is carried by the values вЂ” an
            // enemy source answers 1 for every family, so only the player's Pers perks move the hit.
            // Sits after vulnerability and before the zero gate, exactly where the oracle puts it.
            if (hit.HasBullet && target.Family != UnitFamily.None)
            {
                incoming *= ctx.FamilyDamage.For(target.Family);
            }

            // AS3 `:3563-3566` вЂ” `if(param1 == 0) return 0`. A zeroed hit is not "0 damage applied":
            // it does nothing at all. No wear, no floating number, no event вЂ” so the resolver must not
            // fall through and hand `DamageOutcome.None` to a target that would still record a hit.
            //
            // It still STOPS the round, though: `Unit.damage()` returns 0 and `udarBullet` returns that
            // 0, which is >= 0. Being immune to a damage type is not the same as being transparent to it.
            if (incoming <= 0f)
            {
                // ...and it is still THROWN. `udarBullet` calls `otbros` after `damage()` whatever
                // `damage()` returned (`Unit.as:4090-4091`), so a target immune to the type is pushed
                // anyway. The draw order is unaffected: this path never reached the armour or crit rolls,
                // so the knockback draw is the next one either way.
                ApplyKnockback(hit, target, ctx, rng);
                return DamageVerdict.Landed;
            }

            ArmourState armour = target.Armour;
            // в”Ђв”Ђ The spell/boss shield's two target-side reads в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            // AS3 `Unit.shithp` / `Unit.shitArmor` (`Unit.as:134/160`). Read once, here, because both
            // are consumed by two *different* statements in `Unit.damage()` and reading them twice
            // would be two chances to see two different values:
            //
            //   * `:3578` вЂ” the armour-pool gate refuses to wear the plate at all while a shield is up
            //     and the hit is no larger than the rating (`shithp <= 0 || param1 > shitArmor`). The
            //     oracle writes the whole condition inline; `SpellShield.PermitsArmourPoolWear` is that
            //     term on its own, tested against the oracle's numbers.
            //   * `:3629-3637` вЂ” the reduction block spends the pool and adds `shitArmor` to the
            //     reduction. `SpellShield.ArmourRating` is the rating, zero when no shield is up.
            //
            // Both are live per-tick reads, like `Armour` and `SkinResistance` above. A target with no
            // shield answers `0`/`0`, the gate opens, and nothing about the unshielded path changes.
            float shieldHp = target.ShieldHp;
            float shieldArmor = target.ShieldArmor;
            bool persistShieldDrain = true;
            if (target is IDirectionalShieldProvider directionalShield
                && directionalShield.TryGetHitShield(
                    in hit, out float hitShieldHp, out float hitShieldArmor, out bool persist))
            {
                shieldHp = hitShieldHp;
                shieldArmor = hitShieldArmor;
                persistShieldDrain = persist;
            }

            DamageOutcome outcome = _calculator.ResolveDamage(
                incomingDamage: incoming,
                // AS3 `:3578-3584` вЂ” the pool wears only when the shield permits it, and it wears the
                // hit *minus* the shield's rating (`_loc9_ = param1; if(shithp > 0) _loc9_ -= shitArmor`).
                // Both halves used to be missing here: the gate was absent, and
                // `ArmourWear.PoolIntegrityDamage`'s `spellShieldAbsorb` argument was written, tested
                // and never supplied by any caller.
                armourIntegrityDamage: SpellShield.PermitsArmourPoolWear(shieldHp, shieldArmor, incoming)
                    ? armour.WearFrom(
                        ctx.DamageType,
                        // AS3 `UnitPlayer.as:3297` вЂ” `this.currentArmor.damage(param1 * this.pers.armorVulner, param2)`.
                        // The wear multiplier is applied to the INCOMING hit before the plate's own resist
                        // and channel maths, exactly where the oracle multiplies it: on the way in, not on
                        // the result. The `durable` perk sets 0.8, so armour lasts 25% longer; a unit with
                        // no `Pers` answers 1 and its plate wears exactly as it did before.
                        incoming * target.ArmourVulnerability,
                        armourMultiplier: ctx.ArmorMultiplier,
                        spellShieldAbsorb: SpellShield.ArmourRating(shieldHp, shieldArmor))
                    : 0f,
                armour: armour,
                rng: rng,
                damageType: ctx.DamageType,
                piercing: ctx.Piercing,
                armourMultiplier: ctx.ArmorMultiplier,
                critChance: ctx.CritChance,
                critMultiplier: ctx.CritMultiplier,
                // AS3 `Unit.damage():3611-3632` вЂ” the target's natural resistance, assigned as the
                // floor of whichever reduction branch the damage type reaches, before the
                // probabilistic armour roll adds to it. Read from the target, because it is not a
                // constant: UnitTrain raises it to 20 for the armoured variant and Unit.setLevel()
                // scales it by level (:1611). This used to be a literal 0f вЂ” the calculator applied
                // a term no caller could ever supply, so the armoured training dummy resolved
                // identically to the plain one. A target with no stats answers 0, which is AS3's
                // default and leaves every unarmoured unit's numbers unchanged.
                skinResistance: target.SkinResistance,
                // в”Ђв”Ђ The two attacker-side crit channels, and the target-side gate в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
                // AS3 `Unit.damage():3659-3666` (stealth crit) and `:3671-3677` (disintegration).
                // Both values ride on the shot вЂ” the context carried them from fire time вЂ” while the
                // two target reads are live: `this.doop` and `this.hp`.
                //
                // `target.CurrentHealth` is the health BEFORE this hit, which is what the oracle's
                // `this.hp` holds at :3671: the damage() body has not yet subtracted `param1` (that
                // happens at :3705). Passing the post-hit value would make the disintegr gate test the
                // wrong number.
                critInvisChance: ctx.CritInvis,
                desintegrChance: ctx.Desintegr,
                targetCurrentHp: target.CurrentHealth,
                targetIsNonLiving: target.IsNonLiving,
                // в”Ђв”Ђ The two target-side position reads, for the D_SPARK rule в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
                // AS3 `Unit.damage():3567-3573` halves an electrical hit on a target that is off the
                // ground and not in water. Both reads are live off the target, like `Armour` and
                // `SkinResistance` above, because they change every tick.
                //
                // This is what makes `alilight` (`<char tipdam='9'>` = D_SPARK) hurt for its full 50 on
                // the ground and for 25 in the air вЂ” the reported "it hit harder when I was on the
                // ground".
                targetIsGrounded: target.IsGrounded,
                targetIsInWater: target.IsInWater,
                // в”Ђв”Ђ The global vulnerability multiplier в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
                // AS3 `Unit.damage():3681`. Today this carries the spell/boss shield (0.6, or 0.4 on
                // tr3 вЂ” `UnitAlicorn.as:586-593`); it is also the seam the player's
                // `CharacterStats.allVulnerMult` (defense/survival/consumables) will reach, which
                // `BloodSprayRules.cs:46` recorded as computed-and-dropped.
                allVulnerabilityMultiplier: target.AllVulnerabilityMultiplier,
                // в”Ђв”Ђ The shield pool and its rating, for the reduction block в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
                // AS3 `Unit.damage():3629-3637`. `shieldHp` is worn by the whole hit and `shieldArmor`
                // is added to the reduction вЂ” the shield absorbs *and* blunts, which is why a shielded
                // alicorn is a genuinely different target rather than just one with more HP. The
                // resolver hands the post-hit pool back on `DamageOutcome.ShieldHpAfter`, and
                // `UnitStats.ApplyDamage` writes it down; this call never touches the field.
                shieldHp: shieldHp,
                shieldArmour: shieldArmor);

            if (!persistShieldDrain)
            {
                // Transient per-hit directional shields (AS3 `UnitTurret.damage():517-521` resets
                // `shithp = 0; shitArmor = 0;` right after `super.damage()`) must not persist a
                // residual pool onto UnitStats.ShitHp.
                outcome = outcome.WithShieldHpAfter(DamageOutcome.NoShield);
            }

            if (hit.SuppressStagger)
            {
                outcome = outcome.WithSuppressStagger(true);
            }

            target.ApplyDamage(outcome);
            ResolvedCount++;

            // в”Ђв”Ђ On-hit status effects вЂ” AS3 `Unit.damage():3763-3834` в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            //
            // The oracle runs this block inside damage(), AFTER the hp subtraction (`:3705`) and BEFORE
            // the `otbros` throw (`:4090-4091`). So it belongs here вЂ” after ApplyDamage, before
            // ApplyKnockback вЂ” and the three producers run in source order.
            //
            // Two of the three need a roll, and the oracle's order is fixed: the contusion draw comes
            // first (`:3763`), then the dopEffect draw (`:3771`), then the unconditional ammoFire
            // (`:3830`). Taking them out of order would shift every later draw in the tick, which is a
            // replication divergence rather than a gameplay bug вЂ” see the RNG notes on this class.
            //
            // Short-circuiting matters as much as order: `dopCh >= 1` (62 of the 80 data rows) spends
            // NO draw, and a contusion roll happens only for an explosive hit on a living, non-robot
            // target. Both are expressed by only drawing when the guard passes.
            ApplyOnHitEffects(hit, target, outcome, rng);

            // в”Ђв”Ђ The blood spray вЂ” AS3 `Unit.damage():3844-3901` в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            //
            // Position in the sequence is the oracle's: the blood block sits AFTER the on-hit status
            // effects (`:3763-3834`) and BEFORE the impact-feedback block (`:3906`), and `otbros` is
            // called from `udarBullet` only after `damage()` has returned вЂ” so it is after this too.
            //
            // It draws from the PRESENTATION stream, so it consumes no combat draw and cannot shift the
            // knockback roll below. That is a deliberate divergence from the oracle's single global
            // `Math.random()` and it is argued on EmitBloodSpray.
            EmitBloodSpray(hit, target, outcome);

            // AS3 gates the floating number on `showNumbs`, and that gate includes the unit's state:
            // `_loc6_ = (this.sost == 1 || this.sost == 2) && this.showNumbs && param1 > 0.5`
            // (`Unit.as:3683`). A corpse is `sost == 3`, so it takes the damage and throws the blood
            // but prints no number. Both feeds below are number feeds вЂ” `FloatingTextManager`
            // subscribes to the message and `DamageEventFeed` is read by the overlay вЂ” so both are
            // gated together rather than leaving one of them printing on a body.
            bool showsDamageNumber = target.IsAlive;

            if (showsDamageNumber)
            {
                _publisher?.Publish(new DamageDealtMessage
                {
                    damage = outcome.HpDamage,
                    position = hit.ImpactPosition,
                    isCritical = outcome.IsCritical,
                    // Reached only past the avoidance roll above, so a published hit genuinely landed.
                    isMiss = false,
                });

                // See the miss path above for why this is unconditional rather than gated on the channel.
                DamageEventFeed.Default.Report(
                    hit.ImpactPosition, outcome.HpDamage, outcome.IsCritical, isMiss: false,
                    targetKey: TargetKeyOf(target), frame: FrameFor(target, hit, outcome));
            }

            // Last, and the position is load-bearing: AS3 runs `otbros()` after `this.damage()`
            // (`Unit.as:4090-4091`), so this draw has to follow the armour and crit draws. Taking it any
            // earlier would hand every later hit in the tick a stream one draw out of step.
            ApplyKnockback(hit, target, ctx, rng);

            return DamageVerdict.Landed;
        }

        /// <summary>
        /// The <c>visualNumb</c> frame for a landed hit вЂ” which is to say, the colour of the number
        /// (<c>Unit.as:3908-3927</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Only two of the oracle's four assignments can fire here, and that is correct.</b>
        /// AS3's sequence is <c>1</c>; then <c>2</c> if the target is the player <i>or</i> the hit was a
        /// stealth crit (<c>_loc5_ &gt;= 2</c>); then <c>3</c> if <c>param4</c>; then <c>11</c> if the
        /// player took <c>D_PINK</c>. <c>param4</c> is the <b>ambient</b> flag вЂ” the path bleed, poison,
        /// burning, acid and <c>D_INSIDE</c> take (<c>Unit.as:3167</c>, <c>:3176</c>,
        /// <c>Effect.as:417-438</c>) вЂ” and that path does not reach this system at all in the port, so
        /// there is no <c>3</c> to assign yet.</para>
        ///
        /// <para><b>It is deliberately NOT keyed on <see cref="PendingDamage.ReachedDamageWithoutUdarBullet"/>.</b>
        /// That flag means "a blast or a crate impact", and AS3 gives those frame <c>1</c>/<c>2</c> like
        /// any other hit вЂ” <c>Bullet.explGas():788</c> and <c>Unit.udarBox():4237</c> both call
        /// <c>damage()</c> with three arguments, leaving <c>param4</c> at its <c>false</c> default. Painting
        /// blast damage purple would be a plausible-looking invention that no line of the oracle
        /// supports.</para>
        /// </remarks>
        private static int FrameFor(IDamageable target, in PendingDamage hit, in DamageOutcome outcome)
        {
            bool onPlayer = target is UnitController unit && unit.IsPlayer;

            if (onPlayer && hit.Context.DamageType == DamageType.Pink)
                return HitNumberFrame.Pink;

            return onPlayer || outcome.IsStealthCritical
                ? HitNumberFrame.PlayerDamage
                : HitNumberFrame.Damage;
        }

        /// <summary>
        /// The identity the hit-number feed accumulates against вЂ” AS3's per-unit <c>hitPart</c>
        /// (<c>Unit.as:540</c>). <c>0</c> for a target that is not a Unity object, which switches the
        /// feed to one figure per hit for it rather than silently pooling every such hit together.
        /// </summary>
        private static int TargetKeyOf(IDamageable target)
            => target is Object unityTarget ? unityTarget.GetInstanceID() : 0;

        /// <summary>
        /// The blood a landed hit throws вЂ” the port of AS3 <c>Unit.damage()</c>'s blood block
        /// (<c>fe/unit/Unit.as:3844-3901</c>). This is the <i>thin</i> half: it converts two Unity
        /// world positions into AS3 room-local pixels, mirrors the direction, and forwards what
        /// <see cref="BloodSprayRules"/> decides. The gate, both anchors and the gib arithmetic live
        /// there, Unity-free, so they are pinned by fixtures rather than being reachable only through a
        /// <c>MonoBehaviour</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>Why the damage system and not the projectile.</b> AS3's blood block is inside
        /// <c>Unit.damage()</c> вЂ” the <i>target's</i> method, not the bullet's вЂ” so it runs for every
        /// damage source, melee and blasts included. <see cref="Apply"/> is the port's one place with
        /// the same position in the sequence.</para>
        ///
        /// <para><b>The presentation stream, deliberately.</b> The oracle draws from a single global
        /// <c>Math.random()</c>, so its blood draws do shift the knockback roll that <c>otbros</c> takes
        /// immediately afterwards. The port cannot reproduce that without giving up per-stream
        /// determinism, and should not want to: every draw here selects a particle, a count or a jitter
        /// and none of them feeds back into damage, so drawing from the combat stream would let a
        /// <i>visual</i> move a gameplay number.</para>
        ///
        /// <para><b>Two anchors, so two conversions.</b> A bullet throws the spray from its own contact
        /// point (<c>param3.X/Y</c>); anything else drops it from the target's mid-height
        /// (<c>X</c>, <c>Y - scY/2</c>) where <c>X</c>/<c>Y</c> is the target's own origin. The rules
        /// express every emission as an offset from that origin, which is why the anchor is the unit and
        /// not the sprite's centre вЂ” see <see cref="IBloodSpraySource.WorldPosition"/>.</para>
        ///
        /// <para><b>Refusing is the point.</b> With no room pushed there is no origin and no room
        /// height, so there is no correct position. The adapter answers false, this returns, and the
        /// refusal is counted on the adapter rather than placing particles somewhere plausible and
        /// wrong.</para>
        /// </remarks>
        private void EmitBloodSpray(in PendingDamage hit, IDamageable target, in DamageOutcome outcome)
        {
            if (_particleEmitter == null) return;

            // A damageable that is not a unit вЂ” a crate, a mine вЂ” does not implement this, and the
            // oracle agrees: its blood block is a Unit behaviour, so those targets draw no blood.
            if (!(target is IBloodSpraySource bloodSource)) return;

            // AS3 `if(!(this.player && World.w.alicorn))` (`Unit.as:3861`) вЂ” the whole blood block,
            // including the gib, sits inside that test. The unit answers it because only the unit can:
            // see `IBloodSpraySource.SuppressesBloodSpray` for why a world-level flag here would
            // suppress every enemy's spray too.
            if (bloodSource.SuppressesBloodSpray) return;

            if (!_particleEmitter.TryToAs3Local(bloodSource.WorldPosition, out Vector2 unitLocal))
                return;

            // The bullet branch anchors on the round's contact point. Same room, so if the target
            // converted the bullet will too; if it somehow does not, the emit still happens from the
            // target вЂ” a spray at the right place in the wrong room is a smaller error than no spray.
            float impactX = unitLocal.x;
            float impactY = unitLocal.y;
            if (hit.HasBullet &&
                _particleEmitter.TryToAs3Local(hit.BulletPosition, out Vector2 bulletLocal))
            {
                impactX = bulletLocal.x;
                impactY = bulletLocal.y;
            }

            // AS3's `param3.dx / param3.vel`. The port's direction is Unity space (Y up) and the
            // oracle's is not (Y down), so the Y component is mirrored here. This is the one conversion
            // the rules cannot do themselves вЂ” they never see a Unity vector. X needs no mirror, and
            // `mirr` reads the sign of X, so it needs none either.
            Vector2 direction = hit.Context.KnockbackDir;

            var ctx = new BloodSprayContext(
                blood:        bloodSource.BloodType,
                damageType:   hit.Context.DamageType,
                // AS3's `param1` as it stands at :3844 вЂ” after vulnerability, armour and crit, which is
                // the number the target's hp was actually reduced by. The port's post-armour figure,
                // not the pre-armour `incoming` local.
                damage:       outcome.HpDamage,
                mass:         target.Mass,
                anyCritical:  outcome.AnyCritical,
                hasBullet:    hit.HasBullet,
                impactX:      impactX,
                impactY:      impactY,
                directionX:   direction.x,
                directionY:  -direction.y,
                unitX:        unitLocal.x,
                unitY:        unitLocal.y,
                spriteWidth:  bloodSource.SpriteSizePixels.x,
                spriteHeight: bloodSource.SpriteSizePixels.y);

            if (!BloodSprayRules.Plan(ctx, PresentationRng(), _bloodEmits)) return;

            // EmitAt, not Emit: the rules already produced AS3 room-local pixels, so going back out to
            // Unity space and in again is how the Y mirror gets applied a second time.
            foreach (ParticleEmit emit in _bloodEmits)
            {
                _particleEmitter.EmitAt(
                    emit.Id,
                    new Vector2(unitLocal.x + emit.OffsetX, unitLocal.y + emit.OffsetY),
                    emit.Spec);
            }
        }

        /// <summary>
        /// The unseeded presentation stream, resolved once. <c>GetStream</c> builds a fresh generator per
        /// call, so fetching per hit would hand every hit an identical sequence вЂ” the same trap the
        /// combat stream's memoization exists to avoid.
        /// </summary>
        private IRngService PresentationRng()
        {
            if (_presentationRng == null && _rngService != null)
                _presentationRng = _rngService.GetStream(RngStream.Presentation);
            return _presentationRng;
        }

        /// <summary>
        /// Applies AS3's <c>Unit.otbros()</c> вЂ” the throw a landed hit gives its target.
        /// </summary>
        /// <remarks>
        /// <para><b>Direct hits only, and the predicate is the call path.</b> <c>otbros</c> has exactly
        /// <b>one</b> call site in the oracle вЂ” <c>Unit.as:4091</c>, inside <c>udarBullet</c>, one line
        /// after <c>this.damage()</c> at <c>:4090</c>. So "this hit did not go through
        /// <c>udarBullet</c>" is also the predicate for "this hit gets no throw", which is exactly
        /// <see cref="PendingDamage.ReachedDamageWithoutUdarBullet"/>. That is why the guard below reads
        /// the flag rather than <c>IsExplosion</c>: a blast damages through <c>Bullet.explRun</c>, which
        /// calls
        /// <c>unit.damage()</c> directly, and a prop impact through <c>Unit.udarBox</c>
        /// (<c>:4237</c>), which does the same вЂ” neither reaches <c>:4091</c>. AS3's blast-shaped blasts
        /// <i>do</i> push, but by a separate mechanism вЂ” <c>explBlast</c> spawns a radial child bullet
        /// per unit, aimed away from the centre with <c>knockx = dx / vel</c> вЂ” and that is
        /// <see cref="ApplyBlastKnockback"/>'s job, not this one's. Folding it in here would give a gas
        /// cloud (`explGas` never calls `otbros`) and a crate impact the throw they must not have.</para>
        ///
        /// <para><b>Why the <c>IsExplosion</c> form was wrong even though it looked right.</b> It produced
        /// the correct answer for the one non-<c>udarBullet</c> caller that existed when it was written,
        /// and it kept producing it for blasts after <see cref="PendingDamage.Contact"/> was added вЂ” but a
        /// crate impact fell through to the draw below and consumed a knockback roll the oracle never
        /// takes. The impulse it then produced was zero (<c>DamageContext.Contact</c> stamps no knock and
        /// no direction), so nothing visible would have exposed it: a silent extra draw on the shared
        /// combat stream is a replication divergence, not a gameplay bug, which is the kind that only
        /// shows up as "the same seed gives different numbers on the second peer".</para>
        ///
        /// <para><b>The draw happens even for a zero-knock weapon.</b> AS3 draws before multiplying by
        /// <c>otbros</c>, so short-circuiting on <c>Knockback == 0</c> вЂ” which most weapons carry вЂ” would
        /// skip a draw the oracle takes and desynchronise every later roll in the tick. Only
        /// <see cref="IDamageable.IsInvulnerable"/> skips the draw, because AS3 returns before it in that
        /// one case.</para>
        ///
        /// <para><b>The impulse is converted here, and this is the only place that may do it.</b>
        /// <see cref="DamageContext.Knockback"/> is AS3's <c>otbros</c> вЂ” a per-<i>frame</i> velocity in
        /// pixels, because <c>Unit.otbros()</c> adds it straight to <c>dx</c>/<c>dy</c>
        /// (<c>Unit.as:4254-4255</c>), which <c>Unit.run()</c> then adds to <c>X</c> once per frame. The
        /// port's <see cref="IDamageable.ApplyKnockback"/> feeds <c>UnitController._velocity</c>, which is
        /// Unity units per <b>second</b> вЂ” it is multiplied by <c>Time.fixedDeltaTime</c> in
        /// <c>UnitController.Move</c>. Those are different quantities, and
        /// <see cref="TileQueryConstants.PerFrameVelocityToUnitsPerSecond"/> is the conversion. Omitting
        /// it made every shot throw 1/0.3 = <b>3.33Г—</b> too hard, which is exactly what the minigun
        /// play-test reported; for a high-<c>knock</c> weapon it is the difference between a stagger and
        /// a launch. <see cref="KnockbackMath"/> stays unit-free on purpose вЂ” it models the oracle's
        /// <c>random * 0.4 + 0.8</c> and the <c>knocked / massa</c> ratio, and knows nothing about frames
        /// or seconds.</para>
        /// </remarks>
        private static void ApplyKnockback(in PendingDamage hit, IDamageable target,
                                           in DamageContext ctx, IRngService rng)
        {
            // The oracle's single `otbros` call site is inside `udarBullet` (`Unit.as:4091`), so the
            // flag that means "reached `damage()` without `udarBullet`" is the one that means "no
            // throw" вЂ” see the remarks. Returning on `IsExplosion` instead would let a crate impact
            // (`udarBox`) take this draw.
            if (hit.ReachedDamageWithoutUdarBullet)
            {
                // The blast shape still throws, through the child bullet `explBlast` spawns. The two
                // mechanisms are alternatives, not layers: a hit takes either this draw or that one.
                ApplyBlastKnockback(hit, target, rng);
                return;
            }

            // AS3 `Unit.otbros():4245-4248` returns BEFORE the draw, so this test has to come first.
            if (target.IsInvulnerable) return;

            float scale = KnockbackMath.Roll(rng, target.Knocked, target.Mass);

            // px/frame в†’ units/s, at the boundary where the oracle's units stop and Unity's begin.
            float speedUnitsPerSecond = ctx.Knockback * scale
                                      * TileQueryConstants.PerFrameVelocityToUnitsPerSecond;

            Vector2 impulse = ctx.KnockbackDir * speedUnitsPerSecond;

            // The draw above is unconditional вЂ” see the remarks. Only the WRITE is skippable, and it is
            // skipped when it would be a no-op anyway: most weapons carry `@knock = 0`, and a context
            // whose direction was never stamped (DamageContext.FromWeapon's zero) means "no knockback",
            // deliberately, rather than an invented one.
            if (impulse.sqrMagnitude <= 0f) return;

            target.ApplyKnockback(impulse);
        }

        /// <summary>
        /// Applies AS3's <b>blast</b> throw вЂ” the push an <c>explBlast()</c> pulse gives every target it
        /// catches, through the radial child bullet it spawns (<c>weapon/Bullet.as:796-838</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>The oracle's mechanism, in full.</b> <c>explBlast()</c> walks the room's units and,
        /// for each one inside <c>explRadius + scX</c>, calls <c>explBullet()</c> (<c>:807-838</c>). That
        /// helper builds a <c>Bullet</c> aimed away from the blast centre with</para>
        /// <code>
        /// dx = (targetX - X) / d * param3 / 3;      // :849-850
        /// dy = ((targetY - scY/2) - Y) / d * param3 / 3;
        /// vel = param3 * (1 + d / param3 * 4) / 3;  // :848
        /// knockx = dx / vel;                        // :851-852
        /// </code>
        /// <para>so the direction is the unit vector away from the centre and its magnitude is
        /// <c>1 / (1 + 4d/r)</c> вЂ” <see cref="ExplosionBlastRules.KnockScale"/>. The child then reaches
        /// <c>udarBullet</c>, which calls <c>this.otbros(param1)</c> (<c>Unit.as:4091</c>) and adds
        /// <c>knockx * otbros * (0.8..1.2) * knocked / massa</c> to the target's velocity
        /// (<c>:4249-4256</c>). This method performs exactly that composition.</para>
        ///
        /// <para><b>Three gates, each with its own reason.</b></para>
        /// <list type="bullet">
        ///   <item><description><b>Blast shape only.</b> <c>explGas()</c> damages through
        ///     <c>unit.damage()</c> and never spawns a child bullet, so a gas pulse does not push. The
        ///     flag is <see cref="PendingDamage.IsBlastShape"/>.</description></item>
        ///   <item><description><b>Inside the per-target radius.</b> A target <c>explBlast</c> did not
        ///     catch has no child bullet, and therefore takes <b>no draw</b> вЂ” so the radius test comes
        ///     before the roll, exactly as the oracle's loop does.</description></item>
        ///   <item><description><b>Not invulnerable.</b> Both blast loops skip <c>_loc1_.invulner</c>
        ///     before they build anything (<c>:809</c>), which is stricter than <c>otbros</c>'s own
        ///     early return вЂ” here it means no draw either.</description></item>
        /// </list>
        ///
        /// <para><b>The roll is taken even when <c>otbros</c> is zero.</b> A blast weapon authored with
        /// no <c>@knock</c> still spawns its child bullet, so the oracle still spends this draw вЂ” the
        /// zero only arrives at the final multiply. Short-circuiting on <c>BlastKnockback == 0</c> would
        /// desynchronise the shared combat stream for every later hit in the same tick, which is
        /// invisible in gameplay and fatal to replication.</para>
        ///
        /// <para><b>The player's <c>norma(вЂ¦, 10)</c> is not needed.</b> <c>explBlast():827-834</c>
        /// re-normalises the vector to magnitude 10 for the player, but <c>norma</c> only ever
        /// <i>shrinks</i> (<c>Obj.as:251</c>) and this magnitude is at most 1. See
        /// <see cref="ExplosionBlastRules"/>'s remarks.</para>
        /// </remarks>
        private static void ApplyBlastKnockback(in PendingDamage hit, IDamageable target,
                                                IRngService rng)
        {
            if (!hit.IsBlastShape) return;

            // AS3's two blast loops skip an invulnerable target before it ever gets a child bullet.
            if (target.IsInvulnerable) return;

            float radius = EffectiveBlastRadius(hit, target);

            // `explBlast` skips an airborne-only read and measures to the target's mid-height вЂ” the
            // same anchor the falloff uses, so a target cannot be damaged by a blast that did not
            // catch it.
            Vector3 offset = BlastAnchorFor(target, hit.ImpactPosition) - hit.ExplosionCentre;
            float distance = offset.magnitude;

            if (!ExplosionBlastRules.Catches(distance, radius)) return;
            if (rng == null) return;

            float scale = KnockbackMath.Roll(rng, target.Knocked, target.Mass);
            float speedUnitsPerSecond = hit.BlastKnockback
                                      * ExplosionBlastRules.KnockScale(distance, radius)
                                      * scale
                                      * TileQueryConstants.PerFrameVelocityToUnitsPerSecond;

            if (speedUnitsPerSecond <= 0f) return;

            // AS3 divides by the distance twice here and produces NaN at dead centre. A stable axis is
            // the only sane answer for a target occupying the blast origin: it is a real push (that
            // target is inside the blast), just not a radial one.
            Vector2 direction = distance > 0f
                ? new Vector2(offset.x, offset.y) / distance
                : Vector2.up;

            target.ApplyKnockback(direction * speedUnitsPerSecond);
        }

        /// <summary>
        /// Runs AS3's on-hit status-effect producers against a landed hit, taking the two rolls the
        /// oracle takes and in the oracle's order.
        /// </summary>
        /// <remarks>
        /// <para><b>The rolls belong here and not in <see cref="OnHitEffectProducers"/>.</b> AS3's
        /// producers are a sequence of <c>Math.random()</c> calls interleaved with the applications,
        /// on the same stream as the armour, crit and knockback rolls. A producer that rolled its own
        /// would take its draw at a different point in the sequence вЂ” which is exactly the reason
        /// <c>PendingDamage</c> threads the avoidance roll through instead of rolling internally.</para>
        ///
        /// <para><b>The draws are taken only when the guard passes.</b> <c>dopCh &gt;= 1</c> is the
        /// oracle's <c>(param3.weap.dopCh &gt; 0 &amp;&amp; (dopCh &gt;= 1 || Math.random() &lt; dopCh))</c>,
        /// so the usual case (ch='1') spends nothing, and the contusion roll is gated on an explosive
        /// hit on a living non-robot target. Rolling unconditionally would desynchronise the stream
        /// for every later hit in the tick while looking completely correct.</para>
        /// </remarks>
        private void ApplyOnHitEffects(in PendingDamage hit, IDamageable target, in DamageOutcome outcome, IRngService rng)
        {
            if (target is not IEffectReceiver receiver)
            {
                return;
            }

            DamageContext ctx = hit.Context;

            // AS3's stun / contusion rolls test `param1 / this.maxhp` AFTER `Unit.damage()` has already
            // reduced `param1` in place вЂ” vulnerability, family multipliers, spark airborne halving,
            // flat armour, skin, shield rating, crit, stealth crit, disintegration and allVulnerMult
            // (`Unit.as:3527-3700`). The port's equivalent is `outcome.HpDamage` (the same post-armour
            // figure `EmitBloodSpray` reads), not the raw pre-mitigation `ctx.BaseDamage` / blast value.
            float appliedDamage = outcome.HpDamage;

            // The electrical stun draw вЂ” AS3 `:3751`, and it is the FIRST of the three rolls this
            // method takes. Gated on the electrical pair, the target being a **robot** (not merely a
            // mech), alive, and a draw against `param1 / maxhp`. It is the producer that makes `stun`
            // reachable at all: no weapon in AllData authors `dopEffect="stun"`, so a tesla round is
            // the only path that fires the counter, the tick and the AI lock.
            //
            // `Family` and not `receiver.IsMechanical`, deliberately: `IsMechanical` answers
            // `mech || opt.robot`, while the oracle's gate is `this.opt.robot` alone вЂ” so a
            // `mech`-only thunderhead, wall or trap must NOT be knockable by an EMP. See
            // `UnitStatusMath.CanReceiveElectricalStun`.
            bool robotStunRolled = false;
            if (UnitStatusMath.IsElectrical(ctx.DamageType)
                && (target.Family & UnitFamily.Robot) != 0
                && target.IsAlive
                && MaxHealthOf(target) > 0f)
            {
                robotStunRolled = rng.NextFloat() < appliedDamage / MaxHealthOf(target);
            }

            // The contusion draw вЂ” AS3 `:3763`. Gated on an explosive hit, the target being alive and
            // susceptible, and a draw against `param1 / maxhp`. A blast does reach this: `Bullet.explRun`
            // calls `unit.damage()` directly and so does take it, which is why the gate is on the
            // damage type rather than on the call path. `appliedDamage` is already the resolved blast
            // damage for an explosion, since `ResolveDamage` ran on the falloff-scaled `incoming`.
            bool contusionRolled = false;
            if (ctx.DamageType == DamageType.Explosive
                && !ContusionImmune(target)
                && target.IsAlive
                && MaxHealthOf(target) > 0f)
            {
                float chance = appliedDamage / MaxHealthOf(target);
                contusionRolled = rng.NextFloat() < chance;
            }

            // The dopEffect draw вЂ” AS3 `:3771`. `dopCh >= 1` is CERTAIN and spends no draw.
            bool dopChancePassed = ctx.DopChance >= 1f
                ? false   // ignored by the producer, which short-circuits the certain case
                : rng.NextFloat() < ctx.DopChance;

            // The stun draw вЂ” AS3 `:3812`. It is a SECOND draw inside the same block, taken only when
            // the block was entered and the class guard passed: `!mech && opt && !opt.robot` comes
            // before `Math.random() < param1 / maxhp`. The `sost == 1` term comes AFTER the draw in
            // the oracle's `&&` chain, so it is reported separately and must not gate this call вЂ” a
            // corpse consumes the random number and then fails the branch.
            //
            // `maxhp` is not guarded against zero: AS3 divides by it unconditionally and a 0 ceiling
            // gives `Infinity`, i.e. "the roll passes". A guard here would change the DRAW COUNT for a
            // unit with no health pool, which is a stream desync rather than a safety check.
            bool stunRolled = false;
            bool dopBlockEntered = !string.IsNullOrEmpty(ctx.DopEffect)
                                   && ctx.DopChance > 0f
                                   && (ctx.DopChance >= 1f || dopChancePassed);
            if (dopBlockEntered && ctx.DopEffect == "stun" && !receiver.IsMechanical)
            {
                stunRolled = rng.NextFloat() < appliedDamage / MaxHealthOf(target);
            }

            OnHitEffectProducers.Apply(
                receiver,
                weaponDopEffect: ctx.DopEffect,
                weaponDopDamage: ctx.DopDamage,
                weaponDopChance: ctx.DopChance,
                dopChancePassed: dopChancePassed,
                ammoFireDamage: ctx.Ammo?.fireDamage ?? 0f,
                damageType: ctx.DamageType,
                isExplosiveHit: ctx.DamageType == DamageType.Explosive,
                wouldDie: contusionRolled,
                targetIsImmuneToContusion: ContusionImmune(target),
                stunRollPassed: stunRolled,
                targetIsAlive: target.IsAlive,
                robotStunRolled: robotStunRolled);
        }

        /// <summary>
        /// AS3's <c>!this.opt.robot &amp;&amp; !this.mech &amp;&amp; !this.doop</c> вЂ” a robot, mech or
        /// non-living target cannot be concussed (<c>Unit.as:3763-3766</c>).
        ///
        /// <para><b>Two data channels, and both are now live.</b> <see cref="IDamageable.IsNonLiving"/>
        /// is the <c>doop</c> flag; <see cref="IEffectReceiver.IsMechanical"/> answers
        /// <c>mech || opt.robot</c>. A target that implements neither is a plain object with no
        /// effects, which cannot carry <c>contusion</c> anyway вЂ” the producer short-circuits on the
        /// missing receiver вЂ” so <c>false</c> is the honest answer rather than a permissive one.</para>
        ///
        /// <para><b>Public because the rule is worth testing without a live <c>DamageSystem</c>.</b>
        /// It is pure (two interface reads), and the arm it gates is one of the three probabilistic
        /// producers whose draws belong to the combat stream.</para>
        /// </summary>
        public static bool ContusionImmune(IDamageable target)
            => target.IsNonLiving || (target is IEffectReceiver receiver && receiver.IsMechanical);

        private static float MaxHealthOf(IDamageable target) => target.MaxHealth;

        /// <summary>
        /// Blast damage for one target вЂ” the oracle's <b>plateau</b> falloff, scaled by the caller's
        /// per-target faction multiplier.
        ///
        /// <para><b>Full strength through the inner half, then a linear ramp to zero at the rim.</b>
        /// That shape is the oracle's, not a refinement. AS3 <c>Bullet.explGas():768-773</c>:</para>
        /// <code>
        /// if(_loc4_ &lt; this.explRadius)
        /// {
        ///    if(_loc4_ &gt; this.explRadius * 0.5)
        ///       _loc5_ *= 2 - _loc4_ * 2 / this.explRadius;
        ///    вЂ¦
        /// }
        /// </code>
        /// <para>and the identical pair sits inside <c>explBullet():844-861</c>, which is how the
        /// <c>explTip 1</c> shape scales its child bullets. So the multiplier is <b>1 for
        /// <c>d в‰¤ r/2</c></b>, then <c>2 в€’ 2d/r</c> down to 0 at <c>d = r</c>; and the
        /// <c>d &lt; r</c> gate means a target <i>at or beyond</i> the rim is not hit at all вЂ” not hit
        /// for zero.</para>
        ///
        /// <para><b>The port used <c>Clamp01(1 в€’ d/r)</c>, which halves the whole near field.</b> At
        /// <c>d = r/2</c> the oracle does full damage and that curve did half. The two agree only at
        /// <c>d = 0</c> and <c>d = r</c> вЂ” which is precisely why every existing fixture passed while
        /// the middle of every blast was wrong, and why the fix needed a test at <c>d = r/2</c> rather
        /// than more tests at the ends.</para>
        ///
        /// <para><b><c>r</c> is per target for a blast-shaped pulse</b> вЂ” see
        /// <see cref="EffectiveBlastRadius"/>. AS3's <c>explBlast()</c> hands
        /// <c>explRadius + _loc3_.scX</c> to the child bullet it spawns (<c>:813</c>), and the child's
        /// <c>explBullet()</c> then applies the identical plateau against that sum
        /// (<c>:844-861</c>). Only <c>explGas()</c> compares against the bare radius, which is why the
        /// widening is gated on the <i>shape</i> rather than applied to every blast.</para>
        /// </summary>
        private static float ExplosionDamageFor(in DamageContext ctx, in PendingDamage hit,
                                               IDamageable target)
        {
            if (ctx.ExplosionDamage <= 0f)
                return 0f;

            float radius = EffectiveBlastRadius(hit, target);

            // AS3's `if(_loc4_ < this.explRadius)` gate. A non-positive radius therefore matches
            // nothing вЂ” the oracle's answer for a blast with no radius, rather than a full-strength
            // point hit.
            if (radius <= 0f) return 0f;

            float distance = Vector3.Distance(BlastAnchorFor(target, hit.ImpactPosition),
                                              hit.ExplosionCentre);
            if (distance >= radius) return 0f;

            float falloff = distance > radius * 0.5f
                ? 2f - distance * 2f / radius
                : 1f;

            return ctx.ExplosionDamage * falloff * hit.FactionMultiplier;
        }

        /// <summary>
        /// The radius a blast is resolved against <b>for this target</b> вЂ” AS3
        /// <c>explRadius + _loc3_.scX</c> (<c>weapon/Bullet.as:813</c>) for a blast-shaped pulse, and
        /// the bare radius for a gas one (<c>explGas():768</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Why the widening is gated on the shape.</b> AS3's two blast shapes disagree on
        /// purpose: <c>explBlast()</c> builds a child bullet per unit with the target's own width folded
        /// into the radius, while <c>explGas()</c> loops units itself and compares a single radius. The
        /// port models both as one reported hit, so the asymmetry has to travel on the hit
        /// (<see cref="PendingDamage.IsBlastShape"/>) instead of falling out of the control flow.</para>
        ///
        /// <para><b>A target with no answer gets the bare radius.</b> Mines and crates carry no sprite
        /// box; widening by zero is the same answer AS3 gives a <c>Box</c>, which has no <c>scX</c> in
        /// its blast loop.</para>
        /// </remarks>
        private static float EffectiveBlastRadius(in PendingDamage hit, IDamageable target)
            => hit.IsBlastShape
                ? ExplosionBlastRules.PerTargetRadius(hit.ExplosionRadius, TargetWidthUnits(target))
                : hit.ExplosionRadius;

        /// <summary>
        /// The target's collision-box width in Unity units вЂ” AS3 <c>Unit.scX</c>, from
        /// <c>&lt;phis sX&gt;</c>.
        /// </summary>
        /// <remarks>
        /// <para><b><see cref="IBloodSpraySource"/> is the right read, not the collider.</b> It already
        /// exposes the oracle's own <c>scX</c>/<c>scY</c> in AS3 pixels (see its remarks), which is
        /// exactly the quantity <c>explBlast()</c> adds to the radius. The collider fallback exists for
        /// a damageable that is not a unit вЂ” a mine or a prop вЂ” where "how wide is the thing the blast
        /// sees" is the only question that has an answer.</para>
        /// </remarks>
        private static float TargetWidthUnits(IDamageable target)
        {
            if (target is IBloodSpraySource source)
            {
                Vector2 pixels = source.SpriteSizePixels;
                if (pixels.x > 0f) return pixels.x * TileQueryConstants.PixelToUnit;
            }

            if (target is Component component &&
                component.TryGetComponent(out Collider2D collider) && collider != null)
            {
                return collider.bounds.size.x;
            }

            return 0f;
        }

        /// <summary>
        /// The point a blast measures from and throws toward вЂ” AS3
        /// <c>(_loc3_.X, _loc3_.Y - _loc3_.scY / 2)</c>, the target's <i>mid-height</i>
        /// (<c>weapon/Bullet.as:760-762</c>, <c>:811-812</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Not the target's origin.</b> A unit's <c>transform.position</c> is its feet
        /// (<c>IBloodSpraySource.WorldPosition</c>'s remarks establish that <c>Y</c> is the bottom of
        /// AS3's box), so measuring from it makes a blast at floor level look horizontal and a blast
        /// above the target look further away than the oracle says. Half the sprite height is the
        /// oracle's own correction.</para>
        ///
        /// <para><paramref name="fallback"/> вЂ” the reported impact position вЂ” is used for a target with
        /// no sprite box (mines, crates, test doubles), where the origin <i>is</i> the whole body.</para>
        /// </remarks>
        private static Vector3 BlastAnchorFor(IDamageable target, Vector3 fallback)
        {
            if (target is IBloodSpraySource source)
            {
                Vector2 pixels = source.SpriteSizePixels;
                if (pixels.y > 0f)
                {
                    return source.WorldPosition + new Vector3(
                        0f, pixels.y * TileQueryConstants.PixelToUnit * 0.5f, 0f);
                }
            }

            return fallback;
        }

        /// <summary>
        /// The target's vulnerability table, or the identity when the term is switched off.
        /// </summary>
        /// <remarks>
        /// <para><b>The two fallbacks differ on purpose, and choosing the wrong one is silent.</b> With
        /// the term <i>off</i> the answer is <see cref="VulnerabilityData.Unmodified"/> вЂ” all ones, which
        /// is what "this term does not exist" means, and it keeps the numbers byte-identical to the
        /// pre-A7 path. With the term <i>on</i> but no table on the target, the answer is
        /// <see cref="VulnerabilityData.Neutral"/> вЂ” AS3's baseline, which carries <c>emp = 0</c>.
        /// Substituting the identity for the neutral case would hand out EMP damage the oracle denies;
        /// substituting the neutral for the off case would make every unit EMP-immune the moment the
        /// flag was switched <i>off</i>, which is backwards.</para>
        /// </remarks>
        private VulnerabilityData VulnerabilitiesFor(IDamageable target)
        {
            if (_debugSettings == null || !_debugSettings.ApplyVulnerabilities)
                return VulnerabilityData.Unmodified;

            return target.Vulnerabilities;
        }

        /// <summary>
        /// Whether a target reference is unusable. <c>target == null</c> alone is not enough:
        /// <see cref="IDamageable"/> is an interface, so the compiler picks reference comparison, which
        /// does <b>not</b> see Unity's destroyed-object null. A destroyed MonoBehaviour would sail past
        /// a plain null check and then throw on first access.
        /// </summary>
        private static bool IsGone(IDamageable target)
        {
            if (target == null)
                return true;

            return target is Object unityObject && unityObject == null;
        }

        /// <summary>
        /// The persistent <c>Combat</c> child stream, for immediate mode. Created once and reused so
        /// successive hits draw from one sequence rather than restarting a generator each time.
        /// </summary>
        private IRngService ImmediateRng()
        {
            if (_rngService == null)
                return null;

            return _immediateRng ??= _rngService.GetStream(RngStream.Combat);
        }

        /// <summary>
        /// The combat stream for one tick: salted with the tick index, created on first use and reused
        /// by every later roll in the same tick вЂ” the report-time avoidance rolls and the drain-time
        /// damage rolls alike.
        /// </summary>
        /// <remarks>
        /// <para><b>Why it is memoized rather than fetched per call.</b>
        /// <c>PcgRngService.GetStream(stream, salt)</c> constructs a fresh generator on every call, so
        /// two calls with the same salt return two generators that emit <i>the same sequence</i>. That
        /// is harmless when there is one call per tick, which is what the drain used to do; it stops
        /// being harmless now that a report and the drain that follows it must continue one sequence вЂ”
        /// without the memo, the armour and crit rolls would be handed the very numbers the avoidance
        /// rolls had just used.</para>
        ///
        /// <para><b>Why the salt is the tick index and not a monotonic counter.</b> A tick's rolls have
        /// to be a pure function of the tick and its inputs. A counter would make them depend on how
        /// many rolls came before, which is exactly what a peer replaying from a snapshot cannot
        /// reproduce.</para>
        ///
        /// <para><b>The index comes from the loop.</b> <c>SimLoop.StepOnce</c> increments its index
        /// before it dispatches, so a report arriving from inside a tick вЂ” which is where every
        /// projectile reports from, at <c>SimTickOrder.Projectiles</c> вЂ” already sees that tick's index.
        /// A report that arrives from outside the loop entirely (a legacy physics callback) is
        /// attributed to the tick that last ran, which is deterministic but frame-paced; the probe path
        /// that replaced those callbacks reports from inside the tick and does not have that
        /// property.</para>
        /// </remarks>
        private IRngService TickRng(int tickIndex)
        {
            if (_rngService == null)
                return null;

            if (_tickRng == null || _tickRngIndex != tickIndex)
            {
                _tickRng = _rngService.GetStream(RngStream.Combat, tickIndex);
                _tickRngIndex = tickIndex;
            }

            return _tickRng;
        }
    }
}
