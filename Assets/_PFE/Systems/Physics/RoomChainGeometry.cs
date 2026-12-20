using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.LowLevelPhysics2D;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;

// This namespace once declared its own `PhysicsBody : MonoBehaviour`, which shadowed the engine's
// Box2D body struct for every file in PFE.Systems.Physics. That class is gone, but the alias stays:
// `PhysicsBody` alone is ambiguous to a reader here, and the engine type is what this file means.
using Llp2dBody = UnityEngine.LowLevelPhysics2D.PhysicsBody;

namespace PFE.Systems.Physics
{
    /// <summary>
    /// Builds one room's tile silhouette into static <see cref="PhysicsChain"/> shapes in a
    /// <see cref="PhysicsWorld"/>.
    ///
    /// <para><b>Single-sourcing.</b> Reads tile semantics exclusively through
    /// <see cref="ITileQueryService"/> — never re-derives slope or platform interpretation from
    /// <see cref="RoomInstance"/> directly. Guide §1.2 point 5: a chain built here must not become
    /// a sixth drifting interpretation of the slope.</para>
    ///
    /// <para><b>Coordinate space is world, not room-local.</b> Tiles are addressed by room-local tile
    /// index, but the chains are emitted in world units, because <see cref="ITileQueryService"/> is a
    /// world-pixel seam and every consumer of this world will query it with world positions. The
    /// room's <see cref="ITileQueryService.OriginPixel"/> is therefore added to every emitted vertex.
    /// A room at land position (0,0) with no border has a zero origin, so this is invisible to tests
    /// built on one — which is why <c>Build_RoomAwayFromOrigin_ChainsAreInWorldSpace</c> exists.</para>
    ///
    /// <para><b>What counts as a surface: AS3 <c>phis == 1</c>, and nothing else.</b> A bullet's only
    /// tile test is <c>_loc3_.phis == 1 || _loc3_.phis == 2</c> against the cell it occupies
    /// (<c>weapon/Bullet.as:476</c>, with <c>_loc3_ = loc.getAbsTile(X, Y)</c>); <c>shelf</c>,
    /// <c>diagon</c> and <c>stair</c> are never consulted. So a <b>catwalk</b> (<c>shelf</c>), a
    /// <b>slope</b> (<c>diagon</c>) and a <b>ladder</b> (<c>stair</c>) must not block a projectile —
    /// and in the shipped form data every one of those forms carries <c>phis = 0</c>; only the 20
    /// <c>fForms</c> and one <c>oForm</c> are <c>phis = 1</c>. Those three flags describe how things
    /// <i>move</i>: <c>diagon</c> is the walkable ramp height (<c>Tile.getSurface</c> interpolates
    /// <c>phY1</c>), <c>shelf</c> is the one-way platform (<c>Box.as:1270</c>, <c>Unit.as:2578</c> —
    /// solid only once the body's bottom is below <c>phY1</c>), <c>stair</c> is climbable. This builder
    /// therefore emits <b>solid tiles only</b>, which is also exactly the set that blocks a bullet, so
    /// the sweep needs no per-surface filter. Emitting a catwalk or a slope as a surface made bullets
    /// stop in mid-air on catwalks and above slopes.</para>
    ///
    /// <para><b>Movement will need more than this.</b> One-way platform surfaces — decision L3 applies
    /// their behaviour in a pre-solve callback, which does require the surface to exist — and slope
    /// diagonals, which are not emitted at all because <see cref="TileQueryFlags.Slope"/> carries no
    /// orientation. Both belong to the stage that flips movement; adding them means adding a
    /// surface-kind tag here so the projectile sweep can go on ignoring them.</para>
    ///
    /// <para><b>Geometry is complete, not one-sided.</b> Every exposed surface is emitted in both
    /// directions: up-facing and down-facing horizontal runs, plus both vertical faces. A room whose
    /// ceilings were omitted would not be a mirror of the room, and the omission would only surface
    /// once Stage C attaches consumers.</para>
    ///
    /// <para><b>Chain minimum.</b> Box2D v3's <c>ChainGeometry</c> throws for fewer than 4
    /// vertices. Short runs are subdivided to 4 collinear vertices rather than downgraded to
    /// segment shapes — keeping every surface a genuine chain, which is the property that removes
    /// ghost collisions at seams.</para>
    ///
    /// <para><b>Open chains lose their end edges.</b> Box2D gives an open chain no collision on its
    /// first and final edge, so a run subdivided down to the four-vertex minimum would leave its end
    /// tiles inert — a single-tile surface would keep only its middle third, and a projectile would
    /// pass straight through the rest. Every run is therefore emitted with one extra vertex of
    /// lead-in and lead-out, which is where those two discarded edges land. See
    /// <see cref="EmitChain"/>; <c>Build_ShortRun_WholeSurfaceIsCollidableIncludingItsEnds</c> pins
    /// it.</para>
    /// </summary>
    public sealed class RoomChainGeometry
    {
        /// <summary>
        /// <c>ChainGeometry</c> throws <c>ArgumentOutOfRangeException</c> below this. Verified by
        /// running it — see <c>RoomChainBuilder.AddRun</c>.
        /// </summary>
        private const int MinimumChainVertices = 4;

        /// <summary>100 px = 1 Unity unit. AS3 is authored in pixels; a world is in units.</summary>
        private const float PixelToUnit = 0.01f;

        /// <summary>
        /// Tiles are authored in pixels; this is the only tile-size constant. Not multiplied up into
        /// a unit form here: every coordinate in this file is converted through pixels so that the
        /// room-origin step in <see cref="EmitChain"/> cannot be skipped by accident.
        /// </summary>
        private const float TileSizePx = TileQueryConstants.TileSize;

        private readonly ITileQueryService _query;
        private readonly PhysicsWorld _world;
        private readonly Llp2dBody _staticBody;

        /// <summary>
        /// The chains this builder owns, so a rebuild can destroy exactly what it created.
        ///
        /// <para>Chains cannot be enumerated-and-destroyed through <c>PhysicsBody.GetShapes</c>:
        /// that call returns a <c>NativeArray</c> needing disposal, and
        /// <c>PhysicsShape.Destroy</c> explicitly refuses chain segments ("Shapes of type Chain
        /// cannot be destroyed here, they must be destroyed by their owning chain"). The supported
        /// route is <c>PhysicsChain.Destroy(int)</c>, so the handles are kept here.</para>
        /// </summary>
        private readonly List<PhysicsChain> _chains = new List<PhysicsChain>();

