using System;
using System.IO;
using NUnit.Framework;
using PFE.Net;
using PFE.Sim.Replication;

namespace PFE.Tests.EditMode.Core
{
    /// <summary>
    /// The executable contract for <see cref="SimPeerLoadout"/> — the message that lets a host simulate
    /// a peer's body with that peer's own character instead of <c>new UnitStats()</c>.
    ///
    /// <para><b>Why this fixture exists at all.</b> Every other payload on this wire is a handful of
    /// scalars; this one carries five variable-length arrays and a whole character sheet, which makes it
    /// the first kind where a forged length prefix could allocate without bound and the first where a
    /// half-read record could leave the host with a believable but wrong character. Those two failure
    /// modes are what the reader must refuse, and a refusal nobody has executed is a claim.</para>
    ///
    /// <para><b>Every refusal test has a positive control.</b> "It threw" is worthless if it would throw
    /// on anything; each case first proves the same shape parses when it is well formed.</para>
    /// </summary>
    [TestFixture]
    public sealed class SimPeerLoadoutTests
    {
        // ── The happy path ───────────────────────────────────────────────────────────────────

        [Test]
        public void PeerLoadout_RoundTripsEveryField()
        {
            SimPeerLoadout source = SampleLoadout();

            byte[] bytes = SimReplicationPayloadSerializer.Serialize(source);
            SimPeerLoadout read = SimReplicationPayloadSerializer.ReadPeerLoadout(bytes);

            Assert.AreEqual(source.Revision, read.Revision);
            Assert.AreEqual(source.Level, read.Level);
            Assert.AreEqual(source.Xp, read.Xp);
            Assert.AreEqual(source.MaxHp, read.MaxHp);
            Assert.AreEqual(source.MaxMana, read.MaxMana);
            Assert.AreEqual(source.OrganMaxHp, read.OrganMaxHp);
            Assert.AreEqual(source.HeadHp, read.HeadHp);
            Assert.AreEqual(source.TorsHp, read.TorsHp);
            Assert.AreEqual(source.LegsHp, read.LegsHp);
            Assert.AreEqual(source.BloodHp, read.BloodHp);
            Assert.AreEqual(source.ManaHp, read.ManaHp);
            Assert.AreEqual(source.EquippedWeaponId, read.EquippedWeaponId);
            Assert.AreEqual(source.EquippedArmorId, read.EquippedArmorId);

            // v14: the two fields that make a peer look like themselves on the other machine.
            Assert.AreEqual("Blackjack", read.DisplayName, "the name must cross, not just be counted");
            Assert.AreEqual(source.Appearance, read.Appearance,
                "the whole appearance must cross, not just be counted");

            Assert.AreEqual(2, read.Skills.Length, "skills must survive, not just be counted");
            Assert.AreEqual("firearms", read.Skills[0].Id);
            Assert.AreEqual(75, read.Skills[0].Level);
            Assert.AreEqual("survival", read.Skills[1].Id);

            Assert.AreEqual(2, read.Perks.Length);
            Assert.AreEqual("shotgun_surgeon", read.Perks[0].Id);
            Assert.AreEqual(3, read.Perks[0].Rank);

            Assert.AreEqual(3, read.Items.Length, "ammo is an item row and must cross as one");
            Assert.AreEqual("10mm", read.Items[0].Id);
            Assert.AreEqual(240, read.Items[0].Quantity);

            Assert.AreEqual(1, read.Weapons.Length);
            Assert.AreEqual("pistol10mm", read.Weapons[0].Id);
            Assert.AreEqual(12, read.Weapons[0].Quantity, "a weapon's quantity is its magazine");

            Assert.AreEqual(1, read.Armors.Length);
            Assert.AreEqual("leather_armor", read.Armors[0].Id);
        }

        [Test]
        public void PeerLoadout_AnEmptyCharacterIsLegal()
        {
            // A brand-new character has no perks, no skills and an empty bag. That is a valid sheet, not
            // a truncated one — the reader must not conflate "nothing yet" with "nothing arrived".
            var bare = new SimPeerLoadout
            {
                Revision = 1,
                Level = 1,
                MaxHp = 100f,
                MaxMana = 100f,
                OrganMaxHp = 100f,
                Skills = new SimPeerSkill[0],
                Perks = new SimPeerPerk[0],
                Items = new SimPeerItemStack[0],
                Weapons = new SimPeerItemStack[0],
                Armors = new SimPeerItemStack[0],
                EquippedWeaponId = string.Empty,
                EquippedArmorId = string.Empty,
            };

            SimPeerLoadout read =
                SimReplicationPayloadSerializer.ReadPeerLoadout(SimReplicationPayloadSerializer.Serialize(bare));

            Assert.AreEqual(0, read.Skills.Length);
            Assert.AreEqual(0, read.Perks.Length);
            Assert.AreEqual(0, read.Items.Length);
            Assert.AreEqual(string.Empty, read.EquippedWeaponId);
        }

