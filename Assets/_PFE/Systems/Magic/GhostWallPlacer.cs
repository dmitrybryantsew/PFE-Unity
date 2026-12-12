using System;
using PFE.Data.Definitions;
using PFE.Systems.Map;
using UnityEngine;

namespace PFE.Systems.Magic
{
    /// <summary>
    /// <c>sp_gwall</c>'s runtime tile: stamping, expiring and clearing the ghost walls AS3 carries as
    /// <c>phis == 3</c> tiles (<c>Spell.as:441-466</c>, <c>Location.as:3064-3083</c>).
    ///
    /// <para><b>The whole point of this class is that a ghost wall is a <i>tile</i>, not a unit.</b>
    /// <c>sp_mwall</c> spawns a body (<c>UnitMWall</c>); <c>sp_gwall</c> writes three cells in the room
    /// grid. That is what makes it block a body while remaining invisible to bullets and to line of
    /// sight, and it is why the port cannot reuse the unit pipeline for it — a unit is opaque to all
    /// three.</para>
    ///
    /// <para><b>How the port keeps the oracle's three-way split.</b> AS3's <c>phis</c> is one field with
    /// four meaningful values (0 air, 1 wall, 2 grate, 3 ghost), and the port collapsed 1/2/3 into
    /// <see cref="TilePhysicsType.Wall"/>. Rather than write <c>Wall</c> here — which would also make the
    /// cell opaque to fog, drawn as terrain and a bullet stopper — the stamped tile keeps its
    /// <c>physicsType</c> and carries <see cref="TileData.ghostWallSeconds"/>. The movement readers ask
    /// <see cref="TileData.BlocksMovement"/> and therefore see a wall; the prop, projectile and
    /// line-of-sight readers ask <c>physicsType</c> and therefore see air, which is exactly what the
    /// oracle's <c>phis == 1</c> tests do with a <c>phis == 3</c> tile.</para>
    ///
    /// <para><b>Not modelled, and named rather than hidden:</b></para>
    /// <list type="bullet">
    /// <item><description><b>The tile's hp.</b> AS3 sets <c>_loc3_.hp = round(hp * power)</c>
    /// (<c>Spell.as:449</c>) so <c>Location.hitTile</c> can break the wall. The port cannot carry it on
    /// this cell: a ghost wall is stamped onto an <i>air</i> tile, whose
    /// <c>indestructible</c> flag is what keeps <see cref="TileData.IsDestroyed"/> false, and clearing
    /// that flag to make the cell damageable would make it read as a destroyed (invisible) tile the
    /// moment its hp reached 0. A ghost wall therefore expires by timer only. Nothing else in the port
    /// damages a non-<c>Wall</c> tile, so no path silently drops the hit.</description></item>
    /// <item><description><b><c>tile.mat = 7</c></b> (<c>:450</c>) — the decal material a hit would use.
    /// Only read by the damage path above.</description></item>
    /// <item><description><b>The persistent visual.</b> AS3 draws the <c>tileGwall</c> symbol into
    /// <c>Grafon.frontBmp</c> (<c>Grafon.as:1324-1333</c>), the room's foreground bitmap — the port's
    /// equivalent is <c>TileDecalLayer</c>, which resolves sprites by name out of
    /// <c>Resources/TileDecals</c>. That folder has no ghost-wall sprite, so a stamped cell is
    /// <b>currently invisible</b> even though it blocks. The creation flash <i>is</i> emitted — see
    /// <see cref="Place"/>'s <c>onProbe</c> — but a flash is not a wall: the body still needs a decal
    /// sprite imported to <c>Art/Resources/TileDecals/gwall</c> plus a <c>Stamp</c> call in
    /// <see cref="Place"/>. Until then the only feedback a player gets is the flash, which lasts a
    /// fraction of a second against a wall that lives for seconds.</description></item>
    /// <item><description><b>Replication.</b> The multiplayer tile journal
    /// (<c>TileMutation</c>/<c>TileStateSnapshot</c>) carries <c>physicsType</c> and <c>hitPoints</c>
    /// only, so a ghost wall stamped on a host is not seen by a client. Adding it is a wire-format
    /// change, not a one-line fix, and is deliberately left out of this slice rather than shipped
    /// half-synced.</description></item>
    /// </list>
    /// </summary>
    public static class GhostWallPlacer
    {
        /// <summary>
        /// AS3 <c>Emitter.emit("gwall", …)</c> — the particle id, present in
        /// <c>Data/Resources/ParticleDefinitions.asset</c> with the <c>visualGwall</c> sprite.
        /// </summary>
        public const string ParticleId = "gwall";

