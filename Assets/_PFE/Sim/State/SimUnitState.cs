using System;

namespace PFE.Sim.State
{
    /// <summary>
    /// The serializable truth of one unit for one tick вЂ” the per-entity value a host snapshot
    /// replicates inside a <c>SimRoomDelta</c>.
    ///
    /// <para><b>F-01/F-02, Phase 1.3 of the multiplayer readiness plan.</b> В§9 of the readiness doc
    /// sketches the shape; this is the concrete record. It is pure C#: no <c>UnityEngine.Object</c>,
    /// no <c>Transform</c>, no <c>Vector2</c> вЂ” positions are two floats in room-local pixels (the
    /// space <c>UnitInstance.position</c> already lives in, and the same space
    /// <c>RoomInstance.droppedItems</c> uses, so a unit and the loot it drops agree). The wire carries
    /// the entity as <see cref="EntityHash"/> (<c>EntityId.Hash</c>, FNV-1a 64); the debug string
    /// stays in a side table (В§9).</para>
    ///
    /// <para><b>Where the field list comes from.</b> Two sources, per В§8 row 1.3's
    /// "<c>UnitInstance</c> + live-only unit fields". The persistent half is the subset of
    /// <c>UnitInstance</c> that is <i>mutable truth</i> rather than authored placement: identity,
    /// <c>unitType</c> (as an interned id), position, facing, health and its latch, dead, faction,
    /// digger/ambush. The live-only half is the corpse/dissolve lifecycle <c>UnitController</c> owns
    /// and the room record does not (down/dissolving/dissolve-progress), plus the
    /// generation/lifecycle metadata F-06 requires on every replicated entity and the controller-slot
    /// ownership F-07 requires to say "this body is driven by player N, or by host AI".</para>
    ///
    /// <para><b>Phase 1.5 (F-02) added the motor-less unit's live motion/gait half</b> вЂ”
    /// <c>Vx/Vy</c>, <c>IsGrounded</c>, <c>DropThroughPlatforms</c>, <c>OverhangLeft/Right</c>,
    /// <c>SupportCarryX/Y</c> вЂ” because <c>UnitController</c> owns a second physics path for units
    /// with no <c>TilePhysicsController</c>. Those fields are now *live* truth: the controller's
    /// forwarding properties read and write this record. A unit with a motor keeps its motion in
    /// <see cref="SimMotorState"/> and leaves these at their defaults; the two are not summed.</para>
    ///
    /// <para><b>Phase 3 (thread J) moved the record's storage into the UnitWorld slot store.</b>
    /// The record is the fourth domain block there, sharing the controller's slot with the
    /// stealth and corpse blocks; <c>UnitController</c> forwards through a handle and keeps a
    /// local copy when no world is pushed. The snapshot projector reads the dense slot array
    /// directly, so the wire payload is projected without a per-tick view walk.</para>
    ///
    /// <para><b>What is deliberately NOT here.</b> The motor is a separate record
    /// (<see cref="SimMotorState"/>), keyed by the same <see cref="EntityHash"/> вЂ” a unit's gait and
    /// contact flags are predicted/corrected on a different cadence than its health, and merging them
    /// would force one reconciliation rule onto two different kinds of truth (В§10). Per-tick
    /// <i>intent</i> and AI target selection are inputs, not state. The authored placement вЂ”
    /// <c>attributes</c>, <c>items</c>, <c>scripts</c>, <c>uid</c>/<c>code</c>, <c>controllerId</c> вЂ”
    /// is content, static for the room's lifetime, already carried by the save baseline
    /// (<c>RoomStateSnapshot</c>) and never replicated per tick (В§10 вЂ” "content-version constant").
    /// Noise/stealth/suspicion, speech cooldowns and contact-invulnerability are combat-resolution
    /// inputs owned by systems that are not yet part of the replicated motor/unit core; they join this
    /// record when their owning system is extracted (Phase 2+), not before.</para>
    ///
    /// <para><b>Authority.</b> The whole record is host-authoritative: the host simulates every unit
    /// (player-driven or AI) and clients receive the result. The one exception is the owning player's
    /// <i>motor</i>, which is <see cref="SimMotorState"/> and client-predicted вЂ” that distinction is
    /// why the two records are separate. Reconciliation (В§10): <c>Health</c>/<c>MaxHealth</c>/
    /// <c>StatusFlags</c> snap from host with monotonic guards on death; <c>PoseId</c>/<c>PoseFrame</c>/
    /// <c>PoseSequence</c> hold phase and resync on drift; identity metadata is reject-if-stale.</para>
    /// </summary>
    [Serializable]
    public struct SimUnitState : IEquatable<SimUnitState>
    {
        /// <summary>
        /// <see cref="ControllerSlot"/> value meaning "no player drives this body; the host's AI does".
        /// A named constant because the alternative вЂ” a bare в€’1 scattered across the unit, ownership
        /// and projection layers вЂ” is how a default-constructed record ends up claiming to be player 0.
        /// </summary>
        public const int HostAiControllerSlot = -1;

