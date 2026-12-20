using System;
using System.Collections.Generic;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Systems.Map;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The trigger family — a port of AS3 <c>UnitTrigger</c>, extracted from the fused
    /// <see cref="TrapBrain"/> switch (thread K).
    ///
    /// <para><b>What this module owns.</b> Three fields of state (<c>status</c>, <c>isAct</c> and the
    /// <c>aiN</c> scan counter), the trigger's own test rectangle, and the activation payload — which is
    /// a fan-out of five independent effects, not the single <c>Budilo</c> call the port used to make.
    /// The decisions are in <see cref="TrapTriggerRules"/> so they can be pinned without a scene; this
    /// file is the wiring.</para>
    ///
    /// <para><b>What it used to be, and why that was wrong.</b> The old body was</para>
    /// <code>
    /// if (!Host.Armed) return;
    /// if (Host.Blackboard.TargetUnit != null &amp;&amp; Host.Blackboard.TargetDistance &lt;= 50f)
    /// {
    ///     Host.Armed = false;
    ///     Host.Budilo(1200f);
    /// }
    /// </code>
    /// <para>Every clause of that is a divergence. The oracle never reads the perception target (it
    /// sweeps <i>every</i> unit in the room), never uses a 50-pixel circle (the area is per-id: a 10×10
    /// beam, a 40×1 plate line, or the trigger's own body box), never latches permanently (a laser
    /// re-arms, a tripwire does not), and its payload is not just noise — <c>trigcans</c> is the
    /// <i>only</i> one of the four rows that raises the alarm. The other three build or wake a hidden
    /// gun, which is why "the tripwire is there and nothing happens" was the report.</para>
    ///
    /// <para><b>What is still not ported: <c>setDamager</c>, the trigger's own companion gun.</b>
    /// <c>UnitTrigger.setDamager</c> (<c>:168-274</c>, called from <c>:149</c> and recursively at
    /// <c>:252</c>) runs at placement time and <i>creates</i> the gun a trigger fires, rather than
    /// waiting to be paired with one: it probes the tile grid for a wall (<c>loc.getAbsTile(x,y).phis</c>)
    /// within ten tiles up, or left/right for a <c>damshot</c>, spawns a <c>damshot</c>/<c>damgren</c>/
    /// <c>expl1</c> there with a <c>turn</c> attribute and the trigger's own faction, and rewrites its
    /// own <c>res</c> to <c>"damshot"</c>. <c>activate()</c> then reaches it with
    /// <c>this.damager.command("dam")</c> (<c>:399-402</c>) and, for <c>hturret2</c>,
    /// <c>command("alarma")</c> (<c>:394-397</c>).</para>
    ///
    /// <para>That path matters for the <b>48 <c>trlaser</c> placements in the shipped rooms</b>
    /// (<c>rooms_prob/lasertag</c> and friends): their <c>allid</c> groups point at <i>doors</i>
    /// (<c>allact: open</c>), not at guns, so <see cref="ITrapModuleHost.ActivateLinkedDamagers"/> finds
    /// nothing to wake and — until <c>setDamager</c> exists — a laser trips, broadcasts, and fires
    /// nothing. The <c>allid</c> half is ported; the self-spawning half is not, and it needs a
    /// tile-solidity probe plus a room-spawn seam plus a way to command <i>another</i> unit's
    /// <c>DamagerTrapModule</c>, so it is a workstream of its own rather than a clause to tack on
    /// here. Recorded so the next reader does not mistake "the laser did nothing" for a bug in the
    /// area test, which is now correct.</para>
    /// </summary>
    public sealed class TriggerTrapModule : TrapKindModuleBase
    {
        /// <summary>AS3 <c>UnitTrigger.status</c> (<c>:12</c>) — 0 armed, 1 activated, 2 disarmed.</summary>
        public const int StatusArmed = 0;

        /// <summary>Fired at least once; a <c>one</c> trigger stays here forever.</summary>
        public const int StatusActivated = 1;

        /// <summary>Disarmed through the interaction (<c>UnitTrigger.disarm</c>, <c>:437-442</c>).</summary>
        public const int StatusDisarmed = 2;

        private int _status = StatusArmed;


        /// <summary>AS3 <c>UnitTrigger.isAct</c> — whether the previous scan found anything inside.</summary>
        private bool _isAct;

        /// <summary>AS3 <c>aiN</c> (<c>:48</c>), the scan counter.</summary>
        private int _scanCounter;

        private int _trapLevel = TrapTriggerRules.DefaultTrapLevel;

        private string _unitId = string.Empty;
        private string _allId = string.Empty;
        private string _allAct = string.Empty;
        private string _res = string.Empty;
        private string _sndAct = string.Empty;
        private bool _one;

        // The trigger's own area, in room-local pixels, y-up. Resolved once — the body does not move.
        private float _ax1, _ax2, _ay1, _ay2;
        private bool _areaResolved;

        public TriggerTrapModule(ITrapModuleHost host) : base(host) { }

        public override TrapKind Kind => TrapKind.Trigger;

        /// <summary>AS3 <c>UnitTrigger.status</c>, for a fixture and for the F2 readout.</summary>
        public int Status => _status;

        /// <summary>Whether the last scan found a body inside the area (<c>isAct</c>).</summary>
        public bool IsTriggered => _isAct;

        /// <summary>The resolved <c>trapL</c> — 1 for the plate, 2 otherwise.</summary>
        public int TrapLevel => _trapLevel;

        /// <summary>The resolved <c>trapL</c> level.</summary>
        public override void ApplyDefinitionTuning(UnitDefinition def)
        {
            if (def == null) return;

            Configure(
                unitId: def.id,
                res: def.triggerRes,
                one: def.triggerOne,
                plate: def.triggerPlate,
                soundAct: def.triggerSoundAct);
        }

        /// <summary>
        /// The module's whole definition-side input, taken as plain values.
        /// </summary>
        /// <remarks>
        /// <para><b>Why this is public and separate from <see cref="ApplyDefinitionTuning"/>.</b>
        /// <c>UnitDefinition</c> is a <c>ScriptableObject</c>, and <c>ScriptableObject.CreateInstance</c>
        /// is an internal call that throws <c>SecurityException</c> outside the Unity player — so a
        /// fixture that has to build one cannot run in the offline verify wall, and the trigger's whole
        /// payload would be unprovable. Taking the four values directly makes the module's input
        /// explicit and the payload testable; <see cref="ApplyDefinitionTuning"/> is the production
        /// entry and this is what it forwards to.</para>
        ///
        /// <para>The values are exactly what AS3's <c>UnitTrigger.getXmlParam</c> reads off the row
        /// (<c>:105-139</c>) — nothing is derived from the id except the <c>trapL</c> fallback
        /// documented on <see cref="TrapTriggerRules.ResolveTrapLevel"/>.</para>
        /// </remarks>
        public void Configure(string unitId, string res, bool one, bool plate, string soundAct)
        {
            _unitId = unitId ?? string.Empty;

            TriggerProfile profile = TrapTriggerRules.ResolveProfile(_unitId, res, one, plate, soundAct);
            _res = profile.Res ?? string.Empty;
            _one = profile.One;
            _sndAct = profile.SoundAct ?? string.Empty;
            _trapLevel = profile.Plate ? TrapTriggerRules.LightTrapLevel : TrapTriggerRules.DefaultTrapLevel;
        }

        /// <summary>
        /// Read the placed node — the two attributes that live on the <c>&lt;obj&gt;</c> row rather than
        /// the unit row: <c>allid</c> and <c>allact</c> (<c>UnitTrigger.as:69-77</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>These two are the pairing mechanism, and they are on the wrong node for the
        /// definition.</b> A <c>trigridge</c> placed by hand carries its own <c>allid</c>; the
        /// procedural rooms write a shared group id onto a trigger <i>and</i> the <c>damshot</c> it
        /// should wake (<c>RRContentPlan.PairTrap</c>). Reading them off the definition would find
        /// nothing on any row.</para>
        ///
        /// <para><b>Also the faction flip</b> — <c>UnitTrigger.putLoc</c> (<c>:157-160</c>) turns a
        /// raider-owned trigger into a robot one in a robot room, so the laser does not shoot its own
        /// side. Applied here because this is the hook that runs after the placement's own fields
        /// (<c>RoomUnitSpawner</c> calls it immediately after <c>ApplyPlacement</c>) and before any
        /// tick.</para>
        /// </remarks>
        public override void OnPlacementApplied(UnitInstance placement)
        {
            if (placement != null)
            {
                _allId = placement.GetAttribute("allid", string.Empty) ?? string.Empty;
                _allAct = placement.GetAttribute("allact", string.Empty) ?? string.Empty;

                // AS3 `UnitTrigger`'s constructor (:76-79):
                //   if(param3.@res.length()) this.res = param3.@res;
                // The `.length()` guard makes an EMPTY attribute a non-override, which matters because
                // `RRContentPlan.PairTrap` writes `res=""` on a wired trigger to mean "woken by the
                // allid pair" — and the oracle treats that as no override at all, leaving the row's own
                // `res` in place. Reading it as "silence this trigger" would be a silent divergence in
                // the other direction.
                string placementRes = placement.GetAttribute("res", string.Empty);
                if (!string.IsNullOrEmpty(placementRes)) _res = placementRes;
            }

            ApplyFactionFlip();
            ResolveArea();
        }

        /// <summary>
        /// <c>UnitTrigger.control</c> (<c>:471-514</c>).
        /// </summary>
        public override void Tick(int tickIndex)
        {
            UnitController controller = Host.Controller;
            if (controller == null) return;

            // `if(sost > 1 || this.status == 2 || this.one && this.status == 1) return;` (:478).
            // `sost > 1` is the dying/dead state, which `IsAlive` covers.
            if (!controller.IsAlive) return;
            if (_status == StatusDisarmed) return;
            if (_one && _status == StatusActivated) return;

            // `++this.aiN; if(this.aiN % 5 == 0)` (:478-479). The counter is incremented on every tick
            // including the skipped ones — that is what makes the cadence five ticks rather than five
            // sweeps.
            _scanCounter++;
            if (!TrapTriggerRules.ShouldScan(_scanCounter)) return;

            if (!_areaResolved) ResolveArea();

            bool anythingInside = ScanRoom(controller);

            if (TrapTriggerRules.ShouldActivate(_isAct, anythingInside, _status))
            {
                Activate();
            }
            else if (TrapTriggerRules.ShouldRearm(_isAct, anythingInside, _status, _one))
            {
                Rearm();
            }

            _isAct = anythingInside;
        }

        /// <summary>
        /// The sweep — AS3's <c>for each(_loc2_ in loc.units)</c> with the filter and the area test
        /// (<c>:480-493</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Every unit in the room, not the perception target.</b> That is the whole point: a
        /// tripwire set off by a wandering raider, a plate under a neutral NPC, a laser a second player
        /// walks through — none of those are "the nearest hostile", which is all
        /// <c>EnemyBlackboard.TargetUnit</c> ever holds.</para>
        ///
        /// <para><b>The room scope comes from the registry, not from a distance test.</b>
        /// <see cref="UnitViewRegistry.Live"/> holds the current room's units; <c>isMeet</c>'s
        /// <c>loc == param1.loc</c> is therefore membership, exactly as <c>BeastBrain.FindPlayerUnit</c>
        /// documents for the same registry.</para>
        /// </remarks>
        private bool ScanRoom(UnitController self)
        {
            UnitViewRegistry registry = self.ViewRegistry;
            IReadOnlyList<UnitController> live = registry != null ? registry.Live : null;
            if (live == null) return false;

            Vector2 selfOrigin = self.TileQuery != null ? self.TileQuery.OriginPixel : Vector2.zero;

            for (int i = 0; i < live.Count; i++)
            {
                UnitController other = live[i];
                if (other == null || ReferenceEquals(other, self)) continue;

                var candidate = new TriggerCandidate(
                    alive: other.IsAlive,
                    sameFaction: other.Faction == self.Faction,
                    // `UnitController.ActivateTrap`, not `Definition.activateTrap` — see the sibling
                    // comment in BearTrapModule and the property's own remarks.
                    activateTrap: other.ActivateTrap,
                    mass: other.Mass,
                    grounded: other.IsGrounded);

                if (!TrapTriggerRules.IsCandidate(in candidate, _trapLevel)) continue;

                Rect bounds = other.RoomLocalBoundsPixels(selfOrigin);
                if (!AreaPortRules.Overlaps(
                        _ax1, _ax2, _ay1, _ay2,
                        bounds.xMin, bounds.xMax, bounds.yMin, bounds.yMax))
                {
                    continue;
                }

                return true;
            }

            return false;
        }

        /// <summary>
        /// AS3 <c>UnitTrigger.disarm()</c> (<c>UnitTrigger.as:345-356</c>) — permanently disarms the
        /// trigger (<c>status = 2</c>) and reveals it.
        /// </summary>
        public bool Disarm()
        {
            if (_status == StatusDisarmed) return false;

            _status = StatusDisarmed;
            Host.Armed = false;
            Host.SetVisible(true);
            return true;
        }

        /// <summary>
        /// AS3 <c>UnitTrigger.die()</c> (<c>UnitTrigger.as:291-298</c>) — destroying an idle trigger
        /// fires <c>activate()</c> once before it dies.
        /// </summary>
        public void OnUnitDeath()
        {
            if (_status == StatusArmed)
            {
                Activate();
            }
        }

        /// <summary>
        /// <c>UnitTrigger.activate</c> (<c>:444-469</c>) — five independent effects, in the oracle's
        /// order.
        /// </summary>
        /// <remarks>
        /// <para><b>The <c>spawn</c> arm returns early, and that is the oracle's own shortcut.</b>
        /// <c>if(allact == "spawn") { loc.enemySpawn(true, true); return; }</c> (<c>:381-385</c>) runs
        /// <i>before</i> the noise, the sound and <c>setStatus</c> — so a spawn trigger raises no alarm
        /// and plays no activation sound. Reproduced, including the missing <c>setStatus</c>.</para>
        ///
        /// <para><b><c>celX</c>/<c>celY</c> are not reproduced.</b> AS3 stores the activation cell
        /// (<c>:398-399</c>) so a saved game can restore a fired trigger's position; the port has no
        /// per-trap save record, and inventing a field nothing persists would be the "written but never
        /// read" shape. Recorded as a gap rather than faked.</para>
        ///
        /// <para><b>Public because it is the oracle's own entry point.</b> <c>UnitTrigger.activate</c>
        /// is <c>internal</c> and has two callers: the scan below, and <c>die()</c>
        /// (<c>:347-353</c>) — a trigger shot to pieces fires. It is also what makes the payload
        /// testable without a scene: a fixture can set the definition and call this, which is the only
        /// way to pin "only <c>trigcans</c> raises the alarm" offline.</para>
        /// </remarks>
        public void Activate()
        {
            if (_status != StatusArmed) return;

            Host.SetVisible(true);
            _status = StatusActivated;

            if (string.Equals(_allAct, "spawn", StringComparison.OrdinalIgnoreCase))
            {
                Host.RequestReinforcement();
                return;
            }

            // `if(this.allid != null && this.allid != "")` (:386-397) — wake the linked damagers, then
            // run the tagged broadcast.
            if (!string.IsNullOrEmpty(_allId))
            {
                Host.ActivateLinkedDamagers(_allId);

                if (!string.IsNullOrEmpty(_allAct))
                {
                    Host.BroadcastInteraction(_allAct, _allId);
                }
            }

            // `if(this.res == "noise" || this.res == "hturret2") budilo(this.vNoise);` (:400-404).
            // Only trigcans ('noise') and triglaser ('hturret2') raise the alarm; trigridge and
            // trigplate are silent guns.
            if (string.Equals(_res, "noise", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(_res, "hturret2", StringComparison.OrdinalIgnoreCase))
            {
                Host.Budilo(TrapTriggerRules.NoiseRadius);
            }

            // `if(this.sndAct) sound(this.sndAct);` (:410-413).
            if (!string.IsNullOrEmpty(_sndAct))
            {
                Host.PlaySound(_sndAct);
            }
        }

        /// <summary>
        /// <c>UnitTrigger.rearm</c> (<c>:449-453</c>) — back to armed, so the next scan can fire again.
        /// </summary>
        /// <remarks>
        /// <b>It does not hide the trigger again.</b> <c>rearm</c> calls <c>setStatus()</c>, which
        /// updates the frame and the interaction — but the only <c>setVis</c> call in the class is the
        /// one inside <c>activate</c> (<c>:448</c>). So a laser that has fired once stays fully visible
        /// from then on, which is a deliberate affordance: you have seen it, you know where it is.
        /// </remarks>
        private void Rearm()
        {
            _status = StatusArmed;
        }

        /// <summary>
        /// Resolve and cache the test rectangle from the controller's own body box
        /// (<c>UnitTrigger.setArea</c>, <c>:415-435</c>).
        /// </summary>
        private void ResolveArea()
        {
            UnitController controller = Host.Controller;
            if (controller == null) return;

            Rect bounds = controller.RoomLocalBoundsPixels();
            TrapTriggerRules.ResolveArea(
                _unitId,
                bounds.xMin, bounds.xMax, bounds.yMin, bounds.yMax,
                out _ax1, out _ax2, out _ay1, out _ay2);

            _areaResolved = true;

            // The scan phase is seeded from the trigger's own position — deterministic where the
            // oracle rolls (see TrapTriggerRules.ResolveScanPhase).
            _scanCounter = TrapTriggerRules.ResolveScanPhase(bounds.center.x, bounds.center.y);
        }

        /// <summary>
        /// <c>UnitTrigger.putLoc</c>'s faction flip (<c>:157-160</c>).
        /// </summary>
        private void ApplyFactionFlip()
        {
            UnitController controller = Host.Controller;
            if (controller == null) return;

            RoomInstance room = controller.Room;
            int tipEnemy = room != null && room.difficulty != null ? room.difficulty.tipEnemy : -1;

            FactionType resolved = TrapTriggerRules.ResolveFaction(tipEnemy, controller.Faction);
            if (resolved != controller.Faction)
            {
                controller.SetRuntimeFaction(resolved);
            }
        }
    }
}
