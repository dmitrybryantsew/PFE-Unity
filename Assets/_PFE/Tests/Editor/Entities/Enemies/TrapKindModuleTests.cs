using System.Collections.Generic;
using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Units;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Weapons;
using UnityEngine;

namespace PFE.Tests.Editor.Entities.Enemies
{
    /// <summary>
    /// Drives the trap-family modules (thread K's split of the fused <c>TrapBrain</c> switch)
    /// through a fake <see cref="ITrapModuleHost"/> — no GameObject, no sim loop. The point of the
    /// split was that a family is a decision module with a bounded contract; these fixtures hold
    /// that contract: the bear trap springs once, the trigger raises its 1200 alarm once, the
    /// transmitter pulses only on its 30-tick cadence, the damager stays dormant until a script
    /// wakes it, and the wall's fractional decay lands on whole hit points.
    /// </summary>
    [TestFixture]
    public sealed class TrapKindModuleTests
    {
        // Definitions and GameObjects both end here; DestroyImmediate takes any UnityEngine.Object,
        // and a CreateInstance'd ScriptableObject leaks like a GameObject if it is not destroyed.
        private readonly List<Object> _created = new List<Object>();

        [TearDown]
        public void TearDown()
        {
            foreach (Object created in _created)
            {
                if (created != null) Object.DestroyImmediate(created);
            }

            _created.Clear();
        }

        // ── Factory ──────────────────────────────────────────────────────────────

        [Test]
        public void Factory_MapsEveryKind()
        {
            var host = new FakeHost();

            Assert.IsInstanceOf<TurretTrapModule>(TrapKindModules.Create(TrapKind.Turret, host));
            Assert.IsInstanceOf<BearTrapModule>(TrapKindModules.Create(TrapKind.BearTrap, host));
            Assert.IsInstanceOf<TriggerTrapModule>(TrapKindModules.Create(TrapKind.Trigger, host));
            Assert.IsInstanceOf<DamagerTrapModule>(TrapKindModules.Create(TrapKind.Damager, host));
            Assert.IsInstanceOf<MagicWallModule>(TrapKindModules.Create(TrapKind.MagicWall, host));
            Assert.IsInstanceOf<TransmitterTrapModule>(TrapKindModules.Create(TrapKind.Transmitter, host));
            Assert.IsInstanceOf<DestructibleTrapModule>(TrapKindModules.Create(TrapKind.Destructible, host));
        }

        [Test]
        public void Factory_UnknownKind_FallsBackToInertDestructible()
        {
            // The fused switch's empty default arm: a bad kind string is a content bug that reads
            // as "inert prop", which is a safe failure — not an exception out of the tick.
            Assert.IsInstanceOf<DestructibleTrapModule>(
                TrapKindModules.Create((TrapKind)99, new FakeHost()));
        }

        [Test]
        public void Modules_ExposeTheirKind()
        {
            var host = new FakeHost();
            Assert.AreEqual(TrapKind.BearTrap, new BearTrapModule(host).Kind);
            Assert.AreEqual(TrapKind.Trigger, new TriggerTrapModule(host).Kind);
            Assert.AreEqual(TrapKind.Transmitter, new TransmitterTrapModule(host).Kind);
            Assert.AreEqual(TrapKind.MagicWall, new MagicWallModule(host).Kind);
            Assert.AreEqual(TrapKind.Damager, new DamagerTrapModule(host).Kind);
            Assert.AreEqual(TrapKind.Turret, new TurretTrapModule(host).Kind);
        }

        // ── Bear trap ────────────────────────────────────────────────────────────

        [Test]
        public void BearTrap_SpringsOnce_AndReportsOneHit()
        {
            var registry = new UnitViewRegistry();
            UnitController trapSelf = BareTarget();
            trapSelf.transform.position = Vector3.zero;
            trapSelf.SetRuntimeFaction(FactionType.Neutral);
            trapSelf.AttachViewRegistries(registry, null);

            UnitController victim = BareTarget();
            victim.transform.position = Vector3.zero;
            victim.SetRuntimeFaction(FactionType.Player);
            victim.AttachViewRegistries(registry, null);

            var host = new FakeHost { Controller = trapSelf };
            var module = new BearTrapModule(host);

            // BearTrapModule scans on every 5th tick (`aiN % 5 == 0`).
            for (int t = 1; t <= BearTrapModule.ScanIntervalTicks; t++)
            {
                module.Tick(t);
            }

            Assert.IsFalse(host.Armed, "the latch must drop when the trap springs");
            Assert.AreEqual(1, host.ContactAttacks);
            Assert.AreEqual(1, host.Reported.Count, "springing deals 35 Internal self-damage to the trap");

            for (int t = 1; t <= BearTrapModule.ScanIntervalTicks; t++)
            {
                module.Tick(t + 10);
            }
            Assert.AreEqual(1, host.Reported.Count, "a sprung trap does not hit twice");
        }

