using System;

namespace PFE.Systems.Map
{
    /// <summary>
    /// Room environment settings (water, lava, lighting, etc.).
    /// From AS3: Location environment properties.
    /// </summary>
    [Serializable]
    public class RoomEnvironment
    {
        // Audio
        public string musicTrack = ""; // empty = keep current track; set to a valid ID from MusicCatalog

        /// <summary>
        /// AS3 <c>Location.postMusic</c> — lands with <c>options postmusic='1'</c> suppress enemy
        /// combat music in their rooms (<c>Unit.as:4715</c>).
        /// </summary>
        public bool postMusic = false;

        // Visual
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
        /// AS3 <c>Location.zoom</c> — the room's <b>movement box</b> multiplier
        /// (<c>&lt;options zoom="N"&gt;</c>, <c>Location.as:706-709</c>).
        ///
        /// <para><b>Read this as "the room is N times bigger than its tile grid", not as a camera
        /// setting.</b> <c>RoomGenerator.GenerateRoom</c> has already multiplied <c>width</c>/<c>height</c>
        /// by it by the time a room exists, so every consumer of <c>room.width * TILE_SIZE</c> is
        /// correct without consulting this field. It is carried here so a renderer or a diagnostic can
        /// tell "this room is 144 cells wide because it is a 48-cell room at zoom 3" from "this room was
        /// authored 144 cells wide" — two states that are otherwise indistinguishable, and the second
        /// one has different art.</para>
        ///
        /// <para>1 everywhere except the Thunder Head arena.</para>
        /// </summary>
        public float worldScale = 1f;

        public int lightsOn = 0;
        public bool returnsToDarkness = false;

        /// <summary>
        /// AS3 <c>Location.destroyOn</c> — <b>false in a room authored <c>&lt;options desoff="1"&gt;</c></b>
        /// (<c>Location.as:209</c> default, <c>:488-492</c> the override).
        ///
        /// <para><b>What false does.</b> <c>Location.hitTile</c> short-circuits at <c>:2513</c>: a hit
        /// against a tile still above 500 hp leaves a decal and is then thrown away. The wall scars but
        /// never yields, which is how the game seals a room without making its walls
        /// <c>indestruct</c> — and why a <c>desoff</c> room's walls still show every bullet hole the
        /// player put in them.</para>
        ///
        /// <para><b>Default true</b> is AS3's own (<c>Location.as:209</c>), so a room that authors
        /// nothing behaves exactly as it did before this field existed.</para>
        /// </summary>
        public bool destroyOn = true;

        /// <summary>
        /// AS3 <c>Location.levitOn</c> (<c>Location.as:203</c>, default <c>true</c>) — <b>false in a room
        /// authored <c>&lt;options levitoff="1"&gt;</c></b> (<c>Location.as:483-486</c>).
        ///
        /// <para><b>Stored as the NEGATIVE flag, and that is deliberate.</b> A serialized <c>bool</c> that
        /// is absent from an existing asset deserializes to <c>false</c>, not to its C# initializer — so
        /// a <c>levitationOn = true</c> field would have silently turned levitation OFF in every room
        /// converted before this field existed, and <c>sp_kdash</c> would do nothing anywhere. The
        /// oracle's flag is positive; the port stores the exception (<c>levitoff</c> present) so the
        /// absent case is the permissive one, matching <see cref="destroyOn"/>'s <c>desoff</c> pattern.
        /// </para>
        ///
        /// <para><b>Read by <c>sp_kdash</c> only</b> (<c>Spell.as:338</c>): <c>cast_kdash</c> returns
        /// without dashing in such a room. Every other levitation consumer is the player's own perk,
        /// which the oracle does not gate on this flag.</para>
        /// </summary>
        public bool levitationOff = false;

        /// <summary>
        /// AS3 <c>Location.portOn</c> (<c>Location.as:205</c>, default <c>true</c>) — <b>false in a room
        /// authored <c>&lt;options portoff="1"&gt;</c></b> (<c>Location.as:487-490</c>).
        ///
        /// <para><b>Stored as the negative flag for the same reason as <see cref="levitationOff"/>:</b>
        /// a serialized <c>bool</c> absent from an existing asset deserializes to <c>false</c>, so a
        /// positive <c>teleportOn = true</c> would have switched teleportation OFF in every room
        /// converted before the field existed. The absent case must be the permissive one.</para>
        ///
        /// <para><b>What false does.</b> The teleport spell (<c>sp_teleport</c>) refuses to cast: AS3
        /// <c>Spell.cast_teleport</c> returns before placing the player. It is also what the room's
        /// <c>termh</c> help page lists as <c>restr_port</c> — the two readers must agree, so both read
        /// this one field rather than re-parsing the option.</para>
        /// </summary>
        public bool teleportOff = false;

