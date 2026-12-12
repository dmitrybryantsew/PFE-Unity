using NUnit.Framework;
using PFE.Systems.Map.Actions;

namespace PFE.Tests.Editor.Map.Actions
{
    /// <summary>
    /// Tests for AS3 <c>Interact.autoClose</c> / <c>t_autoClose</c> — <see cref="AutoCloseRule"/>.
    ///
    /// <para><b>What the rule is worth.</b> <c>autoclose</c> is not a cosmetic timer: it is the whole
    /// mechanic of <c>rooms_prob/buttons2</c> (two side buttons must be pressed within a 210-frame
    /// window), <c>buttons5</c> (90), <c>buttons6</c> (120) and <c>buttons7</c> (200). Before this rule
    /// existed the port opened those buttons and left them open, so all four rooms could be walked
    /// through — a challenge room whose challenge is gone.</para>
    ///
    /// <para><b>Three failure modes a play-test cannot see</b>, which is why these are fixtures:</para>
    /// <list type="bullet">
    /// <item><b>the off-by-one.</b> AS3 fires when the counter reaches <i>1</i>, having started at
    /// <c>autoClose</c>, so a 210 authorises 209 steps. "Fire at 0" is one frame long in every one of the
    /// 25 rooms that author the attribute — invisible by hand, and it silently changes the puzzle's
    /// window;</item>
    /// <item><b>the override direction.</b> The oracle reads the placement first and the definition
    /// second, so a <i>definition</i> that authors <c>autoclose</c> overrides the placement — the
    /// opposite of the usual order for <c>inter</c>/<c>knop</c>. No shipped definition authors it, so
    /// nothing in the data can catch the two being swapped;</item>
    /// <item><b><c>saveOpen</c>.</b> An autoclosing object must not record "open" in the state a save
    /// restores, or the button reloads open with the window spent and the room is solved by reloading.
    /// </item>
    /// </list>
    /// </summary>
    [TestFixture]
    public sealed class AutoCloseRuleTests
    {
        // ── Resolve: placement first, definition overrides (Interact.as:316-319, :375-378) ─────────

        [Test]
        public void APlacementOnlyValueIsUsed()
        {
            // The shipped shape: `knop2`'s definition authors no autoclose and every one of the 66
            // placements that do carries the number.
            Assert.That(AutoCloseRule.Resolve("210", null), Is.EqualTo(210));
            Assert.That(AutoCloseRule.Resolve("90", null), Is.EqualTo(90));
        }

        [Test]
        public void ADefinitionValueOverridesThePlacement()
        {
            // `this.autoClose = param2.@autoclose` (:316-319) runs inside the placement block, then
            // `if(this.xml.@autoclose.length()) this.autoClose = this.xml.@autoclose` (:375-378) runs
            // after it — so the DEFINITION wins. Swapping the two arguments here is the mutant, and it
            // survives every assertion the shipped data can make, because no shipped definition authors
            // the attribute.
            Assert.That(AutoCloseRule.Resolve("210", "45"), Is.EqualTo(45));
        }

        [Test]
        public void ADefinitionValueOfZeroClearsThePlacement()
        {
            // The definition test is `@autoclose.length()` — presence, not positivity. `autoclose="0"`
            // on a definition is a real value, and it disarms a placement that armed. A `> 0` test here
            // would keep the placement's window and is indistinguishable from the correct code on all
            // shipped data.
            Assert.That(AutoCloseRule.Resolve("210", "0"), Is.EqualTo(AutoCloseRule.NoAutoClose));
        }

        [Test]
        public void AnAbsentPairIsNoAutoClose()
        {
            // Interact.as:158 — `public var autoClose:int = 0`. Zero is the absent case, not a sentinel
            // that a caller has to translate.
            Assert.That(AutoCloseRule.Resolve(null, null), Is.EqualTo(AutoCloseRule.NoAutoClose));
            Assert.That(AutoCloseRule.Resolve(string.Empty, null), Is.EqualTo(AutoCloseRule.NoAutoClose));
        }

        [Test]
        public void ANonNumericValueReadsAsZero()
        {
            // AS3 coerces the attribute with `int()`, whose answer for a non-numeric string is 0. A
            // port that returned -1 ("absent") would arm a negative countdown, which
            // `if(this.t_autoClose > 0)` then never steps — the same outward behaviour, so only the
            // value assertion can see the difference.
            Assert.That(AutoCloseRule.Resolve("soon", null), Is.EqualTo(AutoCloseRule.NoAutoClose));
        }