        // в”Ђв”Ђ Identity / lifetime (F-05, F-06, F-07) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
        /// <summary>The entity this unit is, as <c>EntityId.Hash</c> (FNV-1a 64). Stable across a
        /// room transition because the room record (<c>UnitInstance.entityId</c>) owns it.</summary>
        [SimReconcile(SimReconcileRule.Key)]
        public ulong EntityHash;
        /// <summary>Bumped when the entity is destroyed and its id could be reused; a delayed packet
        /// from a previous lifetime is rejected when this differs (Remains <c>ActorState.generation</c>).</summary>
        [SimReconcile(SimReconcileRule.ReliableLifecycleEvent)]
        public int Generation;
        /// <summary>Bumped on every spawn/despawn of the same id; with <see cref="Generation"/> this is
        /// the stale-lifetime guard of <c>ActorVersion.CanPublishOwnerState</c>.</summary>
        [SimReconcile(SimReconcileRule.ReliableLifecycleEvent)]
        public int LifecycleSequence;
        /// <summary>Which player slot drives this body, в€’1 for host AI. This is the ownership model
        /// F-07 reduces to under host-authoritative sim: it says whose <c>PlayerCommand</c> steers the
        /// motor, and which client may predict it. Nothing else is owned.</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public int ControllerSlot;

        // в”Ђв”Ђ Content identity (interned, content-versioned) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
        /// <summary>The unit definition (<c>UnitInstance.unitType</c>) as an interned id into a
        /// content-versioned table вЂ” never a <c>string</c> on the wire (В§9, F-05 caveat).</summary>
        [SimReconcile(SimReconcileRule.ContentConstant)]
        public ushort DefinitionId;

        // в”Ђв”Ђ Position / facing (room-local pixels) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
        /// <summary>Feet position, room-local pixels (<c>UnitInstance.position.x</c>).</summary>
        [SimReconcile(SimReconcileRule.Interpolate)]
        public float Px;
        /// <summary>Feet position, room-local pixels (<c>UnitInstance.position.y</c>).</summary>
        [SimReconcile(SimReconcileRule.Interpolate)]
        public float Py;
        /// <summary>Resolved facing: +1 right, в€’1 left (<c>UnitInstance.facingDirection</c>).</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public int FacingDirection;

        // в”Ђв”Ђ Motor-less unit live motion / gait (Phase 1.5, F-02) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
        // The projection of UnitController's own physics path (a unit with no TilePhysicsController).
        // A *motored* unit keeps its velocity/contact truth in SimMotorState instead; these fields
        // stay at their defaults there. Kept as float/bool pairs rather than Vector2 so the record
        // stays pure C# (В§8 row 1.3, and SimStateRecordPurityLintTests).
        /// <summary>Motor-less unit velocity, room-local px per AS3 frame (<c>_velocity.x</c>).</summary>
        [SimReconcile(SimReconcileRule.Interpolate)]
        public float Vx;
        /// <summary>Motor-less unit velocity, room-local px per AS3 frame (<c>_velocity.y</c>).</summary>
        [SimReconcile(SimReconcileRule.Interpolate)]
        public float Vy;
        /// <summary>Motor-less groundedness (<c>_isGrounded</c>). Snap from host, В§10 flags rule.</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public bool IsGrounded;
        /// <summary>AS3 <c>throu</c>: sustained "ignore one-way surfaces" level (<c>_dropThroughPlatforms</c>).</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public bool DropThroughPlatforms;
        /// <summary>AS3 <c>shX1</c>: body fraction past the support's left edge (<c>_overhangLeft</c>).</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public float OverhangLeft;
        /// <summary>AS3 <c>shX2</c>: body fraction past the support's right edge (<c>_overhangRight</c>).</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public float OverhangRight;
        /// <summary>AS3 <c>osndx</c>: support-prop carry this tick (<c>_groundPropCarryPixels.x</c>).</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public float SupportCarryX;
        /// <summary>AS3 <c>osndy</c>: support-prop carry this tick (<c>_groundPropCarryPixels.y</c>).</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public float SupportCarryY;

        // в”Ђв”Ђ Health / life в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
        [SimReconcile(SimReconcileRule.SnapMonotonic)]
        public float Health;
        [SimReconcile(SimReconcileRule.Snap)]
        public float MaxHealth;
        /// <summary>The latch that says <see cref="Health"/>/<see cref="MaxHealth"/> describe a live
        /// unit rather than the field defaults (<c>UnitInstance.hasRuntimeHealth</c>). Without it a
        /// 100-HP default is indistinguishable from a real unit at full health.</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public bool HasRuntimeHealth;

