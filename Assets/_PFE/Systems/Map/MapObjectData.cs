using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;

namespace PFE.Systems.Map
{
    [Serializable]
    public class MapObjectDynamicStateData
    {
        public bool isDynamic;
        public bool isGrounded;
        public bool isHeldByTelekinesis;
        public bool isThrown;
        public bool hasTelekineticTarget;
        public Vector2 velocity;
        public Vector2 telekineticTarget;

        /// <summary>
        /// AS3 <c>Box.t_throw</c> (<c>fe/loc/Box.as:94</c>) — remaining <b>prop steps</b> of the damage
        /// grace a thrown prop carries, in the oracle's own unit (a counter, not a duration; see
        /// <see cref="PFE.Systems.Physics.PropThrowGrace"/>).
        ///
        /// <para><b>Deliberately NOT the same thing as <see cref="isThrown"/>.</b> <c>isThrown</c> is
        /// <c>Box.isThrow</c>: set by every thrower, read only by the collision predicates, and cleared
        /// by the first wall/floor contact. This field is set only by the player's throw
        /// (<c>UnitPlayer.as:1871</c>, <c>t_throw = 2</c>), counts down on its own, and is the only
        /// thing that stops a flying prop from damaging what it hits. An enemy throw leaves it at
        /// <c>0</c> on purpose — <c>UnitAlicorn.as:1238</c> writes <c>isThrow</c> and nothing else.</para>
        /// </summary>
        public int throwGraceTicks;

        public float lastImpactSpeed;

        /// <summary>
        /// The <b>holder's</b> <c>teleSpeed</c>, in AS3's px per 30 Hz frame — AS3 <c>UnitPlayer.as:57</c>
        /// (8) for the player and <c>UnitAlicorn.as:65/161</c> (16, or 20 on <c>tr2</c>) for an alicorn.
        ///
        /// <para><b>Zero means "the player's", and that is the safe sentinel.</b> A state serialised
        /// before this field existed deserialises to <c>0</c>, and a cap of zero would freeze every held
        /// prop — so <c>StepHeldObject</c> treats a non-positive value as
        /// <see cref="PFE.Systems.Telekinesis.TelekinesisMath.PlayerTeleSpeed"/>. Only a holder that
        /// actually differs (an enemy) has to write it.</para>
        ///
        /// <para><b>Why it lives on the prop rather than on the holder.</b> The step runs inside the
        /// room's physics pass, which has no idea who is holding what — the oracle has the same split,
        /// with the caster writing <c>teleObj.dx</c> from its own tick and the box integrating it in
        /// <c>Box.forces()</c>. Putting the two constants where the integrator can read them keeps the
        /// casters from having to re-derive the motion.</para>
        /// </summary>
        public float telekineticHoldSpeedPerFrame;

        /// <summary>
        /// The holder's <c>teleAccel</c>, px/frame² — <c>UnitPlayer.as:59</c> (1) or
        /// <c>UnitAlicorn.as:67/162</c> (4, or 5 on <c>tr2</c>). Zero means "the player's"; see
        /// <see cref="telekineticHoldSpeedPerFrame"/>.
        /// </summary>
        public float telekineticHoldAccelPerFrame;

        /// <summary>
        /// AS3 <c>Obj.levitPoss</c> (<c>Obj.as:32</c>) — can this instance be picked up by
        /// telekinesis <b>right now</b>.
        ///
        /// <para><b>It is per instance and runtime-mutable, which is the whole point.</b> The
        /// definition-level question ("is this kind of prop telekinetic?") is a different one, already
        /// answered by <c>MapObjectDefinition.SupportsTelekinesis()</c> from the authored
        /// <c>wall</c>/<c>tip</c>/<c>massa</c> data — AS3's authored half of this flag is
        /// <c>Box.as:392</c>, <c>if(wall &gt; 0) { levitPoss = false; stay = true; }</c>. But AS3 also
        /// <i>clears</i> it at runtime, and the port has to be able to as well: a held object that has
        /// exhausted its levitation allowance (<c>UnitPlayer.as:1265-1268</c>) sets
        /// <c>levitPoss = false</c> and is dropped, and <c>Unit.as:3112</c> clears it when levitation
        /// expires.</para>
        ///
        /// <para>Default <c>true</c> is AS3's own field default, so a state written before this field
        /// existed deserialises as liftable — the same "zero is the safe sentinel" reasoning as
        /// <c>UnitDefinition.massafix</c>.</para>
        /// </summary>
        public bool levitPoss = true;

