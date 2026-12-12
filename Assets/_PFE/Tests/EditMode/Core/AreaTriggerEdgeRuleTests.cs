using NUnit.Framework;
using PFE.Systems.Map;
using PFE.Systems.Map.Scripting;

namespace PFE.Tests.EditMode.Core
{
    /// <summary>
    /// The pure rules behind the area poll: the two edges, the latch lifetime, and the "a disabled area
    /// answers nothing" clause.
    ///
    /// <para><b>Why a fixture of its own rather than a few more cases in
    /// <c>AreaTriggerSystemTests</c>.</b> That fixture's <c>[SetUp]</c> builds GameObjects, which needs a
    /// live Unity player loop — so every case in it dies offline with
    /// <c>SecurityException: ECall methods must be packaged into a system module</c>, and a test that
    /// cannot run proves nothing. These four rules need no scene, no collider and no player body, so
    /// they live here and actually execute.</para>
    ///
    /// <para>Nothing here constructs a <c>TilePhysicsController</c>. The overlap query is exercised only
    /// through inputs that are answered <i>before</i> the player body is resolved — which is exactly the
    /// behaviour being pinned: a disabled area, and the "no answer means leave the latch alone" contract
    /// that the presenter depends on.</para>
    /// </summary>
    [TestFixture]
    public class AreaTriggerEdgeRuleTests
    {
        /// <summary>
        /// The enter edge is a rising edge on the poll, and only a rising edge.
        ///
        /// <para><b>This replaces the old <c>IsPlayerCollider</c> test, and it is a stronger one.</b>
        /// That test asserted which colliders count as an actor, which was the right question while
        /// enter/exit came from physics callbacks. Polling removed the callbacks, so the actor is now
        /// whatever <c>ResolvePlayerMotor</c> returns and the question that can actually regress is the
        /// edge rule: a player who has not moved must not re-enter.</para>
        ///
        /// <para>All four rows are pinned. <c>(false, false) → false</c> kills an <c>||</c>; the
        /// already-inside row kills a dropped <c>!</c>. A test that asserted only the one <c>true</c>
        /// row would pass for a bare <c>isInside</c> and prove nothing about the latch.</para>
        /// </summary>
        [Test]
        public void AreaTrigger_EnterEdgeIsARisingEdgeOnThePoll()
        {
            Assert.IsTrue(AreaTriggerSystem.ShouldEnter(false, true),
                "Crossing in from outside is an enter.");

            Assert.IsFalse(AreaTriggerSystem.ShouldEnter(true, true),
                "Still inside is NOT an enter — this is the clause that stops a rebuilt room, a second " +
                "player collider, or a melee swing from replaying the area's script.");

            Assert.IsFalse(AreaTriggerSystem.ShouldEnter(false, false),
                "Still outside is not an enter.");

            Assert.IsFalse(AreaTriggerSystem.ShouldEnter(true, false),
                "Leaving is not an enter.");
        }

        /// <summary>
        /// The exit edge is a falling edge, and it is <b>not</b> the negation of the enter edge.
        ///
        /// <para>This catches the shape a caller is tempted to write:
        /// <c>if (ShouldEnter(...)) enter; else exit;</c>. That form fires an exit on every frame the
        /// player stands still, because <c>ShouldEnter(false, false)</c> is <c>false</c> too — so the
        /// else-branch would call <c>OnPlayerExit</c> forever.</para>
        /// </summary>
        [Test]
        public void AreaTrigger_ExitEdgeIsAFallingEdgeAndNotTheNegationOfEnter()
        {
            Assert.IsTrue(AreaTriggerSystem.ShouldExit(true, false),
                "Walking out of an area is an exit.");

            Assert.IsFalse(AreaTriggerSystem.ShouldExit(true, true),
                "Still inside is not an exit.");
            Assert.IsFalse(AreaTriggerSystem.ShouldExit(false, false),
                "Still outside is not an exit — this is what a `!ShouldEnter` else-branch gets wrong.");
            Assert.IsFalse(AreaTriggerSystem.ShouldExit(false, true),
                "Entering is not an exit.");
        }

