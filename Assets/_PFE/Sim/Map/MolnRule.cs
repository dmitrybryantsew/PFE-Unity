namespace PFE.Systems.Map
{
    /// <summary>
    /// The arithmetic of AS3's periodic lightning emitter — <c>Box.as:554-569</c> (the countdown) and
    /// <c>Box.as:730-743</c> (<c>attMoln</c>, the discharge), as pure functions of their arguments.
    ///
    /// <para><b>What the mechanic is.</b> A prop authored <c>moln="N" period="P"</c> is a live emitter:
    /// every <c>P</c> ticks it fires, and every unit whose body overlaps the prop's own rectangle takes
    /// <c>N</c> <c>D_SPARK</c> damage. The <c>moln</c> challenge room is forty-seven of them in a row —
    /// a gauntlet of floor plates that you time your crossing against. Without the timer the room is a
    /// walk to the safe; the audit found all forty-seven inert.</para>
    ///
    /// <para><b>Why extracted.</b> Same reason as <c>UnitStatusMath</c>: the countdown lives on a prop
    /// record and the discharge needs a scene full of colliders, so a test written against either would
    /// need an engine. Two numbers in, one bool out, is assertable offline and cannot drift.</para>
    ///
    /// <para><b>The oracle, verbatim</b> (<c>fe/loc/Box.as</c>):</para>
    /// <code>
    /// // :554-569, inside Box.step()
    /// if(this.molnDam &gt; 0) {
    ///    ++this.moln_t;
    ///    if(this.moln_t &gt;= this.molnPeriod) {
    ///       this.moln_t = 0;
    ///       this.attMoln();
    ///       try { vis.gotoAndPlay("moln"); } catch(err:*) {}
    ///    }
    /// }
    ///
    /// // :730-743
    /// public function attMoln() : * {
    ///    for each(_loc1_ in loc.units) {
    ///       if(!(_loc1_ == null || (_loc1_ as Unit).sost == 4)) {
    ///          if(!(_loc1_.X1 &gt;= X2 || _loc1_.X2 &lt;= X1 ||
    ///               _loc1_.Y1 &gt;= Y2 || _loc1_.Y2 &lt;= Y1)) {
    ///             _loc1_.udarBox(this);
    ///          }
    ///       }
    ///    }
    /// }
    /// </code>
    ///
    /// <para><b>Two details that are easy to "fix" into a behaviour change.</b></para>
    /// <list type="bullet">
    /// <item><b>The counter is incremented, then tested, then reset to zero — not to the overshoot.</b>
    /// A tick that fires does <i>not</i> carry the remainder forward, so the period is exact rather than
    /// drift-free; a room stepped at a variable rate would drift and the oracle does not. <c>Step</c>
    /// keeps that.</item>
    /// <item><b><c>period = 0</c> fires every tick</b>, because <c>++t</c> makes <c>t = 1</c> and
    /// <c>1 &gt;= 0</c>. That is not a division-by-zero to guard against; it is the oracle's answer for
    /// a prop that authors a period of zero, and no shipped prop does. Clamping it to 1 would be a
    /// silent change of a value the data owns.</item>
    /// </list>
    ///
    /// <para><b>The overlap test is the oracle's, including its half-open edges.</b> Every comparison
    /// is <c>&gt;=</c> / <c>&lt;=</c> against the neighbour's far edge, so two rectangles that share
    /// exactly one pixel column do <b>not</b> overlap — a unit standing precisely on the plate's right
    /// edge is outside it. The port's other rect predicates (<c>Area</c>, <c>trap</c>) use the same
    /// shape; this one is written out rather than reusing <c>Rect.Overlaps</c> so the boundary is
    /// visible and pinnable.</para>
    /// </summary>
    public static class MolnRule
    {
        /// <summary>
        /// AS3 <c>Box.molnPeriod</c>'s declared default (<c>Box.as:78</c>, <c>molnPeriod:int = 60</c>) —
        /// two seconds at 30 fps, used by every prop that authors <c>moln</c> without a <c>period</c>.
        /// </summary>
        public const int DefaultPeriodTicks = 60;

        /// <summary>
        /// One <c>Box.step</c> of the countdown. Returns <c>true</c> on the tick the bolt fires, and
        /// resets the counter on that same tick.
        ///
        /// <para><b><paramref name="ticks"/> is the prop's live <c>moln_t</c>, not a frame number.</b>
        /// It starts at the placement's <c>phase</c> (<c>Box.as:371</c>) so a row of plates does not
        /// discharge in unison, and it is deliberately <b>not</b> saved: AS3's <c>Box.save</c> writes
        /// the prop's transform and open state, not this counter, so a reload restarts the cycle from
        /// the authored phase. Saving it would put a half-spent period into a save file that a
        /// different frame rate would finish at a different moment — the same reasoning
        /// <c>MapObjectRuntimeStateData.autoCloseTicks</c> records.</para>
        /// </summary>
        public static bool Step(ref int ticks, int period)
        {
            ticks++;

            if (ticks >= period)
            {
                ticks = 0;
                return true;
            }

            return false;
        }

        /// <summary>
        /// AS3 <c>attMoln</c>'s rectangle test, with the four edges of each body supplied directly.
        ///
        /// <para><b>Arguments are min/max pairs per axis</b> — <c>X1 &lt; X2</c> and <c>Y1 &lt; Y2</c> —
        /// because AS3's <c>Y1</c> is a top edge in a y-down frame and the port's <c>yMin</c> is a bottom
        /// edge in a y-up one. The oracle's test is symmetric in each axis (it only compares a body's
        /// min against the other's max), so it is orientation-free <i>provided</i> the caller passes
        /// min/max and not the AS3 field names — which is exactly why this signature does not say
        /// <c>Y1</c>/<c>Y2</c>.</para>
        /// </summary>
        public static bool Overlaps(
            float aMinX, float aMaxX, float aMinY, float aMaxY,
            float bMinX, float bMaxX, float bMinY, float bMaxY)
        {
            return !(aMinX >= bMaxX || aMaxX <= bMinX || aMinY >= bMaxY || aMaxY <= bMinY);
        }
    }
}
