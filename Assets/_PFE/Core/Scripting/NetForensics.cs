using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using PFE.Core.Ids;

namespace PFE.Core.Scripting
{
    /// <summary>
    /// The classes of thing this recorder can record. A <b>closed</b> set on purpose: the dump
    /// groups by it, and a free-text log is what the console already is.
    /// </summary>
    public enum NetForensicsLink : byte
    {
        /// <summary>A session initialised. <c>N</c> = 1 host / 0 client.</summary>
        SessionStart = 0,

        /// <summary>A session was destroyed.</summary>
        SessionEnd = 1,

        /// <summary>The host's world contract arrived. <c>N</c> = the verdict (0 unknown, 1 match,
        /// 2 mismatch).</summary>
        WorldVerdict = 2,

        /// <summary>A snapshot was accepted. <c>N</c> = rooms in it.</summary>
        SnapshotReceived = 3,

        /// <summary>A snapshot was refused. <c>N</c> = the refusal reason code.</summary>
        SnapshotRefused = 4,

        /// <summary>A unit record the host sent, keyed by its hash. <c>B</c> = room hash. Recorded
        /// once per distinct hash, and only when it resolved — the complement of
        /// <see cref="UnmatchedUnit"/>.</summary>
        HostUnitSeen = 5,

        /// <summary>A host record whose hash matched no local unit. <c>A</c> = hash, <c>B</c> = room.
        /// This is the event that answers "the two machines have separate instances".</summary>
        UnmatchedUnit = 6,

        /// <summary>The first record accepted into a unit. <c>A</c> = hash.</summary>
        UnitMirrored = 7,

        /// <summary>A remote body was built for a peer slot. <c>N</c> = slot.</summary>
        BodyBuilt = 8,

        /// <summary>A peer's carried weapon changed. <c>A</c> = weapon hash, <c>N</c> = catalog size.</summary>
        BodyWeapon = 9,

        /// <summary>A peer's mount armed. <c>A</c> = weapon hash, <c>N</c> = slot.</summary>
        BodyArmed = 10,

        /// <summary>A peer's mount refused to arm. <c>A</c> = weapon hash, <c>N</c> = slot,
        /// <c>B</c> = reason code (0 catalog miss, 1 definition unarmed, 2 no projectile factory,
        /// 3 no mount).</summary>
        BodyArmFailed = 11,

        /// <summary>The host captured a transient record. <c>A</c> = hash, <c>B</c> = room.</summary>
        ProjectileCaptured = 12,

        /// <summary>A transient record was accepted on the client. <c>A</c> = hash.</summary>
        ProjectileAccepted = 13,

        /// <summary>A transient view was built. <c>A</c> = hash, <c>N</c> = kind.</summary>
        ProjectileSpawned = 14,

        /// <summary>A transient record was refused. <c>N</c> = reason code.</summary>
        ProjectileSkipped = 15,

        /// <summary>The client's rig accepted a pose and drew it. <c>N</c> = pose id. The positive
        /// control for the animation chain: its absence next to a moving
        /// <see cref="SnapshotReceived"/> is the whole diagnosis.</summary>
        AnimPoseApplied = 17,

        /// <summary>A unit record arrived carrying no pose this build can name (<c>0xFF</c>, or an id
        /// with no name). Host side: the state being played has no wire id.</summary>
        AnimPoseUnknown = 18,

        /// <summary>A pose arrived but the body has no assembler to draw it with. Build side: the
        /// remote avatar was made without an animation rig.</summary>
        AnimPoseNoRig = 19,

        /// <summary>The assembler was asked for a pose and refused it — the definition carries no
        /// such clip, so <c>SetState</c> returns without changing anything and the body keeps the
        /// previous frame forever. Asset side, and the shape "no animation is playing when fire"
        /// actually takes.</summary>
        AnimPoseRefused = 20,

        /// <summary>Anything else worth one line. <c>Note</c> carries the text.</summary>
        Note = 16,
    }

    /// <summary>
    /// Which side of the session this process is. Only the report uses it: the same key-space
    /// numbers mean opposite things on a host (it emits unit records and never receives them) and
    /// on a client (it receives them and must resolve them).
    /// </summary>
    public enum NetForensicsRole : byte
    {
        /// <summary>No session has said yet.</summary>
        Unknown = 0,
        Host = 1,
        Client = 2,
    }

