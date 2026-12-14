using System;
using System.Collections.Generic;
using NUnit.Framework;
using PFE.Systems.Campaign;

namespace PFE.Tests.Editor.Campaign
{
    /// <summary>
    /// AS3 <c>Game.Encounter()</c> (<c>Game.as:405-424</c>) — the land-id substitution that runs on land
    /// entry.
    ///
    /// <para><b>Why these are worth pinning.</b> The last two arms are the campaign's <i>only</i> route
    /// into the endgame: <c>stable_pi_atk</c> and <c>stable_pi_surf</c> have no map node, no
    /// <c>gotoland</c> names them, and the Alicorn Armour, the professor's death and the last stand all
    /// live behind them. A regression here does not fail a build — it just makes the ending
    /// unreachable, which is what the bug report described.</para>
    ///
    /// <para><b>The <c>undefined</c> rows matter as much as the <c>4</c>.</b> AS3
    /// <c>undefined &lt;= 0</c> is <c>false</c>, so a fresh save with no <c>encounter_way</c> must NOT
    /// be redirected to <c>way</c>. A port that read "absent" as zero would send the player to the way
    /// land the first time they stepped into <c>random_canter</c>.</para>
    /// </summary>
    public class EncounterRulesTests
    {
        /// <summary>A trigger reader backed by an inline table, so a fixture reads as one line per
        /// case. An entry the table does not hold reads <see cref="TriggerValue.Unset"/>, which is the
        /// AS3 <c>undefined</c> this whole class is careful about.</summary>
        private static Func<string, TriggerValue> Reader(params (string Name, TriggerValue Value)[] entries)
        {
            var table = new Dictionary<string, TriggerValue>(StringComparer.Ordinal);
            foreach ((string name, TriggerValue value) in entries) table[name] = value;
            return name => table.TryGetValue(name, out TriggerValue v) ? v : TriggerValue.Unset;
        }

        // ── The endgame arms ────────────────────────────────────────────────────────────────────────

        [Test]
        public void StormFour_EnteringStablePi_LandsInTheAttackLand()
        {
            string resolved = EncounterRules.Resolve(
                EncounterRules.StablePiLandId,
                Reader((EncounterRules.StormTrigger, TriggerValue.FromInt(4))));

            Assert.That(resolved, Is.EqualTo(EncounterRules.StablePiAttackLandId),
                "Game.as:415-418 — storm == 4 is the Stable Pi under attack, the land whose conf 11 " +
                "places the `конец` room at cell (5,0).");
        }

        [Test]
        public void StormFive_EnteringStablePi_LandsInTheEntrance()
        {
            string resolved = EncounterRules.Resolve(
                EncounterRules.StablePiLandId,
                Reader((EncounterRules.StormTrigger, TriggerValue.FromInt(5))));

            Assert.That(resolved, Is.EqualTo(EncounterRules.StablePiEntranceLandId),
                "Game.as:419-422 — storm == 5 is the Stable Pi entrance, written by stablePi4 once " +
                "the armour is on.");
        }

        [Test]
        public void EveryOtherStormValue_LeavesStablePiAlone()
        {
            // 0 (vse reset), 1 (stablePi0), 2/3 (the storm quests) and unset all mean "the base is
            // still the base". 6+ is not a value the campaign writes, and the oracle does not
            // saturate — it tests equality.
            foreach (int storm in new[] { 0, 1, 2, 3, 6, -1 })
            {
                string resolved = EncounterRules.Resolve(
                    EncounterRules.StablePiLandId,
                    Reader((EncounterRules.StormTrigger, TriggerValue.FromInt(storm))));

                Assert.That(resolved, Is.EqualTo(EncounterRules.StablePiLandId),
                    $"storm == {storm} is not an endgame stage, so the base must build as the base.");
            }

            string unset = EncounterRules.Resolve(
                EncounterRules.StablePiLandId, Reader());

            Assert.That(unset, Is.EqualTo(EncounterRules.StablePiLandId),
                "An absent storm trigger is AS3 `undefined`, which fails `== 4` and `== 5`.");
        }

        [Test]
        public void TheSubstitutionIsIdempotent()
        {
            // Re-entering the substituted land must not chain. `stable_pi_atk` is not `stable_pi`, so
            // a storm of 5 while already in the attack land leaves it alone — the oracle's arms key
            // on the incoming id, not on "any stable land".
            string resolved = EncounterRules.Resolve(
                EncounterRules.StablePiAttackLandId,
                Reader((EncounterRules.StormTrigger, TriggerValue.FromInt(5))));

            Assert.That(resolved, Is.EqualTo(EncounterRules.StablePiAttackLandId));
        }

        // ── The two encounter arms, including the `undefined` trap ──────────────────────────────────

