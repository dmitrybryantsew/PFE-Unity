using UnityEngine;
using UnityEditor;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using PFE.Data.Definitions;

namespace PFE.Editor.Importers
{
    /// <summary>
    /// Imports UnitDefinition assets from AllData.as ActionScript file.
    /// Parses <unit> tags and nested elements (phis, move, comb, vis, etc.)
    /// </summary>
    public class UnitDataImporter
    {
        private static string AllDataPath => SourceImportPaths.AllDataAsPath;
        private static readonly string OutputPath = "Assets/_PFE/Data/Resources/Units";

        [MenuItem("PFE/Data/Import Units from AllData.as", priority = 20)]
        public static void ImportUnits() => Run(overwriteExisting: false);

        /// <summary>
        /// Refresh every existing unit asset in place from <c>AllData.as</c>.
        /// </summary>
        /// <remarks>
        /// Separate from <see cref="ImportUnits"/> because the two have different blast radii, and the
        /// old single entry point was create-only вЂ” so a fix to this importer could never reach an asset
        /// that already existed. That is not a hypothetical: re-running the plain import after the
        /// faction fix reported <c>Imported: 0, Skipped: 148</c> and looked like success while changing
        /// nothing.
        ///
        /// <para>Updates in place (<see cref="AssetDatabase.LoadAssetAtPath{T}"/> + <c>SetDirty</c>)
        /// rather than delete-and-recreate, so the asset keeps its GUID. Nothing references these by
        /// GUID today вЂ” units load through <c>Resources.LoadAll</c> at boot вЂ” but recreating them would
        /// make that a trap for whoever adds the first prefab reference.</para>
        ///
        /// <para>Mirrors the convention already in this repo: <c>WeaponDataImporter</c> load-or-creates,
        /// and <c>RoomTemplateImporterWindow</c> gates the same decision behind an explicit
        /// overwrite flag. The flag is the menu entry here, plus a confirmation, because this path
        /// discards manual edits.</para>
        /// </remarks>
        [MenuItem("PFE/Data/Reimport Units (Overwrite Existing)", priority = 21)]
        public static void ReimportUnits()
        {
            int existing = 0;
            if (Directory.Exists(OutputPath))
                existing = Directory.GetFiles(OutputPath, "*.asset").Length;

            bool proceed = EditorUtility.DisplayDialog(
                "Reimport units?",
                $"This rewrites {existing} unit asset(s) in\n{OutputPath}\n\n" +
                "Every field is re-derived from AllData.as, so any manual edit to those assets is lost. " +
                "The assets are git-tracked, so the change is recoverable.",
                "Reimport", "Cancel");

            if (!proceed) return;

            Run(overwriteExisting: true);
        }

        private static void Run(bool overwriteExisting)
        {
            int imported = 0;
            int updated  = 0;
            int skipped  = 0;
            int unresolved = 0;

            // Animation coverage, reported at the end. A unit whose rows silently failed to parse
            // would otherwise look identical to a unit the source gives no animations for вЂ” which is
            // the normal state of the 24 vclass units, so the two must be distinguishable in the log.
            int animUnits = 0;
            int animRows = 0;
            int animOverrides = 0;
            int animRowsWithoutId = 0;
            int animPreserved = 0;
            var animUnmapped = new HashSet<string>();
            var animMissingFamily = new List<string>();

            // Sound coverage. Same reason as the animation counters: "this unit has no death voice in
            // the source" and "the <snd> parse silently found nothing" look identical from the asset
            // alone, and the whole point of the family pass is that the first is rare. A zero here is
            // the signal that the merge stopped working.
            int deathVoiceUnits = 0;
            int runVoiceUnits = 0;
            int combatMusicUnits = 0;

            if (!File.Exists(AllDataPath))
            {
                Debug.LogError(SourceImportPaths.MissingSourceMessage(AllDataPath, "AllData.as"));
                return;
            }

            // Ensure output directory exists
            if (!Directory.Exists(OutputPath))
            {
                Directory.CreateDirectory(OutputPath);
            }

            string content = File.ReadAllText(AllDataPath);

            // Find all unit definitions
            // Pattern: <unit id='...' [attributes]>
            var pattern = @"<unit\s+id='([^']+)'([^>]*)(?:\s*/)?>";
            var matches = Regex.Matches(content, pattern);

            // в”Ђв”Ђ Pass 1: every explicit `fraction` and `parent`, keyed by unit id в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            //
            // Needed because `fraction` is INHERITED, not local. Only 78 of the 148 units carry the
            // attribute; the other 70 declare `parent='raider'` and take the template's value вЂ”
            // `raider1..9` are the clearest case, and `zombie`/`bloat`/`ant` children inherit 1 while
            // `encl`/`ranger`/`hellhound` children inherit 4. `Unit.as:454` defaults the field to 0,
            // so without this walk a spawnable unit silently imports as Neutral instead of as its
            // faction вЂ” and because the old C# default happened to be 2, which is what `raider` and
            // `slaver` carry, the omission looked correct for the majority and wrong only for the
            // monsters and robots.
            var explicitFraction = new Dictionary<string, int>();
            var explicitParent   = new Dictionary<string, string>();

            // в”Ђв”Ђ Pass 1 also captures each unit's node text в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            //
            // Needed for the animation family/variant join. The oracle splits a unit's animations
            // across two nodes: the family (`raider`) declares the <blit> rows and no sheet, the
            // variant (`raider5`) declares the sheet and, usually, no rows. The controller joins them
            // with a double call вЂ” UnitAlicorn.as:233-234 `super.getXmlParam("alicorn"); super.getXmlParam();`
            // вЂ” and the family id is always the unit's own `parent='вЂ¦'` attribute.
            //
            // So resolving the join needs the *family's node text*, which means this has to be
            // collected before the per-unit loop runs. Collecting it here is free: the loop below
            // already walks every match.
            var nodeText = new Dictionary<string, string>();

            var duplicateUnitIds = new List<string>();

            foreach (Match m in matches)
            {
                string uid   = m.Groups[1].Value;
                string attrs = m.Groups[2].Value;

                var fm = Regex.Match(attrs, @"fraction='(\d+)'");
                if (fm.Success) explicitFraction[uid] = int.Parse(fm.Groups[1].Value);

                var pm = Regex.Match(attrs, @"parent='([^']+)'");
                if (pm.Success) explicitParent[uid] = pm.Groups[1].Value;
            }

            // Node text comes from the shared extractor rather than a local scan for the next
            // `</unit>`. See UnitNodeExtractor's remarks: seven self-closing marker units in AllData.as
            // (pony, monster, other, robot, bigrobot, smallrobot, turret) have no body, and a naive
            // forward scan made each one inherit the FOLLOWING unit's physics, combat, vis and
            // animations. Each of those ids appears exactly once, so nothing overwrote the damage.
            nodeText = UnitNodeExtractor.ExtractAllNodes(content, duplicateUnitIds);

            if (duplicateUnitIds.Count > 0)
            {
                // AS3's `AllData.d.unit.(@id == mid)[0]` takes the FIRST node with an id, so a
                // duplicate means this importer and the game would disagree about which one wins.
                Debug.LogWarning(
                    $"AllData.as declares {duplicateUnitIds.Count} duplicate unit id(s): " +
                    $"{string.Join(", ", duplicateUnitIds)}. AS3 reads the first; this importer keeps " +
                    "the last. The definitions are ambiguous until the source is fixed.");
            }

            // Resolve a unit's faction through the `parent` chain. Depth-capped so a malformed cycle
            // cannot hang the importer, and returning null when the chain carries no explicit value,
            // which leaves the unit on `UnitDefinition`'s own default (AS3's 0 = Neutral).
            int? ResolveFraction(string unitId)
            {
                string current = unitId;
                for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(current); depth++)
                {
                    if (explicitFraction.TryGetValue(current, out int value)) return value;
                    string explicitParentId = explicitParent.TryGetValue(current, out string parent)
                        ? parent
                        : null;
                    string next = UnitExtrasParser.ResolveFamilyParentId(current, explicitParentId);
                    if (string.IsNullOrEmpty(next)) return null;
                    current = next;
                }
                return null;
            }

            Debug.Log($"Found {matches.Count} unit definitions in AllData.as");

