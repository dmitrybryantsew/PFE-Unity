using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Entities.Enemies.Archetypes;

namespace PFE.Tests.Editor.Entities.Enemies
{
    /// <summary>
    /// Pins <see cref="TrapTriggerRules"/> against AS3 <c>UnitTrigger</c> — the geometry
    /// (<c>setArea</c>/<c>areaTest</c>, <c>:415-458</c>), the scan cadence (<c>:478-479</c>) and the
    /// candidate filter (<c>:480-495</c>).
    ///
    /// <para><b>Why these are separate from <c>TrapKindModuleTests</c>.</b> That file drives a module
    /// through a fake host and therefore cannot see a <c>UnitController</c>'s body box; this one has no
    /// host at all. The split matters because every one of the trigger's bugs was arithmetic or a
    /// predicate — a beam mirrored into the floor, a plate that fired for anyone, a filter that ignored
    /// <c>activateTrap</c> — and none of them needed a scene to catch.</para>
    /// </summary>
    public sealed class TrapTriggerRulesTests
    {
        // ── setArea / areaTest ─────────────────────────────────────────────────────────────────────

        [Test]
        public void ResolveArea_BeamSitsAboveTheFeetNotBelowTheFloor()
        {
            // trigridge/triglaser: `ax1 = X-5; ax2 = X+5; ay1 = Y-30; ay2 = Y-20` (:417-420) in AS3's
            // y-DOWN space, so in y-up the 10x10 window is 20..30 px ABOVE the feet. The port's first
            // attempt at this mirrored the pair the wrong way round and put the beam under the floor,
            // where nothing walks — the same defect MineObject.Scan had.
            TrapTriggerRules.ResolveArea(
                "triglaser", boxMinX: 100f, boxMaxX: 120f, boxMinY: 50f, boxMaxY: 90f,
                out float ax1, out float ax2, out float ay1, out float ay2);

            Assert.AreEqual(105f, ax1, "X is the body centre (110), minus 5");
            Assert.AreEqual(115f, ax2);
            Assert.AreEqual(70f, ay1, "feet 50 + 20");
            Assert.AreEqual(80f, ay2, "feet 50 + 30");
        }

        [Test]
        public void ResolveArea_PlateIsAOnePixelLineOnePixelAboveTheFeet()
        {
            // `trigplate`: `ay1 = ay2 = Y - 1` (:424) and the plate's own width (X1..X2).
            TrapTriggerRules.ResolveArea(
                "trigplate", boxMinX: 100f, boxMaxX: 140f, boxMinY: 50f, boxMaxY: 60f,
                out float ax1, out float ax2, out float ay1, out float ay2);

            Assert.AreEqual(100f, ax1);
            Assert.AreEqual(140f, ax2);
            Assert.AreEqual(51f, ay1);
            Assert.AreEqual(51f, ay2, "a degenerate rect is the mechanic, not a rounding slip");
        }

        [Test]
        public void ResolveArea_EverythingElseIsTheTriggersOwnBodyBox()
        {
            // trigcans has no special case — the third arm of setArea (:428-434) is `X1..X2, Y1..Y2`.
            TrapTriggerRules.ResolveArea(
                "trigcans", boxMinX: 100f, boxMaxX: 140f, boxMinY: 50f, boxMaxY: 120f,
                out float ax1, out float ax2, out float ay1, out float ay2);

            Assert.AreEqual(100f, ax1);
            Assert.AreEqual(140f, ax2);
            Assert.AreEqual(50f, ay1);
            Assert.AreEqual(120f, ay2);
        }

        [Test]
        public void PlateLineOnlyPassesForABodyStraddlingIt()
        {
            // Obj.areaTest's strict comparisons (:341) are what make the degenerate rect work: the line
            // must be strictly inside the body, so a unit standing on the floor BELOW the plate is not
            // caught and one standing on the plate is.
            Assert.IsTrue(PFE.Systems.Map.AreaPortRules.Overlaps(
                100f, 140f, 51f, 51f,
                90f, 150f, 20f, 70f), "body 20..70 straddles the line at 51");

            Assert.IsFalse(PFE.Systems.Map.AreaPortRules.Overlaps(
                100f, 140f, 51f, 51f,
                90f, 150f, 20f, 45f), "body entirely below the line");

            Assert.IsFalse(PFE.Systems.Map.AreaPortRules.Overlaps(
                100f, 140f, 51f, 51f,
                90f, 150f, 55f, 90f), "body entirely above the line");
        }

        // ── Cadence ───────────────────────────────────────────────────────────────────────────────

        [Test]
        public void ScanRunsOnOneTickInFive()
        {
            int scans = 0;
            for (int i = 1; i <= 50; i++)
            {
                if (TrapTriggerRules.ShouldScan(i)) scans++;
            }

            Assert.AreEqual(10, scans, "aiN % 5 (:478)");
        }

