using System;
using UnityEngine;

namespace PFE.Systems.Weapons
{
    /// <summary>
    /// AS3's <b>isLine</b> — "is the straight line from the weapon to the blade tip clear of geometry?"
    /// — as pure arithmetic: sub-step the segment in at most <c>World.maxdelta</c> pixels and ask
    /// whether a solid cell occupies the sample point.
    ///
    /// <para><b>Why melee needs this, and why it is melee-only.</b> A swing <i>is</i> a <c>Bullet</c> in
    /// the oracle (<c>WClub.as:148-156</c>), and <c>WClub.as:161-162</c> is the <b>only</b> writer of
    /// <c>checkLine</c> in the whole tree — so the gate is not "bullets stop at walls", it is
    /// "a club cannot reach through one". <c>Bullet.run()</c> applies it inside the unit loop, before
    /// the hit is resolved (<c>weapon/Bullet.as:515-519</c>):</para>
    /// <code>
    /// if(this.checkLine &amp;&amp; this.weap &amp;&amp; !this.weap.isLine(X,Y)) { this.off = true; return; }
    /// </code>
    /// <para><c>Weapon.isLine</c> forwards to <c>owner.loc.isLine(weaponX, weaponY, X, Y)</c>
    /// (<c>Weapon.as:1658-1665</c>), i.e. from the <i>weapon's</i> position to the <i>bullet's</i> —
    /// the blade tip. A ranged shot carries no <c>weap</c> line gate at all.</para>
    ///
    /// <para><b>The oracle's arithmetic, exactly</b> (<c>Location.as:2368-2388</c>):</para>
    /// <code>
    /// var dx = x2 - x1, dy = y2 - y1;
    /// var n  = Math.floor(Math.max(Math.abs(dx), Math.abs(dy)) / World.maxdelta) + 1;
    /// for (var i = 1; i &lt; n; i++) {                      // endpoints EXCLUDED
    ///    var t = tileAt(floor(x1 + dx*i/n), floor(y1 + dy*i/n));
    ///    if (t.phis == 1 &amp;&amp; pointInside(t.phX1..phX2, t.phY1..phY2)) return false;   // blocked
    /// }
    /// return true;
    /// </code>
    ///
    /// <para><b>Three details that are easy to get wrong and that the oracle is explicit about.</b>
    /// <list type="number">
    /// <item><b><c>phis == 1</c> only.</b> Not <c>2</c>. A closed grate is <c>phis == 2</c>, and AS3
    /// only ever blocks those in the cell a round spawned in — so a club swings straight through a
    /// grate. Reading the port's <see cref="PFE.Data.Definitions.Map.TilePhysicsType.Wall"/> here
    /// would block on grates too, which is the opposite of the oracle.</item>
    /// <item><b>Both endpoints are skipped</b> — the loop starts at 1 and stops below <c>n</c>. The
    /// origin is the weapon, which sits <i>inside</i> the wielder and can share a cell with geometry;
    /// the far end is the tip, and the tip's own tile contact is the separate <c>tilehit</c> path
    /// (<see cref="MeleeTileSweepMath"/>).</item>
    /// <item><b>The sample point must be inside the tile's physical bounds</b>, not merely inside its
    /// cell. For a plain wall the two agree; for a shelf or a ramp they do not, and a point in the
    /// cell but outside the shape is not a block.</item>
    /// </list></para>
    ///
    /// <para><b>Unity-free on purpose.</b> The tile lookup is injected as a predicate, so this
    /// arithmetic can be linked into a console harness and executed against deliberately-wrong
    /// variants without a <c>GameObject</c>, a collider or an engine — the same reason
    /// <see cref="MeleeTileSweepMath"/> and <see cref="UnitSweepMath"/> are written this way.</para>
    /// </summary>
    public static class MeleeLineOfSightMath
    {
        /// <summary>
        /// True when the segment from (<paramref name="fromX"/>, <paramref name="fromY"/>) to
        /// (<paramref name="toX"/>, <paramref name="toY"/>) passes through something the caller calls
        /// blocking — AS3's <c>!isLine(...)</c>.
        /// </summary>
        /// <param name="isBlockingAtPx">
        /// "Does a solid (<c>phis == 1</c>) surface occupy this world-pixel position?" — the caller's
        /// tile lookup. A predicate rather than a tile list because AS3 asks by <i>position</i>
        /// (<c>loc.getAbsTile(floor(x), floor(y))</c>), not by iterating candidates.
        /// </param>
        /// <param name="maxDeltaPx">
        /// AS3 <c>World.maxdelta</c> (<c>World.as:52</c>) — <c>9</c>. Exposed only so a fixture can
        /// drive the sample count directly; every production call uses the default.
        /// </param>
        /// <returns>
        /// True when a sample landed on a blocking surface. A segment shorter than one sub-step is
        /// never blocked — <c>n == 1</c>, the loop does not run — which is the oracle's own answer and
        /// the reason a point-blank swing cannot be cancelled by the cell the wielder stands in.
        /// </returns>
        public static bool IsBlocked(
            float fromX, float fromY, float toX, float toY,
            Func<float, float, bool> isBlockingAtPx,
            float maxDeltaPx = UnitSweepMath.MaxDeltaPx)
        {
            if (isBlockingAtPx == null) return false;

            float dx = toX - fromX;
            float dy = toY - fromY;

            int steps = UnitSweepMath.StepsFor(dx, dy, maxDeltaPx);

            // `for (i = 1; i < n; i++)` — the endpoints are excluded by construction, not by a test.
            // In double, because AS3's Numbers are doubles: `x1 + dx * i / n` evaluated in single
            // precision can land on the other side of a cell boundary at exactly 9 px steps, and the
            // oracle's answer at that boundary is the one that matters.
            for (int i = 1; i < steps; i++)
            {
                double t = (double)i / steps;
                float px = (float)(fromX + dx * t);
                float py = (float)(fromY + dy * t);

                if (isBlockingAtPx(px, py)) return true;
            }

            return false;
        }

