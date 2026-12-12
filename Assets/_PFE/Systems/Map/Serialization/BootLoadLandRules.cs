using System;

namespace PFE.Systems.Map.Serialization
{
    /// <summary>What a load has to do to honour a save, given where the world currently is.</summary>
    public enum SaveLoadRoute
    {
        /// <summary>
        /// The save's land is the live land (or unknown): restore rooms and player in place.
        /// <c>SaveManager.LoadGame</c> does this today.
        /// </summary>
        InPlace = 0,

        /// <summary>
        /// The save was made in a different land. Restoring in place would write its room
        /// coordinates into the wrong land's grid, so the load must go through a scene reload, where
        /// boot can build the saved land first.
        /// </summary>
        SceneReload = 1,
    }

    /// <summary>
    /// What boot must build before restoring a pending save.
    ///
    /// <para><b>Why this is a value and not three arguments.</b> Boot needs four facts from one save
    /// header, and three of them are only meaningful together: "build land X at stage N, as already
    /// visited, for a level-L player". Splitting them across call sites is how a land gets rebuilt at
    /// stage 0 — which is not a cosmetic difference, it is a different map (the layout stream is
    /// <c>WorldRng.ForLand(seed, landId, stage)</c>), and the save's room coordinates would then point
    /// at cells that no longer hold the rooms they name.</para>
    /// </summary>
    public readonly struct BootLandPlan
    {
        public BootLandPlan(bool useSavedLand, string landId, int landStage, bool visited, int playerLevel)
        {
            UseSavedLand = useSavedLand;
            LandId = landId ?? string.Empty;
            LandStage = landStage;
            Visited = visited;
            PlayerLevel = playerLevel;
        }

        /// <summary>True when boot must build <see cref="LandId"/> instead of its default world.</summary>
        public bool UseSavedLand { get; }

        /// <summary>The land the save was made in. Empty when <see cref="UseSavedLand"/> is false.</summary>
        public string LandId { get; }

        /// <summary>The land's descent stage at save time — part of the map's identity.</summary>
        public int LandStage { get; }

        /// <summary>Whether the land had already been visited, i.e. not a first-visit layout.</summary>
        public bool Visited { get; }

        /// <summary>The player's level at save time; drives the land's run difficulty.</summary>
        public int PlayerLevel { get; }

        /// <summary>"Keep the default boot world" — a save with no campaign land recorded.</summary>
        public static BootLandPlan None => new BootLandPlan(false, string.Empty, 0, false, 1);

        public override string ToString()
        {
            return UseSavedLand
                ? $"{LandId} (stage {LandStage}, visited {Visited}, level {PlayerLevel})"
                : "default boot world";
        }
    }

    /// <summary>
    /// The two decisions a load makes before touching the map: which land boot must build, and whether
    /// an in-game load can happen in place.
    ///
    /// <para><b>Pure and Unity-free on purpose.</b> Both are one-line rules that were previously
    /// missing entirely, and both fail silently when wrong: the first produces a save restored into the
    /// wrong land (the symptom is a warning in the log and a room full of the wrong tiles), the second
    /// produces the same thing without even the warning. A rule that only runs in a live scene cannot
    /// be tested, and these are exactly the rules a compile cannot check.</para>
    /// </summary>
    public static class BootLoadLandRules
    {
        /// <summary>
        /// What boot must build for <paramref name="metadata"/>. A save that records no campaign land
        /// (written before the campaign block existed) keeps the default boot world, which is the only
        /// thing it can be restored into.
        /// </summary>
        public static BootLandPlan Resolve(SaveMetadata metadata)
        {
            if (metadata == null || string.IsNullOrEmpty(metadata.landId))
            {
                return BootLandPlan.None;
            }

            return new BootLandPlan(
                useSavedLand: true,
                landId: metadata.landId,
                landStage: metadata.landStage < 0 ? 0 : metadata.landStage,
                // A save exists inside this land, so the player has been there. When the header has no
                // row for it, "visited" is still the truthful reading — the alternative would take the
                // first-visit layout branch and generate a fresh map under the save's rooms.
                visited: true,
                playerLevel: metadata.playerLevel > 0 ? metadata.playerLevel : 1);
        }

        /// <summary>
        /// Whether a load can be applied to the live world or needs a scene reload.
        ///
        /// <para><b>Unknown is not "different".</b> An empty land id on either side means the port
        /// cannot tell — a pre-campaign save, or a world with no campaign — and forcing a scene reload
        /// there would turn a working in-place restore into a loop of scene loads. In-place is the
        /// existing behaviour and stays the answer when there is nothing to compare.</para>
        /// </summary>
        public static SaveLoadRoute Route(string saveLandId, string liveLandId)
        {
            if (string.IsNullOrEmpty(saveLandId) || string.IsNullOrEmpty(liveLandId))
            {
                return SaveLoadRoute.InPlace;
            }

            return string.Equals(saveLandId, liveLandId, StringComparison.OrdinalIgnoreCase)
                ? SaveLoadRoute.InPlace
                : SaveLoadRoute.SceneReload;
        }
    }
}
