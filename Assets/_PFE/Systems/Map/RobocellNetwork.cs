using System;
using PFE.Core;
using PFE.Core.Rng;
using PFE.Systems.Map.Actions;
using PFE.Systems.Map.Rendering;

namespace PFE.Systems.Map
{
    /// <summary>
    /// The room's robocell spawn network — AS3 <c>Location.robocellActivate()</c>
    /// (<c>loc/Location.as:2900-2910</c>) and <c>Interact.genRobot()</c>
    /// (<c>serv/Interact.as:1472-1482</c>).
    ///
    /// <para><b>What it does.</b> Every robocell object in the room whose <c>allact</c> is still
    /// <c>"robocell"</c> and which has not already been opened/disabled spawns one <c>"robot"</c>
    /// (which <see cref="UnitVariantResolver"/> resolves to <c>robobrain</c>, the AS3
    /// <c>UnitRobobrain</c> that <c>Unit.create</c> builds from the <c>robot</c> row). The cell is then
    /// spent so a second activation cannot spawn from it again.</para>
    ///
    /// <para><b>The four AS3 entry points.</b> <c>UnitAIRobot.budilo</c> (<c>UnitAIRobot.as:128-132</c>),
    /// <c>Interact.alarm()</c> (<c>Interact.as:1440-1450</c> — the signal-trap failure; the alarm panel's
    /// <c>alarm2()</c> deliberately does not call this), <c>Interact.robocellFail()</c>
    /// (<c>Interact.as:575, 1085-1094, 1131-1140, 1467-1470</c> — a seized robocell lock) and the
    /// <c>robots</c> script command (<c>Script.as:502-505</c>) all funnel here.</para>
    /// </summary>
    public static class RobocellNetwork
    {
        /// <summary>The <c>allact</c> a robocell object carries while it is still armed (<c>robocell.asset</c>).</summary>
        public const string RobocellAllAct = "robocell";

        /// <summary>AS3 <c>Interact.genRobot()</c>'s <c>createUnit("robot", …)</c> id.</summary>
        public const string RobotUnitId = "robot";

        /// <summary>
        /// Whether <paramref name="obj"/> is a robocell that will still spawn a robot: its
        /// <c>allact</c> is <c>robocell</c> and it has not been opened, disabled or destroyed.
        ///
        /// <para><b>The spent flag is <see cref="MapObjectRuntimeStateData.isOpen"/>.</b> The player's
        /// <c>robocell</c> press (<c>robocellOff</c>) writes it through <c>TerminalActions</c> /
        /// <c>DoorPropPresenter</c> (<c>TerminalActions.cs:346-353</c>, <c>DoorPropPresenter.cs:415-424</c>),
        /// and the port's frame chooser already draws an open sheet for it. AS3 clears <c>allact</c> on the
        /// same event (<c>Interact.as:869-874</c>), so checking the runtime flag here is the port's
        /// equivalent of <c>inter.allact == "robocell"</c> remaining true.</para>
        /// </summary>
        public static bool IsArmedRobocell(ObjectInstance obj)
        {
            if (obj == null) return false;

            MapObjectRuntimeStateData state = obj.runtimeState;
            if (state != null && (state.isOpen || state.isDestroyed || state.isExploded))
            {
                return false;
            }

            return string.Equals(obj.GetAllAct(), RobocellAllAct, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// AS3 <c>Location.robocellActivate()</c> (<c>Location.as:2900-2910</c>): scan every object in
        /// <paramref name="room"/> and call <see cref="GenRobot"/> for each armed robocell.
        /// </summary>
        /// <returns>How many robots were spawned.</returns>
        public static int ActivateRoom(RoomInstance room)
        {
            // Host-authority gate: a joined client must not spawn robots on its own copy. The host
            // spawns them, spends the cells and replicates both the new unit and the opened cell;
            // the client's mirror adds the unit from the snapshot and refuses a second trigger.
            if (!SimAuthorityContext.IsHostPeer) return 0;

            if (room?.objects == null) return 0;

            int spawned = 0;
            IRngService rng = null;

            for (int i = 0; i < room.objects.Count; i++)
            {
                ObjectInstance cell = room.objects[i];
                if (!IsArmedRobocell(cell)) continue;

                // One stream for the whole activation: AS3 draws a fresh Math.random() per robot, so
                // two robocells in one room should not roll the same facing / elite tier. Deriving
                // once per activation and sharing the advancing cursor gives each spawn its own draw
                // while keeping the sequence reproducible for the same trigger order.
                rng ??= RoomPopulator.ResolveRuntimeSpawnRng(room);
                if (GenRobot(room, cell, rng) != null) spawned++;
            }

            return spawned;
        }

        /// <summary>
        /// AS3 <c>Interact.genRobot()</c> (<c>Interact.as:1472-1482</c>): spawn one robot at the cell's
        /// own position and spend the cell.
        ///
        /// <code>
        /// this.loc.createUnit("robot", this.X, this.Y, true, null, null, 30);
        /// this.allact = "";
        /// this.update();
        /// this.owner.setVisState("active");
        /// </code>
        ///
        /// <para><b>The <c>30</c> is <c>Unit.emergence(30)</c>, not an alert level.</b> <c>Location.as:1249-1252</c>
        /// runs <c>_loc9_.emergence(param7)</c> after placement; <c>Unit.as:1910-1913</c> stores it as
        /// <c>t_emerg = max_emerg = 30</c>, a 30-frame fade-in during which the unit does not step
        /// (<c>Unit.as:1770-1789</c>). The port has no emergence seam — the same recorded gap as
        /// <c>BossSummonSpawner</c>'s <c>createUnit(…, 30)</c> — so the robot appears at full opacity
        /// immediately. The <c>param4 = true</c> half IS kept: the cell's pixel position is used verbatim
        /// rather than re-anchored on the unit's sprite width.</para>
        /// </summary>
        /// <param name="rng">Optional spawn stream; a fresh room-derived stream when null.</param>
        /// <returns>The spawned record, or null when the cell was not armed or no record was appended.</returns>
        public static UnitInstance GenRobot(RoomInstance room, ObjectInstance cell, IRngService rng = null)
        {
            if (!SimAuthorityContext.IsHostPeer) return null;
            if (room == null || cell == null || !IsArmedRobocell(cell)) return null;

            UnitInstance spawned = RoomPopulator.SpawnRobocellRobot(room, cell.position, rng);
            if (spawned == null) return null;

            MarkUsed(cell);

            // Present the new record immediately when a live controller owns this room. SpawnUnitNow
            // is idempotent with the record `RoomPopulator.CreateUnit` already appended, and builds
            // the body/controller/brain exactly as prob waves and alarm reinforcements do. A room
            // with no controller (headless fixture) keeps the record for the next RefreshAll.
            RoomVisualController controller = RoomVisualController.FindForRoom(room);
            if (controller != null)
            {
                controller.SpawnUnitNow(spawned, controller.RoomPixelToWorld(spawned.position));
            }

            return spawned;
        }

        /// <summary>
        /// Spend the cell: the port's equivalent of AS3's <c>this.allact = ""</c> plus
        /// <c>owner.setVisState("active")</c>. Writes <see cref="MapObjectRuntimeStateData.isOpen"/>
        /// (the same flag <c>robocellOff</c> sets) and its durable projection so a save taken after the
        /// activation reloads the cell spent rather than re-arming it.
        /// </summary>
        private static void MarkUsed(ObjectInstance cell)
        {
            cell.EnsureStructuredData();
            cell.runtimeState.isOpen = true;
            ObjectVerbCommand.WriteSavedOpen(cell, true);
        }
    }
}
