using PFE.Core;
using PFE.Sim.Replication;

namespace PFE.Systems.Map.Scripting
{
    /// <summary>
    /// Where a host's script presentation calls go once they have been applied locally — in practice
    /// the replication session's <c>BroadcastScriptPresentation</c>.
    ///
    /// <para><b>An interface rather than a direct call</b> because the transport lives in a different
    /// assembly from the interpreter. <c>ScriptSystem</c> is in the view layer; FishNet's session is
    /// not, and neither may reference the other's types. The sink is the seam, and it is deliberately
    /// one method: everything the client needs to know is in the record.</para>
    /// </summary>
    public interface IScriptPresentationSink
    {
        void Publish(in SimScriptPresentation presentation);
    }

    /// <summary>
    /// The <see cref="IScriptPresentationHost"/> the interpreter actually holds: applies every call
    /// locally, and — when this process is the campaign authority and peers are connected — also sends
    /// it to them as a <see cref="SimScriptPresentation"/>.
    ///
    /// <para><b>Why a decorator and not a call inside <c>ScriptRunner</c>.</b> The runner knows which
    /// verb it is executing, but it does not know whether a client needs to see it; the host does. And
    /// the presentation host is already the single funnel for "something is shown" — every one of the
    /// fourteen verbs reaches the screen through it. Wrapping that one object means a verb added later
    /// replicates for free, and nothing in the interpreter changes.</para>
    ///
    /// <para><b>Why the local call happens first.</b> The host's own player must see the cutscene even
    /// if the wire refuses the message (no peers, a full journal, a disconnecting peer). Broadcasting
    /// first would make the host's own presentation depend on the transport's success.</para>
    ///
    /// <para><b>Why the publish is gated on <see cref="SimAuthorityContext.IsCampaignAuthority"/> and
    /// not on "do I have peers".</b> A client replays host messages through this same object, and
    /// without the role gate every replayed line would be re-broadcast — an echo that grows the
    /// reliable channel by one message per line per peer. The role is the correct test: only the
    /// author of the script has anything new to say.</para>
    /// </summary>
    public sealed class ScriptPresentationRelay : IScriptPresentationHost
    {
        private readonly IScriptPresentationHost _inner;

        public ScriptPresentationRelay(IScriptPresentationHost inner)
        {
            _inner = inner;
        }

        /// <summary>
        /// The host this relay wraps. The client's replayer targets this one directly, so a replayed
        /// line reaches the screen without passing the publish gate at all.
        /// </summary>
        public IScriptPresentationHost Inner => _inner;

        /// <summary>
        /// Set by the replication session once it exists. Null is the normal single-player state and
        /// means "apply locally and stop".
        /// </summary>
        public IScriptPresentationSink Sink { get; set; }

        private void Publish(in SimScriptPresentation presentation)
        {
            if (Sink == null) return;
            if (!SimAuthorityContext.IsCampaignAuthority) return;
            Sink.Publish(in presentation);
        }

        public void ShowMessage(string messKey, bool down, bool push)
        {
            _inner?.ShowMessage(messKey, down, push);
            Publish(new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.Message,
                Text = messKey,
                FlagA = down,
                FlagB = push,
            });
        }

        public bool ShowDialogue(string dialogueId, int lineIndex, bool down, bool wait)
        {
            bool shown = _inner != null && _inner.ShowDialogue(dialogueId, lineIndex, down, wait);

            // Published even when the host's own lookup failed: the client has its own text table and
            // may well have the row (a client running a different language pack is the normal case).
            // Withholding it would make the host's missing pack silently silence every peer too.
            Publish(new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.Dialogue,
                Text = dialogueId,
                Number = lineIndex,
                FlagA = down,
                FlagB = wait,
            });

