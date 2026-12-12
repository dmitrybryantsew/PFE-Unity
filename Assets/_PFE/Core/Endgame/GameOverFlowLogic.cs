using System;
using System.Collections.Generic;

namespace PFE.Core.Endgame
{
    /// <summary>How the player died — AS3 <c>UnitPlayer.die(param1:int)</c>'s argument.</summary>
    /// <remarks>
    /// <para><b>The numbers are the oracle's, and they are load-bearing.</b> <c>die()</c> branches on
    /// <c>param1 &gt;= 10</c> to set <c>sost = 3</c> instead of 2, and <c>ggDieStep</c> branches on
    /// <c>sost == 3</c> to send the player back to the <i>base land</i> rather than to the checkpoint
    /// (<c>World.as:1199-1207</c>). So "disintegrated" is not a flavour difference: it is a different
    /// respawn destination. Keeping the numbers means a caller can say <c>Die(10)</c> and get the
    /// oracle's behaviour without a lookup table.</para>
    /// </remarks>
    public enum DeathCause
    {
        /// <summary>Ordinary death — <c>sost = 2</c>, respawn at the checkpoint.</summary>
        Health = 0,

        /// <summary>Blood/limb loss (<c>Pers.die()</c>) — <c>sost = 3</c>, back to the base land.</summary>
        Disintegrated = 10,
    }

    /// <summary>What a death resolves to, once the branches of <c>UnitPlayer.die()</c> have been read.</summary>
    public enum DeathOutcome
    {
        /// <summary>Fade out, restore the last checkpoint, fade in, resurrect (<c>World.ggDieStep</c>).</summary>
        CheckpointRespawn = 0,

        /// <summary>Alicorn-form death: run the <c>gameover</c> script → <c>World.endgame(1)</c>.</summary>
        GameOver = 1,

        /// <summary>
        /// <c>pers.hardcore</c>: permanent. The oracle saves to slot −2, plays <c>harddie</c>, shows
        /// <c>hardDie</c>/<c>hardDie2</c>, and never sets <c>t_die</c> at all — <c>controlOn()</c>
        /// refuses forever afterwards.
        /// </summary>
        HardcoreDeath = 2,

        /// <summary>
        /// Co-op permadeath: this player is out for good, but the <i>run</i> is not. The ordinary death
        /// delay runs — fade, checkpoint restore, resurrect — and the body that comes back is the
        /// rerolled character at two thirds of its level.
        ///
        /// <para><b>Why this is not <see cref="HardcoreDeath"/>.</b> In single player a hardcore death
        /// ends the run, so nothing should respawn. In co-op the teammates are still standing, and a
        /// character who dies while the party lives has to come back or the session becomes unwatchable
        /// for one player. The difference is the <i>character</i>, not the run.</para>
        /// </summary>
        CoopReroll = 3,
    }

    /// <summary>Where the flow currently is. The three terminal states are mutually exclusive.</summary>
    public enum DeathPhase
    {
        /// <summary>Nobody is dying.</summary>
        Alive = 0,

        /// <summary><c>t_die</c> is counting down; the screen fades and the player cannot act.</summary>
        DeathDelay = 1,

        /// <summary>The checkpoint restore and fade-in half of the delay (<c>t_die</c> 150 → 1).</summary>
        Respawn = 2,

        /// <summary>The <c>gameover</c> screen is up. Terminal until the player chooses.</summary>
        GameOver = 3,

        /// <summary>The <c>endgame</c> screen is up. Terminal.</summary>
        Endgame = 4,
    }

    /// <summary>The single thing a caller must do on this tick, or <see cref="None"/>.</summary>
    /// <remarks>
    /// <para><b>One step per tick, not a set of flags.</b> The oracle's <c>ggDieStep</c> is a chain of
    /// <c>if (t_die == N)</c> tests that each fire on exactly one frame, and the caller has to act on
    /// each at the moment it fires — <c>t_die == 150</c> teleports the player and starts the fade-in,
    /// and doing it one frame late leaves the screen black for a frame. A flags enum would let a caller
    /// that ran the flow at half rate miss a step entirely; a single value that the flow <i>consumes</i>
    /// cannot be missed.</para>
    /// </remarks>
    public enum DeathStep
    {
        /// <summary>Nothing to do this tick.</summary>
        None = 0,

        /// <summary><c>t_die == 200</c>: <c>cam.dblack = 2.2</c> — start fading out.</summary>
        FadeOut = 1,

        /// <summary><c>t_die == 150</c>, respawn path: move the body to its checkpoint, fade back in.</summary>
        Checkpoint = 2,

        /// <summary><c>t_die == 150</c>, alicorn path: run <c>gameover</c>. The delay stops here.</summary>
        OpenGameOver = 3,

        /// <summary><c>t_die == 100</c>: <c>gg.resurect()</c>.</summary>
        Resurrect = 4,

        /// <summary><c>t_die == 1</c>: <c>gg.controlOn()</c> — the player may act again.</summary>
        ControlRestored = 5,
    }

    /// <summary>Which of the three ending texts an <c>endgame</c> resolves to.</summary>
    public enum EndingKind
    {
        /// <summary><c>end_norm</c> — <c>pers.rep &lt; pers.repGood</c>.</summary>
        Normal = 0,

        /// <summary><c>end_good</c> — <c>pers.rep &gt;= pers.repGood</c>, with <c>music_fall_2</c>.</summary>
        Good = 1,

