using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using PFE.Core;
using PFE.Net;
using PFE.Sim.Replication;
using PFE.Systems.Map.Scripting;

namespace PFE.Tests.EditMode.Core
{
    /// <summary>
    /// The <c>ScriptPresentation</c> half of the campaign fix: the wire record, the host's publish gate
    /// and the client's replay mapping.
    ///
    /// <para><b>Why these four things and not "a cutscene plays".</b> Nothing here can run a cutscene —
    /// that needs a scene, a HUD and a text table. What can regress silently, and what these pin, is
    /// each seam between the host's interpreter and the client's screen: the byte order of a record with
    /// six positionally-shared fields, the refusal of a verb this build does not know, the admission
    /// ceiling that drops a kind before it is read, the role gate that stops a replayed line being
    /// re-broadcast, and the mapping that decides which slot is the dialogue row and which is the loop
    /// count.</para>
    /// </summary>
    [TestFixture]
    public class SimScriptPresentationTests
    {
        private static SimScriptPresentation Sample(SimScriptPresentationVerb verb)
        {
            return new SimScriptPresentation
            {
                Verb = verb,
                Text = "text-" + (byte)verb,
                Sub = "sub-" + (byte)verb,
                Number = -7 + (int)verb,
                Value = 0.25f + (byte)verb,
                FlagA = ((byte)verb & 1) != 0,
                FlagB = ((byte)verb & 2) != 0,
            };
        }

        // ── The record ────────────────────────────────────────────────────────

        /// <summary>
        /// Every verb survives a round trip with every slot populated.
        ///
        /// <para><b>Populating all six fields is the point.</b> The fields are positionally shared — the
        /// same <c>Number</c> is a dialogue row for one verb and a loop count for another — so a reader
        /// that swapped two <c>Write</c> calls would still pass a test that only filled the slots the
        /// verb actually uses. Filling everything makes a transposition show up as a mismatch rather than
        /// as a cutscene that quietly shows row 3 forever.</para>
        ///
        /// <para>The loop is over <c>Enum.GetValues</c>, so a verb added later without a round trip is
        /// covered automatically instead of being silently untested.</para>
        /// </summary>
        [Test]
        public void ScriptPresentation_RoundTripsEveryVerb()
        {
            Array verbs = Enum.GetValues(typeof(SimScriptPresentationVerb));
            Assert.Greater(verbs.Length, 1, "The verb enum must actually be populated.");

            for (int i = 0; i < verbs.Length; i++)
            {
                var verb = (SimScriptPresentationVerb)verbs.GetValue(i);
                SimScriptPresentation sent = Sample(verb);

                byte[] bytes = SimReplicationPayloadSerializer.Serialize(sent);
                SimScriptPresentation read = SimReplicationPayloadSerializer.ReadScriptPresentation(bytes);

                Assert.AreEqual(sent, read, $"Verb {verb} did not survive the wire.");
            }
        }

        /// <summary>
        /// A verb this build does not define is refused at read time, not ignored at the consumer.
        ///
        /// <para>This is the newer-host case: a peer on a later build sends verb 200. Dropping it in the
        /// replayer would leave a cutscene with a missing line and nothing counted anywhere. Throwing
        /// makes it a <c>MalformedEnvelopeCount</c> — a number the overlay shows.</para>
        /// </summary>
        [Test]
        public void ScriptPresentation_RefusesAnUnknownVerb()
        {
            var unknown = new SimScriptPresentation { Verb = (SimScriptPresentationVerb)200 };
            byte[] bytes = SimReplicationPayloadSerializer.Serialize(unknown);

            Assert.Throws<InvalidDataException>(
                () => SimReplicationPayloadSerializer.ReadScriptPresentation(bytes),
                "An unknown verb is a payload from a newer build; it must be refused, not replayed as " +
                "a no-op.");
        }

        /// <summary>
        /// Trailing bytes are a refusal. The shared reader is strict for every payload; this pins that
        /// the new record did not get a lenient overload.
        /// </summary>
        [Test]
        public void ScriptPresentation_RefusesTrailingBytes()
        {
            byte[] bytes = SimReplicationPayloadSerializer.Serialize(
                Sample(SimScriptPresentationVerb.Message));
            byte[] longer = new byte[bytes.Length + 1];
            Buffer.BlockCopy(bytes, 0, longer, 0, bytes.Length);

            Assert.Throws<InvalidDataException>(
                () => SimReplicationPayloadSerializer.ReadScriptPresentation(longer));
        }

        // ── The transport boundary ────────────────────────────────────────────