        public const float InteractionEyeHeightFraction = 0.75f;

        public static Vector2 InteractionEyePointPx(Vector2 ownerFeetPx, float bodyHeightPx)
        {
            return new Vector2(ownerFeetPx.x, ownerFeetPx.y + bodyHeightPx * InteractionEyeHeightFraction);
        }

        public static bool IsBlocked(
            Vector2 fromPx, Vector2 toPx,
            Func<Vector2, bool> isBlockingAtPx,
            float maxDeltaPx = UnitSweepMath.MaxDeltaPx)
        {
            if (isBlockingAtPx == null) return false;

            return IsBlocked(
                fromPx.x, fromPx.y, toPx.x, toPx.y,
                (x, y) => isBlockingAtPx(new Vector2(x, y)),
                maxDeltaPx);
        }

        public static bool IsInteractionBlocked(
            Vector2 ownerFeetPx, float bodyHeightPx, Vector2 targetCentrePx,
            Func<Vector2, bool> isBlockingAtPx)
        {
            return IsBlocked(InteractionEyePointPx(ownerFeetPx, bodyHeightPx), targetCentrePx, isBlockingAtPx);
        }

        /// <summary>
        /// AS3 <c>WClub.lineCel()</c> (<c>WClub.as:208-230</c>) / <c>UnitPlayer.lineCel()</c>
        /// (<c>UnitPlayer.as:2966-2990</c>) — clamp the aim point to the first blocking sample along
        /// the segment from the weapon's origin, so the blade never reaches through a wall.
        ///
        /// <para>Both oracle versions walk the sub-step grid at <c>World.maxdelta</c> and, on the first
        /// sample that lands inside a solid cell's physical bounds, leave the cell at <b>that blocking
        /// sample</b> and return failure (0). The aim point itself is therefore the near face of the
        /// wall — far enough for the tile sweep to damage the wall the swing hit, never far enough to
        /// reach an enemy behind it.</para>
        ///
        /// <para>The final sample (<paramref name="aimPx"/>) is included here, so an aim point that is
        /// itself inside a wall is also clamped instead of being accepted. When no sample blocks, the
        /// original aim point is returned unchanged, matching <c>UnitPlayer.lineCel()</c>'s success
        /// path.</para>
        /// </summary>
        public static Vector2 ClampAimToFirstWall(
            Vector2 originPx, Vector2 aimPx,
            Func<Vector2, bool> isBlockingAtPx,
            float maxDeltaPx = UnitSweepMath.MaxDeltaPx)
        {
            if (isBlockingAtPx == null) return aimPx;

            float dx = aimPx.x - originPx.x;
            float dy = aimPx.y - originPx.y;
            float step = maxDeltaPx > 0f ? maxDeltaPx : UnitSweepMath.MaxDeltaPx;
            int steps = Math.Max(1, (int)Math.Floor(Math.Max(Math.Abs(dx), Math.Abs(dy)) / step) + 1);

            for (int i = 1; i <= steps; i++)
            {
                double t = (double)i / steps;
                Vector2 samplePx = new Vector2(
                    (float)(originPx.x + dx * t),
                    (float)(originPx.y + dy * t));

                if (isBlockingAtPx(samplePx)) return samplePx;
            }

            return aimPx;
        }
    }
}