        /// <summary>
        /// The world-unit vertices of each emitted chain, parallel to <see cref="_chains"/> by index.
        ///
        /// <para><b>Recorded at emission, from the same array handed to Box2D.</b> That is the whole
        /// point: a debug view built by re-deriving the silhouette would be a <i>second</i>
        /// interpretation of the tile semantics, and the first one is already the thing under
        /// suspicion whenever a projectile behaves oddly. These are the bytes Box2D received,
        /// lead-in and lead-out included, so what the overlay draws is what the sweep can hit.</para>
        ///
        /// <para>Held rather than read back from the engine: <c>PhysicsChain</c> offers no
        /// point-enumeration route that does not need a <c>NativeArray</c> to be disposed, and the
        /// geometry is already in managed memory at this point.</para>
        /// </summary>
        private readonly List<Vector2[]> _chainPoints = new List<Vector2[]>();

        /// <summary>
        /// The strip identity of each emitted chain, parallel to <see cref="_chains"/> by index.
        /// An incremental rebuild destroys only the chains whose strip key is affected by a
        /// mutated tile region, so every chain must remember which row or column produced it.
        /// </summary>
        private readonly List<ChainStripKey> _chainKeys = new List<ChainStripKey>();

        /// <summary>
        /// Reusable per-strip scratch for <see cref="BuildHorizontalRuns"/>,
        /// <see cref="BuildVerticalRuns"/> and <see cref="RebuildRegion"/>, so a build or rebuild
        /// does not allocate a fresh list per row or column.
        /// </summary>
        private readonly List<ChainRun> _scratchRuns = new List<ChainRun>();

        /// <summary>
        /// The emitted chain vertices, in world units. Empty until <see cref="Build"/> has run, and
        /// emptied by <see cref="Destroy"/>. Read-only to callers; the arrays are owned by this
        /// builder and must not be mutated.
        /// </summary>
        public IReadOnlyList<Vector2[]> ChainPoints => _chainPoints;

        /// <summary>
        /// World-unit AABB of each chain, parallel to <see cref="_chains"/> by index.
        ///
        /// <para>This exists to keep <see cref="TrySweep"/> affordable. <c>PhysicsChain.CastShape</c>
        /// is narrow-phase only — it has no broadphase of its own — so testing every chain of the
        /// room on every projectile tick would be O(chains × segments) per projectile. A projectile
        /// sweep touches one or two runs, so the AABB rejects the rest in a couple of comparisons.
        /// The bounds are recorded at emission time from the actual emitted points (including the
        /// lead-in/lead-out), so they cannot drift from the geometry.</para>
        /// </summary>
        private readonly List<Rect> _chainBoundsUnits = new List<Rect>();

        /// <summary>Number of chains emitted by the last <see cref="Build"/>.</summary>
        public int ChainCount { get; private set; }

        /// <summary>Total vertices across all chains emitted by the last <see cref="Build"/>.</summary>
        public int PointCount { get; private set; }

        /// <summary>
        /// Number of chains destroyed by the most recent <see cref="RebuildRegion"/> call, reset to
        /// zero by <see cref="DestroyExistingChains"/> (and therefore by <see cref="Build"/> and
        /// <see cref="Destroy"/>). Tests use it to prove an incremental rebuild left unaffected
        /// strips alive rather than recreating the whole room.
        /// </summary>
        public int LastRebuildDestroyedChainCount { get; private set; }

        public RoomChainGeometry(ITileQueryService query, PhysicsWorld world)
        {
            _query = query ?? throw new System.ArgumentNullException(nameof(query));
            if (!world.isValid)
                throw new System.ArgumentException("World must be valid", nameof(world));

            _world = world;

            // Cached here rather than derived per query: both come from the same OriginPixel the
            // chains are emitted with, so caching them cannot drift from the geometry, and a caller
            // that needs "which room is this point in" must not pay a room lookup per projectile tick.
            RoomInstance room = query.Room;
            Vector2 originPx = query.OriginPixel;
            WorldBoundsPx = new Rect(
                originPx.x, originPx.y,
                (room != null ? room.width : 0) * TileSizePx,
                (room != null ? room.height : 0) * TileSizePx);

            PhysicsBodyDefinition def = PhysicsBodyDefinition.defaultDefinition;
            def.type = Llp2dBody.BodyType.Static;
            def.position = Vector2.zero;
            def.rotation = PhysicsRotate.identity;
            // Static geometry must not be dragged down by the world's gravity when a consumer
            // later switches the body's type or the world is reconfigured. Explicit, not implied.
            def.gravityScale = 0f;

            _staticBody = world.CreateBody(def);
        }

        /// <summary>The static body that owns all chains for this room.</summary>
        public Llp2dBody StaticBody => _staticBody;

        /// <summary>
        /// The tile-query seam this room's geometry was built from, so a consumer that needs the
        /// room's <i>tile</i> semantics (rather than its chain silhouette) can reach the same single
        /// definition of them. See <see cref="IPhysicsWorldService.TryGetRoomTileQueryAt"/> for why a
        /// thrown object needs this rather than <see cref="TrySweep"/>.
        ///
        /// <para>Lifetime is the geometry's: created per room activation, dead on
        /// <see cref="Destroy"/>. Do not cache past that.</para>
        /// </summary>
        public ITileQueryService Query => _query;

        /// <summary>
        /// The room's world-pixel bounds — room-local <c>[0, width*TileSize] × [0, height*TileSize]</c>
        /// translated by <see cref="ITileQueryService.OriginPixel"/>, i.e. exactly the region
        /// <see cref="ITileQueryService.Classify"/> will answer for.
        ///
        /// <para>This is the port's stand-in for AS3 <c>loc.limX</c>/<c>loc.limY</c>
        /// (<c>Location.as:267-268</c>, <c>spaceX * Tile.tileX</c>), which is what a thrown object is
        /// removed against when it leaves the room.</para>
        /// </summary>
        public Rect WorldBoundsPx { get; }

        /// <summary>
        /// Build all chains for the room. Destroys any previously built chains on this body first,
        /// so calling it twice rebuilds rather than accumulates.
        /// </summary>
        public void Build()
        {
            RoomInstance room = _query.Room;
            if (room == null || room.tiles == null) return;

            DestroyExistingChains();

            ChainCount = 0;
            PointCount = 0;

            // Horizontal surfaces, both directions: what things stand on, and what they hit
            // jumping upward.
            BuildHorizontalRuns(room, facingUp: true);
            BuildHorizontalRuns(room, facingUp: false);

            // Vertical faces: exposed left and right sides of solid tiles.
            BuildVerticalRuns(room, leftSide: true);
            BuildVerticalRuns(room, leftSide: false);
        }

        /// <summary>
        /// Releases every chain this builder owns, so a rebuild cannot silently double the room's
        /// shape count. Uses <see cref="PhysicsChain.Destroy"/>, the only route that works for
        /// chain segments.
        /// </summary>
        private void DestroyExistingChains()
        {
            for (int i = 0; i < _chains.Count; i++)
            {
                PhysicsChain chain = _chains[i];
                if (chain.isValid)
                {
                    // 0: the owner key. These chains are never SetOwner'd, so the parameter is
                    // unused — same convention as Llp2d.DestroyWorld.
                    chain.Destroy(0);
                }
            }

            _chains.Clear();
            _chainBoundsUnits.Clear();
            _chainPoints.Clear();
            _chainKeys.Clear();
            LastRebuildDestroyedChainCount = 0;
        }

