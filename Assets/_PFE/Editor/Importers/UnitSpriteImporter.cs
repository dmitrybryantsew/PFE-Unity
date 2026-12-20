#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PFE.Data.Definitions;
using PFE.Data.Definitions.Campaign;
using PFE.Editor.Importers.SWF;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Units;
using PFE.Systems.Particles;
using UnityEditor;
using UnityEditor.U2D.Sprites;
using UnityEngine;

namespace PFE.Editor.Importers
{
    /// <summary>
    /// Slices the AS3 unit sprite sheets into Unity sprites and imports the DisplayObject visuals,
    /// then wires the result onto each <see cref="UnitDefinition"/>.
    ///
    /// <para><b>Why a grid, and why one PNG per unit.</b> A unit's visual is a single bitmap holding
    /// every frame of every state laid out in a grid — <c>sprRaider5</c> is 2880x1080 = 24 columns by
    /// 9 rows of 120x120 cells. AS3 addresses a cell with two independent numbers, the state's row and
    /// its frame, and blits one cell at a time:</para>
    ///
    /// <code>blitRect.x = col * blitX; blitRect.y = row * blitY;   // Unit.as:2866-2867</code>
    ///
    /// <para>So the sheet is imported once, in <see cref="SpriteImportMode.Multiple"/>, with one named
    /// sprite per cell. Slicing into individual PNGs instead would produce roughly 15,000 files and
    /// lose the row/column addressing the runtime actually needs.</para>
    ///
    /// <para><b>The cell size is the unit's own.</b> <c>sprX</c>/<c>sprY</c> come from the unit's own
    /// <c>&lt;vis&gt;</c>, and <c>sprY</c> defaults to <c>sprX</c> when absent (<c>Unit.as:939</c>) —
    /// but it is a separate attribute and the data uses non-square cells (<c>ant1</c> 78x32,
    /// <c>tarakan</c> 60x30, <c>molerat</c> 85x58, <c>hellhound1</c> 200x170). The column count is
    /// therefore <c>width / sprX</c> and varies per unit (24, 25, 26, 15, 11, 8, 14 …); a global
    /// constant would silently mis-slice every sheet whose cell is not that constant.</para>
    ///
    /// <para><b>States that fall outside their sheet are reported, not clamped.</b> AS3's
    /// <c>copyPixels</c> with a source rect outside the bitmap copies nothing, so the oracle draws
    /// those states <i>empty</i>. Clamping them to the nearest real row would draw a different
    /// animation's frames, which is worse than drawing nothing. Eleven states are affected in the
    /// current data and every one is listed by <see cref="Result.OutOfRange"/>.</para>
    /// </summary>
    public static class UnitSpriteImporter
    {
        /// <summary>Sliced sheets, one PNG per unit, imported in Multiple mode.</summary>
        public const string SheetArtRoot = "Assets/_PFE/Art/Units/Sheets";

        /// <summary>DisplayObject visuals, one folder per symbol, one PNG per frame.</summary>
        public const string VisualArtRoot = "Assets/_PFE/Art/Units/Visuals";

        /// <summary>Matches the other graphics importers in this project (weapons, projectiles).</summary>
        public const int PixelsPerUnit = 100;

        const string UnitAssetRoot = "Assets/_PFE/Data/Resources/Units";

        /// <summary>
        /// The NPC persona assets. Every NPC in the game shares the one <c>npc</c> unit row and carries
        /// its own <c>vis</c> (<c>GameData.as:669</c> <c>&lt;npc id='calam' vis='Calam'&gt;</c> →
        /// <c>UnitNPC.as:101-108</c> <c>visualCalam</c>), so the persona — not the unit id — is what
        /// names the art. <see cref="ImportNpcVisuals"/> is the pass that follows that indirection.
        /// </summary>
        const string NpcAssetRoot = "Assets/_PFE/Data/Resources/Campaign/NPCs";

        /// <summary>
        /// Unity's ceiling for a single texture on the target platforms. The widest sheet in the data is
        /// 5200px (<c>sprGutsy</c>), so the importer must raise <c>maxTextureSize</c> above its 2048
        /// default — leaving it at the default silently downscales the sheet and every cell rect then
        /// lands in the wrong place.
        /// </summary>
        const int MaxTextureSize = 8192;

        /// <summary>
        /// The most pixels one unit's <c>osn</c> clip may occupy across all of its frames before the
        /// clip is left un-imported and reported instead.
        ///
        /// <para><b>Why a ceiling at all.</b> A clip's frames are separate textures (one sprite each in
        /// <see cref="UnitDefinition.spriteSheet"/>), so the cost is frames x canvas and it is not small:
        /// <c>visualNecrBoss</c>'s twelve one-frame states expand to <b>235</b> frames at 435x435, and
        /// <c>visualSentinel2</c>'s to 44 at 573x628. Together that is 60 MPx — 240 MB of uncompressed
        /// RGBA for two units — to animate two bosses. 8 MPx (32 MB) still admits every unit this pass
        /// was built for: the bloodwings need 0.3, the fish 0.5, the raider boss 6.2.</para>
        ///
        /// <para>Reported rather than silently skipped, because "this unit has no clip" and "the clip
        /// was too big to import" are different facts and only one of them is a data problem.</para>
        /// </summary>
        const long MaxClipPixels = 8_000_000L;

        /// <summary>
        /// How many times to re-issue a <c>SaveAndReimport</c> whose <c>.meta</c> write collided with the
        /// import already in flight, and the base backoff between attempts in milliseconds (it grows
        /// linearly, since the thing being waited on is a texture decode rather than a fixed-length lock).
        /// See <c>Reimport</c> for the run this cost.
        /// </summary>
        const int ReimportAttempts = 4;
        const int ReimportRetryDelayMs = 150;

        // The controller-owned visual table (`training`) now lives in
        // `UnitVisualNaming.CodeAssignedVisualFor` (PFE.Data), because the runtime needs the same
        // order to decide where to anchor the sprite and a second copy would drift from this one.

        /// <summary>
        /// Units drawn from <b>more than one sheet</b>, where the choice is made in the controller class
        /// rather than in data — the sheet half of <see cref="CodeAssignedVisuals"/>'s problem.
        ///
        /// <para><b>Why the table exists at all.</b> Pass 1 slices the sheet named by each unit's
        /// <c>spriteSheetId</c>, and there is exactly one <c>bossencl</c> row whose
        /// <c>sprEnclboss1</c> comes from <c>AllData.as:642</c>. The other two sheets are named
        /// <i>only</i> inside <c>UnitBossEncl.as</c> (<c>:61</c> <c>blitId = "sprEnclboss2"</c>,
        /// <c>:72</c> <c>"sprEnclboss3"</c>), so no data-driven pass can ever see them: the art sits in
        /// <c>sprite1.swf/images</c> and every commander drew <c>sprEnclboss1</c>.</para>
        ///
        /// <para>The list is <b>all</b> of a unit's bodies, primary included, so the table reads as the
        /// unit's full body set. The pass skips the entry equal to <c>spriteSheetId</c> — pass 1 already
        /// sliced it — and writes the rest onto <see cref="UnitDefinition.sheetVariants"/>.</para>
        /// </summary>
        static readonly Dictionary<string, string[]> CodeAssignedSheets = new Dictionary<string, string[]>
        {
            { "bossencl", new[] { "sprEnclboss1", "sprEnclboss2", "sprEnclboss3" } },
        };

        public class Result
        {
            public int SheetsImported;
            public int SheetsUnchanged;
            public int CellsSliced;
            public int VisualsImported;
            public int VisualFramesCopied;
            public int UnitsWired;
            public int UnitsWithNoVisual;

            /// <summary>NPC personas whose <c>visual&lt;vis&gt;</c> art was found and copied.</summary>
            public int NpcVisualsImported;

            /// <summary>NPC personas wired to a sprite.</summary>
            public int NpcsWired;

            /// <summary>NPC personas whose <c>vis</c> names no importable symbol.</summary>
            public int NpcsWithNoVisual;

            /// <summary>NPC personas whose <c>osn</c> animation clip was found and imported.</summary>
            public int NpcClipsImported;

            /// <summary>Total frames copied across those clips.</summary>
            public int NpcClipFrames;

            /// <summary>
            /// Griffin units wired to a separate aiming arm (AS3 <c>UnitMerc.arm</c>). Counted
            /// separately from <see cref="UnitsWired"/> because it is a limb on a unit that already
            /// has a body — a unit can be wired and still have no arm, and that is the state the
            /// griffin shipped in.
            /// </summary>
            public int GriffinArmsWired;

            /// <summary>
            /// Villager pony looks written onto <c>ponpon</c> — AS3
            /// <c>UnitPonPon.as:112 vis.osn.pon.gotoAndStop(tr)</c>. Counted on its own because it is
            /// the only pass that writes a <b>set</b> of frames onto one unit: 27 ponies, one unit row.
            /// </summary>
            public int VillagerVariantsImported;

            /// <summary>
            /// Units whose DisplayObject <c>osn</c> clip was imported — the animation a
            /// <c>&lt;vis vclass='…'/&gt;</c> unit is drawn from, which nothing imported before
            /// 2026-10-28. A unit counted here has more than one frame in at least one state.
            /// </summary>
            public int UnitClipsImported;

            /// <summary>Total frames written for those clips.</summary>
            public int UnitClipFrames;

            /// <summary>
            /// Clips that exist in the SWF but were deliberately not imported, with the reason — a
            /// timeline whose sections are several frames long (not a state set), or one that would
            /// exceed <see cref="MaxClipPixels"/>. Separate from <see cref="Warnings"/> because none of
            /// these is a fault in the export.
            /// </summary>
            public readonly List<string> ClipsNotImported = new List<string>();

            /// <summary>States whose row or frame count falls outside the sheet they are drawn from.</summary>
            public readonly List<string> OutOfRange = new List<string>();

            /// <summary>Units for which no visual source could be found at all.</summary>
            public readonly List<string> Unresolved = new List<string>();

            /// <summary>
            /// Alternative body sheets sliced onto a unit's <see cref="UnitDefinition.sheetVariants"/> —
            /// the <c>blitId</c> swap in <c>UnitBossEncl.as:61</c> / <c>:72</c>. Counted separately from
            /// <see cref="SheetsImported"/> because these are extra bodies for a unit that already has
            /// one, not the unit's own sheet.
            /// </summary>
            public int VariantSheetsImported;

            public readonly List<string> Warnings = new List<string>();

            public string Describe()
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine($"sheets sliced      : {SheetsImported} ({CellsSliced} cells), {SheetsUnchanged} unchanged");
                sb.AppendLine($"visuals imported   : {VisualsImported} symbols, {VisualFramesCopied} frames");
                sb.AppendLine($"units wired        : {UnitsWired}");
                sb.AppendLine($"units with no visual: {UnitsWithNoVisual}");
                sb.AppendLine($"variant sheets     : {VariantSheetsImported} " +
                              "(alternative bodies for one unit, selected by `tr`)");
                sb.AppendLine($"npc personas wired : {NpcsWired} ({NpcVisualsImported} visuals), " +
                              $"{NpcsWithNoVisual} with no visual");
                sb.AppendLine($"npc persona clips  : {NpcClipsImported} personas, {NpcClipFrames} frames " +
                              "(the `osn` MovieClip `UnitNPC.animate()` drives)");
                sb.AppendLine($"griffin arms wired : {GriffinArmsWired} " +
                              "(the separate aiming limb `UnitMerc.arm`)");
                sb.AppendLine($"villager looks     : {VillagerVariantsImported} " +
                              "(`pon` frames on `ponpon`, selected by the placement's `tr`)");
                sb.AppendLine($"unit display clips : {UnitClipsImported} units, {UnitClipFrames} frames " +
                              "(the `osn` MovieClip a `vclass` unit is drawn from)");
                sb.AppendLine($"clips not imported : {ClipsNotImported.Count}");
                sb.AppendLine($"states out of range : {OutOfRange.Count}");
                sb.AppendLine($"warnings           : {Warnings.Count}");
                return sb.ToString();
            }
        }

        [MenuItem("PFE/Art/Import Unit Sprites", priority = 22)]
        public static void ImportUnitSprites()
        {
            if (!SourceImportPaths.IsResolved)
            {
                Debug.LogError(SourceImportPaths.MissingSourceMessage(
                    SourceImportPaths.SourceProjectRoot, "The AS3 source root"));
                return;
            }

            bool proceed = EditorUtility.DisplayDialog(
                "Import unit sprites?",
                "Slices every unit sprite sheet into a Multiple-mode grid and imports the DisplayObject\n" +
                "visuals, then rewrites the sprite fields on the unit assets in\n" +
                $"{UnitAssetRoot}\n\n" +
                "This can take a minute. The assets are git-tracked, so the change is recoverable.",
                "Import", "Cancel");

            if (!proceed) return;

            Result result = Run();
            Debug.Log("[UnitSpriteImporter]\n" + result.Describe() + DescribeDetail(result));
        }

