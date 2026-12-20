using System;
using System.Collections.Generic;
using UnityEngine;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Systems.Combat;
using PFE.Systems.Map.TileQuery;

namespace PFE.Systems.Weapons.Controllers
{
    /// <summary>
    /// The port of WClub.as for tip==1 melee weapons.
    ///
    /// <para><b>What is faithful:</b> the dispatch (one controller for all three mtips), the
    /// per-sub-type <c>rapid_act</c>, the strike windows, the three-phase <c>anim</c>, the per-mtip
    /// swept geometry, and the damage/knock shape (<c>meleeDamMult</c> on damage only, knock =
    /// <c>storona, -0.2</c>).</para>
    ///
    /// <para><b>The <c>lineCel()</c> tile clamp on the aim cell is implemented</b>
    /// (<c>WClub.as:258</c> / <c>:276</c>): the rig supplies
    /// <see cref="IsSolidWallAtWorld"/> (a wall/closed-door probe wired by
    /// <c>PlayerWeaponLoadout</c> and <c>EnemyWeaponMount</c>), and <see cref="UpdateAimCell"/>
    /// clamps the aim through <see cref="PFE.Systems.Weapons.MeleeLineOfSightMath.ClampAimToFirstWall"/>.
    /// When the property is null the clamp fails open, so controller unit tests stay pure. The
    /// <c>isLine</c> hit gate is <b>landed</b> beside it — see below.</para>
    ///
    /// <para><b>The <c>isLine</c> gate lives in <c>MeleeHitVolume</c>, not here.</b> Every WClub weapon
    /// sets <c>checkLine = true</c> on its bullet (<c>WClub.as:161-162</c>), and <c>Bullet.run()</c> then
    /// refuses a unit hit whose line is blocked (<c>Bullet.as:517</c> → <c>Weapon.isLine</c> →
    /// <c>Location.isLine</c>, <c>Location.as:2368-2388</c>: sub-step the segment from the weapon to the
    /// blade tip, and if any sample lands in a <c>phis == 1</c> cell, the swing is cancelled —
    /// <c>this.off = true; return</c>). The trigger-volume path had no equivalent, so a club could
    /// damage a unit through a wall.</para>
    ///
    /// <para><b>Why it is not in this class.</b> The check needs the blade's <i>base</i> as well as its
    /// tip, and <see cref="IMeleeHitVolume.BindMove"/> carries only the two tips — but the volume is a
    /// child of the wielder, so it can resolve the body itself and sample the room's grid through
    /// <c>UnitController.TileQuery</c>, which the controller cannot reach at all (it is in
    /// <c>PFE.Sim</c>, and <c>ITileQueryService</c> is not). The arithmetic is
    /// <see cref="PFE.Systems.Weapons.MeleeLineOfSightMath"/>, which <i>is</i> covered offline; the
    /// binding in <c>MeleeHitVolume</c> is a <c>MonoBehaviour</c> and is play-test-only.</para>
    ///
    /// <para>The melee <c>resultDamage</c> <i>shape</i> is complete: <c>param2</c> (the weapon-skill
    /// multiplier), <c>skillPlusDam</c> and <c>(1 - breaking*0.6)</c> all fold into the hit
    /// (WClub.as:649); tile destruction happens on the swing (see
    /// <c>MeleeHitVolume.SweepTilesForImpact</c>); and the power charge is ported in full — the
    /// <c>t_auto</c>/<c>pow</c> clock, the <c>t_attack</c> freeze and the charged damage — see
    /// <see cref="IsCharging"/>.</para>
    ///
    /// Key behaviors from AS3:
    ///
    /// Position (the levitating spring) — **ported 2026-10-20**; the arithmetic lives in
    ///   <see cref="MeleeSpringMath"/> so it can be executed offline. A melee weapon is not held in
    ///   the hand: it floats at the aim point, and its <c>X/Y</c> are <b>persistent</b>. Every frame
    ///   (<c>WClub.as:310-335</c>) it takes a half step toward
    ///   <c>hold + clamp(cel − hold, meleeR)</c>, the step clamped to
    ///   <c>max(levitRun, 1/massa)</c>, and <c>blumR</c> is added to the <i>drawn</i> rotation.
    ///   Nothing snaps it back to the hand when an attack ends — that only happens for a rigidly
    ///   mounted unit (<c>weaponKrep &gt; 0</c>), and the player is <c>krep == 0</c>
    ///   (<c>UnitPlayer.as:368</c>).
    ///
    ///   <para>This used to snap <c>State.X/Y</c> to the hold point whenever <c>t_attack &lt;= 0</c>
    ///   and chase the cursor clamped to <c>dlina</c> while swinging, with no <c>meleeR</c>, no
    ///   <c>levitRun</c> and no <c>blumR</c>. The visible result was a weapon that "launched at the
    ///   target and was then set back", and a reach of <c>2·dlina</c> that ignored the melee skill
    ///   entirely — the port's melee range never grew.</para>
    ///
    ///   The aim cell (<c>celX/celY</c>, and the spring's own <c>celRX/celRY</c>) is per sub-type:
    ///   mtip 0 pulls it back by <c>dlina*0.8</c> and down by <c>dlina*0.3</c> (<c>:256-257</c>);
    ///   mtip 1 captures it once per attack and then <b>freezes</b> it, so a thrust commits to the
    ///   direction it was started in (<c>:267-279</c>); mtip 2 refreshes it every frame and pulls it
    ///   back toward the hold point by the mean blade length (<c>:280-287</c>).
    ///
    /// mtip sub-behaviors — all three drive the hit volume (see UpdateHitWindow):
    ///   0 = swing (club/sword) — rot sweeps an arc driven by anim
    ///   1 = thrust (spear)     — rot points at the cursor, tip lunges by anim * atDlina
    ///   2 = overhead (axe/saw) — ONE bindMove from mindlina to dlina at TAttack == 1
    ///
    /// Attack:
    ///   weaponAttack() → t_attack = rapid_act = resultRapid(rapid) (WClub.as:667,673) — NOT the
    ///   raw rapid. Every t_attack comparison below uses _rapidAct for that reason.
    ///
    ///   resultRapid is **per sub-type**: `mtip == 2` returns rapid / skillConf with no rapidMult
    ///   term at all (WClub.as:652-657), while mtip 0 and 1 divide by meleeSpdMult (which reaches
    ///   the family as `rapidMult = 1 / meleeSpdMult`, :204). So a speed perk shortens a club and a
    ///   spear, and must not touch an autoaxe / bsaw / ripper. See IgnoresSpeedMultiplier.
    ///
    ///   All three sub-types emit their damage plan here, from weaponAttack(): AS3 calls shoot()
    ///   once per attack at :674 for every mtip, and that is where the damage is fixed
    ///   (resultDamage + breaking, :592-593). The per-mtip code in actions() only *moves* the
    ///   already-armed bullet afterwards. See Shoot() for why emitting at the strike frame instead
    ///   was a defect, not a simplification.
    ///
    /// Hit window (on the rapid_act time base; the bounds are identical for mtip 0 and 1 — only the
    /// geometry differs):
    ///   mtip 0: rapid_act/2 &lt;= t_attack &lt; rapid_act*5/6  (WClub.as:378)
    ///   mtip 1: rapid_act/2 &lt;= t_attack &lt; rapid_act*5/6  (WClub.as:435)
    ///   mtip 2: t_attack == 1, once                       (WClub.as:469)
    ///   Each active frame calls MeleeHitVolume.BindMove().
    ///
    /// Combo system (meleeCombo=true):
    ///   combo counter increments each attack; at combo>=4: powerMult=2, reset
    ///   t_combo window = rapid + 20 frames between hits
    ///
    /// Power attack (meleePowerAttack=true):
    ///   AS3's debounce branch in Weapon.attack() (:1297-1302) bumps `pow` by one per held frame while
    ///   `t_auto > 0`, and Weapon.update() zeroes it the moment the window lapses (:1226-1233). Once
    ///   `t_attack < rapid_act*5/6` and `2 < pow < rapid_act*2.15`, actions() freezes the swing
    ///   (t_attack, anim and every bindMove) and rewrites the damage as `1 + pow/(rapid_act*2.15)`.
    ///   Releasing — by letting go or by reaching the cap — resumes the swing at that multiplier.
    ///   See IsCharging / UpdateHitWindow / RunActions.
    ///
    /// Animation:
    ///   anim drives rot via: rot = -PI/2 + (-PI/6 + anim*PI) * storona   (WClub.as:377)
    ///   — a FLASH angle, so the port negates it once; see
    ///   <see cref="MeleeSpringMath.HorizontalSwingRotRadians"/>. A thrust and an overhead take their
    ///   angle from atan2 on already-mirrored coordinates and need no negation.
    ///   anim is a three-phase value over the attack (-0.25 at the 5/6 seam → 1.0 at mid-swing →
    ///   0 at the end), continuous at both seams — see UpdateAnim.
    ///
    /// MeleeHitVolume:
    ///   Assigned by PlayerWeaponLoadout. Controller calls BindMove() each flash frame
    ///   during the active hit window. Outside the window, volume is disabled.
    /// </summary>
    public sealed class MeleeWeaponController : IWeaponController
    {
        // ── Constants ─────────────────────────────────────────────────────────