    /// <summary>
    /// A bounded, typed recorder for the multiplayer chain, and the one report that answers
    /// "where did it break" without a debugger.
    ///
    /// <para><b>Why this exists.</b> Every play-test so far has produced the same class of report —
    /// "no enemies sync", "the host cannot see my weapon", "no bullets" — and every one of them is a
    /// <i>broken link in a chain</i>, not a wrong value. The panel's counters can say a link moved;
    /// they cannot say <b>which two identities are being compared</b>, and that is exactly what the
    /// failure is: the host names a unit by one hash and this machine holds it under another (or
    /// holds no id at all). A counter cannot print a set difference. This can.</para>
    ///
    /// <para><b>Why the key spaces and not just the counters.</b> "The client has no NPCs" has two
    /// completely different causes — the client's units never got an id (so the index is empty), or
    /// they got <i>different</i> ids (so the index is full of keys the host never names). Both read
    /// as <c>noUnit</c> climbing. The report prints <c>local</c>, <c>host</c> and <c>both</c>, so
    /// <c>local=137 host=142 both=0</c> and <c>local=0 host=142 both=0</c> are different sentences
    /// on one line.</para>
    ///
    /// <para><b>Why pure C#.</b> No <c>UnityEngine</c> type is referenced here, so the offline wall
    /// can execute the recorder and a mutation wall can prove the fixtures fail. A diagnostic that
    /// silently records nothing is worse than no diagnostic, and that is precisely the defect an
    /// offline test cannot otherwise catch.</para>
    ///
    /// <para><b>Why off by default and bounded.</b> Recording is a play-test tool, not a shipping
    /// feature: <see cref="Enabled"/> gates every entry point, so a disabled recorder costs one
    /// branch. Both the event ring and the two key sets are capped, because an unbounded set of
    /// every unit hash ever seen is a leak in a long session, and a dump that grows without bound is
    /// a dump nobody reads.</para>
    /// </summary>
    public static class NetForensics
    {
        /// <summary>How many events the ring keeps. Older events are overwritten, not dropped
        /// silently — <see cref="CountOf"/> counts every event ever recorded, so the dump can say
        /// "37 kept of 4212".</summary>
        public const int RingCapacity = 512;

        /// <summary>How many distinct hashes each key space keeps. A room of 300 NPCs fits; a
        /// pathological world is reported as truncated rather than as a leak.</summary>
        public const int KeyCapacity = 1024;

        /// <summary>
        /// Number of members in <see cref="NetForensicsLink"/>. Public so the fixture can assert it
        /// still matches the enum: adding a link without growing the counter array would silently
        /// lose that link's counts, and a silently missing count is the failure this whole file
        /// exists to prevent.
        /// </summary>
        public const int LinkCount = 21;

        private struct Event
        {
            public float Time;
            public NetForensicsLink Link;
            public ulong A;
            public ulong B;
            public int N;
            public string Note;
        }

        private static readonly Event[] _ring = new Event[RingCapacity];
        private static readonly int[] _counts = new int[LinkCount];
        private static readonly Dictionary<ulong, ulong> _hostRoomOf = new Dictionary<ulong, ulong>(KeyCapacity);
        private static readonly HashSet<ulong> _localHashes = new HashSet<ulong>();

        /// <summary>
        /// hash → the id's own debug string, for the samples only.
        ///
        /// <para><b>Why the dump needs it.</b> The last play-test's report printed
        /// <c>host-only sample: 0x215AADF85A28C89A</c>, and the only way to learn that this was
        /// <c>player:0</c> was to re-implement the project's FNV-1a in another language and hash
        /// candidate strings. <see cref="PFE.Core.Ids.EntityId.DebugString"/> already holds the readable
        /// id in memory; carrying it into the dump turns "these two hex numbers differ" into "the host
        /// calls it <c>player:0</c> and this machine has never heard of it".</para>
        ///
        /// <para>Bounded by <see cref="KeyCapacity"/> like the two key sets, and filled only when a
        /// caller passes a label, so a producer that has one pays one string reference and a producer
        /// that does not pays nothing.</para>
        /// </summary>
        private static readonly Dictionary<ulong, string> _labels = new Dictionary<ulong, string>(64);

        /// <summary>
        /// How many player slots <see cref="IsPlayerKey"/> recognizes. Re-exported from
        /// <see cref="EntityId.MaxPlayerSlots"/> so the report and the unit mirror cannot disagree about
        /// which hashes are player ids.
        /// </summary>
        public const int MaxPlayerSlots = EntityId.MaxPlayerSlots;

        /// <summary>
        /// True when <paramref name="hash"/> is one of the <c>player:N</c> ids.
        ///
        /// <para>Delegates to <see cref="EntityId.PlayerSlotOf"/>: the mirror needs the same answer on
        /// the same data path, and two implementations of one identity rule is how "the two machines
        /// minted different ids" becomes a plausible reading of a healthy session.</para>
        /// </summary>
        public static bool IsPlayerKey(ulong hash)
        {
            return EntityId.PlayerSlotOf(hash) >= 0;
        }