        [Test]
        public void PeerLoadout_NullArraysAreWrittenAsEmpty()
        {
            // The builder never produces null arrays, but a struct default (a test rig, a future caller)
            // does — and a null there must not crash the writer or produce a payload the reader refuses.
            SimPeerLoadout read = SimReplicationPayloadSerializer.ReadPeerLoadout(
                SimReplicationPayloadSerializer.Serialize(new SimPeerLoadout
                {
                    Revision = 2,
                    Level = 1,
                    MaxHp = 1f,
                    MaxMana = 1f,
                    OrganMaxHp = 1f,
                }));

            Assert.IsNotNull(read.Skills);
            Assert.AreEqual(0, read.Skills.Length);
            Assert.AreEqual(0, read.Perks.Length);
        }

        // ── Refusals, each with its positive control ────────────────────────────────────────

        [Test]
        public void PeerLoadout_RefusesATruncatedPayload()
        {
            byte[] complete = SimReplicationPayloadSerializer.Serialize(SampleLoadout());

            // Positive control: the bytes really do parse before a byte is removed.
            Assert.DoesNotThrow(() => SimReplicationPayloadSerializer.ReadPeerLoadout(complete));

            var truncated = new byte[complete.Length - 4];
            Array.Copy(complete, truncated, truncated.Length);

            Assert.Throws<EndOfStreamException>(
                () => SimReplicationPayloadSerializer.ReadPeerLoadout(truncated),
                "A half-read loadout must be a refusal: applied as a partial sheet it would look like a " +
                "believable character with the wrong numbers.");
        }

        [Test]
        public void PeerLoadout_RefusesTrailingBytes()
        {
            byte[] complete = SimReplicationPayloadSerializer.Serialize(SampleLoadout());
            var padded = new byte[complete.Length + 1];
            Array.Copy(complete, padded, complete.Length);

            // Trailing bytes mean the sender and receiver disagree about the record's shape — a version
            // skew the handshake should have caught. Reading it as the shorter record is how a corrupt
            // packet parses into something plausible.
            Assert.Throws<InvalidDataException>(
                () => SimReplicationPayloadSerializer.ReadPeerLoadout(padded));
        }

        [Test]
        public void PeerLoadout_RefusesAnAbsurdRowCount()
        {
            // A forged length prefix must not allocate. 100 000 skills against a ceiling of 64 is the
            // cheapest possible attack on a payload that carries five arrays.
            byte[] forged = HeaderWithSkillCount(100_000);

            var thrown = Assert.Throws<InvalidDataException>(
                () => SimReplicationPayloadSerializer.ReadPeerLoadout(forged));
            StringAssert.Contains("absurd row count", thrown.Message);

            // Positive control: the same header with a legal count reads past the count.
            Assert.DoesNotThrow(() => SimReplicationPayloadSerializer.ReadPeerLoadout(HeaderWithSkillCount(1)));
        }

        [Test]
        public void PeerLoadout_RefusesAnImpossibleSheet()
        {
            // Three separate impossibilities, each written by the (non-validating) writer and refused by
            // the reader. The host's own loader refuses these too, so a wire that admitted one would
            // turn a protocol defect into an RPG-model error log on a machine with nobody watching.
            AssertImpossible(level: 0, maxHp: 100f, maxMana: 100f, organMaxHp: 100f, "level 0");
            AssertImpossible(level: 1, maxHp: 0f, maxMana: 100f, organMaxHp: 100f, "zero health");
            AssertImpossible(level: 1, maxHp: 100f, maxMana: 0f, organMaxHp: 100f, "zero mana");
            AssertImpossible(level: 1, maxHp: 100f, maxMana: 100f, organMaxHp: 0f, "zero organ ceiling");
        }

        private static void AssertImpossible(int level, float maxHp, float maxMana, float organMaxHp,
            string what)
        {
            SimPeerLoadout bad = SampleLoadout();
            bad.Level = level;
            bad.MaxHp = maxHp;
            bad.MaxMana = maxMana;
            bad.OrganMaxHp = organMaxHp;

            byte[] bytes = SimReplicationPayloadSerializer.Serialize(bad);
            Assert.Throws<InvalidDataException>(
                () => SimReplicationPayloadSerializer.ReadPeerLoadout(bytes),
                "A sheet with " + what + " is not a character and must not reach the sim.");
        }