        [Test]
        public void BearTrap_OutOfRange_StaysArmed()
        {
            var registry = new UnitViewRegistry();
            UnitController trapSelf = BareTarget();
            trapSelf.transform.position = Vector3.zero;
            trapSelf.SetRuntimeFaction(FactionType.Neutral);
            trapSelf.AttachViewRegistries(registry, null);

            UnitController victim = BareTarget();
            victim.transform.position = new Vector3(5f, 0f, 0f);
            victim.SetRuntimeFaction(FactionType.Player);
            victim.AttachViewRegistries(registry, null);

            var host = new FakeHost { Controller = trapSelf };
            var module = new BearTrapModule(host);

            for (int t = 1; t <= BearTrapModule.ScanIntervalTicks; t++)
            {
                module.Tick(t);
            }

            Assert.IsTrue(host.Armed);
            Assert.AreEqual(0, host.ContactAttacks);
            Assert.AreEqual(0, host.Reported.Count);
        }

        [Test]
        public void BearTrap_WhenContactAttackRefused_StaysArmed()
        {
            var registry = new UnitViewRegistry();
            UnitController trapSelf = BareTarget();
            trapSelf.transform.position = Vector3.zero;
            trapSelf.SetRuntimeFaction(FactionType.Neutral);
            trapSelf.AttachViewRegistries(registry, null);

            UnitController victim = BareTarget();
            victim.transform.position = Vector3.zero;
            victim.SetRuntimeFaction(FactionType.Player);
            victim.AttachViewRegistries(registry, null);

            var host = new FakeHost { Controller = trapSelf, ContactAttackLands = false };
            var module = new BearTrapModule(host);

            for (int t = 1; t <= BearTrapModule.ScanIntervalTicks; t++)
            {
                module.Tick(t);
            }

            Assert.IsTrue(host.Armed, "a refused contact attack must leave the bear trap armed");
            Assert.AreEqual(1, host.ContactAttacks);
            Assert.AreEqual(0, host.Reported.Count);
        }

        // ── Bear trap vismtrap timeline (UnitTrap.as:23, :71, :100 + vismtrap.as) ─

        [Test]
        public void BearTrapVisualTimeline_MatchesVismtrapFrameScripts()
        {
            // vismtrap.as: addFrameScript(0, frame1, 3, frame4) — 0-based indices 0 and 3, so the
            // 1-based Flash frames are 1 and 4, and both scripts call stop(). The 20 exported
            // frames f001..f020 sit at sprite-sheet indices 0..19.
            Assert.AreEqual(20, BearTrapVisualTimeline.FrameCount);
            Assert.AreEqual(0, BearTrapVisualTimeline.ArmedFrameIndex);
            Assert.AreEqual(3, BearTrapVisualTimeline.ClosedFrameIndex);
            Assert.AreEqual(4, BearTrapVisualTimeline.OpeningStartFrameIndex);

            BearTrapVisualState initial = BearTrapVisualTimeline.Initial;
            Assert.AreEqual(BearTrapVisualPhase.Armed, initial.Phase);
            Assert.AreEqual(0, initial.FrameIndex);
            Assert.IsFalse(BearTrapVisualTimeline.IsPlaying(initial));

            // klac() -> gotoAndPlay(1): frame 1 is already up, the playhead runs 2, 3, 4 and
            // frame4() stops it there.
            BearTrapVisualState closing = BearTrapVisualTimeline.PlayClosing(initial);
            Assert.AreEqual(BearTrapVisualPhase.Closing, closing.Phase);
            Assert.AreEqual(0, closing.FrameIndex);

            var closingFrames = new List<int> { closing.FrameIndex };
            for (int tick = 0; tick < 5; tick++)
            {
                closing = BearTrapVisualTimeline.Advance(closing);
                closingFrames.Add(closing.FrameIndex);
            }

            CollectionAssert.AreEqual(new[] { 0, 1, 2, 3, 3, 3 }, closingFrames,
                "closing plays Flash frames 1..4 (indices 0..3) and holds on frame 4");
            Assert.AreEqual(BearTrapVisualPhase.Closed, closing.Phase);

            // disarm() rearm -> gotoAndPlay(5): frames 5..20 (indices 4..19), then the clip loops
            // to frame 1 where frame1() stop() halts it.
            BearTrapVisualState opening = BearTrapVisualTimeline.PlayOpening(closing);
            Assert.AreEqual(BearTrapVisualPhase.Opening, opening.Phase);
            Assert.AreEqual(4, opening.FrameIndex);

            var openingFrames = new List<int> { opening.FrameIndex };
            for (int tick = 0; tick < 18; tick++)
            {
                opening = BearTrapVisualTimeline.Advance(opening);
                openingFrames.Add(opening.FrameIndex);
            }

            var expectedOpening = new List<int>();
            for (int frame = 4; frame < BearTrapVisualTimeline.FrameCount; frame++)
            {
                expectedOpening.Add(frame);
            }
            expectedOpening.Add(0);
            expectedOpening.Add(0);
            expectedOpening.Add(0);

            CollectionAssert.AreEqual(expectedOpening, openingFrames,
                "re-arm plays Flash frames 5..20, loops to frame 1 (index 0), and holds");
            Assert.AreEqual(BearTrapVisualPhase.Armed, opening.Phase);
            Assert.AreEqual(0, opening.FrameIndex);
        }