        // в”Ђв”Ђ Status flags (dead / down / dissolve / ambush) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
        /// <summary>Dead (<c>UnitInstance.isDead</c>). Death is a reliable event, not a delta вЂ” but the
        /// flag rides the snapshot so a late joiner reconstructs the corpse.</summary>
        [SimReconcile(SimReconcileRule.SnapMonotonic)]
        public bool IsDead;
        /// <summary>Downed but not dead (AS3 <c>sost == 3</c> stagger). Host-owned status.</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public bool IsDown;
        /// <summary>Corpse is dissolving (AS3 desintegrate). Host-owned; the view reads it to run the
        /// dissolve shader.</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public bool IsDissolving;
        /// <summary>Dissolve progress 0..1, for a late joiner to resume a half-dissolved corpse.</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public float DissolveProgress;
        /// <summary>
        /// The disintegration preset the host's dissolve is drawing with (<c>DesintegrTip</c> as a
        /// byte; 0 = none). Carried so a mirrored client shows the same colour ramp, erosion and
        /// glow as the host instead of guessing from the body's own blood type.
        /// </summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public byte DissolveTip;
        /// <summary>Faction, в€’1 when the placement authored none and the unit falls back to its
        /// definition (<c>UnitInstance.fraction</c> is <c>FactionType?</c>). Stored as a plain int so
        /// the record stays blittable; cast to <c>FactionType</c> at the boundary.</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public int Faction;
        /// <summary>AS3 <c>UnitZombie.digger</c>: 0 never buries, 1 buried ambusher, 2 sharp ear,
        /// 3 inert. Non-zero only for the zombie family (<c>UnitInstance.digger</c>).</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public int Digger;
        /// <summary>Resolved buried-ambush spawn (<c>UnitInstance.ambushArmed</c>). One-way: a risen
        /// ambusher never re-buries.</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public bool AmbushArmed;

        /// <summary>
        /// The unit's sprite is deliberately hidden by its own script вЂ” a buried zombie
        /// (<c>ZombieBrain.UpdateAnimation</c>, AS3 <c>aiState == 5</c>) or an authored hide.
        ///
        /// <para><b>Why this had to reach the wire.</b> Visibility was a purely LOCAL decision on
        /// every machine, and on a client that is a one-way trap: the client's copy runs its own
        /// brain until the first record arrives, a buried zombie hides its animator, and from then on
        /// the brain's decision half is stopped вЂ” so nothing ever un-hides it. The result is a unit
        /// that is present, shootable and invisible, which is exactly the reported "the ghoul did not
        /// draw on the client but took damage and died".</para>
        ///
        /// <para><b>Why the field is <c>IsHidden</c> and not <c>IsVisible</c>.</b> A zeroed record
        /// must mean VISIBLE. Every path that builds a record without stamping this one would
        /// otherwise hide a unit, and an invisible enemy is a far worse failure than a visible one вЂ”
        /// so the encoding fails open.</para>
        /// </summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public bool IsHidden;

        /// <summary>
        /// The drawn opacity of this unit's body, 0..255 вЂ” AS3 <c>UnitZebra</c>'s <c>vis.alpha</c>
        /// (<c>UnitZebra.as:76-87</c>), which is the zebra's invisibility cloak.
        ///
        /// <para><b>Why it had to reach the wire.</b> A cloaked zebra's brain is stopped on a client
        /// (<c>EnemyBrain.SetReplicatedMirror</c>), so nothing on that machine ever advances the fade.
        /// Left local, every client drew every zebra solid while the host drew them fading вЂ” the
        /// single most visible divergence the multiplayer port could have, because it is exactly the
        /// mechanic the enemy exists for.</para>
        ///
        /// <para><b>Why it is a byte of its own rather than a second flag bit.</b> The v10 flags byte
        /// is full вЂ” bit 7 is <see cref="IsHidden"/> and every other bit was already assigned. A fade
        /// also needs more than one bit: the oracle's whole point is that a moving zebra is <i>slightly</i>
        /// visible and a stationary one is not.</para>
        ///
        /// <para><b>The encoding fails open.</b> The stored value is <c>1 + round(alpha * 254)</c>, so
        /// <b>0 means "not stamped" and decodes as fully opaque</b>. A zeroed record must never hide a
        /// unit: an invisible enemy is a far worse failure than a visible one, and this record is built
        /// in a dozen places. <see cref="DecodeCloakAlpha"/> is the only reader, and it answers 1 for 0.
        /// </para>
        /// </summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public byte CloakAlpha;

        /// <summary>
        /// How much of a permadeath revive's <b>Debt</b> is still to be paid off, on a 0..255 scale вЂ”
        /// 0 means no debt at all, 255 means none of it is paid.
        ///
        /// <para><b>Why this had to reach the wire.</b> The Debt is host truth and it is the gate on the
        /// revive verb: while a player carries one, the host refuses to let a teammate pick them up, so
        /// a second downing is permanent. A client that could not see the debt would draw a live
        /// "hold E" prompt over a body the host will not accept вЂ” the worst kind of disagreement,
        /// because the player blames the input rather than the rule.</para>
        ///
        /// <para><b>Why a byte of its own rather than a flag bit.</b> The v10 flag byte is full (see
        /// <see cref="FlagIsHidden"/>), and a debt is a <i>bar</i>, not a state: 1/255 is fine
        /// resolution for a debuff indicator and it keeps the record blittable.</para>
        ///
        /// <para><b>The encoding fails open.</b> A zeroed record must mean "no debt", because the
        /// consequence of the opposite is a freshly spawned peer who can never be revived.</para>
        /// </summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public byte DebtProgress;

