using UnityEngine;
using System.Collections.Generic;
using PFE.ModAPI;
using PFE.Data.Definitions;

namespace PFE.Systems.Map
{
    /// <summary>
    /// Room template ScriptableObject.
    /// Defines the layout and properties of a room type.
    /// From AS3: Room class with XML data.
    /// </summary>
    [CreateAssetMenu(fileName = "RoomTemplate", menuName = "PFE/Map/Room Template")]
    public class RoomTemplate : ScriptableObject, IGameContent
    {
        // Identification
        [Header("Identification")]
        public string id;
        [Tooltip("Room collection/folder this template came from, e.g. Base, Camp, Stable. Used to disambiguate duplicate AS3 room IDs.")]
        public string sourceCollectionId = "";

        // IGameContent
        string IGameContent.ContentId => GetContentId();
        ContentType IGameContent.ContentType => ContentType.RoomTemplate;
        [Tooltip("Room type: beg0, pass, roof, vert, surf, etc.")]
        public string type;  // beg0, pass, roof, etc.

        /// <summary>
        /// Room canvas in tiles. 48x25 is the authored AS3 grid and the default for every imported
        /// room; a mod land may declare its own, in which case every room of that land shares it
        /// (the door slots are anchored to the room's own walls, so two neighbours only align when
        /// the walls coincide).
        /// </summary>
        [Header("Canvas")]
        [Tooltip("Room canvas width in tiles (48 = authored AS3 grid)")]
        public int width = WorldConstants.ROOM_WIDTH;

        [Tooltip("Room canvas height in tiles (25 = authored AS3 grid)")]
        public int height = WorldConstants.ROOM_HEIGHT;

        // Position (for specific levels)
        [Header("Position (Specific Levels Only)")]
        public Vector3Int fixedPosition = new Vector3Int(-1, -1, -1);

        // Difficulty
        [Header("Difficulty")]
        [Range(0, 20)]
        public int difficultyLevel = 0;

        // Instance limits
        [Header("Generation")]
        [Tooltip("Maximum instances in random world (kol in AS3)")]
        public int maxInstances = 2;

        [Tooltip("Can be randomly selected (rnd in AS3)")]
        public bool allowRandom = true;

        [Tooltip("Authored/fixed-map room. These rooms should be placed by specific-map logic, not random land generation.")]
        public bool specificMapOnly = false;

        // Background layer
        [Header("Background Layer")]
        [Tooltip("Background room ID (creates parallax layer)")]
        public string backgroundRoomId = "";

        [Tooltip("Background decoration entries from AS3 <back> tags")]
        public List<BackgroundDecorationData> backgroundDecorations = new List<BackgroundDecorationData>();

        // Door configuration. The AS3 oracle is a 22-entry array (Location.as:605-641); slots 0..21 are
        // meaningful and the array is allocated with slack to 24. Partner slot of i is i +/- 11.
        //   0-5   Right side   (partner 11-16)
        //   6-10  Bottom side  (partner 17-21)
        //   11-16 Left side    (partner 0-5)
        //   17-21 Top side     (partner 6-10)
        // A previous comment here claimed "12-17 = Left, 18-23 = Top" and 24 meaningful slots. That is
        // wrong, and the code in WorldBuilder/DoorMatchMath follows the oracle, not the comment.
        // See docs/LandGameplayLoop/03_GAP_LEDGER.md §10 (D7) and 05_VERIFICATION_AND_QUIRKS.md Q8.
        [Header("Doors")]
        [Tooltip("Door quality per slot. AS3: 0-5 right, 6-10 bottom, 11-16 left, 17-21 top")]
        [Range(0, 5)]
        public int[] doorQuality = new int[24];

        // Tile data (stored as strings matching AS3 format)
        // Each row is a string of 48 characters
        [Header("Tiles")]
        [Tooltip("27 rows, each 48 characters representing tile types")]
        [TextArea(27, 50)]
        public string tileDataString = "";