        [Test]
        public void ScanPhaseIsDeterministicAndInRange()
        {
            // The oracle rolls the phase (Math.random() * 5, :48) to desynchronise neighbours; the port
            // derives it from position so the host and every client agree about WHEN a trap fires.
            for (int x = -300; x <= 300; x += 37)
            {
                for (int y = -300; y <= 300; y += 41)
                {
                    int phase = TrapTriggerRules.ResolveScanPhase(x, y);

                    Assert.GreaterOrEqual(phase, 0);
                    Assert.Less(phase, TrapTriggerRules.ScanIntervalTicks);
                    Assert.AreEqual(phase, TrapTriggerRules.ResolveScanPhase(x, y), "stable");
                }
            }

            Assert.AreEqual(
                TrapTriggerRules.ResolveScanPhase(0f, 0f),
                TrapTriggerRules.ResolveScanPhase(0f, 0f));
        }

        [Test]
        public void NeighbouringTrapsDoNotAllShareAPhase()
        {
            // 40-pixel tiles: five consecutive columns must produce five different phases, or the whole
            // point of the oracle's random seed is lost and a room's traps all scan on the same frame.
            var seen = new System.Collections.Generic.HashSet<int>();
            for (int column = 0; column < TrapTriggerRules.ScanIntervalTicks; column++)
            {
                seen.Add(TrapTriggerRules.ResolveScanPhase(column * 40f, 0f));
            }

            Assert.AreEqual(TrapTriggerRules.ScanIntervalTicks, seen.Count);
        }

        // ── Candidate filter ──────────────────────────────────────────────────────────────────────

        [Test]
        public void ActivateTrapZeroNeverTripsAnything()
        {
            // 18 rows author acttrap='0' — the five invulnerable NPCs and the four triggers.
            var candidate = new TriggerCandidate(
                alive: true, sameFaction: false, activateTrap: 0, mass: 5f, grounded: true);

            Assert.IsFalse(TrapTriggerRules.IsCandidate(in candidate, TrapTriggerRules.DefaultTrapLevel));
            Assert.IsFalse(TrapTriggerRules.IsCandidate(in candidate, TrapTriggerRules.LightTrapLevel));
        }

        [Test]
        public void AUnitsOwnFactionNeverTripsItsTriggers()
        {
            var candidate = new TriggerCandidate(
                alive: true, sameFaction: true, activateTrap: 2, mass: 5f, grounded: true);

            Assert.IsFalse(TrapTriggerRules.IsCandidate(in candidate, TrapTriggerRules.DefaultTrapLevel));
        }

        [Test]
        public void DeadUnitsDoNotTripAnything()
        {
            var candidate = new TriggerCandidate(
                alive: false, sameFaction: false, activateTrap: 2, mass: 5f, grounded: true);

            Assert.IsFalse(TrapTriggerRules.IsCandidate(in candidate, TrapTriggerRules.DefaultTrapLevel));
        }

        [Test]
        public void AHeavyTriggerIgnoresMassAndGrounding()
        {
            // trapL == 2 (a tripwire, a laser, the can stack) has NO second filter — `trapL < 2` is
            // false, so the whole `if(!(…))` short-circuits. A rat sets off a tripwire.
            var light = new TriggerCandidate(
                alive: true, sameFaction: false, activateTrap: 1, mass: 0.1f, grounded: false);

            Assert.IsTrue(TrapTriggerRules.IsCandidate(in light, TrapTriggerRules.DefaultTrapLevel));
        }

        [Test]
        public void APlateRejectsLightUngroundedAndActivateTrapOneUnits()
        {
            int plate = TrapTriggerRules.LightTrapLevel;

            Assert.IsTrue(TrapTriggerRules.IsCandidate(
                new TriggerCandidate(true, false, 2, 5f, true), plate), "the normal case");

            Assert.IsFalse(TrapTriggerRules.IsCandidate(
                new TriggerCandidate(true, false, 2, 0.4f, true), plate), "massa < 0.5");

            Assert.IsFalse(TrapTriggerRules.IsCandidate(
                new TriggerCandidate(true, false, 1, 5f, true), plate), "activateTrap <= 1");

            Assert.IsFalse(TrapTriggerRules.IsCandidate(
                new TriggerCandidate(true, false, 2, 5f, false), plate), "!stay");
        }

        [Test]
        public void TrapLevelComesFromThePlateAttributeOrThePlateId()
        {
            Assert.AreEqual(TrapTriggerRules.LightTrapLevel,
                TrapTriggerRules.ResolveTrapLevel("trigplate", authorsPlateAttribute: false),
                "the id fallback keeps a room asset that lost the attribute behaving");

            Assert.AreEqual(TrapTriggerRules.LightTrapLevel,
                TrapTriggerRules.ResolveTrapLevel("anything", authorsPlateAttribute: true));

            Assert.AreEqual(TrapTriggerRules.DefaultTrapLevel,
                TrapTriggerRules.ResolveTrapLevel("trigridge", authorsPlateAttribute: false));
        }

