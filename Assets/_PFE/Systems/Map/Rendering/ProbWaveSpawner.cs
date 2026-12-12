using System.Collections.Generic;
using PFE.Data.Definitions.Campaign;
using PFE.Entities.Enemies;
using PFE.Entities.Enemies.Bosses;
using PFE.Entities.Units;
using PFE.Systems.Combat;
using PFE.Systems.Map.Generation;
using UnityEngine;

namespace PFE.Systems.Map.Rendering
{
    /// <summary>
    /// Builds one <c>&lt;wave&gt;</c>'s bodies — the runtime half of <c>Probation.createWave</c>
    /// (<c>Probation.as:326-346</c>) and <c>Location.waveSpawn</c> (<c>Location.as:3000-3030</c>).
    ///
    /// <para><b>What was missing.</b> <see cref="ProbationState"/> counted a wave into <c>kolEn</c> and
    /// advanced <c>nwave</c>, and <see cref="ProbRoomSessions"/> reported which wave to build, but nothing
    /// built it. The six wave-only prob rooms (<c>w_raiders</c>, <c>w_zombie</c>, <c>w_robots</c>,
    /// <c>w_grif</c>, <c>w_necros</c>, <c>w_encl</c>) gate their clear on
    /// <c>nwave &lt; maxwave || killEn &lt; kolEn</c> (<c>Probation.as:185-188</c>), so with no spawner
    /// they could never be cleared at all — and 24 waves / 128 authored bodies were dead data.</para>
    ///
    /// <para><b>Two things the oracle does here that are easy to get wrong.</b></para>
    /// <list type="bullet">
    /// <item><description><b>The marker index is the body's index within the wave.</b>
    /// <c>createWave</c> resets <c>nspawn = 0</c> and increments it per <c>&lt;obj&gt;</c>, so the i-th
    /// body goes to <c>enspawn[i]</c> and, when the room authors fewer markers than the wave holds,
    /// to a <i>random</i> one — never to no marker at all (<c>Location.as:3010-3014</c>). That is
    /// <see cref="BossNecrRules.WavePointIndex"/>, shared rather than re-derived.</description></item>
    /// <item><description><b>Each body is <c>alarma()</c>'d.</b> <c>waveSpawn</c> ends with
    /// <c>_loc5_.alarma()</c> (<c>:3026</c>), which is what tells the newcomer to look for the player.
    /// Without it a wave stands on its markers doing nothing — the same symptom
    /// <c>BossSummonSpawner</c> documents for Mchavi's summons.</description></item>
    /// </list>
    ///
    /// <para><b>Failure is reported once and does not throw.</b> A prob room with no <c>enspawn</c> rows,
    /// no <c>RoomVisualController</c> or no unit definition is a data/wiring fault, and the oracle
    /// answers <c>null</c> for the first of those (<c>:3006-3009</c>). The wave's <c>kolEn</c> is
    /// <i>not</i> reduced to match: AS3 increments it per authored body regardless of what
    /// <c>waveSpawn</c> returned, so a room that fails to spawn stays stuck in both engines. The
    /// difference is that the port says so.</para>
    /// </summary>
    public static class ProbWaveSpawner
    {
        static bool _reportedNoPoints;
        static bool _reportedNoController;

        static readonly IReadOnlyList<UnitInstance> None = new List<UnitInstance>(0);