        [Test]
        public void BearTrap_TickVisual_SteersFrameWritesThroughClosingAndOpening()
        {
            var registry = new UnitViewRegistry();
            UnitController trapSelf = BareTarget();
            trapSelf.transform.position = Vector3.zero;
            trapSelf.SetRuntimeFaction(FactionType.Neutral);
            trapSelf.AttachViewRegistries(registry, null);

            UnitController victim = BareTarget();
            victim.transform.position = Vector3.zero;
            victim.SetRuntimeFaction(FactionType.Player);
            victim.AttachViewRegistries(registry, null);

            var host = new FakeHost { Controller = trapSelf };
            var module = new BearTrapModule(host);

            // AS3 constructor: vis.gotoAndStop(1) -> index 0.
            module.OnPlacementApplied(null);
            CollectionAssert.AreEqual(new[] { 0 }, host.VisualFrames);

            // Scan on tick 5: klac() jumps to frame 1 (index 0) and starts playing.
            for (int tick = 1; tick <= BearTrapModule.ScanIntervalTicks; tick++)
            {
                module.Tick(tick);
            }

            Assert.IsFalse(host.Armed);
            Assert.AreEqual(BearTrapVisualPhase.Closing, module.VisualPhase);
            Assert.AreEqual(0, module.VisualFrameIndex);

            // Next three ticks draw frames 2, 3, 4 (indices 1, 2, 3); frame4() stops.
            module.Tick(6);
            module.Tick(7);
            module.Tick(8);
            CollectionAssert.AreEqual(new[] { 0, 0, 1, 2, 3 }, host.VisualFrames);
            Assert.AreEqual(BearTrapVisualPhase.Closed, module.VisualPhase);

            module.Tick(9);
            module.Tick(10);
            CollectionAssert.AreEqual(new[] { 0, 0, 1, 2, 3 }, host.VisualFrames,
                "the closed frame is held");

            // Keep the victim clear while the rearm plays; otherwise the armed scan would spring
            // the trap again mid-reopening.
            victim.transform.position = new Vector3(5f, 0f, 0f);

            // Rearm from aiState 2 -> gotoAndPlay(5): jumps straight to Flash frame 5 (index 4).
            Assert.IsTrue(module.RearmForPlayer());
            Assert.AreEqual(BearTrapVisualPhase.Opening, module.VisualPhase);
            Assert.AreEqual(4, module.VisualFrameIndex);

            for (int tick = 11; tick < 11 + 16; tick++)
            {
                module.Tick(tick);
            }

            var expected = new List<int> { 0, 0, 1, 2, 3, 4 };
            for (int frame = 5; frame < BearTrapVisualTimeline.FrameCount; frame++)
            {
                expected.Add(frame);
            }
            expected.Add(0);
            CollectionAssert.AreEqual(expected, host.VisualFrames,
                "re-opening runs Flash frames 5..20 and loops to frame 1 (index 0)");
            Assert.AreEqual(BearTrapVisualPhase.Armed, module.VisualPhase);

            int countAtRest = host.VisualFrames.Count;
            module.Tick(40);
            Assert.AreEqual(countAtRest, host.VisualFrames.Count,
                "the rearmed open frame stays put");
        }

        // ── Trigger ──────────────────────────────────────────────────────────────
        //
        // The trigger's geometry and candidate filter are pinned in TrapTriggerRulesTests — they are
        // pure arithmetic and need no host. What is left is the PAYLOAD: `UnitTrigger.activate`
        // (`UnitTrigger.as:444-469`) fans out to five owners, and the rows differ in which of them they
        // use. These fixtures drive `Activate` directly, which is the oracle's own entry point (the scan
        // and `die()` are its two callers).

        [Test]
        public void Trigger_OnlyTheNoiseRowsRaiseTheAlarm()
        {
            // trigcans authors res='noise' (AllData.as:1893) and is the ONLY one of the four rows that
            // budilos. trigridge authors 'damgren', trigplate 'damshot', triglaser 'hturret2'.
            var noiseHost = new FakeHost();
            var noiseModule = new TriggerTrapModule(noiseHost);
            noiseModule.Configure("trigcans", res: "noise", one: false, plate: false, soundAct: null);

            noiseModule.Activate();

            Assert.AreEqual(1, noiseHost.Alarms.Count);
            Assert.AreEqual(1200f, noiseHost.Alarms[0], "vNoise is 1200 (UnitTrigger.as:41)");

            // The gun rows are silent: a tripwire that shouted would be a tripwire that warned you.
            var gunHost = new FakeHost();
            var gunModule = new TriggerTrapModule(gunHost);
            gunModule.Configure("trigridge", res: "damgren", one: true, plate: false, soundAct: null);

            gunModule.Activate();

            Assert.AreEqual(0, gunHost.Alarms.Count);
        }

