using System.Collections.Generic;
using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Entities.Units;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Weapons;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The bear-trap family — a port of AS3 <c>UnitTrap</c> (<c>fe/unit/UnitTrap.as</c>), extracted from
    /// the fused <see cref="TrapBrain"/> switch (thread K).
    ///
    /// <para><b>What it used to do, and why that was wrong.</b> The old body asked the perception
    /// blackboard for a target within 30 pixels and dealt a fabricated 35 points of contact damage:</para>
    /// <code>
    /// if (blackboard.TargetUnit != null &amp;&amp; blackboard.TargetDistance &lt;= 30f)
    /// {
    ///     Host.Armed = false;
    ///     Host.ReportDamage(PendingDamage.Direct(DamageContext.Contact(35f, …)));
    /// }
    /// </code>
    /// <para>The oracle does none of that. It sweeps <b>every</b> unit in the room, asks whether that
    /// unit's <b>body box overlaps the trap's</b> (<c>attKorp</c>, <c>Unit.as:3267-3278</c>), and lets the
    /// <i>victim's</i> <c>udarUnit</c> decide the damage — the trap itself deals none. The 35 is
    /// <c>damage(35, D_INSIDE)</c> against the <b>trap</b>, not the victim. So the port's version hit the
    /// wrong unit for the wrong amount at the wrong range, and never sprang for a raider walking over
    /// it.</para>
    /// </summary>
    public sealed class BearTrapModule : TrapKindModuleBase
    {
        /// <summary>AS3 <c>UnitTrap.aiN % 5</c> (<c>UnitTrap.as:106</c>) — the sweep runs on one tick
        /// in five, the same cadence the trigger family uses.</summary>
        public const int ScanIntervalTicks = 5;

        /// <summary><c>damage(35, D_INSIDE)</c> (<c>UnitTrap.as:126</c>) — the trap hurting <b>itself</b>
        /// as the jaws close. With <c>mtrap</c>'s 30 HP this leaves it alive but sprung; it is what makes
        /// a sprung trap a wreck rather than a fresh one.
        ///
        /// <para><b><c>D_INSIDE</c> is <c>DamageType.Internal</c>, not melee.</b> It is AS3's
        /// "internal" type (<c>Unit.as</c>'s <c>D_INSIDE</c>), which bypasses armour — a trap's own
        /// mechanism closing on itself has nothing to do with its plating.</para>
        /// </summary>
        public const float SelfDamage = 35f;

        /// <summary><c>sound("trap_a")</c> — <c>UnitTrap.klac</c> (<c>:91-99</c>).</summary>
        public const string SpringSound = "trap_a";

        /// <summary><c>sound("trap_reload")</c> — <c>UnitTrap.disarm</c> (<c>:72</c>).</summary>
        public const string RearmSound = "trap_reload";

        private int _scanCounter;
        private BearTrapVisualState _visual = BearTrapVisualTimeline.Initial;
        private int _shownFrame = -1;

        public BearTrapModule(ITrapModuleHost host) : base(host) { }

        public override TrapKind Kind => TrapKind.BearTrap;

        /// <summary>The phase of the <c>vismtrap</c> timeline — armed, closing, closed or opening.</summary>
        public BearTrapVisualPhase VisualPhase => _visual.Phase;

        /// <summary>The 0-based index into <c>UnitDefinition.spriteSheet</c> currently shown.</summary>
        public int VisualFrameIndex => _visual.FrameIndex;

        /// <summary>
        /// <c>UnitTrap</c> constructor: <c>vis.gotoAndStop(1)</c> — the open/armed frame.
        /// </summary>
        public override void ApplyDefinitionTuning(UnitDefinition def)
        {
            ResetVisual();
        }

        /// <summary>
        /// Every placement starts on frame 1: the <c>rearm</c> attribute only changes the faction,
        /// not the playhead (<c>UnitTrap.as:23, :29-34</c>).
        /// </summary>
        public override void OnPlacementApplied(UnitInstance placement)
        {
            ResetVisual();
        }

        /// <summary>
        /// Advance the <c>vismtrap</c> playhead one 30 Hz frame. Runs at every tick, whether or not
        /// the trap is armed, so a closing or reopening animation finishes while the AI is frozen or
        /// disabled — exactly as Flash's timeline keeps playing outside <c>control()</c>.
        /// </summary>
        public override void TickVisual()
        {
            _visual = BearTrapVisualTimeline.Advance(_visual);
            ShowVisualFrame(force: false);
        }

        /// <summary>
        /// <c>UnitTrap.control</c> (<c>:101-134</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Two independent gates, and the port had neither.</b> <c>aiState == 1</c> is "armed" —
        /// the host's latch, shared with the trigger family because <c>UnitTrigger</c> owns the same
        /// field. <c>!levit</c> is "not levitating", which for a floor trap is always true in the port
        /// (nothing levitates an emplacement).</para>
        ///
        /// <para><b><c>activateTrap &lt;= 1</c> is a stricter filter than the trigger's.</b> A bear trap
        /// rejects <c>1</c> as well as <c>0</c> — 30 rows carry <c>acttrap='1'</c> and none of them can
        /// set off a bear trap, only a tripwire or a laser. That is why a bear trap is a weapon against
        /// the player and the raiders' own grunts, and not against NPCs.</para>
        ///
        /// <para><b><c>fraction == 0</c> is rejected separately from same-faction.</b> A neutral unit is
        /// not on the trap's side, but AS3 names it explicitly (<c>:114</c>) — so a wandering neutral
        /// animal never springs a bear trap even though it is not the owner.</para>
        /// </remarks>
        public override void Tick(int tickIndex)
        {
            TickVisual();

            if (!Host.Armed) return;

            _scanCounter++;
            if (_scanCounter % ScanIntervalTicks != 0) return;

            UnitController self = Host.Controller;
            if (self == null || !self.IsAlive) return;

            UnitViewRegistry registry = self.ViewRegistry;
            IReadOnlyList<UnitController> live = registry != null ? registry.Live : null;
            if (live == null) return;

            // Project BOTH the trap and every candidate into the trap's own room origin so a candidate
            // whose `_tileQuery` is null (single-player `PlayerController` prior to TileQuery fallback)
            // or still bound to an adjacent room during a doorway crossing is compared in the exact
            // same pixel coordinate frame.
            Vector2 selfOrigin = self.TileQuery != null ? self.TileQuery.OriginPixel : Vector2.zero;
            Rect trapBox = self.RoomLocalBoundsPixels(selfOrigin);

            for (int i = 0; i < live.Count; i++)
            {
                UnitController other = live[i];
                if (other == null || ReferenceEquals(other, self)) continue;

                // `UnitController.ActivateTrap`, not `Definition.activateTrap`: AS3's value comes from
                // `gg`, which `Pers.setParameters` resets and then overwrites from any
                // `<sk id='activateTrap'>` row (Pers.as:893, :1531-1545). Reading the definition here
                // is what made `lightstep` and the stealth potions inert.
                int activateTrap = other.ActivateTrap;

                // `!(_loc1_ == null || _loc1_.activateTrap <= 1 || !isMeet(_loc1_) ||
                //   _loc1_.sost == 3 || _loc1_.fraction == fraction || _loc1_.fraction == 0)`
                var candidate = new TriggerCandidate(
                    alive: other.IsAlive,
                    sameFaction: other.Faction == self.Faction,
                    activateTrap: activateTrap,
                    mass: other.Mass,
                    grounded: other.IsGrounded);

                if (!TrapTriggerRules.IsBearTrapCandidate(
                        in candidate, isNeutral: other.Faction == FactionType.Neutral))
                {
                    continue;
                }

                Rect body = other.RoomLocalBoundsPixels(selfOrigin);

                // `attKorp` uses INCLUSIVE comparisons, unlike `areaTest`'s strict ones — a body
                // exactly touching the trap's edge is inside it (`Unit.as:3273`).
                if (!TrapTriggerRules.Touches(
                        trapBox.xMin, trapBox.xMax, trapBox.yMin, trapBox.yMax,
                        body.xMin, body.xMax, body.yMin, body.yMax))
                {
                    continue;
                }

                // `if(attKorp(_loc1_))` — the spring only happens if the victim's own `udarUnit`
                // accepted the hit. A dodge, an invulnerable target or a reeling one leaves it armed.
                if (!Host.TryContactAttack(other, 1f)) continue;

                Spring(self);
                return;
            }
        }

        /// <summary>
        /// AS3 <c>UnitTrap.disarm()</c> when <c>aiState == 1</c> (<c>UnitTrap.as:63-66</c>) — calls
        /// <c>klac()</c> directly without self-damaging the trap, snapping the jaws shut and switching
        /// the trap into the sprung (<c>aiState == 2</c>) state so it can be re-armed for the player.
        /// </summary>
        public bool DisarmAndSnap()
        {
            if (!Host.Armed) return false;

            Host.Armed = false;
            StartClosingVisual();
            Host.PlaySound(SpringSound);
            Host.SetVisible(true);
            return true;
        }

        /// <summary>
        /// AS3 <c>UnitTrap.disarm()</c> when <c>aiState == 2</c> (<c>UnitTrap.as:67-79</c>) — re-arms
        /// a sprung bear trap under the player's faction (<c>fraction = F_PLAYER</c>, <c>warn = 0</c>),
        /// plays <c>trap_reload</c>, and leaves it immediately armed (<c>aiState = 1</c>).
        /// </summary>
        public bool RearmForPlayer()
        {
            if (Host.Armed) return false;

            UnitController self = Host.Controller;
            if (self == null || !self.IsAlive) return false;

            Host.Armed = true;
            self.SetRuntimeFaction(FactionType.Player);
            StartOpeningVisual();
            Host.PlaySound(RearmSound);
            Host.SetVisible(true);
            return true;
        }

        /// <summary>
        /// <c>UnitTrap.klac</c> (<c>:91-99</c>) + <c>damage(35, D_INSIDE)</c> (<c>:126</c>) — the jaws
        /// close on a victim, then the trap damages itself.
        /// </summary>
        private void Spring(UnitController self)
        {
            Host.Armed = false;
            StartClosingVisual();
            Host.PlaySound(SpringSound);
            Host.SetVisible(true);

            Host.ReportDamage(PendingDamage.Direct(
                DamageContext.Contact(SelfDamage, DamageType.Internal),
                self,
                Host.Position));
        }

        private void ResetVisual()
        {
            _visual = BearTrapVisualTimeline.Initial;
            ShowVisualFrame(force: true);
        }

        private void StartClosingVisual()
        {
            _visual = BearTrapVisualTimeline.PlayClosing(_visual);
            ShowVisualFrame(force: true);
        }

        private void StartOpeningVisual()
        {
            _visual = BearTrapVisualTimeline.PlayOpening(_visual);
            ShowVisualFrame(force: true);
        }

        private void ShowVisualFrame(bool force)
        {
            int frame = _visual.FrameIndex;
            if (!force && _shownFrame == frame)
            {
                return;
            }

            _shownFrame = Host.SetVisualFrame(frame) ? frame : -1;
        }
    }
}