        private const float PpuScale = 100f;

        // Default reach in Unity units when WeaponDefinition.meleeDlina not set.
        private const float DefaultReach = 1f;

        // AS3 WClub.atDlina (WClub.as:59) — the lunge distance the thrust tip travels along the
        // aim axis, in AS3 pixels. Only mtip==1 uses it (WClub.as:433-434).
        private const float AtDlinaPx = 100f;

        /// <summary>
        /// AS3 <c>b.knocky = -0.2</c> (<c>WClub.as:153</c>) <b>in the port's Y-up frame</b>, i.e. the
        /// literal negated once: the oracle's negative Y is upward, and
        /// <c>DamageContext.KnockbackDir</c> is Unity space. See the stamp site in
        /// <see cref="EmitMeleePlan"/> for why this is a conversion and not a tuning value.
        /// </summary>
        private const float MeleeKnockY = 0.2f;

        // ── State ─────────────────────────────────────────────────────────────

        public WeaponRuntimeState State { get; }
        public Action<string> Log { get; set; }
        private readonly IWeaponStats _def;

        private float _frameAccum;
        private bool  _attackHeld;

        // Swing animation 0→1 value (anim in AS3).
        private float _anim;

        // Facing direction: +1 = right, -1 = left. Derived from aim target.
        private float _storona = 1f;

        // Combo state.
        private int _combo;
        private int _tCombo;

        // Power attack accumulator (mirrors pow in WeaponRuntimeState).
        // We track it locally since WeaponRuntimeState.Pow is already defined.

        // Power multiplier applied to this hit's damage.
        private float _powerMult = 1f;

        /// <summary>
        /// AS3 <c>_loc4_</c> in <c>WClub.actions()</c> (<c>WClub.as:339</c>) — true on a frame the
        /// power charge is holding the swing frozen. Tracked so the <i>release</i> frame is
        /// recognisable: that is the one frame on which the damage is re-armed with the multiplier the
        /// charge built up (<see cref="RefreshChargedDamage"/>).
        /// </summary>
        private bool _charging;

        // Weapon tip positions for MeleeSweep (previous and current frame).
        private Vector2 _prevTip;
        private bool    _inStrikeWindow;

        // ── The aim cell (AS3 celX/celY and celRX/celRY) ──────────────────────

        /// <summary>
        /// <c>celX/celY</c> — the cell the weapon's <b>angle</b> is taken from. For mtip 1/2 it is a
        /// snapshot of <see cref="_celRX"/>/<see cref="_celRY"/> taken <i>before</i> the overhead
        /// pull-back, which is why the two are kept apart: AS3 copies
        /// <c>this.celX = this.celRX</c> at <c>WClub.as:272-273</c> and then moves only <c>celR</c>
        /// (<c>:285-286</c>), so a mtip 2 chop aims along the raw cursor while the spring targets the
        /// pulled-back point.
        /// </summary>
        private float _celX, _celY;

        /// <summary>
        /// <c>celRX/celRY</c> — the cell the <b>spring</b> targets (and, for mtip 0, the same point).
        /// Frozen for the whole of a thrust (<c>WClub.as:267-279</c>: refreshed only while
        /// <c>t_attack &lt;= 0</c> or for mtip 2), pulled back for an overhead (<c>:280-287</c>).
        /// </summary>
        private float _celRX, _celRY;

        /// <summary>
        /// Whether <c>State.X/Y</c> has ever been written. AS3's rigid branch snaps when
        /// <c>!X</c> (<c>WClub.as:310</c>) — "X is still 0", i.e. the weapon was just constructed and
        /// <c>Weapon.as:957</c> has not run. An explicit flag is the same state without the 0,0
        /// coordinate edge, and it is cleared implicitly by a re-equip because that builds a new
        /// controller.
        /// </summary>
        private bool _positionInitialised;

        /// <summary>AS3 <c>ready</c> — the spring has settled within 10 px of its aim cell.</summary>
        private bool _ready;

        // Reach in Unity units.
        private float _dlina;
        private float _minDlina;

        /// <summary>WClub.atDlina in Unity units — the mtip==1 thrust lunge distance.</summary>
        private float AtDlina => AtDlinaPx / PpuScale;

        // External hit volume — assigned by PlayerWeaponLoadout after equip.
        // Typed as the interface so EditMode tests can substitute a recording stub; the real
        // MeleeHitVolume caches its collider in Awake, which never runs for AddComponent in EditMode.
        public IMeleeHitVolume HitVolume { get; set; }

        /// <summary>
        /// "Is this world-space point (Unity units) inside a solid wall tile or closed door?" —
        /// the tile lookup behind AS3's <c>lineCel()</c> aim clamp (<c>WClub.as:258</c> / <c>:276</c>).
        /// Supplied per rig by <c>PlayerWeaponLoadout</c> and <c>EnemyWeaponMount</c>; null (the
        /// default, and every pure controller test) fails open so a swing's aim is left untouched.
        /// </summary>
        public Func<Vector2, bool> IsSolidWallAtWorld { get; set; }

        /// <summary>
        /// The owner's <b>body</b>, for the three things the melee spring reads off <c>owner</c> that
        /// the weapon's own <c>holdPoint</c> cannot supply:
        ///
        /// <list type="bullet">
        /// <item><c>owner.X</c> — the spring's x anchor is <c>owner.X + meleeS*owner.storona</c>
        /// (<c>WClub.as:326</c>), and the facing hysteresis is measured against it (<c>:259</c>).
        /// <c>holdPoint.x</c> is <i>not</i> the same value: for the player it is
        /// <c>X + scX*storona</c> when the cursor is outside the body and plain <c>X</c> when it is
        /// inside (<c>UnitPlayer.as:3518-3526</c>), and <c>meleeS</c> is a fixed 40 px.</item>
        /// <item><c>owner.Y - scY/2</c> — the aim origin a thrust or an overhead rotates about
        /// (<c>WClub.as:430</c>, <c>:466</c>), i.e. the body's centre, not the weapon's position.</item>
        /// <item><c>owner.weaponKrep</c> — whether the weapon is rigidly mounted. Zero (the player,
        /// <c>UnitPlayer.as:368</c>) takes the spring; non-zero snaps to the hold point and never
        /// springs (<c>WClub.as:310-315</c>).</item>
        /// </list>
        ///
        /// <para><b>Set per tick by the caller, exactly like <c>RangedWeaponController.MuzzleWorldPoint</c>
        /// and <c>OwnerFacingSign</c>.</b> Null means "no owner in scope" — a test, or a caller that
        /// has not been updated — and then the hold point stands in for the body, which is the
        /// pre-2026-10-20 behaviour of the spring's anchor. It is <b>not</b> a silent default: a real
        /// rig that forgets to set it gets a weapon that hangs <c>meleeS</c> short of where the oracle
        /// puts it, so both call sites set it.</para>
        /// </summary>
        public OwnerFrame? Owner { get; set; }

        /// <summary>The owner's body, as the melee spring needs it. See <see cref="Owner"/>.</summary>
        public readonly struct OwnerFrame
        {
            /// <summary><c>owner.X</c> — the body's centre x (a unit's transform IS its feet/centre).</summary>
            public readonly float BodyX;

            /// <summary><c>owner.Y - owner.scY/2</c> — the body's centre y.</summary>
            public readonly float BodyCentreY;

            /// <summary><c>owner.storona</c> — the body's facing, <c>+1</c> right / <c>-1</c> left.
            /// <b>Not</b> the weapon's facing: AS3 anchors with the body's even while the weapon
            /// itself is turned around.</summary>
            public readonly float BodyFacingSign;

            /// <summary><c>owner.weaponKrep &gt; 0</c> — rigidly mounted, so snap to the hold point.</summary>
            public readonly bool RigidMount;

            /// <summary>
            /// Whether the per-frame travel clamp applies. AS3 gates it on <c>owner.player</c>
            /// (<c>WClub.as:328</c>), so a non-player unit's melee weapon springs <b>unclamped</b>.
            /// Only observable on the 14 <c>krep='0'</c> rows, since a <c>krep='1'</c> unit never
            /// reaches the spring at all.
            /// </summary>
            public readonly bool ClampStep;

            public OwnerFrame(float bodyX, float bodyCentreY, float bodyFacingSign,
                              bool rigidMount, bool clampStep)
            {
                BodyX          = bodyX;
                BodyCentreY    = bodyCentreY;
                BodyFacingSign = bodyFacingSign >= 0f ? 1f : -1f;
                RigidMount     = rigidMount;
                ClampStep      = clampStep;
            }
        }

