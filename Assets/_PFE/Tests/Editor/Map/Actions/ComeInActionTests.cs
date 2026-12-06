using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using PFE.Systems.Map;
using PFE.Systems.Map.Actions;

namespace PFE.Tests.Editor.Map.Actions
{
    /// <summary>
    /// Tests for <c>allact == "comein"</c> — the "Z door".
    ///
    /// <para>Oracle: <c>Interact.as:1619-1621</c> → <c>outLoc(5, this.X, this.Y)</c> →
    /// <c>Land.gotoLoc(5, x, y)</c>, where case 5 flips z only (<c>Land.as:1330-1332</c>) and takes the
    /// arrival point from the passed coordinates (<c>:1367-1371</c>).</para>
    /// </summary>
    [TestFixture]
    public class ComeInActionTests
    {
        private static ObjectActionContext Context(
            GameObject user = null,
            Vector3 worldPosition = default,
            string zStep = null)
        {
            var obj = new ObjectInstance { objectId = "indoor2", definitionId = "indoor2" };
            obj.attributes.Add(new MapObjectAttributeData { key = "allact", value = ComeInAction.Id });
            if (zStep != null)
            {
                obj.attributes.Add(new MapObjectAttributeData { key = ComeInAction.ZStepAttribute, value = zStep });
            }

            var room = new RoomInstance
            {
                id = "room_0_0",
                width = WorldConstants.ROOM_WIDTH,
                height = WorldConstants.ROOM_HEIGHT
            };

            return new ObjectActionContext(room, obj, user, worldPosition);
        }

        [Test]
        public void Constructor_WithNoTransition_Throws()
        {
            Assert.Throws<ArgumentNullException>(() => new ComeInAction(null));
        }

        [Test]
        public void ActionId_IsComein()
        {
            Assert.AreEqual("comein", new ComeInAction(new FakeLayerTransition()).ActionId);
        }

        [Test]
        public void CanExecute_MirrorsWhetherTheOppositeLayerIsReachable()
        {
            var transition = new FakeLayerTransition { CanToggleLayerValue = false };
            var action = new ComeInAction(transition);

            Assert.IsFalse(action.CanExecute(Context()), "AS3 returns null from gotoLoc when locs[x][y][z] is empty.");

            transition.CanToggleLayerValue = true;
            Assert.IsTrue(action.CanExecute(Context()));
        }

        [Test]
        public void Execute_WhenTheLayerIsUnreachable_DoesNotTouchTheTransition()
        {
            var transition = new FakeLayerTransition { CanToggleLayerValue = false };

            Assert.IsFalse(new ComeInAction(transition).Execute(Context()));
            Assert.AreEqual(0, transition.ToggleCalls);
        }

        [Test]
        public void Execute_ArrivesAtTheTriggerNotAtThePlayer()
        {
            // The reason ObjectActionContext carries WorldPosition at all. AS3 spawns the player at the
            // door's own X/Y, which differs from the player's position by the interaction reach — so a
            // test that passed the player's position would pass with the wrong rule.
            var transition = new FakeLayerTransition();
            var player = new GameObject("ComeInTestPlayer");
            player.transform.position = new Vector3(99f, 99f, 0f);

            try
            {
                var context = Context(player, new Vector3(3.5f, 4.5f, 0f));

                Assert.IsTrue(new ComeInAction(transition).Execute(context));
                Assert.AreEqual(1, transition.ToggleCalls);
                Assert.AreSame(player, transition.LastPlayer);
                Assert.AreEqual(new Vector3(3.5f, 4.5f, 0f), transition.LastWorldPosition);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(player);
            }
        }

        [Test]
        public void Execute_ReportsWhatTheTransitionDid()
        {
            var transition = new FakeLayerTransition { ToggleResult = false };
            var action = new ComeInAction(transition);

            Assert.IsFalse(action.Execute(Context()), "A refused toggle must not report success.");

            transition.ToggleResult = true;
            Assert.IsTrue(action.Execute(Context()));
        }

        [Test]
        public void ThroughTheDispatcher_AnUnreachableLayerIsRefusedRatherThanOpened()
        {
            // The end-to-end shape the door presenter relies on: no handler ran, no toggle attempted,
            // and nothing reported as unhandled — so the caller stops instead of opening the door.
            var transition = new FakeLayerTransition { CanToggleLayerValue = false };
            var reported = new List<string>();
            var dispatcher = new ObjectActionDispatcher(reported.Add);
            dispatcher.Register(new ComeInAction(transition));

            Assert.AreEqual(ObjectActionOutcome.Refused, dispatcher.Dispatch(Context()));
            Assert.AreEqual(0, transition.ToggleCalls);
            Assert.AreEqual(0, reported.Count);
        }

        [Test]
        public void ThroughTheDispatcher_AReachableLayerIsHandled()
        {
            // Complement to the test above: without this, a dispatcher that refused everything would
            // pass the refusal test.
            var transition = new FakeLayerTransition();
            var dispatcher = new ObjectActionDispatcher(_ => { });
            dispatcher.Register(new ComeInAction(transition));

            Assert.AreEqual(ObjectActionOutcome.Handled, dispatcher.Dispatch(Context()));
            Assert.AreEqual(1, transition.ToggleCalls);
        }

