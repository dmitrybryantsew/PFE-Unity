using System;
using System.Collections.Generic;
using System.Globalization;
using PFE.Data.Definitions;
using PFE.Data.Definitions.Campaign;
using PFE.Systems.Campaign;
using PFE.Systems.Security;

// The wave metadata is DATA — `LandDefinition` owns the parsed `<wave t='…'>` children alongside the
// `<con>` children of the same `<prob>` — while this file owns the driver. Aliasing it here keeps both
// names referring to one type, so a caller cannot build a session out of waves that were never parsed.
using ProbWaveData = PFE.Data.Definitions.Campaign.ProbWaveData;

namespace PFE.Systems.Map.Generation
{
    /// <summary>
    /// "That prob room is cleared" — the payload the room-cleared event carries.
    ///
    /// <para>AS3's <c>closeProb</c> reports nothing: it writes
    /// <c>World.w.game.triggers["prob_" + id]</c> and prints a banner
    /// (<c>Probation.as:201-212</c>). The payload is the port's, so a view, a quest or a debug line can
    /// consume the clear without re-deriving it.</para>
    /// </summary>
    public sealed class ProbRoomCleared
    {
        /// <summary>AS3 <c>id</c> — the prob room's identity, and the name of its room in the `prob` land.</summary>
        public string ProbId = string.Empty;

        /// <summary>AS3 <c>nazv</c> — the banner's text. Supplied by the caller.</summary>
        public string DisplayName = string.Empty;

        /// <summary>AS3's <c>triggers["prob_" + id]</c> AFTER the increment (<c>Probation.as:201-208</c>).</summary>
        public int CompletionCount;
    }

    /// <summary>
    /// One banner line — AS3 <c>GUI.messText</c> reduced to the two things that actually vary
    /// (<c>GUI.as:1656-1691</c>).
    ///
    /// <para><b>Why a struct rather than an <c>Action&lt;string&gt;</c>.</b> <c>messText</c>'s third
    /// parameter is not decoration: it is the difference between <c>mess.y = 50</c> and
    /// <c>mess.y = screenY - 50 - height</c> (<c>:1682-1689</c>), and the prob room is one of the two
    /// callers that passes it. Flattening the flag away at the seam would leave a <c>close='1'</c>
    /// room's entry banner sitting over the player it just sealed in — the oracle moves it to the
    /// bottom edge for exactly that case.</para>
    ///
    /// <para><b>The other three parameters are not carried.</b> <c>param1</c> is the <c>Res.messText</c>
    /// key and is <c>""</c> at both of this room's call sites, so there is no lookup to defer;
    /// <c>param4</c> (append) is never set by the prob system; <c>param5</c> (lifetime) is never passed,
    /// so every banner takes the oracle's own default of 150 frames.</para>
    /// </summary>
    public readonly struct ProbBanner
    {
        /// <summary>The line to draw. Already the final text — no table lookup remains.</summary>
        public readonly string Text;

        /// <summary>
        /// AS3 <c>param3</c>: <c>mess.y = screenY - 50 - height</c> rather than <c>mess.y = 50</c>.
        /// </summary>
        public readonly bool AtBottom;

        public ProbBanner(string text, bool atBottom)
        {
            Text = text ?? string.Empty;
            AtBottom = atBottom;
        }

        /// <summary>For a diagnostic that names the banner without a view.</summary>
        public override string ToString() => (AtBottom ? "[bottom] " : "[top] ") + Text;
    }

    /// <summary>
    /// The run-state store the room-cleared event writes to — AS3 <c>World.w.game.triggers</c>, narrowed
    /// to the two members <c>closeProb</c> uses.
    ///
    /// <para><b>Why a narrow seam and not <see cref="ICampaignManager"/>.</b> The registry needs exactly
    /// one thing from the campaign: <c>triggers["prob_" + id]</c> read to decide "already cleared once"
    /// and written to record it. The full manager also carries the land, the catalogue and the quest
    /// runtime — none of which the registry touches — and those drag in <c>ScriptableObject</c> types
    /// that cannot be constructed in this project's offline harness, which would make the only
    /// testable half of the prob system untestable (lesson #120).</para>
    /// </summary>
    public interface IProbTriggerStore
    {
        TriggerValue GetTrigger(string triggerName);

        void SetTrigger(string triggerName, int value = 1);
    }

    /// <summary>
    /// The production <see cref="IProbTriggerStore"/>: AS3 <c>World.w.game.triggers</c>, reached through
    /// the campaign manager that already owns it.
    ///
    /// <para><b>Why an adapter and not a cast.</b> <see cref="ICampaignManager"/> already declares both
    /// members with exactly these signatures, but C# has no structural interface matching, so the
    /// manager is not an <see cref="IProbTriggerStore"/> until it says so. It cannot simply say so
    /// either: <c>ICampaignManager.cs</c> is compiled into <c>PFE.Core</c> as well as <c>PFE.View</c>,
    /// and <see cref="IProbTriggerStore"/> is <c>PFE.View</c>-only — declaring the inheritance would
    /// make <c>PFE.Core</c> depend on a type it cannot see.</para>
    /// </summary>
    public sealed class CampaignTriggerStore : IProbTriggerStore
    {
        private readonly ICampaignManager _campaign;

        public CampaignTriggerStore(ICampaignManager campaign)
        {
            _campaign = campaign;
        }

        public TriggerValue GetTrigger(string triggerName) =>
            _campaign == null ? TriggerValue.Unset : _campaign.GetTrigger(triggerName);

        public void SetTrigger(string triggerName, int value = 1)
        {
            if (_campaign != null) _campaign.SetTrigger(triggerName, value);
        }
    }

    /// <summary>
    /// One prob room and its state, kept together because the state outlives the room object.
    ///
    /// <para><b>Why a pairing rather than a field on <see cref="RoomInstance"/>.</b> AS3 keeps the state on
    /// the <c>Location</c> it builds for the prob (<c>Land.as:790-803</c>), which the port's
    /// <see cref="RoomInstance"/> cannot mirror: that type is compiled into <c>PFE.Core</c> as well as
    /// <c>PFE.View</c>, so it may not reference a <c>PFE.View</c>-only state machine. The pairing is the
    /// port's own answer to that, and it is keyed by <c>probId</c> — the identity AS3 keys
    /// <c>this.probs[nprob]</c> by.</para>
    /// </summary>
    public sealed class ProbRoomSession
    {
        /// <summary>AS3 <c>id</c> — also <see cref="RoomInstance.probId"/>, the two must agree.</summary>
        public readonly string ProbId;