        /// <summary>
        /// <c>Pers.meleeR</c> in Unity units — the spring's radius, i.e. the melee weapon's
        /// <b>range</b> (<c>WClub.as:242</c>). The blade adds <see cref="_dlina"/> on top, so the
        /// effective reach is <c>meleeR + dlina</c>. A missing stat source falls back to the
        /// <c>Pers</c> declaration default, which is also what an enemy sees (AS3 reads the
        /// <i>player's</i> <c>World.w.pers.meleeR</c> for every unit).
        /// </summary>
        private float MeleeRadius => (_statSource != null
            ? _statSource.MeleeR
            : MeleeSpringMath.MeleeRDefaultPx) / PpuScale;

        /// <summary><c>Pers.meleeRun</c> in Flash px — the spring's per-frame travel limit before the
        /// <c>1/massa</c> term (<c>WClub.as:330</c>).</summary>
        private float MeleeRunPx => _statSource != null
            ? _statSource.MeleeRun
            : MeleeSpringMath.MeleeRunDefaultPx;

        private readonly List<ShotPlan> _plans = new();

        // ── Owner stats ───────────────────────────────────────────────────────

        /// <summary>
        /// The wielder's RPG multipliers, or null for a weapon with no owner (an enemy, or a test).
        ///
        /// <para>AS3 <i>copies</i> these onto the weapon instance in the melee <c>setPers</c>
        /// (<c>WClub.as:204-205</c>: <c>rapidMult = 1 / meleeSpdMult</c> and
        /// <c>damMult *= meleeDamMult</c>) and the weapon then reads its own copy. The port holds a
        /// live reference instead, so a mid-fight perk change is picked up without rebuilding the
        /// weapon — the same mechanism-only divergence as <see cref="IWeaponStatSource"/> describes,
        /// and the same shape the ranged controller already uses.</para>
        /// </summary>
        private readonly IWeaponStatSource _statSource;

        /// <summary>
        /// <c>Pers.meleeSpdMult</c> as AS3 applies it — a swing-duration <b>divisor</b>, because
        /// <c>rapidMult = 1 / meleeSpdMult</c> (<c>WClub.as:204</c>) and
        /// <c>resultRapid = rapid / skillConf * rapidMult / rapidMultCont</c> (<c>:658</c>).
        /// A missing owner falls back to 1, which leaves the swing duration untouched.
        /// </summary>
        private float MeleeSpdMult => _statSource != null ? _statSource.MeleeSpdMult : 1f;

        /// <summary>
        /// <c>Pers.meleeDamMult</c> — flat damage multiplier read by the melee
        /// <c>resultDamage</c> (<c>WClub.as:649</c>).
        /// </summary>
        private float MeleeDamMult => _statSource != null ? _statSource.MeleeDamMult : 1f;

        /// <summary>
        /// <c>Pers.allDamMult</c> — the other half of the melee <c>damMult</c>. <c>WClub.setPers</c>
        /// calls the base <c>Weapon.setPers</c> first, which seeds <c>damMult = Pers.allDamMult</c>
        /// (<c>Weapon.as:979</c>), and only then multiplies the melee factor in
        /// (<c>WClub.as:205</c>). The port had the melee half and not the base half, so a swing
        /// ignored the attack skill, the damage perks and the Alicorn Armor. Skill code 1 is not one
        /// of the gun codes, so <c>gunsDamMult</c> never applies here.
        /// </summary>
        private float AllDamMult => _statSource != null ? _statSource.AllDamMult : 1f;

        /// <summary>AS3 <c>World.w.alicorn</c> — wear is skipped while the Alicorn Armor is worn
        /// (<c>WClub.as:698</c>). Null stat source answers false.</summary>
        private bool AlicornForm => _statSource != null && _statSource.AlicornForm;

        /// <summary>
        /// The owner's weapon-skill <b>tier</b> for this weapon's skill code — AS3
        /// <c>(owner as UnitPlayer).pers.getWeapLevel(this.skill)</c> (<c>Weapon.as:1368</c>), a 0..5
        /// tier, not a point total. <see cref="HitAvoidance.UnknownOwnerSkillLevel"/> when there is no
        /// stat source (an enemy, or a test), which fails every skill test open.
        ///
        /// <para><b>One accessor, three consumers.</b> The refuse-to-fire gate
        /// (<see cref="CheckAvail"/>), the under-skill miss chance and the over-qualification damage
        /// bonus all measure the same <c>gap = weaponLevel - tier</c>; deriving it more than once is
        /// how the port's two copies of a rule usually drift apart.</para>
        /// </summary>
        private int OwnerWeaponSkillLevel => _statSource != null
            ? _statSource.OwnerWeaponSkillLevel(_def.skillLevel)
            : HitAvoidance.UnknownOwnerSkillLevel;

        /// <summary>
        /// The owner's weapon-skill <b>multiplier</b> for this weapon's skill code — AS3 <c>_loc1_</c>
        /// in <c>Weapon.shoot</c> (<c>Weapon.as:1451-1459</c>), the <c>p2</c> slot of the melee
        /// <c>resultDamage</c> (<c>WClub.as:649</c>). 1 (the identity) when there is no stat source,
        /// which leaves the weapon's own damage untouched — AS3's state for a unit with no
        /// <c>Pers</c>.
        /// </summary>
        private float WeaponSkillMultiplier => _statSource != null
            ? _statSource.WeaponSkillMultiplier(_def.skillLevel)
            : 1f;

        /// <summary>
        /// <c>WClub.resultRapid</c>'s <c>mtip == 2</c> early-out (<c>WClub.as:654-657</c>): the
        /// overhead swing returns <c>rapid / skillConf</c> with <b>no</b> <c>rapidMult</c> term,
        /// while <c>mtip</c> 0 and 1 return <c>rapid / skillConf * rapidMult / owner.rapidMultCont</c>
        /// (<c>:658</c>). <c>rapidMult</c> is where <c>Pers.meleeSpdMult</c> enters the family
        /// (<c>rapidMult = 1 / meleeSpdMult</c>, <c>:204</c>), so a speed perk shortens a club and a
        /// spear and must leave an autoaxe / bsaw / ripper exactly as long as the data says.
        ///
        /// <para>Applying the divisor to all three sub-types (as this controller did) is a real
        /// behavioural difference, not a rounding one: at <c>meleeSpdMult 2</c> an overhead swung
        /// twice as fast as the oracle allows.</para>
        /// </summary>
        private bool IgnoresSpeedMultiplier => _def.meleeType == MeleeType.Overhead;

        /// <summary>
        /// AS3's <c>combinat</c> — whether this weapon runs the 4-hit combo counter. It has
        /// <b>two</b> assignments in the oracle and the port only modelled the first:
        ///
        /// <code>
        /// if (node.char[0].@combo.length()) this.combinat = true;   // WClub.as:135-138
        /// if (!auto &amp;&amp; !this.powerfull)    this.combinat = true;   // WClub.as:177-180
        /// </code>
        ///
        /// <para>So the attribute is the <i>exception</i>, not the rule: every melee weapon that is
        /// neither automatic nor power-capable combos, whether or not it says so. Reading
        /// <c>_def.meleeCombo</c> alone therefore had combos working on exactly one weapon
        /// (<c>mach</c>, the sole row authoring <c>combo='1'</c>) and silently absent on the other
        /// <b>twelve</b> the rule covers — <c>sword</c>, <c>lsword</c>, <c>bat</c>, <c>hsword</c>,
        /// <c>armature</c>, <c>chopper</c>, <c>pipe</c>, <c>zsword</c>, <c>ripper</c>,
        /// <c>elsword</c>, <c>bsaw</c>, <c>a_melee</c>.</para>
        ///
        /// <para><b>Both inputs are the data's, not the port's.</b> <c>auto</c> is
        /// <see cref="IWeaponStats.IsAuto"/> (AS3 <c>auto = rapid &lt;= 6</c>, overridden by the
        /// presence of <c>char@auto</c>, <c>Weapon.as:856-859</c>) and <c>powerfull</c> is
        /// <c>char@pow</c>, which is why the importer has to read <c>pow</c> even though the charge
        /// itself is not ported: without it, the nine power weapons would wrongly gain a combo
        /// counter as well.</para>
        ///
        /// <para>The counter's own arithmetic — <c>t_combo = rapid_act + 20</c>, <c>++combo</c>,
        /// <c>combo &gt;= 4 → powerMult = 2</c> — is AS3's verbatim (<c>WClub.as:675-686</c>), and
        /// the 2× lands on damage <i>and</i> knockback because AS3 writes both <c>b.damage</c> and
        /// <c>b.otbros</c> (<c>:682-683</c>).</para>
        /// </summary>
        private bool HasCombo => _def.meleeCombo || (!_def.IsAuto && !_def.meleePowerAttack);

