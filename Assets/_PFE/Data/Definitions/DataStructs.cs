using UnityEngine;

namespace PFE.Data.Definitions
{
    /// <summary>
    /// Supporting data structures for PFE data system.
    /// </summary>


    /// <summary>
    /// Weapon chance entry for unit inventory.
    /// Defines which weapons a unit can carry and with what probability.
    ///
    /// <para>One row of AS3's <c>&lt;w id='…' ch='…' dif='…' f='…'/&gt;</c> inside a
    /// <c>&lt;unit&gt;</c> element of <c>AllData.as</c>.</para>
    /// </summary>
    [System.Serializable]
    public struct WeaponChance
    {
        public string weaponId;     // Weapon ID from WeaponData
        [Range(0f, 1f)]
        public float chance;        // Probability (0-1)
        public int difficulty;      // Required difficulty level

        /// <summary>
        /// AS3's <c>f</c> attribute — the row is the unit's <b>secondary</b> weapon and is
        /// <b>excluded from the weapon roll</b> (<c>Unit.getXmlWeapon</c>, <c>Unit.as:1459</c>:
        /// <c>if(!n.@f.length())</c>). The family constructor grants it by name instead; see
        /// <see cref="WeaponRowParser"/> for the full account and for why dropping this flag silently
        /// hands every mercenary a rocket launcher.
        ///
        /// <para><b>Named <c>isFixedWeapon</c>, not <c>isFixed</c>, because the flat serialized form
        /// already has an <c>isFixed</c> and it means something else.</b>
        /// <see cref="UnitDefinition.isFixed"/> is AS3's <c>&lt;move fixed='1'/&gt;</c> — "pinned in
        /// place", true for turrets, walls and triggers. Two different AS3 attributes would otherwise
        /// share one name in the YAML, one nesting level apart.</para>
        /// </summary>
        public bool isFixedWeapon;

        public WeaponChance(string id, float ch, int dif = 0, bool fixedWeapon = false)
        {
            weaponId = id;
            chance = ch;
            difficulty = dif;
            isFixedWeapon = fixedWeapon;
        }
    }

    /// <summary>
    /// One animation state of a unit — the port of AS3's <c>BlitAnim</c> (<c>fe/serv/BlitAnim.as</c>).
    ///
    /// <para><b>A state is a ROW of the unit's sprite sheet.</b> The unit's sheet comes from
    /// <c>&lt;vis blit='sprX' sprX='W' [sprY='H']/&gt;</c>; it is a grid of <c>sprX</c> x
    /// (<c>sprY</c>, defaulting to <c>sprX</c>) cells, 24 columns wide. This struct names one row of
    /// that grid and how to walk along it. The cell for the current frame is
    /// <c>(frame * sprX, row * sprY, sprX, sprY)</c>.</para>
    ///
    /// <para><b>Field names, and why they are not AS3's.</b> AS3's <c>BlitAnim</c> fields are
    /// <c>id</c>, <c>firstf</c>, <c>maxf</c>, <c>retf</c>, <c>replay</c>, <c>stab</c>, <c>df</c>, and
    /// the XML attributes are the terse <c>y/len/ff/rf/df/rep/stab</c>. The previous revision of this
    /// struct kept the terse names <i>and</i> documented two of them wrongly — <c>ff</c> was labelled
    /// "frame skip (speed)" when <c>BlitAnim.as:3688</c> assigns it to <c>firstf</c>, the first frame
    /// <i>index</i> of the row, and <c>rf</c> was labelled "reverse frame" when <c>:3696</c> assigns it
    /// to <c>retf</c>, the index <c>replay</c> restarts from. Neither was read anywhere, so the
    /// comments were the only thing a reader had. They are now named for what the oracle does.</para>
    ///
    /// <para><b>The stepping rule</b> (<c>BlitAnim.as:3715-3733</c>):
    /// <c>if (isStatic) return; if (frame &lt; firstFrame + length - 1) frame += frameStep;
    /// else if (replay) frame = returnFrame; else stopped = true;</c>. So <c>length</c> is the count of
    /// usable cells, the cursor never leaves <c>[firstFrame, firstFrame + length - 1]</c>, and a
    /// <c>replay</c> state wraps to <c>returnFrame</c> rather than to <c>firstFrame</c>.</para>
    ///
    /// <para><b><c>isStatic</c> means the state does not advance itself</b> — <c>step()</c> returns
    /// immediately — and is driven externally by <c>setStab(progress)</c>, which sets
    /// <c>frame = length * clamp(progress, 0, 0.999)</c> (<c>:3741-3751</c>). That is how a
    /// <c>stab='1'</c> state like <c>jump</c> shows a pose chosen from the jump's own progress rather
    /// than from a timer. It is <b>not</b> "a stable/idle animation", which is what the old comment
    /// implied.</para>
    /// </summary>
    [System.Serializable]
    public struct AnimationFrame
    {
        /// <summary>Sheet row index. AS3 <c>@y</c> → <c>BlitAnim.id</c> (<c>BlitAnim.as:3684</c>).</summary>
        public int row;

        /// <summary>Usable cell count in the row. AS3 <c>@len</c> → <c>maxf</c> (default 1).</summary>
        public int length;

        /// <summary>
        /// First cell index of the row. AS3 <c>@ff</c> → <c>firstf</c>. <b>Not</b> a speed — the
        /// cursor starts here and stops before <c>firstFrame + length</c>.
        /// </summary>
        public int firstFrame;

        /// <summary>
        /// Cell index a <see cref="replay"/> state wraps back to. AS3 <c>@rf</c> → <c>retf</c>.
        /// <b>Not</b> a reverse flag.
        /// </summary>
        public int returnFrame;

        /// <summary>Cells advanced per step. AS3 <c>@df</c> (default 1).</summary>
        public float frameStep;

        /// <summary>Loop. AS3 <c>@rep</c>, which is <b>presence</b>-tested, so <c>rep='0'</c> is true.</summary>
        public bool replay;

        /// <summary>Do not self-advance; driven by <c>setStab</c>. AS3 <c>@stab</c>, also presence-tested.</summary>
        public bool isStatic;