        /// <summary>
        /// A new room visit clears both area latches — and touches nothing else.
        ///
        /// <para><b>The lifetime is the point.</b> <c>ResetAreaLatches</c> is called from the two places
        /// a room becomes active, and nowhere else. If it also ran on a rebuild, the story script would
        /// replay (the original bug); if it never ran, the areas that are supposed to fire on every
        /// entry would go silent after the first visit.</para>
        ///
        /// <para>The <c>isActive</c> assertions are the negative control: a reset that cleared the
        /// scripted on/off state would un-disable an area a script had switched off, and that would look
        /// exactly like a working fix.</para>
        /// </summary>
        [Test]
        public void ResetAreaLatches_ClearsBothLatchesAndLeavesIsActiveAlone()
        {
            var room = new RoomInstance();
            var entered = CreateTrigger();
            var off = CreateTrigger();
            off.isActive = false;

            entered.areaOccupantMask = 1;
            entered.areaPortWasActive = true;
            off.areaPortWasActive = true;

            room.objects.Add(entered);
            room.objects.Add(off);

            room.ResetAreaLatches();

            Assert.AreEqual(0, entered.areaOccupantMask,
                "The occupancy latch must be empty so the area can fire on this visit.");
            Assert.IsFalse(entered.areaPortWasActive,
                "The @port latch must be empty too, or a portal the player is standing on will not " +
                "teleport him on the first poll of the new visit.");
            Assert.IsFalse(off.areaPortWasActive, "A disabled area's latch is reset as well.");

            Assert.IsTrue(entered.isActive, "Resetting latches must not switch an area on.");
            Assert.IsFalse(off.isActive,
                "Resetting latches must not switch an area off either — `isActive` is the scripted " +
                "on/off switch, not part of the latch.");
        }

        /// <summary>
        /// An area the scripts have switched <c>off</c> answers no poll — and, the half that matters,
        /// the caller is told to leave its latch alone.
        ///
        /// <para>AS3 bails out of <c>Area.step</c> on <c>!this.enabled</c> (<c>Area.as:290</c>) and so
        /// never reaches <c>this.preactive = this.active</c> (<c>:373</c>). Re-enabling an area the
        /// player is still standing in therefore does not re-fire it. Returning <c>false</c> here is how
        /// the port reproduces that: the presenter leaves <c>areaOccupantMask</c> untouched.</para>
        ///
        /// <para><b>The control is the disabled area itself.</b> An implementation that answered
        /// <c>true, false</c> would tell the presenter "he is outside", which reads as an exit and clears
        /// the latch — the re-enable would then replay the script, which is the bug.</para>
        /// </summary>
        [Test]
        public void AreaTriggerPoll_InactiveAreaDoesNotAnswerAndSoCannotResetTheLatch()
        {
            var system = new AreaTriggerSystem();
            var room = new RoomInstance { isActive = true };
            var trigger = CreateTrigger();
            trigger.isActive = false;

            bool answered = system.TryTickAreaOverlap(room, trigger, wasInside: true, out bool isInside);

            Assert.IsFalse(answered,
                "A disabled area must not be polled at all; `answered == false` is the instruction to " +
                "keep the latch, which is what makes a re-enable not re-fire.");
            Assert.IsFalse(isInside, "An unanswered poll is never 'inside'.");
        }

        /// <summary>
        /// The same contract for an inactive <b>room</b>: a room that is not live cannot answer, so a
        /// room streaming out must not be read as "the player walked out of every area in it".
        /// </summary>
        [Test]
        public void AreaTriggerPoll_InactiveRoomDoesNotAnswer()
        {
            var system = new AreaTriggerSystem();
            var room = new RoomInstance { isActive = false };
            var trigger = CreateTrigger();

            bool answered = system.TryTickAreaOverlap(room, trigger, wasInside: true, out bool isInside);

            Assert.IsFalse(answered, "An inactive room is not a place a player can be standing in.");
            Assert.IsFalse(isInside);
        }

        private static ObjectInstance CreateTrigger()
        {
            var obj = new ObjectInstance
            {
                objectId = "area",
                objectType = "area",
                definitionId = "area",
                position = new UnityEngine.Vector2(640f, 280f),
                isActive = true,
                runtimeState = new MapObjectRuntimeStateData(),
            };
            obj.attributes.Add(new MapObjectAttributeData { key = "w", value = "5" });
            obj.attributes.Add(new MapObjectAttributeData { key = "h", value = "2" });
            obj.EnsureStructuredData();
            return obj;
        }
    }
}