        [Test]
        public void Trigger_ActivationWakesTheLinkedDamagersBeforeBroadcasting()
        {
            // `RRContentPlan.PairTrap` writes one shared allid onto a trigger and a damshot and leaves
            // res empty, so this loop is the ONLY thing that makes a procedural tripwire shoot.
            var host = new FakeHost { WokenDamagers = 1, BroadcastTargets = 2 };
            var module = new TriggerTrapModule(host);
            module.Configure("trigridge", res: string.Empty, one: true, plate: false, soundAct: null);
            module.OnPlacementApplied(Placement("grp7", "open"));

            module.Activate();

            Assert.AreEqual(1, host.WokenDamagerTags.Count);
            Assert.AreEqual("grp7", host.WokenDamagerTags[0]);
            Assert.AreEqual(1, host.Broadcasts.Count);
            Assert.AreEqual("open", host.Broadcasts[0].Verb);
            Assert.AreEqual("grp7", host.Broadcasts[0].AllId);
        }

        [Test]
        public void Trigger_NoAllIdMeansNoWakeAndNoBroadcast()
        {
            var host = new FakeHost();
            var module = new TriggerTrapModule(host);
            module.Configure("trigcans", res: "noise", one: false, plate: false, soundAct: null);
            module.OnPlacementApplied(Placement(allId: "", allAct: "open"));

            module.Activate();

            Assert.AreEqual(0, host.WokenDamagerTags.Count, "allact without allid is inert (UnitTrigger.as:386)");
            Assert.AreEqual(0, host.Broadcasts.Count);
        }

        [Test]
        public void Trigger_SpawnActRequestsAReinforcementAndReturnsEarly()
        {
            // `if(allact == "spawn") { loc.enemySpawn(true, true); return; }` (:381-385) — the return is
            // BEFORE the noise, the sound and setStatus, so a spawn trigger does none of them.
            var host = new FakeHost();
            var module = new TriggerTrapModule(host);
            module.Configure("trigcans", res: "noise", one: false, plate: false, soundAct: "cans");
            module.OnPlacementApplied(Placement(allId: "grp", allAct: "spawn"));

            module.Activate();

            Assert.IsTrue(host.ReinforcementRequested);
            Assert.AreEqual(0, host.Alarms.Count, "the spawn arm returns before the noise");
            Assert.AreEqual(0, host.Sounds.Count, "…and before the sound");
            Assert.AreEqual(0, host.WokenDamagerTags.Count, "…and before the damager loop");
        }

        [Test]
        public void Trigger_PlaysItsAuthoredActivationSound()
        {
            var host = new FakeHost();
            var module = new TriggerTrapModule(host);
            module.Configure("trigplate", res: "damshot", one: false, plate: true, soundAct: "button");

            module.Activate();

            Assert.AreEqual(1, host.Sounds.Count);
            Assert.AreEqual("button", host.Sounds[0]);
        }

        [Test]
        public void Trigger_ActivatesOnlyOnceWhileActive()
        {
            var host = new FakeHost();
            var module = new TriggerTrapModule(host);
            module.Configure("trigcans", res: "noise", one: false, plate: false, soundAct: null);

            module.Activate();
            module.Activate();

            Assert.AreEqual(TriggerTrapModule.StatusActivated, module.Status);
            Assert.AreEqual(1, host.Alarms.Count, "status != 0 returns immediately (:446-449)");
        }

        /// <summary>A placement carrying the two <c>&lt;obj&gt;</c> attributes the trigger pairs on.</summary>
        private static UnitInstance Placement(string allId, string allAct)
        {
            var placement = new UnitInstance
            {
                attributes = new List<MapObjectAttributeData>()
            };

            if (allId != null)
            {
                placement.attributes.Add(new MapObjectAttributeData { key = "allid", value = allId });
            }

            if (allAct != null)
            {
                placement.attributes.Add(new MapObjectAttributeData { key = "allact", value = allAct });
            }

            return placement;
        }

        // ── Transmitter ────────────────────────────────────────────────────────────

        /// <summary>
        /// <b>The plateau is the oracle, not a straight line.</b> <c>UnitTransmitter.as:120-127</c>
        /// doubles the raw falloff below 0.5 and snaps it to 1 above, so 200 px is still full damage —
        /// the old module's <c>1 - d/400</c> dealt half there and half again everywhere closer.
        /// </summary>
        [Test]
        public void Transmitter_DamageHasTheInnerPlateau()
        {
            foreach ((float distance, float expected) in new[]
                     {
                         (0f, 1f), (100f, 1f), (200f, 1f), (300f, 0.5f), (400f, 0f),
                     })
            {
                var host = new FakeHost();
                var module = new TransmitterTrapModule(host);
                host.Player = BareTarget();
                host.Damage = 40f;

                PlacePlayerAtDistance(host, distance);
                module.Tick(1);

                if (expected <= 0f)
                {
                    Assert.AreEqual(0, host.Reported.Count, "no pulse at or past distdam");
                    continue;
                }

                Assert.AreEqual(1, host.Reported.Count, $"one pulse at {distance} px");
                Assert.AreEqual(40f * expected, host.Reported[0].Context.BaseDamage, 0.05f,
                    $"UnitTransmitter.as:120-127 — d={distance} must deal {expected} of the damage");
            }
        }

