using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Entities.Player
{
    /// <summary>
    /// Pins the last restriction the challenge-room audit left as "worth confirming": whether the port
    /// has a levitation ability that bypasses <c>&lt;options levitoff="1"&gt;</c>.
    ///
    /// <para><b>It did.</b> The room flag was read in exactly one place — the <c>sp_kdash</c> spell
    /// (<c>Spell.cs:429</c>) — while the player's three air abilities (the double jump, the
    /// <c>potion_fly</c> toggle and the hold-jump hover) consulted only the perk. So a player with the
    /// <c>levitation</c> perk could double-jump, and a <c>potion_fly</c> holder could fly, straight
    /// through <c>tower2</c>, <c>tower1</c>, <c>lift</c>, <c>platform</c>, <c>jump</c>, <c>sliv</c>,
    /// <c>zaput</c>, <c>sphera</c> and <c>labirint</c> — the nine rooms whose whole design is that the
    /// vertical toolkit is gone.</para>
    ///
    /// <para><b>Why lints and not behavioural fixtures.</b> The gate lives on a <c>MonoBehaviour</c>
    /// that needs a motor, a collider and a room to reach a single assertion, which is
    /// <c>SecurityException</c> territory in the offline wall. The decision itself is one boolean
    /// expression over replicated room state, so reading the shipping source is the guard that
    /// executes everywhere — and the one that fails if someone "simplifies" the gate away.</para>
    ///
    /// <para><b>Every assertion pins a whole expression, in order.</b> A prefix such as
    /// <c>"LevitationAllowed"</c> is satisfied by the declaration and by every comment that names it;
    /// the assertions below carry the operator and both operands so a dropped <c>!</c> or a reordered
    /// conjunction fails.</para>
    /// </summary>
    [TestFixture]
    public sealed class LevitationRestrictionWiringLintTests
    {
        private const string LocomotionPath = "Entities/Player/PlayerLocomotionController.cs";
        private const string SpellPath = "Systems/Magic/Spell.cs";
        private const string RuntimeEnvironmentPath = "Systems/Map/RoomEnvironment.cs";
        private const string TemplateEnvironmentPath = "Data/Definitions/Map/RoomTemplate.cs";

        /// <summary>Collapse CRLF to LF so a multi-line pin is about the CODE, not about which file
        /// happens to be checked out with which terminator.</summary>
        private static string Normalise(string text) => text.Replace("\r\n", "\n");

        // ══ the flag itself ════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Both environment classes carry the flag and both default it to <c>false</c>. The template is
        /// the serialized asset, the runtime class is what the simulation reads; a field on only one of
        /// them is the exact shape that made <c>portoff</c> and <c>petoff</c> inert until their own
        /// audit. <c>false</c> is the oracle's default (<c>Location.as:203</c>: <c>levitOn</c> starts
        /// on), so an asset saved before this field existed must deserialize to "allowed".
        /// </summary>
        [Test]
        public void BothEnvironmentClassesCarryTheFlagAndDefaultToAllowed()
        {
            // The whole declaration, not `public bool levitationOff`: a rename to `levitationOffX`
            // contains the shorter prefix and would keep a prefix assertion green.
            Assert.That(SourceLint.ReadStripped(RuntimeEnvironmentPath),
                Does.Contain("public bool levitationOff = false;"),
                "RoomEnvironment lost the room's levitation permission, so every gate below reads a " +
                "constant `false` and no room can forbid levitation.");

            Assert.That(SourceLint.ReadStripped(TemplateEnvironmentPath),
                Does.Contain("public bool levitationOff = false;"),
                "RoomTemplate lost the flag, so a `levitoff` room cannot be authored at all.");
        }

        // ══ the single gate ═══════════════════════════════════════════════════════════════════════

        /// <summary>
        /// The controller has exactly one place that answers "may this room do vertical things", and it
        /// answers from the live room rather than from a cached copy or a serialized field. Four call
        /// sites reading the flag directly would be four chances to invert one of them.
        /// </summary>
        [Test]
        public void TheGateReadsTheLiveRoomAndNegatesTheRestriction()
        {
            string source = Normalise(SourceLint.ReadStripped(LocomotionPath));

            // The declaration WITH its opening brace, not the bare name. A prefix assertion
            // ("private bool LevitationAllowed") stays green on a rename to `LevitationAllowedX`, and
            // this fixture's own mutation run proved it: L05 survived until the brace was included.
            Assert.That(source, Does.Contain("private bool LevitationAllowed\n        {"),
                "PlayerLocomotionController no longer has a levitation gate, so `levitoff` is unread " +
                "again and the vertical rooms are skippable with the levitation perk.");

            Assert.That(source, Does.Contain(
                    "PFE.Systems.Map.RoomInstance room = _motor != null ? _motor.CurrentRoom : null;"),
                "the gate does not read the motor's CURRENT room. The flag is per-room and the player " +
                "crosses rooms without a respawn, so a cached or serialized copy would be wrong after " +
                "the first transition.");

            // Pinned through the subtraction: `room == null || room.environment == null` are the two
            // null guards (a player in no room, and a room with no environment, are both "allowed" —
            // the oracle's default), and the final term is the NEGATED restriction.
            Assert.That(source, Does.Contain(
                    "return room == null || room.environment == null || !room.environment.levitationOff;"),
                "the gate no longer returns `!levitationOff` behind both null guards. Dropping the `!` " +
                "inverts the whole restriction, and dropping a null guard throws on the first room " +
                "with no environment.");
        }

        // ══ the four consumers ═════════════════════════════════════════════════════════════════════

        /// <summary>
        /// <b>The air jump.</b> This is the one that actually mattered: AS3 <c>:2655</c> carries
        /// <c>loc.levitOn</c> inside the same condition as the perk, so without the flag <c>dJump</c> is
        /// never set, <c>:2672</c> zeroes <c>jumpp</c>, and the <c>jumpp &gt; 0</c> arm never runs. One
        /// gate therefore removes the double jump <i>and</i> the flight toggle, because the toggle sits
        /// under <c>if(dJump)</c>.
        /// </summary>
        [Test]
        public void TheAirJumpRequiresTheRoomToAllowLevitation()
        {
            string source = Normalise(SourceLint.ReadStripped(LocomotionPath));

            Assert.That(source,
                Does.Contain("if (_abilities != null && _abilities.CanDoubleJump && LevitationAllowed)"),
                "the air-jump branch no longer consults the room. In a `levitoff` room the player can " +
                "then double-jump over the puzzle, and — because the flight toggle lives inside this " +
                "same branch — also toggle `potion_fly` on (UnitPlayer.as:2655, :2713).");
        }

        /// <summary>
        /// <b>The hover's activation.</b> AS3 <c>:2770</c> requires <c>loc.levitOn</c> alongside the
        /// unit's own <c>levitOn</c>. Pinned as the three contiguous lines so a gate moved after the
        /// input conditions still fails: the point is that the room is consulted, not where.
        /// </summary>
        [Test]
        public void TheHoverCannotStartInARoomThatForbidsIt()
        {
            string source = Normalise(SourceLint.ReadStripped(LocomotionPath));

            Assert.That(source,
                Does.Contain("if (_abilities != null && _abilities.CanLevitate\n" +
                             "                    && LevitationAllowed\n" +
                             "                    && _jumpHeld"),
                "hover activation no longer consults the room, so a levitating player can hover up a " +
                "`levitoff` shaft (UnitPlayer.as:2770).");
        }

        /// <summary>
        /// <b>The hover's cancellation.</b> Activation alone is not enough: the player can be hovering
        /// when they cross into the room. AS3 <c>:667</c> forces <c>isFly</c> down on entry; this is the
        /// same rule applied every frame.
        /// </summary>
        [Test]
        public void AnActiveHoverEndsWhenTheRoomForbidsIt()
        {
            string source = Normalise(SourceLint.ReadStripped(LocomotionPath));

            Assert.That(source,
                Does.Contain("|| IsDashing\n" +
                             "                    || !LevitationAllowed)"),
                "the hover's cancel list no longer includes the room, so a player who starts hovering " +
                "outside and drifts in keeps flying (UnitPlayer.as:667).");
        }

        /// <summary>
        /// <b>Flight.</b> <c>potion_fly</c> is a toggle, not a per-frame intent, so it needs an explicit
        /// end condition — the oracle's <c>:667</c>. Pinned as the whole block: an <c>if</c> that does
        /// not <c>return</c> would fall through to the <c>ableFly</c> check and clear nothing on the
        /// frames where the potion is still up.
        /// </summary>
        [Test]
        public void FlightEndsWhenTheRoomForbidsLevitation()
        {
            string source = Normalise(SourceLint.ReadStripped(LocomotionPath));

            Assert.That(source,
                Does.Contain("if (!LevitationAllowed)\n" +
                             "            {\n" +
                             "                EndFlight();\n" +
                             "                return;\n" +
                             "            }"),
                "UpdateFlight no longer lands a flyer in a `levitoff` room, so a `potion_fly` holder " +
                "can hover across the whole of `tower2` (UnitPlayer.as:667).");
        }

        // ══ the gate that must stay separate ═══════════════════════════════════════════════════════

        /// <summary>
        /// The dash spell keeps its own gate. It is a <i>different</i> rule in the oracle — a bare
        /// <c>if(!this.owner.loc.levitOn) return;</c> inside the cast, which still charges mana and
        /// stamps the cooldown (<c>Spell.cs</c>'s comment records reproducing that rather than "fixing"
        /// it). Folding the two gates together would move when a spell is refused, which is a visible
        /// change in a room whose point is that the spell does not work there.
        /// </summary>
        [Test]
        public void TheDashSpellKeepsItsOwnSeparateGate()
        {
            string spell = Normalise(SourceLint.ReadStripped(SpellPath));

            Assert.That(spell, Does.Contain("if (_host.LevitationAllowed)"),
                "the `sp_kdash` cast no longer consults the room's levitation permission, so the dash " +
                "works in the nine `levitoff` rooms (Spell.as:429 / UnitPlayer.as:2168).");
        }
    }
}