        /// <summary>The detached room, at the origin. Never null while the session exists.</summary>
        public readonly RoomInstance Room;

        /// <summary>The state machine for this room — the port of <c>Probation.as</c>, pure.</summary>
        public readonly ProbationState State;

        /// <summary>The <c>&lt;wave&gt;</c> children in order. Empty for every shipped prob that has none.</summary>
        public readonly IReadOnlyList<ProbWaveData> Waves;

        /// <summary>
        /// The bodies the waves spawned, in spawn order — AS3's <c>Unit.wave == 1</c> flag, held as a
        /// list instead.
        ///
        /// <para><b>Why a list on the session and not a field on <see cref="UnitInstance"/>.</b>
        /// <c>resetWave</c> has to find "the units this room's waves created" and disable them
        /// (<c>Probation.as:368-380</c>). AS3 answers it with a per-unit boolean, which the port would
        /// have to serialise, migrate and keep honest across a save/load of a room that is not saved
        /// mid-fight anyway. The session already exists for exactly as long as the room's prob state
        /// does, so it is the narrower place for the same fact.</para>
        /// </summary>
        public readonly List<UnitInstance> WaveUnits = new List<UnitInstance>();

        public ProbRoomSession(RoomInstance room, ProbationState state, IReadOnlyList<ProbWaveData> waves)
        {
            Room = room;
            State = state;
            Waves = waves ?? new List<ProbWaveData>(0);
            ProbId = state != null ? state.id : (room != null ? room.probId : string.Empty);
        }

        /// <summary>Whether this session's room is the one given — the identity test every driver uses.</summary>
        public bool IsRoom(RoomInstance room) => room != null && ReferenceEquals(Room, room);
    }

    /// <summary>
    /// The driver for the room-cleared event: the adapter that owns one <see cref="ProbationState"/> per
    /// prob room, reads a live room into a <see cref="ProbRoomView"/>, applies the resulting
    /// <see cref="ProbEffects"/>, and raises <see cref="Cleared"/> when a room closes.
    ///
    /// <para><b>What was missing.</b> The state machine landed first and had no construction site — see
    /// <c>docs/GameInterface</c> and <c>LandDefinition.ProbRoomDefinition</c>, both of which name the
    /// adapter as the gap. So <c>prob.check()</c> (<c>Interact.as:880</c>, <c>:1321</c>,
    /// <c>:1753</c>) had nowhere to run, no prob room ever closed, and
    /// <c>triggers["prob_"+id]</c> stayed unwritten — which is also what
    /// <see cref="ProbDoorContext.ForLand"/> reads to keep a cleared room out of the next roll.</para>
    ///
    /// <para><b>All five of the oracle's entry points are wired.</b></para>
    /// <list type="bullet">
    /// <item><description><c>check()</c> — from <c>ObjectVerbHost.CheckProbRoom</c> on every door /
    /// container open (<c>Interact.as:865-868</c>, <c>:1747-1748</c>, <c>:1321</c>).</description></item>
    /// <item><description><c>over()</c> — from <c>RoomTransitionManager.TryEnterProb</c>
    /// (<c>Location.reactivate</c> calls it on every entry).</description></item>
    /// <item><description><c>out()</c> — from <c>RoomTransitionManager.TryReturnFromProb</c>.</description></item>
    /// <item><description><c>step()</c> — from <c>RoomInstance.Update</c>, which is the port's
    /// <c>Location.step</c> (<c>Location.as:3355-3358</c>). The room controller binds the hook, so the
    /// wave timer counts in <b>sim ticks</b>; see <see cref="Step"/> for why that is not a detail.</description></item>
    /// <item><description><c>beginWave()</c> — from the <c>wave</c> script command
    /// (<c>Script.as:523-529</c>), which is the prob rooms' own
    /// <c>&lt;obj id="knop1"&gt;&lt;scr act="wave"/&gt;</c> button.</description></item>
    /// <item><description>The four <c>&lt;scr&gt;</c> event scripts (alarm / in / out / close,
    /// <c>Probation.as:105-130</c>) — parsed onto <see cref="ProbRoomDefinition"/>, decided by
    /// <see cref="ProbationState"/>, and started through <see cref="RunScript"/>. The alarm is the one
    /// whose trigger is not on this class: it comes from <c>SecurityRuntime.RaiseAlarm</c>, the port of
    /// <c>Location.signal</c>.</description></item>
    /// </list>
    ///
    /// <para><b>The door-visibility effects are applied for real, through
    /// <see cref="ObjectInstance.isActive"/>.</b> <c>doorsOnOff</c> hides and shows <c>doorout</c> boxes
    /// through <c>vis.visible</c> / <c>inter.active</c>; the port expresses both with the one flag
    /// <c>RoomObjectVisualManager</c> already reads to disable the renderer and withhold the interaction
    /// surface. This paragraph used to say the effects were a no-op for want of a seam — the seam was
    /// there, and the real defect was one layer up: the door list was filtered on <c>objectType</c>
    /// while a synthetic return door carries <c>objectId = "doorout"</c> and <c>objectType = "box"</c>,
    /// so the list was always empty. See <see cref="IsReturnDoor"/>.</para>
    ///
    /// <para><b>The prize effects are applied for real.</b> <c>prepare</c>/<c>closeProb</c> use
    /// <c>setAct("lock", 0)</c> and <c>inter.command("unlock")</c>, which the port expresses as the
    /// same <c>lock</c>/<c>mine</c> fields <c>ObjectVerbCommand</c> writes when a door opens
    /// (<c>Interact.as:865-868</c>).</para>
    /// </summary>
    public sealed class ProbRoomSessions
    {
        private readonly Dictionary<string, ProbRoomSession> _sessions =
            new Dictionary<string, ProbRoomSession>(StringComparer.Ordinal);

