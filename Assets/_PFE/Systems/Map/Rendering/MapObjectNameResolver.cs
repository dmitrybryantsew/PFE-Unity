using System;
using PFE.Data.Definitions;
using PFE.Systems.Map;
using PFE.UI.PipBuck;

namespace PFE.Systems.Map.Rendering
{
    /// <summary>
    /// Resolves the name a placed map object shows in the world-anchored prompt, matching the
    /// Oracle's <c>Box</c> / <c>CheckPoint</c> constructors (<c>Box.as:256-376</c>,
    /// <c>CheckPoint.as:50</c>).
    /// </summary>
    public static class MapObjectNameResolver
    {
        public const string CheckpointNameKey = "checkpoint";

        public static string Resolve(
            ObjectInstance placement,
            MapObjectDefinition definition,
            PipTextTable text,
            bool isCheckpointObject = false)
        {
            PipTextTable table = text ?? PipTextTable.Empty;

            if (isCheckpointObject || IsCheckpoint(placement, definition))
            {
                return table.Text("o", CheckpointNameKey);
            }

            string placementId = placement != null ? placement.objectId : string.Empty;
            string effectiveId = !string.IsNullOrEmpty(placementId)
                ? placementId
                : (definition != null ? definition.objectId : string.Empty);

            string key = definition != null ? definition.GetNameKey() : null;
            if (string.IsNullOrEmpty(key)) key = effectiveId;

            string resolved = table.Text("o", key);

            string placementName = placement != null ? placement.GetAttribute("name", null) : null;
            if (!string.IsNullOrEmpty(placementName))
            {
                resolved = table.Text("o", placementName);
            }

            string placementProb = placement != null ? placement.GetAttribute("prob", null) : null;
            if (!string.IsNullOrEmpty(placementProb) &&
                !string.Equals(effectiveId, "exit", StringComparison.OrdinalIgnoreCase))
            {
                resolved = table.Text("m", placementProb);
            }

            return resolved;
        }

        public static bool IsCheckpoint(ObjectInstance placement, MapObjectDefinition definition)
        {
            if (definition != null && definition.family == MapObjectFamily.Checkpoint)
            {
                return true;
            }

            if (placement != null &&
                string.Equals(placement.objectType, "checkpoint", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string objectId = definition != null && !string.IsNullOrEmpty(definition.objectId)
                ? definition.objectId
                : (placement != null ? placement.objectId : null);

            return !string.IsNullOrEmpty(objectId) &&
                   objectId.StartsWith("checkpoint", StringComparison.OrdinalIgnoreCase);
        }
    }
}
