using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using PFE.ModAPI;
using PFE.Systems.Map;
using PFE.Systems.Physics;

namespace PFE.Data.Definitions
{
    /// <summary>
    /// Shared definition for one original AS3 map object id.
    /// Generated from AllData.as <obj> rows and reused by room placements.
    /// </summary>
    [CreateAssetMenu(fileName = "MapObjectDef", menuName = "PFE/Map/Map Object Definition")]
    public class MapObjectDefinition : ScriptableObject, IGameContent
    {
        [Header("Identity")]
        [Tooltip("Original AS3 object id.")]
        public string objectId;
        [Tooltip("Localisation key in the obj table (AS3 AllData @nazv); read by the runtime name resolver.")]
        public string nameKey;
        [Tooltip("Editor-readable display cache only. Runtime prompts resolve through the localisation table.")]
        public string displayName;

        string IGameContent.ContentId => objectId;
        ContentType IGameContent.ContentType => ContentType.MapObjectDefinition;

        public string ID => objectId;

        /// <summary>
        /// The key the Oracle looks up in the <c>obj</c> table (<c>Box.as:256-263</c>): the
        /// definition's <c>nazv</c> when authored, otherwise the object id.
        /// </summary>
        public string GetNameKey()
        {
            if (!string.IsNullOrWhiteSpace(nameKey))
            {
                return nameKey.Trim();
            }

            string authored = GetAttribute("nazv", null);
            return !string.IsNullOrWhiteSpace(authored)
                ? authored.Trim()
                : (objectId ?? string.Empty);
        }

        [Header("Classification")]
        [Tooltip("Original legacy tip classification from AllData.as.")]
        public string legacyTip;
        [Tooltip("Resolved family for gameplay and exporter pipelines.")]
        public MapObjectFamily family = MapObjectFamily.GenericObject;
        [Tooltip("Current room import runtime type bucket.")]
        public string defaultPlacementType = "obj";

        [Header("Footprint")]
        public int size = 1;
        public int width = 1;
        public bool wallMounted;
        public bool blocksMovement;
        public bool blocksVisibility;

        [Header("Interaction")]
        public bool isInteractive;
        public bool isSaveRelevant;
        public bool autoClose;
        public string containerId;
        public string interactionMode;
        public string allAct;
        public string allId;

        [Header("Durability")]
        public float hitPoints;
        public float threshold;
        public float shield;
        public int materialId;

        [Header("Physics")]
        [Tooltip("High-level runtime physics tier for this object.")]
        public MapObjectPhysicalCapability physicalCapability = MapObjectPhysicalCapability.Unknown;
        [Tooltip("Legacy mass value from AllData when present.")]
        public float mass;
        [Tooltip("Multiplier applied to computed mass when no explicit mass is stored.")]
        public float massMultiplier = 1f;
        [Tooltip("Legacy buoyancy/float response from Box.plav when present.")]
        public float buoyancyFactor;

        [Header("Visual")]
        [Tooltip("Legacy visual id or sprite export key when known.")]
        public string defaultVisualId;
        [Tooltip("Imported visual definition used for presentation.")]
        public MapObjectVisualDefinition visual;

        [Header("Legacy")]
        [Tooltip("Full preserved legacy attributes from AllData.as.")]
        public List<MapObjectAttributeData> legacyAttributes = new List<MapObjectAttributeData>();

        /// <summary>
        /// The bucket the classifier falls back to when nothing more specific is known. A stored
        /// value equal to this means "no information", not "the answer" — see GetResolvedPlacementType.
        /// </summary>
        public const string GenericPlacementType = "obj";

