using System;

namespace PFE.Systems.Magic
{
    /// <summary>
    /// The arithmetic of the four spell effects that are not already covered by
    /// <see cref="PFE.Systems.Combat.SpellBlastMath"/> — <c>sp_kdash</c>, <c>sp_mwall</c>,
    /// <c>sp_gwall</c> and <c>sp_invulner</c>, all from <c>fe/unit/Spell.as:299-483</c>.
    ///
    /// <para><b>Unity-free on purpose</b>, exactly like <c>SpellBlastMath</c>: the effects are written
    /// by a live adapter that owns a <c>UnitController</c> or a <c>RoomInstance</c>, and that adapter
    /// cannot run in the offline harness. Everything that can be pinned as a number is pinned here
    /// instead, so a fixture can prove the formula without an editor.</para>
    ///
    /// <para><b>Every constant carries its oracle line.</b> The project's standing rule is that a gap
    /// is named rather than hidden, and the same applies to a magic number: <c>60</c> is the wall's
    /// drop, <c>40</c> is one tile, <c>3</c> is the blood multiplier, and none of them may be
    /// re-derived at a call site.</para>
    /// </summary>
    public static class SpellEffectMath
    {
        // ── sp_kdash (Spell.as:335-369) ──────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>_loc5_ = this.dam * (1 + (this.power - 1) * 0.5)</c> — the dash's target speed in
        /// <b>pixels per 30 Hz frame</b>.
        ///
        /// <para><b>It is a speed, not damage.</b> <c>sp_kdash</c>'s <c>dam='20'</c> is the velocity
        /// ceiling, exactly as <c>sp_blast</c>'s is; the effect never calls <c>damage()</c>. At
        /// <c>power == 1</c> the term collapses to <c>dam</c>; a raised <c>telePower</c> scales it by
        /// half its excess, so <c>power 2</c> is 1.5× rather than 2×.</para>
        /// </summary>
        public static float KdashSpeed(float damage, float power)
            => damage * (1f + (power - 1f) * 0.5f);

        /// <summary>
        /// The <c>_loc6_</c> frame count (<c>:350-358</c>) — how long <c>kdash_t</c> stays armed.
        ///
        /// <code>
        /// _loc6_ = 15;
        /// if(_loc5_ &gt; _loc3_ / 15) _loc6_ = round(_loc3_ / _loc5_) + 1;
        /// if(_loc6_ &lt; 7) _loc6_ = 7;
        /// </code>
        ///
        /// <para><b>The <c>15</c> in the test is the initial value, not the running one</b>, so the
        /// condition is "the dash would cross the gap in under 15 frames". A longer dash is stretched to
        /// the crossing time; a short one keeps 15; and 7 is the floor so even a point-blank dash holds
        /// the no-gravity window for a quarter second.</para>
        /// </summary>
        public static int KdashFrames(float speed, float distance)
        {
            const int Initial = 15;
            int frames = Initial;

            if (distance > 0f && speed > distance / Initial)
                frames = RoundHalfUp(distance / speed) + 1;

            if (frames < 7) frames = 7;
            return frames;
        }

        /// <summary>
        /// How many frames of the dash also grant <c>throu</c> — the platform drop-through half of
        /// <c>UnitPlayer.as:2640</c>: <c>throu = … || this.kdash_t &gt; 3</c>.
        ///
        /// <para><b>Why a window and not the whole dash.</b> The oracle ORs the dash counter into
        /// <c>throu</c> with a strict <c>&gt; 3</c>, so a dash of <c>n</c> frames drops through a
        /// one-way shelf for its first <c>n - 3</c> frames and then stops — the last three frames are
        /// for landing on the shelf you dashed onto. A dash of 3 frames or fewer never drops through,
        /// which is why this clamps at zero instead of going negative: the port would otherwise arm a
        /// timer that is already expired.</para>
        ///
        /// <para><b>Measured from the dash, not from the clock.</b> The caller turns this into seconds
        /// and arms <c>platformDropTimer</c>, the same field the down double-tap uses, so the window
        /// expires on the motor's own step and needs no second counter on the wire.</para>
        /// </summary>
        public static int KdashDropThroughFrames(int frames) => frames > 3 ? frames - 3 : 0;

        /// <summary>
        /// <c>Obj.norma(v, speed)</c> (<c>Obj.as:248-256</c>) — clamp the vector's <b>length</b> to
        /// <paramref name="speed"/>, keeping its direction. A vector already shorter is untouched.
        ///
        /// <para><b>Zero length is a no-op, not a divide-by-zero.</b> The oracle's guard is the squared
        /// test itself (<c>x² + y² &gt; speed²</c>), which is false at the origin, so no branch ever
        /// divides there.</para>
        /// </summary>
        public static void ClampIncrement(ref float x, ref float y, float speed)
        {
            if (speed <= 0f) return;

            float squared = x * x + y * y;
            if (squared <= speed * speed) return;

            double length = Math.Sqrt(squared);
            x = (float)(x * speed / length);
            y = (float)(y * speed / length);
        }