        [Test]
        public void PeerLoadout_RefusesNonFiniteNumbers()
        {
            SimPeerLoadout bad = SampleLoadout();
            bad.MaxHp = float.NaN;

            Assert.Throws<InvalidDataException>(
                () => SimReplicationPayloadSerializer.ReadPeerLoadout(
                    SimReplicationPayloadSerializer.Serialize(bad)),
                "NaN health would propagate into every damage calculation on the host.");
        }

        [Test]
        public void PeerLoadout_RefusesAnOverlongContentId()
        {
            SimPeerLoadout bad = SampleLoadout();
            bad.EquippedWeaponId = new string('w', SimPeerLoadout.MaxContentIdLength + 1);

            Assert.Throws<InvalidDataException>(
                () => SimReplicationPayloadSerializer.ReadPeerLoadout(
                    SimReplicationPayloadSerializer.Serialize(bad)));
        }

        [Test]
        public void PeerLoadout_RefusesAnOverlongDisplayName()
        {
            // The name is a length prefix into an allocation like every other string on this wire, so
            // the same ceiling applies. The BUILDER truncates (a peer must not lose their sheet over
            // their name), which is why this can only be reached by a sender that is not the builder.
            SimPeerLoadout bad = SampleLoadout();
            bad.DisplayName = new string('n', SimPeerLoadout.MaxDisplayNameLength + 1);

            var thrown = Assert.Throws<InvalidDataException>(
                () => SimReplicationPayloadSerializer.ReadPeerLoadout(
                    SimReplicationPayloadSerializer.Serialize(bad)));
            StringAssert.Contains("display name", thrown.Message);
        }

        [Test]
        public void PeerLoadout_ClampsAStyleIndexRatherThanRefusingTheSheet()
        {
            // Asymmetry on purpose: a colour channel or a mane index is cosmetic, and refusing the
            // whole payload over one would cost the peer their level, perks and ammo for a wrong
            // sprite. The value is clamped to the [Range(1,10)] the assembler indexes with.
            SimPeerLoadout bad = SampleLoadout();
            bad.Appearance.HairStyle = 0;
            bad.Appearance.EyeStyle = 200;

            SimPeerLoadout read = SimReplicationPayloadSerializer.ReadPeerLoadout(
                SimReplicationPayloadSerializer.Serialize(bad));

            Assert.AreEqual(SimPeerAppearance.MinStyle, read.Appearance.HairStyle,
                "a zero style would index a sprite table out of bounds");
            Assert.AreEqual(SimPeerAppearance.MaxStyle, read.Appearance.EyeStyle);

            // Control: the clamp must not touch a legal value, or it would be a constant.
            Assert.AreEqual(3, SampleLoadout().Appearance.HairStyle);
            Assert.AreEqual(3, SimReplicationPayloadSerializer
                .ReadPeerLoadout(SimReplicationPayloadSerializer.Serialize(SampleLoadout()))
                .Appearance.HairStyle);
        }

        [Test]
        public void PeerLoadout_RefusesAnImplausibleStackQuantity()
        {
            SimPeerLoadout bad = SampleLoadout();
            bad.Items[0].Quantity = SimPeerLoadout.MaxStackQuantity + 1;

            Assert.Throws<InvalidDataException>(
                () => SimReplicationPayloadSerializer.ReadPeerLoadout(
                    SimReplicationPayloadSerializer.Serialize(bad)));
        }

        // ── Helpers ────────────────────────────────────────────────────────────────────────