        /// <summary><c>end_bad</c> — the <c>gameover</c> screen, never an <c>endgame</c>.</summary>
        Bad = 2,
    }

    /// <summary>
    /// Everything <c>UnitPlayer.die()</c> and <c>World.endgame()</c> read to decide what happens.
    ///
    /// <para><b>Why the facts are a struct and not six arguments.</b> Four of them are booleans that are
    /// only meaningful together ("alicorn, not hardcore, disintegrated, and there is a checkpoint"), and
    /// a call site that passed them positionally would eventually transpose two and produce a death that
    /// fades out and then never comes back. Named fields also let a test state a scenario in one line
    /// instead of counting commas.</para>
    /// </summary>
    public readonly struct DeathContext
    {
        public DeathContext(bool hardcore, bool alicorn, DeathCause cause, int reputation, int repGood,
            bool checkpointAvailable, bool coopReroll = false, bool coopPartyWipe = false)
        {
            Hardcore = hardcore;
            Alicorn = alicorn;
            Cause = cause;
            Reputation = reputation;
            RepGood = repGood;
            CheckpointAvailable = checkpointAvailable;
            CoopReroll = coopReroll;
            CoopPartyWipe = coopPartyWipe;
        }

        /// <summary>AS3 <c>pers.hardcore</c>.</summary>
        public bool Hardcore { get; }

        /// <summary>AS3 <c>World.w.alicorn</c> — the player is in alicorn form.</summary>
        public bool Alicorn { get; }

        /// <summary><c>die()</c>'s argument.</summary>
        public DeathCause Cause { get; }

        /// <summary>AS3 <c>pers.rep</c> — read only by the ending selection.</summary>
        public int Reputation { get; }

        /// <summary>AS3 <c>pers.repGood</c> — the reputation at which the good ending is earned.</summary>
        public int RepGood { get; }

        /// <summary>
        /// Whether the world currently has an active checkpoint — AS3 <c>pers.currentCP != null</c>
        /// (<c>Land.gotoCheckPoint</c>: with no checkpoint it calls <c>gg.setNull()</c> to reset
        /// weapon/filter state and leaves the player in place, after which <c>World.ggDieStep</c> still
        /// fades back in, runs <c>gg.resurect()</c> + <c>addPerk("dead")</c> at frame 100, and restores
        /// control at frame 1).
        /// </summary>
        public bool CheckpointAvailable { get; }

        /// <summary>
        /// Co-op permadeath: this player lost the character but the party is still standing, so the
        /// body respawns at the checkpoint as a rerolled character rather than ending the run.
        /// </summary>
        public bool CoopReroll { get; }

        /// <summary>
        /// Co-op: every player went down at once with permadeath on, so the run is over. Distinct from
        /// <see cref="Hardcore"/> because a party wipe is a <i>run</i> ending, not a character's.
        /// </summary>
        public bool CoopPartyWipe { get; }

        /// <summary>A non-hardcore, non-alicorn death in a world that has a checkpoint.</summary>
        public static DeathContext Ordinary => new DeathContext(false, false, DeathCause.Health, 0, 1, true);

        /// <summary>A non-hardcore, non-alicorn death with nowhere to respawn.</summary>
        public static DeathContext OrdinaryWithoutCheckpoint =>
            new DeathContext(false, false, DeathCause.Health, 0, 1, false);

        public override string ToString()
        {
            return $"cause={Cause} hardcore={Hardcore} alicorn={Alicorn} " +
                   $"cp={CheckpointAvailable} rep={Reputation}/{RepGood}";
        }
    }

    /// <summary>One save, reduced to the two fields "which is newest" needs.</summary>
    /// <remarks>
    /// <para><b>A projection rather than <c>SaveMetadata</c>, because this file must stay
    /// assembly-free.</b> <c>SaveMetadata</c> lives in the map-serialisation layer; taking it here would
    /// drag the whole save stack into a rules file whose entire value is that it can be executed in a
    /// plain shell. Two fields is all the rule reads, and two fields is what it asks for.</para>
    /// </remarks>
    public readonly struct SaveCandidate
    {
        public SaveCandidate(string saveId, long timestamp)
        {
            SaveId = saveId ?? string.Empty;
            Timestamp = timestamp;
        }

        public string SaveId { get; }

        /// <summary>Milliseconds since the epoch — <c>World.saveToObj</c>'s <c>date.time</c>.</summary>
        public long Timestamp { get; }
    }

    /// <summary>
    /// One localised string, named by <b>both</b> halves of its address — the <c>Res.clob</c> table and
    /// the entry id inside it.
    ///
    /// <para><b>Why the pair travels together.</b> The three ending paragraphs live in <c>&lt;gui&gt;</c>
    /// and the two hardcore death messages and the <c>gameover</c> line live in <c>&lt;txt&gt;</c>
    /// (<c>text_en.xml</c>). A caller that held only the id would have to know which table to ask, and
    /// the two lookups fail <i>differently</i>: <c>PipTextTable.Gui</c> synthesises a visible
    /// <c>*gui_id</c> marker on a miss while <c>TextInTable</c> returns <c>null</c>. Asking the wrong
    /// table therefore prints <c>*gui_end_bad</c> across the last screen of the game. Keeping the table
    /// beside the id makes that mistake unrepresentable.</para>
    /// </summary>
    public readonly struct EndingTextRef
    {
        public EndingTextRef(string table, string key)
        {
            Table = table;
            Key = key;
        }

        /// <summary><c>"gui"</c> or <c>"txt"</c> — the <c>Res.clob</c> table name.</summary>
        public string Table { get; }

        /// <summary>The entry id inside <see cref="Table"/>.</summary>
        public string Key { get; }

        public override string ToString() => Table + "/" + Key;
    }

