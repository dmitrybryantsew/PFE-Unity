namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The numbers and predicates of AS3 <c>fe/unit/UnitSlime.as</c> that are <b>not</b> in the unit
    /// row — the constructor literals and the <c>putLoc</c>/<c>control</c> geometry, in one place so
    /// the brain and its fixtures cannot disagree about them.
    ///
    /// <para><b>Why a rules class rather than constants on the brain.</b> The slime's three states
    /// (<c>aiState</c> 0 walk, 1 ceiling, 2 mine) are chosen from <i>tiles</i> and from the placement's
    /// <c>tr</c>, not from the definition. Keeping the probes and the timers here means a test can
    /// assert "a slime is a mine at tr 10" and "the ceiling probe is 50 px up" without spawning a
    /// GameObject, and the brain reads the same literals the test does.</para>
    ///
    /// <para><b>Y is mirrored, and every constant below says which side it is on.</b> AS3's Y grows
    /// downward; this port's room-local Y grows upward. AS3's <c>getAbsTile(X, Y - 50)</c> is
    /// <b>above</b> the feet, so it is <c>+50</c> here — the trap <c>UnitOverhangMath.AheadProbeDropPixels</c>
    /// documents at the other end of the same conversion.</para>
    /// </summary>
    public static class SlimeRules
    {
        /// <summary>
        /// <c>UnitSlime.as:32-36</c> — <c>if(tr &gt;= 10) { isMine = true; tr -= 10; }</c>. The tens
        /// digit is the mine bit, so <c>tr</c> 12 is a <i>pink</i> slime that is also a mine.
        /// </summary>
        public const int MineBit = 10;

        /// <summary><c>UnitSlime.as:9</c> — <c>public var pluh:int = 100;</c>: the first spit's delay.</summary>
        public const int FirstSpitDelayTicks = 100;

        /// <summary>
        /// <c>UnitSlime.as:219</c> — <c>pluh = Math.floor(Math.random() * 75 + 40)</c>, i.e. 40..114.
        /// The caller passes the roll (<c>Random.Range(0, 75)</c>) so the draw stays at the call site.
        /// </summary>
        public const int SpitDelayBaseTicks = 40;
        public const int SpitDelayRollRange = 75;

        /// <summary>
        /// <c>UnitSlime.as:89</c> — <c>loc.getAbsTile(param2, param3 + 10).phis</c>: 10 px <b>below</b>
        /// the feet. Solid means the slime is standing, which is checked <i>first</i> so a slime on a
        /// floor can never be read as a ceiling form.
        /// </summary>
        public const float GroundProbeBelowPixels = 10f;

        /// <summary>
        /// <c>UnitSlime.as:93</c> — <c>loc.getAbsTile(param2, param3 - 50).phis</c>: 50 px <b>above</b>
        /// the feet. Solid means "hang from this ceiling" (<c>aiState = 1</c>, <c>fixed = true</c>).
        /// </summary>
        public const float CeilingProbeAbovePixels = 50f;

        /// <summary>
        /// <c>UnitSlime.as:217</c> — <c>setCel(null, X, Y + 100)</c>: the spit's aim point is 100 px
        /// <b>below</b> the feet, so the droplet falls straight down. AS3's <c>Y + 100</c> is down;
        /// this is the port's <c>-100</c>.
        /// </summary>
        public const float SpitTargetBelowPixels = 100f;

        /// <summary>
        /// <c>UnitSlime.as:15</c> — <c>public var explDist:Number = 80;</c>. The mine compares
        /// <c>rasst2 &lt; explDist * explDist</c>, so this is a radius in pixels, not a squared one.
        /// </summary>
        public const float MineTriggerPixels = 80f;

        /// <summary>
        /// <c>UnitSlime.as:162</c> — <c>explosion(dam * 0.8, tipDamage, 200, 20)</c>. The 200 is the
        /// blast radius in pixels; the 20 is <c>explKol</c>, the tile-destruction power.
        /// </summary>
        public const float MineBlastRadiusPixels = 200f;
        public const int MineBlastTilePower = 20;
        public const float MineBlastDamageScale = 0.8f;

        /// <summary>
        /// <c>UnitSlime.as:240-265</c> — the contact sweep's cadence: <c>aiN % 5 == 0</c>. The counter
        /// is AS3's free-running <c>aiN</c> (<c>:179</c>), incremented every <c>control()</c>.
        /// </summary>
        public const int ContactSweepIntervalTicks = 5;

        /// <summary>
        /// <c>UnitSlime.as:209</c> — the ceiling form re-checks its ceiling every fifth frame
        /// (<c>aiN % 5 == 0</c>) and drops back to walking when the tile above is gone.
        /// </summary>
        public const int CeilingRecheckIntervalTicks = 5;

        /// <summary>
        /// <c>UnitSlime.as:252-259</c> — the on-hit rider, keyed on <c>tr</c>: 0 adds
        /// <c>chemburn</c> <i>with</i> <c>dam / 5</c>, 1 adds <c>freezing</c> with <b>no value at
        /// all</b>, and 2 (pink) adds nothing. Note this is the <i>variant</i>, not the damage type —
        /// the pink slime's contact is still D_PINK.
        /// </summary>
        /// <remarks>
        /// <para><b>The two arms are not symmetric and that is the oracle, not an omission.</b>
        /// <c>_loc1_.addEffect("chemburn", dam / 5)</c> passes a magnitude;
        /// <c>_loc1_.addEffect("freezing")</c> passes nothing, so AS3's default parameter (0) is what
        /// the effect receives. Handing the cryo arm a damage-scaled value would make a cryoslime's
        /// freeze scale with its contact damage — a number the oracle never computes.</para>
        ///
        /// <para><b>Returned as a pair rather than two lookups</b> so a caller cannot take the id from
        /// one arm and the magnitude from the other.</para>
        /// </remarks>
        /// <returns><c>false</c> for a variant with no rider (the pink slime).</returns>
        public static bool TryGetContactEffect(int variant, float contactDamage,
                                               out string effectId, out float effectValue)
        {
            switch (variant)
            {
                case 0:
                    effectId = "chemburn";
                    effectValue = contactDamage / ContactEffectDamageDivisor;
                    return true;

                case 1:
                    effectId = "freezing";
                    effectValue = 0f;
                    return true;

                default:
                    effectId = null;
                    effectValue = 0f;
                    return false;
            }
        }

        /// <summary>
        /// <c>UnitSlime.as:254</c> — <c>addEffect("chemburn", dam / 5)</c>. The divisor is the
        /// oracle's own literal, and it is the <i>unit's</i> contact damage, not the hit's.
        /// </summary>
        public const float ContactEffectDamageDivisor = 5f;
    }
}
