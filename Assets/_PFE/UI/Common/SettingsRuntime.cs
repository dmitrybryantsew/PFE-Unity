using PFE.Core;
using PFE.Data.Localisation;
using PFE.UI.PipBuck;

namespace PFE.UI.Common
{
    /// <summary>
    /// The one place a settings change is turned into the effects the rest of the game reads.
    ///
    /// <para><b>Why this exists rather than each UI writing the statics itself.</b> Volumes are polled
    /// (<c>AudioVolumeSync</c> compares against its last applied value every tick), so they need no
    /// push — but <c>PipTextTable.MatureContentFilter</c> is a static that simulation code reads with
    /// no settings reference in hand, so it must be written somewhere. Two writers (the main menu and
    /// the in-game page) would leave the value depending on which screen was touched last, and a third
    /// (boot) would add a third answer. One method, called from all three, is what makes "the mirror
    /// equals the setting" a statement that can be asserted.</para>
    ///
    /// <para><b>The store is a static for the same reason.</b> A fixture replaces it with
    /// <see cref="InMemoryGameSettingsStore"/> so a test of the options panel cannot write to the
    /// player's real <c>settings.json</c>.</para>
    /// </summary>
    public static class SettingsRuntime
    {
        /// <summary>
        /// Where settings are persisted. Defaults to the real file; replaceable in a fixture.
        /// Constructing <see cref="JsonFileGameSettingsStore"/> does not touch the disk or
        /// <c>Application.persistentDataPath</c> — the path is resolved lazily.
        /// </summary>
        public static IGameSettingsStore Store { get; set; } = new JsonFileGameSettingsStore();

        /// <summary>
        /// Push the settings that are not polled into the places that read them. Idempotent, so it is
        /// safe to call after every edit.
        /// </summary>
        public static void Apply(GameSettings settings)
        {
            if (settings == null) return;

            // AS3 `World.w.matFilter` — read by PipTextTable, PlayerController and UnitController
            // through this one static.
            PipTextTable.MatureContentFilter = settings.MatureContentFilter;

            // AS3 `World.defuxLang` (World.as:563-573) — the selected pack, pushed into the catalogue
            // that owns it. Idempotent by construction: `SetLanguage` returns early when the id is
            // already in force, so calling this after every edit costs a string compare and nothing
            // else. A null setting means "never chosen", which is a real state and not an instruction —
            // the catalogue keeps whatever the OS language gave it (World.as:505).
            if (!string.IsNullOrEmpty(settings.Language))
            {
                LocalisationCatalog.SetLanguage(settings.Language);
            }
        }

        /// <summary>Load the persisted settings into <paramref name="settings"/>, then apply them.</summary>
        public static void Load(GameSettings settings)
        {
            if (settings == null) return;

            settings.LoadFrom(Store);
            Apply(settings);
        }

        /// <summary>Persist the current settings.</summary>
        public static void Save(GameSettings settings)
        {
            if (settings == null) return;

            settings.SaveTo(Store);
        }
    }
}
