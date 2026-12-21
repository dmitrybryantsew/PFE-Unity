using System;
using System.Collections.Generic;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Player;
using PFE.Entities.Units;
using PFE.Systems.Campaign;
using PFE.Systems.Combat;
using PFE.Systems.Weapons;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Sim.Units;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// ArmedShooter enemy brain — a high-fidelity port of AS3 <c>fe/unit/UnitRaider.as</c> and its subclasses
    /// (UnitSlaver, UnitZebra, UnitRanger, UnitEncl, UnitMerc, UnitNecros).
    ///
    /// <para><b>Thread K's split: the brain is the family ladder; two collaborators own the rest.</b>
    /// The fused 2,280-line brain carried three concerns. What remains here is the per-unit half:
    /// lifecycle, the class-constants tuning (<see cref="ApplyDefinitionTuning"/>), the family state
    /// machine (<c>_familyState</c> 0..8 and its <c>TickIdle</c>/<c>TickPatrol</c>/<c>TickAlert</c>/
    /// <c>TickCombatChase</c> bodies), the freeze-gated cadence decrements, the <c>overLook</c> cone
    /// latch and the animation resolver. The weapon engagement (AS3 <c>attack()</c>, the aim, the
    /// secondary countdown) lives in <see cref="ArmedShooterWeaponModule"/>; the locomotion (flight,
    /// jump, drop-through, the chase's ground reactions) lives in
    /// <see cref="ArmedShooterLocomotionModule"/>. Both command the unit through
    /// <see cref="IArmedShooterModuleHost"/>, the same composition seam <c>ITrapKindModule</c> gave
    /// the trap family and <c>IFlyerKindModule</c> the flyer family — by collaborator rather than by
    /// kind, because every armed shooter runs the same two concerns.</para>
    /// </summary>
    public class ArmedShooterBrain : EnemyBrain, IArmedShooterModuleHost
    {
        // ── Constants & Configuration from Oracle ─────────────────────────────

        /// <summary>Default delay before acting on first sight (UnitRaider.tupizna = 40).</summary>
        protected int _tupizna = 40;

        /// <summary>
        /// Awareness ladder threshold (AS3 <c>maxSpok</c>). Set by
        /// <see cref="ApplyDefinitionTuning"/>: <c>Unit.as:362</c> declares 30 and only
        /// <c>UnitEncl</c>/<c>UnitMerc</c> raise it to 50 (<c>UnitEncl.as:25</c>, <c>UnitMerc.as:27</c>).
        /// Not serialized — the value is derived, never authored.
        /// </summary>
        protected int _maxSpok = 30;
        protected int _aiSpok;

        /// <summary>
        /// AS3 <c>UnitRaider.fearGrenade</c> (<c>UnitRaider.as:33</c>, declared <c>true</c>) — the gate
        /// on the state-6 dive (<c>:869</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Cleared by <c>&lt;un gren='1'&gt;</c>, not authored true.</b> <c>UnitRaider.as:339-342</c>
        /// writes <c>fearGrenade = false</c> when the row carries the attribute, and the only raider row
        /// that does is <c>raider9</c> (<c>AllData.as:186</c>) — the demolisher walks toward a live
        /// grenade because it is the unit that threw it. The importer folds <c>gren='1'</c> into
        /// <see cref="UnitDefinition.hasGrenades"/>, so the inverse is the flag.</para>
        /// </remarks>
        [SerializeField] protected bool _fearGrenade = true;

        /// <summary>
        /// AS3 <c>UnitRaider.aiVKurse</c> (<c>UnitRaider.as:65</c>) — <b>"the player personally wronged
        /// me"</b>, latched the first time this unit's committed <c>celUnit</c> is the player
        /// (<c>:835-838</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>It is a bark gate and nothing else, which is why it was skipped.</b> The oracle reads
        /// it in three places, all speech: <c>vse</c> when the chase budget runs out
        /// (<c>:723-728</c>), <c>find</c> while searching for a player it has already met
        /// (<c>:855-858</c>), and nothing else. The old port emitted <c>vse</c> unconditionally, so every
        /// raider — including one that never saw the player — announced "she got away" when its search
        /// expired. Latched for life, as the oracle latches it: there is no reset site.</para>
        /// </remarks>
        protected bool _aiVKurse;

        /// <summary>
        /// AS3 <c>UnitRaider.attackerType</c> (<c>UnitRaider.as:83</c>, declared <c>0</c>) — how this unit
        /// attacks:
        /// <list type="bullet">
        /// <item><description><b>0</b> — contact: the body hits, no weapon swing (<c>attKorp</c>).</description></item>
        /// <item><description><b>1</b> — the held <c>tip == 1</c> weapon is swung (<c>currentWeapon.attack()</c>).</description></item>
        /// <item><description><b>2</b> — ranged: the held weapon is fired.</description></item>
        /// <item><description><b>3</b> — thrown: the held weapon is thrown.</description></item>
        /// </list>
        ///
        /// <para><b>Read, not computed.</b> The value is derived once, by
        /// <see cref="ArmedShooterController"/> from the weapon it rolled
        /// (<c>UnitRaider.as:257-272</c>), and copied here in
        /// <see cref="ApplyDefinitionTuning"/>. The brain must not re-derive it: the previous
        /// id-and-substring inference was a second, divergent copy of the oracle's ladder, and it is
        /// precisely what made a <c>raider1</c> that rolled a gun fight as a contact attacker.</para>
        /// </summary>
        [SerializeField]
        protected int _attackerType;

        /// <summary>Tactical flags from AS3.</summary>
        [SerializeField] protected bool _isWalker;
        [SerializeField] protected bool _isSniper;
        /// <summary>
        /// Mirrors AS3 <c>UnitRaider.dash</c> (<c>UnitRaider.as:57</c>) — the gate on the states-7/8
        /// dash-and-charge arm (<c>:764</c>).
        ///
        /// <para><b>It is live, for exactly one family, and this comment used to say the opposite.</b>
        /// <c>UnitRaider</c> declares <c>public var dash:Boolean = false</c> and never writes it, and no
        /// <c>&lt;un dash=…&gt;</c> exists in <c>AllData.as</c> — so a grep of the <i>base</i> class says
        /// the arm is dead, which is what the previous note concluded. But <c>UnitZebra.as:25</c> writes
        /// <c>dash = true;</c> in its constructor, and <c>UnitZebra</c> is the only subclass that does.
        /// The arm was therefore dead for the one class it exists for: the zebra — the charger, the
        /// family whose whole silhouette is a body that runs you down — never reached states 7 or 8.
        /// <see cref="ApplyDefinitionTuning"/> now sets it from the family id, beside <c>tupizna</c> and
        /// <c>durak</c>.</para>
        /// </summary>
        [SerializeField] protected bool _canDash;
        /// <summary>
        /// AS3 <c>UnitRaider.durak</c> (<c>UnitRaider.as:55</c>, declared <c>true</c>) — the oracle's
        /// "foolish" flag, and it cuts both ways: a <c>durak</c> unit takes the run speed in states 2/3
        /// (<c>:1014</c>) but re-asserts its heading only 50 % of the time instead of 90 % (<c>:1185</c>).
        /// <c>UnitZebra.as:24</c>, <c>UnitEncl.as:23</c> and <c>UnitRanger.as:22</c> clear it;
        /// <c>UnitMerc</c> does not. <see cref="ApplyDefinitionTuning"/> derives it from the family id.
        /// </summary>
        [SerializeField] protected bool _durak = true;
        /// <summary>
        /// AS3 <c>UnitRaider.flyer</c> (<c>UnitRaider.as:29</c>) — "this unit can fly", a <b>class</b>
        /// fact for the two subclasses that set it in their constructors.
        ///
        /// <para><b>Where the value comes from, and why not from the row.</b> <c>UnitMerc.as:22</c> and
        /// <c>UnitEncl.as:18</c> both write <c>flyer = true;</c> before <c>super()</c>. The row-side
        /// writer (<c>UnitRaider.as:314-318</c>, <c>&lt;un flyer='1'&gt;</c>) exists in the oracle but
        /// <b>no shipped row authors it</b> — <c>grep "flyer="</c> over <c>AllData</c> returns 0 — so in
        /// the shipped game the flag is true for exactly the merc and encl families and false for every
        /// other raider variant. <see cref="ApplyDefinitionTuning"/> therefore derives it from the family
        /// id, the same way it already derives <c>maxSpok</c>.</para>
        ///
        /// <para><b>It was declared and never assigned</b> until this pass, which is why the animation
        /// branch below it could not be reached and no griffin ever flew. A flag with no writer is
        /// indistinguishable from a feature that was never ported — which is what it was.</para>
        /// </summary>
        [SerializeField] protected bool _isFlyer;

        // ── The zebra cloak (UnitZebra.as:11-16, :35-112) ──────────────────────────────────────────
        //
        // `UnitZebra` is the one class in the family with a behaviour of its own beyond the constants:
        // it wears an invisibility cloak. Everything mechanical below is in ZebraCloakMath; these
        // fields are the wiring — which family, whether the placement opted out, and the live state.

        /// <summary>
        /// The family id this unit resolved to (<c>encl1</c> → <c>encl</c>) — AS3's <c>parentId</c>,
        /// the key every per-class fact is looked up by. Stored because the cloak step needs to know
        /// whether it should run at all, on every tick, after the tuning has already been applied.
        /// </summary>
        string _familyId = string.Empty;

        /// <summary>AS3 <c>this is UnitZebra</c> — the family whose constructor builds the cloak.</summary>
        protected bool _isZebra;

        /// <summary>
        /// AS3 <c>red</c> — the placement authored <c>red="1"</c>, so the zebra wears no cloak
        /// (<c>UnitZebra.as:26-30</c>). Five shipped placements author it: the Centurion's bodyguards
        /// and the Legion officer in <c>RoomsSerial2.as</c>.
        /// </summary>
        protected bool _isRedZebra;

        /// <summary>The live cloak state — AS3 <c>shine</c>, <c>shine2</c> and <c>vis.alpha</c>.</summary>
        ZebraCloakState _cloak;

        /// <summary>
        /// <c>EnemyWeaponMount.RangedShotsFired</c> as of the last cloak step — the port's
        /// <c>isShoot</c>. A delta rather than a flag because the oracle clears <c>isShoot</c> in the
        /// same frame it reads it, and the mount's counters are monotonic.
        /// </summary>
        int _lastRangedShots;

        /// <summary>
        /// AS3 <c>UnitZebra.invis</c> — <c>shine &lt; 15</c>. Pushed onto the controller each tick so
        /// targeting can refuse it.
        /// </summary>
        public bool IsCloaked => _isZebra && ZebraCloakMath.IsInvisible(_cloak);

        /// <summary>The drawn opacity — AS3 <c>vis.alpha</c>. 1 for every non-zebra.</summary>
        public float CloakAlpha => _isZebra ? _cloak.Alpha : 1f;

        /// <summary>
        /// AS3 <c>UnitZebra.damage():114-120</c> — a zebra takes <b>30 %</b> of a robot-faction hit.
        ///
        /// <para><b>The second and last thing <c>UnitZebra</c> overrides</b>, and the one that is
        /// easiest to mistake for a balance tweak. It is a faction vendetta: the raiders
        /// (<c>fraction='2'</c>, which the zebra itself is) and the wildlife (<c>1</c>) hit it for
        /// full value, the Enclave's machines (<c>4</c>) for 0.3, and the player (<c>100</c>) for
        /// full value. A zebra that shrugs off a <c>sentinel</c>'s cannon but not your rifle is
        /// correct.</para>
        ///
        /// <para><b>Gated on <c>_isZebra</c>, not on the placement.</b> <c>red="1"</c> disables the
        /// cloak, not this: <c>damage()</c> is a separate override and the oracle's red zebras take
        /// the same 0.3.</para>
        ///
        /// <para><b>Not applied to a corpse.</b> AS3 has no <c>sost</c> guard either, but the
        /// resolver never reaches this method for a corpse — <c>DamageSystem</c> asks the scaler on
        /// the way to <c>ApplyDamage</c>, and the corpse branch of that is a separate call. A corpse
        /// that is dissolving is also no longer a zebra anyone is shooting at.</para>
        /// </summary>
        public override float IncomingDamageScale(in DamageContext context)
        {
            if (!_isZebra)
            {
                return 1f;
            }

            return ZebraCloakMath.DamageScaleAgainst(context.OwnerFaction);
        }

        /// <summary>
        /// AS3 <c>stalkDist</c> — the radius inside which a flying unit stops approaching and hovers
        /// (<c>UnitRaider.as:1291-1299</c>, <c>rasst2 &lt; stalkDist * stalkDist</c>).
        ///
        /// <para><b>A constant standing in for an unimported attribute, not a tuned value.</b> The
        /// attribute is <c>&lt;un stalk&gt;</c>; <c>UnitDataImporter.ParseUnitExtras</c> documents it as
        /// one of the eighteen it deliberately does not write, and <c>UnitDefinition.stalkDistance</c>
        /// exists but is read by nothing. Shipped values for the flyers are 500 (<c>merc1</c>,
        /// <c>merc2</c>) and 1000 (<c>merc3</c>), so 500 is the family's floor rather than a guess.</para>
        /// </summary>
        protected float _stalkDistance = 500f;

        /// <summary>
        /// Whether this unit is airborne <i>under its own power</i> right now — forwarded from the
        /// locomotion module's <c>isFly</c>.
        ///
        /// <para><b>Read by <see cref="ArmedShooterController.IsFlying"/>, which is what turns gravity
        /// off.</b> That link is the whole reason the flag has to be public: <c>UnitFlyPhysics</c> and
        /// <c>TilePhysicsController</c>'s flyer branch were ported and correct, and unreachable, because
        /// no enemy controller ever answered <c>true</c>.</para>
        /// </summary>
        public bool IsFlying => _locomotion != null && _locomotion.IsFlying;

        /// <summary>Whether this unit is a flyer at all (AS3 <c>flyer</c>), for diagnostics.</summary>
        public bool IsFlyer => _isFlyer;

        [SerializeField] protected float _aiDist = 400f;

        /// <summary>
        /// Burst cadence in ticks (AS3 <c>aiAttackOch</c>, <c>UnitRaider.as:1525-1536</c>).
        ///
        /// <para><b>Now imported, and the old constant was wrong in both directions.</b> The value is
        /// <c>&lt;un och='…'&gt;</c> (<c>UnitRaider.as:319-321</c>), and when the row is silent AS3's
        /// declared default is <b>0</b> — which is not "no cadence" but the 10 %-per-frame branch
        /// (<c>:1517</c>) <i>and</i> the trigger for the constructor's magazine rule:
        /// <c>if(currentWeapon &amp;&amp; currentWeapon.holder &gt; 10 &amp;&amp; aiAttackOch == 0)
        /// aiAttackOch = round(holder / 2)</c> (<c>:217-219</c>). The port carried a flat <c>30</c>, so
        /// every shooter without an authored <c>och</c> fired on a duty cycle the oracle never runs, and
        /// <c>merc2</c>'s authored <c>och='3'</c> and <c>merc3</c>'s <c>45</c> were ignored entirely.</para>
        /// </summary>
        protected int _aiAttackOch;
        protected int _aiAttackT;

        /// <summary>Jump cooldown (AS3 aiJump, 30..79 ticks).</summary>
        protected int _jumpCooldownTicks;

        /// <summary>State timer (AS3 aiTCh).</summary>
        protected int _aiTCh;

        /// <summary>
        /// AS3 <c>kol_emit</c> (<c>UnitRaider.as:43</c>, default 0) — how many <c>vortex</c> summons
        /// this placement may still create. Written from the placement's <c>emit</c> attribute by
        /// <see cref="ArmedShooterController.ApplyPlacement"/> (Madfox in
        /// <c>rooms_prob/lair.asset</c> authors <c>emit="3"</c>).
        /// </summary>
        protected int _kolEmit;

        /// <summary>
        /// AS3 <c>emit_t</c> (<c>UnitRaider.as:99</c>, default 0) — 300-tick cooldown between vortex
        /// summons. Decremented once per tick at the top of <c>control()</c>
        /// (<c>:650-653</c>), before the <c>controlOn</c> and freeze gates.
        /// </summary>
        protected int _emitCooldownTicks;

        /// <summary>
        /// AS3 <c>aiNapr</c> (<c>Unit.as:348</c>, aliased to <c>storona</c> wherever either is written) —
        /// the direction this unit <b>wants to move</b>, as a <i>latched</i> value.
        ///
        /// <para><b>The latch is the whole mechanism, not an implementation detail.</b> The oracle
        /// re-asserts it from <c>celDX</c> only every fifteen ticks and only when the target is more than
        /// 100 px away (<c>:1181-1196</c>), and every turn — at a wall, at a lip — writes it. Between
        /// those writes it <i>persists</i>, which is what lets a raider that turned at a wall walk away
        /// from it for a few seconds instead of turning straight back. The port derived the direction
        /// from <c>TargetDeltaX</c> on every tick, so a turn lasted exactly one frame: that is the
        /// "stuck in geometry" report.</para>
        /// </summary>
        protected int _aiNapr;

        /// <summary>
        /// Family internal state (0..8 in UnitRaider.as:624-1453):
        /// 0: Idle, 1: Patrol, 2: Alert, 3: CombatChase, 4: Hold/strafe,
        /// 5: Spotted deciding, 6: Grenade/mine approach, 7: Dash wind-up, 8: Charge
        /// </summary>
        protected int _familyState;

        /// <summary>
        /// The port's <c>Unit.overLook</c> — <b>latched</b> from
        /// <see cref="ArmedShooterStateMath.OverLookForFamilyState"/> because the oracle's states 4, 5
        /// and 7 do not touch it, and pushed to <see cref="EnemySensors.Omnidirectional"/> at the top of
        /// every tick.
        /// </summary>
        /// <remarks>
        /// <para><b>Why a latched field and not a property.</b> The oracle's <c>overLook</c> is a plain
        /// <c>Boolean</c> on the unit that three different state bodies write and nothing recomputes, so
        /// its value in state 4 depends on whether the unit arrived from state 3 or from state 1. A
        /// property that mapped the state to a value would have to answer for 4/5/7, and every answer it
        /// could give is a rule the oracle does not have.</para>
        ///
        /// <para><b>Seeded <c>false</c>, which is what the data says for every raider.</b> AS3 seeds it
        /// from the unit row (<c>Unit.as:1345</c>, <c>node.@overlook &gt; 0</c>), and only the bosses and
        /// <c>turret2</c> author <c>overlook='1'</c> — <c>raider</c>, <c>slaver</c>, <c>merc</c>,
        /// <c>ranger</c> and <c>encl</c> are all <c>0</c>. The seed is therefore inert for this
        /// archetype and only matters for a subclass; the state bodies override it within one tick
        /// anyway.</para>
        /// </remarks>
        protected bool _overLook;

        protected float _walkSpeed = 2f;
        protected float _runSpeed = 4f;

        /// <summary>
        /// This unit's own sight-range scale — AS3 <c>&lt;comb vision&gt;</c>, the field
        /// <see cref="PFE.Entities.Units.UnitController.VisionPower"/> answers for.
        ///
        /// <para><b>Cached so the per-tick awareness switch cannot compound.</b> AS3 rewrites
        /// <c>vision</c> every frame as <c>(aiSpok == 0 ? 1 : 1.5) * visionMult</c>
        /// (<c>UnitRaider.as:999-1008</c>). The port's <see cref="EnemySensors.VisionPower"/> is both
        /// the data value <i>and</i> the switch, so multiplying it in place would give
        /// <c>1.5ⁿ</c> after n alerted ticks. The base is kept here, straight from the unit, and
        /// <see cref="ApplyAwarenessVision"/> recomputes the product from it each tick.</para>
        /// </summary>
        float _baseVisionPower = 1f;

        // The two collaborators — resolved by SyncModules, never accessed without going through it
        // first. The weapon module owns AS3 attack(); the locomotion module owns flight/jump/ground
        // reactions. See the class remarks for the split.
        IArmedShooterWeaponModule _weapon;
        IArmedShooterLocomotionModule _locomotion;

        public int AttackerType { get => _attackerType; set => _attackerType = value; }
        public int FamilyState => _familyState;

        /// <summary>Remaining vortex summons (<c>kol_emit</c>) — zero for every placement without <c>emit</c>.</summary>
        public int KolEmit => _kolEmit;

        /// <summary>Ticks left before the next vortex summon (<c>emit_t</c>).</summary>
        public int EmitCooldownTicks => _emitCooldownTicks;

        /// <summary>
        /// Seed the vortex budget from the placement's <c>emit</c> attribute
        /// (<c>UnitRaider.as:202-205</c>). Called once after <c>ApplyPlacement</c> has read the attrs.
        /// </summary>
        public void SetEmitBudget(int budget)
        {
            _kolEmit = Mathf.Max(0, budget);
        }

        /// <summary>
        /// <c>emit()</c> (<c>UnitRaider.as:541-548</c>): <c>loc.createUnit("vortex", X, Y - scY/2,
        /// true)</c>, same faction, <c>emit_t = 300</c>, <c>--kol_emit</c>. Both call sites in
        /// <c>control()</c> gate on <c>kol_emit &gt; 0 &amp;&amp; emit_t &lt;= 0</c> (<c>:704-707</c>
        /// and <c>:824-827</c>); the budget and cooldown only move when the runtime spawn succeeds.
        /// </summary>
        protected virtual bool TryEmitVortex()
        {
            if (!ArmedShooterStateMath.CanEmitVortex(_kolEmit, _emitCooldownTicks))
            {
                return false;
            }

            ArmedShooterController controller = ShooterController;
            if (controller == null || !controller.SpawnVortex())
            {
                return false;
            }

            _kolEmit--;
            _emitCooldownTicks = ArmedShooterStateMath.VortexEmitCooldownTicks;
            return true;
        }

        /// <summary>
        /// This unit as an <see cref="ArmedShooterController"/>, which is where the rolled weapon and its
        /// mount live. <c>_controller</c> is declared on <see cref="EnemyBrain"/> as the base
        /// <c>UnitController</c>, so the weapon half needs the cast; null means the brain is attached to
        /// something that is not an ArmedShooter.
        /// </summary>
        protected ArmedShooterController ShooterController => _controller as ArmedShooterController;

        protected override bool StopsToAttack => false;

        /// <summary>
        /// <c>UnitRaider.as:1378-1387</c> — a raider walks doors open. The gate there is
        /// <c>pumpObj.lock &lt;= 0 &amp;&amp; pumpObj.active &amp;&amp; pumpObj.action == 1 &amp;&amp;
        /// pumpObj.lockTip != 4</c>; the port applies the first two in
        /// <see cref="EnemyBrain.TryPushDoorOpen"/> and has no <c>lockTip</c> concept — a door it cannot
        /// open is simply a locked one, which is the same outcome.
        /// </summary>
        protected override bool CanOpenDoors => true;

        /// <summary>
        /// AS3 <c>stroll == false</c> — this unit was authored to hold its post rather than wander.
        /// </summary>
        /// <remarks>
        /// <para><b>Three placements spell it, and one unit row does.</b> The placement's
        /// <c>ai="stay"</c>, <c>ai="quiet"</c> and <c>ai="sniper"</c> all clear <c>stroll</c>
        /// (<c>UnitRaider.as:227-241</c>), and the unit row's own <c>&lt;un stay='1'/&gt;</c> does too
        /// (<c>:351-354</c> — <c>if(node0.un.@stay.length()) this.stroll = false;</c>).
        /// <see cref="UnitController.PlacementStaysPut"/> answers for <b>both</b> halves: the placement
        /// attribute through <c>UnitPlacementAi</c>, and the row through
        /// <see cref="PFE.Data.Definitions.UnitDefinition.willStayInPlace"/>, which
        /// <c>UnitDataImporter.ParseUnitExtras</c> now imports. The row half is gated on the raider family
        /// because <c>UnitRaider</c>'s constructor is the only reader of <c>node0.un.@stay</c> in the whole
        /// oracle, and exactly one unit authors it (<c>zebra3</c>).</para>
        ///
        /// <para><b>What it suppresses, and what it must not.</b> Only the idle <i>wander</i> step below.
        /// A pinned raider still turns to face, still hears, still sees, still raises the alarm and still
        /// shoots — the oracle sets <c>aiState = 0</c> (stand) and leaves the whole perception chain above
        /// it untouched. Suppressing more than the wander would make <c>ai="stay"</c> mean "deaf and
        /// blind", which is not what the data says.</para>
        /// </remarks>
        protected bool StaysPut => _controller != null && _controller.PlacementStaysPut;

        /// <summary>
        /// AS3 <c>moving == false</c> — this unit was authored <c>ai="sniper"</c>, so it holds its ground
        /// instead of closing to contact.
        /// </summary>
        /// <remarks>
        /// <para><b>The other half of the same attribute.</b> <c>UnitRaider.as:236-241</c> sets
        /// <c>stroll</c>, <c>moving</c> and <c>weaponSkill</c> together for <c>sniper</c>; the port reads
        /// the first through <see cref="StaysPut"/> and this one through
        /// <see cref="UnitController.PlacementHoldsPosition"/>. Six shipped placements author it — two
        /// slavers, two rangers, one zebra, one raider.</para>
        ///
        /// <para><b>What it does.</b> <c>UnitRaider.as:768-771</c> — <c>if(!this.moving) aiState = 4;</c>
        /// — forces the hold/strafe state, which is the same <c>_familyState = 4</c> the stand-off test
        /// below selects. <c>moving</c> is otherwise never false, so this is the only writer. The three
        /// other readers (<c>:943</c>, <c>:1099</c>, <c>:1338</c>) all gate movement on it, and all three
        /// are already satisfied by <c>_familyState == 4</c> producing <c>speed = 0</c>.</para>
        /// </remarks>
        protected bool HoldsPosition => _controller != null && _controller.PlacementHoldsPosition;

        protected override void Awake()
        {
            base.Awake();
            ApplyDefinitionTuning();
        }

        public override void Initialize(ITileQueryService tileQuery, SimLoop simLoop)
        {
            base.Initialize(tileQuery, simLoop);
            ApplyDefinitionTuning();
        }

        public override void OnDefinitionAssigned()
        {
            base.OnDefinitionAssigned();
            ApplyDefinitionTuning();
        }

        /// <summary>
        /// Resolves the two collaborators — eager in <see cref="ApplyDefinitionTuning"/> (so
        /// <see cref="IsFlying"/> is answerable from <c>Awake</c> on), lazy at the top of
        /// <see cref="SimTick"/> (a brain that somehow ticks before tuning still gets its modules) —
        /// the same eager-plus-lazy shape the flyer brain's <c>SyncModule</c> has. Idempotent: two
        /// null checks, and the factory is the only construction site.
        /// </summary>
        void SyncModules()
        {
            if (_weapon == null) _weapon = ArmedShooterModules.CreateWeapon(this);
            if (_locomotion == null) _locomotion = ArmedShooterModules.CreateLocomotion(this);
        }

        /// <summary>
        /// AS3 <c>UnitRaider.command("off")</c> (<c>UnitRaider.as:1579-1583</c>:
        /// <c>walk = 0; this.controlOn = false;</c>) — halt horizontal movement and release the
        /// weapon trigger so the slaver stops attacking the moment the overseer's alarm script
        /// freezes it.
        /// </summary>
        public void HaltForControlOff()
        {
            SyncModules();
            StopMovement();
            _weapon.ReleaseTriggers();
        }

        /// <summary>
        /// Re-seed the perception cone after a scripted <c>turn</c> command
        /// (<c>UnitRaider.as:1562-1578</c>) writes the controller's facing directly.
        /// </summary>
        public void SyncFacingAfterTurn()
        {
            SyncFacingFromController();
        }

        protected virtual void ApplyDefinitionTuning()
        {
            // The collaborators exist from the first tuning call on, so a controller that asks
            // IsFlying before the first tick gets the module's answer (false), not a null.
            SyncModules();

            if (_controller == null || _controller.Definition == null)
            {
                return;
            }

            UnitDefinition def = _controller.Definition;

            // ── The row flags, BEFORE anything reads them ────────────────────────────────────────────
            //
            // `_walkSpeed` is derived from `_isWalker` and `_isWalker` is derived from the row, so the
            // assignment has to come first. It did not, and the two passes this method makes then
            // disagreed: the first (during `Initialize`) computed a walker's walk speed from
            // `moveSpeed`, and the second (`OnWeaponEquipped`, once the weapon is mounted) recomputed it
            // as 2.5. A zebra therefore walked at 4 until it was armed and at 2.5 afterwards, and which
            // one a reader saw depended on when they looked.
            if (def.isWalker) _isWalker = true;
            if (def.isSniper) _isSniper = true;

            string defId = def.id != null ? def.id.ToLowerInvariant() : "";

            // `parentId` is the family id (`encl1` → `encl`); the unit's own id is the fallback for a
            // family template, which has no parent. Every per-class constant below is keyed on it.
            string familyId = !string.IsNullOrEmpty(def.parentId) ? def.parentId : defId;

            // The class table first, because `runSpeed` below depends on `dash` — the zebra is the only
            // family that overrides the raider's `× 2` with `× 3`, and it does so in the same
            // constructor that sets `dash`. See ClassConstantsFor for the transcription.
            ArmedShooterStateMath.ClassConstants constants =
                ArmedShooterStateMath.ClassConstantsFor(familyId);

            // ── `maxSpeed`, `walkSpeed`, `runSpeed` (UnitRaider.as:152-160, UnitZebra.as:31) ─────────
            //
            //     walkSpeed = maxSpeed;  if(this.walker) walkSpeed = 2.5;
            //     runSpeed  = maxSpeed * 2;          // UnitRaider.as:160
            //     runSpeed  = maxSpeed * 3;          // UnitZebra.as:31 — after super() returns
            //
            // **`maxSpeed` is the ROW's speed, not `walkSpeed`, and the two differ for a walker.**
            // The port derived the run speed from `walkSpeed` and multiplied by `runMultiplier` (2), so
            // the zebra — which is `isWalker: 1`, `moveSpeed: 4` — ran at 2.5 × 2 = **5** px/frame where
            // the oracle gives 4 × 3 = **12**. That is not a tuning nudge: the zebra is the one
            // ArmedShooter built to close a gap, the player simply walks away from it, and a boss that
            // cannot arrive reads in play as a boss that is not moving.
            float maxSpeed = def.moveSpeed > 0f ? def.moveSpeed : 2f;
            _walkSpeed = ArmedShooterStateMath.WalkSpeedFor(maxSpeed, _isWalker);
            _runSpeed = ArmedShooterStateMath.RunSpeedFor(maxSpeed, def.runMultiplier, constants.Dash);

            _patrolSpeed = _walkSpeed;
            _chaseSpeed = _runSpeed;

            // ── `maxSpeed` for `aiState == 2` (`UnitRaider.as:1013-1021`) ───────────────────────────
            //
            //     maxSpeed = walkSpeed;
            //     if(!flyer && (durak || attackerType == 0 && aiSpok >= maxSpok) && (aiState == 2 || aiState == 3))
            //        maxSpeed = runSpeed;
            //
            // **This was `_runSpeed * 0.6f`, and that number is the zombie's, not the raider's.** It
            // came from `UnitZombie.as:711-718`, where `aiState 2` really is a shuffle, and it was
            // copied here with `EnemyAwarenessMath`'s doc as the citation. A raider's state 2 is the
            // same body as its state 3 (`:1176`), so a `durak` raider — which is the whole family
            // except zebra, ranger and encl — searched at the *run* speed, 40 % faster than the port
            // let it: 4.8 px/frame against the oracle's 8 for `raider1..9`. That is the "alerted
            // raiders dawdle toward the noise" half of RAID-16.
            //
            // The `attackerType == 0 && aiSpok >= maxSpok` arm — a non-`durak` *contact* attacker
            // running while fully aware — is not modelled; see `TickCombatChase`'s speed ladder and
            // RAID-15. For every `durak` family this assignment is the whole oracle rule.
            _alertSpeed = constants.Durak ? _runSpeed : _walkSpeed;

            // AS3 `aiDist` (`UnitRaider.as:323-326`, declared 1000). This used to read
            // `detectionDistance` — AS3's *observation* power, which the importer leaves at 400 for every
            // unit — so the ranged arm committed at 400 px where the oracle commits at 1000, and the 8
            // rows that author `<un dist>` (500/600/700) were ignored.
            _aiDist = def.aiDistance > 0 ? def.aiDistance : 1000f;

            // AS3 `stalkDist` (`:327-330`, declared 500), the flyer's hover radius.
            _stalkDistance = def.stalkDistance > 0 ? def.stalkDistance : 500f;

            // ── The per-class constants, read from the constructors ─────────────────────────────────
            //
            // `tupizna`, `durak`, `dash`, `flyer`, `visionMult` and `maxSpok` are all declared with a
            // default on `UnitRaider`/`Unit` and overwritten by a subclass constructor that runs after
            // `super(...)`. They are CLASS facts — nothing in `AllData.as` authors them — so the only
            // way to know one is to read the subclass, and none of them was ported: every ArmedShooter
            // in the game used the raider defaults. The table lives in
            // `ArmedShooterStateMath.ClassConstantsFor` so the offline harness can pin it against the
            // oracle's literals; this is the wiring.
            //
            // What the zebra was getting wrong, concretely:
            //   tupizna 40 → 10   it stood for up to 59 ticks after spotting the player, not 29
            //   durak   true → false  it took the run speed in states 2/3 and re-asserted its heading
            //                        50 % of the time instead of 90 % — faster AND worse at steering
            //   dash    false → true  states 7 and 8 never happened, i.e. no wind-up, no charge
            //   visionMult 1 → 1.3    it saw 23 % shorter than the oracle's zebra
            _tupizna = constants.Tupizna;
            _durak = constants.Durak;
            _canDash = constants.Dash;
            _isFlyer = constants.Flyer;
            _maxSpok = constants.MaxSpok;

            // `if(node.@gren.length()) this.fearGrenade = false;` (`UnitRaider.as:339-342`) — read off
            // the row through the importer's `hasGrenades` (see the field).
            _fearGrenade = !def.hasGrenades;

            // ── The cloak, for the one family that has one ────────────────────────────────────────
            //
            // `UnitZebra` is the only class in the family whose constructor does more than set
            // constants: `UnitZebra.as:11-33` also seeds `shine`/`shine2` and reads the placement's
            // `red`. `familyId` rather than the unit id, so `zebra1..5` and the template `zebra` all
            // answer true — the variants set `parent='zebra'` and the template is its own family.
            _familyId = familyId;
            _isZebra = string.Equals(familyId, "zebra", StringComparison.Ordinal);
            _isRedZebra = _isZebra && _controller.PlacementIsRed;

            // A red zebra is seeded opaque in the constructor (`shine = 100`) and its `animate()` is
            // skipped wholesale, so its state is a constant. Seeding it here rather than on the first
            // tick means a red zebra is never drawn cloaked for one frame.
            if (_isRedZebra)
            {
                _cloak = ZebraCloakMath.Opaque;
                _controller.SetStealthAlpha(1f);
                _controller.SetCloaked(false);
            }

            if (_sensors != null)
            {
                _sensors.VisionMultiplier = constants.VisionMultiplier;
                _baseVisionPower = _controller.VisionPower;
            }

            // `flyer` used to be derived here from the family id, and it now comes from the constants
            // table above with the rest of the class facts. `UnitMerc.as:22` and `UnitEncl.as:18` set it
            // in their constructors; nothing in `AllData` authors `<un flyer>` (grep: 0), so the family
            // id is still the only input — it just has one reader now instead of two.

            // ── The attack branch, read off the weapon the controller rolled ──────────────────
            //
            // AS3 derives `attackerType` in the CONSTRUCTOR from the weapon it rolled and the unit's own
            // `krep` (`UnitRaider.as:257-272`), and every attack decision below branches on it. Both
            // halves live on the controller: the roll needs the weapon table (to skip an id
            // `Weapon.create` would reject) and the mount (to equip), neither of which a brain has.
            //
            // The block this replaces classified the unit from its ID — `raider1..4` melee,
            // `raider5..8` ranged, `raider9` thrown — and, for every other variant, from substrings of
            // the FIRST candidate's id (`contains "club"` → melee, `contains "grenade"` → thrown). Both
            // are inventions. `raider1`'s list is six melee candidates and `raider5`'s is five firearms,
            // but `raider2` mixes `bat`/`spear` with `mach`, `slaver1` mixes `pipe`/`cknife` with
            // `hunt`/`lshot`, and `zebra`/`encl`/`merc` are mixed too — the oracle's answer depends on
            // which candidate the difficulty-gated roll accepted, which is a per-spawn draw.
            //
            // 0 when there is no controller at all: the brain is then attached to something that is not
            // an ArmedShooter and has no weapon, which is AS3's own `!currentWeapon → 0` answer.
            _attackerType = ShooterController != null ? ShooterController.AttackerType : 0;

            // ── `aiAttackOch`, the authored value then the magazine rule ──────────────────────────
            //
            // `UnitRaider.getXmlParam()` writes the row's `<un och>` (`:319-321`), then the CONSTRUCTOR
            // — which runs after the weapon roll — overwrites a still-zero value from the weapon's
            // magazine (`:217-219`). Both halves matter: `och == 0` is the 10 %-per-frame branch, and
            // deriving it from `holder` is what makes a 12-round rifle fire in bursts while a 6-round
            // revolver does not.
            //
            // The derivation needs the MOUNT, which does not exist yet when this runs during
            // `Initialize` (the controller rolls, then calls `base.Initialize`, then equips). That is why
            // `OnWeaponEquipped` re-enters this method once the weapon is on the unit — see
            // `ArmedShooterController.EquipRolledWeapon`.
            int och = def.aiAttackOch;
            if (och == 0)
            {
                WeaponDefinition primary = ShooterController != null && ShooterController.WeaponMount != null
                    ? ShooterController.WeaponMount.Definition
                    : null;

                if (primary != null && primary.magazineSize > 10)
                {
                    och = Mathf.RoundToInt(primary.magazineSize / 2f);
                }
            }

            _aiAttackOch = och;

            // `if(this.attackerType <= 0) this.stalkDist = 0;` (`UnitRaider.as:275-278`) — a contact
            // attacker never hovers, whatever its family authors.
            if (_attackerType <= 0) _stalkDistance = 0f;
        }

        /// <summary>
        /// Re-derive the tuning once the rolled weapon is mounted.
        ///
        /// <para><b>Why a hook and not a poll.</b> `_aiAttackOch`'s magazine rule
        /// (<c>UnitRaider.as:217-219</c>) is a <i>constructor</i> fact — it is computed once, from the
        /// weapon the unit ended up holding, and never recomputed. The port's equivalent moment is the
        /// end of `ArmedShooterController.EquipRolledWeapon`, which is the first point at which the
        /// mount exists. Re-entering the whole tuning is idempotent (every field it writes is derived),
        /// so no separate partial-update path can drift from the full one.</para>
        /// </summary>
        public void OnWeaponEquipped() => ApplyDefinitionTuning();

        // ── The awareness vision switch (RAID-05, SLAV-07) ───────────────────────────────────────

        /// <summary>
        /// <c>aiSpok &gt; 0</c> — "this unit is looking". AS3's own trigger for the 1.5× sight range
        /// (<c>UnitRaider.as:999</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Two fields, because the port has two clocks for one oracle counter.</b>
        /// <c>aiSpok</c> is the family ladder (decremented once per ten ticks, re-armed on every
        /// sighting) and <c>AlertTimerTicks</c> is the shared awareness budget the sensors arm. A
        /// raised-by-shout unit sits at 400 budget with a fresh <c>aiSpok</c>; a unit whose
        /// <c>aiSpok</c> has run out but whose budget is still above the chase band is still
        /// searching. Either one non-zero means the oracle's <c>aiSpok != 0</c>, so either one opens
        /// the 1.5× range — being strict about which one wrote last would make the eyes flicker for a
        /// tick whenever the two disagree.</para>
        /// </remarks>
        public bool IsAware => _aiSpok > 0 || _blackboard.AlertTimerTicks > 0;

        /// <summary>
        /// Push this tick's sight-range switch onto the sensors — AS3
        /// <c>vision = (aiSpok == 0 ? 1 : 1.5) * visionMult</c> (<c>UnitRaider.as:999-1008</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Why this is recomputed from a cached base rather than scaled in place.</b> The
        /// port's <c>VisionPower</c> is the product of the data's <c>&lt;comb vision&gt;</c> and the
        /// switch, so a multiplicative update (<c>*= 1.5f</c>) would climb by 1.5× every alerted tick
        /// and never come down. <see cref="_baseVisionPower"/> is re-read from the controller on every
        /// tuning pass and this writes <c>base × switch</c>, which is idempotent: the value for a
        /// given awareness is always the same number.</para>
        ///
        /// <para><b>Called every tick, before <c>base.SimTick</c> runs the sensors.</b> AS3 computes
        /// it inside <c>control()</c>, which runs <i>after</i> that frame's <c>findCel()</c> — so the
        /// oracle's sighting uses the previous frame's value. Setting it first is one tick earlier
        /// than the oracle and cannot produce a different outcome (the switch only changes a range,
        /// never a state), while setting it later would let the sensors evaluate with a value that
        /// belongs to the previous awareness — a stale 1× on the tick a unit is alarmed.</para>
        /// </remarks>
        public void ApplyAwarenessVision()
        {
            if (_sensors == null) return;

            _sensors.VisionPower = ArmedShooterStateMath.VisionPowerFor(_baseVisionPower, IsAware);
        }

        /// <summary>
        /// Advance the invisibility cloak by one tick — AS3 <c>UnitZebra.control()</c> and
        /// <c>UnitZebra.animate()</c> (<c>fe/unit/UnitZebra.as:35-112</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>What was missing, and why nobody noticed.</b> The whole of <c>UnitZebra</c> beyond
        /// its five class constants — the fade, the <c>invis</c> flag, the reveal on firing and the
        /// reveal by infra-vision — never reached the port. Every zebra in the game stood in plain
        /// sight at 100 % opacity, which is the exact opposite of the enemy the wiki describes
        /// ("masters of stealth … slightly visible when moving, invisible when stationary"). It read
        /// as a tuning problem rather than a missing feature because a zebra that walks at 12 px/frame
        /// and charges is scary either way.</para>
        ///
        /// <para><b>Two recorded approximations.</b> (1) AS3 reads <c>dx</c>/<c>dy</c> <i>after</i> the
        /// frame's movement, because <c>animate()</c> runs at the end of the unit's step; the brain
        /// ticks one slot <i>before</i> the motor, so this reads the previous frame's velocity — one
        /// tick of lag on the fade, invisible at 30 Hz and identical in every other respect. (2) The
        /// same one-tick lag applies to <c>isShoot</c>, because the mount is advanced at the tail of
        /// <c>base.SimTick</c>.</para>
        ///
        /// <para><b>Clients do not run this.</b> A mirrored zebra's fade arrives on the snapshot
        /// (<c>SimUnitState.CloakAlpha</c>); running the step here as well would fight it every tick.
        /// </para>
        /// </remarks>
        void StepZebraCloak()
        {
            if (!_isZebra || _controller == null)
            {
                return;
            }

            if (_isRedZebra)
            {
                // `if(!this.red)` wraps the whole of `animate()`; the state is already Opaque and the
                // controller was stamped in ApplyDefinitionTuning. Nothing to advance.
                return;
            }

            if (IsReplicatedMirror)
            {
                return;
            }

            EnemyWeaponMount mount = ShooterController != null ? ShooterController.WeaponMount : null;
            int rangedShots = mount != null ? mount.RangedShotsFired : 0;
            bool fired = rangedShots > _lastRangedShots;
            _lastRangedShots = rangedShots;

            int weaponShine = mount != null && mount.Definition != null ? mount.Definition.shineRadius : 0;

            // `dx`/`dy` in AS3's own units — pixels per 30 Hz frame, which is what the oracle's 2/10
            // thresholds are expressed in.
            Vector2 velocity = _controller.VelocityPixelsPerFrame;
            bool moving = velocity.x > 2f || velocity.x < -2f || velocity.y > 2f || velocity.y < -2f;

            // `showThis()` is only reached from inside the movement arm of `animate()`, so the ray is
            // only cast when that arm can actually take its branch: a stationary zebra never pays for
            // it, and neither does one whose fade is already at its ceiling.
            bool needSight = _cloak.Shine < ZebraCloakMath.MaxShine && moving && _aiTCh % 10 == 5;

            ZebraCloakInputs inputs = new ZebraCloakInputs(
                isRed: false,
                infravis: PlayerHasInfravis(),
                isDown: !_controller.IsAlive,
                fired: fired,
                weaponShine: weaponShine,
                dx: velocity.x,
                dy: velocity.y,
                lineOfSight: needSight && ZebraCanBeSeenByPlayer(),
                aiTCh: _aiTCh,
                attackerType: _attackerType,
                attackHeld: ZebraCloakMath.IsAttacking(_familyState));

            ZebraCloakResult result = ZebraCloakMath.Step(_cloak, inputs);
            _cloak = result.State;

            _controller.SetStealthAlpha(_cloak.Alpha);
            _controller.SetCloaked(result.IsCloaked);
        }

        /// <summary>
        /// <c>World.w.pers.infravis &gt; 0</c> — the player's see-through-cloak perk, which pins a
        /// zebra's <c>shine</c> to 100 (<c>UnitZebra.as:102-105</c>).
        /// </summary>
        bool PlayerHasInfravis()
        {
            UnitController player = FindPlayerUnit();
            return player is PlayerController pc && pc.CharacterStats != null && pc.CharacterStats.infravis > 0;
        }

        /// <summary>
        /// AS3 <c>UnitZebra.showThis()</c> (<c>:123-148</c>) — "the player could see this body": within
        /// 1000 px of the player's eye, and no wall between.
        /// </summary>
        /// <remarks>
        /// <para><b>The oracle's own sampling bug is reproduced.</b> <c>UnitZebra.as:134</c> computes the
        /// sample count from <c>_loc2_</c> (the <i>vertical</i> delta) twice instead of from both
        /// components, so a nearly horizontal sight line gets one sample and the wall test never runs.
        /// <see cref="ZebraCloakMath.ShowThisStepCount"/> carries that on purpose — "fixing" it here
        /// would make zebras hide behind walls the original game lets them fade in through.</para>
        ///
        /// <para><b>No player means "visible".</b> AS3 always has a <c>loc.gg</c>, so its answer is
        /// well defined; a headless fixture has none, and answering <c>false</c> would leave every zebra
        /// permanently cloaked in any test or room the player has not entered. Failing open here is the
        /// same choice <c>SimUnitState.IsHidden</c> makes: a visible enemy is a worse-looking bug than
        /// an invisible one, but an invisible one is unfindable.</para>
        /// </remarks>
        bool ZebraCanBeSeenByPlayer()
        {
            UnitController player = FindPlayerUnit();
            if (player == null)
            {
                return true;
            }

            // The two points AS3 compares: the zebra's chest (`Y - scY * 0.6`) and the player's eye
            // (`eyeX = X + scX * 0.25 * storona`, `eyeY = Y - scY * 0.75`, Unit.as:3100-3101). The
            // port's Y runs up where AS3's runs down, so both offsets are positive here.
            Vector2 feetPx = WorldCoordinates.UnityToPixel(_controller.transform.position);
            Vector2 chestPx = feetPx + new Vector2(0f, _controller.SpriteSizePixels.y * ZebraCloakMath.ChestFraction);

            Vector2 playerFeetPx = WorldCoordinates.UnityToPixel(player.transform.position);
            Vector2 playerSize = player.SpriteSizePixels;
            float facing = player.FacingDirection >= 0 ? 1f : -1f;
            Vector2 eyePx = playerFeetPx + new Vector2(playerSize.x * 0.25f * facing, playerSize.y * 0.75f);

            Vector2 delta = eyePx - chestPx;
            if (delta.sqrMagnitude > ZebraCloakMath.MaxSightDistancePixels * ZebraCloakMath.MaxSightDistancePixels)
            {
                return false;
            }

            RoomInstance room = _tileQuery != null ? _tileQuery.Room : null;
            if (room == null)
            {
                return true;
            }

            int count = ZebraCloakMath.ShowThisStepCount(delta.y);
            for (int i = 1; i < count; i++)
            {
                float t = ZebraCloakMath.ShowThisSampleFraction(i, count);
                Vector2 samplePx = chestPx + delta * t;

                if (IsWallAtPixel(room, samplePx))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// AS3's <c>tile.phis == 1 &amp;&amp; point inside phX1..phX2/phY1..phY2</c> test — the same
        /// predicate <c>UnifiedTileQueryService.Raycast</c> applies per sample, exposed here because
        /// <c>showThis()</c> walks its own (coarser, buggy) sample set rather than the shared ray.
        /// </summary>
        bool IsWallAtPixel(RoomInstance room, Vector2 worldPx)
        {
            Vector2 local = worldPx - _tileQuery.OriginPixel;
            TileData tile = room.GetTileAtCoord(WorldCoordinates.PixelToTile(local));
            if (tile == null || tile.physicsType != TilePhysicsType.Wall || tile.levelTwoSolid)
            {
                return false;
            }

            Rect box = tile.GetBounds();
            return local.x >= box.xMin && local.x <= box.xMax &&
                   local.y >= box.yMin && local.y <= box.yMax;
        }

        /// <summary>
        /// The room's player, from the view registry the spawner hands every unit — the port has no
        /// global <c>World.w.gg</c>, and <c>_blackboard.TargetUnit</c> cannot stand in for it (a
        /// cloaked zebra has usually not seen the player yet, which is the whole point).
        /// </summary>
        UnitController FindPlayerUnit()
        {
            UnitViewRegistry registry = _controller != null ? _controller.ViewRegistry : null;
            IReadOnlyList<UnitController> live = registry != null ? registry.Live : null;
            if (live == null)
            {
                return null;
            }

            for (int i = 0; i < live.Count; i++)
            {
                if (live[i] != null && live[i].IsPlayer)
                {
                    return live[i];
                }
            }

            return null;
        }

        protected void StepLevitationWake()
        {
            if (_controller == null || !_controller.IsAlive || !_controller.IsLevitated) return;

            // AS3 `UnitRaider.control()` (:633-642):
            //   if(levit) {
            //      if(aiState <= 1) { shok = 45; aiState = 3; budilo(); }
            //      this.replic("levit");
            //   }
            // A calm unit that gets lifted is shocked awake into the chase and shouts; while it
            // stays lifted it keeps trying the levit voice (TryReplic charges/enforces the cooldown).
            if (_familyState <= 1)
            {
                bool wasCalm = _currentState == EnemyAIState.Idle
                    || _currentState == EnemyAIState.Patrol;
                if (wasCalm)
                {
                    // Routing through Alert suppresses EnemyBrain.SetState's Idle/Patrol→Chase arm
                    // (which would roll its own 5..19 shock and shout a second time).
                    SetState(EnemyAIState.Alert);
                }

                _familyState = 3;
                _blackboard.AlertTimerTicks = EnemyAwarenessMath.FullAwarenessTicks;
                SetState(EnemyAIState.CombatChase);
                _blackboard.ShockTimerTicks = Math.Max(_blackboard.ShockTimerTicks, 45);

                Budilo(ShoutRadius);
            }

            _controller.TryReplic(ReplicKind.Levit);
        }

        /// <summary>
        /// AS3 <c>UnitRaider.control()</c>'s two environmental-threat blocks — the live-grenade dive
        /// (<c>:869-887</c>) and the levitated-mine reaction (<c>:888-920</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Where this sits, and why it is a perception override.</b> In the oracle both blocks
        /// run <i>after</i> <c>findCel()</c> and <i>before</i> the state bodies and <c>attack()</c>
        /// (which start at <c>:1009</c>), so a state-6 assignment is acted on in the same frame it is
        /// made. <see cref="EnemyBrain.UpdatePerception"/> is the port's <c>findCel</c>, and the base
        /// tick runs the state machine immediately after it — so overriding the perception pass puts
        /// this at exactly the oracle's slot instead of one frame late.</para>
        ///
        /// <para><b>It is outside the spawn grace.</b> <c>oduplenie</c> short-circuits <c>findCel</c>
        /// itself (<c>:4648</c>), but both blocks below are siblings of it in <c>control()</c>, and a
        /// grenade landing next to a just-spawned raider still makes it run.</para>
        /// </remarks>
        protected override void UpdatePerception(int tickIndex)
        {
            base.UpdatePerception(tickIndex);

            if (_controller == null || !_controller.IsAlive) return;

            if (EnemyActivity.IsFrozen) return;

            StepGrenadeFear();
            StepLevitMineReaction();
        }

        /// <summary>
        /// <c>if(loc.warning &gt; 0 &amp;&amp; aiTCh % 10 == 1 &amp;&amp; this.fearGrenade
        /// &amp;&amp; isrnd(0.2))</c> (<c>UnitRaider.as:869-887</c>) — the dive away from a live explosive.
        /// </summary>
        /// <remarks>
        /// <para><b>The draw order is the oracle's.</b> <c>loc.warning</c> comes first, so with no live
        /// explosive the 20 % roll is not taken at all; then <c>findGrenades</c> decides, and only a
        /// found threat pays the state transition. Re-ordering any of the three changes how often the
        /// shared random stream is consumed, which matters here because AS3's <c>isrnd</c> is a global
        /// draw.</para>
        /// </remarks>
        protected void StepGrenadeFear()
        {
            if (_aiTCh % 10 != 1) return;
            if (!_fearGrenade) return;

            // `loc.warning > 0` — at least one live explosive exists in the room.
            if (!EnemyThreatQuery.HasLiveExplosive) return;

            if (UnityEngine.Random.value >= ArmedShooterStateMath.GrenadeFearChance) return;

            Vector2 selfCentre = EnemySensors.GetUnitCenterPixels(_controller);
            if (!EnemyThreatQuery.TryFindGrenade(
                    _controller, _sensors, _tileQuery, selfCentre, GetSightRayOriginPixels(),
                    out Vector2 threatPixels))
            {
                return;
            }

            // `t_replic -= 20; this.replic("grenade");` — the bark is cheapened first so a raider that
            // just spoke can still shout this.
            _controller.TryReplic(ReplicKind.Grenade);

            EnterGrenadeState();
            _aiSpok = _maxSpok + 10;
            _blackboard.AlertTimerTicks = EnemyAwarenessMath.FullAwarenessTicks;
            _aiTCh = ArmedShooterStateMath.GrenadeFleeTicks(
                UnityEngine.Random.Range(0, ArmedShooterStateMath.GrenadeFleeRollRange));

            // `if(acelX - X > 30) aiNapr = tstor = -1;` and the mirror. `acelX` is where the throw is;
            // the state body then runs away at `runSpeed * 1.5` (SpeedFor's state-6 arm).
            float selfX = transform.position.x * TileQueryConstants.UnitToPixel;
            int fleeDirection = ArmedShooterStateMath.FleeDirection(threatPixels.x - selfX);
            if (fleeDirection != 0)
            {
                _aiNapr = fleeDirection;
                ApplyFacing(fleeDirection);
            }
        }

        /// <summary>
        /// <c>if(aiTCh % 30 == 1 &amp;&amp; !levit &amp;&amp; findLevit() &amp;&amp; celUnit != loc.gg)</c>
        /// (<c>UnitRaider.as:888-920</c>) — the player levitating something.
        /// </summary>
        /// <remarks>
        /// <para><b>The two branches, and why the bark is outside both.</b> A levitated <c>Mine</c> is an
        /// alarm: <c>alarma()</c> always, then either a dive (inside 400 px) or — for a rifleman — a
        /// committed shot at the mine (<c>attackerType == 2</c>, <c>setCel(mine)</c>, state 4). A
        /// levitated <i>anything else</i> is only worth <c>aiSpok = 8</c> and a <c>tele</c> bark. In all
        /// three cases the unit speaks, so <c>replic("tele")</c> sits after the <c>if</c>.</para>
        ///
        /// <para><b>Recorded approximation: the mine cannot be a <c>TargetUnit</c>.</b> The oracle's
        /// <c>celUnit</c> may be a world object; the port's is a <see cref="UnitController"/>. The
        /// ranged branch therefore writes the mine's position as the committed goal and clears the
        /// live target, which is what makes the raider aim and fire at the mine through the same
        /// last-known-<c>cel</c> path a hunt uses.</para>
        /// </remarks>
        protected void StepLevitMineReaction()
        {
            if (_aiTCh % 30 != 1) return;
            if (_controller.IsLevitated) return;

            UnitController player = FindPlayerUnit();
            if (player == null) return;

            // `celUnit != loc.gg` — a unit already fighting the player is not distracted by a floating
            // object.
            if (ReferenceEquals(_blackboard.TargetUnit, player)) return;

            float visionPixels = EnemyThreatQuery.LevitVisionPixels(
                _sensors != null ? _sensors.VisionPower : 1f,
                _sensors != null ? _sensors.VisionMultiplier : 1f);

            if (!EnemyThreatQuery.TryFindLevit(
                    _controller, player, _overLook, _controller.FacingDirection, visionPixels,
                    _sensors, _tileQuery, GetSightRayOriginPixels(),
                    out Vector2 heldPixels, out bool isMine))
            {
                return;
            }

            if (isMine)
            {
                // `this.alarma();` — the same virtual every shout receiver gets, so a calm unit is
                // promoted with the full shock/awareness treatment.
                Alarma();

                float selfX = transform.position.x * TileQueryConstants.UnitToPixel;
                float selfCentreY = transform.position.y * TileQueryConstants.UnitToPixel
                                    + _controller.SpriteSizePixels.y * 0.5f;
                Vector2 delta = heldPixels - new Vector2(selfX, selfCentreY);

                if (delta.sqrMagnitude < ArmedShooterStateMath.GrenadeWarningRadiusPixels *
                    ArmedShooterStateMath.GrenadeWarningRadiusPixels)
                {
                    EnterGrenadeState();

                    int fleeDirection = ArmedShooterStateMath.FleeDirection(delta.x);
                    if (fleeDirection != 0)
                    {
                        _aiNapr = fleeDirection;
                        ApplyFacing(fleeDirection);
                    }
                }
                else if (_attackerType == 2)
                {
                    // `setCel(loc.gg.teleObj as Mine); aiState = 4;` — commit to the mine.
                    _blackboard.TargetUnit = null;
                    _blackboard.LastKnownTargetPosition = heldPixels;
                    _blackboard.HasLastKnownTargetPosition = true;
                    EnsureChaseState();
                    _familyState = ArmedShooterStateMath.Hold;
                }

                _aiSpok = _maxSpok + 10;
                _aiTCh = ArmedShooterStateMath.GrenadeFleeTicks(
                    UnityEngine.Random.Range(0, ArmedShooterStateMath.GrenadeFleeRollRange));
            }
            else
            {
                _aiSpok = 8;
            }

            _controller.TryReplic(ReplicKind.Tele);
        }

        /// <summary>
        /// Enter state 6 and make sure the <b>port's</b> state machine will actually run its body.
        /// </summary>
        /// <remarks>
        /// <para><b>Why <c>_familyState</c> alone is not enough here.</b> AS3 has one <c>aiState</c>
        /// field: assigning 6 from a calm unit makes the very next switch run the shared 2/3/6/8 body.
        /// The port has two — <c>_familyState</c> (the oracle's numbering) and
        /// <c>EnemyBrain._currentState</c> (which picks the tick method) — and <c>TickIdle</c> /
        /// <c>TickPatrol</c> both open by writing <c>_familyState = 0/1</c>. A grenade that landed on a
        /// patrolling raider would therefore be forgotten on the next tick if this only wrote the
        /// family state.</para>
        ///
        /// <para>The promotion goes through <c>Alert</c> for the same reason
        /// <see cref="Alarma"/> does: <c>EnemyBrain.SetState</c>'s Idle/Patrol→<c>CombatChase</c> arm
        /// shouts, and a dive away from a grenade is not a call for help.</para>
        /// </remarks>
        void EnterGrenadeState()
        {
            _familyState = ArmedShooterStateMath.Grenade;
            EnsureChaseState();
        }

        /// <summary>
        /// Move <c>_currentState</c> to <c>CombatChase</c> without triggering the acquisition shout —
        /// the port half of "one <c>aiState</c> field".
        /// </summary>
        void EnsureChaseState()
        {
            if (_currentState == EnemyAIState.CombatChase) return;

            if (_currentState == EnemyAIState.Idle || _currentState == EnemyAIState.Patrol)
            {
                SetState(EnemyAIState.Alert);
            }

            SetState(EnemyAIState.CombatChase);
        }

        public override void SimTick(int tickIndex)
        {
            SyncModules();

            // The cloak, before anything else and outside every early-out below.
            //
            // AS3's `UnitZebra.control()`/`animate()` are part of the unit's own step, not of the AI:
            // they run for a frozen enemy, a stunned one and a corpse. `EnemyBrain.SimTick` returns
            // early in all three cases, so a step placed after `base.SimTick` would freeze a dying
            // zebra mid-fade and leave a corpse at 5 % opacity. Placing it first is what makes the
            // reveal-on-death (`sost > 1 → shine = 100`) actually happen.
            StepZebraCloak();

            // Release last tick's triggers before the state machine runs. AS3's `attack()` is called
            // once per frame and decides from scratch whether `currentWeapon.attack()` happens, so a
            // frame in which no branch fires is a frame with the trigger up.
            //
            // This has to PUSH the release, not merely clear a local flag. `EnemyWeaponMount` latches
            // `_firing` until told otherwise, and `base.SimTick` ends with `TickWeaponMounts` — so a unit
            // that stops attacking (target lost, state drops to Alert/Patrol) would otherwise leave the
            // trigger held forever and keep shooting while it walks away. The attack arms re-hold within
            // the same tick, before the mount is advanced.
            //
            // It stays OUTSIDE the freeze guard below on purpose: a frozen shooter must stop firing, and
            // this is the line that says so.
            _weapon.ReleaseTriggers();

            // AS3's `levit` reaction sits at the top of `control()`, before the freeze gate
            // (`UnitRaider.as:633-642`). It runs outside the timers' freeze guard on purpose.
            StepLevitationWake();

            // `if(this.emit_t > 0) --this.emit_t;` (`UnitRaider.as:650-653`) — after the stun/levit
            // block and before the `controlOn` and `enemyAct` gates, so the vortex cooldown keeps
            // draining during a control-off / freeze exactly as the oracle's does.
            if (_emitCooldownTicks > 0) _emitCooldownTicks--;

            // ── AS3's freeze gate, and where it sits relative to these decrements ──────────────────
            //
            // `UnitRaider.control()` checks `World.w.enemyAct <= 0` at :680 and returns at :684. The
            // `aiLaz`/`aiJump`/`aiTCh` decrements are the lines AFTER it (:686-697). So a frozen
            // shooter's cadence timers stop advancing, and un-freezing resumes the tick phase where it
            // left off rather than restarting it.
            //
            // `base.SimTick` has the same gate and returns early, but a callee returning does not stop
            // this method — so the guard has to be repeated here, or the timers would keep counting
            // down under a freeze and the phase would be wrong on resume.
            if (!EnemyActivity.IsFrozen)
            {
                _jumpCooldownTicks = UnitJumpMath.Tick(_jumpCooldownTicks);
                if (_aiAttackT > 0) _aiAttackT--;
                if (_aiTCh > 0) _aiTCh--;

                // AS3's own site is `if(enemyAct > 1 && aiTCh % 10 == 1) --aiSpok;` — the
                // `enemyAct > 1` half is `EnemyActivity.RunsCadence`, which at every value the console
                // can write (3 or 0) is the same test as the `IsFrozen` guard this block is already
                // inside. Written once rather than twice; see `EnemyActivity.CadenceFloor`.
                if (_aiSpok > 0 && tickIndex % 10 == 0) _aiSpok--;
            }

            // ── AS3 `if(!this.controlOn) return;` (`UnitRaider.as:676-679`) ───────────────────────
            //
            // The early return sits after the facing/turn bookkeeping (`t_turn`/`dexter`, `:655-675`)
            // and before the freeze gate, the `aiLaz`/`aiJump`/`aiTCh` decrements, `findCel()` and the
            // whole state/`attack()` body (`:680-1452`). `Unit.run()` (physics), `actions()`,
            // `animate()` and `damage()` are separate Unit methods and keep running: the unit's own
            // `UnitController` step still integrates physics, the timers above still ticked, and a
            // corpse still animates through the dead branch of `base.SimTick`. What is skipped is the
            // decision half — perception, the state machine and every attack arm.
            if (ShooterController != null && !ShooterController.ControlOn)
            {
                if (_controller == null || !_controller.IsAlive)
                {
                    base.SimTick(tickIndex);
                }
                else
                {
                    _weapon.ReleaseTriggers();
                    UpdateAnimation();
                }
                return;
            }

            // ── overLook → the sensors' cone switch, BEFORE the sensors run ────────────────────────
            //
            // `findCel()` is called at `UnitRaider.as:794`, which is ~380 lines ABOVE the state bodies
            // that write `overLook` (:1074, :1078, :1178) — so in the oracle a frame's sighting uses the
            // PREVIOUS frame's flag. Latching from `_familyState` here, before `base.SimTick` runs
            // `Evaluate`, reproduces that ordering exactly rather than approximately.
            //
            // Without this the flag stayed false for every raider in every state, so the facing cone
            // applied during a chase: the player steps behind the shooter and `TargetUnit` goes null on
            // that tick, leaving `ChaseLastKnownPosition` to walk to a stale point. The oracle's chasing
            // raider tracks through 360° (`look(target, true)` drops the behind-gate at `:4598`).
            bool? overLook = ArmedShooterStateMath.OverLookForFamilyState(_familyState);
            if (overLook.HasValue)
            {
                _overLook = overLook.Value;
            }

            _sensors.Omnidirectional = _overLook;

            // ── The 1× / 1.5× sight-range switch, BEFORE the sensors run ──────────────────────────
            //
            // `vision = (aiSpok == 0 ? 1 : 1.5) * visionMult` (`UnitRaider.as:999-1008`). It sits here
            // for the same reason `overLook` does: the value the sensor reads must be this tick's
            // awareness, and the sighting it may produce must use the sharpened range — an alerted
            // raider is supposed to see 50 % farther *while looking*, not from the following frame.
            // See ApplyAwarenessVision for why it is a recompute rather than a multiply.
            ApplyAwarenessVision();

            base.SimTick(tickIndex);

            // ── AS3 `findCel()`'s re-arm: `if(celUnit) { this.replic("attack"); aiSpok = maxSpok + 10; }` ──
            //
            // `_aiSpok` was declared, read by `TickIdle` and by the state-4 gate below, and **written by
            // nothing but `Alarma`** — so it started at 0 and only ever drained. Two consequences, both
            // reported as behaviour: `TickIdle`'s `_aiSpok >= _maxSpok` promotion was unreachable, and
            // the ranged raider's hold state (`aiSpok >= maxSpok + 8`) could never be entered at all.
            //
            // In the oracle the value is re-armed on **every visible frame** — `findCel()` runs inside the
            // `aiTCh % 10 == 1` block, and its `if(celUnit)` arm assigns `maxSpok + 10` — so while the
            // player is in sight `aiSpok` sits pinned at its maximum and the hold gate is permanently
            // open. When sight breaks it drains at one per ten ticks, which is what closes the gate.
            //
            // `TargetUnit != null` is the port's `celUnit`: `EnemySensors.Evaluate` nulls it on the first
            // obscured tick and leaves it set only on a sighting commit. Gated on the freeze for the same
            // reason the oracle's site is inside `enemyAct > 1`.
            if (!EnemyActivity.IsFrozen && _blackboard.TargetUnit != null)
            {
                _aiSpok = _maxSpok + 10;

                // `if(celUnit == World.w.gg) this.aiVKurse = true;` (`UnitRaider.as:835-838`) — the
                // latch every `vse`/`find` bark is gated on. Set from the committed target, so a raider
                // that only ever fought a pet never "personally" blames the player.
                if (_blackboard.TargetUnit.IsPlayer) _aiVKurse = true;

                // `findCel()`'s committed-target arm (`UnitRaider.as:821-824`):
                //     else { this.replic("attack"); aiSpok = maxSpok + 10; … }
                // i.e. a unit that is ALREADY engaged shouts again while it can still see the player.
                // `aiState > 1` is `_familyState > 1`, and the latch is last tick's value because
                // `findCel` runs before the state bodies in the oracle too. The cooldown inside
                // `TryReplic` is what keeps this from being a line per frame.
                if (_familyState > 1)
                {
                    _controller.TryReplic(ReplicKind.Attack);

                    // `findCel()`'s committed-target arm (`UnitRaider.as:824-827`):
                    // `if(this.kol_emit > 0 && this.emit_t <= 0) this.emit();`. The cooldown makes
                    // this idempotent across ticks and across the state-5 expiry below.
                    TryEmitVortex();
                }
            }

            // ── `findCel()`'s MISSING-target arm (`UnitRaider.as:845-867`) ─────────────────────────
            //
            // The oracle's else-branch of `if(findCel())`, and the only place these three barks live:
            //
            //     if(aiVKurse && aiSpok < maxSpok && aiSpok > 0)                       this.replic("find");
            //     else if(aiSpok < 15 && aiSpok > 0) {
            //         aiSpok = 0;
            //         if(isrnd()) this.replic(hp >= maxhp ? "nope" : "dont");
            //     }
            //
            // `find` is the "where did she go" line of a raider that has actually met the player; the
            // pair `nope`/`dont` is the give-up line, chosen by whether it is still at full health —
            // `nope` for an untouched raider ("not her"), `dont` for a bloodied one, which is the same
            // distinction the oracle makes with one ternary.
            //
            // Both are inside the eleven-tick `aiTCh % 10 == 1` gate in the oracle (the draw that
            // decrements `aiSpok` sits in the same block), so this uses that phase rather than a new
            // cadence. `TryReplic`'s cooldown is what prevents a line per eligible tick.
            if (!EnemyActivity.IsFrozen && _blackboard.TargetUnit == null && _aiSpok > 0 &&
                _aiTCh % 10 == 1)
            {
                if (_aiVKurse && _aiSpok < _maxSpok)
                {
                    _controller.TryReplic(ReplicKind.Find);
                }
                else if (_aiSpok < 15)
                {
                    // `aiSpok = 0;` — the search ends here rather than at the next decrement.
                    _aiSpok = 0;

                    if (UnityEngine.Random.value < 0.5f)
                    {
                        bool untouched = _controller.CurrentHealth >= _controller.MaxHealth;
                        _controller.TryReplic(untouched ? ReplicKind.Nope : ReplicKind.Dont);
                    }
                }
            }

            // The secondary's countdown is NOT ticked here. `base.SimTick` ends in `TickWeapons`, which
            // advances every mount — so a trigger set after it would be released at the top of the next
            // tick before any mount ever saw it. `TickWeapons` below is where it runs.

            // AS3 `UnitRaider.control()` runs the flyer block (`:938`, `:955-980`) before the state
            // machine's own movement, so this tick's steering reads a flight state decided this tick.
            // `IsFlying` reaches the motor's gravity pass on the following step — which is the oracle's
            // own ordering, since `forces()` runs before `control()`.
            _locomotion.TickFlight();

            // `currentWeapon.rot` is rewritten from `celX`/`celY` on every frame of `control()`
            // (`:663-667`), including the frames the trigger is up. Publishing it here — after the
            // sensors and the state machine have run, so the goal is this tick's — is what makes the
            // gun track a moving player instead of snapping to the facing between shots.
            _weapon.TickAim();

            if (_locomotion.IsFlying)
            {
                // A flying unit has no platform to drop through and no jump to make. The release is
                // asserted rather than merely skipped: `SetDropThroughPlatforms` is a level, so not
                // calling it would leave the last ground-side answer latched.
                SetDropThroughPlatforms(false);
            }
            else
            {
                _locomotion.TickDropThrough();
                _locomotion.TickJump(tickIndex);
            }
        }

        /// <summary>
        /// Decide this tick's secondary trigger <b>before</b> the mounts are advanced, then let the base
        /// advance them.
        /// </summary>
        /// <remarks>
        /// <para><b>Why this override exists.</b> The secondary countdown used to run after
        /// <c>base.SimTick</c>, which ends in <c>TickWeapons</c>. The sequence was therefore: release the
        /// secondary at the top of tick N, advance every mount with the trigger up, set the trigger at
        /// the tail of tick N — and then release it again at the top of tick N+1 <i>before</i> any mount
        /// could consume it. The trigger was never true while a mount ticked, so <c>mercgr</c>,
        /// <c>robomlau</c> and <c>robogas</c> never fired at all. Nothing threw and nothing logged.</para>
        ///
        /// <para><b>Why here and not before <c>base.SimTick</c>.</b> The countdown reads
        /// <c>_familyState</c>, which the state machine inside <c>base.SimTick</c> decides. Sitting
        /// on the <c>TickWeapons</c> seam keeps that read <i>this</i> tick's — the same tick the mount
        /// consumes — which is the oracle's ordering: <c>attack()</c> runs from the state machine's combat
        /// arms and the weapon's own step follows in the same frame.</para>
        /// </remarks>
        protected override void TickWeapons()
        {
            _weapon.TickSecondary();
            base.TickWeapons();
        }

        /// <summary>
        /// The flight goal in <b>world pixels</b> — AS3 <c>celX</c>/<c>celY</c>, which
        /// <c>setCel</c> rewrites every frame (<c>Unit.as:4703-4733</c>: the target's centre while it is
        /// committed, the last committed point otherwise).
        /// </summary>
        /// <remarks>
        /// <para><b>Why the blackboard's cached deltas cannot be used for this.</b>
        /// <c>TargetDeltaX/Y</c> and <c>TargetDistance</c> are written on exactly one branch of
        /// <c>EnemySensors.Evaluate</c> — the sighting commit (<c>EnemySensors.cs:695-700</c>). They
        /// are frozen the moment line of sight breaks, and a sound-only commit never writes them at
        /// all, so they stay at their <c>Reset</c> values of <c>0</c>. A flyer steering on them either
        /// thrusts along a stale vector or thrusts at nothing: it hovers, bobs, and never closes.</para>
        ///
        /// <para><b>One recorded approximation.</b> <c>LastKnownTargetPosition</c> is stored at the
        /// target's <i>feet</i> (<c>EnemySensors.cs:697</c>) while the oracle's <c>celY</c> is its
        /// centre, so a flyer heading for a remembered position aims half a body low. It is not
        /// corrected here because the same field drives the walkers' jump height
        /// (<c>UnitJumpMath.ShouldJump</c>) and the F3 overlay, where the feet are the right point.</para>
        ///
        /// <para><b>On the brain, not in a module, because both modules steer by it.</b> The
        /// locomotion module thrusts toward this point and the weapon module points the barrel at it;
        /// it is blackboard interpretation, the same per-unit concern as the ladder itself.</para>
        /// </remarks>
        /// <param name="goalPx">The goal, in world pixels.</param>
        /// <param name="isLiveTarget">
        /// <c>true</c> when the goal is the currently committed target — the oracle's
        /// <c>celUnit != null</c>, which is the gate on the hover branch.
        /// </param>
        protected bool TryResolveCelPixels(out Vector2 goalPx, out bool isLiveTarget)
        {
            isLiveTarget = false;

            if (_blackboard.TargetUnit != null)
            {
                goalPx = EnemySensors.GetUnitCenterPixels(_blackboard.TargetUnit);
                isLiveTarget = true;
                return true;
            }

            // A sound-only commit is `setCel(null, X + rand*200 - 100, Y + rand*200 - 100)`
            // (`Unit.as:4683-4686`) — a GOAL, with `celUnit` deliberately left null. Without this arm a
            // griffin that was only ever alerted by a gunshot has no goal at all and hovers where it
            // stands; the walkers get this from `EnemyBrain.TickAlert`, which a flyer never reaches
            // because its own movement ladder runs after the state machine.
            if (_blackboard.HasHeardNoise)
            {
                goalPx = _blackboard.LastHeardNoisePosition;
                return true;
            }

            if (_blackboard.HasLastKnownTargetPosition)
            {
                goalPx = _blackboard.LastKnownTargetPosition;
                return true;
            }

            goalPx = Vector2.zero;
            return false;
        }

        /// <summary>
        /// <c>areaTestTip = "raider"</c> (<c>UnitRaider.as:494</c>, <c>:709</c>) — the tag an
        /// <c>Area</c> created with <c>tip = "raider"</c> tests for (<c>Area.as:322</c>,
        /// <c>Interact.as:584</c>). Set when an alarm or a state-5 expiry commits this unit to the
        /// chase, cleared again when its awareness drains (<c>:737</c>).
        /// </summary>
        public const string RaiderAreaTip = "raider";

        /// <summary>
        /// <c>budilo(2000)</c> — the radius used instead of the default 500 when the family sets
        /// <c>allLink</c> (<c>UnitRaider.as:747-755</c>). Only <c>UnitEncl.as:24</c> and
        /// <c>UnitRanger.as:23</c> set it, in their constructors; every other ArmedShooter shouts at
        /// <see cref="NoiseMath.DefaultAlarmRadius"/>.
        /// </summary>
        const float AllLinkShoutRadius = 2000f;

        /// <summary>
        /// The radius this unit's periodic in-combat shout carries — <c>this.allLink ? 2000 : 500</c>
        /// (<c>UnitRaider.as:747-755</c>).
        /// </summary>
        protected float ShoutRadius =>
            string.Equals(_familyId, "encl", StringComparison.Ordinal) ||
            string.Equals(_familyId, "ranger", StringComparison.Ordinal)
                ? AllLinkShoutRadius
                : NoiseMath.DefaultAlarmRadius;

        /// <summary>
        /// AS3 <c>UnitRaider.alarma(param1, param2)</c> (<c>UnitRaider.as:486-501</c>) — the raider's
        /// alarm: a full-awareness promotion straight into the chase, with a stagger and an area tag.
        /// </summary>
        /// <remarks>
        /// <para><b>The oracle, verbatim:</b></para>
        /// <code>
        /// if(sost == 1 &amp;&amp; aiState &lt;= 1) {
        ///    super.alarma(param1, param2);          // oduplenie = 0; setCel(null, x, y) if given
        ///    aiSpok = maxSpok + 10;
        ///    aiState = 3;
        ///    shok = Math.floor(Math.random() * 15 + 5);
        ///    areaTestTip = "raider";
        ///    if(!plusObservOk) { observ += plusObserv; plusObservOk = true; }
        /// }
        /// </code>
        ///
        /// <para><b>What the port was missing, and what each omission did.</b> (1) <c>aiSpok</c> was
        /// armed but <c>AlertTimerTicks</c> — the field <c>ChaseBudgetExhausted</c> actually reads —
        /// was not, so an alarmed or wave-spawned raider entered <c>CombatChase</c> and bailed out to
        /// <c>Alert</c> on its very first tick: exactly the "the alarm didn't wake him up" report.
        /// (2) There was no <c>sost == 1</c> guard, so a corpse could be promoted. (3) No
        /// <c>areaTestTip</c>, so no <c>tip = "raider"</c> Area ever fired (RAID-27). (4) The
        /// <c>aiState &lt;= 1</c> gate was absent, so every repeat shout re-armed the budget and a
        /// shouted room could never settle.</para>
        ///
        /// <para><b>Why <c>base.Alarma</c> is deliberately NOT called.</b> The base implementation
        /// routes through <see cref="EnemyBrain.OnDamaged"/>, and this class overrides that to shout
        /// (<c>UnitRaider.damage():1457-1464</c>). Calling it here would mean "a neighbour shouted, so
        /// I shout", and because the promotion below has not run yet the receiver's
        /// <c>_familyState</c> would still be 0 — so two raiders would bounce <c>Alarma</c> between
        /// them until the stack overflowed. The oracle's <c>super.alarma()</c> does far less than the
        /// port's base method anyway: it resets <c>oduplenie</c> (not modelled) and sets
        /// <c>celX/celY</c>, which is the goal write below.</para>
        /// </remarks>
        public override void Alarma(float sourceX = -1f, float sourceY = -1f)
        {
            // `sost == 1` — a corpse is not startled. Without this the alarm path could resurrect a
            // brain into a state whose every exit is a movement command.
            if (_controller == null || !_controller.IsAlive) return;

            // `super.alarma()`'s first statement — `oduplenie = 0` (`Unit.as:4264`). A shout provokes
            // the unit out of its spawn grace, which is what stops the socks disguise from surviving a
            // room alarm. `EnemyBrain.Alarma` reaches this through `OnDamaged`; this override does not
            // call it (see below), so the clear has to be repeated here.
            _blackboard.AggroGraceTicks = 0;

            // `aiState <= 1` — Idle or Patrol only. A unit already searching (5), chasing (3), holding
            // (4) or charging (8) keeps the budget it has; re-arming it on every neighbour's shout is
            // how a room stays permanently awake.
            if (_familyState > 1) return;

            // `super.alarma`'s `if(param1 > 0 && param2 > 0 && celUnit == null) setCel(null,x,y)`.
            // The port's `celX`/`celY` are `LastKnownTargetPosition`, and the heard latch is the goal
            // `TickAlert` reads first — so both are written, together, which is the invariant
            // `EnemyBrain.ShareTarget` documents for the same pair of fields.
            if (sourceX > 0f && sourceY > 0f && _blackboard.TargetUnit == null)
            {
                Vector2 sourcePx = new Vector2(sourceX, sourceY);
                _blackboard.LastKnownTargetPosition = sourcePx;
                _blackboard.HasLastKnownTargetPosition = true;
                _blackboard.LastHeardNoisePosition = sourcePx;
                _blackboard.HasHeardNoise = true;
            }

            _aiSpok = _maxSpok + 10;

            // The arming that makes the promotion stick: `aiSpok = maxSpok + 10` is 400 ticks, one
            // step above `ChaseThresholdTicks` (300), so `ChaseBudgetExhausted` stays false for 100
            // ticks of full-speed pursuit even with the target out of sight.
            _blackboard.AlertTimerTicks = EnemyAwarenessMath.FullAwarenessTicks;

            // Step OFF Idle/Patrol first, and the step is load-bearing. `EnemyBrain.SetState`'s
            // `CombatChase` arm shouts (`Budilo`) whenever it is entered from Idle/Patrol — the port's
            // "acquired a target" convention, which the oracle expresses with an explicit
            // `budilo()` in `control()` rather than inside `alarma()`. Entering the chase directly
            // from here would make a shout re-shout, and two idle raiders would keep waking each
            // other; going through Alert first is the same one-line suppression
            // `ZombieBrain.Alarma`/`AlicornBrain.Alarma` get for free from `base.Alarma`'s
            // Alert transition, without this class's `OnDamaged` detour (which would itself shout).
            SetState(EnemyAIState.Alert);

            _familyState = 3;
            SetState(EnemyAIState.CombatChase);

            // `shok = Math.floor(Math.random() * 15 + 5)` — 5..19, ASSIGNED (the stagger is a fresh
            // draw, not a raise). This has to be written here rather than left to `SetState`, because
            // the Idle/Patrol arm inside it is the only writer and the transition above deliberately
            // goes through Alert. Same trap, same reason, as `ZombieBrain.Alarma`.
            _blackboard.ShockTimerTicks =
                StaggerMath.AlarmTicks(UnityEngine.Random.Range(0, StaggerMath.AlarmRollRange));

            // `areaTestTip = "raider"` — RAID-27. Cleared by TickIdle/TickPatrol once the awareness
            // budget is back to zero (`UnitRaider.as:737`), so a calm raider no longer satisfies a
            // raider-typed Area.
            _controller.AreaTestTip = RaiderAreaTip;
        }

        /// <summary>
        /// AS3 <c>UnitRaider.damage()</c> (<c>UnitRaider.as:1455-1466</c>) — <b>the first hit wakes the
        /// neighbourhood.</b>
        /// </summary>
        /// <remarks>
        /// <para>The oracle, verbatim:</para>
        /// <code>
        /// this.scrAlarmOn = false;
        /// if(sost == 1)            // alive
        ///    if(aiState &lt;= 1)     // idle or patrolling — not yet searching or fighting
        ///       budilo();         // 500 px, ear-gated, ±125 px smear
        /// </code>
        ///
        /// <para><b>Why this is the important half of RAID-08.</b> A player could previously shoot a
        /// patrolling raider and its three friends would keep walking their patrol routes; the room
        /// only reacted if the noise of the shot itself happened to be audible, which
        /// <c>makeNoise</c> spreads widely but which every wall attenuates. The oracle's answer is a
        /// deliberate shout on the <i>first</i> damage, before it knows where the shot came from.</para>
        ///
        /// <para><b>Gated on the family ladder, not the AI state enum.</b> <c>aiState &lt;= 1</c> is
        /// Idle/Patrol; the port's <c>_familyState</c> is the field that carries the oracle's
        /// numbering, while <c>_currentState == Alert</c> also covers the state-5 hesitation — a
        /// raider that has already spotted the player and is deciding does not need a second wake-up.
        /// It is the same gate <see cref="Alarma"/> uses, so a shot and a shout cannot disagree about
        /// who is unaware.</para>
        ///
        /// <para><b>Before <c>base.OnDamaged</c>, in the oracle's order</b> — <c>budilo()</c> is the
        /// first statement of the override, ahead of <c>super.damage()</c>. The base then raises the
        /// 90-tick local alarm and, for an idle/patrolling unit, moves it to <c>Alert</c>, which is
        /// the port's shared "something hurt me" response; the shout is the family's addition.</para>
        /// </remarks>
        public override void OnDamaged(float amount, Vector2 damageSourcePx)
        {
            // `this.scrAlarmOn = false;` (`UnitRaider.as:1457`) — a hit before the first sighting
            // spends the one-shot authored alarm script, so the story beat cannot play after combat.
            _scrAlarmOn = false;

            // `if(sost == 1) if(aiState <= 1) budilo();`
            if (_controller != null && _controller.IsAlive && _familyState <= 1)
            {
                Budilo(ShoutRadius);
            }

            base.OnDamaged(amount, damageSourcePx);
        }

        protected override void TickIdle(int tickIndex)
        {
            _familyState = 0;

            // `if(aiSpok == 0) { … areaTestTip = ""; }` (`UnitRaider.as:723-738`) — the calm re-roll
            // clears the raider Area tag. Gated on the awareness counter rather than cleared
            // unconditionally, because this tick also runs for a unit that still has a budget and has
            // merely wandered back into Idle: the oracle only drops the tag on the branch that zeroes
            // `aiSpok`. See RaiderAreaTip.
            if (_aiSpok <= 0) _controller.AreaTestTip = string.Empty;

            // `UnitRaider.as:1060` / `:1079` — `if(!this.quiet && isrnd(0.001)) this.replic("neutral");`
            // The `quiet` test belongs here and not inside `TryReplic`: it mutes the idle roll only, so
            // a pinned sniper placement still shouts when it engages and still gets a death rattle.
            if (!_controller.PlacementIsQuiet && UnityEngine.Random.value < 0.001f)
            {
                _controller.TryReplic(ReplicKind.Neutral);
            }

            if (_aiSpok >= _maxSpok && _blackboard.TargetUnit != null)
            {
                _familyState = 3;
                SetState(EnemyAIState.CombatChase);
                return;
            }

            if (_aiTCh <= 0)
            {
                _aiTCh = UnityEngine.Random.Range(40, 90);

                // AS3 `UnitRaider.control()` :725-742 — the wander decision is gated on `stroll`:
                //     if(this.stroll) aiState = Math.floor(Math.random() * 2);
                //     else            aiState = 0;
                // so a pinned raider rolls nothing and stands. The dice are still consumed when it is
                // pinned, deliberately: skipping the `Random.value` call would shift the shared stream and
                // change every other unit's rolls for the rest of the room.
                if (!StaysPut && UnityEngine.Random.value < 0.5f)
                {
                    SetState(EnemyAIState.Patrol);
                    return;
                }
            }

            if (_blackboard.HasLineOfSight && _blackboard.TargetUnit != null)
            {
                // Spotted deciding state — `aiTCh = floor(rand*20 + tupizna)` for a ranged attacker,
                // `… + tupizna/4` for a melee one (`UnitRaider.as:810-821`).
                _familyState = 5;
                _aiTCh = ArmedShooterStateMath.SpottedDelayTicks(
                    _tupizna, _attackerType, UnityEngine.Random.Range(0, ArmedShooterStateMath.SpottedRollRange));
                SetState(EnemyAIState.Alert);
                return;
            }

            if (_blackboard.HasHeardNoise)
            {
                // `findCel()`'s heard-only arm (`UnitRaider.as:826-829`): `replic("ear")` with the
                // budget left one short, so hearing something can never promote into the chase. The
                // port has that invariant in `EnemyAwarenessMath.SoundOnlyAwarenessTicks`; the bark is
                // placed here, at the one-shot transition, rather than per tick — a noise event is a
                // single event, and `TryReplic`'s cooldown would otherwise turn it into a monologue.
                _controller.TryReplic(ReplicKind.Ear);
                SetState(EnemyAIState.Alert);
                return;
            }

            StopMovement();
        }

        protected override void TickPatrol(int tickIndex)
        {
            _familyState = 1;

            // The same `aiSpok == 0` clear as TickIdle — AS3 has one branch for both calm states
            // (`:729-737` picks `aiState` 0 or 1 and then clears the tag). See RaiderAreaTip.
            if (_aiSpok <= 0) _controller.AreaTestTip = string.Empty;

            // `UnitRaider.as:1079` — the same 0.1 % idle roll in the walk state. Two call sites, one
            // condition: the oracle duplicates the line in both state bodies rather than sharing it.
            if (!_controller.PlacementIsQuiet && UnityEngine.Random.value < 0.001f)
            {
                _controller.TryReplic(ReplicKind.Neutral);
            }

            if (_blackboard.HasLineOfSight && _blackboard.TargetUnit != null)
            {
                _familyState = 5;
                _aiTCh = ArmedShooterStateMath.SpottedDelayTicks(
                    _tupizna, _attackerType, UnityEngine.Random.Range(0, ArmedShooterStateMath.SpottedRollRange));
                SetState(EnemyAIState.Alert);
                return;
            }

            if (_blackboard.HasHeardNoise)
            {
                _controller.TryReplic(ReplicKind.Ear);
                SetState(EnemyAIState.Alert);
                return;
            }

            if (_aiTCh <= 0)
            {
                _aiTCh = UnityEngine.Random.Range(40, 90);
                SetState(EnemyAIState.Idle);
                return;
            }

            HandleLedgeAhead(tickIndex);
            float speed = _isWalker ? 2.5f : _walkSpeed;
            MoveHorizontal((_controller != null && _controller.FacingDirection < 0 ? -1f : 1f) * speed);
        }

        /// <summary>
        /// AS3 <c>UnitRaider.control()</c>'s <c>aiState == 2</c> arm — <b>the same body as the chase</b>
        /// (<c>:1176-1416</c>), plus the spotted-delay state 5 (<c>:698-715</c>) that lives in this port
        /// on the Alert state.
        /// </summary>
        /// <remarks>
        /// <para><b>Why this is an override rather than a call to the base.</b> The oracle's state 2
        /// and state 3 share one branch: the 15-tick direction latch, the jump request, the wall turn,
        /// the lip hop and the speed ladder are one body for both. The base
        /// <see cref="EnemyBrain.TickAlert"/> is the zombie's search — it re-derives the direction from
        /// the goal every tick, has no obstacle reaction at all, and moves at
        /// <c>_alertSpeed</c>, which for a raider used to be <c>0.6 × run</c>. That is RAID-16: an
        /// alerted raider searched 40 % slower than the oracle, walked into every wall between itself
        /// and the noise, and — because the base clears the noise latch on arrival — forgot the sound
        /// it was investigating.</para>
        ///
        /// <para><b>What is shared with <see cref="TickCombatChase"/> and what is not.</b> Shared: the
        /// latch discipline (<c>if (_aiTCh % 15 == 1)</c> re-assert from <c>celDX</c>, 100 px dead zone,
        /// the <c>durak</c> odds) and <see cref="ArmedShooterLocomotionModule.HandleChaseObstacles"/>.
        /// Not shared: the re-roll (state 2 never chooses a new state), the attack, and the ranged
        /// facing rule — <c>tstor = celDX &gt; 0 ? 1 : -1</c> is gated on <c>aiState == 3</c>
        /// (<c>:1038-1040</c>), so in state 2 every class faces where it walks.</para>
        ///
        /// <para><b><c>TickJump</c> is not called here.</b> It already runs every tick from
        /// <see cref="SimTick"/>, and its own gate lists <c>FamilyState == 2</c> — so the oracle's
        /// <c>aiTCh % 2 == 1</c> overhead jump (which lives at the top of the shared 2/3/6/8 body,
        /// <c>:1179-1182</c>) is reached while searching without a second draw per tick.</para>
        /// </remarks>
        protected override void TickAlert(int tickIndex)
        {
            // ── The spotted decision (`aiState == 5`, :698-715) ───────────────────────────────────
            if (_familyState == 5)
            {
                // Drop the movement commit. AS3 seeds `aiNapr` from `storona` in the constructor and never
                // clears it, so it survives a whole patrol — but the port has no constructor to seed from and
                // a stale commit from a chase that ended forty seconds ago would send a freshly alarmed
                // raider the wrong way until its first `aiTCh % 15` re-assert. Clearing it here makes the
                // chase's own `if (_aiNapr == 0)` arm point the unit at the target on the tick it commits,
                // which is the same observable answer the oracle reaches on its next re-assert.
                _aiNapr = 0;

                StopMovement();
                if (_aiTCh <= 0)
                {
                    // `if(celUnit)` in `UnitRaider.as:698-715` — a COMMITTED target, not merely a
                    // non-null one. See the identical note in `RobotBrain.TickAlert`: a stale
                    // `TargetUnit` plus a drained budget promoted into a chase that bailed on its
                    // first tick. The `else` arm is the oracle's `else { aiState = 1; }`.
                    if (_blackboard.TargetUnit != null && !ChaseBudgetExhausted)
                    {
                        // `UnitRaider.as:698-715` — the spotted timer expiring with the target still in
                        // sight: `if(celUnit) { this.replic("attack"); aiSpok = maxSpok + 10; … }`. This
                        // is the engagement bark; the ongoing re-shout lives at `findCel`'s re-arm.
                        _controller.TryReplic(ReplicKind.Attack);

                        // `if(this.kol_emit > 0 && this.emit_t <= 0) this.emit();` (`:704-707`) — the
                        // state-5 expiry is the other vortex summon gate (Madfox's signature).
                        TryEmitVortex();

                        _familyState = 3;
                        SetState(EnemyAIState.CombatChase);

                        // `areaTestTip = "raider"` (:709) — the state-5 expiry is the second of the
                        // oracle's two writers, and the one that matters for a raider that spotted the
                        // player without ever hearing an alarm. See RaiderAreaTip.
                        _controller.AreaTestTip = RaiderAreaTip;

                        // `budilo()` (:747-755) — the shout the shooting starts with. The oracle fires it
                        // on the re-roll one tick after this promotion; the port's re-roll only runs
                        // from `TickCombatChase`, so calling it here is the same moment, one tick
                        // earlier, and does not depend on `_aiTCh` being re-armed correctly.
                        Budilo(ShoutRadius);
                    }
                    else
                    {
                        _familyState = 1;
                        SetState(EnemyAIState.Patrol);
                    }
                }
                return;
            }

            // ── `aiState == 2 || 3` — the shared search/approach body ─────────────────────────────
            _familyState = 2;

            // The same promotion gate the base uses: `TargetUnit` (a committed target), line of sight,
            // and a budget that can actually carry a chase. Without the budget half a unit with a
            // stale target would ping-pong Alert↔CombatChase forever — see EnemyBrain.TickAlert.
            if (_blackboard.TargetUnit != null && _blackboard.HasLineOfSight && !ChaseBudgetExhausted)
            {
                SetState(EnemyAIState.CombatChase);
                return;
            }

            // The goal: the committed sound first, then the last sighting — the oracle's `celX/celY`,
            // which is what an alarm set through `alarma`/`setCel` writes. Both latches are read through
            // their `Has…` flags because (0, 0) is a real place on the map.
            Vector2 goalPx;
            bool hasGoal;

            if (_blackboard.HasHeardNoise)
            {
                goalPx = _blackboard.LastHeardNoisePosition;
                hasGoal = true;
            }
            else if (_blackboard.HasLastKnownTargetPosition)
            {
                goalPx = _blackboard.LastKnownTargetPosition;
                hasGoal = true;
            }
            else
            {
                goalPx = Vector2.zero;
                hasGoal = false;
            }

            float dx = goalPx.x - transform.position.x * 100f;
            bool approaching = hasGoal && Mathf.Abs(dx) > ArmedShooterStateMath.AlertArrivalPixels;

            // `if(aiTCh % 15 == 1) if(isrnd(durak ? 0.5 : 0.9)) { if(celDX > 100) aiNapr = 1;
            // if(celDX < -100) aiNapr = -1; }` (:1183-1196) — the same latch the chase uses, so a turn
            // taken at a wall survives the next tick instead of being undone by the live delta. The
            // roll is consumed unconditionally, even without a goal, so this tick's draw cannot shift
            // the shared stream relative to a chase tick.
            if (_aiTCh % 15 == 1)
            {
                float directionRoll = UnityEngine.Random.value;
                if (directionRoll < (_durak ? 0.5f : 0.9f))
                {
                    if (dx > 100f) _aiNapr = 1;
                    else if (dx < -100f) _aiNapr = -1;
                }
            }

            if (approaching)
            {
                if (_aiNapr == 0)
                {
                    // Nothing latched yet (a freshly spawned unit): point it at the goal once, exactly
                    // as the chase does.
                    _aiNapr = dx >= 0f ? 1 : -1;
                }

                // `tstor` aliases `aiNapr` in state 2 — the ranged class's face-the-target rule is
                // gated on `aiState == 3` (:1038-1040), so a searching rifleman walks and looks the
                // same way until it commits.
                ApplyFacing(_aiNapr);

                int moveDir = _aiNapr;

                // The oracle's `stay` gate: no ledge hop and no wall reaction in the air. A flyer has
                // no platform to turn at and no wall it cannot cross.
                if (!_locomotion.IsFlying)
                {
                    moveDir = _locomotion.HandleChaseObstacles(moveDir);
                }

                float speed = ArmedShooterStateMath.SpeedFor(
                    _locomotion.IsFlying,
                    _durak,
                    _attackerType,
                    aware: _aiSpok >= _maxSpok,
                    aiAttack: false,
                    ArmedShooterStateMath.Alert,
                    _walkSpeed,
                    _runSpeed);
                MoveHorizontal(moveDir * speed);
            }
            else
            {
                // Arrived (or nothing to walk to): the search is over. Dropping the heard latch here is
                // the port's half of `celUnit = null` on leaving state 2/3 — without it a unit that
                // cannot reach the position (a noise across an unjumpable gap) stays Alert forever.
                _blackboard.HasHeardNoise = false;
                StopMovement();
            }

            // `aiSpok`'s drain is what ends a search, and the state timer is the backstop for a sound
            // that has already been cleared. Same order as the base: the budget must be at zero before
            // the timer is even decremented.
            if (_blackboard.AlertTimerTicks <= 0 && --_blackboard.StateTimerTicks <= 0)
            {
                SetState(EnemyAIState.Idle);
            }
        }

        /// <summary>
        /// AS3 <c>UnitRaider.control()</c>'s combat arm — the state bodies at <c>:1174-1416</c> (states
        /// 2/3/6/8), <c>:1418-1428</c> (state 4) and <c>:1430-1434</c> (state 7), plus the <b>re-roll</b>
        /// that chooses between them at <c>:746-780</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>What was wrong with the previous body, in one sentence: it re-decided the state from
        /// the current distance on every tick, and the oracle only re-decides when <c>aiTCh</c> drains.</b>
        /// The consequences were exactly the three reported symptoms:</para>
        /// <list type="bullet">
        /// <item><description><b>Parked in state 4.</b> <c>_attackerType == 2 &amp;&amp; dist &lt;= aiDist
        /// &amp;&amp; dist &gt;= 80</c> is true for the whole engagement of a ranged raider, so it stood
        /// still with <c>speed = 0</c> from the moment it entered its own <c>aiDist</c> (1000 px by
        /// default) until the player closed to 80 px. The oracle's state 4 is a <i>cycle</i>: 70 % of
        /// re-rolls choose it, and its body returns to state 3 the moment the target is inside 200 px —
        /// usually with a backwards hop.</description></item>
        /// <item><description><b>No backwards hop.</b> The whole <c>dx = runSpeed * (celDX &gt; 0 ? -1 : 1)
        /// * 2; jump(0.4);</c> tail (<c>:1421-1427</c>) was absent, so the one thing that makes a raider
        /// look agitated in the original — a flinch out of its own stand-off — never happened.</description></item>
        /// <item><description><b>No wall or ledge reaction.</b> The chase never read
        /// <c>WallLeft</c>/<c>WallRight</c> and never ran the lip hop, so a blocked raider pushed at the
        /// geometry until its awareness budget drained.</description></item>
        /// </list>
        ///
        /// <para><b>Direction is a latch, not a per-tick derivation — and that is the fix for "stuck in
        /// geometry".</b> AS3's <c>aiNapr</c> is re-asserted from <c>celDX</c> only every fifteen ticks
        /// and only when the target is more than 100 px away (<c>:1181-1196</c>); between those it
        /// persists, which is what lets a turn at a wall actually <i>take</i>. The port re-derived the
        /// direction from <c>TargetDeltaX</c> every tick, so any turn was undone on the next frame and the
        /// unit walked straight back into the wall.</para>
        /// </remarks>
        protected override void TickCombatChase(int tickIndex)
        {
            // The hunt ends on the awareness budget, not on the sighting. `EnemySensors` nulls
            // `TargetUnit` on the first obscured tick, so the old `TargetUnit == null → Alert` exit
            // made every archetype forget the player the instant line of sight broke. See
            // `EnemyBrain.ChaseBudgetExhausted`.
            if (ChaseBudgetExhausted)
            {
                // `UnitRaider.as:723-728` — `if(aiSpok == 0) { if(this.aiVKurse && aiState > 1)
                // this.replic("vse"); … }`. The budget running out is the port's `aiSpok == 0` and a
                // chase that reaches it is by definition `aiState > 1`, so the guard that matters is
                // `aiVKurse` — "this one personally wronged me", latched when the committed target was
                // the player. Without it every raider in the room announced "she got away", including
                // the ones that had never seen her.
                if (_aiVKurse) _controller.TryReplic(ReplicKind.Vse);

                SetState(EnemyAIState.Alert);
                return;
            }

            if (_blackboard.TargetUnit == null)
            {
                // Still hunting a target it cannot see: keep walking to the last place it was seen,
                // at chase speed, until the budget drains. AS3 `UnitRaider.control()`'s state-3 arm
                // steers on `celX`/`celY` exactly like this.
                ChaseLastKnownPosition(tickIndex);

                // AS3 `UnitRaider.attack()`'s ranged arm has no live-target requirement: the
                // `celUnit == null` 3 % roll (`aiAttackOch == 0`, :1521) and the non-sniper burst
                // cadence (`aiAttackOch > 0 && (!sniper || celUnit)`, :1525) both fire at the
                // last-known cel while the hunt is alive (RAID-09).
                if (_attackerType == 2 && IsTargetInAttackRange())
                {
                    ExecuteAttackAction();
                }
                return;
            }

            float dx = _blackboard.TargetDeltaX;
            float distSq = _blackboard.TargetDistanceSq;

            // ── AS3 `aiState == 7`: `walk = 0; aiNapr = tstor = celX > X ? 1 : -1;` (:1430-1434) ────
            //
            // The oracle's 7 → 8 transition sits in the `aiTCh` chain *before* the general re-roll
            // (`:737-741`), so it is an `else if` of it and must be tested first. Reachable only for a
            // family whose constructor sets `dash` — the zebra alone (`UnitZebra.as:25`); see `_canDash`.
            if (_familyState == ArmedShooterStateMath.DashWindUp)
            {
                StopMovement();
                ApplyFacing(dx >= 0f ? 1 : -1);

                if (_aiTCh <= 0)
                {
                    // `aiState = 8; aiTCh = 35;` (`:716-720`). The wind-up itself was given 20 ticks by
                    // `NextStateTimerTicks`; this is the charge that follows it.
                    _familyState = ArmedShooterStateMath.Charge;
                    _aiTCh = ArmedShooterStateMath.ChargeTicks;
                }

                return;
            }

            // ── The re-roll (`:746-780`) ────────────────────────────────────────────────────────────
            //
            // States 2 and 3 share one body in the oracle (`aiState == 2 || 3 || 6 || 8`), so a unit
            // promoted out of Alert with `_familyState == 2` is already running the chase; only the
            // speed differs, and `_durak` gives both the run speed. Normalise before the re-roll so the
            // state-4 arm cannot be reached with a stale 2.
            if (_familyState < ArmedShooterStateMath.Chase)
            {
                _familyState = ArmedShooterStateMath.Chase;
            }

            if (_aiTCh <= 0)
            {
                ReRollFamilyState(distSq);
            }

            // ── `attackerType == 1` hold band (:988-998) ─────────────────────────────────────────
            //
            //     if(aiState == 3 && celUnit && celDY < 80 && celDY > -80
            //        && |celX-X| < 100 && |celX-X| > 50) aiState = 4;
            //     if(aiState == 4 && !(|celX-X| < 100 && |celX-X| > 50)) aiState = 3;
            //
            // The oracle's check sits *before* the state bodies, so the chosen body runs this frame.
            // Entering re-arms with the melee-hold timer (`NextStateTimerTicks` → 10..19) so a
            // weapon-swing raider/slaver cycles around the sweet spot instead of running through.
            if (_attackerType == 1)
            {
                if (ArmedShooterStateMath.ShouldEnterMeleeHold(
                        _familyState, _blackboard.TargetUnit != null, dx, _blackboard.TargetDeltaY))
                {
                    _familyState = ArmedShooterStateMath.Hold;
                    _aiTCh = ArmedShooterStateMath.NextStateTimerTicks(
                        _familyState, _attackerType,
                        UnityEngine.Random.Range(0, ArmedShooterStateMath.StateTimerRollRange));
                }
                else if (_familyState == ArmedShooterStateMath.Hold
                    && ArmedShooterStateMath.ShouldExitMeleeHold(dx))
                {
                    _familyState = ArmedShooterStateMath.Chase;
                }
            }

            // ── `aiState == 4` (:1418-1428) ─────────────────────────────────────────────────────────
            if (_familyState == ArmedShooterStateMath.Hold)
            {
                TickHoldState(dx, distSq);

                if (_familyState == ArmedShooterStateMath.Hold)
                {
                    // `aiAttack = 1` covers states 3, 4, 6 and 8 (`:1442-1452`), so the hold still fires.
                    if (IsTargetInAttackRange())
                    {
                        ExecuteAttackAction();
                    }
                    return;
                }

                // A ranged hold's back-hop flips to chase after its body ran; do not move again this
                // tick. A melee band exit happens before the state body in the oracle, so it falls
                // through to the chase body below.
                if (_attackerType != 1) return;
            }

            // ── `aiState == 2 || 3 || 6 || 8` (:1174-1416) ──────────────────────────────────────────

            // `if(aiTCh % 15 == 1 && aiState != 6) { if(isrnd(durak ? 0.5 : 0.9)) { if(celDX > 100)
            // aiNapr = tstor = 1; if(celDX < -100) aiNapr = tstor = -1; } }` (:1181-1196).
            //
            // Note the dead zone: a target inside 100 px does not re-assert the direction at all, which
            // is why a raider circling the player does not jitter. The roll is consumed unconditionally
            // so the stream does not shift.
            //
            // **`aiState != 6` is load-bearing**: a fleeing raider's heading was set away from the
            // threat when it entered the state (`:878-885`), and re-asserting it toward the target every
            // fifteen ticks would turn the dive into a stutter in place — it would run at the grenade
            // until the next phase, then away again. The state-6 body therefore never re-latches.
            if (_familyState != ArmedShooterStateMath.Grenade && _aiTCh % 15 == 1)
            {
                float directionRoll = UnityEngine.Random.value;
                if (directionRoll < (_durak ? 0.5f : 0.9f))
                {
                    if (dx > 100f) _aiNapr = 1;
                    else if (dx < -100f) _aiNapr = -1;
                }
            }

            if (_aiNapr == 0)
            {
                // `aiNapr = storona` in the constructor (`:256`). A brain that enters the chase without
                // ever having patrolled has no direction yet; point it at the target once.
                _aiNapr = dx >= 0f ? 1 : -1;
            }

            // Facing. `if(aiState == 3 && weaponKrep == 1 && attackerType == 2) tstor = celDX > 0 ? 1 : -1`
            // (`:1037-1040`) — a ranged raider faces its target even while stepping away from it; every
            // other class aliases `tstor` to `aiNapr`, so it faces where it walks.
            if (_attackerType == 2)
            {
                if (dx > 5f) ApplyFacing(1);
                else if (dx < -5f) ApplyFacing(-1);
            }
            else
            {
                ApplyFacing(_aiNapr);
            }

            float speed = ArmedShooterStateMath.SpeedFor(
                _locomotion.IsFlying,
                _durak,
                _attackerType,
                aware: _aiSpok >= _maxSpok,
                aiAttack: ArmedShooterStateMath.IsAiAttackState(_familyState),
                _familyState,
                _walkSpeed,
                _runSpeed);

            // `if(storona * aiNapr < 0) maxSpeed = walkSpeed;` (`:1041-1044`) — back-pedalling is a
            // walk. Only reachable for the ranged arm above, since everyone else faces `aiNapr`.
            if (_attackerType == 2 && _controller != null && _controller.FacingDirection * _aiNapr < 0)
            {
                speed = _walkSpeed;
            }

            int moveDir = _aiNapr;

            if (speed > 0f)
            {
                // A flyer takes neither the ledge hop nor the wall reaction: there is no ledge to fall
                // off, and a wall is something it flies over.
                if (!_locomotion.IsFlying)
                {
                    moveDir = _locomotion.HandleChaseObstacles(moveDir);
                }

                MoveHorizontal(moveDir * speed);
            }
            else
            {
                StopMovement();
            }

            // Firing / attack
            if (IsTargetInAttackRange())
            {
                ExecuteAttackAction();
            }
        }

        /// <summary>
        /// AS3 <c>UnitRaider.control()</c>'s <c>aiTCh</c>-expiry block (<c>:746-780</c>) — the only place
        /// the chase's state is <i>chosen</i>.
        /// </summary>
        /// <remarks>
        /// <para><b>Three writers, in the oracle's order, and the last one wins:</b></para>
        /// <list type="number">
        /// <item><description><c>if(attackerType == 2 &amp;&amp; aiSpok &gt;= maxSpok + 8 &amp;&amp; dist²
        /// &lt; aiDist²) aiState = isrnd(0.3) ? 3 : 4; else aiState = 3;</c> (<c>:756-763</c>) — the
        /// ranged stand-off, and the reason a raider holds 70 % of its cycles.</description></item>
        /// <item><description><c>if(this.dash &amp;&amp; isrnd(0.3) &amp;&amp; celUnit) aiState = 7;</c>
        /// (<c>:764-767</c>) — dead in the shipped data.</description></item>
        /// <item><description><c>if(!this.moving) aiState = 4;</c> (<c>:768-771</c>) — the pinned sniper
        /// override. It sits <i>after</i> the others so it beats them, and it does not suppress their
        /// rolls.</description></item>
        /// </list>
        ///
        /// <para><b>The cycle is re-armed here and nowhere else.</b> <c>aiTCh = floor(rand*100) + 100</c>
        /// (<c>:772</c>) for the general case, which is what makes the 3↔4 choice a rhythm of 3.3–6.6 s
        /// rather than a per-frame coin flip. `_aiTCh` is decremented in <see cref="SimTick"/> beside the
        /// oracle's own <c>--aiTCh</c>.</para>
        /// </remarks>
        protected virtual void ReRollFamilyState(float distSq)
        {
            // ── The periodic in-combat shout (`:743-755`) ──────────────────────────────────────────
            //
            //     if(aiSpok >= maxSpok) {
            //        if(aiState != 3 && aiState != 4) { if(allLink) budilo(2000); else budilo(); }
            //        … choose 3/4 …
            //     }
            //
            // **The `aiState != 3 && != 4` test can never fail in the oracle**, and the reason is two
            // lines above it: the same block wrote `if(aiSpok > 0) aiState = 2;` before it, so the
            // state being tested is always 2. The port's `_familyState` still holds the PREVIOUS
            // cycle's answer at this point, so transcribing the test literally would silence every
            // raider that was already chasing — i.e. all of them. The equivalent gate is the
            // awareness counter that the oracle branch is keyed on, which is what `_aiSpok >=
            // _maxSpok` already is.
            //
            // Fires once per chase cycle (100..199 ticks) while fully aware, which is the "he keeps
            // calling his friends" behaviour the fight is supposed to have. It sits before the state
            // choice because the oracle shouts before it re-decides.
            if (_aiSpok >= _maxSpok)
            {
                Budilo(ShoutRadius);
            }

            bool mayHold = ArmedShooterStateMath.MayHold(
                _attackerType == 2, _aiSpok, _maxSpok, distSq, _aiDist * _aiDist);

            _familyState = ArmedShooterStateMath.SelectChaseState(mayHold, UnityEngine.Random.value);

            // `this.dash && isrnd(0.3)` — short-circuited in the oracle, so the draw is only taken when
            // the flag is set. Only the zebra sets it (`UnitZebra.as:25`); see `_canDash`.
            if (_canDash && UnityEngine.Random.value < 0.3f)
            {
                _familyState = ArmedShooterStateMath.DashWindUp;
            }

            if (HoldsPosition)
            {
                _familyState = ArmedShooterStateMath.Hold;
            }

            _aiTCh = ArmedShooterStateMath.NextStateTimerTicks(
                _familyState, _attackerType,
                UnityEngine.Random.Range(0, ArmedShooterStateMath.StateTimerRollRange));
        }

        /// <summary>
        /// AS3's <c>aiState == 4</c> body (<c>:1418-1428</c>) — stand, face the target, and flinch
        /// backwards out of the target's reach.
        /// </summary>
        /// <remarks>
        /// <code>
        /// walk = 0;
        /// aiNapr = this.tstor = celX > X ? 1 : -1;
        /// if(this.attackerType == 2 &amp;&amp; celDX * celDX + celDY * celDY &lt; 200 * 200) {
        ///    if(isrnd(0.6)) {
        ///       dx = runSpeed * (celDX &gt; 0 ? -1 : 1) * 2;
        ///       this.jump(0.4);
        ///    }
        ///    aiState = 3;
        /// }
        /// </code>
        ///
        /// <para><b>The <c>aiState = 3</c> is outside the roll, and that is load-bearing.</b> The hold
        /// ends the moment a ranged attacker's target is inside 200 px whether or not the flinch fired —
        /// a port that gated the exit on the roll would leave a raider standing in front of a player it
        /// rolled badly against, for the rest of the cycle.</para>
        ///
        /// <para><b>The reversal is a velocity assignment, not a target speed.</b> The oracle writes
        /// <c>dx = -2 * runSpeed</c> outright, so the unit leaves at twice run speed <i>immediately</i>
        /// and spends the next frames being pulled back by state 3's <c>dx += accel</c>. A target speed
        /// held for one tick would only decelerate the unit and the hop would have no retreat in it at
        /// all — the locomotion module's <c>SetHorizontalVelocity</c> is how the assignment is expressed
        /// through a seam that only offers a target speed.</para>
        /// </remarks>
        protected virtual void TickHoldState(float dx, float distSq)
        {
            // `walk = 0;`
            StopMovement();

            // `aiNapr = this.tstor = celX > X ? 1 : -1;`
            _aiNapr = dx >= 0f ? 1 : -1;
            ApplyFacing(_aiNapr);

            // A melee-weapon attacker leaves the hold the moment |celDX| is outside (50, 100)
            // (`UnitRaider.as:994-997`).
            if (_attackerType == 1)
            {
                if (ArmedShooterStateMath.ShouldExitMeleeHold(dx))
                {
                    _familyState = ArmedShooterStateMath.Chase;
                }
                return;
            }

            if (!ArmedShooterStateMath.ShouldEndHold(_attackerType == 2, distSq)) return;

            if (ArmedShooterStateMath.ShouldBackHop(UnityEngine.Random.value))
            {
                // `dx = runSpeed * (celDX > 0 ? -1 : 1) * 2` — an ASSIGNMENT, not an acceleration, and
                // that difference is the whole flinch. See the locomotion module's
                // `SetHorizontalVelocity`.
                _locomotion.SetHorizontalVelocity(
                    (dx > 0f ? -1f : 1f) * _runSpeed * ArmedShooterStateMath.BackHopSpeedMultiplier);

                _locomotion.JumpScaled(ArmedShooterStateMath.BackHopMagnitude);
            }

            _familyState = ArmedShooterStateMath.Chase;
        }

        /// <summary>
        /// The range test is the weapon module's — it is a function of <c>attackerType</c> and the
        /// held weapon's own numbers, which is exactly the module's half of the split. The brain
        /// keeps the override so the state machine's call sites do not move.
        /// </summary>
        protected override bool IsTargetInAttackRange()
        {
            SyncModules();
            return _weapon.IsTargetInAttackRange();
        }

        /// <summary>
        /// AS3 <c>UnitRaider.attack()</c> (<c>UnitRaider.as:1483-1553</c>) — forwarded to the weapon
        /// module, which owns every attack branch. The brain keeps the override so the state
        /// machine's call sites do not move.
        /// </summary>
        protected override void ExecuteAttackAction()
        {
            SyncModules();
            _weapon.ExecuteAttack();
        }

        /// <summary>
        /// A port of <c>UnitRaider.animate()</c> (<c>UnitRaider.as:400-484</c>) — the family brain for
        /// <c>raider</c>, <c>slaver</c>, <c>zebra</c>, <c>ranger</c>, <c>encl</c>, <c>merc</c> and
        /// <c>necros</c>.
        ///
        /// <para><b>No <c>trup</c> gate on the death arm</b> — <c>grep -c trup UnitRaider.as</c> is 0, so
        /// unlike <c>UnitAnt</c> and <c>UnitMonstrik</c> this arm is always reachable, and every raider
        /// sheet does author <c>die</c>, <c>death</c> and <c>fall</c>.</para>
        /// </summary>
        protected override string ResolveAnimState()
        {
            if (_controller == null) return null;

            if (!_controller.IsAlive)
            {
                // UnitRaider.as:402-422 — `if(stay) { if(animState != "fall") { if(animState == "death")
                // "fall"; else "die"; } } else "death";`.
                //
                // The `animState != "fall"` guard is load-bearing and was missing: a body that is already
                // playing `fall` is left alone. Without it a grounded corpse flipped `fall` back to `die`,
                // restarting the death animation every frame instead of settling.
                if (!_controller.IsGrounded) return "death";
                if (ShowingAnimState("fall")) return "fall";
                return ShowingAnimState("death") ? "fall" : "die";
            }

            // `else if(levit) animState = "derg"` (`UnitRaider.as:456-459`) — a lifted body folds its
            // legs and stops using the grounded walk ladder.
            if (_controller.IsLevitated) return "derg";

            float currentSpeed = Mathf.Abs(_motor != null ? _motor.State.Velocity.x : 0f);

            // `else if(stay)`: dx == 0 or aiState == 7 -> stay; attacking (attackerType 0) or aiState 8
            // -> run; a walker patrolling -> walk; otherwise -> trot.
            if (_controller.IsGrounded)
            {
                // A grounded flyer plays `walk`, never `trot`/`run`: `UnitMerc.animate()`'s `stay`
                // branch is `if(dx == 0) "stay"; else "walk";` with no third option. This is not
                // cosmetic — `merc1..5` author `trot` and `run` with `length: 0`, so the raider mapping
                // below would show an empty clip, i.e. a griffin with no sprite at all while it walks
                // to its hover distance.
                if (_isFlyer)
                {
                    return currentSpeed < 0.1f ? "stay" : "walk";
                }

                if (currentSpeed < 0.1f || _familyState == 7)
                {
                    return "stay";
                }

                if ((_attackerType == 0 && _currentState == EnemyAIState.CombatChase) || _familyState == 8)
                {
                    return "run";
                }

                if (_isWalker && (_familyState <= 1 || _familyState == 4))
                {
                    return "walk";
                }

                return "trot";
            }

            // `else if(this.flyer) { if(isFly) "derg"; else "stay"; }` is `UnitRaider.animate()`'s arm
            // (`:445-455`), and it is NOT the arm the reported units take: `UnitMerc.animate()`
            // (<c>:196-217</c>) and `UnitEncl.animate()` (<c>:157-170</c>) both override it with
            // `else if(isFly || aiPlav || levit) "fly";` — the clip the merc/encl sheets actually
            // author (`<blit id='fly' y='1' len='14' rep='1'/>`). Returning `derg` here, as this arm
            // used to, would have been the raider's answer for a griffin.
            if (_isFlyer && IsFlying)
            {
                return "fly";
            }

            // AS3's remaining arms — `levit` -> `derg`, `isLaz && mostLaz` -> `laz`, `aiPlav` -> `plav` —
            // are not ported: this brain has no levitate, wall-grip or swim state to read, so they have
            // no trigger to hang off. `jump` is the oracle's own final `else` and is what a raider in
            // free fall actually plays.
            return "jump";
        }

        // ── IArmedShooterModuleHost — the explicit surface the two modules command ─────────────────
        //
        // Explicit, so the contract stays the ONLY thing the modules can reach: a future module
        // member cannot quietly lean on a brain helper that is not on the interface, and the
        // fixtures' FakeHost implements exactly this list.

        UnitController IArmedShooterModuleHost.Controller => _controller;
        ArmedShooterController IArmedShooterModuleHost.Shooter => ShooterController;
        EnemyBlackboard IArmedShooterModuleHost.Blackboard => _blackboard;
        PFE.Systems.Physics.IMovementMotor IArmedShooterModuleHost.Motor => _motor;
        ITileQueryService IArmedShooterModuleHost.TileQuery => _tileQuery;
        bool IArmedShooterModuleHost.IsFrozen => EnemyActivity.IsFrozen;

        int IArmedShooterModuleHost.FamilyState => _familyState;

        int IArmedShooterModuleHost.StateTimer
        {
            get => _aiTCh;
            set => _aiTCh = value;
        }

        int IArmedShooterModuleHost.MoveDirection
        {
            get => _aiNapr;
            set => _aiNapr = value;
        }

        int IArmedShooterModuleHost.JumpCooldownTicks
        {
            get => _jumpCooldownTicks;
            set => _jumpCooldownTicks = value;
        }

        int IArmedShooterModuleHost.BurstTimer
        {
            get => _aiAttackT;
            set => _aiAttackT = value;
        }

        int IArmedShooterModuleHost.BurstCadence => _aiAttackOch;

        int IArmedShooterModuleHost.AttackerType
        {
            get => _attackerType;
            set => _attackerType = value;
        }

        float IArmedShooterModuleHost.AiDist => _aiDist;
        float IArmedShooterModuleHost.StalkDistance => _stalkDistance;
        bool IArmedShooterModuleHost.IsFlyer => _isFlyer;
        bool IArmedShooterModuleHost.IsSniper => _isSniper;

        void IArmedShooterModuleHost.MoveHorizontal(float speedPixelsPerFrame) => MoveHorizontal(speedPixelsPerFrame);
        void IArmedShooterModuleHost.ApplyFacing(int direction) => ApplyFacing(direction);
        void IArmedShooterModuleHost.SetVerticalSpeed(float speedPixelsPerFrame) => SetVerticalSpeed(speedPixelsPerFrame);
        void IArmedShooterModuleHost.SetDropThroughPlatforms(bool shouldDrop) => SetDropThroughPlatforms(shouldDrop);
        bool IArmedShooterModuleHost.HasJumpHeadroom() => HasJumpHeadroom();
        void IArmedShooterModuleHost.JumpVertical(float upwardForcePixelsPerFrame) => JumpVertical(upwardForcePixelsPerFrame);
        Vector2 IArmedShooterModuleHost.GetEyePositionPixels() => GetEyePositionPixels();

        bool IArmedShooterModuleHost.TryResolveCelPixels(out Vector2 goalPx, out bool isLiveTarget)
            => TryResolveCelPixels(out goalPx, out isLiveTarget);
    }
}