        /// <summary>
        /// Releases this room's chains and its static body. Called on room deactivation.
        /// Idempotent: safe to call twice.
        /// </summary>
        public void Destroy()
        {
            DestroyExistingChains();

            if (_staticBody.isValid)
            {
                // Also releases any attached shapes/joints, per PhysicsBody.Destroy's contract.
                _staticBody.Destroy(0);
            }
        }

        // ── Horizontal runs (up-facing and down-facing) ──────────────────────────────────────

        private void BuildHorizontalRuns(RoomInstance room, bool facingUp)
        {
            for (int y = 0; y < room.height; y++)
            {
                EmitHorizontalStrip(room, y, facingUp);
            }
        }

        // ── Vertical runs (left and right faces) ─────────────────────────────────────────────

        private void BuildVerticalRuns(RoomInstance room, bool leftSide)
        {
            for (int x = 0; x < room.width; x++)
            {
                EmitVerticalStrip(room, x, leftSide);
            }
        }

        /// <summary>
        /// Re-emits one horizontal band row into <see cref="_scratchRuns"/> and tags every emitted
        /// chain with its <see cref="ChainStripKey"/>. Shared by the full build and the incremental
        /// rebuild so both traverse the exact same per-strip rule.
        /// </summary>
        private void EmitHorizontalStrip(RoomInstance room, int y, bool facingUp)
        {
            _scratchRuns.Clear();
            RoomChainRunRules.BuildHorizontalRunsForRow(
                room.width, room.height, y, IsSolidAt, HeightScaleAt, facingUp, _scratchRuns);

            ChainBand band = facingUp ? ChainBand.HorizontalUp : ChainBand.HorizontalDown;
            EmitRuns(new ChainStripKey(band, y));
        }

        /// <summary>
        /// Re-emits one vertical band column into <see cref="_scratchRuns"/> and tags every emitted
        /// chain with its <see cref="ChainStripKey"/>.
        /// </summary>
        private void EmitVerticalStrip(RoomInstance room, int x, bool leftSide)
        {
            _scratchRuns.Clear();
            RoomChainRunRules.BuildVerticalRunsForColumn(
                room.width, room.height, x, IsSolidAt, HeightScaleAt, leftSide, _scratchRuns);

            ChainBand band = leftSide ? ChainBand.VerticalLeft : ChainBand.VerticalRight;
            EmitRuns(new ChainStripKey(band, x));
        }

        private void EmitRuns(ChainStripKey key)
        {
            for (int i = 0; i < _scratchRuns.Count; i++)
            {
                ChainRun run = _scratchRuns[i];
                EmitChain(key, run.X0, run.Y0, run.X1, run.Y1);
            }
        }

        /// <summary>
        /// Rebuilds only the chain strips that can be affected by a mutation inside
        /// <paramref name="tileRegion"/>.
        ///
        /// <para><b>Why strips.</b> Each horizontal run belongs to one row and each vertical run to
        /// one column; a tile mutation can only change runs on rows/columns that read a mutated tile
        /// or one of its direct neighbours. <see cref="RoomChainRunRules.ComputeAffectedStrips"/>
        /// computes that exact dependency set, so every chain on an unaffected strip is left in
        /// place (still owned by the same Box2D handles) and only the affected strips are destroyed
        /// and re-emitted. Destroying one tile costs O(affected strips), not O(room).</para>
        ///
        /// <para><b>Invariant.</b> Because the affected strips are re-emitted through the same
        /// per-row/per-column helpers as <see cref="Build"/>, the chain/point/shape counts and the
        /// multiset of chains after this call are identical to a fresh build of the mutated
        /// grid.</para>
        /// </summary>
        public void RebuildRegion(RectInt tileRegion)
        {
            RoomInstance room = _query.Room;
            if (room == null || room.tiles == null) return;

            AffectedStripRanges affected = RoomChainRunRules.ComputeAffectedStrips(
                room.width, room.height, tileRegion);

            if (affected.IsEmpty)
            {
                LastRebuildDestroyedChainCount = 0;
                return;
            }

            // In-place write-cursor compaction: destroy affected chains, keep survivors in their
            // original relative order, and trim the parallel lists once at the end.
            int destroyedCount = 0;
            int write = 0;
            for (int i = 0; i < _chains.Count; i++)
            {
                if (affected.Contains(_chainKeys[i]))
                {
                    PhysicsChain chain = _chains[i];
                    if (chain.isValid)
                    {
                        chain.Destroy(0);
                    }

                    ChainCount -= 1;
                    PointCount -= _chainPoints[i].Length;
                    destroyedCount++;
                    continue;
                }

                if (write != i)
                {
                    _chains[write] = _chains[i];
                    _chainBoundsUnits[write] = _chainBoundsUnits[i];
                    _chainPoints[write] = _chainPoints[i];
                    _chainKeys[write] = _chainKeys[i];
                }
                write++;
            }

            int removed = _chains.Count - write;
            if (removed > 0)
            {
                _chains.RemoveRange(write, removed);
                _chainBoundsUnits.RemoveRange(write, removed);
                _chainPoints.RemoveRange(write, removed);
                _chainKeys.RemoveRange(write, removed);
            }

            LastRebuildDestroyedChainCount = destroyedCount;

            // HorizontalUp / HorizontalDown strips.
            for (int y = affected.UpMin; y <= affected.UpMax; y++)
                EmitHorizontalStrip(room, y, facingUp: true);
            for (int y = affected.DownMin; y <= affected.DownMax; y++)
                EmitHorizontalStrip(room, y, facingUp: false);

            // VerticalLeft / VerticalRight strips.
            for (int x = affected.LeftMin; x <= affected.LeftMax; x++)
                EmitVerticalStrip(room, x, leftSide: true);
            for (int x = affected.RightMin; x <= affected.RightMax; x++)
                EmitVerticalStrip(room, x, leftSide: false);
        }

