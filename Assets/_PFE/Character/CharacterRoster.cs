using UnityEngine;

namespace PFE.Character
{
    /// <summary>
    /// A selectable character: the identity a body wears plus the progression it starts with.
    ///
    /// <para><b>Why the pairing is the unit.</b> The menu's job is "pick who you play", and a name with
    /// no sheet (or a sheet with no body) is not a character — it is half of one. Keeping them together
    /// means the picker cannot offer a preset whose stats the spawn path does not know about, which is
    /// how "the menu said level 17 but I spawned at level 1" would otherwise happen.</para>
    /// </summary>
    public sealed class CharacterPreset
    {
        public string Id;
        public string DisplayName;
        public CharacterAppearance Appearance;
        public CharacterSeedSpec Seed;

        /// <summary>The line the picker prints under the name. Derived, never authored.</summary>
        public string Summary => Seed != null
            ? Seed.Describe(BuiltInCharacterSpecs.WeaponLabel(Seed.WeaponId))
            : string.Empty;

        public CharacterProfile ToProfile()
        {
            return new CharacterProfile
            {
                DisplayName = DisplayName ?? string.Empty,
                Appearance = Appearance?.Clone() ?? CharacterAppearance.CreateDefault(),
            };
        }

        public CharacterSeedSpec ToSeed()
        {
            return Seed?.Clone();
        }
    }

    /// <summary>
    /// The characters a player may enter a world as.
    ///
    /// <para><b>What this replaces.</b> Before this existed the only way to choose a character was to
    /// type a name in the New Game panel, and the LAN flow did not even do that — <c>Connect</c> cloned
    /// whatever name the New Game panel happened to hold, so host and client both joined as
    /// <c>Littlepip</c> with the same body and no stats. A session therefore had no way to tell its two
    /// peers apart, and the host simulated both at 100 HP.</para>
    ///
    /// <para><b>Why the built-ins are code and the list is small.</b> Two entries exist to be tested,
    /// not to ship a character creator. The day user-authored characters land they belong in a
    /// persisted roster file beside the save; the lookup below is already the seam for that
    /// (<see cref="All"/> is the only thing the UI enumerates).</para>
    /// </summary>
    public static class CharacterRoster
    {
        /// <summary>
        /// "No preset": the free-form New Game path, where the player types a name and edits a body.
        /// Empty rather than null because it is stored in <c>NewGameSettings.characterId</c>, which is a
        /// string that survives a scene change.
        /// </summary>
        public const string CustomId = "";

        public static string DefaultHostId => BuiltInCharacterSpecs.BlackjackId;

        public static string DefaultClientId => BuiltInCharacterSpecs.GloryId;

        private static CharacterPreset[] _all;

        /// <summary>Every selectable preset. The UI enumerates this and nothing else.</summary>
        public static CharacterPreset[] All
        {
            get
            {
                if (_all == null)
                {
                    _all = new[]
                    {
                        Build(
                            BuiltInCharacterSpecs.BlackjackId,
                            "Blackjack",
                            // White coat and mane: the host's body, so a screenshot of the two machines
                            // side by side identifies which one is authoritative without reading a log.
                            fur: new Color32(232, 232, 232, 255),
                            hair: new Color32(255, 255, 255, 255),
                            hair2: new Color32(240, 240, 240, 255),
                            eye: new Color32(120, 200, 255, 255),
                            BuiltInCharacterSpecs.Blackjack()),
                        Build(
                            BuiltInCharacterSpecs.GloryId,
                            "Glory",
                            // Grey coat and mane: the client's body.
                            fur: new Color32(140, 140, 140, 255),
                            hair: new Color32(154, 154, 154, 255),
                            hair2: new Color32(122, 122, 122, 255),
                            eye: new Color32(255, 196, 120, 255),
                            BuiltInCharacterSpecs.Glory()),
                    };
                }

                return _all;
            }
        }

        /// <summary>The preset with this id, or null for <see cref="CustomId"/> and for anything unknown.</summary>
        public static CharacterPreset TryGet(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;

            CharacterPreset[] all = All;
            for (int i = 0; i < all.Length; i++)
            {
                if (string.Equals(all[i].Id, id, System.StringComparison.Ordinal))
                {
                    return all[i];
                }
            }

            return null;
        }

        /// <summary>
        /// The preset a role should default to: Blackjack for a host, Glory for a client.
        ///
        /// <para>It is only a default — both are offered to both roles, because a test that can only
        /// ever run host=Blackjack cannot tell a role mix-up from a preset mix-up.</para>
        /// </summary>
        public static CharacterPreset DefaultFor(PFE.Core.PfeNetLaunchRole role)
        {
            return TryGet(role == PFE.Core.PfeNetLaunchRole.Client ? DefaultClientId : DefaultHostId);
        }

        /// <summary>The label the picker shows for a selection id.</summary>
        public static string LabelFor(string id)
        {
            CharacterPreset preset = TryGet(id);
            return preset != null ? preset.DisplayName : "Custom character";
        }

        private static CharacterPreset Build(
            string id, string name, Color32 fur, Color32 hair, Color32 hair2, Color32 eye,
            CharacterSeedSpec seed)
        {
            CharacterAppearance appearance = CharacterAppearance.CreateDefault();
            appearance.furColor = fur;
            appearance.primaryHairColor = hair;
            appearance.secondaryHairColor = hair2;
            appearance.eyeColor = eye;
            appearance.showSecondaryHair = true;

            return new CharacterPreset
            {
                Id = id,
                DisplayName = name,
                Appearance = appearance,
                Seed = seed,
            };
        }
    }
}