        /// <summary>
        /// <c>tipdam='16'</c> is <see cref="DamageType.Necrotic"/>; the fused module used
        /// <see cref="DamageType.Acid"/> (10), which the armour and vulnerability tables treat
        /// differently.
        /// </summary>
        [Test]
        public void Transmitter_DamageIsNecrotic()
        {
            var host = new FakeHost();
            var module = new TransmitterTrapModule(host);
            host.Player = BareTarget();
            host.Damage = 20f;

            PlacePlayerAtDistance(host, 100f);
            module.Tick(1);

            Assert.AreEqual(1, host.Reported.Count);
            Assert.AreEqual(DamageType.Necrotic, host.Reported[0].Context.DamageType,
                "AllData.as:1948 — <comb … tipdam='16'/>");
        }

        /// <summary>
        /// <c>if(loc == World.w.gg.loc)</c> — pure proximity, with no line of sight and no sensor
        /// target. The old module required <c>blackboard.TargetUnit</c>, so a transmitter behind a
        /// wall could not hurt the player at all.
        /// </summary>
        [Test]
        public void Transmitter_DamagesThroughWalls_WithoutSensorLineOfSight()
        {
            var host = new FakeHost();
            var module = new TransmitterTrapModule(host);
            host.Player = BareTarget();
            host.Damage = 20f;

            host.Blackboard.TargetUnit = null;
            host.Blackboard.HasLineOfSight = false;
            host.Blackboard.TargetDistance = 9999f;

            PlacePlayerAtDistance(host, 50f);
            module.Tick(1);

            Assert.AreEqual(1, host.Reported.Count,
                "UnitTransmitter.control() never reads celUnit or a raycast");
            Assert.AreEqual(DamageType.Necrotic, host.Reported[0].Context.DamageType);
        }

        [Test]
        public void Transmitter_PulsesOnlyOnItsCadence()
        {
            var host = new FakeHost();
            var module = new TransmitterTrapModule(host);
            host.Player = BareTarget();
            host.Damage = 40f;
            PlacePlayerAtDistance(host, 100f);

            module.Tick(1);
            Assert.AreEqual(1, host.Reported.Count);

            for (int tick = 2; tick <= 30; tick++) module.Tick(tick);
            Assert.AreEqual(1, host.Reported.Count, "no pulse off the 30-tick cadence");

            module.Tick(31);
            Assert.AreEqual(2, host.Reported.Count);
        }

        [Test]
        public void Transmitter_OutOfDistdam_NeverPulses()
        {
            var host = new FakeHost();
            var module = new TransmitterTrapModule(host);
            host.Player = BareTarget();
            PlacePlayerAtDistance(host, 401f);
            host.Damage = 40f;

            module.Tick(1);
            Assert.AreEqual(0, host.Reported.Count);
        }

        /// <summary>
        /// <c>upKoef</c> ramps 0.05 every third tick, caps the hum, resets when the player leaves the
        /// room (<c>locout():77-81</c>), and never inflates the damage factor.
        /// </summary>
        [Test]
        public void Transmitter_UpKoefRampsAndResetsOnRoomExit()
        {
            var host = new FakeHost();
            var module = new TransmitterTrapModule(host);
            host.Player = BareTarget();
            PlacePlayerAtDistance(host, 500f);

            Assert.AreEqual(0f, module.UpKoef, 1e-4f);

            module.Tick(1);
            module.Tick(2);
            module.Tick(4);
            module.Tick(7);
            Assert.AreEqual(0.15f, module.UpKoef, 1e-4f, ":95 three ramps at 0.05");

            // 500 px is the edge of the inner plateau, so the hum coefficient is 1 — capped by the
            // warm-up to 0.15. The sound is still gated on the room being active.
            Assert.IsTrue(host.SoundVolumes.Count >= 3);
            Assert.AreEqual(0.15f, host.SoundVolumes[host.SoundVolumes.Count - 1], 1e-4f,
                ":100-103 — `if(_loc1_ > upKoef) _loc1_ = upKoef;`");

            host.PlayerInSameRoom = false;
            module.Tick(10);
            Assert.AreEqual(0f, module.UpKoef, 1e-4f, ":77-81 locout() zeroes it");
            Assert.Greater(host.HumStops, 0, "leaving the room stops the keyed hum loop");

            host.PlayerInSameRoom = true;
            module.Tick(13);
            Assert.AreEqual(0.05f, module.UpKoef, 1e-4f, "the ramp restarts from silence");
        }

