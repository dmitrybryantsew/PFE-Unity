using PFE.Entities.Units;
using PFE.Sim.Units;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Weapons;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The surface a <see cref="ITrapKindModule"/> reads and commands its unit through — thread K's
    /// seam between the fused per-kind behaviors and the <see cref="TrapBrain"/> that owns the Unity
    /// object. The module holds the per-kind <b>decisions and state</b>; the brain keeps the
    /// <b>lifecycle, perception cadence and Unity effects</b>, and exposes exactly this bounded
    /// surface so the module never needs the brain's protected members.
    ///
    /// <para><b>Why an interface and not the brain itself.</b> A module that takes <see cref="TrapBrain"/>
    /// drags the whole MonoBehaviour surface into every kind (the 40-subclass problem one floor down),
    /// and a fixture that wants to drive one kind's logic has to build a GameObject to do it. The
    /// interface is the honest contract: <see cref="PFE.Tests.Editor.Entities.Enemies.TrapKindModuleTests"/>
    /// implements it with a plain fake and ticks the damager, the bear trap and the transmitter in
    /// complete isolation.</para>
    /// </summary>
    public interface ITrapModuleHost
    {
        /// <summary>The unit this module drives. Non-null whenever the module is ticking — the brain
        /// gates dispatch on it — but host implementations still null-guard every effect.</summary>
        UnitController Controller { get; }

        /// <summary>
        /// <c>World.w.gg</c> — the local player, or <c>null</c> in a fixture that has not installed
        /// one. The transmitter is the only family that reads it: every other family works off the
        /// shared blackboard.
        /// </summary>
        UnitController Player { get; }

        /// <summary>
        /// <c>loc == World.w.gg.loc</c> (<c>UnitTransmitter.as:91</c>) — the transmitter hums and
        /// damages only while the player is standing in its own room.
        /// </summary>
        /// <remarks>
        /// <para>An emplacement with no bound room (a bare test spawn) answers <c>true</c>: the oracle
        /// always has a location, so "no room" is the fixture's state rather than a reason to go
        /// silent.</para>
        ///
        /// <para><b>The player is passed in, not resolved twice.</b> The transmitter needs the
        /// <c>World.w.gg</c> handle for its distance and its damage target, and resolving the global a
        /// second time here would double the per-tick scene search for every emitter in the room.</para>
        /// </remarks>
        bool IsPlayerInSameRoom(UnitController player);

        /// <summary>
        /// <c>loc.active</c> — the gate on the transmitter's proximity hum only
        /// (<c>UnitTransmitter.as:104</c>). The particle and the damage pulse are not gated by it.
        /// </summary>
        bool RoomActive { get; }

        /// <summary>The shared situational data — the ONLY writer is <see cref="EnemySensors"/>, and
        /// modules read the same fields the fused methods used to.</summary>
        EnemyBlackboard Blackboard { get; }

        /// <summary>The shared perception engine — modules retune cone/vision flags the way the fused
        /// methods did.</summary>
        EnemySensors Sensors { get; }

        /// <summary>The equipped turret mount, or null when this unit is not a mounted turret — the
        /// host performs the <c>TurretController</c> cast so the module never references a controller
        /// subtype it is not.</summary>
        EnemyWeaponMount TurretMount { get; }

        /// <summary>
        /// The damager's equipped weapon mount, or null when this unit is not a <c>damshot</c>/
        /// <c>damgren</c> or no weapon could be built.
        /// </summary>
        /// <remarks>
        /// <para><b>Separate from <see cref="TurretMount"/> because the two are equipped from different
        /// data.</b> A turret's weapon is <c>"turret" + tr</c> from the difficulty band
        /// (<c>UnitTurret.as:46-65</c>); a damager's is <c>setWeapon</c>'s five-way <c>tr</c> dispatch
        /// (<c>UnitDamager.as:104-160</c>), and a tip-3 charge has no weapon at all. Collapsing them
        /// into one property would make a damager answer a turret's mount id.</para>
        ///
        /// <para><b>This is the mount <c>currentWeapon.attack()</c> reaches.</b> The port's damager used
        /// to deal its damage through a fabricated <c>PendingDamage.Direct</c>, so a <c>damshot</c>
        /// fired nothing, made no projectile and could not be seen or dodged — the reported "the wall
        /// gun shoots through the wall".</para>
        /// </remarks>
        EnemyWeaponMount DamagerMount { get; }

        /// <summary>Hold or release the damager's trigger — <c>currentWeapon.attack()</c> per tick
        /// while <c>status == 1</c> (<c>UnitDamager.as:407-412</c>).</summary>
        void SetWeaponFiring(bool firing);

        /// <summary>Point the damager's weapon at a world position — <c>celX</c>/<c>celY</c> in AS3
        /// terms. A damager's <c>setCel</c> is an empty override (<c>UnitDamager.as:381-383</c>), so the
        /// port aims explicitly instead.</summary>
        void AimWeaponAt(Vector2 worldPosition);

        /// <summary>How many shots this unit's damager weapon has fired since it was equipped — the
        /// port's stand-in for AS3's <c>isShoot</c> handshake.</summary>
        int DamagerShotsFired { get; }

        /// <summary>
        /// The burst budget a freshly woken damager starts with — AS3's <c>kolammo</c> and <c>och</c>,
        /// resolved from the equipped weapon at equip time (<c>UnitDamager.as:167-176</c>) or from the
        /// placement for a thrower (<c>:144</c>).
        /// </summary>
        /// <remarks>
        /// The controller owns these numbers because only it can see the equipped
        /// <c>WeaponDefinition</c>; the module owns the <i>counting</i>, because that is the decision.
        /// Reading them once at activation is the seam between the two.
        /// </remarks>
        void BeginDamagerBurst(out int kolAmmo, out int och);

        /// <summary>The controller's facing, falling back to the blackboard seed before a controller
        /// exists.</summary>
        int FacingDirection { get; }

        /// <summary>The unit's world position — what the fused methods read as <c>transform.position</c>.</summary>
        Vector3 Position { get; }

        /// <summary>The GameObject name, for warning messages that name their unit.</summary>
        string UnitName { get; }

        /// <summary>Whether the sensors ran a look this tick — set by the brain's cadence gate, read
        /// by the turret ladder's perception promotions.</summary>
        bool LookedThisTick { get; }

        /// <summary>Whether the unit has been switched off by a hacked terminal.</summary>
        bool Disabled { get; }

        /// <summary>The definition's range — the damager's and transmitter's answer to
        /// "in attack range".</summary>
        float Range { get; }

        /// <summary>The definition's damage — what the direct-report kinds deal.</summary>
        float Damage { get; }

        /// <summary>The bear-trap / trigger latch — written once, on spring, exactly as the fused
        /// methods wrote <c>_isArmed</c>.</summary>
        bool Armed { get; set; }

        /// <summary>The magic wall's fractional-decay accumulator — the fused methods' private
        /// <c>_wallDecayAccumulator</c>, shared only because it predates the split; it belongs to the
        /// wall the way the latch belongs to the trap.</summary>
        float WallDecay { get; set; }

        /// <summary>The shared per-unit fire cooldown — decremented once per tick by the brain (before
        /// dispatch, as the fused SimTick did) and consumed by the damager and the mount-less turret
        /// fallback.</summary>
        int FireCooldown { get; set; }

        /// <summary>The brain's <c>ApplyFacing</c> — writes both the controller and the blackboard,
        /// because a facing write that reaches only one of the two leaves the sensors reading the
        /// pre-placement side (the same "written but never read at the right time" shape this
        /// project keeps finding).</summary>
        void ApplyFacing(int direction);

        /// <summary>Stop the unit's movement — emplacements never locomote, and the fused SimTick
        /// asserted it before dispatch.</summary>
        void StopMovement();

        /// <summary>The faction alarm shout — the trigger's 1200, the bomb's 1500, the turret's 750.</summary>
        void Budilo(float radius = NoiseMath.DefaultAlarmRadius);

        /// <summary>The controller's visibility flag — the damager's wake arm.</summary>
        void SetVisible(bool visible);

        /// <summary>
        /// Draw one frame of the unit's definition sprite sheet on its body renderer — the port's
        /// equivalent of a Flash MovieClip frame write for visuals with no blit animation rows.
        /// For the bear trap the sheet is the imported <c>vismtrap</c> timeline
        /// (<c>f001..f020</c>, index 0 = Flash frame 1).
        /// </summary>
        /// <returns><c>true</c> when the frame exists and was applied to a renderer.</returns>
        bool SetVisualFrame(int frameIndex);

        /// <summary>Report a built <see cref="PendingDamage"/> through the unit's damage system —
        /// what the fused methods spelled as <c>_controller.DamageSystem?.Report(pending)</c>.</summary>
        void ReportDamage(PendingDamage pending);

        /// <summary>The direct-hit fallback the fused methods reached through
        /// <see cref="EnemyBrain"/>'s abstract attack action.</summary>
        void ExecuteAttackAction();

        /// <summary>The point-blank contact attack — the turret's <c>attKorp(celUnit, 1)</c>.</summary>
        /// <returns>
        /// <c>false</c> when the hit did not land. <c>Obj.attKorp</c> (<c>Unit.as:3267-3278</c>) returns
        /// <c>param1.udarUnit(this, param2)</c>, and the bear trap only springs
        /// <c>if(attKorp(_loc1_))</c> (<c>UnitTrap.as:118-127</c>) — so a target that dodges, is
        /// invulnerable or is already reeling leaves the trap armed.
        /// </returns>
        bool TryContactAttack(UnitController target, float damageScale);

        /// <summary>The satchel-charge blast — stays on the brain because it is Unity-bound
        /// (tile sweep, <c>Physics2D.OverlapCircleAll</c>, particle/sound emission); the damager
        /// module only decides WHEN.</summary>
        void DetonateSatchelCharge();

        /// <summary>
        /// Wake every <c>UnitDamager</c> in this room whose placement carries
        /// <paramref name="allId"/> — AS3 <c>UnitTrigger.activate</c>'s
        /// <c>(_loc2_ as UnitDamager).allid == this.allid → activate()</c> (<c>:385-392</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>This is the pairing the procedural rooms actually use.</b>
        /// <c>RRContentPlan.PairTrap</c> writes one shared <c>allid</c> group onto a trigger and a
        /// <c>damshot</c>/<c>damgren</c> and leaves the trigger's <c>res</c> empty, so the hidden gun
        /// exists as its own placement and the trigger's only job is to wake it. A trigger that cannot
        /// do this fires nothing at all, however well its area test works.</para>
        ///
        /// <para><b>Returns how many were woken</b>, so the module can honour the oracle's
        /// <c>_loc1_ = true</c> — the flag that decides whether the player gets the "trap activated"
        /// message.</para>
        /// </remarks>
        int ActivateLinkedDamagers(string allId);

        /// <summary>
        /// <c>loc.enemySpawn(true, true)</c> (<c>Location.as:2977-2998</c>) — one reinforcement from the
        /// room's own spawn group, arriving pointed at the player. The trigger's
        /// <c>allact == "spawn"</c> arm (<c>UnitTrigger.as:381-385</c>) returns immediately after this,
        /// without raising the noise or playing the sound.
        /// </summary>
        /// <returns>True when a spawn budget point was spent.</returns>
        bool RequestReinforcement();

        /// <summary>
        /// <c>loc.allAct(this, allact, allid)</c> (<c>UnitTrigger.as:393-396</c>) — the tagged broadcast
        /// that opens the door, drops the bridge or springs the other half of a two-part trap.
        /// </summary>
        /// <returns>How many targets accepted the verb.</returns>
        int BroadcastInteraction(string verb, string allId);

        /// <summary>
        /// Play the row's <c>&lt;snd act&gt;</c> — <c>if(this.sndAct) sound(this.sndAct)</c>
        /// (<c>UnitTrigger.as:410-413</c>). <c>trigplate</c> plays <c>button</c>, <c>triglaser</c>
        /// <c>mine_bip</c>, <c>trigcans</c> <c>cans</c>; <c>trigridge</c> authors none.
        /// </summary>
        void PlaySound(string soundId);

        /// <summary>
        /// A <b>looping</b> sound whose volume tracks a coefficient — AS3 <c>Snd.pshum(sndRun, koef)</c>
        /// (<c>UnitTransmitter.as:104-107</c>). <paramref name="volumeScale"/> is 0..1; <b>0 stops
        /// the loop</b>.
        /// </summary>
        /// <remarks>
        /// <b>Not <see cref="PlaySound(string)"/>.</b> The transmitter's clip is a 14-second hum;
        /// retriggering it every third tick would restart it from the top and read as static. The host
        /// therefore owns one keyed loop per unit and this method either starts it, updates its
        /// volume, or stops it.
        /// </remarks>
        void SetHum(string soundId, float volumeScale);

        /// <summary>
        /// Emit a particle anchored at this unit plus a room-pixel offset — AS3
        /// <c>Emitter.emit(id, loc, X + dx, Y + dy, {alpha})</c>. The offset is y-up room pixels, so
        /// the transmitter's <c>Y - 10</c> (AS3 y-down) is <c>+10</c> here.
        /// </summary>
        void EmitParticle(string particleId, Vector2 offsetPixels, float alpha);

        /// <summary>Log a warning naming this unit.</summary>
        void Warn(string message);
    }
}
