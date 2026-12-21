using PFE.Entities.Units;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Physics;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The surface the two <see cref="ArmedShooterBrain"/> collaborators — the weapon-engagement
    /// module and the locomotion module — read and command their unit through. Thread K's seam, the
    /// same shape <see cref="IFlyerModuleHost"/> gave the flyer family and <c>ITrapModuleHost</c> the
    /// trap family, with one difference: the armed shooter does not split by <i>kind</i> (every
    /// raider, slaver, zebra, ranger, encl and merc runs the same two concerns), so the split is by
    /// <b>collaborator</b> — one weapon module and one locomotion module per brain, both composed
    /// against this single contract.
    ///
    /// <para><b>Why an interface and not the brain itself.</b> A module that takes
    /// <see cref="ArmedShooterBrain"/> drags the whole MonoBehaviour surface into every fixture (the
    /// 40-subclass problem one floor down), and the brain's protected members are exactly the ones a
    /// composition seam exists to bound. The interface is the honest contract:
    /// <c>PFE.Tests.Editor.Entities.Enemies.ArmedShooterModuleTests</c> implements it with a plain
    /// fake and ticks the modules in complete isolation.</para>
    ///
    /// <para><b>What stays on the brain, and why.</b> Lifecycle (<c>Awake</c>/<c>Initialize</c>),
    /// the class-constants tuning (<see cref="ArmedShooterBrain.ApplyDefinitionTuning"/>), the family
    /// ladder (<c>_familyState</c>/<c>_aiTCh</c>/<c>_aiSpok</c>) and its four state bodies, the
    /// freeze-gated cadence decrements, the <c>overLook</c> → sensors cone latch, the animation
    /// resolver, and the shared <c>cel</c> goal resolution — those are per-UNIT concerns both modules
    /// and the family states read. The cadence counters the brain's freeze block decrements
    /// (<c>_jumpCooldownTicks</c>, <c>_aiAttackT</c>) stay on the brain behind get/set members, the
    /// same way the flyer brain kept <c>aiTCh</c>: the decrement block is one documented oracle-order
    /// unit (<c>UnitRaider.as:686-697</c>) and splitting its lines across module method calls would
    /// obscure the ordering the comments protect.</para>
    /// </summary>
    public interface IArmedShooterModuleHost
    {
        /// <summary>The unit the modules drive. Non-null whenever a module is ticking — the brain
        /// gates dispatch on it — but host implementations still null-guard every effect.</summary>
        UnitController Controller { get; }

        /// <summary>The unit as an <see cref="ArmedShooterController"/> — where the rolled weapon,
        /// its mount and the secondary-weapon tuning live. Null when the brain is attached to
        /// something that is not an ArmedShooter (the oracle's <c>!currentWeapon</c> case).</summary>
        ArmedShooterController Shooter { get; }

        /// <summary>The shared situational data — the ONLY writer is <see cref="EnemySensors"/>, and
        /// the modules read the same fields the fused methods used to.</summary>
        EnemyBlackboard Blackboard { get; }

        /// <summary>The movement motor — <c>IMovementMotor</c>, null for a motor-less brain. The
        /// modules read <c>State</c> (velocity, walls, ceiling) and push forces through it, exactly
        /// as the fused methods did.</summary>
        IMovementMotor Motor { get; }

        /// <summary>The tile-query seam — read by the drop-through and wall/ledge reactions.</summary>
        ITileQueryService TileQuery { get; }

        /// <summary><see cref="PFE.Systems.Campaign.EnemyActivity.IsFrozen"/> — the secondary
        /// countdown's gate, repeated on the <c>TickWeapons</c> seam because that seam runs outside
        /// <c>SimTick</c>'s own freeze block.</summary>
        bool IsFrozen { get; }

        // ── The shared family ladder (brain owns; modules read/write the same fields the fused
        //    methods did) ────────────────────────────────────────────────────────────────────────

        /// <summary>AS3 <c>aiState</c> — the family ladder state. Read by the weapon module (the
        /// state-8 charge arm, the secondary's combat-state gate) and the locomotion module (the
        /// jump/drop-through state gates). Written only by the brain's state bodies.</summary>
        int FamilyState { get; }

        /// <summary>AS3 <c>aiTCh</c> — the family cadence. The brain decrements it in the freeze
        /// block and re-arms it in the re-roll; the weapon module cuts it short on a landed charge
        /// hit (<c>:1486-1493</c>) and the locomotion module reads its parity for the jump gate
        /// (<c>:1179</c>).</summary>
        int StateTimer { get; set; }

        /// <summary>AS3 <c>aiNapr</c> — the latched movement direction. The brain's chase re-asserts
        /// it from <c>celDX</c> every fifteen ticks; the locomotion module's wall reaction writes it
        /// when the unit commits to going around.</summary>
        int MoveDirection { get; set; }

        /// <summary>AS3 <c>aiJump</c> — the jump cooldown. Decremented by the brain in the freeze
        /// block; armed by the locomotion module's <c>jump()</c> (the oracle arms it inside
        /// <c>jump()</c> itself, so every jump site costs it).</summary>
        int JumpCooldownTicks { get; set; }

        /// <summary>AS3 <c>aiAttackT</c> — the burst duty-cycle counter. Decremented by the brain in
        /// the freeze block; re-armed and read by the weapon module's ranged arm.</summary>
        int BurstTimer { get; set; }

        /// <summary>AS3 <c>aiAttackOch</c> — the authored burst cadence, derived once by the brain's
        /// tuning (row value, then the magazine rule). Read-only here: the weapon module paces by it
        /// but never re-derives it.</summary>
        int BurstCadence { get; }

        /// <summary>AS3 <c>attackerType</c> — how this unit attacks. Derived by the brain's tuning
        /// from the rolled weapon; the weapon module's thrown arm demotes a dry thrower to 0
        /// (<c>:1542-1552</c>), which is why the setter is on the contract.</summary>
        int AttackerType { get; set; }

        // ── Tuning (brain owns via ApplyDefinitionTuning; the modules only read) ─────────────────

        /// <summary>AS3 <c>aiDist</c> — the ranged engagement radius.</summary>
        float AiDist { get; }

        /// <summary>AS3 <c>stalkDist</c> — the flyer's hover radius.</summary>
        float StalkDistance { get; }

        /// <summary>AS3 <c>flyer</c> — the class-level flight capability (merc/encl), as opposed to
        /// the locomotion module's runtime <c>isFly</c>.</summary>
        bool IsFlyer { get; }

        /// <summary>
        /// AS3 <c>UnitRaider.sniper</c> (<c>UnitRaider.as:31</c>, set from the row's
        /// <c>&lt;un sniper&gt;</c> at <c>:335-337</c>) — the gate on the burst cadence's
        /// <c>(!this.sniper || celUnit)</c> test (<c>:1525</c>). A sniper does not fire the burst while
        /// hunting a last-known position.
        /// </summary>
        bool IsSniper { get; }

        // ── Unit effects (the brain's protected helpers, bounded) ────────────────────────────────

        /// <summary>The brain's <c>MoveHorizontal</c> — a desired speed, px/frame.</summary>
        void MoveHorizontal(float speedPixelsPerFrame);

        /// <summary>The brain's <c>ApplyFacing</c> — writes both the controller and the blackboard.</summary>
        void ApplyFacing(int direction);

        /// <summary>The brain's <c>SetVerticalSpeed</c> — a desired vertical velocity, px/frame.</summary>
        void SetVerticalSpeed(float speedPixelsPerFrame);

        /// <summary>The brain's <c>SetDropThroughPlatforms</c> — a level, so the caller must assert
        /// it every tick rather than leave a stale answer latched.</summary>
        void SetDropThroughPlatforms(bool shouldDrop);

        /// <summary>The brain's <c>HasJumpHeadroom</c> — <c>checkJump()</c>'s four probes.</summary>
        bool HasJumpHeadroom();

        /// <summary>The brain's <c>JumpVertical</c> — the impulse half of <c>jump()</c>.</summary>
        void JumpVertical(float upwardForcePixelsPerFrame);

        /// <summary>The brain's <c>GetEyePositionPixels</c> — the eye is the body's centre, which is
        /// what the <c>celDY</c> comparisons are measured from.</summary>
        Vector2 GetEyePositionPixels();

        /// <summary>
        /// The brain's <c>TryResolveCelPixels</c> — the flight/aim goal in world pixels, AS3
        /// <c>celX</c>/<c>celY</c>. Shared because both modules steer by it: the locomotion module
        /// thrusts toward it and the weapon module points the barrel at it.
        /// </summary>
        /// <param name="goalPx">The goal, in world pixels.</param>
        /// <param name="isLiveTarget"><c>true</c> when the goal is the currently committed target —
        /// the oracle's <c>celUnit != null</c>, the gate on the hover branch.</param>
        bool TryResolveCelPixels(out Vector2 goalPx, out bool isLiveTarget);
    }
}