        [Test]
        public void Canter_RedirectsToWay_OnlyWhenTheCounterIsAtMostZero()
        {
            Assert.That(
                EncounterRules.Resolve(EncounterRules.CanterLandId,
                    Reader((EncounterRules.EncounterWayTrigger, TriggerValue.FromInt(0)))),
                Is.EqualTo(EncounterRules.WayLandId),
                "Game.as:407-410 — `encounter_way <= 0` redirects.");

            Assert.That(
                EncounterRules.Resolve(EncounterRules.CanterLandId,
                    Reader((EncounterRules.EncounterWayTrigger, TriggerValue.FromInt(1)))),
                Is.EqualTo(EncounterRules.CanterLandId),
                "A met encounter keeps the canter land.");
        }

        [Test]
        public void AnUnsetEncounterCounter_DoesNotRedirect()
        {
            // AS3 `undefined <= 0` is `false` — NaN comparisons. This is the row a "treat absent as
            // zero" implementation gets wrong, and it is unreachable by playing the game, so nothing
            // but this fixture would ever catch it.
            Assert.That(
                EncounterRules.Resolve(EncounterRules.CanterLandId, Reader()),
                Is.EqualTo(EncounterRules.CanterLandId),
                "An absent encounter_way must NOT read as 0.");

            Assert.That(
                EncounterRules.Resolve(EncounterRules.EnclLandId, Reader()),
                Is.EqualTo(EncounterRules.EnclLandId),
                "An absent encounter_post must NOT read as 0.");
        }

        [Test]
        public void AStringCounter_IsCoercedTheWayAs3CoercesIt()
        {
            // TriggerValue models AS3's coercing comparisons: Number("0") == 0, and "wait" is NaN.
            Assert.That(
                EncounterRules.Resolve(EncounterRules.EnclLandId,
                    Reader((EncounterRules.EncounterPostTrigger, TriggerValue.FromString("0")))),
                Is.EqualTo(EncounterRules.PostLandId),
                "Number(\"0\") == 0, so the string form redirects.");

            Assert.That(
                EncounterRules.Resolve(EncounterRules.EnclLandId,
                    Reader((EncounterRules.EncounterPostTrigger, TriggerValue.FromString("wait")))),
                Is.EqualTo(EncounterRules.EnclLandId),
                "Number(\"wait\") is NaN, and NaN <= 0 is false.");
        }

        [Test]
        public void Encl_RedirectsToPost_OnlyWhenTheCounterIsAtMostZero()
        {
            Assert.That(
                EncounterRules.Resolve(EncounterRules.EnclLandId,
                    Reader((EncounterRules.EncounterPostTrigger, TriggerValue.FromInt(0)))),
                Is.EqualTo(EncounterRules.PostLandId),
                "Game.as:411-414.");

            Assert.That(
                EncounterRules.Resolve(EncounterRules.EnclLandId,
                    Reader((EncounterRules.EncounterPostTrigger, TriggerValue.FromInt(2)))),
                Is.EqualTo(EncounterRules.EnclLandId));
        }

        // ── The guards ─────────────────────────────────────────────────────────────────────────────

        [Test]
        public void AnUnrelatedLandIsReturnedUnchanged_WithoutReadingAnyTrigger()
        {
            int reads = 0;
            string resolved = EncounterRules.Resolve("rbl", name =>
            {
                reads++;
                return TriggerValue.Unset;
            });

            Assert.That(resolved, Is.EqualTo("rbl"));
            Assert.That(reads, Is.Zero,
                "The four arms are keyed on four land ids; any other land must cost no trigger reads, " +
                "so this cannot become an accidental 'read the whole table on every transition'.");
        }

        [Test]
        public void EmptyInputAndNullReader_AreReturnedAsIs()
        {
            Assert.That(EncounterRules.Resolve(null, Reader()), Is.Null);
            Assert.That(EncounterRules.Resolve(string.Empty, Reader()), Is.Empty);
            Assert.That(EncounterRules.Resolve("stable_pi", null), Is.EqualTo("stable_pi"));
        }

        [Test]
        public void TheIdsAreTheOraclesOwn()
        {
            // Literal pins: these four strings are written in Game.as:405-424 and nowhere else in the
            // port, so a rename here silently disconnects the endgame.
            Assert.That(EncounterRules.StablePiLandId, Is.EqualTo("stable_pi"));
            Assert.That(EncounterRules.StablePiAttackLandId, Is.EqualTo("stable_pi_atk"));
            Assert.That(EncounterRules.StablePiEntranceLandId, Is.EqualTo("stable_pi_surf"));
            Assert.That(EncounterRules.CanterLandId, Is.EqualTo("random_canter"));
            Assert.That(EncounterRules.WayLandId, Is.EqualTo("way"));
            Assert.That(EncounterRules.EnclLandId, Is.EqualTo("random_encl"));
            Assert.That(EncounterRules.PostLandId, Is.EqualTo("post"));
            Assert.That(EncounterRules.StormTrigger, Is.EqualTo("storm"));
            Assert.That(EncounterRules.EncounterWayTrigger, Is.EqualTo("encounter_way"));
            Assert.That(EncounterRules.EncounterPostTrigger, Is.EqualTo("encounter_post"));
            Assert.That(EncounterRules.StormAttack, Is.EqualTo(4));
            Assert.That(EncounterRules.StormEntrance, Is.EqualTo(5));
        }
    }
}
