using System.Collections.Generic;
using PFE.Entities.Player;
using PFE.Entities.Units;
using PFE.Entities.Weapons;
using PFE.Systems.Map.TileQuery;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The two environmental threats AS3's raider state 6 reacts to — a <b>live thrown explosive</b>
    /// (<c>Unit.findGrenades</c>, <c>Unit.as:4737-4762</c>) and a <b>levitated mine</b>
    /// (<c>Unit.findLevit</c>, <c>:4764-4782</c>).
    ///
    /// <para><b>Why a query class and not two methods on the brain.</b> Both answers come from state the
    /// brain does not own: the world's in-flight throwables (<see cref="ThrownObject.Live"/>) and the
    /// player's telekinetic hold (<see cref="PlayerTelekinesisController"/>). Keeping the lookups here
    /// means the brain's state-6 arm reads as the oracle's two <c>if</c> lines, and the range/cone
    /// arithmetic is one pure function a fixture can pin without a spawned room.</para>
    /// </summary>
    public static class EnemyThreatQuery
    {
        /// <summary>
        /// <c>loc.warning &gt; 0</c> — whether <i>any</i> live explosive exists, the first term of the
        /// grenade arm (<c>UnitRaider.as:869</c>).
        /// </summary>
        /// <remarks>
        /// AS3 maintains it as a counter that <c>PhisBullet.as:134-137</c> sets for a live explosive
        /// projectile. The port has no per-room counter, so the registry is scanned. It is a cheap loop —
        /// one entry per grenade in flight, which is single digits in practice — and the caller runs it
        /// on the ten-tick cadence, not every frame.
        /// </remarks>
        public static bool HasLiveExplosive
        {
            get
            {
                IReadOnlyList<ThrownObject> live = ThrownObject.Live;
                for (int i = 0; i < live.Count; i++)
                {
                    ThrownObject throwable = live[i];
                    if (throwable != null && throwable.IsLiveExplosive) return true;
                }

                return false;
            }
        }

        /// <summary>
        /// <c>Unit.findGrenades()</c> (<c>Unit.as:4737-4762</c>) — the nearest live explosive inside
        /// <see cref="ArmedShooterStateMath.GrenadeWarningRadiusPixels"/> with a clear line to it.
        /// </summary>
        /// <remarks>
        /// <para>The oracle's own loop, and its two gates, in order: the squared distance from the
        /// unit's <b>centre</b> (<c>_loc3_ = grenade.Y - Y + scY/2</c>) and
        /// <c>loc.isLine(X, Y - scY*0.75, grenade.X, grenade.Y)</c>. The first nine entries are
        /// scanned in list order — the port has no fixed ten-slot array, so it scans the live registry,
        /// which is the same set minus the stale slots.</para>
        /// </remarks>
        /// <param name="self">The unit being threatened.</param>
        /// <param name="sensors">Its sensors, for the occlusion walk (<c>loc.isLine</c>).</param>
        /// <param name="tileQuery">The room's tile query; null in a bare fixture, which answers "clear".</param>
        /// <param name="selfCentrePixels">The unit's centre, world pixels — <c>Y + scY/2</c>'s port.</param>
        /// <param name="sightRayOriginPixels"><c>(X, Y - scY*0.75)</c>, world pixels.</param>
        /// <param name="threatPixels">The explosive's centre when one was found.</param>
        public static bool TryFindGrenade(
            UnitController self,
            EnemySensors sensors,
            ITileQueryService tileQuery,
            Vector2 selfCentrePixels,
            Vector2 sightRayOriginPixels,
            out Vector2 threatPixels)
        {
            threatPixels = Vector2.zero;
            if (self == null || sensors == null) return false;

            IReadOnlyList<ThrownObject> live = ThrownObject.Live;
            float radiusSq = ArmedShooterStateMath.GrenadeWarningRadiusPixels *
                             ArmedShooterStateMath.GrenadeWarningRadiusPixels;

            for (int i = 0; i < live.Count; i++)
            {
                ThrownObject throwable = live[i];
                if (throwable == null || !throwable.IsLiveExplosive) continue;

                Vector2 positionPx = throwable.PositionWorldPixels;
                Vector2 delta = positionPx - selfCentrePixels;
                if (delta.sqrMagnitude >= radiusSq) continue;

                if (!sensors.CheckLineOfSight(
                        sightRayOriginPixels, positionPx, tileQuery,
                        ArmedShooterStateMath.GrenadeWarningRadiusPixels))
                {
                    continue;
                }

                threatPixels = positionPx;
                return true;
            }

            return false;
        }

        /// <summary>
        /// AS3 <c>vision * 1000</c> — the sight range <c>findLevit</c> tests
        /// (<c>Unit.as:4776</c>: <c>d² &lt; vision² * 1000²</c>).
        /// </summary>
        /// <param name="visionPower">The observer's <c>Unit.vision</c> — <c>&lt;comb vision&gt;</c> × the 1/1.5 switch.</param>
        /// <param name="visionMultiplier">The class constant (<c>visionMult</c>), 1.3 for the zebra.</param>
        public static float LevitVisionPixels(float visionPower, float visionMultiplier)
            => visionPower * visionMultiplier * 1000f;

        /// <summary>
        /// <c>findLevit()</c>'s two spatial gates as a pure predicate — the cone test
        /// (<c>if(!overLook &amp;&amp; (teleObj.X - X) * storona &lt; 0) return false</c>) and the squared
        /// range (<c>d² &lt; vision² * 1000²</c>).
        /// </summary>
        /// <param name="selfX">The unit's <c>X</c>.</param>
        /// <param name="selfY">The unit's centre <c>Y</c> for the range term.</param>
        /// <param name="facing">AS3 <c>storona</c> — the unit's facing sign.</param>
        /// <param name="overLook">AS3 <c>overLook</c> — 360° when set.</param>
        /// <param name="visionPixels">See <see cref="LevitVisionPixels"/>.</param>
        /// <param name="heldPixels">The player's <c>teleObj</c> centre, world pixels.</param>
        public static bool IsLevitInSight(
            float selfX, float selfY, int facing, bool overLook, float visionPixels, Vector2 heldPixels)
        {
            float dx = heldPixels.x - selfX;

            // `storona` is +1/-1; a zero facing (never written by a live unit) is treated as looking
            // both ways rather than as a unit that can see nothing to its right.
            if (!overLook && facing != 0 && dx * facing < 0f)
            {
                return false;
            }

            float dy = heldPixels.y - selfY;
            return dx * dx + dy * dy < visionPixels * visionPixels;
        }

        /// <summary>
        /// <c>if(aiTCh % 30 == 1 &amp;&amp; !levit &amp;&amp; findLevit() &amp;&amp; celUnit != loc.gg)</c>
        /// (<c>UnitRaider.as:888</c>) — the levitated-object sighting, with the held object's identity
        /// (<c>teleObj is Mine</c>) reported alongside its position.
        /// </summary>
        /// <param name="self">The unit being threatened.</param>
        /// <param name="player">The room's player, or null.</param>
        /// <param name="overLook">The unit's <c>overLook</c> latch.</param>
        /// <param name="facing">The unit's <c>storona</c>.</param>
        /// <param name="visionPixels">See <see cref="LevitVisionPixels"/>.</param>
        /// <param name="sensors">Its sensors, for the occlusion walk.</param>
        /// <param name="tileQuery">The room's tile query; null answers "clear".</param>
        /// <param name="sightRayOriginPixels"><c>(X, Y - scY*0.75)</c>.</param>
        /// <param name="heldPixels">The levitated object's centre when the sighting succeeds.</param>
        /// <param name="isMine"><c>teleObj is Mine</c> — the alarm branch.</param>
        public static bool TryFindLevit(
            UnitController self,
            UnitController player,
            bool overLook,
            int facing,
            float visionPixels,
            EnemySensors sensors,
            ITileQueryService tileQuery,
            Vector2 sightRayOriginPixels,
            out Vector2 heldPixels,
            out bool isMine)
        {
            heldPixels = Vector2.zero;
            isMine = false;

            if (self == null || player == null || !player.IsAlive) return false;

            // `isMeet(loc.gg)` — alive and active. `IsAlive` covers the first half; a downed player is
            // not levitating anything, which the telekinesis query answers on its own.
            PlayerTelekinesisController telekinesis = player.GetComponent<PlayerTelekinesisController>();
            if (telekinesis == null) return false;

            if (!telekinesis.TryGetHeldObjectPixels(out Vector2 held, out bool heldIsMine))
            {
                return false;
            }

            Vector2 selfPx = (Vector2)self.transform.position * TileQueryConstants.UnitToPixel;
            Vector2 selfCentre = new Vector2(
                selfPx.x, selfPx.y + self.SpriteSizePixels.y * 0.5f);

            if (!IsLevitInSight(selfPx.x, selfCentre.y, facing, overLook, visionPixels, held))
            {
                return false;
            }

            if (sensors != null &&
                !sensors.CheckLineOfSight(sightRayOriginPixels, held, tileQuery, visionPixels))
            {
                return false;
            }

            heldPixels = held;
            isMine = heldIsMine;
            return true;
        }
    }
}