        /// <summary>
        /// How many of the host ids this machine received are player ids.
        ///
        /// <para><b>The number that stops the report crying wolf.</b> The play-test dump said
        /// <c>local 2 · host 1 · both 0</c> and the report concluded "the two machines minted DIFFERENT
        /// ids for the same NPCs". That was false: the single host id was <c>player:0</c> — the host's own
        /// local player — and this machine excludes its own player id by design, so an empty intersection
        /// was the only possible answer. It also sent the reader looking for an id-minting bug when the
        /// real defect was that five NPCs had no id at all. When this count equals
        /// <see cref="HostUnitCount"/> the intersection is uninformative and the report must say so.</para>
        /// </summary>
        public static int HostPlayerKeyCount
        {
            get
            {
                int players = 0;
                foreach (ulong hash in _hostRoomOf.Keys)
                {
                    if (IsPlayerKey(hash)) players++;
                }

                return players;
            }
        }

        private static int _written;
        private static int _next;
        private static int _hostKeyDropped;
        private static int _localKeyDropped;
        private static bool _hasStart;
        private static float _startedAt;
        private static int _generation;

        /// <summary>
        /// Bumped by <see cref="Reset"/>. A producer that only notes its keys when they <i>change</i>
        /// (the unit mirror notes the local set from its index, which is rebuilt rarely) must be able
        /// to tell "the recorder still holds what I gave it" from "the recorder was cleared under
        /// me". Without this the dump would print <c>local=0</c> — a lie — for a session that
        /// started recording after the index was already built.
        /// </summary>
        public static int Generation => _generation;

        /// <summary>Whether anything is recorded at all. Set by the Net tab; false by default so a
        /// shipping build pays one branch per call site and nothing else.</summary>
        public static bool Enabled;

        /// <summary>Which side this process is. Set by the session; only the report reads it.</summary>
        public static NetForensicsRole Role { get; private set; }

        /// <summary>How many events the ring currently holds (≤ <see cref="RingCapacity"/>).</summary>
        public static int EventCount => _written < RingCapacity ? _written : RingCapacity;

        /// <summary>How many events have been recorded since <see cref="Enable"/>, including those
        /// the ring has since overwritten and those recorded with <see cref="Bump"/>. This is the
        /// sum of the per-link counters, so it is the one number that cannot disagree with them.</summary>
        public static int EventsEver
        {
            get
            {
                int total = 0;
                for (int i = 0; i < LinkCount; i++) total += _counts[i];
                return total;
            }
        }

        /// <summary>Distinct host unit hashes seen, capped at <see cref="KeyCapacity"/>.</summary>
        public static int HostUnitCount => _hostRoomOf.Count;

        /// <summary>Distinct local unit hashes, capped at <see cref="KeyCapacity"/>.</summary>
        public static int LocalUnitCount => _localHashes.Count;

        /// <summary>How many hashes each side dropped because its set was full. Non-zero means the
        /// key-space numbers are a sample, and the dump says so.</summary>
        public static int HostKeysDropped => _hostKeyDropped;

        /// <inheritdoc cref="HostKeysDropped"/>
        public static int LocalKeysDropped => _localKeyDropped;

        /// <summary>How many hashes appear in <b>both</b> spaces. Zero is the whole answer to "the
        /// client and the host have separate instances": it means no host record can ever resolve
        /// here, whatever else is healthy.
        ///
        /// <para><b>Allocation-free on purpose.</b> The Net tab reads this on every IMGUI pass (at
        /// least twice a frame) while it is open, so copying the smaller set into a scratch
        /// <c>HashSet</c> — the obvious way to walk the smaller side — would allocate a thousand
        /// entries per frame. Both walks below use the collections' own struct enumerators.</para></summary>
        public static int SharedUnitCount
        {
            get
            {
                if (_hostRoomOf.Count == 0 || _localHashes.Count == 0) return 0;

                int shared = 0;
                if (_localHashes.Count <= _hostRoomOf.Count)
                {
                    foreach (ulong hash in _localHashes)
                    {
                        if (_hostRoomOf.ContainsKey(hash)) shared++;
                    }
                }
                else
                {
                    foreach (KeyValuePair<ulong, ulong> pair in _hostRoomOf)
                    {
                        if (_localHashes.Contains(pair.Key)) shared++;
                    }
                }
                return shared;
            }
        }

        /// <summary>Start recording, discarding anything already held. <paramref name="now"/> is the
        /// caller's clock (Unity passes <c>Time.unscaledTime</c>); the recorder never asks for one,
        /// so it stays pure.</summary>
        public static void Enable(float now)
        {
            Reset();
            Enabled = true;
            _hasStart = true;
            _startedAt = now;
        }