        /// <summary>
        /// The placement bucket that decides how a spawn is instantiated at runtime
        /// (consumed by RoomPopulator.ProcessObjectSpawn).
        ///
        /// <para><b>Neither stored field is authoritative — both are caches.</b>
        /// <see cref="defaultPlacementType"/> is a string cache and <see cref="family"/> a typed one;
        /// the importer writes both from the same source. That source is the definition's <c>tip</c>,
        /// which is what the oracle actually branches on: <c>Location.as:657</c> looks the row up out
        /// of AllData (<c>xmll = AllData.d.obj.(@id == obj.@id)[0]</c>) and <c>Location.as:1012-1027</c>
        /// tests <c>_loc1_.tip == "unit"</c> to choose <c>createUnit()</c> over <c>createObj()</c>.
        /// AS3 has no family enum at all. <see cref="legacyTip"/> is that attribute copied verbatim,
        /// so it survives a classifier change that both caches do not.</para>
        ///
        /// <para><b>Both caches went stale at once, and the failure was silent.</b> <c>ResolveFamily</c>
        /// had no <c>tip='unit'</c> branch when the definitions were last generated, so 68 of the 202
        /// AllData <c>&lt;obj&gt;</c> rows — every enemy, NPC, turret and trap entity — were stored as
        /// family GenericObject with the generic <c>obj</c> bucket. The camp's five training dummies
        /// then instantiated as static props with no visual, and nothing went red.</para>
        ///
        /// <para>Order: a <i>specific</i> stored bucket wins outright (this is what keeps hand-authored
        /// buckets such as the DefaultAS3ObjectMapping entry that rescues <c>tarakan</c> authoritative),
        /// then a specific family, and only then the tip. Deriving from the tip last — rather than
        /// trusting either cache — is what makes the runtime independent of whether the definitions
        /// have been regenerated.</para>
        /// </summary>
        public string GetResolvedPlacementType()
        {
            if (!string.IsNullOrWhiteSpace(defaultPlacementType) &&
                !string.Equals(defaultPlacementType, GenericPlacementType, StringComparison.Ordinal))
            {
                return defaultPlacementType;
            }

            string fromFamily = GetPlacementTypeForFamily(family);
            if (!string.Equals(fromFamily, GenericPlacementType, StringComparison.Ordinal))
            {
                return fromFamily;
            }

            return GetPlacementTypeForTip(legacyTip);
        }

        /// <summary>
        /// The bucket the oracle would choose from a definition's <c>tip</c>.
        ///
        /// <para>Only <c>unit</c> is handled here, deliberately, because that is the one branch
        /// <c>Location.setObjects()</c> takes at this site — everything else falls through to
        /// <c>createObj()</c> there, and this port's extra buckets (door/box/checkpoint/area/bonus/trap)
        /// are reached through <see cref="GetPlacementTypeForFamily"/>. The remaining tips that
        /// <c>setObjects</c> never sees — <c>up</c> and <c>enspawn</c>, 6 rows — are dispatched while
        /// the room's object table is built (<c>Location.as:675-687</c>), a different seam; adding them
        /// here would silently re-route them through this method instead.</para>
        /// </summary>
        static string GetPlacementTypeForTip(string tip)
        {
            return string.Equals(tip?.Trim(), "unit", StringComparison.OrdinalIgnoreCase)
                ? "unit"
                : GenericPlacementType;
        }

        static string GetPlacementTypeForFamily(MapObjectFamily family)
        {
            return family switch
            {
                MapObjectFamily.Door => "door",
                MapObjectFamily.AreaTrigger => "area",
                MapObjectFamily.Checkpoint => "checkpoint",
                MapObjectFamily.Bonus => "bonus",
                MapObjectFamily.Trap => "trap",
                MapObjectFamily.PlayerSpawn => "player",
                MapObjectFamily.Unit => "unit",
                MapObjectFamily.Container => "box",
                MapObjectFamily.Device => "box",
                MapObjectFamily.Furniture => "box",
                MapObjectFamily.Platform => "box",
                MapObjectFamily.Transition => "box",
                _ => GenericPlacementType
            };
        }

        public string GetAttribute(string key, string defaultValue = "")
        {
            return MapObjectDataUtility.GetAttribute(legacyAttributes, key, defaultValue);
        }

        /// <summary>
        /// An integer attribute, with the same "absent or unparseable means the default" behaviour the
        /// capability classifier uses — so a prop's <c>wall</c> value is read one way in both places.
        /// </summary>
        int ParseIntAttribute(string key, int defaultValue)
        {
            return int.TryParse(
                GetAttribute(key),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out int parsed)
                ? parsed
                : defaultValue;
        }

        float ParseFloatAttribute(string key, float defaultValue)
        {
            return float.TryParse(
                GetAttribute(key),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out float parsed)
                ? parsed
                : defaultValue;
        }