    /// <summary>
    /// The two decisions the ending makes — which text, and whether there is anything to load — plus the
    /// oracle's scene ids and music cues.
    ///
    /// <para><b>Pure and Unity-free, like <c>BootLoadLandRules</c>, and for the same reason.</b> Every
    /// rule here is a one-line branch that fails <i>silently</i> when it is wrong: the wrong ending text
    /// is a paragraph the player reads and believes, and a "Load last save" button enabled with no save
    /// behind it is a dead end on the one screen where the player has already lost something. A rule
    /// that only runs inside a live scene cannot be tested, and these are exactly the rules a compile
    /// cannot check.</para>
    /// </summary>
    public static class EndgameRules
    {
        /// <summary>AS3 <c>showScene("gameover")</c> (<c>World.as:1613</c>).</summary>
        public const string GameOverSceneId = "gameover";

        /// <summary>AS3 <c>showScene("endgame")</c> (<c>World.as:1618</c>, <c>:1624</c>).</summary>
        public const string EndgameSceneId = "endgame";

        /// <summary>The <c>&lt;gui&gt;</c> table — <c>Res.guiText</c>, where the three endings live.</summary>
        public const string GuiTable = "gui";

        /// <summary>The <c>&lt;txt&gt;</c> table — <c>Res.txt("txt", …)</c>, where the death messages live.</summary>
        public const string TxtTable = "txt";

        /// <summary>The <c>&lt;pip&gt;</c> table — <c>Res.pipText(…)</c>, where the hardcore "Character perished" label lives.</summary>
        public const string PipTable = "pip";

        /// <summary>
        /// <c>Res.txt("txt", "gameover")</c> — the MAS emergency evacuation toast <c>Pers.die()</c>
        /// shows through <c>messText("gameover")</c> (<c>Pers.as:1755-1768</c>): "Attention! User`s
        /// health condition is critical, continuing mission is impossible. [br]Commencing emergency
        /// evacuation to base".
        ///
        /// <para><b>It is the organ/blood evacuation toast, NOT a Game Over screen heading.</b> In AS3
        /// it fires right before <c>sost = 3</c> evacuates the player to Base Camp (<c>rbl</c>).</para>
        /// </summary>
        public const string GameOverMessageKey = "gameover";

        /// <summary><c>Res.pipText("dead")</c> (<c>PipPageOpt.as:118</c>, <c>text_en.xml:6224</c>) — "Character perished".</summary>
        public const string HardcoreTitleKey = "dead";

        /// <summary>
        /// <c>Pers.addPerk("dead")</c> (<c>UnitPlayer.as:3474</c>, <c>AllData.as:5800</c>) — the
        /// stackable "ERS User" perk ("You almost died, but got saved by MAS Emergency Rescue System")
        /// granted on every non-hardcore resurrection.
        /// </summary>
        public const string ResurrectionPerkId = "dead";

        /// <summary>
        /// <c>if (pers.manaHP &lt; 50) pers.heal(min(50, 50 - pers.manaHP), 6)</c>
        /// (<c>UnitPlayer.as:3476-3479</c>) — the mana organ floor restored on resurrection.
        /// </summary>
        public const float ResurrectManaOrganFloor = 50f;

        /// <summary><c>Res.guiText("end_good")</c> (<c>World.as:1619</c>).</summary>
        public const string GoodEndingKey = "end_good";

        /// <summary><c>Res.guiText("end_norm")</c> (<c>World.as:1625</c>).</summary>
        public const string NormalEndingKey = "end_norm";

        /// <summary><c>Res.guiText("end_bad")</c> (<c>World.as:1614</c>).</summary>
        public const string BadEndingKey = "end_bad";

        /// <summary>The good ending's music cue (<c>World.as:1620</c>) — and only the good one's.</summary>
        public const string GoodEndingMusic = "music_fall_2";

        /// <summary><c>Snd.playMusic("harddie", 1)</c> (<c>UnitPlayer.as:3446</c>).</summary>
        public const string HardcoreDeathMusic = "harddie";

        /// <summary><c>hardDie</c> / <c>hardDie2</c> — the two hardcore death messages.</summary>
        public const string HardcoreDeathKey = "hardDie";

        /// <summary><c>hardDie2</c> — the "injuries incompatible with life" variant (<c>param1 == 10</c>).</summary>
        public const string HardcoreDisintegrationKey = "hardDie2";

        /// <summary>
        /// <c>Pers.repGood</c> — the reputation at which the good ending is earned
        /// (<c>Pers.as:57-65</c>, read by <c>World.endgame</c> at <c>World.as:1617</c>).
        ///
        /// <para><b>Deliberately duplicated from <c>PipStatList.ReputationGood</c>.</b> That one is a HUD
        /// tier boundary and lives in the UI half; <c>PlayerController</c> is an entity and must not
        /// depend on the HUD to name a rules value. They are the same oracle field, so a lint pins them
        /// equal — a silent divergence would either deny the good ending to a player the HUD calls "max"
        /// or grant it to one it does not.</para>
        /// </summary>
        public const int RepGoodThreshold = 70;