        // в”Ђв”Ђ Robot faction replication block (protocol v21) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
        //
        // Robot/turret/transmitter/boss state is host truth: a client's copy has its brain stopped
        // by the replicated mirror, so anything the player can see or predict (shutter/lamp,
        // hacked/disabled, detached mounts, barrel sweep, phase-two gatling, shield pool, teleport
        // VFX) must ride the unit record. The block is value-only and appended after DebtProgress so
        // the v10 record prefix stays unchanged; the version bump refuses an older peer before any
        // byte is interpreted.

        /// <summary>Bit flags for the robot/trap/boss state. <see cref="RobotFlagStamped"/> is set by
        /// the host on every stamped record so a client can tell a host-authored faction from a
        /// zeroed fixture.</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public byte RobotFlags;

        /// <summary>Compact aux bits: turret shutter hidden (bits 0-1), mega turret (bit 2), Msp
        /// fixed (bit 3), Msp awake (bit 4), transmitter pinned (bit 5).</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public byte RobotAux;

        /// <summary>Per-kind small state byte: turret AI ladder (0..4), Msp state (low 3 bits) and
        /// mount side (bits 4-6), roller sheet frame, drone aiState, or boss phase index.</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public byte RobotState;

        /// <summary>Generic visual rotation in 1/64-degree fixed point: turret barrel rotation
        /// (ForceRot/Rot), roller/vortex spin degrees, drone lean or Thunder turret body rotation.</summary>
        [SimReconcile(SimReconcileRule.Interpolate)]
        public short RobotAngle;

        /// <summary>The state lamp frame source (turret aiState; generic brain lamp otherwise).</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public byte RobotLamp;

        /// <summary>Toggle bits for transient effects: bit 0 teleport, bit 1 hit cue, bit 2 muzzle
        /// flash, bit 3 transmitter pulse, bit 4 boss death-throes burst. The client detects a bit
        /// change against its previous record and plays the cue once.</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public byte RobotEvents;

        /// <summary>Transmitter warm-up coefficient (<c>upKoef</c>) quantized 0..255 over 0..1; 0 is
        /// silence. Drives the client's local hum/necronoise cue from replicated truth.</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public byte RobotTransmitter;

        /// <summary>The live shield pool (<c>UnitStats.ShitHp</c>), 0 when the shield is down. Drives
        /// the replicated dome overlay and the Boss Ultra HUD/shield gate on clients.</summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public float RobotShieldHp;

        public const byte RobotFlagDisabled = 1 << 0;
        public const byte RobotFlagReprogrammed = 1 << 1;
        public const byte RobotFlagDetached = 1 << 2;
        public const byte RobotFlagBossPhaseTwo = 1 << 3;
        public const byte RobotFlagDroneAggressive = 1 << 4;
        public const byte RobotFlagSpriteBotHostile = 1 << 5;
        public const byte RobotFlagRollerAggro = 1 << 6;
        public const byte RobotFlagStamped = 1 << 7;

        public const byte RobotAuxHiddenMask = 0x03;
        public const byte RobotAuxMega = 1 << 2;
        public const byte RobotAuxMspFixed = 1 << 3;
        public const byte RobotAuxMspAwake = 1 << 4;
        public const byte RobotAuxTransmitterFixed = 1 << 5;

        public const byte RobotEventTeleport = 1 << 0;
        public const byte RobotEventHit = 1 << 1;
        public const byte RobotEventMuzzle = 1 << 2;
        public const byte RobotEventTransmitterPulse = 1 << 3;
        public const byte RobotEventBossBurst = 1 << 4;
        public const byte RobotEventTelegraph = 1 << 5;
        public const byte RobotEventVortexCut = 1 << 6;

        /// <summary>Encodes a visual angle in degrees onto the wire's 1/64-degree fixed point.</summary>
        public static short EncodeRobotAngleDegrees(float degrees)
        {
            double scaled = Math.Round(degrees * AimAngleWireScale, MidpointRounding.AwayFromZero);
            if (scaled > short.MaxValue) scaled = short.MaxValue;
            if (scaled < short.MinValue) scaled = short.MinValue;
            return (short)scaled;
        }

        /// <summary>Decodes <see cref="RobotAngle"/> back to degrees.</summary>
        public static float DecodeRobotAngleDegrees(short encoded)
        {
            return encoded / AimAngleWireScale;
        }

        /// <summary>Quantizes a 0..1 scalar onto a byte (0 = 0, 255 = 1).</summary>
        public static byte EncodeUnitByte(float value)
        {
            if (float.IsNaN(value) || value <= 0f) return 0;
            if (value >= 1f) return 255;
            return (byte)Math.Round(value * 255f, MidpointRounding.AwayFromZero);
        }

        /// <summary>Decodes <see cref="EncodeUnitByte"/> back to 0..1.</summary>
        public static float DecodeUnitByte(byte encoded)
        {
            return encoded / 255f;
        }