            foreach (Match match in matches)
            {
                string id = match.Groups[1].Value;
                string attributesStr = match.Groups[2].Value;

                string assetPath = $"{OutputPath}/{id}.asset";
                bool exists = File.Exists(assetPath);

                if (exists && !overwriteExisting)
                {
                    skipped++;
                    continue;
                }

                try
                {
                    // Get the full unit content (from <unit> to </unit>), or just the tag when it is
                    // self-closing вЂ” see UnitNodeExtractor's remarks for why that distinction is
                    // load-bearing rather than cosmetic.
                    string unitContent = UnitNodeExtractor.ExtractNode(content, match.Index, match.Value);

                    // Load the existing asset when refreshing so its GUID survives; create otherwise.
                    UnitDefinition unit = exists
                        ? AssetDatabase.LoadAssetAtPath<UnitDefinition>(assetPath)
                        : ScriptableObject.CreateInstance<UnitDefinition>();

                    if (unit == null)
                    {
                        Debug.LogWarning($"Could not load or create a UnitDefinition for '{id}' ({assetPath})");
                        skipped++;
                        continue;
                    }

                    // Parse basic attributes
                    SetPrivateField(unit, "id", id);

                    // Parse fraction (faction) вЂ” the unit's own attribute, else its `parent` chain.
                    //
                    // `\d+`, not `\d` вЂ” AS3's F_PLAYER is 100 (Unit.as:78), and the single-digit form
                    // silently failed to match `fraction='100'`. The five units that carry it (the
                    // player's allies: npc, vendor, doctor, captive, ponpon) therefore kept the C#
                    // field default instead of importing. A regex that cannot express the value it is
                    // reading is a silent data loss, not a parse error.
                    int? resolvedFraction = ResolveFraction(id);
                    if (resolvedFraction.HasValue)
                    {
                        SetPrivateField(unit, "fraction", (FactionType)resolvedFraction.Value);
                    }
                    else
                    {
                        // The source names no faction anywhere in this unit's chain, so leave the field
                        // alone rather than inventing one вЂ” but COUNT it, because a silent no-op is how
                        // this importer's problems stayed hidden. 16 units are in this state
                        // (littlepip, pony, monster, alicorn, bloat7/8/9, other, robot, bigrobot,
                        // smallrobot, turret, mtrap, mwall, scythe, destr1) and they are templates whose
                        // faction AS3 assigns in the CONTROLLER class, not in data:
                        // `UnitPlayer.as:385` and `UnitTrap.as:32,73` and `UnitTurret.as:401,410` all
                        // set `F_PLAYER`; `UnitZombie.as:502` sets `F_MONSTER`. Rooms also override it
                        // per placed instance вЂ” `RoomsCamp.as:86` `<obj id="turret" вЂ¦ fraction="100"/>`.
                        //
                        // So there is no value this importer can honestly write. Writing AS3's
                        // field default (0) would be wrong for the traps and turrets, which are the
                        // player's. This is left to a deliberate decision, not a guess: see the
                        // 2026-09-27 note in .workbuddy-ai/memory/TOPIC_faction_and_friendly_fire.md.
                        unresolved++;
                    }

                    // Parse category
                    var catMatch = Regex.Match(attributesStr, @"cat='(\d)'");
                    if (catMatch.Success)
                    {
                        int cat = int.Parse(catMatch.Groups[1].Value);
                        SetPrivateField(unit, "category", (UnitCategory)cat);
                    }

                    // Parse parent
                    var parentMatch = Regex.Match(attributesStr, @"parent='([^']+)'");
                    if (parentMatch.Success)
                    {
                        SetPrivateField(unit, "parentId", parentMatch.Groups[1].Value);
                    }

                    // Parse the loot-table key (`cont`) and the legacy controller write.
                    //
                    // `cont` is AS3 `inter.cont` вЂ” the table `Unit.dropLoot()` rolls (Unit.as:1005-1009) вЂ”
                    // and it belongs on `lootTableKey`. It has always been written to `controllerId`
                    // instead, which is the "lookalike" RoomInstance.controllerId documents: the
                    // controller selector is `cl=` on <obj> rows, a different attribute on a different
                    // element.
                    //
                    // The `controllerId` write is deliberately KEPT. Removing it is not a no-op:
                    // RoomUnitSpawner resolves the controller as placement.cl -> definition.controllerId
                    // -> definition.parentId -> unit id, and for the units that have no <obj> row
                    // (raider5, slaver1, zebra1, merc1, scorp1, turret0, вЂ¦) the placement carries no `cl`
                    // at all вЂ” so this field is what currently picks their controller. Dropping the write
                    // would move slaver*/zebra*/merc* off the shared ArmedShooterController and onto
                    // their own, which is a
                    // combat change, not a loot one. Fixing it is its own task; the loot path no longer
                    // depends on it.
                    var contMatch = Regex.Match(attributesStr, @"cont='([^']+)'");
                    if (contMatch.Success)
                    {
                        SetPrivateField(unit, "lootTableKey", contMatch.Groups[1].Value);
                        SetPrivateField(unit, "controllerId", contMatch.Groups[1].Value);
                    }

                    // Parse XP reward
                    var xpMatch = Regex.Match(attributesStr, @"xp='(\d+)'");
                    if (xpMatch.Success)
                    {
                        int xp = int.Parse(xpMatch.Groups[1].Value);
                        SetPrivateField(unit, "xpReward", xp);
                    }

                    // The runtime unit name comes from the `unit` localisation table keyed by id
                    // (AS3 Unit.as:997-1000). Keep the id here as the editor/debug cache; the
                    // AllData `<n>` text is Russian and would bake a single language into the asset.
                    SetPrivateField(unit, "displayName", id);

                    // Defaults FIRST, then the XML on top of them.
                    //
                    // Order is load-bearing, not cosmetic: SetUnitDefaults writes `dexterity = 1` and
                    // `skill = 1`, and ParseCombat reads those same two fields from the `<comb>` tag вЂ”
                    // 71 units carry `dexter=` (values up to 100) and 34 carry `skill=`. With the
                    // defaults last, every one of those was overwritten with 1: `dexter='100'` imported
                    // as 1, a 100x error on a combat stat. A default means "the value to use when the
                    // source is silent", so it cannot run after the source has spoken.
                    SetUnitDefaults(unit);

                    List<string> inheritanceChain = UnitExtrasParser.BuildFamilyFirstChain(
                        id, unitContent, nodeText, explicitParent);

                    // AS3 `UnitRaider.getXmlParam` calls `super.getXmlParam(this.parentId)` before
                    // `super.getXmlParam()`, so `<move>`, `<comb>`, `<vis>`, `<un>` and `<param>`
                    // inherit down the `parent` chain with the variant's own attributes winning.
                    // The chain above is the same walk; this merged view exists so the fields that no
                    // per-tag parser owns (damwall, levitatk, telecolor, hbonus, izvrat, isNpc,
                    // invulnerable, gren, acttrap) are read from the identical inherited attributes.
                    string mergedParentId = explicitParent.TryGetValue(id, out string parentForMerge)
                        ? parentForMerge
                        : UnitFamilyInheritance.ReadParentId(unitContent);
                    string mergedContent = UnitFamilyInheritance.BuildMergedContent(
                        id, mergedParentId, unitContent, nodeText);

                    // Parse physics (<phis> tag)
                    ParsePhysics(unit, inheritanceChain);

                    // Parse parameters (<param> tag) вЂ” AS3 `node = node0.param[0]` (`Unit.as:1338`)
                    //
                    // The family flags also walk the `parent` chain: AS3 subclasses (UnitRaider,
                    // UnitZombie, UnitAlicorn, вЂ¦) call `super.getXmlParam(parentId)` before their own
                    // node, so a variant keyed `parent='raider'` inherits the template's `pony='1'`.
                    // Only the six creature-family flags inherit here; the older attributes keep the
                    // own-node-only slice they have always had.
                    ParseParams(unit, inheritanceChain);

                    // Parse unit extras (<un> tag) вЂ” AS3 `node0.un` (`UnitZombie.as:151-165`).
                    // Reads `parentId`, which ParseParams does not touch, so the two are independent.
                    ParseUnitExtras(unit, unitContent, inheritanceChain);

                    // Parse movement (<move> tag)
                    ParseMovement(unit, inheritanceChain);

                    // Parse combat (<comb> tag)
                    ParseCombat(unit, inheritanceChain);

                    UnitFamilyInheritance.ApplyToDefinition(unit, mergedContent);

                    // Parse vulnerabilities (<vulner> tag)
                    ParseVulnerabilities(unit, unitContent);

                    // Parse vision (<vis> tag)
                    ParseVision(unit, unitContent);

                    // Parse animations (<blit> rows), joined with the unit's family node.
                    //
                    // After ParseVision on purpose: the family node is the unit's `parent`, which is
                    // resolved from data rather than from the controller class (the two coincide in
                    // every case вЂ” see AnimationSet's remarks). `parent` is only read here, never
                    // written, so ordering against ParseVision is not load-bearing вЂ” but keeping the
                    // visual tags adjacent is.
                    string familyId = UnitExtrasParser.ResolveFamilyParentId(
                        id,
                        explicitParent.TryGetValue(id, out string explicitParentForUnit)
                            ? explicitParentForUnit
                            : null);
                    string familyContent = null;
                    if (familyId != null && !nodeText.TryGetValue(familyId, out familyContent))
                    {
                        // A parent that is not a unit in this file. AS3 would throw on the lookup; here
                        // it just means no family pass, which leaves the unit with its own rows only.
                        animMissingFamily.Add($"{id}->{familyId}");
                    }

                    var anim = UnitAnimationParser.Parse(unitContent, familyContent);

                    // A `vclass` unit has NO <blit> rows: its animation is the DisplayObject clip that
                    // UnitSpriteImporter bakes into `animations` вЂ” one state per `osn` label, one row of
                    // frames. Writing this parse result unconditionally therefore deleted exactly what
                    // the sprite pass had just built, so a re-import left the bloat family, both
                    // bloodwings and the raider bosses standing still while their frames sat on disk
                    // unreachable. The rule lives in DisplayObjectClipLayout so it is testable without
                    // Unity; see ShouldPreserveExistingAnimations.
                    if (!DisplayObjectClipLayout.ShouldPreserveExistingAnimations(
                            anim.HasAnyState, unit.spriteSheetId,
                            unit.spriteSheet != null ? unit.spriteSheet.Length : 0,
                            unit.spriteSheetColumns, unit.spriteSheetRows, unit.animations))
                    {
                        SetPrivateField(unit, "animations", anim.Animations);
                    }
                    else
                    {
                        animPreserved++;
                    }

                    if (anim.HasAnyState) animUnits++;
                    animRows += anim.RowsRead;
                    animOverrides += anim.RowsOverridingTemplate;
                    foreach (string unmapped in anim.UnmappedIds) animUnmapped.Add(unmapped);
                    if (anim.RowsWithoutId > 0) animRowsWithoutId += anim.RowsWithoutId;

                    // Parse sounds (<snd> row), joined with the unit's family node exactly as the
                    // animations above are. The family pass is not optional: see ParseSounds.
                    ParseSounds(unit, unitContent, familyContent);

                    if (!string.IsNullOrEmpty(unit.deathSoundId)) deathVoiceUnits++;
                    if (!string.IsNullOrEmpty(unit.soundRun)) runVoiceUnits++;
                    if (!string.IsNullOrEmpty(unit.musicTrack)) combatMusicUnits++;

                    // Parse weapons (<w> tags)
                    ParseWeapons(unit, unitContent);

                    if (exists)
                    {
                        // In place: the fields were written straight onto the loaded instance.
                        EditorUtility.SetDirty(unit);
                        updated++;
                    }
                    else
                    {
                        AssetDatabase.CreateAsset(unit, assetPath);
                        imported++;
                    }
                }
                catch (System.Exception e)
                {
                    Debug.LogError($"Failed to import unit {id}: {e.Message}\n{e.StackTrace}");
                    skipped++;
                }
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            // Say plainly when nothing happened. The old message read "Imported: 0, Skipped: 148" and
            // looked like a success, which is how a create-only importer stayed invisible: the run
            // reported "complete" while changing nothing, and the only clue was a skip count.
            string note = (imported == 0 && updated == 0 && skipped > 0)
                ? $"  Nothing was written вЂ” all {skipped} definition(s) already have an asset. " +
                  "Run PFE/Data/Reimport Units (Overwrite Existing) to refresh them from AllData.as."
                : string.Empty;

            // Surface the units the source is silent about, so the gap is visible in the log rather
            // than discoverable only by diffing assets.
            string factionNote = unresolved > 0
                ? $"  {unresolved} unit(s) declare no faction anywhere in their parent chain and were " +
                  "left as they were вЂ” AS3 sets those in the controller class (traps and turrets are the " +
                  "player's), so the source has no value to import."
                : string.Empty;

            // Animation coverage. Reported separately from the faction note because the two failure
            // modes look the same from outside: a unit with no animations is CORRECT for the 24
            // vclass units (they are drawn as DisplayObjects), so "0 rows" alone proves nothing. The
            // numbers below are what makes a silent parse failure distinguishable from a real absence.
            string animNote = animRows == 0
                ? "  No <blit> rows were found anywhere вЂ” the animation channel imported nothing."
                : $"  Animations: {animUnits} unit(s) with states, {animRows} row(s) read, " +
                  $"{animOverrides} overriding a family row.";

            string unmappedNote = animUnmapped.Count > 0
                ? $"  States with no field in AnimationSet (dropped, not mapped): " +
                  $"{string.Join(", ", animUnmapped)}."
                : string.Empty;

            string noIdNote = animRowsWithoutId > 0
                ? $"  {animRowsWithoutId} <blit> row(s) carried no id and were skipped."
                : string.Empty;

            string missingFamilyNote = animMissingFamily.Count > 0
                ? $"  {animMissingFamily.Count} unit(s) name a parent that is not a unit in AllData.as, " +
                  $"so no family pass ran: {string.Join(", ", animMissingFamily)}."
                : string.Empty;

            // The vclass animations this run declined to overwrite. Not a warning: it is the correct
            // outcome, and printing it is how a reader learns that "0 rows" did not mean "0 states".
            string preservedNote = animPreserved > 0
                ? $"  {animPreserved} vclass unit(s) kept the animation their DisplayObject clip baked " +
                  "(no <blit> rows to replace it with)."
                : string.Empty;

            // Sound coverage. The family merge is what makes these non-zero; if the numbers collapse to
            // near-zero the <snd> parse has broken, not the data.
            string sndNote = deathVoiceUnits == 0
                ? "  No unit imported a death voice вЂ” the <snd> parse (family merge included) found nothing."
                : $"  Sounds: {deathVoiceUnits} unit(s) with a death voice, {runVoiceUnits} with a run " +
                  $"loop, {combatMusicUnits} with combat music.";

            Debug.Log($"Unit import complete. Imported: {imported}  Updated: {updated}  " +
                      $"Skipped: {skipped}  Faction-unspecified: {unresolved}{note}{factionNote}" +
                      $"{animNote}{unmappedNote}{noIdNote}{missingFamilyNote}{preservedNote}{sndNote}");
        }