        // ── the authored row table ───────────────────────────────────────────────────────────────

        [Test]
        public void AStaleAssetStillResolvesTheAuthoredRow()
        {
            // A `UnitDefinition` written before the trigger fields existed deserialises them as the C#
            // initialiser: null / false / false / null. Without the fallback `trigcans` would have no
            // `res` at all, and `activate()`'s only two alarm arms are `res == "noise"` and
            // `res == "hturret2"` — so the can stack would trip, latch, and tell nobody.
            TriggerProfile cans = TrapTriggerRules.ResolveProfile(
                "trigcans", res: null, one: false, plate: false, soundAct: null);

            Assert.AreEqual("noise", cans.Res, "the alarm-only row");
            Assert.IsFalse(cans.One);
            Assert.IsFalse(cans.Plate);
            Assert.AreEqual("cans", cans.SoundAct);
        }

        [Test]
        public void TheTripwireStaysSingleUseEvenWithoutTheAttribute()
        {
            TriggerProfile wire = TrapTriggerRules.ResolveProfile(
                "trigridge", res: null, one: false, plate: false, soundAct: null);

            Assert.AreEqual("damgren", wire.Res, "the tripwire's companion is a grenade thrower");
            Assert.IsTrue(wire.One, "a wire snaps once — losing `one` makes it a laser");
            Assert.IsNull(wire.SoundAct, "the row authors no <snd act>: a tripwire is silent");
        }

        [Test]
        public void TheLaserKeepsItsHiddenTurretAndScienceSound()
        {
            TriggerProfile laser = TrapTriggerRules.ResolveProfile(
                "triglaser", res: null, one: false, plate: false, soundAct: null);

            Assert.AreEqual("hturret2", laser.Res, "the hidden turret — the second alarm arm");
            Assert.IsFalse(laser.One, "a laser re-arms as soon as the beam is clear");
            Assert.IsFalse(laser.Plate, "a laser is a heavy trap: it catches light units too");
            Assert.AreEqual("mine_bip", laser.SoundAct);
        }

        [Test]
        public void AnAuthoredValueAlwaysBeatsTheTable()
        {
            // The assets, once re-imported, must win. Otherwise the table would be a second source of
            // truth that silently overrode the importer.
            TriggerProfile authored = TrapTriggerRules.ResolveProfile(
                "trigcans", res: "hturret2", one: true, plate: true, soundAct: "beep");

            Assert.AreEqual("hturret2", authored.Res);
            Assert.IsTrue(authored.One);
            Assert.IsTrue(authored.Plate);
            Assert.AreEqual("beep", authored.SoundAct);
        }

        [Test]
        public void AnEmptyResIsAValueAndNotAnAbsence()
        {
            // `RRContentPlan.PairTrap` writes `res=""` on a wired trigger, and the importer's
            // `ReadString` reports that as "" rather than null. Treating it as absent would put the
            // row's own `noise`/`hturret2` back and make a paired trigger raise an alarm the room
            // deliberately removed.
            TriggerProfile paired = TrapTriggerRules.ResolveProfile(
                "trigcans", res: string.Empty, one: false, plate: false, soundAct: null);

            Assert.AreEqual(string.Empty, paired.Res);
            Assert.AreEqual("cans", paired.SoundAct, "the sound is a separate field and still resolves");
        }

        [Test]
        public void AnUnknownTriggerIdFallsBackToNothing()
        {
            // A modded trigger row: the table must not invent a gun or a sound for it.
            TriggerProfile modded = TrapTriggerRules.ResolveProfile(
                "trigcustom", res: null, one: false, plate: false, soundAct: null);

            Assert.AreEqual(string.Empty, modded.Res);
            Assert.IsFalse(modded.One);
            Assert.IsFalse(modded.Plate);
            Assert.IsNull(modded.SoundAct);
        }

        [Test]
        public void ThePlateRowResolvesToTheLightTrapClass()
        {
            TriggerProfile plate = TrapTriggerRules.ResolveProfile(
                "trigplate", res: null, one: false, plate: false, soundAct: null);

            Assert.AreEqual("damshot", plate.Res);
            Assert.IsTrue(plate.Plate, "`plate` drives trapL, which decides what can set it off");
            Assert.AreEqual("button", plate.SoundAct);
        }

        // ── activate / rearm ─────────────────────────────────────────────────────────────────────

