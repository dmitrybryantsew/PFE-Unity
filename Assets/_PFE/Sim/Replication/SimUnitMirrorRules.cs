namespace PFE.Sim.Replication
{
    /// <summary>Why a replicated unit record was or was not written into the local mirror.</summary>
    public enum SimUnitMirrorVerdict
    {
        /// <summary>Safe to write: same identity, same lifetime, and not a resurrection.</summary>
        Apply = 0,

        /// <summary>The record's entity hash is zero, so it names no unit. Malformed on arrival.</summary>
        SkipMalformed = 1,

        /// <summary>The record comes from a different generation of this id — a previous spawn.</summary>
        SkipStaleGeneration = 2,

        /// <summary>The record says alive, the local mirror is already dead. Death is monotonic.</summary>
        SkipDeadRegression = 3,
    }

    /// <summary>
    /// The decisions behind mirroring an NPC on a client, as pure arithmetic — the half of enemy
    /// replication the offline wall can execute.
    ///
    /// <para><b>Why enemy state needs a mirror at all.</b> Every machine generates the same world
    /// from the same seed, so every machine spawns the same NPCs with the same deterministic entity
    /// ids (<c>EntityId.CreateForRoomSpawn(roomId, unitId, index)</c>). Each of those NPCs also has
    /// an <c>EnemyBrain</c>, so without a mirror both machines run a full AI from a shared starting
    /// point and then disagree about everything the AI touches: positions, health, deaths, and
    /// therefore the loot that drops. The client's job is to <b>stop simulating</b> those units and
    /// <b>start mirroring</b> them. These rules decide which incoming record may overwrite which
    /// local state.</para>
    ///
    /// <para><b>Why the rules are per-record and not per-snapshot.</b> One snapshot can carry a
    /// stale record for a unit that died two snapshots ago, a fresh record for a unit that just
    /// spawned, and nothing at all for a unit the client has not built yet. A per-snapshot gate
    /// would have to be the strictest of those three; a per-record gate lets the good records land
    /// and counts the bad ones, which is what makes a play-test diagnosable.</para>
    /// </summary>
    public static class SimUnitMirrorRules
    {
        /// <summary>
        /// How many consecutive snapshots a mirrored unit may be missing from a room the host
        /// <i>did</i> report before the client hides it. One is not enough — a single dropped
        /// snapshot would make every enemy in the room blink — and a large number leaves a visible
        /// ghost. 30 snapshots is about two seconds at the default 15 Hz cadence.
        /// </summary>
        public const int AbsentSnapshotsBeforeHide = 30;

        /// <summary>
        /// Whether <paramref name="incoming"/> may be written over the local unit whose current
        /// lifetime is described by the other parameters.
        /// </summary>
        /// <param name="incoming">The record from the snapshot.</param>
        /// <param name="localGeneration">The local unit's <c>SimUnitState.Generation</c>.</param>
        /// <param name="localIsDead">Whether the local mirror already believes the unit is dead.</param>
        public static SimUnitMirrorVerdict Classify(
            in State.SimUnitState incoming, int localGeneration, bool localIsDead)
        {
            if (incoming.EntityHash == 0UL) return SimUnitMirrorVerdict.SkipMalformed;

            // A different generation is a different entity wearing the same hash. Applying it would
            // resurrect a corpse as a living unit at the new spawn's position.
            if (incoming.Generation != localGeneration) return SimUnitMirrorVerdict.SkipStaleGeneration;

            // Death is a reliable, monotonic event (SimUnitState.IsDead is SnapMonotonic). An
            // out-of-order snapshot that still says "alive" must not stand a corpse back up — the
            // corpse is the host's settled answer, and the next snapshot will agree with it.
            if (localIsDead && !incoming.IsDead) return SimUnitMirrorVerdict.SkipDeadRegression;

            return SimUnitMirrorVerdict.Apply;
        }

        /// <summary>Whether a unit missing from its room's record set for
        /// <paramref name="absentSnapshots"/> consecutive snapshots should be hidden.</summary>
        public static bool ShouldHide(int absentSnapshots)
        {
            return absentSnapshots >= AbsentSnapshotsBeforeHide;
        }

        /// <summary>
        /// Whether the client should treat this unit as a mirror at all. A unit with no entity id
        /// cannot be matched to a record, so mirroring it would freeze it in place forever while
        /// looking like a network problem; it is better to leave it simulating (its AI will at least
        /// do something) and let the id stamp land first.
        ///
        /// <para><b>Why the parameter is named for the camera.</b> The second fact this needs is
        /// "the local view is inside this unit" — a presentation fact the caller owns. Naming it
        /// <c>isLocalPlayer</c> made the rule look like it branched on authority, which the Sim layer
        /// must never do: host and client run the same rule, and authority is <i>who calls it</i>.
        /// </para>
        /// </summary>
        public static bool CanMirror(bool hasEntityId, bool isCameraSubject)
        {
            return hasEntityId && !isCameraSubject;
        }
    }
}