        /// <summary>
        /// The new kind is inside the declared range, and carries a payload.
        ///
        /// <para>Both halves matter for the same reason they did for <c>PeerLoadout</c>: a kind above
        /// <c>HighestKnownKind</c> is dropped by the adapter while the pure endpoint believes it is
        /// legal, and an empty payload is the <c>Heartbeat</c> case only — a presentation with no verb
        /// is a truncated packet, not a message.</para>
        /// </summary>
        [Test]
        public void ScriptPresentation_IsAdmittedAtTheTransportBoundary()
        {
            Assert.IsTrue(
                SimReplicationProtocolRules.IsKnownKind(SimReplicationMessageKind.ScriptPresentation),
                "HighestKnownKind must move with the enum, or the adapter drops the kind the protocol " +
                "defines — the exact v11 failure.");

            byte[] payload = SimReplicationPayloadSerializer.Serialize(
                Sample(SimScriptPresentationVerb.Dialogue));

            Assert.IsTrue(PfeReplicationWireRules.IsAdmissible(Envelope(payload)),
                "The adapter refused a message the protocol defines.");

            Assert.IsFalse(PfeReplicationWireRules.IsAdmissible(Envelope(Array.Empty<byte>())),
                "Only the heartbeat may carry an empty payload.");
        }

        private static SimReplicationEnvelope Envelope(byte[] payload)
        {
            return new SimReplicationEnvelope
            {
                Kind = SimReplicationMessageKind.ScriptPresentation,
                Payload = payload,
                ProtocolVersion = SimReplicationProtocolRules.CurrentProtocolVersion,
                SessionId = 0x1122334455667788UL,
                PeerId = 1u,
                Sequence = 1u,
            };
        }

        // ── The host's publish gate ───────────────────────────────────────────

        private sealed class RecordingSink : IScriptPresentationSink
        {
            public readonly List<SimScriptPresentation> Published = new List<SimScriptPresentation>();

            public void Publish(in SimScriptPresentation presentation)
            {
                Published.Add(presentation);
            }
        }

        /// <summary>
        /// The relay shows the line locally, and publishes it only on the host.
        ///
        /// <para><b>The client half is the one that matters.</b> A client replays host messages through
        /// this same object, so without the role gate every replayed line would be re-broadcast: one
        /// extra reliable message per line per peer, growing for as long as the cutscene runs. The
        /// host half is the control — a relay that published nothing would also pass a
        /// client-only assertion.</para>
        /// </summary>
        [Test]
        public void ScriptPresentationRelay_PublishesOnTheHostAndNotOnTheClient()
        {
            try
            {
                SimAuthorityContext.SetPeerRole(SimPeerRole.Host);

                var inner = new RecordingHost();
                var relay = new ScriptPresentationRelay(inner);
                var sink = new RecordingSink();
                relay.Sink = sink;

                relay.ShowMessage("trDownJump", down: true, push: false);

                Assert.AreEqual(1, inner.Calls.Count,
                    "The host's own player must see the banner regardless of the wire.");
                Assert.AreEqual(1, sink.Published.Count,
                    "The host must publish what it showed, or no peer ever sees a cutscene.");

                SimScriptPresentation published = sink.Published[0];
                Assert.AreEqual(SimScriptPresentationVerb.Message, published.Verb);
                Assert.AreEqual("trDownJump", published.Text);
                Assert.IsTrue(published.FlagA, "`down` travels in FlagA for the message verb.");
                Assert.IsFalse(published.FlagB, "`push` travels in FlagB for the message verb.");

                // Client: shown, not published.
                SimAuthorityContext.SetPeerRole(SimPeerRole.Client);
                sink.Published.Clear();
                inner.Calls.Clear();

                relay.ShowMessage("trDownJump", down: false, push: true);

                Assert.AreEqual(1, inner.Calls.Count, "A replayed line must still reach the screen.");
                Assert.AreEqual(0, sink.Published.Count,
                    "A client must never re-broadcast a replayed presentation — that is an echo that " +
                    "grows the reliable channel for as long as the cutscene runs.");
            }
            finally
            {
                SimAuthorityContext.Reset();
            }
        }

        /// <summary>
        /// With no sink — the single-player case — the relay is a pass-through. A solo session must not
        /// pay for, or depend on, the replication layer existing.
        /// </summary>
        [Test]
        public void ScriptPresentationRelay_WithoutASinkIsAPassThrough()
        {
            var inner = new RecordingHost();
            var relay = new ScriptPresentationRelay(inner);

            Assert.DoesNotThrow(() => relay.ShowLandLevel("begin"));
            Assert.AreEqual(1, inner.Calls.Count);
        }

        // ── The client's replay mapping ───────────────────────────────────────

        /// <summary>
        /// Every verb lands on its own host method, with the positional slots mapped the way the wire
        /// says.
        ///
        /// <para><b>This is the test that catches a transposition.</b> The record shares four slots
        /// across fourteen verbs, so "which slot is the row index" is a decision that only exists in
        /// <c>ScriptPresentationReplay.Apply</c>. A wrong mapping here shows the wrong dialogue line to
        /// every client while the host's own screen is perfect — the hardest kind of bug to notice.</para>
        /// </summary>
        [Test]
        public void ScriptPresentationReplay_MapsEveryVerbToItsCall()
        {
            var host = new RecordingHost();

            ScriptPresentationReplay.Apply(host, new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.Dialogue,
                Text = "begDial",
                Number = 2,
                FlagA = true,
                FlagB = false,
            });
            Assert.AreEqual("ShowDialogue(begDial,2,True,False)", host.Calls[0],
                "Dialogue: Text is the id, Number the row, FlagA `down`, FlagB `wait`.");