        private static void ParsePhysics(UnitDefinition unit, IReadOnlyList<string> chainContents)
        {
            UnitExtrasParser.PhysicsOverlay overlay = UnitExtrasParser.ParsePhysicsOverlay(chainContents);
            if (!overlay.Found) return;

            if (overlay.Width.HasValue)
            {
                SetPrivateField(unit, "width", overlay.Width.Value);
            }

            if (overlay.Height.HasValue)
            {
                SetPrivateField(unit, "height", overlay.Height.Value);
            }

            if (overlay.SitHeight.HasValue)
            {
                SetPrivateField(unit, "sitHeight", overlay.SitHeight.Value);
            }

            if (overlay.Mass.HasValue)
            {
                SetPrivateField(unit, "mass", overlay.Mass.Value);
                SetPrivateField(unit, "massafix", overlay.Massafix ?? 0f);
            }
            else if (overlay.Massafix.HasValue)
            {
                SetPrivateField(unit, "massafix", overlay.Massafix.Value);
            }
        }

        /// <summary>
        /// Parses the <c>&lt;param&gt;</c> node вЂ” AS3 <c>Unit.as:1338-1415</c>, where
        /// <c>node = node0.param[0]</c>.
        ///
        /// <para><b>Two of the nineteen attributes are read here вЂ” <c>blood</c> and <c>trup</c> вЂ” and the
        /// rest are a recorded gap rather than a design.</b>
        /// The node carries about nineteen attributes and <c>UnitDefinition</c> has fourteen fields for
        /// them вЂ” <c>invulner</c>, <c>overlook</c>, <c>acttrap</c>, <c>npc</c>, <c>trup</c>,
        /// <c>blood</c>, <c>retdam</c>, <c>hero</c>, <c>pony</c>, <c>zombie</c>, <c>robot</c>,
        /// <c>insect</c>, <c>monster</c>, <c>alicorn</c>, <c>mech</c>, <c>hbonus</c>, <c>izvrat</c> вЂ”
        /// and <b>not one of them was parsed before this method existed</b>; every one sat at the value
        /// <see cref="SetUnitDefaults"/> wrote. <c>trup</c> was one of those: the field
        /// (<c>leavesCorpse</c>) existed, <see cref="SetUnitDefaults"/> wrote <c>true</c> into it, all
        /// 149 assets serialised <c>leavesCorpse: 1</c> вЂ” and <b>nothing read it</b>, so it was a
        /// constant wearing a field's clothes. It is read now, by the three brains whose oracle
        /// <c>animate()</c> gates the death arm on it. Closing the whole node is still its own
        /// workstream (see the notes).</para>
        ///
        /// <para><b>Absent means 0, not "red".</b> AS3 declares <c>public var blood:int = 0</c>
        /// (<c>Unit.as:416</c>) and assigns only when the attribute is present (<c>:1363-1366</c>), so
        /// <c>blood</c> is <c>0</c> for the <b>100 of 134</b> <c>&lt;param&gt;</c> nodes that do not
        /// author it. And <c>blood == 0</c> is not cosmetic: <c>:1417-1420</c> makes the unit
        /// <b>immune to bleed</b>. The port used to hardcode <c>Red</c> for every unit.</para>
        ///
        /// <para><b>Known divergence, pre-existing:</b> this slices the unit's <i>own</i> text, so a
        /// <c>&lt;param&gt;</c> node declared only on a <c>parent=</c> ancestor is not seen. AS3
        /// inherits. The same divergence is already recorded for <c>&lt;vulner&gt;</c> on
        /// <c>IDamageable.Vulnerabilities</c>.</para>
        /// </summary>
        private static void ParseParams(UnitDefinition unit, IReadOnlyList<string> chainContents)
        {
            string attrs = UnitExtrasParser.MergeElementAttributes(chainContents, "param");

            if (attrs != null)
            {
                // Assigned only when present, exactly as AS3 does вЂ” so an absent attribute leaves the
                // field at its own default (None), which is AS3's field default too.
                //
                // The `\b` closes a hazard a previous pass found and chose only to document: the bare
                // `blood='` also matches inside `hblood='20'`, and the oracle does author `hblood` on four
                // `<item>` elements. It was harmless because none of them is a `<param>`, and it stays
                // harmless now вЂ” the anchor just means the next person to move a `hblood` into a `<param>`
                // gets a wrong value *and* a boundary to notice, instead of a silent one.
                var bloodMatch = Regex.Match(attrs, @"\bblood='(\d+)'");
                if (bloodMatch.Success)
                {
                    unit.bloodType = (BloodType)int.Parse(bloodMatch.Groups[1].Value);
                }

                // AS3 `Unit.as:1359-1361`:
                //     if(node.@trup.length()) { this.trup = node.@trup > 0; }
                // PRESENCE first, then the value вЂ” so this is deliberately NOT the `blood` shape above. An
                // absent `trup` must leave the field alone, and AS3's field default is `true`
                // (`Unit.as:422 public var trup:Boolean = true`), not false. Reading absent as false would
                // silently strip the death animation from the 100-odd units that do not author it.
                //
                // `trup` is Russian for "corpse", and that is what it means: `trup == false` is the flag for
                // "destroyed outright" вЂ” no corpse, no death animation, no death rattle. It gates the
                // `die`/`death` arm of every `animate()` that has one (`UnitAnt.as:130`, `UnitMonstrik.as:102`,
                // `UnitZombie.as`), it makes fire and laser damage destroy rather than gib (`:3723`, `:3727`),
                // and it gates the `"trup"` sound (`:4347-4364`).
                var trupMatch = Regex.Match(attrs, @"\btrup='(\d+)'");
                if (trupMatch.Success)
                {
                    unit.leavesCorpse = int.Parse(trupMatch.Groups[1].Value) > 0;
                }

                // AS3 `Unit.as:1367-1369`:
                //     if(node.@retdam.length()) { this.retDamage = node.@retdam > 0; }
                // Presence-tested like `trup`: an absent attribute leaves the field at its false default.
                var retdamMatch = Regex.Match(attrs, @"\bretdam='(\d+)'");
                if (retdamMatch.Success)
                {
                    unit.retDamage = int.Parse(retdamMatch.Groups[1].Value) > 0;
                }

                // AS3 `Unit.as:1353` вЂ” `this.activateTrap = node.@acttrap`.
                var acttrapMatch = Regex.Match(attrs, @"\bacttrap='(\d+)'");
                if (acttrapMatch.Success)
                {
                    SetPrivateField(unit, "activateTrap", int.Parse(acttrapMatch.Groups[1].Value));
                }

                // AS3 `Unit.as:1371-1375`:
                //     if(node.@hero.length()) { this.mHero = true; this.id_name = node.@hero; }
                //
                // The value is a KEY, not a tier: it names the list `Unit.getName()` draws a starred enemy's
                // name from (`Res.namesArr(id_name)`, `:1486`). `mHero` вЂ” "this row may be promoted at all" вЂ”
                // is exactly "the attribute is present", so one string carries both facts and there is no
                // second flag to keep in sync.
                //
                // Quoted with either style: `AllData.as` writes single quotes, and a re-export from the
                // original tooling is as likely to write double.
                var heroMatch = Regex.Match(attrs, @"\bhero='([^']*)'|\bhero=""([^""]*)""");
                if (heroMatch.Success)
                {
                    string hero = heroMatch.Groups[1].Success ? heroMatch.Groups[1].Value : heroMatch.Groups[2].Value;
                    SetPrivateField(unit, "heroType", hero);
                }
            }

            // AS3 `Unit.as:1376-1401` вЂ” `setOpts` reads presence of each family flag on the `<param>`
            // node (`if(node.@pony.length()) this.opt.pony = true;`, вЂ¦). Curated data only ever writes
            // `='1'`, so presence-plus-positive is equivalent and avoids turning a `='0'` into a flag.
            // `isMechanical` is the port's `opt.robot` (`UnitStatusMath` already documents that mapping).
            bool HasFamilyFlag(string name)
            {
                if (chainContents != null)
                {
                    for (int i = 0; i < chainContents.Count; i++)
                    {
                        Match paramMatch = Regex.Match(chainContents[i] ?? string.Empty, @"<param\s+([^>]*)/>");
                        if (!paramMatch.Success) continue;

                        var match = Regex.Match(paramMatch.Groups[1].Value, @"\b" + name + @"='(\d+)'");
                        if (match.Success && int.Parse(match.Groups[1].Value) > 0) return true;
                    }
                }
                return false;
            }

            if (HasFamilyFlag("pony")) SetPrivateField(unit, "isPony", true);
            if (HasFamilyFlag("zombie")) SetPrivateField(unit, "isZombie", true);
            if (HasFamilyFlag("robot")) SetPrivateField(unit, "isMechanical", true);
            if (HasFamilyFlag("insect")) SetPrivateField(unit, "isInsect", true);
            if (HasFamilyFlag("monster")) SetPrivateField(unit, "isMonster", true);
            if (HasFamilyFlag("alicorn")) SetPrivateField(unit, "isAlicorn", true);

            // `mech` is a SEPARATE class flag from `robot` вЂ” AS3 sets both `opt.mech` and `this.mech`
            // from it (`Unit.as:1400-1406`), while `opt.robot` comes only from `robot='1'`. The data
            // proves the difference: `thunderhead`, `mwall`, `scythe` and `destr1` author `mech='1'`
            // and no `robot` at all. Folding the two into `isMechanical` would make a thunderhead
            // count as Robot-family for the Robot Expert perk and would leave its contusion guard
            // reading the wrong flag. See `UnitDefinition.isMech`.
            //
            // Read through the same `HasFamilyFlag` walk as the creature families so a variant that
            // inherits `mech='1'` from its parent behaves like the oracle's `getXmlParam` chain.
            if (HasFamilyFlag("mech")) SetPrivateField(unit, "isMech", true);
        }

