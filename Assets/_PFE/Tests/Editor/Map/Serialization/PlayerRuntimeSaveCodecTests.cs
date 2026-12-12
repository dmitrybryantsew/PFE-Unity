using System.Collections.Generic;
using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Sim.Status;
using PFE.Systems.Effects;
using PFE.Systems.Map.Serialization;

namespace PFE.Tests.Map.Serialization
{
    /// <summary>
    /// Pins the player's <b>runtime</b> save round trip — <see cref="PlayerRuntimeSaveCodec"/>.
    ///
    /// <para><b>The defect class this guards.</b> A save used to carry position, health, progression,
    /// gear, the pet and identity, and none of the transient state the player is actually in. Reloading
    /// therefore cured radiation (a permanent hp ceiling, so losing it is strictly a buff), healed every
    /// wound, cleared poison and deleted every timed effect. None of that is visible in a diff — the
    /// fields simply were not written — which is why it survived so long. Every test here fails if the
    /// corresponding field stops being captured or restored.</para>
    ///
    /// <para><b>Why these run offline.</b> <see cref="SaveManager"/> is a <c>MonoBehaviour</c> reached
    /// only through a live scene, and <c>JsonUtility</c> is an ECall outside the editor, so nothing in
    /// it can be executed by a headless fixture. The transforms live in a Unity-free static class for
    /// exactly this reason, and the effect runtime is driven through plain-C# fakes (the same technique
    /// <c>ActiveEffectSetTests</c> uses) so the arrange step cannot throw
    /// <c>SecurityException: ECall methods must be packaged into a system module</c>.</para>
    /// </summary>
    [TestFixture]
    public class PlayerRuntimeSaveCodecTests
    {
        // ── Fixtures ──────────────────────────────────────────────────────────

        /// <summary>
        /// A plain-C# effect template. The asset type is a <c>ScriptableObject</c>, which can only be
        /// instantiated inside a running editor — a fixture that builds one that way can be arranged
        /// only in the editor, and a test whose arrange step cannot run has no way to go red.
        /// </summary>
        private sealed class TestEffectTemplate : IEffectTemplate
        {
            public string effectId { get; set; }
            public EffectType type { get; set; }
            public int durationTicks { get; set; }
            public bool forever { get; set; }
            public float value { get; set; }
            public bool add { get; set; }
            public string afterEffectId { get; set; }
            public int lvl1 { get; set; }
            public int lvl2 { get; set; }
            public int lvl3 { get; set; }
            public string[] deletesOnStart { get; set; }
            public EffectParam[] effects { get; set; }
        }

        /// <summary>A resolver over a fixed dictionary — the <c>AllData.d.eff.(@id == id)</c> stand-in.</summary>
        private sealed class FakeDefinitions : IEffectDefinitionResolver
        {
            private readonly Dictionary<string, IEffectTemplate> _byId = new();

            public FakeDefinitions Add(string id, int durationTicks = 30)
            {
                _byId[id] = new TestEffectTemplate
                {
                    effectId = id,
                    type = EffectType.Timed,
                    durationTicks = durationTicks,
                    forever = false,
                };
                return this;
            }

            public IEffectTemplate Resolve(string effectId)
            {
                if (string.IsNullOrEmpty(effectId))
                {
                    return null;
                }

                return _byId.TryGetValue(effectId, out IEffectTemplate d) ? d : null;
            }
        }

        /// <summary>Records callbacks without doing any work, so an assertion cannot be satisfied by
        /// the host computing anything itself.</summary>
        private sealed class FakeHost : IEffectHost
        {
            public void OnEffectStarted(ActiveEffect effect, ActiveEffectSet set) { }
            public void OnEffectEnded(ActiveEffect effect, ActiveEffectSet set) { }
            public void OnEffectPayload(ActiveEffect effect, ActiveEffectSet set) { }
            public void OnEffectStepVisual(ActiveEffect effect, ActiveEffectSet set) { }
            public void OnEffectParamsChanged(ActiveEffectSet set) { }
        }