        /// <summary>Stop recording. The data stays readable so a session that has ended can still be
        /// dumped — which is exactly when the interesting failure is visible.</summary>
        public static void Disable()
        {
            Enabled = false;
        }

        /// <summary>Name this process's side, so the report can say what its own numbers mean.
        /// Deliberately outside <see cref="Reset"/>'s blast radius: the role is a fact about the
        /// process, not a recording.</summary>
        public static void SetRole(NetForensicsRole role)
        {
            Role = role;
        }

        /// <summary>Seconds since <see cref="Enable"/>, or 0 when it was never called.</summary>
        public static float Elapsed(float now)
        {
            return _hasStart ? now - _startedAt : 0f;
        }

        /// <summary>Discard every event, counter and hash, and return to the shipped state:
        /// <b>not recording</b>. A clear that left recording on would be the surprising half of a
        /// pair — <see cref="Disable"/> is the call that stops recording and keeps the data.</summary>
        public static void Reset()
        {
            for (int i = 0; i < _ring.Length; i++) _ring[i] = default;
            for (int i = 0; i < _counts.Length; i++) _counts[i] = 0;
            _hostRoomOf.Clear();
            _localHashes.Clear();
            _labels.Clear();
            _written = 0;
            _next = 0;
            _hostKeyDropped = 0;
            _localKeyDropped = 0;
            _hasStart = false;
            _startedAt = 0f;
            Enabled = false;
            _generation++;
        }

        /// <summary>
        /// Record one event. The counter for <paramref name="link"/> is incremented even after the
        /// ring has wrapped, so "how many times" survives a long session while "which ones" keeps
        /// only the most recent <see cref="RingCapacity"/>.
        /// </summary>
        public static void Mark(NetForensicsLink link, float now, ulong a = 0UL, ulong b = 0UL,
            int n = 0, string note = null)
        {
            if (!Enabled) return;

            int index = (int)link;
            if (index >= 0 && index < LinkCount) _counts[index]++;
            _written++;

            _ring[_next] = new Event { Time = now, Link = link, A = a, B = b, N = n, Note = note };
            _next = (_next + 1) % RingCapacity;
        }

        /// <summary>
        /// Count one occurrence <b>without</b> spending a ring slot.
        ///
        /// <para><b>Why this is separate from <see cref="Mark"/>.</b> A snapshot arrives 15–30 times
        /// a second; the ring holds 512 events. Recording every snapshot would evict every
        /// diagnostic event in under half a minute — the tool would erase its own evidence, and it
        /// would do so precisely in the sessions long enough to be worth dumping. High-frequency
        /// facts are therefore counters, and the ring is reserved for things that happen once or
        /// rarely.</para>
        /// </summary>
        public static void Bump(NetForensicsLink link)
        {
            if (!Enabled) return;

            int index = (int)link;
            if (index >= 0 && index < LinkCount) _counts[index]++;
        }

        /// <summary>
        /// Record that the host named <paramref name="hash"/> in <paramref name="roomHash"/>.
        /// Returns <b>true the first time</b> this hash is seen, which is what lets a caller record
        /// one unmatched-unit event per distinct hash instead of one per record per snapshot
        /// (a hundred NPCs at 15 Hz would otherwise flood the ring in three seconds).
        /// </summary>
        public static bool NoteHostUnit(ulong hash, ulong roomHash, string label = null)
        {
            if (!Enabled || hash == 0UL) return false;
            if (label != null) RememberLabel(hash, label);
            if (_hostRoomOf.ContainsKey(hash)) return false;

            if (_hostRoomOf.Count >= KeyCapacity)
            {
                _hostKeyDropped++;
                return false;
            }

            _hostRoomOf.Add(hash, roomHash);
            return true;
        }

        /// <summary>Record a unit hash this machine holds an id for. Returns true when it is new.</summary>
        public static bool NoteLocalUnit(ulong hash, string label = null)
        {
            if (!Enabled || hash == 0UL) return false;
            if (label != null) RememberLabel(hash, label);
            if (_localHashes.Contains(hash)) return false;

            if (_localHashes.Count >= KeyCapacity)
            {
                _localKeyDropped++;
                return false;
            }

            _localHashes.Add(hash);
            return true;
        }

        /// <summary>
        /// The host's own key space: the ids it puts on the wire.
        ///
        /// <para><b>Ignored unless this process is the host, and that guard is the whole point.</b>
        /// The projector is the host's producer; a client that also ticked one would add the host's
        /// ids to its own <c>local</c> set, which makes <c>shared</c> look healthy while nothing at
        /// all is being mirrored. A diagnostic that can report the healthy answer for the broken
        /// case is worse than no diagnostic, so the guard lives here rather than at the call site.</para>
        /// </summary>
        public static bool NoteProjectedUnit(ulong hash)
        {
            if (Role != NetForensicsRole.Host) return false;
            return NoteLocalUnit(hash);
        }

