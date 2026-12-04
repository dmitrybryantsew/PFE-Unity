using System;
using PFE.Sim.State;

namespace PFE.Sim.Units
{
    /// <summary>
    /// The pure C# store for the per-unit <b>movement</b> record (<see cref="SimMotorState"/>) — the
    /// half of the old <c>UnitWorld</c> that a <c>TilePhysicsController</c> owns, split out because
    /// its tenants are a different population from the controller's.
    ///
    /// <para><b>Why this is a separate store and not a fifth array.</b> <c>UnitController</c> acquires
    /// one slot and <c>TilePhysicsController</c> acquires another, because they are separate
    /// components with separate drive lifecycles. Held in one world, that made every unit occupy two
    /// slots — so half of every array was empty, and the snapshot projector had to walk the live list
    /// skipping motor-only slots. Two stores make the populations 1:1 with their owners, and a slot in
    /// either one is always a slot that something actually owns.</para>
    ///
    /// <para><b>Same generational contract as <see cref="UnitWorld"/>.</b> Slot index plus issue
    /// generation, reuse through a free list, fail-loud validation on a stale or foreign handle. What
    /// it does <i>not</i> have is a live-slot index: nothing iterates motor slots today — the snapshot
    /// projector emits an empty motor array — so a dense list here would be an index with no reader.
    /// It comes back with the first batch system that needs it.</para>
    ///
    /// <para><b>A <see cref="MotorHandle"/> is not a <see cref="UnitHandle"/>.</b> They are distinct
    /// types on purpose: the two stores have independent generation counters, so the same pair of
    /// integers names unrelated slots in each, and a compile error is a better teacher than a runtime
    /// generation mismatch.</para>
    ///
    /// <para><b>Threading: none.</b> Touched from the <c>SimLoop</c> thread only, like every other sim
    /// store here. A handle obtained on one loop is not valid input to another store.</para>
    /// </summary>
    public sealed class MotorWorld
    {
        /// <summary>The slot count a fresh store starts with; doubles on demand.</summary>
        private const int InitialCapacity = 64;

        private SimMotorState[] _motors;

        private int[] _generations;

        // Reused-slot free list, used as a stack: Release pushes, Acquire pops. A plain array rather
        // than Stack<int> so the hot path never allocates — the same reason UnitWorld keeps one.
        private int[] _freeList;
        private int _freeCount;

        private int _nextSlot;
        private int _liveCount;

        public MotorWorld() : this(InitialCapacity)
        {
        }

        public MotorWorld(int capacity)
        {
            if (capacity <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(capacity), capacity,
                    "A MotorWorld needs at least one slot.");
            }

            _motors = new SimMotorState[capacity];
            _generations = new int[capacity];
            _freeList = new int[capacity];
        }

        /// <summary>Slots currently held by a live handle.</summary>
        public int LiveCount => _liveCount;

        /// <summary>Slot-array length; grows geometrically, never shrinks. Exposed for tests and
        /// diagnostics, not a gameplay input.</summary>
        public int Capacity => _motors.Length;

        /// <summary>
        /// Takes a slot, initialised to <see cref="SimMotorState.Default"/>, and returns the handle
        /// that names it. Reuses released slots (with a bumped generation) before touching fresh
        /// capacity.
        /// </summary>
        public MotorHandle Acquire()
        {
            int slot;
            if (_freeCount > 0)
            {
                slot = _freeList[--_freeCount];
            }
            else
            {
                if (_nextSlot == _motors.Length)
                {
                    Grow();
                }

                slot = _nextSlot++;

                // Generation 0 means "never issued" (it is what makes a default handle invalid), so a
                // slot's first issue must hand out generation 1. Release's bump from there is what
                // keeps a reissued slot distinguishable from its previous life.
                if (_generations[slot] == 0)
                {
                    _generations[slot] = 1;
                }
            }

            _motors[slot] = SimMotorState.Default;
            _liveCount++;
            return new MotorHandle(slot, _generations[slot]);
        }

        /// <summary>
        /// Returns the slot a handle names. <paramref name="handle"/> is cleared to
        /// <see cref="MotorHandle.Invalid"/> as part of the release, so a second call with the same
        /// variable is a documented no-op rather than a stale-access throw.
        /// </summary>
        public void Release(ref MotorHandle handle)
        {
            if (!handle.IsValid)
            {
                return;
            }

            Validate(handle, nameof(Release));

            _generations[handle.Slot]++;
            _motors[handle.Slot] = default;
            _freeList[_freeCount++] = handle.Slot;
            _liveCount--;
            handle = MotorHandle.Invalid;
        }