        private static ActiveEffectSet NewSet(params string[] definitionIds)
        {
            var defs = new FakeDefinitions();
            for (int i = 0; i < definitionIds.Length; i++)
            {
                defs.Add(definitionIds[i]);
            }

            return new ActiveEffectSet(new FakeHost(), defs);
        }

        private static UnitStatusData Status(float cut = 0f, float poison = 0f, int stun = 0, int frames = 0)
        {
            return new UnitStatusData
            {
                Cut = cut,
                Poison = poison,
                Stun = stun,
                FramesSinceDamage = frames,
            };
        }

        // ── Capture ───────────────────────────────────────────────────────────

        [Test]
        public void Capture_WritesEveryCounterItWasGiven()
        {
            var data = PlayerRuntimeSaveCodec.Capture(
                rad: 42f,
                drad2: 1.5f,
                status: Status(cut: 7f, poison: 3f, stun: 12, frames: 9),
                effects: NewSet("burning"));

            Assert.AreEqual(42f, data.rad, "radiation (the hp ceiling) was not captured");
            Assert.AreEqual(1.5f, data.drad2, "the in-flight radiation hit was not captured");
            Assert.AreEqual(7f, data.cut, "the bleed accumulator was not captured");
            Assert.AreEqual(3f, data.poison, "the venom accumulator was not captured");
            Assert.AreEqual(12, data.stun, "remaining stun frames were not captured");
            Assert.AreEqual(9, data.framesSinceDamage,
                "the shared wound-tick countdown was not captured — without it a bleeding player " +
                "takes both ticks on the first frame after a reload instead of on their cadence");
        }

        [Test]
        public void Capture_ReusesTheTargetItWasGiven()
        {
            var target = new PlayerRuntimeSaveData();
            var returned = PlayerRuntimeSaveCodec.Capture(1f, 2f, Status(cut: 3f), null, target);

            Assert.AreSame(target, returned, "Capture allocated a new block instead of filling the one given");
            Assert.AreEqual(3f, target.cut);
        }

        // ── The absent / empty distinction ────────────────────────────────────

        [Test]
        public void IsEmpty_TrueForACleanPlayer()
        {
            var clean = PlayerRuntimeSaveCodec.Capture(0f, 0f, Status(), NewSet());

            Assert.IsTrue(PlayerRuntimeSaveCodec.IsEmpty(clean),
                "a player standing in a clean room was reported as carrying runtime state, so every " +
                "save would write an all-zero block and the 'this file predates the feature' signal " +
                "would be lost the moment this landed");
        }

        [TestCase(1f, 0f, 0f, 0f, 0)]
        [TestCase(0f, 1f, 0f, 0f, 0)]
        [TestCase(0f, 0f, 1f, 0f, 0)]
        [TestCase(0f, 0f, 0f, 1f, 0)]
        [TestCase(0f, 0f, 0f, 0f, 1)]
        public void IsEmpty_FalseWhenAnySingleCounterIsSet(
            float rad, float drad2, float cut, float poison, int stun)
        {
            var data = PlayerRuntimeSaveCodec.Capture(rad, drad2, Status(cut, poison, stun, 0), NewSet());

            Assert.IsFalse(PlayerRuntimeSaveCodec.IsEmpty(data),
                $"a block carrying rad={rad} drad2={drad2} cut={cut} poison={poison} stun={stun} " +
                "was reported as empty, so that state would not be written at all");
        }