        private readonly List<ProbRoomSession> _order = new List<ProbRoomSession>();

        /// <summary>
        /// Raised when a room closes — the room-cleared event. Fired once per room, from
        /// <see cref="Check"/>, after the state machine has marked it closed and the counter has been
        /// written, so a subscriber reading the counter sees the increment.
        /// </summary>
        public event Action<ProbRoomCleared> Cleared;

        /// <summary>
        /// Where the banner messages go — AS3 <c>gui.messText</c> (<c>Probation.as:230</c>,
        /// <c>:396</c>). Set by the scene-side owner; null is a fixture, and a fixture that shows no
        /// banner still closes rooms.
        ///
        /// <para><b>One sink, three callers, and that is the oracle's shape.</b> The room's name on
        /// entry, the wave countdown and every scripted <c>mess</c> all overwrite the <i>same</i>
        /// <c>vis.mess</c> label, so they must arrive through one path or a countdown would sit beside a
        /// room name instead of replacing it.</para>
        /// </summary>
        public Action<ProbBanner> Notify { get; set; }

        /// <summary>
        /// Where the corner message list goes — AS3 <c>gui.infoText(key, firstArgument)</c>
        /// (<c>GUI.as:1553-1577</c>), called from <c>closeProb</c> as
        /// <c>infoText("closeProb", nazv)</c> (<c>Probation.as:209</c>).
        ///
        /// <para><b>Two arguments, not a resolved string, because that is where the oracle splits.</b>
        /// <c>Probation</c> decides <i>which</i> message and <i>what fills <c>@1</c></i>;
        /// <c>infoText</c> resolves <c>Res.txt("f", key)</c> and substitutes. Resolving here would put
        /// the localisation document inside a rules type and would make this registry untestable
        /// offline without it.</para>
        ///
        /// <para>The second slot is always null: <c>closeProb</c> passes no <c>@2</c>.</para>
        /// </summary>
        public Action<string, string> NotifyInfo { get; set; }

        /// <summary>
        /// AS3 <c>Snd.ps("quest_ok")</c> (<c>Probation.as:210</c>) — the room-cleared chime.
        ///
        /// <para><b>A delegate rather than a sound id</b>, for the same reason <see cref="Shine"/> is
        /// one: this type holds no audio service. Bound to
        /// <c>UiSoundService.PlayQuestComplete</c> in the scene; null in a fixture, where a chime would
        /// be a no-op anyway.</para>
        /// </summary>
        public Action NotifyCloseSound { get; set; }

        /// <summary>The run-state store, for <c>prob_&lt;id&gt;</c>. Optional: a registry with no
        /// store still closes rooms and still raises <see cref="Cleared"/>, it just cannot persist the
        /// counter — which is exactly what an offline fixture needs.</summary>
        public IProbTriggerStore TriggerStore { get; set; }

        /// <summary>
        /// The sparkle <c>inter.shine()</c> leaves on a door that is about to change visibility
        /// (<c>Probation.as:295</c>, called from <c>doorsOnOff</c>).
        ///
        /// <para><b>A delegate, not a <c>RoomParticleEmitter</c>.</b> The emitter is a scene-scoped
        /// Unity adapter and this type is deliberately constructible offline — the same reason
        /// <see cref="Notify"/> is an <c>Action&lt;string&gt;</c> rather than a HUD reference. The
        /// scene owner binds it to <c>ObjectShineEmitter.Emit</c>, which is what
        /// <c>AreaTriggerSystem</c> already does for the same verb.</para>
        ///
        /// <para>Null is legitimate: an unbound registry still seals rooms, it just does not flash
        /// them.</para>
        /// </summary>
        public Action<RoomInstance, ObjectInstance> Shine { get; set; }

        /// <summary>
        /// Builds the bodies of one <c>&lt;wave&gt;</c> — <c>Location.waveSpawn</c>
        /// (<c>Location.as:3000-3030</c>), bound by the scene owner to
        /// <see cref="PFE.Systems.Map.Rendering.ProbWaveSpawner.Spawn"/>.
        ///
        /// <para><b>A delegate for the same reason <see cref="Shine"/> is one.</b> Spawning a unit needs
        /// a live <c>RoomVisualController</c>, so this type cannot do it — but the wave <i>bookkeeping</i>
        /// (<c>kolEn</c>, <c>nwave</c>, <c>t_wave</c>) is the state machine's, and that is what has to stay
        /// testable offline. The argument is the wave index into <see cref="ProbRoomSession.Waves"/>.</para>
        ///
        /// <para><b>Null is legitimate and is not a no-op in disguise.</b> An offline fixture that steps
        /// a wave still advances <c>nwave</c> and still counts <c>kolEn</c> — which is the oracle's own
        /// behaviour when a room authors no <c>enspawn</c> markers: <c>waveSpawn</c> returns null and
        /// <c>++kolEn</c> runs anyway (<c>Probation.as:335-340</c>).</para>
        /// </summary>
        public Func<ProbRoomSession, int, IReadOnlyList<UnitInstance>> SpawnWave { get; set; }

        /// <summary>
        /// Runs one of the prob's four event scripts (<c>alarm</c> / <c>in</c> / <c>out</c> /
        /// <c>close</c>), bound by the scene owner to the prob room's own <c>ScriptRunner</c>.
        ///
        /// <para><b>Bound through the room, not held.</b> The runner is per-room state owned by
        /// <c>AreaTriggerSystem</c>, and the room a script belongs to is the detached prob room — so the
        /// delegate is handed the room as well as the script and resolves the runner when it runs. Null
        /// is a fixture with no scripting layer: the decision is still made and still reported by
        /// <see cref="ProbEffects"/>, it just has nothing to start.</para>
        /// </summary>
        public Action<RoomInstance, MapObjectScriptData> RunScript { get; set; }

        /// <summary>
        /// The <c>info</c> table key <c>closeProb</c> uses — <c>gui.infoText("closeProb", nazv)</c>
        /// (<c>Probation.as:209</c>). Its row is
        /// <c>&lt;info id="closeProb"&gt;&lt;n&gt;Trial "@1" completed&lt;/n&gt;</c>.
        /// </summary>
        public const string CloseInfoKey = "closeProb";

