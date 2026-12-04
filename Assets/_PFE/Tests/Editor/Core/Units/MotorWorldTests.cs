using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PFE.Core;
using PFE.Sim.State;
using PFE.Sim.Units;
using PFE.Systems.Physics;
using PFE.Tests.Editor.Common;
using UnityEngine;

namespace PFE.Tests.Editor.Core.Units
{
    /// <summary>
    /// Thread J, Phase 2 — the movement motor record (<see cref="SimMotorState"/>): the store half
    /// first and then the forwarding facade <see cref="TilePhysicsController"/> became when its
    /// <c>_motor</c> field moved into a slot.
    ///
    /// <para><b>Why the record has its own store.</b> The motor's tenants are a different population
    /// from <see cref="UnitWorld"/>'s: a <c>UnitController</c> acquires one slot and a
    /// <c>TilePhysicsController</c> another, because they are separate components with separate drive
    /// lifecycles. Held in one world, that made every motored unit occupy two slots — half of every
    /// array empty, and the snapshot projector walking the live list skipping motor-only entries.
    /// <see cref="MotorWorld"/> makes each store's slots 1:1 with the components that own them, and
    /// the fixture asserts exactly that: attaching a motor leaves <c>UnitWorld.LiveCount</c> at zero,
    /// and the two stores' handles are unrelated types so a mix-up is a compile error.</para>
    ///
    /// <para><b>The facade contract.</b> Through the public surface the store slot and the local
    /// fallback are indistinguishable — same calls, same numbers, only where the bytes sit differs.
    /// The seam the facade reads is its own <c>_motorHandle</c>: unlike stealth/corpse, whose handle
    /// the unit controller owns, the motor registers at <c>SimTickOrder.PlayerMotor</c> or
    /// <c>UnitMotor</c>, never at the unit's <c>UnitsAndAi</c>, so it acquires and releases its own
    /// slot.</para>
    ///
    /// <para><b>Why the writes go through the public motor API.</b> The only entries into the record
    /// that never touch room geometry are <c>VelocityPixelsPerFrame</c>, <c>SetGravityScale</c> and
    /// the <c>ApplyMotorState</c> restore seam — they exercise every forwarder the way a tick and a
    /// host correction actually reach them, without needing a room's tile grid the way
    /// <c>StepMotor</c> would.</para>
    /// </summary>
    [TestFixture]
    public sealed class MotorWorldTests
    {
        private readonly List<GameObject> _spawned = new List<GameObject>();

        [TearDown]
        public void TearDown()
        {
            foreach (GameObject go in _spawned)
            {
                if (go != null)
                {
                    UnityEngine.Object.DestroyImmediate(go);
                }
            }

            _spawned.Clear();
        }

        // ── The store ────────────────────────────────────────────────────────────

        [Test]
        public void Acquire_StartsTheMotorRecordAtDefault()
        {
            var store = new MotorWorld();
            MotorHandle handle = store.Acquire();

            ref SimMotorState data = ref store.Access(handle);
            Assert.That(data.FacingDirection, Is.EqualTo(1), "the old facingDirection = 1 initializer");
            Assert.That(data.GravityScale, Is.EqualTo(1f), "the old gravityScale = 1f initializer");
            Assert.That(data.Vx, Is.EqualTo(0f));
            Assert.That(data.Vy, Is.EqualTo(0f));
            Assert.That(data.IsGrounded, Is.False);
            Assert.That(data.Px, Is.EqualTo(0f));
        }

        [Test]
        public void Access_ThrowsOnAReleasedHandle()
        {
            var store = new MotorWorld();
            MotorHandle handle = store.Acquire();
            store.Release(ref handle);

            Assert.Throws<InvalidOperationException>(() => ReadVelocityX(store, handle));
        }

        [Test]
        public void TryGet_FalseOnAReleasedHandle()
        {
            var store = new MotorWorld();
            MotorHandle handle = store.Acquire();
            store.Release(ref handle);

            Assert.IsFalse(store.TryGet(handle, out _));
        }

        [Test]
        public void ReleasedSlot_ReacquiresWithADefaultMotorRecord()
        {
            var store = new MotorWorld();
            MotorHandle first = store.Acquire();
            MotorHandle stale = first;
            store.Access(first).Vx = 7f;
            store.Access(first).FacingDirection = -1;
            store.Release(ref first);

            MotorHandle second = store.Acquire();

            Assert.IsFalse(store.TryGet(stale, out _),
                "the reissued slot carries a bumped generation, so the old handle stays stale");
            Assert.That(store.Access(second).Vx, Is.EqualTo(0f));
            Assert.That(store.Access(second).FacingDirection, Is.EqualTo(1),
                "a reissued slot starts clean — the previous tenant's motor record must not leak");
        }