        // ── Step: the countdown (Interact.as:630-637) ─────────────────────────────────────────────

        [Test]
        public void AFreshlyArmedCountdownDoesNotFireImmediately()
        {
            int ticks = 210;
            Assert.IsFalse(AutoCloseRule.Step(ref ticks),
                "The countdown fired on the tick it was armed, so the button would close the moment it " +
                "was pressed and buttons2 could never be solved.");
            Assert.That(ticks, Is.EqualTo(209));
        }

        [Test]
        public void TheWindowIsAutoCloseMinusOneTicks()
        {
            // THE BOUNDARY. AS3 fires on the tick that brings the counter TO 1, so 210 authorises 209
            // steps: step 208 must be silent and step 209 must fire. Asserting only "it eventually
            // fires" lets `== 1` become `== 0` (one frame longer) and `--ticks` become `ticks -= 2`
            // (half the window) — both invisible to a hand test of a 7-second window.
            int ticks = 210;

            for (int i = 1; i <= 208; i++)
            {
                Assert.IsFalse(AutoCloseRule.Step(ref ticks),
                    "The countdown fired on step " + i + ", but a 210-frame window must be silent until " +
                    "step 209. The counter was at " + ticks + " after the previous step.");
            }

            Assert.That(ticks, Is.EqualTo(2), "208 steps of a 210-frame window must leave the counter at 2.");

            Assert.IsTrue(AutoCloseRule.Step(ref ticks),
                "The countdown did not fire on step 209 of a 210-frame window — the door never closes.");
            Assert.That(ticks, Is.EqualTo(1), "The oracle fires when the counter REACHES 1, not 0.");
        }

        [Test]
        public void ACountdownOfOneFiresNothing()
        {
            // `--t_autoClose` then `if(t_autoClose == 1)`: starting AT 1 decrements to 0 and does not
            // fire. So a room that authored `autoclose="1"` would never close its button — faithful, and
            // the reason this is asserted rather than "fixed".
            int ticks = 1;
            Assert.IsFalse(AutoCloseRule.Step(ref ticks));
            Assert.That(ticks, Is.EqualTo(0));
        }

        [Test]
        public void AnUnarmedCountdownStaysAtZero()
        {
            // The `ticks > 0` guard is the oracle's own (`:630`), and it is observable: AS3 reads the
            // counter a second time in `setDoor` (`:1404` `if(this.t_autoClose <= 0)`), so "0" and
            // "-1" are different states there. A `< 0` mutant drives the counter negative on the first
            // call and would answer that second reader differently for the rest of the room's life.
            int ticks = 0;
            Assert.IsFalse(AutoCloseRule.Step(ref ticks));
            Assert.That(ticks, Is.EqualTo(0), "An unarmed countdown was decremented below zero.");
        }

        [Test]
        public void TheCountdownFiresExactlyOnce()
        {
            int ticks = 45;
            int fires = 0;
            for (int i = 0; i < 200; i++)
            {
                if (AutoCloseRule.Step(ref ticks)) fires++;
            }

            Assert.That(fires, Is.EqualTo(1),
                "The countdown fired " + fires + " times over 200 steps. AS3's `command(\"close\")` must " +
                "run once; a second run re-enters the object's allAct a second time.");
        }

        // ── PersistsOpenState: the save rule (Interact.as:846-849, :605) ──────────────────────────

        [Test]
        public void AnAutoclosingObjectDoesNotRecordItsOpenState()
        {
            // `if(this.autoClose == 0) this.saveOpen = param2` — so an autoclosing button leaves
            // saveOpen alone. Without this, a save taken while the button is held down reloads it open
            // with no countdown left: permanently open, and buttons2 is solved by saving.
            Assert.IsFalse(AutoCloseRule.PersistsOpenState(210));
            Assert.IsFalse(AutoCloseRule.PersistsOpenState(30));
        }

        [Test]
        public void AnOrdinaryDoorRecordsItsOpenState()
        {
            // The positive control for the test above: with no countdown the rule must let the state
            // through, or no door in the game would survive a save.
            Assert.IsTrue(AutoCloseRule.PersistsOpenState(AutoCloseRule.NoAutoClose));
        }
    }
}