        /// <summary>The sessions in registration order, so a diagnostic can name them.</summary>
        public IReadOnlyList<ProbRoomSession> All => _order;

        /// <summary>How many sessions exist.</summary>
        public int Count => _sessions.Count;

        /// <summary>Drops every session — a new land means a new AS3 <c>Land</c> object and new
        /// <c>Location</c>s, so the previous land's rooms must not answer.</summary>
        public void Clear()
        {
            _sessions.Clear();
            _order.Clear();
        }

        /// <summary>The session for a prob id, or null. A room that is not a prob is not an error.</summary>
        public ProbRoomSession Get(string probId)
        {
            if (string.IsNullOrEmpty(probId)) return null;
            return _sessions.TryGetValue(probId, out ProbRoomSession session) ? session : null;
        }

        /// <summary>The session for a room, or null. Matches by <c>probId</c> — the room instance itself
        /// is rebuilt on every land build, so identity-by-reference would not survive one.</summary>
        public ProbRoomSession For(RoomInstance room)
        {
            if (room == null || string.IsNullOrEmpty(room.probId)) return null;
            return Get(room.probId);
        }

        /// <summary>
        /// Creates (or reuses) the session for a prob room. <paramref name="definition"/> is the land's
        /// <c>&lt;prob&gt;</c> child, or null for a room that is not one — the land's <c>exit</c> room has
        /// no child, and AS3 builds its <c>Location</c> with no <c>xml</c> either.
        ///
        /// <para><paramref name="waves"/> overrides the definition's own list when a caller already has
        /// one; when it is null the definition is the source, because that is where AS3 reads
        /// <c>maxwave</c> from (<c>xml.wave.length()</c>, <c>Probation.as:127-130</c>). A caller that
        /// passed nothing must not silently get <c>maxwave == 0</c>.</para>
        ///
        /// <para><b><paramref name="displayName"/> is resolved by the caller, and that is load-bearing.</b>
        /// AS3 sets <c>this.nazv = Res.txt("m", this.id)</c> in the constructor
        /// (<c>Probation.as:71</c>), but resolving it here would make this type — the half of the prob
        /// system that is deliberately constructible offline — reach <c>Resources</c>, which throws
        /// <c>SecurityException: ECall methods must be packaged into a system module</c> outside the
        /// editor. Every fixture in <c>ProbRoomSessionsTests</c> would then fail for a reason that has
        /// nothing to do with the rules they check. So the name arrives as a string;
        /// <see cref="DisplayNameOrId"/> is the one place that turns an id into it, and
        /// <c>RoomTransitionManager.BuildProbSessions</c> is the one caller.</para>
        /// </summary>
        public ProbRoomSession Register(RoomInstance room, ProbRoomDefinition definition,
                                       IReadOnlyList<ProbWaveData> waves = null,
                                       string displayName = null)
        {
            if (room == null || string.IsNullOrEmpty(room.probId)) return null;

            ProbRoomSession existing = Get(room.probId);
            if (existing != null) return existing;

            ProbationState state = ProbationState.FromDefinition(definition, definition?.id);
            state.nazv = displayName ?? definition?.id ?? string.Empty;

            IReadOnlyList<ProbWaveData> resolvedWaves = waves ?? definition?.waves;
            state.SetMaxWave(resolvedWaves?.Count ?? 0);

            var session = new ProbRoomSession(room, state, resolvedWaves);
            _sessions[room.probId] = session;
            _order.Add(session);
            return session;
        }

        /// <summary>
        /// AS3 <c>this.nazv = Res.txt("m", this.id)</c> (<c>Probation.as:71</c>) — the prob's display
        /// name is the <b>map</b> table's row for the prob id, i.e.
        /// <c>&lt;map id="labirint"&gt;&lt;n&gt;Maze&lt;/n&gt;</c>.
        ///
        /// <para><b>Why this is a pure function of the table.</b> The port used to hand the raw id
        /// straight through, so every banner read <c>Trial "labirint" completed</c> where the oracle
        /// reads <c>Trial "Maze" completed</c> — and the entry banner read <c>labirint</c> instead of
        /// <c>Maze</c> for the whole time the player was sealed in. Taking the table as a parameter is
        /// what lets a fixture assert the lookup without depending on whether
        /// <c>Resources/Localisation</c> is loadable in the harness; <see cref="Register"/> is the one
        /// caller and passes the shared document.</para>
        ///
        /// <para><b>The fallback is the id, not <c>Res.txt</c>'s miss marker.</b> <c>Res.as:93-97</c>
        /// answers a missing key with <c>"*map_" + id</c>, which is right for a debug surface and wrong
        /// for a banner the player reads — the same call
        /// <c>PfeTextTableProvider.WeaponNameOrId</c> documents for weapon names. An id is at least
        /// identifiable; an asterisk-marked internal key is not.</para>
        ///
        /// <para><b>Why the table is a parameter.</b> It keeps this pure: the only caller that has a
        /// document is the scene layer, and a fixture can pass a two-row table instead of the 800 KB one
        /// — or <c>null</c>, which is an early boot and answers the id.</para>
        /// </summary>
        public static string DisplayNameOrId(PFE.UI.PipBuck.PipTextTable text, string probId)
        {
            if (string.IsNullOrEmpty(probId)) return string.Empty;
            if (text == null) return probId;

            return text.TryGet("m", probId, 0, out string name) && !string.IsNullOrEmpty(name)
                ? name
                : probId;
        }

        // ── check / checkAllCon ───────────────────────────────────────────────

        /// <summary>
        /// AS3 <c>prepare()</c> (<c>Probation.as:133-144</c>) — lock every prize container, once, when the
        /// room is built (<c>Land.as:764-766</c>). Not on entry: re-locking a prize the player has not
        /// taken yet is the oracle's own behaviour and re-running it would be harmless, but running it at
        /// the wrong time would relock one they have.
        /// </summary>
        public ProbEffects Prepare(RoomInstance room)
        {
            ProbRoomSession session = For(room);
            if (session == null) return null;

            ProbEffects effects = session.State.Prepare();
            Apply(session, effects);
            return effects;
        }

