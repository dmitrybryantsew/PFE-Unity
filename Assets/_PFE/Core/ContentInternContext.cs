using System;
using System.Collections.Generic;
using PFE.Sim.Content;

namespace PFE.Core
{
    /// <summary>
    /// The ambient carrier for the interned content-id tables that <c>SimUnitState.DefinitionId</c>
    /// and <c>SimProjectileState.DefinitionId</c> address.
    ///
    /// <para><b>Ambient for the same reason as the other three.</b> The producers are a plain DI
    /// singleton (<c>ProjectileFactory</c>) and an <c>AddComponent</c>-built controller reached from
    /// <c>RoomUnitSpawner</c> — VContainer observes neither, and a static spawner cannot be
    /// constructor-injected at all. Same push-at-build shape as <see cref="RuntimeEntityIdContext"/>,
    /// <c>SinglePlayerSlotContext</c> and <c>SimAuthorityContext</c>.</para>
    ///
    /// <para><b>The tables are built lazily, and that is not premature optimisation.</b> The content
    /// registry is <i>empty</i> at container build — <c>GameDatabase</c>'s constructor creates it and
    /// the mod loader populates it afterwards — so building the tables inside the build callback would
    /// produce two empty tables and every projected <c>DefinitionId</c> would be 0 forever. The
    /// callback therefore pushes a <i>source</i>, and the table is materialised on first access.</para>
    ///
    /// <para><b>And the first access CAN precede the content load — that is the trap.</b> An earlier
    /// version of this comment asserted the opposite ("the only callers are spawn paths, and nothing
    /// can spawn before its definition exists"). It is false: a scene bootstrapped from the main menu,
    /// a remote body built on the first snapshot, and a projectile spawned during a load all reach a
    /// table before the loader has finished. Caching that empty result poisoned a whole session — the
    /// tables stayed empty, the client sent weapon key 0, the host armed nothing, and every projectile
    /// definition resolved to null, all with a healthy wire. So an empty build is now rejected and
    /// retried (see <c>Resolve</c> and <see cref="ContentBuildRetry"/>), and
    /// <see cref="EmptyBuilds"/> counts how often that happened.</para>
    ///
    /// <para><b>Two tables, not one.</b> A unit definition and a weapon definition are different
    /// content namespaces and both are addressed by a <c>ushort</c> on different records. Sharing one
    /// table would make an unrelated unit addition renumber every weapon, and would let a unit key and
    /// a weapon key be equal — two answers that must never be confused.</para>
    ///
    /// <para><b>Defaults are usable, not null.</b> Offline fixtures, editor tooling and a headless room
    /// build have no container. An empty table keeps those paths working and makes every lookup answer
    /// <see cref="ContentInternTable.Uninterned"/>, which is observable — unlike a null table, which
    /// would throw inside a per-tick projection and take the tick with it.</para>
    /// </summary>
    public static class ContentInternContext
    {
        private static ContentInternTable _units = ContentInternTable.Empty;
        private static ContentInternTable _weapons = ContentInternTable.Empty;

        private static Func<IEnumerable<string>> _unitSource;
        private static Func<IEnumerable<string>> _weaponSource;

        private static bool _unitsResolved;
        private static bool _weaponsResolved;

        private static int _unitsRetryAtMs;
        private static int _weaponsRetryAtMs;

        private static int _emptyBuilds;

        /// <summary>
        /// How many times a table was built from a source that had nothing yet, and therefore was
        /// <b>not</b> accepted. A non-zero value next to a non-zero <see cref="Count"/> means the
        /// first access beat the content load and the retry recovered — which is exactly the case
        /// that used to poison a whole session silently. Surfaced in the replication readbacks
        /// because it is the only number that separates "this build has no content" from "this build
        /// looked for content too early".
        /// </summary>
        public static int EmptyBuilds => _emptyBuilds;

        /// <summary>Unit definitions (<c>ContentType.Unit</c>). Never null; built on first access.</summary>
        public static ContentInternTable Units
        {
            get
            {
                if (!_unitsResolved)
                {
                    Resolve(ref _units, _unitSource, ref _unitsResolved, ref _unitsRetryAtMs);
                }
                return _units;
            }
        }

