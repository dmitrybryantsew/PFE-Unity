using System;
using System.Collections.Generic;

namespace PFE.Mods.RandomRooms.Core
{
    /// <summary>Diagnostics of a compound plan: how the canvas was cut into suites.</summary>
    public class CompoundInfo
    {
        public string layout = "compound";
        public int suitesX;
        public int suitesY;
        public int suites;
        public int suiteW;
        public int suiteH;
        public int largestRoom;
        public int smallestRoom;
        public int rooms;
        /// <summary>Suites whose demand solver refused the plan and fell back to a plain grid.</summary>
        public int fallbacks;
        /// <summary>Suites that needed a second layout before the demand solver would place them.</summary>
        public int retries;
        /// <summary>First refusal message, i.e. which layout and why. Diagnostics only.</summary>
        public string fallbackReason;
    }

    /// <summary>
    /// Cuts a large canvas into a lattice of "suites", each about the size of the authored 48x25
    /// interior, and partitions every suite with the ORIGINAL reference-scale demand set.
    ///
    /// <para><b>Why this exists.</b> The 48x25 canvas holds 46x23 = 1 058 interior tiles and the
    /// demand solver places 5-13 functional rooms in it, i.e. one room per ~100-200 tiles. Growing the
    /// canvas without growing the demand count makes every room proportionally larger: at 200x100 the
    /// same 5-13 rooms each own ~2 000 tiles, which is a hall, not a room. Multiplying the demand
    /// count instead (the old <c>areaScale</c> path) also multiplies the per-room size ceilings, so the
    /// solver is free to hand one demand a 90x98 rectangle. Both produce the same symptom: a handful of
    /// huge empty rooms.</para>
    ///
    /// <para><b>What it does instead.</b> Keep the room size fixed and multiply the number of rooms.
    /// The canvas is tiled with suites of ~46x23 (one wall column/row apart, so the existing
    /// <c>Adjacent()</c> contract — a two-tile gap between interiors — still holds), and each suite runs
    /// the unmodified demand solver with <c>areaScale = 1</c>. A 200x100 canvas becomes 4x4 = 16 suites
    /// of ~49x24, each holding 5-13 rooms of 10-25 x 5-8 tiles: roughly 130 rooms of the size the
    /// original mod builds, instead of 24 rooms of 880 tiles.</para>
    ///
    /// <para><b>What it does not change.</b> The 22 door sockets are still carved by the host at fixed
    /// absolute tile coordinates, so the outer contract (neighbour alignment) is untouched. Only the
    /// interior is re-planned. At 48x25 the lattice degenerates to one suite and the compound path is
    /// not used at all (see <see cref="IsUseful"/>), so the authored output is bit-identical.</para>
    /// </summary>
    public class RRCompoundPlan
    {
        /// <summary>The authored interior, in tiles. A suite is sized to this.</summary>
        public const int ReferenceInteriorW = 46;
        public const int ReferenceInteriorH = 23;

        /// <summary>
        /// Below this area ratio a compound plan would produce a 1x1 lattice — i.e. the same thing the
        /// single-canvas path already does — so the caller keeps the old path and its exact output.
        /// </summary>
        public const double MinAreaScale = 2.4;

        /// <summary>Smallest suite the demand solver can still satisfy (wings need 25 wide, storeys 11 tall).</summary>
        private const int MinSuiteW = 26;
        private const int MinSuiteH = 12;

        public PartitionInfo info;
        public List<PartitionRegion> masses = new();
        public CompoundInfo compound = new();

        private readonly Func<double> rnd;
        private int W = 48;
        private int H = 25;

        public RRCompoundPlan(Func<double> random)
        {
            rnd = random;
        }

        private int N(int a, int b)
        {
            return a + (int)(rnd() * (b - a + 1));
        }

        private string Pick(string[] a)
        {
            return a[(int)(rnd() * a.Length)];
        }

        /// <summary>True when the canvas is big enough that a suite lattice is a different plan.</summary>
        public static bool IsUseful(int width, int height)
        {
            double scale = (double)((width - 2) * (height - 2)) / (ReferenceInteriorW * (double)ReferenceInteriorH);
            return scale >= MinAreaScale && width >= 72 && height >= 40;
        }