        // в”Ђв”Ђ Avatar view state (animation / aim / weapon; separated from motion per F-12) в”Ђв”Ђ
        /// <summary>The body animation state as a compiled-in id from the view-layer
        /// <c>RemoteAnimStateIds</c> table (the <c>CharacterAnimationDriver</c> state-name vocabulary).
        /// Replicated separately from motion so a naive transform lerp cannot desync animation from
        /// terrain. <c>RemoteAnimStateIds.Unknown</c> (255) means "the host's state has no agreed id";
        /// the receiver keeps its current state rather than guessing.</summary>
        [SimReconcile(SimReconcileRule.HoldPhase)]
        public byte PoseId;
        /// <summary>Frame within the animation state, sampled at the snapshot cadence.</summary>
        [SimReconcile(SimReconcileRule.HoldPhase)]
        public ushort PoseFrame;
        /// <summary>Wrap-safe pose sequence, so a stale pose packet is rejected (Remains
        /// <c>poseSequence</c>).</summary>
        [SimReconcile(SimReconcileRule.RejectIfStale)]
        public uint PoseSequence;

        /// <summary>
        /// The equipped weapon's content id as <c>SimSnapshotProjectionRules.LootItemKey(id, true)</c>
        /// (FNV-1a 64 of <c>"weapon:" + weaponId</c>) вЂ” the same hash
        /// <see cref="SimDroppedItem"/> uses, so a held weapon and its dropped twin speak one id
        /// language. Zero means "nothing equipped" (unarmed). The owning machine is the only
        /// authority on what is in hand: it flows playerв†’host as the interned key
        /// <c>PlayerCommand.WeaponKey</c> (converted back to this hash at the host boundary, v10)
        /// and hostв†’client on this field.
        /// </summary>
        [SimReconcile(SimReconcileRule.Snap)]
        public ulong WeaponIdHash;

        /// <summary>
        /// Aim facing in degrees, the <c>PlayerCommand.AimAngle</c> convention: world-space
        /// <c>atan2(dir.y, dir.x)</c>, в€’90 = straight up, 0 = +X, +90 = straight down. The view
        /// consumes it directly (weapon barrel rotation, the standing-aim frame sub-range), so it
        /// interpolates like a position rather than snapping like a flag.
        /// </summary>
        [SimReconcile(SimReconcileRule.Interpolate)]
        public float AimAngle;

        /// <summary>
        /// The state a freshly acquired slot starts at вЂ” what <c>UnitController</c>'s field
        /// initializer used to produce before the record's storage moved into
        /// <c>PFE.Sim.Units.UnitWorld</c> (thread J, Phase 3). The non-zero defaults are exactly the
        /// old initializers: facing right, both overhangs at "no support" (the literal
        /// <c>1f</c> of <c>UnitOverhangMath.NoSupportOverhang</c>, inlined because PFE.Sim cannot
        /// reference PFE.Entities), and <see cref="HostAiControllerSlot"/> вЂ” a zeroed record would
        /// otherwise claim player 0 drives every AI unit.
        /// </summary>
        public static SimUnitState Default =>
            new SimUnitState
            {
                FacingDirection = 1,
                OverhangLeft = 1f,
                OverhangRight = 1f,
                ControllerSlot = HostAiControllerSlot,
            };

        // в”Ђв”Ђ Wire serialization (Phase 1.4; v10 codec: packed flags + quantized scalars) в”Ђв”Ђ
        //
        // The public fields are unchanged since Phase 1.4 вЂ” only the ENCODING changed (protocol v10).
        // Layout, little-endian:
        //   EntityHash u64, Generation i32, LifecycleSequence i32,
        //   ControllerSlotBias u16 (ControllerSlot + 1; 0 = HostAiControllerSlot; the admitted slot
        //     range is [-1, 255] per SimCommandAdmissionRules.TrySlotForPeer, which a biased byte
        //     cannot hold, hence u16), DefinitionId u16, Flags u8,
        //   Px f32, Py f32, FacingDirection i8,
        //   Vx f32, Vy f32,
        //   OverhangLeft f32, OverhangRight f32,      // NOT quantized вЂ” values are negative when the
        //                                             // side is fully supported and unbounded above 1
        //   SupportCarryX f32, SupportCarryY f32,
        //   Health f32, MaxHealth f32,
        //   DissolveProgress u8 (0..1 contract * 255, rounded; max wire error 1/510),
        //   Faction i8 (FactionType + the -1 "authored none" default; both fit sbyte),
        //   Digger u8 (the AS3 dig attribute, contract 0..3),
        //   PoseId u8, PoseFrame u16, PoseSequence u32,
        //   WeaponIdHash u64 (the content hash stays a hash вЂ” only the COMMAND carries the interned key),
        //   AimAngle i16 (fixed point, 1/64 degree; atan2's В±180В° maps to В±11 520, far inside short;
        //     max wire error 1/128 degree),
        //   CloakAlpha u8 (v16; 1 + alpha*254, so 0 = "not stamped" = opaque; see the field)
        //   DebtProgress u8 (v18; 0 = no debt, 1..255 = un-paid fraction; see the field)
        //   DissolveTip u8 (v21; DesintegrTip preset, 0 = None; see the field)
        //   RobotFlags u8, RobotAux u8, RobotState u8, RobotAngle i16 (1/64 degree),
        //   RobotLamp u8, RobotEvents u8, RobotTransmitter u8, RobotShieldHp f32 (v22 robot block)
        //
        // Fields whose gameplay range cannot be proven from code (positions, velocities, health,
        // support carry, overhang) stay f32 вЂ” a clamp firing in gameplay would be a desync.

