using System;

namespace PFE.Systems.Campaign
{
    /// <summary>
    /// AS3 <c>Game.Encounter()</c> (<c>Game.as:405-424</c>) — the land-id substitution that runs at the
    /// top of <c>enterToCurLand</c> (<c>Game.as:340</c>), <b>before</b> the land object is resolved.
    ///
    /// <para><b>What it is.</b> Four plain rewrites of the land you asked for, keyed on the story
    /// triggers:</para>
    /// <code>
    /// if (curLandId == "random_canter" &amp;&amp; triggers["encounter_way"]  &lt;= 0) curLandId = "way";
    /// if (curLandId == "random_encl"   &amp;&amp; triggers["encounter_post"] &lt;= 0) curLandId = "post";
    /// if (curLandId == "stable_pi"     &amp;&amp; triggers["storm"] == 4)         curLandId = "stable_pi_atk";
    /// if (curLandId == "stable_pi"     &amp;&amp; triggers["storm"] == 5)         curLandId = "stable_pi_surf";
    /// </code>
    ///
    /// <para><b>Why it had to be ported at all.</b> The last two lines are the campaign's only route into
    /// the endgame. <c>stable_pi_atk</c> and <c>stable_pi_surf</c> are <c>rnd</c>/<c>story</c> lands with
    /// no map node (<c>PipTravelMapLayout.LandsWithoutNode</c>), nothing writes
    /// <c>&lt;s act="gotoland"&gt;</c> to either of them, and the only thing that names them is this
    /// function. Without it the <c>storm = 4</c> that <c>dialStorm5</c> writes
    /// (<c>Campaign/NPCs/steel.asset</c>) is inert: <c>stable_pi</c> always builds as the peaceful base,
    /// the <c>конец</c> room is never placed (conf 10 has no <c>pass</c> cell), and the Alicorn Armour
    /// and the professor's death are unreachable in normal play.</para>
    ///
    /// <para><b>The comparisons are AS3's, including <c>undefined</c>.</b> An absent trigger reads
    /// <c>undefined</c>, and <c>undefined &lt;= 0</c> is <c>false</c> — so a missing
    /// <c>encounter_way</c> does <i>not</i> redirect. <see cref="TriggerValue.TryAsNumber"/> returns
    /// <c>false</c> for an unset entry and for a non-numeric string (<c>"wait"</c> is AS3 <c>NaN</c>),
    /// and every arm here treats that as "condition false" rather than as zero. Treating it as zero
    /// would turn <c>random_canter</c> into <c>way</c> on a fresh save.</para>
    ///
    /// <para><b>Sequential, not exclusive.</b> The oracle writes four separate <c>if</c>s and the port
    /// keeps that shape. It cannot change the result — <c>storm</c> cannot be both 4 and 5, and the
    /// first two arms key on different land ids — but a future arm keyed on <c>stable_pi</c> must be
    /// able to chain, and an <c>else if</c> ladder would silently make it dead.</para>
    ///
    /// <para><b>Idempotent.</b> Every arm keys on the <i>incoming</i> id, so re-entering a substituted
    /// land does nothing: <c>stable_pi_atk</c> is not <c>stable_pi</c>.</para>
    /// </summary>
    public static class EncounterRules
    {
        /// <summary>The story trigger that gates the Stable Pi endgame sequence.</summary>
        public const string StormTrigger = "storm";

        /// <summary>AS3 <c>triggers["encounter_way"]</c> — <c>Game.as:407-410</c>.</summary>
        public const string EncounterWayTrigger = "encounter_way";

        /// <summary>AS3 <c>triggers["encounter_post"]</c> — <c>Game.as:411-414</c>.</summary>
        public const string EncounterPostTrigger = "encounter_post";

        /// <summary><c>tip='base'</c> — the Stable Pi the player lives in, and the only land the
        /// endgame arms test.</summary>
        public const string StablePiLandId = "stable_pi";

        /// <summary><c>tip='rnd' conf='11'</c> — Stable Pi under attack; the land that places the
        /// <c>конец</c> room (conf 11's <c>pass</c> cell at <c>(5,0)</c>).</summary>
        public const string StablePiAttackLandId = "stable_pi_atk";

        /// <summary><c>tip='story'</c> — the Stable Pi entrance, where the last stand happens.</summary>
        public const string StablePiEntranceLandId = "stable_pi_surf";

        /// <summary><c>random_canter</c> → <c>way</c> while the way encounter has not been met.</summary>
        public const string CanterLandId = "random_canter";

        /// <summary>The fallback land the way encounter redirects to.</summary>
        public const string WayLandId = "way";

        /// <summary><c>random_encl</c> → <c>post</c> while the post encounter has not been met.</summary>
        public const string EnclLandId = "random_encl";

        /// <summary>The fallback land the post encounter redirects to.</summary>
        public const string PostLandId = "post";

        /// <summary>The <c>storm</c> value <c>dialStorm5</c> writes to arm the attack land.</summary>
        public const int StormAttack = 4;

        /// <summary>The <c>storm</c> value <c>stablePi4</c> writes once the armour is on.</summary>
        public const int StormEntrance = 5;

        /// <summary>
        /// The land id to actually build, given the id that was asked for.
        /// </summary>
        /// <param name="targetLandId">The id the caller wants — AS3 <c>curLandId</c> after
        /// <c>gotoLand</c> wrote it.</param>
        /// <param name="readTrigger">Reads one entry of the story trigger table. Called only for the
        /// triggers the incoming id actually consults, so a null table costs nothing.</param>
        /// <returns><paramref name="targetLandId"/> unchanged when no arm matches. Never null: an
        /// empty input is returned as-is, and the caller's own empty-id guard stays in charge.</returns>
        public static string Resolve(string targetLandId, Func<string, TriggerValue> readTrigger)
        {
            if (string.IsNullOrEmpty(targetLandId) || readTrigger == null) return targetLandId;

            string resolved = targetLandId;

            if (string.Equals(resolved, CanterLandId, StringComparison.OrdinalIgnoreCase) &&
                IsAtMostZero(readTrigger(EncounterWayTrigger)))
            {
                resolved = WayLandId;
            }

            if (string.Equals(resolved, EnclLandId, StringComparison.OrdinalIgnoreCase) &&
                IsAtMostZero(readTrigger(EncounterPostTrigger)))
            {
                resolved = PostLandId;
            }

            if (string.Equals(resolved, StablePiLandId, StringComparison.OrdinalIgnoreCase))
            {
                TriggerValue storm = readTrigger(StormTrigger);
                if (storm.EqualsInt(StormAttack)) resolved = StablePiAttackLandId;
                else if (storm.EqualsInt(StormEntrance)) resolved = StablePiEntranceLandId;
            }

            return resolved;
        }

        /// <summary>
        /// AS3 <c>value &lt;= 0</c> over a trigger entry. <b>Unset is false, not zero</b> — see the
        /// class remarks; this is the one place the distinction is load-bearing.
        /// </summary>
        public static bool IsAtMostZero(TriggerValue value) =>
            value.TryAsNumber(out double number) && number <= 0d;
    }
}