        // ── Emission ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Emits one chain for a straight run between two tile-grid points, subdividing to the
        /// four-vertex minimum that <c>ChainGeometry</c> requires and then extending the run by one
        /// subdivision step at each end.
        ///
        /// <para><b>Why the extension is mandatory, not cosmetic.</b> Box2D discards the end edges of
        /// an open chain: <i>"An open chain has no collision on the first and final edge"</i>
        /// (shipped XML docs, <c>PhysicsChain</c>). Emitting the surface alone therefore makes its two
        /// end tiles inert — a four-vertex run keeps only its middle edge, and a single-tile run
        /// keeps nothing but the middle third of that tile. The lead-in and lead-out emitted here are
        /// exactly the two edges Box2D throws away, so every edge of the <i>intended</i> surface ends
        /// up live. They cost two vertices and add no collision.</para>
        /// </summary>
        private void EmitChain(ChainStripKey key, float tileX0, float tileY0, float tileX1, float tileY1)
        {
            // Room-local tiles -> world pixels -> world units. The origin step is NOT optional:
            // ITileQueryService is a WORLD-PIXEL seam (see its "COORDINATE SPACE" note and
            // OriginPixel), so omitting it displaces the whole mirror of every room except the one
            // at land position (0,0) by landPosition * ROOM_SIZE — one full room width per land
            // step. That is invisible to any test built on an origin room, which is exactly how it
            // survived the whole Stage B0/B1 suite.
            Vector2 originPx = _query.OriginPixel;

            float x0 = (tileX0 * TileSizePx + originPx.x) * PixelToUnit;
            float y0 = (tileY0 * TileSizePx + originPx.y) * PixelToUnit;
            float x1 = (tileX1 * TileSizePx + originPx.x) * PixelToUnit;
            float y1 = (tileY1 * TileSizePx + originPx.y) * PixelToUnit;

            // One vertex per tile boundary crossed, then padded to the minimum. Degenerate runs
            // (a zero-length span, which the run scanner cannot currently produce) collapse to a
            // single vertex; `steps` is forced non-zero so the division below is safe.
            int steps = Mathf.Max(
                Mathf.RoundToInt(Mathf.Max(Mathf.Abs(tileX1 - tileX0), Mathf.Abs(tileY1 - tileY0))),
                MinimumChainVertices - 1);

            // One subdivision step, which doubles as the lead-in/lead-out length. Even the shortest
            // run spaces vertices by 1/3 tile = 0.133 units, far above PhysicsWorld.linearSlop
            // (0.005), which is the only spacing constraint Box2D imposes.
            var step = new Vector2((x1 - x0) / steps, (y1 - y0) / steps);

            // steps + 3 vertices: one lead-in before the surface, the surface's own steps + 1, and
            // one lead-out after it. Index 0 therefore sits one step *before* (x0, y0) and the last
            // index one step *after* (x1, y1) — so the surface spans indices 1..steps+1 and its
            // edges are the interior ones.
            var points = new Vector2[steps + 3];
            for (int i = 0; i < points.Length; i++)
            {
                points[i] = new Vector2(x0, y0) + step * (i - 1);
            }

            PhysicsChainDefinition def = PhysicsChainDefinition.defaultDefinition;
            def.isLoop = false;

            ChainGeometry geom = new ChainGeometry(new System.ReadOnlySpan<Vector2>(points));
            PhysicsChain chain = _staticBody.CreateChain(geom, def);

            // A rejected chain (degenerate geometry, world at its shape cap) must not be counted,
            // and must not enter the destroy list — Destroy on an invalid handle is not harmless.
            if (!chain.isValid)
            {
                return;
            }

            // AABB of the points actually handed to Box2D — lead-in and lead-out included, so the
            // bounds can never be narrower than the geometry they describe. TrySweep rejects
            // non-candidate chains with this before paying for a narrow-phase cast.
            float minX = points[0].x, maxX = points[0].x;
            float minY = points[0].y, maxY = points[0].y;
            for (int i = 1; i < points.Length; i++)
            {
                Vector2 p = points[i];
                if (p.x < minX) minX = p.x;
                if (p.x > maxX) maxX = p.x;
                if (p.y < minY) minY = p.y;
                if (p.y > maxY) maxY = p.y;
            }

            _chains.Add(chain);
            _chainBoundsUnits.Add(Rect.MinMaxRect(minX, minY, maxX, maxY));
            // The same array that was handed to ChainGeometry. Recorded only for a chain Box2D
            // accepted, so the debug view and the destroy list stay parallel by index.
            _chainPoints.Add(points);
            _chainKeys.Add(key);
            ChainCount++;
            PointCount += points.Length;
        }

        // ── Swept query (Stage C) ────────────────────────────────────────────────────────────