        /// <summary>
        /// The read/write view of the slot a handle names. Throws on stale or foreign handles — a
        /// silently-swallowed access would read another motor's position and velocity, which presents
        /// as "the unit teleports", not an exception. Callers on the hot tick path hold the ref for
        /// one mutation block; nothing stores it past that.
        /// </summary>
        public ref SimMotorState Access(in MotorHandle handle)
        {
            Validate(handle, nameof(Access));
            return ref _motors[handle.Slot];
        }

        /// <summary>The non-throwing read of a slot — a copy, for overlays, tests and diagnostics
        /// that would rather draw "stale" than crash.</summary>
        public bool TryGet(in MotorHandle handle, out SimMotorState data)
        {
            if (handle.IsValid && handle.Slot < _nextSlot && _generations[handle.Slot] == handle.Generation)
            {
                data = _motors[handle.Slot];
                return true;
            }

            data = default;
            return false;
        }

        /// <summary>Drops every slot — the test/teardown reset. Generations are <i>bumped</i>, not
        /// zeroed: zeroing would hand generation 1 out a second time and let a pre-clear handle alias
        /// a reissued slot.</summary>
        public void Clear()
        {
            for (int i = 0; i < _generations.Length; i++)
            {
                _generations[i]++;
            }

            Array.Clear(_motors, 0, _motors.Length);
            _freeCount = 0;
            _nextSlot = 0;
            _liveCount = 0;
        }

        private void Validate(in MotorHandle handle, string operation)
        {
            if (!handle.IsValid)
            {
                throw new InvalidOperationException(
                    $"MotorWorld.{operation}: the handle is Invalid (default) — the motor never " +
                    "acquired a slot, or its caller already cleared it.");
            }

            if (handle.Slot >= _nextSlot)
            {
                throw new InvalidOperationException(
                    $"MotorWorld.{operation}: slot {handle.Slot} was never issued by this store " +
                    $"(high-water mark {_nextSlot}). The handle belongs to a different MotorWorld.");
            }

            if (_generations[handle.Slot] != handle.Generation)
            {
                throw new InvalidOperationException(
                    $"MotorWorld.{operation}: handle (slot {handle.Slot}, generation " +
                    $"{handle.Generation}) is stale — the slot has been released and reissued at " +
                    $"generation {_generations[handle.Slot]}. Holding a handle past its motor's " +
                    "despawn is the bug this generation check exists to catch.");
            }
        }

        private void Grow()
        {
            int newCapacity = _motors.Length * 2;
            Array.Resize(ref _motors, newCapacity);
            Array.Resize(ref _generations, newCapacity);

            // The free list never holds more than _nextSlot entries, and _nextSlot fits in the old
            // capacity — but grow it too so Release never has to check.
            Array.Resize(ref _freeList, newCapacity);
        }
    }

    /// <summary>
    /// The identity one motor's slot has inside a <see cref="MotorWorld"/> — a slot index paired with
    /// the generation the slot was issued at. Deliberately not a <see cref="UnitHandle"/>: the two
    /// stores keep independent generations, so the same integers name unrelated slots in each.
    /// </summary>
    public readonly struct MotorHandle : IEquatable<MotorHandle>
    {
        /// <summary>The slot inside the store's array.</summary>
        public readonly int Slot;

        /// <summary>The generation the slot was issued at. <c>0</c> means "never issued", which is
        /// what a default-constructed handle carries — so <c>default(MotorHandle)</c> is the one
        /// handle that is invalid by construction.</summary>
        public readonly int Generation;

        internal MotorHandle(int slot, int generation)
        {
            Slot = slot;
            Generation = generation;
        }

        /// <summary>Whether this handle can name a live slot. The default handle is invalid; a
        /// released one is made invalid by <see cref="MotorWorld.Release(ref MotorHandle)"/>.</summary>
        public bool IsValid => Generation > 0;

        /// <summary>The value to compare against and to hand back after a release.</summary>
        public static MotorHandle Invalid => default;

        public bool Equals(MotorHandle other) => Slot == other.Slot && Generation == other.Generation;

        public override bool Equals(object obj) => obj is MotorHandle other && Equals(other);

        public override int GetHashCode() => (Slot * 397) ^ Generation;

        public static bool operator ==(MotorHandle left, MotorHandle right) => left.Equals(right);

        public static bool operator !=(MotorHandle left, MotorHandle right) => !left.Equals(right);

        public override string ToString() =>
            IsValid ? $"motor-slot {Slot}g{Generation}" : "motor-slot (invalid)";
    }
}