        /// <summary>
        /// <c>necronoise</c> every 15 ticks, 10 px above the feet, with the same capped proximity
        /// alpha as the hum; the sound itself is the <c>sndRun</c> row.
        /// </summary>
        [Test]
        public void Transmitter_EmitsNecronoiseAndHumsOnTheSameClock()
        {
            var host = new FakeHost();
            var module = new TransmitterTrapModule(host);
            host.Player = BareTarget();
            PlacePlayerAtDistance(host, 100f);

            module.Tick(1);
            Assert.AreEqual(1, host.Particles.Count);
            Assert.AreEqual("necronoise", host.Particles[0].Id);
            Assert.AreEqual(10f, host.Particles[0].Offset.y, 1e-3f, "AS3 `Y - 10` is 10 px up");
            Assert.AreEqual("transmitter", host.Sounds[0]);

            for (int tick = 2; tick <= 15; tick++) module.Tick(tick);
            Assert.AreEqual(1, host.Particles.Count, "no particle off the 15-tick cadence");

            module.Tick(16);
            Assert.AreEqual(2, host.Particles.Count);
        }

        /// <summary>
        /// The sound is gated by <c>loc.active</c> (<c>:104</c>) but the particle and the damage are
        /// not, so an inactive-but-loaded room still radiates.
        /// </summary>
        [Test]
        public void Transmitter_InactiveRoom_HumsNothingButStillPulses()
        {
            var host = new FakeHost { RoomActive = false };
            var module = new TransmitterTrapModule(host);
            host.Player = BareTarget();
            PlacePlayerAtDistance(host, 100f);

            module.Tick(1);

            Assert.AreEqual(0, host.Sounds.Count);
            Assert.AreEqual(1, host.HumStops, "`if(loc.active)` — the hum is stopped, not played");
            Assert.AreEqual(1, host.Particles.Count);
            Assert.AreEqual(1, host.Reported.Count);
        }

        /// <summary>
        /// Place the fake player at an exact <c>Obj.getRasst2()</c> distance from the transmitter.
        /// The y offset cancels the rule's own three-quarter-height term, so the horizontal
        /// coordinate <i>is</i> the distance — the alternative is a fixture whose 300 px case quietly
        /// measures 304.
        /// </summary>
        private static void PlacePlayerAtDistance(FakeHost host, float distancePixels)
        {
            float playerAimHeightPixels =
                host.Player.SpriteSizePixels.y * TransmitterRules.PlayerAimHeightFraction;
            host.Player.transform.position =
                new Vector3(distancePixels / 100f, -playerAimHeightPixels / 100f, 0f);
        }

        // ── Magic wall ─────────────────────────────────────────────────────────────

        [Test]
        public void MagicWall_AccumulatesFractionalDecay_IntoWholeHits()
        {
            var host = new FakeHost();
            var module = new MagicWallModule(host);

            for (int tick = 1; tick <= 4; tick++) module.Tick(tick);
            Assert.AreEqual(0, host.Reported.Count, "0.8 hp of decay is not a whole hit yet");

            module.Tick(5);
            Assert.AreEqual(1, host.Reported.Count, "0.2 × 5 = 1.0 — the first whole hit lands here");
        }

        // ── Damager ────────────────────────────────────────────────────────────────

        [Test]
        public void Damager_Dormant_NeverAttacks()
        {
            var host = new FakeHost();
            var module = new DamagerTrapModule(host);
            host.Blackboard.TargetUnit = BareTarget();
            host.Blackboard.TargetDistance = 10f;

            for (int tick = 0; tick < 5; tick++) module.Tick(tick);

            Assert.AreEqual(0, host.AttackActions, "status 0 attacks nothing (UnitDamager.as:390)");
            Assert.AreEqual(0, host.FireCooldown, "and never starts its cadence");
        }

        [Test]
        public void Damager_WokenShooter_AttacksOnItsCadence()
        {
            var host = new FakeHost { Controller = BareTarget() };
            var module = new DamagerTrapModule(host);
            host.Blackboard.TargetUnit = BareTarget();
            host.Blackboard.TargetDistance = 10f;

            Assert.IsTrue(module.TryActivate());
            Assert.AreEqual(1, module.Status, "the script's `dam` arm wakes the shooter");
            Assert.IsTrue(host.BecameVisible);

            module.Tick(0);
            Assert.AreEqual(1, host.AttackActions);
            Assert.AreEqual(45, host.FireCooldown);

            module.Tick(1);
            Assert.AreEqual(1, host.AttackActions, "the 45-tick cooldown gates the second shot");
        }

        [Test]
        public void Damager_AlreadySpent_ActivationStillUnderstood()
        {
            var host = new FakeHost { Controller = BareTarget() };
            var module = new DamagerTrapModule(host);

            Assert.IsTrue(module.TryActivate());
            Assert.IsTrue(module.TryActivate(),
                "AS3's activate() returns silently on a spent damager — `true` keeps the script " +
                "runner from logging a bogus 'no object matches' warning");
        }

        [Test]
        public void Damager_NoController_ActivationIsInertButUnderstood()
        {
            var host = new FakeHost(); // Controller stays null
            var module = new DamagerTrapModule(host);

            Assert.IsTrue(module.TryActivate());
            Assert.AreEqual(0, module.Status, "nothing wakes without a live unit");
            Assert.IsFalse(host.BecameVisible);
        }