        /// <summary>Flags-byte bit for <see cref="IsGrounded"/> вЂ” LSB-first order, bit 0.</summary>
        private const byte FlagIsGrounded = 1 << 0;
        /// <summary>Flags-byte bit for <see cref="DropThroughPlatforms"/> вЂ” bit 1.</summary>
        private const byte FlagDropThroughPlatforms = 1 << 1;
        /// <summary>Flags-byte bit for <see cref="HasRuntimeHealth"/> вЂ” bit 2.</summary>
        private const byte FlagHasRuntimeHealth = 1 << 2;
        /// <summary>Flags-byte bit for <see cref="IsDead"/> вЂ” bit 3.</summary>
        private const byte FlagIsDead = 1 << 3;
        /// <summary>Flags-byte bit for <see cref="IsDown"/> вЂ” bit 4.</summary>
        private const byte FlagIsDown = 1 << 4;
        /// <summary>Flags-byte bit for <see cref="IsDissolving"/> вЂ” bit 5.</summary>
        private const byte FlagIsDissolving = 1 << 5;
        /// <summary>Flags-byte bit for <see cref="AmbushArmed"/> вЂ” bit 6.</summary>
        private const byte FlagAmbushArmed = 1 << 6;
        /// <summary>Flags-byte bit for <see cref="IsHidden"/> вЂ” bit 7, the last free bit in the v10
        /// flag byte. It was reserved-and-written-0 so a reader could tell a flag byte with future
        /// bits from a corrupt one; this is that future bit, so every bit of the byte is now
        /// defined and the "future bits" test no longer exists.</summary>
        private const byte FlagIsHidden = 1 << 7;

        /// <summary><see cref="DissolveProgress"/> wire scale: the 0..1 contract maps onto 0..255.</summary>
        private const float DissolveWireScale = 255f;
        /// <summary><see cref="AimAngle"/> wire scale: 64 fixed-point ticks per degree.</summary>
        public const float AimAngleWireScale = 64f;

        /// <summary>Appends this record to <paramref name="writer"/> in the v10 layout documented
        /// above the flag constants.</summary>
        public readonly void WriteTo(System.IO.BinaryWriter writer)
        {
            writer.Write(EntityHash);
            writer.Write(Generation);
            writer.Write(LifecycleSequence);
            writer.Write((ushort)(ControllerSlot + 1));
            writer.Write(DefinitionId);
            writer.Write(BuildFlags());
            writer.Write(Px); writer.Write(Py);
            writer.Write((sbyte)FacingDirection);
            writer.Write(Vx); writer.Write(Vy);
            writer.Write(OverhangLeft); writer.Write(OverhangRight);
            writer.Write(SupportCarryX); writer.Write(SupportCarryY);
            writer.Write(Health); writer.Write(MaxHealth);
            writer.Write(EncodeDissolveProgress(DissolveProgress));
            writer.Write((sbyte)Faction);
            writer.Write((byte)Digger);
            writer.Write(PoseId);
            writer.Write(PoseFrame);
            writer.Write(PoseSequence);
            writer.Write(WeaponIdHash);
            writer.Write(EncodeAimAngle(AimAngle));
            writer.Write(CloakAlpha);
            writer.Write(DebtProgress);
            writer.Write(DissolveTip);
            writer.Write(RobotFlags);
            writer.Write(RobotAux);
            writer.Write(RobotState);
            writer.Write(RobotAngle);
            writer.Write(RobotLamp);
            writer.Write(RobotEvents);
            writer.Write(RobotTransmitter);
            writer.Write(RobotShieldHp);
        }