        /// <summary>
        /// AS3 <c>rem</c> — the row's <c>@rem</c>, which decides whether this object is subject to the
        /// doorway test at all.
        ///
        /// <para><b>It is read off the DEFINITION row, not the placement.</b>
        /// <c>Location.buildLoc()</c> copies it onto the object-table record
        /// (<c>Location.as:695</c> <c>"rem":xmll.@rem</c>, where <c>xmll</c> is
        /// <c>AllData.d.obj.(@id == obj.@id)[0]</c>), and the only consumer is the placement guard
        /// <c>Location.as:1017</c>: an authored object is skipped when
        /// <c>noHolesPlace &amp;&amp; rem &gt; 0 &amp;&amp; !space[x][y].place</c>.</para>
        ///
        /// <para><b>Absence means 0, and 0 means "not gated".</b> Only <b>24</b> of the 202 shipped
        /// definitions carry <c>rem='1'</c> — the containers (<c>ammobox</c>, <c>case</c>, <c>chest</c>,
        /// <c>explbox</c>, <c>table</c>, …) and the five enemy-point markers (<c>enl1</c>, <c>enl2</c>,
        /// <c>enf1</c>, <c>enc1</c>, <c>lov</c>). Every unit, trap and spike has none, so AS3 places
        /// those <i>regardless</i> of the tile's <c>place</c> flag. Treating a missing attribute as
        /// "gated" is what let the doorway mark delete whole rooms — see
        /// <c>RoomPopulator.SkipsAuthoredPlacement</c>.</para>
        ///
        /// <para>This is a <i>reader</i>, not a new stored field: the importer already preserves
        /// <c>rem</c> verbatim in <see cref="legacyAttributes"/> (it is present on all 24 assets), so
        /// deriving it here needs no re-import and cannot go stale the way a cached field can.</para>
        /// </summary>
        public int GetRem()
        {
            return ParseIntAttribute("rem", 0);
        }

        /// <summary>
        /// AS3 <c>Box.bulChance</c> — the <c>@shield</c> probability that a held prop deflects an
        /// incoming bullet (<c>Box.as:88</c>, parsed at <c>:186</c>). <c>0</c> means the prop is not a
        /// shield; the definition field is the importer's cache and the attribute fallback covers
        /// definitions created before the field existed.
        /// </summary>
        public float GetBulletShieldChance()
        {
            if (shield > 0f)
            {
                return shield;
            }

            return ParseFloatAttribute("shield", 0f);
        }

        /// <summary>Shipped-cache form of <see cref="GetBulletShieldChance"/>.</summary>
        public float BulletShieldChance => GetBulletShieldChance();

        /// <summary>
        /// AS3 <c>Box.mat</c> — the material code (<c>Box.as:48</c>), where <c>1</c> is metal and the
        /// only value the electric floor conducts through (<c>UnitPlayer.as:1797,3377</c>). The importer
        /// writes <see cref="materialId"/>; the attribute fallback covers attribute-only definitions.
        /// </summary>
        public int GetMaterialCode()
        {
            if (materialId != 0)
            {
                return materialId;
            }

            return ParseIntAttribute("mat", 0);
        }

        /// <summary>Shipped-cache form of <see cref="GetMaterialCode"/>.</summary>
        public int MaterialCode => GetMaterialCode();

        /// <summary>
        /// AS3 <c>Box.molnDam</c> — the <c>@moln</c> damage of a periodic lightning emitter
        /// (<c>Box.as:76</c>, parsed at <c>:204-208</c> and again at <c>:361-365</c>).
        ///
        /// <para><b>Zero means "not an emitter", and that is the gate</b>
        /// (<c>Box.as:554</c>: <c>if(this.molnDam &gt; 0)</c>). Exactly one shipped definition carries
        /// it — <c>moln1</c>, <c>moln='400' period='40'</c> — and the <c>moln</c> challenge room places
        /// forty-seven of them. The damage is <b>per discharge</b>, not per second: 400 at 30 hp a
        /// discharge is instant death, which is what a lightning plate should be.</para>
        ///
        /// <para><b>A reader, not a stored field.</b> The importer already preserves every attribute
        /// verbatim in <see cref="legacyAttributes"/>, so this needs no re-import — the same argument
        /// <see cref="GetRem"/> makes.</para>
        /// </summary>
        public float GetMolnDamage()
        {
            return float.TryParse(
                GetAttribute("moln"),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out float parsed)
                ? parsed
                : 0f;
        }

        /// <summary>
        /// AS3 <c>Box.molnPeriod</c> — how many ticks between two discharges
        /// (<c>Box.as:78</c>, default <c>60</c>; parsed at <c>:210-214</c>).
        ///
        /// <para><b>60 is two seconds at the oracle's 30 fps</b>, which is the slowest a plate is ever
        /// authored; <c>moln1</c> uses <c>40</c> (1.33 s), which is what makes a row of them a timing
        /// puzzle rather than a wall of death. The number is written out rather than named from
        /// <c>MolnRule.DefaultPeriodTicks</c> because this assembly is <c>PFE.Data</c> and the rule is
        /// in <c>PFE.Sim</c>, which references it — the dependency runs one way and this is the wrong
        /// way.</para>
        /// </summary>
        public int GetMolnPeriod()
        {
            return ParseIntAttribute("period", 60);
        }