        /// <summary>
        /// Apply the unit's <c>&lt;un&gt;</c> element вЂ” AS3's "unit extras" node вЂ” to the definition.
        ///
        /// <para><b>The logic is in <see cref="UnitExtrasParser"/>, not here.</b> This class lives in
        /// <c>PFE.Editor</c>, which <c>PFE.Tests</c> does not reference, so anything decided here can only
        /// be tested by running Unity. <c>res</c> is an overloaded attribute name whose two AS3 owners
        /// disagree about its meaning (<c>UnitZombie</c> reads it as "resurrects",
        /// <c>UnitTrigger</c> as a resource requirement), so getting it wrong is a silent wrong write on
        /// four units вЂ” exactly the kind of decision that needs a test. Same split, and the same reason,
        /// as <see cref="UnitVulnerabilityParser"/>.</para>
        ///
        /// <para><b>Fourteen of the node's twenty-two attributes are read.</b> <c>res</c>,
        /// <c>walker</c>, <c>sniper</c> and <c>stay</c> each have a ported reader, so leaving them
        /// unimported was a live divergence rather than a dormant one вЂ” <c>zebra3</c> alone authors
        /// <c>walker='1' sniper='1' stay='1'</c> and the port dropped all three. <c>tip</c>,
        /// <c>grenader</c>, <c>ss</c>, <c>glow</c>, <c>och</c>, <c>dist</c> and <c>stalk</c> followed
        /// with their readers; <c>one</c>, <c>plate</c> and <c>skill</c> are read for the four
        /// <c>UnitTrigger</c> rows only, which is where the oracle reads them too. The remaining eight
        /// (<c>attr</c> 4, <c>attch</c> 4, <c>enclweap</c> 3, <c>chootch</c> 3, <c>robot</c>,
        /// <c>gryz</c>, <c>gren</c>, <c>drop</c>, <c>bulb</c>) are still unwritten: closing the node is
        /// its own workstream, and giving an attribute a writer before anything reads it is the trap
        /// <see cref="UnitDefinition.canResurrect"/> was already in. <c>stalk</c> and <c>dist</c> are
        /// the two that look closest to ready and are not вЂ”
        /// <see cref="UnitDefinition.stalkDistance"/> exists but is read by nothing, and
        /// <c>dist</c> would collide with the <c>&lt;vis observ&gt;</c> path that already writes
        /// <see cref="UnitDefinition.detectionDistance"/>.</para>
        /// </summary>
        private static void ParseUnitExtras(
            UnitDefinition unit, string content, IReadOnlyList<string> chainContents)
        {
            // AS3 `doop` вЂ” the non-living class flag (`Unit.as:436`). It is NOT an XML attribute in
            // AllData; each class constructor sets it, and `Unit.as:710-800` picks the class from the
            // placement's `cl`, which this importer does not read. `UnitExtrasParser` therefore
            // projects the measured class rows by id and also honours a literal `<param doop='1'>`.
            // The value reaches combat through `UnitStats.isNonLiving`, seeded by
            // `UnitController.Initialize`.
            if (UnitExtrasParser.ParseNonLiving(content, unit.id))
            {
                SetPrivateField(unit, "isNonLiving", true);
            }

            if (UnitExtrasParser.ParseCanResurrect(content, unit.parentId))
            {
                SetPrivateField(unit, "canResurrect", true);
            }

            // AS3 `UnitRaider.as:331-338` and `:351-354` вЂ” three presence reads on the same node, all
            // three consumed by the raider family (which is the base of the whole ArmedShooter family).
            // Unconditional on `parentId`, unlike `res`: none of the three has a second owner in AS3, so
            // there is no second meaning to guard against.
            if (UnitExtrasParser.ParseWalker(content))
            {
                SetPrivateField(unit, "isWalker", true);
            }

            if (UnitExtrasParser.ParseSniper(content))
            {
                SetPrivateField(unit, "isSniper", true);
            }

            if (UnitExtrasParser.ParseStaysPut(content))
            {
                SetPrivateField(unit, "willStayInPlace", true);
            }

            // в”Ђв”Ђ The four numeric reads (2026-10-19) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            //
            // Each is written only when the row authors it, and each destination starts at AS3's own
            // declared default вЂ” `aiAttackOch` 0 (`UnitRaider.as:87`), `aiDistance` 1000 (`:89`),
            // `stalkDistance` 500 (`:91`), `grenadeCount` 0 (`:45`). So "absent" leaves the class
            // default in place, which is exactly what `if(node0.un.@x.length())` does in the oracle.
            //
            // Writing the resolved value here instead would be wrong in one direction per family:
            // `aiAttackOch == 0` is not "off" for a raider, it is the 10 %-per-frame branch *and* the
            // trigger for the `holder > 10 в†’ round(holder/2)` derivation in `UnitRaider`'s constructor,
            // while the robot family's default is 100. The field stores what the row says; the brains
            // apply their own class rule.
            int? attackOch = UnitExtrasParser.ParseAttackOch(content);
            if (attackOch.HasValue) SetPrivateField(unit, "aiAttackOch", attackOch.Value);

            int? aiDistance = UnitExtrasParser.ParseAiDistance(content);
            if (aiDistance.HasValue) SetPrivateField(unit, "aiDistance", aiDistance.Value);

            int? stalkDistance = UnitExtrasParser.ParseStalkDistance(content);
            if (stalkDistance.HasValue) SetPrivateField(unit, "stalkDistance", stalkDistance.Value);

            int? grenadeCount = UnitExtrasParser.ParseGrenadeCount(content);
            if (grenadeCount.HasValue) SetPrivateField(unit, "grenadeCount", grenadeCount.Value);

            // `tip` вЂ” AS3 `UnitDamager.tipDamager` (`UnitDamager.as:107`). Three rows author it and
            // they are three different traps: `damshot` 1 (a hidden shooter), `damgren` 2 (a hidden
            // grenade thrower), `damexpl1` 3 (a satchel charge). Absent leaves the field at the oracle's
            // own declaration default of 1, which is what `if(node0.un.@tip.length())` does.
            int? damagerTip = UnitExtrasParser.ParseDamagerTip(content);
            if (damagerTip.HasValue) SetPrivateField(unit, "damagerTip", damagerTip.Value);

            // AS3 sets `noBox = true` in the UnitDamager and UnitTrigger constructors
            // (UnitDamager.as:60, UnitTrigger.as:63). Both are class-level flags, not authored
            // attributes, so the importer derives the flag from the same row ids that pick those
            // classes: the three UnitDamager rows and the four UnitTrigger rows.
            if (UnitExtrasParser.IsTriggerId(unit.id) ||
                UnitExtrasParser.IsDamagerId(unit.id) ||
                damagerTip.HasValue)
            {
                SetPrivateField(unit, "immuneToBoxes", true);
            }

            // в”Ђв”Ђ UnitTrigger's four (2026-12-09) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            //
            // Three of the four are `<un>` attributes on the four `trig*` rows and all three are read
            // by the trigger's ported logic: `res` names the companion gun, `one` is the single-use
            // latch, `plate` selects the light-trap class. Before this the trigger had none of them, so
            // every trigger was the same repeatable, companion-less plate.
            //
            // Written only when the row authors the attribute, so "absent" keeps AS3's own declared
            // default вЂ” which for `res` is `null` (no companion).
            //
            // `<un skill>` is deliberately NOT imported: it is AS3's `needSkill`, the name the disarm
            // interaction shows, and the port has no `disarm` verb to show it from. The port's
            // `SecurityRules.SkillFor` picks the skill from the lock tip instead. Importing a fourth
            // field no code reads would be a write with no reader.
            string triggerRes = UnitExtrasParser.ParseTriggerRes(content, unit.id);
            if (triggerRes != null) SetPrivateField(unit, "triggerRes", triggerRes);

            if (UnitExtrasParser.ParseTriggerOne(content, unit.id))
            {
                SetPrivateField(unit, "triggerOne", true);
            }

            if (UnitExtrasParser.ParseTriggerPlate(content, unit.id))
            {
                SetPrivateField(unit, "triggerPlate", true);
            }

            // AS3 `Unit.as:1353` вЂ” `this.activateTrap = node.@acttrap`, a `<param>` read and the only
            // one in this method. 48 rows author it (18 at 0, 30 at 1); absent keeps the oracle's own
            // declaration default of 2 (Unit.as:430).
            int? activateTrap = UnitExtrasParser.ParseActivateTrap(content);
            if (activateTrap.HasValue) SetPrivateField(unit, "activateTrap", activateTrap.Value);

            // в”Ђв”Ђ The zombie super (2026-10-19) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
            //
            // `ss` is a DISPATCH INDEX, not a strength: 1 pounce, 2 telekinesis, 3 venom, 4 acid,
            // 5 radiation, 6 quake, 7 necro, 8 pink, 9 the stronger pounce. Absent leaves AS3's own
            // initialiser (`superSilaTip = 0`, `UnitZombie.as:35`) in place, which is what `zombie0` вЂ”
            // the plain ghoul вЂ” must keep.
            int? superSkill = UnitExtrasParser.ParseSuperSkill(content, unit.parentId);
            if (superSkill.HasValue) SetPrivateField(unit, "superSkill", superSkill.Value);

            // `glow` is a presence read on the same node (UnitZombie.as:157-160). One unit authors it:
            // zombie4, the radiating one. Written here because nothing had ever written it вЂ” the field
            // existed and every asset read 0, including the unit whose row says `glow='1'`.
            if (UnitExtrasParser.ParseGlows(content))
            {
                SetPrivateField(unit, "glows", true);
            }

            // AS3 UnitBloat.getXmlParam (UnitBloat.as:89-113) вЂ” bloat <un> combat/AI params,
            // family-first then own overlay. The mis-spelled `chootch` is ignored, as in the oracle.
            if (UnitExtrasParser.IsBloatFamily(unit.id, unit.parentId))
            {
                UnitExtrasParser.BloatExtras bloat = UnitExtrasParser.ParseBloatExtras(chainContents);
                SetPrivateField(unit, "attractRange", bloat.AttackRange);
                SetPrivateField(unit, "bloatCommitChance", bloat.CommitChance);
                SetPrivateField(unit, "bloatShootChance", bloat.ShootChance);
                SetPrivateField(unit, "hasLightBulb", bloat.IsEmit);
                SetPrivateField(unit, "bloatGryz", bloat.Gryz);
            }

            // `sats` lives on `<param>`, not `<un>` вЂ” the one read here that is not on the extras node.
            // AS3's field default is true (Unit.as:432) and the only writer in the shipped data is the
            // `sats='0'` on the five friendly NPC rows, so the importer only ever writes false; every
            // other unit keeps the field's own default.
            if (!UnitExtrasParser.ParseSatsTargetable(content))
            {
                SetPrivateField(unit, "satsTargetable", false);
            }
        }

