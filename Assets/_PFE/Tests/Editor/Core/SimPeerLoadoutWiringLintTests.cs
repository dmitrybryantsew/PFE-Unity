using System;
using System.IO;
using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Core
{
    /// <summary>
    /// The wiring guards for the peer-loadout slice: the chain that turns "here is my character" into a
    /// host-simulated body with that character's stats, perks, ammo and a checkable inventory.
    ///
    /// <para><b>Why a lint and not a behavioural test.</b> Every link in this chain is a call from one
    /// <c>MonoBehaviour</c> to another — the session's <c>Update</c> to the builder, the applier to a
    /// body's <c>CharacterStats</c>, the body to its weapon mount. This project's offline harness cannot
    /// construct a <c>MonoBehaviour</c> at all (<c>AddComponent</c> throws <c>SecurityException: ECall
    /// methods must be packaged into a system module</c>), so none of it can be executed there. The
    /// arithmetic behind each call is covered elsewhere: the payload by <c>SimPeerLoadoutTests</c>, the
    /// inventory rules by <c>PfePeerInventoryMirrorTests</c>, the stat derivation by the RPG model's own
    /// fixtures. What is left — and what actually fails in practice — is whether the call is <i>there</i>.</para>
    ///
    /// <para><b>Why the failure mode is worth a whole fixture.</b> A missing link is silent in a way
    /// almost nothing else is. The host still builds a body; it simply builds it with
    /// <c>new UnitStats()</c>, which is 100 hp, no armour and no perks. Every counter reads healthy, the
    /// session looks joined, and the symptom is "the numbers feel wrong", which no assertion anywhere
    /// would have caught. Three comments in the shipping code recorded that state as owed before this
    /// slice existed.</para>
    ///
    /// <para><b>Every positive assertion is scoped to the method that must contain it.</b> A body-wide
    /// <c>Does.Contain</c> is satisfied by the code that survives a mutant: an assertion that
    /// <c>HandlePeerLoadout(</c> appears anywhere in the host passes while the dispatch case calls
    /// something else, because the method declaration contains the same text.</para>
    /// </summary>
    [TestFixture]
    public class SimPeerLoadoutWiringLintTests
    {
        private const string CodecFile = "PfeReplicationCodec.cs";
        private const string DeliveryRulesFile = "PfeReplicationDeliveryRules.cs";
        private const string WireFile = "PfeFishNetWire.cs";
        private const string SessionFile = "PfeReplicationSession.cs";
        private const string ApplierFile = "PfePeerLoadoutApplier.cs";
        private const string BuilderFile = "PfePeerLoadoutBuilder.cs";
        private const string BodyFile = "PfeRemoteBody.cs";
        private const string InteractSinkFile = "PfeInteractSink.cs";
        private const string LootHandlerFile = "PfeLootAndLandReplicationHandler.cs";

        private const string HostPath = "Sim/Replication/SimReplicationHost.cs";
        private const string ClientPath = "Sim/Replication/SimReplicationClient.cs";
        private const string MountPath = "Systems/Weapons/EnemyWeaponMount.cs";
        private const string ContainerPath = "Systems/Map/Rendering/ContainerPropPresenter.cs";
        private const string DoorPath = "Systems/Map/Rendering/DoorPropPresenter.cs";

        private static string Root => SourceLint.ProjectRoot();

        private static string AdapterDir => Path.Combine(Root, "Assets", "PfeNet");

        private static string NetCoreDir => Path.Combine(AdapterDir, "Core");

        /// <summary>
        /// A source under <c>Assets/PfeNet</c>, comments and literals both removed.
        ///
        /// <para><b>Literals must go.</b> The applier logs a sentence that names every field this
        /// fixture asserts on ("level {n}, hp {n}, {n} perks ... ammo mirror armed"). With literals kept,
        /// a mutant that deleted the entire <c>Debug.Log</c> argument list would still satisfy a
        /// presence check — the assertion would be reading the log line, not the code.</para>
        /// </summary>
        private static string ReadAdapter(string file)
        {
            string full = Path.Combine(AdapterDir, file);
            if (!File.Exists(full)) full = Path.Combine(NetCoreDir, file);
            Assert.IsTrue(File.Exists(full),
                "Adapter source missing: " + file + ". If it moved, this fixture must be updated rather " +
                "than left to fail as a missing-path error that reads like a broken lint.");
            return StripChecked(File.ReadAllText(full));
        }

        private static string ReadPfe(string relativePath)
        {
            return SourceLint.ReadStripped(relativePath);
        }

        private static string StripChecked(string raw)
        {
            string stripped = SourceLint.StripCommentsAndStrings(raw);

            // Control on the stripper itself. Every target here carries `///` documentation, and
            // `///` appears nowhere in their code, so a stripper that stopped working is visible.
            Assert.That(stripped, Does.Not.Contain("///"),
                "The comment stripper did not strip; every assertion in this fixture could then be " +
                "satisfied by a comment — including the comments that name the very calls it checks.");
            return stripped;
        }

        private static void AssertContains(string source, string needle, string why)
        {
            Assert.That(source, Does.Contain(needle), why);
        }

        private static void AssertAbsent(string source, string needle, string why)
        {
            Assert.That(source, Does.Not.Contain(needle), why);
        }

        /// <summary>
        /// The parameter list of the method that <paramref name="marker"/> opens, from the marker up to
        /// the opening brace.
        ///
        /// <para><b>Why this exists.</b> <see cref="SourceLint.MethodBody"/> brace-matches, so it starts
        /// at the first <c>{</c> after the signature — the parameter list is not in the slice it
        /// returns. A lint that asserted a parameter through <c>MethodBody</c> could therefore never
        /// pass, whatever the code said: the assertion was unfalsifiable in the wrong direction, which
        /// is the same defect as a condition no input can falsify, just wearing a green-looking test.
        /// </para>
        /// </summary>
        private static string SignatureOf(string source, string marker)
        {
            int at = source.IndexOf(marker, StringComparison.Ordinal);
            Assert.IsTrue(at >= 0,
                "Lint target signature not found: " + marker + ". A rename must update this fixture " +
                "rather than quietly drop the method from coverage.");
            int open = source.IndexOf('{', at);
            Assert.IsTrue(open > at, "No body after " + marker);
            return source.Substring(at, open - at);
        }

        private static int CountOf(string source, string needle)
        {
            int count = 0;
            int index = 0;
            while ((index = source.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += needle.Length;
            }

            return count;
        }

        /// <summary>
        /// The statements belonging to one <c>case</c> label, up to its <c>break;</c>.
        ///
        /// <para><b>Why not <see cref="SourceLint.MethodBody"/>.</b> That helper brace-matches, and a
        /// bare <c>case</c> block has no braces: it would run from the label to the next <c>{</c>
        /// anywhere below — the <c>catch</c> block two lines later — and return a slice that looks like
        /// a body and contains the wrong code. An assertion satisfied by a neighbouring block is the
        /// shape of a green test that means nothing.</para>
        /// </summary>
        private static string CaseBlock(string source, string label)
        {
            int at = source.IndexOf(label, StringComparison.Ordinal);
            Assert.IsTrue(at >= 0,
                $"Lint target case not found: {label}. A rename must update this fixture rather than " +
                "quietly drop the case from coverage.");

            int end = source.IndexOf("break;", at, StringComparison.Ordinal);
            Assert.IsTrue(end > at, "No break; after " + label + " — the slice would run into the next case.");

            return source.Substring(at, end - at);
        }

        // ── Control ─────────────────────────────────────────────────────────────────────────

        [Test]
        public void Control_EveryPredicateInThisFixtureCanFail()
        {
            Assert.Throws<AssertionException>(
                () => AssertContains("void Spawn() { }", "__NO_SUCH_SYMBOL__", "control"),
                "A presence check that cannot fail is not a guard.");

            Assert.Throws<AssertionException>(
                () => AssertAbsent("void Spawn() { Load(); }", "Load();", "control"),
                "An absence check that cannot fail is not a control.");

            Assert.Throws<AssertionException>(
                () => SourceLint.MethodBody("void Spawn() { }", "void Missing("),
                "MethodBody must refuse a signature it cannot find, or a rename reads as coverage.");

            // The case slicer is the subtle one: prove it returns ONE case and not the whole switch.
            string host = ReadPfe(HostPath);
            string heartbeat = CaseBlock(host, "case SimReplicationMessageKind.Heartbeat:");
            AssertContains(heartbeat, "HandleHeartbeat(", "The slice must contain its own case's call.");
            AssertAbsent(heartbeat, "HandlePeerLoadout(",
                "The slice ran past its break; every case assertion below would then be satisfiable by " +
                "a sibling case, which is exactly how a phase regression survived in this project before.");
        }

        // ── The kind range is declared once ──────────────────────────────────────────────────

        /// <summary>
        /// The v11 defect, restated as an invariant: the transport boundary must not own a second copy
        /// of the kind range. When it did (<c>kind &lt;= PeerRoomTransition</c>), every kind added after
        /// that literal was admitted by the pure endpoint and dropped by the adapter — the host counted
        /// a refused envelope and nothing anywhere said the wire had refused a message the protocol
        /// defines.
        /// </summary>
        [Test]
        public void TheKindRangeIsDeclaredOnceAndTheAdapterDelegates()
        {
            string codec = ReadAdapter(CodecFile);
            string known = SourceLint.MethodBody(codec, "public static bool IsKnownKind(");

            AssertContains(known, "SimReplicationProtocolRules.IsKnownKind",
                "The boundary must ask the protocol table. A local comparison here is the second copy " +
                "of the range, and it is the one that silently drops a new kind.");

            AssertAbsent(known, "SimReplicationMessageKind.",
                "Naming any kind inside the boundary's IsKnownKind is the defect itself: a hard-coded " +
                "ceiling is what made every v11 kind invisible on the wire.");

            // The delivery table is the other half of "which kinds exist". It must not re-enumerate
            // either — its job is one predicate about loss tolerance, not a kind census.
            string delivery = ReadAdapter(DeliveryRulesFile);
            string rides = SourceLint.MethodBody(delivery, "public static bool RidesUnreliable(");
            AssertAbsent(rides, "PeerLoadout",
                "A loadout on the unreliable channel is lost until the sheet happens to change again, " +
                "and a player who never levels up produces no next change.");
            AssertContains(rides, "Snapshot",
                "Positive control: the loss-tolerant set is still enumerated here, so the absence above " +
                "is not an empty slice.");

            // And the FishNet adapter's own copy of that set, which is a separate table on purpose
            // (PFE.Net.Core cannot see FishNet, so the two cannot share a constant).
            string wire = ReadAdapter(WireFile);
            string wireRides = SourceLint.MethodBody(wire, "private static bool RidesUnreliable(");
            AssertAbsent(wireRides, "PeerLoadout",
                "The adapter would route the loadout unreliably while the delivery table said reliable; " +
                "the two tables are compared by name for exactly this reason.");
            AssertContains(wireRides, "Heartbeat",
                "Positive control for the adapter's table.");
        }

        // ── Host: the envelope reaches a sink ───────────────────────────────────────────────

        /// <summary>
        /// A kind that is admitted but not dispatched is the same defect one layer up: the host accepts
        /// the envelope, the switch falls through to <c>default</c>, and the loadout is counted as a
        /// rejected envelope with no hint that the dispatch was the missing link.
        /// </summary>
        [Test]
        public void HostDispatchReachesTheLoadoutSink()
        {
            string host = ReadPfe(HostPath);

            string dispatch = CaseBlock(host, "case SimReplicationMessageKind.PeerLoadout:");
            AssertContains(dispatch, "HandlePeerLoadout(",
                "The case must call the handler; a case that exists and does nothing is invisible in " +
                "every counter.");

            string handler = SourceLint.MethodBody(host, "private void HandlePeerLoadout(");

            AssertContains(handler, "ReadPeerLoadout(",
                "The handler must read the payload through the strict reader, which is the only place " +
                "the impossible-sheet refusals live.");

            AssertContains(handler, "_loadoutSink == null",
                "The null sink must be refused and counted rather than dereferenced — the same shape " +
                "as the room-transition sink, where a host that admits a kind it cannot consume strands " +
                "every peer in the first room.");

            AssertContains(handler, "_loadoutSink.OnPeerLoadout(",
                "Reading the payload and never handing it on is the whole slice doing nothing.");

            AssertContains(handler, "IsNewer(",
                "A replayed or out-of-order announcement must be refused by revision, or a stale sheet " +
                "could overwrite a newer one on a lossy reorder.");

            // The watermark must advance BEFORE the staleness refusal: the stream really did carry the
            // envelope, and refusing to advance would make the next message look out of order too.
            int watermark = handler.IndexOf("peer.ClientEnvelopeSequence = envelope.Sequence;", StringComparison.Ordinal);
            int stale = handler.IndexOf("StaleLoadoutCount++;", StringComparison.Ordinal);
            Assert.GreaterOrEqual(watermark, 0, "The per-peer watermark is not advanced at all.");
            Assert.GreaterOrEqual(stale, 0, "The stale path is not counted, so a replay storm is silent.");
            Assert.Less(watermark, stale,
                "The watermark must advance before the revision check, or one refused replay makes " +
                "every later message from that peer look out of order and be dropped as well.");
        }

        // ── Client: the sheet is actually announced ─────────────────────────────────────────

        /// <summary>
        /// The client half. A <c>SendPeerLoadout</c> with no production caller is the exact "API with
        /// zero readers" shape this project has already paid for once (F-05: the entity-id registry had
        /// no production reader and every fixture still passed).
        /// </summary>
        [Test]
        public void TheClientAnnouncesItsSheetOnJoinAndOnChange()
        {
            string session = ReadAdapter(SessionFile);

            string update = SourceLint.MethodBody(session, "private void Update()");
            AssertContains(update, "PumpLocalLoadout();",
                "The pump must be driven from Update. OnGUI does not run under -nographics, so anything " +
                "a headless harness reads has to be pumped from here.");

            string pump = SourceLint.MethodBody(session, "private void PumpLocalLoadout()");

            AssertContains(pump, "PfePeerLoadoutBuilder.TryBuild(",
                "The pump must build from the live player, not from a cached sheet.");
            AssertContains(pump, "_client.SendPeerLoadout(",
                "Building a payload and never sending it is the whole slice doing nothing.");
            AssertContains(pump, "!_client.IsJoined",
                "Only a joined client announces; sending before the join would be refused and counted " +
                "as a rejected envelope on a healthy session.");

            // The change detector must compare the ENCODED bytes: the struct owns arrays, so a
            // hand-written equality would silently stop covering any field added later.
            AssertContains(pump, "SameBytes(",
                "Unchanged sheets must not be re-sent every poll, and the comparison must be over the " +
                "bytes that would be sent rather than a field list that can go stale.");

            // A reconnect must re-announce: the cache is what suppresses a duplicate send, and it
            // outlives the client it was populated for.
            string ensure = SourceLint.MethodBody(session, "private void EnsureClient()");
            AssertContains(ensure, "_lastLoadoutBytes = null;",
                "A new client with the old byte cache never announces its sheet, so the host simulates " +
                "a body it has no character for — the failure is invisible because nothing was refused.");
        }

        // ── Host: the sheet and the economy land on the body ────────────────────────────────

        [Test]
        public void TheApplierBuildsASheetAndArmsTheEconomy()
        {
            string applier = ReadAdapter(ApplierFile);
            string apply = SourceLint.MethodBody(applier, "public void OnPeerLoadout(");

            // The per-body half moved into ApplyToBody so the live path and the late-body path cannot
            // drift; the assertions follow it there. Scoping them to OnPeerLoadout would have gone red
            // on the refactor, and scoping them to the FILE would let a call in either path satisfy
            // an assertion about the other.
            string toBody = SourceLint.MethodBody(applier, "private void ApplyToBody(");

            AssertContains(toBody, "EnsureCharacterSheet(",
                "Without a CharacterStats the peer body keeps its 100 hp / no-perk defaults, which is " +
                "the exact state this slice exists to end.");
            AssertContains(toBody, "LoadSaveData(",
                "A sheet that is created and never fed is an empty character with the right type.");
            AssertContains(toBody, "AttachWeaponEconomy(",
                "The mount still could not spend the peer's ammo, which is the second of the three " +
                "gaps the source comments recorded.");

            // Mirror first. A drop can be validated before the peer's body exists; a body-first order
            // would lose the inventory for that window.
            int mirror = apply.IndexOf(".Replace(", StringComparison.Ordinal);
            int touched = apply.IndexOf("ApplyToBody(", StringComparison.Ordinal);
            Assert.GreaterOrEqual(mirror, 0, "The mirror is never replaced, so the host has no inventory.");
            Assert.GreaterOrEqual(touched, 0, "OnPeerLoadout never reaches the body.");
            Assert.Less(mirror, touched,
                "The mirror must be replaced before the body is touched: a slot with no body yet still " +
                "has to answer drop validation correctly.");

            // The sheet must be both the stat source and the mana source — two different objects would
            // let the mount's damage multipliers and its mana pool describe different characters.
            string body = ReadAdapter(BodyFile);
            string attach = SourceLint.MethodBody(body, "public void AttachWeaponEconomy(");
            AssertContains(attach, "_ammoSource = ammo;",
                "The ammo source must be remembered on the body, not only handed to the mount once — " +
                "every later re-arm reads the field.");
            AssertContains(attach, "TryArmMount(",
                "Re-arming immediately is the point: deferring until the peer happens to fire again " +
                "leaves their first shots on the training path.");
        }

        /// <summary>
        /// The last link: the body has the peer's sources and the mount has to receive them.
        /// <c>EnemyWeaponMount.Initialize</c> took no sources at all before this slice and hard-coded
        /// <c>npcOwner: true</c>.
        /// </summary>
        [Test]
        public void TheBodyHandsThePeersEconomyToTheMount()
        {
            string body = ReadAdapter(BodyFile);
            string arm = SourceLint.MethodBody(body, "private void TryArmMount(");

            AssertContains(arm, "_ammoSource, _statSource, _manaSource",
                "The mount is built from the peer's three sources in one expression; dropping any one " +
                "of them silently reverts that behaviour to the pre-slice defaults.");
            AssertAbsent(arm, "ammoSource: null",
                "Passing a literal null here would compile, arm, and spend nothing.");

            string mount = ReadPfe(MountPath);
            string init = SourceLint.MethodBody(mount, "public void Initialize(");

            AssertContains(init, "bool npcOwner = ammoSource == null;",
                "AS3 branches on owner.player in WThrow.getAmmo(): the player's inventory item versus " +
                "the NPC's own four-round counter. npcOwner must follow the ammo source.");

            AssertAbsent(init, "npcOwner: true",
                "A hard-coded true sends a peer that HAS an inventory down the NPC counter branch, so " +
                "their announced ammo is ignored — and the mount reports itself armed and healthy.");
        }

        [Test]
        public void EnemyMountSetsAutomaticTrigger_ForNonPlayerWeapons()
        {
            // CMB-01 / Weapon.as:339-342 — every non-player weapon is constructed with
            // `this.auto = true`, so the semi-auto click debounce never blocks an enemy. The mount
            // must set it for every non-player owner while leaving remote player bodies (IsPlayer)
            // on the click-edge debounce their FireHeld commands rely on.
            string mount = ReadPfe(MountPath);
            string init = SourceLint.MethodBody(mount, "public void Initialize(");

            AssertContains(init, "IsPlayer",
                "The automatic-trigger rule must be gated on the owner being the player, matching " +
                "Weapon.as:339 `if(!param1.player)`.");
            AssertContains(init, "AutomaticTrigger = true",
                "EnemyWeaponMount.Initialize must set WeaponRuntimeState.AutomaticTrigger for " +
                "non-player mounts; without it enemies with rapid > 6 fire once per trigger window.");
        }

        // ── Host: the same gun, not merely the same weapon id ────────────────────────────────
        //
        // The announced sheet repeats every half second while a peer fires (the magazine and the wear
        // are in the payload), and every accepted announcement used to re-arm the mount. Initialize
        // builds a fresh controller and a fresh WeaponRuntimeState, so RotUp (the recoil the shot
        // angle is computed from) and CurrentDurability (the wear fraction spread is scaled by) were
        // reset twice a second mid-burst, while the peer's own gun accumulated both.

        [Test]
        public void ARepeatedAnnouncementDoesNotRebuildTheGun()
        {
            string body = ReadAdapter(BodyFile);
            string attach = SourceLint.MethodBody(body, "public void AttachWeaponEconomy(");

            AssertContains(attach, "MountedTierChanged()",
                "Without the tier comparison a re-announcement either rebuilds for nothing (resetting " +
                "recoil and wear) or misses a genuine weapon-tier change.");
            AssertContains(attach, "_weaponMount.IsArmed",
                "The guard must also let a mount that is NOT armed through, or a transient arm failure " +
                "is never retried by the next announcement.");

            int guard = attach.IndexOf("MountedTierChanged()", StringComparison.Ordinal);
            int arm = attach.IndexOf("TryArmMount(_mountedWeaponHash)", StringComparison.Ordinal);
            Assert.GreaterOrEqual(guard, 0, "the change guard moved; this lint must follow it");
            Assert.GreaterOrEqual(arm, 0, "AttachWeaponEconomy no longer arms the mount at all");
            Assert.Less(guard, arm,
                "The guard must be evaluated BEFORE the re-arm. Reading it afterwards is a rebuild with " +
                "a comment saying it is not one.");

            string tier = SourceLint.MethodBody(body, "private bool MountedTierChanged(");
            AssertContains(tier, "AnnouncedVariant(",
                "The comparison must come from the announced instance, not from the hash: the hash " +
                "names the weapon id, which does not change when the same id is picked up at a new tier.");
        }

        [Test]
        public void TheMountedGunCarriesThePeersTierAndWear()
        {
            string body = ReadAdapter(BodyFile);
            string arm = SourceLint.MethodBody(body, "private void TryArmMount(");

            AssertContains(arm, "TryGetWeaponInstance(",
                "The tier and the wear ride the announcement and used to be dropped: the host mounted " +
                "the base row at full durability.");
            AssertContains(arm, "WeaponVariantStats.Effective(def, variant)",
                "The tier's own <char> node overrides deviation, projectilesPerShot, rapid, recoilFrames " +
                "and maxDurability — mounting the base row fires a different gun.");
            AssertContains(arm, "state.CurrentDurability = Mathf.Clamp(",
                "A worn gun must arrive worn: Breaking() scales spread by up to 3x and also gates the " +
                "jam chance and the damage multiplier.");
            AssertContains(arm, "effective.maxDurability",
                "The wear must be clamped into the TIER's ceiling — a tier-1 gun has its own maxDurability.");

            // The initial state must be built from the effective definition, not the base one.
            AssertContains(arm, "armable ? effective : null",
                "The mount must be initialised with the tier-resolved definition.");
        }

        // ── Host: the round's own ballistics reach the peer's gun ───────────────────────────

        [Test]
        public void TheMountIsGivenAnAmmoResolver()
        {
            string body = ReadAdapter(BodyFile);
            string arm = SourceLint.MethodBody(body, "private void TryArmMount(");
            AssertContains(arm, "_ammoResolver)",
                "The mount must receive the resolver; a null one silently drops the round's precision, " +
                "damage, pierce and extraDurabilityCost terms.");

            string mount = ReadPfe(MountPath);
            // The parameter lives in the SIGNATURE, which MethodBody does not return (it starts at the
            // opening brace), so this half reads the signature slice directly.
            string initSig = SignatureOf(mount, "public void Initialize(");
            AssertContains(initSig, "IAmmoResolver ammoResolver = null",
                "The mount needs the parameter; without it the body has nothing to pass.");

            string init = SourceLint.MethodBody(mount, "public void Initialize(");
            AssertContains(init, "ammoResolver: ammoResolver",
                "A hard-coded null in the factory call is the defect this guards: it compiles, arms and " +
                "quietly fires every round with the weapon's own numbers.");
            AssertAbsent(init, "ammoResolver: null",
                "A literal null here reverts the peer's gun to the NPC training path.");

            // The producer: the session has the container, the body context is the only way in.
            string session = ReadAdapter(SessionFile);
            string build = SourceLint.MethodBody(session, "private void BuildBody(");
            AssertContains(build, "new PFE.Systems.Weapons.ContentRegistryAmmoResolver(registry)",
                "The resolver must be built from the container's ContentRegistry — the same table the " +
                "player's own loadout resolves rounds through, so a modded round behaves identically.");
            AssertContains(build, "context.AmmoResolver = _ammoResolver;",
                "Resolving it and never handing it to the context is the same as not resolving it.");
        }

        [Test]
        public void ReArmingReleasesWhatTheLastArmBuilt()
        {
            string mount = ReadPfe(MountPath);
            string init = SourceLint.MethodBody(mount, "public void Initialize(");

            int dispose = init.IndexOf("DisposeWeapon();", StringComparison.Ordinal);
            int build = init.IndexOf("_controller = factoryBuilder.Create(", StringComparison.Ordinal);
            Assert.GreaterOrEqual(dispose, 0,
                "Initialize must tear the previous weapon down first; it is called again on a swap.");
            Assert.GreaterOrEqual(build, 0, "the controller build moved; this lint must follow it");
            Assert.Less(dispose, build,
                "Disposing after the build would destroy the controller that was just created.");

            string teardown = SourceLint.MethodBody(mount, "private void DisposeWeapon(");
            AssertContains(teardown, "_controller?.Dispose();",
                "A controller owns timers and a state; leaving it alive leaks both.");
            AssertContains(teardown, "Destroy(_presenter.gameObject)",
                "The old code leaked a new 'vis' child per arm — the peer's gun was drawn twice, " +
                "offset by a frame of easing.");
            AssertContains(teardown, "Destroy(_meleeVolume.gameObject)",
                "The melee volume is built the same way and leaks the same way.");
        }

        // ── Host: an injured peer's trauma reaches its body ──────────────────────────────────

        /// <summary>
        /// <c>trauma_head</c>'s <c>mazilAdd</c> is <c>+5</c> at stage 2 and <c>+15</c> at stage 3, and it
        /// is applied by <c>ApplyTraumaModifiers</c>, which reads <c>headSt</c>. Nothing derived the
        /// stages on the save-load path, so a head-injured peer's body came back with a tighter cone
        /// than the character whose sheet it was simulating — a spread divergence that appeared only
        /// after an injury, which is exactly the shape of report that never reproduces in a test.
        /// </summary>
        [Test]
        public void TheSaveLoadPathReDerivesTheOrganStages()
        {
            string stats = ReadPfe("Systems/RPG/CharacterStats.cs");
            string apply = SourceLint.MethodBody(stats, "public void ApplyRpgSaveData(");

            AssertContains(apply, "SeedSkillIds();",
                "FromCharacterStats saves only NON-ZERO skills, so a cleared dictionary drops every " +
                "authored skill at level 0 — and a level-0 skill still contributes its v0 base value.");

            int organ = apply.IndexOf("headHp = data.headHp;", StringComparison.Ordinal);
            int stage = apply.IndexOf("headSt = PFE.Sim.RPG.OrganStageRules.StageFor(headHp, inMaxHP);",
                StringComparison.Ordinal);
            int recalc = apply.LastIndexOf("RecalculateStats();", StringComparison.Ordinal);

            Assert.GreaterOrEqual(organ, 0, "the organ values must still be restored from the save");
            Assert.GreaterOrEqual(stage, 0,
                "Without re-deriving headSt the trauma perk is never applied and the peer's spread " +
                "diverges — the whole point of this guard.");
            Assert.GreaterOrEqual(recalc, 0, "the recalc that applies trauma moved; follow it");

            Assert.Less(organ, stage,
                "The stage must be derived from the RESTORED organ health, not from the component's " +
                "born-with values.");
            Assert.Less(stage, recalc,
                "The recalculation must come after the stages: ApplyTraumaModifiers reads them, so the " +
                "other order applies last load's trauma to this load's health.");

            Assert.AreEqual(2, CountOf(apply, "RecalculateStats();"),
                "Two passes are load-bearing: the first derives inMaxHP for the saved level (organ " +
                "fractions are preserved against it), the second applies the trauma now that the " +
                "stages exist. One pass means one of the two is missing.");
        }

        // ── Host: the peer's perks reach the roll ───────────────────────────────────────────

        /// <summary>
        /// The third recorded gap: <c>PfeInteractSink</c> passed no actor, so
        /// <c>SecurityRuntime.ReadActor</c> answered with AS3's unknown-actor defaults and every
        /// perk-dependent lock/trap roll ran as if the opener had no skills.
        /// </summary>
        [Test]
        public void TheInteractSinkHandsThePeerTheirOwnBody()
        {
            string sink = ReadAdapter(InteractSinkFile);

            Assert.AreEqual(3, CountOf(sink, "RemoteActorFor(body)"),
                "All call sites — the container, the door, and the non-door world object — must pass " +
                "the actor. One missing is exactly the shape of the gap: chests would roll perks and " +
                "doors or terminals would not, or the reverse, and neither would be counted.");

            string resolve = SourceLint.MethodBody(sink, "private static GameObject RemoteActorFor(");
            AssertContains(resolve, "body.HasCharacterSheet",
                "A body with no sheet must resolve to null (the unknown-actor defaults) rather than to " +
                "some other player's body: one player's lockpicking must not open another's doors.");
            AssertContains(resolve, "body.Unit.gameObject",
                "The actor handed to SecurityRuntime must be the PEER's body, which is where their " +
                "CharacterStats lives.");

            string container = ReadPfe(ContainerPath);
            string open = SourceLint.MethodBody(container, "public bool InteractHost(");
            AssertContains(open, "PerformOpen(user)",
                "The presenter must forward the actor into the open, or the sink's work stops at the " +
                "signature and the roll still sees nobody.");

            string door = ReadPfe(DoorPath);
            string toggle = SourceLint.MethodBody(door, "public bool InteractHost(");
            AssertContains(toggle, "RunActOsn(user)",
                "Same for the door: the actor has to reach actOsn, which is where the trap and lock " +
                "rolls are.");
        }

        // ── Host: drops are validated, grants are credited ──────────────────────────────────

        /// <summary>
        /// The inventory mirror is only a real fix if the two loot paths consult it. A mirror that is
        /// maintained and never read is a counter that proves nothing.
        /// </summary>
        [Test]
        public void DropsAreValidatedAgainstTheMirrorAndGrantsAreCredited()
        {
            string loot = ReadAdapter(LootHandlerFile);

            string take = SourceLint.MethodBody(loot, "public void OnTakeDrop(");
            AssertContains(take, "CreditGrant(",
                "The floor drop is already despawned when the grant is sent, so the mirror is the only " +
                "record that the peer holds the item; without the credit their next drop of it looks " +
                "like a duplication and is refused.");

            string drop = SourceLint.MethodBody(loot, "public void OnDropItem(");

            AssertContains(drop, "MirrorFor(slot)",
                "The drop must be paid for out of the host's mirror of what that peer announced.");
            AssertContains(drop, "TryConsumeDrop(",
                "Reading the mirror and not consuming from it lets one item be dropped repeatedly.");
            AssertContains(drop, "mirror.Revision != 0U",
                "A peer who never announced has nothing to check against: the drop must be allowed but " +
                "counted as UNVALIDATED, never silently counted as checked.");
            AssertContains(drop, "_lootDropsUnvalidated++",
                "The unvalidated path must be counted, or 'the mirror is armed' and 'the mirror is " +
                "empty' look identical in the overlay.");
        }
    }
}