        /// <summary>
        /// AS3 <c>Box.electroDam</c> — the <c>@electro</c> charge of an electric-floor plate
        /// (<c>Box.as:62</c>, parsed at <c>:200-203</c>).
        ///
        /// <para><b>Zero means "not a plate".</b> One shipped definition carries it — <c>elpanel</c>,
        /// <c>electro='100'</c> — and it is placed in the <c>electro</c> room, in the boss enclosures and
        /// on several lands. The value is the damage <i>per shock</i>; the room's field is the largest
        /// of its closed plates (<c>Location.electroCheck</c>, <c>Location.as:2887-2898</c>), folded by
        /// <c>ElectroFieldRule</c> in <c>PFE.Sim</c>.</para>
        /// </summary>
        public float GetElectroDamage()
        {
            return float.TryParse(
                GetAttribute("electro"),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out float parsed)
                ? parsed
                : 0f;
        }

        /// <summary>
        /// AS3 <c>Box.door_opac</c> — the <c>@opac</c> a door stamps onto every tile it covers.
        ///
        /// <para><c>Box.as:72</c> declares it as <c>1</c>, <c>:293-295</c> parses <c>@opac</c> into it,
        /// and <c>:667</c> (<c>initDoor</c>) and <c>:685</c> (<c>setDoor</c>, the closed branch) write it
        /// onto <c>Tile.opac</c>. Because the default is 1, an unauthored door is a full light blocker
        /// and the attribute only ever <i>opens a hole in the shadow</i>.</para>
        ///
        /// <para>The data uses that on 11 doors (<c>AllData.as:4859-5039</c>): <c>grate</c>/<c>hgrate</c>/
        /// <c>alib1</c>/<c>alib2</c> 0.1, <c>window1</c>/<c>window2</c> 0.2, <c>door4</c>/<c>enclpole</c>
        /// 0.3, <c>door1</c>/<c>door1a</c>/<c>door1b</c>/<c>hatch1</c> 0.8. A closed grate therefore costs
        /// a shadow ray 0.1 rather than stopping it — which is why you can see through one in AS3.</para>
        /// </summary>
        public float GetDoorOcclusion()
        {
            return float.TryParse(
                GetAttribute("opac"),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out float parsed)
                ? Mathf.Clamp01(parsed)
                : 1f;
        }

        /// <summary>
        /// AS3 <c>Box.phis</c> — the solidity level a door stamps onto every tile it covers
        /// (<c>Box.as:666</c> in <c>initDoor</c>, <c>:684</c> in <c>setDoor</c>).
        ///
        /// <para><c>Box.as:52</c> declares <c>phis = 1</c> and <c>:232-234</c> parses <c>@phis</c>
        /// into it, so an unauthored door is an ordinary wall. Exactly two rows in the data author
        /// something else — <c>grate</c> and <c>hgrate</c>, both <c>phis='2'</c>
        /// (<c>AllData.as:4859-4860</c>) — and 2 is the <b>level-2 solid</b>: solid to units, props
        /// and damage, transparent to bullets and to line of sight. See
        /// <see cref="TileData.levelTwoSolid"/> for the split and its citations.</para>
        ///
        /// <para>A reader rather than a stored field, for the same reason as
        /// <see cref="GetDoorOcclusion"/>: the importer preserves <c>phis</c> verbatim in
        /// <see cref="legacyAttributes"/> (both grate assets carry it), so no re-import is needed.</para>
        /// </summary>
        public int GetDoorPhisLevel()
        {
            return ParseIntAttribute("phis", 1);
        }

        public MapObjectPhysicalCapability GetResolvedPhysicalCapability()
        {
            if (physicalCapability != MapObjectPhysicalCapability.Unknown)
            {
                return physicalCapability;
            }

            return MapObjectDefinitionClassifier.ResolvePhysicalCapability(
                objectId,
                family,
                legacyTip,
                key => GetAttribute(key, string.Empty));
        }

        public bool IsDynamicPhysicalProp()
        {
            MapObjectPhysicalCapability capability = GetResolvedPhysicalCapability();
            return capability == MapObjectPhysicalCapability.DynamicPassive ||
                   capability == MapObjectPhysicalCapability.DynamicThrowable ||
                   capability == MapObjectPhysicalCapability.DynamicTelekinetic;
        }

        /// <summary>
        /// Whether the object can be lifted by telekinesis at all. AS3 gates only on
        /// <c>levitPoss</c> (default true) and the runtime <c>massa &lt;= maxTeleMassa</c>
        /// (<c>Box.as:390-395</c>, <c>UnitPlayer.as:1769-1790</c>): every non-wall dynamic prop is
        /// eligible, including the heavy crates/barrels the classifier labels <c>DynamicThrowable</c>
        /// or <c>DynamicPassive</c>. Wall &gt; 0 resolves to <c>Static</c> and stays unliftable.
        /// </summary>
        public bool SupportsTelekinesis()
        {
            return IsDynamicPhysicalProp();
        }