        private static void ParseMovement(UnitDefinition unit, IReadOnlyList<string> chainContents)
        {
            string attrs = UnitExtrasParser.MergeElementAttributes(chainContents, "move");
            if (attrs == null) return;

            // Parse speed
            var speedMatch = Regex.Match(attrs, @"speed='(-?\d+\.?\d*)'");
            if (speedMatch.Success)
            {
                float speed = ParseFloat(speedMatch.Groups[1].Value);
                SetPrivateField(unit, "moveSpeed", speed);
            }

            // Run speed вЂ” AS3 `run` (`Unit.as:1070-1073`: `if(node.@run.length()) { this.runSpeed =
            // node.@run; }`), an ABSOLUTE px/frame value, not a multiplier.
            //
            // It used to be dropped here, and the consequence was silent in both directions: the field
            // did not exist, so nothing read it, and `RunSpeed` was `moveSpeed * runMultiplier` with
            // `runMultiplier` hardcoded to 2 by SetUnitDefaults. Every unit therefore ran at exactly
            // twice its walk speed. The data says otherwise вЂ” `zombie0` is speed 1.5, run 10.
            //
            // The leading `(?:^|\s)` is not decoration: an unanchored `run='вЂ¦'` would also match the
            // tail of a hypothetical `вЂ¦run='вЂ¦'` attribute, and the whole point of this read is that the
            // authored value is what lands. AS3 tests `.length()`, i.e. presence, so an absent
            // attribute must leave the field at 0 вЂ” which `RunSpeed` reads as "not authored, use the
            // multiplier".
            var runMatch = Regex.Match(attrs, @"(?:^|\s)run='(-?\d+\.?\d*)'");
            if (runMatch.Success)
            {
                float run = ParseFloat(runMatch.Groups[1].Value);
                SetPrivateField(unit, "runSpeed", run);
            }

            // Knockback susceptibility. AS3 reads it from the SAME <move> node вЂ” `Unit.as:1063` takes
            // `node = node0.move[0]` and `:1082-1085` reads `node.@knocked` вЂ” and only when the unit has
            // a <move> element at all, which is why the early return above leaves the default of 1 in
            // place for a unit without one.
            //
            // Decimals are real data here, not noise: the authored set is 0, 0.1, 0.3, 1, 1.2, 1.5.
            // An integer-only pattern would silently import 0.3 as nothing and leave 1 behind.
            var knockedMatch = Regex.Match(attrs, @"knocked='(-?\d+\.?\d*)'");
            if (knockedMatch.Success)
            {
                float knocked = ParseFloat(knockedMatch.Groups[1].Value);
                SetPrivateField(unit, "knocked", knocked);
            }

            // Parse jump
            var jumpMatch = Regex.Match(attrs, @"jump='(-?\d+\.?\d*)'");
            if (jumpMatch.Success)
            {
                float jump = ParseFloat(jumpMatch.Groups[1].Value);
                SetPrivateField(unit, "jumpForce", jump);
            }

            // Fixed in place. AS3 reads it from the SAME <move> node as `knocked` вЂ” `Unit.as:1114`
            // tests `node.@fixed.length()` and `:1116` assigns `this.fixed = node.@fixed > 0`.
            //
            // The comparison is `> 0`, not `== 1`, so any positive value pins the unit; the oracle
            // only ever writes '1' (16 <move> nodes, 17 unit ids вЂ” `turret` is the shared template).
            // A signed pattern costs nothing and matches the sibling reads above.
            //
            // `fixed` is a C# keyword, so the local cannot be named after it. The port's field is
            // `isFixed`; SetUnitDefaults already writes `false`, which is AS3's own default
            // (`Unit.as:204`) and the correct value for the 117 units that do not author the
            // attribute вЂ” so a missing attribute must leave the default alone rather than write it.
            var fixedMatch = Regex.Match(attrs, @"fixed='(-?\d+\.?\d*)'");
            if (fixedMatch.Success)
            {
                float fixedValue = ParseFloat(fixedMatch.Groups[1].Value);
                SetPrivateField(unit, "isFixed", fixedValue > 0f);
            }

            // Parse accel (ground acceleration). The `\b` is load-bearing: without it this also matches
            // inside `levitaccel='1.6'`, and the oracle authors `levitaccel` BEFORE `accel` in 8 of the
            // 106 `<move>` rows that match вЂ” all 8 of which declare no ground `accel` at all, so the port
            // silently gave those units their LEVITATION acceleration as their ground acceleration.
            // Replayed against the real data: 8 of 106 matches read the wrong attribute.
            var accelMatch = Regex.Match(attrs, @"\baccel='(-?\d+\.?\d*)'");
            if (accelMatch.Success)
            {
                float accel = ParseFloat(accelMatch.Groups[1].Value);
                SetPrivateField(unit, "acceleration", accel);
            }

            // Brake. AS3 reads it from the SAME <move> node вЂ” `Unit.as:1091-1094` tests
            // `node.@brake.length()` and assigns `this.brake = node.@brake`. It was dropped here, so
            // every unit in the port carried SetUnitDefaults' 0.5 regardless of what the data said.
            //
            // The `\b` mirrors the `accel` read above: without it a hypothetical `handbrake='вЂ¦'`
            // would also match. No such attribute exists today, and the guard costs nothing.
            //
            // Decimals are real data: the authored set is 0.3, 0.4, 0.5, 0.8, 0.91, 0.92, 0.95,
            // 0.98, 1, 2, 3, 10 вЂ” an integer-only pattern would import 0.3 as nothing and leave the
            // default behind for 28 of the 80 rows that author it (the whole levitating family).
            //
            // BLAST RADIUS, because it is much smaller than it looks: `UnitDefinition.braking` has
            // exactly two consumers in the tree вЂ” `UnitController.ApplyFlightBrake` and
            // `TilePhysicsController`'s flyer branch вЂ” and both are reached only when a unit is
            // flying. Ground friction does NOT read it (`UnitFallPhysics` carries its own hardcoded
            // AS3 brake of 1). So this attribute governs the flying deadzone and nothing else.
            var brakeMatch = Regex.Match(attrs, @"\bbrake='(-?\d+\.?\d*)'");
            if (brakeMatch.Success)
            {
                float brake = ParseFloat(brakeMatch.Groups[1].Value);
                SetPrivateField(unit, "braking", brake);
            }

            // `<move levit='0'>` clears Obj.levitPoss (Unit.as:1094-1097); `levit_max` is the hold
            // budget in ticks (Unit.as:1098-1101). Both default to "liftable / unlimited" in the asset.
            var levitMatch = Regex.Match(attrs, @"\blevit='(-?\d+\.?\d*)'");
            if (levitMatch.Success)
            {
                SetPrivateField(unit, "levitPoss", ParseFloat(levitMatch.Groups[1].Value) > 0f);
            }

            // The four reads below live in `UnitMovementParser` (PFE.Data) so they can be exercised
            // without Unity. Each returns null for "the row is silent", which is AS3's own
            // `if(node.@x.length())` shape: an absent attribute must leave the definition's default
            // alone, because `0` is a legal authored value for three of the four (`plav='0'` is the
            // whole point, and `levitaccel='0'` is on roller).
            //
            // The parser takes the raw <move .../> element, so rebuild it from the merged attributes
            // the regex reads above already use.
            string moveElement = "<move " + attrs + "/>";

            int? wallDamage = UnitMovementParser.ParseWallDamage(moveElement);
            if (wallDamage.HasValue) SetPrivateField(unit, "wallDamage", wallDamage.Value);

            bool? canSwim = UnitMovementParser.ParseCanSwim(moveElement);
            if (canSwim.HasValue) SetPrivateField(unit, "canSwim", canSwim.Value);

            float? levitMax = UnitMovementParser.ParseLevitationMax(moveElement);
            if (levitMax.HasValue) SetPrivateField(unit, "levitMax", levitMax.Value);

            float? levitAccel = UnitMovementParser.ParseLevitationAcceleration(moveElement);
            if (levitAccel.HasValue) SetPrivateField(unit, "levitationAcceleration", levitAccel.Value);
            if (levitMax.HasValue) SetPrivateField(unit, "levitationMaxHeight", levitMax.Value);
        }

