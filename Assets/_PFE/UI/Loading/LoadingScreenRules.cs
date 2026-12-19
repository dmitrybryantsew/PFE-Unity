using System;
using PFE.UI.PipBuck;

namespace PFE.UI.Loading
{
    /// <summary>
    /// Which visual branch of the Oracle's <c>visualWait</c> (<c>DefineSprite 550</c>) is active.
    ///
    /// <para>In <c>World.setLoadScreen(param1)</c> (<c>World.as:1505-1540</c>), negative values show
    /// a centered random frame from the 95-frame <c>vskill</c> sprite plus the localized
    /// <c>gui/loading</c> caption, whereas <c>param1 == 0</c> shows the Canterlot story-card backdrop
    /// with the localized <c>gui/story</c> prologue and a click-to-continue prompt.</para>
    /// </summary>
    public enum LoadingScreenMode
    {
        /// <summary>Centered random skill/perk icon (1..95) + localized "Loading..." caption.</summary>
        SkillIcon = 0,

        /// <summary>New-game Canterlot story illustration + italic prologue + blinking LMB prompt.</summary>
        StoryCard = 1
    }

    /// <summary>
    /// Port of AS3 <c>World.clickReq</c> (<c>World.as:340</c>, <c>Ctr.as:540-566</c>).
    /// </summary>
    public enum LoadingClickState
    {
        /// <summary>No click required (skill-icon loading screen or dismissed).</summary>
        None = 0,

        /// <summary>Waiting for a single left-click on the stage before revealing gameplay.</summary>
        WaitingForClick = 1,

        /// <summary>Click received and consumed; ready to dismiss and fade into gameplay.</summary>
        Clicked = 2
    }

    /// <summary>
    /// Pure layout constants and decision rules ported from <c>DLC/pfeUI.swf</c> (v1.0.4):
    /// <c>World.as:1505-1562</c>, <c>MainMenu.as:146-182, 804-844</c>, <c>Camera.as:291-308</c>,
    /// and SWF character definitions <c>541</c> (<c>vskill</c>), <c>542/543/545/548/549</c>
    /// (<c>story</c>), <c>550</c> (<c>visualWait</c>), and <c>567</c> (<c>visBlack</c>).
    ///
    /// <para><b>Unity-free on purpose.</b> Keeping the rules and coordinates pure lets EditMode tests
    /// verify every branch (story-card gating, anti-repeat icon selection, blink cadence, story text
    /// formatting, automated-boot bypass) without booting a scene.</para>
    /// </summary>
    public static class LoadingScreenRules
    {
        // ── Stage reference (pfeUI.swf displayRect) ───────────────────────────

        public const float StageWidth = 1280f;
        public const float StageHeight = 800f;

        // ── Skill-icon mode (DefineSprite 550, setLoadScreen(-1)) ─────────────

        /// <summary>Total frames in <c>pfe_fla.vskill_1552</c> (16 skills + 79 perks).</summary>
        public const int SkillIconCount = 95;

        /// <summary>Rendered union-bounds width of <c>DefineSprite 541</c> (<c>X = -37..217</c> px).</summary>
        public const float SkillSpriteWidth = 254f;

        /// <summary>Rendered union-bounds height of <c>DefineSprite 541</c> (<c>Y = 0..200</c> px).</summary>
        public const float SkillSpriteHeight = 200f;

        /// <summary>
        /// Center X of the 254×200 <c>vskill</c> canvas relative to stage center.
        /// Flash places <c>skill</c> at <c>x = -99.65</c> and its union bounds start at <c>-37</c>,
        /// spanning <c>-136.65 .. +117.35</c> whose midpoint is <c>-9.65</c> (which puts the
        /// standard 200×200 icon body at <c>+0.35</c> — centered horizontally).
        /// </summary>
        public const float SkillCanvasCenterX = -9.65f;

        /// <summary>
        /// Center Y (Unity Y-up) of the 254×200 <c>vskill</c> canvas relative to stage center.
        /// Flash places <c>skill</c> at <c>y = -109.65 .. +90.35</c> (midpoint <c>-9.65</c> Y-down
        /// = <c>+9.65</c> Y-up).
        /// </summary>
        public const float SkillCanvasCenterY = 9.65f;

        /// <summary>
        /// Center Y (Unity Y-up) of <c>vwait.progres</c> (<c>EditText 350</c>) relative to stage center.
        /// Flash box spans <c>y = 98.6 .. 134.3</c> Y-down (midpoint <c>+116.45</c> Y-down = <c>-116.45</c> Y-up).
        /// </summary>
        public const float ProgressTextCenterY = -116.45f;

        public const int ProgressFontSize = 28;

        /// <summary>Wider than the SWF's 222px box so longer localisations (e.g. Ukrainian) never clip.</summary>
        public const float ProgressTextWidth = 640f;
        public const float ProgressTextHeight = 48f;