        /// <summary>How many times <paramref name="link"/> was recorded since
        /// <see cref="Enable"/>. Not bounded by the ring.</summary>
        public static int CountOf(NetForensicsLink link)
        {
            int index = (int)link;
            return index >= 0 && index < LinkCount ? _counts[index] : 0;
        }

        /// <summary>
        /// The one artefact a play-test produces: a compact, greppable report of the whole chain.
        ///
        /// <para><paramref name="header"/> is whatever identifies the run — role, port, build. It is
        /// passed in rather than read here so this file keeps no dependency on the session or on
        /// Unity, and so a fixture can assert the report body independently of it.</para>
        ///
        /// <para><paramref name="facts"/> are extra "key = value" lines the caller knows and this
        /// recorder does not (the mirror's index size, the projectile display's counters). They are
        /// emitted verbatim under their own heading.</para>
        /// </summary>
        public static string BuildReport(string header, IReadOnlyList<string> facts = null,
            float now = 0f)
        {
            _scalarNow = now;
            var text = new StringBuilder(4096);

            text.AppendLine("=== PFE net forensics ===========================================================");
            if (!string.IsNullOrEmpty(header)) text.AppendLine(header);
            text.Append("recording: ").Append(Elapsed(now).ToString("F1")).Append("s   enabled now: ")
                .Append(Enabled ? "yes" : "no")
                .Append("   events kept: ").Append(EventCount).Append('/').Append(RingCapacity)
                .Append(" of ").Append(EventsEver).AppendLine();

            AppendScalars(text);
            AppendFactScalars(text, facts);
            AppendIdentity(text);
            AppendCounters(text);
            AppendAnimation(text);
            AppendFacts(text, facts);
            AppendUnmatched(text);
            AppendTail(text);

            return text.ToString();
        }

        /// <summary>
        /// Every number this report is about, in one <c>key = value</c> block, for a machine rather than
        /// for a person.
        ///
        /// <para><b>Why a second rendering of the same counts.</b> The prose above is written for a
        /// human reading a failure, and it is deliberately shaped by that job — a verdict appears only
        /// when its precondition holds, an empty section says which of two opposite things is true. A
        /// checker that scraped that prose would inherit every one of those conditional branches as a
        /// parsing rule, and the day a branch changed the checker would go green against a file it no
        /// longer understood. So the prose keeps its judgement and this block carries the facts: one
        /// line per value, no conditionals, identical on both sides. <c>netcheck.py</c> reads only this
        /// block, and a key that is missing is a hard failure there rather than a default.</para>
        ///
        /// <para><b>Additive to the format, never a replacement.</b> Older dumps without this block
        /// still parse as prose; newer dumps carry both, and the two must agree because they are read
        /// from the same fields in the same call.</para>
        /// </summary>
        private static void AppendScalars(StringBuilder text)
        {
            text.AppendLine();
            text.AppendLine("-- scalars (key = value; read by tools/netcheck/netcheck.py) ---------------------");
            text.AppendLine("scalar.report_version  = 1");
            text.Append("scalar.role            = ").AppendLine(Role.ToString().ToLowerInvariant());
            text.Append("scalar.recording_s     = ").AppendLine(_hasStart ? Elapsed(_scalarNow).ToString("F2", CultureInfo.InvariantCulture) : "0.00");
            text.Append("scalar.enabled         = ").AppendLine(Enabled ? "1" : "0");
            text.Append("scalar.events_ever     = ").AppendLine(EventsEver.ToString(CultureInfo.InvariantCulture));
            text.Append("scalar.host_units      = ").AppendLine(HostUnitCount.ToString(CultureInfo.InvariantCulture));
            text.Append("scalar.local_units     = ").AppendLine(LocalUnitCount.ToString(CultureInfo.InvariantCulture));
            text.Append("scalar.shared_units    = ").AppendLine(SharedUnitCount.ToString(CultureInfo.InvariantCulture));
            text.Append("scalar.host_keys_dropped  = ").AppendLine(_hostKeyDropped.ToString(CultureInfo.InvariantCulture));
            text.Append("scalar.local_keys_dropped = ").AppendLine(_localKeyDropped.ToString(CultureInfo.InvariantCulture));

            for (int i = 0; i < LinkCount; i++)
            {
                text.Append("counter.").Append(((NetForensicsLink)i).ToString()).Append(" = ")
                    .AppendLine(_counts[i].ToString(CultureInfo.InvariantCulture));
            }
        }

        /// <summary>The clock the scalar block stamps <c>recording_s</c> with. Set by
        /// <see cref="BuildReport"/> so the block never invents a time of its own.</summary>
        private static float _scalarNow;