        private static void ParseCombat(UnitDefinition unit, IReadOnlyList<string> chainContents)
        {
            string attrs = UnitExtrasParser.MergeElementAttributes(chainContents, "comb");
            if (attrs == null) return;

            // Every read below is name-searched over the whole attribute string, so a bare pattern also
            // matches inside a longer attribute name вЂ” `armor='` inside `marmor='5'`, `accel='` inside
            // `levitaccel='1.6'`. `Regex.Match` returns the FIRST match, so which one wins is decided by
            // the DATA's attribute order, not by the order these blocks run in. The `\b` anchors make the
            // match start at a name boundary, which is the only thing that actually prevents it.
            //
            // (An earlier comment here claimed `armor` "must be parsed before krep to avoid overwrite".
            // That is a belief about a mechanism that does not exist: these regexes do not interact, and
            // reordering them changes nothing. The real hazard was always the suffix neighbour.)

            // Parse hp (health)
            var hpMatch = Regex.Match(attrs, @"\bhp='(\d+)'");
            if (hpMatch.Success)
            {
                int hp = int.Parse(hpMatch.Groups[1].Value);
                SetPrivateField(unit, "health", hp);
            }

            // Parse armor (physical). The `\b` matters: without it this also matches inside
            // `marmor='5'`, and the oracle authors `marmor` BEFORE `armor` in 2 of the 51 rows that have
            // either вЂ” both of which declare no physical `armor` at all, so the port silently invented
            // `armor = 5` and `armor = 10` from their magic armour. Replayed against the real data:
            // 2 of 51 matches read the wrong attribute.
            var armorMatch = Regex.Match(attrs, @"\barmor='(\d+)'");
            if (armorMatch.Success)
            {
                int armor = int.Parse(armorMatch.Groups[1].Value);
                SetPrivateField(unit, "armor", armor);
            }

            // Parse marmor (magic armor)
            var marmorMatch = Regex.Match(attrs, @"marmor='(\d+)'");
            if (marmorMatch.Success)
            {
                int marmor = int.Parse(marmorMatch.Groups[1].Value);
                SetPrivateField(unit, "magicArmor", marmor);
            }

            // Parse armorhp (armor health)
            var armorhpMatch = Regex.Match(attrs, @"armorhp='(\d+)'");
            if (armorhpMatch.Success)
            {
                int armorhp = int.Parse(armorhpMatch.Groups[1].Value);
                SetPrivateField(unit, "armorHealth", armorhp);
            }

            // Parse krep (isStable - NOT armor!)
            //
            // Two fields, because the oracle's single `weaponKrep` answers two different questions and
            // `isStable` can only answer one of them. `krep == 1` is a genuine projection (stable on its
            // feet), but "absent" is NOT the same answer as `krep='0'` for the weapon rules: absent means
            // 1 (`Unit.as:332`), and 1 means the weapon is rigidly mounted. So the raw value goes into
            // `weaponKrep`, whose own initialiser is 1 вЂ” which is why an asset written before this field
            // existed still reads correctly (a missing YAML key keeps the C# initialiser; a serialised
            // `0` would not). The 14 rows that author `krep='0'` are the only ones that need the write,
            // and they get it on the next overwrite-import.
            var krepMatch = Regex.Match(attrs, @"krep='(\d+)'");
            if (krepMatch.Success)
            {
                int krep = int.Parse(krepMatch.Groups[1].Value);
                bool isStable = krep == 1;
                SetPrivateField(unit, "isStable", isStable);
                SetPrivateField(unit, "weaponKrep", krep);
            }

            // Parse damage
            var dmgMatch = Regex.Match(attrs, @"damage='(\d+)'");
            if (dmgMatch.Success)
            {
                int damage = int.Parse(dmgMatch.Groups[1].Value);
                SetPrivateField(unit, "damage", damage);
            }

            // Parse tipdam вЂ” the CONTACT attack's damage type, on the same `<comb>` node as `damage`.
            //
            // AS3 `if(node.@tipdam.length()) this.tipDamage = node.@tipdam` (`Unit.as:1147-1150`) and
            // `udarUnit` passes it as the second argument of `damage()`
            // (`Unit.as:4166` вЂ” `this.damage(param1.dam * _loc3_ * param2, param1.tipDamage)`). The
            // declared default is 2 (D_PHIS, `Unit.as:186`), which is why this writes only when the row
            // authors the attribute: a silent row keeps the PhysicalMelee default.
            //
            // This was the last unmapped `<comb>` field. `UnitController.cs:5910` recorded it as the
            // line that "has to learn it" if a unit gained one; 52 rows author it, and the slime family
            // is the one that matters in play вЂ” `slime` is `tipdam='10'` (D_ACID), `cryoslime` is 11
            // (D_CRIO) and `pinkslime` is 19 (D_PINK), so a slime's touch was being resolved as a
            // physical melee hit against the wrong vulnerability row.
            //
            // `\b` matters: `tipdam='` is not a substring of anything else on `<comb>`, but `damage='`
            // above IS a suffix of `tipdamage='`, so keeping the anchor on both is what stops the two
            // patterns from reading each other's values if a row ever authors a longer name.
            var tipdamMatch = Regex.Match(attrs, @"\btipdam='(\d+)'");
            if (tipdamMatch.Success)
            {
                int tipdam = int.Parse(tipdamMatch.Groups[1].Value);
                SetPrivateField(unit, "damageType", (DamageType)tipdam);
            }

            // Parse skill
            var skillMatch = Regex.Match(attrs, @"skill='(-?\d+\.?\d*)'");
            if (skillMatch.Success)
            {
                float skill = ParseFloat(skillMatch.Groups[1].Value);
                SetPrivateField(unit, "skill", skill);
            }

            // Parse aqual (armour quality вЂ” NOT a water ability)
            //
            // AS3 writes `@aqual` to exactly one place: `this.armor_qual = node.@aqual`
            // (`Unit.as:1154-1156`), the probability that this unit's flat armour rating applies to a
            // hit (`isrnd(armor_qual)`, `:3616`). There is no aquatic stat anywhere in `Unit.as`, so the
            // old target field here вЂ” `waterAbility` вЂ” was a name invented from the attribute's
            // spelling, and it had **zero readers**, which is why nothing ever went red. The field is
            // now `armourQuality` and this is its only writer.
            //
            // Absent means 0, and 0 means "the rating never applies" вЂ” AS3's own field default
            // (`Unit.as:158`). It is deliberately NOT defaulted to 1 here: a unit with `armor='5'` and
            // no `aqual` wears its pool down without ever reducing a hit, and that is the oracle.
            var aqualMatch = Regex.Match(attrs, @"\baqual='(-?\d+\.?\d*)'");
            if (aqualMatch.Success)
            {
                float aqual = ParseFloat(aqualMatch.Groups[1].Value);
                SetPrivateField(unit, "armourQuality", aqual);
            }

            // Parse skin (natural resistance)
            //
            // AS3 `if(node.@skin.length()) this.skin = node.@skin` (`Unit.as:1142-1145`). `skin` is the
            // floor of the reduction block вЂ” `_loc8_ = this.skin` sits INSIDE each of the two damage-type
            // branches (`:3615`, `:3623`), so it is not the universal resistance its name suggests.
            // `UnitDefinition.skinThickness` existed with no writer at all: 16 `<comb>` rows author
            // `skin`, and every unit read 0.
            var skinMatch = Regex.Match(attrs, @"\bskin='(-?\d+\.?\d*)'");
            if (skinMatch.Success)
            {
                float skin = ParseFloat(skinMatch.Groups[1].Value);
                SetPrivateField(unit, "skinThickness", skin);
            }

            // Parse dexter (dexterity)
            var dexterMatch = Regex.Match(attrs, @"dexter='(-?\d+\.?\d*)'");
            if (dexterMatch.Success)
            {
                float dexter = ParseFloat(dexterMatch.Groups[1].Value);
                SetPrivateField(unit, "dexterity", dexter);
            }

            // Parse observ (observation power) вЂ” AS3 `Unit.observ:Number = 0` (`:122282`), read on the
            // same `<comb>` node as `ear`: `if(node.@observ.length()) this.observ += node.@observ;`
            // (`:122994`).
            //
            // THE ATTRIBUTE IS `observ`, NOT `obs`. This pattern used to be `obs='(\d+)'`, which matches
            // NOTHING: `grep -c "obs='"` over the whole 8 MB oracle returns 0, because `obs='` is not a
            // substring of `observ='5'`. So 37 authored values were dropped on the floor and
            // `observationRange` kept its default of 0 for every unit in the game вЂ” which is a *legal*
            // value, so nothing ever looked wrong. It is the listener's scaling of the vision path only
            // (`observation(intensity, this.observ)`, `:126474`), so the symptom was "enemies notice a
            // little slower than the data says", not a visible failure.
            //
            // AS3 uses `+=`; a single read of one node makes assignment equivalent, and the port's
            // importer does not merge parent definitions into the same instance, so there is nothing to
            // accumulate onto. Recorded rather than silently flattened.
            var observMatch = Regex.Match(attrs, @"\bobserv='(\d+)'");
            if (observMatch.Success)
            {
                int observ = int.Parse(observMatch.Groups[1].Value);
                SetPrivateField(unit, "observationRange", observ);
            }

            // Parse vision (sight-RANGE scale) вЂ” AS3 `Unit.vision:Number = 1` (`:484`), read on the same
            // `<comb>` node: `if(node.@vision.length()) this.vision = node.@vision;` (`:1190-1193`).
            //
            // THE ATTRIBUTE IS ON `<comb>`, NOT `<vis>`. `<vis>` carries the sprite and the noise radius;
            // `vision` is a combat row field. Searching globally would also pick up the nine
            // `<dop vision='2'/>` weapon-mod rows, which is a different quantity on a different element.
            //
            // Only 2 rows author it (0.8 and 0.3), so leaving it unparsed made every observer see at the
            // neutral 1 вЂ” a legal value, hence invisible: those two units simply had a normal sight range
            // instead of a reduced one.
            var visionMatch = Regex.Match(attrs, @"\bvision='([0-9.]+)'");
            if (visionMatch.Success)
            {
                float vision = ParseFloat(visionMatch.Groups[1].Value);
                SetPrivateField(unit, "vision", vision);
            }

            // Parse ear (hearing multiplier).
            //
            // AS3 reads it on the SAME element as `observ` вЂ” `if(node.@ear.length()) this.ear =
            // node.@ear;` (`actionscript_project_context.txt:122998`), beside the `observ` read at
            // `:122994`. It is the listener's factor in `listen()`'s product
            // (`param1.noise * this.ear * loc.earMult`, `:126338`), so a row that authors `ear='0'` is
            // stone deaf at any range and a row that authors `ear='2.5'` hears 2.5x further.
            //
            // The data is not hypothetical: spritebot/vortex/roller/roller2 all author `ear='0'`
            // (`:3800-3845`) and the two hp='1000' sentinels do too (`:4038`). Leaving this unparsed
            // would make every one of them keep the default 1 and behave like an ordinary listener.
            //
            // Fractional values are real (0.2 for a buried digger is set at runtime, 1.4 and 2.5 in the
            // data), so this is a float parse, not an int one.
            //
            // The `\b` is load-bearing, not decoration. A bare `ear='` also matches inside `rear='1'`,
            // which the oracle DOES author вЂ” on 18 `<mat>` tile elements (`:8696-8739`). Those are a
            // different element and ParseCombat never sees them, so the collision is latent rather than
            // live; but it is the exact shape rule #11 warns about (an attribute read by name-search
            // silently picking up a suffix neighbour), and one `\b` removes it. No `<comb>` row authors
            // `rear` today, so this costs nothing and removes a trap.
            var earMatch = Regex.Match(attrs, @"\bear='(-?\d+\.?\d*)'");
            if (earMatch.Success)
            {
                float ear = ParseFloat(earMatch.Groups[1].Value);
                SetPrivateField(unit, "ear", ear);
            }
        }

