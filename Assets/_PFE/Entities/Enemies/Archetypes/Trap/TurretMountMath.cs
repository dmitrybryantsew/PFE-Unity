using System;
using System.Globalization;
using PFE.Entities.Enemies;
using PFE.Systems.Map;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The pure arithmetic of the AS3 turret mounts — <c>fe/unit/UnitTurret.as</c> — with the two
    /// things the port cannot express as a component field pulled out into plain functions so they can
    /// be asserted offline.
    ///
    /// <para><b>Why a static holder and not methods on the controller/brain.</b> Every one of these
    /// answers is a function of data (a definition id, a placement attribute, a difficulty level and a
    /// random draw). Written inline on a MonoBehaviour they would be reachable only through a scene,
    /// and a test whose arrange needs a GameObject cannot run in the project's offline wall — which
    /// is how "the code looks right" gets to ship.</para>
    /// </summary>
    public static class TurretMountMath
    {
        /// <summary>AS3 <c>UnitTurret.as:94</c> stamps every mount id with.</summary>
        public const string IdPrefix = "turret";

        // ── UnitTurret.setLevel (UnitTurret.as:271-286) ──────────────────────────────────────────
        // The turret overrides Unit.setLevel without calling super, so every per-level factor here
        // is its own number rather than the base table's.

        public const float LevelHpPerLevel = 0.2f;
        public const float LevelArmourPerLevel = 0.1f;
        public const float LevelArmourHpPerLevel = 0.2f;
        public const float LevelSkinPerLevel = 0.1f;
        public const float LevelCritPerLevel = 0.01f;
        public const int LevelObservationMaxLevel = 20;
        public const float LevelObservationBase = 0.8f;
        public const float LevelObservationSpan = 0.4f;
        public const float LevelWeaponDamagePerLevel = 0.12f;

        public static float LevelHpScale(int level) => 1f + Level(level) * LevelHpPerLevel;
        public static float LevelArmourScale(int level) => 1f + Level(level) * LevelArmourPerLevel;
        public static float LevelArmourHpScale(int level) => 1f + Level(level) * LevelArmourHpPerLevel;
        public static float LevelSkinScale(int level) => 1f + Level(level) * LevelSkinPerLevel;
        public static float LevelCritFlat(int level) => Level(level) * LevelCritPerLevel;

        /// <summary><c>observ += min(param1, 20) * (0.8 + random * 0.4)</c> (<c>:282</c>).</summary>
        public static float LevelObservationBonus(int level, float roll01)
        {
            float capped = level > LevelObservationMaxLevel ? LevelObservationMaxLevel : Mathf.Max(0, level);
            float roll = Mathf.Clamp01(roll01);
            return capped * (LevelObservationBase + roll * LevelObservationSpan);
        }

        public static float LevelWeaponDamageScale(int level) => 1f + Level(level) * LevelWeaponDamagePerLevel;

        static int Level(int level) => level > 0 ? level : 0;

        /// <summary>
        /// AS3 <c>UnitTurret.setPos</c> (<c>:334-341</c>) probes the support tile 50 px above the
        /// mount's feet: <c>loc.getAbsTile(X, Y - 50)</c> in Flash's y-down space. In the port's
        /// y-up room pixels that is 50 px UP from the feet.
        /// </summary>
        public const float OsnovaProbeOffsetPixels = 50f;

        /// <summary>
        /// <c>UnitTurret.control()</c> (<c>:640-643</c>): the mount dies when its recorded support
        /// tile is non-solid. AS3 tests <c>osnova.phis == 0</c>; in the port's model every solid
        /// (phis 1/2) is <see cref="TilePhysicsType.Wall"/> while air, platform and stair are
        /// phis 0 — and a missing tile is the oracle's out-of-bounds sentinel with <c>phis = 0</c>.
        /// </summary>
        public static bool SupportTileLost(TileData tile)
            => tile == null || tile.physicsType != TilePhysicsType.Wall;

        /// <summary>
        /// <c>UnitTurret.command("port", "x:y")</c> (<c>UnitTurret.as:481-489</c>):
        /// <c>((int(x) + 0.5) * tileX, (int(y) + 1) * tileY)</c> in AS3 room-local pixels (y down),
        /// converted to the port's y-up room-local pixels.
        /// </summary>
        public static Vector2 PortDestinationRoomLocalPixels(int tileX, int tileY, int roomHeightTiles, int borderOffsetTiles)
        {
            int border = borderOffsetTiles > 0 ? borderOffsetTiles : 0;
            float tile = WorldConstants.TILE_SIZE;
            return new Vector2(
                (tileX + border + 0.5f) * tile,
                (roomHeightTiles - border - tileY - 1) * tile);
        }

        /// <summary>AS3 <c>UnitTurret.otryv()</c> spawns <c>newPart("iskr_bul", 20)</c> (<c>:449</c>).</summary>
        public const int OtryvSparkCount = 20;

        /// <summary>AS3 <c>UnitTurret.hack(0)</c> parks the barrel at <c>Math.PI / 2</c> (<c>:391</c>).</summary>
        public const float HackParkedRot = TurretSweepMath.HiddenParkedRot;

        /// <summary>
        /// AS3 <c>UnitTurret.turrettip</c> from the definition id — <c>UnitTurret.as:94</c> composes
        /// <c>id = "turret" + this.turrettip</c>, so the id carries the mount: 0 floor, 1 land, 2 wall,
        /// 3 arm, 4 combat, 5 boss. <c>hturret</c>/<c>hturret2</c> keep tip 0 (they set
        /// <c>this.hidden</c>, :78-85).
        ///
        /// <para>Returns -1 for an id that is not a turret row, so a caller never mistakes a
        /// non-turret for the floor mount.</para>
        /// </summary>
        public static int TipOfDefinitionId(string unitId)
        {
            if (string.IsNullOrEmpty(unitId)) return -1;
            string id = unitId.ToLowerInvariant();
            if (!id.StartsWith(IdPrefix, StringComparison.Ordinal)) return -1;

            string digits = id.Substring(IdPrefix.Length);
            if (digits.Length == 0) return 0; // the family template `turret` is the floor mount

            return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int tip)
                ? tip
                : -1;
        }

        /// <summary>
        /// The half-plane a placement's <c>@vis</c> aims the mount at — <c>UnitTurret.putLoc</c>'s
        /// <c>aRot</c> tables (:201-231):
        /// <c>right</c>→<c>[45,-45]</c>, <c>left</c>→<c>[135,-135]</c>, <c>up</c>→<c>[-45,-135]</c>,
        /// <c>down</c>→<c>[45,135]</c>, each swept against <c>vKonus = Math.PI / 2</c> (:204), so the
        /// sweep covers the whole half-plane named.
        ///
        /// <para><b>An absent value is <see cref="EnemySensors.VisionCone.All"/>, not
        /// <c>Horizontal</c>.</b> Without an override the table stays the <b>four diagonals</b>
        /// <c>[45,135,-135,-45]</c> (<c>:203</c>), and a ±45° cone around each of those covers all four
        /// quadrants in turn — the aggregate is the whole plane. The port used to keep the facing the
        /// placement rolled, i.e. one hemisphere, which is what made a ceiling mount with its barrel
        /// hanging down unable to see the floor it was aimed at. Returns <c>null</c> only for a value
        /// the oracle's four <c>if</c>s do not name, so the caller can report it rather than treat it as
        /// absent.</para>
        /// </summary>
        public static EnemySensors.VisionCone? ConeForVis(string vis)
        {
            switch (vis)
            {
                case "right":
                case "left":
                    return EnemySensors.VisionCone.Horizontal;
                case "up":
                    return EnemySensors.VisionCone.Up;
                case "down":
                    return EnemySensors.VisionCone.Down;
                case null:
                case "":
                    return EnemySensors.VisionCone.All;
                default:
                    return null;
            }
        }

        /// <summary>
        /// The horizontal side a placement's <c>@vis</c> turns the mount to. Only the two horizontal
        /// tables have a side: <c>right</c> is <c>[45,-45]</c> and <c>left</c> is <c>[135,-135]</c>.
        /// <c>up</c>/<c>down</c> are vertical half-planes with no side, so the facing the placement
        /// already resolved is returned unchanged.
        /// </summary>
        public static int FacingForVis(string vis, int currentFacing)
        {
            switch (vis)
            {
                case "right": return 1;
                case "left": return -1;
                default: return currentFacing;
            }
        }

        /// <summary>
        /// AS3 <c>UnitTurret.as:46-65</c> — the <c>tr</c> that names the weapon row:
        /// <code>
        /// if(param4 &amp;&amp; param4.tr) tr = param4.tr;                    // the saved object — not modelled
        /// else if(param3 &amp;&amp; param3.@tr.length()) tr = param3.@tr;    // the placement node
        /// else if(param2 &lt; 10) tr = floor(random*3+1);                   // locDifLevel bands
        /// else if(param2 &lt; 15) tr = floor(random*5+1);
        /// else tr = floor(random*7+1);
        /// </code>
        /// <para><b>The band roll takes the caller's draw.</b> AS3's <c>Math.random()</c> is Flash's
        /// unseeded global; the port's equivalent is <c>UnityEngine.Random</c>, and passing it in as a
        /// function keeps the band assertable without a scene.</para>
        /// </summary>
        /// <param name="authoredTr">The placement node's <c>tr</c> attribute, or null/empty.</param>
        /// <param name="locationDifficulty">AS3 <c>locDifLevel</c>.</param>
        /// <param name="roll01">A draw in [0,1). Used only when no <c>tr</c> is authored.</param>
        public static int Tr(string authoredTr, float locationDifficulty, Func<float> roll01)
        {
            if (!string.IsNullOrEmpty(authoredTr) &&
                int.TryParse(authoredTr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int authored))
            {
                return authored;
            }

            int difficulty = (int)locationDifficulty;
            int span = difficulty < 10 ? 3 : (difficulty < 15 ? 5 : 7);
            return (int)(roll01() * span) + 1;
        }

        /// <summary>
        /// The weapon id a mount of this <c>tr</c> holds — <c>UnitTurret.as:126-127</c>'s
        /// <c>new Weapon(this, "turret" + this.tr)</c>. Note the span of the shipped table: 1-7 from the
        /// difficulty bands, plus <c>turret10</c>, which is what the three <c>bossturret</c> placements
        /// author.
        /// </summary>
        public static string WeaponId(int tr)
        {
            return IdPrefix + tr.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>AS3 <c>UnitTurret.damage():498</c> — transient shield pool raised on <c>turret3</c>.</summary>
        public const float ArmoredTurretShieldHp = 1000f;

        /// <summary>AS3 <c>UnitTurret.damage():499</c> — flat shield armour added on frontal hits to <c>turret3</c>.</summary>
        public const float ArmoredTurretShieldArmor = 25f;

        /// <summary>AS3 <c>UnitTurret.damage():505</c> — melee rear-flank threshold in room pixels.</summary>
        public const float ArmoredTurretMeleeBehindThresholdPx = 25f;

        /// <summary>
        /// AS3 <c>UnitTurret.damage()</c> (<c>UnitTurret.as:496-515</c>): computes the armoured turret's
        /// (<c>turret3</c>) directional shield armour rating for an incoming hit.
        ///
        /// <list type="bullet">
        ///   <item>Non-bullet / blast hits (<paramref name="hasBullet"/> false and not melee): shield
        ///     stays at <see cref="ArmoredTurretShieldArmor"/> (<c>25</c>).</item>
        ///   <item>Melee hits (<paramref name="isMeleeWeapon"/> true): bypassed (<c>0</c>) when the
        ///     attacker is more than <c>25 px</c> behind the shielded front
        ///     (<c>(turretX - attackerX) * storona &gt; 25</c>), or when attacker position is unknown
        ///     and the swing travels in the facing direction (<c>incomingDirX * storona &gt; 0</c>).</item>
        ///   <item>Ranged bullet hits: bypassed (<c>0</c>) when the projectile travels in the same
        ///     horizontal direction as the turret's facing (<c>incomingDirX * storona &gt; 0</c>, i.e.
        ///     hitting from behind the mount), otherwise <c>25</c>.</item>
        /// </list>
        /// </summary>
        public static float ResolveArmoredTurretShieldArmor(
            int facingSign,
            bool hasBullet,
            bool isMeleeWeapon,
            float turretXPx,
            bool hasAttackerX,
            float attackerXPx,
            float incomingDirX)
        {
            int storona = facingSign < 0 ? -1 : 1;

            if (isMeleeWeapon)
            {
                if (hasAttackerX)
                {
                    return (turretXPx - attackerXPx) * storona > ArmoredTurretMeleeBehindThresholdPx
                        ? 0f
                        : ArmoredTurretShieldArmor;
                }

                return incomingDirX * storona > 0f ? 0f : ArmoredTurretShieldArmor;
            }

            if (!hasBullet)
            {
                return ArmoredTurretShieldArmor;
            }

            return incomingDirX * storona > 0f ? 0f : ArmoredTurretShieldArmor;
        }
    }
}
