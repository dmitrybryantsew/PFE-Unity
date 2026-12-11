namespace PFE.Systems.RPG.Data
{
    /// <summary>
    /// Interface for character stats to avoid circular dependencies.
    /// Used by PerkDefinition to check requirements without depending on CharacterStats.
    /// </summary>
    public interface ICharacterStats
    {
        int Level { get; }
        int GetSkillLevel(string skillId);
        int GetSkillTier(string skillId);
        int GetPerkRank(string perkId);

        // ── The four readers PipEffectDescriptionFormatter needs ──────────────────────────────────
        //
        // Added when `PipPage.effStr` was extracted out of PipPageInvView so the STAT page could
        // describe a perk. The formatter's level computation has a `him` branch that reads the
        // addiction table, and none of the four was reachable through this interface — which is why
        // the original method could only ever live on a MonoBehaviour.
        //
        // These are on the INTERFACE rather than passed alongside it because they are part of "what a
        // character's stats are", and because a second parallel struct of four numbers would be a
        // second thing to keep in step. `PerkDefinition.IsMet` already reads Level/GetSkillTier
        // through this same door.

        /// <summary>
        /// <c>Pers.addictions[id]</c>, or <c>0</c> for an unknown id — AS3's absent-slot reading, for
        /// which both of <c>effStr</c>'s comparisons are false.
        /// </summary>
        float Addiction(string chemId);

        /// <summary><c>Pers.himLevel</c> — the chem-intensity stage, 1 by default.</summary>
        int himLevel { get; }

        /// <summary><c>Pers.ad2</c> — the addiction severity at which an effect steps to stage 2.</summary>
        int ad2 { get; }

        /// <summary><c>Pers.ad3</c> — the addiction severity at which an effect steps to stage 3.</summary>
        int ad3 { get; }
    }
}