        /// <summary>Reads one record from <paramref name="reader"/> in the same order
        /// <see cref="WriteTo"/> wrote it.</summary>
        public static SimUnitState ReadFrom(System.IO.BinaryReader reader)
        {
            ulong entityHash = reader.ReadUInt64();
            int generation = reader.ReadInt32();
            int lifecycleSequence = reader.ReadInt32();
            ushort slotBias = reader.ReadUInt16();
            if (slotBias > 256)
            {
                throw new System.IO.InvalidDataException(
                    $"Corrupt unit record: controller slot bias {slotBias} is out of range " +
                    "[0, 256] (slot [-1, 255]).");
            }
            ushort definitionId = reader.ReadUInt16();
            byte flags = reader.ReadByte();

            var state = new SimUnitState
            {
                EntityHash = entityHash,
                Generation = generation,
                LifecycleSequence = lifecycleSequence,
                ControllerSlot = slotBias - 1,
                DefinitionId = definitionId,
                Px = reader.ReadSingle(), Py = reader.ReadSingle(),
                FacingDirection = reader.ReadSByte(),
                Vx = reader.ReadSingle(), Vy = reader.ReadSingle(),
                OverhangLeft = reader.ReadSingle(), OverhangRight = reader.ReadSingle(),
                SupportCarryX = reader.ReadSingle(), SupportCarryY = reader.ReadSingle(),
                Health = reader.ReadSingle(), MaxHealth = reader.ReadSingle(),
                DissolveProgress = reader.ReadByte() / DissolveWireScale,
                Faction = reader.ReadSByte(),
                Digger = reader.ReadByte(),
                PoseId = reader.ReadByte(),
                PoseFrame = reader.ReadUInt16(),
                PoseSequence = reader.ReadUInt32(),
                WeaponIdHash = reader.ReadUInt64(),
                AimAngle = reader.ReadInt16() / AimAngleWireScale,
                CloakAlpha = reader.ReadByte(),
                DebtProgress = reader.ReadByte(),
                DissolveTip = reader.ReadByte(),
                RobotFlags = reader.ReadByte(),
                RobotAux = reader.ReadByte(),
                RobotState = reader.ReadByte(),
                RobotAngle = reader.ReadInt16(),
                RobotLamp = reader.ReadByte(),
                RobotEvents = reader.ReadByte(),
                RobotTransmitter = reader.ReadByte(),
                RobotShieldHp = reader.ReadSingle(),
            };

            state.IsGrounded = (flags & FlagIsGrounded) != 0;
            state.DropThroughPlatforms = (flags & FlagDropThroughPlatforms) != 0;
            state.HasRuntimeHealth = (flags & FlagHasRuntimeHealth) != 0;
            state.IsDead = (flags & FlagIsDead) != 0;
            state.IsDown = (flags & FlagIsDown) != 0;
            state.IsDissolving = (flags & FlagIsDissolving) != 0;
            state.AmbushArmed = (flags & FlagAmbushArmed) != 0;
            state.IsHidden = (flags & FlagIsHidden) != 0;
            return state;
        }

        private readonly byte BuildFlags()
        {
            byte flags = 0;
            if (IsGrounded) flags |= FlagIsGrounded;
            if (DropThroughPlatforms) flags |= FlagDropThroughPlatforms;
            if (HasRuntimeHealth) flags |= FlagHasRuntimeHealth;
            if (IsDead) flags |= FlagIsDead;
            if (IsDown) flags |= FlagIsDown;
            if (IsDissolving) flags |= FlagIsDissolving;
            if (AmbushArmed) flags |= FlagAmbushArmed;
            if (IsHidden) flags |= FlagIsHidden;
            return flags;
        }

        /// <summary>Encodes the 0..1 dissolve contract onto a byte (value*255, rounded away from
        /// zero). The contract bounds the value; the clamp is defence against a corrupt producer,
        /// not a gameplay path.</summary>
        public static byte EncodeDissolveProgress(float progress)
        {
            float clamped = progress < 0f ? 0f : (progress > 1f ? 1f : progress);
            return (byte)Math.Round(clamped * DissolveWireScale, MidpointRounding.AwayFromZero);
        }

        /// <summary>Encodes degrees as 1/64-degree fixed point (round half away from zero).
        /// atan2's В±180В° output maps to В±11 520 вЂ” comfortably inside short's В±32 767.</summary>
        public static short EncodeAimAngle(float angleDegrees)
        {
            return (short)Math.Round(angleDegrees * AimAngleWireScale, MidpointRounding.AwayFromZero);
        }

        /// <summary><see cref="CloakAlpha"/>'s wire scale вЂ” the 0..1 contract maps onto 1..255, leaving
        /// 0 free to mean "not stamped".</summary>
        public const float CloakAlphaWireScale = 254f;

        /// <summary>
        /// Encodes a 0..1 body opacity for the wire: <c>1 + round(alpha * 254)</c>, i.e. 1..255.
        /// <b>Never returns 0</b>, because 0 is the record's "this field was never written" value and
        /// must read back as opaque. Maximum wire error is 1/508.
        /// </summary>
        public static byte EncodeCloakAlpha(float alpha)
        {
            float clamped = alpha < 0f ? 0f : (alpha > 1f ? 1f : alpha);
            return (byte)(1 + Math.Round(clamped * CloakAlphaWireScale, MidpointRounding.AwayFromZero));
        }

        /// <summary>
        /// Decodes <see cref="CloakAlpha"/> back to 0..1, answering <b>1</b> for 0 вЂ” a record that was
        /// never stamped draws the unit fully opaque. See the field's remarks for why this fails open.
        /// </summary>
        public static float DecodeCloakAlpha(byte encoded)
        {
            return encoded == 0 ? 1f : (encoded - 1) / CloakAlphaWireScale;
        }