        /// <summary>
        /// AS3 <c>loc.prob.check()</c> (<c>Probation.as:146-156</c>) — the room-cleared decision.
        /// Returns the effects, and raises <see cref="Cleared"/> exactly once, on the closing call.
        /// </summary>
        public ProbEffects Check(RoomInstance room)
        {
            ProbRoomSession session = For(room);
            if (session == null) return null;

            ProbEffects effects = session.State.Check(BuildView(session));

            // The close is the one transition worth reacting to, and `closed` is the only signal — it
            // is one-way and nothing resets it (Probation.as:69). Comparing against the effects rather
            // than a latch keeps it once-per-room without a second flag to keep honest.
            if (session.State.closed && effects.ShowCloseMessage)
            {
                PersistCompletionCount(session);
                Apply(session, effects);
                Cleared?.Invoke(new ProbRoomCleared
                {
                    ProbId = session.ProbId,
                    DisplayName = session.State.nazv,
                    CompletionCount = session.State.CompletionCounter,
                });
            }

            return effects;
        }

        /// <summary>
        /// AS3 <c>closeProb</c>'s counter write (<c>Probation.as:201-208</c>):
        /// <c>triggers["prob_" + id] == null ? 1 : ++triggers["prob_" + id]</c>. The only run-state
        /// write the prob system makes, and the one <see cref="ProbDoorContext.ForLand"/> reads back to
        /// keep a cleared room out of the next roll.
        ///
        /// <para><b>Read from the store, not from <see cref="ProbationState.CompletionCounter"/>.</b>
        /// The oracle's counter <i>is</i> the store's value — a cleared prob from an earlier play
        /// session still has its counter, and the state machine starts at zero. So a second clear of a
        /// room the player has cleared before writes 2, not 1.</para>
        ///
        /// <para>A registry with no store still closes rooms and still raises
        /// <see cref="Cleared"/>; it just keeps the count in memory. That is the difference between
        /// "no campaign in this build" and "this prob was never cleared".</para>
        /// </summary>
        void PersistCompletionCount(ProbRoomSession session)
        {
            string key = ProbSelection.TriggerKey(session.ProbId);

            int next = TriggerStore == null
                ? session.State.CompletionCounter
                : TriggerStore.GetTrigger(key).AsInt(0) + 1;

            TriggerStore?.SetTrigger(key, next);
            session.State.CompletionCounter = next;
        }

        /// <summary>
        /// Builds the <see cref="ProbRoomView"/> from the live room — the oracle's own narrow reads
        /// (<c>uid</c>, <c>inter.open</c>, <c>inter.cont</c>, <c>sost</c>).
        /// </summary>
        public static ProbRoomView BuildView(ProbRoomSession session)
        {
            var view = new ProbRoomView();
            if (session?.Room == null) return view;

            RoomInstance room = session.Room;
            view.IsActive = room.isActive;

            if (room.objects != null)
            {
                for (int i = 0; i < room.objects.Count; i++)
                {
                    ObjectInstance obj = room.objects[i];
                    if (obj == null) continue;

                    obj.EnsureStructuredData();

                    if (obj.runtimeState == null) continue;

                    // AS3 `loc.objs` filtered to `id == "doorout"` (Probation.as:293).
                    if (IsReturnDoor(obj))
                    {
                        view.Doors.Add(new ProbDoorView
                        {
                            Uid = obj.uid ?? string.Empty,
                            // The port has no `vis.visible`; a present door is the "visible" case, and
                            // `isActive` is the only state the room carries that can read as absent.
                            IsVisible = obj.isActive,
                        });
                        continue;
                    }

                    // `obj.inter != null` (Probation.as:165) — a plain prop sharing a uid must not
                    // block the clear. This is *not* the container test: a `knop` has an Interact and
                    // no `cont`, so reading this as "is a container" made every box con on a button
                    // satisfied unconditionally (see ProbBoxConRule). The rule transcribes
                    // `Box.as:299`, which is the only place a Box builds an Interact.
                    string placementInter = obj.GetAttribute(ProbBoxConRule.PlacementInterKey, null);
                    string definitionInter =
                        obj.definition != null ? obj.definition.GetAttribute("inter", null) : null;
                    string definitionScr =
                        obj.definition != null ? obj.definition.GetAttribute("scr", null) : null;

                    string resolvedCont = ContainerRule.ResolveCont(
                        obj.GetAttribute("cont", null),
                        obj.definition != null ? obj.definition.containerId : null);

                    view.Boxes.Add(new ProbBoxView
                    {
                        Uid = obj.uid ?? string.Empty,
                        IsInteractable = ProbBoxConRule.HasInteraction(
                            placementInter, definitionInter, definitionScr),
                        IsOpen = obj.runtimeState.isOpen,
                        // `inter.cont == "empty"` (Interact.as:840). The port writes the same event as
                        // `runtimeState.lootState` (ContainerPropPresenter.IsLooted), so that flag is
                        // the live writer. `ContainerRule.IsLooted(resolvedCont)` covers the other two
                        // ways the sentinel can be present — an authored `cont="empty"` and a save
                        // load that restored it — because the oracle reads the string, not the flag.
                        IsEmptied = obj.runtimeState.lootState > 0 || ContainerRule.IsLooted(resolvedCont),
                        IsPrize = HasAttribute(obj, "prize"),
                    });
                }
            }

            if (room.units != null)
            {
                for (int i = 0; i < room.units.Count; i++)
                {
                    UnitInstance unit = room.units[i];
                    if (unit == null) continue;

                    view.Units.Add(new ProbUnitView
                    {
                        Uid = unit.uid ?? string.Empty,
                        // AS3 `Unit.as:637`: `questId = param3.@qid` — a *placement* attribute. `qid` is
                        // not one of the two names `ParseLegacyParameters` routes to its out-params (only
                        // `code` and `uid` are), so it survives in the attribute list exactly as authored
                        // and is reachable here. Hard-coding it empty would make every `qid` con inert:
                        // the con would match nothing and an empty-con room would close with the target
                        // still standing.
                        QuestId = unit.GetAttribute("qid", string.Empty) ?? string.Empty,
                        // AS3 `sost < 3` (Probation.as:179). The port's `IsDead` collapses 3 and 4, so
                        // this is the documented two-state reading.
                        IsStanding = !unit.IsDead,
                        IsWaveUnit = false,
                    });
                }
            }

            return view;
        }