        /// <summary>
        /// What a death resolves to — <c>UnitPlayer.die()</c> (<c>UnitPlayer.as:3436-3454</c>) and
        /// <c>World.ggDieStep()</c> (<c>World.as:1191-1220</c>).
        ///
        /// <para><b>Hardcore is tested first, and that is the oracle's order.</b> <c>die()</c> checks
        /// <c>pers.hardcore &amp;&amp; param1 &gt;= 0</c> <i>before</i> it sets <c>t_die</c>, so a
        /// hardcore alicorn death is still a hardcore death: no timer, no endgame scene, no respawn.</para>
        ///
        /// <para><b>Only alicorn-form death opens the <c>gameover</c> / <c>end_bad</c> screen.</b>
        /// Outside hardcore and the final Stable Pi / Thunderhead alicorn sequence
        /// (<c>World.w.alicorn</c>), dying <i>always</i> runs the MAS rescue sequence: at
        /// <c>t_die == 150</c>, <c>sost == 3</c> evacuates to base camp (<c>baseId = "rbl"</c>) and
        /// <c>sost == 2</c> calls <c>Land.gotoCheckPoint()</c>; even when <c>currentCP == null</c>,
        /// <c>gotoCheckPoint()</c> only calls <c>gg.setNull()</c> (resetting weapons/filters) and
        /// <c>ggDieStep()</c> still fades back in, runs <c>gg.resurect()</c> (adding the <c>"dead"</c>
        /// / "ERS User" perk), and restores control at <c>t_die == 1</c>.</para>
        /// </summary>
        public static DeathOutcome OutcomeFor(in DeathContext context)
        {
            // Co-op first, because both flags describe a session shape rather than a character one and
            // both are set while `Hardcore` is also true (permadeath co-op). A reroll is not a hardcore
            // death: the run continues. A party wipe is not a hardcore death either: it ends the run for
            // everyone, which is the `gameover` screen rather than "your character perished, load a save".
            //
            // The wipe outranks the reroll because the two are mutually exclusive in the caller and a
            // value that carried both has to resolve to one thing: ending the run is the claim that
            // cannot be taken back, so it wins.
            if (context.CoopPartyWipe) return DeathOutcome.GameOver;
            if (context.CoopReroll) return DeathOutcome.CoopReroll;

            if (context.Hardcore) return DeathOutcome.HardcoreDeath;
            if (context.Alicorn) return DeathOutcome.GameOver;

            return DeathOutcome.CheckpointRespawn;
        }

        /// <summary>
        /// Whether a non-hardcore respawn evacuates the player to Base Camp (<c>game.baseId</c> =
        /// <c>"rbl"</c>) instead of returning to the current land's checkpoint — AS3
        /// <c>World.as:1200-1208</c> (<c>if (this.gg.sost == 3)</c>).
        /// </summary>
        public static bool EvacuatesToBase(DeathCause cause)
        {
            return cause == DeathCause.Disintegrated;
        }

        /// <summary>
        /// The HP restored by <c>UnitPlayer.resurect()</c> (<c>UnitPlayer.as:3472</c>):
        /// <c>Math.min(100, maxhp / 2)</c>.
        /// </summary>
        public static float ResurrectHp(float maxHp)
        {
            if (maxHp <= 0f) return 1f;
            float half = maxHp * 0.5f;
            float hp = half < 100f ? half : 100f;
            return hp < 1f ? 1f : hp;
        }

        /// <summary>
        /// <c>World.endgame(param1)</c>'s selection: <c>param1 == 1</c> is the game over, otherwise
        /// <c>pers.rep &gt;= pers.repGood</c> earns the good ending and everything else gets the normal
        /// one.
        ///
        /// <para><b>The comparison is <c>&gt;=</c>, and it is inclusive on purpose.</b> The oracle writes
        /// <c>this.pers.rep &gt;= this.pers.repGood</c> (<c>World.as:1617</c>). Making it strict would
        /// deny the good ending to a player sitting exactly on the threshold, which is the one score a
        /// designer is most likely to tune to and a player most likely to land on.</para>
        /// </summary>
        public static EndingKind KindFor(int reputation, int repGood)
        {
            return reputation >= repGood ? EndingKind.Good : EndingKind.Normal;
        }

        /// <summary>The <c>&lt;gui&gt;</c> key whose text the ending shows.</summary>
        public static string TextKeyFor(EndingKind kind)
        {
            switch (kind)
            {
                case EndingKind.Good: return GoodEndingKey;
                case EndingKind.Bad: return BadEndingKey;
                default: return NormalEndingKey;
            }
        }

        /// <summary>Where the MAS emergency evacuation toast lives — <c>txt/gameover</c> (<c>Pers.as:1760</c>).</summary>
        public static EndingTextRef EvacuationRef()
        {
            return new EndingTextRef(TxtTable, GameOverMessageKey);
        }

        /// <summary>Where the hardcore death heading lives — <c>pip/dead</c> ("Character perished").</summary>
        public static EndingTextRef HardcoreTitleRef()
        {
            return new EndingTextRef(PipTable, HardcoreTitleKey);
        }

