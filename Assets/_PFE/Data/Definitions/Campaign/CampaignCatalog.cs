using System;
using System.Collections.Generic;
using UnityEngine;

namespace PFE.Data.Definitions.Campaign
{
    /// <summary>
    /// Master catalog referencing all imported Lands, Quests, NPCs, and Scripts.
    /// Provides rapid ID lookup for CampaignManager, GameManager, and Editor validation tools.
    /// </summary>
    [CreateAssetMenu(fileName = "CampaignCatalog", menuName = "PFE/Campaign/Campaign Catalog")]
    public class CampaignCatalog : ScriptableObject
    {
        [Header("Starting Land")]
        [Tooltip("The initial prologue land ID where a new game begins (default: begin)")]
        public string startingLandId = "begin";

        [Tooltip("The player hub safe haven land ID (default: rbl)")]
        public string playerHubLandId = "rbl";

        [Header("Lands")]
        [SerializeField]
        private List<LandDefinition> lands = new List<LandDefinition>();

        [Header("Quests")]
        [SerializeField]
        private List<QuestDefinition> quests = new List<QuestDefinition>();

        [Header("NPCs")]
        [SerializeField]
        private List<NpcDefinition> npcs = new List<NpcDefinition>();

        [Header("Scripts")]
        [SerializeField]
        private List<CampaignScriptDefinition> scripts = new List<CampaignScriptDefinition>();

        [Header("Vendors")]
        [Tooltip("One asset per <vendor> block of GameData.d.vendor (13 blocks). Read by VendorRuntime.")]
        [SerializeField]
        private List<VendorDefinition> vendors = new List<VendorDefinition>();

        // Runtime lookups
        private readonly Dictionary<string, LandDefinition> _landsById = new Dictionary<string, LandDefinition>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, QuestDefinition> _questsById = new Dictionary<string, QuestDefinition>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, NpcDefinition> _npcsById = new Dictionary<string, NpcDefinition>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, CampaignScriptDefinition> _scriptsById = new Dictionary<string, CampaignScriptDefinition>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, VendorDefinition> _vendorsById = new Dictionary<string, VendorDefinition>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The list instances — and their sizes — that the four indexes above were built from.
        ///
        /// <para><b>Why a one-shot flag is not enough to decide whether an index is valid.</b> Unity
        /// re-applies an asset's serialized data to the <i>live</i> <see cref="ScriptableObject"/> — on an
        /// editor re-import, and on the play-mode domain-reload backup/restore
        /// (<c>BackupInstance</c> / <c>AwakeInstancesAfterBackupRestoration</c>) — and that path never goes
        /// through <see cref="SetEntries"/>. An <c>_isInitialized</c> flag therefore outlives its input,
        /// and the catalogue ends up in a state that looks self-contradictory from the outside:
        /// <see cref="AllLands"/> (which reads <c>lands</c> directly) still lists every land, while
        /// <see cref="GetLand"/> (which reads <c>_landsById</c>) resolves none of them.</para>
        ///
        /// <para><b>Observed live, 2026-10-10.</b> <c>MapBridge</c>'s catalogue lookup returned null for
        /// <c>random_plant</c> (and for <c>begin</c>, <c>nio</c>, <c>rbl</c>), so the land took the authored
        /// path; an authored build places one room per <c>fixedPosition</c> and every procedural template
        /// carries <c>(0,0,0)</c>, so the grid collapsed to a single cell. The player spawned in
        /// <c>rooms_plant/арсенал_0_0_0</c> with no neighbour and could not leave — while the debug
        /// overlay's land list, drawn from <see cref="AllLands"/>, was still fully populated.</para>
        ///
        /// <para>Two things guard against that now: <see cref="Initialize"/> rebuilds when a source list is
        /// replaced or resized, and every lookup rebuilds once on a miss before reporting "not found". The
        /// second is what makes the failure mode self-healing rather than silent, whatever the invalidation
        /// turns out to be.</para>
        /// </summary>
        private List<LandDefinition> _landsIndexSource;
        private int _landsIndexSize = -1;
        private List<QuestDefinition> _questsIndexSource;
        private int _questsIndexSize = -1;
        private List<NpcDefinition> _npcsIndexSource;
        private int _npcsIndexSize = -1;
        private List<CampaignScriptDefinition> _scriptsIndexSource;
        private int _scriptsIndexSize = -1;
        private List<VendorDefinition> _vendorsIndexSource;
        private int _vendorsIndexSize = -1;

        [NonSerialized] private readonly List<LandDefinition> _modLands = new List<LandDefinition>();
        [NonSerialized] private readonly List<LandDefinition> _combinedLands = new List<LandDefinition>();

        private bool _isInitialized = false;

        private List<LandDefinition> ActiveLandsList => _modLands.Count == 0 ? lands : _combinedLands;

