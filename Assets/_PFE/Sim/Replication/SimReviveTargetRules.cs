using System;

namespace PFE.Sim.Replication
{
    /// <summary>
    /// One candidate for a revive, in the space the caller measures its reach in — world units, the
    /// same space <c>WorldConstants.ACTION_REACH</c> and both body transforms already use.
    ///
    /// <para><b>Why a plain struct and not a list of scene objects.</b> The "which downed teammate is at
    /// my feet" decision is a rule, and the two rescuers that make it — a peer's simulated body
    /// (<c>PfeInteractSink.ApplyRevive</c>) and the host's own cursor — must agree. Keeping the choice
    /// in the pure layer lets it be executed offline instead of only discovered in a play-test, and it
    /// keeps <c>UnityEngine</c> out of the answer.</para>
    /// </summary>
    public readonly struct SimReviveCandidate
    {
        public SimReviveCandidate(float x, float y, bool isDowned)
        {
            X = x;
            Y = y;
            IsDowned = isDowned;
        }

        /// <summary>Candidate world X.</summary>
        public float X { get; }

        /// <summary>Candidate world Y.</summary>
        public float Y { get; }

        /// <summary>Whether this candidate is on the floor and therefore revivable.</summary>
        public bool IsDowned { get; }
    }

    /// <summary>
    /// Picks the downed body a revive press acts on: the nearest one within reach.
    ///
    /// <para><b>The bug this rule prevents.</b> A revive names a person, not a room object, so the
    /// command channel resolves it by proximity. If "nearest" were computed with a different reach, or
    /// if it could select a body that is not downed, then one machine would revive a teammate the other
    /// refuses — the two sides disagree about who was picked up. One function, called by the host-side
    /// sink, makes host → client and client → client revives use exactly the same selection as the
    /// local cursor does.</para>
    ///
    /// <para><b>Self-exclusion is the caller's job.</b> The caller skips the acting body before it
    /// builds the array: a rule that guessed which candidate was "the caller" from position would get
    /// it wrong the moment two players stand on the same tile.</para>
    /// </summary>
    public static class SimReviveTargetRules
    {
        /// <summary>
        /// The index of the nearest downed candidate within <paramref name="reach"/>, or −1.
        ///
        /// <para>Ties resolve to the lowest index, which makes the answer deterministic: two teammates
        /// down on the same spot must not flip selection between ticks and produce two revives. A
        /// non-finite coordinate is skipped rather than allowed to win a NaN comparison.</para>
        /// </summary>
        public static int FindNearest(
            float fromX, float fromY, SimReviveCandidate[] candidates, float reach)
        {
            if (candidates == null || candidates.Length == 0) return -1;
            if (!IsFinite(fromX) || !IsFinite(fromY) || !(reach > 0f)) return -1;

            float bestDistanceSquared = reach * reach;
            int best = -1;

            for (int i = 0; i < candidates.Length; i++)
            {
                SimReviveCandidate candidate = candidates[i];
                if (!candidate.IsDowned) continue;
                if (!IsFinite(candidate.X) || !IsFinite(candidate.Y)) continue;

                float dx = candidate.X - fromX;
                float dy = candidate.Y - fromY;
                float distanceSquared = dx * dx + dy * dy;
                if (distanceSquared > bestDistanceSquared) continue;

                // `<=` with the index scan forward means the FIRST candidate wins an exact tie.
                if (best >= 0 && distanceSquared >= bestDistanceSquared) continue;

                best = i;
                bestDistanceSquared = distanceSquared;
            }

            return best;
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }
    }
}