        /// <summary>
        /// <c>framesSinceDamage</c> alone is genuinely nothing, and <c>IsEmpty</c> must say so.
        ///
        /// <para>The countdown has exactly one reader, <c>UnitStatusMath</c>, and it is gated on
        /// <c>state.HasWound</c> — so with <c>cut</c> and <c>poison</c> both zero the value is never
        /// consumed. Treating it as content would write an all-zero-but-one block into every save, which
        /// is what destroys the "this file predates the feature" signal that a null block carries. This
        /// test exists because the omission looks like a bug until the reader is checked, and a later
        /// "fix" that adds the field would silently break that signal.</para>
        /// </summary>
        [Test]
        public void IsEmpty_IgnoresTheWoundTickCounterWhichIsInertWithoutAWound()
        {
            var data = PlayerRuntimeSaveCodec.Capture(0f, 0f, Status(frames: 42), NewSet());

            Assert.AreEqual(42, data.framesSinceDamage, "the countdown must still be CAPTURED");
            Assert.IsTrue(PlayerRuntimeSaveCodec.IsEmpty(data),
                "a lone wound-tick countdown was treated as content, so every save of a clean player " +
                "would carry a runtime block and the absent/empty distinction would be lost");
        }

        [Test]
        public void IsEmpty_FalseWhenAnEffectIsActive()
        {
            ActiveEffectSet set = NewSet("burning");
            set.AddEffect("burning");

            var data = PlayerRuntimeSaveCodec.Capture(0f, 0f, Status(), set);

            Assert.IsFalse(PlayerRuntimeSaveCodec.IsEmpty(data),
                "an active timed effect was reported as nothing worth saving");
        }

        // ── The Alicorn Armor's flag ──────────────────────────────────────────

        /// <summary>
        /// <b>The armour survives a reload, and it is the only term that can make an otherwise-clean
        /// block worth writing.</b>
        ///
        /// <para><c>stablePi4</c> — the last script of the campaign — grants the armour once. A save
        /// taken after it and loaded back re-runs no script, so without this flag the player returns
        /// with <c>World.w.alicorn</c> false: no ×5 damage, no ×5 hp, no flight, no built-in weapons,
        /// and no error anywhere. <c>alicornOff</c> was never called.</para>
        ///
        /// <para><b>And it cannot rely on any other counter.</b> The armour's own regeneration
        /// (<c>UnitPlayer.as:968-990</c>) tops hp up every tick and its grant zeroes radiation, so a
        /// player mid-sequence is full hp, no rad, no wounds, no effects — a block of pure zeroes. Had
        /// <see cref="PlayerRuntimeSaveCodec.IsEmpty"/> not gained this term, the whole block would be
        /// dropped and the flag with it, which is exactly the failure this fixture pins.</para>
        /// </summary>
        [Test]
        public void Alicorn_RoundTripsAndMakesACleanBlockWorthWriting()
        {
            var armoured = PlayerRuntimeSaveCodec.Capture(
                rad: 0f, drad2: 0f, status: Status(), effects: NewSet(), alicorn: true);

            Assert.IsTrue(armoured.alicorn, "the flag must be captured");

            // The point of the fixture: every OTHER term is zero, and the block must still be written.
            Assert.IsFalse(PlayerRuntimeSaveCodec.IsEmpty(armoured),
                "a clean player in the armour is not a clean player — dropping this block loses the " +
                "armour for the rest of the run");

            // Negative control: the same block without the flag IS empty, so the assertion above is
            // about the flag and not about `IsEmpty` having stopped working.
            var plain = PlayerRuntimeSaveCodec.Capture(
                rad: 0f, drad2: 0f, status: Status(), effects: NewSet());
            Assert.IsFalse(plain.alicorn, "the parameter defaults to false — every pre-armour caller");
            Assert.IsTrue(PlayerRuntimeSaveCodec.IsEmpty(plain));
        }

        // ── Status restore ────────────────────────────────────────────────────

        [Test]
        public void RestoreStatus_RoundTripsTheCounters()
        {
            var data = PlayerRuntimeSaveCodec.Capture(
                5f, 0.5f, Status(cut: 4f, poison: 2f, stun: 6, frames: 3), NewSet());

            UnitStatusData restored = PlayerRuntimeSaveCodec.RestoreStatus(data);

            Assert.AreEqual(4f, restored.Cut);
            Assert.AreEqual(2f, restored.Poison);
            Assert.AreEqual(6, restored.Stun);
            Assert.AreEqual(3, restored.FramesSinceDamage);
        }