        // Objects
        [Header("Objects")]
        public List<ObjectSpawnData> objects = new List<ObjectSpawnData>();

        // Spawn points
        [Header("Spawn Points")]
        public List<SpawnPointData> spawnPoints = new List<SpawnPointData>();

        // Environment
        [Header("Environment")]
        public RoomEnvironmentData environment = new RoomEnvironmentData();

        public string GetContentId()
        {
            return string.IsNullOrWhiteSpace(sourceCollectionId)
                ? id
                : $"{sourceCollectionId}/{id}";
        }

        /// <summary>
        /// Parse tile data string into 2D array.
        /// Each character represents a tile type.
        /// </summary>

        public TileData[,] ParseTiles(TileFormDatabase formDb)
        {
            int canvasWidth = width > 0 ? width : WorldConstants.ROOM_WIDTH;
            int canvasHeight = height > 0 ? height : WorldConstants.ROOM_HEIGHT;

            if (string.IsNullOrWhiteSpace(tileDataString))
                return new TileData[canvasWidth, canvasHeight];

            string[] rows = tileDataString.Replace("\r\n", "\n").Split('\n');
            return TileDecoder.ParseRoom(rows, formDb, false, canvasWidth, canvasHeight);
        }
        /// <summary>
        /// Parse single tile character into TileData.
        /// From AS3: Location.dec() function
        ///
        /// Tile Character Reference (from AS3 XML data):
        /// . = Air (walkable, empty)
        /// C = Ceiling/Wall (solid, blocks movement)
        /// E = Empty/Wall Air (air but visually distinct)
        /// K = Killer/Hazard (damages player)
        /// Б = Russian 'Be' - Wall/solid block
        /// А = Russian 'A' - Platform or special floor
        /// H = Heavy/Dense wall
        /// _ = Air (alternative empty space)
        /// * = Hazard/special
        /// - = Platform/walkable surface
        /// </summary>
        private TileData ParseTileChar(int x, int y, char tileChar)
        {
            TileData tile = new TileData
            {
                gridPosition = new Vector2Int(x, y)
            };

            // Handle underscore and dot as air (most common)
            if (tileChar == '_' || tileChar == '.')
            {
                tile.physicsType = TilePhysicsType.Air;
                return tile;
            }

            // Parse tile character (extended version for AS3 XML)
            switch (tileChar)
            {
                // Air/Empty tiles
                case 'A':  // Air (explicit)
                case 'E':  // Empty air variant
                    tile.physicsType = TilePhysicsType.Air;
                    break;

                // Wall/Solid tiles
                case 'C':  // Ceiling/Wall (most common wall type)
                case 'B':  // Block/Wall
                case 'H':  // Heavy wall
                    tile.physicsType = TilePhysicsType.Wall;
                    tile.indestructible = false;
                    tile.hitPoints = 1000;
                    tile.SetFrontGraphic("tWall1");
                    tile.visualId = 1;
                    break;

                // Russian characters (common in XML)
                case 'Б':  // Russian 'Be' - Wall/solid block
                    tile.physicsType = TilePhysicsType.Wall;
                    tile.indestructible = true;
                    tile.hitPoints = 5000;
                    tile.SetFrontGraphic("tWallHeavy");
                    tile.visualId = 2;
                    break;
                case 'А':  // Russian 'A' - Platform or special floor
                case 'Г':  // Russian 'G' - Platform variant
                    tile.physicsType = TilePhysicsType.Platform;
                    tile.SetFrontGraphic("tPlat1");
                    tile.visualId = 10;
                    break;

                // Platform tiles
                case 'P':  // Platform
                case '-':  // Platform variant
                case 'F':  // Floor variant
                case 'G':  // Ground/platform variant
                case 'J':  // Jump-through platform variant
                case 'I':  // Additional platform marker from AS3 dumps (Latin I)
                case 'І':  // Additional platform marker from AS3 dumps (Cyrillic І)
                    tile.physicsType = TilePhysicsType.Platform;
                    tile.SetFrontGraphic("tPlat1");
                    tile.visualId = 10;
                    break;

                case 'L':  // Ladder/line support tile (treated as wall for collision safety)
                case ';':  // Rare punctuation tile from AS3 dumps, treated as wall variant
                    tile.physicsType = TilePhysicsType.Wall;
                    tile.indestructible = false;
                    tile.hitPoints = 1000;
                    tile.SetFrontGraphic("tWall1");
                    tile.visualId = 1;
                    break;

                // Stair/Slope tiles
                case 'S':  // Stair
                    tile.physicsType = TilePhysicsType.Stair;
                    tile.SetFrontGraphic("tStair1");
                    tile.visualId = 20;
                    break;
                case '/':  // Slope up (low-left to high-right)
                    tile.physicsType = TilePhysicsType.Stair;
                    tile.slopeType = 1;
                    tile.SetFrontGraphic("tSlope1");
                    tile.visualId = 30;
                    break;
                case '\\':  // Slope down (high-left to low-right)
                    tile.physicsType = TilePhysicsType.Stair;
                    tile.slopeType = -1;
                    tile.SetFrontGraphic("tSlope2");
                    tile.visualId = 31;
                    break;

                // Hazard tiles
                case 'K':  // Killer/Hazard
                case '*':  // Hazard variant
                    tile.physicsType = TilePhysicsType.Wall;
                    tile.material = MaterialType.Default;  // TODO: Add Hazard material type
                    tile.SetFrontGraphic("tHazard");
                    tile.visualId = 50;
                    break;

                // Special tiles
                case 'D':  // Door
                    tile.physicsType = TilePhysicsType.Platform;
                    tile.SetFrontGraphic("tDoor");
                    tile.visualId = 100;
                    break;

                default:
                    // Default unknown tiles to air (safer than wall)
                    tile.physicsType = TilePhysicsType.Air;
                    Debug.LogWarning($"Unknown tile character '{tileChar}' at ({x}, {y}), defaulting to air");
                    break;
            }

            return tile;
        }