        [Test]
        public void MotorRecords_AreIndependentAcrossSlots()
        {
            var store = new MotorWorld();
            MotorHandle a = store.Acquire();
            MotorHandle b = store.Acquire();

            store.Access(a).DashTimer = 0.5f;

            Assert.That(store.Access(a).DashTimer, Is.EqualTo(0.5f));
            Assert.That(store.Access(b).DashTimer, Is.EqualTo(0f),
                "each slot owns its record; the two tenants cannot see each other's motor state");
        }

        /// <summary>
        /// The invariant the split exists for: a motor's slot is a motor's slot, and it is not a slot
        /// in <see cref="UnitWorld"/> at all. Before the split both lived in one store, so the same
        /// integers named two different things depending on which array you read.
        /// </summary>
        [Test]
        public void MotorSlots_AndUnitSlots_AreSeparateStores()
        {
            var units = new UnitWorld();
            var store = new MotorWorld();

            UnitHandle unitSlot = units.Acquire();
            MotorHandle motorSlot = store.Acquire();

            store.Access(motorSlot).Vy = -4f;

            Assert.That(store.Access(motorSlot).Vy, Is.EqualTo(-4f));
            Assert.That(units.LiveCount, Is.EqualTo(1), "the unit store knows nothing about the motor");
            Assert.That(store.LiveCount, Is.EqualTo(1));
            Assert.That(units.Access(unitSlot).Noise, Is.EqualTo(0),
                "the unit's own record is untouched by the motor's writes");
        }

        [Test]
        public void Clear_InvalidatesEveryMotorRecord()
        {
            var store = new MotorWorld();
            MotorHandle handle = store.Acquire();
            store.Access(handle).Vx = 3f;

            store.Clear();

            Assert.IsFalse(store.TryGet(handle, out _));
            Assert.That(store.LiveCount, Is.EqualTo(0));
        }

        private static float ReadVelocityX(MotorWorld store, in MotorHandle handle) =>
            store.Access(handle).Vx;

        /// <summary>
        /// The structural half of the split — and the only half of it that can run offline.
        ///
        /// <para><b>Why a source read rather than the behavioural twin above.</b> Every test that
        /// touches a <see cref="TilePhysicsController"/> needs a <see cref="GameObject"/>, so it dies
        /// on <c>SecurityException: ECall methods must be packaged into a system module</c> outside the
        /// editor — including the assertion that a motor no longer occupies a slot in
        /// <see cref="UnitWorld"/>, which is the whole point of the split. A file read has no such
        /// problem, and "the motor names the motor store" is a fact about the wiring, which is what
        /// can silently regress: a re-added <c>loop.UnitWorld</c> lookup would compile (the property
        /// still exists for the unit side) and put every motored unit back on two slots.</para>
        /// </summary>
        [Test]
        public void TheMotorNamesTheMotorStore_AndTheUnitStoreHasNoMotorSurface()
        {
            string motor = SourceLint.ReadStripped("Systems/Physics/TilePhysicsController.cs");

            // Positive control: the seam must exist under the name the assertions below read.
            Assert.That(motor, Does.Contain("private MotorWorld MotorStore =>"),
                "TilePhysicsController no longer defines the MotorStore seam. If it was renamed, move " +
                "this guard with it — otherwise the assertions below check a name that exists nowhere.");
            Assert.That(motor, Does.Contain("simLoop.MotorWorld"),
                "the seam must resolve the MOTOR store from the loop; the motor store is the one the " +
                "TilePhysicsController's slots live in.");
            Assert.That(motor, Does.Not.Contain("simLoop.UnitWorld"),
                "the motor reads the unit store again. That is the half-empty double slot the split " +
                "removed: every motored unit would occupy one slot for its controller and another " +
                "here, and the snapshot projector would have to skip the motor-only entries.");
            Assert.That(motor, Does.Not.Contain("AccessMotor"),
                "AccessMotor is gone from UnitWorld; a leftover call names a method that no longer " +
                "exists in the store the motor should be reading.");

            string world = SourceLint.ReadStripped("Sim/Units/UnitWorld.cs");
            Assert.That(world, Does.Not.Contain("AccessMotor"),
                "the motor accessor came back to UnitWorld — the split has been undone.");
            Assert.That(world, Does.Not.Contain("TryGetMotor"),
                "the motor reader came back to UnitWorld — the split has been undone.");
            Assert.That(world, Does.Not.Contain("SimMotorState"),
                "UnitWorld must not name the motor record at all; its tenants are the controllers, " +
                "and a motor array here is what made a motored unit take two slots.");
        }