        public bool CanCauseImpactDamage()
        {
            return IsDynamicPhysicalProp();
        }

        /// <summary>
        /// AS3 <c>Obj.shelf</c> — can a unit stand on this prop, and can another prop stack on it.
        ///
        /// <para><b>Why this exists and why it is a method.</b> The port had no prop-level
        /// <c>shelf</c> at all — only the <i>tile</i> flag of the same name (<c>TileData.shelf</c>, the
        /// one-way catwalk), which is a completely different thing that happens to share a word. So
        /// "can I stand on a crate" had no value to read. The rule itself lives in
        /// <see cref="MapObjectShelfRule"/>, which is pure and therefore assertable without a room.</para>
        ///
        /// <para><b>Default <c>true</c>, not false.</b> See <see cref="MapObjectShelfRule"/> — the
        /// oracle's field default is <c>true</c> and only a narrow or wall prop is cleared, so almost
        /// every crate is standable. Reading this as an opt-in list inverts the answer for nearly every
        /// prop in the game.</para>
        /// </summary>
        public bool IsShelf()
        {
            // Box.as:226 — `this.wall = node.@wall`. Parsed here the same way the capability
            // classifier parses it (:514), including the `stena` alias, so the two cannot disagree
            // about whether a prop is wall geometry.
            int wall = ParseIntAttribute("wall", ParseIntAttribute("stena", 0));

            float widthPixels = MapObjectShelfRule.ResolveWidthPixels(
                GetAttribute("scx", string.Empty),
                visual != null ? visual.ArtBoundsPixels.x : 0f,
                size);

            return MapObjectShelfRule.IsShelf(
                MapObjectDataUtility.HasAttribute(legacyAttributes, "shelf"),
                wall > 0,
                widthPixels);
        }

        public float GetResolvedMass()
        {
            float resolvedMultiplier = Mathf.Max(0.01f, massMultiplier);
            if (mass > 0f)
            {
                return mass * resolvedMultiplier;
            }

            if (float.TryParse(GetAttribute("massa"), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedMass) &&
                parsedMass > 0f)
            {
                return parsedMass * resolvedMultiplier;
            }

            float derivedMass = Mathf.Max(1f, size * width * 50f);
            return derivedMass * resolvedMultiplier;
        }

        /// <summary>
        /// AS3's <c>Obj.massa</c> — the weight AS3 actually compares against, and the number the
        /// telekinesis gate reads (<c>UnitPlayer.as:1790</c>, <c>celObj.massa &lt;= pers.maxTeleMassa</c>).
        ///
        /// <para><b>This is NOT <see cref="GetResolvedMass"/>, and the two differ by 50x.</b>
        /// <c>fe/loc/Box.as:280-283</c> reads:</para>
        /// <code>
        /// massa = scX * scY * scY / 250000 * this.massaMult;
        /// if(node.@massa.length()) { massa = node.@massa / 50; }
        /// </code>
        /// <para>— so an authored <c>@massa</c> is <b>divided by 50</b> and <b>overwrites</b> the derived
        /// value, which means <c>massaMult</c> is <i>discarded</i> rather than applied.
        /// <see cref="GetResolvedMass"/> does neither. The oracle's own thresholds settle which scale is
        /// the real one: <c>Box.as:1171-1179</c> branches on <c>massa &gt; 2</c>, <c>&gt; 0.4</c> and
        /// <c>&gt; 0.2</c>, and <c>:1082</c> on <c>massa &gt; 1</c> — none of which can ever be reached
        /// by a raw <c>@massa</c> in the 15..50000 range.</para>
        ///
        /// <para><b>Why a separate method and not a fix to <see cref="GetResolvedMass"/>.</b> That method
        /// has exactly one gameplay reader,
        /// <see cref="PFE.Systems.Map.RoomInstance.GetEstimatedImpactDamage"/>, which normalises by
        /// <c>/100f</c> and clamps with <c>Mathf.Max(1f, …)</c> — both tuned to the un-divided scale.
        /// Rescaling the source would silently cut prop impact damage by 50x and change which props the
        /// clamp catches. Until that formula is re-derived from AS3's <c>udarBox</c> (<c>Box.as:739</c>
        /// and <c>:934</c>), the two masses stay separate, and separately named.</para>
        ///
        /// <para><b>The derived branch is a stand-in, not a port.</b> AS3 derives from <c>scX</c>/<c>scY</c>
        /// in sprite pixels, but of the 202 <c>&lt;obj&gt;</c> entries only <b>5</b> author <c>scx</c> and
        /// 13 author <c>scy</c>, and neither is imported here — so this falls back to the port's own
        /// <c>size</c>/<c>width</c> and then divides, purely so the result sits in AS3's range. Treat an
        /// un-authored prop's mass as approximate.</para>
        ///
        /// <para><b>The gate this feeds is narrow at low skill.</b> <c>maxTeleMassa</c> is
        /// <c>v0=0.6 … v5=25</c> (<c>AllData.as:5212</c>), so at telekinesis 0 the only liftable prop in
        /// the game is <c>woodbox</c> (0.30); <c>box</c> (1.00) needs skill 1, and <c>reactor</c>
        /// (1000) is never liftable. The same rows under <see cref="GetResolvedMass"/> read 15..50000
        /// against a 25 cap, i.e. nothing would ever be liftable at any skill.</para>
        /// </summary>
        /// <summary>
        /// AS3's derived mass formula (<c>Box.as:280</c>): <c>scX * scY * scY / 250000 * massaMult</c>.
        /// Shared by definitions and definition-less instances so the two cannot drift.
        /// </summary>
        public static float ComputeDerivedAs3Massa(float scX, float scY, float massMultiplier)
        {
            return scX * scY * scY / 250000f * massMultiplier;
        }