        [Test]
        public void RestoreStatus_ClampsNegativeCountersToZero()
        {
            // A hand-edited or corrupt file. A negative magnitude would make HasWound false while
            // leaving a non-zero number in the field — "clean" to the HUD, "wounded" to anything that
            // compares numerically.
            var data = new PlayerRuntimeSaveData { cut = -5f, poison = -2f, stun = -1, framesSinceDamage = -9 };

            UnitStatusData restored = PlayerRuntimeSaveCodec.RestoreStatus(data);

            Assert.AreEqual(0f, restored.Cut);
            Assert.AreEqual(0f, restored.Poison);
            Assert.AreEqual(0, restored.Stun);
            Assert.AreEqual(0, restored.FramesSinceDamage);
            Assert.IsFalse(restored.HasWound, "a clamped status must not report a wound");
        }

        [Test]
        public void RestoreStatus_NullBlockIsTheDefaultStatus()
        {
            UnitStatusData restored = PlayerRuntimeSaveCodec.RestoreStatus(null);

            Assert.AreEqual(0f, restored.Cut);
            Assert.AreEqual(0, restored.Stun);
        }

        // ── Effect capture ────────────────────────────────────────────────────

        [Test]
        public void CaptureEffects_NullSetIsEmptyNotNull()
        {
            ActiveEffectSaveEntry[] entries = PlayerRuntimeSaveCodec.CaptureEffects(null);

            Assert.IsNotNull(entries,
                "a null live set produced a null array, which the loader reads as 'this save has no " +
                "effect block' — collapsing 'no effects' with 'no block'");
            Assert.AreEqual(0, entries.Length);
        }

        [Test]
        public void CaptureEffects_RecordsIdValueAndRemainingTicks()
        {
            ActiveEffectSet set = NewSet("burning");
            set.AddEffect("burning", 2.5f, 11);

            ActiveEffectSaveEntry[] entries = PlayerRuntimeSaveCodec.CaptureEffects(set);

            Assert.AreEqual(1, entries.Length);
            Assert.AreEqual("burning", entries[0].effectId);
            Assert.AreEqual(2.5f, entries[0].value);
            Assert.AreEqual(11, entries[0].ticksRemaining,
                "the ORIGINAL duration was saved instead of the remaining ticks, so a reload would " +
                "restart a half-expired effect");
        }

        // ── Effect restore ────────────────────────────────────────────────────

        [Test]
        public void RestoreEffects_NullBlockLeavesTheLiveSetAlone()
        {
            ActiveEffectSet set = NewSet("burning");
            set.AddEffect("burning");

            // A save written before this feature existed: no `effects` key at all.
            int restored = PlayerRuntimeSaveCodec.RestoreEffects(set, new PlayerRuntimeSaveData());

            Assert.AreEqual(0, restored, "a null block restored a count");
            Assert.AreEqual(1, set.Effects.Count,
                "a save with no effect block CLEARED the live set — a pre-feature save must leave the " +
                "spawn path's effects exactly as they were");
        }

        [Test]
        public void RestoreEffects_EmptyBlockClearsTheLiveSet()
        {
            ActiveEffectSet set = NewSet("burning");
            set.AddEffect("burning");

            // A save written WITH the feature, by a player who had nothing active.
            var data = new PlayerRuntimeSaveData { effects = new ActiveEffectSaveEntry[0] };

            int restored = PlayerRuntimeSaveCodec.RestoreEffects(set, data);

            Assert.AreEqual(0, restored);
            Assert.AreEqual(0, set.Effects.Count,
                "an empty effect block left a stale effect running, so a player who had none on save " +
                "would load with whatever the spawn path had applied");
        }

