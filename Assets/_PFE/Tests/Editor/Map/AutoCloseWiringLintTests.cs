using System;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Map
{
    /// <summary>
    /// Pins the <b>wiring</b> of the <c>autoclose</c> countdown — the four links between
    /// <see cref="PFE.Systems.Map.Actions.AutoCloseRule"/> and the room step, and the two sites the
    /// oracle arms it from.
    ///
    /// <para><b>Why a lint rather than a behavioural test.</b> The rule itself is covered behaviourally
    /// in <c>AutoCloseRuleTests</c>, and that fixture cannot see the thing most likely to be wrong: that
    /// anything calls it. Every participant here is a <c>MonoBehaviour</c> or a room instance —
    /// <c>RoomVisualController</c>, <c>RoomInstance</c> — and arranging them outside the editor throws
    /// <c>SecurityException: ECall methods must be packaged into a system module</c> before reaching an
    /// assertion. A rule that is perfect and never invoked is exactly the state this feature was in
    /// before: <c>autoclose</c> parsed, reported, and ignored.</para>
    ///
    /// <para><b>The four links.</b></para>
    /// <list type="number">
    /// <item><description><c>RoomInstance.Update</c> advances the counter — the port's one 30 Hz step
    /// (<c>Interact.step</c>, <c>:630-637</c>). Driving it from a rendered frame would make a 210-frame
    /// window 3.5 s at 60 fps.</description></item>
    /// <item><description><c>RoomVisualController.Initialize</c> binds the fire slot, and clears the
    /// previous room's — an unbound slot is a null conditional that silently never closes a
    /// button.</description></item>
    /// <item><description>the binder is <b>host-authoritative</b>: the close re-enters the object's
    /// <c>allAct</c>, so a client running it would apply a scripted effect twice.</description></item>
    /// <item><description>the countdown is armed at the oracle's two sites and <b>not</b> at
    /// <c>swap</c>, which toggles without arming (<c>:1759-1763</c>).</description></item>
    /// </list>
    /// </summary>
    [TestFixture]
    public sealed class AutoCloseWiringLintTests
    {
        private const string RulePath = "Systems/Map/Actions/AutoCloseRule.cs";
        private const string VerbPath = "Systems/Map/Actions/ObjectVerbCommand.cs";
        private const string RoomPath = "Systems/Map/RoomInstance.cs";
        private const string VisualPath = "Systems/Map/Rendering/RoomVisualController.cs";

        /// <summary>
        /// Comment-free source that <b>keeps its string literals</b> — required for the two
        /// <c>case "open":</c> / <c>case "swap":</c> labels this fixture scopes to. Same helper, same
        /// reason, as <c>ProbRoomWiringLintTests.ReadKeepingStrings</c>: <see cref="SourceLint.ReadStripped"/>
        /// blanks literals, so a dispatch label arrives as <c>case  :</c> and the scope cannot be found.
        /// </summary>
        private static string ReadKeepingStrings(string relativePath)
        {
            string fullPath = System.IO.Path.Combine(
                SourceLint.ProjectRoot(), "Assets", "_PFE",
                relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));

            Assert.IsTrue(System.IO.File.Exists(fullPath),
                "Lint target missing: " + fullPath + ". If the file moved, this fixture must be updated " +
                "rather than left to fail as a missing-path error that reads like a broken lint.");

            string text = SourceLint.StripCommentsKeepStrings(System.IO.File.ReadAllText(fullPath));

            Assert.That(text, Does.Not.Contain("///"), "the comment stripper did not strip");

            return text;
        }

        /// <summary>
        /// One <c>case</c> block, sliced from its label to the <b>next</b> label.
        ///
        /// <para><b>Not <see cref="SourceLint.MethodBody"/>.</b> A bare <c>case</c> label has no braces,
        /// so <c>MethodBody</c> finds the first <c>{</c> anywhere below it — here that is the sibling
        /// <c>case "dam":</c>'s <c>if (IsExplosive(obj)) {</c> — and returns the wrong block. The
        /// assertion then reads as "the call was deleted" on a file where it is present, which is the
        /// most expensive kind of red: it looks like a real regression.</para>
        /// </summary>
        private static string CaseBlock(string source, string label)
        {
            int at = source.IndexOf(label, StringComparison.Ordinal);
            Assert.That(at, Is.GreaterThanOrEqualTo(0),
                "Lint target case not found: " + label + ". A rename must update this fixture.");

            int next = source.IndexOf("case \"", at + label.Length, StringComparison.Ordinal);
            return next > at ? source.Substring(at, next - at) : source.Substring(at);
        }

        /// <summary>
        /// Link 1: the countdown is advanced by the room's own step, once per tick, and only fires the
        /// slot — it does not decide anything.
        /// </summary>
        [Test]
        public void TheCountdown_IsDrivenFromTheRoomStep()
        {
            string rule = SourceLint.ReadStripped(RulePath);
            string room = SourceLint.ReadStripped(RoomPath);

            // ── Positive controls on the three names this link joins. ────────────────────────────────
            Assert.That(rule, Does.Contain("public static bool Step(ref int ticks)"),
                "AutoCloseRule no longer exposes Step(ref int) — re-point this link.");
            Assert.That(room, Does.Contain("public Action<RoomInstance, ObjectInstance> AutoCloseHook"),
                "RoomInstance no longer declares AutoCloseHook, so the countdown has nowhere to fire.");
            Assert.That(room, Does.Contain("private void StepAutoClose(ObjectInstance obj)"),
                "RoomInstance no longer has StepAutoClose — re-point this link.");

            // ── The room's step reaches it, inside the object loop and AFTER the object's own tick. ──
            // AS3's Interact.step runs the object's own work first (act / move / area) and the countdown
            // last (:630-637), so the object has already ticked when its window advances.
            string update = SourceLint.MethodBody(room, "public void Update(float deltaTime)");

            int objTick = update.IndexOf("obj.Update()", StringComparison.Ordinal);
            int autoClose = update.IndexOf("StepAutoClose(obj)", StringComparison.Ordinal);

            Assert.That(objTick, Is.GreaterThanOrEqualTo(0),
                "RoomInstance.Update no longer ticks its objects — re-point this link.");
            Assert.That(autoClose, Is.GreaterThanOrEqualTo(0),
                "RoomInstance.Update no longer calls StepAutoClose, so t_autoClose never decrements and " +
                "every autoclosing button stays open for ever — the state this feature exists to remove.");
            Assert.That(objTick, Is.LessThan(autoClose),
                "The autoclose countdown advances BEFORE the object's own tick. AS3 runs it last in " +
                "Interact.step (:630-637).");

            // ── The body steps the rule, then fires. ─────────────────────────────────────────────────
            string body = SourceLint.MethodBody(room, "private void StepAutoClose(ObjectInstance obj)");

            int step = body.IndexOf("AutoCloseRule.Step(ref obj.runtimeState.autoCloseTicks)",
                StringComparison.Ordinal);
            int fire = body.IndexOf("AutoCloseHook?.Invoke(this, obj)", StringComparison.Ordinal);

            Assert.That(step, Is.GreaterThanOrEqualTo(0),
                "StepAutoClose does not advance the counter through AutoCloseRule.Step, so the rule is " +
                "tested and never used.");
            Assert.That(fire, Is.GreaterThanOrEqualTo(0),
                "StepAutoClose never fires AutoCloseHook, so the countdown reaches 1 and nothing closes.");
            Assert.That(step, Is.LessThan(fire),
                "StepAutoClose fires BEFORE it steps, so the close would be one tick early and would run " +
                "on the tick the button was armed.");
        }

        /// <summary>
        /// Link 2: the controller binds the slot — and unbinds the previous room's first, and never
        /// drives it from a rendered frame.
        /// </summary>
        [Test]
        public void TheHook_IsBoundByTheController()
        {
            string visual = SourceLint.ReadStripped(VisualPath);

            Assert.That(visual, Does.Contain("private void StepAutoClose(RoomInstance room, ObjectInstance obj)"),
                "RoomVisualController no longer has StepAutoClose — re-point this link.");

            string initialize = SourceLint.MethodBody(visual, "public void Initialize(RoomInstance room)");

            int clear = initialize.IndexOf("roomInstance.AutoCloseHook = null", StringComparison.Ordinal);
            int bind = initialize.IndexOf("roomInstance.AutoCloseHook = StepAutoClose", StringComparison.Ordinal);

            Assert.That(clear, Is.GreaterThanOrEqualTo(0),
                "Initialize no longer clears the previous room's AutoCloseHook, so a room parked as a " +
                "background simulation keeps firing into the controller that now presents another room.");
            Assert.That(bind, Is.GreaterThanOrEqualTo(0),
                "Initialize never binds AutoCloseHook. The field stays null for the life of the room, " +
                "`?.Invoke` does nothing, and every assertion in AutoCloseRuleTests passes while no " +
                "button ever springs back.");
            Assert.That(clear, Is.LessThan(bind),
                "Initialize binds before it clears, so the clear wipes the binding it just made.");

            // The rendered-frame trap: LateUpdate runs once per RENDERED frame, and t_autoClose is a
            // frame count at 30 fps. Nothing else in this fixture can see that mistake.
            string late = SourceLint.MethodBody(visual, "private void LateUpdate()");
            Assert.That(late, Does.Not.Contain("StepAutoClose"),
                "The autoclose countdown is driven from LateUpdate, which runs once per RENDERED frame. " +
                "A 210-frame window would then be 3.5 s at 60 fps and 1.75 s at 120, and buttons2's " +
                "puzzle would change shape with the player's refresh rate.");
        }

        /// <summary>
        /// Link 3: the close is a <b>host</b> decision, and it is the <c>close</c> verb — not a direct
        /// write to <c>runtimeState.isOpen</c>.
        /// </summary>
        [Test]
        public void TheClose_IsHostAuthoritative_AndRunsTheVerb()
        {
            string visual = SourceLint.ReadStripped(VisualPath);

            string body = SourceLint.MethodBody(
                visual, "private void StepAutoClose(RoomInstance room, ObjectInstance obj)");

            int gate = body.IndexOf("SimPeerRole.Client", StringComparison.Ordinal);
            int verb = body.IndexOf("RunOn(room, obj, ", StringComparison.Ordinal);

            Assert.That(gate, Is.GreaterThanOrEqualTo(0),
                "StepAutoClose no longer gates on SimPeerRole.Client. `command(\"close\")` re-enters the " +
                "object's allAct (Interact.as:1739-1741), so a client running it applies a scripted " +
                "effect locally AND again when the host's result replicates.");
            Assert.That(verb, Is.GreaterThanOrEqualTo(0),
                "StepAutoClose never runs the `close` verb, so the countdown expires and the object stays " +
                "open.");
            Assert.That(gate, Is.LessThan(verb),
                "The authority gate sits AFTER the verb, so it guards nothing — the close has already run.");

            // The verb, not a field write: `command("close")` also clears `open` and re-enters allAct.
            Assert.That(body, Does.Not.Contain("runtimeState.isOpen = false"),
                "StepAutoClose writes runtimeState.isOpen directly instead of running `command(\"close\")`. " +
                "That skips setAct's saveOpen rule and the object's allAct re-entry, so a button whose " +
                "`allact` re-arms something would close its lamp and leave the room as it was.");
        }

        /// <summary>
        /// Link 4: armed at the oracle's two sites, <b>not</b> at <c>swap</c>, and <c>savedOpen</c> is
        /// written before the live state.
        /// </summary>
        [Test]
        public void TheCountdown_IsArmedAtTheOraclesTwoSites()
        {
            string verbs = ReadKeepingStrings(VerbPath);

            // `command("open")` — Interact.as:1722-1732, arm between setAct and the allAct re-entry.
            string open = CaseBlock(verbs, "case \"open\":");
            int setOpen = open.IndexOf("SetOpen(room, obj, true)", StringComparison.Ordinal);
            int armOpen = open.IndexOf("ArmAutoClose(obj, true)", StringComparison.Ordinal);

            Assert.That(setOpen, Is.GreaterThanOrEqualTo(0), "The `open` verb no longer sets the state.");
            Assert.That(armOpen, Is.GreaterThanOrEqualTo(0),
                "`command(\"open\")` no longer arms the countdown, so a button opened by a script or a " +
                "terminal stays open — Interact.as:1723.");
            Assert.That(setOpen, Is.LessThan(armOpen),
                "The countdown is armed before the state is set, which is not the oracle's order " +
                "(:1722-1723) and would arm a button that then failed to open.");

            // actOsn's toggle — Interact.as:1306-1310, the site a shot or a hand press takes.
            string dam = CaseBlock(verbs, "case \"dam\":");
            Assert.That(dam, Does.Contain("ArmAutoClose(obj, opening)"),
                "The actOsn toggle no longer arms the countdown. That is the ONLY site a shot or a hand " +
                "press reaches, so buttons2 / buttons5 / buttons6 / buttons7 would open their buttons " +
                "and never spring them back — the rooms are walkable again.");

            // `swap` toggles WITHOUT arming (:1759-1763). This is a negative a positive cannot express:
            // a blanket "arm on every open" would make every platform button self-close.
            string swap = CaseBlock(verbs, "case \"swap\":");
            Assert.That(swap, Does.Not.Contain("ArmAutoClose"),
                "`swap` arms the autoclose countdown. AS3's swap branch (:1759-1763) only toggles " +
                "`open` and calls setAct — arming here would make every `swap`-driven door and platform " +
                "spring back on its own.");

            // setAct's saveOpen rule, and its order: BEFORE the live state (:846-849).
            string setOpenBody = SourceLint.MethodBody(
                verbs, "private void SetOpen(RoomInstance room, ObjectInstance obj, bool open)");

            int saved = setOpenBody.IndexOf("WriteSavedOpen(obj, open)", StringComparison.Ordinal);
            int live = setOpenBody.IndexOf("obj.runtimeState.isOpen = open", StringComparison.Ordinal);

            Assert.That(saved, Is.GreaterThanOrEqualTo(0),
                "SetOpen no longer writes savedOpen, so an autoclosing button that is open when the " +
                "player saves reloads open with the window spent — buttons2 is solved by saving.");
            Assert.That(live, Is.GreaterThanOrEqualTo(0), "SetOpen no longer writes the live open state.");
            Assert.That(saved, Is.LessThan(live),
                "SetOpen writes savedOpen AFTER the live state. Interact.as:846-849 puts the saveOpen " +
                "rule first, and the order is what keeps the two from reading each other.");
        }
    }
}