        /// <summary>
        /// Run the import without the confirmation dialog, for callers that batch it
        /// (see <see cref="BatchCoreDataImport"/>).
        /// </summary>
        public static Result Run()
        {
            var result = new Result();

            var sheetSources = BuildSheetIndex();
            var units = LoadUnits();

            if (units.Count == 0)
            {
                result.Warnings.Add($"No UnitDefinition assets under {UnitAssetRoot}. " +
                                    "Run PFE/Data/Import Units from AllData.as first.");
                return result;
            }

            // ── Pass 1: sheet units ──────────────────────────────────────────
            //
            // The symbol table and the SWF are read ONCE for the whole run, before any pass. Both the
            // DisplayObject pass below and the NPC persona pass need them, and parsing an 8 MB SWF per
            // unit would turn a minute into an hour. Reading them here also means a missing export is
            // reported once, up front, instead of once per unit.
            Dictionary<string, int> symbols = ReadPfeSymbolTable(result);
            SWFFile swf = ParseAssetsSwf(result);

            foreach (UnitDefinition unit in units)
            {
                if (string.IsNullOrWhiteSpace(unit.spriteSheetId))
                {
                    continue;
                }

                if (!sheetSources.TryGetValue(unit.spriteSheetId, out string sourcePng))
                {
                    result.Warnings.Add($"{unit.id}: sheet '{unit.spriteSheetId}' has no PNG in " +
                                        "sprite.swf/images or sprite1.swf/images");
                    continue;
                }

                try
                {
                    if (SliceSheet(unit, sourcePng, result))
                    {
                        result.UnitsWired++;
                    }
                }
                catch (Exception e)
                {
                    // One unit must never be able to kill the run. This loop drives ~62 sheet imports
                    // and ~228 frame imports through the asset pipeline, and an unhandled throw anywhere
                    // inside it unwinds out of Run — so the summary never prints and a half-imported
                    // project looks like nothing happened at all. That is precisely what a .meta write
                    // collision did on 5 sheets. Reported, and the run continues.
                    result.Warnings.Add($"{unit.id}: sheet import threw {e.GetType().Name}: {e.Message}");
                }
            }

            // ── Pass 1b: code-assigned variant sheets ────────────────────────
            //
            // AFTER pass 1, because it needs the primary sheet resolved (the entry equal to
            // `spriteSheetId` is skipped — pass 1 sliced it) and because `spriteDimensions` is only
            // meaningful once the unit's own `<vis>` has been read.
            ImportCodeAssignedSheets(units, sheetSources, result);

            // ── Pass 2: DisplayObject visuals ────────────────────────────────
            foreach (UnitDefinition unit in units)
            {
                if (!string.IsNullOrWhiteSpace(unit.spriteSheetId))
                {
                    continue;   // blit outranks vclass (Unit.as:886-890)
                }

                string[] visualNames = ResolveVisualNames(unit, result);
                if (visualNames == null || visualNames.Length == 0)
                {
                    result.UnitsWithNoVisual++;
                    result.Unresolved.Add($"{unit.id}" +
                                          (string.IsNullOrWhiteSpace(unit.visualClassName)
                                              ? " (no vis at all)"
                                              : $" (vclass='{unit.visualClassName}')"));
                    continue;
                }

                try
                {
                    if (ImportVisual(unit, visualNames, symbols, swf, result))
                    {
                        result.UnitsWired++;
                    }
                }
                catch (Exception e)
                {
                    // Same reason as pass 1: the frame loop issues one import per frame, so it is the
                    // longest-running part of the run and the most likely place to lose a race.
                    result.Warnings.Add($"{unit.id}: visual import threw {e.GetType().Name}: {e.Message}");
                }
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            // ── Pass 3: NPC persona visuals ──────────────────────────────────
            //
            // A separate pass because the art is keyed on the PERSONA, not the unit: every NPC in the
            // game is the one `npc` unit row with a different `vis`. Pass 2 can only ever resolve
            // `npc` itself (there is no `visualNpc` symbol), so without this every NPC — Calamity
            // included — would spawn as a collider with no art however complete the rest of the port is.
            try
            {
                ImportNpcVisuals(result, symbols, swf);
            }
            catch (Exception e)
            {
                // Same reason passes 1 and 2 catch per item: an unhandled throw here unwinds out of Run
                // and the summary never prints, which reads as "the import did nothing".
                result.Warnings.Add($"npc visuals: pass threw {e.GetType().Name}: {e.Message}");
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            // Report the states the sheet cannot satisfy, after the sheets are known.
            ReportOutOfRangeStates(units, result);

            // ── Pass 4: the villager ponies' 27 looks ────────────────────────
            //
            // `ponpon`'s `<vis>` is `visualPonPon`, whose own timeline is ONE frame placing `osn`,
            // which places `pon` — and `pon` is where the 27 villager looks live. Pass 2 exports the
            // outer symbol, so every villager in the game drew the same single mare; the look is
            // picked by the placement's `tr` (`UnitPonPon.as:112`). Runs after pass 3 because the
            // `ponpon` row is a unit, and after pass 2 because it rewrites that row's `variantSprites`.
            try
            {
                ImportVillagerVariants(units, symbols, swf, result);
            }
            catch (Exception e)
            {
                result.Warnings.Add($"villager looks: pass threw {e.GetType().Name}: {e.Message}");
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            // ── Pass 5: the griffin's separate aiming arm ────────────────────
            //
            // Deliberately last and outside the sheet pass: the arm is not a state of the body sheet,
            // it is a limb drawn beside it, so it is neither a cell to slice nor a DisplayObject to
            // wire to `spriteSheet`. See ImportGriffinArms for why the oracle needs it at all.
            try
            {
                ImportGriffinArms(units, result);
            }
            catch (Exception e)
            {
                result.Warnings.Add($"griffin arms: pass threw {e.GetType().Name}: {e.Message}");
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            return result;
        }

        // ── NPC persona pass ─────────────────────────────────────────────────

        /// <summary>
        /// Import the body art for every NPC persona — the port of <c>UnitNPC</c>'s
        /// <c>Res.getClass("visual" + npcXML.@vis, …)</c> (<c>UnitNPC.as:101-108</c>) — <b>and the
        /// persona's own animation clip inside it</b>.
        ///
        /// <para><b>Why the unit pass cannot cover this.</b> <c>AllData.as:4926</c> declares one row,
        /// <c>&lt;obj id='npc' cl='UnitNPC'&gt;</c>, and 108 personas place it. The art lives on the
        /// persona (<c>GameData.as:669</c> <c>vis='Calam'</c> → <c>visualCalam</c>), so a pass keyed on
        /// unit ids resolves <c>visualNpc</c> — which does not exist — and reports <c>npc</c> as a unit
        /// with no visual. That is the state the port was in.</para>
        ///
        /// <para><b>A persona is a container, and the animation is its child.</b> <c>visualCalam</c>
        /// (symbol 3622) has <b>one</b> frame whose entire content is a single child MovieClip named
        /// <c>osn</c> (symbol 3621), and <i>that</i> clip is where the 12 frames live. The same shape
        /// holds for all nine animating NPC personas: <c>visualDoctor</c>, <c>visualVendor</c>,
        /// <c>visualVendorArmor</c>, <c>visualVendorExpl</c>, <c>visualVendorWeapon</c> (96 frames each),
        /// <c>visualCalamEncl</c> (5), <c>visualCalam</c> (12), <c>visualPatient</c> and
        /// <c>visualSpriteBot</c> (2 each). Importing the outer symbol alone — which is what this pass
        /// did — yields exactly one picture per persona, so <c>vis.osn.gotoAndStop("fly")</c> has nothing
        /// to stop on and Calamity stands in his walking pose for the whole cutscene.</para>
        ///
        /// <para><b>The clip's frames are the same pictures, at a different scale.</b> The <c>osn</c>
        /// placement carries a matrix — identity for none of the personas that matter: Calam's is
        /// <c>1.769</c>, the doctor's and every vendor's is <c>(-0.316, 0.316)</c>, i.e. <b>mirrored</b>
        /// as well as shrunk. The scale is stored on the definition
        /// (<see cref="NpcDefinition.visualScaleX"/>) and applied at draw time rather than resampled into
        /// the PNGs, so the texture stays at the SWF's native resolution. The placement's
        /// <i>translation</i> needs no handling at all: both exports are trimmed to their own content
        /// box, and translating the whole of a symbol's content before trimming is a no-op.</para>
        ///
        /// <para><b>114 of the 175 <c>visual*</c> symbols have no <c>osn</c> child.</b> Those are
        /// genuinely static props and effects, and a persona using one is genuinely static — so a missing
        /// clip is not reported as a failure. The outer symbol's own frames are imported instead, exactly
        /// as before.</para>
        /// </summary>
        static void ImportNpcVisuals(Result result, Dictionary<string, int> symbols, SWFFile swf)
        {
            List<NpcDefinition> npcs = LoadNpcs();
            if (npcs.Count == 0)
            {
                result.Warnings.Add($"No NpcDefinition assets under {NpcAssetRoot}. " +
                                    "Run PFE/Data/Import Campaign first.");
                return;
            }

            // The symbol table and the SWF timeline are resolved once by Run and handed in: they are the
            // same for all 54 personas, and re-parsing an 11 MB SWF per persona would turn a minute into
            // an hour.
            foreach (NpcDefinition npc in npcs)
            {
                if (string.IsNullOrWhiteSpace(npc.visualId))
                {
                    // `vis` is optional in the oracle: with no `@vis` the constructor falls back to
                    // `visualVendor` (UnitNPC.as:107). That is a real fallback, not a gap, so it is not
                    // reported as a missing visual.
                    continue;
                }

                string visualName = VisualClassName(npc.visualId);

                try
                {
                    if (ImportNpcVisual(npc, visualName, symbols, swf, result))
                    {
                        result.NpcsWired++;
                    }
                    else
                    {
                        result.NpcsWithNoVisual++;
                    }
                }
                catch (Exception e)
                {
                    result.Warnings.Add($"{npc.npcId}: npc visual import threw {e.GetType().Name}: " +
                                        $"{e.Message}");
                }
            }
        }

        /// <summary>
        /// Import the villager ponies' looks — the 27 frames of <c>pon</c>, which is the only place the
        /// generic NPC has more than one appearance.
        ///
        /// <para><b>Why this is not covered by pass 2.</b> <c>ponpon</c>'s <c>&lt;vis&gt;</c> names
        /// <c>visualPonPon</c>, and that symbol's own timeline is <b>one frame</b>: it places
        /// <c>osn</c>, which places <c>pon</c>. Pass 2 exports the outer symbol, so the port got one
        /// picture of one mare and drew it for every villager in the wasteland. The oracle does not use
        /// the outer timeline at all — <c>UnitPonPon.as:112</c> is
        /// <c>vis.osn.pon.gotoAndStop(this.tr)</c>, and <c>tr</c> is the placement's own attribute
        /// (<c>RoomsCamp.as:46</c> <c>&lt;obj id="ponpon" tr="20" rep="child"/&gt;</c>).</para>
        ///
        /// <para><b>The chain is resolved, not assumed.</b> <c>visualPonPon</c> → its <c>osn</c>
        /// placement → that symbol's <c>pon</c> placement → the folder for that character id. A
        /// hardcoded <c>DefineSprite_3515</c> would be right today and silently wrong after any
        /// re-export, so the ids come out of the SWF the same way <see cref="TryResolveOsnClip"/>
        /// gets a persona's clip.</para>
        ///
        /// <para>Frame <c>n</c> becomes <c>f{n:D3}.png</c> and index <c>n-1</c> of
        /// <see cref="PFE.Data.Definitions.UnitDefinition.variantSprites"/>, so
        /// <c>gotoAndStop(tr)</c> is an array index — no label table, because <c>pon</c> has none.</para>
        ///
        /// <para><b>The symbol table and the SWF are handed in.</b> This pass used to parse
        /// <c>assets.swf</c> itself, which is a second full parse of a 76 MB file in one import run —
        /// <see cref="Run"/> resolves both once now, for the same reason the unit-clip pass does.</para>
        /// </summary>
        static void ImportVillagerVariants(List<UnitDefinition> units,
                                           Dictionary<string, int> symbols, SWFFile swf, Result result)
        {
            UnitDefinition pony = null;
            for (int i = 0; i < units.Count; i++)
            {
                if (string.Equals(units[i].id, PFE.Entities.Units.PonPonVariants.UnitId,
                                  StringComparison.OrdinalIgnoreCase))
                {
                    pony = units[i];
                    break;
                }
            }

            if (pony == null)
            {
                result.Warnings.Add($"no '{PFE.Entities.Units.PonPonVariants.UnitId}' UnitDefinition " +
                                    "under " + UnitAssetRoot + ", so the villager looks were skipped");
                return;
            }

            if (symbols == null || swf == null)
            {
                // Both readers have already reported why. The unit keeps its single frame.
                return;
            }

            if (!symbols.TryGetValue(VillagerVisualName, out int visualId) ||
                !swf.Symbols.TryGetValue(visualId, out SWFSymbol visual))
            {
                result.Warnings.Add($"{VillagerVisualName} ({visualId}) is not a DefineSprite in " +
                                    "assets.swf, so the villager looks cannot be located.");
                return;
            }

            SWFPlacement osn = FindPlacement(visual, "osn");
            if (osn == null || osn.CharacterId <= 0 ||
                !swf.Symbols.TryGetValue(osn.CharacterId, out SWFSymbol osnSymbol))
            {
                result.Warnings.Add($"{VillagerVisualName} has no usable `osn` placement, so the " +
                                    "villager looks cannot be located.");
                return;
            }

            SWFPlacement pon = FindPlacement(osnSymbol, "pon");
            if (pon == null || pon.CharacterId <= 0)
            {
                result.Warnings.Add($"{VillagerVisualName}'s `osn` has no `pon` placement, so the " +
                                    "villager looks cannot be located.");
                return;
            }

            string[] folders = SourceImportPaths.PfeSpriteFoldersById(pon.CharacterId);
            if (folders.Length != 1)
            {
                result.Warnings.Add($"{VillagerVisualName}'s `pon` is symbol {pon.CharacterId}, but " +
                                    $"pfe/sprites holds {folders.Length} folder(s) matching " +
                                    $"DefineSprite_{pon.CharacterId}*. The villager keeps one look.");
                return;
            }

            string[] pngs = Directory.GetFiles(folders[0], "*.png")
                .OrderBy(UnitSheetLayout.FrameNumberOf)
                .ToArray();

            if (pngs.Length == 0)
            {
                result.Warnings.Add($"`pon` ({pon.CharacterId}) folder {folders[0]} holds no PNGs.");
                return;
            }

            if (pngs.Length != PFE.Entities.Units.PonPonVariants.VariantCount)
            {
                // Not fatal — the clip is imported as exported — but the count is the one number the
                // selection rule depends on, so a change in it is reported rather than absorbed.
                result.Warnings.Add($"`pon` ({pon.CharacterId}) exported {pngs.Length} frame(s), but " +
                                    $"{PFE.Entities.Units.PonPonVariants.VariantCount} are expected. " +
                                    "`tr` selection is clamped to what was exported.");
            }

            string targetFolder = $"{VisualArtRoot}/{VillagerVariantsFolderName}";
            EnsureDirectory(targetFolder);

            int copied = 0;
            foreach (string png in pngs)
            {
                int frame = UnitSheetLayout.FrameNumberOf(png);
                string dest = $"{targetFolder}/f{frame:D3}.png";
                try
                {
                    CopyIfNewer(png, dest);
                    copied++;
                }
                catch (Exception e)
                {
                    result.Warnings.Add($"villager frame {Path.GetFileName(png)}: {e.Message}");
                }
            }

            AssetDatabase.ImportAsset(targetFolder, ImportAssetOptions.ImportRecursive);

            var frames = new List<Sprite>();
            string[] assets = AssetDatabase.FindAssets("t:Sprite", new[] { targetFolder });
            foreach (string assetPath in assets.Select(AssetDatabase.GUIDToAssetPath)
                                               .OrderBy(UnitSheetLayout.FrameNumberOf))
            {
                var importer = AssetImporter.GetAtPath(assetPath) as TextureImporter;
                if (importer == null)
                {
                    continue;
                }

                ConfigureBase(importer, MaxTextureSize);
                importer.spriteImportMode = SpriteImportMode.Single;

                var settings = new TextureImporterSettings();
                importer.ReadTextureSettings(settings);
                settings.spriteAlignment = (int)SpriteAlignment.Center;
                importer.SetTextureSettings(settings);
                Reimport(importer, assetPath, pony, result);

                var sprite = AssetDatabase.LoadAssetAtPath<Sprite>(assetPath);
                if (sprite != null)
                {
                    frames.Add(sprite);
                }
            }

            if (frames.Count == 0)
            {
                result.Warnings.Add($"villager looks: {copied} PNG(s) copied but no sprite loaded from " +
                                    $"{targetFolder}. `ponpon` keeps one look.");
                return;
            }

            pony.variantSprites = frames.ToArray();
            EditorUtility.SetDirty(pony);

            result.VillagerVariantsImported = frames.Count;
            result.VisualFramesCopied += copied;
        }

        /// <summary>The outer symbol the villager pony's <c>&lt;vis&gt;</c> names (<c>AllData.as:56</c>).</summary>
        const string VillagerVisualName = "visualPonPon";

        /// <summary>
        /// Where the villager looks are written. A sibling of the unit's own
        /// <c>visualPonPon</c> folder rather than inside it, because that folder holds the composite
        /// resting frame in a different pixel space (100×98 against <c>pon</c>'s 183×180).
        /// </summary>
        const string VillagerVariantsFolderName = "visualPonPonVariants";

        /// <summary>
        /// AS3's <c>"visual" + npcXML.@vis</c> (<c>UnitNPC.as:101</c>) — capitalising the first letter,
        /// because the data is mixed-case (<c>vis='calam'</c> is not used; <c>vis='Calam'</c> is) and a
        /// bare concatenation would miss every lower-case one.
        /// </summary>
        static string VisualClassName(string visualId)
        {
            return visualId.StartsWith("visual", StringComparison.Ordinal)
                ? visualId
                : "visual" + char.ToUpperInvariant(visualId[0]) + visualId.Substring(1);
        }

        /// <summary>
        /// One persona's frames, resolved from the export <b>before any file is touched</b>.
        ///
        /// <para>Split out so the "where do this persona's pictures come from" question has one answer
        /// that a fixture can reason about, instead of being interleaved with the copying.</para>
        /// </summary>
        sealed class PersonaClip
        {
            /// <summary>The source PNGs, ordered by frame number. Index <c>i</c> is timeline frame
            /// <c>i + 1</c>, which is what makes <c>gotoAndPlay</c> a list walk.</summary>
            public string[] FrameFiles;

            /// <summary>Frame number → label, for the frames that carry one.</summary>
            public readonly Dictionary<int, string> Labels = new Dictionary<int, string>();

            /// <summary>The <c>osn</c> placement's scale, applied at draw time. <c>1</c> when the frames
            /// are the outer symbol's own.</summary>
            public float ScaleX = 1f;
            public float ScaleY = 1f;

            /// <summary>True when these frames came from the persona's <c>osn</c> child.</summary>
            public bool HasOsn;
        }

        /// <summary>
        /// Find the frames a persona animates with — the <c>osn</c> child's timeline when it has one,
        /// the outer symbol's own frames otherwise.
        /// </summary>
        static PersonaClip ResolvePersonaClip(NpcDefinition npc, string visualName,
                                              Dictionary<string, int> symbols, SWFFile swf,
                                              Result result)
        {
            string visualFolder = FindVisualFolder(visualName);
            if (visualFolder == null)
            {
                result.Warnings.Add($"{npc.npcId}: no DefineSprite_*_{visualName} folder in pfe/sprites " +
                                    $"(vis='{npc.visualId}') — the persona spawns with no art.");
                return null;
            }

            PersonaClip clip = TryResolveOsnClip(npc, visualName, symbols, swf, result);
            if (clip != null)
            {
                return clip;
            }

            // No clip: the outer symbol's own frames. For the 114 personas with no `osn` child this is
            // the whole visual and the frame count is 1.
            string[] files = Directory.GetFiles(visualFolder, "*.png")
                .OrderBy(UnitSheetLayout.FrameNumberOf)
                .ToArray();

            if (files.Length == 0)
            {
                result.Warnings.Add($"{npc.npcId}: {visualName} has no PNG frames");
                return null;
            }

            return new PersonaClip { FrameFiles = files, HasOsn = false };
        }

        /// <summary>
        /// The persona's <c>osn</c> clip, or <c>null</c> when it has none — which is the common case and
        /// not a warning.
        /// </summary>
        static PersonaClip TryResolveOsnClip(NpcDefinition npc, string visualName,
                                             Dictionary<string, int> symbols, SWFFile swf,
                                             Result result)
        {
            if (symbols == null || swf == null)
            {
                // The table or the SWF could not be read. Already reported once by the readers; falling
                // back to the outer symbol keeps every persona's art present.
                return null;
            }

            if (!symbols.TryGetValue(visualName, out int visualSymbolId))
            {
                result.Warnings.Add($"{npc.npcId}: '{visualName}' is not in the symbol table, so its " +
                                    "`osn` clip cannot be located. Only the resting frame is imported.");
                return null;
            }

            if (!swf.Symbols.TryGetValue(visualSymbolId, out SWFSymbol visualSymbol))
            {
                result.Warnings.Add($"{npc.npcId}: '{visualName}' ({visualSymbolId}) is not a DefineSprite " +
                                    "in assets.swf, so its `osn` clip cannot be located.");
                return null;
            }

            SWFPlacement osn = FindPlacement(visualSymbol, "osn");
            if (osn == null)
            {
                // 114 of 175 `visual*` symbols are like this. Not a gap — see the pass summary.
                return null;
            }

            if (osn.CharacterId <= 0)
            {
                result.Warnings.Add($"{npc.npcId}: {visualName}'s `osn` placement names no character " +
                                    "(characterId " + osn.CharacterId + "), so it has no timeline.");
                return null;
            }

            string[] folders = SourceImportPaths.PfeSpriteFoldersById(osn.CharacterId);
            if (folders.Length != 1)
            {
                // 0 means the export is incomplete; >1 means the id is ambiguous. Both are reported
                // rather than guessed at, because picking the wrong folder silently animates the
                // persona with another character's frames.
                result.Warnings.Add($"{npc.npcId}: {visualName}'s `osn` is symbol {osn.CharacterId}, but " +
                                    $"pfe/sprites holds {folders.Length} folder(s) matching " +
                                    $"DefineSprite_{osn.CharacterId}*. Only the resting frame is imported.");
                return null;
            }

            string[] files = Directory.GetFiles(folders[0], "*.png")
                .OrderBy(UnitSheetLayout.FrameNumberOf)
                .ToArray();

            if (files.Length == 0)
            {
                result.Warnings.Add($"{npc.npcId}: {visualName}'s `osn` folder {folders[0]} holds no PNGs.");
                return null;
            }

            var clip = new PersonaClip
            {
                FrameFiles = files,
                ScaleX = osn.Scale.x,
                ScaleY = osn.Scale.y,
                HasOsn = true,
            };

            if (swf.Symbols.TryGetValue(osn.CharacterId, out SWFSymbol osnSymbol))
            {
                foreach (SWFFrame frame in osnSymbol.Frames)
                {
                    if (!string.IsNullOrEmpty(frame.Label))
                    {
                        clip.Labels[frame.FrameNumber] = frame.Label;
                    }
                }

                if (osnSymbol.FrameCount != files.Length)
                {
                    result.Warnings.Add($"{npc.npcId}: {visualName}'s `osn` ({osn.CharacterId}) declares " +
                                        $"{osnSymbol.FrameCount} frame(s) but the export holds " +
                                        $"{files.Length} PNG(s). The clip is imported as exported.");
                }
            }
            else
            {
                result.Warnings.Add($"{npc.npcId}: {visualName}'s `osn` ({osn.CharacterId}) has no PNG " +
                                    "export, so the clip's frames carry no labels.");
            }

            return clip;
        }

        /// <summary>
        /// The first placement named <paramref name="instanceName"/> across a symbol's frames.
        ///
        /// <para><b>Why every frame and not just frame 1.</b> A child can be placed on a later frame —
        /// <c>visualUltraSentinel2</c> places its <c>osn</c> alongside two shapes, and the placement tag
        /// may be a <c>move</c> that the parser resolves by cloning the depth's existing entry. Walking
        /// the frames finds it wherever it was first placed.</para>
        /// </summary>
        static SWFPlacement FindPlacement(SWFSymbol symbol, string instanceName)
        {
            if (symbol?.Frames == null)
            {
                return null;
            }

            foreach (SWFFrame frame in symbol.Frames)
            {
                foreach (SWFPlacement placement in frame.Placements)
                {
                    if (placement != null && string.Equals(placement.InstanceName, instanceName,
                                                            StringComparison.Ordinal))
                    {
                        return placement;
                    }
                }
            }

            return null;
        }

        /// <summary>Reads <c>pfe/symbolClass/symbols.csv</c> → symbol name → symbol id.</summary>
        static Dictionary<string, int> ReadPfeSymbolTable(Result result)
        {
            string path = SourceImportPaths.PfeSymbolTablePath;
            if (!File.Exists(path))
            {
                result.Warnings.Add(SourceImportPaths.MissingSourceMessage(path, "symbols.csv") +
                                    " Persona `osn` clips cannot be located without it; only the " +
                                    "resting frames will be imported.");
                return null;
            }

            Dictionary<string, int> table = ParticleSpriteSource.ParseSymbolCsv(
                File.ReadAllText(path), out int skipped);

            if (skipped > 0)
            {
                result.Warnings.Add($"{path}: {skipped} row(s) did not parse.");
            }

            if (table.Count == 0)
            {
                result.Warnings.Add($"{path} parsed to an empty symbol table.");
                return null;
            }

            return table;
        }

        /// <summary>Parses <c>pfe/scripts/_assets/assets.swf</c> once, for the persona clip pass.</summary>
        static SWFFile ParseAssetsSwf(Result result)
        {
            string path = SourceImportPaths.AssetsSwfPath;
            if (!File.Exists(path))
            {
                result.Warnings.Add(SourceImportPaths.MissingSourceMessage(path, "assets.swf") +
                                    " Persona `osn` clips cannot be located without it.");
                return null;
            }

            try
            {
                return new SWFParser().Parse(path);
            }
            catch (Exception e)
            {
                result.Warnings.Add($"Could not parse {path}: {e.GetType().Name}: {e.Message}. " +
                                    "Persona clips fall back to the resting frame.");
                return null;
            }
        }

        /// <summary>
        /// Copy one persona's frames and wire the clip and the resting frame onto the definition.
        /// </summary>
        /// <returns>True when a sprite was assigned.</returns>
        static bool ImportNpcVisual(NpcDefinition npc, string visualName,
                                    Dictionary<string, int> symbols, SWFFile swf, Result result)
        {
            PersonaClip clip = ResolvePersonaClip(npc, visualName, symbols, swf, result);
            if (clip == null)
            {
                return false;
            }

            string targetFolder = $"{VisualArtRoot}/{visualName}";
            EnsureDirectory(targetFolder);

            int copied = 0;
            foreach (string png in clip.FrameFiles)
            {
                int frame = UnitSheetLayout.FrameNumberOf(png);
                if (frame <= 0)
                {
                    // FrameNumberOf yields 0 for a name that is not a frame number. Copying it would
                    // write f000.png and then be dropped from the clip for having no number, i.e. a
                    // file on disk that nothing can ever address. Report instead.
                    result.Warnings.Add($"{npc.npcId}: {Path.GetFileName(png)} is not named after a frame " +
                                        "number and was skipped.");
                    continue;
                }

                string dest = $"{targetFolder}/f{frame:D3}.png";
                try
                {
                    CopyIfNewer(png, dest);
                    copied++;
                }
                catch (Exception e)
                {
                    result.Warnings.Add($"{npc.npcId}: could not copy {Path.GetFileName(png)}: {e.Message}");
                }
            }

            if (copied == 0)
            {
                return false;
            }

            AssetDatabase.ImportAsset(targetFolder, ImportAssetOptions.ImportRecursive);
            result.NpcVisualsImported++;

            // The frame list is built from the SOURCE files, not from an asset scan: a folder that still
            // holds a longer clip's leftovers would otherwise contribute frames this persona's timeline
            // does not have. Each expected asset is looked up by the name the copy above just wrote.
            var frames = new List<NpcVisualFrame>();
            foreach (string png in clip.FrameFiles)
            {
                int frameNumber = UnitSheetLayout.FrameNumberOf(png);
                string assetPath = $"{targetFolder}/f{frameNumber:D3}.png";

                var importer = AssetImporter.GetAtPath(assetPath) as TextureImporter;
                if (importer == null)
                {
                    result.Warnings.Add($"{npc.npcId}: no TextureImporter at {assetPath}");
                    continue;
                }

                ConfigureBase(importer, MaxTextureSize);
                importer.spriteImportMode = SpriteImportMode.Single;

                var settings = new TextureImporterSettings();
                importer.ReadTextureSettings(settings);
                settings.spriteAlignment = (int)SpriteAlignment.Center;
                importer.SetTextureSettings(settings);

                Reimport(importer, assetPath, npc.npcId, result);

                var sprite = AssetDatabase.LoadAssetAtPath<Sprite>(assetPath);
                if (sprite == null)
                {
                    result.Warnings.Add($"{npc.npcId}: frame {frameNumber} did not load as a Sprite");
                    continue;
                }

                clip.Labels.TryGetValue(frameNumber, out string label);

                frames.Add(new NpcVisualFrame
                {
                    frameNumber = frameNumber,
                    label = label ?? string.Empty,
                    sprite = sprite,
                });
            }

            if (frames.Count == 0)
            {
                return false;
            }

            // Assigned directly (the fields are public) and then marked dirty, because the import this
            // pass is running triggers a domain reload and an unmarked asset would lose the references.
            npc.visualFrames = frames;
            npc.visualScaleX = clip.ScaleX;
            npc.visualScaleY = clip.ScaleY;
            npc.visualSprite = npc.RestingVisualFrame;
            EditorUtility.SetDirty(npc);

            result.VisualFramesCopied += copied;

            if (clip.HasOsn)
            {
                result.NpcClipsImported++;
                result.NpcClipFrames += frames.Count;
            }

            return true;
        }

        static List<NpcDefinition> LoadNpcs()
        {
            if (!Directory.Exists(NpcAssetRoot))
            {
                return new List<NpcDefinition>();
            }

            return AssetDatabase.FindAssets("t:NpcDefinition", new[] { NpcAssetRoot })
                .Select(AssetDatabase.GUIDToAssetPath)
                .OrderBy(p => p)
                .Select(AssetDatabase.LoadAssetAtPath<NpcDefinition>)
                .Where(n => n != null)
                .ToList();
        }

        // ── Sheet pass ───────────────────────────────────────────────────────

        /// <summary>
        /// Slice one unit's sheet and write the result onto the definition. Returns true when the unit
        /// was wired to at least one sprite.
        /// </summary>
        static bool SliceSheet(UnitDefinition unit, string sourcePng, Result result)
            => SliceSheet(unit, unit.spriteSheetId, sourcePng, assignPrimary: true, result,
                          out _, out _, out _);

        /// <summary>
        /// Slice <paramref name="sheetId"/> into <c>Art/Units/Sheets</c> and write its cell grid.
        ///
        /// <para><b>Why the sheet id is a parameter and not <c>unit.spriteSheetId</c>.</b> A unit can
        /// have more than one body (<see cref="CodeAssignedSheets"/>): the grid — cell size, pivot,
        /// columns and rows — is the <i>unit's</i>, but the bitmap is the <i>sheet's</i>. Pass 1 hands in
        /// the unit's own id and <paramref name="assignPrimary"/> <c>true</c>; the variant pass hands in
        /// a sibling id and <c>false</c>, and receives the cells instead of writing them onto the row.
        /// </para>
        ///
        /// <para><b>The grid is re-derived per sheet, not copied from the primary.</b> It has to be: a
        /// variant whose size or cell count disagreed with the primary would produce cell rects that
        /// address the wrong pixels, and silently reusing the primary's numbers is exactly how that
        /// stays invisible. Both sheets land on the same <c>cols x rows</c> only because they are
        /// genuinely the same grid.</para>
        /// </summary>
        static bool SliceSheet(UnitDefinition unit, string sheetId, string sourcePng, bool assignPrimary,
                               Result result, out Sprite[] outCells, out int outColumns, out int outRows)
        {
            outCells = null;
            outColumns = 0;
            outRows = 0;

            string destAssetPath = $"{SheetArtRoot}/{sheetId}.png";

            try
            {
                EnsureDirectory(SheetArtRoot);
                CopyIfNewer(sourcePng, destAssetPath);
                AssetDatabase.ImportAsset(destAssetPath, ImportAssetOptions.ForceUpdate);
            }
            catch (Exception e)
            {
                result.Warnings.Add($"{unit.id}: could not copy sheet '{sheetId}': {e.Message}");
                return false;
            }

            var importer = AssetImporter.GetAtPath(destAssetPath) as TextureImporter;
            if (importer == null)
            {
                result.Warnings.Add($"{unit.id}: no TextureImporter at {destAssetPath}");
                return false;
            }

            // Raise maxTextureSize BEFORE the first import.
            //
            // This used to import once at Unity's default 2048 in order to measure the texture, and only
            // raise the limit afterwards. That measured the DOWNSCALED texture: sprRaider1 came back
            // 2048x768 instead of 2880x1080, so its grid was computed as 17x6 instead of 24x9 and every
            // cell rect was wrong. The run reported "62 sheets sliced" while slicing 62 sheets
            // incorrectly, 405 states "out of range", and sprGutsy (5200px wide) and sprNecros dropped
            // altogether with a 15x0 grid. A too-low maxTextureSize never errors — it just resamples.
            ConfigureBase(importer, MaxTextureSize);
            importer.spriteImportMode = SpriteImportMode.Multiple;

            if (!Reimport(importer, destAssetPath, unit, result))
            {
                return false;
            }

            // The authoritative size is the FILE's, not the imported texture's. Reading the PNG header
            // makes the grid independent of every import setting, so no default can move it again.
            int width;
            int height;
            if (!UnitSheetLayout.TryReadPngSize(sourcePng, out width, out height))
            {
                result.Warnings.Add($"{unit.id}: could not read the PNG size of '{sheetId}' from {sourcePng}");
                return false;
            }

            var texture = AssetDatabase.LoadAssetAtPath<Texture2D>(destAssetPath);
            if (texture == null)
            {
                result.Warnings.Add($"{unit.id}: texture did not load at {destAssetPath}");
                return false;
            }

            // If Unity's copy is smaller than the file, something is downscaling it and every rect will
            // be misplaced. This is the assertion that would have caught the bug above on the first run.
            if (texture.width != width || texture.height != height)
            {
                result.Warnings.Add($"{unit.id}: sheet '{sheetId}' imported as {texture.width}x{texture.height} " +
                                    $"but the file is {width}x{height} — Unity is downscaling it, so the " +
                                    "cell rects will not line up.");
            }

            int needed = Mathf.NextPowerOfTwo(Mathf.Max(width, height));
            if (needed > MaxTextureSize)
            {
                result.Warnings.Add($"{unit.id}: sheet '{sheetId}' is {width}x{height}, which needs " +
                                    $"maxTextureSize {needed} but Unity's ceiling is {MaxTextureSize}. " +
                                    "The sheet will be downscaled and every cell rect will be wrong.");
            }

            Vector2Int cell = unit.spriteDimensions;
            if (cell.x <= 0 || cell.y <= 0)
            {
                result.Warnings.Add($"{unit.id}: sheet '{sheetId}' has no usable cell size " +
                                    $"({cell.x}x{cell.y})");
                return false;
            }

            int cols = width / cell.x;
            int rows = height / cell.y;

            // A non-exact division means the cell size does not belong to this sheet. Measured across
            // the current data this is exact for all 65 sheets, so a failure here is a real defect.
            if (width % cell.x != 0 || height % cell.y != 0)
            {
                result.Warnings.Add($"{unit.id}: sheet '{sheetId}' is {width}x{height}, which does not " +
                                    $"divide by the cell {cell.x}x{cell.y} " +
                                    $"({width}%{cell.x}={width % cell.x}, {height}%{cell.y}={height % cell.y}). " +
                                    $"Using {cols}x{rows} and leaving the remainder.");
            }

            if (cols <= 0 || rows <= 0)
            {
                result.Warnings.Add($"{unit.id}: sheet '{sheetId}' yields an empty grid " +
                                    $"({cols}x{rows}) for cell {cell.x}x{cell.y}");
                return false;
            }

            Vector2 pivot = PivotFor(unit, cell, result);

            var rects = new SpriteRect[cols * rows];
            for (int row = 0; row < rows; row++)
            {
                for (int col = 0; col < cols; col++)
                {
                    rects[row * cols + col] = new SpriteRect
                    {
                        name = UnitSheetLayout.CellName(sheetId, row, col),
                        rect = UnitSheetLayout.CellRect(row, col, rows, cell),
                        alignment = SpriteAlignment.Custom,
                        pivot = pivot,
                    };
                }
            }

            if (!ApplySpriteGrid(importer, destAssetPath, rects, unit, result))
            {
                return false;
            }

            // Read the sprites back by name. Unity sorts the asset list by name rather than by the
            // order they were supplied, so the flat row-major array is rebuilt from the names instead
            // of trusting LoadAllAssetsAtPath's ordering.
            var byName = new Dictionary<string, Sprite>();
            foreach (UnityEngine.Object asset in AssetDatabase.LoadAllAssetsAtPath(destAssetPath))
            {
                if (asset is Sprite sprite)
                {
                    byName[sprite.name] = sprite;
                }
            }

            var flat = new Sprite[cols * rows];
            int missing = 0;
            for (int row = 0; row < rows; row++)
            {
                for (int col = 0; col < cols; col++)
                {
                    if (byName.TryGetValue(UnitSheetLayout.CellName(sheetId, row, col), out Sprite sprite))
                    {
                        flat[row * cols + col] = sprite;
                    }
                    else
                    {
                        missing++;
                    }
                }
            }

            if (missing > 0)
            {
                result.Warnings.Add($"{unit.id}: {missing} of {cols * rows} cells of '{sheetId}' did " +
                                    "not come back as sprites after import");
            }

            outCells = flat;
            outColumns = cols;
            outRows = rows;

            if (assignPrimary)
            {
                SetPrivateField(unit, "spriteSheet", flat);
                SetPrivateField(unit, "spriteSheetColumns", cols);
                SetPrivateField(unit, "spriteSheetRows", rows);

                // The resting frame is lifted out so a spawner that draws nothing but `sprite` still
                // shows the unit standing. See AssignRestingFrame for why this is not the icon cell.
                AssignRestingFrame(unit, flat, cols, rows, result);
            }

            EditorUtility.SetDirty(unit);

            if (assignPrimary)
            {
                result.SheetsImported++;
            }
            else
            {
                result.VariantSheetsImported++;
            }

            result.CellsSliced += cols * rows;
            return flat.Any(s => s != null);
        }

        /// <summary>
        /// Pass 1b — slice the extra bodies listed in <see cref="CodeAssignedSheets"/> onto each unit's
        /// <see cref="UnitDefinition.sheetVariants"/>.
        ///
        /// <para><b>Why this is a table and not a data read.</b> The two extra <c>sprEnclboss</c> sheets
        /// appear nowhere in <c>AllData.as</c>: <c>UnitBossEncl.as:61</c> / <c>:72</c> assign them to
        /// <c>blitId</c> in the constructor. The importer is data-driven everywhere else, so the only
        /// place that fact can live is a table — the same shape, and the same reason, as
        /// <see cref="CodeAssignedVisuals"/>.</para>
        ///
        /// <para><b>Rebuilt, not appended.</b> A re-run must not accumulate duplicates, and a sheet that
        /// has been removed from the table must disappear from the asset rather than linger with stale
        /// cells.</para>
        /// </summary>
        static void ImportCodeAssignedSheets(List<UnitDefinition> units,
                                             Dictionary<string, string> sheetSources,
                                             Result result)
        {
            if (CodeAssignedSheets.Count == 0) return;

            var byId = new Dictionary<string, UnitDefinition>(StringComparer.OrdinalIgnoreCase);
            foreach (UnitDefinition unit in units)
            {
                if (unit != null && !string.IsNullOrEmpty(unit.id))
                {
                    byId[unit.id] = unit;
                }
            }

            foreach (KeyValuePair<string, string[]> pair in CodeAssignedSheets)
            {
                if (!byId.TryGetValue(pair.Key, out UnitDefinition unit))
                {
                    // Reported, not skipped: a renamed row would otherwise leave the unit drawing one
                    // body forever with no trace of why.
                    result.Warnings.Add($"variant sheets: no unit '{pair.Key}' under {UnitAssetRoot}");
                    continue;
                }

                unit.sheetVariants.Clear();

                foreach (string sheetId in pair.Value)
                {
                    if (string.Equals(sheetId, unit.spriteSheetId, StringComparison.Ordinal))
                    {
                        continue;   // pass 1 owns the primary sheet
                    }

                    if (!sheetSources.TryGetValue(sheetId, out string sourcePng))
                    {
                        result.Warnings.Add($"{unit.id}: variant sheet '{sheetId}' has no PNG in " +
                                            "sprite.swf/images or sprite1.swf/images");
                        continue;
                    }

                    try
                    {
                        if (!SliceSheet(unit, sheetId, sourcePng, assignPrimary: false, result,
                                        out Sprite[] cells, out int columns, out int rows))
                        {
                            result.Warnings.Add($"{unit.id}: variant sheet '{sheetId}' sliced to no sprites");
                            continue;
                        }

                        unit.sheetVariants.Add(new UnitSheetVariant
                        {
                            sheetId = sheetId,
                            cells = cells,
                            columns = columns,
                            rows = rows,
                        });
                    }
                    catch (Exception e)
                    {
                        // Same reason as every other per-item catch in this run: one sheet must not be
                        // able to unwind the import and leave the summary unprinted.
                        result.Warnings.Add($"{unit.id}: variant sheet '{sheetId}' threw " +
                                            $"{e.GetType().Name}: {e.Message}");
                    }
                }

                EditorUtility.SetDirty(unit);
            }
        }

        /// <summary>
        /// Write the cell grid through <c>ISpriteEditorDataProvider</c>.
        ///
        /// <para><b>Deliberately not through <c>TextureImporter.spritesheet</c>.</b> That property still
        /// exists and still compiles, so using it produces a green build — but on this editor
        /// (Unity 6000.3.10f1) it is obsolete with <i>"support for accessing sprite meta data through
        /// spritesheet has been removed"</i>, i.e. it reports success and changes nothing. The import
        /// would then log a clean run while every unit pointed at an unsliced texture. That is the same
        /// shape as this project's earlier defect where a channel was ported, tested, and then wired to a
        /// constant, so the supported API is used and the warning is not tolerated.</para>
        /// </summary>
        static bool ApplySpriteGrid(TextureImporter importer, string assetPath, SpriteRect[] rects,
                                    UnitDefinition unit, Result result)
        {
            // SaveAndReimport invalidates the importer instance we hold, so re-acquire it by path.
            var current = AssetImporter.GetAtPath(assetPath) as TextureImporter;
            if (current == null)
            {
                result.Warnings.Add($"{unit.id}: importer disappeared after reimport of {assetPath}");
                return false;
            }

            // Deliberately NOT re-imported here. The import mode has to be Multiple before the
            // provider is built, or the provider exposes a single-sprite sheet and the whole grid is
            // discarded without complaint — but SliceSheet already ran ConfigureBase + Multiple and
            // persisted both with its own reimport, so the provider below is looking at a
            // multi-sprite sheet already. Repeating the reimport made this a THIRD consecutive full
            // import of the same texture, and on the large sheets the previous one was still in
            // flight when the grid write landed, so the .meta write failed and the exception
            // propagated out of Run — aborting an entire run, with no summary, on 5 sheets
            // (sprGriffon2/4, sprGutsy1, sprProtect1, sprRanger1). Asserted instead of re-set, so a
            // mode that somehow did not stick is reported rather than silently throwing the grid away.
            if (current.spriteImportMode != SpriteImportMode.Multiple)
            {
                result.Warnings.Add($"{unit.id}: {assetPath} is in {current.spriteImportMode} sprite " +
                                    "mode, not Multiple, so the cell grid will be discarded.");
            }

            try
            {
                var factory = new SpriteDataProviderFactories();
                factory.Init();

                ISpriteEditorDataProvider provider = factory.GetSpriteEditorDataProviderFromObject(current);
                if (provider == null)
                {
                    result.Warnings.Add($"{unit.id}: no sprite data provider for {assetPath}");
                    return false;
                }

                provider.InitSpriteEditorDataProvider();
                provider.SetSpriteRects(rects);
                provider.Apply();
            }
            catch (Exception e)
            {
                result.Warnings.Add($"{unit.id}: writing the sprite grid for {assetPath} failed: {e.Message}");
                return false;
            }

            return Reimport(current, assetPath, unit, result);
        }

        /// <summary>
        /// Persist an importer and reimport its asset, retrying a write that loses a race with the
        /// import already in flight.
        ///
        /// <para><b>Why a retry is not paranoia here.</b> <c>SaveAndReimport</c> starts an import and
        /// returns before it finishes, so a write issued straight afterwards can collide with it. On
        /// Windows that surfaces as <c>Cannot open file '…meta' for write</c> and then <c>Failed to
        /// write meta file</c>, and the exception unwinds all the way out of <c>Run</c>. It is purely
        /// timing-dependent, which is why a real run lost exactly the slow sheets — <c>sprGriffon2</c>,
        /// <c>sprGriffon4</c>, <c>sprGutsy1</c>, <c>sprProtect1</c>, <c>sprRanger1</c> — and printed no
        /// summary at all. A locked <c>.meta</c> must degrade to a reported warning, never to a dead run:
        /// a half-imported project that claims nothing happened is the worst of the available outcomes.</para>
        /// </summary>
        static bool Reimport(TextureImporter importer, string assetPath, UnitDefinition unit, Result result)
            => Reimport(importer, assetPath, unit.id, result);

        /// <summary>
        /// The same retry, addressed by a label rather than a unit — the NPC pass has an
        /// <see cref="NpcDefinition"/>, not a <see cref="UnitDefinition"/>, and the only thing the
        /// warning needs is a name to blame.
        /// </summary>
        static bool Reimport(TextureImporter importer, string assetPath, string label, Result result)
        {
            for (int attempt = 1; attempt <= ReimportAttempts; attempt++)
            {
                try
                {
                    importer.SaveAndReimport();
                    return true;
                }
                catch (Exception e)
                {
                    if (attempt == ReimportAttempts)
                    {
                        result.Warnings.Add($"{label}: could not reimport {assetPath} after " +
                                            $"{ReimportAttempts} attempts: {e.Message}");
                        return false;
                    }

                    // Back off, so the in-flight import can finish and release the .meta. Grows each
                    // round because the thing being waited on is a large texture decode, not a lock
                    // that clears in a fixed time.
                    System.Threading.Thread.Sleep(ReimportRetryDelayMs * attempt);
                }
            }

            return false;
        }

        /// <summary>
        /// <see cref="UnitSheetLayout.PivotFor"/> for one unit, additionally reporting a registration
        /// point that Unity's 0-1 pivot range cannot represent.
        /// </summary>
        static Vector2 PivotFor(UnitDefinition unit, Vector2Int cell, Result result)
        {
            Vector2Int reg = unit.registrationPoint;

            Vector2 raw = UnitSheetLayout.PivotFor(reg, cell);
            float cx = Mathf.Clamp01(raw.x);
            float cy = Mathf.Clamp01(raw.y);

            // Unity requires a pivot inside the unit square. The oracle permits a registration point
            // outside the cell, so clamping is a real loss of information and is reported.
            if (!Mathf.Approximately(cx, raw.x) || !Mathf.Approximately(cy, raw.y))
            {
                result.Warnings.Add($"{unit.id}: registration point ({reg.x},{reg.y}) is outside the " +
                                    $"cell {cell.x}x{cell.y}; pivot clamped from ({raw.x:F3},{raw.y:F3}) to " +
                                    $"({cx:F3},{cy:F3}) because Unity requires 0-1.");
            }

            return new Vector2(cx, cy);
        }

        /// <summary>
        /// Point the single-sprite <c>sprite</c> field at the unit's <b>resting frame</b> — the first
        /// cell of its <c>stay</c> state.
        ///
        /// <para><b>Deliberately not the icon cell, which is what this method used to write.</b>
        /// <c>icoX</c>/<c>icoY</c> read as "the cell that is the unit's picture", but that is not what
        /// the oracle does with them. <c>Unit.initIco</c> (<c>Unit.as:910-948</c>) blits that cell into
        /// <c>Unit.arrIcos</c>, a <i>static table</i> whose only reader is <c>PipPageInfo.as:439-442</c>
        /// — the PipBoy unit list. Nothing on the world renderer touches it. The five units that
        /// declare <c>icoY</c> are <c>merc1</c>–<c>merc5</c> with <c>icoY='2'</c>, and the <c>merc</c>
        /// family puts <c>die</c> at row 2 — so the old code made those five render their <b>death
        /// frame</b> as a standing sprite.</para>
        ///
        /// <para>The world sprite is whatever <c>animState</c> holds, and every unit class initialises
        /// that to <c>"stay"</c> (<c>Unit.as:2860</c>, <c>UnitAlicorn.as:189</c>,
        /// <c>UnitAnt.as:52</c>, …), so the resting frame is <c>stay</c>'s first cell. All 26
        /// <c>stay</c> declarations in <c>AllData.as</c> resolve to row 0 — 23 by the absent-<c>y</c>
        /// default and 3 written explicitly as <c>y='0'</c> — but the row is read back out of the
        /// parsed state rather than assumed, because assuming it is the mistake being fixed here.</para>
        ///
        /// <para><c>iconCell</c> stays on the definition as data for a future PipBoy reader; this
        /// method no longer conflates the two.</para>
        /// </summary>
        static void AssignRestingFrame(UnitDefinition unit, Sprite[] flat, int cols, int rows,
                                       Result result)
        {
            // One implementation of "which cell is the resting frame", shared with the runtime and
            // covered by the EditMode tests in Tests/Editor/UnitSprite.
            Vector2Int rest = UnitSheetLayout.RestingCell(unit.animations);
            int col = rest.x;
            int row = rest.y;

            if (row >= rows || col >= cols)
            {
                result.Warnings.Add($"{unit.id}: resting cell ({col},{row}) is outside the " +
                                    $"{cols}x{rows} sheet; no resting sprite assigned.");
                return;
            }

            Sprite sprite = flat[row * cols + col];
            if (sprite != null)
            {
                SetPrivateField(unit, "sprite", sprite);
            }
        }

        // ── DisplayObject pass ───────────────────────────────────────────────

        /// <summary>
        /// Which DisplayObject names supply this unit's visual, or null when there is none.
        /// Order: the declared <c>vclass</c>, then the <c>visual{Id}</c> convention, then the
        /// code-assigned table, then the oracle's <c>vis{id}</c> derivation.
        /// </summary>
        static string[] ResolveVisualNames(UnitDefinition unit, Result result)
        {
            if (!string.IsNullOrWhiteSpace(unit.visualClassName))
            {
                return new[] { unit.visualClassName };
            }

            // Several units leave the visual to their controller, but the name is still mechanical:
            // bloat7 -> visualBloat7, vendor -> visualVendor, doctor -> visualDoctor. Verified against
            // the source tree before use, so a convention that stops holding is reported, not guessed at.
            //
            // The derivation itself lives in `UnitVisualNaming` because `UnitSpriteAnchor` has to reach
            // the same symbol at runtime to anchor the sprite it draws; this method only adds the folder
            // probe, which is an editor-only question.
            string derived = UnitVisualNaming.VisualNameFor(unit.id);
            if (derived != null && FindVisualFolder(derived) != null)
            {
                return new[] { derived };
            }

            // `training` is the training dummy. `UnitTrain.as:38-49` picks between two DisplayObjects on
            // a flag that comes from the **room placement**, not the unit: `<obj id="training" tr="1"/>`
            // gives `visualTrainArmor` (and `skin = 20`), anything else gives `visualTrain`. Both are
            // therefore imported, and the spawner chooses. The values are verified against the source
            // tree at import time — a missing folder is reported rather than silently producing a unit
            // with no visual.
            string[] explicitNames = UnitVisualNaming.CodeAssignedVisualFor(unit.id);
            if (explicitNames != null)
            {
                return explicitNames;
            }

            // ── The oracle's own derivation: `vis` + id ───────────────────────────────────────────
            //
            // `UnitTrap.as:22`, `UnitTrigger.as:56` and `UnitDamager.as:54` all read
            // `vis = Res.getVis("vis" + id, vismtrap)` — the ONE visual rule in the game that lives in
            // code rather than in data. This importer only knew `vclass` and `blit`, so all ten units
            // that use it imported as colliders with no art: the three satchel charges (`damexpl1`),
            // the hidden grenade thrower, the hidden shooter, and every `trig*`/`mtrap` trap. In
            // `rooms_begin/room_1_4` that is the reported "no visible bombs".
            //
            // Presence is the whole test — exactly like `Res.getVis`, which falls through to
            // `vismtrap` when the derived class does not exist. Measured over the 83 sprite-less
            // definitions: only ten have a `DefineSprite_*_vis<id>` folder, so this cannot hand a unit
            // someone else's picture.
            string fromId = TrapVisualNaming.CandidateFor(unit.id);
            if (fromId != null && FindVisualFolder(fromId) != null)
            {
                return new[] { fromId };
            }

            return null;
        }

        /// <summary>
        /// One frame of a planned DisplayObject clip: the <c>osn</c> canvas it is drawn on, and the
        /// child frame (if any) pasted onto it.
        /// </summary>
        sealed class ClipFrame
        {
            /// <summary>The <c>osn</c> frame render — the canvas, and the picture when there is no child.</summary>
            public string BasePng;

            /// <summary>The child clip's frame to paste on top, or null when the frame is the child itself.</summary>
            public string OverlayPng;

            /// <summary>Where the overlay's top-left goes inside the base canvas.</summary>
            public int OffsetX;
            public int OffsetY;

            /// <summary>
            /// True when the overlay is composited on a <b>blank</b> canvas instead of <see cref="BasePng"/>.
            /// </summary>
            /// <remarks>
            /// FFDec renders an <c>osn</c> frame with its child clip's first pose already in it, so the
            /// render cannot be used as the base when the child is the animation being extracted — see
            /// <see cref="DisplayObjectClipLayout.StateFrameCanvas"/>. It is still used to <i>measure</i>
            /// the paste offset, which is why the path stays on this struct.
            /// </remarks>
            public bool FreshCanvas;
        }

        /// <summary>
        /// Import a <c>vclass</c> unit's <c>osn</c> clip — the animation the DisplayObject is drawn
        /// from — and wire it onto the definition as a one-row sheet plus the states it names.
        /// </summary>
        ///
        /// <remarks>
        /// <para><b>What was wrong.</b> Every <c>&lt;vis vclass='visualX'/&gt;</c> unit in the game is
        /// a container MovieClip whose own timeline is <i>one</i> frame, and that frame's entire content
        /// is a child named <c>osn</c>. The importer copied the container's frames, so it wrote exactly
        /// one PNG per unit and an empty <c>animations</c> set — and <c>UnitAnimator</c>, which reads
        /// that set, therefore had nothing to step. 43 of the 82 units that draw from a DisplayObject
        /// have an <c>osn</c> clip with more than one frame; <b>the bloat family and both bloodwings
        /// were among them</b>, which is the "no animation" report this pass answers.</para>
        ///
        /// <para><b>The two shapes of clip, and why only one of them is a set of states.</b>
        /// <see cref="DisplayObjectClipLayout.Segments"/> splits the clip at its labels. When every
        /// segment is a single frame the label is choosing <i>which child is on stage</i>, and the child
        /// is the animation — <c>visualBloodwing</c>'s <c>stay/fly/attack/die</c> over four one-frame
        /// segments, with 1/6/1/20 frames in the children. When the segments are several frames long the
        /// labels are section markers on a timeline nobody calls <c>gotoAndStop</c> on
        /// (<c>visualVendor</c>: <c>stay</c> 1, <c>move1</c> 2..50, <c>move2</c> 51..96); treating those
        /// as states would freeze a shopkeeper on its first frame, so those units keep the frame they
        /// already have and are listed in <see cref="Result.ClipsNotImported"/>.</para>
        ///
        /// <para><b>An unlabelled clip is the whole animation.</b> <c>UnitBloat.animate()</c> is an
        /// empty override (<c>UnitBloat.as:219-221</c>) — the bloat's <c>osn</c> simply plays and loops,
        /// which is the three frames this pass files under <c>stay</c>, the id <c>Unit.as:2860</c>
        /// initialises <c>animState</c> to.</para>
        ///
        /// <para><b>Everything is written into the container's own canvas, measured from the container's
        /// own PNG.</b> The outer symbol's single frame is the <c>osn</c> canvas scaled by its placement
        /// matrix (0.287 for the bloodwing, 1.0 for every bloat), so the composited clip is downscaled to
        /// the size of <c>1.png</c> in the outer symbol's folder. That size is <b>read from the file, not
        /// recomputed from the matrix</b>: recomputing gives 101x107 for the bloodwing where the export is
        /// 100x107, and a frame one pixel wider than the sprite it replaces would shift the pivot and the
        /// anchor for every frame. Reading it means the new frames cannot disagree with the size the game
        /// already draws, so no draw-time scale, pivot or anchor rule has to change.</para>
        /// </remarks>
        /// <returns>
        /// <see cref="DisplayClipImportResult.Imported"/> when the clip was written and wired;
        /// <see cref="DisplayClipImportResult.RejectedKeepExisting"/> when the clip exists but was
        /// refused and the unit's existing art must survive; <see cref="DisplayClipImportResult.NotApplicable"/>
        /// when there is no clip and the outer symbol's own frames are the visual.
        /// </returns>
        static DisplayClipImportResult ImportDisplayClip(UnitDefinition unit, string visualName,
                                                         Dictionary<string, int> symbols, SWFFile swf,
                                                         Result result)
        {
            // Both readers report their own failure once per run; without them the outer-frame path is
            // still correct, so this is a silent fallback rather than a second warning.
            if (symbols == null || swf == null)
            {
                return DisplayClipImportResult.NotApplicable;
            }

            if (!symbols.TryGetValue(visualName, out int visualSymbolId) ||
                !swf.Symbols.TryGetValue(visualSymbolId, out SWFSymbol visualSymbol))
            {
                return DisplayClipImportResult.NotApplicable;
            }

            SWFPlacement osn = FindPlacement(visualSymbol, "osn");
            if (osn == null || osn.CharacterId <= 0)
            {
                // No `osn` child. For 114 of the 175 `visual*` symbols that is genuinely a static prop
                // or effect and the outer frame is the whole visual — not a gap, not a warning. The one
                // exception is the bloat emitter, whose animation is a nested clip rather than a named
                // child; see ImportBloatEmitterClip.
                if (string.Equals(visualName, BloatEmitterVisualName, StringComparison.Ordinal))
                {
                    return ImportBloatEmitterClip(unit, visualName, visualSymbol, swf, result);
                }

                return DisplayClipImportResult.NotApplicable;
            }

            // The six turret mounts are excluded on purpose. `UnitTurret` animates a gun and a lamp
            // INSIDE the mount's MovieClip, and `TurretPartPresenter` already rebuilds those two as
            // separate renderers from the baked frame. Playing the baked frames as well would draw the
            // gun twice — once swinging with the body, once held by the presenter.
            if (TurretSpriteOrigin.TryGet(unit.id, out _))
            {
                return DisplayClipImportResult.NotApplicable;
            }

            if (!swf.Symbols.TryGetValue(osn.CharacterId, out SWFSymbol osnSymbol))
            {
                result.Warnings.Add($"{unit.id}: {visualName}'s `osn` ({osn.CharacterId}) is not a " +
                                    "DefineSprite in assets.swf, so its clip cannot be read. The " +
                                    "resting frame is imported instead.");
                return DisplayClipImportResult.NotApplicable;
            }

            string[] osnFolders = SourceImportPaths.PfeSpriteFoldersById(osn.CharacterId);
            if (osnFolders.Length != 1)
            {
                result.Warnings.Add($"{unit.id}: {visualName}'s `osn` is symbol {osn.CharacterId}, but " +
                                    $"pfe/sprites holds {osnFolders.Length} folder(s) matching " +
                                    $"DefineSprite_{osn.CharacterId}*. The resting frame is imported instead.");
                return DisplayClipImportResult.NotApplicable;
            }

            string[] osnPngs = Directory.GetFiles(osnFolders[0], "*.png")
                .OrderBy(UnitSheetLayout.FrameNumberOf)
                .ToArray();

            if (osnPngs.Length == 0)
            {
                result.Warnings.Add($"{unit.id}: {visualName}'s `osn` folder {osnFolders[0]} holds no PNGs.");
                return DisplayClipImportResult.NotApplicable;
            }

            // ── Split the clip ────────────────────────────────────────────────────────────────────
            var labelByFrame = new string[Math.Max(osnSymbol.FrameCount, osnPngs.Length)];
            foreach (SWFFrame frame in osnSymbol.Frames)
            {
                if (frame.FrameNumber >= 1 && frame.FrameNumber <= labelByFrame.Length)
                {
                    labelByFrame[frame.FrameNumber - 1] = frame.Label;
                }
            }

            int clipLength = Math.Min(osnPngs.Length, Math.Max(osnSymbol.FrameCount, 1));
            DisplayClipSegment[] segments =
                DisplayObjectClipLayout.Segments(labelByFrame, clipLength);

            if (segments.Length == 0)
            {
                return DisplayClipImportResult.NotApplicable;
            }

            bool labelled = !string.IsNullOrEmpty(segments[0].Label) || segments.Length > 1;
            if (labelled && !DisplayObjectClipLayout.IsStateSelector(segments))
            {
                result.ClipsNotImported.Add(
                    $"{unit.id} ({visualName}): a timeline with labelled sections " +
                    $"({DescribeSegments(segments)}), not a set of states — nothing calls " +
                    "`gotoAndStop` on those labels, so the clip plays as one sequence and the unit " +
                    "keeps its single frame.");
                return DisplayClipImportResult.RejectedKeepExisting;
            }

            // ── Plan the frames ──────────────────────────────────────────────────────────────────
            var plan = new List<ClipFrame>();
            var states = new List<(string As3Id, int FirstFrame, int FrameCount)>();

            foreach (DisplayClipSegment segment in segments)
            {
                int firstFrame = plan.Count;

                if (segment.IsSingleFrame)
                {
                    int osnIndex = segment.FirstFrame - 1;

                    // The PNG export can outnumber the SWF's frames, so a segment can name a frame the
                    // symbol does not have. `null` there means "no child to follow", exactly as before.
                    SWFFrame segmentFrame = osnSymbol.Frames.Count >= segment.FirstFrame
                        ? osnSymbol.Frames[segment.FirstFrame - 1]
                        : null;
                    SWFPlacement child = FirstPlacement(segmentFrame);

                    if (child != null && swf.Symbols.TryGetValue(child.CharacterId, out SWFSymbol childSymbol) &&
                        childSymbol.FrameCount > 1 &&
                        TryGetFramePngs(child.CharacterId, childSymbol.FrameCount, out string[] childPngs))
                    {
                        // The label picks a child clip, and the child is the animation: paste each of
                        // its frames onto this state's canvas, at the offset the ink origin gives.
                        //
                        // The CANVAS differs by how many children the frame has. One valid placement
                        // means the child is the whole frame, and FFDec's render of that frame is the
                        // child's FIRST pose — using it as the base would ghost frame 1 behind frames
                        // 2..n (every one of the eleven state-selector units: bloodwing, bloodwing2,
                        // fish1..3, msp, robobrain, sentinel, bossraider, bossraider1, bossnecr). More
                        // than one means the frame also carries sibling shapes that exist nowhere else,
                        // so its render has to stay and the ghost is the lesser evil.
                        int childCount = CountValidPlacements(segmentFrame);
                        bool freshCanvas = childCount == 1;

                        if (childCount > 1)
                        {
                            result.Warnings.Add($"{unit.id}: {visualName}'s `{segment.Label}` frame " +
                                                $"holds {childCount} shapes and one of them is a clip, " +
                                                "so its first pose stays baked into the static siblings' " +
                                                "canvas.");
                        }

                        if (TryMeasurePasteOffset(osnPngs[osnIndex], childPngs[0], out int dx, out int dy))
                        {
                            foreach (string childPng in childPngs)
                            {
                                plan.Add(new ClipFrame
                                {
                                    BasePng = osnPngs[osnIndex],
                                    OverlayPng = childPng,
                                    OffsetX = dx,
                                    OffsetY = dy,
                                    FreshCanvas = freshCanvas,
                                });
                            }
                        }
                        else
                        {
                            result.Warnings.Add($"{unit.id}: {visualName}'s `{segment.Label}` frame " +
                                                "could not be placed over its child clip (no ink to " +
                                                "measure); the state shows its first pose only.");
                            plan.Add(new ClipFrame { BasePng = osnPngs[osnIndex] });
                        }
                    }
                    else
                    {
                        plan.Add(new ClipFrame { BasePng = osnPngs[osnIndex] });
                    }
                }
                else
                {
                    for (int f = segment.FirstFrame; f < segment.FirstFrame + segment.FrameCount; f++)
                    {
                        plan.Add(new ClipFrame { BasePng = osnPngs[f - 1] });
                    }
                }

                states.Add((DisplayObjectClipLayout.As3IdForLabel(segment.Label),
                            firstFrame, plan.Count - firstFrame));
            }

            // A clip of one frame is the picture the outer symbol already provides. Writing it would
            // churn 25 assets to no effect, so the outer path keeps those units.
            int multiFrameStates = states.Count(s => s.FrameCount > 1);
            if (multiFrameStates == 0)
            {
                return DisplayClipImportResult.NotApplicable;
            }

            // ── Canvas and budget ────────────────────────────────────────────────────────────────
            string outerFolder = FindVisualFolder(visualName);
            string outerPng = outerFolder != null ? Path.Combine(outerFolder, "1.png") : null;
            if (outerPng == null || !UnitSheetLayout.TryReadPngSize(outerPng, out int outerWidth, out int outerHeight) ||
                !UnitSheetLayout.TryReadPngSize(osnPngs[0], out int osnWidth, out int osnHeight))
            {
                result.Warnings.Add($"{unit.id}: {visualName}'s frame sizes could not be read, so its " +
                                    "`osn` clip was not imported.");
                return DisplayClipImportResult.NotApplicable;
            }

            long pixels = (long)plan.Count * outerWidth * outerHeight;
            if (pixels > MaxClipPixels)
            {
                result.ClipsNotImported.Add(
                    $"{unit.id} ({visualName}): {plan.Count} frames at {outerWidth}x{outerHeight} = " +
                    $"{pixels / 1_000_000.0:0.0} MPx, over the {MaxClipPixels / 1_000_000} MPx budget. " +
                    "Raise MaxClipPixels if the textures are wanted. The unit keeps whatever frames it " +
                    "already has.");
                return DisplayClipImportResult.RejectedKeepExisting;
            }

            // ── Composite the frames ─────────────────────────────────────────────────────────────
            var canvases = new List<Color32[]>(plan.Count);
            for (int i = 0; i < plan.Count; i++)
            {
                Color32[] basePixels = ReadPngPixels(plan[i].BasePng, out int width, out int height);
                if (basePixels == null)
                {
                    result.Warnings.Add($"{unit.id}: {Path.GetFileName(plan[i].BasePng)} could not be " +
                                        "decoded, so the clip stops at frame " + (i + 1) + ".");
                    break;
                }

                Color32[] canvas = DisplayObjectClipLayout.StateFrameCanvas(
                    plan[i].FreshCanvas, basePixels, width, height);

                if (plan[i].OverlayPng != null)
                {
                    Color32[] overlay = ReadPngPixels(plan[i].OverlayPng, out int ow, out int oh);
                    if (overlay != null)
                    {
                        DisplayObjectClipLayout.PasteOver(canvas, width, height, overlay, ow, oh,
                                                          plan[i].OffsetX, plan[i].OffsetY);
                    }
                }

                canvases.Add(canvas);
            }

            return WriteClipFrames(unit, visualName, result, canvases, osnWidth, osnHeight,
                                   outerWidth, outerHeight, states)
                ? DisplayClipImportResult.Imported
                : DisplayClipImportResult.NotApplicable;
        }

        /// <summary>
        /// Write composited frames as <c>f###.png</c> in the visual's folder, import them as sprites,
        /// and wire the one-row sheet plus each state's row onto the definition.
        /// </summary>
        /// <param name="canvases">One composited frame per sheet column, at the canvas size.</param>
        /// <param name="canvasWidth">Width every canvas is laid out at.</param>
        /// <param name="canvasHeight">Height every canvas is laid out at.</param>
        /// <param name="outerWidth">Width to downscale each frame to — the size the game already draws.</param>
        /// <param name="outerHeight">Height to downscale each frame to.</param>
        /// <param name="states">Each state's AS3 id and the columns it occupies.</param>
        /// <remarks>
        /// Shared by the <c>osn</c> clip and the bloat emitter's nested clip so the two cannot drift on
        /// the things that are easy to get subtly wrong: the downscale target, the stale-frame sweep,
        /// the importer settings, and the `row`/`firstFrame`/`replay` shape of a state row.
        /// </remarks>
        static bool WriteClipFrames(UnitDefinition unit, string visualName, Result result,
                                    List<Color32[]> canvases, int canvasWidth, int canvasHeight,
                                    int outerWidth, int outerHeight,
                                    List<(string As3Id, int FirstFrame, int FrameCount)> states)
        {
            // ── Write the frames ─────────────────────────────────────────────────────────────────
            string targetFolder = $"{VisualArtRoot}/{visualName}";
            EnsureDirectory(targetFolder);

            var written = new string[canvases.Count];
            for (int i = 0; i < canvases.Count; i++)
            {
                Color32[] scaled = DisplayObjectClipLayout.Downscale(canvases[i], canvasWidth, canvasHeight,
                                                                     outerWidth, outerHeight);
                string dest = $"{targetFolder}/f{i + 1:D3}.png";
                WritePng(dest, scaled, outerWidth, outerHeight);
                written[i] = dest;
            }

            if (written.Length == 0)
            {
                return false;
            }

            // A previous run wrote fewer frames (one, in every case before this pass existed). Leaving
            // the tail behind would put PNGs in the folder that no state addresses and that the next
            // reader would have to reason about.
            RemoveStaleFrames(targetFolder, written.Length);

            AssetDatabase.ImportAsset(targetFolder, ImportAssetOptions.ImportRecursive);

            var sprites = new List<Sprite>(written.Length);
            foreach (string assetPath in written)
            {
                var importer = AssetImporter.GetAtPath(assetPath) as TextureImporter;
                if (importer == null)
                {
                    result.Warnings.Add($"{unit.id}: no TextureImporter at {assetPath}");
                    continue;
                }

                ConfigureBase(importer, MaxTextureSize);
                importer.spriteImportMode = SpriteImportMode.Single;

                var settings = new TextureImporterSettings();
                importer.ReadTextureSettings(settings);
                settings.spriteAlignment = (int)SpriteAlignment.Center;
                importer.SetTextureSettings(settings);

                Reimport(importer, assetPath, unit, result);

                var sprite = AssetDatabase.LoadAssetAtPath<Sprite>(assetPath);
                if (sprite != null)
                {
                    sprites.Add(sprite);
                }
            }

            if (sprites.Count == 0)
            {
                return false;
            }

            // ── Wire it ──────────────────────────────────────────────────────────────────────────
            //
            // One row, every state laid end to end, so `UnitAnimator` addresses it with the same
            // row * columns + column arithmetic it uses for a blit sheet. `firstFrame` is the state's
            // column, `length` its frame count, and `replay` restarts it at its own first column.
            SetPrivateField(unit, "spriteSheet", sprites.ToArray());
            SetPrivateField(unit, "spriteSheetColumns", sprites.Count);
            SetPrivateField(unit, "spriteSheetRows", 1);

            // The resting frame is the first cell, exactly as `UnitSheetLayout.RestingCell` reads a
            // sheet: `stay`'s first frame, which is what `RoomUnitSpawner.ApplySprite` draws before the
            // animator takes over.
            SetPrivateField(unit, "sprite", sprites[0]);

            AnimationSet animations = unit.animations ?? new AnimationSet();
            foreach ((string as3Id, int firstFrame, int frameCount) in states)
            {
                var row = new AnimationFrame
                {
                    row = 0,
                    length = frameCount,
                    firstFrame = firstFrame,
                    returnFrame = firstFrame,
                    frameStep = 1f,

                    // A Flash MovieClip loops unless a frame script stops it, and the death and cast
                    // child clips of the bloodwings, the raider bosses, the necr boss, robobrain and
                    // the sentinel all call stop() on their last frame. Reconnecting that to the data
                    // is ShouldReplayState's job; wrapping a clipped death would stand the boss back up.
                    replay = DisplayObjectClipLayout.ShouldReplayState(unit.id, as3Id),
                    isStatic = false,
                };

                if (!animations.TrySet(as3Id, row))
                {
                    // A label the port has no state for (`move1`, `wake`, `opened`). The frames stay in
                    // the sheet — dropping them would shift every later state's columns — but nothing
                    // can select them, and that is worth saying rather than hiding.
                    result.ClipsNotImported.Add(
                        $"{unit.id} ({visualName}): state `{as3Id}` has no field in AnimationSet, so its " +
                        $"{frameCount} frame(s) are in the sheet but unreachable.");
                }
            }

            SetPrivateField(unit, "animations", animations);
            EditorUtility.SetDirty(unit);

            result.UnitClipsImported++;
            result.UnitClipFrames += sprites.Count;

            return true;
        }

        /// <summary>How many shapes a frame draws — the valid placements, i.e. the ones naming a character.</summary>
        /// <remarks>
        /// A <c>PlaceObject2</c> `move` that only re-positions an existing depth keeps its character, and
        /// a removal empties the depth, so a count over the snapshot's placements is the count of shapes
        /// actually on stage. Zero, one and many are the three cases the caller distinguishes.
        /// </remarks>
        static int CountValidPlacements(SWFFrame frame)
        {
            if (frame?.Placements == null)
            {
                return 0;
            }

            int count = 0;
            foreach (SWFPlacement placement in frame.Placements)
            {
                if (placement != null && placement.CharacterId > 0)
                {
                    count++;
                }
            }

            return count;
        }

        // ── The bloat emitter's nested clip ─────────────────────────────────────────────────

        /// <summary>The unit whose animation is a nested clip rather than a named `osn` child.</summary>
        const string BloatEmitterVisualName = "visualBloatEmitter";

        /// <summary><c>DefineSprite_2441</c> — the emitter's static back layer.</summary>
        const int BloatEmitterBackSymbol = 2441;

        /// <summary><c>DefineSprite_2443</c> — the emitter's static front layer.</summary>
        const int BloatEmitterFrontSymbol = 2443;

        /// <summary><c>DefineSprite_2446</c> — one <c>bloat_bulk</c> bubble, 55 frames, looped 2..55.</summary>
        const int BloatBulkSymbol = 2446;

        /// <summary>
        /// Bake <c>visualBloatEmitter</c>'s nested animation — the sixteen staggered
        /// <c>bloat_bulk</c> bubbles over two static layers.
        /// </summary>
        /// <remarks>
        /// <para><b>Why the `osn` path cannot see it.</b> <c>visualBloatEmitter</c> (symbol 2448) is one
        /// frame placing <c>DefineSprite_2447</c>, and 2447 is <b>one</b> frame that stacks
        /// <c>2441</c>, <c>2443</c> and <b>sixteen</b> instances of <c>2446</c>. Nothing is named
        /// <c>osn</c>, nothing is a labelled state, and the clip the game actually sees is buried two
        /// levels down — so the importer copied the single outer frame and the emitter sat as a still
        /// while its sixteen bubbles played in Flash.</para>
        ///
        /// <para><b>The animation is 54 frames, not 55.</b> <c>bloat_bulk_896.as:15-23</c> scripts frame
        /// 1 (<c>gotoAndPlay(floor(random*50+1))</c> — a phase <i>selector</i>, never a visible pose) and
        /// frame 55 (<c>gotoAndPlay(2)</c>). The loop is therefore 2..55, and
        /// <see cref="DisplayObjectClipLayout.BloatBulkFrame"/> owns that wrap.</para>
        ///
        /// <para><b>Phases are staggered by index, not randomised.</b> AS3 gives each of the sixteen
        /// copies its own random start; a baked sheet cannot. An even stagger over the 1..50 range the
        /// oracle draws from keeps the sixteen spread across the whole loop at every frame, which is the
        /// steady state of a random start and stays byte-identical across re-imports. See
        /// <see cref="DisplayObjectClipLayout.BloatBulkPhase"/>.</para>
        ///
        /// <para><b>Every layer is pasted at its SWF transform, measured against the symbols' bounds.</b>
        /// FFDec crops each symbol's PNG to that symbol's bounds, so the placement translation is not the
        /// pixel offset — <see cref="DisplayObjectClipLayout.ChildPasteOffset"/> carries the correction.
        /// Verified against FFDec's own render of 2447: identical ink bounding box, centroid within
        /// 0.12 px.</para>
        /// </remarks>
        static DisplayClipImportResult ImportBloatEmitterClip(UnitDefinition unit, string visualName,
                                                             SWFSymbol visualSymbol, SWFFile swf, Result result)
        {
            if (visualSymbol.Frames.Count == 0)
            {
                return DisplayClipImportResult.NotApplicable;
            }

            SWFPlacement root = FirstPlacement(visualSymbol.Frames[0]);
            if (root == null || !swf.Symbols.TryGetValue(root.CharacterId, out SWFSymbol emitter) ||
                emitter.Frames.Count == 0)
            {
                result.Warnings.Add($"{unit.id}: {visualName} does not place a readable emitter clip, so " +
                                    "its resting frame is imported instead.");
                return DisplayClipImportResult.NotApplicable;
            }

            var statics = new List<SWFPlacement>();
            var bulks = new List<SWFPlacement>();
            bool axisAligned = true;

            foreach (SWFPlacement placement in emitter.Frames[0].Placements)
            {
                if (placement == null || placement.CharacterId <= 0)
                {
                    continue;
                }

                if (placement.CharacterId == BloatEmitterBackSymbol ||
                    placement.CharacterId == BloatEmitterFrontSymbol)
                {
                    statics.Add(placement);
                }
                else if (placement.CharacterId == BloatBulkSymbol)
                {
                    bulks.Add(placement);
                }
                else
                {
                    result.Warnings.Add($"{unit.id}: {visualName}'s emitter clip places symbol " +
                                        $"{placement.CharacterId}, which this pass does not know how to " +
                                        "composite; the resting frame is imported instead.");
                    return DisplayClipImportResult.NotApplicable;
                }

                if (Mathf.Abs(placement.Rotation) > 0.01f ||
                    !Mathf.Approximately(placement.Scale.x, placement.Scale.y))
                {
                    axisAligned = false;
                }
            }

            if (statics.Count == 0 || bulks.Count == 0)
            {
                result.Warnings.Add($"{unit.id}: {visualName}'s emitter clip is missing its " +
                                    $"{(statics.Count == 0 ? "static layers" : "bubble instances")}; the " +
                                    "resting frame is imported instead.");
                return DisplayClipImportResult.NotApplicable;
            }

            if (!axisAligned)
            {
                // Rotated or non-uniformly scaled placements need a real resampler; pasting them
                // untouched would put the bubbles in the wrong place, which looks worse than a still.
                result.Warnings.Add($"{unit.id}: {visualName}'s emitter clip has a rotated or " +
                                    "non-uniformly scaled placement, and the compositor only handles " +
                                    "axis-aligned scales. The resting frame is imported instead.");
                return DisplayClipImportResult.NotApplicable;
            }

            if (!TryGetFramePngs(BloatBulkSymbol, DisplayObjectClipLayout.BloatBulkFrameCount, out string[] bulkPngs) ||
                bulkPngs.Length < DisplayObjectClipLayout.BloatBulkFrameCount)
            {
                result.Warnings.Add($"{unit.id}: {visualName}'s bubble clip is symbol {BloatBulkSymbol}, but " +
                                    $"pfe/sprites holds {(bulkPngs == null ? 0 : bulkPngs.Length)} of the " +
                                    $"{DisplayObjectClipLayout.BloatBulkFrameCount} frames it needs.");
                return DisplayClipImportResult.NotApplicable;
            }

            if (!TryGetFramePngs(BloatEmitterBackSymbol, 1, out string[] backPngs) ||
                !TryGetFramePngs(BloatEmitterFrontSymbol, 1, out string[] frontPngs))
            {
                result.Warnings.Add($"{unit.id}: {visualName}'s static emitter layers " +
                                    $"({BloatEmitterBackSymbol}, {BloatEmitterFrontSymbol}) have no PNG export.");
                return DisplayClipImportResult.NotApplicable;
            }

            // The outer frame's export is found by SYMBOL ID, not by the `_visualBloatEmitter` folder
            // suffix: this symbol is exported as `DefineSprite_2448_symbol2448`, because its AS3 class
            // alias is not the name FFDec gave the export. That is also why the older outer-frame path
            // reported "no DefineSprite_*_visualBloatEmitter folder" and left `ebloat` with no art at
            // all — the symbol was always there, under a name the suffix search cannot see.
            string[] outerFolders = SourceImportPaths.PfeSpriteFoldersById(visualSymbol.SymbolId);
            string outerPng = outerFolders.Length == 1 ? Path.Combine(outerFolders[0], "1.png") : null;
            if (outerPng == null || !UnitSheetLayout.TryReadPngSize(outerPng, out int outerWidth, out int outerHeight))
            {
                result.Warnings.Add($"{unit.id}: {visualName}'s frame size could not be read, so its " +
                                    "emitter clip was not imported.");
                return DisplayClipImportResult.NotApplicable;
            }

            if (!TrySymbolBounds(swf, emitter.SymbolId, out Rect parentBounds) ||
                !TrySymbolBounds(swf, BloatBulkSymbol, out Rect bulkBounds))
            {
                result.Warnings.Add($"{unit.id}: {visualName}'s emitter bounds could not be computed, so " +
                                    "its nested clip cannot be placed.");
                return DisplayClipImportResult.NotApplicable;
            }

            Color32[] back = ReadPngPixels(backPngs[0], out int backWidth, out int backHeight);
            Color32[] front = ReadPngPixels(frontPngs[0], out int frontWidth, out int frontHeight);

            // Frame 1 is the phase selector, so only frames 2..55 are ever drawn — 54 images for a
            // 55-frame clip. Decoding them once keeps the 54-frame loop from reading 16 x 54 files.
            var bulkFrames = new Color32[DisplayObjectClipLayout.BloatBulkFrameCount][];
            int bulkWidth = 0;
            int bulkHeight = 0;
            for (int frameNumber = 2; frameNumber <= DisplayObjectClipLayout.BloatBulkFrameCount; frameNumber++)
            {
                bulkFrames[frameNumber - 1] = ReadPngPixels(bulkPngs[frameNumber - 1], out int w, out int h);
                if (bulkFrames[frameNumber - 1] == null)
                {
                    break;
                }

                bulkWidth = w;
                bulkHeight = h;
            }

            if (back == null || front == null || bulkWidth <= 0 ||
                bulkFrames[DisplayObjectClipLayout.BloatBulkFrameCount - 1] == null)
            {
                result.Warnings.Add($"{unit.id}: {visualName}'s emitter frames could not be decoded.");
                return DisplayClipImportResult.NotApplicable;
            }

            int loopFrames = DisplayObjectClipLayout.BloatBulkLoopFrameCount;
            long pixels = (long)loopFrames * outerWidth * outerHeight;
            if (pixels > MaxClipPixels)
            {
                result.ClipsNotImported.Add(
                    $"{unit.id} ({visualName}): {loopFrames} frames at {outerWidth}x{outerHeight} = " +
                    $"{pixels / 1_000_000.0:0.0} MPx, over the {MaxClipPixels / 1_000_000} MPx budget.");
                return DisplayClipImportResult.RejectedKeepExisting;
            }

            var backOffset = StaticOffset(swf, FindStatic(statics, BloatEmitterBackSymbol), parentBounds);
            var frontOffset = StaticOffset(swf, FindStatic(statics, BloatEmitterFrontSymbol), parentBounds);
            if (backOffset == null || frontOffset == null)
            {
                result.Warnings.Add($"{unit.id}: {visualName}'s static emitter layers could not be " +
                                    "placed, so its nested clip was not imported.");
                return DisplayClipImportResult.NotApplicable;
            }

            var phases = new int[bulks.Count];
            for (int i = 0; i < phases.Length; i++)
            {
                phases[i] = DisplayObjectClipLayout.BloatBulkPhase(i, phases.Length);
            }

            var canvases = new List<Color32[]>(loopFrames);
            for (int step = 0; step < loopFrames; step++)
            {
                // A BLANK canvas, never the emitter's own render: 2447's PNG is all sixteen bubbles at
                // their frame-1 pose, which is exactly the ghost the state-selector path avoids.
                Color32[] canvas = DisplayObjectClipLayout.StateFrameCanvas(true, null, outerWidth, outerHeight);

                DisplayObjectClipLayout.PasteOver(canvas, outerWidth, outerHeight, back, backWidth, backHeight,
                                                  backOffset.Value.x, backOffset.Value.y);
                DisplayObjectClipLayout.PasteOver(canvas, outerWidth, outerHeight, front, frontWidth, frontHeight,
                                                  frontOffset.Value.x, frontOffset.Value.y);

                for (int i = 0; i < bulks.Count; i++)
                {
                    int frameNumber = DisplayObjectClipLayout.BloatBulkFrame(phases[i], step);
                    Color32[] source = bulkFrames[frameNumber - 1];
                    if (source == null)
                    {
                        continue;
                    }

                    float scale = bulks[i].Scale.x;
                    int width = Mathf.Max(1, Mathf.RoundToInt(bulkWidth * scale));
                    int height = Mathf.Max(1, Mathf.RoundToInt(bulkHeight * scale));
                    Color32[] scaled = DisplayObjectClipLayout.Downscale(source, bulkWidth, bulkHeight,
                                                                        width, height);

                    Vector2Int offset = DisplayObjectClipLayout.ChildPasteOffset(
                        scale, bulks[i].Position.x, bulks[i].Position.y,
                        bulkBounds.x, bulkBounds.y, parentBounds.x, parentBounds.y);

                    DisplayObjectClipLayout.PasteOver(canvas, outerWidth, outerHeight, scaled, width, height,
                                                      offset.x, offset.y);
                }

                canvases.Add(canvas);
            }

            var states = new List<(string As3Id, int FirstFrame, int FrameCount)>
            {
                // `Unit.as:2860` starts `animState` at "stay", and the emitter's whole timeline is one
                // looping effect — there is no state to select.
                (DisplayObjectClipLayout.As3IdForLabel(string.Empty), 0, loopFrames),
            };

            // The emitter's own frame IS its bounds, so the canvas and the target size are the same and
            // the downscale is an identity copy. Passing them separately keeps the two meanings apart.
            return WriteClipFrames(unit, visualName, result, canvases, outerWidth, outerHeight,
                                   outerWidth, outerHeight, states)
                ? DisplayClipImportResult.Imported
                : DisplayClipImportResult.NotApplicable;
        }

        /// <summary>A symbol's bounds from the SWF — frame-1 bounds first, then a shape's own rect.</summary>
        static bool TrySymbolBounds(SWFFile swf, int symbolId, out Rect bounds)
        {
            if (swf.Frame1Bounds.TryGetValue(symbolId, out bounds) && bounds.width > 0 && bounds.height > 0)
            {
                return true;
            }

            if (swf.ShapeBounds.TryGetValue(symbolId, out bounds) && bounds.width > 0 && bounds.height > 0)
            {
                return true;
            }

            return false;
        }

        /// <summary>The placement of <paramref name="symbolId"/> among a frame's static layers, or null.</summary>
        static SWFPlacement FindStatic(List<SWFPlacement> placements, int symbolId)
        {
            foreach (SWFPlacement placement in placements)
            {
                if (placement.CharacterId == symbolId)
                {
                    return placement;
                }
            }

            return null;
        }

        /// <summary>Where a static layer's PNG goes inside the emitter's canvas, or null when unplaceable.</summary>
        static Vector2Int? StaticOffset(SWFFile swf, SWFPlacement placement, Rect parentBounds)
        {
            if (placement == null || !TrySymbolBounds(swf, placement.CharacterId, out Rect childBounds))
            {
                return null;
            }

            return DisplayObjectClipLayout.ChildPasteOffset(
                placement.Scale.x, placement.Position.x, placement.Position.y,
                childBounds.x, childBounds.y, parentBounds.x, parentBounds.y);
        }


        /// <summary>The first placement on a frame — the child a one-frame state draws.</summary>
        static SWFPlacement FirstPlacement(SWFFrame frame)
        {
            if (frame?.Placements == null)
            {
                return null;
            }

            foreach (SWFPlacement placement in frame.Placements)
            {
                if (placement != null && placement.CharacterId > 0)
                {
                    return placement;
                }
            }

            return null;
        }

        /// <summary>A symbol's exported frame PNGs in timeline order, or false when the export lacks them.</summary>
        static bool TryGetFramePngs(int symbolId, int expected, out string[] pngs)
        {
            pngs = null;

            string[] folders = SourceImportPaths.PfeSpriteFoldersById(symbolId);
            if (folders.Length != 1)
            {
                return false;
            }

            string[] found = Directory.GetFiles(folders[0], "*.png")
                .OrderBy(UnitSheetLayout.FrameNumberOf)
                .ToArray();

            if (found.Length == 0)
            {
                return false;
            }

            // A short export is still usable — the frames that exist are the ones that exist — but the
            // caller wants to know the count it actually got.
            pngs = found.Length > expected ? found.Take(expected).ToArray() : found;
            return true;
        }

        /// <summary>
        /// Where a child frame's top-left goes inside its parent's canvas, measured from the two
        /// renders — see <see cref="DisplayObjectClipLayout.InkTopLeft"/> for why this is measured
        /// rather than derived from the placement matrix.
        /// </summary>
        static bool TryMeasurePasteOffset(string parentPng, string childPng, out int offsetX, out int offsetY)
        {
            offsetX = 0;
            offsetY = 0;

            Color32[] parent = ReadPngPixels(parentPng, out int pw, out int ph);
            Color32[] child = ReadPngPixels(childPng, out int cw, out int ch);
            if (parent == null || child == null)
            {
                return false;
            }

            Vector2Int parentInk = DisplayObjectClipLayout.InkTopLeft(parent, pw, ph);
            Vector2Int childInk = DisplayObjectClipLayout.InkTopLeft(child, cw, ch);
            if (parentInk.x < 0 || childInk.x < 0)
            {
                return false;
            }

            offsetX = parentInk.x - childInk.x;
            offsetY = parentInk.y - childInk.y;
            return true;
        }

        /// <summary>Decode a PNG to pixels. Returns null when the file is missing or unreadable.</summary>
        static Color32[] ReadPngPixels(string path, out int width, out int height)
        {
            width = 0;
            height = 0;

            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return null;
            }

            Texture2D texture = null;
            try
            {
                texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                if (!texture.LoadImage(File.ReadAllBytes(path), markNonReadable: false))
                {
                    return null;
                }

                width = texture.width;
                height = texture.height;
                return texture.GetPixels32();
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                if (texture != null)
                {
                    UnityEngine.Object.DestroyImmediate(texture);
                }
            }
        }

        /// <summary>Write pixels to a PNG, overwriting whatever is there.</summary>
        static void WritePng(string assetPath, Color32[] pixels, int width, int height)
        {
            Texture2D texture = null;
            try
            {
                texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
                texture.SetPixels32(pixels);
                texture.Apply(false);

                string full = Path.GetFullPath(assetPath);
                EnsureDirectory(Path.GetDirectoryName(full).Replace('\\', '/'));
                File.WriteAllBytes(full, texture.EncodeToPNG());
            }
            finally
            {
                if (texture != null)
                {
                    UnityEngine.Object.DestroyImmediate(texture);
                }
            }
        }

        /// <summary>Delete <c>f###.png</c> files past <paramref name="keep"/> — a longer earlier clip's tail.</summary>
        static void RemoveStaleFrames(string targetFolder, int keep)
        {
            string[] existing = Directory.GetFiles(Path.GetFullPath(targetFolder), "f*.png");
            foreach (string file in existing)
            {
                int number = UnitSheetLayout.FrameNumberOf(file);
                if (number <= keep)
                {
                    continue;
                }

                string assetPath = $"{targetFolder}/{Path.GetFileName(file)}";
                AssetDatabase.DeleteAsset(assetPath);
            }
        }

        static string DescribeSegments(DisplayClipSegment[] segments)
        {
            var parts = new List<string>(segments.Length);
            foreach (DisplayClipSegment segment in segments)
            {
                string label = string.IsNullOrEmpty(segment.Label) ? "(unlabelled)" : segment.Label;
                parts.Add($"{label} {segment.FirstFrame}..{segment.FirstFrame + segment.FrameCount - 1}");
            }

            return string.Join(", ", parts);
        }

        static bool ImportVisual(UnitDefinition unit, string[] visualNames,
                                 Dictionary<string, int> symbols, SWFFile swf, Result result)
        {
            // ── The `osn` clip comes first ──────────────────────────────────────────────────────────
            //
            // A `vclass` unit's art is a container: `visualBloodwing` is ONE frame whose only content
            // is a child MovieClip named `osn`, and `osn` is where the animation lives. Copying the
            // container's own frames — which is all this method did before 2026-10-28 — therefore
            // yields exactly one picture per unit, and `UnitBat.animate()`'s
            // `vis.osn.gotoAndStop("fly")` has nothing to stop on. That is the whole of "the bloat
            // sprites and the bloodwings have no animation": not a missing renderer, not a missing
            // brain — the animator was reading `animations`, and the importer had written an empty set.
            //
            // Single-visual units only. A unit with several visuals (`training`'s
            // visualTrain/visualTrainArmor) is two alternative looks, not a stack, and the clip belongs
            // to whichever one is on screen — the outer-frame path below already handles that shape.
            if (visualNames.Length == 1)
            {
                DisplayClipImportResult clip =
                    ImportDisplayClip(unit, visualNames[0], symbols, swf, result);

                if (clip == DisplayClipImportResult.Imported)
                {
                    return true;
                }

                // A clip that EXISTS but was refused — over the pixel budget, or a labelled timeline —
                // must not fall through to the outer-frame path when the unit already has a baked
                // multi-frame sheet. That path copies the outer symbol's single frame over f001.png,
                // which silently turns an animation into a still: the same destruction as the
                // clip import, arriving from the other side. The refusal has already been reported.
                if (DisplayObjectClipLayout.PreserveExistingSheet(
                        clip, unit.spriteSheet != null ? unit.spriteSheet.Length : 0))
                {
                    return unit.sprite != null;
                }
            }

            var frames = new List<Sprite>();
            int copied = 0;

            foreach (string visualName in visualNames)
            {
                string sourceFolder = FindVisualFolder(visualName);
                if (sourceFolder == null)
                {
                    result.Warnings.Add($"{unit.id}: no DefineSprite_*_{visualName} folder in pfe/sprites");
                    continue;
                }

                string targetFolder = $"{VisualArtRoot}/{visualName}";
                EnsureDirectory(targetFolder);

                // Frame files are named 1.png, 2.png, … — sort numerically, not lexically, or frame 10
                // lands between 1 and 2.
                string[] pngs = Directory.GetFiles(sourceFolder, "*.png")
                    .OrderBy(UnitSheetLayout.FrameNumberOf)
                    .ToArray();

                if (pngs.Length == 0)
                {
                    result.Warnings.Add($"{unit.id}: {visualName} has no PNG frames");
                    continue;
                }

                foreach (string png in pngs)
                {
                    int frame = UnitSheetLayout.FrameNumberOf(png);
                    string dest = $"{targetFolder}/f{frame:D3}.png";
                    try
                    {
                        CopyIfNewer(png, dest);
                        copied++;
                    }
                    catch (Exception e)
                    {
                        result.Warnings.Add($"{unit.id}: could not copy {Path.GetFileName(png)}: {e.Message}");
                    }
                }

                AssetDatabase.ImportAsset(targetFolder, ImportAssetOptions.ImportRecursive);
                result.VisualsImported++;
            }

            if (copied == 0)
            {
                return false;
            }

            // Configure and collect. The pivot here is a documented first pass: the DisplayObject
            // exports carry no registration point, and deriving one needs the SWF symbol bounds that
            // CharacterSpriteImporter reads through SWFParser. Centre is the honest placeholder.
            foreach (string visualName in visualNames)
            {
                string targetFolder = $"{VisualArtRoot}/{visualName}";
                if (!AssetDatabase.IsValidFolder(targetFolder))
                {
                    continue;
                }

                string[] assets = AssetDatabase.FindAssets("t:Sprite", new[] { targetFolder });
                var ordered = assets
                    .Select(AssetDatabase.GUIDToAssetPath)
                    .OrderBy(p => UnitSheetLayout.FrameNumberOf(p))
                    .ToArray();

                foreach (string assetPath in ordered)
                {
                    var importer = AssetImporter.GetAtPath(assetPath) as TextureImporter;
                    if (importer == null)
                    {
                        continue;
                    }

                    ConfigureBase(importer, MaxTextureSize);
                    importer.spriteImportMode = SpriteImportMode.Single;

                    var settings = new TextureImporterSettings();
                    importer.ReadTextureSettings(settings);
                    settings.spriteAlignment = (int)SpriteAlignment.Center;
                    importer.SetTextureSettings(settings);

                    // Same retry as the sheet path: these are single frames, but there are ~228 of them
                    // and the loop issues one import per frame, so the same .meta collision applies.
                    Reimport(importer, assetPath, unit, result);

                    var sprite = AssetDatabase.LoadAssetAtPath<Sprite>(assetPath);
                    if (sprite != null)
                    {
                        frames.Add(sprite);
                    }
                }
            }

            if (frames.Count == 0)
            {
                return false;
            }

            // One row of frames, so the runtime can index a DisplayObject visual with the same
            // row * columns + column arithmetic it uses for sheets.
            SetPrivateField(unit, "spriteSheet", frames.ToArray());
            SetPrivateField(unit, "spriteSheetColumns", frames.Count);
            SetPrivateField(unit, "spriteSheetRows", 1);

            // A DisplayObject visual is a code-defined animation, not a sheet with named states, so
            // there is no `stay` row to look up: frame 0 is what it shows at rest. Without this the
            // single-sprite field stayed null and RoomUnitSpawner logged "has no sprite" for every
            // vclass unit even though its frames had just been imported.
            if (frames[0] != null)
            {
                SetPrivateField(unit, "sprite", frames[0]);
            }

            EditorUtility.SetDirty(unit);

            result.VisualFramesCopied += copied;
            return true;
        }

        // ── Griffin arm pass ─────────────────────────────────────────────────

        /// <summary>
        /// Import the five <c>visualGrifArm1..5</c> limbs and hang each one on its griffin.
        ///
        /// <para><b>Why the griffin needs a limb the body does not have.</b> Every other unit holds its
        /// weapon at a point on its own body. <c>UnitMerc</c> overrides <c>setWeaponPos</c> to hang the
        /// weapon on an <c>emit</c> marker inside a <b>separate rotating arm clip</b>
        /// (<c>UnitMerc.as:29</c>, <c>:95-109</c>), so the gun follows the hand as the griffin aims
        /// instead of sliding around its chest. Without the limb the weapon is drawn at the body hold
        /// point and does not look held at all — the reported "its weapon does not turn to the side".</para>
        ///
        /// <para><b>The pivot is baked from measurement, not left at centre.</b> The arm rotates about
        /// its registration point — the shoulder — and that point exists nowhere in the AS3 source: it
        /// is the symbol's own registration, recoverable only from the SWF. It was measured for all five
        /// arms (<see cref="GriffinArmMath.Variants"/>) by taking the union of each arm's <i>rendered</i>
        /// children's bounds through their placement matrices; each result matches the exported PNG's
        /// size to within a pixel, which is what makes the numbers trustworthy rather than plausible.</para>
        ///
        /// <para>Baking it here rather than compensating at runtime is deliberate: every other
        /// DisplayObject visual in this import gets <c>SpriteAlignment.Center</c> as a documented
        /// placeholder, and the runtime compensates for that
        /// (<see cref="PFE.Entities.Units.UnitSpriteAnchor"/> for bodies,
        /// <c>GriffinArmRig.BuildArt</c> for the arm). Writing the real pivot means the compensation
        /// computes to zero and the sprite is also correct in the editor, where nothing compensates.</para>
        /// </summary>
        static void ImportGriffinArms(List<UnitDefinition> units, Result result)
        {
            foreach (UnitDefinition unit in units)
            {
                int variant = GriffinArmVariantFor(unit);
                if (variant == 0)
                {
                    continue;
                }

                GriffinArmMath.GriffinArmVariant spec = GriffinArmMath.Variants[variant - 1];

                string sourceFolder = FindVisualFolder(spec.SymbolName);
                if (sourceFolder == null)
                {
                    result.Warnings.Add(
                        $"{unit.id}: no DefineSprite_*_{spec.SymbolName} folder in pfe/sprites, so the " +
                        "griffin keeps the body hold point instead of its hand");
                    continue;
                }

                string targetFolder = $"{VisualArtRoot}/{spec.SymbolName}";
                EnsureDirectory(targetFolder);

                string[] pngs = Directory.GetFiles(sourceFolder, "*.png")
                    .OrderBy(UnitSheetLayout.FrameNumberOf)
                    .ToArray();

                if (pngs.Length == 0)
                {
                    result.Warnings.Add($"{unit.id}: {spec.SymbolName} has no PNG frames");
                    continue;
                }

                string firstAssetPath = null;
                foreach (string png in pngs)
                {
                    int frame = UnitSheetLayout.FrameNumberOf(png);
                    string dest = $"{targetFolder}/f{frame:D3}.png";
                    CopyIfNewer(png, dest);
                    if (firstAssetPath == null)
                    {
                        firstAssetPath = dest;
                    }
                }

                AssetDatabase.ImportAsset(targetFolder, ImportAssetOptions.ImportRecursive);

                // The pivot needs the sprite's pixel size, which needs the texture to exist — hence the
                // import above, then a reimport once the custom pivot is written. The size comes off the
                // PNG header rather than off the imported texture so a stale .meta cannot feed a stale
                // size back into the pivot.
                Vector2 size = PngPixelSize(pngs[0]);
                if (size.x <= 0f || size.y <= 0f)
                {
                    result.Warnings.Add($"{unit.id}: could not read {spec.SymbolName}'s PNG size");
                    continue;
                }

                float pivotX = spec.OriginPixels.x / size.x;
                float pivotY = 1f - (spec.OriginPixels.y / size.y);

                foreach (string png in pngs)
                {
                    int frame = UnitSheetLayout.FrameNumberOf(png);
                    string assetPath = $"{targetFolder}/f{frame:D3}.png";

                    var importer = AssetImporter.GetAtPath(assetPath) as TextureImporter;
                    if (importer == null)
                    {
                        continue;
                    }

                    ConfigureBase(importer, MaxTextureSize);
                    importer.spriteImportMode = SpriteImportMode.Single;

                    var settings = new TextureImporterSettings();
                    importer.ReadTextureSettings(settings);
                    settings.spriteAlignment = (int)SpriteAlignment.Custom;
                    settings.spritePivot = new Vector2(pivotX, pivotY);
                    importer.SetTextureSettings(settings);

                    Reimport(importer, assetPath, unit, result);
                }

                var armSprite = AssetDatabase.LoadAssetAtPath<Sprite>(firstAssetPath);
                if (armSprite == null)
                {
                    result.Warnings.Add($"{unit.id}: {spec.SymbolName} imported but no Sprite could be loaded");
                    continue;
                }

                SetPrivateField(unit, "armSprite", armSprite);
                EditorUtility.SetDirty(unit);
                result.GriffinArmsWired++;
            }
        }

        /// <summary>
        /// Which griffin arm belongs to a unit — AS3's <c>tr</c>, 1-based, or 0 for "no arm".
        ///
        /// <para>A one-line wrapper over <see cref="GriffinArmMath.VariantIndexForSpriteSheet"/> so the
        /// importer and the runtime cannot disagree about which sheet pairs with which limb. The rule
        /// itself lives in the math class, which is where it is documented and where it is testable
        /// without the editor.</para>
        /// </summary>
        static int GriffinArmVariantFor(UnitDefinition unit)
            => unit == null ? 0 : GriffinArmMath.VariantIndexForSpriteSheet(unit.spriteSheetId) + 1;

        /// <summary>
        /// A PNG's pixel size, read straight from the IHDR chunk (bytes 16-24) — no decode, no texture.
        ///
        /// <para>Read from the <i>source</i> rather than from the imported texture because the pivot is
        /// written in the same step that creates the texture: a first import would have to happen with
        /// no pivot, and a stale <c>.meta</c> from an earlier run would then feed its own size back in.
        /// Returns zero on a file that is not a readable PNG, which the caller reports.</para>
        /// </summary>
        static Vector2 PngPixelSize(string path)
        {
            try
            {
                using (var stream = File.OpenRead(path))
                {
                    var header = new byte[24];
                    if (stream.Read(header, 0, header.Length) < header.Length)
                    {
                        return Vector2.zero;
                    }

                    // 8-byte signature, 4-byte length, "IHDR", then width and height big-endian.
                    int width  = (header[16] << 24) | (header[17] << 16) | (header[18] << 8) | header[19];
                    int height = (header[20] << 24) | (header[21] << 16) | (header[22] << 8) | header[23];
                    return new Vector2(width, height);
                }
            }
            catch (Exception)
            {
                return Vector2.zero;
            }
        }

        static string FindVisualFolder(string visualName)
        {
            string root = Path.Combine(SourceImportPaths.PfeSpritesRoot, string.Empty);
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                return null;
            }

            // Exact suffix match on the export's DefineSprite_{id}_{name} folder.
            string[] hits = Directory.GetDirectories(root, $"DefineSprite_*_{visualName}");
            return hits.Length > 0 ? hits[0] : null;
        }

        // ── Reporting ────────────────────────────────────────────────────────

        /// <summary>
        /// List every declared state that cannot be satisfied by its sheet.
        ///
        /// <para>AS3 copies a cell rect that may lie outside the bitmap, and <c>copyPixels</c> then
        /// copies nothing — so these states render <i>empty</i> in the oracle. That makes them content
        /// gaps to surface rather than errors to fix: <c>raider1</c>–<c>raider6</c>, <c>raider8</c>,
        /// <c>raider9</c> and <c>slaver4</c> have a 9-row sheet but the family declares <c>walk</c> at
        /// <c>y='9'</c>, and only <c>raider7</c> ships a 10-row sheet.</para>
        /// </summary>
        static void ReportOutOfRangeStates(List<UnitDefinition> units, Result result)
        {
            foreach (UnitDefinition unit in units)
            {
                if (unit.spriteSheetColumns <= 0 || unit.spriteSheetRows <= 0)
                {
                    continue;
                }

                if (unit.animations == null)
                {
                    continue;
                }

                foreach (string as3Id in AnimationSet.As3Ids)
                {
                    AnimationFrame frame = unit.animations.Get(as3Id);
                    if (!frame.HasFrames)
                    {
                        continue;
                    }

                    if (frame.row >= unit.spriteSheetRows)
                    {
                        result.OutOfRange.Add(
                            $"{unit.id}.{as3Id}: row {frame.row} but the sheet has " +
                            $"{unit.spriteSheetRows} row(s) — AS3 draws this state empty");
                    }

                    if (frame.length > unit.spriteSheetColumns)
                    {
                        result.OutOfRange.Add(
                            $"{unit.id}.{as3Id}: {frame.length} frames but the sheet has " +
                            $"{unit.spriteSheetColumns} column(s) — frames beyond the last are empty");
                    }
                }
            }
        }

        static string DescribeDetail(Result result)
        {
            var sb = new System.Text.StringBuilder();

            if (result.OutOfRange.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"States the sheet cannot satisfy ({result.OutOfRange.Count}) — these draw " +
                              "empty in AS3, so they are a content gap, not an import failure:");
                foreach (string line in result.OutOfRange.Take(40))
                {
                    sb.AppendLine("    " + line);
                }
            }

            if (result.Unresolved.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"Units with no visual ({result.Unresolved.Count}) — the pure family " +
                              "templates are expected here, since their variants carry the visual:");
                sb.AppendLine("    " + string.Join(", ", result.Unresolved.Take(60)));
            }

            if (result.Warnings.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"Warnings ({result.Warnings.Count}):");
                foreach (string warning in result.Warnings.Take(40))
                {
                    sb.AppendLine("    " + warning);
                }
            }