            ScriptPresentationReplay.Apply(host, new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.RawDialogue,
                Text = "hello",
                Number = 2,
                FlagA = false,
                FlagB = true,
            });
            Assert.AreEqual("ShowRawDialogue(hello,2,False,True)", host.Calls[1],
                "RawDialogue: Number is `mod`, FlagA `push`, FlagB `wait`.");

            ScriptPresentationReplay.Apply(host, new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.Black,
                Value = 0.75f,
            });
            Assert.AreEqual("SetBlack(0.75)", host.Calls[2], "Black: Value is the alpha.");

            ScriptPresentationReplay.Apply(host, new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.BlackFade,
                Value = -0.5f,
            });
            Assert.AreEqual("SetBlackFade(-0.5)", host.Calls[3], "BlackFade: Value is the rate.");

            ScriptPresentationReplay.Apply(host, new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.Music,
                Text = "theme",
                Number = 3,
            });
            Assert.AreEqual("PlayMusic(theme,3)", host.Calls[4], "Music: Number is the loop count.");

            ScriptPresentationReplay.Apply(host, new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.Pip,
                Text = "stats",
                Sub = "skills",
            });
            Assert.AreEqual("OpenPipPage(stats,skills)", host.Calls[5], "Pip: Sub is the sub-page.");

            ScriptPresentationReplay.Apply(host, new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.Control,
                FlagA = true,
            });
            Assert.AreEqual("SetControlEnabled(True)", host.Calls[6]);

            ScriptPresentationReplay.Apply(host, new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.Turn,
                FlagA = true,
            });
            Assert.AreEqual("TurnPlayer(True)", host.Calls[7]);

            ScriptPresentationReplay.Apply(host, new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.Anim,
                Text = "punch",
                FlagA = true,
            });
            Assert.AreEqual("PlayPlayerAnimation(punch,True)", host.Calls[8]);

            ScriptPresentationReplay.Apply(host, new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.LandLevel,
                Text = "begin",
            });
            Assert.AreEqual("ShowLandLevel(begin)", host.Calls[9]);

            ScriptPresentationReplay.Apply(host, new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.HideDialogue,
            });
            Assert.AreEqual("HideDialogue()", host.Calls[10]);

            ScriptPresentationReplay.Apply(host, new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.Gui,
                FlagA = false,
            });
            Assert.AreEqual("SetGuiEnabled(False)", host.Calls[11]);

            ScriptPresentationReplay.Apply(host, new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.ClearIntro,
            });
            Assert.AreEqual("ClearCameraIntro()", host.Calls[12]);

            Assert.AreEqual(13, host.Calls.Count, "No verb may fire more than one host call.");
        }

        /// <summary>A null host is a no-op rather than a throw: a replayed line arriving before the UI
        /// exists is normal during a room build.</summary>
        [Test]
        public void ScriptPresentationReplay_IgnoresANullHost()
        {
            Assert.DoesNotThrow(() => ScriptPresentationReplay.Apply(null,
                new SimScriptPresentation { Verb = SimScriptPresentationVerb.Message, Text = "x" }));
        }

        /// <summary>
        /// Records every call as a comparable string, so a mapping assertion reads as the call itself
        /// rather than as an index into a list of objects.
        /// </summary>
        private sealed class RecordingHost : IScriptPresentationHost
        {
            public readonly List<string> Calls = new List<string>();

            public void ShowMessage(string messKey, bool down, bool push) =>
                Calls.Add($"ShowMessage({messKey},{down},{push})");

            public bool ShowDialogue(string dialogueId, int lineIndex, bool down, bool wait)
            {
                Calls.Add($"ShowDialogue({dialogueId},{lineIndex},{down},{wait})");
                return true;
            }

            public void ShowRawDialogue(string text, int mod, bool push, bool wait) =>
                Calls.Add($"ShowRawDialogue({text},{mod},{push},{wait})");

            public void HideDialogue() => Calls.Add("HideDialogue()");

            public void SetControlEnabled(bool enabled) => Calls.Add($"SetControlEnabled({enabled})");

            public void SetGuiEnabled(bool enabled) => Calls.Add($"SetGuiEnabled({enabled})");

            public void SetBlack(float alpha) => Calls.Add($"SetBlack({alpha})");

            public void SetBlackFade(float rate) => Calls.Add($"SetBlackFade({rate})");

            public void PlayPlayerAnimation(string animation, bool flag) =>
                Calls.Add($"PlayPlayerAnimation({animation},{flag})");

            public void TurnPlayer(bool faceRight) => Calls.Add($"TurnPlayer({faceRight})");

            public void PlayMusic(string trackId, int loops) => Calls.Add($"PlayMusic({trackId},{loops})");

            public void ClearCameraIntro() => Calls.Add("ClearCameraIntro()");

            public void OpenPipPage(string page, string subPage) => Calls.Add($"OpenPipPage({page},{subPage})");

            public void ShowLandLevel(string landId) => Calls.Add($"ShowLandLevel({landId})");
        }
    }
}
