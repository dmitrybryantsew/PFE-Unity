using UnityEngine;

namespace PFE.Character
{
    /// <summary>
    /// Who the player is: the name they were given and the body they chose to wear.
    ///
    /// <para><b>Why this exists as its own type.</b> Both halves were already built and then dropped:
    /// <c>NewGameSettings</c> captures <c>playerName</c> and <c>appearance</c> in the main menu,
    /// <c>CharacterCustomizationSession</c> edits a working copy of the appearance, and
    /// <c>CharacterAppearance.ToSaveData()</c> / <c>LoadFromSaveData()</c> round-trip it — but nothing
    /// ever carried either one into the gameplay scene, and nothing ever wrote them to a save. The
    /// result was the reported "I customised the character and got the default one": the dialog was a
    /// dead end, and the PipBuck fell back to the menu's <c>Littlepip</c> default forever.</para>
    ///
    /// <para><b>Why a plain class and not a MonoBehaviour.</b> A character is data, and the two things
    /// that own it — the player object in a session, and the save file — are not components. Keeping
    /// it plain is also what lets it become the file in the roster model: one character, one file, and
    /// the player merely holds a reference to whichever one is being played.</para>
    ///
    /// <para><b>What is deliberately NOT here yet.</b> Progression, inventory and gear stay in
    /// <c>PlayerStateSnapshot</c> / <c>RPGSaveData</c> / <c>GameInventorySaveData</c> for now. They are
    /// already persisted and already restored, and moving them in one step would mean rewriting the
    /// save path this slice is trying not to disturb. The roster split is where they move; the point of
    /// this type today is that identity has somewhere to live so it stops being dropped.</para>
    /// </summary>
    public sealed class CharacterProfile
    {
        /// <summary>
        /// The name the player was given. Never null — an unnamed character is the empty string, which
        /// is what the PipBuck shows as "no name yet" rather than printing the null.
        /// </summary>
        public string DisplayName = string.Empty;

        /// <summary>
        /// The chosen body. Never null: every consumer (the rig, the assembler, the preview) either
        /// dereferences it or substitutes a default, and a null here would make "not customised yet"
        /// indistinguishable from "the appearance failed to load".
        /// </summary>
        public CharacterAppearance Appearance = CharacterAppearance.CreateDefault();

        /// <summary>A character nobody has customised: the AS3 defaults under an empty name.</summary>
        public static CharacterProfile CreateDefault()
        {
            return new CharacterProfile
            {
                DisplayName = string.Empty,
                Appearance = CharacterAppearance.CreateDefault(),
            };
        }

        /// <summary>
        /// Build one from the main menu's settings, or <c>null</c> when no new game is pending.
        ///
        /// <para><b>Returns null rather than a default</b> so a caller can tell "the player started a
        /// new game" from "there is nothing to seed" — the difference decides whether an existing
        /// character may be overwritten. A default returned here would look like a real choice and
        /// would silently replace a loaded character with a grey pony.</para>
        /// </summary>
        public static CharacterProfile FromNewGameSettings(PFE.UI.MainMenu.NewGameSettings settings)
        {
            if (settings == null)
            {
                return null;
            }

            return new CharacterProfile
            {
                DisplayName = settings.playerName ?? string.Empty,
                // Clone, not the reference: the menu's settings object is a static hand-off
                // (GameBootData) and more than one reader peeks at it. Sharing the appearance
                // instance would let a later edit — a second visit to the customisation dialog, or
                // the PipBuck's own preview — mutate the character that is already in play.
                Appearance = settings.appearance?.Clone() ?? CharacterAppearance.CreateDefault(),
            };
        }

        /// <summary>
        /// A deep copy. The appearance is the only mutable member, and it is shared by the assembler,
        /// the preview and the save path — handing out the live instance is how a colour tweak in a
        /// preview ends up in the save file.
        /// </summary>
        public CharacterProfile Clone()
        {
            return new CharacterProfile
            {
                DisplayName = DisplayName ?? string.Empty,
                Appearance = Appearance?.Clone() ?? CharacterAppearance.CreateDefault(),
            };
        }

        /// <summary>Replace every field from another profile, without replacing this instance.</summary>
        public void CopyFrom(CharacterProfile other)
        {
            if (other == null)
            {
                return;
            }

            DisplayName = other.DisplayName ?? string.Empty;
            if (other.Appearance == null)
            {
                Appearance = CharacterAppearance.CreateDefault();
            }
            else if (Appearance == null)
            {
                Appearance = other.Appearance.Clone();
            }
            else
            {
                Appearance.CopyFrom(other.Appearance);
            }
        }

        /// <summary>
        /// A name fit to print. The menu allows an empty field, and an empty line in the PipBuck reads
        /// as a bug rather than as "unnamed", so the placeholder the Oracle uses is substituted here
        /// rather than at each of the three places that display it.
        /// </summary>
        public string DisplayNameOrFallback(string fallback = "Littlepip")
        {
            return string.IsNullOrWhiteSpace(DisplayName) ? fallback : DisplayName;
        }
    }
}