            return sb.ToString();
        }

        // ── Shared helpers ───────────────────────────────────────────────────

        static void ConfigureBase(TextureImporter importer, int maxTextureSize)
        {
            importer.textureType = TextureImporterType.Sprite;
            importer.spritePixelsPerUnit = PixelsPerUnit;
            importer.filterMode = FilterMode.Point;              // pixel art: no bilinear blur
            importer.textureCompression = TextureImporterCompression.Uncompressed;
            importer.mipmapEnabled = false;
            importer.alphaIsTransparency = true;
            importer.maxTextureSize = maxTextureSize;
        }

        /// <summary>sheet id -> source PNG path, from both sprite swf exports.</summary>
        static Dictionary<string, string> BuildSheetIndex()
        {
            var index = new Dictionary<string, string>();

            foreach (string dir in new[]
                     {
                         SourceImportPaths.TextureImagesRoot("sprite"),
                         SourceImportPaths.TextureImagesRoot("sprite1"),
                     })
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                {
                    continue;
                }

                foreach (string png in Directory.GetFiles(dir, "*.png"))
                {
                    string name = UnitSheetLayout.SheetNameFromFile(png);

                    if (index.ContainsKey(name))
                    {
                        Debug.LogWarning($"[UnitSpriteImporter] sheet '{name}' exists in more than one " +
                                         $"export; using {index[name]} and ignoring {png}");
                        continue;
                    }

                    index[name] = png;
                }
            }

            return index;
        }

        static List<UnitDefinition> LoadUnits()
        {
            if (!Directory.Exists(UnitAssetRoot))
            {
                return new List<UnitDefinition>();
            }

            return AssetDatabase.FindAssets("t:UnitDefinition", new[] { UnitAssetRoot })
                .Select(AssetDatabase.GUIDToAssetPath)
                .OrderBy(p => p)
                .Select(AssetDatabase.LoadAssetAtPath<UnitDefinition>)
                .Where(u => u != null)
                .ToList();
        }

        /// <summary>
        /// Copy a source frame over its imported copy, unless the two already hold the same bytes.
        /// </summary>
        /// <remarks>
        /// <para><b>This used to compare timestamps, and that silently kept a WRONG frame.</b> The test
        /// was <c>source.mtime &gt; dest.mtime</c>, which answers "is the source newer", not "is the
        /// destination right". A destination written by an earlier, different import can easily be
        /// newer than the source it should be replaced from — both come out of the same export, so
        /// their timestamps are within seconds of each other.</para>
        ///
        /// <para><b>What it cost.</b> Before the persona clip pass existed, <c>f001.png</c> was written
        /// from the persona's <i>outer</i> symbol (<c>DefineSprite_3622_visualCalam</c>), which renders
        /// its <c>osn</c> child through the placement matrix — so the frame arrived with the persona's
        /// own <c>1.769</c> scale already baked into the pixels: 153×151 instead of the inner sprite's
        /// 86×85. The clip pass then wrote frames 2..12 from the inner symbol
        /// (<c>DefineSprite_3621</c>) at native size, and left frame 1 alone because its destination
        /// was not older. At runtime <see cref="PFE.Data.Definitions.Campaign.NpcDefinition.visualScaleX"/>
        /// is applied on top, so the resting frame was drawn at <c>1.769²</c> — <b>3.13× too big</b>,
        /// and visibly so the instant an NPC landed out of its <c>fly</c> pose into <c>stay</c>.
        /// The same shape affected <c>visualCalamEncl</c>, <c>visualDoctor</c> and the four vendors,
        /// whose composed frame 1 is scaled <i>down</i> by 0.316 and therefore drawn 10× too small.</para>
        ///
        /// <para>Comparing bytes is the honest test and it is cheap here: ~230 small PNGs, and a size
        /// mismatch short-circuits before any read. It also makes the pass idempotent in the way the
        /// old one claimed to be — re-running it now <i>repairs</i> a stale frame instead of preserving
        /// it, which is the only reason a fix to this importer reaches the folders that already
        /// exist.</para>
        /// </remarks>
        static void CopyIfNewer(string source, string destAssetPath)
        {
            string destFullPath = Path.GetFullPath(destAssetPath);
            EnsureDirectory(Path.GetDirectoryName(destFullPath).Replace('\\', '/'));

            if (File.Exists(destFullPath) && !Differs(source, destFullPath))
            {
                return;
            }

            File.Copy(source, destFullPath, true);
        }

        /// <summary>
        /// Whether two files hold different bytes. Size first, then a chunked compare — the size test
        /// alone would miss a same-length edit, and it is the size test that catches the frame-1 case
        /// before reading anything.
        /// </summary>
        static bool Differs(string a, string b)
        {
            var left = new FileInfo(a);
            var right = new FileInfo(b);

            if (left.Length != right.Length)
            {
                return true;
            }

            const int chunk = 8192;
            var bufferA = new byte[chunk];
            var bufferB = new byte[chunk];

            using (FileStream streamA = File.OpenRead(a))
            using (FileStream streamB = File.OpenRead(b))
            {
                while (true)
                {
                    int readA = streamA.Read(bufferA, 0, chunk);
                    int readB = streamB.Read(bufferB, 0, chunk);

                    if (readA != readB)
                    {
                        return true;
                    }

                    if (readA == 0)
                    {
                        return false;
                    }

                    for (int i = 0; i < readA; i++)
                    {
                        if (bufferA[i] != bufferB[i])
                        {
                            return true;
                        }
                    }
                }
            }
        }

        static void EnsureDirectory(string assetPath)
        {
            string full = Path.GetFullPath(assetPath);
            if (!Directory.Exists(full))
            {
                Directory.CreateDirectory(full);
            }
        }

        /// <summary>
        /// Write a field on the definition. <see cref="UnitDefinition"/> keeps its sprite fields
        /// private-with-Tooltip in places, so the importers in this project set them reflectively —
        /// this matches <see cref="UnitDataImporter"/>'s existing helper rather than introducing a
        /// second convention.
        /// </summary>
        static void SetPrivateField(UnitDefinition unit, string fieldName, object value)
        {
            var field = typeof(UnitDefinition).GetField(
                fieldName,
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic);

            if (field == null)
            {
                Debug.LogError($"[UnitSpriteImporter] UnitDefinition has no field '{fieldName}'");
                return;
            }

            field.SetValue(unit, value);
        }
    }
}
#endif