        /// <summary>
        /// The effective swing length for the attack <b>currently in flight</b>: AS3's
        /// <c>rapid_act</c> (<c>WClub.as:667</c>), i.e. <c>resultRapid(rapid)</c> with
        /// <c>skillConf</c> and <c>rapidMultCont</c> both 1 in the port.
        ///
        /// <para><b>Snapshotted, not recomputed.</b> AS3 assigns <c>rapid_act</c> once, inside
        /// <c>weaponAttack()</c> (<c>:667</c>), and every later comparison in the same swing reads
        /// that stored value. Reading a live <see cref="MeleeSpdMult"/> property instead would let a
        /// perk applied mid-swing move the hit window out from under the <c>t_attack</c> that was set
        /// at the start of it — a divergence AS3 cannot have, because it has no live reference.</para>
        ///
        /// <para>Every <c>t_attack</c> comparison uses this, <i>not</i> <c>_def.rapid</c>: a speed
        /// perk shortens the whole swing, hit window and combo window included — except on
        /// <see cref="MeleeType.Overhead"/>, which <see cref="IgnoresSpeedMultiplier"/> exempts.</para>
        ///
        /// <para><b>Why it is a float.</b> AS3's <c>rapid_act</c> is a <c>Number</c> and
        /// <c>t_attack</c> is an <c>int</c>, so <c>t_attack = rapid_act</c> (<c>:673</c>)
        /// <i>truncates</i> while every threshold keeps the fractional value. Collapsing the two into
        /// one rounded int (as this used to) shifted each bound by up to a frame whenever a speed
        /// multiplier produced a fraction — <c>rapid 20 / meleeSpdMult 3 = 6.67</c> became 7 instead
        /// of 6. Both are held here now: the float for the thresholds, the truncation at
        /// <c>State.TAttack</c>.</para>
        /// </summary>
        private float _rapidAct = 1f;

        // ── Constructor ───────────────────────────────────────────────────────

        public MeleeWeaponController(WeaponRuntimeState state, IWeaponStatSource statSource = null)
        {
            State       = state;
            _def        = state.Def;
            _statSource = statSource;
            _dlina   = _def.meleeDlina   > 0f ? _def.meleeDlina   / PpuScale : DefaultReach;
            _minDlina = _def.meleeMinDlina > 0f ? _def.meleeMinDlina / PpuScale : _dlina;
        }

        // ── IWeaponController ─────────────────────────────────────────────────

        public void BeginAttack() => _attackHeld = true;
        public void EndAttack()   => _attackHeld = false;
        public void StartReload() { }

        public void Tick(float dt, Vector2 holdPoint, Vector2 hornPoint, Vector2 aimTarget)
        {
            _frameAccum += dt * SimClock.FramesPerSecond;
            int frames = Mathf.FloorToInt(_frameAccum);
            _frameAccum -= frames;

            for (int i = 0; i < frames; i++)
                TickOneFlashFrame(holdPoint, aimTarget);

            State.NotifyChanged();
        }

        public IReadOnlyList<ShotPlan> FlushShotPlans()
        {
            if (_plans.Count == 0) return System.Array.Empty<ShotPlan>();
            var result = new List<ShotPlan>(_plans);
            _plans.Clear();
            return result;
        }

        public void Dispose() => State.Dispose();

        // ── Per-flash-frame ────────────────────────────────────────────────────

        private void TickOneFlashFrame(Vector2 holdPoint, Vector2 aimTarget)
        {
            // ── The owner's body ──────────────────────────────────────────────
            // Three values the spring needs and the hold point cannot give; see Owner. A missing
            // frame (a test, or a caller not yet updated) stands the hold point in for the body.
            bool  rigid       = Owner.HasValue && Owner.Value.RigidMount;
            float bodyX       = Owner.HasValue ? Owner.Value.BodyX       : holdPoint.x;
            float bodyCentreY = Owner.HasValue ? Owner.Value.BodyCentreY : holdPoint.y;
            float bodyFacing  = Owner.HasValue ? Owner.Value.BodyFacingSign : _storona;
            bool  clampStep   = !Owner.HasValue || Owner.Value.ClampStep;

            // ── Aim cell + facing (AS3 WClub.as:254-293) ──────────────────────
            UpdateAimCell(holdPoint, aimTarget, bodyX, bodyFacing);

            // ── Spring position (AS3 WClub.as:310-335) ────────────────────────
            UpdatePosition(holdPoint, bodyX, bodyFacing, rigid, clampStep);

            // ── Rotation ──────────────────────────────────────────────────────
            // AS3 sets `rot` inside each mtip branch (WClub.as:377 / :430 / :466):
            //   mtip 0 → the anim-driven swing arc
            //   mtip 1 / 2 → straight at the aim cell, FROM THE BODY'S CENTRE
            UpdateAnim();
            State.Rot = ComputeRot(bodyX, bodyCentreY);
            State.Ready = _ready;

            // ── attack() — AS3 Weapon.attack() (Weapon.as:1280-1302) ───────────
            //
            // The single-shot debounce branch comes FIRST in AS3 and early-returns (:1297-1302):
            //
            //   if(!param1 && !alicorn && !auto && t_auto > 0) { t_auto = 3; ++pow; return true; }
            //
            // `t_auto` is armed by every shot — `WClub.shoot()` ends with `t_auto = 3` (:643) — so a
            // button that stays down keeps re-entering this branch: the window is refreshed and `pow`
            // climbs by one per frame instead of a second swing starting. That accumulation IS the
            // power charge's clock (see UpdateHitWindow). It also has to sit BEFORE checkAvail(),
            // which is AS3's order: an under-skilled owner still charges, he just cannot release.
            //
            // This is the same rule the ranged, magic and thrown controllers already implement; melee
            // was the one that read `pow` on a different mechanic entirely. See RunActions.
            if (_attackHeld)
            {
                if (MeleeChargeMath.TakesDebounceBranch(_def.IsAuto, State.TAuto))
                {
                    State.TAuto = 3;
                    State.Pow++;
                }
                else if (State.TAttack <= 0)
                {
                    WeaponAttack();
                }
            }

            // ── Hit window (AS3 actions():337-497) ────────────────────────────
            // The order here is load-bearing. AS3 runs the whole anim + strike-window block while
            // t_attack still holds this frame's value, and only decrements at the END of that block
            // (`--t_attack`, :495) before the recharge/auto/combo timers. Decrementing first — as
            // RunActions used to, since it ran above this call — shifted every window bound and
            // every anim sample one frame late, which is the offset the hit-window fixture documents
            // as audit §4's remaining phase-math item.
            UpdateHitWindow(bodyX, bodyCentreY);

            // ── actions() timers ──────────────────────────────────────────────
            RunActions();

            State.IsShoot   = false;
            State.WasAttack = State.IsAttack;
            State.IsAttack  = false;
        }

        // ── Aim cell (AS3 WClub.as:254-293) ───────────────────────────────────