        private static void AppendIdentity(StringBuilder text)
        {
            text.AppendLine();
            text.AppendLine("-- identity key spaces -----------------------------------------------------------");

            int shared = SharedUnitCount;
            text.Append("local units with an id : ").Append(LocalUnitCount).AppendLine();
            text.Append("host unit hashes seen  : ").Append(HostUnitCount).AppendLine();
            text.Append("both                   : ").Append(shared).AppendLine();

            if (shared == 0 && (HostUnitCount > 0 || LocalUnitCount > 0))
            {
                // The single line that answers "host and client have separate instances".
                text.AppendLine("  <-- ZERO shared ids. No host record can resolve on this machine.");
                if (Role == NetForensicsRole.Host && HostUnitCount == 0)
                {
                    // A host emits unit records and never receives them, so "host=0" is the healthy
                    // state there and must not be reported as a fault. What the host CAN say is
                    // which ids it puts on the wire — and comparing that sample against the client's
                    // `host` sample is what separates a projector emitting the wrong ids from a
                    // client spawning different units.
                    text.AppendLine("      This process is the HOST: it emits unit records, it never receives them.");
                    text.AppendLine("      `local` is what it projects. Compare that sample against the CLIENT");
                    text.AppendLine("      dump's `host` sample: equal = the projector is fine and the client");
                    text.AppendLine("      spawned different ids; different = the projector is the broken link.");
                }
                else if (LocalUnitCount == 0)
                {
                    text.AppendLine("      local=0: this machine's units carry no EntityId at all, so the");
                    text.AppendLine("      mirror index is empty. Look at RoomUnitSpawner / EntityId.CreateForRoomSpawn.");
                }
                else if (HostUnitCount == 0)
                {
                    text.AppendLine("      host=0: no unit record ever arrived. Look at the wire, the room delta,");
                    text.AppendLine("      and whether the host projects any units at all (projUnits).");
                }
                else if (HostUnitCount > 0 && HostPlayerKeyCount == HostUnitCount)
                {
                    // The play-test that produced this branch: `local 2 · host 1 · both 0`, with the one
                    // host id being `player:0`. The generic "the two machines minted DIFFERENT ids"
                    // sentence below is wrong in that case — the intersection is empty because a player
                    // id is excluded locally by design, so it cannot say anything about NPC ids.
                    text.AppendLine("      Every host id received is a PLAYER id (player:N). The local player's own");
                    text.AppendLine("      id is excluded from `local` by design, so an empty intersection is the");
                    text.AppendLine("      EXPECTED state — it says nothing about NPC ids either way.");
                    text.AppendLine("      If enemies do not appear, the fault is upstream of the wire: check that the");
                    text.AppendLine("      host GAVE its NPCs ids (`projTick` id= vs live=, and `ids collisions=`).");
                }
                else
                {
                    text.AppendLine("      Both sides have ids and they do not overlap: the two machines minted");
                    text.AppendLine("      DIFFERENT ids for the same NPCs. Compare a sample below against the");
                    text.AppendLine("      host's own dump — same room, same spawnType, same index.");
                }
            }

            AppendSample(text, "host-only", HostOnly(12));
            AppendSample(text, "local-only", LocalOnly(12));

            if (_hostKeyDropped > 0 || _localKeyDropped > 0)
            {
                text.Append("  (truncated: ").Append(_hostKeyDropped).Append(" host / ")
                    .Append(_localKeyDropped).AppendLine(" local keys dropped — the counts above are a sample)");
            }
        }

        private static void AppendCounters(StringBuilder text)
        {
            text.AppendLine();
            text.AppendLine("-- counters (unbounded) ----------------------------------------------------------");

            bool any = false;
            for (int i = 0; i < LinkCount; i++)
            {
                if (_counts[i] == 0) continue;
                any = true;
                text.Append("  ").Append(((NetForensicsLink)i).ToString().PadRight(22))
                    .Append(_counts[i]).AppendLine();
            }

            if (!any) text.AppendLine("  (nothing recorded)");
        }