        /// <summary>
        /// Sweeps the projectile's shape through this room's chains and reports the nearest contact.
        ///
        /// <para><b>Why a sweep and not an overlap.</b> A chain is a <i>zero-thickness</i> surface, so
        /// a projectile overlaps it only while its shape straddles the line. AS3 bullets move up to
        /// 500 px/frame, far wider than that window, so an end-of-step overlap test would tunnel
        /// straight through walls. The sweep is the projectile's CCD, and it is the whole reason this
        /// query exists rather than reusing <c>TestOverlapGeometry</c> the way the B1 harness does.</para>
        ///
        /// <para><b>Why a capsule and not a box.</b> The projectile's collider is a
        /// <c>CapsuleCollider2D</c> of 0.93 x 0.06 units with a horizontal axis
        /// (<c>ProjectileTemplateSpec.ColliderSize</c>; it used to be serialised on a prefab), and the
        /// projectile rotates to face its travel direction. So the hitbox is a <i>needle pointing where it
        /// flies</i>, whose leading tip is ~46 px ahead of the transform centre — not a dot. Treating
        /// it as a small box at the centre would let every bullet bury itself half a tile into a wall
        /// before registering the hit. Passing <paramref name="facing"/> is what keeps the leading tip
        /// leading.</para>
        ///
        /// <para><b>A square size is a circle, and must be built as one.</b> A capsule's straight
        /// section is its length less the two hemispherical caps, so a size whose length equals its
        /// thickness collapses that section to zero — and the engine <i>rejects</i> the resulting
        /// degenerate capsule rather than tolerating it. <c>PhysicsShape.ShapeProxy</c> throws
        /// <c>ArgumentException "Capsule Geometry is not valid"</c> for coincident centres. The shape
        /// is therefore built as a <c>CircleGeometry</c> in exactly that case. This is not
        /// hypothetical: <c>Llp2dStageCSweepTests</c> caught it, because the B1 size class it reuses
        /// (8x8 px) makes the section exactly zero, so every one of those scenarios threw instead of
        /// sweeping — and a square-ish projectile would have done the same in production.</para>
        ///
        /// <para><b>Initially-touching is handled explicitly.</b> The shipped docs for
        /// <c>PhysicsChain.CastShape</c> say <i>"Initially touching shapes are treated as a miss. You
        /// should check for overlap first if initial overlap is required."</i> Without that check a
        /// projectile spawned with its capsule already straddling a surface — muzzle inside a wall —
        /// would sweep clean through it.</para>
        ///
        /// <para><b>Cost.</b> Narrow-phase only, so the per-chain AABB recorded at emission time
        /// rejects non-candidates first. A typical sweep pays for one or two casts, not one per
        /// chain in the room.</para>
        /// </summary>
        /// <param name="fromPx">Shape centre at the start of the move, world pixels.</param>
        /// <param name="deltaPx">Translation over this step, world pixels.</param>
        /// <param name="sizePx">Shape (length, thickness) in pixels — length along
        /// <paramref name="facing"/>, thickness across it. Mirrors the prefab collider's size. A
        /// thickness equal to the length yields a circle; see the note above. Zero thickness has no
        /// geometry to sweep and is refused.</param>
        /// <param name="facing">Unit direction of the shape's long axis, normally the travel
        /// direction. Falls back to +X if degenerate, which only affects a zero-velocity query.</param>
        /// <param name="contactPointPx">Contact point in world pixels. Equals <paramref name="fromPx"/>
        /// when the report comes from an initial overlap, since no sweep fraction exists then.</param>
        /// <param name="contactNormal">Surface normal, unit-length, or zero for an initial overlap —
        /// <c>CastResult</c> documents the normal as degenerate in exactly that case.</param>
        /// <returns>True if the shape is already touching, or would touch during the move.</returns>
        /// <exception cref="System.ArgumentOutOfRangeException">If <paramref name="sizePx"/> has zero
        /// thickness, which cannot be swept.</exception>
        public bool TrySweep(Vector2 fromPx, Vector2 deltaPx, Vector2 sizePx, Vector2 facing,
                             out Vector2 contactPointPx, out Vector2 contactNormal)
        {
            contactPointPx = default;
            contactNormal  = default;

            if (_chains.Count == 0) return false;

            Vector2 fromUnits  = fromPx * PixelToUnit;
            Vector2 deltaUnits = deltaPx * PixelToUnit;
            Vector2 axis       = facing.sqrMagnitude > 0f ? facing.normalized : Vector2.right;

            float lengthUnits = sizePx.x * PixelToUnit;
            float radiusUnits = sizePx.y * PixelToUnit * 0.5f;

            // A shape with no thickness has no volume to sweep, and both the capsule and the circle
            // below would be rejected by the engine anyway — so this guard does not add a failure
            // mode, it only replaces a cryptic engine ArgumentException with one that names the cause.
            // Throwing is deliberate: reporting "no contact" would make bullets pass through walls,
            // the exact silent failure this seam exists to prevent.
            if (radiusUnits <= 0f)
            {
                throw new System.ArgumentOutOfRangeException(
                    nameof(sizePx),
                    $"Sweep size {sizePx} px has zero thickness, so it has no geometry to sweep.");
            }

            // A capsule's straight section is its total length less the two hemispherical caps.
            float halfSegment = Mathf.Max(0f, (lengthUnits - radiusUnits * 2f) * 0.5f);

            // When that section collapses to nothing the shape IS a circle, and the degenerate
            // capsule is REJECTED by the engine, not tolerated: PhysicsShape.ShapeProxy throws
            // "Capsule Geometry is not valid" for coincident centres. Built as a circle instead.
            // Both branches are chosen together so the overlap test and the cast cannot end up
            // holding different shapes.
            //
            // This also covers thickness > length, where the (length, thickness) pair is not
            // well-formed and Mathf.Max clamps the section to zero: the shape is then swept as a
            // circle of radius thickness/2. That is the larger reading of the two, so it errs toward
            // registering a contact rather than tunnelling through one.
            bool isCircle = halfSegment <= 0f;

            CapsuleGeometry capsule = default;
            CircleGeometry circle = default;

            if (isCircle)
            {
                circle = CircleGeometry.Create(radiusUnits, fromUnits);
            }
            else
            {
                capsule = CapsuleGeometry.Create(
                    fromUnits - axis * halfSegment,
                    fromUnits + axis * halfSegment,
                    radiusUnits);
            }

            // How far the shape reaches from its centre along any axis. Expanding both end poses
            // by this gives a conservative swept AABB — it may admit a few extra candidates, which
            // the narrow-phase cast then rejects. Cheap and, crucially, never too small. For the
            // circle case halfSegment is zero, so this correctly reduces to just the radius.
            float reach = halfSegment + radiusUnits;

            var filter = new PhysicsQuery.QueryFilter();

            // Scoped to THIS room's static body: one PhysicsWorld serves the whole active room set
            // (decision L1), and TestOverlapGeometry answers for the entire world. Checking
            // NearOwnGeometry first skips the Box2D overlap query whenever the projectile is clear
            // of this room's chains, and matching hit.shape.body against _staticBody ensures another
            // mirrored room's geometry can never cause a false initial overlap here.
            if (NearOwnGeometry(fromUnits, reach)
                && OverlapsOwnGeometry(isCircle, circle, capsule, filter))
            {
                contactPointPx = fromPx;
                contactNormal  = Vector2.zero;
                return true;
            }

            if (deltaUnits == Vector2.zero) return false;

            Vector2 toUnits = fromUnits + deltaUnits;
            var swept = Rect.MinMaxRect(
                Mathf.Min(fromUnits.x, toUnits.x) - reach,
                Mathf.Min(fromUnits.y, toUnits.y) - reach,
                Mathf.Max(fromUnits.x, toUnits.x) + reach,
                Mathf.Max(fromUnits.y, toUnits.y) + reach);

            var castInput = isCircle
                ? new PhysicsQuery.CastShapeInput(circle, deltaUnits)
                : new PhysicsQuery.CastShapeInput(capsule, deltaUnits);

            // Set explicitly rather than inherited from the constructor's default. The shipped docs
            // describe this field only as "typically 1", and this suite already carries a live
            // example of an unverified default being wrong (PhysicsQuery.QueryFilter: a
            // default-initialised one matches nothing, where `new QueryFilter()` hits everything).
            // A zero here would make every cast report a miss — silently, and only at runtime.
            castInput.maxFraction = 1f;

            // NOTE: CastShapeInput.canEncroach is the shipped flag for "an initially-touching shape
            // should count". It is deliberately NOT used: its initial-overlap output is documented
            // only as "normal zero, fraction zero", which does not say what `point` holds, and the
            // explicit overlap branch above is built on OverlapGeometry — scoped to _staticBody so
            // multi-room worlds cannot cross-contaminate.

            bool found = false;
            float bestFraction = float.MaxValue;

            for (int i = 0; i < _chains.Count; i++)
            {
                if (!_chainBoundsUnits[i].Overlaps(swept)) continue;

                PhysicsChain chain = _chains[i];
                if (!chain.isValid) continue;

                // The out parameter is the chain segment that was found; the projectile does not need
                // its identity (the contact point is what resolves the tile), so it is discarded.
                PhysicsQuery.CastResult cast = chain.CastShape(castInput, out PhysicsShape _);
                if (!cast.hit) continue;
                if (cast.fraction > bestFraction) continue;

                bestFraction   = cast.fraction;
                contactPointPx = cast.point * (1f / PixelToUnit);
                contactNormal  = cast.normal;
                found          = true;
            }

            return found;
        }