        /// <summary>
        /// Whether <paramref name="obj"/> is the room's return door — AS3
        /// <c>_loc2_.id == "doorout"</c> (<c>Probation.as:293</c>).
        ///
        /// <para><b><c>objectId</c>, not <c>objectType</c>.</b> AS3's <c>id</c> is the <i>definition</i>
        /// id and its <c>type</c> is the class; the port stores them as <see cref="ObjectInstance.objectId"/>
        /// and <see cref="ObjectInstance.objectType"/>. A synthetic return door is created as
        /// <c>createObj("doorout", "box", …)</c> (<c>Land.as:799</c>), i.e.
        /// <c>objectId = "doorout"</c> and <c>objectType = "box"</c>
        /// (<see cref="RoomPopulator.PlaceReturnDoor"/>). Matching on <c>objectType</c> therefore never
        /// matched a real door: the list was always empty, so <c>doorsOnOff</c> had nothing to hide and a
        /// <c>close='1'</c> room never sealed. The fixture that "covered" it built
        /// <c>objectType = "doorout"</c> by hand — a shape the populator never produces.</para>
        ///
        /// <para><b>One predicate, two readers.</b> <see cref="BuildView"/> collects the doors and the
        /// apply pass hides them; if the two filtered differently the hide list could name a door the
        /// view never saw, which is silently a no-op.</para>
        /// </summary>
        public static bool IsReturnDoor(ObjectInstance obj)
        {
            if (obj == null) return false;

            // `objectId` is the AS3 id. `definitionId` is the fallback for a placement that authored a
            // `code`/definition but no `id` — CreateObject copies `id` into both when only one is given.
            if (string.Equals(obj.objectId, ProbationState.ReturnDoorObjectId, StringComparison.Ordinal))
            {
                return true;
            }

            return string.IsNullOrEmpty(obj.objectId) &&
                   string.Equals(obj.definitionId, ProbationState.ReturnDoorObjectId, StringComparison.Ordinal);
        }

        /// <summary>Presence test — AS3 reads every one of these as <c>xs.length()</c>, so a
        /// present-but-empty attribute still counts.</summary>
        static bool HasAttribute(ObjectInstance obj, string name)
        {
            string value = obj.GetAttribute(name, null);
            return value != null;
        }

        // ── over / out ────────────────────────────────────────────────────────

        /// <summary>
        /// AS3 <c>over()</c> (<c>Probation.as:228-244</c>) — the player entered the room. Fired by
        /// <c>RoomTransitionManager.TryEnterProb</c>, because AS3 calls it from
        /// <c>Location.reactivate</c> on every entry, not once.
        /// </summary>
        public ProbEffects Enter(RoomInstance room, bool playerAboveTopThreshold)
        {
            ProbRoomSession session = For(room);
            if (session == null) return null;

            ProbEffects effects = session.State.Over(BuildView(session), playerAboveTopThreshold);
            Apply(session, effects);
            return effects;
        }

        /// <summary>
        /// AS3 <c>out()</c> (<c>Probation.as:246-264</c>) — the player left the room.
        /// </summary>
        public ProbEffects Leave(RoomInstance room)
        {
            ProbRoomSession session = For(room);
            if (session == null) return null;

            ProbEffects effects = session.State.Out();
            Apply(session, effects);
            return effects;
        }

        /// <summary>
        /// AS3 <c>Location.signal</c>'s tail (<c>Location.as:2916-2919</c>) — the room's alarm was
        /// raised, so its <c>&lt;scr eve='alarm'&gt;</c> starts.
        ///
        /// <para>Called from <c>SecurityRuntime.RaiseAlarm</c>, which is the port of <c>signal()</c>.
        /// Returns <c>null</c> for a room that is not a prob — the same "no prob, nothing to do" answer
        /// every other entry point here gives.</para>
        /// </summary>
        public ProbEffects Alarm(RoomInstance room)
        {
            ProbRoomSession session = For(room);
            if (session == null) return null;

            ProbEffects effects = session.State.Alarm();
            Apply(session, effects);
            return effects;
        }

        /// <summary>
        /// AS3 <c>beginWave()</c> (<c>Probation.as:313-324</c>) — start the wave timer. Reached from a
        /// script's <c>wave</c> command (<c>Script.as:523-529</c>), which is what the prob rooms'
        /// <c>&lt;obj id="knop1"&gt;&lt;scr act="wave"/&gt;</c> buttons run.
        /// </summary>
        public ProbEffects BeginWave(RoomInstance room)
        {
            ProbRoomSession session = For(room);
            if (session == null) return null;

            ProbEffects effects = session.State.BeginWave(BuildView(session));
            Apply(session, effects);
            return effects;
        }

        /// <summary>
        /// AS3 <c>step()</c> (<c>Probation.as:382-399</c>) — the wave timer, one call per room step.
        ///
        /// <para><b>Driven from <c>RoomInstance.Update</c></b>, which is the port's <c>Location.step</c>
        /// (<c>Location.as:3355-3358</c>: <c>if(this.prob) this.prob.step()</c>), so the countdown is in
        /// <i>sim ticks</i> and not in rendered frames. That distinction is the whole feature: a wave
        /// armed at <c>beg_t = 90</c> has to arrive 3 s later, and a per-render-frame driver would make
        /// it arrive 3 s × (fps / 30).</para>
        /// </summary>
        public ProbEffects Step(RoomInstance room)
        {
            ProbRoomSession session = For(room);
            if (session == null) return null;

            ProbWaveView next = WaveView(session, session.State.nwave);
            ProbEffects effects = session.State.Step(next);
            Apply(session, effects);
            return effects;
        }

        /// <summary>
        /// AS3 <c>checkWave(true)</c> (<c>Probation.as:348-366</c>) — one wave unit died. Reached from
        /// <c>RoomUnitSpawner.CheckDeaths</c> on the room's per-frame refresh.
        /// </summary>
        public ProbEffects CheckWave(RoomInstance room, bool killedOne)
        {
            ProbRoomSession session = For(room);
            if (session == null) return null;

            ProbEffects effects = session.State.CheckWave(killedOne);
            return effects;
        }