        /// <summary>
        /// Read the unit's <c>&lt;vulner&gt;</c> element into the definition.
        ///
        /// <para><b>This was a silent no-op, and it is worth remembering why.</b> The regex here tested
        /// <c>&lt;vuln\s+</c> while the data writes <c>&lt;vulner </c>, so it could never match; the
        /// early <c>return</c> then made "this unit declares no vulnerabilities" and "we failed to read
        /// them" look identical. All 94 elements in <c>AllData.as</c> were dropped and every unit asset
        /// on disk still carries the all-neutral default. The mapping beside it was wrong too: it ended
        /// in <c>default: return DamageType.PhysicalMelee</c>, so <c>bul</c> вЂ” the name AS3 reads and
        /// the source uses 28 times вЂ” was written into <c>phis</c>.</para>
        ///
        /// <para>The parse now lives in <see cref="UnitVulnerabilityParser"/> so it can be unit-tested
        /// at all: this class is in <c>PFE.Editor</c>, which <c>PFE.Tests</c> does not reference.</para>
        ///
        /// <para><b>It also applies AS3's blood rule</b> вЂ” <c>if (blood == 0) vulner[D_BLEED] = 0</c>
        /// (<c>Unit.as:1417-1420</c>) вЂ” by passing <c>unit.bloodType</c> through. That is the second half
        /// of the <c>blood</c> attribute: <see cref="ParseParams"/> reads the value, and this decides
        /// what it <i>means</i>. <c>ParseParams</c> must therefore run first; the comment below is the
        /// only thing enforcing it, because the ordering cannot be asserted from <c>PFE.Tests</c>.</para>
        /// </summary>
        private static void ParseVulnerabilities(UnitDefinition unit, string content)
        {
            // `unit.bloodType` is read here, so this MUST run after ParseParams (:294) вЂ” the two are nine
            // lines apart in the same straight-line method, which is what makes the dependency easy to
            // break by reordering. The consequence of getting it wrong is silent and one-sided: a unit
            // that authors `blood='1'` would still hold the field default (None = 0) at this point, so
            // the parser would zero its bleed multiplier and it would become bleed-immune for no reason.
            UnitVulnerabilityData parsed =
                UnitVulnerabilityParser.Parse(content, unit.name, unit.bloodType);

            // Warnings rather than silence: an attribute the oracle ignores is a fact about the data,
            // and the previous behaviour made it indistinguishable from a successful parse.
            foreach (string warning in parsed.warnings)
                Debug.LogWarning(warning);

            SetPrivateField(unit, "vulnerabilities", parsed.vulnerabilities);
        }

        /// <summary>
        /// Invariant-culture float parse.
        ///
        /// <para><c>float.Parse</c>'s default overload allows thousands separators, so on a
        /// comma-decimal locale (<c>de-DE</c>, <c>ru-RU</c>) <c>dexter='0.9'</c> reads as <b>9</b>. The
        /// source always uses <c>.</c>. <see cref="ArmourDataParser"/> carries the same fix and the full
        /// note; the other importers still use the plain overload.</para>
        /// </summary>
        private static float ParseFloat(string raw)
            => float.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture);

        private static void ParseVision(UnitDefinition unit, string content)
        {
            var visMatch = Regex.Match(content, @"<vis\s+([^>]*)/>");
            if (!visMatch.Success) return;

            string attrs = visMatch.Groups[1].Value;

            // Parse blit (sprite sheet id).
            //
            // This is the NAME OF THE SPRITE SHEET вЂ” 'sprRaider5', 'sprAnt1', 'sprZombie3' вЂ” and it is
            // the join key the sprite importer needs to slice the right PNG. It used to be matched and
            // then dropped into an empty if-block with the comment "would load sprite from resources",
            // so no unit carried its sheet name and nothing downstream could resolve one. Note it is
            // present on the VARIANT nodes, not the family ones: `raider` declares the blit rows and no
            // sheet, `raider5` declares the sheet and no rows.
            var blitMatch = Regex.Match(attrs, @"blit='([^']+)'");
            if (blitMatch.Success)
            {
                SetPrivateField(unit, "spriteSheetId", blitMatch.Groups[1].Value);
            }

            // Parse vclass (DisplayObject class name).
            //
            // The other visual kind. 24 of the ids rooms place have no sheet at all вЂ” including the
            // most-placed unit in the game (slime, 152 placements) and the training dummy вЂ” and are
            // drawn as a DisplayObject symbol instead.
            var vclassMatch = Regex.Match(attrs, @"vclass='([^']+)'");
            if (vclassMatch.Success)
            {
                SetPrivateField(unit, "visualClassName", vclassMatch.Groups[1].Value);
            }

            // Parse sprX/sprY (cell size).
            //
            // sprY is NOT just sprX. AS3: `sprY = xml.vis.@sprY > 0 ? int(@sprY) : sprX`
            // (Unit.as:936) вЂ” it DEFAULTS to sprX but is a separate attribute, and the data does use
            // non-square cells: ant1 is 78x32, tarakan 60x30, molerat 85x58, hellhound1 200x170.
            // Writing (sprX, sprX) silently gave every one of those the wrong cell height, which is the
            // kind of error that shows up only as a subtly wrong-looking sprite much later.
            var sprXMatch = Regex.Match(attrs, @"sprX='(\d+)'");
            var sprYMatch = Regex.Match(attrs, @"sprY='(\d+)'");
            if (sprXMatch.Success)
            {
                int sprX = int.Parse(sprXMatch.Groups[1].Value);
                int sprY = sprYMatch.Success ? int.Parse(sprYMatch.Groups[1].Value) : sprX;
                SetPrivateField(unit, "spriteDimensions", new Vector2Int(sprX, sprY));
            }

            // Parse noise (Unit.noiseRun) вЂ” how loud this unit is while running.
            //
            // AS3 reads it here, on the same `<vis>` node the sheet name comes from:
            // `if(node.@noise.length()) this.noiseRun = node.@noise;`
            // (`actionscript_project_context.txt:123110`). The port previously did not read it at all and
            // instead hardcoded the field to 300 in SetUnitDefaults вЂ” so every unit in the game was
            // equally loud, and the value was wrong for all of them: the oracle's default is 200 and the
            // data's most common authored value is 600.
            //
            // The spread is wide and load-bearing: `<vis noise='600'/>` on every zombie and raider,
            // `noise='500'` on the robots, `noise='0'` on all three slimes (`:3439`, `:3456`, `:3467`).
            // A slime that is silent by design and a zombie that is audible at 600 px are the two ends of
            // the stealth system.
            //
            // `\b` for the same reason as `ear` below: `<vis>` is the only element this string holds, so
            // there is no live collision, but a suffix neighbour (`...noise='` вЂ” e.g. a hypothetical
            // `crynoise`) would be read as this unit's run noise without a word of warning.
            var noiseMatch = Regex.Match(attrs, @"\bnoise='(\d+)'");
            if (noiseMatch.Success)
            {
                int noise = int.Parse(noiseMatch.Groups[1].Value);
                SetPrivateField(unit, "noiseRun", noise);
            }

            // Parse sprDX/sprDY вЂ” the REGISTRATION POINT, not a draw size.
            //
            // These used to feed a field called "drawDimensions", which is not what they are. AS3
            // offsets the cell by them so that this point lands on the unit's origin:
            //     if(this.blitDX >= 0) visBmp.x = -this.blitDX; else visBmp.x = -this.blitX / 2;
            //     if(this.blitDY >= 0) visBmp.y = -this.blitDY; else visBmp.y = -this.blitY + 10;
            // (Unit.as:2846-2858). The declared default is -1 (Unit.as:511-514), which is exactly what
            // makes the `>= 0` test a PRESENCE test вЂ” so -1 is carried through as "not declared" rather
            // than normalised to 0, because 0 is a legal registration point (the cell's top-left).
            var sprDXMatch = Regex.Match(attrs, @"sprDX='(-?\d+)'");
            var sprDYMatch = Regex.Match(attrs, @"sprDY='(-?\d+)'");
            SetPrivateField(unit, "registrationPoint", new Vector2Int(
                sprDXMatch.Success ? int.Parse(sprDXMatch.Groups[1].Value) : -1,
                sprDYMatch.Success ? int.Parse(sprDYMatch.Groups[1].Value) : -1));

            // Parse icoX/icoY вЂ” the icon's cell within this same sheet.
            //
            // AS3 defaults a non-positive or absent value to 0 in BOTH axes
            // (`begSprX = xml.vis.@icoX > 0 ? int(@icoX) : 0`, Unit.as:940-941), so "not declared"
            // means cell (0,0) and not "no icon". -1 is stored for "absent" so that the consumer can
            // tell an explicit icoX='0' apart from a missing attribute.
            var icoXMatch = Regex.Match(attrs, @"icoX='(-?\d+)'");
            var icoYMatch = Regex.Match(attrs, @"icoY='(-?\d+)'");
            SetPrivateField(unit, "iconCell", new Vector2Int(
                icoXMatch.Success ? int.Parse(icoXMatch.Groups[1].Value) : -1,
                icoYMatch.Success ? int.Parse(icoYMatch.Groups[1].Value) : -1));

            // Parse sex (gender)
            var sexMatch = Regex.Match(attrs, @"sex='(\w)'");
            if (sexMatch.Success)
            {
                string sex = sexMatch.Groups[1].Value;
                Gender gender = sex == "m" ? Gender.Male : (sex == "w" ? Gender.Female : Gender.Other);
                SetPrivateField(unit, "gender", gender);
            }
        }

        /// <summary>
        /// Parse the unit's <c>&lt;snd&gt;</c> row вЂ” AS3 <c>Unit.as:1315-1335</c> вЂ” joined with the
        /// unit's family node.
        /// </summary>
        /// <remarks>
        /// <para><b>Why the family pass is mandatory, not a nicety.</b> AS3 does not merge a parent
        /// node inside <c>Unit</c>; each family controller overrides <c>getXmlParam</c> and calls it
        /// <i>twice</i> вЂ” the family id first, then the unit's own node, which overwrites only the
        /// attributes it actually carries:</para>
        /// <code>
        /// // UnitAlicorn.as:231-234, and the same shape in UnitZombie:148, UnitAnt:77,
        /// // UnitBloat:87, UnitHellhound:55, UnitRaider:302 (which passes this.parentId).
        /// override public function getXmlParam(param1:String = null) : *
        /// {
        ///    super.getXmlParam("alicorn");   // family node
        ///    super.getXmlParam();            // the unit's own node
        /// }
        /// </code>
        /// <para>Of the 265 <c>&lt;snd&gt;</c> rows in AllData.as the family template almost always
        /// carries the sound and its children carry none вЂ” <c>alicorn1/2/3</c> each have no
        /// <c>&lt;snd&gt;</c> while <c>alicorn</c> holds <c>die='ali'</c> and
        /// <c>music='combat_1'</c>. Reading only the unit's own node therefore leaves every child unit
        /// silent, which is the state this importer was in: <b>all 148 units had an empty
        /// <c>deathSoundId</c></b> and no enemy in the project could play a death voice. The family id
        /// is the <c>parent=</c> attribute, which is the same string the oracle passes.</para>
        ///
        /// <para><b>Only three attributes are read, and <c>fall</c> is deliberately not one.</b> The
        /// oracle's unit <c>&lt;snd&gt;</c> block reads exactly <c>music</c>, <c>musicp</c>,
        /// <c>die</c> and <c>run</c> (<c>:1318-1334</c>); the port has fields for the first, third and
        /// fourth (it has no <c>sndMusicPrior</c>). <c>UnitDefinition.fallingSoundId</c> is <b>not</b>
        /// written here: a unit's falling sound is not an XML attribute at all. It comes from the
        /// <c>sndFall()</c> hook (<c>Unit.as:2940</c>, an empty body) that only
        /// <c>UnitPlayer.as:5007</c> and <c>UnitPon.as:208</c> override вЂ” controller-class data.
        /// <c>snd.@fall</c> belongs to thrown weapons (<c>WThrow.as:28</c>) and loot boxes
        /// (<c>Loot.as:122</c>), which are different definitions entirely.</para>
        /// </remarks>
        private static void ParseSounds(UnitDefinition unit, string content, string familyContent)
        {
            Dictionary<string, string> family = ReadSndAttributes(familyContent);
            Dictionary<string, string> own = ReadSndAttributes(content);

            ApplySndAttribute(unit, "musicTrack", own, family, "music");
            ApplySndAttribute(unit, "deathSoundId", own, family, "die");
            ApplySndAttribute(unit, "soundRun", own, family, "run");

            // `UnitTrigger.getXmlParam`'s own `<snd act>` read (`UnitTrigger.as:133-139`). The oracle's
            // base unit `<snd>` block reads music/die/run only, so `act` has exactly one reader вЂ” the
            // trigger вЂ” and three of the four trigger rows author it (cans/button/mine_bip; the
            // tripwire authors none, deliberately).
            ApplySndAttribute(unit, "triggerSoundAct", own, family, "act");
        }

