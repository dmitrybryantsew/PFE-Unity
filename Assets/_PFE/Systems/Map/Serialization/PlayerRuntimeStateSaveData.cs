using System;
using System.Collections.Generic;
using PFE.Sim.Status;
using PFE.Systems.Effects;

namespace PFE.Systems.Map.Serialization
{
    /// <summary>
    /// The player's <b>live</b> runtime state — the counters that a save used to drop.
    ///
    /// <para><b>What was missing, and why it mattered.</b> A save carried position, health, progression,
    /// gear, the pet and identity — every durable fact — and none of the transient state that the player
    /// is actually <i>in</i>. So a reload cured radiation, healed every wound, cleared the poison and
    /// deleted every timed effect: the player walked back into a fight with a clean bill of health they
    /// had not earned. Radiation is the worst of the three because <c>rad</c> is a permanent hp ceiling
    /// — losing it is strictly a buff.</para>
    ///
    /// <para><b>Why this is a separate object on the snapshot rather than loose fields.</b> The three
    /// blocks come from three different owners (<c>PlayerRadiationState</c>, <c>UnitStatusData</c> and
    /// <c>ActiveEffectSet</c>) and have three different null policies. Keeping them together means the
    /// whole block can be absent — which is exactly what a save written before this existed looks like
    /// under <c>JsonUtility</c> — and one <c>null</c> check restores the old behaviour instead of three
    /// independent guesses about which fields a file has.</para>
    ///
    /// <para><b>No <c>SaveMigrationChain</c> bump.</b> Saves are <c>JsonUtility</c>, which leaves an
    /// absent key at its type default, so an older file loads with <c>runtime == null</c> — precisely the
    /// "this save knows no runtime state" answer a do-nothing migrator would have produced. Bumping
    /// <c>CurrentFormatVersion</c> without registering a migrator makes
    /// <c>SaveMigrationChain.Migrate</c> <i>throw</i>, turning every existing save into a load failure.
    /// </para>
    /// </summary>
    [Serializable]
    public class PlayerRuntimeSaveData
    {
        /// <summary>
        /// AS3 <c>UnitPlayer.rad</c> — accumulated exposure in hp, i.e. permanent damage taken off the hp
        /// ceiling. This is the one field here the oracle itself saves.
        /// </summary>
        public float rad;

        /// <summary>
        /// AS3 <c>UnitPlayer.drad2</c> — a hit's radiation still bleeding in.
        ///
        /// <para><b>Saved, although the oracle does not save it.</b> <c>drad2</c> decays to nothing in a
        /// handful of frames, so dropping it would cost the player at most one hit's worth of exposure —
        /// but it is one field, and the alternative is a documented divergence for no gain. <c>drad</c>
        /// (the per-frame ambient accumulator) is deliberately <b>not</b> saved: it is rebuilt from the
        /// room the player reloads into, and a stale ambient value would double-bill the first frame.</para>
        /// </summary>
        public float drad2;

        /// <summary>AS3 <c>Unit.cut</c> — the bleeding accumulator.</summary>
        public float cut;

        /// <summary>AS3 <c>Unit.poison</c> — the venom accumulator.</summary>
        public float poison;

        /// <summary>AS3 <c>Unit.stun</c> — remaining stun <i>frames</i>, not a magnitude.</summary>
        public int stun;

        /// <summary>
        /// AS3 <c>Unit.t_hp</c> — the shared countdown that gates the wound tick. Saved because it is
        /// shared by the bleed and poison arms: restoring the counters without it would make a bleeding
        /// player take both ticks on the very next frame instead of on their own cadence.
        /// </summary>
        public int framesSinceDamage;

        /// <summary>
        /// The active timed effects. <c>null</c> means the save predates this block; an <b>empty</b>
        /// array means the player genuinely had none, and the loader must clear the live set in that
        /// case rather than leaving a stale effect running.
        /// </summary>
        public ActiveEffectSaveEntry[] effects;

        /// <summary>
        /// AS3 <c>World.w.alicorn</c> — the Alicorn Armor was on when the save was written.
        ///
        /// <para><b>Without this, a save taken inside the final sequence silently removed the
        /// armour.</b> <c>stablePi4</c> is the last script of the campaign and it runs once; a reload
        /// re-runs nothing, so the flag would come back <c>false</c> and the player would walk into the
        /// endgame with none of the stats, weapons or flight the cutscene had just described — with no
        /// error, and with <c>alicornOff</c> never having been called.</para>
        ///
        /// <para><b>Adding a field is free here.</b> Saves are <c>JsonUtility</c>, which leaves an
        /// absent key at its type default, so an older file loads with <c>alicorn == false</c> — the
        /// correct answer for every save written before the armour existed. No
        /// <c>SaveMigrationChain.CurrentFormatVersion</c> bump, for the reason this class' remarks
        /// give.</para>
        /// </summary>
        public bool alicorn;
    }

