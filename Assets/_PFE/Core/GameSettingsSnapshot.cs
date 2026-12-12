using System;
using System.Globalization;

namespace PFE.Core
{
    /// <summary>
    /// The player-facing half of <see cref="GameSettings"/>, as a plain value.
    ///
    /// <para><b>Why a separate struct at all.</b> <see cref="GameSettings"/> is a
    /// <see cref="UnityEngine.ScriptableObject"/>, which means it cannot be constructed in an offline
    /// fixture and cannot be compared field-by-field without reflection. Everything that actually has
    /// rules — clamping a volume, snapping a tick rate, round-tripping through JSON — lives on this
    /// struct instead, so those rules are executable from a plain shell. The ScriptableObject keeps
    /// only the serialised fields and forwards to here.</para>
    ///
    /// <para><b>The defaults are named here, not typed twice.</b> <see cref="GameSettings"/>'s field
    /// initialisers reference these constants, so "the asset defaults to 0.4" and "a missing settings
    /// file loads 0.4" cannot drift apart into two different numbers.</para>
    /// </summary>
    public readonly struct GameSettingsSnapshot : IEquatable<GameSettingsSnapshot>
    {
        /// <summary>SFX volume a fresh install starts with — <see cref="GameSettings"/>'s field default.</summary>
        public const float DefaultSfxVolume = 0.4f;

        /// <summary>Music volume a fresh install starts with.</summary>
        public const float DefaultMusicVolume = 0.2f;

        /// <summary>Mature-content filter a fresh install starts with: off, i.e. the mature variant.</summary>
        public const bool DefaultMatureContentFilter = false;

        /// <summary>
        /// The language a fresh install starts with: <b>none chosen</b>.
        ///
        /// <para><c>null</c> and not <c>"en"</c>, because "no choice yet" is a different state from
        /// "chose English" — and it is the state the Oracle starts in. <c>World.as:505</c> takes
        /// <c>Capabilities.language</c> first and only then falls back to the manifest default, so a
        /// Russian player's first launch is already in Russian. Storing <c>"en"</c> here would silently
        /// override that and force every new player into English until they found the menu.</para>
        /// </summary>
        public const string DefaultLanguage = null;

        public GameSettingsSnapshot(float sfxVolume, float musicVolume, int simulationTicksPerSecond,
            bool matureContentFilter, string language = null, int adviceIndex = 0)
        {
            SfxVolume = sfxVolume;
            MusicVolume = musicVolume;
            SimulationTicksPerSecond = simulationTicksPerSecond;
            MatureContentFilter = matureContentFilter;
            Language = language;
            AdviceIndex = adviceIndex < 0 ? 0 : adviceIndex;
        }

        /// <summary>Master SFX volume, 0..1.</summary>
        public float SfxVolume { get; }

        /// <summary>Master music volume, 0..1.</summary>
        public float MusicVolume { get; }

        /// <summary>Simulation tick rate in Hz. Always one of <see cref="SimClock.SupportedTicksPerSecond"/>.</summary>
        public int SimulationTicksPerSecond { get; }

        /// <summary>
        /// AS3 <c>World.w.matFilter</c>: <b>true means censored</b> — the first half of a
        /// <c>mature|clean</c> text pair is shown. See <c>PipTextTable.MatureContentFilter</c>.
        /// </summary>
        public bool MatureContentFilter { get; }

        /// <summary>
        /// The pack the player picked — <c>"ru"</c>, <c>"en"</c>… — or <c>null</c> when they have never
        /// picked one, in which case boot follows the OS language and then the manifest default
        /// (<c>World.as:505-531</c>).
        ///
        /// <para><b>Not validated here.</b> This assembly cannot see the pack manifest, so a value that
        /// names no installed pack survives the round-trip and is refused at the point of use
        /// (<c>LocalisationCatalog.SetLanguage</c> logs it and keeps the previous language). The
        /// alternative — silently rewriting an unknown id to the default on load — would erase a
        /// choice made against a build that has since dropped a pack, which is a data loss a log line
        /// avoids.</para>
        /// </summary>
        public string Language { get; }

        /// <summary>
        /// Which main-menu tip is showing — AS3 <c>configObj.data.nadv</c>
        /// (<c>World.as:659-670</c>), incremented once per menu visit and wrapped at the document's
        /// advice count.
        ///
        /// <para><b>Not a player preference, and it lives here anyway.</b> The Oracle keeps it in the
        /// same config object as the volumes, and this struct <i>is</i> that config. It is here so the
        /// tip advances across sessions instead of repeating the first one for ever; the wrap is
        /// computed at the point of use because the count depends on the selected language's
        /// document.</para>
        /// </summary>
        public int AdviceIndex { get; }

        /// <summary>What a fresh install, or an unreadable settings file, resolves to.</summary>
        public static GameSettingsSnapshot Defaults => new GameSettingsSnapshot(
            DefaultSfxVolume, DefaultMusicVolume, SimClock.DefaultTicksPerSecond, DefaultMatureContentFilter,
            DefaultLanguage, 0);

        public bool Equals(GameSettingsSnapshot other)
        {
            return SfxVolume.Equals(other.SfxVolume)
                && MusicVolume.Equals(other.MusicVolume)
                && SimulationTicksPerSecond == other.SimulationTicksPerSecond
                && MatureContentFilter == other.MatureContentFilter
                && string.Equals(Language, other.Language, StringComparison.Ordinal)
                && AdviceIndex == other.AdviceIndex;
        }

        public override bool Equals(object obj) => obj is GameSettingsSnapshot other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = SfxVolume.GetHashCode();
                hash = (hash * 397) ^ MusicVolume.GetHashCode();
                hash = (hash * 397) ^ SimulationTicksPerSecond;
                hash = (hash * 397) ^ (MatureContentFilter ? 1 : 0);
                hash = (hash * 397) ^ (Language?.GetHashCode() ?? 0);
                hash = (hash * 397) ^ AdviceIndex;
                return hash;
            }
        }

        public override string ToString()
        {
            return $"sfx={SfxVolume:0.###} music={MusicVolume:0.###} " +
                   $"ticks={SimulationTicksPerSecond} matureFilter={MatureContentFilter} " +
                   $"language={Language ?? "(auto)"} advice={AdviceIndex}";
        }
    }

    /// <summary>
    /// The settings file's format, and every rule about what a legal value is.
    ///
    /// <para><b>Unity-free and hand-rolled on purpose.</b> <c>JsonUtility</c> is an ECall, so a codec
    /// built on it cannot be executed in this project's offline harness — and the clamping rules are
    /// exactly the sort of thing a compile cannot check. The document is a flat object with four
    /// scalar members, so a strict reader is a dozen lines and a writer is five; the alternative is a
    /// rule nobody can test.</para>
    ///
    /// <para><b>What it tolerates, and what it refuses.</b> Unknown keys are ignored (a newer build's
    /// file must not brick an older one), a missing key keeps its default (an older file must not
    /// reset a newer setting), and whitespace/key order are irrelevant. A key that is <i>present but
    /// unparseable</i> fails the whole decode: half-applying a corrupt file would leave the game in a
    /// state nobody chose, whereas refusing it falls back to the documented defaults.</para>
    /// </summary>
    public static class GameSettingsCodec
    {
        // The file's key names. Short and stable: they are what a player might hand-edit.
        public const string SfxVolumeKey = "sfxVolume";
        public const string MusicVolumeKey = "musicVolume";
        public const string TicksPerSecondKey = "simulationTicksPerSecond";
        public const string MatureContentFilterKey = "matureContentFilter";
        public const string LanguageKey = "language";
        public const string AdviceIndexKey = "adviceIndex";

        /// <summary>
        /// Forces a snapshot into the legal range: volumes clamped to 0..1 (NaN to its default),
        /// the tick rate snapped to a supported value.
        ///
        /// <para><b>NaN is not a theoretical concern here.</b> A hand-edited <c>NaN</c>, a
        /// divide-by-zero in a mod's slider or a truncated float all parse to something a
        /// <c>Mathf.Clamp01</c> would pass straight through — <c>Clamp01(NaN)</c> is NaN — and a NaN
        /// volume silences the mixer with no visible cause. It is mapped to the field's default
        /// instead.</para>
        /// </summary>
        public static GameSettingsSnapshot Clamp(in GameSettingsSnapshot raw)
        {
            return new GameSettingsSnapshot(
                ClampVolume(raw.SfxVolume, GameSettingsSnapshot.DefaultSfxVolume),
                ClampVolume(raw.MusicVolume, GameSettingsSnapshot.DefaultMusicVolume),
                SimClock.SnapToSupported(raw.SimulationTicksPerSecond),
                raw.MatureContentFilter,
                ClampLanguage(raw.Language),
                raw.AdviceIndex < 0 ? 0 : raw.AdviceIndex);
        }

        /// <summary>
        /// Normalises a language id: <c>null</c>/whitespace becomes <c>null</c> ("no choice"), anything
        /// else is trimmed.
        ///
        /// <para><b>Trimmed and not validated.</b> The id is a lookup key into a manifest this assembly
        /// cannot read, so the only rule that can be enforced here is "no accidental whitespace" — a
        /// hand-edited <c>" ru"</c> must not silently miss a pack that <c>"ru"</c> would have found.
        /// Whether the pack exists is <c>LocalisationCatalog.SetLanguage</c>'s question, and it answers
        /// it by refusing the switch and logging, not by rewriting the setting.</para>
        /// </summary>
        public static string ClampLanguage(string language)
        {
            if (string.IsNullOrWhiteSpace(language)) return GameSettingsSnapshot.DefaultLanguage;
            return language.Trim();
        }

        /// <summary>Clamps one volume. Public so a UI slider can share the exact rule.</summary>
        public static float ClampVolume(float value, float fallback)
        {
            if (float.IsNaN(value)) return fallback;
            if (value < 0f) return 0f;
            if (value > 1f) return 1f;
            return value;
        }

        /// <summary>
        /// Serialises a snapshot. Always clamps first, so the file on disk can never hold a value the
        /// loader would have to repair — the two ends then agree by construction.
        /// </summary>
        public static string Encode(in GameSettingsSnapshot snapshot)
        {
            GameSettingsSnapshot clamped = Clamp(snapshot);

            // "R" rather than a fixed format: it is the shortest string that parses back to the same
            // float, which is what makes Save-then-Load an identity rather than a rounding exercise.
            //
            // The language is written as an empty string when no choice has been made, not as `null`.
            // The reader's token scanner has a quoted-string path and a bare-token path, and `null`
            // would arrive on the bare path as the four-letter word "null" — a language id no manifest
            // has. `""` goes through the path that already means "present, no value", which is exactly
            // what "the player has not chosen" is.
            return "{\n" +
                   "  \"" + SfxVolumeKey + "\": " + clamped.SfxVolume.ToString("R", CultureInfo.InvariantCulture) + ",\n" +
                   "  \"" + MusicVolumeKey + "\": " + clamped.MusicVolume.ToString("R", CultureInfo.InvariantCulture) + ",\n" +
                   "  \"" + TicksPerSecondKey + "\": " + clamped.SimulationTicksPerSecond.ToString(CultureInfo.InvariantCulture) + ",\n" +
                   "  \"" + MatureContentFilterKey + "\": " + (clamped.MatureContentFilter ? "true" : "false") + ",\n" +
                   "  \"" + LanguageKey + "\": \"" + (clamped.Language ?? string.Empty) + "\",\n" +
                   "  \"" + AdviceIndexKey + "\": " + clamped.AdviceIndex.ToString(CultureInfo.InvariantCulture) + "\n" +
                   "}";
        }

        /// <summary>
        /// Parses a settings document. Returns false when the document is not an object or a present
        /// key carries an unparseable value; <paramref name="snapshot"/> is then
        /// <see cref="GameSettingsSnapshot.Defaults"/>.
        /// </summary>
        public static bool TryDecode(string json, out GameSettingsSnapshot snapshot)
        {
            snapshot = GameSettingsSnapshot.Defaults;

            if (string.IsNullOrWhiteSpace(json)) return false;
            if (json.IndexOf('{') < 0 || json.IndexOf('}') < 0) return false;

            float sfx = GameSettingsSnapshot.DefaultSfxVolume;
            float music = GameSettingsSnapshot.DefaultMusicVolume;
            int ticks = SimClock.DefaultTicksPerSecond;
            bool mature = GameSettingsSnapshot.DefaultMatureContentFilter;
            string language = GameSettingsSnapshot.DefaultLanguage;
            int advice = 0;

            if (TryReadToken(json, SfxVolumeKey, out string sfxToken))
            {
                if (!float.TryParse(sfxToken, NumberStyles.Float, CultureInfo.InvariantCulture, out sfx))
                {
                    return false;
                }
            }

            if (TryReadToken(json, MusicVolumeKey, out string musicToken))
            {
                if (!float.TryParse(musicToken, NumberStyles.Float, CultureInfo.InvariantCulture, out music))
                {
                    return false;
                }
            }

            if (TryReadToken(json, TicksPerSecondKey, out string ticksToken))
            {
                if (!int.TryParse(ticksToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out ticks))
                {
                    return false;
                }
            }

            if (TryReadToken(json, MatureContentFilterKey, out string matureToken))
            {
                if (!TryParseBool(matureToken, out mature)) return false;
            }

            // A quoted id, or the empty string for "no choice". A bare token here would be a
            // hand-edited `"language": ru` — unquoted — which the token scanner reports as a bare
            // token; `ClampLanguage` then keeps it verbatim and the pack lookup refuses it by name,
            // which is the one place that can tell whether such an id exists.
            if (TryReadToken(json, LanguageKey, out string languageToken))
            {
                language = ClampLanguage(languageToken);
            }

            // A tip index is not a value a hand-edited file can get dangerously wrong — the worst case
            // is a tip that does not exist, which reads as the empty string — but a non-numeric token
            // is still a corrupt file, and this codec's rule is that a corrupt file loads the defaults
            // rather than a half-applied mixture.
            if (TryReadToken(json, AdviceIndexKey, out string adviceToken))
            {
                if (!int.TryParse(adviceToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out advice))
                {
                    return false;
                }
            }

            // Clamped on the way in as well as on the way out: a file written by an older build, by a
            // mod, or by hand must not be able to install an out-of-range volume.
            snapshot = Clamp(new GameSettingsSnapshot(sfx, music, ticks, mature, language, advice));
            return true;
        }

        /// <summary>
        /// The value token that follows <c>"key"</c>, or false when the key is absent.
        ///
        /// <para><b>Present-with-no-value is not absent.</b> A truncated file can leave
        /// <c>"sfxVolume": }</c> behind, and treating that as "the key was never written" would load
        /// the defaults and silently discard every other setting in the document. The key is reported
        /// as present with an empty token instead, which every caller then rejects — an empty string
        /// parses to neither a float, an int nor a bool.</para>
        ///
        /// <para><b>Not a general JSON parser.</b> It finds the first quoted occurrence of the key and
        /// takes the token after the colon; that is sufficient for a flat document this codec itself
        /// writes, and it is documented rather than implied so nobody reuses it for a nested file. The
        /// one thing it deliberately handles is a quoted value, so a string-typed key in a future
        /// version does not swallow the rest of the line.</para>
        /// </summary>
        private static bool TryReadToken(string json, string key, out string token)
        {
            token = null;

            int keyIndex = json.IndexOf("\"" + key + "\"", StringComparison.Ordinal);
            if (keyIndex < 0) return false;

            int colon = json.IndexOf(':', keyIndex + key.Length + 2);
            if (colon < 0) return false;

            int i = colon + 1;
            while (i < json.Length && char.IsWhiteSpace(json[i])) i++;

            if (i >= json.Length)
            {
                token = string.Empty;
                return true;
            }

            if (json[i] == '"')
            {
                int end = json.IndexOf('"', i + 1);
                if (end < 0) return false;
                token = json.Substring(i + 1, end - i - 1);
                return true;
            }

            int start = i;
            while (i < json.Length && json[i] != ',' && json[i] != '}' && !char.IsWhiteSpace(json[i]))
            {
                i++;
            }

            if (i == start)
            {
                token = string.Empty;
                return true;
            }

            token = json.Substring(start, i - start);
            return true;
        }

        private static bool TryParseBool(string token, out bool value)
        {
            value = false;
            if (string.IsNullOrEmpty(token)) return false;

            if (string.Equals(token, "true", StringComparison.OrdinalIgnoreCase))
            {
                value = true;
                return true;
            }

            if (string.Equals(token, "false", StringComparison.OrdinalIgnoreCase))
            {
                value = false;
                return true;
            }

            // 0/1 as well: a hand-edited file, or one written by a tool that JSON-encodes a bool as an
            // int, should load rather than reset every other setting to its default.
            if (token == "1")
            {
                value = true;
                return true;
            }

            if (token == "0")
            {
                value = false;
                return true;
            }

            return false;
        }
    }
}
