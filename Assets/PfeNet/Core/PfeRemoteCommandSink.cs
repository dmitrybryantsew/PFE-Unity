using System.Collections.Generic;
using PFE.Core.Input;
using PFE.Sim.Replication;

namespace PFE.Net
{
    /// <summary>
    /// The host-side consumer of the Phase 5 command uplink.
    ///
    /// <para><b>What this is, and what it is not.</b> It is the endpoint that proves a second player's
    /// intent crossed the socket: every admitted command window lands here with the peer's slot, and
    /// the session overlay reads it back. It is <b>not</b> a remote avatar. Feeding a
    /// <c>PlayerCommand</c> into the local sim requires a second <c>PlayerController</c> with its own
    /// motor/brain/entity id, and the project has no runtime player factory — <c>MapBridge.SpawnPlayer</c>
    /// only finds an already-authored, "Player"-tagged scene object. That is F-12 (remote motion and
    /// reconciliation) and remains owed; cloning a fully DI-wired MonoBehaviour at runtime would look
    /// like a second player while sharing half its state with the first.</para>
    ///
    /// <para><b>Why record rather than discard.</b> A sink that throws commands away leaves the
    /// ingress untestable from a running build: accepted batches would be indistinguishable from
    /// dropped ones. Keeping the newest command per slot gives the owner's play-test a visible
    /// end-to-end signal and gives F-12 a concrete place to bind an avatar later.</para>
    /// </summary>
    public sealed class PfeRemoteCommandSink : ISimCommandSink
    {
        /// <summary>Maximum queued commands per slot (~0.5s at 30 Hz). Prevents unbounded growth if a
        /// peer bursts packets while preserving one-shot edges via coalescing on overflow.</summary>
        public const int MaxQueuedCommandsPerSlot = 16;

        /// <summary>
        /// How much backlog one host tick may leave behind, in commands (~2 ticks ≈ 67 ms at 30 Hz).
        ///
        /// <para><b>Why a bound at all.</b> The host drains ONE command per tick — the body's motor
        /// steps on Unity's fixed clock, so two commands driven back-to-back inside one tick would
        /// apply the first one's levels for zero steps and then overwrite them: the first command's
        /// movement, aim and held trigger would be silently discarded while its tick index was still
        /// acked to the peer. The old code drained two on a backlog and did exactly that. Draining one
        /// keeps every admitted tick honest; this bound is what stops jitter from turning one lost
        /// datagram into a permanent latency offset.</para>
        /// </summary>
        public const int MaxDrainBacklog = 2;

        private readonly Dictionary<byte, PlayerCommand> _latestBySlot =
            new Dictionary<byte, PlayerCommand>();
        private readonly Dictionary<byte, Queue<PlayerCommand>> _queuesBySlot =
            new Dictionary<byte, Queue<PlayerCommand>>();
        private readonly Dictionary<uint, byte> _slotByPeer = new Dictionary<uint, byte>();

        /// <summary>Reused by the coalescing pass so an overflowing drain allocates nothing.</summary>
        private readonly List<PlayerCommand> _coalesceScratch = new List<PlayerCommand>(MaxQueuedCommandsPerSlot);

        public int AppliedBatches { get; private set; }
        public int AppliedCommands { get; private set; }
        public int CoalescedOverflowCommands { get; private set; }
        public int KnownSlotCount => _latestBySlot.Count;

        public void Apply(uint peerId, byte slot, PlayerCommand[] commands, int firstNewIndex)
        {
            if (commands == null || firstNewIndex < 0 || firstNewIndex >= commands.Length) return;

            _slotByPeer[peerId] = slot;

            Queue<PlayerCommand> queue;
            if (!_queuesBySlot.TryGetValue(slot, out queue))
            {
                queue = new Queue<PlayerCommand>(MaxQueuedCommandsPerSlot);
                _queuesBySlot[slot] = queue;
            }

            int fresh = 0;
            for (int i = firstNewIndex; i < commands.Length; i++)
            {
                PlayerCommand command = commands[i];
                // The ingress guarantees a single slot per batch, but re-stamping here keeps the
                // recorded command bound to slot the host actually admitted.
                command.SlotIndex = slot;
                _latestBySlot[slot] = command;

                if (queue.Count >= MaxQueuedCommandsPerSlot)
                {
                    // Drop oldest while carrying its one-shot edges onto the incoming command so
                    // jumps, dashes, crouch toggles, reloads, and interacts are never silently lost.
                    PlayerCommand dropped = queue.Dequeue();
                    MergeOneShotEdges(dropped, ref command);
                    CoalescedOverflowCommands++;
                }

                queue.Enqueue(command);
                fresh++;
            }

            AppliedBatches++;
            AppliedCommands += fresh;
        }