        /// <summary>
        /// Check if this is a starting room template.
        /// </summary>
        public bool IsStartingRoom()
        {
            return type == "beg0" || type == "beg1";
        }

        /// <summary>
        /// Check if this is an ending room template.
        /// </summary>
        public bool IsEndingRoom()
        {
            return type == "end" || type == "end1";
        }
    }

    /// <summary>
    /// Object spawn data for room templates.
    /// From AS3: XML obj elements
    /// </summary>
    [System.Serializable]
    public class ObjectSpawnData
    {
        public string type;  // box, unit, door, obj, decor, area
        public string id;    // Specific object ID
        public string definitionId;
        public MapObjectDefinition definition;
        public Vector2Int tileCoord;
        public string code;
        public string uid;
        public List<MapObjectAttributeData> attributes = new List<MapObjectAttributeData>();
        public List<MapObjectItemData> items = new List<MapObjectItemData>();
        public List<MapObjectScriptData> scripts = new List<MapObjectScriptData>();
        [TextArea(3, 20)]
        public string parameters;  // XML attributes as string

        public void EnsureStructuredData()
        {
            if (string.IsNullOrWhiteSpace(definitionId) && !string.IsNullOrWhiteSpace(id))
            {
                definitionId = id;
            }

            if ((attributes == null || attributes.Count == 0) && !string.IsNullOrWhiteSpace(parameters))
            {
                attributes = MapObjectDataUtility.ParseLegacyParameters(parameters, out string parsedCode, out string parsedUid);
                if (string.IsNullOrEmpty(code))
                {
                    code = parsedCode;
                }

                if (string.IsNullOrEmpty(uid))
                {
                    uid = parsedUid;
                }
            }

            attributes ??= new List<MapObjectAttributeData>();
            items ??= new List<MapObjectItemData>();
            scripts ??= new List<MapObjectScriptData>();
        }