        public float GetAs3Massa()
        {
            if (mass > 0f)
            {
                // Box.as:283 — the authored value replaces the derived one outright, so massaMult is
                // deliberately not applied. Its default here is 1f, so applying it would be a no-op for
                // most props and a silent 50x-scale error for the 21 that author it.
                return mass / 50f;
            }

            // Box.as:280 — derived from the resolved sprite dimensions (`scX`/`scY`), with the same
            // precedence as the physical footprint: authored scx/scy, then the imported art bounds,
            // then the tile footprint.
            float authoredScx = ParseFloatAttribute("scx", 0f);
            float authoredScy = ParseFloatAttribute("scy", 0f);
            Vector2 artPixels = Vector2.zero;
            if (visual != null)
            {
                Vector2Int art = visual.ArtBoundsPixels;
                if (art.x > 0 && art.y > 0)
                {
                    artPixels = new Vector2(art.x, art.y);
                }
            }

            Vector2 pixelSize = PropFootprintMath.ResolvePixelSize(
                authoredScx, authoredScy, artPixels, Mathf.Max(1, size), Mathf.Max(1, width));
            return ComputeDerivedAs3Massa(pixelSize.x, pixelSize.y, massMultiplier);
        }

        public float GetResolvedBuoyancyFactor()
        {
            if (!Mathf.Approximately(buoyancyFactor, 0f))
            {
                return buoyancyFactor;
            }

            if (float.TryParse(GetAttribute("plav"), NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedBuoyancy))
            {
                return parsedBuoyancy;
            }

            return 0f;
        }

        public string GetResolvedVisualId()
        {
            if (visual != null && !string.IsNullOrWhiteSpace(visual.visualId))
            {
                return visual.visualId;
            }

            if (!string.IsNullOrWhiteSpace(defaultVisualId))
            {
                return defaultVisualId;
            }

            return objectId ?? string.Empty;
        }

        public void SetLegacyAttributes(IReadOnlyDictionary<string, string> attributes, params string[] keysToSkip)
        {
            legacyAttributes = MapObjectDataUtility.BuildAttributes(attributes, keysToSkip);
        }
    }

    public enum MapObjectFamily
    {
        Unknown,
        GenericObject,
        Door,
        Container,
        Device,
        Furniture,
        AreaTrigger,
        Checkpoint,
        Bonus,
        Trap,
        PlayerSpawn,
        SpawnMarker,
        Platform,
        Transition,

        /// <summary>
        /// An enemy, NPC or other entity that is instantiated as a unit rather than a prop.
        ///
        /// Appended last on purpose: <c>MapObjectDefinition.family</c> is serialized as an int in
        /// every definition asset, so inserting a member would silently reinterpret every stored
        /// value. Never reorder this enum.
        /// </summary>
        Unit,
    }

    public enum MapObjectPhysicalCapability
    {
        Unknown,
        None,
        Static,
        DoorOccupancy,
        DynamicPassive,
        DynamicThrowable,
        DynamicTelekinetic,
    }

    /// <summary>
    /// Centralized classifier for legacy AS3 object ids and attributes.
    /// Keeps import and converter heuristics in one place until full typed behavior exists.
    /// </summary>
    public static class MapObjectDefinitionClassifier
    {
        static readonly HashSet<string> DoorIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "septum", "grate", "hgrate", "platform1", "window1", "window2",
            "door1", "door1a", "door1b", "door2", "door2a", "stdoor",
            "basedoor", "door3", "door4", "hatch1", "hatch2", "encldoor",
            "enclpole", "alib1", "alib2"
        };