        /// <summary>
        /// Heading for the terminal overlay: <c>pip/dead</c> ("Character perished") for hardcore death,
        /// <c>"GAME OVER"</c> for the alicorn / <c>gameover</c> bad ending, and <c>"THE END"</c> for
        /// the normal / good ending. Never uses the MAS evacuation toast (<c>txt/gameover</c>).
        /// </summary>
        public static string HeadingFallbackFor(DeathPhase phase, DeathOutcome outcome, out EndingTextRef? localizedRef)
        {
            if (phase == DeathPhase.GameOver && outcome == DeathOutcome.HardcoreDeath)
            {
                localizedRef = HardcoreTitleRef();
                return "GAME OVER";
            }

            localizedRef = null;
            return phase == DeathPhase.Endgame ? "THE END" : "GAME OVER";
        }

        /// <summary>Where an ending paragraph lives — always the <c>&lt;gui&gt;</c> table.</summary>
        public static EndingTextRef EndingRef(EndingKind kind)
        {
            return new EndingTextRef(GuiTable, TextKeyFor(kind));
        }

        /// <summary>Where a hardcore death message lives — the <c>&lt;txt&gt;</c> table.</summary>
        public static EndingTextRef HardcoreRef(DeathCause cause)
        {
            return new EndingTextRef(TxtTable, HardcoreDeathTextKey(cause));
        }

        /// <summary>
        /// The music cue the ending starts, or <c>null</c> for none.
        ///
        /// <para><b>Only the good ending has one.</b> <c>World.endgame</c> calls
        /// <c>Snd.playMusic("music_fall_2")</c> inside the good-ending branch alone (<c>:1620</c>) —
        /// the normal and bad endings keep whatever was already playing. A port that played it for all
        /// three would give the bleak endings the triumphant score.</para>
        /// </summary>
        public static string MusicFor(EndingKind kind)
        {
            return kind == EndingKind.Good ? GoodEndingMusic : null;
        }

        /// <summary>The <c>visualScene</c> timeline id the ending plays — <c>showScene</c>'s argument.</summary>
        public static string SceneFor(EndingKind kind)
        {
            return kind == EndingKind.Bad ? GameOverSceneId : EndgameSceneId;
        }

        /// <summary>
        /// Whether "Load last save" is available — true only when a slot is actually there to load.
        ///
        /// <para><b>This is the one button that must never lie.</b> The game-over screen is reached by
        /// losing something; a Load button that is enabled with no save behind it turns "start again
        /// from your last save" into "your save is gone", on the screen where the player is least able
        /// to check. The oracle sidesteps the question by opening PipBuck page 5
        /// (<c>gameover</c> script: <c>&lt;s act="pip" val="5" n="1"/&gt;</c>), whose Load tab already
        /// renders an empty slot as unselectable — the same rule, one layer down.</para>
        /// </summary>
        public static bool CanLoadLastSave(string newestSaveId)
        {
            return !string.IsNullOrEmpty(newestSaveId);
        }

        /// <summary>
        /// The hardcore death message — <c>hardDie</c>, or <c>hardDie2</c> when the body was
        /// disintegrated (<c>UnitPlayer.as:3439-3444</c>).
        /// </summary>
        public static string HardcoreDeathTextKey(DeathCause cause)
        {
            return cause == DeathCause.Disintegrated ? HardcoreDisintegrationKey : HardcoreDeathKey;
        }

        /// <summary>
        /// Formats the hardcore death line the way AS3 <c>GUI.messText("hardDie", pers.persName)</c>
        /// does (<c>UnitPlayer.as:3442,3446</c>): appends the character's name after "Rest in peace,".
        /// </summary>
        public static string FormatHardcoreText(string text, string playerName)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            string normalized = NormalizeLineBreaks(text);
            return string.IsNullOrEmpty(playerName) ? normalized : normalized + " " + playerName;
        }

        /// <summary>Replaces AS3 <c>[br]</c> line-break tokens with newlines.</summary>
        public static string NormalizeLineBreaks(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return text.Replace("[br]", "\n");
        }