        public string GetAttribute(string key, string defaultValue = "")
        {
            EnsureStructuredData();

            if (string.Equals(key, "code", System.StringComparison.OrdinalIgnoreCase))
            {
                return string.IsNullOrEmpty(code) ? defaultValue : code;
            }

            if (string.Equals(key, "uid", System.StringComparison.OrdinalIgnoreCase))
            {
                return string.IsNullOrEmpty(uid) ? defaultValue : uid;
            }

            return MapObjectDataUtility.GetAttribute(attributes, key, defaultValue);
        }

        public string GetResolvedDefinitionId()
        {
            if (definition != null && !string.IsNullOrWhiteSpace(definition.objectId))
            {
                return definition.objectId;
            }

            if (!string.IsNullOrWhiteSpace(definitionId))
            {
                return definitionId;
            }

            return id ?? string.Empty;
        }

        public void ApplyResolvedDefinition(MapObjectDefinition resolvedDefinition)
        {
            definition = resolvedDefinition;
            if (resolvedDefinition != null && !string.IsNullOrWhiteSpace(resolvedDefinition.objectId))
            {
                definitionId = resolvedDefinition.objectId;
                if (string.IsNullOrWhiteSpace(type))
                {
                    type = resolvedDefinition.GetResolvedPlacementType();
                }
            }
        }

        public void RefreshLegacyParameters()
        {
            EnsureStructuredData();
            parameters = MapObjectDataUtility.BuildLegacyParameters(code, uid, attributes);
        }
    }

    /// <summary>
    /// Spawn point data for room templates.
    /// </summary>
    [System.Serializable]
    public class SpawnPointData
    {
        public Vector2Int tileCoord;
        public SpawnType type;
        public string unitId = "";  // For enemy spawns
        public float facingDirection = 1f;
    }

    /// <summary>
    /// Room environment data for templates.
    /// </summary>
    [System.Serializable]
    public class RoomEnvironmentData
    {
        public string musicTrack = ""; // empty = keep current track; set to a valid ID from MusicCatalog
        public string colorScheme = "";
        public string backgroundColorScheme = "";
        public string backgroundWall = "";
        public int backgroundForm = 0;
        public bool transparentBackground = false;
        public bool hasSky = false;
        public int borderType = 1;
        public bool noBlackReveal = false;
        public float visibilityMultiplier = 1f;

        /// <summary>
        /// AS3 <c>&lt;options zoom="N"&gt;</c> → <c>Location.zoom</c> (<c>Location.as:151</c>,
        /// <c>:522-525</c>), which <c>buildLoc</c> applies as <c>limX *= zoom; limY *= zoom</c>
        /// (<c>:706-709</c>).
        ///
        /// <para><b>What it actually is: a bigger movement box, not a camera zoom.</b> The oracle reads
        /// <c>zoom</c> in exactly three places — those two multiplications and the HP-bar scale
        /// (<c>Unit.as:3036-3038</c>, <c>UnitThunderTurret.as:142-144</c>). The tile grid is
        /// <i>not</i> scaled, so a <c>zoom="3"</c> room keeps its authored 48×25 cells at 40 px in the
        /// corner of a 5760×3000 playfield. With <c>sky="1"</c> the rest is open sky, which is exactly
        /// how the Thunder Head arena is meant to read: the colossus's own <c>limX/limY</c> are
        /// 5760×3000, i.e. the same rectangle, and its 6000×3000 body only fits because of this.</para>
        ///
        /// <para><b>Exactly one shipped room authors it</b> — <c>rooms_thunder/room_0_0</c>
        /// (<c>RoomsSerial2.as:7518</c>). It is therefore implemented as a general field rather than a
        /// Thunder Head special case, but no other room can exercise it, so the risk of the change is
        /// bounded by <c>worldScale == 1</c> being a no-op.</para>
        ///
        /// <para><b>How the port expresses it.</b> <c>RoomGenerator.GenerateRoom</c> multiplies the
        /// room's tile dimensions by this and leaves the authored cells in the top-left of the larger
        /// grid — the structural equivalent of <c>limX *= zoom</c>, so every consumer that already
        /// reads <c>room.width * TILE_SIZE</c> (boundary exit, camera, the turret arena gate, pets,
        /// telekinesis, replication) becomes correct without a second rule. A float rather than an int
        /// because AS3 assigns the XML attribute straight onto a <c>Number</c>.</para>
        /// </summary>
        public float worldScale = 1f;