        /// <summary>
        /// The animation chain: did the pose arrive, and did the rig take it?
        ///
        /// <para>"No animation is playing when fire" is four different faults that all look like a
        /// frozen body, and the readback that used to answer it (<c>AnimStatesApplied</c>) counted
        /// <i>entering</i> the apply branch, not the rig accepting the pose — so a missing clip read
        /// as healthy. These four counters separate them: <see cref="NetForensicsLink.AnimPoseApplied"/>
        /// is the only healthy one, and each of the others names a different owner (host state
        /// table, body build, character definition).</para>
        /// </summary>
        private static void AppendAnimation(StringBuilder text)
        {
            int applied = CountOf(NetForensicsLink.AnimPoseApplied);
            int unknown = CountOf(NetForensicsLink.AnimPoseUnknown);
            int noRig = CountOf(NetForensicsLink.AnimPoseNoRig);
            int refused = CountOf(NetForensicsLink.AnimPoseRefused);

            text.AppendLine();
            text.AppendLine("-- animation chain (does the pose arrive, and does it take?) ---------------------");
            text.Append("poses applied by the rig     : ").Append(applied).AppendLine();
            text.Append("records with no usable pose : ").Append(unknown).AppendLine();
            text.Append("records with no rig         : ").Append(noRig).AppendLine();
            text.Append("poses the rig refused       : ").Append(refused).AppendLine();

            if (applied == 0 && (unknown > 0 || noRig > 0 || refused > 0))
            {
                text.AppendLine("  <-- NOT ONE POSE WAS DRAWN. The owner is the non-zero line above:");
                text.AppendLine("      `no usable pose` = the HOST is playing a state with no wire id (its");
                text.AppendLine("      RemoteAnimStateIds table, or its avatar source, not the wire).");
                text.AppendLine("      `no rig` = the remote body was built without an assembler.");
                text.AppendLine("      `refused` = the character definition has no such clip: the pose");
                text.AppendLine("      arrives and the body keeps its previous frame forever.");
            }
            else if (applied == 0 && unknown == 0 && noRig == 0 && refused == 0)
            {
                text.AppendLine("  (no pose was ever seen — no unit record carrying animation arrived at all)");
            }
        }

        private static void AppendFacts(StringBuilder text, IReadOnlyList<string> facts)
        {
            if (facts == null || facts.Count == 0) return;

            text.AppendLine();
            text.AppendLine("-- readbacks ---------------------------------------------------------------------");
            for (int i = 0; i < facts.Count; i++)
            {
                if (string.IsNullOrEmpty(facts[i])) continue;
                text.Append("  ").AppendLine(facts[i]);
            }
        }

        /// <summary>
        /// The caller's facts re-emitted as <c>fact.&lt;name&gt; = &lt;value&gt;</c> scalars.
        ///
        /// <para><b>Why the fact lines need a second form too.</b> The session publishes its readbacks
        /// as short human sentences (<c>projTick=… rooms=… live=…</c>), and a checker that regex-scraped
        /// those would be pinning the session's wording, not its numbers — a reordered or renamed
        /// counter would silently read as "absent" and the assertion built on it would become a check
        /// that cannot fail. Here the caller's <c>key=value</c> tokens are split once, by the producer,
        /// into one line per value.</para>
        ///
        /// <para>A token is only promoted when it is <c>name=value</c> with a plain identifier on the
        /// left, so prose in the same line (<c>first=(12,34)@0x01</c>, <c>error: …</c>) is skipped
        /// rather than mangled into a scalar a checker would then trust.</para>
        /// </summary>
        private static void AppendFactScalars(StringBuilder text, IReadOnlyList<string> facts)
        {
            if (facts == null || facts.Count == 0) return;

            for (int i = 0; i < facts.Count; i++)
            {
                string line = facts[i];
                if (string.IsNullOrEmpty(line)) continue;

                int at = 0;
                while (at < line.Length)
                {
                    while (at < line.Length && (line[at] == ' ' || line[at] == '|')) at++;
                    int start = at;
                    while (at < line.Length && line[at] != ' ' && line[at] != '|') at++;
                    if (at <= start) break;

                    string token = line.Substring(start, at - start);
                    int eq = token.IndexOf('=');
                    if (eq <= 0 || eq == token.Length - 1) continue;
                    if (!IsIdentifier(token, eq)) continue;

                    text.Append("fact.").Append(token, 0, eq).Append(" = ")
                        .AppendLine(token.Substring(eq + 1));
                }
            }
        }