        /// <summary>
        /// AS3 <c>Location.petOn</c> (<c>Location.as:207</c>, default <c>true</c>) — <b>false</b> in a room
        /// authored <c>&lt;options petoff="1"&gt;</c> (<c>Location.as:495-498</c>), in every conf-2 cell
        /// below the top two rows (<c>Land.as:568-571</c>), and in <b>every challenge room that is not a
        /// boss room</b> (<c>Probation.as:100-103</c>: <c>if(this.tip != 2) this.loc.petOn = false</c>).
        ///
        /// <para><b>Stored as the negative flag</b>, like <see cref="levitationOff"/> and
        /// <see cref="teleportOff"/>: a serialized <c>bool</c> missing from an existing asset reads
        /// <c>false</c>, and the permissive answer must be the absent one.</para>
        ///
        /// <para><b>Three consumers, all in the pet layer</b>: <c>PetCompanion.PetsAllowedProvider</c>
        /// refuses a call (<c>noPetCall</c>) and hides a pet that is already out (<c>noPetFollow</c>),
        /// and <c>PetBrain.SimTick</c> stops ticking the pet at all — AS3's
        /// <c>UnitPet.step</c> is <c>if(World.w.loc.petOn) super.step()</c>, so a pet in such a room
        /// freezes where it stands rather than walking through the puzzle.</para>
        /// </summary>
        public bool petsOff = false;

        /// <summary>
        /// AS3 <c>Location.bezdna</c> (<c>Location.as:143</c>, default <c>false</c>) — the
        /// <b>bottomless room</b>. A prop that reaches the room's bottom edge does not stop on the last
        /// row; it falls out of the world and is removed.
        ///
        /// <para><b>Two sources, ORed.</b> An authored <c>&lt;options bezdna="1"&gt;</c>
        /// (<c>Location.as:430-432</c>, carried through
        /// <see cref="PFE.Data.Definitions.RoomEnvironmentData.bezdna"/>) and a <b>code rule</b> with no
        /// XML behind it at all: conf 3's procedural <c>pass</c> column sets <c>_loc1_.bezdna = true</c>
        /// on the generated <c>Location</c> (<c>Land.as:254</c>), which reaches this field from
        /// <c>WorldBuilder</c>'s per-cell pass. That is why the flag cannot live only on the template.</para>
        ///
        /// <para><b>Its one reader is the prop physics.</b> <see cref="BottomlessRule"/> owns the two
        /// thresholds and <c>RoomObjectPhysicsLayer.TryMoveAxis</c> applies them; nothing else in the
        /// port consults this — in particular it is <b>not</b> a unit rule. AS3's <c>bezdna</c> appears
        /// only in <c>Box.forces</c>; a unit's own fall handling is unrelated and already ported.</para>
        ///
        /// <para><b>Twenty-two authored rooms</b> across <c>rooms_begin</c>, <c>rooms_surf</c>,
        /// <c>rooms_mtn</c>, <c>rooms_raiders</c>, <c>rooms_workshop</c> and <c>rooms_prob</c> — the
        /// challenge rooms among them are <c>lasertag</c>, <c>buttons5</c>, <c>blaster</c> and
        /// <c>tower2</c> — plus every conf-3 <c>pass</c> cell.</para>
        /// </summary>
        public bool bezdna = false;

        // Water/Lava
        /// <summary>AS3 <c>Location.waterLevel</c> default (<c>Location.as:169</c>) meaning "no water band".</summary>
        public const int DefaultNoWaterLevel = 100;

        /// <summary>
        /// AS3 <c>Location.waterLevel</c> (<c>Location.as:169</c>, <c>:586</c>) — top-down tile-row
        /// index counted from the ceiling (0 = full-room water, 24 = bottom row only, 100 = no water).
        /// Converted into Unity's Y-up tile grid by <see cref="DoorCarver.ApplyWaterLevel"/>.
        /// </summary>
        public int waterLevel = DefaultNoWaterLevel;
        public int waterType = 0;           // AS3 tipWater: 0=blue, 1=green(sewer), 2=dark, 3=pink(canterlot)
        public float waterOpacity = 0f;     // AS3 opacWater (wopac): fog-of-war light occlusion (0-1)