        /// <summary>
        /// AS3 <c>Obj.fracLevit</c> (<c>Obj.as:34</c>, <c>int = 0</c>) — <b>the faction that last picked
        /// this prop up</b>, and the reason a crate thrown by the boss does not hurt the boss.
        /// </summary>
        /// <remarks>
        /// <para><b>What reads it.</b> <c>Box.attDrop</c> skips any unit of the lifting faction
        /// outright — <c>if(!(_loc1_ == null || fracLevit &gt; 0 &amp;&amp; _loc1_.fraction ==
        /// fracLevit))</c> (<c>Box.as:924</c>) — so a prop is harmless to the side that threw it for
        /// as long as it is in the air, and becomes dangerous to everyone the moment it lands.</para>
        ///
        /// <para><b>Who writes it.</b> The three telekinetic grab sites, all with the <i>holder's</i>
        /// own faction: <c>UnitBossAlicorn.upTeleObj</c> (<c>:632</c>),
        /// <c>UnitAlicorn.upTeleObj</c> (<c>:1181</c>) and <c>UnitPlayer.actTele</c>
        /// (<c>UnitPlayer.as:1830</c>). It is cleared on landing — <c>Box.as:1104</c>, inside the same
        /// branch that sets <c>stay = true</c> — and that is the only clear site.</para>
        ///
        /// <para><b>Zero is "nobody", and it collides with <c>FactionType.Neutral</c> — faithfully.</b>
        /// AS3's default <c>fraction</c> is also <c>0</c> (<c>Unit.as:454</c>), so a neutral unit that
        /// lifts a crate sets <c>fracLevit = 0</c> and the crate can still hurt it. That is the
        /// oracle's own hole and is reproduced rather than repaired, because repairing it would need a
        /// sentinel AS3 does not have and would change behaviour for every neutral prop.</para>
        /// </remarks>
        public int fracLevit;

        /// <summary>
        /// AS3 <c>Obj.stay</c> — <b>at rest</b>, not "authored as fixed".
        ///
        /// <para><c>Box.as:572</c> inits it false, <c>:393</c> forces it true for <c>wall &gt; 0</c>,
        /// <c>:1104</c> sets it true on landing and <c>:965</c>/<c>:1037</c>/<c>:1119</c> clear it.
        /// AS3 also clears it <i>when it grabs</i> (<c>UnitPlayer.as:1831</c>), so it is a
        /// consequence of being picked up as much as a precondition for it.</para>
        ///
        /// <para><b>Where the oracle actually tests it.</b> <c>GUI.as:1326</c> — the HUD's "you may
        /// lift this" hint — is <c>stay &amp;&amp; levitPoss &amp;&amp; celDist &lt;= teleDist &amp;&amp;
        /// massa &lt;= maxTeleMassa</c>. The <i>action</i>, <c>UnitPlayer.actTele</c>, does
        /// <b>not</b> test <c>stay</c>: its candidate loop (<c>:1769-1783</c>) filters on
        /// <c>levitPoss</c> and <c>massa</c> only, and the gate at <c>:1790</c> adds
        /// <c>onCursor</c>/<c>celDist</c>. So AS3 will grab a prop that is still moving, and merely
        /// declines to <i>advertise</i> it.</para>
        ///
        /// <para><b>Correction (2026-10-02): the port no longer gates grabs on this.</b> This comment
        /// used to say that <c>RoomObjectPhysicsLayer.TryFindTelekineticCandidate</c> applied
        /// <c>stay</c> as a grab precondition and so refused props caught mid-flight. That was true
        /// when it was written and is not any more — the test was removed on 2026-10-02, so the
        /// candidate filter matches the oracle's <c>levitPoss</c> + <c>massa</c> pair. "Already held"
        /// is asked directly via <c>IsHeldByTelekinesis</c> instead, which is what <c>stay</c> was
        /// accidentally standing in for. The comment is kept as a correction rather than deleted
        /// because the wrong version is the more intuitive reading of the oracle.</para>
        ///
        /// <para><b>What <i>does</i> read it now: prop stacking.</b> <c>Box.checkShelf</c> requires
        /// the support to be <c>stay</c> (<c>Box.as:1198</c>) — a crate still settling is not a floor
        /// yet — and the <c>osnova</c> follow detaches when the support stops being <c>stay</c>
        /// (<c>:577-580</c>). So this field is load-bearing for towers even though it is not part of
        /// the grab gate.</para>
        ///
        /// <para>Maintained by <c>RoomObjectPhysicsLayer</c> rather than authored: it is a function of
        /// contact and speed, so it has to be recomputed as the prop moves.</para>
        /// </summary>
        public bool stay;