        public int lightsOn = 0;
        public bool returnsToDarkness = false;

        /// <summary>
        /// AS3 <c>Location.destroyOn</c> — false when the room authors <c>&lt;options desoff="1"&gt;</c>.
        /// See <c>RoomEnvironment.destroyOn</c> for what false does to a hit; this is the authored half.
        /// </summary>
        public bool destroyOn = true;

        /// <summary>
        /// AS3 <c>Location.levitOn</c> — <b>false</b> when the room authors
        /// <c>&lt;options levitoff="1"&gt;</c>.
        ///
        /// <para><b>The authored half of the same pair as <see cref="destroyOn"/>.</b> The importer
        /// writes it (<c>AS3ToUnityConverter</c>), <c>RoomPopulator</c> carries it onto the runtime
        /// <see cref="PFE.Systems.Map.RoomEnvironment"/>, and <c>sp_kdash</c> is its only reader
        /// (<c>Spell.as:338</c>) — see <c>RoomEnvironment.levitationOff</c> for why the field stores the
        /// <i>negative</i> flag.</para>
        /// </summary>
        public bool levitationOff = false;

        /// <summary>
        /// AS3 <c>Location.portOn</c> — <b>false</b> when the room authors
        /// <c>&lt;options portoff="1"&gt;</c> (<c>Location.as:487-490</c>).
        ///
        /// <para><b>The authored half of the third restriction pair.</b> The importer writes it, the
        /// generator carries it onto the runtime <see cref="PFE.Systems.Map.RoomEnvironment"/>, and it
        /// has two readers that must agree: the teleport spell's gate and the challenge room's
        /// <c>termh</c> help page (<c>restr_port</c>). Stored as the negative flag for the reason
        /// <see cref="levitationOff"/> documents — an absent field must deserialize to "allowed".</para>
        /// </summary>
        public bool teleportOff = false;

        /// <summary>
        /// AS3 <c>Location.petOn</c> — <b>false</b> when the room authors
        /// <c>&lt;options petoff="1"&gt;</c> (<c>Location.as:495-498</c>).
        ///
        /// <para><b>Only the authored half.</b> Two other rules clear the same flag on a room that
        /// authors nothing — a conf-2 land's cells below the top two rows (<c>Land.as:568-571</c>) and
        /// every challenge room whose <c>&lt;prob&gt;</c> is not <c>tip="2"</c>
        /// (<c>Probation.as:100-103</c>) — so the runtime flag is the OR of three sources and this field
        /// is one of them. See <see cref="PFE.Systems.Map.RoomEnvironment.petsOff"/>.</para>
        /// </summary>
        public bool petsOff = false;

        /// <summary>
        /// AS3 <c>Location.bezdna</c> (<c>Location.as:143</c>, default <c>false</c>) — <b>true</b> when the
        /// room authors <c>&lt;options bezdna="1"&gt;</c> (<c>Location.as:430-432</c>).
        ///
        /// <para><b>A POSITIVE flag, unlike the three restriction flags above.</b> AS3's declaration
        /// default is already <c>false</c>, so an absent field deserializing to <c>false</c> is the
        /// correct answer and there is no pair to invert — the negative-flag trick exists only where the
        /// oracle's default is <c>true</c>.</para>
        ///
        /// <para><b>Only the authored half.</b> The other source is code, not XML: conf 3's
        /// <c>pass</c> column is marked bottomless by <c>Land.as:254</c> on the generated
        /// <c>Location</c>, which reaches the runtime flag through
        /// <see cref="PFE.Systems.Map.WorldBuilder"/> rather than through this field. See
        /// <see cref="PFE.Systems.Map.RoomEnvironment.bezdna"/> for what it does.</para>
        ///
        /// <para><b>Read from the room's own <c>&lt;options&gt;</c> only.</b> <c>Location.as:376-387</c>
        /// seeds twelve fields from the land's <c>&lt;act&gt;</c> and <c>bezdna</c> is not one of them,
        /// so the converter passes <c>null</c> for the inherited table — a land that authored
        /// <c>bezdna</c> would be ignored by the oracle too.</para>
        /// </summary>
        public bool bezdna = false;