        public readonly bool Equals(SimUnitState other)
        {
            return EntityHash == other.EntityHash
                && Generation == other.Generation
                && LifecycleSequence == other.LifecycleSequence
                && ControllerSlot == other.ControllerSlot
                && DefinitionId == other.DefinitionId
                && Px.Equals(other.Px) && Py.Equals(other.Py)
                && FacingDirection == other.FacingDirection
                && Vx.Equals(other.Vx) && Vy.Equals(other.Vy)
                && IsGrounded == other.IsGrounded
                && DropThroughPlatforms == other.DropThroughPlatforms
                && OverhangLeft.Equals(other.OverhangLeft)
                && OverhangRight.Equals(other.OverhangRight)
                && SupportCarryX.Equals(other.SupportCarryX)
                && SupportCarryY.Equals(other.SupportCarryY)
                && Health.Equals(other.Health) && MaxHealth.Equals(other.MaxHealth)
                && HasRuntimeHealth == other.HasRuntimeHealth
                && IsDead == other.IsDead
                && IsDown == other.IsDown
                && IsDissolving == other.IsDissolving
                && DissolveProgress.Equals(other.DissolveProgress)
                && DissolveTip == other.DissolveTip
                && Faction == other.Faction
                && Digger == other.Digger
                && AmbushArmed == other.AmbushArmed
                && IsHidden == other.IsHidden
                && CloakAlpha == other.CloakAlpha
                && DebtProgress == other.DebtProgress
                && PoseId == other.PoseId
                && PoseFrame == other.PoseFrame
                && PoseSequence == other.PoseSequence
                && WeaponIdHash == other.WeaponIdHash
                && AimAngle.Equals(other.AimAngle)
                && RobotFlags == other.RobotFlags
                && RobotAux == other.RobotAux
                && RobotState == other.RobotState
                && RobotAngle == other.RobotAngle
                && RobotLamp == other.RobotLamp
                && RobotEvents == other.RobotEvents
                && RobotTransmitter == other.RobotTransmitter
                && RobotShieldHp.Equals(other.RobotShieldHp);
        }

        public override readonly bool Equals(object obj) => obj is SimUnitState other && Equals(other);

        public override readonly int GetHashCode()
        {
            unchecked
            {
                int hash = EntityHash.GetHashCode();
                hash = (hash * 397) ^ Generation;
                hash = (hash * 397) ^ LifecycleSequence;
                hash = (hash * 397) ^ ControllerSlot;
                hash = (hash * 397) ^ DefinitionId.GetHashCode();
                hash = (hash * 397) ^ Px.GetHashCode();
                hash = (hash * 397) ^ Py.GetHashCode();
                hash = (hash * 397) ^ FacingDirection;
                hash = (hash * 397) ^ Vx.GetHashCode();
                hash = (hash * 397) ^ Vy.GetHashCode();
                hash = (hash * 397) ^ IsGrounded.GetHashCode();
                hash = (hash * 397) ^ DropThroughPlatforms.GetHashCode();
                hash = (hash * 397) ^ OverhangLeft.GetHashCode();
                hash = (hash * 397) ^ OverhangRight.GetHashCode();
                hash = (hash * 397) ^ SupportCarryX.GetHashCode();
                hash = (hash * 397) ^ SupportCarryY.GetHashCode();
                hash = (hash * 397) ^ Health.GetHashCode();
                hash = (hash * 397) ^ MaxHealth.GetHashCode();
                hash = (hash * 397) ^ HasRuntimeHealth.GetHashCode();
                hash = (hash * 397) ^ IsDead.GetHashCode();
                hash = (hash * 397) ^ IsDown.GetHashCode();
                hash = (hash * 397) ^ IsDissolving.GetHashCode();
                hash = (hash * 397) ^ DissolveProgress.GetHashCode();
                hash = (hash * 397) ^ DissolveTip.GetHashCode();
                hash = (hash * 397) ^ Faction;
                hash = (hash * 397) ^ Digger;
                hash = (hash * 397) ^ AmbushArmed.GetHashCode();
                hash = (hash * 397) ^ IsHidden.GetHashCode();
                hash = (hash * 397) ^ CloakAlpha.GetHashCode();
                hash = (hash * 397) ^ DebtProgress.GetHashCode();
                hash = (hash * 397) ^ PoseId.GetHashCode();
                hash = (hash * 397) ^ PoseFrame.GetHashCode();
                hash = (hash * 397) ^ (int)PoseSequence;
                hash = (hash * 397) ^ WeaponIdHash.GetHashCode();
                hash = (hash * 397) ^ AimAngle.GetHashCode();
                hash = (hash * 397) ^ RobotFlags;
                hash = (hash * 397) ^ RobotAux;
                hash = (hash * 397) ^ RobotState;
                hash = (hash * 397) ^ RobotAngle;
                hash = (hash * 397) ^ RobotLamp;
                hash = (hash * 397) ^ RobotEvents;
                hash = (hash * 397) ^ RobotTransmitter;
                hash = (hash * 397) ^ RobotShieldHp.GetHashCode();
                return hash;
            }
        }

        public override readonly string ToString()
        {
            return $"SimUnitState(ent={EntityHash:X16} def={DefinitionId} slot={ControllerSlot} " +
                   $"pos=({Px:F1},{Py:F1}) hp={Health:F0}/{MaxHealth:F0} dead={IsDead} face={FacingDirection})";
        }
    }
}