        /// <summary>True when this state actually names cells in the sheet.</summary>
        public bool HasFrames => length > 0;

        /// <summary>
        /// The cell index to draw for a normalised <paramref name="progress"/> 0..1 — AS3
        /// <c>BlitAnim.setStab</c> (<c>BlitAnim.as:3741-3751</c>):
        /// <c>f = maxf * clamp(progress, 0, 0.999)</c>.
        ///
        /// <para><b><paramref name="firstFrame"/> is deliberately NOT added.</b> The oracle writes
        /// <c>this.f = this.maxf * param1</c> and ignores <c>firstf</c> entirely, even though
        /// <c>step()</c> otherwise keeps the cursor inside <c>[firstf, firstf + maxf - 1]</c>. That is an
        /// inconsistency in the source, and a port that quietly "fixed" it would draw a different cell
        /// from the game. It is unobservable in this data set either way: all <b>eight</b> <c>stab</c>
        /// rows in <c>AllData.as</c> are <c>jump</c> — <c>y='1' len='14'</c>, <c>y='3' len='16'</c> six
        /// times, <c>y='5' len='16'</c> — and none of them carries <c>ff</c>, so <c>firstf</c> is 0 for
        /// every one.</para>
        /// </summary>
        public int FrameAtProgress(float progress)
        {
            float p = progress < 0f ? 0f : (progress > 0.999f ? 0.999f : progress);
            return (int)(length * p);
        }

        /// <summary>
        /// <see cref="frameStep"/> with AS3's declared default applied — <c>BlitAnim.as:3687</c>
        /// <c>public var df:Number = 1;</c>.
        ///
        /// <para><b>Why the default lives here rather than on the field.</b> AS3 gets it from a field
        /// <i>initializer</i>, which every <c>BlitAnim</c> receives for free. This is a serializable
        /// struct, so a caller that builds one by hand — a test, a future spawner — gets <c>0</c>, and a
        /// zero step is a state AS3 reaches only by explicitly writing <c>df='0'</c>, which no row in
        /// <c>AllData.as</c> does. Reading <c>0</c> as the declared default keeps the port inside AS3's
        /// reachable set: <c>step()</c>'s bound test would stay true forever on a zero step, so the state
        /// would stall on its first cell with no error anywhere. <c>UnitAnimationParser</c> already writes
        /// <c>1</c> for an absent <c>df</c>; this is the belt to that pair of braces.</para>
        /// </summary>
        public float EffectiveFrameStep => frameStep > 0f ? frameStep : 1f;

        /// <summary>
        /// The cell index to draw for a cursor value — AS3 <c>Unit.blit(param1:int, param2:int)</c>
        /// (<c>Unit.as:2863-2869</c>), whose body is <c>blitRect.x = param2 * blitX</c>.
        ///
        /// <para><b>The cursor is fractional and the cell is not.</b> <c>BlitAnim.f</c> is an untyped
        /// <c>Number</c> advanced by <c>df</c>, and the data really does set <c>df</c> fractionally:
        /// <c>df='0.5'</c> six times, plus <c>df='0.4'</c> and <c>df='0.25'</c>. AS3 then hands that float
        /// to a parameter declared <c>int</c>, so it is <b>truncated toward zero</b>, not rounded — a
        /// <c>df='0.5'</c> row holds cell 1 for two ticks before moving to 2. Keeping the cursor a
        /// <c>float</c> and casting only here is the point: an <c>int</c> cursor would add <c>0.5</c> to
        /// itself forever and never leave cell 0.</para>
        ///
        /// <para><b>Not clamped</b>, like <see cref="UnitSheetLayout.PivotFor"/> — AS3 computes a rect
        /// outside the sheet without complaint, so the caller bounds-checks against the sliced array and
        /// reports it. The importer already lists the 11 states whose cells fall outside their own
        /// sheet.</para>
        /// </summary>
        public int CellFor(float frame) => (int)frame;

        /// <summary>
        /// Advance the cursor one animation frame — AS3 <c>BlitAnim.step()</c>
        /// (<c>BlitAnim.as:3715-3733</c>).
        ///
        /// <para>The oracle's body, line for line:</para>
        /// <code>
        /// if (this.stab) return;                       // isStatic — driven by setStab instead
        /// if (this.f &lt; this.firstf + this.maxf - 1) this.f += this.df;
        /// else if (this.replay) this.f = this.retf;    // retf, NOT firstf
        /// else this.st = true;                         // stopped, and it stays stopped
        /// </code>
        ///
        /// <para>Three details a "reasonable" rewrite loses. The bound is
        /// <c>firstFrame + length - 1</c>, i.e. <b><c>length</c> is a cell count, not an exclusive
        /// end</b>, so the cursor is only ever compared against the last <i>usable</i> index. A replay
        /// wraps to <c>returnFrame</c> — the data uses <c>rf='1'</c> nineteen times — so wrapping to
        /// <c>firstFrame</c> would replay the wind-up cells a row deliberately skips. And
        /// <c>stopped</c> is sticky: only <see cref="Restart"/> clears it.</para>
        ///
        /// <para><paramref name="frame"/> is a <c>float</c> on purpose — see <see cref="CellFor"/>.</para>
        /// </summary>
        public void Step(ref float frame, ref bool stopped)
        {
            if (isStatic)
            {
                return;
            }

            if (frame < firstFrame + length - 1)
            {
                frame += EffectiveFrameStep;
            }
            else if (replay)
            {
                frame = returnFrame;
            }
            else
            {
                stopped = true;
            }
        }

        /// <summary>
        /// Rewind the cursor to the row's first cell and clear <c>stopped</c> — AS3
        /// <c>BlitAnim.restart()</c> (<c>BlitAnim.as:3735-3739</c>):
        /// <c>this.st = false; this.f = this.firstf;</c>.
        ///
        /// <para>Called when the unit's state <i>changes</i>, never every tick — the oracle's draw loop
        /// restarts only when <c>animState != animState2</c> (<c>UnitAlicorn.as:317</c>). Restarting every
        /// tick would pin every animation to its first cell.</para>
        /// </summary>
        public void Restart(ref float frame, ref bool stopped)
        {
            frame = firstFrame;
            stopped = false;
        }
    }

