using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Systems.Combat;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Weapons;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The transmitter family — a port of AS3 <c>UnitTransmitter</c>
    /// (<c>fe/unit/UnitTransmitter.as:89-136</c>), extracted from the fused
    /// <see cref="TrapBrain"/> switch.
    ///
    /// <para><b>It is a room hazard, not a turret.</b> Every decision in <c>control()</c> is a
    /// comparison against <c>World.w.gg</c>'s distance or a cadence modulus: no <c>findCel</c>, no
    /// line of sight, no candidate list. The old module read
    /// <c>blackboard.TargetUnit</c>/<c>TargetDistance</c>, which meant a transmitter could only hurt
    /// the player once its sensors had <i>seen</i> him — through darkness, smoke or a wall it did
    /// nothing at all, and because the perception cadence only samples every ten ticks it also fired
    /// on a phase that had nothing to do with the oracle's 30.</para>
    ///
    /// <para><b>The three cadences share one clock, as they do in the oracle.</b> <c>aiTCh % 3 ==
    /// 1</c> ramps <c>upKoef</c> and plays the hum, <c>% 15 == 1</c> emits <c>necronoise</c>, and
    /// <c>% 30 == 1</c> deals damage. The module takes the simulation's tick index rather than
    /// keeping its own counter — the fused code already ran on that clock, and a second counter would
    /// drift by one at every room rebuild.</para>
    /// </summary>
    public sealed class TransmitterTrapModule : TrapKindModuleBase
    {
        public TransmitterTrapModule(ITrapModuleHost host) : base(host) { }

        public override TrapKind Kind => TrapKind.Transmitter;

        /// <summary>
        /// AS3 <c>upKoef</c> (<c>:15</c>) — the warm-up accumulator, <c>+0.05</c> every third tick.
        /// Read through <see cref="TransmitterRules.AudibleVolume"/>, and reset on room exit
        /// (<c>locout():77-81</c>).
        /// </summary>
        public float UpKoef { get; private set; }

        /// <summary>The last tick a damage pulse was reported — for the F2 panel and fixtures.</summary>
        public int LastDamageTick { get; private set; } = -1;

        /// <summary>
        /// <c>locout()</c> (<c>:77-81</c>) — the player left; the hum starts from silence next time.
        /// </summary>
        /// <remarks>
        /// AS3 calls this from the <i>location's</i> teardown, not from the unit's own tick. The port
        /// has no per-unit room-exit hook, so the same edge is recognised inside <see cref="Tick"/>
        /// from <see cref="ITrapModuleHost.IsPlayerInSameRoom"/>: the first ramp tick that finds the
        /// player in another room is the tick <c>locout</c> would have run on.
        /// </remarks>
        public void OnRoomExit() => UpKoef = 0f;

        /// <summary>Client mirror: adopt the host's replicated warm-up coefficient.</summary>
        public void ApplyMirroredUpKoef(float value)
        {
            if (float.IsNaN(value) || value < 0f) value = 0f;
            if (value > 1f) value = 1f;
            UpKoef = value;
        }

        public override void Tick(int tickIndex)
        {
            // Host-only: the pulse damages the player and drives the authoritative hum. A client
            // reads the replicated UpKoef through TrapBrain.ApplyReplicatedExtras and drives only
            // its own local audio/particle cue.
            if (!PFE.Core.SimAuthorityContext.IsHostPeer) return;

            // `UnitTransmitter.control()` opens with `if(sost >= 3) return;` (:89-92). The brain's
            // `IsAlive` gate covers the same state, but the module is ticked directly by fixtures.
            UnitController controller = Host.Controller;
            if (controller != null && !controller.IsAlive)
            {
                Host.SetHum(TransmitterRules.SoundId, 0f);
                return;
            }

            // `++aiTCh; if(aiState == 1 && oduplenie <= 0 && aiTCh % 3 == 1 && …)` (:89-91).
            // `aiState` is 1 for the transmitter's whole life (the constructor's value, never
            // written), and `oduplenie` has no writer in this class. Taking the tick clock first also
            // throttles the player lookup below to the oracle's own cadence.
            if (!TransmitterRules.IsRampTick(tickIndex)) return;

            UnitController player = Host.Player;
            if (player == null || !player.IsAlive)
            {
                Host.SetHum(TransmitterRules.SoundId, 0f);
                return;
            }

            // `loc == World.w.gg.loc` (:91). A transmitter is silent and harmless to a player in
            // another room, and the first ramp tick that sees him gone is `locout()`'s reset.
            if (!Host.IsPlayerInSameRoom(player))
            {
                Host.SetHum(TransmitterRules.SoundId, 0f);
                OnRoomExit();
                return;
            }

            // `this.upKoef += 0.05;` (:95) — inside the room test, so the warm-up does not advance
            // while the player is elsewhere.
            UpKoef = TransmitterRules.AdvanceUpKoef(UpKoef);

            float distance = ResolveDistancePixels(controller, player);

            // `if(rasst2 < this.dist * this.dist)` (:94) — everything below is inside the hum radius.
            if (distance >= TransmitterRules.HumRangePixels)
            {
                Host.SetHum(TransmitterRules.SoundId, 0f);
                return;
            }

            float proximity = TransmitterRules.HumFactor(distance);
            float volume = TransmitterRules.AudibleVolume(proximity, UpKoef);

            // `if(loc.active) Snd.pshum(sndRun, _loc1_);` (:104-107). One keyed loop, its volume
            // updated in place; 0 stops it. The particle and the damage are not gated by `active`.
            Host.SetHum(TransmitterRules.SoundId, Host.RoomActive ? volume : 0f);

            // `Emitter.emit("necronoise", loc, X, Y - 10, {alpha:_loc1_});` (:105-108). AS3's Y runs
            // down, so the offset is 10 px UP in the port's room space.
            if (TransmitterRules.IsParticleTick(tickIndex))
            {
                Host.EmitParticle(
                    TransmitterRules.ParticleId,
                    new Vector2(0f, TransmitterRules.NecroNoiseOffsetPixels),
                    volume);
            }

            // `if(!World.w.gg.invulner && aiTCh % 30 == 1)` then `if(rasst < this.distdam)` (:109-131).
            if (!TransmitterRules.IsDamageTick(tickIndex)) return;
            if (player.IsInvulnerable) return;

            float damageFactor = TransmitterRules.DamageFactor(distance);
            if (damageFactor <= 0f) return;

            LastDamageTick = tickIndex;

            // `World.w.gg.damage(dam * _loc1_, tipDamage, null, false)` — `tipDamage` is the row's
            // `tipdam='16'` (`AllData.as:1948`), i.e. NECROTIC. Read from the row, with the
            // transmitter's own value as the fixture default; the old module hard-coded ACID (10).
            DamageType damageType = controller != null && controller.Definition != null
                ? controller.Definition.damageType
                : DamageType.Necrotic;

            Host.ReportDamage(PendingDamage.Direct(
                DamageContext.Contact(Host.Damage * damageFactor, damageType),
                player,
                Host.Position));
        }

        /// <summary>
        /// <c>Obj.getRasst2()</c> — the player comes from three quarters up his body, the transmitter
        /// from its own centre. The transmitter's position is the host's (the module's own unit may be
        /// absent in a fixture); the sizes come off the controllers when they exist.
        /// </summary>
        float ResolveDistancePixels(UnitController controller, UnitController player)
        {
            Vector2 selfFeetPixels = (Vector2)Host.Position * TileQueryConstants.UnitToPixel;
            Vector2 selfSizePixels = controller != null ? controller.SpriteSizePixels : Vector2.zero;
            Vector2 playerFeetPixels = (Vector2)player.transform.position * TileQueryConstants.UnitToPixel;
            Vector2 playerSizePixels = player.SpriteSizePixels;

            return TransmitterRules.DistancePixels(
                selfFeetPixels, selfSizePixels, playerFeetPixels, playerSizePixels);
        }
    }
}