        [Test]
        public void RestoreEffects_ResumesFromTheRemainingTicks()
        {
            ActiveEffectSet set = NewSet("burning");
            var data = new PlayerRuntimeSaveData
            {
                effects = new[] { new ActiveEffectSaveEntry { effectId = "burning", value = 1f, ticksRemaining = 7 } },
            };

            int restored = PlayerRuntimeSaveCodec.RestoreEffects(set, data);

            Assert.AreEqual(1, restored);
            Assert.AreEqual(1, set.Effects.Count);
            Assert.AreEqual(7, set.Effects[0].TicksRemaining,
                "the effect resumed from its full definition duration instead of the saved remainder");
        }

        [Test]
        public void RestoreEffects_SkipsAnIdWithNoDefinitionAndReportsTheCount()
        {
            // A save written with a mod installed and loaded without it.
            ActiveEffectSet set = NewSet("burning");
            var data = new PlayerRuntimeSaveData
            {
                effects = new[]
                {
                    new ActiveEffectSaveEntry { effectId = "burning", value = 1f, ticksRemaining = 5 },
                    new ActiveEffectSaveEntry { effectId = "modded_ghost", value = 1f, ticksRemaining = 5 },
                },
            };

            int restored = PlayerRuntimeSaveCodec.RestoreEffects(set, data);

            Assert.AreEqual(1, restored,
                "the count must be the number ACTUALLY restored, because the caller reports the " +
                "shortfall — otherwise a player silently loses a modded buff with nothing in the log");
            Assert.AreEqual(1, set.Effects.Count, "a phantom effect was materialised for a missing id");
            Assert.AreEqual("burning", set.Effects[0].Id);
        }

        [Test]
        public void RestoreEffects_NullSetIsANoOp()
        {
            var data = new PlayerRuntimeSaveData
            {
                effects = new[] { new ActiveEffectSaveEntry { effectId = "burning", ticksRemaining = 1 } },
            };

            Assert.DoesNotThrow(() => PlayerRuntimeSaveCodec.RestoreEffects(null, data),
                "a rig with no effect host threw instead of skipping the restore");
        }

        // ── Whole round trip ──────────────────────────────────────────────────

        [Test]
        public void RoundTrip_PreservesEveryCounterAndEffect()
        {
            ActiveEffectSet live = NewSet("burning", "chemburn");
            live.AddEffect("burning", 3f, 14);
            live.AddEffect("chemburn", 1.5f, 4);

            var saved = PlayerRuntimeSaveCodec.Capture(
                rad: 21f, drad2: 0.75f, status: Status(cut: 9f, poison: 5f, stun: 3, frames: 2),
                effects: live);

            // A fresh player: same definitions, nothing active.
            ActiveEffectSet reloaded = NewSet("burning", "chemburn");
            PlayerRuntimeSaveCodec.RestoreEffects(reloaded, saved);
            UnitStatusData status = PlayerRuntimeSaveCodec.RestoreStatus(saved);

            Assert.AreEqual(21f, saved.rad);
            Assert.AreEqual(0.75f, saved.drad2);
            Assert.AreEqual(9f, status.Cut);
            Assert.AreEqual(5f, status.Poison);
            Assert.AreEqual(3, status.Stun);
            Assert.AreEqual(2, status.FramesSinceDamage);

            Assert.AreEqual(2, reloaded.Effects.Count, "an effect was lost in the round trip");

            var byId = new Dictionary<string, ActiveEffect>();
            for (int i = 0; i < reloaded.Effects.Count; i++)
            {
                byId[reloaded.Effects[i].Id] = reloaded.Effects[i];
            }

            Assert.IsTrue(byId.ContainsKey("burning"));
            Assert.IsTrue(byId.ContainsKey("chemburn"));
            Assert.AreEqual(14, byId["burning"].TicksRemaining);
            Assert.AreEqual(3f, byId["burning"].Value);
            Assert.AreEqual(4, byId["chemburn"].TicksRemaining);
            Assert.AreEqual(1.5f, byId["chemburn"].Value);
        }
    }
}