    /// <summary>
    /// Every animation state a unit can be in — the port of AS3's <c>Unit.anims</c>, the array
    /// <c>Unit.as:1430-1436</c> fills as <c>anims[xbl.@id] = new BlitAnim(xbl)</c>.
    ///
    /// <para><b>The ids are the oracle's, and they are mostly Russian.</b> There are 176
    /// <c>&lt;blit&gt;</c> rows in <c>AllData.as</c> across <b>18</b> distinct ids, and every one of the
    /// 18 now has a field here. Four of them do not translate one-to-one, so <see cref="TrySet"/> owns
    /// that mapping in one place:</para>
    /// <list type="table">
    /// <item><term>plav</term><description>плавать — swim</description></item>
    /// <item><term>polz</term><description>ползать — crawl</description></item>
    /// <item><term>laz</term><description>лазать — climb</description></item>
    /// <item><term>pre</term><description>pre-attack</description></item>
    /// </list>
    /// <para><b><c>derg</c>, <c>super</c> and <c>attack</c> are authored rows, and the port used to drop
    /// them.</b> An earlier revision had no field for the three, reported them through
    /// <c>UnitAnimationParser.KnownUnmappedIds</c>, and a lint banned any brain from returning them. That
    /// deleted the animations rather than porting them: <c>scorp1..3</c> punch with <c>attack</c>,
    /// <c>raider</c>/<c>slaver</c>/<c>zebra</c> fly with <c>derg</c>, and <c>zombie2</c>/<c>zombie5</c>/
    /// <c>zombie7</c> have a <c>super</c> state. They are ordinary fields now, and
    /// <c>KnownUnmappedIds</c> is empty. <see cref="drag"/> and <see cref="transform"/> appear in no
    /// oracle row, so they are never populated — kept so the field set is not silently narrowed.</para>
    ///
    /// <para><b>Where the states come from — and why the parent chain matters.</b> The oracle splits
    /// animation data across two nodes and joins them in the controller:</para>
    ///
    /// <list type="number">
    /// <item>The <b>family node</b> (<c>raider</c>, <c>zombie</c>, <c>alicorn</c>, <c>hellhound</c>,
    /// <c>ant</c>, <c>bloat</c>…) declares the <c>&lt;blit&gt;</c> rows but names <b>no sheet</b> —
    /// <c>&lt;vis noise='600' visdam='1'/&gt;</c>.</item>
    /// <item>The <b>variant node</b> (<c>raider5</c>, <c>zombie3</c>, <c>alicorn1</c>…) declares the sheet
    /// — <c>&lt;vis blit='sprRaider5' sprX='120'/&gt;</c> — and usually <b>no blit rows at all</b>. When it
    /// does carry rows (<c>zombie1..7,9</c> each carry one <c>pre</c> row) they are a <b>delta</b>.</item>
    /// </list>
    ///
    /// <para>The join is the controller's double call — <c>UnitAlicorn.as:233-234</c>:
    /// <c>super.getXmlParam("alicorn"); super.getXmlParam();</c>. The first pass reads the family node
    /// (stats <i>and</i> blits); the second reads the unit's own node and overwrites. Because
    /// <c>Unit.as:1430</c> only assigns <c>anims[xbl.@id]</c> for rows it actually finds, the second pass
    /// <b>overlays per id</b> rather than replacing the set. <c>UnitRaider.as:302</c> does the same with a
    /// dynamic key, <c>super.getXmlParam(this.parentId)</c>, where subclasses set
    /// <c>parentId</c> to <c>"encl"</c>/<c>"merc"</c>/<c>"zebra"</c>/<c>"slaver"</c>/<c>"ranger"</c>.</para>
    ///
    /// <para><b>In every case the family id is exactly the unit's own <c>parent='…'</c> attribute</b>
    /// (<c>raider5 parent='raider'</c>, <c>zombie3 parent='zombie'</c>, <c>alicorn1 parent='alicorn'</c>),
    /// so the importer can reproduce the join from data alone without a controller→template table. That
    /// resolution is done <b>at import time and baked into the asset</b>, so the runtime needs no
    /// inheritance logic — the same choice already made for <c>fraction</c>.</para>
    ///
    /// <para><b>A unit with neither blits nor a sheet is not broken.</b> 24 of the ids rooms place have
    /// no blit rows — including the most-placed unit in the game (<c>slime</c>, 152 placements),
    /// <c>turret</c> (97) and <c>training</c> (6). Those are drawn by a <c>&lt;vis vclass='visualX'/&gt;</c>
    /// DisplayObject instead, and a handful (<c>training</c>, <c>npc</c>, <c>spectre</c>, <c>thunderhead</c>)
    /// declare no <c>&lt;vis&gt;</c> at all because their controller assigns the visual in code —
    /// <c>UnitTrain.as:41-49</c> picks <c>visualTrainArmor</c> when <c>tr == 1</c>, else
    /// <c>visualTrain</c>. See <c>TOPIC_unit_visuals_and_animation.md</c>.</para>
    /// </summary>
    [System.Serializable]
    public class AnimationSet
    {
        public AnimationFrame stay;
        /// <summary>
        /// AS3 <c>wake</c> — a <b><c>vclass</c> label</b> selected by <c>UnitMsp.animate()</c>
        /// (<c>UnitMsp.as:126-130</c>: <c>vis.osn.gotoAndStop("wake")</c> for aiState 2/4). The only
        /// author is <c>visualMsp</c>'s <c>osn</c> selector; no <c>&lt;blit&gt;</c> row declares it.
        /// </summary>
        public AnimationFrame wake;
        public AnimationFrame walk;
        public AnimationFrame trot;
        public AnimationFrame run;
        public AnimationFrame jump;
        public AnimationFrame die;
        public AnimationFrame death;
        public AnimationFrame fall;
        public AnimationFrame sit;
        public AnimationFrame fly;
        public AnimationFrame dig;

        /// <summary>AS3 <c>plav</c>.</summary>
        public AnimationFrame swim;

