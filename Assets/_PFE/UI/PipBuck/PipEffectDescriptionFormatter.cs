using System;
using System.Collections.Generic;
using PFE.Systems.RPG.Data;
using PFE.Systems.Weapons;

namespace PFE.UI.PipBuck
{
    /// <summary>
    /// <c>PipPage.effStr(tip, id, dlvl)</c> (<c>PipPage.as:231-391</c>) — the body formatter shared by
    /// every Pip-Boy page that shows an item, an effect, a perk or a skill.
    /// </summary>
    /// <remarks>
    /// <para><b>Why this is its own class.</b> The method existed once, inside
    /// <c>PipPageInvView</c>, and only that page could use it — so the STAT page, which is where a
    /// player reads a <i>perk</i>, had no way to describe one. A perk's own
    /// <c>description</c> field is empty on all 84 rows in <c>AllData.as</c>; everything a player ever
    /// learns about a perk comes from its <c>&lt;eff&gt;</c>, <c>&lt;textvar&gt;</c> and
    /// <c>&lt;req&gt;</c> children, which is exactly what this formatter reads. Sharing it is what
    /// makes a perk readable at all.</para>
    ///
    /// <para><b>Unity-free on purpose.</b> The output is a rich-text string, and every ambient the
    /// original method reached for — the text table, the colour spans, the AllData asset — arrives
    /// through a delegate. That means a test can assert the exact string for a real perk with no
    /// scene, no <c>Resources.Load</c> and no <c>MonoBehaviour</c>, which is the only way the
    /// <c>&lt;req&gt;</c> colouring and the <c>#1</c> substitution can be pinned.</para>
    ///
    /// <para><b>What it does, in the oracle's order.</b> Take the element's own description
    /// (<c>Res.txt("i", id, 1)</c> for an item, <c>Res.txt("e", id, 1)</c> for the rest); strip a
    /// trailing <c>_ad</c> from the id for the <i>lookup only</i>; resolve the element out of
    /// <c>AllData.d[tip]</c>; compute a level; substitute the level's <c>&lt;textvar&gt;</c> into the
    /// <c>#1</c>…<c>#5</c> placeholders; append the <c>&lt;eff&gt;</c> stat lines; append the hard-mode
    /// <c>&lt;sk tip='m'&gt;</c> mass lines; append the <c>&lt;req&gt;</c> requirement block.</para>
    ///
    /// <para><b>The level is the part that is easy to get wrong.</b> It starts at <b>1</b>, not 0, and
    /// the <c>him</c> branches only ever <i>raise</i> it — <c>him='2'</c> sets 2 or 3 from the
    /// addiction table, <c>him='1'</c> copies <c>Pers.himLevel</c>. <c>perk</c> reads a rank (absent
    /// → 0), <c>skill</c> reads a <b>tier</b>, not raw points. Then <c>dlvl</c> is added. A level of 1
    /// means "use <c>textvar[0]</c>" — the <c>lvl &gt; 1</c> guard is what makes that fall
    /// through.</para>
    ///
    /// <para><b>The one place the oracle's markup cannot be copied.</b> It builds an HTML string and
    /// uses <c>&lt;br&gt;</c> for line breaks. Legacy uGUI <c>Text</c> rich text has no
    /// <c>&lt;br&gt;</c>, so every one of them becomes <c>'\n'</c> here — the same substitution the
    /// weapon branch already makes for the oracle's own <c>"\n"</c>. The colour spans are
    /// unchanged.</para>
    /// </remarks>
    public sealed class PipEffectDescriptionFormatter
    {
        private readonly ICharacterStats _stats;
        private readonly Func<string, string, int, string> _resTxt;
        private readonly Func<string, string> _label;
        private readonly Func<string, string> _yellow;
        private readonly Func<string, string> _red;
        private readonly Func<string, string> _massSpan;
        private readonly Func<bool> _hardInventory;
        private readonly Func<string> _allData;
        private readonly Func<bool> _alicorn;
        private readonly Func<string, string> _rainbow;