        static ProbWaveView WaveView(ProbRoomSession session, int index)
        {
            var wave = new ProbWaveView();
            if (session == null || session.Waves == null || index < 0 || index >= session.Waves.Count)
            {
                return wave;
            }

            ProbWaveData data = session.Waves[index];
            if (data == null) return wave;

            wave.Exists = true;
            wave.Size = data.spawnCount;
            wave.HasDelay = data.hasDelay;
            wave.DelaySeconds = data.delaySeconds;
            return wave;
        }

        // ── effect application ────────────────────────────────────────────────

        /// <summary>
        /// Applies the effects the port can express, and reports the rest. Deliberately small: the two
        /// banner calls, the corner line, the chime and the prize lock/unlock are the commands with real
        /// ported state behind them.
        /// </summary>
        void Apply(ProbRoomSession session, ProbEffects effects)
        {
            if (effects == null || effects.IsEmpty) return;

            RoomInstance room = session?.Room;

            if (effects.ShowEnterMessage)
            {
                // AS3 `gui.messText("", nazv, gg.Y < 300)` (Probation.as:230). The third argument picks
                // the edge, and it is the caller's reading of the LOCAL player's height — this type
                // never looks at a player, so in a two-peer session each client's own call decides
                // where its own banner sits. That is the oracle's behaviour too: `gg` is whichever
                // character is local.
                Notify?.Invoke(new ProbBanner(session.State.nazv, effects.EnterMessageAtBottom));
            }

            if (effects.ShowCloseMessage)
            {
                // AS3 `gui.infoText("closeProb", nazv)` (Probation.as:209) — the corner LIST, not the
                // banner. The two are separate surfaces in the oracle and must not be merged here.
                NotifyInfo?.Invoke(CloseInfoKey, session.State.nazv);
            }

            if (effects.PlayCloseSound)
            {
                // AS3 `Snd.ps("quest_ok")` (Probation.as:210), one line under the infoText call.
                NotifyCloseSound?.Invoke();
            }

            if (effects.CountdownMessage != ProbEffects.NoMessage)
            {
                // AS3 `gui.messText("", Math.floor(t_wave / 30).toString())` (Probation.as:396) — a
                // BARE NUMBER. `param1` is "" so no table lookup happens and `param2` is shown as-is;
                // that is why this cannot go through the script layer's `mess` command, which resolves
                // its key against the `txt` table and would print a marker for a digit.
                //
                // `param3` is absent at this call site, i.e. false — the countdown always sits at the
                // top. The leading space the oracle ends up with is the separator `messText` prepends
                // to a non-empty `param2`; with no `param1` there is nothing to separate, so it is not
                // reproduced.
                Notify?.Invoke(new ProbBanner(
                    effects.CountdownMessage.ToString(CultureInfo.InvariantCulture), false));
            }

            ApplyPrizes(room, effects);
            ApplyDoors(room, effects, Shine);
            ApplyWave(session, effects);
            ApplyEventScripts(session, effects);
        }

        /// <summary>
        /// Spawns or tears down a wave's bodies — the two halves of <c>createWave</c> and
        /// <c>resetWave</c> that need a live room.
        ///
        /// <para><b>Only the bookkeeping is in the state machine.</b> <see cref="ProbationState.CreateWave"/>
        /// adds the payload size to <c>kolEn</c> and advances <c>nwave</c>; this method is what turns the
        /// resulting <see cref="ProbEffects.SpawnWaveIndex"/> into actual enemies, through the delegate.
        /// The two must agree on the count or the clear never completes, which is why the count is the
        /// same number on both sides rather than a second tally.</para>
        /// </summary>
        void ApplyWave(ProbRoomSession session, ProbEffects effects)
        {
            if (effects.SpawnWaveIndex >= 0)
            {
                IReadOnlyList<UnitInstance> bodies = SpawnWave?.Invoke(session, effects.SpawnWaveIndex);
                if (bodies != null)
                {
                    for (int i = 0; i < bodies.Count; i++)
                    {
                        if (bodies[i] != null) session.WaveUnits.Add(bodies[i]);
                    }
                }
            }

            if (!effects.DisableAllWaveUnits) return;

            // AS3 `_loc1_.sost = 4; _loc1_.disabled = true;` (:374-378). `isDead` is the port's "removed
            // from play" (`sost = 4`), and the list removal is what makes `RoomUnitSpawner.RefreshAll`
            // destroy the GameObject: it treats a record that is no longer in `room.units` as stale.
            //
            // A record that is DEAD BUT STILL ALIVE IN THE WORLD cannot be miscounted as a wave kill:
            // `CheckDeaths` reads the live controller, which is still `IsAlive`, so it skips it.
            for (int i = 0; i < session.WaveUnits.Count; i++)
            {
                UnitInstance unit = session.WaveUnits[i];
                if (unit == null) continue;

                unit.isDead = true;
                session.Room?.units?.Remove(unit);
            }

            session.WaveUnits.Clear();
        }

        /// <summary>
        /// Starts whichever of the four event scripts the call asked for — AS3's
        /// <c>alarmScript.start()</c> / <c>inScript.start()</c> / <c>outScript.start()</c> /
        /// <c>closeScript.start()</c>.
        /// </summary>
        void ApplyEventScripts(ProbRoomSession session, ProbEffects effects)
        {
            if (RunScript == null) return;

            ProbationState state = session.State;

            if (effects.RunAlarmScript && state.alarmScript != null)
            {
                RunScript(session.Room, state.alarmScript);
            }

            if (effects.RunInScript && state.inScript != null)
            {
                RunScript(session.Room, state.inScript);
            }

            if (effects.RunOutScript && state.outScript != null)
            {
                RunScript(session.Room, state.outScript);
            }

            if (effects.RunCloseScript && state.closeScript != null)
            {
                RunScript(session.Room, state.closeScript);
            }
        }