        /// <summary>AS3 <c>polz</c>.</summary>
        public AnimationFrame crawl;

        /// <summary>AS3 <c>laz</c>.</summary>
        public AnimationFrame climb;

        /// <summary>AS3 <c>pre</c>.</summary>
        public AnimationFrame preAttack;

        /// <summary>
        /// AS3 <c>attack</c>. <b>Real data, and it was being dropped.</b>
        ///
        /// <para>An earlier revision listed this in <c>UnitAnimationParser.KnownUnmappedIds</c> and the
        /// lint <i>forbade</i> a brain from returning it, on the reading that it was an unplayable id.
        /// It is not: <c>AllData.as</c> authors <c>&lt;blit id='attack' len='15' ff='1'/&gt;</c> on
        /// <b>scorp1</b>, <b>scorp2</b> and <b>scorp3</b> (lines 1150, 1174, 1198), and
        /// <c>UnitMonstrik.animate():115</c> is what plays it (<c>t_punch &gt; 0</c>). Dropping the row
        /// meant the scorpion's punch had no frames at all — the animation was deleted, not fixed.</para>
        /// </summary>
        public AnimationFrame attack;

        /// <summary>
        /// AS3 <c>derg</c>. Authored by <b>raider</b>, <b>slaver</b> and <b>zebra</b> (lines 84, 218,
        /// 320) and selected by <c>UnitRaider.animate():445-459</c> in the <c>flyer</c>/<c>levit</c>
        /// branches.
        /// </summary>
        public AnimationFrame derg;

        /// <summary>
        /// AS3 <c>super</c>. The undead's empowered state — authored by <b>zombie2</b>, <b>zombie5</b>
        /// and <b>zombie7</b> (lines 809, 845, 872).
        /// </summary>
        public AnimationFrame super;

        /// <summary>
        /// <c>bac</c> — a <b><c>vclass</c> label, not an <c>AllData</c> <c>&lt;blit&gt;</c> row</b>, and the
        /// port had no field for it, so the importer dropped it.
        ///
        /// <para><b>What authors it.</b> <c>UnitBossRaider.animate()</c> selects it for
        /// <c>aiState == 4 || aiState == 6</c> (<c>UnitBossRaider.as:144-151</c>) — the quake wind-up and
        /// the retreat. The clip exists in the SWF: <c>visualRaiderBoss2</c>'s <c>osn</c> is an 11-frame
        /// state selector whose frame-4 label is <c>bac</c> (<c>DefineSprite_2042</c>, label at frame 4,
        /// body clip 2030). <see cref="DisplayObjectClipLayout.As3IdForLabel"/> passes a label through
        /// unchanged, so <c>bac</c> reached <see cref="TrySet"/>, found no field, and was reported as
        /// unmapped — which is why <c>bossraider.asset</c> has 210 frames and no <c>bac</c> row: the 31
        /// frames of that clip (46-76 of the concatenated timeline) are in the sheet and unreachable.</para>
        ///
        /// <para><b>Nothing else may return it.</b> No family <c>animate()</c> names <c>bac</c>, and no
        /// <c>AllData</c> row declares it — so a brain returning it is either the raider boss or a bug.
        /// </para>
        /// </summary>
        public AnimationFrame bac;

        /// <summary>
        /// <c>cast</c> — a <b><c>vclass</c> label, not an <c>AllData</c> <c>&lt;blit&gt;</c> row</b>.
        ///
        /// <para><b>What authors it.</b> <c>UnitBossNecr.animate()</c> selects it for
        /// <c>aiState == 3</c> (<c>:140-147</c>) — the protect-cast pose, the thirty-frame clip she holds
        /// while one of her three defence forms goes up. It is the one animation that tells the player
        /// <i>which</i> form she is taking, so a brain that returns <c>cast</c> into a set with no field
        /// for it animates nothing and the tell disappears.</para>
        ///
        /// <para><b>Where the frames come from.</b> <c>visualNecrBoss</c>'s <c>osn</c> is a 12-frame state
        /// selector (<c>DefineSprite_2165</c>), and its fourth label is <c>cast</c> — a 30-frame body clip
        /// (<c>DefineSprite_2152</c>). <see cref="DisplayObjectClipLayout.As3IdForLabel"/> passes the
        /// label through unchanged, so the id reaches <see cref="TrySet"/> as <c>"cast"</c>. Same shape
        /// as <see cref="bac"/>, and listed in <see cref="VclassOnlyIds"/> for the same reason.</para>
        /// </summary>
        public AnimationFrame cast;

        /// <summary>No oracle id — never populated.</summary>
        public AnimationFrame drag;

        /// <summary>No oracle id — never populated.</summary>
        public AnimationFrame transform;

        /// <summary>
        /// Store the state named by an AS3 <c>&lt;blit id='…'&gt;</c>. Returns <c>false</c> for an id
        /// this set has no field for, so the caller can report it instead of losing it.
        /// </summary>
        public bool TrySet(string as3Id, AnimationFrame frame)
        {
            if (!IsMapped(as3Id))
            {
                return false;
            }

            Assign(as3Id, frame);
            return true;
        }

        /// <summary>True when <paramref name="as3Id"/> has a field in this set.</summary>
        public static bool IsMapped(string as3Id)
        {
            return System.Array.IndexOf(As3Ids, as3Id) >= 0;
        }

        /// <summary>
        /// The frame for an AS3 id, or an empty frame when the id has no field here.
        ///
        /// <para><b>Read-only.</b> An earlier revision wrote
        /// <c>TrySet(as3Id, default) ? GetMapped(as3Id) : default</c>, which used <c>TrySet</c> as a
        /// predicate — but <c>TrySet</c> assigns, so every read silently blanked the state it was reading.
        /// The mapped check is now its own predicate.</para>
        /// </summary>
        public AnimationFrame Get(string as3Id)
        {
            return IsMapped(as3Id) ? GetMapped(as3Id) : default;
        }

