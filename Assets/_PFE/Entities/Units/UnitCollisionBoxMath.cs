using PFE.Systems.Map.TileQuery;
using UnityEngine;

namespace PFE.Entities.Units
{
    /// <summary>
    /// The unit body's size, expressed in the two conventions the port keeps it in — and the one
    /// conversion between them, in a place a test can reach.
    ///
    /// <para><b>Why this type exists.</b> A unit's collision box is authored once (AS3
    /// <c>&lt;phis sX='55' sY='70'&gt;</c>) but consumed in two different spaces:</para>
    ///
    /// <list type="bullet">
    /// <item><c>UnitDefinition.Width</c>/<c>Height</c> hold <b>world units</b> — <c>0.55</c>/<c>0.70</c>.
    /// That is what <c>RoomUnitSpawner</c> hands <c>BoxCollider2D.size</c>, and what the collider debug
    /// overlay draws. <c>XMLConverter</c> stores <c>sX / 100f</c> and the field's own tooltip says
    /// "55px = 0.55 units", with a <c>[Range(0.1f, 2f)]</c> that would silently clamp a pixel value to
    /// 2 if anyone tried to "fix" it in the Inspector.</item>
    /// <item><c>TilePhysicsController.collisionWidth</c>/<c>collisionHeight</c> hold <b>pixels</b> —
    /// <c>55</c>/<c>70</c>. They go straight into <c>TileCollisionMath.CheckTileCollisionAt</c>, which
    /// divides by <c>WorldConstants.TILE_SIZE</c> to reach tile coordinates.</item>
    /// </list>
    ///
    /// <para><b>The failure this prevents is silent and 100x.</b> Feeding the world value straight into
    /// the motor gave every spawned unit a collision box of <c>0.55 x 0.70</c> <i>pixels</i> instead of
    /// <c>55 x 70</c>. Nothing throws: the motor simply resolves every wall, ceiling and ground test
    /// against a box a hundred times too small, so the unit ignores walls it should hit, never detects a
    /// ceiling, and finds ground only under its exact centre column. Meanwhile the <c>BoxCollider2D</c>
    /// — and therefore the box the F6 overlay draws — is the correct size, so the picture and the
    /// physics disagree while both look self-consistent.</para>
    /// </summary>
    public static class UnitCollisionBoxMath
    {
        /// <summary>
        /// A unit dimension from <see cref="PFE.Data.Definitions.UnitDefinition"/>'s world units to the
        /// pixels the tile motor works in.
        ///
        /// <para>A non-positive input maps to <c>0</c> rather than to a negative box, which is the
        /// sentinel <c>TilePhysicsController.ConfigureCollisionSize</c> already treats as "the
        /// definition did not author a size, keep the serialized default". Returning the raw product
        /// would turn that case into a negative collision box.</para>
        /// </summary>
        public static float PixelsFromWorldUnits(float worldUnits)
        {
            if (worldUnits <= 0f)
            {
                return 0f;
            }

            return worldUnits / TileQueryConstants.PixelToUnit;
        }

        /// <summary>
        /// A unit's body box in <b>room-local pixels</b>, feet-anchored, derived from the definition's
        /// world-unit size. This is the answer <c>UnitController.RoomLocalFeetBoundsPixels</c> gives
        /// when the unit has no <see cref="Collider2D"/> to measure.
        ///
        /// <para><b>Why the definition is a legitimate second source and not a guess.</b> AS3 has no
        /// physics collider at all: <c>Obj.areaTest</c>'s <c>X1/X2/Y1/Y2</c> are computed from the
        /// row's <c>sX</c>/<c>sY</c> (<c>Obj.as:287-294</c>, written by <c>Unit.as:1872-1881</c> as
        /// <c>Y1 = Y - scY; Y2 = Y</c>). The port reads the collider instead because the collider is
        /// the authority <i>when it exists</i> — a crouch resizes it — but the oracle's own answer for
        /// "where is this body" is the definition, so falling back to it invents no geometry.</para>
        ///
        /// <para><b>Centred on x, standing on the feet.</b> <c>X1 = X - sX/2</c>, <c>Y1 = Y - scY</c>,
        /// <c>Y2 = Y</c>: the same shape <c>ApplyDefinitionToBody</c> writes into the collider
        /// (<c>size = (Width, Height)</c>, <c>offset.y = Height * 0.5</c>). A box centred on the feet
        /// would put half the body under the floor — the defect that method exists to prevent.</para>
        ///
        /// <para><b>Pure, so it can be pinned anywhere.</b> The caller is a <c>MonoBehaviour</c> read
        /// that only runs inside the editor; this is the half of the rule an offline fixture can
        /// falsify.</para>
        /// </summary>
        /// <param name="widthWorldUnits">The definition's <c>Width</c> — world units, e.g. <c>0.55</c>.</param>
        /// <param name="heightWorldUnits">The definition's <c>Height</c> — world units, e.g. <c>0.70</c>.</param>
        /// <param name="feetPixels">The unit's origin in <b>world</b> pixels: the transform is the feet.</param>
        /// <param name="roomOriginPixels"><c>ITileQueryService.OriginPixel</c>; subtracted to reach
        /// room-local, the same space <c>Collider2D.bounds</c> is converted into.</param>
        public static Rect FeetBoundsPixels(
            float widthWorldUnits, float heightWorldUnits, Vector2 feetPixels, Vector2 roomOriginPixels)
        {
            float widthPx = PixelsFromWorldUnits(widthWorldUnits);
            float heightPx = PixelsFromWorldUnits(heightWorldUnits);

            // Rect.y IS yMin, so the feet go in the `y` argument directly.
            return new Rect(
                feetPixels.x - widthPx * 0.5f - roomOriginPixels.x,
                feetPixels.y - roomOriginPixels.y,
                widthPx,
                heightPx);
        }
    }
}