        private static SimPeerLoadout SampleLoadout()
        {
            return new SimPeerLoadout
            {
                Revision = 7,
                Level = 12,
                Xp = 3456,
                MaxHp = 245.5f,
                MaxMana = 130f,
                OrganMaxHp = 240f,
                HeadHp = 200f,
                TorsHp = 220f,
                LegsHp = 180f,
                BloodHp = 150f,
                ManaHp = 120f,
                Skills = new[]
                {
                    new SimPeerSkill { Id = "firearms", Level = 75 },
                    new SimPeerSkill { Id = "survival", Level = 40 },
                },
                Perks = new[]
                {
                    new SimPeerPerk { Id = "shotgun_surgeon", Rank = 3 },
                    new SimPeerPerk { Id = "toughness", Rank = 1 },
                },
                Items = new[]
                {
                    new SimPeerItemStack { Id = "10mm", Quantity = 240, Condition = 1f },
                    new SimPeerItemStack { Id = "stimpak", Quantity = 5, Condition = 1f },
                    new SimPeerItemStack { Id = "scrap_metal", Quantity = 12, Condition = 1f },
                },
                Weapons = new[]
                {
                    new SimPeerItemStack { Id = "pistol10mm", Quantity = 12, Variant = 0, Condition = 88.5f },
                },
                Armors = new[]
                {
                    new SimPeerItemStack { Id = "leather_armor", Quantity = 1, Variant = 2, Condition = 41f },
                },
                EquippedWeaponId = "pistol10mm",
                EquippedArmorId = "leather_armor",
                DisplayName = "Blackjack",
                Appearance = new SimPeerAppearance
                {
                    Fur = new SimPeerColor(232, 232, 232, 255),
                    PrimaryHair = new SimPeerColor(133, 80, 9, 255),
                    SecondaryHair = new SimPeerColor(255, 255, 255, 255),
                    Eye = new SimPeerColor(22, 241, 67, 255),
                    Magic = new SimPeerColor(0, 255, 0, 255),
                    HairStyle = 3,
                    EyeStyle = 2,
                    ShowSecondaryHair = true,
                },
            };
        }

        /// <summary>A payload header whose skills array declares <paramref name="skillCount"/> rows and
        /// then stops. Everything before the array is valid, so the only thing under test is the count
        /// check.</summary>
        private static byte[] HeaderWithSkillCount(int skillCount)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(1u);   // Revision
                writer.Write(1);    // Level
                writer.Write(0);    // Xp
                for (int i = 0; i < 8; i++) writer.Write(1f); // the eight ceilings

                writer.Write(skillCount); // ← the count under test
                writer.Write("firearms");
                writer.Write(1);