        /// <summary>
        /// Resolve <c>celX/celY</c> and <c>celRX/celRY</c> — the point the blade is angled at and the
        /// point the spring travels to — plus the weapon's facing for this frame.
        ///
        /// <para><b>The three sub-types differ here, and that is the point.</b></para>
        ///
        /// <para><b>mtip 0 — swing</b> (<c>WClub.as:254-264</c>). The cell is the cursor pulled back
        /// along the facing by <c>dlina*0.8</c> and down by <c>dlina*0.3</c>, because the blade sweeps
        /// an arc about the weapon's own position and the <i>tip</i> is what should land on the
        /// cursor. The facing has <b>hysteresis</b>: it only flips once the cursor is more than
        /// <c>100*storona</c> behind the body, so a swing that sweeps across the character does not
        /// turn the weapon round mid-arc. A raw cursor inside or beyond a wall is clamped to the
        /// first blocking sample by <see cref="IsSolidWallAtWorld"/> +
        /// <see cref="PFE.Systems.Weapons.MeleeLineOfSightMath.ClampAimToFirstWall"/> before any of
        /// this runs, matching AS3's <c>lineCel()</c> side effect (<c>WClub.as:258</c>).</para>
        ///
        /// <para><b>mtip 1 — thrust</b> (<c>:265-279</c>). The cell is captured from the cursor
        /// <b>once per attack</b> and then frozen for the whole swing, so a thrust commits to the
        /// direction it was started in and the spear cannot be steered mid-lunge. The facing follows
        /// the frozen cell with no hysteresis (<c>:288</c>).</para>
        ///
        /// <para><b>mtip 2 — overhead</b> (<c>:280-287</c>). Refreshed every frame (the
        /// <c>mtip == 2</c> term in both conditions), then pulled back toward the hold point by the
        /// mean blade length. <c>celX/celY</c> keeps the <b>raw</b> cursor — the copy at
        /// <c>:272-273</c> happens before the pull-back — so the chop's <i>angle</i> still points at
        /// the cursor while the spring targets the nearer point.</para>
        /// </summary>
        private void UpdateAimCell(Vector2 holdPoint, Vector2 aimTarget, float bodyX, float bodyFacing)
        {
            // AS3's lineCel() aim clamp (WClub.as:258 / :276): sample from the weapon's origin to
            // the raw cursor and stop at the first wall so the blade cannot pass through it.
            if (IsSolidWallAtWorld != null)
            {
                Vector2 originPx = new Vector2(State.X, State.Y) * TileQueryConstants.UnitToPixel;
                Vector2 aimPx    = aimTarget * TileQueryConstants.UnitToPixel;
                Vector2 clampedPx = MeleeLineOfSightMath.ClampAimToFirstWall(
                    originPx, aimPx,
                    px => IsSolidWallAtWorld(px * TileQueryConstants.PixelToUnit));
                aimTarget = clampedPx * TileQueryConstants.PixelToUnit;
            }

            if (_def.meleeType == MeleeType.Horizontal)
            {
                _storona = MeleeSpringMath.SwingFacing(aimTarget.x, bodyX, bodyFacing,
                                                       MeleeSpringMath.TurnHysteresisPx / PpuScale);
                MeleeSpringMath.SwingAimCell(aimTarget.x, aimTarget.y, _dlina, _storona,
                                             out _celX, out _celY);
                _celRX = _celX;
                _celRY = _celY;
                return;
            }

            // WClub.as:267 / :274 — refreshed while idle, and for an overhead on every frame.
            bool refresh = _def.meleeType == MeleeType.Overhead || State.TAttack <= 0;
            if (refresh)
            {
                _celRX = aimTarget.x;
                _celRY = aimTarget.y;
            }

            // WClub.as:272-273 — snapshot BEFORE the pull-back.
            _celX = _celRX;
            _celY = _celRY;

            if (_def.meleeType == MeleeType.Overhead)
            {
                MeleeSpringMath.OverheadPullBack(ref _celRX, ref _celRY,
                    bodyX + MeleeSpringMath.MeleeSPx / PpuScale * bodyFacing,
                    holdPoint.y, _dlina, _minDlina);
            }

            // WClub.as:288 — measured on celR (the pulled-back point for mtip 2), against the body.
            _storona = MeleeSpringMath.AimFacing(_celRX, bodyX);
        }

        // ── Spring position (AS3 WClub.as:310-335) ────────────────────────────

        /// <summary>
        /// Move the weapon one frame of the levitating spring, and set <see cref="State.BlumRDeg"/>.
        ///
        /// <para><b>Two branches, and only one of them is a spring.</b> <c>krep &gt; 0</c> — a
        /// rigidly mounted unit, which the player is not (<c>UnitPlayer.as:368</c>) — snaps to the
        /// hold point and never moves on its own (<c>WClub.as:310-315</c>). Everything else takes the
        /// spring, and it keeps taking it <i>while idle</i>: that is what makes the weapon hover at
        /// the aim point and what stops it snapping back when a swing ends.</para>
        ///
        /// <para>The x anchor is <c>owner.X + meleeS*owner.storona</c> — the body plus a fixed
        /// 40 px in the <b>body's</b> facing — and the y anchor is <c>owner.weaponY</c>, which is the
        /// hold point's y (<c>WClub.as:326-327</c>). Using the hold point's x instead would anchor
        /// the spring to a point that moves with the cursor: <c>weaponX</c> is
        /// <c>X + scX*storona</c> when the cursor is outside the body and plain <c>X</c> when it is
        /// inside (<c>UnitPlayer.as:3518-3526</c>).</para>
        /// </summary>
        private void UpdatePosition(Vector2 holdPoint, float bodyX, float bodyFacing,
                                    bool rigid, bool clampStep)
        {
            if (rigid || !_positionInitialised)
            {
                State.X        = holdPoint.x;
                State.Y        = holdPoint.y;
                State.BlumRDeg = 0f;
                _positionInitialised = true;
                _ready         = true;
                return;
            }

            float anchorX = bodyX + MeleeSpringMath.MeleeSPx / PpuScale * bodyFacing;

            // `max(levitRun, 1/massa)` px/frame, in Unity units. An infinite clamp is AS3's own
            // result for a row with no <phis massa>, and for a non-player unit (which never reaches
            // this clamp at all — `if(owner.player)`, WClub.as:328).
            float stepClamp = clampStep
                ? MeleeSpringMath.StepClampPx(MeleeRunPx, _def.meleeMassa) / PpuScale
                : float.PositiveInfinity;

            MeleeSpringMath.SpringResult spring = MeleeSpringMath.Resolve(
                _celRX, _celRY,
                anchorX, holdPoint.y,
                State.X, State.Y,
                MeleeRadius, stepClamp, _storona,
                MeleeSpringMath.ReadyDistancePx / PpuScale);

            State.X        = spring.X;
            State.Y        = spring.Y;
            State.BlumRDeg = spring.BlumRDeg;
            _ready         = spring.Ready;
        }

        // ── Attack initiation ─────────────────────────────────────────────────

        /// <summary>
        /// AS3 <c>Weapon.checkAvail()</c>'s refuse-to-fire half (<c>Weapon.as:1377-1381</c>) — may this
        /// owner swing this weapon <i>at all</i>? <c>false</c> when the weapon's required skill sits
        /// more than two tiers above the owner's, which stops the attack before <c>t_attack</c> is
        /// armed (<c>:1304-1310</c>).
        ///
        /// <para><b>Melee reaches the base gate, not a second one.</b> <c>WClub</c> has no
        /// <c>attack()</c> override, so a swing runs the same <c>checkAvail()</c> a ranged shot does —
        /// the same 0.8 / 0.6 confidence and the same <c>&gt; 2</c> refusal. Only <c>WThrow</c>
        /// (0.75 / 0.5, its own copy) and <c>WKick</c>/<c>WPunch</c>/<c>WPaint</c> (no gate) differ, so
        /// this reuses <see cref="HitAvoidance.CanFire"/> rather than re-deriving the rule.</para>
        /// </summary>
        private bool CheckAvail() => HitAvoidance.CanFire(_def.weaponLevel, OwnerWeaponSkillLevel);

        /// <summary>
        /// Mirrors WClub.weaponAttack() (<c>WClub.as:661-692</c>).
        /// Sets t_attack, applies combo/power multipliers, and arms the damage — for <b>every</b>
        /// sub-type, because AS3 calls <c>shoot()</c> here once per attack (<c>:674</c>) whatever
        /// the mtip.
        /// </summary>
        private void WeaponAttack()
        {
            if (State.IsBroken) return;

            // AS3 runs checkAvail() in attack() before weaponAttack() (:1304 then :1341), so an
            // under-skilled owner never arms the swing. Unknown owner (no stat source) always passes.
            if (!CheckAvail()) return;

            _powerMult = 1f;

            // rapid_act is computed HERE and stored (WClub.as:667) — before the combo and power
            // tests that also read it, and before t_attack is set from it. Snapshotting once per
            // attack is what keeps the whole swing on one time base.
            //
            // The divisor is per sub-type: resultRapid's `mtip == 2` branch has no rapidMult term
            // (WClub.as:652-657). See IgnoresSpeedMultiplier.
            //
            // The 1f floor is a deliberate deviation — AS3 has none, so a large enough
            // meleeSpdMult collapses rapid_act toward 0 and t_attack truncates to 0, which leaves
            // the weapon unable to attack at all. Keeping one frame means such a weapon still
            // swings (with no strike window, since every bound is then above t_attack).
            _rapidAct = Mathf.Max(1f, _def.rapid / (IgnoresSpeedMultiplier ? 1f : MeleeSpdMult));

            // ── Combo (combinat) ──────────────────────────────────────────────
            // AS3 measures both windows off rapid_act, not rapid (WClub.as:676, :340): a speed
            // multiplier shortens the swing AND tightens the combo window with it.
            if (HasCombo)
            {
                _tCombo = (int)(_rapidAct + 20f);
                _combo++;
                if (_combo >= 4)
                {
                    _powerMult = 2f;
                    _combo     = 0;
                }
            }

            // ── Power attack (powerfull) — deliberately NOT resolved here ──────
            //
            // AS3's weaponAttack() sets `powerMult = 1` (:663) and only the combo raises it (:681).
            // The power multiplier is written later, once per CHARGING frame, inside actions()
            // (:351-353). Reading `pow` at this point — as this used to — measured the accumulator at
            // attack start, where the oracle has already zeroed it, so the charge contributed nothing
            // and could not contribute anything. It lives in UpdateHitWindow now, where AS3 puts it.

            // t_attack = rapid_act (WClub.as:673). rapid_act is a Number there and t_attack an int,
            // so the assignment truncates; the thresholds below keep the fractional value.
            State.TAttack  = Mathf.FloorToInt(_rapidAct);
            State.IsAttack = true;
            _anim          = 0f;

            // Arm the damage for every sub-type. AS3's shoot() is called once per attack, here, for
            // all three mtips (:674) — the per-mtip branches in actions() only move the bullet
            // afterwards. Emitting at the strike frame instead (as this did for mtip 1 and 2) put
            // the damage context one frame late for Thrust, whose window opens before its old
            // t_attack == rapid_act/2 emission point, so the first thrust swing swept with no
            // context and fell back to MeleeHitVolume's 1-damage branch. See Shoot().
            Shoot();

            // AS3 WClub.crash (WClub.as:694-707) wears only a player-owned weapon
            // (`if(owner.player)`) and never under the Alicorn Armor. `loc.train` is a land type the
            // campaign does not model in this port. `State.OwnerIsPlayer` mirrors owner.player, so
            // enemy melee weapons never wear out and cannot break. Per-impact crash timing remains
            // tracked by CMB-12.
            if (State.OwnerIsPlayer && !AlicornForm)
                State.CurrentDurability = Mathf.Max(0, State.CurrentDurability - 1);
            State.KolShoot++;
            State.TShoot = 3;
            State.NoteShot();
        }