        void Assign(string as3Id, AnimationFrame frame)
        {
            switch (as3Id)
            {
                case "stay": stay = frame; break;
                case "wake": wake = frame; break;
                case "walk": walk = frame; break;
                case "trot": trot = frame; break;
                case "run": run = frame; break;
                case "jump": jump = frame; break;
                case "die": die = frame; break;
                case "death": death = frame; break;
                case "fall": fall = frame; break;
                case "sit": sit = frame; break;
                case "fly": fly = frame; break;
                case "dig": dig = frame; break;
                case "plav": swim = frame; break;
                case "polz": crawl = frame; break;
                case "laz": climb = frame; break;
                case "pre": preAttack = frame; break;
                case "attack": attack = frame; break;
                case "derg": derg = frame; break;
                case "super": super = frame; break;
                case "bac": bac = frame; break;
                case "cast": cast = frame; break;
            }
        }

        /// <summary>Every AS3 id this set can hold.</summary>
        public static readonly string[] As3Ids =
        {
            "stay", "wake", "walk", "trot", "run", "jump", "die", "death", "fall", "sit", "fly", "dig",
            "plav", "polz", "laz", "pre", "attack", "derg", "super", "bac", "cast"
        };

        /// <summary>
        /// The ids in <see cref="As3Ids"/> that are <b>not</b> authored as <c>&lt;blit&gt;</c> rows in
        /// <c>AllData.as</c> — they name a state only inside a DisplayObject clip's <c>osn</c> selector.
        /// </summary>
        /// <remarks>
        /// <para><b>Why this list has to exist.</b> <c>UnitAnimationDataLintTests</c> asserts that
        /// <see cref="As3Ids"/> and the set of ids authored in the oracle are the same set, in both
        /// directions: a field with no row anywhere can never be populated, and an authored row with no
        /// field is deleted. Both are true statements about <c>&lt;blit&gt;</c> rows — and neither is
        /// true of a <c>vclass</c> label, which is authored by a MovieClip rather than by the unit node.
        /// Before this list the assertion could only hold by <i>not</i> having a field for <c>bac</c>,
        /// which is how the raider boss's quake wind-up lost its 31 frames.</para>
        ///
        /// <para><b>Nothing may be added here to silence a dropped row.</b> A name lands here only when a
        /// DisplayObject clip's <c>osn</c> carries it as a frame label <i>and</i> a class selects it with
        /// <c>gotoAndStop</c>. <c>grep "blit id='bac'"</c> and <c>grep "blit id='cast'"</c> are both 0 —
        /// that is the check, not the comment.</para>
        /// </remarks>
        public static readonly string[] VclassOnlyIds = { "wake", "bac", "cast" };

        AnimationFrame GetMapped(string as3Id)
        {
            switch (as3Id)
            {
                case "stay": return stay;
                case "wake": return wake;
                case "walk": return walk;
                case "trot": return trot;
                case "run": return run;
                case "jump": return jump;
                case "die": return die;
                case "death": return death;
                case "fall": return fall;
                case "sit": return sit;
                case "fly": return fly;
                case "dig": return dig;
                case "plav": return swim;
                case "polz": return crawl;
                case "laz": return climb;
                case "pre": return preAttack;
                case "attack": return attack;
                case "derg": return derg;
                case "super": return super;
                case "bac": return bac;
                case "cast": return cast;
                default: return default;
            }
        }
    }

    /// <summary>
    /// Weapon tier definition for upgradeable weapons.
    /// 21 fields defining weapon stats at each tier.
    /// </summary>
    [System.Serializable]
    public struct WeaponTier
    {
        public int tier;                    // Tier number (1-4)

        [Header("Combat Stats")]
        public float rapid;                  // Fire rate
        public float damage;                 // Base damage
        public float tipDamage;              // Special damage
        public float pierce;                 // Armor piercing
        public float knockback;              // Knockback
        public float destroy;                // Destroy chance
        public float precision;              // Accuracy
        public float crit;                   // Crit chance
        public float critDamage;             // Crit damage

        [Header("Probability")]
        public float probiv;                 // Armor piercing chance

        [Header("Special")]
        public float fireDamage;             // Additional fire damage

        public WeaponTier(int t)
        {
            tier = t;
            rapid = damage = tipDamage = pierce = knockback = destroy = 0f;
            precision = crit = critDamage = probiv = fireDamage = 0f;
        }
    }

    /// <summary>
    /// Weapon effect (additional effects beyond damage).
    /// </summary>
    [System.Serializable]
    public struct WeaponEffect
    {
        public string effectId;              // Effect ID from EffectData
        [Range(0f, 1f)]
        public float chance;                 // Trigger chance
        public float damage;                 // Effect damage
        public float duration;               // Effect duration

        public WeaponEffect(string id, float ch, float dmg = 0f)
        {
            effectId = id;
            chance = ch;
            damage = dmg;
            duration = 0f;
        }
    }

    /// <summary>
    /// Skill modifier for items and perks.
    /// 8 fields from AS3.
    /// </summary>
    [System.Serializable]
    public struct SkillModifier
    {
        public string skillId;               // Skill ID
        public float value;                  // Bonus value
        public bool isMultiplier;            // True = multiply, False = add
        public bool isWeaponSkill;           // Affects weapon skill

        public SkillModifier(string id, float val, bool mult = false)
        {
            skillId = id;
            value = val;
            isMultiplier = mult;
            isWeaponSkill = false;
        }
    }

    /// <summary>
    /// How a <see cref="EffectParam"/> writes its value onto the target.
    ///
    /// <para><b>This is AS3's <c>&lt;sk ref&gt;</c> attribute, and the default is the dangerous one.</b>
    /// <c>Unit.setSkillParam</c> (<c>Unit.as:3447-3462</c>) branches on <c>ref</c>: <c>"add"</c> →
    /// <c>this[id] += v</c>, <c>"mult"</c> → <c>this[id] *= v</c>, and <b>anything else — including a
    /// missing <c>ref</c> — assigns</b> (<c>this[id] = v</c>). So an absent <c>ref</c> is not "no
    /// operation", it is a <b>replace</b>. Getting that default wrong would turn a +25% buff into a
    /// set-to-0.25× and is exactly the kind of silent inversion this project keeps logging.</para>
    /// </summary>
    public enum EffectParamRef
    {
        /// <summary><c>this[id] = v</c> — AS3's fall-through when <c>ref</c> is neither add nor mult.</summary>
        Assign = 0,
        /// <summary><c>this[id] += v</c></summary>
        Add = 1,
        /// <summary><c>this[id] *= v</c></summary>
        Mult = 2,
    }