        /// <summary>
        /// AS3 <c>Box.sndOn</c> (<c>fe/loc/Box.as:100</c>) — <b>this prop has landed at least once</b>, so
        /// its landing sample is armed.
        ///
        /// <para><b>Why the flag exists at all.</b> <c>Box.as:1074</c> is
        /// <c>if(dy &gt; 5 &amp;&amp; this.sndFall &amp;&amp; this.sndOn)</c>, and <c>sndOn</c> is set to
        /// <c>true</c> at the bottom of the very same landing branch (<c>:1108</c>). So the <i>first</i>
        /// contact a prop ever makes is silent, and every one after it is audible. That is what keeps a
        /// room full of crates from thudding in unison the moment it is built: they are placed resting on
        /// the floor, resolve their first (silent) contact during the first tick, and arm from there.</para>
        ///
        /// <para><b>Runtime-only, and defaulting to <c>false</c> is load-bearing.</b> It is not authored,
        /// not saved, and a deserialised prop starts silent — which is the same state a freshly built
        /// prop is in, so a load is indistinguishable from a room build. Defaulting it to <c>true</c>
        /// would make every loaded crate sound on its first settling tick.</para>
        /// </summary>
        public bool soundOn;

        /// <summary>
        /// AS3 <c>Box.osnova</c> (<c>Box.as:20</c>) — <b>the prop this one is resting on</b>, if it is
        /// resting on another prop rather than on a tile. <c>Box.checkShelf</c> assigns it
        /// (<c>Box.as:1200</c>) and the follow block reads it (<c>Box.as:573-595</c>).
        ///
        /// <para><b>Why it exists.</b> A tile never moves, so a prop standing on one needs no link. A
        /// prop standing on another prop does: when the lower crate is pushed or lifted, the upper one
        /// has to travel with it, and when the lower one is knocked out from under it the upper one has
        /// to fall. Without this link a stack is just two props that happen to be near each other, and
        /// pushing the bottom crate out from under a tower leaves the tower hanging in the air — which
        /// is exactly the shape of "I can't build a tower".</para>
        ///
        /// <para><b><c>[NonSerialized]</c> is load-bearing, not tidiness.</b> This is a reference from
        /// <c>ObjectInstance.runtimeState.dynamicState</c> back to an <c>ObjectInstance</c> — i.e. a
        /// cycle through a <c>[Serializable]</c> graph. Unity's serializer would follow it, and since
        /// two crates resting on each other in a ring is representable, it would recurse until it hit
        /// its depth limit and logged an error on every save. Excluding it is what keeps the field
        /// legal; the link is rebuilt by <c>checkShelf</c> on the next step after a load, which is
        /// where AS3 builds it too.</para>
        /// </summary>
        [NonSerialized]
        public ObjectInstance osnova;

        /// <summary>
        /// AS3 <c>Box.cdx</c> — how far this prop actually moved on the x axis during the last tick
        /// (<c>Box.as:643</c>, <c>cdx = X - stX</c>).
        ///
        /// <para><b>This is the mechanism by which a stack stays together.</b> <c>Box.as:573-595</c>
        /// translates a rider by its support's <c>cdx</c>/<c>cdy</c>, so a crate riding another crate
        /// follows the *displacement*, not the velocity — which is why a rider keeps up exactly, with
        /// no lag and no accumulation error, and why a rider is detached (rather than left behind) when
        /// the support's move is blocked.</para>
        /// </summary>
        public float cdx;

        /// <inheritdoc cref="cdx"/>
        public float cdy;