        /// <summary>
        /// Read a node's <c>&lt;snd&gt;</c> attributes into a map, or an empty map when it has no such
        /// row. All 265 rows in AllData.as are self-closing, which is the only form read here.
        /// </summary>
        private static Dictionary<string, string> ReadSndAttributes(string content)
        {
            var result = new Dictionary<string, string>(System.StringComparer.Ordinal);
            if (string.IsNullOrEmpty(content)) return result;

            // `[^>]*?` cannot cross a `>`, so this can never run past the element it opened.
            var sndMatch = Regex.Match(content, @"<snd\s+([^>]*?)/>");
            if (!sndMatch.Success) return result;

            foreach (Match attr in Regex.Matches(sndMatch.Groups[1].Value, @"([A-Za-z_][A-Za-z0-9_]*)='([^']*)'"))
            {
                result[attr.Groups[1].Value] = attr.Groups[2].Value;
            }

            return result;
        }

        /// <summary>
        /// Write <paramref name="field"/> from the unit's own <c>snd</c> attribute, falling back to the
        /// family's вЂ” the oracle's order, where the own node is read second and overwrites.
        /// </summary>
        private static void ApplySndAttribute(
            UnitDefinition unit,
            string field,
            Dictionary<string, string> own,
            Dictionary<string, string> family,
            string attribute)
        {
            if (!own.TryGetValue(attribute, out string value) && !family.TryGetValue(attribute, out value))
            {
                return;
            }

            SetPrivateField(unit, field, value);
        }

        private static void ParseWeapons(UnitDefinition unit, string content)
        {
            var weapons = new List<WeaponChance>();

            // Parse all <w> tags (weapons)
            var weaponPattern = @"<w\s+id='([^']+)'([^>]*)/>";
            var weaponMatches = Regex.Matches(content, weaponPattern);

            foreach (Match weaponMatch in weaponMatches)
            {
                string weaponId = weaponMatch.Groups[1].Value;
                string weaponAttrs = weaponMatch.Groups[2].Value;

                float chance = 1f;
                int difficulty = 0;

                // Parse ch (chance)
                var chMatch = Regex.Match(weaponAttrs, @"ch='(-?\d+\.?\d*)'");
                if (chMatch.Success)
                {
                    chance = ParseFloat(chMatch.Groups[1].Value);
                }

                // Parse dif (difficulty)
                var difMatch = Regex.Match(weaponAttrs, @"dif='(\d+)'");
                if (difMatch.Success)
                {
                    difficulty = int.Parse(difMatch.Groups[1].Value);
                }

                // Parse f (fixed). This one goes through a named parser rather than a local regex
                // because `f='` is a SUBSTRING of `dif='`, so a naive match marks every
                // difficulty-gated row as fixed. See WeaponRowParser for the full account.
                bool isFixed = WeaponRowParser.IsFixed(weaponAttrs);

                weapons.Add(new WeaponChance(weaponId, chance, difficulty, isFixed));
            }

            SetPrivateField(unit, "weapons", weapons.ToArray());
        }

        private static void SetUnitDefaults(UnitDefinition unit)
        {
            // Set sensible defaults for fields not in XML
            //
            // Crouch height: AS3 `sitY` defaults to `stayY / 2` (`Unit.as:1043`), and the `height` field
            // this pairs with defaults to 0.70, so a row with no <phis> at all crouches to 0.35.
            // `ParsePhysics` overwrites this with the authored `sitY`, or with `sY / 2`, whenever the row
            // has a phis node вЂ” this is only the "source is silent" value.
            SetPrivateField(unit, "sitHeight", 0.35f);
            SetPrivateField(unit, "runMultiplier", 2f);
            // AS3 `public var runSpeed:Number = 10` (`Unit.as:220`) is the DECLARED default, but it is
            // not the right "source is silent" value here: `Unit.getXmlParam` only overwrites it when
            // the row authors `run` (`:1070-1073`), so a row without the attribute keeps 10. Writing 10
            // would therefore be faithful вЂ” and it is deliberately NOT written, because `RunSpeed`
            // reads 0 as "not authored, use moveSpeed * runMultiplier" and that is the model the
            // player's sprint already uses. Writing AS3's 10 here would silently give every silent row
            // a 10 px/frame run and change the player's sprint. 0 is the honest "absent".
            SetPrivateField(unit, "runSpeed", 0f);
            // AS3 `public var brake:Number = 1` (`Unit.as:230`), overwritten from `<move brake='вЂ¦'>`
            // at `:1091-1094` only when the row authors it. 53 of the 133 `<move>` rows do not вЂ” so
            // AS3 gives those 1 and this used to give them 0.5.
            //
            // 1 is AS3's value, and it is written rather than left to `UnitDefinition`'s field
            // initialiser for the same reason `runSpeed` is written: the field initialiser is not
            // visible to a reader of this function, and the two must agree.
            //
            // The one place this is observable is the flying deadzone вЂ” `braking` has no other
            // consumer (see the brake read in ParseMovement). `<unit id='npc'>` is one of the 53
            // silent rows, and it is the flying unit this matters for: AS3's deadzone is `|dy| < 1`
            // while the hover bob is `cos(t_float) * 0.5`, so AS3 absorbs the bob; a brake of 0.5
            // would leave it alive, because the comparison is strict.
            SetPrivateField(unit, "braking", 1f);
            SetPrivateField(unit, "canSwim", true);
            SetPrivateField(unit, "canLevitate", false);
            SetPrivateField(unit, "canBeKnockedDown", true);
            SetPrivateField(unit, "isFixed", false);
            // AS3's `damWall` (`Unit.as:1114-1116`) and `levit_max`/`levitaccel`
            // (`:1098-1105`) are all read only when the row authors them, so the "source is silent"
            // values are the class defaults: 0 wall damage, unlimited hold budget, and the declared
            // 1.6 levitation acceleration. Written explicitly because an in-place re-import must not
            // keep the previous row's authored value.
            SetPrivateField(unit, "wallDamage", 0);
            SetPrivateField(unit, "levitMax", 0f);
            SetPrivateField(unit, "levitationAcceleration", 1.6f);
            // AS3's `opt.robot` вЂ” see ParseParams, which is the only writer that sets it true. Written
            // here so "the source is silent" is an explicit false rather than whatever the previous row
            // left behind, the same reason `isFixed` above is written.
            SetPrivateField(unit, "isMechanical", false);
            SetPrivateField(unit, "levitAttack", UnitFamilyInheritance.DefaultLevitAttack);
            SetPrivateField(unit, "hasGrenades", false);
            SetPrivateField(unit, "izvrat", false);
            SetPrivateField(unit, "isNpc", false);
            SetPrivateField(unit, "activateTrap", 2);
            SetPrivateField(unit, "teleportColor", Color.white);
            // `mech` and `doop` are the two class flags that are NOT `opt.robot`. Same explicit-reset
            // rule: both have live damage-path readers, so a silent row must not inherit them.
            SetPrivateField(unit, "isMech", false);
            SetPrivateField(unit, "isNonLiving", false);
            // AS3 `Unit.vision:Number = 1` (`:484`) вЂ” the `<comb>` read only overwrites when the row
            // authors it, so an in-place re-import needs the neutral written first.
            SetPrivateField(unit, "vision", 1f);
            // The other five `opt` family flags (`Unit.as:1376-1401`). Same explicit-reset rule: the
            // damage path reads them, so a row that authors nothing must not inherit the previous
            // row's value during an importer run.
            SetPrivateField(unit, "isPony", false);
            SetPrivateField(unit, "isZombie", false);
            SetPrivateField(unit, "isInsect", false);
            SetPrivateField(unit, "isMonster", false);
            SetPrivateField(unit, "isAlicorn", false);
            // AS3 `public var blood:int = 0` (`Unit.as:416`) вЂ” NONE, not red. `blood == 0` is also the
            // bleed-immunity flag (`:1417-1420`), so a "sensible default" of Red is a combat change as
            // well as a colour one. ParseParams overrides this when the data authors `blood=`.
            SetPrivateField(unit, "bloodType", BloodType.None);
            SetPrivateField(unit, "leavesCorpse", true);
            SetPrivateField(unit, "isInvulnerable", false);
            SetPrivateField(unit, "canActivateTraps", true);
            SetPrivateField(unit, "damageType", DamageType.PhysicalMelee);
            SetPrivateField(unit, "dexterity", 1f);
            SetPrivateField(unit, "skill", 1f);
            // AS3 `Unit.noiseRun:int = 200` (`:122272`) and `Unit.ear:Number = 1` (`:122286`) вЂ” the
            // declared defaults, which are also the right "the source is silent" values here, because
            // AS3's own import only overwrites them when the row authors the attribute. `littlepip`
            // authors neither, so these two numbers are the player's.
            //
            // The previous line here was `SetPrivateField(unit, "noiseLevel", 300)`: an invented name, an
            // invented value, and no reader. See the field's doc for why 300 was wrong in both
            // directions at once.
            SetPrivateField(unit, "noiseRun", 200);
            SetPrivateField(unit, "ear", 1f);
            // AS3 `Unit.armor_qual:Number = 0` (`:158`) and `Unit.skin:Number = 0` (`:156`) вЂ” written
            // rather than left to the field initialisers for the same reason as `braking` above: the two
            // must agree, and a reader of this function should see the value the oracle declares. Both
            // are only overwritten by ParseCombat when the row authors the attribute, so 0 here is
            // exactly "the source is silent" вЂ” which for `armor_qual` means the rating never applies.
            SetPrivateField(unit, "armourQuality", 0f);
            SetPrivateField(unit, "skinThickness", 0f);
            SetPrivateField(unit, "detectionDistance", 400);
            SetPrivateField(unit, "actionPoints", 0);
        }

        private static void SetPrivateField(object obj, string fieldName, object value)
        {
            var field = obj.GetType().GetField(fieldName,
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public);

            if (field != null)
            {
                field.SetValue(obj, value);
            }
            else
            {
                Debug.LogWarning($"Field {fieldName} not found on {obj.GetType().Name}");
            }
        }
    }
}