        // ── Shoot (hit detection) ─────────────────────────────────────────────

        /// <summary>
        /// Arm the swing: build the damage context and publish the <see cref="ShotKind.MeleeSweep"/>
        /// plan that carries it to <see cref="MeleeHitVolume"/>. Called once per attack from
        /// <see cref="WeaponAttack"/>, for every sub-type — AS3's <c>shoot()</c> call site
        /// (<c>WClub.as:674</c>).
        ///
        /// <para><b>Why the plan must be emitted here and not at the strike frame.</b> The plan is
        /// the only carrier of the damage context to the hit volume
        /// (<c>PlayerWeaponLoadout.FixedUpdate</c> forwards its <c>Damage</c> through
        /// <c>SetDamageContext</c>), and <c>MeleeHitVolume.OnTriggerEnter2D</c> falls back to a flat
        /// <c>TakeDamage(1f)</c> while no context has ever been set. Emitting at
        /// <c>t_attack == rapid_act/2</c> — where Thrust used to emit — landed one frame <i>after</i>
        /// that window had closed, so the first thrust swing swept unarmed and every later one used
        /// the previous swing's context. Arming at attack start is what AS3 does and the only
        /// ordering that cannot do either.</para>
        ///
        /// <para><b>The tip is anchored on the weapon, not on the hold point.</b> AS3 lays the vzz
        /// seed points down at <c>X + cos2 * d</c> (<c>:399-400</c>, <c>:606-607</c>, <c>:615-616</c>)
        /// where <c>X</c>/<c>Y</c> are the weapon's own sprung position and <c>cos2</c>/<c>sin2</c>
        /// are the <i>blade</i> angle. Re-projecting from the hold point along the <i>aim</i> vector
        /// (as this did) puts the swept segment where the blade is not, as soon as the spring has let
        /// the weapon drift toward the cursor.</para>
        /// </summary>
        private void Shoot()
        {
            _prevTip = EmitMeleePlan();
        }

        /// <summary>
        /// Re-arm the swing's damage after a power charge, leaving the swept segment alone.
        ///
        /// <para><b>Why a second plan is needed at all.</b> AS3 does not compute the charged damage
        /// when the swing starts — it rewrites the bullet's damage on every charging frame
        /// (<c>WClub.as:352</c>, <c>b.damage = curDam * powerMult</c>) and never restores it, so the
        /// value that rides the sweep is whatever the <i>last</i> charging frame wrote. The port has
        /// no live bullet to rewrite, so the equivalent is one re-emission on the frame the charge
        /// releases, with <see cref="_powerMult"/> still holding the charged value. Both
        /// <c>PlayerWeaponLoadout</c> and <c>EnemyWeaponMount</c> take the <i>last</i> MeleeSweep plan
        /// of a tick, so the refresh supersedes the attack-start plan rather than racing it.</para>
        ///
        /// <para><b>It must not touch <see cref="_prevTip"/>.</b> The refresh lands on the same frame
        /// the strike window reopens, and the sweep's anchor is the previous frame's tip. Advancing it
        /// here would shorten — or collapse — the segment the swing is about to cover, so the
        /// charged swing would sweep less than an uncharged one. Only <see cref="Shoot"/> advances
        /// it.</para>
        ///
        /// <para>The tile latch is unaffected by the extra plan: it is cleared on the hit volume's
        /// enable edge, not on the plan, precisely so a mid-swing re-arm cannot re-open it. See
        /// <c>MeleeHitVolume.SetDamageContext</c>.</para>
        /// </summary>
        private void RefreshChargedDamage() => EmitMeleePlan();

        /// <summary>
        /// Build the damage context for the swing as it currently stands and publish the plan.
        /// Returns the blade-tip position the plan was built from; the caller decides whether that
        /// advances the sweep.
        /// </summary>
        private Vector2 EmitMeleePlan()
        {
            Vector2 weaponPos = new Vector2(State.X, State.Y);
            Vector2 tipPos    = weaponPos + new Vector2(Mathf.Cos(State.Rot), Mathf.Sin(State.Rot)) * _dlina;

            DamageContext baseDmg  = DamageContext.FromWeapon(
                _def, State.OwnerFaction,
                // ── The weapon-skill channel (AS3 `_loc1_`, Weapon.as:1451-1459) ──────────────
                //
                // WClub has no attack() override, so a swing inherits the base attack()/checkAvail()
                // path and folds the same two skill inputs a ranged shot does: the owner's tier (the
                // over-qualification bonus `skillPlusDam`, and the under-skill miss chance, both
                // measured against `_def.weaponLevel`) and the per-point multiplier — the `p2` slot of
                // the melee resultDamage (WClub.as:649). Read LIVE off the owner, so a point spent
                // mid-fight moves the very next swing. A null `_statSource` is an enemy with no Pers:
                // the unknown tier leaves the miss chance at 0 and both skill factors at 1, which is
                // exactly AS3's state for a unit whose Pers was never set up.
                ownerWeaponSkillLevel: OwnerWeaponSkillLevel,
                weaponSkillMultiplier: WeaponSkillMultiplier,
                critInvisChance: _statSource != null ? _statSource.CritInvis : 0f,
                desintegrChance: _statSource != null ? _statSource.Desintegr : 0f,
                // `damMult`'s base half (Weapon.setPers:979). The melee factor rides on
                // WithScaledDamage below, where it already was.
                ownerDamageMultiplier: AllDamMult,
                // Weapon.setBullet:1696-1698 — the owner's crit chance and crit multiplier.
                ownerCritChance:     _statSource != null ? _statSource.CritCh : 0f,
                ownerCritMultiplier: _statSource != null ? _statSource.CritDamMult : (float?)null,
                // The weapon's perk family (Weapon.setPers:999-1041). WClub.resultDamage is
                // `(p1 + damAdd) * damMult * p2 * skillPlusDam * (1 - breaking*0.6)`
                // (WClub.as:647-650), so the family's `Det` addend and `Dam` multiplier reach a swing
                // exactly as they reach a bullet — only the wear factor differs, and that is applied
                // below in wearMult.
                ownerStats: _statSource,
                perkFamily: State.PerkFamily);
            // Apply power / combo multiplier to base damage. Scaled through one method rather than a
            // positional re-construction: the 16-argument copy this replaced silently dropped
            // ownerFaction, and would drop every field added to DamageContext afterwards.
            //
            // Two further damage-only factors join here, and neither is folded into _powerMult:
            //
            //   meleeDamMult — AS3's `damMult` already carries it (setPers, WClub.as:205), so it is a
            //                  perk factor. Kept separate from the combo so a perk and a combo cannot
            //                  multiply each other by accident.
            //   wearMult     — `(1 - breaking*0.6)`, the last factor of the melee resultDamage
            //                  (WClub.as:649). It is a property of the WEAPON's condition, not of the
            //                  attack, so it must not ride on _powerMult either. AS3 recomputes
            //                  `breaking` at the top of WClub.shoot() (:581-588); State.Breaking()
            //                  is the same value on the port's state.
            //
            // The knock direction is stamped here because this is the only place that knows it, and
            // FromWeapon cannot: AS3's melee knock is the ATTACKER'S FACING with a small upward tilt,
            // not the swing angle — `WClub.as:152-153` sets `b.knockx = storona; b.knocky = -0.2`.
            // `storona` is already maintained here for the animation.
            //
            // **The Y is negated on the way in, and that is not a tuning choice.** AS3's `-0.2` is in a
            // Y-DOWN frame, so it means "up"; `DamageContext.KnockbackDir` is Unity space (Y up) —
            // `DamageSystem` multiplies it straight onto `ApplyKnockback`, and `BloodSprayRules` mirrors
            // it back for the oracle. Written as the oracle's literal it knocked a clubbed enemy
            // *downward*, into the floor. `UnarmedWeaponController` already negates its own
            // `HoofStrikeRules.KnockY` for the same reason; this is that rule, not a new one.
            //
            // Only damage scales with meleeDamMult and the wear penalty — AS3 leaves the knockback at
            // otbros*otbrosMult (WClub.as:594), with no melee or breaking term on it. The power/combo
            // multiplier is the one factor that scales BOTH (WClub.as:683 sets b.damage and b.otbros).
            float wearMult = WeaponWearMath.MeleeDamageMultiplier(State.Breaking());

            DamageContext finalDmg = baseDmg.WithScaledDamage(
                _powerMult * MeleeDamMult * wearMult, _powerMult, new Vector2(_storona, MeleeKnockY));

            ShotCues cues = new ShotCues(
                playShootSound:   !string.IsNullOrEmpty(_def.soundShoot),
                spawnShellCasing: false,
                spawnMuzzleFlash: false,
                // AS3 melee noise fires from `Unit.crash(bullet)` on a tile/door impact (Bullet.as:482-486),
                // never on the swing itself; MeleeHitVolume.SweepTilesForImpact emits it.
                makeNoise:        false,
                noiseRadius:      _def.noiseRadius / PpuScale,
                shineRadius:      0);

            _plans.Add(new ShotPlan(
                origin:        ShotOrigin.HoldPoint,
                worldPosition: new Vector2(State.X, State.Y),
                angleRad:      State.Rot,
                kind:          ShotKind.MeleeSweep,
                damage:        finalDmg,
                pelletIndex:   0,
                totalPellets:  1,
                cues:          cues,
                meleePrevTip:  _prevTip,
                meleeCurrTip:  tipPos
            ));

            // AS3 `WClub.shoot()` ends with `t_auto = 3` (:643) — the debounce window every later
            // `attack()` re-enters, and therefore the frame the `pow` accumulator starts climbing on.
            State.TAuto = 3;

            return tipPos;
        }