    /// <summary>
    /// One <c>&lt;sk&gt;</c> child of an <c>&lt;eff&gt;</c> node — a single stat-write an effect
    /// performs. The effect-level port of AS3's <c>Unit.setSkillParam</c> input.
    ///
    /// <para><b>Why this is not <see cref="SkillModifier"/>.</b> That struct is shared with perks and
    /// carries one <c>value</c> and a guessed <c>isMultiplier</c>. An effect param needs three things
    /// it cannot express: the <c>tip</c> discrimination (only <c>tip='res'</c> is a real special case
    /// in the oracle), the <c>ref</c> semantics above, and a <b>per-level value vector</b> — because
    /// <c>setSkillParam</c> selects <c>v0</c>/<c>v1</c>/<c>v2</c>… by the effect's current
    /// <c>lvl</c> (which rises with duration), and computes <c>v0 + lvl * vd</c> when a <c>vd</c>
    /// delta is present. Widening the shared struct would have forced those onto every perk.</para>
    /// </summary>
    [System.Serializable]
    public struct EffectParam
    {
        /// <summary>
        /// AS3 <c>&lt;sk id&gt;</c>. Its meaning depends on <see cref="IsResistance"/>:
        /// a <see cref="DamageType"/> index (<c>"11"</c> = Cryo) when resistance, otherwise the name
        /// of a field on the target (<c>"maxhp"</c>, <c>"tormoz"</c>, …).
        /// </summary>
        public string id;

        /// <summary>
        /// True for AS3 <c>tip='res'</c> — the <b>only</b> <c>tip</c> value
        /// <c>Unit.setSkillParam</c> treats specially (<c>Unit.as:3443</c>). A resistance write is
        /// <c>vulner[id] -= v</c> — <b>note the minus</b>: a positive value makes the target take
        /// <i>more</i> of that damage type, matching the vulnerability table's "1 = neutral, &gt;1 =
        /// weak" convention. <c>tip='weap'</c>/<c>'unit'</c> are <b>not</b> special cases: AS3 funnels
        /// them into the field-write branch, where they name fields that do not exist — so they are
        /// no-ops in the oracle too.
        /// </summary>
        public bool IsResistance;

        /// <summary>How the value is applied — AS3 <c>ref</c>.</summary>
        public EffectParamRef op;

        /// <summary>
        /// The per-level values, AS3 <c>v0</c>…<c>v5</c>. Index 0 is <c>v0</c>. The effect's current
        /// <c>lvl</c> (1..4) selects the entry; when the entry or the whole vector is absent the
        /// oracle falls back down a chain (<c>v&lt;lvl&gt;</c> → <c>v0</c>), reproduced by
        /// <see cref="ValueForLevel"/>.
        /// </summary>
        public float[] perLevel;

        /// <summary>
        /// AS3 <c>vd</c> — a per-level delta. When set (non-zero, or the attribute was present), the
        /// value is <c>v0 + lvl * vd</c> and the <see cref="perLevel"/> vector is bypassed entirely
        /// (<c>Unit.as:3429-3431</c>).
        /// </summary>
        public float delta;

        /// <summary>True when AS3 <c>vd</c> was present on the node (delta form wins over perLevel).</summary>
        public bool hasDelta;

        /// <summary>
        /// The value this param writes for a given index, reproducing AS3's fallback chain
        /// (<c>Unit.as:3429-3441</c>): <c>vd</c> present → <c>v0 + index*vd</c>; else
        /// <c>v&lt;index&gt;</c> if present; else <c>v0</c>; else 0.
        ///
        /// <para><b><paramref name="index"/> is not always the effect's level.</b> The NPC replay
        /// passes a hardcoded <c>1</c> while active and <c>0</c> while being removed; only the player
        /// replay passes <c>eff.lvl</c> (<c>Unit.as:3495</c> vs <c>Pers.as:2202</c>). The caller
        /// supplies the index precisely because the two paths disagree — see the design doc §3.</para>
        /// </summary>
        public float ValueForLevel(int index)
        {
            if (perLevel == null || perLevel.Length == 0)
                return hasDelta ? delta * index : 0f;

            float v0 = perLevel[0];
            if (hasDelta)
                return v0 + index * delta;

            if (index > 0 && index < perLevel.Length)
                return perLevel[index];
            return v0;
        }
    }

    /// <summary>
    /// Effect reference for items and perks.
    /// </summary>
    [System.Serializable]
    public struct EffectReference
    {
        public string effectId;              // Effect ID from EffectData
        [Range(0f, 1f)]
        public float chance;                 // Trigger chance
        public float duration;               // Override duration (0 = use default)
    }

    /// <summary>
    /// Component requirement for crafting.
    /// </summary>
    [System.Serializable]
    public struct ComponentRequirement
    {
        public string itemId;                // Item ID from ItemData
        public int count;                    // Quantity needed
    }

    /// <summary>
    /// Loot entry for loot tables.
    /// </summary>
    [System.Serializable]
    public struct LootEntry
    {
        public string itemId;                // Item ID
        [Range(0f, 1f)]
        public float chance;                 // Drop chance
        public int minCount;                 // Minimum drop
        public int maxCount;                 // Maximum drop
        public int requiredDifficulty;       // Required difficulty
    }

    /// <summary>
    /// Encounter probability for locations.
    /// </summary>
    [System.Serializable]
    public struct EncounterProbability
    {
        public string unitId;                // Unit ID
        [Range(0f, 1f)]
        public float chance;                 // Spawn chance
        public int minCount;                 // Minimum spawn
        public int maxCount;                 // Maximum spawn
    }