        /// <summary>Weapon definitions (<c>ContentType.Weapon</c>). Never null; built on first access.</summary>
        public static ContentInternTable Weapons
        {
            get
            {
                if (!_weaponsResolved)
                {
                    Resolve(ref _weapons, _weaponSource, ref _weaponsResolved, ref _weaponsRetryAtMs);
                }
                return _weapons;
            }
        }

        /// <summary>
        /// Whether a real content set has been built. False means every projected
        /// <c>DefinitionId</c> is <see cref="ContentInternTable.Uninterned"/> — a fixture or a
        /// containerless build, not a live session.
        /// </summary>
        public static bool IsConfigured => Units.Count > 0 || Weapons.Count > 0;

        /// <summary>
        /// Push the content-id sources at container build. Nulls degrade to empty rather than throwing;
        /// passing a source drops any table already built, so a content reload can call this again.
        /// </summary>
        public static void SetSources(
            Func<IEnumerable<string>> unitContentIds,
            Func<IEnumerable<string>> weaponContentIds)
        {
            _unitSource = unitContentIds;
            _weaponSource = weaponContentIds;

            _units = ContentInternTable.Empty;
            _weapons = ContentInternTable.Empty;
            _unitsResolved = unitContentIds == null;
            _weaponsResolved = weaponContentIds == null;

            // A new session starts with a clean slate: the retry windows are cleared so the first
            // access is due immediately, and the counter describes THIS session's early-build races.
            _unitsRetryAtMs = 0;
            _weaponsRetryAtMs = 0;
            _emptyBuilds = 0;
        }

        /// <summary>
        /// Push ready-made tables. The fixture and tooling path — no container, no content registry.
        /// </summary>
        public static void Configure(ContentInternTable units, ContentInternTable weapons)
        {
            _units = units ?? ContentInternTable.Empty;
            _weapons = weapons ?? ContentInternTable.Empty;
            _unitSource = null;
            _weaponSource = null;
            _unitsResolved = true;
            _weaponsResolved = true;
            _unitsRetryAtMs = 0;
            _weaponsRetryAtMs = 0;
        }

        /// <summary>
        /// Drop the built tables so the next access rebuilds from the sources. For a content reload —
        /// a mod hot-load, or a test that swaps the content set.
        /// </summary>
        public static void Invalidate()
        {
            _units = ContentInternTable.Empty;
            _weapons = ContentInternTable.Empty;
            _unitsResolved = _unitSource == null;
            _weaponsResolved = _weaponSource == null;

            // Due now, not after the retry window: an explicit invalidation is a statement that the
            // content changed, so waiting would throw away the one moment the rebuild is known to be
            // worth doing.
            _unitsRetryAtMs = 0;
            _weaponsRetryAtMs = 0;
        }

        /// <summary>Restore the containerless defaults. Bootstrap/test hook.</summary>
        public static void Reset()
        {
            _unitSource = null;
            _weaponSource = null;
            _units = ContentInternTable.Empty;
            _weapons = ContentInternTable.Empty;
            _unitsResolved = true;
            _weaponsResolved = true;
            _unitsRetryAtMs = 0;
            _weaponsRetryAtMs = 0;
            _emptyBuilds = 0;
        }

        private static void Resolve(
            ref ContentInternTable table,
            Func<IEnumerable<string>> source,
            ref bool resolved,
            ref int retryAtMs)
        {
            if (resolved) return;

            // A build with no source is the final answer: there is nothing to wait for.
            if (source == null)
            {
                table = ContentInternTable.Empty;
                resolved = true;
                return;
            }

            // Throttled: while the content is absent this runs at most twice a second, not once per
            // command tick. The consumers of these tables are hot paths (one lookup per command, one
            // per projectile), so a plain "retry until non-empty" would trade a wrong answer for a
            // frame-time bug.
            if (!ContentBuildRetry.IsDue(retryAtMs)) return;

            ContentInternTable built = ContentInternTable.Build(source());

            // An empty result is a timing fact, not an answer: the registry exists but the loader has
            // not populated it yet. Accepting it makes every projected DefinitionId 0 for the rest of
            // the session — the failure that reads as "the client's weapon will not arm" and "every
            // projectile draws nothing", with the wire perfectly healthy.
            if (built.Count == 0)
            {
                _emptyBuilds++;
                retryAtMs = ContentBuildRetry.DeferFromNow();
                return;
            }

            table = built;
            retryAtMs = 0;
            resolved = true;
        }
    }
}