        // ── Actions (timers) ──────────────────────────────────────────────────

        private void RunActions()
        {
            // AS3 `--t_attack` (WClub.as:495) — the last statement of the anim/strike-window block
            // and therefore the first of the timer block. Thrust used to emit its damage plan here,
            // at t_attack == rapid_act/2; all three sub-types now arm at attack start (see Shoot()).
            if (State.TAttack > 0) State.TAttack--;
            if (State.TRet    > 0) State.TRet--;
            if (State.TShoot  > 0) State.TShoot--;

            // Combo window countdown.
            if (_tCombo > 0)
            {
                _tCombo--;
                if (_tCombo <= 0)
                    _combo = 0;
            }

            // ── Auto debounce + pow reset — AS3 Weapon.update() (Weapon.as:1226-1233) ──────────
            //
            //   if(t_auto > 0) --t_auto;
            //   else           this.pow = 0;
            //
            // The reset is the ELSE of the same test, which is what bounds the power charge: `pow`
            // dies the moment the debounce window lapses, i.e. three frames after the player stops
            // pressing, and the frozen swing releases at whatever multiplier it had reached. Same
            // three lines as the ranged, magic and thrown controllers.
            //
            // This replaces "increment `pow` while the button is HELD and t_attack is 0", which is a
            // different mechanic and one that could not fire at all: a held button with t_attack == 0
            // re-arms the swing (see the attack() block in TickOneFlashFrame) before this timer block
            // is reached, so t_attack was never 0 here while the button was down.
            MeleeChargeMath.AdvanceClock(ref State.TAuto, ref State.Pow);

            State.RotUp = 0f;  // Melee weapons don't use recoil lift.
        }

        // ── Hit window ────────────────────────────────────────────────────────

        /// <summary>
        /// Per-subtype strike window and tip sweep, mirroring the three branches of
        /// WClub.actions(). Each branch drives MeleeHitVolume through BindMove(prev, curr).
        ///
        ///   mtip 0 Horizontal — WClub.as:378-408: a fan of kolvzz+1 lines along the swing arc,
        ///                       active while rapid_act/2 &lt;= t_attack &lt; rapid_act*5/6.
        ///   mtip 1 Thrust     — WClub.as:435-454: ONE line at X + cos2*dlina + plX, where
        ///                       plX/plY = cos2/sin2 * anim * atDlina (the lunge). Same window.
        ///   mtip 2 Overhead   — WClub.as:469-483: ONE bindMove from mindlina to dlina, taken when
        ///                       t_attack == 1 — i.e. once, at the END of the attack.
        ///
        /// This method used to early-return for every meleeType except Horizontal, and
        /// <c>HitVolume.SetActive(true)</c> exists only past that guard — so Thrust and Overhead
        /// had a permanently disabled hit volume and could never hit anything (spear / mspear /
        /// tlance, autoaxe / bsaw / ripper). Audit §3.
        ///
        /// NOTE: AS3's thresholds use <c>rapid_act</c> — <c>resultRapid()</c> plus the water
        /// doubling (<c>WClub.as:667-671</c>) — and <see cref="_rapidAct"/> is the port's
        /// <c>rapid_act</c> (minus the water doubling, which needs a tile query the controller does
        /// not have). Audit §4 had two halves: the <b>variable</b> half (the code built
        /// <c>rapid_act</c> nowhere and every branch read <c>_def.rapid</c>) is closed — all three
        /// branches read <see cref="_rapidAct"/>. The <b>bounds</b> half was not: mtip 0's lower
        /// bound was <c>rapid*1/6</c> instead of <c>rapid/2</c>, and the whole window ran one frame
        /// late because the timer decrement preceded this call. Both fixed 2026-10-03.
        /// </summary>
        private void UpdateHitWindow(float bodyX, float bodyCentreY)
        {
            bool wasCharging = _charging;
            _charging = false;

            if (State.TAttack <= 0)
            {
                EndStrikeWindow();
                return;
            }

            // ── Power charge — AS3 WClub.actions():339-355 ─────────────────────
            //
            //   _loc4_ = false;
            //   if(powerfull && t_attack < rapid_act*5/6 && pow > 2 && pow < rapid_act*2.15) {
            //      anim = -1/4;
            //      powerMult = 1 + pow / (rapid_act*2.15);
            //      b.damage = curDam * powerMult;
            //      b.otbros = otbros * otbrosMult * powerMult;
            //      _loc4_ = true;
            //   }
            //   ... every bindMove, in every mtip branch, is guarded by `if(!_loc4_)` ...
            //   if(!_loc4_) --t_attack;                                    // :493-496
            //
            // While the charge holds, the swing is FROZEN: the timer does not advance, the arc does
            // not animate, and the blade neither moves nor tests anything. It releases when `pow`
            // leaves the window — either the player stopped pressing (`t_auto` lapsed and RunActions
            // zeroed `pow`), or the charge reached its cap at `rapid_act * 2.15`, where the multiplier
            // is ≈2.
            //
            // Note the entry condition is `t_attack < rapid_act*5/6`, so a swing can never begin
            // charging: it has to wind up first. `pow > 2` (three held frames) and the 5/6 threshold
            // are reached at roughly the same moment, which is what makes a mash feel like a wind-up
            // rather than an instant freeze.
            if (IsCharging())
            {
                _charging  = true;
                _anim      = -0.25f;                                                 // AS3 :342
                _powerMult = MeleeChargeMath.PowerMultiplier(State.Pow, _rapidAct);  // AS3 :351
                State.Rot  = ComputeRot(bodyX, bodyCentreY);                          // rot from anim
                EndStrikeWindow();                                                   // AS3 skips bindMove
                return;
            }

            // The charge released on this frame. Re-arm the damage with the multiplier it built up —
            // AS3 wrote that value to the bullet on the last charging frame (:352) and the sweep that
            // follows is the one that carries it.
            if (wasCharging) RefreshChargedDamage();

            switch (_def.meleeType)
            {
                case MeleeType.Thrust:
                    UpdateThrustWindow();
                    break;

                case MeleeType.Overhead:
                    UpdateOverheadWindow();
                    break;

                default:   // MeleeType.Horizontal
                    UpdateHorizontalWindow();
                    break;
            }
        }

        /// <summary>
        /// AS3 <c>WClub.actions()</c>'s charge predicate (<c>WClub.as:340</c>) — see
        /// <see cref="MeleeChargeMath.IsCharging"/>, which owns the arithmetic and the constants so the
        /// rule can be executed offline (this class cannot: <c>Vector2</c> makes every fixture that
        /// touches it die with an <c>ECall</c> security exception in the offline wall).
        /// </summary>
        private bool IsCharging() =>
            MeleeChargeMath.IsCharging(_def.meleePowerAttack, State.TAttack, State.Pow, _rapidAct);