        static readonly HashSet<string> ContainerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "safe", "wallsafe", "chest", "case", "ammobox", "explbox", "bigexpl",
            "weapbox", "weapcase", "bookcase", "medbox", "bigmed", "wallcab",
            "locker", "trash", "cup", "tumba1", "tumba2", "filecab", "fridge",
            "ccup", "wcup", "tap", "cryocap", "basechest", "enclchest", "enclcase",
            "woodbox", "mcrate1", "box", "mcrate2", "mcrate3", "bigbox", "bigbox2",
            "mcrate4", "mcrate5"
        };

        static readonly HashSet<string> FurnitureIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "table", "couch", "bed", "table1", "table2", "table3", "table4",
            "longtable", "niche1", "wmap", "stand", "vault", "p_luna",
            "barst", "smotr", "camp", "work", "himlab", "stove", "aaa", "tomb"
        };

        static readonly HashSet<string> DeviceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "instr1", "instr2", "term", "term1", "term2", "term3", "termh",
            "elpanel", "knop1", "knop2", "knop3", "knop4", "dsph", "brspr",
            "detonator", "robocell", "alarm", "reactor", "generat"
        };

        static readonly HashSet<string> TransitionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "indoor1", "indoor2", "indoor3", "indoor4", "instdoor", "inbasedoor",
            "inencldoor", "exit", "doorout", "doorprob", "doorboss",
            "door_st1", "door_st2"
        };

        static readonly HashSet<string> PlatformIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "platform1", "platform2", "platform3"
        };

        static readonly HashSet<string> TrapIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "spikes", "fspikes", "moln1", "radbarrel", "radbigbarrel", "tcloud1", "pcloud1"
        };

        public static MapObjectFamily ResolveFamily(
            string objectId,
            IReadOnlyDictionary<string, string> attributes,
            out string defaultPlacementType,
            out string normalizedTip)
        {
            string id = objectId?.Trim() ?? string.Empty;
            normalizedTip = NormalizeTip(GetAttribute(attributes, "tip"));

            if (id.Equals("player", StringComparison.OrdinalIgnoreCase))
            {
                defaultPlacementType = "player";
                return MapObjectFamily.PlayerSpawn;
            }

            // AllData.as declares every enemy, NPC, turret and trap entity with tip='unit' — 68 of
            // the 202 <obj> rows, e.g. <obj ed='13' ico='pon' tip='unit' id='training'
            // cl='UnitTrain' .../> (AllData.as:5048). Without this branch they all fell through to
            // the final fallback and were stored as GenericObject with the generic "obj" bucket, so
            // every authored enemy in a room spawned as a static prop. An explicit tip outranks the
            // id-set heuristics below; no unit id collides with any of those sets.
            if (normalizedTip == "unit")
            {
                defaultPlacementType = "unit";
                return MapObjectFamily.Unit;
            }

            if (normalizedTip == "checkpoint" || id.StartsWith("checkpoint", StringComparison.OrdinalIgnoreCase))
            {
                defaultPlacementType = "checkpoint";
                return MapObjectFamily.Checkpoint;
            }

            if (normalizedTip == "area" || id.Equals("area", StringComparison.OrdinalIgnoreCase))
            {
                defaultPlacementType = "area";
                return MapObjectFamily.AreaTrigger;
            }

            if (normalizedTip == "bonus" || id.Equals("xp", StringComparison.OrdinalIgnoreCase))
            {
                defaultPlacementType = "bonus";
                return MapObjectFamily.Bonus;
            }

            if (normalizedTip == "trap" || TrapIds.Contains(id))
            {
                defaultPlacementType = "trap";
                return MapObjectFamily.Trap;
            }

            if (normalizedTip == "door" || DoorIds.Contains(id) || id.StartsWith("door", StringComparison.OrdinalIgnoreCase))
            {
                defaultPlacementType = "door";
                return PlatformIds.Contains(id) ? MapObjectFamily.Platform : MapObjectFamily.Door;
            }

            if (normalizedTip == "spawnpoint")
            {
                defaultPlacementType = "obj";
                return MapObjectFamily.SpawnMarker;
            }

            if (TransitionIds.Contains(id))
            {
                defaultPlacementType = "box";
                return MapObjectFamily.Transition;
            }

            if (PlatformIds.Contains(id))
            {
                defaultPlacementType = id.Equals("platform1", StringComparison.OrdinalIgnoreCase) ? "door" : "box";
                return MapObjectFamily.Platform;
            }

            if (normalizedTip == "box" || ContainerIds.Contains(id) || DeviceIds.Contains(id) || FurnitureIds.Contains(id) ||
                id.StartsWith("instr", StringComparison.OrdinalIgnoreCase))
            {
                defaultPlacementType = "box";

                if (HasAttribute(attributes, "cont") || ContainerIds.Contains(id))
                {
                    return MapObjectFamily.Container;
                }

                if (HasAttribute(attributes, "allact") || HasAttribute(attributes, "allid") ||
                    HasAttribute(attributes, "knop") || DeviceIds.Contains(id))
                {
                    return MapObjectFamily.Device;
                }

                if (FurnitureIds.Contains(id))
                {
                    return MapObjectFamily.Furniture;
                }

                return MapObjectFamily.GenericObject;
            }

            defaultPlacementType = "obj";
            return MapObjectFamily.GenericObject;
        }

        public static MapObjectPhysicalCapability ResolvePhysicalCapability(
            string objectId,
            MapObjectFamily family,
            string legacyTip,
            Func<string, string> getAttribute)
        {
            string normalizedTip = NormalizeTip(legacyTip);
            if (string.IsNullOrWhiteSpace(normalizedTip))
            {
                normalizedTip = NormalizeTip(getAttribute?.Invoke("tip"));
            }

            int wall = ParseInt(getAttribute?.Invoke("wall"), ParseInt(getAttribute?.Invoke("stena"), 0));
            int size = Mathf.Max(1, ParseInt(getAttribute?.Invoke("size"), ParseInt(getAttribute?.Invoke("sz"), 1)));
            int width = Mathf.Max(1, ParseInt(getAttribute?.Invoke("wid"), ParseInt(getAttribute?.Invoke("w"), 1)));
            float mass = ParseFloat(getAttribute?.Invoke("massa"), 0f);
            int footprint = size * width;

            if (family == MapObjectFamily.PlayerSpawn ||
                family == MapObjectFamily.SpawnMarker ||
                family == MapObjectFamily.Bonus ||
                family == MapObjectFamily.AreaTrigger ||
                family == MapObjectFamily.Checkpoint ||
                family == MapObjectFamily.Unit)
            {
                return MapObjectPhysicalCapability.None;
            }

            if (normalizedTip == "unit" ||
                normalizedTip == "bonus" ||
                normalizedTip == "area" ||
                normalizedTip == "spawnpoint" ||
                normalizedTip == "up" ||
                normalizedTip == "enspawn")
            {
                return MapObjectPhysicalCapability.None;
            }

            if (family == MapObjectFamily.Door ||
                family == MapObjectFamily.Platform ||
                normalizedTip == "door")
            {
                return MapObjectPhysicalCapability.DoorOccupancy;
            }

            if (normalizedTip == "trap")
            {
                return MapObjectPhysicalCapability.Static;
            }

            if (wall > 0)
            {
                return MapObjectPhysicalCapability.Static;
            }

            if (normalizedTip == "box" ||
                family == MapObjectFamily.Container ||
                family == MapObjectFamily.Device ||
                family == MapObjectFamily.Furniture ||
                family == MapObjectFamily.Transition ||
                family == MapObjectFamily.GenericObject ||
                family == MapObjectFamily.Trap)
            {
                if (string.Equals(objectId, "reactor", StringComparison.OrdinalIgnoreCase) ||
                    mass >= 5000f ||
                    footprint >= 24)
                {
                    return MapObjectPhysicalCapability.DynamicPassive;
                }

                if (mass >= 400f || footprint >= 6)
                {
                    return MapObjectPhysicalCapability.DynamicThrowable;
                }

                return MapObjectPhysicalCapability.DynamicTelekinetic;
            }

            return MapObjectPhysicalCapability.None;
        }

        static string GetAttribute(IReadOnlyDictionary<string, string> attributes, string key)
        {
            if (attributes == null || string.IsNullOrWhiteSpace(key))
            {
                return string.Empty;
            }

            return attributes.TryGetValue(key, out string value) ? value ?? string.Empty : string.Empty;
        }

        static bool HasAttribute(IReadOnlyDictionary<string, string> attributes, string key)
        {
            return !string.IsNullOrWhiteSpace(GetAttribute(attributes, key));
        }

        static string NormalizeTip(string value)
        {
            return string.IsNullOrWhiteSpace(value)
                ? string.Empty
                : value.Trim().ToLowerInvariant();
        }

        static int ParseInt(string value, int defaultValue)
        {
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedValue)
                ? parsedValue
                : defaultValue;
        }

        static float ParseFloat(string value, float defaultValue)
        {
            return float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedValue)
                ? parsedValue
                : defaultValue;
        }
    }
}
