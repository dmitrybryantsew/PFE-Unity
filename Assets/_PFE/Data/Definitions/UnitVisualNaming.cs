using System;
using System.Collections.Generic;

namespace PFE.Data.Definitions
{
    /// <summary>
    /// <b>Which SWF symbol supplies a unit's visual</b>, as an ordered list of candidates.
    ///
    /// <para><b>Why this is a class and not two copies of a rule.</b> The name is not in the data for
    /// most units: <c>UnitDefinition.visualClassName</c> is only written when the room XML declares
    /// <c>&lt;vis vclass='…'/&gt;</c>. Everything else is derived — by a naming convention
    /// (<c>bloat7</c> → <c>visualBloat7</c>), by a table the controllers own (<c>training</c>), or by
    /// the oracle's own <c>"vis" + id</c> (<c>UnitTrap.as:22</c>). The importer resolves that order to
    /// decide what to export; the runtime resolves it again to decide where to anchor the sprite. Two
    /// hand-kept copies of an order is how a unit ends up imported from one symbol and anchored by
    /// another — so both call this.</para>
    ///
    /// <para><b>Order, and why it is this order.</b> It is <c>UnitSpriteImporter.ResolveVisualNames</c>'s
    /// order, which was measured against the source tree rather than guessed:</para>
    /// <list type="number">
    /// <item><c>visualClassName</c> — declared in data, so it wins over any convention.</item>
    /// <item><c>"visual" + PascalCase(id)</c> — <c>bloat7</c>, <c>vendor</c>, <c>doctor</c>, <c>captive</c>,
    /// <c>spectre</c>, <c>ponpon</c>, <c>transmitter</c>.</item>
    /// <item>The controller-owned table — <c>training</c>, whose body is one of two symbols.</item>
    /// <item><c>"vis" + id</c> — the trap and damager families.</item>
    /// <item><c>vismtrap</c> — only for the three classes that pass it as <c>Res.getVis</c>'s fallback
    /// (<see cref="TrapVisualNaming.UsesSharedTrapFallback"/>). No other unit may borrow it: a bear
    /// trap's anchor on a wall segment would hang the wall from the wrong edge.</item>
    /// </list>
    ///
    /// <para><b>A candidate is not an answer.</b> The list can name symbols that do not exist — that is
    /// the oracle's own behaviour (<c>Res.getVis("vis" + id, vismtrap)</c> falls through). The caller
    /// decides, by probing whatever it has: the importer probes the export folders, the runtime probes
    /// <c>VisualSpriteOrigins</c>. First candidate that answers wins, which is exactly the fall-through
    /// the oracle performs.</para>
    /// </summary>
    public static class UnitVisualNaming
    {
        /// <summary>
        /// Units drawn from more than one DisplayObject, where the choice is made in the controller
        /// rather than in data. <c>training</c>'s dummy can be the plain or the armoured body
        /// (<c>UnitDummy.as</c>), and no <c>vclass</c> says which.
        ///
        /// <para>Lived in <c>UnitSpriteImporter</c> until the runtime needed the same order; moved here
        /// so a second copy cannot appear.</para>
        /// </summary>
        static readonly Dictionary<string, string[]> CodeAssignedVisuals =
            new Dictionary<string, string[]>
            {
                { "training", new[] { "visualTrain", "visualTrainArmor" } },
                // `UnitDron.as:59-64` — `tr == 100` (id `dront`) builds `new visualMegaDron()`
                // directly instead of `Res.getClass("visualDron" + tr)`. The row authors the same
                // name as `vclass`, so this entry only matters when `vclass` is missing
                // (a code-composed id with no definition row).
                { "dront", new[] { "visualMegaDron" } },
            };

        /// <summary>
        /// <c>vis.osn.scaleX = vis.osn.scaleY = 1.5;</c> (<c>UnitDron.as:74</c>) — the mega drone's
        /// body is drawn at one and a half scale in every state.
        /// </summary>
        public const float MegaDronVisualScale = 1.5f;

        /// <summary>
        /// The body scale a unit's visual is drawn at. Only the mega drone (<c>dront</c>, or any
        /// row whose visual class is <c>visualMegaDron</c>) is not 1 — <c>UnitDron.as:72-77</c> sets
        /// <c>vis.osn.scaleX = vis.osn.scaleY = 1.5</c> when <c>tr == 100</c>. Everyone else is
        /// unscaled and the value is the identity.
        /// </summary>
        public static float VisualScaleFor(string unitId, string visualClassName = null)
        {
            if (string.Equals(unitId, "dront", StringComparison.Ordinal)
                || string.Equals(visualClassName, "visualMegaDron", StringComparison.Ordinal))
            {
                return MegaDronVisualScale;
            }

            return 1f;
        }

        /// <summary>
        /// <c>"visual" + PascalCase(id)</c>, or null when there is no id to derive from.
        ///
        /// <para>Only the first character is upper-cased, which is what the export names use:
        /// <c>bloat7</c> → <c>visualBloat7</c> (not <c>visualBloat7</c> from a full title-case, which
        /// would give the same string here but not for <c>bossultra</c> → <c>visualBossultra</c>).</para>
        /// </summary>
        public static string VisualNameFor(string unitId)
        {
            if (string.IsNullOrEmpty(unitId)) return null;

            return "visual" + char.ToUpperInvariant(unitId[0]) + unitId.Substring(1);
        }

        /// <summary>The controller-owned bodies for <paramref name="unitId"/>, or null.</summary>
        public static string[] CodeAssignedVisualFor(string unitId)
        {
            if (string.IsNullOrEmpty(unitId)) return null;

            return CodeAssignedVisuals.TryGetValue(unitId, out string[] names) ? names : null;
        }

        /// <summary>
        /// Every symbol name that could supply this unit's visual, in resolution order, with duplicates
        /// removed. Never null; may be empty for a unit with no id and no declared class.
        /// </summary>
        public static string[] CandidatesFor(string unitId, string visualClassName)
        {
            var names = new List<string>(4);

            Add(names, visualClassName);
            Add(names, VisualNameFor(unitId));

            string[] assigned = CodeAssignedVisualFor(unitId);
            if (assigned != null)
            {
                for (int i = 0; i < assigned.Length; i++)
                {
                    Add(names, assigned[i]);
                }
            }

            Add(names, TrapVisualNaming.CandidateFor(unitId));

            if (TrapVisualNaming.UsesSharedTrapFallback(unitId))
            {
                Add(names, TrapVisualNaming.SharedTrapSymbol);
            }

            return names.ToArray();
        }

        static void Add(List<string> names, string name)
        {
            if (string.IsNullOrEmpty(name)) return;

            for (int i = 0; i < names.Count; i++)
            {
                if (names[i] == name) return;
            }

            names.Add(name);
        }
    }
}