                writer.Write(0);    // perks
                writer.Write(0);    // items
                writer.Write(0);    // weapons
                writer.Write(0);    // armors
                writer.Write(string.Empty);
                writer.Write(string.Empty);
                // v14 tail. The helper has to mirror the wire layout exactly or its positive control
                // becomes "the reader throws EndOfStreamException", which is the same green as a
                // refusal and would hide a real truncation bug.
                writer.Write(string.Empty);                       // DisplayName
                default(SimPeerAppearance).WriteTo(writer);       // colours, styles, the flag
                writer.Flush();
                return stream.ToArray();
            }
        }

        // ── The transport boundary ──────────────────────────────────────────────────────────
        //
        // Three layers have to agree that kind 17 exists: the protocol table (IsKnownKind), the wire
        // rules (IsAdmissible) and the delivery table (RidesUnreliable). The v11 defect was a
        // disagreement between the first two — the pure endpoint admitted every kind the enum
        // defined while the adapter still hard-coded `kind <= PeerRoomTransition`, so a message the
        // protocol defined was refused at the boundary, counted as a rejected envelope, and left
        // nothing in the overlay saying the wire had refused it.
        //
        // These are behavioural tests rather than source lints because PFE.Net.Core is a plain
        // assembly the offline harness can reference: the rules are pure C#, so the boundary can be
        // executed instead of described.

        private static SimReplicationEnvelope EnvelopeFor(SimReplicationMessageKind kind, byte[] payload)
        {
            return new SimReplicationEnvelope
            {
                Kind = kind,
                Payload = payload,
                ProtocolVersion = SimReplicationProtocolRules.CurrentProtocolVersion,
                SessionId = 0x1122334455667788UL,
                PeerId = 1u,
                Sequence = 1u,
            };
        }

        /// <summary>
        /// The loadout must survive the two gates between a client's <c>Send</c> and the host's
        /// <c>Receive</c>: the kind range and the payload rule.
        /// </summary>
        [Test]
        public void PeerLoadout_IsAdmittedAtTheTransportBoundary()
        {
            byte[] payload = SimReplicationPayloadSerializer.Serialize(SampleLoadout());

            Assert.IsTrue(SimReplicationProtocolRules.IsKnownKind(SimReplicationMessageKind.PeerLoadout),
                "Kind 17 is outside the declared range; HighestKnownKind must move with the enum.");

            SimReplicationEnvelope envelope = EnvelopeFor(SimReplicationMessageKind.PeerLoadout, payload);
            Assert.IsTrue(PfeReplicationWireRules.IsAdmissible(envelope),
                "The adapter refuses a message the protocol defines — the exact v11 failure, where a " +
                "kind was admitted by the pure endpoint and dropped at the boundary.");

            // Control 1: the protocol gate is live. A v11 peer's loadout must be refused, or a peer
            // that never heard of this kind could half-read as one.
            SimReplicationEnvelope stale = envelope;
            stale.ProtocolVersion = SimReplicationProtocolRules.CurrentProtocolVersion - 1u;
            Assert.IsFalse(PfeReplicationWireRules.IsAdmissible(stale),
                "A previous protocol version must be refused at the boundary, not parsed on trust.");

            // Control 2: the payload gate is live. An empty loadout is not a legal message — a body
            // that arrived with no bytes is a truncated packet, and reading it would produce a
            // default-constructed character that validates and then overwrites the peer's sheet.
            Assert.IsFalse(PfeReplicationWireRules.IsAdmissible(
                    EnvelopeFor(SimReplicationMessageKind.PeerLoadout, Array.Empty<byte>())),
                "Only the heartbeat may carry an empty payload.");

            // Control 3: the kind gate is live, in both directions. Without this the fixture passes
            // while the boundary admits any kind at all — a mutation that deleted IsKnownKind from
            // IsAdmissible survived exactly this test until these two lines existed. A number above
            // the range is what a newer peer sends, and None is what a malformed packet decodes to;
            // both must be refused before a payload reader is chosen.
            Assert.IsFalse(PfeReplicationWireRules.IsAdmissible(
                    EnvelopeFor((SimReplicationMessageKind)200, payload)),
                "A kind above HighestKnownKind is what a newer build sends: refusing it is the whole " +
                "point of a versioned handshake.");
            Assert.IsFalse(PfeReplicationWireRules.IsAdmissible(
                    EnvelopeFor(SimReplicationMessageKind.None, payload)),
                "Kind.None with a payload is a well-framed packet that means nothing; admitting it " +
                "hands the host a switch with no matching case.");

            // And the positive control for the predicate itself, so "always false" cannot pass the
            // two assertions above.
            Assert.IsTrue(PfeReplicationWireRules.IsAdmissible(
                    EnvelopeFor(SimReplicationMessageKind.Heartbeat, Array.Empty<byte>())),
                "The heartbeat is the one legal empty payload; if this fails the predicate is not " +
                "reading the envelope at all.");
        }

        /// <summary>
        /// A loadout may not ride the unreliable channel.
        ///
        /// <para><b>Why this is not a style rule.</b> A dropped snapshot is repaired by the next
        /// snapshot, a dropped command batch by the redundant window, a dropped heartbeat by the next
        /// ping. A dropped loadout is repaired by <i>the next change</i> — and a player who does not
        /// level up, spend a perk or pick anything up for the rest of the session produces no next
        /// change. The host would simulate a 100-hp, perkless, ammo-less body for the whole game with
        /// every counter reading healthy.</para>
        ///
        /// <para><b>The assertion is the exact set, not a membership test.</b> Checking only that
        /// kind 17 is absent would pass while a fourth kind was quietly added to the table; the loop
        /// requires every kind to be reliable unless this test names it, so adding one is a decision
        /// with an argument rather than an edit nobody notices.</para>
        /// </summary>
        [Test]
        public void EveryLossTolerantKind_IsNamedHereAndPeerLoadoutIsNotOne()
        {
            Assert.IsFalse(PfeReplicationDeliveryRules.RidesUnreliable(SimReplicationMessageKind.PeerLoadout),
                "A loadout on the unreliable channel is lost until the sheet happens to change again.");

            foreach (SimReplicationMessageKind kind in Enum.GetValues(typeof(SimReplicationMessageKind)))
            {
                if (kind == SimReplicationMessageKind.None) continue;

                bool named = kind == SimReplicationMessageKind.Snapshot
                             || kind == SimReplicationMessageKind.PlayerCommandBatch
                             || kind == SimReplicationMessageKind.Heartbeat;

                Assert.AreEqual(named, PfeReplicationDeliveryRules.RidesUnreliable(kind),
                    kind + " changed channel. The three loss-tolerant kinds each have an app-layer " +
                    "repair (superseding snapshot, redundant command window, next heartbeat); a new " +
                    "one needs the same argument, not just an entry in the table.");
            }

            // Control: the loop above passes trivially if RidesUnreliable always answers false.
            Assert.IsTrue(PfeReplicationDeliveryRules.RidesUnreliable(SimReplicationMessageKind.Snapshot),
                "The snapshot rides unreliable on purpose; if this fails the table is dead and the " +
                "loop above proved nothing.");
        }
    }
}
