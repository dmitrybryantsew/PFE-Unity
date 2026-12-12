using System.Globalization;

namespace PFE.Systems.Map.Actions
{
    /// <summary>
    /// AS3 <c>Interact.autoClose</c> / <c>t_autoClose</c> — the countdown that springs a button or a
    /// door back to its resting state (<c>serv/Interact.as:158-160</c>, <c>:630-637</c>).
    ///
    /// <para><b>Why this is the puzzle in four challenge rooms, not a cosmetic timer.</b> In
    /// <c>rooms_prob/buttons2</c> the exit is a <c>knop2</c> with <c>autoclose="210"</c>: two side
    /// buttons must be pressed <i>at the same time</i>, and the 210-frame window is what makes
    /// "simultaneously" mean something. <c>buttons5</c> (90), <c>buttons6</c> (120) and <c>buttons7</c>
    /// (200) are the same mechanic with different windows. A port that opens the button and leaves it
    /// open does not merely look wrong — every one of those rooms is solvable by walking, so the
    /// restriction the room exists to impose is gone.</para>
    ///
    /// <para><b>Frames, not seconds.</b> <c>t_autoClose</c> is decremented once per <c>Interact.step</c>,
    /// i.e. once per AS3 frame at 30 fps. The port's one 30 Hz step is
    /// <c>RoomInstance.Update(float)</c>, so the counter is advanced there and never from a rendered
    /// frame — the same rule the prob wave timer takes, and for the same reason: on a 144 Hz display a
    /// rendered-frame countdown would give a 210-frame window a third of its length.</para>
    ///
    /// <para><b>The counter is transient and the open state is not.</b> <c>Interact.save</c> writes
    /// <c>param1.open = this.saveOpen</c> (<c>:605</c>) and <b>not</b> <c>t_autoClose</c>
    /// (<c>:601-610</c>), and <c>saveOpen</c> is only ever written when <c>autoClose == 0</c>
    /// (<c>:847-849</c>). So a save taken while an autoclosing button is held down reloads with the
    /// button <i>closed</i> — see <see cref="PersistsOpenState"/> and
    /// <c>MapObjectRuntimeStateData.savedOpen</c>.</para>
    /// </summary>
    public static class AutoCloseRule
    {
        /// <summary>The authored attribute on both the definition and the placement.</summary>
        public const string Attribute = "autoclose";

        /// <summary>
        /// AS3's declaration default (<c>Interact.as:158</c>: <c>public var autoClose:int = 0</c>). Zero
        /// means "this object does not auto-close", which is why it is also the absent case.
        /// </summary>
        public const int NoAutoClose = 0;

        /// <summary>
        /// <c>this.autoClose</c>, resolved the way the oracle resolves it: the <b>placement</b> first
        /// (<c>:316-319</c>, inside the <c>param2</c> block), then the <b>definition</b> (<c>:375-378</c>,
        /// inside <c>if(this.xml)</c>) — so a definition that authors <c>autoclose</c> <b>overrides</b>
        /// the placement, which is the opposite of the usual "placement wins" order for
        /// <c>inter</c>/<c>knop</c> and is exactly why this is a rule rather than an inlined parse.
        ///
        /// <para><b>Non-numeric reads as 0, not as "absent".</b> <c>autoClose</c> is an <c>int</c> field
        /// and AS3 coerces the attribute with <c>int()</c>, whose value for a non-numeric string is 0.
        /// Returning -1 for "absent" would be an invention; both cases land on
        /// <see cref="NoAutoClose"/>, which is the answer the oracle gives for both.</para>
        /// </summary>
        public static int Resolve(string placementValue, string definitionValue)
        {
            int placement = Parse(placementValue);
            int definition = Parse(definitionValue);

            // `if(this.xml.@autoclose.length()) this.autoClose = this.xml.@autoclose;` — presence on the
            // definition, not positivity. `autoclose="0"` on a definition therefore *clears* a
            // placement's value, which is what the oracle does and what a `> 0` test here would miss.
            return definitionValue != null ? definition : placement;
        }

        /// <summary>
        /// AS3 <c>if(this.autoClose == 0) this.saveOpen = param2</c> (<c>:847-849</c>) — whether opening
        /// this object should update the state that survives a save.
        ///
        /// <para><b>False is the whole point.</b> An autoclosing object is transiently open; recording
        /// that in <c>saveOpen</c> would reload it open with no countdown left, so it would stay open for
        /// ever. The oracle's own answer is to freeze <c>saveOpen</c> at whatever it was, which for every
        /// shipped <c>knop2</c> is closed.</para>
        /// </summary>
        public static bool PersistsOpenState(int autoClose)
        {
            return autoClose == NoAutoClose;
        }

        /// <summary>
        /// One <c>Interact.step</c> for the countdown (<c>:630-637</c>):
        /// <code>
        /// if(this.t_autoClose &gt; 0) { --this.t_autoClose; if(this.t_autoClose == 1) this.command("close"); }
        /// </code>
        ///
        /// <para><b>The window is <c>autoClose - 1</c> ticks, and that is not a rounding error to
        /// fix.</b> The counter starts at <c>autoClose</c>; it fires on the tick that brings it <i>to</i>
        /// 1, so a 210 authorises 209 steps. Porting it as "fire when it reaches 0" would hand the player
        /// one extra frame in every one of the 25 rooms that author the attribute, and would silently
        /// change the <c>buttons2</c> puzzle's window.</para>
        ///
        /// <para><b>The guard is not decoration.</b> Without <c>ticks &gt; 0</c> the counter would go
        /// negative and stay there; AS3 reads it a second time — <c>if(this.t_autoClose &lt;= 0)</c> in
        /// <c>setDoor</c> (<c>:1404</c>) — so "0 or below" is a state the oracle distinguishes from
        /// "armed". The port keeps the counter in the same domain, and <see cref="Step"/> is asserted not
        /// to drive it below zero.</para>
        /// </summary>
        /// <param name="ticks">AS3 <c>t_autoClose</c>, advanced in place.</param>
        /// <returns><c>true</c> on the one tick that fires <c>command("close")</c>.</returns>
        public static bool Step(ref int ticks)
        {
            if (ticks <= 0)
            {
                return false;
            }

            --ticks;
            return ticks == 1;
        }

        /// <summary>
        /// <c>int(xml.@autoclose)</c>. A missing attribute and an unparseable one both give
        /// <see cref="NoAutoClose"/>, but the caller must distinguish them to get the override order
        /// right — hence the separate <c>definitionValue != null</c> test in <see cref="Resolve"/> rather
        /// than a sentinel here.
        /// </summary>
        private static int Parse(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return NoAutoClose;
            }

            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
                ? parsed
                : NoAutoClose;
        }
    }
}