        [Test]
        public void Damager_BombTip_DetonatesInsteadOfWaking()
        {
            var host = new FakeHost { Controller = BareTarget() };
            var module = new DamagerTrapModule(host);
            // UnitDefinition is a ScriptableObject — CreateInstance, not new.
            UnitDefinition def = ScriptableObject.CreateInstance<UnitDefinition>();
            _created.Add(def);

            def.damagerTip = 3;
            module.ApplyDefinitionTuning(def);

            Assert.AreEqual(3, module.Tip, "the module reads the imported <un tip>");

            Assert.IsTrue(module.TryActivate());
            Assert.IsTrue(host.Detonated, "tip 3 explodes and removes itself");
            Assert.AreEqual(0, module.Status, "a bomb has no wake state");
            Assert.IsFalse(host.BecameVisible);
        }

        // ── Turret basics (the ladder itself has dedicated fixtures upstream) ───────

        /// <summary>
        /// AS3 <c>UnitTurret.command("shoot")</c> → <c>currentWeapon.attack()</c>
        /// (<c>UnitTurret.as:470-473</c>): the scripted shot is understood by the turret and by nobody
        /// else.
        ///
        /// <para><b>What is observable offline is the no-mount arm.</b> <see cref="FakeHost"/> has no
        /// <c>EnemyWeaponMount</c> — building one needs a GameObject — so the <c>FireOnce</c> half is
        /// pinned by <c>BottomlessAndShootWiringLintTests.TurretModulePulsesTheTriggerOnce</c>. The
        /// fallback is the real behaviour for a turret whose weapon services never arrived, and AS3
        /// still runs <c>attack()</c> there, so it must still land.</para>
        /// </summary>
        [Test]
        public void Turret_ShootWithoutAMountStillLandsOneAttack()
        {
            var host = new FakeHost();
            var module = new TurretTrapModule(host);

            Assert.IsTrue(module.TryShoot(), "the turret understands `shoot`");
            Assert.AreEqual(1, host.AttackActions,
                "a turret with no mount still fires once — the direct hit is the fallback, not the " +
                "mechanism (UnitTurret.as:472)");
            Assert.AreEqual(0, host.FireCooldown,
                "a scripted shot must not arm the AI's own cadence: `t_attack` paces the weapon, and " +
                "the AI's cooldown is a different countdown");
        }

        [Test]
        public void Turret_ShootIsIdempotentPerCall_NotAHeldTrigger()
        {
            // Two script presses are two pulses. A held trigger would leave the mount firing; the
            // module has no latch to leak, which is what this pins.
            var host = new FakeHost();
            var module = new TurretTrapModule(host);

            module.TryShoot();
            module.TryShoot();

            Assert.AreEqual(2, host.AttackActions, "each `shoot` is one attack, not one plus a latch");
        }

        [Test]
        public void EveryOtherFamilyDeclinesShoot()
        {
            // `shoot` exists on UnitTurret only. A bear trap, a damager, a trigger, a magic wall, a
            // transmitter or a destructible a script addresses `shoot` to must answer false, so the
            // runner reports the bad verb instead of firing something.
            var host = new FakeHost();

            foreach (TrapKind kind in new[]
                     {
                         TrapKind.BearTrap, TrapKind.Trigger, TrapKind.Damager,
                         TrapKind.MagicWall, TrapKind.Transmitter, TrapKind.Destructible,
                     })
            {
                ITrapKindModule module = TrapKindModules.Create(kind, host);
                Assert.IsFalse(module.TryShoot(),
                    $"{kind} answered `shoot`; only UnitTurret.as:470 has that branch");
            }

            Assert.AreEqual(0, host.AttackActions, "and nothing fired");
        }

        [Test]
        public void Turret_ReachIsItsSight()
        {
            var host = new FakeHost();
            var module = new TurretTrapModule(host);
            host.Blackboard.TargetDistance = 99999f;

            Assert.IsTrue(module.IsTargetInAttackRange(),
                "the oracle has no second radius — findCel() committed, aiState 3 fires");
        }

        [Test]
        public void Turret_LampIsItsLadderState_AndHackingDarkensIt()
        {
            var module = new TurretTrapModule(new FakeHost());

            Assert.IsTrue(module.TryGetLampStateIndex(out int openLamp));
            Assert.AreEqual(TurretAIStateMath.Step.Initial(false).State, openLamp);

            module.OnDisabled();
            Assert.IsTrue(module.TryGetLampStateIndex(out int darkLamp));
            Assert.AreEqual(TurretAIStateMath.Step.Initial(true).State, darkLamp,
                "hack(0) parks the mount's ladder at the hidden initial state (UnitTurret.as:385-393)");
        }

        // ── Fixtures ─────────────────────────────────────────────────────────────────