        /// <summary><c>EditText 350</c> and <c>EditText 545</c> text colour.</summary>
        public const string TextColorHex = "#00FF99";

        /// <summary><c>GLOWFILTER</c> colour on <c>vwait.skill</c> and <c>vwait.progres</c>.</summary>
        public const string GlowColorHex = "#33CC66";

        // ── Story-card mode (DefineSprite 549, setLoadScreen(0)) ──────────────

        /// <summary>Original JPEG/PNG dimensions of bitmap 542 (anchored at stage top-left <c>(0, 0)</c>).</summary>
        public const float StoryBackgroundWidth = 1350f;
        public const float StoryBackgroundHeight = 900f;

        /// <summary>Top-left offset (Flash Y-down px) of <c>story.txt</c> (<c>EditText 545</c>).</summary>
        public const float StoryTextLeft = 56f;
        public const float StoryTextTop = 46.95f;
        public const float StoryTextWidth = 426.9f;
        public const float StoryTextHeight = 587f;
        public const int StoryTextFontSize = 14;

        /// <summary>Top-left offset (Flash Y-down px) of <c>story.lmb</c> (<c>DefineSprite 548</c>).</summary>
        public const float ClickPromptLeft = 54.4f;
        public const float ClickPromptTop = 574.35f;

        /// <summary>Placement scale of <c>story.lmb</c> in <c>DefineSprite 549</c>.</summary>
        public const float ClickPromptScale = 1.7128296f;

        /// <summary>Exported PNG size of shapes 546/547 is 19×14 px; scaled ≈ 32.54×23.98 px.</summary>
        public const float ClickPromptWidth = 19f * ClickPromptScale;
        public const float ClickPromptHeight = 14f * ClickPromptScale;

        /// <summary>
        /// <c>DefineSprite 548</c> loops 30 frames at 30 Hz: frames 1–15 filled (shape 546),
        /// frames 16–30 outline-only (shape 547) → 0.5 s per half-cycle.
        /// </summary>
        public const float ClickPromptHalfPeriodSeconds = 0.5f;

        // ── Timings (30 Hz logic parity) ──────────────────────────────────────

        /// <summary>
        /// Post-load black fade-in (<c>Camera.calc</c>: <c>dblack = -10</c> → <c>-0.1/tick</c>, 10 ticks @ 30 Hz).
        /// </summary>
        public const float PostLoadBlackFadeSeconds = 10f / 30f;

        /// <summary>Fade-to-black before showing the skill loading icon during an in-game land transition.</summary>
        public const float LandTransitionFadeOutSeconds = 0.22f;

        /// <summary>
        /// Minimum time the skill icon stays visible on fast transitions (AS3 <c>t_exit 20→16</c> = 4 ticks @ 30 Hz ≈ 0.133 s)
        /// so the player sees the icon rather than a 1-frame flash.
        /// </summary>
        public const float MinSkillDisplaySeconds = 4f / 30f;

        /// <summary>Safety cap when waiting for a gameplay scene's boot room to finish building.</summary>
        public const float WorldReadyTimeoutSeconds = 20f;

        // ── Localization keys & fallbacks ─────────────────────────────────────

        public const string LoadingTextKey = "loading";
        public const string StoryTextKey = "story";
        public const string DefaultLoadingCaption = "Loading...";

        public const string FallbackEnglishStory =
            "Once upon a time, in the magical land of Equestria...\n" +
            "...There came a time when the ideals of friendship gave way to envy, selfishness, greed and cruelty. " +
            "In the Great War between the nations, started over natural resources, there were no winners. " +
            "A magical spark struck by pony hooves quickly raged out of control and turned into flames that engulfed whole continents. " +
            "Dragon fire and black magic, turned into destructive weapons, almost ended all life on the planet. " +
            "Soil, water and air became poisoned from radiation, cities were destroyed, civilizations collapsed. " +
            "Both ponies and their enemies were almost wiped off the face of the earth. " +
            "Apocalypse, predicted by insane prophets, whom almost no one believed until the last day, finally has come...\n" +
            "... But it was not the end yet. Many ponies survived, some - hiding in the huge underground shelters-stables, " +
            "others - somehow adapting to new conditions. Apocalypse was just a prologue for another bloody chapter of pony history. " +
            "On the scorched and poisoned Wasteland, violence and cruelty became not just permissible - now they were means of survival...\n" +
            "... Since that day, the last day of the former Equestria, about two hundred years have passed...";