        // ── Runtime-only diagnostics: the last move this prop attempted and was refused ─────────────
        //
        // These exist because "the grab succeeded and the box still does not move" has no observable
        // inside the hold path. `UpdateHold` writes a target and `StepHeldObject` integrates a
        // velocity, and if `HasCollision` refuses every sub-step the prop simply never moves: no
        // error, no refusal, nothing in the trace. Recording the refused position (and the tick it
        // was refused on) lets `tele probe` name the blocking tile instead of leaving the next
        // session to guess between "the mover is not running" and "the mover is running and being
        // refused" -- two causes with opposite fixes.
        //
        // Written on the reject path only, so a prop that moves freely never touches them. Not
        // authored, not serialised gameplay state; a stale value is disambiguated by the tick.

        /// <summary>True once a move has been refused; the three fields below then describe it.</summary>
        public bool hasRejectedMove;

        /// <summary>True if the refused move was the vertical axis, false if horizontal.</summary>
        public bool rejectedMoveVertical;

        /// <summary>The room-local position the step tried to move to and was refused.</summary>
        public Vector2 rejectedMoveCandidate;

        /// <summary>The physics-layer tick the refusal happened on (see <c>RoomObjectPhysicsLayer.TickCount</c>).</summary>
        public int rejectedMoveTick;
    }

    [Serializable]
    public class MapObjectRuntimeStateData
    {
        public bool isDestroyed;
        public bool isOpen;

        /// <summary>
        /// <c>Interact.saveOpen</c> — the open state that <b>survives a save</b>, which is not the same
        /// thing as <see cref="isOpen"/>.
        ///
        /// <para><b>Only objects that do not auto-close update it</b> (<c>Interact.as:846-849</c>:
        /// <c>if(this.autoClose == 0) this.saveOpen = param2</c>). An autoclosing button is open for a
        /// couple of seconds by design, so recording that in the save would reload it open with the
        /// countdown already spent and leave it open for ever — the puzzle in
        /// <c>rooms_prob/buttons2</c> would be solvable by saving and reloading.</para>
        ///
        /// <para><b>Written only through <c>SetOpen</c>.</b> AS3 has exactly one writer
        /// (<c>Interact.as:849</c>) and one reader — <c>save()</c> (<c>:605</c>) — and the load path
        /// restores it by calling <c>setAct("open", saved.open)</c> (<c>:1385-1388</c>), i.e. it
        /// re-enters the same writer. Keeping the two in one method is what keeps the rule honest.</para>
        /// </summary>
        public bool savedOpen;

        public bool isExploded;
        public int lootState;
        public bool hasLockValue;
        public float lockValue;
        public bool hasLockLevel;
        public int lockLevel;
        public bool hasMineValue;
        public int mineValue;
        public bool hasDifficultyState;
        public int difficultyState;
        public bool hasSignState;
        public int signState;

        /// <summary>
        /// <c>Interact.t_autoClose</c> — the live countdown, in 30 Hz frames, that
        /// <see cref="PFE.Systems.Map.Actions.AutoCloseRule.Step"/> advances and that fires
        /// <c>command("close")</c> when it reaches 1.
        ///
        /// <para><b>Deliberately NOT saved.</b> AS3's <c>Interact.save</c> writes seven fields
        /// (<c>:601-610</c>) and the countdown is not one of them, because <see cref="savedOpen"/> is
        /// already the durable answer: the object reloads in its resting state and re-arms the next time
        /// it is pressed. Saving the counter would put a half-spent window into a save file that a
        /// different frame rate would then finish at a different moment.</para>
        ///
        /// <para><b>Host-only in practice, not by construction.</b> The countdown is armed by
        /// <c>SetOpen</c>, and a client never runs <c>SetOpen</c> for a press it did not author — see
        /// <c>SimInteractCommandLatch</c>. It still advances on both peers, so a promoted host is not
        /// left with a stale window; only the <c>close</c> decision is authority-gated.</para>
        /// </summary>
        public int autoCloseTicks;

