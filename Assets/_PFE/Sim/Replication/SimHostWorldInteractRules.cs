namespace PFE.Sim.Replication
{
    /// <summary>The host-side admission decision for one "work this world object" request from a peer
    /// that is not a container and not a door box (terminals, buttons, script triggers). The door-box
    /// path has its own <see cref="SimHostDoorRules"/>; this is the non-door interactable counterpart.</summary>
    public enum SimHostWorldInteractVerdict
    {
        Admit = 0,
        RefuseUnknownRoom = 1,
        RefuseNoBody = 2,
        RefuseBodyInOtherRoom = 3,
        RefuseNoObject = 4,
        RefuseNotInteractable = 5,
        RefuseLocked = 6,
        RefuseNoPresenter = 7,
    }

    /// <summary>
    /// Decides whether one admitted interact edge may work a non-container, non-door world object on
    /// the host. Pure so every refusal reason is pin-able offline; the view sink gathers the bools.
    /// </summary>
    public static class SimHostWorldInteractRules
    {
        public static SimHostWorldInteractVerdict Admit(
            bool roomFound,
            bool peerBodyFound,
            bool peerInRoom,
            bool objectFound,
            bool isInteractable,
            bool locked,
            bool presenterFound)
        {
            if (!roomFound) return SimHostWorldInteractVerdict.RefuseUnknownRoom;
            if (!peerBodyFound) return SimHostWorldInteractVerdict.RefuseNoBody;
            if (!peerInRoom) return SimHostWorldInteractVerdict.RefuseBodyInOtherRoom;
            if (!objectFound) return SimHostWorldInteractVerdict.RefuseNoObject;
            if (!isInteractable) return SimHostWorldInteractVerdict.RefuseNotInteractable;
            if (locked) return SimHostWorldInteractVerdict.RefuseLocked;
            if (!presenterFound) return SimHostWorldInteractVerdict.RefuseNoPresenter;
            return SimHostWorldInteractVerdict.Admit;
        }

        public static string Describe(SimHostWorldInteractVerdict verdict)
        {
            switch (verdict)
            {
                case SimHostWorldInteractVerdict.Admit: return "admit";
                case SimHostWorldInteractVerdict.RefuseUnknownRoom: return "unknown room";
                case SimHostWorldInteractVerdict.RefuseNoBody: return "no peer body";
                case SimHostWorldInteractVerdict.RefuseBodyInOtherRoom: return "peer in another room";
                case SimHostWorldInteractVerdict.RefuseNoObject: return "no object at spawn index";
                case SimHostWorldInteractVerdict.RefuseNotInteractable: return "not interactable";
                case SimHostWorldInteractVerdict.RefuseLocked: return "locked (not replicated yet)";
                case SimHostWorldInteractVerdict.RefuseNoPresenter: return "no live presenter";
                default: return "unknown (" + (int)verdict + ")";
            }
        }
    }

    /// <summary>The host-side admission decision for one "interact with this world unit" request from a
    /// peer (traders, npcs). Pure so every refusal reason is pin-able offline.</summary>
    public enum SimHostUnitInteractVerdict
    {
        Admit = 0,
        RefuseNoBody = 1,
        RefuseNoTarget = 2,
        RefuseTargetInOtherRoom = 3,
        RefuseTargetOutOfReach = 4,
        RefuseTargetNotInteractable = 5,
    }

    /// <summary>
    /// Decides whether one admitted unit-interact edge may run on the host. The acting peer body must
    /// exist, the target unit must be in the same room and within action reach, and the target must
    /// admit the interaction.
    /// </summary>
    public static class SimHostUnitInteractRules
    {
        public static SimHostUnitInteractVerdict Admit(
            bool peerBodyFound,
            bool targetFound,
            bool targetInRoom,
            bool withinReach,
            bool targetAdmits)
        {
            if (!peerBodyFound) return SimHostUnitInteractVerdict.RefuseNoBody;
            if (!targetFound) return SimHostUnitInteractVerdict.RefuseNoTarget;
            if (!targetInRoom) return SimHostUnitInteractVerdict.RefuseTargetInOtherRoom;
            if (!withinReach) return SimHostUnitInteractVerdict.RefuseTargetOutOfReach;
            if (!targetAdmits) return SimHostUnitInteractVerdict.RefuseTargetNotInteractable;
            return SimHostUnitInteractVerdict.Admit;
        }

        public static string Describe(SimHostUnitInteractVerdict verdict)
        {
            switch (verdict)
            {
                case SimHostUnitInteractVerdict.Admit: return "admit";
                case SimHostUnitInteractVerdict.RefuseNoBody: return "no peer body";
                case SimHostUnitInteractVerdict.RefuseNoTarget: return "no unit at entity hash";
                case SimHostUnitInteractVerdict.RefuseTargetInOtherRoom: return "target in another room";
                case SimHostUnitInteractVerdict.RefuseTargetOutOfReach: return "target out of reach";
                case SimHostUnitInteractVerdict.RefuseTargetNotInteractable: return "target not interactable";
                default: return "unknown (" + (int)verdict + ")";
            }
        }
    }
}