        // ── The facade: TilePhysicsController forwards ───────────────────────────

        private static SimClock MakeClock(out SimLoop loop, MotorWorld store = null)
        {
            var clock = new SimClock(30);
            loop = new SimLoop(clock, null, null, null, null, null, store);
            return clock;
        }

        private TilePhysicsController MakeMotor(SimClock clock, SimLoop loop)
        {
            var go = new GameObject("Motor");
            _spawned.Add(go);
            TilePhysicsController motor = go.AddComponent<TilePhysicsController>();
            motor.AttachSimulation(clock, loop);
            return motor;
        }

        private static MotorHandle MotorHandleOf(TilePhysicsController motor)
        {
            FieldInfo field = typeof(TilePhysicsController).GetField(
                "_motorHandle", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(field, "the facade's handle field is the seam this test reads");
            return (MotorHandle)field.GetValue(motor);
        }

        private static SimMotorState LocalMotorOf(TilePhysicsController motor)
        {
            FieldInfo field = typeof(TilePhysicsController).GetField(
                "_localMotor", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.IsNotNull(field, "the local fallback copy is the seam the no-store path is read through");
            return (SimMotorState)field.GetValue(motor);
        }

        [Test]
        public void WorldPath_RegisterAcquiresASlot_AndVelocityLandsInIt()
        {
            var store = new MotorWorld();
            MakeClock(out SimLoop loop, store);
            TilePhysicsController motor = MakeMotor(loop.Clock, loop);

            MotorHandle handle = MotorHandleOf(motor);
            Assert.IsTrue(handle.IsValid, "registration acquired the slot before the first tick");

            motor.VelocityPixelsPerFrame = new Vector2(3f, -2f);

            Assert.IsTrue(store.TryGet(handle, out SimMotorState data));
            Assert.That(data.Vx, Is.EqualTo(3f));
            Assert.That(data.Vy, Is.EqualTo(-2f));
        }

        /// <summary>
        /// The split's payoff, asserted through the real component: a motored unit used to hold a
        /// motor slot in <see cref="UnitWorld"/> as well as its controller's slot, so half of every
        /// array was empty and the projector had to skip motor-only entries. A motor that registers
        /// now touches its own store and nothing else.
        /// </summary>
        [Test]
        public void WorldPath_RegisterLeavesTheUnitStoreUntouched()
        {
            var units = new UnitWorld();
            var store = new MotorWorld();
            var clock = new SimClock(30);
            var loop = new SimLoop(clock, null, null, null, null, units, store);

            TilePhysicsController motor = MakeMotor(clock, loop);

            Assert.That(store.LiveCount, Is.EqualTo(1), "the motor acquired from its own store");
            Assert.That(units.LiveCount, Is.EqualTo(0),
                "and no longer occupies a slot in the unit store, which is the half-empty double " +
                "slot the split removes");
        }

        [Test]
        public void WorldPath_SetGravityScale_LandsInTheSlot()
        {
            var store = new MotorWorld();
            MakeClock(out SimLoop loop, store);
            TilePhysicsController motor = MakeMotor(loop.Clock, loop);

            motor.SetGravityScale(2.5f);

            MotorHandle handle = MotorHandleOf(motor);
            Assert.IsTrue(store.TryGet(handle, out SimMotorState data));
            Assert.That(data.GravityScale, Is.EqualTo(2.5f));
            Assert.That(data.FacingDirection, Is.EqualTo(1), "the untouched default survives");
        }

        [Test]
        public void WorldPath_ApplyMotorState_ReplacesTheWholeRecord()
        {
            var store = new MotorWorld();
            MakeClock(out SimLoop loop, store);
            TilePhysicsController motor = MakeMotor(loop.Clock, loop);

            var state = new SimMotorState
            {
                Vx = 9f,
                Vy = -1f,
                Px = 100f,
                Py = 50f,
                FacingDirection = -1,
                IsGrounded = true,
                DashTimer = 0.25f,
            };
            motor.ApplyMotorState(in state);

            Assert.That(motor.MotorState, Is.EqualTo(state),
                "the restore seam replaces the live record, not just the fields it knows about");
            MotorHandle handle = MotorHandleOf(motor);
            Assert.IsTrue(store.TryGet(handle, out SimMotorState data));
            Assert.That(data, Is.EqualTo(state), "the slot mirrors the restored record");
        }

        /// <summary>
        /// The release is driven through reflection for the same reason the corpse fixtures drive
        /// <c>BeginDissolve</c>: the real entry (play-mode <c>OnDestroy</c>) is unreachable in
        /// EditMode, which never fires destroy messages for a non-ExecuteAlways script — see
        /// <c>UnitDriveSystemsTests.DestroyedUnit_LaneSkipsTheDeadEntry</c>'s remarks.
        /// </summary>
        private static readonly MethodInfo UnregisterSimDriveMethod =
            typeof(TilePhysicsController).GetMethod(
                "UnregisterSimDrive", BindingFlags.NonPublic | BindingFlags.Instance);

        private static void UnregisterSimDrive(TilePhysicsController motor)
        {
            Assert.IsNotNull(UnregisterSimDriveMethod,
                "the private unregister entry point is the seam play-mode OnDestroy reaches");
            UnregisterSimDriveMethod.Invoke(motor, null);
        }

        [Test]
        public void WorldPath_DriveUnregister_ReleasesTheSlot()
        {
            var store = new MotorWorld();
            MakeClock(out SimLoop loop, store);
            TilePhysicsController motor = MakeMotor(loop.Clock, loop);
            MotorHandle handle = MotorHandleOf(motor);
            Assert.That(store.LiveCount, Is.EqualTo(1));
            Assert.That(loop.TickableCount, Is.EqualTo(1), "precondition: the motor sits on the loop");

            UnregisterSimDrive(motor);

            Assert.IsFalse(MotorHandleOf(motor).IsValid,
                "the release clears the handle, so a second unregister is a documented no-op");
            Assert.IsFalse(store.TryGet(handle, out _),
                "drive unregistration releases the motor record's slot, exactly as the unit " +
                "controller's unregistration releases the stealth/corpse slot");
            Assert.That(store.LiveCount, Is.EqualTo(0));
            Assert.That(loop.TickableCount, Is.EqualTo(0));
        }

        [Test]
        public void LocalPath_LoopWithoutAStore_KeepsTheRecordInTheFallback()
        {
            MakeClock(out SimLoop loop);
            TilePhysicsController motor = MakeMotor(loop.Clock, loop);

            motor.VelocityPixelsPerFrame = new Vector2(3f, -2f);
            motor.SetGravityScale(0.5f);

            Assert.IsFalse(MotorHandleOf(motor).IsValid,
                "no store injected — the fallback copy is in use and no slot must exist");

            SimMotorState local = LocalMotorOf(motor);
            Assert.That(local.Vx, Is.EqualTo(3f));
            Assert.That(local.Vy, Is.EqualTo(-2f));
            Assert.That(local.GravityScale, Is.EqualTo(0.5f));
            Assert.That(motor.MotorState, Is.EqualTo(local));
        }

        [Test]
        public void BothPaths_AreNumericallyIdentical_ForTheSameWrites()
        {
            MakeClock(out SimLoop worldLoop, new MotorWorld());
            TilePhysicsController inWorld = MakeMotor(worldLoop.Clock, worldLoop);

            MakeClock(out SimLoop localLoop);
            TilePhysicsController local = MakeMotor(localLoop.Clock, localLoop);

            inWorld.VelocityPixelsPerFrame = new Vector2(4f, -7f);
            local.VelocityPixelsPerFrame = new Vector2(4f, -7f);
            inWorld.SetGravityScale(1.75f);
            local.SetGravityScale(1.75f);

            Assert.That(inWorld.MotorState, Is.EqualTo(local.MotorState),
                "the public surface returns the same record through both storages");

            Assert.IsTrue(
                worldLoop.MotorWorld.TryGet(MotorHandleOf(inWorld), out SimMotorState slot));
            SimMotorState fallback = LocalMotorOf(local);
            Assert.That(slot, Is.EqualTo(fallback),
                "the record is byte-identical between the store slot and the fallback copy");
        }
    }
}