        public IReadOnlyList<LandDefinition> AllLands => ActiveLandsList;
        public IReadOnlyList<QuestDefinition> AllQuests => quests;
        public IReadOnlyList<NpcDefinition> AllNpcs => npcs;
        public IReadOnlyList<CampaignScriptDefinition> AllScripts => scripts;
        public IReadOnlyList<VendorDefinition> AllVendors => vendors;

        public void Initialize()
        {
            if (_isInitialized && IndexesAreCurrent()) return;
            RebuildIndexes();
        }

        /// <summary>
        /// Replaces the runtime overlay of mod-provided lands without mutating the serialized
        /// <see cref="lands"/> asset list, then rebuilds lookup indexes.
        /// </summary>
        public void SetModLands(IEnumerable<LandDefinition> modLands)
        {
            _modLands.Clear();
            _combinedLands.Clear();

            if (lands != null)
            {
                _combinedLands.AddRange(lands);
            }

            if (modLands != null)
            {
                var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < _combinedLands.Count; i++)
                {
                    if (_combinedLands[i] != null && !string.IsNullOrEmpty(_combinedLands[i].landId))
                    {
                        seenIds.Add(_combinedLands[i].landId);
                    }
                }

                foreach (LandDefinition modLand in modLands)
                {
                    if (modLand == null || string.IsNullOrEmpty(modLand.landId)) continue;
                    _modLands.Add(modLand);
                    if (seenIds.Add(modLand.landId))
                    {
                        _combinedLands.Add(modLand);
                    }
                    else
                    {
                        // Replace existing entry in combined list if overridden by mod
                        for (int i = 0; i < _combinedLands.Count; i++)
                        {
                            if (_combinedLands[i] != null &&
                                string.Equals(_combinedLands[i].landId, modLand.landId, StringComparison.OrdinalIgnoreCase))
                            {
                                _combinedLands[i] = modLand;
                                break;
                            }
                        }
                    }
                }
            }

            RebuildIndexes();
        }

        /// <summary>
        /// Rebuild all four indexes from the serialized lists, unconditionally.
        ///
        /// <para>Called by <see cref="Initialize"/> and, on a lookup miss, by the four <c>Get*</c> methods —
        /// a miss is the one moment where a stale index costs correctness rather than speed.</para>
        /// </summary>
        private void RebuildIndexes()
        {
            List<LandDefinition> activeLands = ActiveLandsList;
            _landsById.Clear();
            if (activeLands != null)
            {
                foreach (var land in activeLands)
                {
                    if (land != null && !string.IsNullOrEmpty(land.landId))
                    {
                        _landsById[land.landId] = land;
                    }
                }
            }
            _landsIndexSource = activeLands;
            _landsIndexSize = SizeOf(activeLands);

            _questsById.Clear();
            if (quests != null)
            {
                foreach (var quest in quests)
                {
                    if (quest != null && !string.IsNullOrEmpty(quest.questId))
                    {
                        _questsById[quest.questId] = quest;
                    }
                }
            }
            _questsIndexSource = quests;
            _questsIndexSize = SizeOf(quests);

            _npcsById.Clear();
            if (npcs != null)
            {
                foreach (var npc in npcs)
                {
                    if (npc != null && !string.IsNullOrEmpty(npc.npcId))
                    {
                        _npcsById[npc.npcId] = npc;
                    }
                }
            }
            _npcsIndexSource = npcs;
            _npcsIndexSize = SizeOf(npcs);

            _scriptsById.Clear();
            if (scripts != null)
            {
                foreach (var script in scripts)
                {
                    if (script != null && !string.IsNullOrEmpty(script.scriptId))
                    {
                        _scriptsById[script.scriptId] = script;
                    }
                }
            }
            _scriptsIndexSource = scripts;
            _scriptsIndexSize = SizeOf(scripts);

            _vendorsById.Clear();
            if (vendors != null)
            {
                foreach (var vendor in vendors)
                {
                    if (vendor != null && !string.IsNullOrEmpty(vendor.vendorId))
                    {
                        _vendorsById[vendor.vendorId] = vendor;
                    }
                }
            }
            _vendorsIndexSource = vendors;
            _vendorsIndexSize = SizeOf(vendors);

            _isInitialized = true;
        }

        /// <summary>
        /// Whether every index was built from the list it is currently supposed to describe. A serialized
        /// <c>List&lt;&gt;</c> can be invalidated two ways — Unity hands back a new instance, or it
        /// clear-and-refills the existing one — so both the reference and the size are compared.
        /// </summary>
        private bool IndexesAreCurrent()
        {
            List<LandDefinition> activeLands = ActiveLandsList;
            return ReferenceEquals(_landsIndexSource, activeLands) && _landsIndexSize == SizeOf(activeLands)
                && ReferenceEquals(_questsIndexSource, quests) && _questsIndexSize == SizeOf(quests)
                && ReferenceEquals(_npcsIndexSource, npcs) && _npcsIndexSize == SizeOf(npcs)
                && ReferenceEquals(_scriptsIndexSource, scripts) && _scriptsIndexSize == SizeOf(scripts)
                && ReferenceEquals(_vendorsIndexSource, vendors) && _vendorsIndexSize == SizeOf(vendors);
        }