    /// <summary>
    /// Medical item data.
    /// 12 fields from AS3.
    /// </summary>
    [System.Serializable]
    public struct MedicalData
    {
        [Header("Healing")]
        public float hpRestore;              // HP restored
        public float organRestore;           // Organ HP restored
        public float overTime;               // HP per second
        public float duration;               // Effect duration

        [Header("Special")]
        public float removeRads;             // Radiation removed
        public bool cureAddiction;           // Cures chem addiction
        public bool restoreLimbs;            // Restores crippled limbs

        [Header("Side Effects")]
        public string addictionId;           // Addiction effect ID
        [Range(0f, 1f)]
        public float addictionChance;        // Chance of addiction

        [Header("Requirements")]
        public int medicineSkillRequired;     // Required medic skill
    }

    /// <summary>
    /// Ammo variant data.
    /// 10 fields from AS3.
    /// </summary>
    [System.Serializable]
    public struct AmmoVariantData
    {
        [Header("Modifiers")]
        public int armorPiercingBonus;       // pier in AS3
        public float damageMultiplier;       // damage mult
        public float armorMultiplier;        // armor mult
        public float knockbackMultiplier;    // knock mult
        public float precisionMultiplier;    // precision mult

        [Header("Special")]
        public bool extraDurabilityCost;     // Uses more weapon durability
        public int fireDamage;               // Additional fire damage
        public DamageType damageTypeOverride; // Override damage type
    }

    /// <summary>
    /// Crafting data.
    /// </summary>
    [System.Serializable]
    public struct CraftingData
    {
        public string resultItemId;          // Item created
        public int resultCount;              // Quantity
        public string requiredWorkbench;     // Workbench type
        public string requiredSkill;         // Skill ID
        public int requiredSkillLevel;       // Skill level needed
    }

    /// <summary>
    /// Book data (skill books).
    /// </summary>
    [System.Serializable]
    public struct BookData
    {
        public string skillId;               // Skill boosted
        public int bonusLevels;              // Levels granted (usually 1)
        public bool oneTime;                 // Can only read once
    }

    /// <summary>
    /// One <b>upgrade level</b> of a wearable item's stats — AS3's <c>&lt;upd&gt;</c> element, read by
    /// <c>Armor.getXmlParam()</c> (<c>Armor.as:196-280</c>).
    ///
    /// <para><b>Deliberately per-level only, and that is a fidelity decision.</b> AS3's <c>Armor</c>
    /// splits its fields in two: the ones parsed from the <c>&lt;armor&gt;</c> element itself
    /// (<c>hp</c>, <c>tip</c>, <c>clo</c>, <c>hide</c>, <c>und</c>, <c>norep</c>) hold for the whole
    /// item, and the ones parsed from <c>&lt;upd&gt;</c> change when it is upgraded
    /// (<c>Armor.as:186-193</c> re-reads them at <c>lvl</c>). Keeping the two apart here means an
    /// armour cannot end up with level-dependent durability, which the oracle has no way to express —
    /// and the importer cannot accidentally write it.</para>
    ///
    /// <para>The per-item half lives on <see cref="ItemDefinition"/>: <c>armorHP</c>, <c>armorTip</c>,
    /// <c>armorHideMane</c>, <c>armorIndestructible</c>.</para>
    /// </summary>
    [System.Serializable]
    public struct EquipmentData
    {
        public int armor;                    // Defense bonus      AS3 @armor
        public int magicArmor;               // Magic defense      AS3 @marmor

        /// <summary>
        /// Dexterity modifier — AS3 <c>Armor.dexter</c>, applied as
        /// <c>gg.dexter += dexter; gg.dodgePlus += dexter</c> (<c>Pers.as:2013-2018</c>).
        ///
        /// <para><b>Signed, and negative is a bonus.</b> <c>metal</c> declares
        /// <c>dexter='-0.3'</c> — heavy plate that makes you <i>harder</i> to dodge, not easier.
        /// This field was previously named <c>dexPenalty</c>, which read the sign backwards for
        /// exactly that item.</para>
        ///
        /// <para><b>Consumed by</b> <c>Pers.armorParameters()</c> (<c>Pers.as:2013-2019</c>) through
        /// <see cref="PFE.Sim.Combat.ArmourState.dexterity"/> and
        /// <c>CharacterStats.ApplyArmourParameters</c>.</para>
        /// </summary>
        public float dexterity;              // Signed dexterity modifier  AS3 @dexter

        /// <summary>
        /// Stealth modifier — AS3 <c>Armor.sneak</c>, from the <c>&lt;upd sneak='…'&gt;</c> attribute
        /// (<c>Armor.as:262-266</c>). Scales <c>Pers.visiMult</c> (<c>Pers.as:2025-2029</c>) and is the
        /// reason a suit of armour can make you harder to see.
        ///
        /// <para><b>Neutral is 0</b> (<c>Armor.as:36</c>), and the values are <b>positive</b>:
        /// <c>Pers.armorParameters</c> folds it as <c>visiMult *= 1 - sneak</c>
        /// (<c>Pers.as:2025-2029</c>), so <c>0.3</c> is a 30 % <i>reduction</i> in visibility. The
        /// shipped data runs <c>0.1</c>…<c>0.4</c> and never negative — an earlier revision of this
        /// comment claimed <c>-0.1</c>…<c>-0.3</c> and "negative is better", which would have made
        /// every sneak suit <i>more</i> visible once the fold existed. The PipBuck prints it as
        /// <c>Math.round(sneak * 100)%</c> (<c>PipPage.as:621-624</c>), i.e. <c>+20%</c>.</para>
        ///
        /// <para>Measured 2026-10-14: 9 of the 55 <c>&lt;upd&gt;</c> elements carry <c>sneak</c>. It was
        /// previously on <see cref="ArmourDataParser"/>'s omission list as "the port has no sneak
        /// channel" — true of the <i>combat</i> aggregator, but the info pane reads it directly from the
        /// instance, so the value is now carried rather than lost.</para>
        /// </summary>
        public float sneak;                  // Stealth modifier, positive reduces visibility  AS3 @sneak

