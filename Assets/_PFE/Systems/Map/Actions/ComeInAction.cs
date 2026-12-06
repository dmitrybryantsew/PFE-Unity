using System;
using System.Collections.Generic;
using System.Globalization;

namespace PFE.Systems.Map.Actions
{
    /// <summary>
    /// <c>allact == "comein"</c> — a "Z door": step through to the opposite layer of the same land cell.
    ///
    /// <para><b>Oracle, end to end.</b> <c>Interact.as:1619-1621</c> calls
    /// <c>World.w.gg.outLoc(5, this.X, this.Y)</c>; <c>UnitPlayer.outLoc</c>
    /// (<c>UnitPlayer.as:540-559</c>) applies the player-state guards and forwards to
    /// <c>Land.gotoLoc(5, X, Y)</c>; there <c>param1 == 5</c> means <c>locZ = 1 - locZ</c>
    /// (<c>Land.as:1330-1332</c>) and the arrival point is taken verbatim from the passed coordinates
    /// (<c>:1367-1371</c>) rather than computed from the player's position.</para>
    ///
    /// <para><b>This is not an edge transition.</b> x and y do not change, and the player arrives at the
    /// door. That is why nothing here needs z-aware adjacency — AS3 has none either: <c>gotoLoc</c>'s
    /// directions 1–4 move in the plane and only case 5 touches z. Modelling the toggle as a fifth
    /// adjacency would have been an invention.</para>
    ///
    /// <para>The doors that carry this are exactly nine objects: <c>indoor1..4</c>, <c>instdoor</c>,
    /// <c>inbasedoor</c> and <c>inencldoor</c> (<c>AllData.as:4916-4922</c>, the seven literally named
    /// "…Z"), plus <c>door_st1</c> and <c>door_st2</c> (<c>AllData.as:5040-5041</c>). Grep
    /// <c>allact='comein'</c> and those nine are the whole set.</para>
    ///
    /// <para><b><c>doorboss</c> is not one of them.</b> It is worth saying outright because the name
    /// invites the assumption: <c>doorboss</c> carries no <c>allact</c> at all
    /// (<c>AllData.as:5019</c>, <c>inter='8' tip='box' wall='1'</c>), and it reaches a prob room through
    /// the <c>prob</c> attribute that <c>Interact.allAct</c> tests <i>before</i> the <c>allact</c> switch
    /// (<c>Interact.as:1558-1565</c>). An earlier version of this comment listed it here, which would
    /// send a reader looking for a <c>comein</c> handler on an object that never dispatches one.</para>
    ///
    /// <para><b>Beyond the oracle: the <c>zstep</c> attribute.</b> AS3's stack is exactly two layers deep,
    /// so <c>locZ = 1 - locZ</c> is total and no door ever had to say where it leads. A banded procedural
    /// land stacks <c>D</c> bands on one <c>(x, y)</c>, where <c>1 - 2</c> is <c>-1</c> and not <c>3</c>.
    /// A door therefore <i>may</i> carry <c>zstep="+1"</c>/<c>"-1"</c>; absent, the action behaves exactly
    /// as AS3 does. See <see cref="ReadZStep"/> — including why the direction cannot be derived from
    /// geometry.</para>
    /// </summary>
    public sealed class ComeInAction : IObjectAction
    {
        /// <summary>The <c>allact</c> value this handles.</summary>
        public const string Id = "comein";

        private readonly IRoomLayerTransition _transition;

        public ComeInAction(IRoomLayerTransition transition)
        {
            _transition = transition ?? throw new ArgumentNullException(nameof(transition));
        }

        public string ActionId => Id;

        /// <summary>
        /// Whether the toggle is possible. The player-state half of AS3's guard chain — teleporting,
        /// mid-action, working, fettered, in the sky (<c>UnitPlayer.as:542</c>) and
        /// <c>World.w.possiblyOut()</c> (<c>:547</c>, which blocks it while hostiles are near) — is
        /// <b>not</b> reproduced yet; only the map-side condition is. That is the honest current state:
        /// the guards live on the player and have no port.
        /// </summary>
        public bool CanExecute(in ObjectActionContext context)
        {
            switch (ReadZStep(in context, out int delta))
            {
                case ZStep.Flip:
                    return _transition.CanToggleLayer;
                case ZStep.Step:
                    return _transition.CanStepLayer(delta);
                default:
                    return false;
            }
        }