        /// <param name="stats">
        /// The player's stat block, or <c>null</c>. Null is a real state — a sheet built before the
        /// player exists — and it makes every level read 0/1, which is the oracle's answer for an
        /// absent <c>pers</c>.
        /// </param>
        /// <param name="resTxt">
        /// <c>Res.txt(alias, id, razd)</c>. The alias is <c>"i"</c> for an item and <c>"e"</c> for
        /// everything else — the two are different text tables.
        /// </param>
        /// <param name="label"><c>Res.pipText(key)</c> — a `<txt>` row.</param>
        /// <param name="yellow">The oracle's yellow span.</param>
        /// <param name="red">The oracle's red span, used for an unmet requirement.</param>
        /// <param name="massSpan">The hard-mode mass span, <c>&lt;sk tip='m'&gt;</c> only.</param>
        /// <param name="hardInventory">
        /// <c>World.w.hardInv</c> — whether the mass lines are shown at all.
        /// </param>
        /// <param name="allData">
        /// The AllData source text. Injected rather than loaded because the original read it through
        /// <c>Resources.Load</c>, which no offline test can do.
        /// </param>
        /// <param name="alicorn"><c>World.w.alicorn</c> — the skill pane's <c>id_al</c> variant.</param>
        /// <param name="rainbow"><c>Res.rainbow</c> — the per-character colour wrap for <c>id_al</c>.</param>
        public PipEffectDescriptionFormatter(
            ICharacterStats stats,
            Func<string, string, int, string> resTxt,
            Func<string, string> label,
            Func<string, string> yellow,
            Func<string, string> red,
            Func<string, string> massSpan,
            Func<bool> hardInventory,
            Func<string> allData,
            Func<bool> alicorn = null,
            Func<string, string> rainbow = null)
        {
            _stats   = stats;
            _resTxt  = resTxt;
            _label   = label;
            _yellow  = yellow;
            _red     = red;
            _massSpan = massSpan;
            _hardInventory = hardInventory;
            _allData = allData;
            _alicorn = alicorn;
            _rainbow = rainbow;
        }

        private string Pip(string key) => _label != null ? _label(key) : key;
        private string Yel(string text) => _yellow != null ? _yellow(text) : text;
        private string Red(string text) => _red != null ? _red(text) : text;
        private string ResTxt(string alias, string id, int razd) =>
            _resTxt != null ? _resTxt(alias, id, razd) : string.Empty;

        /// <summary>
        /// The formatted body for one element.
        /// </summary>
        /// <param name="tip">AS3 <c>tip</c>: <c>item</c>, <c>eff</c>, <c>perk</c> or <c>skill</c>.</param>
        /// <param name="id">The element id. A trailing <c>_ad</c> is stripped for the lookup.</param>
        /// <param name="dlvl">AS3 <c>dlvl</c>, added to the computed level. 0 for the inv page's calls.</param>
        public string Describe(string tip, string id, int dlvl = 0)
        {
            if (tip == "skill" && _alicorn != null && _alicorn())
            {
                string alName = ResTxt("e", id + "_al", 0);
                if (!string.IsNullOrEmpty(alName))
                {
                    string colored = _rainbow != null ? _rainbow(alName) : alName;
                    return colored + "\n\n" + ResTxt("e", id + "_al", 1);
                }
            }

            string s = tip == "item" ? ResTxt("i", id, 1) : ResTxt("e", id, 1);

            // PipPage.as:256-259 — the `_ad` suffix marks an addiction's own variant id, and only the
            // LOOKUP is stripped: `s` above already used the full id.
            if (id != null && id.Length > 3 && id.EndsWith("_ad", StringComparison.Ordinal))
                id = id.Substring(0, id.Length - 3);

            string all = _allData != null ? _allData() : null;
            if (all == null || string.IsNullOrEmpty(id) ||
                !AllDataElements.TryGet(all, tip, id, out AllDataElement dp))
            {
                // PipPage.as:260-269 — no such element (or an empty list): the bare description is the
                // whole answer, and that is NOT an error path.
                return s;
            }

            // PipPage.as:271-301 — the level.
            int lvl = 1;
            if (tip == "perk")
            {
                lvl = _stats != null ? _stats.GetPerkRank(id) : 0;
            }
            else if (tip == "skill")
            {
                // PipPage.as:283 — `pers.getSkLevel(pers.skills[id])`, the 0..5 tier ladder even for a
                // post skill (whose row value uses getPostSkLevel's 0..10 ladder instead).
                lvl = _stats != null ? PipStatList.SkillTier(_stats.GetSkillLevel(id)) : 0;
            }
            else if (Attr(dp.Attrs, "him") == "2")
            {
                // AS3 compares an absent slot as `undefined`, for which both comparisons are false — so
                // the port's 0-for-absent Addiction() gives the identical outcome.
                float ad = _stats != null ? _stats.Addiction(id) : 0f;
                if (ad >= (_stats != null ? _stats.ad2 : 250)) lvl = 2;
                if (ad >= (_stats != null ? _stats.ad3 : 500)) lvl = 3;
            }
            else if (Attr(dp.Attrs, "him") == "1")
            {
                lvl = _stats != null ? _stats.himLevel : 1;
            }

            lvl += dlvl;

            // PipPage.as:302-309 — the level's text variant, with `textvar[0]` as the fallback.
            List<AllDataElement> textvars = AllDataElements.Children(dp.Body, "textvar");
            if (lvl > 1 && textvars.Count >= lvl)
                s = AddVar(s, textvars[lvl - 1].Attrs);
            else if (textvars.Count > 0)
                s = AddVar(s, textvars[0].Attrs);

            // PipPage.as:310-317 — the effect lines. Each reads `n<lvl>`, so a level above the authored
            // count yields an empty value rather than an error; that is the oracle's behaviour too.
            List<AllDataElement> effs = AllDataElements.Children(dp.Body, "eff");
            if (effs.Count > 0 && lvl > 0)
            {
                s += "\n";
                foreach (AllDataElement eff in effs)
                {
                    string key = !string.IsNullOrEmpty(eff.Id) ? eff.Id : "refeff";
                    s += "\n" + Pip(key) + ": " + Yel(Attr(eff.Attrs, "n" + lvl));
                }
            }

            // PipPage.as:318-337 — the hard-mode mass lines, `sk tip='m'` only.
            if (_hardInventory != null && _hardInventory())
            {
                foreach (AllDataElement sk in AllDataElements.Children(dp.Body, "sk"))
                {
                    if (Attr(sk.Attrs, "tip") != "m") continue;

                    string add = MassSpan("+1");
                    if (AttrF(sk.Attrs, "vd", 0f) > 0f)
                        add = MassSpan("+" + Attr(sk.Attrs, "vd")) + " " + Pip("perlevel");
                    if (AttrF(sk.Attrs, "v1", 0f) > 0f)
                        add = MassSpan("+" + Attr(sk.Attrs, "v1"));

                    s += "\n" + Pip("add_" + sk.Id) + " " + add;
                }
            }

            // PipPage.as:338-389 — the requirements. Note `lvl--` FIRST: the block reports the level
            // *below* the one whose text is being shown.
            List<AllDataElement> reqs = AllDataElements.Children(dp.Body, "req");
            if (reqs.Count > 0)
            {
                s += "\n\n" + Pip("requir");
                lvl--;

                foreach (AllDataElement req in reqs)
                {
                    int reqLevel = AttrPresent(req.Attrs, "lvl") ? AttrI(req.Attrs, "lvl", 1) : 1;
                    if (lvl > 0 && AttrPresent(req.Attrs, "dlvl"))
                        reqLevel += lvl * AttrI(req.Attrs, "dlvl", 0);

                    string line = "\n";
                    bool ok = true;
                    string reqId = req.Id;

                    if (reqId == "level")
                    {
                        line += Pip("level");
                        if ((_stats != null ? _stats.Level : 0) < reqLevel) ok = false;
                    }
                    else if (reqId == "guns")
                    {
                        // One requirement covering two skills, satisfied by EITHER.
                        line += ResTxt("e", "smallguns", 0) + " " + Pip("or") + " " + ResTxt("e", "energy", 0);
                        int small = TierOf("smallguns");
                        int energy = TierOf("energy");
                        if (small < reqLevel && energy < reqLevel) ok = false;
                    }
                    else
                    {
                        line += ResTxt("e", reqId, 0);
                        if (TierOf(reqId) < reqLevel) ok = false;
                    }

                    line += ": " + reqLevel;
                    s += ok ? Yel(line) : Red(line);
                }
            }

            return s;
        }

