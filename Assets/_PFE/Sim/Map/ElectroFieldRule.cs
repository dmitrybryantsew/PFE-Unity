namespace PFE.Systems.Map
{
    /// <summary>
    /// The arithmetic of AS3's electric floor — <c>Location.electroCheck</c>
    /// (<c>Location.as:2887-2898</c>, and the same fold inlined at <c>:2029-2035</c>) and
    /// <c>UnitPlayer</c>'s shock branch (<c>UnitPlayer.as:1553-1570</c>), as pure functions.
    ///
    /// <para><b>What the mechanic is.</b> A prop authored <c>electro="N"</c> is a live plate. While at
    /// least one such plate in the room is <b>closed</b>, the room's <c>electroDam</c> is the largest of
    /// their values; a player who is standing on a <b>metal</b> surface (or is in water, or is clinging
    /// to a wall) takes that much <c>D_SPARK</c> damage every twenty ticks. The <c>electro</c> challenge
    /// room is a metal floor with one switch on it: the whole room is the hazard.</para>
    ///
    /// <para><b>The oracle</b> (<c>fe/loc/Location.as</c>):</para>
    /// <code>
    /// public function electroCheck() : * {
    ///    this.electroDam = 0;
    ///    for each(_loc1_ in this.objs) {
    ///       if(_loc1_ is Box &amp;&amp; (_loc1_ as Box).electroDam &gt; this.electroDam &amp;&amp; !_loc1_.inter.open) {
    ///          this.electroDam = (_loc1_ as Box).electroDam;
    ///       }
    ///    }
    /// }
    /// </code>
    /// <para>and (<c>fe/unit/UnitPlayer.as</c>):</para>
    /// <code>
    /// if(this.isStayDam &gt; 0) { --this.isStayDam; }
    /// if(loc.electroDam &gt; 0 &amp;&amp; this.isStayDam == 0) {
    ///    if(stay &amp;&amp; stayMat == 1 || isLaz || inWater || tykMat == 1) {
    ///       this.isStayDam = 20;
    ///       this.electroDamage();
    ///    }
    /// }
    /// </code>
    ///
    /// <para><b>Three things this type pins that are easy to get backwards.</b></para>
    /// <list type="bullet">
    /// <item><b>An OPEN plate contributes nothing</b> — <c>!_loc1_.inter.open</c>. So the switch turns
    /// the floor <i>off</i> by opening, which is the opposite of the intuition a "power panel" invites,
    /// and it is why <c>ElectroCheck</c>'s banner prints <c>electroOff</c> when the field reads zero
    /// (<c>Interact.as:1606-1620</c>).</item>
    /// <item><b>The fold is a maximum, not a sum</b> — two closed plates do not stack.</item>
    /// <item><b>The cooldown is set before the damage and is twenty ticks</b> (<c>:1560</c>), while the
    /// <i>entry</i> grace is forty-five (<c>:673</c>). Using 45 for both would make the floor hurt once
    /// per 1.5 s instead of once per 0.67 s; using 20 for both would remove the grace you are meant to
    /// have on walking in.</item>
    /// </list>
    /// </summary>
    public static class ElectroFieldRule
    {
        /// <summary>
        /// AS3 <c>UnitPlayer.as:1560</c> — <c>this.isStayDam = 20;</c>, the gap between two shocks.
        /// </summary>
        public const int ShockCooldownTicks = 20;

        /// <summary>
        /// AS3 <c>UnitPlayer.as:671-674</c> — <c>inLoc</c> arms <c>this.isStayDam = 45</c> when the
        /// player enters a room whose field is live, and shows the <c>electroOn</c> banner. The grace is
        /// longer than the shock gap on purpose: it is the time you get to find the switch before the
        /// floor starts eating you.
        /// </summary>
        public const int EntryGraceTicks = 45;

        /// <summary>
        /// AS3 <c>Tile.mat == 1</c> — metal, the one material a live field conducts through. The same
        /// index <c>TileMaterialRules.MetalMat</c> names for the impact sounds.
        /// </summary>
        public const int ConductingMaterial = 1;

        /// <summary>
        /// One plate's contribution to the room's field: its own value when it is <b>closed</b>, and
        /// zero when it is open or carries no charge.
        ///
        /// <para><b>The open test is not "the plate is a switch that was pressed".</b> Every
        /// <c>elpanel</c> in the shipped data is a container-like prop whose <c>open</c> bit is the
        /// room's own, so a save that restored a room with the panel open restores a dead floor — which
        /// is what the oracle does, because <c>inter.open</c> is saved.</para>
        /// </summary>
        public static float Contribution(bool open, float electro)
        {
            return open || electro <= 0f ? 0f : electro;
        }

        /// <summary>
        /// The fold: <c>this.electroDam = 0; for each ... if(electroDam &gt; this.electroDam)</c>.
        /// Strictly greater, so the first plate to reach a given value wins and a later equal one
        /// changes nothing — observable only through the object order, which is why it is stated.
        /// </summary>
        public static float Stronger(float current, float contribution)
        {
            return contribution > current ? contribution : current;
        }

        /// <summary>
        /// Whether this tick shocks the body — <c>loc.electroDam &gt; 0 &amp;&amp; isStayDam == 0</c> and
        /// the grounding test <c>stay &amp;&amp; stayMat == 1 || isLaz || inWater || tykMat == 1</c>.
        ///
        /// <para><b>The four grounding arms, and which the port supplies.</b>
        /// <paramref name="onConductingSurface"/> is <c>stay &amp;&amp; stayMat == 1</c>, the ordinary
        /// "standing on the metal floor" case and the one the <c>electro</c> room is built around.
        /// <paramref name="inWater"/> is the puddle. The oracle's other two — <c>isLaz</c> (clinging to
        /// a wall) and <c>tykMat == 1</c> (brushing a metal surface mid-air) — are per-tick collision
        /// flags the port's physics does not publish, so they are <b>not modelled</b>; a player who
        /// jumps and clips a metal wall takes nothing here that the oracle would have charged him.
        /// Recorded rather than hidden, and in the harmless direction: no shipped room's solution
        /// depends on being shocked in mid-air.</para>
        /// </summary>
        public static bool Shocks(bool onConductingSurface, bool inWater, float field, int cooldownTicks)
        {
            return field > 0f && cooldownTicks <= 0 && (onConductingSurface || inWater);
        }

        /// <summary>
        /// The cooldown's own countdown — <c>if(this.isStayDam &gt; 0) { --this.isStayDam; }</c>, run
        /// <b>before</b> <see cref="Shocks"/> on the same tick, and clamped at zero so a long absence
        /// cannot make it negative.
        /// </summary>
        public static int Tick(int cooldownTicks)
        {
            return cooldownTicks > 0 ? cooldownTicks - 1 : 0;
        }
    }
}