        // ── sp_mwall (Spell.as:299-308) ──────────────────────────────────────────────────────────────

        /// <summary><c>_loc1_.maxhp = this.hp * this.power; _loc1_.hp = _loc1_.maxhp;</c>.</summary>
        public static float MagicWallHp(float hp, float power) => hp * power;

        /// <summary>
        /// The <c>60</c> in <c>createUnit("mwall", this.cx, this.cy + 60, true)</c> — the wall is
        /// spawned <b>below</b> the aim point, so it stands on the floor under the cursor rather than
        /// through it.
        ///
        /// <para><b>AS3's <c>+</c> is downward</b> (<c>y</c> runs down); the port's <c>y</c> runs up, so
        /// the adapter subtracts. The sign flip lives at that boundary, not here.</para>
        /// </summary>
        public const float MagicWallDropPixels = 60f;

        // ── sp_gwall (Spell.as:441-466) ──────────────────────────────────────────────────────────────

        /// <summary>
        /// The three probe rows, in the oracle's order, expressed as <b>port row offsets</b> from the
        /// aim tile.
        ///
        /// <para><b>Why the signs are <c>+1, 0, -1</c> and not <c>-1, 0, +1</c>.</b> AS3 probes
        /// <c>cy - 40</c>, <c>cy</c>, <c>cy + 40</c> with <c>y</c> running down, so the first probe is
        /// the tile <i>above</i>. The port's tile rows run up from the floor, so "above" is
        /// <c>row + 1</c>. The order matters only because the oracle's <c>est</c> is set by the first
        /// probe that lands, and all three share it.</para>
        ///
        /// <para><b>±40 is exactly one tile</b> (<c>Tile.tileX/tileY</c> are 40 in every shipped room),
        /// so <c>floor((cy ± 40) / 40)</c> is always one row away regardless of where in the cell
        /// <c>cy</c> sits. The port can therefore offset the <i>row index</i> and land on the same
        /// cell the oracle does, without a pixel round trip.</para>
        /// </summary>
        public static readonly int[] GhostWallRowOffsets = { 1, 0, -1 };

        /// <summary><c>_loc3_.t_ghost = Math.round(this.dam * this.power)</c> — the lifetime in seconds.</summary>
        public static int GhostWallTicks(float damage, float power) => RoundHalfUp(damage * power);

        /// <summary>
        /// <c>Location.testTile</c> (<c>Location.as:2688-2708</c>) — may a ghost wall be stamped on
        /// this tile? The tile must be empty of anything already physical.
        ///
        /// <para><b>The unit-overlap half is not here.</b> It needs the room's unit list and each body's
        /// box, which is exactly the part that cannot run offline. The caller supplies the result as
        /// <paramref name="blockedByUnit"/>; this method owns the tile-side conditions only, and names
        /// them individually so a fixture can break one at a time.</para>
        /// </summary>
        /// <param name="solid">AS3 <c>phis &gt; 0</c>.</param>
        /// <param name="ladder">AS3 <c>stair != 0</c>.</param>
        /// <param name="water">AS3 <c>water != 0</c>.</param>
        /// <param name="door">AS3 <c>door</c>.</param>
        /// <param name="blockedByUnit">Some non-<c>transT</c> unit already overlaps the cell.</param>
        public static bool CanStampGhostWall(bool solid, bool ladder, bool water, bool door, bool blockedByUnit)
            => !solid && !ladder && !water && !door && !blockedByUnit;

        // ── sp_invulner (Spell.as:468-483) ───────────────────────────────────────────────────────────

        /// <summary>
        /// <c>if(this.gg.pers.bloodHP &lt;= this.dam * 3) this.est = 0;</c> — the shield may only be
        /// bought while the caster can <i>afford</i> the blood it costs.
        ///
        /// <para><b>Inclusive at the boundary</b> (<c>&lt;=</c>): a caster at exactly
        /// <c>dam * 3</c> is refused. The cost is <c>dam</c>, so the guard leaves two thirds of the
        /// threshold as headroom — the effect cannot itself kill the caster, which is why the comparison
        /// is <c>3×</c> and not <c>1×</c>.</para>
        /// </summary>
        public static bool BloodShieldPayable(float bloodHp, float damage)
            => bloodHp > damage * 3f;

        /// <summary>
        /// AS3 <c>Math.round</c> — round half <b>away from zero</b>. The port must not use
        /// <see cref="Math.Round(double)"/> here: its default is banker's rounding, so
        /// <c>round(2.5)</c> would answer 2 where the oracle answers 3. Every input on this path is
        /// non-negative, so "away from zero" is simply <c>floor(x + 0.5)</c>.
        /// </summary>
        private static int RoundHalfUp(float value)
            => value <= 0f ? 0 : (int)Math.Floor(value + 0.5f);
    }
}