            return shown;
        }

        public void ShowRawDialogue(string text, int mod, bool push, bool wait)
        {
            _inner?.ShowRawDialogue(text, mod, push, wait);
            Publish(new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.RawDialogue,
                Text = text,
                Number = mod,
                FlagA = push,
                FlagB = wait,
            });
        }

        public void HideDialogue()
        {
            _inner?.HideDialogue();
            Publish(new SimScriptPresentation { Verb = SimScriptPresentationVerb.HideDialogue });
        }

        public void SetControlEnabled(bool enabled)
        {
            _inner?.SetControlEnabled(enabled);
            Publish(new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.Control,
                FlagA = enabled,
            });
        }

        public void SetGuiEnabled(bool enabled)
        {
            _inner?.SetGuiEnabled(enabled);
            Publish(new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.Gui,
                FlagA = enabled,
            });
        }

        public void SetBlack(float alpha)
        {
            _inner?.SetBlack(alpha);
            Publish(new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.Black,
                Value = alpha,
            });
        }

        public void SetBlackFade(float rate)
        {
            _inner?.SetBlackFade(rate);
            Publish(new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.BlackFade,
                Value = rate,
            });
        }

        public void PlayPlayerAnimation(string animation, bool flag)
        {
            _inner?.PlayPlayerAnimation(animation, flag);
            Publish(new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.Anim,
                Text = animation,
                FlagA = flag,
            });
        }

        public void TurnPlayer(bool faceRight)
        {
            _inner?.TurnPlayer(faceRight);
            Publish(new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.Turn,
                FlagA = faceRight,
            });
        }

        public void PlayMusic(string trackId, int loops)
        {
            _inner?.PlayMusic(trackId, loops);
            Publish(new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.Music,
                Text = trackId,
                Number = loops,
            });
        }

        public void ClearCameraIntro()
        {
            _inner?.ClearCameraIntro();
            Publish(new SimScriptPresentation { Verb = SimScriptPresentationVerb.ClearIntro });
        }

        public void OpenPipPage(string page, string subPage)
        {
            _inner?.OpenPipPage(page, subPage);
            Publish(new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.Pip,
                Text = page,
                Sub = subPage,
            });
        }

        public void ShowLandLevel(string landId)
        {
            _inner?.ShowLandLevel(landId);
            Publish(new SimScriptPresentation
            {
                Verb = SimScriptPresentationVerb.LandLevel,
                Text = landId,
            });
        }
    }

    /// <summary>
    /// Replays a <see cref="SimScriptPresentation"/> received from the host onto a local
    /// <see cref="IScriptPresentationHost"/>.
    ///
    /// <para><b>The one place the positional fields get their meaning.</b> The wire record has four
    /// generic slots (<c>Text</c>, <c>Sub</c>, <c>Number</c>, <c>Value</c>) plus two flags, because
    /// fourteen verbs do not share a signature. This switch is where "for <c>Dialogue</c>, Number is the
    /// row index and FlagB is wait" is written down — once, in a function that can be read top to
    /// bottom, rather than at fourteen call sites that each re-derive it.</para>
    ///
    /// <para><b>A client never re-broadcasts.</b> The host hands this the plain presentation host, not
    /// the relay, so a replayed line cannot echo back. (The relay would refuse anyway — see its role
    /// gate — but relying on two guards to stay aligned is how the third one gets forgotten.)</para>
    /// </summary>
    public static class ScriptPresentationReplay
    {
        public static void Apply(IScriptPresentationHost host, in SimScriptPresentation presentation)
        {
            if (host == null) return;

            switch (presentation.Verb)
            {
                case SimScriptPresentationVerb.Message:
                    host.ShowMessage(presentation.Text, presentation.FlagA, presentation.FlagB);
                    break;
                case SimScriptPresentationVerb.Dialogue:
                    host.ShowDialogue(presentation.Text, presentation.Number,
                        presentation.FlagA, presentation.FlagB);
                    break;
                case SimScriptPresentationVerb.RawDialogue:
                    host.ShowRawDialogue(presentation.Text, presentation.Number,
                        presentation.FlagA, presentation.FlagB);
                    break;
                case SimScriptPresentationVerb.HideDialogue:
                    host.HideDialogue();
                    break;
                case SimScriptPresentationVerb.Control:
                    host.SetControlEnabled(presentation.FlagA);
                    break;
                case SimScriptPresentationVerb.Gui:
                    host.SetGuiEnabled(presentation.FlagA);
                    break;
                case SimScriptPresentationVerb.Black:
                    host.SetBlack(presentation.Value);
                    break;
                case SimScriptPresentationVerb.BlackFade:
                    host.SetBlackFade(presentation.Value);
                    break;
                case SimScriptPresentationVerb.Anim:
                    host.PlayPlayerAnimation(presentation.Text, presentation.FlagA);
                    break;
                case SimScriptPresentationVerb.Turn:
                    host.TurnPlayer(presentation.FlagA);
                    break;
                case SimScriptPresentationVerb.Music:
                    host.PlayMusic(presentation.Text, presentation.Number);
                    break;
                case SimScriptPresentationVerb.ClearIntro:
                    host.ClearCameraIntro();
                    break;
                case SimScriptPresentationVerb.Pip:
                    host.OpenPipPage(presentation.Text, presentation.Sub);
                    break;
                case SimScriptPresentationVerb.LandLevel:
                    host.ShowLandLevel(presentation.Text);
                    break;
                case SimScriptPresentationVerb.None:
                    break;
            }
        }
    }
}
