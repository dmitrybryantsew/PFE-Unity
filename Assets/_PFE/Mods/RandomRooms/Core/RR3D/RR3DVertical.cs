using System;
using System.Collections.Generic;

namespace PFE.Mods.RandomRooms.Core.RR3D
{
    /// <summary>
    /// Vertical datums: how many storeys sit above ground, how many levels below, and which tile rows
    /// they occupy.
    ///
    /// <para><b>Why this is shared across bands.</b> The lab's whole claim is that a compound's bands
    /// line up — a stairwell on Z0 meets a landing on Z1 because both were cut against the same
    /// <c>yFloor</c> rows. That is why the counts are resolved once per compound, not once per band,
    /// and why <see cref="RR3DDatums"/> is carried on the context rather than recomputed.</para>
    /// </summary>
    public static class RR3DVertical
    {
        public static (int Above, int Below) ResolveCounts(
            string biome, string archetype, int H, RR3DOptions opts, RR3DRng rnd)
        {
            bool compact = H < 60;
            int above, below;

            if (opts != null && opts.Above.HasValue)
            {
                above = RR3DRng.Clamp(opts.Above.Value, 0, compact ? 3 : 4);
            }
            else if (biome == "mane")
            {
                if (archetype == "setback_tower") above = compact ? 3 : 4;
                else if (archetype == "rowhouses") above = compact ? rnd.Int(2, 3) : rnd.Int(2, 4);
                else above = compact ? rnd.Int(2, 3) : rnd.Int(3, 4);
            }
            else if (biome == "plant")
            {
                if (archetype == "sunken_foundry") above = 1;
                else if (archetype == "refinery_tower") above = compact ? 2 : 3;
                else above = 2;
            }
            else if (biome == "stable")
            {
                // 35% of Stable seeds include an open-sky surface entry hillock.
                above = rnd.Next() < 0.35 ? 1 : 0;
            }
            else
            {
                // 40% of Sewer seeds include a ruined surface street with manholes.
                above = rnd.Next() < 0.40 ? 1 : 0;
            }

            if (opts != null && opts.Below.HasValue)
            {
                below = RR3DRng.Clamp(opts.Below.Value, 0, compact ? 3 : 4);
            }
            else if (biome == "mane")
            {
                below = compact ? rnd.Int(0, 1) : rnd.Int(0, 2);
                if (archetype == "rowhouses" && !compact) below = rnd.Int(1, 2);
            }
            else if (biome == "plant")
            {
                if (archetype == "sunken_foundry") below = compact ? 2 : 3;
                else below = compact ? 1 : rnd.Int(1, 2);
            }
            else
            {
                below = compact
                    ? (above > 0 ? 3 : 4)
                    : (above > 0 ? rnd.Int(3, 4) : rnd.Int(4, 5));
            }

            // At least two playable storeys/levels, and they must fit inside H at >= 7 tiles each.
            if (above + below < 2)
            {
                if (biome == "mane") above = Math.Max(2, above);
                else below = Math.Max(2, below);
            }

            int maxLevels = Math.Max(2, (H - 8) / 7);
            while (above + below > maxLevels)
            {
                if (below > 1 && biome == "mane") below--;
                else if (above > 1 && biome != "mane") above--;
                else if (below > above) below--;
                else above--;
            }

            return (above, below);
        }

        public static RR3DDatums ComputeDatums(string biome, int H, int above, int below)
        {
            bool hasSky = above > 0;
            int skyTop = hasSky ? Math.Max(6, (int)Math.Round(H * (above >= 4 ? 0.12 : 0.15))) : 3;
            int bottomPad = (biome == "sewer" || biome == "plant") ? 3 : 2;
            int total = above + below;

            // A 2-tile street/surface slab between the above-ground block and the basement stack.
            int groundSlabExtra = (above > 0 && below > 0) ? 1 : 0;
            int usable = H - bottomPad - skyTop - groundSlabExtra;
            int storeyH = Math.Max(7, usable / total);

            var datums = new RR3DDatums
            {
                Above = above,
                Below = below,
                Total = total,
                HasSky = hasSky,
                SkyTop = skyTop,
                StoreyH = storeyH
            };

            int yCur = skyTop;
            for (int i = 0; i < above; i++)
            {
                int yc = yCur;
                int yf = (i == above - 1 && below == 0) ? (H - bottomPad) : (yc + storeyH);
                datums.Floors.Add(new RR3DFloor
                {
                    Idx = i,
                    YCeil = yc,
                    YFloor = yf,
                    IsAbove = true,
                    IsBasement = false,
                    IsGround = i == above - 1,
                    IsTopAbove = i == 0
                });
                yCur = yf;
            }

            int yGround = above > 0 ? datums.Floors[above - 1].YFloor : skyTop;
            datums.YGround = yGround;
            if (above > 0 && below > 0) yCur = yGround + 1; // 2-tile ground slab: yGround and yGround+1

            for (int j = 0; j < below; j++)
            {
                int bc = yCur;
                int bf = (j == below - 1) ? (H - bottomPad) : (bc + storeyH);
                datums.Floors.Add(new RR3DFloor
                {
                    Idx = above + j,
                    YCeil = bc,
                    YFloor = bf,
                    IsAbove = false,
                    IsBasement = true,
                    IsGround = above == 0 && j == 0,
                    IsTopAbove = false
                });
                yCur = bf;
            }

            return datums;
        }
    }
}