        public bool Execute(in ObjectActionContext context)
        {
            switch (ReadZStep(in context, out int delta))
            {
                case ZStep.Flip:
                    return _transition.CanToggleLayer &&
                           _transition.ToggleLayer(context.User, context.WorldPosition);
                case ZStep.Step:
                    return _transition.CanStepLayer(delta) &&
                           _transition.StepLayer(context.User, context.WorldPosition, delta);
                default:
                    return false;
            }
        }

        /// <summary>What a door's <c>zstep</c> says to do. See <see cref="ReadZStep"/>.</summary>
        private enum ZStep
        {
            /// <summary>No <c>zstep</c>: AS3's <c>locZ = 1 - locZ</c>.</summary>
            Flip,

            /// <summary>An explicit band delta.</summary>
            Step,

            /// <summary>A <c>zstep</c> that is present but is not an integer — refuse the door.</summary>
            Invalid
        }

        /// <summary>
        /// Classify this door's <c>zstep</c> and, for <see cref="ZStep.Step"/>, hand back the delta.
        ///
        /// <para><b><see cref="ZStep.Flip"/> is the contract, not a fallback.</b> The nine authored
        /// <c>comein</c> doors (<c>AllData.as:4916-4922</c>, <c>:5040-5041</c>) carry no <c>zstep</c> and
        /// stand in two-layer lands, so a missing attribute <i>must</i> keep toggling; making it required
        /// would break all nine at once. Whitespace counts as missing, because that is what a placement gets
        /// when a tool writes the key with no value.</para>
        ///
        /// <para><b><see cref="ZStep.Invalid"/> refuses rather than guessing, and the refusal is decided
        /// here.</b> Both alternatives are worse: falling back to the flip would move the player to
        /// <c>1 - z</c>, which in a four-band stack is a band the author never meant (or <c>-1</c>), and
        /// passing the delta on as <c>0</c> would make the outcome depend on the transition layer's own
        /// zero rule — a rule a different <see cref="IRoomLayerTransition"/> is free not to have. This was
        /// found by a test: the first version returned "step by 0" and the door opened.</para>
        ///
        /// <para><b>Why the door has to say, and why it cannot be derived.</b> A banded land puts a door on
        /// <i>both</i> sides of every portal, and each door stands on the band the player is already on — so
        /// the door's own <c>landPosition.z</c> equals the player's and carries no information about where it
        /// leads. AS3 never had the problem because its stack is exactly two deep and <c>1 - z</c> is total.
        /// The attribute is therefore authored per door by whatever places it: <c>+1</c> on the door that
        /// climbs, <c>-1</c> on the one that descends.</para>
        ///
        /// <para>The warning fires once per distinct string, because <see cref="CanExecute"/> is polled for
        /// the HUD every frame.</para>
        /// </summary>
        private ZStep ReadZStep(in ObjectActionContext context, out int delta)
        {
            delta = 0;

            if (context.Object == null)
            {
                return ZStep.Flip;
            }

            string raw = context.Object.GetAttribute(ZStepAttribute);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return ZStep.Flip;
            }

            raw = raw.Trim();
            if (int.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out delta))
            {
                return ZStep.Step;
            }

            delta = 0;
            if (_reportedBadZStep.Add(raw))
            {
                UnityEngine.Debug.LogWarning(
                    $"[ComeInAction] Object '{context.ObjectId}' has zstep=\"{raw}\", which is not an integer. " +
                    "Refusing the door rather than guessing a direction. A banded land needs zstep=\"+1\" or \"-1\".");
            }

            return ZStep.Invalid;
        }

        /// <summary>The attribute a band door carries. See <see cref="ReadZStep"/>.</summary>
        public const string ZStepAttribute = "zstep";

        /// <summary>
        /// Malformed <c>zstep</c> values already reported. Instance state, not static: the dispatcher owns
        /// one action instance per land session, and a static set would outlive the scene (see the save
        /// system's <c>GameBootData</c> note for the same trap).
        /// </summary>
        private readonly HashSet<string> _reportedBadZStep = new HashSet<string>();
    }
}