        private string MassSpan(string text) => _massSpan != null ? _massSpan(text) : text;

        private int TierOf(string skillId) =>
            _stats != null ? PipStatList.SkillTier(_stats.GetSkillLevel(skillId)) : 0;

        /// <summary>
        /// <c>PipPage.addVar</c> (<c>PipPage.as:217-229</c>) — substitute a <c>&lt;textvar&gt;</c> node's
        /// <c>s1</c>…<c>s5</c> attributes into the <c>#1</c>…<c>#5</c> placeholders the description
        /// carries, each wrapped in the yellow class.
        ///
        /// <para>String replace, exactly as the oracle does it, so a description containing a literal
        /// <c>#1</c> that is not a placeholder is substituted too. Faithful, not improved.</para>
        /// </summary>
        public string AddVar(string text, string textvarAttrs)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(textvarAttrs)) return text;

            for (int i = 1; i <= 5; i++)
            {
                string value = Attr(textvarAttrs, "s" + i);
                if (string.IsNullOrEmpty(value)) continue;
                text = text.Replace("#" + i, Yel(value));
            }

            return text;
        }

        // Attribute readers, unqualified to match how the weapon branch reads its extras. The
        // boundary-anchored implementations live in WeaponXmlAttrs.
        private static string Attr(string src, string name) => WeaponXmlAttrs.Attr(src, name);
        private static int AttrI(string src, string name, int fallback) => WeaponXmlAttrs.AttrI(src, name, fallback);
        private static float AttrF(string src, string name, float fallback) => WeaponXmlAttrs.AttrF(src, name, fallback);
        private static bool AttrPresent(string src, string name) => WeaponXmlAttrs.AttrPresent(src, name);
    }
}