    /// <summary>One active effect, as saved. The minimum needed to rebuild it with
    /// <c>ActiveEffectSet.AddEffect</c>.</summary>
    [Serializable]
    public class ActiveEffectSaveEntry
    {
        /// <summary>AS3 <c>Effect.id</c> — the <c>AllData.d.eff</c> row.</summary>
        public string effectId;

        /// <summary>AS3 <c>Effect.val</c> — the payload (DoT per second, etc.).</summary>
        public float value;

        /// <summary>
        /// AS3 <c>Effect.t</c> — remaining ticks. Saved as the <i>remaining</i> count, not the original
        /// duration, so a reload resumes the effect rather than restarting it.
        /// </summary>
        public int ticksRemaining;
    }

    /// <summary>
    /// The transforms between the live types and <see cref="PlayerRuntimeSaveData"/>.
    ///
    /// <para><b>Why the arithmetic is here and not in <c>SaveManager</c>.</b> The same reason
    /// <c>TriggerTableCodec</c> and <c>VendorSaveTable</c> exist: <c>SaveManager</c> is a
    /// <c>MonoBehaviour</c> reached only through a live scene, and <c>JsonUtility</c> is an ECall
    /// outside the editor — so a transform buried in it can never be executed by an offline fixture.
    /// These are plain static methods over plain values, so the whole round trip is testable without a
    /// player prefab.</para>
    ///
    /// <para><b>Restoring never re-applies anything.</b> <see cref="RestoreStatus"/> writes the counters
    /// and nothing else: it does not roll the wound tick, does not deal damage and does not emit a
    /// spark. The oracle restores the fields and lets the next frame's ordinary tick act on them, which
    /// is also what keeps a reload from being a free extra hit.</para>
    /// </summary>
    public static class PlayerRuntimeSaveCodec
    {
        /// <summary>
        /// Write the live counters into <paramref name="data"/>, creating it when absent.
        /// </summary>
        /// <param name="alicorn">
        /// <c>World.w.alicorn</c>. Optional and last so every existing caller keeps working; see
        /// <see cref="PlayerRuntimeSaveData.alicorn"/> for why it is saved at all.
        /// </param>
        public static PlayerRuntimeSaveData Capture(
            float rad,
            float drad2,
            in UnitStatusData status,
            ActiveEffectSet effects,
            PlayerRuntimeSaveData data = null,
            bool alicorn = false)
        {
            data ??= new PlayerRuntimeSaveData();

            data.rad = rad;
            data.drad2 = drad2;

            data.cut = status.Cut;
            data.poison = status.Poison;
            data.stun = status.Stun;
            data.framesSinceDamage = status.FramesSinceDamage;

            data.effects = CaptureEffects(effects);
            data.alicorn = alicorn;
            return data;
        }

        /// <summary>
        /// The saved counters as the struct the unit reads.
        ///
        /// <para><b>Negative values are clamped to zero.</b> <c>cut</c> and <c>poison</c> are magnitudes
        /// and the tick subtracts from them; a hand-edited or corrupt file carrying a negative would
        /// otherwise make <see cref="UnitStatusData.HasWound"/> false while leaving a non-zero number in
        /// the field, which reads as "clean" to the HUD and as "wounded" to anything that compares
        /// numerically. <c>Stun</c> and the frame counter are likewise counts.</para>
        /// </summary>
        public static UnitStatusData RestoreStatus(PlayerRuntimeSaveData data)
        {
            if (data == null)
            {
                return UnitStatusData.Default;
            }

            return new UnitStatusData
            {
                Cut = data.cut > 0f ? data.cut : 0f,
                Poison = data.poison > 0f ? data.poison : 0f,
                Stun = data.stun > 0 ? data.stun : 0,
                FramesSinceDamage = data.framesSinceDamage > 0 ? data.framesSinceDamage : 0,
            };
        }