        /// <summary>
        /// The nominal body box used for <c>Location.testTile</c>'s unit-overlap clause, in room-local
        /// pixels: one cell wide, one cell tall, standing on <see cref="UnitInstance.position"/>.
        ///
        /// <para><b>Nominal because the port's <see cref="UnitInstance"/> carries no box.</b> AS3 tests
        /// the unit's own <c>X1/X2/Y1/Y2</c>, which come from its sprite size (<c>Unit.scX/scY</c>,
        /// ~55x70). The port's box lives on the spawned <c>UnitController</c>'s collider, which this
        /// static helper cannot reach from a room. One cell is the conservative middle: wide enough to
        /// refuse a wall inside the body of any ordinary unit, narrow enough not to refuse a wall in the
        /// neighbouring cell. The exact answer would route through <c>RoomUnitSpawner</c>, which owns
        /// the controllers.</para>
        /// </summary>
        public const float NominalBodyWidthPixels = WorldConstants.TILE_SIZE;

        /// <inheritdoc cref="NominalBodyWidthPixels"/>
        public const float NominalBodyHeightPixels = WorldConstants.TILE_SIZE;

        /// <summary>
        /// <c>cast_gwall</c> (<c>Spell.as:456-466</c>) — stamp the three probe rows and answer whether
        /// <b>any</b> of them landed (the oracle's <c>est</c>).
        ///
        /// <para><b>The aim is world pixels; the probe is rows.</b> <c>cast_gwall</c> calls
        /// <c>gwall(cx, cy - 40)</c>, <c>(cx, cy)</c>, <c>(cx, cy + 40)</c>, and <c>±40</c> is exactly
        /// one tile, so each probe is one row away in the oracle's own order — see
        /// <see cref="SpellEffectMath.GhostWallRowOffsets"/>, which carries the sign flip for the port's
        /// Y-up rows.</para>
        /// </summary>
        /// <param name="room">The room to stamp into. Null answers 0, like a caster with no location.</param>
        /// <param name="worldPixels">The aim point in <b>world</b> pixels (<c>MagicX/Y × 100</c>).
        /// Converted to room-local here, because a room not at land (0,0) would otherwise stamp into
        /// the wrong cell — see <see cref="WorldCoordinates.RoomOriginPixel"/>.</param>
        /// <param name="seconds">AS3 <c>t_ghost</c>: the lifetime in seconds, from
        /// <see cref="SpellEffectMath.GhostWallTicks"/>.</param>
        /// <param name="onProbe">
        /// Called once per <b>in-bounds</b> probe cell with that cell's <b>world-pixel centre</b> — the
        /// port of <c>Emitter.emit("gwall", this.loc, (X + 0.5) * Tile.tileX, (Y + 0.5) * Tile.tileY)</c>
        /// (<c>Spell.as:454</c>). Optional, and null means "nothing was drawn", which is what a bare
        /// fixture or a headless host wants.
        ///
        /// <para><b>It fires whether or not the cell was stamped, and that is the oracle's own
        /// shape.</b> <c>gwall()</c> puts the emit <i>after</i> its <c>if(testTile)</c> block, so a
        /// refused probe still flashes — three flashes for a cast that placed nothing. The one
        /// deliberate narrowing is bounds: AS3 would compute a centre for an off-grid cell too, which
        /// in the port is a particle outside the room.</para>
        /// </param>
        /// <param name="playerWorldPixels">
        /// The player's body anchor in <b>world</b> pixels, or null when there is no player to protect.
        ///
        /// <para><b>Why the caller must supply this.</b> AS3's <c>testTile</c> walks
        /// <c>loc.units</c> (<c>Location.as:2695</c>), and <c>Location.addPlayer</c> pushes the player
        /// into that very list (<c>:345</c>) — so the oracle refuses a ghost wall inside the player's
        /// body. The port's <see cref="RoomInstance.units"/> holds spawn <i>records</i> and the player
        /// is a live controller, not one of them, so the player is absent from the walk below. Passing
        /// the position closes that hole; without it a cast at your own feet stamps solid cells onto
        /// LittlePip and traps them inside.</para>
        /// </param>
        /// <returns>How many cells were stamped — 0, 1, 2 or 3.</returns>
        public static int Place(RoomInstance room, Vector2 worldPixels, int seconds,
                                Action<Vector2> onProbe = null,
                                Vector2? playerWorldPixels = null)
        {
            if (room == null || room.tiles == null || seconds <= 0) return 0;

            Vector2 origin = WorldCoordinates.RoomOriginPixel(room);
            Vector2 local = worldPixels - origin;
            Vector2Int aim = WorldCoordinates.PixelToTile(local);

            int placed = 0;
            int[] offsets = SpellEffectMath.GhostWallRowOffsets;
            for (int i = 0; i < offsets.Length; i++)
            {
                Vector2Int coord = new Vector2Int(aim.x, aim.y + offsets[i]);
                if (coord.x < 0 || coord.y < 0 || coord.x >= room.width || coord.y >= room.height)
                {
                    continue;
                }

                // `Emitter.emit("gwall", …)` — the cell centre, in world pixels. Outside the stamp test,
                // because the oracle's emit is outside its own (`Spell.as:451-455`).
                onProbe?.Invoke(origin + new Vector2(
                    (coord.x + 0.5f) * WorldConstants.TILE_SIZE,
                    (coord.y + 0.5f) * WorldConstants.TILE_SIZE));

                TileData tile = room.GetTileAtCoord(coord);
                if (tile == null) continue;

                // `Location.testTile` (Location.as:2688-2708). The tile-side half is in
                // SpellEffectMath so it can be fixture-pinned; only the unit-overlap half needs the
                // room. Note `BlocksMovement` — not `physicsType == Wall` — is the oracle's `phis > 0`,
                // so a second cast on an existing ghost wall is refused rather than refreshed.
                bool blockedByUnit = UnitOverlapsCell(room, coord, playerWorldPixels);
                if (!SpellEffectMath.CanStampGhostWall(
                        solid: tile.BlocksMovement,
                        ladder: tile.stairType != 0,
                        water: tile.hasWater,
                        door: !string.IsNullOrEmpty(tile.doorId),
                        blockedByUnit: blockedByUnit))
                {
                    continue;
                }

                tile.ghostWallSeconds = seconds;

                // `relight: false` — AS3's `gwall()` never sets `isRebuild`/`isRelight`, so a ghost wall
                // buys no full light pass. The event still fires, which is what the chain mirror and the
                // terrain renderer listen to.
                room.NotifyTilesMutated(new RectInt(coord.x, coord.y, 1, 1), relight: false);
                placed++;
            }

            return placed;
        }