        /// <summary>
        /// Hide or show the room's return doors — the visibility half of <c>doorsOnOff</c>
        /// (<c>Probation.as:272-302</c>), and the whole of the lock-in: a room whose
        /// <c>&lt;prob&gt;</c> carries <c>close</c> hides its <c>doorout</c> on entry
        /// (<c>over()</c> → <c>activateProb()</c> → <c>doorsOnOff(-1)</c>) and shows it again when it is
        /// cleared (<c>closeProb()</c> → <c>doorsOnOff(1)</c>).
        ///
        /// <para><b>The port's <c>vis.visible</c> + <c>inter.active</c> is one flag:
        /// <see cref="ObjectInstance.isActive"/>.</b> AS3 sets both on the same object; the port's
        /// <c>RoomObjectVisualManager</c> already reads that flag to disable the renderer
        /// (<c>UpdatePresenter</c>), to refuse a visual (<c>TryResolveRenderableVisual</c>) and — because
        /// <c>DoorPropPresenter</c> is the project's only <c>IInteractable</c> — to withhold the
        /// interaction surface. So a hidden door is invisible <i>and</i> unusable, which is what
        /// <c>inter.active = false</c> means. <c>ObjectVerbCommand</c>'s <c>off</c> verb writes the same
        /// field for the same reason.</para>
        ///
        /// <para><b>The shine is applied through <see cref="ProbRoomSessions.Shine"/>.</b>
        /// <c>inter.shine()</c> (<c>:295</c>) is <c>ObjectShineEmitter</c> in the port, which needs the
        /// scene's <c>RoomParticleEmitter</c>; the registry hands that in as a delegate so this class
        /// stays constructible offline. A door is shined when it is <i>about to</i> change visibility,
        /// which the state machine has already decided — this method only forwards
        /// <see cref="ProbEffects.ShineDoorUids"/>.</para>
        /// </summary>
        static void ApplyDoors(RoomInstance room, ProbEffects effects, Action<RoomInstance, ObjectInstance> shine)
        {
            if (room?.objects == null) return;

            bool hasVisibility = effects.HideDoorUids.Count != 0 || effects.ShowDoorUids.Count != 0;
            if (!hasVisibility && effects.ShineDoorUids.Count == 0) return;

            for (int i = 0; i < room.objects.Count; i++)
            {
                ObjectInstance obj = room.objects[i];
                if (!IsReturnDoor(obj)) continue;

                string uid = obj.uid ?? string.Empty;

                // `List.Contains` on a string list is ordinal, which is what AS3's `uid` comparison is.
                // Hide wins over show: the two lists are disjoint by construction (`DoorBecomesHidden`
                // returns one answer), so this is an assertion of that, not a tie-break.
                if (effects.HideDoorUids.Contains(uid))
                {
                    obj.isActive = false;
                }
                else if (effects.ShowDoorUids.Contains(uid))
                {
                    obj.isActive = true;
                }

                // AS3 computes the flash in the same pass as the visibility write (`:295`), on the
                // object's own rect — so it is emitted here, per door, rather than as a second sweep.
                // The object may have just been deactivated; `ObjectShineEmitter` reads the authored
                // extent off the instance, not the renderer, so a hidden door still flashes.
                if (effects.ShineDoorUids.Contains(uid))
                {
                    shine?.Invoke(room, obj);
                }
            }
        }

        /// <summary>
        /// <c>prepare</c> locks every prize and <c>closeProb</c>/<c>over</c> unlock or loot them
        /// (<c>Probation.as:137-141</c>, <c>:215-223</c>, <c>:249-251</c>).
        /// </summary>
        static void ApplyPrizes(RoomInstance room, ProbEffects effects)
        {
            if (room?.objects == null) return;
            if (!effects.LockAllPrizes && !effects.UnlockAllPrizes && !effects.LootAllPrizes) return;

            PrizeAction action = effects.LockAllPrizes ? PrizeAction.Lock
                : effects.UnlockAllPrizes ? PrizeAction.Unlock
                : PrizeAction.Loot;

            for (int i = 0; i < room.objects.Count; i++)
            {
                ObjectInstance obj = room.objects[i];
                if (obj == null || obj.runtimeState == null) continue;
                if (!HasAttribute(obj, "prize")) continue;

                obj.EnsureStructuredData();

                // The live interact gate reads SecurityProfile (SecurityRuntime), not the legacy
                // lockValue flag. Keep both in sync: a prize box is constructed with the forced
                // prize lock (SecurityRules.Build, Interact.as:588-593), so prepare/unlock/loot must
                // clear that profile or the prize stays permanently locked.
                SecurityProfile profile = SecurityRuntime.ProfileFor(obj, room);

                switch (action)
                {
                    case PrizeAction.Lock:
                        // AS3 `inter.setAct("lock", 0)` — lock with no level, i.e. unlocked/pickable.
                        // The port's legacy flag keeps the same state the old tests pin.
                        obj.runtimeState.hasLockValue = true;
                        obj.runtimeState.lockValue = 0f;
                        if (profile != null)
                        {
                            profile.Lock = 0;
                            profile.SaveLock = 0;
                            SecurityRuntime.Commit(obj, profile);
                        }
                        break;

                    case PrizeAction.Unlock:
                        // AS3 `inter.command("unlock")`. The same three fields a door open clears
                        // (Interact.as:865-868), so the container behaves like an opened one.
                        obj.runtimeState.hasLockValue = false;
                        obj.runtimeState.lockValue = 0f;
                        obj.runtimeState.hasMineValue = false;
                        obj.runtimeState.mineValue = 0;
                        if (profile != null)
                        {
                            SecurityRules.ApplyUnlocked(profile);
                            SecurityRuntime.Commit(obj, profile);
                        }
                        break;

                    case PrizeAction.Loot:
                        // AS3 `loc.openAllPrize()` — mark it looted so `cont == "empty"` and the prize
                        // box con stops holding the clear open.
                        obj.runtimeState.isOpen = true;
                        obj.runtimeState.lootState = 1;
                        if (profile != null)
                        {
                            SecurityRules.ApplyUnlocked(profile);
                            SecurityRuntime.Commit(obj, profile);
                        }
                        break;
                }
            }
        }

        enum PrizeAction { Lock, Unlock, Loot }
    }
}