        /// <summary>
        /// Dequeue the oldest pending command for <paramref name="slot"/>, first folding away any
        /// backlog beyond <paramref name="maxBacklog"/> so a jitter burst cannot leave the body
        /// replaying history indefinitely.
        ///
        /// <para><b>Why dropping the oldest is safe.</b> A command carries absolute per-tick levels,
        /// not a delta: the next command restates movement, aim, run and fire. Only the one-shot
        /// edges are irreplaceable, and <see cref="MergeOneShotEdges"/> carries them forward onto the
        /// command that survives. So a coalesced tick costs latency, never an input.</para>
        /// </summary>
        public bool TryDequeueNextBounded(byte slot, int maxBacklog, out PlayerCommand command)
        {
            Queue<PlayerCommand> queue;
            if (!_queuesBySlot.TryGetValue(slot, out queue) || queue.Count == 0)
            {
                command = default;
                return false;
            }

            if (maxBacklog > 0 && queue.Count > maxBacklog)
            {
                int drop = queue.Count - maxBacklog;
                _coalesceScratch.Clear();
                while (queue.Count > 0) _coalesceScratch.Add(queue.Dequeue());

                for (int i = 0; i < drop && i + 1 < _coalesceScratch.Count; i++)
                {
                    PlayerCommand next = _coalesceScratch[i + 1];
                    MergeOneShotEdges(_coalesceScratch[i], ref next);
                    _coalesceScratch[i + 1] = next;
                }

                for (int i = drop; i < _coalesceScratch.Count; i++) queue.Enqueue(_coalesceScratch[i]);
                CoalescedOverflowCommands += drop;
            }

            command = queue.Dequeue();
            return true;
        }

        /// <summary>Dequeue the oldest pending command for <paramref name="slot"/> (FIFO), so every
        /// admitted tick and one-shot edge is executed in order rather than overwritten.</summary>
        public bool TryDequeueNext(byte slot, out PlayerCommand command)
        {
            Queue<PlayerCommand> queue;
            if (_queuesBySlot.TryGetValue(slot, out queue) && queue.Count > 0)
            {
                command = queue.Dequeue();
                return true;
            }
            command = default;
            return false;
        }

        public int PendingCount(byte slot)
        {
            Queue<PlayerCommand> queue;
            return _queuesBySlot.TryGetValue(slot, out queue) ? queue.Count : 0;
        }

        public bool TryGetLatest(byte slot, out PlayerCommand command)
        {
            return _latestBySlot.TryGetValue(slot, out command);
        }

        public bool TryGetSlotForPeer(uint peerId, out byte slot)
        {
            return _slotByPeer.TryGetValue(peerId, out slot);
        }

        /// <summary>Clear queued and cached state for a disconnected slot.</summary>
        public void ClearSlot(byte slot)
        {
            _latestBySlot.Remove(slot);
            _queuesBySlot.Remove(slot);
        }

        private static void MergeOneShotEdges(PlayerCommand dropped, ref PlayerCommand target)
        {
            const PlayerCommand.Button oneShotMask =
                PlayerCommand.Button.JumpPressed
                | PlayerCommand.Button.DashPressed
                | PlayerCommand.Button.DropThroughPressed
                | PlayerCommand.Button.InteractPressed
                | PlayerCommand.Button.InteractUnitPressed
                | PlayerCommand.Button.GrenadePressed
                | PlayerCommand.Button.SpellCastHeld
                | PlayerCommand.Button.SpellHotkeyHeld
                | PlayerCommand.Button.RevivePressed;

            if ((dropped.Buttons & PlayerCommand.Button.InteractPressed) != 0
                && (target.Buttons & PlayerCommand.Button.InteractPressed) == 0)
            {
                target.TargetRoomHash = dropped.TargetRoomHash;
                target.TargetObjectIndex = dropped.TargetObjectIndex;
            }

            if ((dropped.Buttons & PlayerCommand.Button.InteractUnitPressed) != 0
                && (target.Buttons & PlayerCommand.Button.InteractUnitPressed) == 0)
            {
                target.TargetEntityHash = dropped.TargetEntityHash;
            }

            if ((dropped.Buttons & PlayerCommand.Button.GrenadePressed) != 0
                && (target.Buttons & PlayerCommand.Button.GrenadePressed) == 0)
            {
                target.ThrowWeaponKey = dropped.ThrowWeaponKey;
            }

            if ((dropped.Buttons & (PlayerCommand.Button.SpellCastHeld | PlayerCommand.Button.SpellHotkeyHeld)) != 0
                && (target.Buttons & (PlayerCommand.Button.SpellCastHeld | PlayerCommand.Button.SpellHotkeyHeld)) == 0)
            {
                target.SpellIdHash = dropped.SpellIdHash;
                target.SpellTargetWorldX = dropped.SpellTargetWorldX;
                target.SpellTargetWorldY = dropped.SpellTargetWorldY;
            }

            target.Buttons |= dropped.Buttons & oneShotMask;
        }
    }
}