        /// <summary>
        /// Age every ghost wall in the room by <paramref name="deltaSeconds"/> and clear the ones that
        /// ran out. AS3's <c>Location.gwalls</c> (<c>Location.as:3064-3083</c>).
        ///
        /// <para><b>Seconds, decremented continuously, rather than the oracle's once-per-second
        /// sweep.</b> AS3 keeps a per-room <c>t_gwall</c> countdown and decrements each ghost's
        /// <c>t_ghost</c> when it reaches 1, so a wall nominally lives <c>t_ghost</c> seconds but
        /// actually dies anywhere in a one-second window depending on where the cast fell relative to
        /// the sweep. Decrementing by <c>dt</c> gives the nominal lifetime exactly and removes the
        /// sweep phase — no per-room phase state, and the same answer at 30 Hz and 60 Hz. This is the
        /// same trade the field's own remarks record for storing seconds instead of ticks.</para>
        /// </summary>
        /// <returns>How many walls expired.</returns>
        public static int Sweep(RoomInstance room, float deltaSeconds)
        {
            if (room == null || room.tiles == null || deltaSeconds <= 0f) return 0;

            int expired = 0;
            int width = room.width;
            int height = room.height;

            // A full scan, every step. It is one float compare per cell — 48 × ~32 = ~1500 of them,
            // a few microseconds against a ~1.6 ms room tick — and the alternative is a registry of
            // live cells that has to be kept in step with every writer that can clear a tile
            // (`Destroy`, a room rebuild, a save load). A stale registry freezes a wall forever, which
            // is a gameplay bug; a needless scan is not.
            for (int x = 0; x < width; x++)
            {
                for (int y = 0; y < height; y++)
                {
                    TileData tile = room.tiles[x, y];
                    if (tile == null || tile.ghostWallSeconds <= 0f) continue;

                    tile.ghostWallSeconds -= deltaSeconds;
                    if (tile.ghostWallSeconds > 0f) continue;

                    tile.ghostWallSeconds = 0f;
                    room.NotifyTilesMutated(new RectInt(x, y, 1, 1), relight: false);
                    expired++;
                }
            }

            return expired;
        }

