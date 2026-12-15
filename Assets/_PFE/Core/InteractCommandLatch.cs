namespace PFE.Core
{
    /// <summary>
    /// The one-frame carrier between a <b>suppressed</b> container interact and the next
    /// <c>PlayerCommand</c> build. When a joined client presses the action key on a container, the
    /// local open does not run (the host is authoritative — running it here would roll and spawn a
    /// second copy of the chest); the press instead has to ride the command channel as the
    /// <c>InteractPressed</c> edge plus its target ids.
    ///
    /// <para><b>Why a latch and not a parameter.</b> The two endpoints live on opposite sides of a
    /// frame boundary: the suppression fires inside <c>ContainerPropPresenter.Interact</c> — which the
    /// E-key path, the click path AND the hold-completion path all reach, in Update or in a SimTick —
    /// while the command is built once per Update in <c>PlayerController</c>. The press is therefore
    /// recorded here and consumed by the next command build; the command tape's per-tick fold keeps
    /// exactly-once delivery, and a press that no build ever consumes (no player, no locomotion) is
    /// dropped, which is the same answer a lost press gets.</para>
    ///
    /// <para><b>Single producer, single consumer, main thread only</b> — the process has exactly one
    /// local player, like the rest of the ambient carriers this project already uses.</para>
    /// </summary>
    public static class SimInteractCommandLatch
    {
        private static bool _pending;
        private static ulong _roomHash;
        private static int _objectIndex;

        /// <summary>Record one suppressed container interact. A second raise before consumption
        /// overwrites the first: one frame carries one press, and the edge is what matters, not the
        /// count.</summary>
        public static void Raise(ulong roomHash, int objectIndex)
        {
            _pending = true;
            _roomHash = roomHash;
            _objectIndex = objectIndex;
        }

        /// <summary>Take the pending edge, if any. Exactly one consumer gets it.</summary>
        public static bool TryConsume(out ulong roomHash, out int objectIndex)
        {
            if (!_pending)
            {
                roomHash = 0UL;
                objectIndex = 0;
                return false;
            }

            _pending = false;
            roomHash = _roomHash;
            objectIndex = _objectIndex;
            return true;
        }

        /// <summary>Drop any pending edge. Test hook and the session-teardown case.</summary>
        public static void Reset()
        {
            _pending = false;
            _roomHash = 0UL;
            _objectIndex = 0;
            _revivePending = false;
            _grenadePending = false;
            _unitPending = false;
            _unitHash = 0UL;
        }

        private static bool _revivePending;

        /// <summary>
        /// Record a press aimed at a <b>downed teammate</b>.
        ///
        /// <para><b>Why it is separate from <see cref="Raise"/>.</b> A revive has no room hash and no
        /// spawn index — the target is a player body, and the interact uplink is keyed on room objects.
        /// Squeezing it into the object pair would mean inventing a sentinel index, and
        /// <c>SimInteractRules.TryRead</c> refuses negative indices precisely so that a bare edge cannot
        /// be read as "object 0 of room 0". A second latch carries the one thing that is true instead:
        /// a press happened, aimed at a person.</para>
        /// </summary>
        public static void RaiseRevive() => _revivePending = true;

        /// <summary>Take the pending revive edge, if any. Exactly one consumer gets it.</summary>
        public static bool TryConsumeRevive()
        {
            if (!_revivePending) return false;
            _revivePending = false;
            return true;
        }

        private static bool _grenadePending;

        /// <summary>Record the quick-grenade/mine key press (G). Consumed by the next command build.</summary>
        public static void RaiseGrenade() => _grenadePending = true;

        /// <summary>Take the pending grenade edge, if any. Exactly one consumer gets it.</summary>
        public static bool TryConsumeGrenade()
        {
            if (!_grenadePending) return false;
            _grenadePending = false;
            return true;
        }

        private static bool _unitPending;
        private static ulong _unitHash;

        /// <summary>
        /// Record an interact press aimed at a <b>world unit</b> (trader/npc). Carries the unit's
        /// entity hash, because a unit is not addressable by a room-object spawn index.
        /// </summary>
        public static void RaiseUnitInteract(ulong entityHash)
        {
            _unitPending = true;
            _unitHash = entityHash;
        }

        /// <summary>Take the pending unit-interact edge, if any. Exactly one consumer gets it.</summary>
        public static bool TryConsumeUnitInteract(out ulong entityHash)
        {
            if (!_unitPending)
            {
                entityHash = 0UL;
                return false;
            }

            _unitPending = false;
            entityHash = _unitHash;
            _unitHash = 0UL;
            return true;
        }
    }
}