        /// <summary>
        /// Build the compound volume list. <paramref name="theme"/> and <paramref name="form"/> are the
        /// land-wide identity; each suite may pick a sibling building form of the same theme so one
        /// canvas reads as several wings of one building rather than sixteen copies of one.
        /// </summary>
        public List<PartitionRegion> Build(string theme, string form, int[] ports, bool modern, int width, int height)
        {
            W = width;
            H = height;
            masses = new List<PartitionRegion>();

            int iw = W - 2;
            int ih = H - 2;

            // How many suites fit across/down when a suite is about the authored interior. The jitter
            // keeps the lattice from landing on the same 4x4 at every canvas and seed.
            int targetW = ReferenceInteriorW + N(-6, 6);
            int targetH = ReferenceInteriorH + N(-3, 3);
            int nx = Math.Max(1, (int)Math.Round((double)iw / (targetW + 1)));
            int ny = Math.Max(1, (int)Math.Round((double)ih / (targetH + 1)));

            // A suite narrower than the solver's minimum would fail every layout; fold it into the
            // neighbour instead of asking for something impossible.
            while (nx > 1 && iw / nx - 1 < MinSuiteW) nx--;
            while (ny > 1 && ih / ny - 1 < MinSuiteH) ny--;

            int suiteW = (iw - (nx - 1)) / nx;
            int suiteH = (ih - (ny - 1)) / ny;
            if (suiteW < MinSuiteW || suiteH < MinSuiteH)
            {
                // The canvas is too small for even one usable suite at this lattice; one suite absorbs
                // everything and the caller still gets a valid (if coarse) plan.
                nx = ny = 1;
                suiteW = iw;
                suiteH = ih;
            }

            compound = new CompoundInfo
            {
                suitesX = nx,
                suitesY = ny,
                suites = nx * ny,
                suiteW = suiteW,
                suiteH = suiteH
            };

            var volumes = new List<PartitionRegion>();
            int layoutVisits = 0;
            int largest = 0, smallest = int.MaxValue;

            // Build explicit suite boundaries so interior seam walls can nudge off active outer ports
            // instead of slicing through a port opening and dropping it.
            int[] seamXs = new int[nx + 1];
            seamXs[0] = 0;
            for (int sx = 1; sx < nx; sx++) seamXs[sx] = sx * (suiteW + 1);
            seamXs[nx] = W - 1;

            int[] seamYs = new int[ny + 1];
            seamYs[0] = 0;
            for (int sy = 1; sy < ny; sy++) seamYs[sy] = sy * (suiteH + 1);
            seamYs[ny] = H - 1;

            if (ports != null)
            {
                for (int sx = 1; sx < nx; sx++)
                {
                    seamXs[sx] = AvoidPortSeam(seamXs[sx], seamXs[sx - 1] + MinSuiteW, seamXs[sx + 1] - MinSuiteW, ports, verticalSeam: true);
                }
                for (int sy = 1; sy < ny; sy++)
                {
                    seamYs[sy] = AvoidPortSeam(seamYs[sy], seamYs[sy - 1] + MinSuiteH, seamYs[sy + 1] - MinSuiteH, ports, verticalSeam: false);
                }
            }

            for (int sy = 0; sy < ny; sy++)
            {
                for (int sx = 0; sx < nx; sx++)
                {
                    int x0 = seamXs[sx] + 1;
                    int x1 = seamXs[sx + 1] - 1;
                    int y0 = seamYs[sy] + 1;
                    int y1 = seamYs[sy + 1] - 1;

                    var box = new PartitionRegion { x0 = x0, top = y0, x1 = x1, floor = y1 };

                    // Ports only matter to a suite that actually touches the canvas edge they sit on;
                    // the solver's edge tests are written against absolute canvas coordinates, so
                    // filtering here is what keeps ValidatePorts from demanding a socket in a suite
                    // that does not own it.
                    int[] local = FilterPorts(ports, box);
                    string localForm = SuiteForm(theme, form, sx, sy, nx, ny);

                    var plan = new RRPartitionPlan(rnd);
                    List<PartitionRegion> part = null;
                    PartitionInfo suiteInfo = null;

                    // A suite is 2 rows shorter than the authored canvas. That is enough for the
                    // `wings` layout to exhaust its 36 trials (each 24-wide half must then stack four
                    // bands in 23 rows), and one refused suite must not cost the whole canvas its room
                    // granularity. Retry the two layouts that always fit before giving up on the
                    // demand solver — `sliced` is BSP and needs no minimum band, `storeys` is what the
                    // authored canvas uses most often.
                    string[] retries = { null, "sliced", "storeys" };
                    for (int attempt = 0; attempt < retries.Length && part == null; attempt++)
                    {
                        try
                        {
                            part = plan.BuildIn(box, theme, localForm, local, modern, W, H, out suiteInfo, retries[attempt]);
                        }
                        catch (InvalidOperationException ex)
                        {
                            if (compound.fallbackReason == null)
                            {
                                compound.fallbackReason = ex.Message + (retries[attempt] == null ? "" : " (" + retries[attempt] + ")");
                            }
                            suiteInfo = null;
                            compound.retries++;
                        }
                    }

                    if (part == null)
                    {
                        // Every layout refused this suite. A plain grid always fits and keeps the
                        // room-size promise, so the canvas still reads as a building.
                        part = GridFallback(box, theme, localForm, local);
                        suiteInfo = null;
                        compound.fallbacks++;
                    }

                    if (suiteInfo != null) layoutVisits += suiteInfo.visits;

                    foreach (var cell in part)
                    {
                        if (cell.role == "mass") masses.Add(cell);
                        else volumes.Add(cell);
                    }

                    foreach (var cell in part)
                    {
                        if (cell.role == "mass") continue;
                        int area = cell.Width * cell.Height;
                        if (area > largest) largest = area;
                        if (area < smallest) smallest = area;
                    }
                }
            }

            compound.rooms = volumes.Count;
            compound.largestRoom = largest;
            compound.smallestRoom = smallest == int.MaxValue ? 0 : smallest;

            info = new PartitionInfo
            {
                main = form,
                variant = "suite-lattice",
                layout = "compound",
                density = nx * ny >= 9 ? "dense" : "standard",
                requested = volumes.Count,
                count = volumes.Count,
                masses = masses.Count,
                visits = layoutVisits,
                retiled = 0,
                // A lattice is a building, not a corridor: extra doorways between rooms are what make
                // the far corner reachable from the port cluster instead of one long dead end.
                extra = 0.42
            };

            return volumes;
        }