        /// <summary>
        /// Build the bodies of wave <paramref name="waveIndex"/> into <paramref name="session"/>'s room.
        /// </summary>
        /// <returns>
        /// The records that were created, in payload order — the caller appends them to
        /// <see cref="ProbRoomSession.WaveUnits"/> so <c>resetWave</c> can find them. Never null.
        /// </returns>
        public static IReadOnlyList<UnitInstance> Spawn(ProbRoomSession session, int waveIndex)
        {
            if (session?.Room == null) return None;
            if (session.Waves == null || waveIndex < 0 || waveIndex >= session.Waves.Count) return None;

            ProbWaveData wave = session.Waves[waveIndex];
            if (wave?.spawns == null || wave.spawns.Count == 0) return None;

            RoomInstance room = session.Room;

            // The room's enemy markers in AUTHORED order — AS3 `Location.enspawn`
            // (`RoomPopulator.RecordEnemySpawnPoints` appends in document order).
            List<SpawnPoint> points = BossSummonSpawner.WavePoints(room);
            if (points.Count == 0)
            {
                if (!_reportedNoPoints)
                {
                    _reportedNoPoints = true;
                    Debug.LogWarning(
                        $"[ProbWave] Room '{room.id}' authors no `enspawn` markers, so its waves spawn " +
                        "nothing and the room can never be cleared. AS3's waveSpawn returns null there " +
                        "too (Location.as:3006-3009) — a wave room needs markers to spawn at.");
                }

                return None;
            }

            RoomVisualController controller = RoomVisualController.FindForRoom(room);
            if (controller == null)
            {
                if (!_reportedNoController)
                {
                    _reportedNoController = true;
                    Debug.LogWarning(
                        $"[ProbWave] No live RoomVisualController owns prob room '{room.id}', so its " +
                        "waves could not be built. AS3 cannot reach this state — `loc` is the location.");
                }

                return None;
            }

            var spawned = new List<UnitInstance>(wave.spawns.Count);

            // The marker scatter's roll source. AS3 uses `Math.random()` here
            // (`Location.as:3010-3014`); the port derives it from the room key instead, so a host's
            // wave positions are reproducible on a peer and no live `UnityEngine.Random` call appears
            // in production code (RngSimLintTests). A dedicated sub-stream, so the scatter does not
            // consume the population sequence's first draws.
            PFE.Core.Rng.IRngService scatter = RoomPopulator.ResolveWaveScatterRng(room);

            for (int i = 0; i < wave.spawns.Count; i++)
            {
                ProbWaveSpawnData data = wave.spawns[i];
                if (data == null || string.IsNullOrEmpty(data.unitId)) continue;

                int index = BossNecrRules.WavePointIndex(i, points.Count, scatter.NextFloat());
                if (index < 0) continue;

                SpawnPoint point = points[index];

                // `tr` and `hero` are the placement attributes the wave node authored; everything else
                // about the body (variant, health, faction, digger tier) comes off the unit's own row,
                // exactly as it does for an authored placement.
                UnitInstance record = RoomPopulator.SpawnWaveUnit(
                    room,
                    data.unitId,
                    point.GetEnemyRoomLocalPixel(room),
                    BuildPlacementAttributes(data));

                if (record == null) continue;

                // The record is already in `room.units`; `SpawnUnitNow` builds its GameObject and leaves
                // the list alone (it is idempotent). A `false` here means the room has no physical
                // parent yet, in which case the next `RefreshAll` builds the body and this frame simply
                // cannot alarm it.
                if (!controller.SpawnUnitNow(record, point.GetEnemyUnityPosition(room)))
                {
                    spawned.Add(record);
                    continue;
                }

                if (controller.TryGetSpawnedUnit(record, out GameObject go) && go != null &&
                    go.TryGetComponent(out UnitController unit) && unit is EnemyController enemy)
                {
                    // `_loc5_.alarma()` (Location.as:3026).
                    enemy.Brain?.Alarma();
                }

                spawned.Add(record);
            }

            return spawned;
        }

        /// <summary>
        /// The wave node's authored <c>tr</c> / <c>hero</c> as a placement attribute list.
        ///
        /// <para><b>Empty strings are not written.</b> The authored path carries whatever the importer
        /// copied, but a wave node leaves both attributes off most of the time, and a
        /// <c>tr=""</c> entry would be read by <c>UnitVariantResolver</c> as an authored tier of the
        /// empty string rather than as "no tier".</para>
        /// </summary>
        static List<MapObjectAttributeData> BuildPlacementAttributes(ProbWaveSpawnData data)
        {
            var attributes = new List<MapObjectAttributeData>(2);

            if (!string.IsNullOrEmpty(data.tr))
            {
                attributes.Add(new MapObjectAttributeData { key = "tr", value = data.tr });
            }

            if (!string.IsNullOrEmpty(data.hero))
            {
                attributes.Add(new MapObjectAttributeData { key = "hero", value = data.hero });
            }

            return attributes;
        }
    }
}