        [Test]
        public void ActivateFiresOnTheRisingEdgeOnly()
        {
            Assert.IsTrue(TrapTriggerRules.ShouldActivate(wasActive: false, anythingInside: true, status: 0));
            Assert.IsFalse(TrapTriggerRules.ShouldActivate(wasActive: true, anythingInside: true, status: 0),
                "already triggered — do not re-fire every scan");
            Assert.IsFalse(TrapTriggerRules.ShouldActivate(wasActive: false, anythingInside: false, status: 0));
            Assert.IsFalse(TrapTriggerRules.ShouldActivate(wasActive: false, anythingInside: true, status: 1),
                "status != 0 returns at :446");
        }

        [Test]
        public void RearmOnlyWhenTheAreaIsClearAndTheRowIsRepeatable()
        {
            Assert.IsTrue(TrapTriggerRules.ShouldRearm(
                wasActive: true, anythingInside: false, status: 1, oneShot: false));

            Assert.IsFalse(TrapTriggerRules.ShouldRearm(
                wasActive: true, anythingInside: false, status: 1, oneShot: true),
                "a tripwire stays snapped (one='1')");

            Assert.IsFalse(TrapTriggerRules.ShouldRearm(
                wasActive: true, anythingInside: true, status: 1, oneShot: false));

            Assert.IsFalse(TrapTriggerRules.ShouldRearm(
                wasActive: true, anythingInside: false, status: 2, oneShot: false),
                "a disarmed trigger does not re-arm itself");
        }

        // ── The bear trap's filter (UnitTrap.as:110-117) ─────────────────────────────────────────

        [Test]
        public void BearTrapRejectsActivateTrapOneUnits()
        {
            // The difference from the trigger's filter: `activateTrap <= 1`, not `== 0`. Thirty rows
            // author '1' and none of them can spring a bear trap.
            Assert.IsTrue(TrapTriggerRules.IsBearTrapCandidate(
                new TriggerCandidate(true, false, 2, 5f, true), isNeutral: false));

            Assert.IsFalse(TrapTriggerRules.IsBearTrapCandidate(
                new TriggerCandidate(true, false, 1, 5f, true), isNeutral: false),
                "acttrap='1' trips a wire, not a jaw");

            Assert.IsFalse(TrapTriggerRules.IsBearTrapCandidate(
                new TriggerCandidate(true, false, 0, 5f, true), isNeutral: false));
        }

        [Test]
        public void BearTrapRejectsNeutralsAndItsOwnFaction()
        {
            Assert.IsFalse(TrapTriggerRules.IsBearTrapCandidate(
                new TriggerCandidate(true, false, 2, 5f, true), isNeutral: true),
                "fraction == 0 is named separately from same-faction (UnitTrap.as:114)");

            Assert.IsFalse(TrapTriggerRules.IsBearTrapCandidate(
                new TriggerCandidate(true, true, 2, 5f, true), isNeutral: false));
        }

        [Test]
        public void BearTrapIgnoresMassAndGrounding()
        {
            // No light-trap class: a rat springs it just as well as a raider.
            Assert.IsTrue(TrapTriggerRules.IsBearTrapCandidate(
                new TriggerCandidate(true, false, 2, 0.05f, false), isNeutral: false));
        }

        [Test]
        public void AttKorpOverlapIsInclusiveWhereAreaTestIsStrict()
        {
            // A body whose right edge sits exactly on the trap's left edge is INSIDE the trap
            // (Unit.as:3273 uses `>` / `<`, areaTest uses `>=` / `<=`).
            Assert.IsTrue(TrapTriggerRules.Touches(
                100f, 120f, 0f, 20f,
                120f, 140f, 0f, 20f), "edges touching counts");

            Assert.IsTrue(TrapTriggerRules.Touches(
                100f, 120f, 0f, 20f,
                110f, 130f, 5f, 15f), "overlapping counts");

            Assert.IsFalse(TrapTriggerRules.Touches(
                100f, 120f, 0f, 20f,
                121f, 140f, 0f, 20f), "a gap of one pixel does not");
        }

        // ── putLoc's faction flip ────────────────────────────────────────────────────────────────

        [Test]
        public void ARaiderTriggerBecomesARobotOneInARobotRoom()
        {
            // `if(loc.tipEnemy == 2 && fraction == F_RAIDER) fraction = Unit.F_ROBOT;` (:157-160).
            Assert.AreEqual(FactionType.Robot,
                TrapTriggerRules.ResolveFaction(2, FactionType.Raider));

            Assert.AreEqual(FactionType.Raider,
                TrapTriggerRules.ResolveFaction(1, FactionType.Raider),
                "only a tipEnemy-2 room flips");

            Assert.AreEqual(FactionType.Zombie,
                TrapTriggerRules.ResolveFaction(2, FactionType.Zombie),
                "only F_RAIDER is named by the oracle");
        }
    }
}