        public int waterLevel = 100;
        public int waterType = 0;
        public float waterOpacity = 0f;
        public float waterDamage = 0f;
        public int waterDamageType = 7;
        public float radiation = 0f;
        public float radiationDamage = 0f;

        /// <summary>
        /// AS3 <c>&lt;options wrad="…"&gt;</c> → <c>Location.wrad</c> — the radiation absorbed while
        /// <b>submerged</b> in this room (<c>UnitPlayer.as:906-910</c>).
        ///
        /// <para><b>Default 1, not 0</b> (<c>Location.as:159</c>, <c>LandAct.as:62</c>): water is
        /// radioactive by default in the oracle. The importer resolves the room's own attribute first
        /// and then the land's, exactly as <c>Location.buildLoc</c> does, and only falls back to the
        /// declaration default when neither authors one.</para>
        /// </summary>
        public float waterRadiation = 1f;
        public int darkness = 0;

        /// <summary>
        /// AS3 <c>&lt;options entip="…"&gt;</c> → <c>Location.tipEnemy</c>
        /// (<c>Location.as:466-469</c>). <c>-1</c> means the room did not author one, which is AS3's own
        /// default (<c>Location.as:217</c>) and the value <c>Land.setLocDif</c> tests with
        /// <c>if(param1.tipEnemy &lt; 0)</c> before rolling a biome-appropriate tier.
        ///
        /// <para><b>Not inherited from the land.</b> <c>Location.buildLoc</c> reads this off
        /// <c>nroom.options</c> only — there is no land-level <c>entip</c> anywhere in the oracle — which
        /// is why the importer passes no inherited-options table for it.</para>
        ///
        /// <para>44 of the 640 shipped rooms author one (28× <c>0</c>, 8× <c>1</c>, 4× <c>2</c>, 1× <c>3</c>,
        /// 3× <c>6</c>). It is the single largest input to <c>randomUnit</c> after the biome, so losing it
        /// does not just change numbers — it changes <i>which family</i> a room spawns.</para>
        /// </summary>
        public int tipEnemy = -1;

        /// <summary>
        /// AS3 <c>&lt;options kolspawn="…"&gt;</c> → <c>Location.kolEnSpawn</c>
        /// (<c>Location.as:502-505</c>). <c>-1</c> means "not authored", distinct from an authored
        /// <c>0</c>: <c>setLocDif</c> only seeds <c>kolEnSpawn</c> when it is <c>0</c>
        /// (<c>Land.as:1061</c>), so an authored <c>0</c> still takes the roll while "absent" must not
        /// overwrite the field's default.
        /// </summary>
        public int kolEnSpawn = -1;

        /// <summary>
        /// AS3 <c>&lt;options spawn="…"&gt;</c> → <c>Location.tipSpawn</c>
        /// (<c>Location.as:498-501</c>), the group id the room's <c>enspawn</c> alarm points use.
        /// Empty means "not authored"; AS3's own default is <c>"enl2"</c>
        /// (<c>Location.as:223</c>), which <c>RoomPopulator</c> substitutes.
        /// </summary>
        public string spawnGroupId = "";
    }

    /// <summary>
    /// Background decoration placement from AS3 <back> entries.
    /// </summary>
    [System.Serializable]
    public class BackgroundDecorationData
    {
        public string id;
        public Vector2Int tileCoord;
    }
}