        /// <summary>
        /// mtip 0 — the swing-arc sweep (WClub.as:378-408).
        ///
        /// Bounds are <c>t_attack &gt;= rapid_act/2 &amp;&amp; t_attack &lt; rapid_act*5/6</c>
        /// (<c>:378</c>) — <b>identical to Thrust's</b>; only the swept geometry differs. This read
        /// <c>TAttack &gt; rapid*1/6</c> until 2026-10-03, which opened the window a third of the
        /// attack early and made it twice as long, so a club damaged during its own wind-up.
        /// </summary>
        private void UpdateHorizontalWindow()
        {
            float rapid = _rapidAct;
            if (State.TAttack < rapid / 2f || State.TAttack >= rapid * 5f / 6f)
            {
                EndStrikeWindow();
                return;
            }

            // AS3 sweeps `X + cos2 * (mindlina + i*stepdlina)` (:399-400): anchored on the weapon's
            // sprung position and the BLADE angle, not re-projected from the hold point along the
            // aim. `_minDlina` is where that fan starts — the data currently sets minlong == long on
            // every melee asset, so the fan collapses to the single tip below and the swept segment
            // is the tip's own motion since the previous frame.
            Vector2 weaponPos = new Vector2(State.X, State.Y);
            Vector2 tip = weaponPos + new Vector2(Mathf.Cos(State.Rot), Mathf.Sin(State.Rot)) * _dlina;

            BeginOrExtendStrike(tip);
        }

        /// <summary>
        /// mtip 1 — the lunge: one line pushed out by anim * atDlina (WClub.as:435-454).
        ///
        /// <para><b>Projected along <see cref="WeaponRuntimeState.Rot"/>, not along a fresh
        /// weapon→cursor vector.</b> AS3 factors the lunge out of <c>cos2/sin2</c> — the same
        /// <c>cos(rot)/sin(rot)</c> it just wrote at <c>:430-434</c> — so the blade, the sprite and the
        /// sweep are one direction. Re-deriving a direction from the weapon's own position (as this
        /// did) put the sweep on a slightly different line than the drawn spear as soon as the spring
        /// had moved the weapon off the body's aim axis.</para>
        /// </summary>
        private void UpdateThrustWindow()
        {
            float rapid = _rapidAct;
            if (State.TAttack < rapid / 2f || State.TAttack >= rapid * 5f / 6f)
            {
                EndStrikeWindow();
                return;
            }

            // AS3: _loc6_ = X + cos2 * dlina + plX, with plX = cos2 * anim * atDlina.
            // Factoring cos2 out gives dir * (dlina + anim * atDlina) along the blade's own angle.
            Vector2 weaponPos = new Vector2(State.X, State.Y);
            Vector2 dir = new Vector2(Mathf.Cos(State.Rot), Mathf.Sin(State.Rot));
            Vector2 tip = weaponPos + dir * (_dlina + _anim * AtDlina);

            BeginOrExtendStrike(tip);
        }

        /// <summary>
        /// mtip 2 — one bindMove from mindlina to dlina, taken on the frame t_attack == 1
        /// (WClub.as:469-483), i.e. once, at the END of the attack.
        ///
        /// The damage plan is <b>not</b> emitted here: AS3 arms the bullet in <c>shoot()</c>, called
        /// once from <c>weaponAttack()</c> at attack start for every mtip (<c>:674</c>); this branch
        /// only performs the sweep. See <see cref="Shoot"/>.
        /// </summary>
        private void UpdateOverheadWindow()
        {
            if (State.TAttack != 1)
            {
                EndStrikeWindow();
                return;
            }

            // cos2/sin2 of `rot` (WClub.as:467-468 then :473) — the same single angle the sprite is
            // drawn at. See UpdateThrustWindow for why this is not a weapon→cursor vector.
            Vector2 weaponPos = new Vector2(State.X, State.Y);
            Vector2 dir       = new Vector2(Mathf.Cos(State.Rot), Mathf.Sin(State.Rot));

            HitVolume?.SetActive(true);
            HitVolume?.BindMove(weaponPos + dir * _minDlina, weaponPos + dir * _dlina);

            _prevTip        = weaponPos + dir * _dlina;
            _inStrikeWindow = true;
        }

        /// <summary>Open the strike window on the first active frame, then sweep prevTip → tip.</summary>
        private void BeginOrExtendStrike(Vector2 tip)
        {
            if (!_inStrikeWindow)
            {
                _prevTip        = tip;
                _inStrikeWindow = true;
                HitVolume?.SetActive(true);
            }

            HitVolume?.BindMove(_prevTip, tip);
            _prevTip = tip;
        }

        private void EndStrikeWindow()
        {
            if (!_inStrikeWindow) return;
            HitVolume?.SetActive(false);
            _inStrikeWindow = false;
        }

        /// <summary>
        /// The weapon's drawn angle — AS3's <c>rot</c>, set inside each mtip branch
        /// (<c>WClub.as:377</c> / <c>:430</c> / <c>:466</c>): the anim-driven swing arc for a
        /// horizontal swing, straight at the aim cell for a thrust or an overhead.
        ///
        /// <para><b>Aimed from the body's centre, not from the weapon.</b> AS3 rotates about
        /// <c>(owner.X, owner.Y - owner.scY/2)</c> — the middle of the character — while the blade is
        /// projected from the weapon's own <c>X/Y</c>. Those are different points once the spring has
        /// let the weapon drift out to the cursor, and using the weapon's position as the origin (as
        /// this did) tilts a thrust and an overhead away from the cursor by exactly that drift.</para>
        ///
        /// <para>Factored out because the power charge has to re-derive it. AS3 sets <c>anim</c> and
        /// then <c>rot</c> in the same pass (<c>:342</c> then <c>:377</c>), so the first charging frame
        /// must show the pinned <c>-1/4</c> pose immediately. This controller computes <c>rot</c> in
        /// the position phase, before the hit-window phase that decides to charge, so without this the
        /// charge would display one frame late. Two copies of the formula would let the charge and the
        /// normal path drift apart.</para>
        ///
        /// <para><b>The swing's angle is the one that needs the Y mirror written out.</b> It comes from
        /// <see cref="MeleeSpringMath.HorizontalSwingRotRadians"/>, which negates the oracle's Flash
        /// angle once — see there for the reported symptom. A thrust and an overhead do not: their
        /// <c>atan2</c> runs on already-mirrored coordinates, so the Y subtraction negates for free,
        /// and negating the result here as well would put <i>them</i> upside down.</para>
        /// </summary>
        private float ComputeRot(float bodyX, float bodyCentreY) => _def.meleeType == MeleeType.Horizontal
            ? MeleeSpringMath.HorizontalSwingRotRadians(_anim, _storona)
            : Mathf.Atan2(_celY - bodyCentreY, _celX - bodyX);

        // ── Helpers ───────────────────────────────────────────────────────────

        /// <summary>
        /// Animate the swing arc: AS3's three-phase formula driven by <c>t_attack</c> against
        /// <c>rapid_act</c> (<c>WClub.as:362-374</c>).
        ///
        /// <para>All three phases are evaluated on the same <c>norm = t_attack / rapid_act</c>, which
        /// runs 1 → 0 across the attack, so the value is <b>continuous at both seams</b>: late meets
        /// mid at <c>norm = 5/6</c> (both <c>-0.25</c>), and mid meets early at <c>norm = 1/2</c>
        /// (both <c>1.0</c>). The early branch read <c>1 - norm*2</c> until 2026-10-03 — the oracle's
        /// <c>t_attack*2/rapid_act</c> (<c>:372</c>) inverted. That reversed the arc over the back
        /// half of every swing and broke the <c>1/2</c> seam with a jump from 1.0 straight down to
        /// 0.0.</para>
        /// </summary>
        private void UpdateAnim()
        {
            if (State.TAttack <= 0)
            {
                _anim = 0f;
                return;
            }

            float t    = State.TAttack;
            // AS3 normalises anim by rapid_act (WClub.as:362-374: every phase test is
            // `t_attack >= rapid_act * k`), so the arc keeps its shape when a speed perk
            // shortens the swing rather than playing a truncated version of it.
            float rap  = _rapidAct;
            float norm = t / rap;   // 1→0 as attack progresses

            // AS3 three-phase — one `norm` in all three, which is what makes the seams meet:
            //   late  (norm >= 5/6): anim = -(1 - norm) * 1.5
            //   mid   (norm >= 1/2): anim = -0.25 + ((1 - norm) - 1/6) * 3.75
            //   early (norm <  1/2): anim = norm * 2
            if (norm >= 5f / 6f)
                _anim = -(1f - norm) * 1.5f;
            else if (norm >= 0.5f)
                _anim = -0.25f + ((1f - norm) - 1f / 6f) * 3.75f;
            else
                _anim = norm * 2f;
        }
    }
}
