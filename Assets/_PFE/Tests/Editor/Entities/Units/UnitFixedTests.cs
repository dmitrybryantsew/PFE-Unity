using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Systems.Map;
using PFE.Systems.Physics;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Entities.Units
{
    /// <summary>
    /// Guards AS3's <c>fixed</c> — the flag that gates the whole position integration
    /// (<c>Unit.as:1809</c>) — in each of the three places it is authored.
    ///
    /// <para><b>Why three files and not one.</b> <c>fixed</c> reaches the game by three independent
    /// routes, and a guard on any one of them is blind to the other two:</para>
    /// <list type="number">
    /// <item><description><b>The definition</b> — <c>fixed='1'</c> on a <c>&lt;move&gt;</c> node
    /// (<c>Unit.as:1114-1116</c>), authored by 16 unit templates. Imported into
    /// <see cref="UnitDefinition.isFixed"/>.</description></item>
    /// <item><description><b>The placement</b> — <c>fix="1"</c> on a room's <c>&lt;obj&gt;</c> row,
    /// read by <c>UnitTrain.as:34-37</c>. This is <i>per placement</i>, so one
    /// <c>&lt;unit id='training'&gt;</c> row produces both pinned and free dummies.</description></item>
    /// <item><description><b>The gate itself</b> — <c>UnitController.Move()</c> must actually consult
    /// the flag. This is the one that rotted: the dummy's <c>ApplyPlacement</c> carried a comment
    /// saying <c>fix</c> was deliberately unconsumed because "the port has neither a motor nor
    /// knockback for a spawned unit yet". Both had long since become false, and nothing went red.</description></item>
    /// </list>
    ///
    /// <para><b>Two attributes, two different tests, and the difference is load-bearing.</b> The base
    /// class compares a <i>value</i> — <c>node.@fixed &gt; 0</c> (<c>Unit.as:1116</c>) — so
    /// <c>fixed='0'</c> is <i>not</i> pinned. The dummy's subclass tests for <i>presence</i> —
    /// <c>if(param3.@fix.length())</c> (<c>UnitTrain.as:34</c>) — so <c>fix="0"</c> <b>is</b> pinned.
    /// An implementation that "simplified" the two into one rule fails one of the tests below
    /// whichever way it collapsed them.</para>
    ///
    /// <para><b>These definition tests were expected to FAIL until the unit importer was re-run</b>
    /// (<c>PFE/Data/Reimport Units (Overwrite Existing)</c>), because the shipped <c>.asset</c> files
    /// read <c>isFixed: 0</c> and a version of this file that passed before the re-import would have
    /// been asserting the bug. The re-import ran on <b>2026-10-01 21:13</b> and the 16 pinned assets
    /// now match the oracle exactly.</para>
    /// </summary>
    [TestFixture]
    public class UnitFixedTests
    {
        /// <summary>
        /// The units whose <c>&lt;move&gt;</c> node authors <c>fixed='1'</c>, derived from
        /// <c>AllData.as</c> — 16 of them, and the count is load-bearing for
        /// <see cref="TheFixedSetIsNotSilentlyEmpty"/>.
        ///
        /// <para><b><c>turret</c> is deliberately absent, and it used to be listed here.</b> It looks
        /// like the obvious member of the turret family, but <c>AllData.as:1758</c> is
        /// <c>&lt;unit id='turret' cat='2'/&gt;</c> — a <b>self-closing</b> base entry with no children
        /// at all. It authors no <c>&lt;move&gt;</c>, so it authors no <c>fixed</c>; the concrete
        /// turrets inherit from it with <c>cont='turret'</c> and each declares
        /// <c>&lt;move fixed='1'/&gt;</c> of its own (<c>:1761</c>, <c>:1781</c>, <c>:1801</c>,
        /// <c>:1871</c>). Listing the base made this test demand a pin the oracle never gives, so it
        /// failed no matter how many times the importer was re-run — and it is why
        /// <see cref="TheFixedSetIsNotSilentlyEmpty"/> read 16 against an expected 17. Derived by
        /// scanning the oracle for units whose <c>&lt;move&gt;</c> carries <c>fixed='1'</c>: 16 found,
        /// and the 17th entry was the only one unmatched.</para>
        /// </summary>
        private static readonly string[] AuthoredFixedUnits =
        {
            "captive", "ponpon", "ebloat", "eant",
            "turret0", "turret2", "turret4", "turret5",
            "trigcans", "trigridge", "trigplate", "triglaser",
            "damshot", "damgren", "damexpl1", "mwall",
        };

        private static UnitDefinition Load(string id) => Resources.Load<UnitDefinition>("Units/" + id);

        // ── 1. the definition-level flag ─────────────────────────────────────────────────────────

        [Test]
        public void TheUnitAssetSetIsNonEmpty()
        {
            // Positive control. Without it, a renamed Resources folder makes every Load below return
            // null and the file passes vacuously on "no data".
            UnitDefinition[] units = Resources.LoadAll<UnitDefinition>("Units");

            Assert.Greater(units.Length, 100,
                "the Units folder should hold the whole roster; if this is 0 the other tests here " +
                "are asserting nothing");
        }

        [Test]
        public void EveryAuthoredFixedUnit_IsPinnedInItsShippedAsset()
        {
            var missing = new List<string>();
            var unpinned = new List<string>();

            foreach (string id in AuthoredFixedUnits)
            {
                UnitDefinition unit = Load(id);
                if (unit == null)
                {
                    missing.Add(id);
                    continue;
                }

                if (!unit.isFixed)
                {
                    unpinned.Add(id);
                }
            }

            Assert.IsEmpty(missing,
                "these authored units have no shipped asset, so the rest of this test cannot see them");
            Assert.IsEmpty(unpinned,
                "AS3 authors fixed='1' on these <move> nodes; a false here means the importer never " +
                "read the attribute (or the asset is stale) — re-run the unit importer");
        }

        [Test]
        public void ThePlayerIsNotPinned()
        {
            // The complement, and the one that matters most in the other direction: <unit id='littlepip'>
            // authors <move speed='7' accel='3.5'/> and no `fixed`, so the gate must leave the player
            // alone. A rule that pinned anything carrying a <move> node would pass the test above and
            // freeze the player.
            UnitDefinition player = Load("littlepip");
            Assert.IsNotNull(player, "littlepip.asset should exist");

            Assert.IsFalse(player.isFixed,
                "the player authors no `fixed` — a true here means the gate would stop the player moving");
        }

        [Test]
        public void TheFixedSetIsNotSilentlyEmpty()
        {
            // Counts the whole roster rather than the list above, so an importer that wrote `false`
            // everywhere is caught even if the list above were edited to match.
            UnitDefinition[] units = Resources.LoadAll<UnitDefinition>("Units");

            int pinned = 0;
            foreach (UnitDefinition unit in units)
            {
                if (unit != null && unit.isFixed) pinned++;
            }

            Assert.GreaterOrEqual(pinned, AuthoredFixedUnits.Length,
                $"the oracle authors `fixed='1'` on {AuthoredFixedUnits.Length} units; finding fewer " +
                "means the importer is not writing the field at all");
        }

        // ── 2. the dummy's placement-level flag ──────────────────────────────────────────────────

        private static UnitInstance Placement(params (string key, string value)[] attributes)
        {
            var placement = new UnitInstance { unitId = "training" };

            foreach ((string key, string value) in attributes)
            {
                placement.attributes.Add(new MapObjectAttributeData { key = key, value = value });
            }

            return placement;
        }

        /// <summary>
        /// A dummy with the <c>training</c> definition (which authors no <c>fixed</c> of its own), so
        /// anything <see cref="UnitController.IsFixed"/> reports came from the placement.
        /// </summary>
        private static TrainingDummyController MakeDummy(UnitDefinition definition)
        {
            var go = new GameObject("TrainingDummyUnderTest");
            var dummy = go.AddComponent<TrainingDummyController>();
            dummy.Initialize(definition, new UnitStats(500f, 100f));
            return dummy;
        }

        private static UnitDefinition MakeTrainingDefinition(bool isFixed = false)
        {
            var definition = ScriptableObject.CreateInstance<UnitDefinition>();
            definition.id = "training";
            definition.health = 500;
            definition.isFixed = isFixed;
            return definition;
        }

        /// <summary>
        /// <c>UnitTrain.as:34</c> is <c>if(param3.@fix.length())</c> — a <b>presence</b> test, so any
        /// non-empty value pins the dummy, including <c>"0"</c>. That is the opposite of the base
        /// class's <c>node.@fixed &gt; 0</c> at <c>Unit.as:1116</c>, and the <c>"0"</c> case below is
        /// what separates the two rules.
        /// </summary>
        [TestCase("1")]
        [TestCase("0")]
        [TestCase("true")]
        public void ADummyOnAPlacementCarryingFix_IsPinned(string value)
        {
            UnitDefinition definition = MakeTrainingDefinition();
            TrainingDummyController dummy = MakeDummy(definition);

            try
            {
                dummy.ApplyPlacement(Placement(("turn", "-1"), ("fix", value)));

                Assert.IsTrue(dummy.IsFixed,
                    $"fix=\"{value}\" is present, and UnitTrain.as:34 tests presence, not value");
            }
            finally
            {
                Object.DestroyImmediate(dummy.gameObject);
                Object.DestroyImmediate(definition);
            }
        }

        [Test]
        public void ADummyOnAPlacementWithoutFix_IsNotPinned()
        {
            // The complement. Without it, a controller that returned `true` unconditionally would pass
            // the test above, and two of the Camp's five dummies would be frozen for no reason.
            UnitDefinition definition = MakeTrainingDefinition();
            TrainingDummyController dummy = MakeDummy(definition);

            try
            {
                dummy.ApplyPlacement(Placement(("turn", "-1"), ("light", "1")));

                Assert.IsFalse(dummy.IsFixed,
                    "this placement carries no `fix` — the dummy must be free to be pushed");
            }
            finally
            {
                Object.DestroyImmediate(dummy.gameObject);
                Object.DestroyImmediate(definition);
            }
        }

        [Test]
        public void AFixedDefinition_PinsADummyWhosePlacementSaysNothing()
        {
            // The base-class route, through the same controller: `Unit.as:1116` sets `fixed` from the
            // <move> node, which is independent of the placement attribute. The dummy is used here only
            // because it is the one concrete controller the port has — the rule belongs to Unit.
            UnitDefinition definition = MakeTrainingDefinition(isFixed: true);
            TrainingDummyController dummy = MakeDummy(definition);

            try
            {
                dummy.ApplyPlacement(Placement(("turn", "-1")));

                Assert.IsTrue(dummy.IsFixed,
                    "the definition's own `fixed` must pin the unit with no help from the placement");
            }
            finally
            {
                Object.DestroyImmediate(dummy.gameObject);
                Object.DestroyImmediate(definition);
            }
        }

        // ── 3. the real camp data, end to end ────────────────────────────────────────────────────

        [Test]
        public void TheCampTestGround_PlacesFiveDummies_AndExactlyThreeArePinned()
        {
            // The shipped room, not a fixture. RoomsCamp.as:413/419/420 author fix="1" on three of the
            // five <obj id="training"> rows, and this asserts the data the game actually loads still
            // says so — the placement half of the chain, which the definition tests cannot see.
            RoomTemplate camp = Resources.Load<RoomTemplate>("Rooms/rooms_rbl/room_1_0");
            Assert.IsNotNull(camp, "the camp room (rooms_rbl/room_1_0) should be in Resources");

            int total = 0;
            int pinned = 0;

            foreach (ObjectSpawnData spawn in camp.objects)
            {
                if (spawn == null || spawn.id != "training") continue;

                total++;
                if (!string.IsNullOrEmpty(MapObjectDataUtility.GetAttribute(spawn.attributes, "fix")))
                {
                    pinned++;
                }
            }

            Assert.AreEqual(5, total, "the camp's test ground places five dummies");
            Assert.AreEqual(3, pinned,
                "RoomsCamp.as pins three of them (fix=\"1\"); the other two carry only turn/light");
        }

        // ── 4. the gate inside the MOTOR (Stage C path 6) ────────────────────────────────────────

        /// <summary>
        /// The second gate site: <see cref="TilePhysicsController"/> must consult <c>fixed</c> too.
        ///
        /// <para><b>Why this section was added on 2026-10-07, and why it is not redundant with the
        /// tests above.</b> The class note lists "the gate itself" as the third place <c>fixed</c> is
        /// consulted, and that gate lives in <c>UnitController.Move()</c> — the <i>motor-less</i> path.
        /// Re-homing spawned units onto the hand-rolled motor (behind <c>PfeDebugSettings.UnitMotor</c>)
        /// created a <b>second</b> gate site, and a unit that is motor-driven never reaches
        /// <c>UnitController.Move()</c> at all: <c>UnitController</c> stands down and the motor owns the
        /// step. So a motor without the gate would move exactly the units the tests above prove are
        /// pinned — 16 authored definitions plus the Camp's three <c>fix="1"</c> dummies — and every
        /// test above would still be green.</para>
        ///
        /// <para>This is the same rot the class note describes: a gate that exists in one path while a
        /// second path is added beside it. It is asserted through <c>SimTick</c> — the real entry point,
        /// not a reflection poke — because the failure only appears once the motor actually steps.</para>
        /// </summary>
        private static (TilePhysicsController motor, GameObject go) MakeMotorDrivenUnit(bool isFixed)
        {
            var go = new GameObject("MotorDrivenUnitUnderTest");

            // Disabled first: TilePhysicsController.Awake asserts on duplicates and UnitController.Awake
            // resolves the motor with GetComponent once, so the components must all exist before any
            // Awake runs — the same reason a prefab is safe and a hand-ordered build is not.
            go.SetActive(false);
            go.AddComponent<Rigidbody2D>();
            go.AddComponent<BoxCollider2D>();
            var motor = go.AddComponent<TilePhysicsController>();
            var controller = go.AddComponent<UnitController>();
            go.SetActive(true);

            controller.Initialize(MakeTrainingDefinition(isFixed), new UnitStats(500f, 100f));

            // An all-air room: nothing to stand on, so an ungated motor integrates gravity and the unit
            // falls. That is what makes this test able to fail.
            var room = new RoomInstance { id = "fixed_gate_room", borderOffset = 0 };
            room.InitializeTiles();
            motor.SetRoom(room);
            motor.SetUnityPosition(new Vector3(1f, 1f, 0f));

            return (motor, go);
        }

        [Test]
        public void AFixedUnitsMotor_DoesNotIntegratePosition()
        {
            (TilePhysicsController motor, GameObject go) = MakeMotorDrivenUnit(isFixed: true);
            UnitDefinition definition = motor.GetComponent<UnitController>().Stats;

            try
            {
                Vector3 before = go.transform.position;
                motor.SimTick(0);

                Assert.AreEqual(before, go.transform.position,
                    "AS3 gates run() on !fixed (Unit.as:1809), and for a motor-driven unit the motor IS " +
                    "run(). Without this gate a pinned turret, trigger or dummy is handed straight to " +
                    "gravity the moment it is re-homed onto the motor.");
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(definition);
            }
        }

        /// <summary>
        /// The fourth route to <c>fixed</c>: a <b>subclass that sets it from behaviour code</b> —
        /// <c>UnitThunderTurret.as:32</c>. It is the one route the definition tests cannot see, because
        /// the row's own <c>&lt;move/&gt;</c> is empty and <c>ttur.asset</c> correctly reads
        /// <c>isFixed: 0</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>Why this is a lint and not a behavioural test.</b> The failure is not "the turret
        /// falls" — it is "the turret is drawn at its spawn point". The motor's
        /// <c>SyncUnityPosition</c> writes the transform from <c>MotorData.Px/Py</c> on every non-fixed
        /// step, and <c>ThunderTurretController.SyncToHead</c> writes it from the head's position. The
        /// two race, and the motor wins, so all 29 turrets pile up where the swarm was built while the
        /// head flies its orbit. Reproducing that needs a head, a room, a spawned swarm and a stepping
        /// motor; the regression itself is one missing line.</para>
        ///
        /// <para><b>The positive control matters here.</b> <c>ReadStripped</c> blanks string literals,
        /// so <c>ControllerId</c>'s value cannot be used to prove the body is the right class — the
        /// method name <c>TickTurret</c> is used instead. Without it, a path typo would make the class
        /// lookup return an empty string and the assertion would fail for the wrong reason.</para>
        /// </remarks>
        [Test]
        public void TheThunderTurret_SetsFixedFromBehaviourCode()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped("Entities/Enemies/Bosses/BossController.cs"),
                "public class ThunderTurretController : EnemyController");

            Assert.That(body, Does.Contain("TickTurret"),
                "positive control: this has to be ThunderTurretController's real body");

            Assert.That(body, Does.Contain("public override bool IsFixed => true;"),
                "UnitThunderTurret.as:32 sets fixed = true in the constructor, and the turret's " +
                "position is owned by SyncToHead — without this override the motor's " +
                "SyncUnityPosition overwrites it every step and the whole swarm sits at the spawn " +
                "point. The authored row is a bare <move/>, so the asset cannot carry it either.");
        }

        /// <summary>
        /// The Thunder Head's body is <b>assigned</b> by its track, and the assignment has to reach the
        /// motor — pinning the controller alone is not enough.
        /// </summary>
        /// <remarks>
        /// <para><b>The reported defect.</b> The 29 bound weapon mounts orbited the arena while the
        /// Thunder Head itself never left its spawn tile. <c>ThunderHeadBrain.ApplyTrack</c> — the port
        /// of <c>UnitThunderHead.setUgolPos()</c> (<c>UnitThunderHead.as:241-255</c>) — wrote
        /// <c>_controller.transform.position</c> and nothing else. A spawned unit's motor
        /// (<c>TilePhysicsController.StepMotor</c>) rebuilds the transform from <c>MotorData.Px/Py</c>
        /// every non-fixed step and runs one tick <i>after</i> the brain
        /// (<c>EnemyBrain.TickOrder = UnitMotor - 1</c>), so the transform was overwritten with the
        /// stale spawn record before it was ever drawn. The turrets moved because
        /// <c>SyncTurrets</c> places them from the computed orbit point and
        /// <c>ThunderTurretController.IsFixed</c> keeps their own motors off them.</para>
        ///
        /// <para><b>Two things must hold, hence two assertions.</b> The controller must pin its motor
        /// (<c>IsFixed</c>) — AS3 gets the same effect by overriding <c>run()</c> to only rewrite the
        /// collision box, never applying <c>dx</c>/<c>dy</c> — or <c>StepMotor</c> walks the huge
        /// collider through tile collision and clamps the track to the room rectangle. And
        /// <c>ApplyTrack</c> must push the position into the motor with <c>TeleportTo</c>, the same
        /// seam <c>BossAlicornBrain.TeleportToMovePoint</c> uses, so <c>MotorData</c> stays truthful
        /// for snapshots and readbacks. The direct transform write may survive only as the
        /// <c>_motor == null</c> fallback, which is why the order is pinned.</para>
        ///
        /// <para><b>Why a lint.</b> Reproducing this needs a spawned head, a 29-turret swarm, a room and
        /// a stepping motor; outside the editor the first <c>new GameObject()</c> throws
        /// <c>SecurityException: ECall methods must be packaged into a system module</c> before any
        /// assertion runs. The arithmetic of the track is already pinned behaviourally in
        /// <c>ThunderHeadRulesTests</c>.</para>
        /// </remarks>
        [Test]
        public void TheThunderHead_PinsItsMotorAndWritesTheTrackThroughIt()
        {
            string controllerBody = SourceLint.MethodBody(
                SourceLint.ReadStripped("Entities/Enemies/Bosses/BossController.cs"),
                "public class ThunderHeadController : BossController");

            Assert.That(controllerBody, Does.Contain("BuildTurretSwarm"),
                "positive control: this has to be ThunderHeadController's real body");

            Assert.That(controllerBody, Does.Contain("public override bool IsFixed => true;"),
                "UnitThunderHead.run() (UnitThunderHead.as:233-239) only rewrites the collision box " +
                "and setUgolPos() (:241-255) assigns X/Y outright — the motor must not integrate, " +
                "collide or room-clamp the colossus on top of the brain's track position.");

            string trackBody = SourceLint.MethodBody(
                SourceLint.ReadStripped("Entities/Enemies/Bosses/ThunderHeadBrain.cs"),
                "void ApplyTrack()");

            Assert.That(trackBody, Does.Contain("OrbitPosition"),
                "positive control: this has to be ApplyTrack's real body");

            Assert.That(trackBody, Does.Contain("_motor.TeleportTo("),
                "the track position must go into MotorData via IMovementMotor.TeleportTo — writing " +
                "transform.position alone is overwritten by StepMotor's SyncUnityPosition one tick " +
                "later, leaving the head at spawn while the turrets orbit around it.");

            int teleport = trackBody.IndexOf("_motor.TeleportTo(", System.StringComparison.Ordinal);
            int transformWrite = trackBody.IndexOf("transform.position =", System.StringComparison.Ordinal);

            Assert.That(transformWrite, Is.GreaterThan(teleport),
                "the direct transform write is only the _motor == null fallback — if it appears " +
                "before TeleportTo (or replaces it) the motor record goes stale again.");
        }

        /// <summary>
        /// The complement, and it is what makes the test above mean anything: an <i>unpinned</i> unit
        /// driven by the same motor <b>must</b> move. Without it, "the position did not change" would
        /// also pass if the motor never stepped at all — a room-less motor, a null unit, or a step that
        /// returned early would all look identical to a working gate.
        /// </summary>
        [Test]
        public void AnUnpinnedUnitsMotor_IntegratesPosition()
        {
            (TilePhysicsController motor, GameObject go) = MakeMotorDrivenUnit(isFixed: false);
            UnitDefinition definition = motor.GetComponent<UnitController>().Stats;

            try
            {
                Vector3 before = go.transform.position;
                motor.SimTick(0);

                Assert.Less(go.transform.position.y, before.y,
                    "An unpinned unit over an all-air room must fall. If this fails the gate is not the " +
                    "reason the test above passes, and that test is asserting nothing.");
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(definition);
            }
        }
    }
}
