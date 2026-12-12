using UnityEngine;

namespace PFE.Core
{
    /// <summary>
    /// Persistent game-wide settings that belong to the shipped product.
    /// These are player-facing values (volume, tick rate, content filter) — not developer debug toggles.
    ///
    /// <para><b>Two halves, deliberately split.</b> The serialised fields live here so defaults are
    /// designer-controlled in the asset and the Inspector works; the rules — clamping, snapping,
    /// JSON — live on <see cref="GameSettingsSnapshot"/> and <see cref="GameSettingsCodec"/>, which are
    /// plain C# and therefore executable in this project's offline harness. Every mutator below
    /// forwards to that rule set rather than re-deriving it.</para>
    ///
    /// <para><b>Persistence.</b> <see cref="LoadFrom"/> / <see cref="SaveTo"/> go through an
    /// <see cref="IGameSettingsStore"/>; the default is <c>settings.json</c> in
    /// <c>Application.persistentDataPath</c> (see <see cref="JsonFileGameSettingsStore"/>). Boot loads
    /// once, before <c>SimClock</c> is constructed, so <c>AudioVolumeSync</c> applies the saved
    /// volumes on its very first tick instead of audibly starting at the defaults and then jumping.</para>
    /// </summary>
    [CreateAssetMenu(fileName = "GameSettings", menuName = "PFE/Game Settings")]
    public sealed class GameSettings : ScriptableObject
    {
        // ── Audio ────────────────────────────────────────────────────────────

        [Header("Audio")]
        [SerializeField]
        [Range(0f, 1f)]
        [Tooltip("Master SFX volume (0 = mute, 1 = full). Applies at runtime.")]
        private float sfxVolume = GameSettingsSnapshot.DefaultSfxVolume;

        [SerializeField]
        [Range(0f, 1f)]
        [Tooltip("Master music volume (0 = mute, 1 = full). Applies at runtime.")]
        private float musicVolume = GameSettingsSnapshot.DefaultMusicVolume;

        /// <summary>
        /// Master SFX volume, 0..1. Assigning clamps — a slider wired to a fraction, a mod passing
        /// 3.5, or a NaN from a divide all land in the legal range rather than in the mixer.
        /// </summary>
        public float SfxVolume
        {
            get => sfxVolume;
            set => sfxVolume = GameSettingsCodec.ClampVolume(value, GameSettingsSnapshot.DefaultSfxVolume);
        }

        /// <summary>Master music volume, 0..1. Assigning clamps, for the same reason as <see cref="SfxVolume"/>.</summary>
        public float MusicVolume
        {
            get => musicVolume;
            set => musicVolume = GameSettingsCodec.ClampVolume(value, GameSettingsSnapshot.DefaultMusicVolume);
        }

        // ── Simulation ───────────────────────────────────────────────────────

        [Header("Simulation")]
        [SerializeField]
        [Tooltip("Simulation tick rate in Hz. 30 is the original target and is replica-exact (one tick = one AS3 ENTER_FRAME). 60 / 90 / 120 mirror the community build's experimental multi-FPS mode. Game speed is identical at every value — physics constants are canonical px-per-30Hz-frame and are scaled per tick, so only integration resolution changes, not how fast the game runs. Unsupported values snap to the nearest supported rate. Read once at boot, when SimClock is constructed, so a change takes effect on the next session.")]
        private int simulationTicksPerSecond = SimClock.DefaultTicksPerSecond;

        /// <summary>
        /// Configured simulation tick rate, snapped to a value in
        /// <see cref="SimClock.SupportedTicksPerSecond"/>. 30 is the default and the replica-exact mode.
        ///
        /// <para><b>Applied at boot, not live.</b> <c>SimClock</c> is constructed from this value in
        /// <c>EngineWiringInstaller</c>; retuning a running clock would change every consumer's step
        /// scale mid-frame, and in a multiplayer session the rate is agreed once at join. The options
        /// row therefore says "next session" rather than pretending the change is immediate.</para>
        /// </summary>
        public int SimulationTicksPerSecond
        {
            get => SimClock.SnapToSupported(simulationTicksPerSecond);
            set => simulationTicksPerSecond = SimClock.SnapToSupported(value);
        }

        // ── Content ──────────────────────────────────────────────────────────

        [Header("Content")]
        [SerializeField]
        [Tooltip("AS3 World.w.matFilter — true shows the censored half of a mature|clean text pair. Synced into PipTextTable.MatureContentFilter by the settings applier so every reader sees one value.")]
        private bool matureContentFilter = GameSettingsSnapshot.DefaultMatureContentFilter;