        // ---- zstep: the multi-band extension ---------------------------------------------------------
        //
        // AS3's stack is exactly two layers deep, so `locZ = 1 - locZ` is total and no door ever had to
        // say where it leads. A banded procedural land stacks D bands on one (x, y); 1 - 2 is -1, not 3.
        // These pin that an authored door is unaffected and a band door is obeyed in the direction it
        // asked for — the second half matters because a FakeLayerTransition that ignored the delta would
        // pass a test that only counted calls.

        [Test]
        public void WithoutZStep_TheDoorStillFlips_AndNeverAsksForAStep()
        {
            // The nine authored `comein` doors carry no zstep and must keep toggling. A change that made
            // the attribute required would fail here rather than in a story land.
            var transition = new FakeLayerTransition();
            var action = new ComeInAction(transition);

            Assert.IsTrue(action.Execute(Context()), "An authored Z door must still work with no zstep.");
            Assert.AreEqual(1, transition.ToggleCalls);
            Assert.AreEqual(0, transition.StepCalls);
        }

        [Test]
        public void WithPositiveZStep_TheDoorClimbsByThatManyBands()
        {
            var transition = new FakeLayerTransition();

            Assert.IsTrue(new ComeInAction(transition).Execute(Context(zStep: "+1")));

            CollectionAssert.AreEqual(new[] { 1 }, transition.StepDeltas);
            Assert.AreEqual(0, transition.ToggleCalls, "A band door must not also flip.");
        }

        [Test]
        public void WithNegativeZStep_TheDoorDescendsByThatManyBands()
        {
            var transition = new FakeLayerTransition();

            Assert.IsTrue(new ComeInAction(transition).Execute(Context(zStep: "-1")));

            CollectionAssert.AreEqual(new[] { -1 }, transition.StepDeltas);
            Assert.AreEqual(0, transition.ToggleCalls);
        }

        [Test]
        public void WithATwoBandZStep_TheDeltaIsPassedThroughUnclamped()
        {
            // The transition layer decides whether the target band exists; the action must not quietly
            // rewrite a request. Clamping here would turn "skip a floor" into "move one floor" without
            // anyone being told.
            var transition = new FakeLayerTransition();

            Assert.IsTrue(new ComeInAction(transition).Execute(Context(zStep: "2")));

            CollectionAssert.AreEqual(new[] { 2 }, transition.StepDeltas);
        }

        [Test]
        public void WithZStep_CanExecuteMirrorsTheStepNotTheFlip()
        {
            // The trap: a land that has an interior above but no band beyond it. The flip is available and
            // the step is not, so a CanExecute that consulted CanToggleLayer would report the door usable
            // and then Execute would call StepLayer, which refuses — a door that opens and does nothing.
            var transition = new FakeLayerTransition
            {
                CanToggleLayerValue = true,
                CanStepLayerValue = false
            };

            Assert.IsFalse(new ComeInAction(transition).CanExecute(Context(zStep: "+1")));
        }

        [Test]
        public void WithAMalformedZStep_TheDoorIsRefusedRatherThanFlipped()
        {
            // `zstep="up"` is an authoring bug. Flipping instead would move the player to 1 - z, which in a
            // four-band stack is a band nobody asked for. A zero delta is what every CanStepLayer refuses.
            var transition = new FakeLayerTransition();

            Assert.IsFalse(new ComeInAction(transition).Execute(Context(zStep: "up")));
            Assert.AreEqual(0, transition.ToggleCalls, "A typo must not silently become AS3's flip.");
            Assert.AreEqual(0, transition.StepCalls, "The refusal comes from the zero-delta rule, not a call.");
        }

        [Test]
        public void WithAMalformedZStep_TheRefusalDoesNotDependOnTheTransitionRejectingZero()
        {
            // The refusal must be the ACTION's decision. Relying on "every IRoomLayerTransition refuses a
            // zero delta" is a documented convention, not a type guarantee — and the first version of this
            // action did rely on it, passed, and only failed once the double was made honest. This pins the
            // behaviour against a transition that does not have that rule.
            var transition = new FakeLayerTransition { RefuseZeroDelta = false };

            Assert.IsFalse(new ComeInAction(transition).Execute(Context(zStep: "up")));
            Assert.AreEqual(0, transition.ToggleCalls, "A typo must not become AS3's flip.");
            Assert.AreEqual(0, transition.StepCalls, "The action must refuse without asking the transition.");
        }

        [Test]
        public void WithAZeroZStep_TheDoorIsRefusedRatherThanFlipped()
        {
            // `zstep="0"` is an explicit request to stay. It must not be read as "no zstep" — a door that
            // says 0 and flips would move the player somewhere the author explicitly did not ask for.
            var transition = new FakeLayerTransition();

            Assert.IsFalse(new ComeInAction(transition).Execute(Context(zStep: "0")));
            Assert.AreEqual(0, transition.ToggleCalls);
            Assert.AreEqual(0, transition.StepCalls);
        }

        [Test]
        public void WithAWhitespaceZStep_TheDoorFlips()
        {
            // Whitespace is "not set", not "malformed": an empty attribute is what a placement gets when a
            // tool writes the key with no value, and refusing those would be a trap.
            var transition = new FakeLayerTransition();

            Assert.IsTrue(new ComeInAction(transition).Execute(Context(zStep: "   ")));
            Assert.AreEqual(1, transition.ToggleCalls);
            Assert.AreEqual(0, transition.StepCalls);
        }
    }
}