        /// <summary>
        /// True if the initial projectile shape overlaps a chain segment owned by THIS room's
        /// <see cref="_staticBody"/> (ignoring shapes belonging to any other mirrored room).
        /// </summary>
        private bool OverlapsOwnGeometry(
            bool isCircle,
            CircleGeometry circle,
            CapsuleGeometry capsule,
            PhysicsQuery.QueryFilter filter)
        {
            if (!_staticBody.isValid) return false;

            using var hits = isCircle
                ? _world.OverlapGeometry(circle, filter, Allocator.Temp)
                : _world.OverlapGeometry(capsule, filter, Allocator.Temp);

            for (int i = 0; i < hits.Length; i++)
            {
                PhysicsQuery.WorldOverlapResult hit = hits[i];
                if (hit.isValid && hit.shape.isValid && hit.shape.body.Equals(_staticBody))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>True if any chain's recorded AABB lies within <paramref name="reach"/> of a point.</summary>
        private bool NearOwnGeometry(Vector2 centreUnits, float reach)
        {
            var probe = Rect.MinMaxRect(
                centreUnits.x - reach, centreUnits.y - reach,
                centreUnits.x + reach, centreUnits.y + reach);

            for (int i = 0; i < _chainBoundsUnits.Count; i++)
            {
                if (_chainBoundsUnits[i].Overlaps(probe)) return true;
            }
            return false;
        }

        // ── Single-sourcing predicate ────────────────────────────────────────────────────────

        /// <summary>
        /// Whether tile (x,y) is a surface this builder emits — equivalently, whether it blocks a
        /// projectile.
        ///
        /// <para>Goes through <see cref="ITileQueryService.Classify"/> rather than reinterpreting
        /// <c>TileData.physicsType</c>, so the seam stays the single definition of tile semantics.
        /// Accepts <see cref="TileQueryFlags.Solid"/> <b>only</b>. Deliberately not
        /// <see cref="TileQueryFlags.Platform"/> or <see cref="TileQueryFlags.Slope"/>: AS3 blocks a
        /// bullet on <c>phis == 1</c> alone (<c>weapon/Bullet.as:476</c>, whose <c>phis == 2</c> arm
        /// only fires for the round's spawn cell), and a catwalk, a slope and a ladder all carry
        /// <c>phis = 0</c>. Accepting them here made bullets stop in mid-air on catwalks and above
        /// slopes.</para>
        ///
        /// <para><b>And not a level-2 solid.</b> A closed <c>grate</c> is <c>phis == 2</c>, which the
        /// port decodes to <c>Wall</c> plus <see cref="TileData.levelTwoSolid"/>; it classifies as
        /// <see cref="SurfaceKind.LevelTwoSolid"/>, not <see cref="SurfaceKind.Solid"/>, so this
        /// predicate rejects it and no chain face is emitted there. Emitting one is exactly the bug
        /// this exclusion fixes — a bullet stopped dead on a grate the oracle lets it through.</para>
        ///
        /// <para><b>This is one of exactly two places a bullet asks "is this tile in my way".</b> The
        /// other is <c>Projectile.OnTriggerEnter2D</c>, which is the legacy per-tile path. Both resolve
        /// to the same set of tiles — <see cref="PFE.Systems.Map.TileQuery.ProjectileOcclusionRule"/>
        /// is that shared rule, stated once and asserted directly — because the two paths must agree or
        /// the rollback flag would change gameplay rather than only the implementation. The
        /// implementation here stays on <c>Classify</c> rather than calling the shared predicate
        /// directly, so the geometry continues to come through the tile-query seam; the two are pinned
        /// to each other by <c>ProjectileOcclusionRuleTests</c>.</para>
        ///
        /// <para><b>Not <c>TileData.IsSolid()</c>.</b> That helper is <c>physicsType &gt;= Wall</c>,
        /// so it includes <c>Platform</c> and <c>Stair</c> — it answers "does this block
        /// <i>movement</i>", which is a different question. Accepting those here is how bullets came to
        /// stop in mid-air on catwalks and above slopes.</para>
        ///
        /// <para>Note this is also the exposure predicate — a surface is emitted where a solid tile
        /// meets a non-solid one — so a solid block whose neighbour is a catwalk or a slope still gets
        /// its face emitted, and a bullet entering the solid cell is stopped exactly as AS3 stops it.
        /// Filtering the sweep instead, while leaving exposure on the wider predicate, would have left
        /// those faces missing and let bullets through the solid tile behind them.</para>
        /// </summary>
        private bool IsSolidAt(int x, int y)
        {
            if (x < 0 || y < 0) return false;

            RoomInstance room = _query.Room;
            if (room == null || room.tiles == null) return false;
            if (x >= room.width || y >= room.height) return false;

            // Read through the seam's surface classification rather than the flag mask, so the
            // geometry and any per-consumer predicate share one definition of "what kind is this
            // cell". The answer is identical — Solid is exactly `physicsType == Wall`, which is what
            // `(Classify(x,y) & TileQueryFlags.Solid) != 0` already meant — but it is now stated in
            // the AS3 vocabulary the rest of this file's notes use, and it is the same value a
            // non-solid consumer would read (see SurfaceKind).
            return _query.ClassifySurface(new Vector2Int(x, y)) == SurfaceKind.Solid;
        }

        /// <summary>
        /// The fraction of tile (x,y) that is solid — <see cref="TileData.HeightScale"/>, i.e. AS3
        /// <c>setZForm</c> lowering the solid top by a quarter cell per <c>heightLevel</c>
        /// (<c>loc/Tile.as:292</c>). Zero for out-of-bounds or missing cells; only read where
        /// <see cref="IsSolidAt"/> is true.
        /// </summary>
        private float HeightScaleAt(int x, int y)
        {
            if (x < 0 || y < 0) return 0f;

            RoomInstance room = _query.Room;
            if (room == null || room.tiles == null) return 0f;
            if (x >= room.width || y >= room.height) return 0f;

            TileData tile = room.GetTileAtCoord(new Vector2Int(x, y));
            return tile != null ? tile.HeightScale : 0f;
        }
    }

    /// <summary>
    /// One straight run of chain vertices, in room-local tile units. The endpoints are emitted
    /// verbatim by <see cref="RoomChainGeometry"/>.
    /// </summary>
    public readonly struct ChainRun
    {
        public readonly float X0;
        public readonly float Y0;
        public readonly float X1;
        public readonly float Y1;

        public ChainRun(float x0, float y0, float x1, float y1)
        {
            X0 = x0;
            Y0 = y0;
            X1 = x1;
            Y1 = y1;
        }
    }

    /// <summary>The row/column band a <see cref="ChainStripKey"/> belongs to.</summary>
    public enum ChainBand : byte
    {
        HorizontalUp,
        HorizontalDown,
        VerticalLeft,
        VerticalRight,
    }

    /// <summary>
    /// Identity of one chain strip: horizontal strips are indexed by row <c>y</c>, vertical strips
    /// by column <c>x</c>. Used to decide which chains an incremental rebuild must replace.
    /// </summary>
    public readonly struct ChainStripKey : System.IEquatable<ChainStripKey>
    {
        public readonly ChainBand Band;
        public readonly int Index;

        public ChainStripKey(ChainBand band, int index)
        {
            Band = band;
            Index = index;
        }

        public bool Equals(ChainStripKey other) => Band == other.Band && Index == other.Index;

        public override bool Equals(object obj) => obj is ChainStripKey other && Equals(other);

        public override int GetHashCode() => unchecked(((int)Band * 397) ^ Index);

        public static bool operator ==(ChainStripKey left, ChainStripKey right) => left.Equals(right);

        public static bool operator !=(ChainStripKey left, ChainStripKey right) => !left.Equals(right);
    }

    /// <summary>
    /// Inclusive strip-index ranges affected by a tile mutation, one per <see cref="ChainBand"/>.
    /// A band with no affected strips is represented by <c>min &gt; max</c>.
    /// </summary>
    public readonly struct AffectedStripRanges
    {
        public readonly int UpMin;
        public readonly int UpMax;
        public readonly int DownMin;
        public readonly int DownMax;
        public readonly int LeftMin;
        public readonly int LeftMax;
        public readonly int RightMin;
        public readonly int RightMax;

        public AffectedStripRanges(
            int upMin, int upMax,
            int downMin, int downMax,
            int leftMin, int leftMax,
            int rightMin, int rightMax)
        {
            UpMin = upMin;
            UpMax = upMax;
            DownMin = downMin;
            DownMax = downMax;
            LeftMin = leftMin;
            LeftMax = leftMax;
            RightMin = rightMin;
            RightMax = rightMax;
        }

        public static AffectedStripRanges Empty =>
            new AffectedStripRanges(1, 0, 1, 0, 1, 0, 1, 0);

        public bool IsEmpty =>
            UpMin > UpMax && DownMin > DownMax && LeftMin > LeftMax && RightMin > RightMax;

        public bool Contains(ChainStripKey key)
        {
            switch (key.Band)
            {
                case ChainBand.HorizontalUp:
                    return key.Index >= UpMin && key.Index <= UpMax;
                case ChainBand.HorizontalDown:
                    return key.Index >= DownMin && key.Index <= DownMax;
                case ChainBand.VerticalLeft:
                    return key.Index >= LeftMin && key.Index <= LeftMax;
                case ChainBand.VerticalRight:
                    return key.Index >= RightMin && key.Index <= RightMax;
                default:
                    return false;
            }
        }
    }

    /// <summary>
    /// Pure run-extraction rules for <see cref="RoomChainGeometry"/>, including raised tiles
    /// (<c>heightLevel</c> / AS3 <c>zForm</c>).
    ///
    /// <para><b>AS3 geometry.</b> <c>Tile.setZForm</c> writes only
    /// <c>phY1 = (Y + zForm / 4) * tileY</c> and leaves <c>phY2</c> at the cell bottom
    /// (<c>loc/Tile.as:281-297</c>). Mirrored into Unity's Y-up frame, a solid tile (x, y) with
    /// <c>heightLevel = h</c> occupies <c>[x, x+1] × [y, y + HeightScale]</c> in tile units, where
    /// <c>HeightScale = 1 - clamp(h, 0, 3) / 4</c>. <c>heightLevel == 0</c> therefore reduces to the
    /// integer grid <c>[x, x+1] × [y, y+1]</c>, producing exactly the same runs as before.</para>
    ///
    /// <para><b>Why extracted.</b> These rules contain no engine calls, so the <c>heightLevel</c>
    /// geometry can be tested offline without Box2D ECalls; the builder passes
    /// <c>IsSolidAt</c>/<c>HeightScaleAt</c> as delegates so there is one implementation of the
    /// shape.</para>
    /// </summary>
    public static class RoomChainRunRules
    {
        /// <summary>Solid fraction of a tile at <paramref name="heightLevel"/> (0-3): <c>1 - h/4</c>.</summary>
        public static float HeightScale(int heightLevel)
        {
            return 1f - Mathf.Clamp(heightLevel, 0, 3) * TileData.HeightStepFraction;
        }

        /// <summary>
        /// Whether a solid tile's top is exposed to air. A raised tile (<c>ownHeightScale &lt; 1</c>)
        /// always has an air gap above its solid top inside its own cell, even when the cell above is
        /// solid; a full-height tile is exposed only when the cell above is not solid.
        /// </summary>
        public static bool IsTopExposed(bool solidAbove, float ownHeightScale)
        {
            return ownHeightScale < 1f || !solidAbove;
        }

        /// <summary>
        /// Whether a solid tile's underside at <c>y</c> is exposed. A raised tile below stops short
        /// of <c>y</c>, leaving an exposed underside even when the cell below is solid.
        /// </summary>
        public static bool IsBottomExposed(bool solidBelow, float belowHeightScale)
        {
            return !solidBelow || belowHeightScale < 1f;
        }

        /// <summary>AS3 <c>phY1</c> of a solid tile, in tile units (its top edge).</summary>
        public static float TopSurfaceTileY(int tileY, float ownHeightScale)
        {
            return tileY + ownHeightScale;
        }

        /// <summary>
        /// The vertical sub-interval of tile (x,y) exposed toward a side neighbour.
        /// <paramref name="neighborHeightScale"/> is ignored when <paramref name="neighborSolid"/>
        /// is false.
        /// </summary>
        public static bool TryGetSideInterval(
            int tileY,
            float ownHeightScale,
            bool neighborSolid,
            float neighborHeightScale,
            out float segmentStart,
            out float segmentEnd)
        {
            float bottom = tileY;
            float top = tileY + ownHeightScale;

            if (!neighborSolid)
            {
                segmentStart = bottom;
                segmentEnd = top;
                return true;
            }

            if (neighborHeightScale < ownHeightScale)
            {
                // The neighbour covers the lower part of this tile's face; the step above it is exposed.
                segmentStart = tileY + neighborHeightScale;
                segmentEnd = top;
                return true;
            }

            segmentStart = 0f;
            segmentEnd = 0f;
            return false;
        }

        /// <summary>
        /// Computes the exact set of chain strips whose runs can change when any tile inside
        /// <paramref name="tileRegion"/> (a half-open tile rectangle <c>[x, x+w) × [y, y+h)</c>) is
        /// mutated. A horizontal run on row <c>y</c> reads tiles <c>(x, y)</c> and its vertical
        /// neighbour, so a mutated rect affects row <c>y</c> when the rect touches <c>y</c> or
        /// <c>y + 1</c>; the vertical dependency is symmetric. Each band is clamped to the grid and
        /// an empty band is represented by <c>min &gt; max</c>.
        /// </summary>
        public static AffectedStripRanges ComputeAffectedStrips(int width, int height, RectInt tileRegion)
        {
            if (width <= 0 || height <= 0 || tileRegion.width <= 0 || tileRegion.height <= 0)
                return AffectedStripRanges.Empty;

            int xMin = System.Math.Max(0, tileRegion.x);
            int yMin = System.Math.Max(0, tileRegion.y);
            int xMax = System.Math.Min(width, tileRegion.x + tileRegion.width);
            int yMax = System.Math.Min(height, tileRegion.y + tileRegion.height);

            // A region disjoint from the room's grid on either axis cannot have mutated any tile
            // inside the room, so no strip on either axis needs rebuilding.
            if (xMin >= xMax || yMin >= yMax)
                return AffectedStripRanges.Empty;

            // HorizontalUp row y reads (x, y) and (x, y + 1): affected when y is mutated or y + 1 is.
            int upMin = System.Math.Max(0, yMin - 1);
            int upMax = System.Math.Min(height - 1, yMax - 1);

            // HorizontalDown row y reads (x, y) and (x, y - 1): affected when y or y - 1 is mutated.
            int downMin = System.Math.Max(0, yMin);
            int downMax = System.Math.Min(height - 1, yMax);

            // VerticalLeft col x reads (x, y) and (x - 1, y): affected when x or x - 1 is mutated.
            int leftMin = System.Math.Max(0, xMin);
            int leftMax = System.Math.Min(width - 1, xMax);

            // VerticalRight col x reads (x, y) and (x + 1, y): affected when x or x + 1 is mutated.
            int rightMin = System.Math.Max(0, xMin - 1);
            int rightMax = System.Math.Min(width - 1, xMax - 1);

            return new AffectedStripRanges(
                upMin, upMax,
                downMin, downMax,
                leftMin, leftMax,
                rightMin, rightMax);
        }

        /// <summary>
        /// Extracts horizontal runs for the whole grid. Consecutive cells merge only while their
        /// surface Y is identical, so a <c>heightLevel</c> change starts a new run. Row 0 is the
        /// bottom row and tile y increases upward, so "top of tile y" is <c>y + HeightScale</c>.
        /// </summary>
        public static List<ChainRun> BuildHorizontalRuns(
            int width,
            int height,
            System.Func<int, int, bool> isSolid,
            System.Func<int, int, float> heightScale,
            bool facingUp)
        {
            var runs = new List<ChainRun>();

            for (int y = 0; y < height; y++)
            {
                BuildHorizontalRunsForRow(width, height, y, isSolid, heightScale, facingUp, runs);
            }

            return runs;
        }

        /// <summary>
        /// Extracts the horizontal runs of a single row <paramref name="y"/> into
        /// <paramref name="destination"/>. The per-strip half of <see cref="BuildHorizontalRuns"/>,
        /// shared with <see cref="RoomChainGeometry.RebuildRegion"/> so a full build and an
        /// incremental rebuild cannot diverge.
        /// </summary>
        public static void BuildHorizontalRunsForRow(
            int width,
            int height,
            int y,
            System.Func<int, int, bool> isSolid,
            System.Func<int, int, float> heightScale,
            bool facingUp,
            List<ChainRun> destination)
        {
            if (y < 0 || y >= height) return;

            int runStart = -1;
            float runSurfaceY = 0f;

            for (int x = 0; x <= width; x++)
            {
                bool exposed = false;
                float surfaceY = 0f;

                if (x < width && isSolid(x, y))
                {
                    float ownHeightScale = heightScale(x, y);

                    if (facingUp)
                    {
                        exposed = IsTopExposed(isSolid(x, y + 1), ownHeightScale);
                        surfaceY = TopSurfaceTileY(y, ownHeightScale);
                    }
                    else
                    {
                        bool solidBelow = isSolid(x, y - 1);
                        float belowHeightScale = solidBelow ? heightScale(x, y - 1) : 1f;
                        exposed = IsBottomExposed(solidBelow, belowHeightScale);
                        surfaceY = y;
                    }
                }

                bool continues = exposed && runStart >= 0 && surfaceY == runSurfaceY;
                if (continues) continue;

                if (runStart >= 0)
                {
                    destination.Add(new ChainRun(runStart, runSurfaceY, x, runSurfaceY));
                    runStart = -1;
                }

                if (exposed)
                {
                    runStart = x;
                    runSurfaceY = surfaceY;
                }
            }
        }

        /// <summary>
        /// Extracts vertical runs for the whole grid. Each exposed per-tile interval is merged into
        /// a column run only while the next tile's interval starts where the current one ends; a gap
        /// (air above a raised tile, for example) starts a new run.
        /// </summary>
        public static List<ChainRun> BuildVerticalRuns(
            int width,
            int height,
            System.Func<int, int, bool> isSolid,
            System.Func<int, int, float> heightScale,
            bool leftSide)
        {
            var runs = new List<ChainRun>();

            for (int x = 0; x < width; x++)
            {
                BuildVerticalRunsForColumn(width, height, x, isSolid, heightScale, leftSide, runs);
            }

            return runs;
        }

        /// <summary>
        /// Extracts the vertical runs of a single column <paramref name="x"/> into
        /// <paramref name="destination"/>. The per-strip half of <see cref="BuildVerticalRuns"/>,
        /// shared with <see cref="RoomChainGeometry.RebuildRegion"/>.
        /// </summary>
        public static void BuildVerticalRunsForColumn(
            int width,
            int height,
            int x,
            System.Func<int, int, bool> isSolid,
            System.Func<int, int, float> heightScale,
            bool leftSide,
            List<ChainRun> destination)
        {
            if (x < 0 || x >= width) return;

            bool hasRun = false;
            float runStart = 0f;
            float runEnd = 0f;
            int neighborX = leftSide ? x - 1 : x + 1;

            for (int y = 0; y <= height; y++)
            {
                bool exposed = false;
                float segmentStart = 0f;
                float segmentEnd = 0f;

                if (y < height && isSolid(x, y))
                {
                    float ownHeightScale = heightScale(x, y);
                    bool neighborSolid = isSolid(neighborX, y);
                    float neighborHeightScale = neighborSolid ? heightScale(neighborX, y) : 0f;

                    exposed = TryGetSideInterval(
                        y, ownHeightScale, neighborSolid, neighborHeightScale,
                        out segmentStart, out segmentEnd);
                }

                if (hasRun && exposed && segmentStart == runEnd)
                {
                    runEnd = segmentEnd;
                    continue;
                }

                if (hasRun)
                {
                    float faceX = leftSide ? x : x + 1;
                    destination.Add(new ChainRun(faceX, runStart, faceX, runEnd));
                    hasRun = false;
                }

                if (exposed)
                {
                    hasRun = true;
                    runStart = segmentStart;
                    runEnd = segmentEnd;
                }
            }
        }
    }
}
