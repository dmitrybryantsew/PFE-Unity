using System;
using System.Collections.Generic;

namespace PFE.ModAPI
{
    /// <summary>
    /// Value kind of a single mod setting. The host renders a matching control for each kind.
    /// </summary>
    public enum ModSettingType
    {
        Int,
        Float,
        Bool,
        Choice,
        String
    }

    /// <summary>
    /// Self-describing setting declared by a mod. Values are persisted by the host as
    /// invariant-culture strings keyed by <see cref="Key"/>; the mod reads them back through
    /// <see cref="IModSettings"/> at the moment it needs them (e.g. when building a land).
    /// </summary>
    [Serializable]
    public sealed class ModSettingDescriptor
    {
        /// <summary>Stable key the value is stored under. Never show to players.</summary>
        public string Key;

        /// <summary>Human-readable label shown in the host's mod settings panel.</summary>
        public string DisplayName;

        /// <summary>Optional longer explanation shown under the label.</summary>
        public string Description;

        public ModSettingType Type = ModSettingType.String;

        /// <summary>Invariant-culture default ("5", "true", "1.5", option id, raw string).</summary>
        public string DefaultValue = "";

        /// <summary>Lower bound for Int/Float settings.</summary>
        public float MinValue;

        /// <summary>Upper bound for Int/Float settings.</summary>
        public float MaxValue;

        /// <summary>Allowed values for Choice settings (first is the implicit default if DefaultValue is empty).</summary>
        public string[] Options = Array.Empty<string>();
    }

    /// <summary>
    /// Read access to one mod's own persisted settings, handed to the mod by the host.
    /// Live: values changed in the host UI are visible on the next read without re-registration.
    /// </summary>
    public interface IModSettings
    {
        int GetInt(string key, int fallback = 0);
        float GetFloat(string key, float fallback = 0f);
        bool GetBool(string key, bool fallback = false);
        string GetString(string key, string fallback = "");
    }

    /// <summary>
    /// A settings view with a frozen layer on top of the live one: any key the layer carries wins,
    /// every other key reads through to <see cref="Base"/>.
    ///
    /// <para><b>Why a view and not a copy.</b> A procedural land's geometry is derived from settings
    /// (grid size, room canvas, growth). The host decides them; a client must reproduce them or the
    /// two machines build different worlds from the same seed. Copying the values into the mod's own
    /// storage would make them look like the player's choice and leak into the next land; a view is
    /// scoped to the one launch request that carried it and disappears with it.</para>
    ///
    /// <para>A key present in the layer but unparseable reads as the caller's fallback, never as the
    /// live value — the frozen layer is authoritative even when it is wrong.</para>
    /// </summary>
    public sealed class OverrideModSettings : IModSettings
    {
        private readonly IModSettings _base;
        private readonly IReadOnlyDictionary<string, string> _layer;

        public OverrideModSettings(IModSettings baseSettings, IReadOnlyDictionary<string, string> layer)
        {
            _base = baseSettings;
            _layer = layer;
        }

        /// <summary>The live settings underneath the frozen layer. May be null (a mod with none).</summary>
        public IModSettings Base => _base;

        /// <summary>True when the frozen layer carries <paramref name="key"/>.</summary>
        public bool Has(string key) => key != null && _layer != null && _layer.ContainsKey(key);

        public int GetInt(string key, int fallback = 0)
        {
            if (TryGet(key, out string raw))
            {
                return int.TryParse(raw, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out int value)
                    ? value
                    : fallback;
            }
            return _base != null ? _base.GetInt(key, fallback) : fallback;
        }

        public float GetFloat(string key, float fallback = 0f)
        {
            if (TryGet(key, out string raw))
            {
                return float.TryParse(raw, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out float value)
                    ? value
                    : fallback;
            }
            return _base != null ? _base.GetFloat(key, fallback) : fallback;
        }

        public bool GetBool(string key, bool fallback = false)
        {
            if (TryGet(key, out string raw))
            {
                return bool.TryParse(raw, out bool value) ? value : fallback;
            }
            return _base != null ? _base.GetBool(key, fallback) : fallback;
        }

        public string GetString(string key, string fallback = "")
        {
            if (TryGet(key, out string raw)) return raw;
            return _base != null ? _base.GetString(key, fallback) : fallback;
        }

        private bool TryGet(string key, out string raw)
        {
            raw = null;
            return key != null && _layer != null && _layer.TryGetValue(key, out raw);
        }
    }

    /// <summary>
    /// Optional plugin capability: the mod exposes a settings schema which the host renders
    /// in the Main Menu Mods tab (a "Settings" button appears on the mod's row).
    /// Implement on the same class as <see cref="IModPlugin"/>.
    /// </summary>
    public interface IModSettingsProvider
    {
        IReadOnlyList<ModSettingDescriptor> GetSettingsSchema();
    }
}