        private int AvoidPortSeam(int seam, int minSeam, int maxSeam, int[] ports, bool verticalSeam)
        {
            if (minSeam > maxSeam) return seam;
            if (!HitsPort(seam, ports, verticalSeam)) return seam;
            for (int d = 1; d <= 5; d++)
            {
                if (seam + d <= maxSeam && !HitsPort(seam + d, ports, verticalSeam)) return seam + d;
                if (seam - d >= minSeam && !HitsPort(seam - d, ports, verticalSeam)) return seam - d;
            }
            return seam;
        }

        private bool HitsPort(int coord, int[] ports, bool verticalSeam)
        {
            for (int p = 0; p < 22 && p < ports.Length; p++)
            {
                if (ports[p] < 2) continue;
                bool pVert = RRPorts.Vertical(p);
                if (verticalSeam != pVert) continue;
                PortRect b = RRPorts.Rect(p, ports[p], W, H);
                if (verticalSeam)
                {
                    if (coord >= b.x0 - 1 && coord <= b.x1 + 1) return true;
                }
                else
                {
                    if (coord >= b.y0 - 1 && coord <= b.y1 + 1) return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Keep only the sockets whose opening lies inside <paramref name="box"/>.
        /// </summary>
        private int[] FilterPorts(int[] ports, PartitionRegion box)
        {
            if (ports == null) return RRPorts.Empty();
            int[] local = RRPorts.Empty();
            for (int p = 0; p < 22 && p < ports.Length; p++)
            {
                if (ports[p] < 2) continue;
                PortRect b = RRPorts.Rect(p, ports[p], W, H);
                if (RRPorts.Vertical(p))
                {
                    bool touchesEdge = (p >= 17 && box.top == 1) || (p < 11 && box.floor == H - 2);
                    if (touchesEdge && b.x0 >= box.x0 && b.x1 <= box.x1)
                    {
                        local[p] = ports[p];
                    }
                }
                else
                {
                    bool touchesEdge = (p >= 11 && box.x0 == 1) || (p < 6 && box.x1 == W - 2);
                    if (touchesEdge && b.y0 >= box.top && b.y1 <= box.floor)
                    {
                        local[p] = ports[p];
                    }
                }
            }
            return local;
        }

        /// <summary>
        /// Sibling building forms of the same theme. One canvas then reads as a compound: a production
        /// hall next to a storage wing next to offices, instead of sixteen identical suites.
        /// </summary>
        private string SuiteForm(string theme, string form, int sx, int sy, int nx, int ny)
        {
            // The top row keeps the requested form so a land's signature look is preserved where the
            // player enters (the port cluster is in the top-left corner of the canvas).
            if (sy == 0 && sx == 0) return form;

            string[] siblings;
            if (theme == "plant") siblings = new[] { "production", "storage_hall", "service_wing" };
            else if (theme == "stable") siblings = new[] { "quarters", "atrium_ring", "service_cluster" };
            else if (theme == "sewer") siblings = new[] { "canal_gallery", "pump_chain", "dry_tunnels", "cistern" };
            else
            {
                // mane's rooftop/street forms only make sense on the top row of a building; deeper
                // suites are interiors.
                siblings = sy == 0
                    ? new[] { "apartments", "offices", "commercial", "ruined", "rooftops", "street_links" }
                    : new[] { "apartments", "offices", "commercial", "ruined" };
            }

            // 55% keep the land form (coherence), 45% take a sibling (variety).
            if (rnd() < 0.55) return form;
            return Pick(siblings);
        }

        /// <summary>
        /// Last-resort suite plan: a jittered grid of rooms. Always fits, keeps the room-size promise
        /// (no cell larger than ~22x10), respects local boundary ports, and is only reached when the
        /// demand solver refuses a suite.
        /// </summary>
        private List<PartitionRegion> GridFallback(PartitionRegion box, string theme, string form, int[] localPorts)
        {
            var outList = new List<PartitionRegion>();
            int cols = Math.Max(2, box.Width / 18);
            int rows = Math.Max(2, box.Height / 7);
            var xs = new List<int> { box.x0 };
            for (int i = 1; i < cols; i++)
            {
                int split = box.x0 + i * (box.Width + 1) / cols;
                // Wall sits at split - 1; avoid slicing through vertical ports on this suite's edge.
                if (localPorts != null)
                {
                    int wallX = AvoidPortSeam(split - 1, box.x0 + 4, box.x1 - 4, localPorts, verticalSeam: true);
                    split = wallX + 1;
                }
                if (split > xs[xs.Count - 1] + 5 && split < box.x1 - 4) xs.Add(split);
            }
            xs.Add(box.x1 + 1);
            var ys = new List<int> { box.top };
            for (int i = 1; i < rows; i++)
            {
                int split = box.top + i * (box.Height + 1) / rows;
                if (localPorts != null)
                {
                    int wallY = AvoidPortSeam(split - 1, box.top + 3, box.floor - 3, localPorts, verticalSeam: false);
                    split = wallY + 1;
                }
                if (split > ys[ys.Count - 1] + 3 && split < box.floor - 2) ys.Add(split);
            }
            ys.Add(box.floor + 1);

            string[] roles = theme == "plant" ? new[] { "workshop", "store", "control", "service" } :
                (theme == "stable" ? new[] { "living", "office", "service", "kitchen" } :
                (theme == "sewer" ? new[] { "service", "store", "control" } :
                new[] { "living", "office", "store", "service" }));

            for (int r = 0; r < ys.Count - 1; r++)
            {
                for (int c = 0; c < xs.Count - 1; c++)
                {
                    int x0 = xs[c], x1 = xs[c + 1] - 2;
                    int y0 = ys[r], y1 = ys[r + 1] - 2;
                    if (x1 - x0 < 4 || y1 - y0 < 2) continue;
                    outList.Add(new PartitionRegion
                    {
                        x0 = x0,
                        top = y0,
                        x1 = x1,
                        floor = y1,
                        role = roles[(r * 3 + c) % roles.Length]
                    });
                }
            }

            if (outList.Count == 0)
            {
                outList.Add(new PartitionRegion { x0 = box.x0, top = box.top, x1 = box.x1, floor = box.floor, role = roles[0] });
            }
            return outList;
        }
    }
}