        private UnitController BareTarget()
        {
            // Initialized the way the spawner initializes a unit: the AddComponent itself is bare,
            // but a controller without stats reads IsAlive as FALSE (UnitStats is null), and the
            // damager's activate gate would refuse to wake for a dead unit.
            var go = new GameObject("module_target");
            _created.Add(go);
            UnitController controller = go.AddComponent<UnitController>();
            UnitDefinition def = ScriptableObject.CreateInstance<UnitDefinition>();
            _created.Add(def);
            controller.Initialize(def, new UnitStats(100f, 0f));
            return controller;
        }

        /// <summary>The recording host — every effect a module can have lands in a list or flag, so
        /// the assertions above read behavior, not implementation.</summary>
        private sealed class FakeHost : ITrapModuleHost
        {
            public UnitController Controller { get; set; }
            public UnitController Player { get; set; }
            public EnemyBlackboard Blackboard { get; } = new EnemyBlackboard();
            public EnemySensors Sensors { get; } = new EnemySensors();
            public EnemyWeaponMount TurretMount => null;
            public int FacingDirection { get; set; } = 1;
            public Vector3 Position { get; set; } = Vector3.zero;
            public string UnitName => "fake";
            public bool LookedThisTick { get; set; }
            public bool Disabled { get; set; }
            public bool PlayerInSameRoom { get; set; } = true;
            public bool IsPlayerInSameRoom(UnitController player) => PlayerInSameRoom;
            public bool RoomActive { get; set; } = true;
            public float Range { get; set; } = 400f;
            public float Damage { get; set; } = 35f;
            public bool Armed { get; set; } = true;
            public float WallDecay { get; set; }
            public int FireCooldown { get; set; }

            public readonly List<PendingDamage> Reported = new List<PendingDamage>();
            public readonly List<float> Alarms = new List<float>();
            public readonly List<int> Facings = new List<int>();
            public readonly List<string> WokenDamagerTags = new List<string>();
            public readonly List<(string Verb, string AllId)> Broadcasts = new List<(string, string)>();
            public readonly List<string> Sounds = new List<string>();
            public readonly List<float> SoundVolumes = new List<float>();
            public readonly List<(string Id, Vector2 Offset, float Alpha)> Particles =
                new List<(string, Vector2, float)>();
            public readonly List<int> VisualFrames = new List<int>();
            public int AttackActions { get; private set; }
            public int ContactAttacks { get; private set; }
            public bool Detonated { get; private set; }
            public bool BecameVisible { get; private set; }
            public bool ReinforcementRequested { get; private set; }
            public int WokenDamagers { get; set; }
            public int BroadcastTargets { get; set; }

            public void ApplyFacing(int direction) => Facings.Add(direction);
            public void StopMovement() { }
            public void Budilo(float radius) => Alarms.Add(radius);
            public void SetVisible(bool visible) { if (visible) BecameVisible = true; }
            public bool SetVisualFrame(int frameIndex)
            {
                VisualFrames.Add(frameIndex);
                return true;
            }
            public void TickWeapons() { }
            public void ReportDamage(PendingDamage pending) => Reported.Add(pending);
            public void ExecuteAttackAction() => AttackActions++;
            public bool TryContactAttack(UnitController target, float damageScale)
            {
                ContactAttacks++;
                return ContactAttackLands;
            }

            public void DetonateSatchelCharge() => Detonated = true;
            public void Warn(string message) { }

            /// <summary>Whether <see cref="TryContactAttack"/> reports a landed hit — AS3
            /// <c>udarUnit</c>'s return, which gates the bear trap's spring.</summary>
            public bool ContactAttackLands { get; set; } = true;

            /// <summary>No mount unless a fixture supplies one — a null mount is the
            /// "scene with no weapon services" path.</summary>
            public EnemyWeaponMount DamagerMount { get; set; }

            public bool WeaponFiring { get; private set; }
            public Vector2? AimTarget { get; private set; }
            public int DamagerShotsFired { get; set; }
            public int BurstKolAmmo { get; set; } = 1;
            public int BurstOch { get; set; } = 1;

            public void SetWeaponFiring(bool firing) => WeaponFiring = firing;
            public void AimWeaponAt(Vector2 worldPosition) => AimTarget = worldPosition;
            public void BeginDamagerBurst(out int kolAmmo, out int och)
            {
                kolAmmo = BurstKolAmmo;
                och = BurstOch;
            }

            public int ActivateLinkedDamagers(string allId)
            {
                WokenDamagerTags.Add(allId);
                return WokenDamagers;
            }

            public bool RequestReinforcement()
            {
                ReinforcementRequested = true;
                return true;
            }

            public int BroadcastInteraction(string verb, string allId)
            {
                Broadcasts.Add((verb, allId));
                return BroadcastTargets;
            }

            public void PlaySound(string soundId) => Sounds.Add(soundId);

            public int HumStops { get; private set; }

            public void SetHum(string soundId, float volumeScale)
            {
                if (volumeScale <= 0f)
                {
                    HumStops++;
                    return;
                }

                Sounds.Add(soundId);
                SoundVolumes.Add(volumeScale);
            }

            public void EmitParticle(string particleId, Vector2 offsetPixels, float alpha)
                => Particles.Add((particleId, offsetPixels, alpha));
        }
    }
}