        /// <summary>
        /// The live effect set as save entries, in list order.
        ///
        /// <para><b>Empty, never null, for a live set.</b> The distinction is load-bearing: a
        /// <c>null</c> array means "this save has no effect block at all" (it predates the feature) and
        /// the loader leaves the live set alone, while an <b>empty</b> array means "the player had no
        /// effects" and the loader clears. Returning <c>null</c> for an empty set would collapse the two
        /// and make a loaded save silently inherit whatever the spawn path had applied.</para>
        /// </summary>
        public static ActiveEffectSaveEntry[] CaptureEffects(ActiveEffectSet set)
        {
            if (set == null)
            {
                return Array.Empty<ActiveEffectSaveEntry>();
            }

            IReadOnlyList<ActiveEffect> live = set.Effects;
            var entries = new List<ActiveEffectSaveEntry>(live.Count);

            for (int i = 0; i < live.Count; i++)
            {
                ActiveEffect effect = live[i];
                if (effect == null || string.IsNullOrEmpty(effect.Id))
                {
                    continue;
                }

                entries.Add(new ActiveEffectSaveEntry
                {
                    effectId = effect.Id,
                    value = effect.Value,
                    ticksRemaining = effect.TicksRemaining,
                });
            }

            return entries.ToArray();
        }

        /// <summary>
        /// Rebuild the live set from the save.
        ///
        /// <para><b>A <c>null</c> block is a no-op; an empty one clears.</b> See
        /// <see cref="CaptureEffects"/> for why those two are different answers.</para>
        ///
        /// <para><b><c>announce: false</c>.</b> <c>AddEffect</c>'s fourth parameter drives the
        /// effect's removal announcement (<c>Effect.se</c>). A reload is not the player being told they
        /// have caught something — replaying every announcement on load would fire a stack of sounds and
        /// message lines at once for effects that are simply being resumed.</para>
        ///
        /// <para><b>An id with no definition is skipped, not materialised.</b> That is the case a save
        /// written with a mod installed and loaded without it produces, and
        /// <c>ActiveEffectSet.AddEffect</c> already refuses it rather than building a phantom.</para>
        /// </summary>
        /// <returns>How many effects were actually restored.</returns>
        public static int RestoreEffects(ActiveEffectSet set, PlayerRuntimeSaveData data)
        {
            if (set == null || data == null || data.effects == null)
            {
                return 0;
            }

            set.Clear();

            int restored = 0;
            for (int i = 0; i < data.effects.Length; i++)
            {
                ActiveEffectSaveEntry entry = data.effects[i];
                if (entry == null || string.IsNullOrEmpty(entry.effectId))
                {
                    continue;
                }

                ActiveEffect added = set.AddEffect(
                    entry.effectId,
                    entry.value,
                    entry.ticksRemaining > 0 ? entry.ticksRemaining : 0,
                    announce: false);

                if (added != null)
                {
                    restored++;
                }
            }

            return restored;
        }

        /// <summary>
        /// Whether the block carries anything worth writing.
        ///
        /// <para><b>Why a save skips an empty block instead of writing zeroes.</b> A player standing in a
        /// clean room has nothing here, and writing the block anyway would make every save look like it
        /// carries runtime state — so the "this file predates the feature" signal that a <c>null</c>
        /// block provides would be lost the moment this landed.</para>
        ///
        /// <para><b><c>framesSinceDamage</c> is deliberately not tested.</b> It is a countdown, and the
        /// only reader gates it on a wound existing — <c>UnitStatusMath</c> ticks it under
        /// <c>if (state.HasWound &amp;&amp; state.FramesSinceDamage &lt;= 0)</c>. A lone frame counter is
        /// therefore inert: with <c>cut</c> and <c>poison</c> both zero nothing consumes it, so a block
        /// carrying only that field really does describe a clean player. Testing it here would write an
        /// all-zero-but-one block on every save for a value that cannot affect the reload.</para>
        ///
        /// <para><b><c>alicorn</c> IS tested, and it is the one term here that is not a counter.</b>
        /// The armour's own regeneration leaves a player in it perfectly clean — full hp, no rad, no
        /// wounds, no effects — so a save taken mid-sequence would look empty and the block would be
        /// dropped, which is precisely the case this field exists to survive. Every other term asks
        /// "is there transient state worth writing"; this one asks "is there state at all".</para>
        /// </summary>
        public static bool IsEmpty(PlayerRuntimeSaveData data)
        {
            if (data == null)
            {
                return true;
            }

            return data.rad <= 0f
                && data.drad2 <= 0f
                && data.cut <= 0f
                && data.poison <= 0f
                && data.stun <= 0
                && !data.alicorn
                && (data.effects == null || data.effects.Length == 0);
        }
    }
}