        private static int SizeOf<T>(List<T> list) => list == null ? -1 : list.Count;

        public LandDefinition GetLand(string id)
        {
            Initialize();
            if (_landsById.TryGetValue(id ?? string.Empty, out var land)) return land;

            RebuildIndexes();
            return _landsById.TryGetValue(id ?? string.Empty, out land) ? land : null;
        }

        /// <summary>
        /// The land that <b>defines the look</b> of a biome — the authored <c>random_&lt;biome&gt;</c>
        /// land — or null when this campaign ships no such land.
        ///
        /// <para><b>Why the look lives on a land rather than in a table of its own.</b> Every authored
        /// <c>random_*</c> land already carries the whole presentation of its biome: <c>backdropId</c>
        /// (the land's <c>fon</c> — the painted skyline drawn behind every room), <c>backwallTexture</c>,
        /// <c>musicTrackId</c>, <c>ambientDarkness</c> and <c>visibilityRange</c>. A second table would be
        /// a copy that drifts. The RandomRooms mod's own <c>RRScene</c> duplicated four of these by hand
        /// and the one it could not copy — the <c>fon</c> — is exactly the one that went missing, which
        /// is why a RandomRooms <c>mane</c> land had no ruined city behind its windows.</para>
        ///
        /// <para><b>The key is the id suffix, and that is the data's convention, not this method's.</b>
        /// The procedural lands are literally <c>random_plant</c>, <c>random_stable</c>,
        /// <c>random_sewer</c>, <c>random_mane</c>, <c>random_mbase</c>, <c>random_canter</c> and
        /// <c>random_encl</c>, and a mod's biome ids are the same words. A biome with no
        /// <c>random_*</c> land returns null, and the caller keeps whatever it had: that is what a
        /// not-yet-authored biome needs, not an exception.</para>
        /// </summary>
        public LandDefinition GetBiomeLand(string biomeKey)
        {
            if (string.IsNullOrEmpty(biomeKey)) return null;
            return GetLand("random_" + biomeKey);
        }

        public QuestDefinition GetQuest(string id)
        {
            Initialize();
            if (_questsById.TryGetValue(id ?? string.Empty, out var quest)) return quest;

            RebuildIndexes();
            return _questsById.TryGetValue(id ?? string.Empty, out quest) ? quest : null;
        }

        public NpcDefinition GetNpc(string id)
        {
            Initialize();
            if (_npcsById.TryGetValue(id ?? string.Empty, out var npc)) return npc;

            RebuildIndexes();
            return _npcsById.TryGetValue(id ?? string.Empty, out npc) ? npc : null;
        }

        public CampaignScriptDefinition GetScript(string id)
        {
            Initialize();
            if (_scriptsById.TryGetValue(id ?? string.Empty, out var script)) return script;

            RebuildIndexes();
            return _scriptsById.TryGetValue(id ?? string.Empty, out script) ? script : null;
        }

        /// <summary>
        /// The <c>&lt;vendor&gt;</c> block with this id, or null. Same rebuild-on-miss contract as the
        /// other four lookups — see the note on <see cref="Initialize"/>.
        /// </summary>
        public VendorDefinition GetVendor(string id)
        {
            Initialize();
            if (_vendorsById.TryGetValue(id ?? string.Empty, out var vendor)) return vendor;

            RebuildIndexes();
            return _vendorsById.TryGetValue(id ?? string.Empty, out vendor) ? vendor : null;
        }

        public bool HasLand(string id)
        {
            return !string.IsNullOrEmpty(id) && GetLand(id) != null;
        }

        public bool HasQuest(string id)
        {
            return !string.IsNullOrEmpty(id) && GetQuest(id) != null;
        }

        public bool HasNpc(string id)
        {
            return !string.IsNullOrEmpty(id) && GetNpc(id) != null;
        }

        public bool HasScript(string id)
        {
            return !string.IsNullOrEmpty(id) && GetScript(id) != null;
        }

        public bool HasVendor(string id)
        {
            return !string.IsNullOrEmpty(id) && GetVendor(id) != null;
        }

        public void SetEntries(
            List<LandDefinition> newLands,
            List<QuestDefinition> newQuests,
            List<NpcDefinition> newNpcs = null,
            List<CampaignScriptDefinition> newScripts = null,
            List<VendorDefinition> newVendors = null)
        {
            if (newLands != null) lands = new List<LandDefinition>(newLands);
            if (newQuests != null) quests = new List<QuestDefinition>(newQuests);
            if (newNpcs != null) npcs = new List<NpcDefinition>(newNpcs);
            if (newScripts != null) scripts = new List<CampaignScriptDefinition>(newScripts);
            if (newVendors != null) vendors = new List<VendorDefinition>(newVendors);

            _isInitialized = false;
            Initialize();
        }
    }
}