        /// <summary>
        /// AS3 <c>World.w.matFilter</c>: <b>true means censored</b>.
        ///
        /// <para><b>This field is the store of record; <c>PipTextTable.MatureContentFilter</c> is the
        /// mirror.</b> The text readers are static and are consulted from simulation code that has no
        /// settings reference, so the value has to be pushed to them. That push happens in exactly one
        /// place (<c>SettingsRuntime.Apply</c>) — a second writer would make the two disagree
        /// depending on which UI ran last.</para>
        /// </summary>
        public bool MatureContentFilter
        {
            get => matureContentFilter;
            set => matureContentFilter = value;
        }

        // ── Interface language ───────────────────────────────────────────────

        [Header("Interface")]
        [SerializeField]
        [Tooltip("Pack id from lang.xml (ru, en, ua, zh, tw, pl, de, es, jp). Empty means 'not chosen yet' — boot then follows the OS language and the manifest default, as AS3 World.as:505 does. The main menu's language buttons write this.")]
        private string language = GameSettingsSnapshot.DefaultLanguage;

        /// <summary>
        /// The interface language the player picked, or <c>null</c> for "not chosen yet".
        ///
        /// <para><b>This is the store of record; the live language is
        /// <c>LocalisationCatalog.Language</c>.</b> The same split as
        /// <see cref="MatureContentFilter"/> and for the same reason: the readers are static content
        /// services that cannot see a settings asset, so the value is pushed to them. The push happens
        /// in <c>SettingsRuntime.Apply</c> at boot and in the menu's own click handler for a hot swap —
        /// and <i>not</i> on every assignment, because a slider-like writer would otherwise reload a
        /// megabyte of XML per frame.</para>
        ///
        /// <para><b>Never validated on assignment.</b> Whether the id names an installed pack is a
        /// question about the build, not about the setting; <c>LocalisationCatalog.SetLanguage</c>
        /// answers it, refuses the switch, and logs. Writing the setting first means a pack that
        /// arrives in a later build is picked up by the choice the player already made.</para>
        /// </summary>
        public string Language
        {
            get => language;
            set => language = GameSettingsCodec.ClampLanguage(value);
        }

        [SerializeField]
        [Tooltip("AS3 configObj.data.nadv — which main-menu tip is showing. Advanced once per menu visit and wrapped at the selected language's advice count, so the tips rotate across sessions.")]
        private int adviceIndex;

        /// <summary>
        /// Which main-menu tip is showing — AS3 <c>configObj.data.nadv</c>
        /// (<c>World.as:659-670</c>). Never negative; the wrap against the document's advice count
        /// happens at the point of use, because that count is per language.
        /// </summary>
        public int AdviceIndex
        {
            get => adviceIndex < 0 ? 0 : adviceIndex;
            set => adviceIndex = value < 0 ? 0 : value;
        }

        // ── Snapshot bridge ──────────────────────────────────────────────────

        /// <summary>The current values, as the plain struct the codec and the UI both speak.</summary>
        public GameSettingsSnapshot CaptureSnapshot()
        {
            return new GameSettingsSnapshot(SfxVolume, MusicVolume, SimulationTicksPerSecond, MatureContentFilter,
                Language, AdviceIndex);
        }

        /// <summary>
        /// Adopts a snapshot, clamping it through the same rules a file load uses. Returns true when
        /// anything actually changed — which is what lets a UI skip a redundant disk write.
        /// </summary>
        public bool ApplySnapshot(GameSettingsSnapshot snapshot)
        {
            GameSettingsSnapshot clamped = GameSettingsCodec.Clamp(snapshot);
            bool changed = !clamped.Equals(CaptureSnapshot());

            sfxVolume = clamped.SfxVolume;
            musicVolume = clamped.MusicVolume;
            simulationTicksPerSecond = clamped.SimulationTicksPerSecond;
            matureContentFilter = clamped.MatureContentFilter;
            language = clamped.Language;
            adviceIndex = clamped.AdviceIndex;

            return changed;
        }

        /// <summary>
        /// Load the persisted settings. Called once at boot; safe to call again (a corrupt or missing
        /// file simply resolves to the defaults).
        /// </summary>
        public void LoadFrom(IGameSettingsStore store = null)
        {
            IGameSettingsStore resolved = store ?? new JsonFileGameSettingsStore();
            ApplySnapshot(resolved.Load());
        }

        /// <summary>Persist the current settings.</summary>
        public void SaveTo(IGameSettingsStore store = null)
        {
            IGameSettingsStore resolved = store ?? new JsonFileGameSettingsStore();
            resolved.Save(CaptureSnapshot());
        }
    }
}