        /// <summary>
        /// Decides whether entering a scene should display the New Game intro story card
        /// (<c>World.setLoadScreen(0)</c>) rather than the random skill icon (<c>setLoadScreen(-1)</c>).
        ///
        /// <para>Matches AS3 <c>MainMenu.mainStep</c> (<c>MainMenu.as:815-817</c>): shown only when
        /// starting a New Game with "Skip training" unchecked, and safely bypassed in multiplayer or
        /// automated/headless launches so neither LAN peers nor test harnesses block waiting for a click.</para>
        /// </summary>
        public static bool ShouldShowIntroStoryCard(
            bool isGameScene,
            bool hasPendingNewGame,
            bool skipTraining,
            bool isMultiplayerLaunch,
            bool isAutomatedOrBatch)
        {
            return isGameScene
                && hasPendingNewGame
                && !skipTraining
                && !isMultiplayerLaunch
                && !isAutomatedOrBatch;
        }

        /// <summary>
        /// Resolves the <see cref="LoadingScreenMode"/> for a scene transition.
        /// </summary>
        public static LoadingScreenMode ResolveSceneLoadMode(
            bool isGameScene,
            bool hasPendingNewGame,
            bool skipTraining,
            bool isMultiplayerLaunch,
            bool isAutomatedOrBatch)
        {
            return ShouldShowIntroStoryCard(
                isGameScene, hasPendingNewGame, skipTraining, isMultiplayerLaunch, isAutomatedOrBatch)
                ? LoadingScreenMode.StoryCard
                : LoadingScreenMode.SkillIcon;
        }

        /// <summary>
        /// Picks a random icon index in <c>[0, count)</c>, avoiding an immediate repeat of
        /// <paramref name="previousIndex"/> when more than one icon exists.
        /// </summary>
        public static int PickRandomIconIndex(int count, int previousIndex, Func<int, int> nextIntExclusive)
        {
            if (count <= 0) return -1;
            if (count == 1) return 0;
            if (nextIntExclusive == null) throw new ArgumentNullException(nameof(nextIntExclusive));

            if (previousIndex >= 0 && previousIndex < count)
            {
                int draw = nextIntExclusive(count - 1);
                if (draw < 0) draw = 0;
                if (draw >= count - 1) draw = count - 2;
                return draw >= previousIndex ? draw + 1 : draw;
            }

            int index = nextIntExclusive(count);
            if (index < 0) return 0;
            if (index >= count) return count - 1;
            return index;
        }

        /// <summary>
        /// Returns <c>true</c> during the filled half of the 30-frame click-prompt blink cycle
        /// (frames 1–15 filled, frames 16–30 outline-only).
        /// </summary>
        public static bool IsClickPromptFilled(float elapsedSeconds)
        {
            if (elapsedSeconds < 0f) return true;
            float period = ClickPromptHalfPeriodSeconds * 2f;
            return (elapsedSeconds % period) < ClickPromptHalfPeriodSeconds;
        }

        /// <summary>
        /// Resolves the localized loading caption (<c>&lt;gui id="loading"&gt;</c>), falling back to
        /// <see cref="DefaultLoadingCaption"/> when the table is missing or empty.
        /// </summary>
        public static string ResolveLoadingCaption(PipTextTable table)
        {
            string value = table?.TextInTable("gui", LoadingTextKey);
            return string.IsNullOrWhiteSpace(value) ? DefaultLoadingCaption : value.Trim();
        }

        /// <summary>
        /// Resolves and formats the localized New Game story prologue (<c>&lt;gui id="story"&gt;</c>)
        /// as italic rich text, matching AS3 <c>"&lt;i&gt;" + Res.guiText("story") + "&lt;/i&gt;"</c>.
        /// </summary>
        public static string ResolveFormattedStoryText(PipTextTable table)
        {
            string raw = table?.TextInTable("gui", StoryTextKey);
            if (string.IsNullOrWhiteSpace(raw)) raw = FallbackEnglishStory;
            return FormatStoryText(raw);
        }

        /// <summary>
        /// Normalizes line endings and wraps the story body in <c>&lt;i&gt;...&lt;/i&gt;</c> for Unity UI rich text.
        /// </summary>
        public static string FormatStoryText(string rawStory)
        {
            if (string.IsNullOrWhiteSpace(rawStory)) return string.Empty;

            string normalized = rawStory
                .Replace("\r\n", "\n")
                .Replace('\r', '\n')
                .Replace("[br]", "\n")
                .Trim();

            return "<i>" + normalized + "</i>";
        }

        /// <summary>
        /// Checks command-line arguments for automated harness flags (<c>-pfe-autostart</c>,
        /// <c>-pfe-perf-scenario</c>, <c>-pfe-scenario</c>) that must never stall on a click prompt.
        /// </summary>
        public static bool HasAutomatedBootArg(string[] args)
        {
            if (args == null) return false;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.IsNullOrEmpty(arg)) continue;

                if (string.Equals(arg, "-pfe-autostart", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(arg, "-pfe-perf-scenario", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(arg, "-pfe-scenario", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