        /// <summary>
        /// Clear every ghost wall in the room at once, without waiting for its timer.
        ///
        /// <para>AS3's <c>gwalls</c> takes the <c>else</c> arm — <c>t_ghost = 0; dieTile()</c> — whenever
        /// the location is inactive (<c>Location.as:3078-3082</c>), so a room the player walks out of
        /// does not keep its walls. Called from <see cref="RoomInstance.Deactivate"/>.</para>
        /// </summary>
        /// <returns>How many walls were cleared.</returns>
        public static int ClearAll(RoomInstance room)
        {
            if (room == null || room.tiles == null) return 0;

            int cleared = 0;
            int width = room.width;
            int height = room.height;

            for (int x = 0; x < width; x++)
            {
                for (int y = 0; y < height; y++)
                {
                    TileData tile = room.tiles[x, y];
                    if (tile == null || tile.ghostWallSeconds <= 0f) continue;

                    tile.ghostWallSeconds = 0f;
                    room.NotifyTilesMutated(new RectInt(x, y, 1, 1), relight: false);
                    cleared++;
                }
            }

            return cleared;
        }

        /// <summary>
        /// <c>Location.testTile</c>'s unit clause: does a living body already overlap this cell?
        ///
        /// <para>AS3 skips a unit when <c>sost == 4</c> (dead) or <c>transT</c> (mid-transition). The
        /// port's equivalent of the first is <see cref="UnitInstance.IsDead"/>; the second has no port
        /// field, so a transitioning body counts as an obstacle — the conservative direction, since it
        /// refuses a stamp rather than dropping one inside a body.</para>
        ///
        /// <para><b>Two walks, because the oracle's one list is two lists here.</b> AS3 iterates
        /// <c>loc.units</c>, which <c>Location.addPlayer</c> seeds with the player (<c>:345</c>). The
        /// port's <see cref="RoomInstance.units"/> is the spawner's record list and never contains the
        /// player, so the player's body is passed in separately and tested with the same nominal box.
        /// Without it a cast at your own feet stamps the cell you are standing in.</para>
        /// </summary>
        /// <param name="playerWorldPixels">The player's body anchor in world pixels, or null.</param>
        private static bool UnitOverlapsCell(RoomInstance room, Vector2Int coord, Vector2? playerWorldPixels)
        {
            Vector2 cellMin = WorldCoordinates.TileToPixel(coord);
            var cell = new Rect(cellMin.x, cellMin.y, WorldConstants.TILE_SIZE, WorldConstants.TILE_SIZE);

            // The record list's `position` is already room-local — the spawner feeds it straight to
            // `transform.localPosition` (`RoomUnitSpawner:1394`) — so only the player's world point
            // needs the origin taken off. Converting both would double-correct a room not at land (0,0).
            if (playerWorldPixels.HasValue
                && BodyOverlaps(playerWorldPixels.Value - WorldCoordinates.RoomOriginPixel(room), cell))
            {
                return true;
            }

            if (room.units == null) return false;

            for (int i = 0; i < room.units.Count; i++)
            {
                UnitInstance unit = room.units[i];
                if (unit == null || unit.IsDead) continue;

                // `position` is the body's anchor (the pivot the spawner places), so the nominal box
                // stands on it and straddles it horizontally.
                if (BodyOverlaps(unit.position, cell)) return true;
            }

            return false;
        }

        /// <summary>
        /// Does a nominal one-cell body standing on <paramref name="bodyLocalPixels"/> overlap
        /// <paramref name="cell"/>? Both are <b>room-local</b> pixels, the space the cell rect and the
        /// record list share.
        /// </summary>
        private static bool BodyOverlaps(Vector2 bodyLocalPixels, Rect cell)
        {
            var body = new Rect(
                bodyLocalPixels.x - NominalBodyWidthPixels * 0.5f,
                bodyLocalPixels.y,
                NominalBodyWidthPixels,
                NominalBodyHeightPixels);

            return body.Overlaps(cell);
        }
    }
}