        /// <summary>
        /// Whether this level's <c>&lt;upd&gt;</c> element declared <c>@sneak</c> at all — AS3's
        /// <c>Armor.showObsInd</c>, which is set by <b>presence</b> and not by value
        /// (<c>Armor.as:269-272</c>):
        /// <code>
        /// if(param1.@sneak.length()) { this.sneak = param1.@sneak; this.showObsInd = true; }
        /// </code>
        ///
        /// <para><b>Why presence needs its own field.</b> A <c>sneak='0'</c> row would be
        /// indistinguishable from "no <c>sneak</c>" if the flag were derived from the value, and the two
        /// differ in the oracle: the first turns the awareness meter on, the second leaves it off. No
        /// shipped row declares <c>sneak='0'</c>, so this is a latent difference rather than a live
        /// one — carried exactly because "it happens not to occur today" is how the port has been bitten
        /// before. <c>Armor.showObsInd</c> is never cleared once set, so the fold ORs across levels.</para>
        /// </summary>
        public bool sneakDeclared;

        // ── The armour ability's mana pool (Armor.as:58-68, read at :274-289) ─────────────────────
        //
        // Exactly one of the 35 armour rows declares these: `astealth` (1000 / 100 / 1 / 1). The
        // oracle's names are maxmana / dmana_act / dmana_use / dmana_res; they are the pool the
        // armour's *active ability* spends, separate from the character's own mana. The live value
        // is not here — it is `UnitStats.ArmourMana`, because it is runtime state that starts at 0
        // on equip (UnitPlayer.as:3812) and is not part of the item definition.

        /// <summary>AS3 <c>Armor.maxmana</c> from <c>&lt;upd mana='…'&gt;</c>. 0 = no ability pool.</summary>
        public float manaCapacity;

        /// <summary>AS3 <c>Armor.dmana_act</c> from <c>&lt;upd act='…'&gt;</c> — mana to switch the ability ON.</summary>
        public float activateCost;

        /// <summary>AS3 <c>Armor.dmana_use</c> from <c>&lt;upd used='…'&gt;</c> — mana drained per tick while it is ON.</summary>
        public float upkeepCost;

        /// <summary>AS3 <c>Armor.dmana_res</c> from <c>&lt;upd res='…'&gt;</c> — mana restored per tick while it is OFF.</summary>
        public float restoreRate;

        /// <summary>
        /// Chance (0..1) that the flat rating applies to a hit — AS3 <c>Armor.armor_qual</c>, parsed
        /// from an armour item's <c>&lt;upd qual='…'&gt;</c> (<c>Armor.as:205-207</c>). Consumed as
        /// <c>isrnd(qual)</c> = <c>Math.random() &lt; qual</c> (<c>Unit.as:4855</c>).
        ///
        /// <para><b>The default is 0, and that is the oracle — not an oversight.</b> AS3's field default
        /// is <c>0</c> (<c>Armor.as:30</c>) and <c>isrnd(0)</c> is never true, so an armour with no
        /// <c>qual</c> attribute gives <b>no reduction at all</b>. It is a sharp default: a hand-authored
        /// armour definition that forgets <c>qual</c> looks fine in the inspector and silently absorbs
        /// nothing. It is kept because it is what AS3 does, every one of the 35 armour elements in
        /// <c>AllData</c> carries <c>qual</c>, and <c>ArmourDataParser</c> always writes it —
        /// and <c>ArmourEquipTests</c> pins the behaviour so it cannot change unnoticed.</para>
        ///
        /// <para>The item XML's real range is <b>0.5–1.0</b>. The 0.25–0.9 range belongs to the
        /// <i>unit pool's</i> <c>@aqual</c> — a different attribute on a different element, which an
        /// earlier revision of this comment conflated.</para>
        /// </summary>
        public float reliability;

        /// <summary>
        /// Per-type resistance. AS3 <c>Armor.resist</c>, from the <c>&lt;upd&gt;</c> element's
        /// <c>bul</c>/<c>phis</c>/<c>blade</c>/<c>expl</c>/<c>fang</c>/<c>fire</c>/<c>cryo</c>/<c>laser</c>/
        /// <c>plasma</c>/<c>spark</c>/<c>acid</c>/<c>necro</c>/<c>venom</c> attributes.
        /// <b>Neutral is 0</b> — see <see cref="ResistTable"/> for why this is not a
        /// <see cref="VulnerabilityData"/>.
        /// </summary>
        public ResistTable resists;

        /// <summary>
        /// Radiation vulnerability — AS3 <c>Armor.radVul</c>, from the <c>&lt;upd radx='…'&gt;</c>
        /// attribute as <c>radVul = 1 - radx</c> (<c>Armor.as:250-253</c>). Consumed by
        /// <c>Pers.armorParameters()</c> (<c>Pers.as:2031-2035</c>) and printed by the PipBuck as
        /// <c>Math.round((1 - radVul) * 100)%</c> (<c>PipPage.as:641-644</c>) — i.e. the pane shows
        /// <c>radx</c> back, which is the number the content author wrote.
        ///
        /// <para><b>Neutral is 1, not 0.</b> The AS3 field default is <c>1</c> (<c>Armor.as:36</c>) and
        /// the pane's gate is <c>radVul &lt; 1</c>, so 0 would print "radx: 100%" on every armour that
        /// never declared one. <see cref="ArmourDataParser"/> therefore seeds every
        /// <see cref="EquipmentData"/> with <c>1</c> before reading the attributes — the one field here
        /// that cannot rely on <c>default</c>.</para>
        ///
        /// <para>Measured 2026-10-14: 6 of the 55 <c>&lt;upd&gt;</c> elements carry <c>radx</c>.</para>
        /// </summary>
        public float radVul;
    }

    /// <summary>
    /// Component data (crafting materials).
    /// </summary>
    [System.Serializable]
    public struct ComponentData
    {
        public ComponentCategory category;   // Component type
        public bool isJunk;                  // Can be scrapped
    }

    /// <summary>
    /// Potion data (alchemy).
    /// </summary>
    [System.Serializable]
    public struct PotionData
    {
        public bool isCraftable;             // Can be crafted
        public string requiredSkill;         // Skill needed (survival)
        public int requiredSkillLevel;       // Skill level
    }
}

