namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>Which stretch of the <c>vismtrap</c> timeline the bear trap is currently in.</summary>
    public enum BearTrapVisualPhase
    {
        /// <summary>Armed and resting on Flash frame 1 (the open jaws).</summary>
        Armed,

        /// <summary><c>gotoAndPlay(1)</c> running: frames 1 → 4, stopping on frame 4.</summary>
        Closing,

        /// <summary>Sprung and resting on Flash frame 4 (the closed jaws).</summary>
        Closed,

        /// <summary><c>gotoAndPlay(5)</c> running: frames 5 → 20, looping to frame 1 and stopping.</summary>
        Opening,
    }

    /// <summary>A playhead position on the <c>vismtrap</c> MovieClip timeline.</summary>
    public readonly struct BearTrapVisualState
    {
        public BearTrapVisualState(BearTrapVisualPhase phase, int frameIndex)
        {
            Phase = phase;
            FrameIndex = frameIndex;
        }

        public BearTrapVisualPhase Phase { get; }

        /// <summary>0-based index into <c>UnitDefinition.spriteSheet</c> (0 = Flash frame 1).</summary>
        public int FrameIndex { get; }

        public override string ToString() => $"{Phase}@{FrameIndex}";
    }

    /// <summary>
    /// The <c>vismtrap</c> timeline, transcribed from the AS3 oracle:
    ///
    /// <code>
    /// // vismtrap.as
    /// addFrameScript(0, this.frame1, 3, this.frame4); // 0-based: frame 1 stop(), frame 4 stop()
    /// // UnitTrap.as
    /// vis.gotoAndStop(1);  // constructor — armed, open jaws
    /// vis.gotoAndPlay(1);  // klac() — spring / disarm, closing jaws
    /// vis.gotoAndPlay(5);  // disarm() from aiState 2 — re-arm, opening jaws
    /// </code>
    ///
    /// <para><b>Frame mapping.</b> Flash frames are 1-based and the importer stores the 20 exported
    /// frames <c>f001..f020</c> in order, so Flash frame <i>n</i> is <c>spriteSheet[n - 1]</c>:</para>
    /// <list type="bullet">
    /// <item><description>Flash frame 1 (index 0) — open/armed, stopped by <c>frame1()</c>.</description></item>
    /// <item><description>Flash frame 4 (index 3) — closed/sprung, stopped by <c>frame4()</c>;
    /// <c>gotoAndPlay(1)</c> runs 1 → 2 → 3 → 4 and halts there.</description></item>
    /// <item><description>Flash frame 5 (index 4) — first frame of the re-open; <c>gotoAndPlay(5)</c>
    /// runs 5 → … → 20, then loops back to frame 1 where <c>frame1()</c> stops it.</description></item>
    /// </list>
    ///
    /// <para>The font is pure and engine-free so the frame arithmetic can be pinned by unit tests
    /// without a scene; <see cref="BearTrapModule"/> owns the state and steps it once per 30 Hz sim
    /// tick.</para>
    /// </summary>
    public static class BearTrapVisualTimeline
    {
        /// <summary>Total frames exported from the <c>vismtrap</c> symbol (<c>f001..f020</c>).</summary>
        public const int FrameCount = 20;

        /// <summary>Flash frame 1 — the open/armed pose.</summary>
        public const int ArmedFrameIndex = 0;

        /// <summary><c>gotoAndPlay(1)</c> starts on Flash frame 1 (index 0).</summary>
        public const int ClosingStartFrameIndex = 0;

        /// <summary>Flash frame 4 — the closed/sprung pose where <c>frame4()</c> stops.</summary>
        public const int ClosedFrameIndex = 3;

        /// <summary><c>gotoAndPlay(5)</c> starts on Flash frame 5 (index 4).</summary>
        public const int OpeningStartFrameIndex = 4;

        /// <summary>The spawn state: <c>vis.gotoAndStop(1)</c>.</summary>
        public static BearTrapVisualState Initial =>
            new BearTrapVisualState(BearTrapVisualPhase.Armed, ArmedFrameIndex);

        /// <summary><c>UnitTrap.klac()</c> / <c>disarm()</c> while armed: <c>vis.gotoAndPlay(1)</c>.</summary>
        public static BearTrapVisualState PlayClosing(BearTrapVisualState state) =>
            new BearTrapVisualState(BearTrapVisualPhase.Closing, ClosingStartFrameIndex);

        /// <summary><c>UnitTrap.disarm()</c> while sprung: <c>vis.gotoAndPlay(5)</c>.</summary>
        public static BearTrapVisualState PlayOpening(BearTrapVisualState state) =>
            new BearTrapVisualState(BearTrapVisualPhase.Opening, OpeningStartFrameIndex);

        /// <summary>True while a playhead is running (not resting on a stopped frame).</summary>
        public static bool IsPlaying(BearTrapVisualState state) =>
            state.Phase == BearTrapVisualPhase.Closing || state.Phase == BearTrapVisualPhase.Opening;

        /// <summary>
        /// Advance one Flash display frame (30 Hz): a closing clip stops on frame 4, an opening clip
        /// wraps past frame 20 to frame 1 and stops there. A resting clip stays where it is.
        /// </summary>
        public static BearTrapVisualState Advance(BearTrapVisualState state)
        {
            switch (state.Phase)
            {
                case BearTrapVisualPhase.Closing:
                    int nextClosing = state.FrameIndex + 1;
                    return nextClosing >= ClosedFrameIndex
                        ? new BearTrapVisualState(BearTrapVisualPhase.Closed, ClosedFrameIndex)
                        : new BearTrapVisualState(BearTrapVisualPhase.Closing, nextClosing);

                case BearTrapVisualPhase.Opening:
                    int nextOpening = state.FrameIndex + 1;
                    return nextOpening >= FrameCount
                        ? new BearTrapVisualState(BearTrapVisualPhase.Armed, ArmedFrameIndex)
                        : new BearTrapVisualState(BearTrapVisualPhase.Opening, nextOpening);

                default:
                    return state;
            }
        }
    }
}