        /// <summary>
        /// AS3 <c>Box.moln_t</c> — the live countdown of a periodic lightning emitter
        /// (<c>Box.as:80</c>, advanced at <c>:554-560</c>).
        ///
        /// <para><b>Seeded from the placement's <c>phase</c>, not from zero.</b> <c>Box.as:371</c> is
        /// <c>this.moln_t = xml.@phase</c> on the <i>placement</i> row — so a row of plates authored
        /// with different phases discharges in sequence instead of as one wall. That is the only thing
        /// that makes the <c>moln</c> room crossable at all, which is why the phase lives on the
        /// instance and the period on the definition.</para>
        ///
        /// <para><b>Deliberately NOT saved</b>, for the same reason as <see cref="autoCloseTicks"/>:
        /// AS3's <c>Box.save</c> writes the transform and the open bit, not this counter, so a reload
        /// restarts the cycle from the authored phase. A half-spent period in a save file would finish
        /// at a different moment on a machine stepping at a different rate.</para>
        /// </summary>
        public int molnTicks;

        // ── Security (locks, mines, hacking) ────────────────────────────────────────────────────
        //
        // The resolved `Interact` state of this object — AS3 saves exactly these fields
        // (`Interact.as:599-609`: `lock`, `lockLevel`, `mine`, `dif`, plus `open`/`loot`/`expl` which
        // already live above). They are resolved ONCE because the constructor randomises the
        // difficulty (`:505-516`), so re-deriving them per room rebuild would hand the same door a
        // different lock every time the player walked away.
        //
        // `hasSecurityState` is the latch: false means "not resolved yet". A field default of 0 is not
        // a safe sentinel here, because `lock == 0` is a legitimate answer (an unlocked box).

        /// <summary>True once <see cref="PFE.Systems.Security.SecurityRules.Build"/> has run for this
        /// object. Never cleared except by an explicit re-roll.</summary>
        public bool hasSecurityState;

        /// <summary><c>lock</c> — the difficulty. 0 = unlocked, &gt;= 100 = seized.</summary>
        public int securityLock;

        /// <summary><c>saveLock</c> — 101 unlocked, 102 seized, otherwise the difficulty.</summary>
        public int securitySaveLock;

        /// <summary><c>locklevel</c> — the quality tier gated by the actor's master skill.</summary>
        public int securityLockLevel;

        /// <summary><c>locktip</c> — which verb the lock answers to (see
        /// <see cref="PFE.Systems.Security.SecurityLockTip"/>).</summary>
        public int securityLockTip = 1;

        /// <summary><c>lockhp</c> — the damage pool that failure drains. Emptying it SEIZES the lock.</summary>
        public float securityLockHp = 10f;

        /// <summary><c>lockatt</c> — the terminal attempt counter. <b>-100 means unset</b>, not zero.</summary>
        public float securityLockAtt = -100f;

        /// <summary><c>mine</c> — a trap on the object, resolved before the lock.</summary>
        public int securityMine;

        /// <summary>
        /// <c>Interact.damage</c> for an explosive trap — the blast rolled once at construction
        /// (<c>Interact.as:546</c>). <c>0</c> when the object has no mine or the mine is a signal trap.
        /// </summary>
        public float securityTrapDamage;

        /// <summary><c>minetip</c> — 6 means "signal": a failed defusal raises the alarm.</summary>
        public int securityMineTip = 3;

        /// <summary><c>hack</c> &gt; 0 — the object can be cleared by a <c>hack_lock</c> terminal.</summary>
        public bool securityHackable;

        /// <summary><c>allDif</c> — the derived difficulty score AS3 saves for the UI.</summary>
        public int securityAllDif = -1;

        public MapObjectDynamicStateData dynamicState = new MapObjectDynamicStateData();

        public void InitializeFromAttributes(List<MapObjectAttributeData> attributes)
        {
            if (MapObjectDataUtility.TryGetFloatAttribute(attributes, "lock", out float parsedLock))
            {
                hasLockValue = true;
                lockValue = parsedLock;
            }

            if (MapObjectDataUtility.TryGetIntAttribute(attributes, "locklevel", out int parsedLockLevel))
            {
                hasLockLevel = true;
                lockLevel = parsedLockLevel;
            }

            if (MapObjectDataUtility.TryGetIntAttribute(attributes, "mine", out int parsedMine))
            {
                hasMineValue = true;
                mineValue = parsedMine;
            }

            dynamicState ??= new MapObjectDynamicStateData();
        }
    }
}