        /// <summary>
        /// <c>Res.lpName</c> — replace every <c>@lp</c> with the player's name
        /// (<c>Res.as:337-340</c>: <c>param1.replace(/@lp/g, World.w.pers.persName)</c>).
        ///
        /// <para><b>The ending texts are written in the second person about a named character</b>
        /// (<c>end_good</c> alone uses <c>@lp</c> eleven times), so a port that showed the raw string
        /// would print "and @lp might never admit this" on the last screen of the game. The oracle's
        /// replacement is global and literal — no escaping, no per-locale form — and so is this.</para>
        ///
        /// <para><b>Not the same rule as <c>ReplicRules.TryResolveText</c>.</b> That one substitutes the
        /// <i>first</i> <c>@lp</c> in a single spoken line and deliberately leaves the token when the name
        /// is empty; this one substitutes all of them and substitutes an empty name as nothing, because
        /// it is the ending's own helper and an ending paragraph is not a spoken line. Two rules for two
        /// different texts, not two implementations of one.</para>
        /// </summary>
        public static string SubstituteName(string text, string playerName)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return NormalizeLineBreaks(text).Replace("@lp", playerName ?? string.Empty);
        }
    }

    /// <summary>
    /// Which save "Load last save" means.
    ///
    /// <para><b>Newest by timestamp, and only among slots that can actually be loaded.</b>
    /// <c>SaveManager.GetAllSaves</c> already sorts newest-first, but it is a list of whatever the save
    /// directory contains — a file whose header failed to parse is dropped there, yet an entry with an
    /// empty id survives to here, and handing that to <c>GameBootData.SetPendingLoad</c> would queue a
    /// load of nothing and reload the scene into the same dead world.</para>
    /// </summary>
    public static class NewestSaveRules
    {
        /// <summary>The newest loadable save's id, or <c>null</c> when there is none.</summary>
        public static string PickNewest(IReadOnlyList<SaveCandidate> candidates)
        {
            if (candidates == null) return null;

            string best = null;
            long bestStamp = long.MinValue;

            for (int i = 0; i < candidates.Count; i++)
            {
                SaveCandidate candidate = candidates[i];
                if (string.IsNullOrEmpty(candidate.SaveId)) continue;

                // Strictly greater, so a tie keeps the FIRST one — which is the order the caller
                // supplied. A save manager that already sorted newest-first therefore wins its own
                // tie, and a fixture that hands over an unsorted list gets a deterministic answer
                // instead of whichever the loop happened to see last.
                if (best == null || candidate.Timestamp > bestStamp)
                {
                    best = candidate.SaveId;
                    bestStamp = candidate.Timestamp;
                }
            }

            return best;
        }
    }

    /// <summary>
    /// The death → game-over → endgame state machine, with no Unity in it.
    ///
    /// <para><b>What this is the port of.</b> <c>UnitPlayer.die()</c> sets <c>World.t_die = 300</c> and
    /// <c>World.ggDieStep()</c> counts it down, firing one action per threshold
    /// (<c>World.as:1183-1222</c>). Those thresholds are the whole death sequence: fade out at 200,
    /// teleport at 150, resurrect at 100, hand control back at 1. The numbers are not decoration —
    /// <c>t_die == 150</c> both starts the fade-in and moves the body, and running the two a frame
    /// apart is visible.</para>
    ///
    /// <para><b>Why the machine is here and not in a MonoBehaviour.</b> A <c>MonoBehaviour</c> cannot
    /// be constructed in this project's offline harness, so a flow written inside one could only be
    /// tested by playing the game. Every rule below — which threshold fires what, whether a paused
    /// world advances the timer, whether the buttons are armed — is a function of its inputs, so the
    /// fixture drives the whole sequence in a loop and the mutants that prove it can fail are
    /// one-token edits.</para>
    /// </summary>
    public sealed class GameOverFlowLogic
    {
        /// <summary><c>World.t_die = 300</c> at death (<c>UnitPlayer.as:3452</c>).</summary>
        public const int DeathFrames = 300;

        /// <summary><c>t_die == 200</c> → <c>cam.dblack = 2.2</c> (<c>World.as:1187-1190</c>).</summary>
        public const int FadeOutFrame = 200;

        /// <summary>The fade-out rate at <see cref="FadeOutFrame"/> — alpha per 100 frames.</summary>
        public const float FadeOutRate = 2.2f;

        /// <summary>
        /// <c>t_die == 150</c> → checkpoint/base-land restore, or the <c>gameover</c> script
        /// (<c>World.as:1191-1212</c>).
        /// </summary>
        public const int TransitionFrame = 150;

        /// <summary>The fade-in rate at <see cref="TransitionFrame"/> — <c>cam.dblack = -4</c>.</summary>
        public const float FadeInRate = -4f;

        /// <summary><c>t_die == 100</c> → <c>gg.resurect()</c> (<c>World.as:1213-1216</c>).</summary>
        public const int ResurrectFrame = 100;

        /// <summary><c>t_die == 1</c> → <c>gg.controlOn()</c> (<c>World.as:1217-1220</c>).</summary>
        public const int ControlFrame = 1;

        private DeathContext _context = DeathContext.Ordinary;

        /// <summary>Where the flow is. Starts <see cref="DeathPhase.Alive"/>.</summary>
        public DeathPhase Phase { get; private set; } = DeathPhase.Alive;

        /// <summary>What this death resolves to — fixed at <see cref="Begin"/>.</summary>
        public DeathOutcome Outcome { get; private set; } = DeathOutcome.CheckpointRespawn;

        /// <summary><c>t_die</c>. Zero once the delay has finished or was never started.</summary>
        public int FramesRemaining { get; private set; }

        /// <summary>The ending this flow is showing, once it has reached a terminal phase.</summary>
        public EndingKind Ending { get; private set; } = EndingKind.Normal;

        /// <summary>
        /// The fade rate the view should apply right now — <c>cam.dblack</c>. Zero before the first
        /// threshold and after the last.
        /// </summary>
        public float FadeRate { get; private set; }

        /// <summary>
        /// Whether the player may act. False from <see cref="Begin"/> until
        /// <see cref="DeathStep.ControlRestored"/>, which is the whole point of the sequence: AS3 calls
        /// <c>controlOff()</c> inside <c>die()</c> and only calls <c>controlOn()</c> at <c>t_die == 1</c>.
        /// </summary>
        public bool ControlLocked => Phase == DeathPhase.DeathDelay || Phase == DeathPhase.Respawn;

        /// <summary>
        /// Whether the world must be suspended. True for the game-over screen only — <b>not</b> for the
        /// endgame.
        ///
        /// <para><b>The oracle does not pause for either of them, and the reason is worth recording.</b>
        /// <c>World.showScene</c> sets <c>catPause = true</c> (<c>World.as:1569</c>), which reads like a
        /// pause and is not one: its only use is to block the S.A.T.S. key
        /// (<c>if (gg.ggControl &amp;&amp; … &amp;&amp; !this.catPause) this.sats.onoff()</c>,
        /// <c>World.as:1379</c>) because the visual scene would draw over it. The world's own pause is
        /// <c>allStat = pip.active || sats.active || stand.active || gui.guiPause ? 2 : 1</c>
        /// (<c>:1386</c>), and <c>catPause</c> is not in that list.</para>
        ///
        /// <para><b>So where does the game-over pause come from? The PipBuck.</b> The authored
        /// <c>gameover</c> block ends with <c>&lt;s act="pip" val="5" n="1"/&gt;</c>
        /// (<c>GameData.as:1704-1710</c>), which opens page 5 and makes <c>pip.active</c> true. This
        /// overlay replaces page 5, so it must take that pause itself or the world keeps running behind
        /// a screen the player cannot act in.</para>
        ///
        /// <para><b>And why the endgame must NOT pause.</b> The authored <c>endgame</c> block continues
        /// past the command — <c>wait</c>, <c>dialog dial_endgame</c>, <c>gotoland rbl n=2</c>
        /// (<c>GameData.as:1691-1703</c>) — and it is the real ending on the <c>grave</c> rooms. A paused
        /// world stops the runner, so <c>wait</c> would never resolve and the player would be left on a
        /// black screen with the epilogue unread. The pause is therefore scoped to the one screen whose
        /// oracle pause this port is standing in for.</para>
        /// </summary>
        public bool PauseRequested => Phase == DeathPhase.GameOver;

        /// <summary>True once the flow has reached a terminal phase and is waiting on the player.</summary>
        public bool IsTerminal => Phase == DeathPhase.GameOver || Phase == DeathPhase.Endgame;

        /// <summary>The context this flow is running with. For readbacks and tests.</summary>
        public DeathContext Context => _context;

        /// <summary>
        /// Start the death sequence — <c>UnitPlayer.die()</c>'s tail.
        ///
        /// <para><b>The hardcore and alicorn outcomes skip the delay entirely, as they do in the
        /// oracle.</b> <c>die()</c> sets <c>t_die = 300</c> only in its <c>else</c> branch; hardcore
        /// saves and shows a message instead, and the alicorn branch is reached <i>from</i> the delay
        /// (at frame 150), not at death. So the alicorn case still enters
        /// <see cref="DeathPhase.DeathDelay"/> here and only becomes
        /// <see cref="DeathPhase.GameOver"/> when the timer reaches the transition.</para>
        /// </summary>
        public void Begin(in DeathContext context)
        {
            _context = context;
            Outcome = EndgameRules.OutcomeFor(context);
            FadeRate = 0f;
            Ending = Outcome == DeathOutcome.GameOver
                ? EndingKind.Bad
                : EndgameRules.KindFor(context.Reputation, context.RepGood);

            if (Outcome == DeathOutcome.HardcoreDeath)
            {
                // No timer: the oracle never sets `t_die` on this branch, so nothing fades, nothing
                // resurrects and control never comes back. The overlay is the port's way of offering
                // the two exits AS3 gets from the title screen.
                FramesRemaining = 0;
                Phase = DeathPhase.GameOver;
                return;
            }

            FramesRemaining = DeathFrames;
            Phase = DeathPhase.DeathDelay;
        }

        /// <summary>
        /// Start the ending sequence from the <c>endgame</c> script command — <c>World.endgame(0)</c>.
        ///
        /// <para><b>No death delay, because the script does the fading itself.</b> The authored
        /// <c>endgame</c> block is <c>control off</c>, <c>dblack 1 t=5</c>, <c>black 1</c>,
        /// <c>endgame</c> (<c>GameData.as:1691-1703</c>) — by the time the command runs the screen is
        /// already black, so a second fade would be a second fade.</para>
        /// </summary>
        public void BeginEndgame(int reputation, int repGood)
        {
            _context = new DeathContext(false, false, DeathCause.Health, reputation, repGood, true);
            Outcome = DeathOutcome.GameOver;
            Ending = EndgameRules.KindFor(reputation, repGood);
            FramesRemaining = 0;
            FadeRate = 0f;
            Phase = DeathPhase.Endgame;
        }

        /// <summary>
        /// Start the game-over screen directly — the <c>gameover</c> script command
        /// (<c>World.endgame(1)</c>), which is what the alicorn death runs and what an author can fire
        /// from a room script.
        /// </summary>
        public void BeginGameOver()
        {
            _context = new DeathContext(false, false, DeathCause.Health, 0, 1, true);
            Outcome = DeathOutcome.GameOver;
            Ending = EndingKind.Bad;
            FramesRemaining = 0;
            FadeRate = 0f;
            Phase = DeathPhase.GameOver;
        }

        /// <summary>
        /// Advance one frame and report the one action this frame calls for.
        ///
        /// <para><b><paramref name="worldPaused"/> is a parameter, not a read.</b> In the oracle
        /// <c>ggDieStep</c> is inside <c>if (allStat == 1 &amp;&amp; !onPause)</c> (<c>World.as:1257</c>,
        /// <c>:1270-1273</c>), so opening the PipBuck in the five seconds between death and respawn
        /// <i>freezes the death timer</i> — close it again and the sequence resumes where it stopped.
        /// Reading the gate from inside the machine would make that a hidden dependency; taking it as an
        /// argument lets a fixture prove the freeze.</para>
        /// </summary>
        public DeathStep Tick(bool worldPaused = false)
        {
            if (Phase != DeathPhase.DeathDelay && Phase != DeathPhase.Respawn) return DeathStep.None;
            if (worldPaused) return DeathStep.None;

            // AS3 decrements FIRST and then tests (`--this.t_die; if(this.t_die == 200)`), so a timer
            // started at 300 first reads 299.
            FramesRemaining--;

            switch (FramesRemaining)
            {
                case FadeOutFrame:
                    FadeRate = FadeOutRate;
                    return DeathStep.FadeOut;

                case TransitionFrame:
                    if (Outcome == DeathOutcome.GameOver)
                    {
                        // `this.game.runScript("gameover"); this.t_die = 0;` — the script takes over and
                        // the timer stops, so nothing after this frame belongs to the death sequence.
                        FramesRemaining = 0;
                        FadeRate = 0f;
                        Phase = DeathPhase.GameOver;
                        Ending = EndingKind.Bad;
                        return DeathStep.OpenGameOver;
                    }

                    FadeRate = FadeInRate;
                    Phase = DeathPhase.Respawn;
                    return DeathStep.Checkpoint;

                case ResurrectFrame:
                    return DeathStep.Resurrect;

                case ControlFrame:
                    // `this.gg.controlOn();` (`World.as:1217-1220`) — the last frame of the sequence, and
                    // the one that ends it: the caller stops calling `ggDieStep` once `t_die` is spent, so
                    // the phase returns to Alive here rather than on a later zero-frame. There is
                    // deliberately no `case 0` arm — with `DeathFrames` at 300 and the four thresholds
                    // below it, a timer that reached 0 without passing 1 cannot exist, and a branch no
                    // input can reach is a mutation survivor rather than a guard.
                    //
                    // `FadeRate` is left at the fade-in value: AS3 never resets `cam.dblack` after the
                    // death sequence, it just saturates at a transparent alpha. Clearing it here would be
                    // an invention that a later reader could mistake for the oracle's behaviour.
                    FramesRemaining = 0;
                    Phase = DeathPhase.Alive;
                    return DeathStep.ControlRestored;

                default:
                    return DeathStep.None;
            }
        }

        /// <summary>
        /// Drop back to <see cref="DeathPhase.Alive"/> — a scene teardown, or a fixture's arrange.
        /// </summary>
        public void Reset()
        {
            Phase = DeathPhase.Alive;
            Outcome = DeathOutcome.CheckpointRespawn;
            FramesRemaining = 0;
            FadeRate = 0f;
            Ending = EndingKind.Normal;
            _context = DeathContext.Ordinary;
        }

        /// <summary>
        /// True when the current non-hardcore death evacuates the player to Base Camp
        /// (<c>sost == 3</c> → <c>game.baseId</c> = <c>"rbl"</c>, <c>World.as:1200-1204</c>) rather
        /// than respawning at the current land's checkpoint.
        /// </summary>
        public bool EvacuatesToBase =>
            Outcome == DeathOutcome.CheckpointRespawn && EndgameRules.EvacuatesToBase(_context.Cause);

        /// <summary>
        /// The localised text the overlay should draw for the current terminal phase — the paragraph for
        /// an ending, or the hardcore death message, with its table attached.
        /// </summary>
        public EndingTextRef Text
        {
            get
            {
                if (Phase == DeathPhase.GameOver && Outcome == DeathOutcome.HardcoreDeath)
                {
                    return EndgameRules.HardcoreRef(_context.Cause);
                }

                return EndgameRules.EndingRef(Phase == DeathPhase.GameOver ? EndingKind.Bad : Ending);
            }
        }

        /// <summary>The entry id alone, for a caller that already knows the table. See <see cref="Text"/>.</summary>
        public string EndingTextKey => Text.Key;

        /// <summary>The music cue the overlay should start, or <c>null</c>.</summary>
        public string MusicCue
        {
            get
            {
                if (Phase == DeathPhase.GameOver && Outcome == DeathOutcome.HardcoreDeath)
                {
                    return EndgameRules.HardcoreDeathMusic;
                }

                return Phase == DeathPhase.Endgame ? EndgameRules.MusicFor(Ending) : null;
            }
        }

        /// <summary>The <c>visualScene</c> id the ending would play, for the pluggable art seam.</summary>
        public string SceneId => EndgameRules.SceneFor(Phase == DeathPhase.GameOver ? EndingKind.Bad : Ending);

        public override string ToString()
        {
            return $"{Phase} ({Outcome}, {Ending}) t={FramesRemaining} fade={FadeRate:0.##}";
        }
    }

    /// <summary>
    /// The seam the five <c>visualScene</c> timelines will plug into.
    ///
    /// <para><b>Why an interface with a no-op default rather than a comment.</b> The oracle's ending is
    /// a <c>vscene</c> frame sequence: <c>showScene("endgame")</c> does <c>vscene.gotoAndStop(sc)</c>
    /// then <c>vscene.sc.gotoAndPlay(n)</c>, and the text is written into <c>vscene.sc.txt</c>
    /// (<c>World.as:1565-1630</c>). None of those five SWF timelines exist in the port yet. The state
    /// machine must not be rewritten when they land, so it talks to this interface, and the port's
    /// current implementation reports "no timeline" once — which is the difference between "the ending
    /// art is missing" and "the ending is broken".</para>
    /// </summary>
    public interface IEndgameScenePlayer
    {
        /// <summary>AS3 <c>World.showScene(sc, n)</c> — play timeline <paramref name="sceneId"/>.</summary>
        void ShowScene(string sceneId, int startFrame);

        /// <summary>AS3 <c>World.unshowScene()</c> — stop it and give the screen back.</summary>
        void UnshowScene();
    }
}