        private static bool IsIdentifier(string token, int length)
        {
            for (int i = 0; i < length; i++)
            {
                char c = token[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_' ||
                          (i > 0 && c >= '0' && c <= '9');
                if (!ok) return false;
            }
            return true;
        }

        private static void AppendUnmatched(StringBuilder text)
        {
            text.AppendLine();
            text.AppendLine("-- unmatched host units (distinct, newest first) ---------------------------------");

            int shown = 0;
            for (int i = 0; i < EventCount && shown < 24; i++)
            {
                Event e = At(EventCount - 1 - i);
                if (e.Link != NetForensicsLink.UnmatchedUnit) continue;

                text.Append("  0x").Append(e.A.ToString("X16"))
                    .Append("  room 0x").Append(e.B.ToString("X16"))
                    .Append("  ").Append(e.Time.ToString("F1")).AppendLine("s");
                shown++;
            }

            if (shown == 0)
            {
                // "none" is not one fact: nothing arriving and everything resolving are opposite
                // diagnoses, and a section that says only "none" invites the wrong one.
                text.AppendLine(HostUnitCount == 0
                    ? "  (none — no unit record ever arrived from the host)"
                    : "  (none — no unmatched record was recorded; every host hash resolved)");
            }
        }

        private static void AppendTail(StringBuilder text)
        {
            text.AppendLine();
            text.AppendLine("-- recent events (oldest first) --------------------------------------------------");

            int count = EventCount;
            if (count == 0)
            {
                text.AppendLine("  (none)");
                return;
            }

            int first = count - 40 < 0 ? 0 : count - 40;
            for (int i = first; i < count; i++)
            {
                Event e = At(i);
                text.Append("  ").Append(e.Time.ToString("F2")).Append("s  ")
                    .Append(e.Link.ToString().PadRight(20));

                switch (e.Link)
                {
                    case NetForensicsLink.Note:
                        text.AppendLine(e.Note ?? string.Empty);
                        break;
                    case NetForensicsLink.BodyWeapon:
                        text.Append("hash 0x").Append(e.A.ToString("X16"))
                            .Append("  catalog=").Append(e.N).AppendLine();
                        break;
                    case NetForensicsLink.BodyArmFailed:
                        text.Append("hash 0x").Append(e.A.ToString("X16"))
                            .Append("  slot=").Append(e.N).Append("  reason=")
                            .AppendLine(ArmFailureReason(e.B));
                        break;
                    default:
                        text.Append("a=0x").Append(e.A.ToString("X16"))
                            .Append("  b=0x").Append(e.B.ToString("X16"))
                            .Append("  n=").Append(e.N);
                        if (!string.IsNullOrEmpty(e.Note)) text.Append("  ").Append(e.Note);
                        text.AppendLine();
                        break;
                }
            }
        }

        /// <summary>Name a <see cref="NetForensicsLink.BodyArmFailed"/> reason code. Codes rather
        /// than strings in the ring keep the event a fixed 40 bytes; the names live here, once.</summary>
        public static string ArmFailureReason(ulong code)
        {
            switch (code)
            {
                case 0UL: return "catalog miss (hash not in PfeRemoteWeaponCatalog)";
                case 1UL: return "definition is unarmed";
                case 2UL: return "no IProjectileFactory in the body context";
                case 3UL: return "no weapon mount on the body";
                default: return "unknown (" + code + ")";
            }
        }

        private static Event At(int logicalIndex)
        {
            // `_next` points at the slot the next write will overwrite, so the oldest live event is
            // there — and the ring is only full once `_written` has passed the capacity.
            int count = EventCount;
            int start = count < RingCapacity ? 0 : _next;
            return _ring[(start + logicalIndex) % RingCapacity];
        }

        private static List<string> HostOnly(int limit)
        {
            var result = new List<string>(limit);
            foreach (ulong hash in _hostRoomOf.Keys)
            {
                if (_localHashes.Contains(hash)) continue;
                result.Add(Sample(hash));
            }
            result.Sort(StringComparer.Ordinal);
            if (result.Count > limit) result.RemoveRange(limit, result.Count - limit);
            return result;
        }

        private static List<string> LocalOnly(int limit)
        {
            var result = new List<string>(limit);
            foreach (ulong hash in _localHashes)
            {
                if (_hostRoomOf.ContainsKey(hash)) continue;
                result.Add(Sample(hash));
            }
            result.Sort(StringComparer.Ordinal);
            if (result.Count > limit) result.RemoveRange(limit, result.Count - limit);
            return result;
        }

        /// <summary>Keep a hash's readable id, bounded. A caller with no id string passes nothing.</summary>
        private static void RememberLabel(ulong hash, string label)
        {
            if (string.IsNullOrEmpty(label)) return;
            if (_labels.Count >= KeyCapacity && !_labels.ContainsKey(hash)) return;
            _labels[hash] = label;
        }

        /// <summary>A sample entry: the hash, and its readable id when one was ever supplied.</summary>
        private static string Sample(ulong hash)
        {
            string hex = "0x" + hash.ToString("X16");
            return _labels.TryGetValue(hash, out string label) && !string.IsNullOrEmpty(label)
                ? hex + " (" + label + ")"
                : hex;
        }

        private static void AppendSample(StringBuilder text, string label, List<string> sample)
        {
            if (sample.Count == 0) return;
            text.Append("  ").Append(label).Append(" sample: ");
            for (int i = 0; i < sample.Count; i++)
            {
                if (i > 0) text.Append(' ');
                text.Append(sample[i]);
            }
            text.AppendLine();
        }
    }
}