        /// <summary>
        /// AS3 <c>Location.wdam</c> (<c>Location.as:161</c>, <c>:381</c>, <c>:422-424</c>) — damage
        /// dealt to a <b>submerged</b> unit once per 30-frame cadence, i.e. <b>per second</b> at the
        /// oracle's fixed 30 fps. Read by <c>UnitController.TickStatus</c> through
        /// <see cref="PFE.Sim.Status.UnitStatusMath.WaterApplies"/>.
        ///
        /// <para><b>Measured in the oracle's data, four challenge rooms are lethal and nothing else
        /// is:</b> <c>jump</c> 30, <c>podval</c> 30, <c>sphera</c> 30, <c>zaput</c> 10 — plus the two
        /// lands (<c>canter</c>, <c>minst</c>) that author <c>wdam="10"</c> and pass it down to every
        /// room that does not override it (<c>Location.as:380-382</c>). Every other room in the game
        /// leaves it at 0, so this is a puzzle hazard and not an ambience setting.</para>
        /// </summary>
        public float waterDamage = 0f;      // Damage per second in fluid

        /// <summary>
        /// The value AS3 gives <c>loc.wtipdam</c> when a room authors none (<c>Location.as:163</c>) —
        /// <c>7</c>, i.e. <c>D_VENOM</c>. Named because the number is otherwise indistinguishable from
        /// a typo, and because a caller that needs a damage type for a room with no hazard must have
        /// <i>some</i> answer; this is the oracle's.
        /// </summary>
        public const int DefaultWaterDamageType = 7;

        /// <summary>
        /// AS3 <c>Location.wtipdam</c> (<c>:163</c>, <c>:382</c>, <c>:426-428</c>) — the damage type of
        /// the water tick, as an <c>int</c> in the oracle's own <c>D_*</c> numbering
        /// (<c>Unit.as:28-70</c>). Converted at the one place it is consumed, by
        /// <see cref="PFE.Sim.Status.UnitStatusMath.WaterDamageType"/>.
        ///
        /// <para><b>All four damaging rooms author <c>19</c></b> — <c>D_PINK</c> — which is the game's
        /// catch-all "environmental" type: it has no resistance entry on most units, so a hazard hurts
        /// everything equally instead of being shrugged off by armour.</para>
        /// </summary>
        public int waterDamageType = DefaultWaterDamageType;

        // Environmental hazards
        public float radiation = 0f;        // Radiation level
        public float radiationDamage = 0f;  // Damage per second

        /// <summary>
        /// AS3 <c>Location.wrad</c> (<c>Location.as:159</c>, <c>:379-380</c>, <c>:408-412</c>) — the
        /// radiation a <b>submerged</b> player absorbs, added to the room's own <see cref="radiation"/>
        /// only while <c>inWater</c> (<c>UnitPlayer.as:906-910</c>).
        ///
        /// <para><b>The oracle's default is 1, not 0</b> (<c>LandAct.as:62</c>,
        /// <c>Location.as:159</c>), so a room that authors no <c>wrad</c> and inherits no land default
        /// still radiates 1 while you swim in it. That is why the converter reads it with a
        /// <c>"1"</c> default rather than the <c>"0"</c> every other float option uses.</para>
        ///
        /// <para>Measured in the oracle's room data: <b>40 of 51</b> authored <c>wrad</c> values are
        /// non-zero, up to 30 — water is the commonest radiation source in the game, not the barrels.
        /// </para>
        /// </summary>
        public float waterRadiation = 1f;

        // Lighting
        public int darkness = 0;            // 0-255, darkness level

        /// <summary>
        /// Check if room has water or lava.
        /// </summary>
        public bool HasWater()
        {
            return waterType > 0;
        }

        /// <summary>
        /// Whether this room's fluid damages a submerged body at all — the <b>room</b> half of AS3's
        /// <c>inWater &amp;&amp; loc.wdam &gt; 0</c> (<c>Unit.as:3160</c>).
        ///
        /// <para><b>The tick does not call this, and that is not an oversight.</b> A room cannot answer
        /// the other half: whether <i>this</i> unit is in the water is the physics body's. The tick
        /// therefore hands both halves to
        /// <see cref="PFE.Sim.Status.UnitStatusMath.WaterApplies"/>, which is the one place the two are
        /// combined. This method stays as the room-level question for a renderer or a diagnostic
        /// ("should this room be tinted as hazardous?") that has no unit to ask about.</para>
        /// </summary>
        public bool WaterDamages()
        {
            return waterDamage > 0;
        }

        /// <summary>
        /// Check if room has radiation.
        /// </summary>
        public bool HasRadiation()
        {
            return radiation > 0;
        }

        /// <summary>
        /// Check if room is dark.
        /// </summary>
        public bool IsDark()
        {
            return darkness > 0;
        }
    }
}
