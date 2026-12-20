using System.Collections.Generic;
using UnityEngine;
using PFE.Data.Definitions;
using PFE.Systems.Audio;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Physics;
using PFE.Systems.Telekinesis;

namespace PFE.Systems.Map
{
    /// <summary>
    /// Lightweight runtime layer for dynamic map props.
    /// Keeps simple room-local motion and collision off the main object list so
    /// inert props do not need per-object physics behaviors.
    /// </summary>
    public sealed class RoomObjectPhysicsLayer
    {
        /// <summary>
        /// The legacy per-frame step. Deliberately <b>not</b> the canonical sim step: the per-frame
        /// driver calls <see cref="Update"/> once per rendered frame and has always used 1/60, so this
        /// value is kept for that path. The sim-driven path passes <c>SimClock.SimDt</c> (1/30)
        /// explicitly — see <c>PfeDebugSettings.SimTickRoom</c>. Public so the room heartbeat and this
        /// default cannot drift apart.
        /// </summary>
        public const float LegacyPerFrameDeltaTime = 1f / 60f;

        // ── Physics tuning surface ───────────────────────────────────────────────────────────────
        // Public so tests can pin them. This is deliberate: the projectile census found that the
        // reason four divergent gravity/acceleration literals coexisted for years was that none of
        // them was assertable. Every value below carries its AS3 citation for the same reason.

        /// <summary>
        /// Fall acceleration. AS3 applies <c>dy += World.ddy</c> once per 30 Hz frame
        /// (<c>Box.as:895</c>) and <c>World.ddy</c> is <c>1</c> px/frame² (<c>World.as:46</c>), so the
        /// correct value is <c>1 × 30² = 900</c> px/s². The old 1800 was 2× too strong — the same
        /// doubling as the divergent <c>ddy</c> literals reconciled in the projectile census.
        /// </summary>
        public const float GravityPixelsPerSecond = 900f;

        /// <summary>
        /// Terminal fall speed. AS3 gates the integrator with <c>if(!isPlav &amp;&amp; dy &lt;
        /// World.maxdy)</c> (<c>Box.as:893</c>) where <c>World.maxdy = 20</c> px/frame
        /// (<c>World.as:48</c>) → <c>20 × 30 = 600</c> px/s. The port had no clamp at all, so a long
        /// fall could exceed AS3's terminal velocity.
        /// </summary>
        public const float MaxFallSpeedPixelsPerSecond = 600f;

        /// <summary>
        /// Ground friction. AS3 damps horizontal speed on landing: <c>dx *= 0.92</c>, and snaps to a
        /// full stop when <c>|dx| &lt; 5</c> px/frame (<c>Box.as:1090-1096</c>). Applied here as a
        /// <i>rate</i> — <c>Pow(0.92, deltaTime × 30)</c> — so one 1/30 sim tick is exactly one AS3
        /// frame and the legacy 1/60 per-frame path decays at the same speed per unit time.
        /// </summary>
        public const float GroundFriction = 0.92f;
        public const float GroundStopPixelsPerFrame = 5f;

        /// <summary>AS3 <c>Box.forces()</c> water damping — <c>dy *= 0.65; dx *= 0.65;</c> (<c>Box.as:902-911</c>).</summary>
        public const float WaterDamping = 0.65f;

        /// <summary>AS3 horizontal wall rebound — <c>if(dx &gt; 10) dx = -dx * 0.2;</c> (<c>Box.as:995-1030</c>).</summary>
        public const float WallReboundSpeedPixelsPerFrame = 10f;
        public const float WallReboundFactor = 0.2f;

        /// <summary>AS3 floor bounce gate — <c>if(dy &lt; 5 || massa &gt; 1) dy = 0; else dy *= -0.2;</c> (<c>Box.as:1082-1089</c>).</summary>
        public const float FloorBounceSpeedPixelsPerFrame = 5f;
        public const float FloorBounceFactor = 0.2f;

        /// <summary>Stop threshold in the port's px/s units (<c>5 × 30 = 150</c>).</summary>
        public const float GroundStopPixelsPerSecond =
            GroundStopPixelsPerFrame * PFE.Core.SimClock.CanonicalTicksPerSecond;

        /// <summary>
        /// The service prop landing samples play through — thread E, replacing the retired
        /// <c>SoundBus.Current</c>. Pushed by the room heartbeat (<see cref="RoomInstance.SoundService"/>,
        /// stamped by <c>LandMap</c>); null is the legitimate soundless-scene answer, and the offline
        /// fixtures that build a bare layer get silence for free.
        /// </summary>
        public ISoundService SoundService { get; set; }

        // ── TelekinesisFollowSpeed: REMOVED ──────────────────────────────────────────────────────
        //
        // <b>Removed.</b> This used to be <c>const float TelekinesisFollowSpeed = 14f</c> — an invented
        // proportional follow rate (<c>v = toTarget × 14</c>) with no AS3 counterpart. It is gone rather
        // than retuned, because AS3's controller is a different <i>shape</i>, not a different number:
        //
        //   1. the player's hold tick nudges the held object's own dx/dy toward the cursor PER AXIS —
        //      a ±15 px deadzone, `+= teleAccel` until teleSpeed is reached (UnitPlayer.as:1247-1262;
        //      teleSpeed = 8, teleAccel = 1 at :57/:59). That IS position tracking, as accel to a cap.
        //   2. Box.forces() then damps it — dx *= 0.8; dy *= 0.8 while levit is set (Box.as:906-910).
        //
        // There is no proportional term anywhere in it. StepHeldObject now runs that model; the
        // arithmetic lives in PFE.Systems.Telekinesis.TelekinesisMath.
        // ────────────────────────────────────────────────────────────────────────────────────────

        const float MinimumImpactSpeed = 220f;

        /// <summary>
        /// Maximum movement per collision check. AS3 substeps with <c>World.maxdelta = 9</c> px
        /// (<c>World.as:52</c>, used at <c>Box.as:610-620</c>); the port used 8. The substep count is
        /// AS3's <c>floor(max / maxdelta) + 1</c>, not the port's old <c>ceil(max / 8)</c>. The two
        /// agree at small distances but diverge in bands — at 17 px the old form took 3 substeps where
        /// AS3 takes 2, so the old code subdivided more than AS3 did in exactly the range where the
        /// limit was being exceeded. Verified numerically before changing it (17 → 2, not 3).
        /// </summary>
        public const float SubstepDistancePixels = 9f;

        /// <summary>
        /// AS3's substep count: <c>floor(maxDistance / maxdelta) + 1</c> (<c>Box.as:616</c>). Pure, so
        /// it can be asserted directly without a room. AS3 wraps it in a two-branch guard — when
        /// <c>|dx| &lt; maxdelta &amp;&amp; |dy| &lt; maxdelta</c> it takes a single un-subdivided step
        /// (<c>Box.as:610-613</c>), otherwise it uses this count (<c>Box.as:614-623</c>). The formula
        /// already returns 1 for exactly that first range, so the two branches collapse into one here
        /// and the port needs no guard of its own.
        /// </summary>
        public static int SubstepCount(float maxDistance)
        {
            return Mathf.FloorToInt(Mathf.Max(0f, maxDistance) / SubstepDistancePixels) + 1;
        }

        /// <summary>
        /// Ground friction for one step: below the stop threshold the box is halted outright,
        /// otherwise damped by <see cref="GroundFriction"/> per AS3 frame. Pure, so the rate and the
        /// threshold can be asserted without a room. AS3 <c>Box.as:1090-1096</c>.
        /// </summary>
        public static float ApplyGroundFriction(float velocityX, float deltaTime)
        {
            if (Mathf.Abs(velocityX) < GroundStopPixelsPerSecond)
            {
                return 0f;
            }

            return velocityX * Mathf.Pow(
                GroundFriction, deltaTime * PFE.Core.SimClock.CanonicalTicksPerSecond);
        }

        /// <summary>
        /// Fall speed for one step: gravity accelerates until the AS3 terminal velocity, then stops
        /// accelerating. Pure, and the clamp is inside the gate exactly as AS3 writes it
        /// (<c>Box.as:893</c> — <c>if(!isPlav &amp;&amp; dy &lt; World.maxdy)</c>).
        /// </summary>
        public static float IntegrateFallSpeed(float velocityY, float deltaTime)
        {
            if (velocityY <= -MaxFallSpeedPixelsPerSecond)
            {
                return velocityY;
            }

            return Mathf.Max(
                -MaxFallSpeedPixelsPerSecond, velocityY - GravityPixelsPerSecond * deltaTime);
        }

        readonly List<ObjectInstance> _dynamicObjects = new List<ObjectInstance>();
        readonly HashSet<ObjectInstance> _dynamicObjectLookup = new HashSet<ObjectInstance>();
        int _lastKnownRoomObjectCount = -1;

        // Scratch membership set for SyncWithRoom, rebuilt every call. Reused (Clear keeps capacity)
        // so the O(n) build costs no allocation after the first tick.
        //
        // Why it exists: the prune below used to ask `roomObjects.Contains(tracked)` once per tracked
        // object, which is `List<T>.Contains` — an O(n) scan of reference comparisons. At 338 tracked
        // props in a 338-object room that is ~114,000 comparisons EVERY TICK, and it was the second
        // biggest line in the 2026-12-08 sim breakdown (0.30 ms of a 2.48 ms tick). Set membership is
        // the same predicate — ObjectInstance is a class with no custom equality, so both sides compare
        // references — at O(n + tracked) instead of O(n x tracked).
        readonly HashSet<ObjectInstance> _roomObjectScratch = new HashSet<ObjectInstance>();

        // ── Static shelf props — the surfaces this layer never integrates ────────────────────────────
        //
        // <b>The oracle has one list, this layer had two halves of it.</b> AS3's `Unit.checkShelf`
        // walks `loc.objs` — every box in the room, integrated or not — and takes the first one whose
        // `shelf` is set (`Unit.as:2716-2719`). This port only ever tracked *dynamic* props
        // (`IsDynamicPhysicalProp()`), so an object that is never integrated was also never a floor.
        //
        // <b>What that cost.</b> `platform2`/`platform3` — the button-operated platforms, 38 + 5
        // placements across 50 of the 640 imported rooms — author `shelf="1"` and `wall="1"` and
        // resolve to `MapObjectPhysicalCapability.DoorOccupancy` (family `Platform`, `:638-643`).
        // `DoorOccupancy` has no consumer anywhere in the port, and the only other solidity path,
        // tile stamping (`AreaTriggerSystem.UpdateDoorTileCollision`), runs for definitions that
        // author `door=` — which these do not. So a platform had no collision of any kind: the unit
        // walked through it, and once it moved, fell through it.
        //
        // <b>Why a separate list rather than widening `_dynamicObjects`.</b> Nothing here is
        // integrated: a platform's position is written by `MovingPlatformState.Step` (an authored
        // `<move>` node), not by gravity or a throw. Feeding it to `StepDynamicObject` would run
        // `FollowSupport`/`IntegrateFallSpeed`/friction on an object that must not fall, and to
        // `_impactCandidates` a prop that AS3 explicitly excludes — `attDrop` lives in `Box.run`,
        // whose whole moving branch is gated on `wall == 0` (`Box.as:596`), and both platforms are
        // `wall="1"`. So this list feeds the shelf query and nothing else.
        //
        // <b>Measured scope.</b> Exactly four definitions in the 202-definition catalog are
        // non-dynamic and shelf-capable: `platform2`, `platform3`, and the two spike props
        // (`spikes`, `fspikes`, already registered as traps). No crate, terminal, table or door
        // changes behaviour — every one of those is either dynamic (already tracked) or `wall > 0`
        // without an authored `shelf`.
        readonly List<ObjectInstance> _staticShelfObjects = new List<ObjectInstance>();
        readonly HashSet<ObjectInstance> _staticShelfLookup = new HashSet<ObjectInstance>();

        // ── Per-tick query candidate lists ───────────────────────────────────────────────────────
        //
        // <b>What these fix.</b> Both unit-side prop queries used to walk `_dynamicObjects` from
        // scratch, once per unit per step, and re-decide per candidate everything that does not depend
        // on the unit asking. With 24 units and ~90 props that is 24 x 90 candidate tests per step,
        // 50 steps a second -- and the measured camp capture showed `phys.prop.impactQuery` alone
        // costing 21.4 s of self time over a 21.8 s window, 0.457 ms per call, because the sweep was
        // asked on every motor-less unit every step whether or not anything was falling.
        //
        // The unit-independent half of each filter is now decided ONCE per prop-layer tick, into a
        // short list, so a query walks only props that could possibly qualify. This is the shape the
        // oracle has: `Box.as:630` gates `attDrop()` once, on the box, before any unit is examined --
        // the port had that same gate, but inside the per-candidate loop, so it paid for the whole scan
        // in order to discover that nothing was moving.
        //
        // <b>What is deliberately NOT hoisted.</b> Anything that can change between the rebuild and a
        // later query within the same tick stays in the per-call loop: `isActive`, `IsDestroyed()`,
        // `isHeldByTelekinesis` and the AABB overlap are all re-tested per call. Hoisting those would
        // let a prop grabbed mid-tick still damage what it is waved through, which is exactly the
        // `!levit` half of `Box.as:630`. The lists are a filter, not a snapshot of the answer.
        //
        // <b>Why rebuilt in Update() rather than lazily.</b> Rebuilding at the end of the prop layer's
        // own tick keeps the lists in step with the props by construction: if `Update` is not running,
        // the props are not moving either, so a list that is one tick old is still the right list. A
        // lazily-stamped rebuild keyed on `_tickCount` would instead go stale *forever* on a room whose
        // prop layer never ticks -- the failure would be "crates stop hurting units", with nothing red.
        //
        // <b>Why a flat struct array and not a List&lt;ObjectInstance&gt;.</b> The two shelf queries used
        // to walk a list of instances and, per candidate, call `IsDestroyed()`, `runtimeState`,
        // `GetCachedPixelSize()` (a Dictionary hash lookup) and `GetApproximateBoundsWithSize` — which
        // allocates a Rect and re-reads the position — in order to reject most candidates on one float
        // comparison. Measured in the camp: `phys.prop.surfaceUnder` self 1,041.8 ms over 31,855 calls,
        // i.e. ~130 ns per candidate, for work that is three float compares. The struct below is the
        // same information resolved once per rebuild, so the per-call loop is field reads and compares.
        //
        // <b>What is cached and what is not.</b> Size, `shelf` and the state object are cached: a prop's
        // size and its definition cannot change while it falls. The <i>position</i> is read live through
        // `Obj.position` (see the geometry properties below) because `TryFindShelfSurface` runs inside
        // the prop-stepping loop, where a support earlier in the list has already moved this tick —
        // caching positions would make a falling crate land on where its support was last tick.
        PropCandidate[] _propCandidates = new PropCandidate[0];
        int _propCandidateCount;

        /// <summary>How many of <see cref="_propCandidates"/> passed `Obj.shelf` at the last rebuild.</summary>
        int _shelfCandidateCount;

        readonly List<ImpactCandidate> _impactCandidates = new List<ImpactCandidate>();

        /// <summary>
        /// One tracked prop, with the unit-independent half of both shelf filters resolved.
        ///
        /// <para><b>Everything the old per-candidate loop did before the first comparison, minus the
        /// parts that can change mid-tick.</b> `isActive`, `runtimeState.isDestroyed` and
        /// `isHeldByTelekinesis` stay LIVE in the query loop — a prop grabbed or destroyed between the
        /// rebuild and a later query must stop being a floor immediately, which is the `!levit` half of
        /// <c>Unit.as:2719</c>. `shelf` is cached because it is a definition/attribute question
        /// (<see cref="ObjectInstance.IsShelf"/>) that no runtime state can flip.</para>
        /// </summary>
        struct PropCandidate
        {
            public ObjectInstance Obj;
            public MapObjectRuntimeStateData Runtime;
            public MapObjectDynamicStateData State;
            public float SizeX;
            public float SizeY;
            public bool IsShelf;

            public PropCandidate(ObjectInstance obj, MapObjectRuntimeStateData runtime,
                                 MapObjectDynamicStateData state, float sizeX, float sizeY, bool isShelf)
            {
                Obj = obj;
                Runtime = runtime;
                State = state;
                SizeX = sizeX;
                SizeY = sizeY;
                IsShelf = isShelf;
            }

            // `GetApproximateBounds` with the size already resolved: the rect is centred on X and has
            // its bottom at `position.y` (ObjectInstance.GetApproximateBoundsWithSize).
            public float XMin => Obj.position.x - SizeX * 0.5f;
            public float XMax => Obj.position.x + SizeX * 0.5f;
            public float Top => Obj.position.y + SizeY;
        }

        /// <summary>
        /// Set whenever the candidate arrays could be out of date: the tracked set changed, a prop
        /// started or stopped moving, or the layer was cleared. Starts true so an untouched layer is
        /// still correct.
        ///
        /// <para><b>Why a dirty flag and not a rebuild inside <see cref="Update(RoomInstance, float)"/>.</b>
        /// These queries are public API and the fixtures drive them directly — construct a layer,
        /// <c>Register</c> a prop, set its velocity, ask — without ever calling <c>Update</c>. A list
        /// rebuilt only in <c>Update</c> would be empty there, so every one of those tests would fail
        /// while the game looked fine. Building on demand removes that whole class of divergence, and
        /// it also removes the stale-forever case: a room whose prop layer stops ticking still answers
        /// from a list that any mutation marks dirty.</para>
        ///
        /// <para><b>Why it is no longer marked every tick.</b> `Update` used to mark it unconditionally,
        /// so a room where nothing moves rebuilt both lists — and re-parsed `shelf` for every prop
        /// (<c>MapObjectDefinition.IsShelf</c> scans the legacy attributes four times) — 515 times in
        /// the profiled run, for 276 ms of `phys.prop.candidates`. Nothing in this array depends on the
        /// tick: the geometry is read live, `shelf` is immutable, and the flags are re-tested per call.
        /// It is now marked only when the <i>tracked set</i> changes, which is the only thing that can
        /// alter its membership.</para>
        /// </summary>
        bool _queryCandidatesDirty = true;

        /// <summary>
        /// Set whenever <see cref="_impactCandidates"/> could be out of date.
        ///
        /// <para><b>Deliberately NOT the same flag as <see cref="_queryCandidatesDirty"/>.</b> The two
        /// lists have different membership rules and different change triggers, and sharing one flag
        /// was a real defect: the shelf array only cares about the tracked set, while the impact list
        /// only cares about <c>velocity != 0</c> — and velocity is written from <i>outside</i> this
        /// layer. <c>TilePhysicsController.RegisterSupportProp</c> sets it when a unit lands on a prop
        /// (the momentum share), and a save restore writes it wholesale. The old edge-trigger compared
        /// velocity across <c>StepDynamicObject</c> only, so a prop pushed from rest by a landing unit
        /// went 0 → non-zero with no edge observed: it stayed <b>absent from the impact list</b>, and
        /// therefore harmless, until it stopped and started again.</para>
        ///
        /// <para><b>Why rebuilding it every tick is cheap.</b> Membership is one null check and two
        /// float compares per prop — no <c>IsShelf()</c> parse, no pixel size, no rect. The 276 ms the
        /// per-tick rebuild used to cost was entirely the shelf half. Rebuilding this list at the end of
        /// every <see cref="Update(RoomInstance, float)"/> is the same O(N) walk that was already there,
        /// and it makes the list impossible to drift out of sync with the velocity it describes.</para>
        /// </summary>
        bool _impactCandidatesDirty = true;

        /// <summary>Invalidate both candidate lists; they are rebuilt on the next query (or tick).</summary>
        void MarkQueryCandidatesDirty()
        {
            _queryCandidatesDirty = true;
            _impactCandidatesDirty = true;
        }

        /// <summary>Rebuild the shelf candidate array if anything has changed since it was last built.</summary>
        void EnsureQueryCandidates()
        {
            if (_queryCandidatesDirty)
            {
                RebuildQueryCandidates();
            }
        }

        /// <summary>
        /// Rebuild the impact list if it is stale.
        ///
        /// <para>Demand-driven for the same reason as <see cref="EnsureQueryCandidates"/>: the fixtures
        /// <c>Register</c> a prop, set its velocity and query without ever ticking the layer. The game
        /// does not rely on this — <see cref="Update(RoomInstance, float)"/> refreshes the list
        /// unconditionally at the end of every tick, which is what closes the outside-write hole.</para>
        /// </summary>
        void EnsureImpactCandidates()
        {
            if (_impactCandidatesDirty)
            {
                RebuildImpactCandidates();
            }
        }

        /// <summary>
        /// One prop that survived the <b>static</b> half of the filters this tick, plus the state object
        /// the per-call loop needs to re-test the parts that can change.
        ///
        /// <para><b>Why the velocity gates are NOT baked in here.</b> Baking them in would freeze a
        /// decision that a telekinesis throw can invalidate between the rebuild and a query — a crate
        /// thrown mid-tick would wait a full prop tick to become eligible. So this list is only a
        /// <i>superset</i>: it holds the props that moved this tick, and the exact oracle gates
        /// (<c>Box.as:632</c> / <c>:918</c>) are re-evaluated per call from live velocity, exactly as
        /// they were before this change. A prop at rest cannot pass either gate, so nothing that the
        /// old loop accepted is missing here.</para>
        /// </summary>
        struct ImpactCandidate
        {
            public ObjectInstance Obj;
            public MapObjectDynamicStateData State;

            public ImpactCandidate(ObjectInstance obj, MapObjectDynamicStateData state)
            {
                Obj = obj;
                State = state;
            }
        }

        // ── Heartbeat instrumentation ────────────────────────────────────────────────────────────
        // How many times the room has actually stepped this layer, and with what step.
        //
        // This exists because "the grab succeeded but the prop never moved" has exactly two shapes --
        // the hold was refused, or nothing is ticking the room -- and from the outside they are
        // identical: silence. A probe that samples TickCount twice, a second apart, tells them apart
        // with one number.
        //
        // Counting here rather than in RoomInstance is deliberate: RoomInstance.Update already
        // early-returns when the room is inactive, so a frozen counter means "the room never reached
        // the physics layer", which is the question actually being asked.
        int _tickCount;
        float _lastTickDeltaTime;
        int _lastTickDynamicObjectCount;

        /// <summary>
        /// Times <see cref="Update(RoomInstance, float)"/> has actually run. Frozen across a second of
        /// real time means the room is not ticking this layer — see <c>tele probe</c>'s <c>[1b]</c>.
        /// </summary>
        public int TickCount => _tickCount;

        /// <summary>
        /// How many props this layer is tracking. This is the list size every prop query used to walk
        /// per call, so it is the number that decides whether the query cost is a shape problem or a
        /// constant-factor one — read it beside <see cref="ShelfCandidateCount"/> and
        /// <see cref="ImpactCandidateCount"/> to see how much of it the per-tick pre-filter removes.
        /// </summary>
        public int TrackedDynamicObjectCount => _dynamicObjects.Count;

        /// <summary>
        /// Props that could be a surface — the unit-independent half of <c>Unit.checkShelf</c>, as of
        /// the last rebuild.
        ///
        /// <para>Rebuilds first if the arrays are dirty: this is a diagnostic read (the <c>phys</c>
        /// dev-console line), and a count that is one stale tick behind is a number that answers a
        /// different question than the one it is printed beside.</para>
        /// </summary>
        public int ShelfCandidateCount
        {
            get
            {
                EnsureQueryCandidates();
                return _shelfCandidateCount;
            }
        }

        /// <summary>
        /// Non-dynamic props registered as surfaces — the `platform2`/`platform3` family. Read beside
        /// <see cref="TrackedDynamicObjectCount"/> and <see cref="ShelfCandidateCount"/>: a room whose
        /// platforms never appear here is a room where a platform is still a picture.
        /// </summary>
        public int StaticShelfCount => _staticShelfObjects.Count;

        /// <summary>
        /// Props that moved this tick — the list the impact sweep walks.
        ///
        /// <para><b>This rebuilds unconditionally, unlike <see cref="ShelfCandidateCount"/>.</b> The
        /// shelf array is a function of the <i>tracked set</i>, which only this layer changes, so a
        /// dirty flag for it is exact. This list is a function of <c>velocity</c>, which is written from
        /// outside the layer — a landing unit's momentum share in
        /// <c>TilePhysicsController.RegisterSupportProp</c>, or a save restore — and no flag can observe
        /// those writes. Since this is a dev-console diagnostic rather than a hot path, paying one O(N)
        /// walk of two float compares per read is cheaper than printing last tick's answer.</para>
        /// </summary>
        public int ImpactCandidateCount
        {
            get
            {
                RebuildImpactCandidates();
                return _impactCandidates.Count;
            }
        }

        /// <summary>The step passed to the most recent <see cref="Update(RoomInstance, float)"/>.</summary>
        public float LastTickDeltaTime => _lastTickDeltaTime;

        /// <summary>Dynamic-object count after the most recent tick, so a mid-run rebuild is visible.</summary>
        public int LastTickDynamicObjectCount => _lastTickDynamicObjectCount;

        public IReadOnlyList<ObjectInstance> DynamicObjects => _dynamicObjects;
        public int DynamicObjectCount => _dynamicObjects.Count;

        public void EnsureSynchronized(List<ObjectInstance> roomObjects)
        {
            SyncWithRoom(roomObjects);
        }

        // ── AS3 `loc.Trap` — the static spike traps ────────────────────────────────────────────────
        //
        // `RoomPopulator.CreateTrap` has always built an `ObjectInstance` with `objectType = "trap"`
        // (540 of the 639 shipped rooms place at least one) and NOTHING read it: the object drew the
        // shared `vismine` sprite and was otherwise inert. That is the whole of "the traps do nothing".
        //
        // They live on this layer rather than in a system of their own because this layer is the one
        // per-room object registry a unit already holds a reference to (`SetObjectPhysicsLayer`), and
        // the query shape is identical to the prop-impact one: "which static object overlaps this
        // unit's box right now".

        /// <summary>
        /// One placed spike trap, with its trigger volume and authored numbers resolved once per room
        /// object list.
        ///
        /// <para>The volume comes from the definition's <c>@sX</c>/<c>@sY</c>/<c>@size</c>/<c>@wid</c>/
        /// <c>@floor</c>, <b>not</b> from the imported sprite, because that is how the oracle computes it
        /// (<c>Trap.as:79-94</c>). The shared <c>vismine</c> sprite is 38x38 px while a <c>spikes</c>
        /// trigger box is a whole 40 px tile — deriving the box from the art would leave every trap 2 px
        /// shy on each side, which is exactly the kind of quiet mismatch that reads as "it works
        /// sometimes".</para>
        /// </summary>
        public sealed class TrapEntry
        {
            public readonly ObjectInstance Object;

            /// <summary>The trigger volume in room-local pixels, Y up. See <see cref="TrapTriggerMath"/>.</summary>
            public readonly TrapTriggerMath.TrapBox Box;

            /// <summary>AS3 <c>@att</c> — 1 fires on a faller, 2 on a riser. <c>Trap.as:108-111</c>.</summary>
            public readonly int TriggerAttribute;

            /// <summary>AS3 <c>@damage</c>, the authored per-hit magnitude. <c>Trap.as:95</c>.</summary>
            public readonly float DamageAttribute;

            internal TrapEntry(ObjectInstance obj, in TrapTriggerMath.TrapBox box, int trigger, float damage)
            {
                Object = obj;
                Box = box;
                TriggerAttribute = trigger;
                DamageAttribute = damage;
            }
        }

        readonly List<TrapEntry> _traps = new List<TrapEntry>();

        /// <summary>
        /// Membership set for <see cref="_traps"/>. <see cref="Register"/> is called both directly by
        /// <c>RoomInstance.AddObject</c> and again by <see cref="Rebuild"/>'s loop, so without this an
        /// object would be entered twice and a unit standing on one trap would be hit by "two".
        /// </summary>
        readonly HashSet<ObjectInstance> _trapLookup = new HashSet<ObjectInstance>();

        /// <summary>The number of spike traps currently registered for this room.</summary>
        public int TrapCount => _traps.Count;

        /// <summary>The registered traps, in registration order. Read-only; the entries are immutable.</summary>
        public IReadOnlyList<TrapEntry> Traps => _traps;

        /// <summary>
        /// Read one object as a trap, or report that it is not one.
        ///
        /// <para><c>objectType == "trap"</c> is the marker <c>RoomPopulator.CreateTrap</c> stamps, and it
        /// is the same string <c>MapObjectDefinition.GetResolvedPlacementType</c> produces for both the
        /// tip and the family route — so a definition that reaches here by either path is caught.</para>
        /// </summary>
        static bool TryBuildTrapEntry(ObjectInstance obj, out TrapEntry entry)
        {
            entry = null;

            if (obj == null || !obj.isActive || obj.IsDestroyed())
            {
                return false;
            }

            if (!string.Equals(obj.objectType, "trap", System.StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            MapObjectDefinition definition = obj.definition;
            if (definition == null)
            {
                // No definition means no @size/@wid/@damage to read. Falling back to "one tile, zero
                // damage" would register a trap that can never fire, which is a silent no-op; refusing
                // here at least keeps the count honest.
                return false;
            }

            // Trap.as:108-115 — `spDam = @att` (field default 1), `floor = @floor.length()`.
            int trigger = ParseIntAttribute(definition, "att", TrapTriggerMath.TriggerFalling);
            bool floor = !string.IsNullOrEmpty(definition.GetAttribute("floor", string.Empty));

            // Trap.as:79-94 — `scX = (@sX > 0) ? @sX : @size * tileX`, likewise for Y.
            float extentX = TrapTriggerMath.ResolveExtentX(
                ParseIntAttribute(definition, "size", 1),
                ParseFloatAttribute(definition, "sX", 0f));
            float extentY = TrapTriggerMath.ResolveExtentY(
                ParseIntAttribute(definition, "wid", 1),
                ParseFloatAttribute(definition, "sY", 0f));

            TrapTriggerMath.TrapBox box = TrapTriggerMath.ComputeBox(
                obj.position.x, obj.position.y, extentX, extentY, floor);

            entry = new TrapEntry(
                obj, box, trigger, ParseFloatAttribute(definition, "damage", 0f));
            return true;
        }

        static int ParseIntAttribute(MapObjectDefinition definition, string key, int defaultValue)
        {
            return int.TryParse(
                definition.GetAttribute(key, string.Empty),
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out int parsed)
                ? parsed
                : defaultValue;
        }

        static float ParseFloatAttribute(MapObjectDefinition definition, string key, float defaultValue)
        {
            return float.TryParse(
                definition.GetAttribute(key, string.Empty),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out float parsed)
                ? parsed
                : defaultValue;
        }

        void RemoveTrap(ObjectInstance obj)
        {
            if (!_trapLookup.Remove(obj))
            {
                return;
            }

            for (int i = _traps.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(_traps[i].Object, obj))
                {
                    _traps.RemoveAt(i);
                    return;
                }
            }
        }

        /// <summary>
        /// The trap half of a unit's step — AS3 <c>Trap.step</c>/<c>Trap.attKorp</c>
        /// (<c>Trap.as:147-197</c>), inverted so the <i>unit</i> asks rather than the trap.
        ///
        /// <para><b>Why inverted.</b> The oracle iterates <c>loc.units</c> inside each trap's own
        /// <c>step()</c>. The port has no per-object step driver for static map objects, and inventing
        /// one would add a second clock; the unit already has exactly one step and already sweeps for
        /// prop impacts on it. The two are equivalent for the same reason the prop sweep's comment gives:
        /// the predicate is a pure overlap test, so "every trap against every unit" is the same set of
        /// hits whichever way it is enumerated.</para>
        ///
        /// <para><b>First hit wins, and that is the oracle's behaviour.</b> <c>Trap.attKorp</c> opens
        /// with <c>if(param1 == null || Boolean(param1.neujaz)) return false;</c> and every firing arm
        /// sets <c>neujaz = neujazMax</c>, so a unit straddling two traps is hit by one and refused by
        /// the rest. The caller grants the immunity window; this method does not.</para>
        /// </summary>
        /// <param name="unitFeetBoundsPixels">The unit's AABB in room-local pixels, <c>yMin</c> at the
        /// feet — the same rect <c>UnitController</c> already builds for the prop sweep.</param>
        /// <param name="unitDyAs3">The unit's vertical velocity in <b>AS3 sign</b> (positive = falling).
        /// Build it with <see cref="TrapTriggerMath.ToAs3Dy"/>; the port's own velocity is up-positive
        /// and passing it raw inverts every trap.</param>
        /// <param name="unitOsnDyAs3">AS3 <c>osndy</c>, the support's last-tick displacement. The port
        /// does not carry it for tile support, so callers pass 0 — see
        /// <see cref="TrapTriggerMath.TryResolveDamage"/>.</param>
        public bool TryFindImpactingTrapFor(
            Rect unitFeetBoundsPixels,
            float unitDyAs3,
            float unitOsnDyAs3,
            float massa,
            float difficulty,
            bool isFlying,
            out TrapEntry trap,
            out float damage)
        {
            trap = null;
            damage = 0f;

            if (_traps.Count == 0)
            {
                return false;
            }

            // AS3 `param1.X` is the unit's centre; the port hands over a rect, so take the midpoint.
            // `RoomLocalFeetBoundsPixels` puts the feet at yMin and the head at yMax.
            float centerX = unitFeetBoundsPixels.xMin + unitFeetBoundsPixels.width * 0.5f;
            float feetY = unitFeetBoundsPixels.yMin;
            float headY = unitFeetBoundsPixels.yMax;

            for (int i = 0; i < _traps.Count; i++)
            {
                TrapEntry candidate = _traps[i];
                if (candidate?.Object == null || !candidate.Object.isActive || candidate.Object.IsDestroyed())
                {
                    continue;
                }

                if (TrapTriggerMath.TryResolveDamage(
                        candidate.Box,
                        candidate.TriggerAttribute,
                        candidate.DamageAttribute,
                        centerX,
                        feetY,
                        headY,
                        unitDyAs3,
                        unitOsnDyAs3,
                        massa,
                        difficulty,
                        isFlying,
                        out float resolved) &&
                    resolved > 0f)
                {
                    trap = candidate;
                    damage = resolved;
                    return true;
                }
            }

            return false;
        }

        public void Rebuild(IReadOnlyList<ObjectInstance> objects)
        {
            _dynamicObjects.Clear();
            _dynamicObjectLookup.Clear();
            _staticShelfObjects.Clear();
            _staticShelfLookup.Clear();
            _traps.Clear();
            _trapLookup.Clear();
            MarkQueryCandidatesDirty();

            if (objects == null)
            {
                _lastKnownRoomObjectCount = 0;
                return;
            }

            for (int i = 0; i < objects.Count; i++)
            {
                Register(objects[i]);
            }

            _lastKnownRoomObjectCount = objects.Count;
        }

        public bool Register(ObjectInstance obj)
        {
            if (obj == null)
            {
                return false;
            }

            obj.InitializeDynamicRuntimeState();

            // Spike traps are registered here rather than in a sweep of their own: this is the single
            // path every room object passes through (`RoomInstance.AddObject` calls it directly, and
            // `Rebuild`'s loop calls it again), so an incrementally-maintained list cannot go stale the
            // way a count-keyed rebuild can — a room that adds one trap without changing the count
            // would have kept an old list forever. `_trapLookup` makes the second call a no-op.
            if (_trapLookup.Add(obj) && TryBuildTrapEntry(obj, out TrapEntry trapEntry))
            {
                _traps.Add(trapEntry);
            }

            if (!obj.ShouldTrackInPhysicsLayer())
            {
                // Not integrated, but possibly still a floor — see _staticShelfObjects. The test is
                // `IsShelf()` and not "is a platform", because `shelf` is the oracle's own word for
                // "something may rest on top of this" (Box.as:22/:269-274) and inventing a second
                // predicate here is how the two would drift apart.
                if (IsStaticShelfProp(obj) && _staticShelfLookup.Add(obj))
                {
                    _staticShelfObjects.Add(obj);
                    MarkQueryCandidatesDirty();
                }

                return false;
            }

            if (_dynamicObjectLookup.Add(obj))
            {
                _dynamicObjects.Add(obj);
                MarkQueryCandidatesDirty();
                return true;
            }

            return false;
        }

        /// <summary>
        /// Is this prop a surface that this layer never integrates — i.e. a candidate for
        /// <see cref="_staticShelfObjects"/>?
        ///
        /// <para><b>Three terms, each of them load-bearing.</b></para>
        ///
        /// <list type="number">
        /// <item><description><b>Not already dynamic.</b> A crate is integrated by this layer and
        /// enters <see cref="_propCandidates"/> through <see cref="_dynamicObjects"/>; adding it here
        /// as well would put it in the same query twice.</description></item>
        /// <item><description><b>Physically present.</b> <see cref="MapObjectPhysicalCapability.None"/>
        /// is the classifier's answer for areas, checkpoints, spawn markers, bonuses and unit rows
        /// (<c>MapObjectDefinition.cs:618-636</c>). Those are not props, and several of them
        /// (<c>area</c>, <c>checkpoint</c>) would otherwise pass the shelf rule on their 2×2 default
        /// footprint and become invisible floors over a lift shaft.</description></item>
        /// <item><description><b><c>shelf</c>.</b> <see cref="ObjectInstance.IsShelf"/> is AS3
        /// <c>Obj.shelf</c> — default true, cleared for a prop narrower than one tile or part of wall
        /// geometry, and restored by an authored <c>shelf</c> attribute
        /// (<c>Box.as:269-274</c>). `platform2`/`platform3` are exactly the authored-attribute arm:
        /// `wall="1"` would clear them, and their `shelf="1"` puts them back.</description></item>
        /// </list>
        ///
        /// <para><b>Measured against the shipped catalog</b> (202 definition assets): four are
        /// non-dynamic and shelf-capable — <c>platform2</c>, <c>platform3</c>, <c>spikes</c>,
        /// <c>fspikes</c>. The two spike props are already traps on this layer; being a shelf as well
        /// is the oracle's answer too (<c>Trap extends Box</c>, so its <c>shelf</c> is the same
        /// field).</para>
        /// </summary>
        bool IsStaticShelfProp(ObjectInstance obj)
        {
            if (obj == null || obj.IsDestroyed())
            {
                return false;
            }

            if (obj.ShouldTrackInPhysicsLayer())
            {
                return false;
            }

            if (obj.GetResolvedPhysicalCapability() == MapObjectPhysicalCapability.None)
            {
                return false;
            }

            return obj.IsShelf();
        }

        public bool Unregister(ObjectInstance obj)
        {
            if (obj == null)
            {
                return false;
            }

            RemoveTrap(obj);

            // A static shelf can be removed from a room on its own (a script destroys or rebuilds a
            // platform), and it is not in `_dynamicObjectLookup`, so the early return below would
            // leave it in the list forever — a floor with no object behind it.
            if (_staticShelfLookup.Remove(obj))
            {
                _staticShelfObjects.Remove(obj);
                MarkQueryCandidatesDirty();
            }

            if (!_dynamicObjectLookup.Remove(obj))
            {
                return false;
            }

            _dynamicObjects.Remove(obj);
            MarkQueryCandidatesDirty();
            return true;
        }

        /// <param name="throwGraceTicks">
        /// AS3 <c>Box.t_throw</c> — the damage grace this throw carries, in prop steps. <b>The caller
        /// owns it because it is a property of the thrower, not of the prop:</b>
        /// <see cref="PFE.Systems.Physics.PropThrowGrace.PlayerThrowTicks"/> for the player,
        /// <see cref="PFE.Systems.Physics.PropThrowGrace.EnemyThrowTicks"/> (the default) for an alicorn
        /// or the boss, whose <c>throwTele</c> writes <c>isThrow</c> and never <c>t_throw</c>. Passing
        /// the player's window here for an enemy throw is what made every alicorn-thrown crate
        /// harmless; see the type's remarks.
        /// </param>
        public bool TryApplyImpulse(ObjectInstance obj, Vector2 deltaVelocity, bool treatAsThrow = false,
                                    int throwGraceTicks = 0)
        {
            if (obj == null)
            {
                return false;
            }

            Register(obj);
            if (!_dynamicObjectLookup.Contains(obj))
            {
                return false;
            }

            MapObjectDynamicStateData state = obj.runtimeState.dynamicState;
            if (!state.isHeldByTelekinesis)
            {
                state.hasTelekineticTarget = false;
            }
            state.velocity += deltaVelocity;
            state.isGrounded = false;
            state.isThrown = treatAsThrow && obj.CanBeThrown();
            state.throwGraceTicks = state.isThrown ? Mathf.Max(0, throwGraceTicks) : 0;

            // The prop just started moving outside Update, so the impact list would never see it: the
            // per-tick trigger only fires on a zero-velocity boundary crossed *inside* the step loop.
            // Press/release edges are rare, so this costs one rebuild per throw.
            MarkQueryCandidatesDirty();
            return true;
        }

        public bool TryFindNearestTelekineticObject(Vector2 origin, float maxDistancePixels, out ObjectInstance obj)
        {
            obj = null;
            float clampedMaxDistance = Mathf.Max(0f, maxDistancePixels);
            float bestDistanceSquared = clampedMaxDistance * clampedMaxDistance;

            for (int i = 0; i < _dynamicObjects.Count; i++)
            {
                ObjectInstance candidate = _dynamicObjects[i];
                if (candidate == null ||
                    !candidate.SupportsTelekinesis() ||
                    candidate.IsDestroyed() ||
                    !candidate.isActive)
                {
                    continue;
                }

                Vector2 candidatePoint = candidate.GetApproximateBounds().center;
                float distanceSquared = (candidatePoint - origin).sqrMagnitude;
                if (distanceSquared > bestDistanceSquared)
                {
                    continue;
                }

                bestDistanceSquared = distanceSquared;
                obj = candidate;
            }

            return obj != null;
        }

        /// <summary>
        /// Finds the best telekinesis grab candidate near the cursor, matching AS3's
        /// <c>UnitPlayer.as:1769-1783</c> candidate search.
        ///
        /// <para>Guards on <see cref="ObjectInstance.IsLiftable"/> (authored capability AND runtime
        /// <c>levitPoss</c>) and the AS3 mass limit (<see cref="ObjectInstance.GetAs3Massa"/> &lt;=
        /// <paramref name="maxMassa"/>).</para>
        ///
        /// <para><b>No <c>stay</c> test, matching the oracle.</b> <c>UnitPlayer.actTele</c> filters on
        /// <c>levitPoss</c> and <c>massa</c> alone (<c>UnitPlayer.as:1769-1783</c>); <c>stay</c> appears
        /// only in the HUD hint at <c>GUI.as:1326</c>, and AS3 <i>clears</i> it when it grabs
        /// (<c>:1831</c>). An earlier version of this method required <c>IsAtRest()</c>, which merged
        /// the hint into the action and refused grabs AS3 allows — most visibly a prop caught
        /// mid-flight. Removed 2026-10-02 after the owner confirmed AS3 can grab a falling object.</para>
        ///
        /// <para>The already-held test is the port's own, and it takes over what <c>stay</c> was
        /// accidentally doing: a prop that is already held must not become a candidate again.</para>
        /// </summary>
        public bool TryFindTelekineticCandidate(Vector2 cursorPixels, float maxCursorDistancePixels, float maxMassa, out ObjectInstance obj)
        {
            obj = null;
            float clampedMaxDistance = Mathf.Max(0f, maxCursorDistancePixels);
            float bestDistanceSquared = clampedMaxDistance * clampedMaxDistance;

            // The grab candidate scan. Heaviest per candidate in this file — IsLiftable() and
            // GetAs3Massa() each re-parse attributes — but it is a PRESS-edge cost, not a per-tick
            // one, so a large number here means something is calling it per frame, not that the
            // filter is slow.
            using (PFE.Core.Profiling.PfeProfiler.Region("tele.candidate",
                "telekinesis: grab candidate scan. Press-edge only — a per-frame count here is the bug."))
            {
            for (int i = 0; i < _dynamicObjects.Count; i++)
            {
                ObjectInstance candidate = _dynamicObjects[i];
                if (candidate == null ||
                    candidate.IsDestroyed() ||
                    !candidate.isActive ||
                    !candidate.IsLiftable() ||
                    candidate.GetAs3Massa() > maxMassa)
                {
                    continue;
                }

                // Held by the player (or unowned) is not re-grabbable; an enemy-held prop (a
                // non-player fracLevit stamp) CAN be stolen, matching AS3's cursor scan having no
                // levit==0 check (UnitPlayer.as:1769-1790).
                MapObjectDynamicStateData state = candidate.runtimeState?.dynamicState;
                if (candidate.IsHeldByTelekinesis() && state != null &&
                    (state.fracLevit == 0 || state.fracLevit == (int)PFE.Data.Definitions.FactionType.Player))
                {
                    continue;
                }

                Vector2 candidatePoint = candidate.GetApproximateBounds().center;
                float distanceSquared = (candidatePoint - cursorPixels).sqrMagnitude;
                if (distanceSquared < bestDistanceSquared)
                {
                    bestDistanceSquared = distanceSquared;
                    obj = candidate;
                }
            }

            return obj != null;
            }
        }

        public bool TrySetTelekineticHold(ObjectInstance obj, Vector2 targetPosition)
        {
            return TrySetTelekineticHold(obj, targetPosition, 0f, 0f);
        }

        /// <summary>
        /// The same hold, with the <b>holder's</b> controller constants — AS3 keeps <c>teleSpeed</c> /
        /// <c>teleAccel</c> per class (<c>UnitPlayer.as:57-59</c>: 8/1; <c>UnitAlicorn.as:65-67</c>:
        /// 16/4, and 20/5 on <c>tr2</c>), so a prop held by an alicorn accelerates differently from one
        /// held by the player.
        /// </summary>
        /// <param name="speedPerFrame">
        /// AS3 <c>teleSpeed</c>, px per frame. <b>Zero or negative means "the player's"</b> — see
        /// <c>MapObjectDynamicStateData.telekineticHoldSpeedPerFrame</c> for why zero is the sentinel
        /// rather than a literal.
        /// </param>
        /// <param name="holderFraction">
        /// AS3 <c>fracLevit = fraction</c> — the <b>holder's</b> faction, stamped on the prop so
        /// <c>Box.attDrop</c> can refuse to damage its own side (<c>Box.as:924</c>). <c>0</c> is
        /// "nobody" and is also AS3's default faction, so a neutral holder gets no immunity — see
        /// <c>MapObjectDynamicStateData.fracLevit</c>.
        /// </param>
        public bool TrySetTelekineticHold(ObjectInstance obj, Vector2 targetPosition,
                                          float speedPerFrame, float accelPerFrame,
                                          int holderFraction = 0)
        {
            if (obj == null || !obj.SupportsTelekinesis())
            {
                return false;
            }

            Register(obj);
            if (!_dynamicObjectLookup.Contains(obj))
            {
                return false;
            }

            MapObjectDynamicStateData state = obj.runtimeState.dynamicState;
            state.isHeldByTelekinesis = true;
            state.hasTelekineticTarget = true;
            state.telekineticTarget = targetPosition;
            state.isGrounded = false;
            state.telekineticHoldSpeedPerFrame = speedPerFrame > 0f ? speedPerFrame : 0f;
            state.telekineticHoldAccelPerFrame = accelPerFrame > 0f ? accelPerFrame : 0f;

            // `this.teleObj.fracLevit = fraction;` — the grab sites stamp the holder's own faction
            // (UnitBossAlicorn.as:632, UnitAlicorn.as:1181, UnitPlayer.as:1830), and Box.attDrop then
            // skips every unit of that faction (:924). This is why a crate the boss throws at you
            // cannot knock her own health down on the way out.
            state.fracLevit = holderFraction;

            // AS3 clears `stay` at the end of actTele (UnitPlayer.as:1831) -- it is a CONSEQUENCE of
            // being picked up, not a precondition for it. Kept because it is real oracle state (a
            // future HUD hint reads it, GUI.as:1326) and because the object is no longer at rest.
            state.stay = false;

            // A grab zeroes the prop's velocity outside the step loop, so the impact list's
            // zero-velocity boundary is crossed here rather than in Update. See TryApplyImpulse.
            MarkQueryCandidatesDirty();
            return true;
        }

        /// <param name="throwGraceTicks">
        /// AS3 <c>Box.t_throw</c> — see <see cref="TryApplyImpulse"/>; the thrower owns the window.
        /// </param>
        public bool TryReleaseTelekineticHold(ObjectInstance obj, Vector2 releaseVelocity, bool treatAsThrow = true,
                                              int throwGraceTicks = 0)
        {
            if (obj == null || obj.runtimeState == null || obj.runtimeState.dynamicState == null)
            {
                return false;
            }

            Register(obj);
            if (!_dynamicObjectLookup.Contains(obj))
            {
                return false;
            }

            MapObjectDynamicStateData state = obj.runtimeState.dynamicState;
            state.isHeldByTelekinesis = false;
            state.hasTelekineticTarget = false;
            if (treatAsThrow)
            {
                // AS3 `teleObj.dx += vec.x; teleObj.dy += vec.y;` (UnitPlayer.as:1878-1879,
                // UnitAlicorn.as:1242-1243, UnitBossAlicorn.as:697-698) — additive, so residual hold
                // momentum survives the release. `isThrow = true` is unconditional for any held Box.
                state.velocity += releaseVelocity;
                state.isThrown = true;
                state.throwGraceTicks = Mathf.Max(0, throwGraceTicks);
            }
            state.isGrounded = false;

            // The release is a throw: velocity goes from zero to non-zero outside the step loop, so the
            // impact list must be rebuilt or the thrown crate is invisible to the sweep. See TryApplyImpulse.
            MarkQueryCandidatesDirty();
            return true;
        }

        public void Update(RoomInstance room, float deltaTime = LegacyPerFrameDeltaTime)
        {
            if (room == null)
            {
                // Clear rather than leave the last tick's candidates behind. Without this a room that
                // goes away would keep answering queries from a list of props that are no longer
                // tracked — "crates still hurt units in a room you have left", which is the stale-
                // candidate failure the field block above warns about.
                ClearQueryCandidates();
                return;
            }

            _tickCount++;
            _lastTickDeltaTime = deltaTime;

            // `phys.objects.sync` is O(tracked x room.objects) — SyncWithRoom tests
            // `roomObjects.Contains(tracked)` per tracked prop, and `room.objects` is the room's
            // whole list. It is cheap per candidate but it is the one part of this layer whose cost
            // grows with the SQUARE-ish product of the two lists, so it is measured separately from
            // the stepping loop below.
            using (PFE.Core.Profiling.PfeProfiler.Region("phys.objects.sync",
                "physics: reconcile the tracked dynamic-prop list against room.objects (Contains per tracked prop)."))
            {
                SyncWithRoom(room.objects);
            }

            _lastTickDynamicObjectCount = _dynamicObjects.Count;

            if (_dynamicObjects.Count == 0)
            {
                ClearQueryCandidates();
                return;
            }

            float dt = Mathf.Max(0.0001f, deltaTime);

            using (PFE.Core.Profiling.PfeProfiler.Region("phys.objects.step",
                "physics: integrate every dynamic prop this tick. calls == ticks; total/calls == ms per tick for ALL props."))
            {
                for (int i = 0; i < _dynamicObjects.Count; i++)
                {
                    ObjectInstance obj = _dynamicObjects[i];
                    if (obj == null)
                    {
                        continue;
                    }

                    StepDynamicObject(room, obj, dt);

                    // AS3 `Box.as:646` — the throw window counts down at the END of the box's own step,
                    // outside the `wall == 0` moving branch and outside `attDrop`, so a prop that is held,
                    // resting or refused still ticks it. One tick per prop step, never scaled by
                    // `deltaTime`: this is AS3's frame counter, and a duration here would make the
                    // window depend on the frame rate (`SimLoop`'s ISimTickable rule).
                    MapObjectDynamicStateData stepped = obj.runtimeState?.dynamicState;
                    if (stepped != null)
                    {
                        stepped.throwGraceTicks = PFE.Systems.Physics.PropThrowGrace.Tick(stepped.throwGraceTicks);
                    }
                }
            }

            // The impact list is rebuilt unconditionally, and it is the only thing that is.
            //
            // It used to be edge-triggered — "mark dirty if a prop crossed the zero-velocity boundary
            // during StepDynamicObject" — which is wrong for a prop whose velocity is written from
            // OUTSIDE this loop: `TilePhysicsController.RegisterSupportProp` sets it when a unit lands
            // (the momentum share), and a save restore sets it wholesale. Neither produces an edge the
            // step loop can see, so the prop went missing from the impact sweep while it was moving.
            // Rebuilding is O(N) of two float compares — no `IsShelf()` parse — so the trigger buys
            // nothing worth that risk. See _impactCandidatesDirty.
            RebuildImpactCandidates();
        }

        /// <summary>Is this prop moving at all — the impact list's membership test.</summary>
        static bool IsMoving(Vector2 velocity)
        {
            return velocity.x != 0f || velocity.y != 0f;
        }

        void ClearQueryCandidates()
        {
            _propCandidateCount = 0;
            _shelfCandidateCount = 0;
            _impactCandidates.Clear();

            // Clearing without marking dirty would let the next query read an empty list and answer
            // "nothing here" — the silent-empty-report failure. Marking it forces a rebuild from
            // whatever `_dynamicObjects` holds at that moment.
            MarkQueryCandidatesDirty();
        }

        /// <summary>
        /// Recompute the two candidate arrays: the props that could be a surface
        /// (<c>Unit.checkShelf</c>, <c>Box.checkShelf</c>, <c>Loot.checkShelf</c>) and the props that
        /// could deal an impact (<c>Box.attDrop</c>).
        ///
        /// <para>Everything decided here is <b>unit-independent and tick-stable</b> — whether a prop is
        /// a shelf (a definition/attribute question, so it cannot change while a prop falls), its
        /// resolved pixel size, and the two velocity gates. The per-call loops re-test the flags that a
        /// telekinesis grab or a destruction can flip mid-tick; see the field block.</para>
        ///
        /// <para><b>Why it is no longer once per tick.</b> This used to run on every prop-layer tick, so
        /// <see cref="ObjectInstance.IsShelf"/> — which scans the legacy attributes four times and
        /// parses three numbers — ran for every prop, every tick: 515 rebuilds and 338 `IsShelf` calls
        /// per tick in the profiled run, 276 ms of `phys.prop.candidates` for a room where nothing had
        /// moved. See <see cref="_queryCandidatesDirty"/> for what now triggers it.</para>
        /// </summary>
        void RebuildQueryCandidates()
        {
            using (PFE.Core.Profiling.PfeProfiler.Region("phys.prop.candidates",
                "physics: rebuild the shelf + impact candidate arrays (the unit-independent half of both filters). Now rebuild-on-change, not per tick."))
            {
                ClearQueryCandidates();

                int count = 0;
                for (int i = 0; i < _dynamicObjects.Count; i++)
                {
                    ObjectInstance candidate = _dynamicObjects[i];
                    if (candidate == null)
                    {
                        continue;
                    }

                    // One EnsureStructuredData per prop per rebuild. The query loops below read
                    // `runtimeState` and `dynamicState` directly, which is only safe because every
                    // entry here was structured once — that is the cost this array exists to stop
                    // paying per candidate per call.
                    candidate.EnsureStructuredData();
                    MapObjectDynamicStateData candidateState = candidate.runtimeState.dynamicState;

                    // Unit.as:2719 — `_loc4_.shelf && !_loc4_.levit`. NOTE: no `stay`, unlike
                    // Box.checkShelf; a unit may land on a crate that is still settling and push it down.
                    //
                    // `levit` is NOT baked in: it is re-tested per call, because a prop grabbed between
                    // this rebuild and a later query must stop being a floor immediately. `shelf` IS
                    // baked in, because no runtime state can flip it.
                    bool isShelf = candidate.IsShelf();

                    if (count == _propCandidates.Length)
                    {
                        System.Array.Resize(ref _propCandidates,
                            Mathf.Max(8, _propCandidates.Length * 2));
                    }

                    Vector2 size = candidate.GetApproximatePixelSize();
                    _propCandidates[count] = new PropCandidate(
                        candidate, candidate.runtimeState, candidateState, size.x, size.y, isShelf);
                    count++;

                    if (isShelf)
                    {
                        _shelfCandidateCount++;
                    }

                    // The impact list is built by RebuildImpactCandidates, NOT here. Its membership is
                    // velocity-only, and velocity can change outside this layer, so tying it to this
                    // rebuild (which is driven by the tracked set) is what let it drift. See
                    // _impactCandidatesDirty.
                }

                _propCandidateCount = count;

                // The non-dynamic half of `Unit.checkShelf` — see _staticShelfObjects. Deliberately NOT
                // part of `_propCandidates`: `MovingPlatformSystem.BindMove` writes their positions in
                // `LateUpdate`, outside this layer's tick, so their geometry must be read live rather
                // than frozen at a rebuild. There are at most four of them in the whole catalog.
                //
                // Scanned AFTER the dynamic props so the order still matches `loc.objs`' insertion order
                // for everything that was already in it; a room's platforms are typically placed among
                // the crates, so the first-match answer can differ from the oracle's when two shelves
                // overlap. That difference is a tie-break, not a rule: both are legitimate supports and
                // the caller uses the first it finds.
                for (int i = 0; i < _staticShelfObjects.Count; i++)
                {
                    ObjectInstance candidate = _staticShelfObjects[i];
                    if (candidate == null || !candidate.isActive || candidate.IsDestroyed())
                    {
                        continue;
                    }

                    // `isHeldByTelekinesis` is always false for these — the grab path only ever looks at
                    // `_dynamicObjects` — but the term is kept because it is the oracle's `!levit`
                    // (Unit.as:2719) and a future liftable platform must not become a floor mid-flight.
                    MapObjectDynamicStateData candidateState = candidate.runtimeState?.dynamicState;
                    if (candidateState == null || candidateState.isHeldByTelekinesis)
                    {
                        continue;
                    }

                    _shelfCandidateCount++;
                }

                _queryCandidatesDirty = false;
            }
        }

        /// <summary>
        /// Rebuild <see cref="_impactCandidates"/> — the props that are moving, which is the list the
        /// impact sweep walks (<c>Box.attDrop</c>).
        ///
        /// <para><b>Its own pass, on purpose.</b> This used to be the tail of
        /// <see cref="RebuildQueryCandidates"/>, sharing one dirty flag with the shelf array. That
        /// coupled a velocity test to a tracked-set trigger, and velocity is written from outside this
        /// layer — so a prop pushed from rest by a landing unit never entered the list. Separating it
        /// costs one O(N) walk of two float compares and removes the coupling entirely.</para>
        ///
        /// <para><b>Why the pre-filter is weaker than the oracle's gates.</b> `Box.as:632` / `:918` are
        /// re-evaluated per call from live velocity, so this list only has to be a superset of what they
        /// could accept. A prop at rest cannot pass either gate, and a prop carried by a moving support
        /// (`FollowSupport` moves it by displacement, leaving velocity zero) is correctly absent — the
        /// old per-unit loop rejected it too. In a room where nothing is falling, this list is empty,
        /// which is what turns a per-unit scan of every prop into a scan of nothing.</para>
        /// </summary>
        void RebuildImpactCandidates()
        {
            using (PFE.Core.Profiling.PfeProfiler.Region("phys.prop.impactCandidates",
                "physics: rebuild the moving-prop list the impact sweep walks. Once per tick, two float compares per prop."))
            {
                _impactCandidates.Clear();

                for (int i = 0; i < _dynamicObjects.Count; i++)
                {
                    ObjectInstance candidate = _dynamicObjects[i];
                    if (candidate == null)
                    {
                        continue;
                    }

                    MapObjectDynamicStateData candidateState = candidate.runtimeState?.dynamicState;
                    if (candidateState == null || candidateState.isHeldByTelekinesis)
                    {
                        continue;
                    }

                    if (!IsMoving(candidateState.velocity))
                    {
                        continue;
                    }

                    _impactCandidates.Add(new ImpactCandidate(candidate, candidateState));
                }

                _impactCandidatesDirty = false;
            }
        }

        void SyncWithRoom(List<ObjectInstance> roomObjects)
        {
            if (roomObjects == null)
            {
                _dynamicObjects.Clear();
                _dynamicObjectLookup.Clear();
                _staticShelfObjects.Clear();
                _staticShelfLookup.Clear();
                _traps.Clear();
                _trapLookup.Clear();
                _lastKnownRoomObjectCount = 0;
                MarkQueryCandidatesDirty();
                return;
            }

            if (_lastKnownRoomObjectCount != roomObjects.Count)
            {
                Rebuild(roomObjects);
                return;
            }

            // One pass over the room builds the membership set; the two prunes below then test it in
            // O(1) each. Replaces `roomObjects.Contains(...)` inside the loops, which was O(n) per
            // tracked object and therefore quadratic per tick.
            _roomObjectScratch.Clear();
            for (int i = 0; i < roomObjects.Count; i++)
            {
                ObjectInstance candidate = roomObjects[i];
                if (candidate != null) _roomObjectScratch.Add(candidate);
            }

            bool removedAny = false;
            for (int i = _dynamicObjects.Count - 1; i >= 0; i--)
            {
                ObjectInstance tracked = _dynamicObjects[i];
                if (tracked == null ||
                    !_roomObjectScratch.Contains(tracked) ||
                    !tracked.ShouldTrackInPhysicsLayer())
                {
                    _dynamicObjectLookup.Remove(tracked);
                    _dynamicObjects.RemoveAt(i);
                    removedAny = true;
                }
            }

            // Same prune for the static shelves: this path runs when the object COUNT is unchanged, so
            // a room that swapped one platform for another would otherwise keep a stale support.
            for (int i = _staticShelfObjects.Count - 1; i >= 0; i--)
            {
                ObjectInstance shelf = _staticShelfObjects[i];
                if (shelf == null || !_roomObjectScratch.Contains(shelf) || !IsStaticShelfProp(shelf))
                {
                    _staticShelfLookup.Remove(shelf);
                    _staticShelfObjects.RemoveAt(i);
                    removedAny = true;
                }
            }

            if (removedAny)
            {
                MarkQueryCandidatesDirty();
            }
        }

        void StepDynamicObject(RoomInstance room, ObjectInstance obj, float deltaTime)
        {
            obj.InitializeDynamicRuntimeState();

            MapObjectDynamicStateData state = obj.runtimeState.dynamicState;
            if (!state.isDynamic || !obj.ShouldSimulateDynamicPhysics())
            {
                return;
            }

            if (state.isHeldByTelekinesis && obj.SupportsTelekinesis())
            {
                StepHeldObject(room, obj, state, deltaTime);
                return;
            }

            // AS3 `Box.as:571-595`, which runs at the top of the box's own step, BEFORE the movement
            // below — so a rider is carried by the support's displacement from the previous tick, and
            // is then free to fall or be blocked in its own right.
            FollowSupport(room, obj, state);

            Vector2 velocity = state.velocity;
            bool inWater = IsPropInWater(room, obj);

            // AS3 `Box.forces()` — gravity is skipped entirely when `isPlav`, and water damping
            // (0.65) takes precedence over the held-prop 0.8 (Box.as:891-911).
            if (!inWater)
            {
                velocity.y = IntegrateFallSpeed(velocity.y, deltaTime);
            }

            if (inWater)
            {
                velocity *= TelekinesisMath.DampingOverInterval(WaterDamping, deltaTime);
            }
            else if (state.isGrounded)
            {
                // There is no air damping in AS3 at all — the old AirDrag = 2 was an invented force and is
                // gone. Ground friction applies only while in contact (Box.as:1090-1096).
                velocity.x = ApplyGroundFriction(velocity.x, deltaTime);
            }

            state.velocity = velocity;

            // AS3 records the tick's displacement after the move (`Box.as:643-644`,
            // `cdx = X - stX`), and that value is what a rider reads on ITS next step. Captured around
            // the move rather than derived from velocity, because what a rider must follow is where the
            // support actually ENDED UP: a support that was refused a move has a non-zero velocity and
            // zero displacement, and carrying a rider by the velocity would slide it off a crate that
            // never moved.
            Vector2 positionBeforeMove = obj.position;
            MoveWithCollision(room, obj, state, velocity * deltaTime);
            state.cdx = obj.position.x - positionBeforeMove.x;
            state.cdy = obj.position.y - positionBeforeMove.y;

            // AS3 Obj.stay -- "at rest". Box.as sets it true on landing (:1104) and clears it while
            // moving (:965/:1037/:1119); UnitPlayer.as:1831 clears it again on grab. The threshold is
            // the layer's own ground-stop speed, already used for friction, so "at rest" means the
            // same thing in both places.
            //
            // NOTE: AS3's grab action does NOT test this -- only the HUD hint (GUI.as:1326) does. See
            // MapObjectDynamicStateData.stay for the citations. It is maintained here because it is
            // real AS3 state that a future HUD hint reads, and because prop stacking reads it:
            // Box.checkShelf requires a support to be `stay` (Box.as:1198).
            state.stay = state.isGrounded &&
                         state.velocity.sqrMagnitude <= GroundStopPixelsPerSecond * GroundStopPixelsPerSecond;

            // `if(!levit && (!this.isPlav || this.ddyPlav > 0)) { stay = true; isThrow = false;
            // fracLevit = 0; }` (Box.as:1104) — the thrower's immunity ends the moment the prop
            // comes to rest, and that is the ONLY clear site in the oracle. Gated on `stay` rather
            // than on the landing transition because `stay` is this port's spelling of exactly that
            // branch's condition, and because a resting prop is re-evaluated every tick anyway.
            //
            // This line is only reached for a FREE prop: a held one returned above to
            // StepHeldObject, which is what keeps `fracLevit` alive for the whole carry.
            if (state.stay)
            {
                state.fracLevit = 0;
            }
        }

        void StepHeldObject(RoomInstance room, ObjectInstance obj, MapObjectDynamicStateData state, float deltaTime)
        {
            // Only ever runs for a prop actually being held, so its cost is "the telekinesis hold",
            // per tick. If the camp is slow while HOLDING but fine while not, this is the region.
            using (PFE.Core.Profiling.PfeProfiler.Region("phys.objects.held",
                "telekinesis: one held prop's tick (accelerate to cursor + damp + collide)."))
            {
            Vector2 targetPosition = state.hasTelekineticTarget ? state.telekineticTarget : obj.position;

            // AS3's controller, in the port's px/s units. The oracle's teleSpeed/teleAccel are px per
            // FRAME at 30 fps, so both need converting before they can meet a velocity that is
            // integrated as position += velocity * deltaTime. TelekinesisMath owns the conversion.
            //
            // The constants are the HOLDER's, not always the player's: AS3 hard-codes teleSpeed/teleAccel
            // per class (UnitPlayer.as:57-59 = 8/1, UnitAlicorn.as:65-67 = 16/4 and 20/5 on tr2), so an
            // alicorn that picks a crate up accelerates four to five times as hard as the player does.
            // A zero here means "nobody said otherwise" and falls back to the player's pair — see
            // MapObjectDynamicStateData.telekineticHoldSpeedPerFrame.
            float speedPerFrame = state.telekineticHoldSpeedPerFrame > 0f
                ? state.telekineticHoldSpeedPerFrame
                : TelekinesisMath.PlayerTeleSpeed;
            float accelPerFrame = state.telekineticHoldAccelPerFrame > 0f
                ? state.telekineticHoldAccelPerFrame
                : TelekinesisMath.PlayerTeleAccel;

            float speedCap = TelekinesisMath.PerFrameVelocityToPerSecond(speedPerFrame);
            float accelStep = TelekinesisMath.PerFrameAccelToPerSecondSquared(accelPerFrame) * deltaTime;

            // Compare the object's AABB CENTRE to the cursor on BOTH axes, matching AS3.
            //
            // AS3's hold tick (`UnitPlayer.as:1247-1262`) writes `teleObj.dx`/`teleObj.dy` from four
            // per-axis tests, and the vertical pair reads
            //   `if(teleObj.Y - teleObj.scY / 2 < celY - 15) teleObj.dy += teleAccel;`
            // — i.e. it compares the object's vertical MIDDLE to the cursor. Its `X` is already the
            // horizontal centre (`X1 = X - scX/2`, `X2 = X + scX/2`).
            //
            // `ObjectInstance.position.y` is the object's BOTTOM, not its centre:
            // `GetApproximateBounds` builds `Rect(x - w/2, y, w, h)` and `Rect.y` is the bottom edge
            // in a y-up world. Feeding `position.y` in raw therefore biases the vertical target by
            // half the object's height — 40 px for `mcrate1` (position 560, centre 600), which is
            // nearly three times the 15 px deadzone it is being compared against. The prop would
            // settle visibly low and refuse to rise the last stretch to the cursor.
            //
            // This is the same bottom/centre confusion the candidate filter already had fixed for it
            // (`ReferencePoint` in `PlayerTelekinesisController`). The filter and the step must agree
            // on the reference point or the object settles somewhere neither of them asked for.
            Vector2 objCenter = obj.GetApproximateBounds().center;

            Vector2 velocity = state.velocity;
            velocity.x = TelekinesisMath.HoldAccelStep(objCenter.x, targetPosition.x, velocity.x,
                                                       speedCap, accelStep, TelekinesisMath.Deadzone);
            velocity.y = TelekinesisMath.HoldAccelStep(objCenter.y, targetPosition.y, velocity.y,
                                                       speedCap, accelStep, TelekinesisMath.Deadzone);

            // Box.forces() runs after the player's hold tick in AS3, so the damping is applied to the
            // just-nudged velocity. Exponent form because 0.8 is per FRAME, and this may be called at
            // any rate -- the naive product would damp twice as often at 60 Hz. Water's 0.65 takes
            // precedence over the levit 0.8 (Box.as:902-911).
            float damping = IsPropInWater(room, obj) ? WaterDamping : TelekinesisMath.LevitDamping;
            velocity *= TelekinesisMath.DampingOverInterval(damping, deltaTime);

            state.velocity = velocity;
            state.isGrounded = false;

            // A held object is not at rest. This is bookkeeping, not a gate: "already held" is asked
            // directly via IsHeldByTelekinesis, because the grab gate deliberately ignores `stay`.
            state.stay = false;

            // AS3 `Box.as:571-575` -- while levitating, the box clears `stay`, `fixPlav` and its
            // support link. A held prop is lifted OFF whatever it was resting on, so it must stop
            // following that prop's displacement; otherwise a crate you pick up out of a stack would
            // keep being carried by the crate it just left. It also cannot be a support itself while
            // held, because Box.checkShelf requires `stay` (Box.as:1198).
            state.osnova = null;

            MoveWithCollision(room, obj, state, velocity * deltaTime);
            }
        }

        void MoveWithCollision(RoomInstance room, ObjectInstance obj, MapObjectDynamicStateData state, Vector2 totalDelta)
        {
            float maxDistance = Mathf.Max(Mathf.Abs(totalDelta.x), Mathf.Abs(totalDelta.y));
            int steps = SubstepCount(maxDistance);
            Vector2 stepDelta = totalDelta / steps;

            for (int i = 0; i < steps; i++)
            {
                if (!Mathf.Approximately(stepDelta.x, 0f))
                {
                    TryMoveAxis(room, obj, state, new Vector2(stepDelta.x, 0f), false);
                }

                if (!Mathf.Approximately(stepDelta.y, 0f))
                {
                    TryMoveAxis(room, obj, state, new Vector2(0f, stepDelta.y), true);
                }
            }
        }

        void TryMoveAxis(RoomInstance room, ObjectInstance obj, MapObjectDynamicStateData state, Vector2 delta, bool verticalAxis)
        {
            if (verticalAxis)
            {
                state.isGrounded = false;
            }

            Vector2 candidatePosition = obj.position + delta;

            // AS3 `Box.as:973-983` — hitting either room edge clamps the prop and reverses its
            // horizontal velocity rather than rejecting the move short of the edge.
            if (!verticalAxis)
            {
                Vector2 sizePixels = obj.GetApproximatePixelSize();
                float halfWidth = sizePixels.x * 0.5f;
                float roomWidthPixels = room.width * WorldConstants.TILE_SIZE;

                if (candidatePosition.x - halfWidth < 0f)
                {
                    candidatePosition.x = halfWidth;
                    state.velocity = new Vector2(Mathf.Abs(state.velocity.x), state.velocity.y);
                }
                else if (candidatePosition.x + halfWidth >= roomWidthPixels)
                {
                    candidatePosition.x = roomWidthPixels - 1f - halfWidth;
                    state.velocity = new Vector2(-Mathf.Abs(state.velocity.x), state.velocity.y);
                }
            }

            if (HasCollision(room, obj, candidatePosition, state.isHeldByTelekinesis, state.isThrown))
            {
                // Record the refusal for the held prop so `tele probe` can name the blocking tile.
                // Scoped to the held object on purpose: a prop resting on the ground refuses a
                // downward move every single tick, so recording unconditionally would write four
                // fields per prop per tick for a diagnostic that only ever reads the held one.
                if (state.isHeldByTelekinesis)
                {
                    state.hasRejectedMove = true;
                    state.rejectedMoveVertical = verticalAxis;
                    state.rejectedMoveCandidate = candidatePosition;
                    state.rejectedMoveTick = _tickCount;
                }

                float impactSpeed = verticalAxis ? Mathf.Abs(state.velocity.y) : Mathf.Abs(state.velocity.x);
                if (impactSpeed >= MinimumImpactSpeed && obj.IsDynamicPhysicalProp())
                {
                    state.lastImpactSpeed = impactSpeed;
                }

                if (verticalAxis)
                {
                    bool landedOnFloor = delta.y < 0f;
                    if (landedOnFloor)
                    {
                        state.isGrounded = true;

                        // AS3 `Box.as:1074-1077` — the landing sample. Played HERE, before the velocity
                        // is zeroed below, because the gate and the volume are both read off `dy` and
                        // `dy` is gone by the next statement. See PlayLandingSound.
                        PlayLandingSound(room, obj, state);
                    }

                    ApplyVerticalCollisionResponse(obj, state, landedOnFloor);
                }
                else
                {
                    ApplyHorizontalCollisionResponse(state);
                }

                state.isThrown = false;
                return;
            }

            // ── AS3's prop-shelf fallback (`Box.as:1049`) ─────────────────────────────────────────
            //
            // Reached only when the tile sweep above found nothing, and guarded further on
            // `!levit && !isThrow` exactly as the oracle guards it: a prop being carried or thrown
            // passes OVER another prop rather than landing on it. Its own collision against walls is
            // unaffected — that is the refusal branch above, which runs first.
            //
            // This is the whole of "I can't build a tower". Without it a falling crate has nothing to
            // land on, because `HasCollision` can only see tiles, so every crate falls to the floor and
            // a stack is impossible.
            if (verticalAxis && delta.y < 0f && !state.isHeldByTelekinesis && !state.isThrown &&
                TryFindSupportProp(obj, delta.y, out ObjectInstance support, out float supportTop))
            {
                state.osnova = support;
                state.isGrounded = true;
                state.isThrown = false;

                // The oracle's shelf branch falls through into the SAME `if(_loc4_)` block that plays the
                // landing sample (`Box.as:1069-1077`), so a crate landing on another crate thuds exactly
                // like one landing on a tile. Omitting it here would make the top of a stack silent.
                PlayLandingSound(room, obj, state);

                ApplyVerticalCollisionResponse(obj, state, landedOnFloor: true);

                // AS3 `Box.as:1069-1071`: `Y = _loc4_; Y1 = Y - scY; Y2 = Y;` — the prop's BOTTOM is
                // placed on the support's TOP edge. `ObjectInstance.position.y` is the bottom in the
                // port as well (`GetApproximateBounds` builds `Rect(x - w/2, y, w, h)`), so this is a
                // direct copy rather than a centre/edge conversion.
                obj.position = new Vector2(obj.position.x, supportTop);
                return;
            }

            // ── AS3 `Box.as:1057-1063` — the bottomless room ────────────────────────────────────────
            //
            // `if(Y >= loc.spaceY * Tile.tileY - 1 && loc.bezdna) { this.invis = true;
            // if(vis) this.remVisual(); }`. Reached only on a DOWNWARD step, exactly as the oracle
            // reaches it only inside `if(dy > 0)` — a prop sitting on the floor of a bottomless room
            // must not be eaten by a horizontal shove.
            //
            // The port's `invis` is `isActive = false`: every consumer already treats that as "not in
            // the world" (the visual layer disables the renderer, `ShouldSimulateDynamicPhysics`
            // refuses to integrate, `TryFindShelfSurface` refuses to be a shelf, the impact list
            // skips it). `fellOutOfWorld` is the separate marker that lets
            // `RoomInstance.RestoreFallenProps` put it back without un-`off`ing props a script
            // switched off — see that field's doc.
            if (verticalAxis && delta.y < 0f &&
                BottomlessRule.FallsOut(candidatePosition.y, IsBottomless(room)))
            {
                obj.position = candidatePosition;
                obj.fellOutOfWorld = true;
                obj.isActive = false;

                state.velocity = Vector2.zero;
                state.isGrounded = false;
                state.isThrown = false;
                state.isHeldByTelekinesis = false;
                state.hasTelekineticTarget = false;
                return;
            }

            obj.position = ClampToRoomBounds(room, obj, candidatePosition);
        }

        /// <summary>
        /// AS3 <c>Box.as:995-1030</c> — a horizontal wall hit rebounds at 20% when the prop is moving
        /// faster than 10 px/frame, otherwise it stops dead.
        /// </summary>
        static void ApplyHorizontalCollisionResponse(MapObjectDynamicStateData state)
        {
            float reboundThreshold =
                TelekinesisMath.PerFrameVelocityToPerSecond(WallReboundSpeedPixelsPerFrame);
            state.velocity = Mathf.Abs(state.velocity.x) > reboundThreshold
                ? new Vector2(-state.velocity.x * WallReboundFactor, state.velocity.y)
                : new Vector2(0f, state.velocity.y);
        }

        /// <summary>
        /// AS3 <c>Box.as:1082-1089</c> — a light prop falling faster than 5 px/frame bounces at 20%;
        /// heavy props (massa &gt; 1) and slow contacts stop dead. Ceiling hits always stop dead.
        /// </summary>
        static void ApplyVerticalCollisionResponse(ObjectInstance obj, MapObjectDynamicStateData state, bool landedOnFloor)
        {
            if (!landedOnFloor)
            {
                state.velocity = new Vector2(state.velocity.x, 0f);
                return;
            }

            float fallSpeedPerFrame = -state.velocity.y / TelekinesisMath.As3FramesPerSecond;
            bool stopDead = fallSpeedPerFrame < FloorBounceSpeedPixelsPerFrame || obj.GetAs3Massa() > 1f;
            state.velocity = stopDead
                ? new Vector2(state.velocity.x, 0f)
                : new Vector2(state.velocity.x, -state.velocity.y * FloorBounceFactor);
        }

        /// <summary>
        /// AS3 <c>Box.checkWater()</c> (<c>Box.as:1144-1158</c>) — the <c>isPlav</c> sample, 45% of the
        /// body height above its bottom. Room-local tile grid, Y up.
        /// </summary>
        static bool IsPropInWater(RoomInstance room, ObjectInstance obj)
        {
            if (room == null || room.tiles == null)
            {
                return false;
            }

            Vector2 sizePixels = obj.GetApproximatePixelSize();
            float sampleX = obj.position.x;
            float sampleY = obj.position.y + sizePixels.y * 0.45f;

            int tileX = Mathf.FloorToInt(sampleX / WorldConstants.TILE_SIZE);
            int tileY = Mathf.FloorToInt(sampleY / WorldConstants.TILE_SIZE);
            TileData tile = room.GetTileAtCoord(new Vector2Int(tileX, tileY));
            return tile != null && tile.hasWater;
        }

        /// <summary>
        /// AS3 <c>loc.bezdna</c> for this room, read through the room's environment. A room with no
        /// environment object is the offline-fixture case and answers <c>false</c>, which is also the
        /// oracle's declaration default (<c>Location.as:143</c>).
        /// </summary>
        static bool IsBottomless(RoomInstance room)
        {
            return room != null && room.environment != null && room.environment.bezdna;
        }

        /// <summary>
        /// AS3 <c>Box.as:1074-1077</c> — a prop's landing sample, played when it reaches a surface:
        /// <code>
        /// if(dy &gt; 5 &amp;&amp; this.sndFall &amp;&amp; this.sndOn)
        ///    Snd.ps(this.sndFall, X, Y, 0, dy / 15);
        /// ...
        /// this.sndOn = true;
        /// </code>
        ///
        /// <para><b>Three gates, and each one is a different question.</b> <c>dy &gt; 5</c> is the speed
        /// gate that keeps a one-pixel settle silent; <c>sndFall</c> is whether this prop has a sample at
        /// all (authored as the row's <c>@fall</c>, read through
        /// <see cref="MapObjectSoundRule.FallSound"/>); and <c>sndOn</c> is "this prop has already landed
        /// once", which is what keeps a freshly built room from thudding in unison. <c>sndOn</c> is armed
        /// at the END, on every landing including a silent one — that is the oracle's order and it is what
        /// makes the <i>first</i> contact of a prop's life the only silent one.</para>
        ///
        /// <para><b>Units.</b> <c>dy</c> is px per 30 Hz frame, positive downward; this layer's velocity
        /// is px per <i>second</i>, positive <b>up</b>. Both conversions happen here:
        /// <c>dy = -velocity.y / 30</c>. Reading <c>velocity.y</c> directly would compare 150 against 5
        /// and fire on every resting tick; forgetting the sign would fire on take-off.</para>
        ///
        /// <para><b>The volume is not clamped.</b> <c>dy / 15</c> is 1.0 at terminal speed (20 px/frame)
        /// and can exceed it for a thrown prop, which is the oracle's behaviour — the sound service
        /// already treats <c>volumeScale</c> as a scale, not a 0..1 clamp.</para>
        /// </summary>
        void PlayLandingSound(RoomInstance room, ObjectInstance obj, MapObjectDynamicStateData state)
        {
            // The speed gate runs BEFORE @fall is resolved. A resting prop passes through this
            // landing branch on every tick (gravity → refused move → landing), and resolving the
            // attribute list first would scan it per prop per tick for a sample the full gate then
            // rejects. The final decision still goes through PlaysOnLanding — the pinned predicate —
            // so the px/s → px/frame conversion and the sign live in one testable place.
            if (MapObjectSoundRule.PassesLandingSpeedGate(state.velocity.y))
            {
                string soundId = MapObjectSoundRule.FallSound(obj?.definition?.legacyAttributes);
                if (MapObjectSoundRule.PlaysOnLanding(state.velocity.y, soundId, state.soundOn))
                {
                    Vector2 origin = WorldCoordinates.RoomOriginPixel(room);
                    SoundService?.Play(
                        soundId,
                        WorldCoordinates.PixelToUnity(obj.position + origin),
                        MapObjectSoundRule.LandingVolume(state.velocity.y));
                }
            }

            // `this.sndOn = true;` (`Box.as:1108`) — the last statement of the landing branch, and it runs
            // even when the sound above was gated off.
            state.soundOn = true;
        }

        bool HasCollision(RoomInstance room, ObjectInstance obj, Vector2 candidatePosition,
                          bool isLevitating, bool isThrown)
        {
            Rect candidateBounds = obj.GetApproximateBounds(candidatePosition);
            float roomWidthPixels = room.width * WorldConstants.TILE_SIZE;
            float roomHeightPixels = room.height * WorldConstants.TILE_SIZE;

            // Leaving the room is a block, exactly as before — AS3 removes an object at
            // loc.limX/limY (Location.as:267-268), so a prop must not walk out through the wall.
            if (candidateBounds.xMin < 0f || candidateBounds.yMin < 0f ||
                candidateBounds.xMax > roomWidthPixels || candidateBounds.yMax > roomHeightPixels)
            {
                return true;
            }

            // The prop's OWN predicate — loc/Box.collisionTile, loc/Box.as:1260-1275 — not the unit's
            // shared AABB check it used to borrow through RoomInstance.CheckCollision. That shared
            // function disagreed with AS3 three ways for props: it made stairs and ramps solid (AS3
            // passes both), and it used a `porog` window for the one-way platform whose rising guard
            // was dead because the caller hardcoded velocityY = 0. See PropCollisionRule.
            //
            // Both bounds are needed: AS3's shelf clause tests the prop's CURRENT bottom against the
            // shelf top (`Y2 > phY1`, :1270), which is the "already passed through" half of a one-way
            // platform — passing only the candidate would make every shelf solid from above forever.
            Rect currentBounds = obj.GetApproximateBounds(obj.position);
            return PropCollisionRule.BlocksMove(room, candidateBounds, currentBounds, isLevitating, isThrown);
        }

        /// <summary>
        /// AS3 <c>Unit.checkShelf</c> (<c>Unit.as:2713-2741</c>) — the prop a unit is standing on, and
        /// the height of its top edge. <b>State form:</b> "is there a prop surface within
        /// <paramref name="porogPixels"/> below my feet".
        ///
        /// <para><b>Why this is a different function from <see cref="TryFindSupportProp"/>, and why they
        /// must not be merged.</b> Both answer "is there a prop under me", and they disagree on three of
        /// their four terms — each disagreement is the oracle's:</para>
        ///
        /// <list type="table">
        /// <item><term>horizontal</term><description>a unit tests full AABB overlap
        /// (<c>!(X2 &lt; box.X1 || X1 &gt; box.X2)</c>, <c>:2719</c>); a prop tests whether its
        /// <b>centre</b> is over the support (<c>Box.as:1198</c>). So a unit stands on a crate it is
        /// only half on, while a crate in the same position falls past it.</description></item>
        /// <item><term><c>stay</c></term><description>a prop's support must be at rest
        /// (<c>Box.as:1198</c>); a unit's need not be (<c>Unit.as:2719</c> has no <c>stay</c> term) —
        /// instead a unit that lands on a moving prop <i>pushes it down</i>, which is what the caller
        /// does with the returned support.</description></item>
        /// <item><term><c>levit</c></term><description>both refuse a prop held by telekinesis, because
        /// a crate floating in mid-air is not a platform for either.</description></item>
        /// </list>
        ///
        /// <para><b>Why a band and not the oracle's crossing test.</b> AS3 calls this inside its motion
        /// resolution with the step already known (<c>checkShelf(dy / param1)</c>, <c>:2340</c>), so it
        /// can ask "does this step cross the top". The port resolves a unit's groundedness <i>before</i>
        /// the step (<c>UnitController.ResolveGroundState</c> runs ahead of <c>ApplyGravity</c>), so the
        /// equivalent question is the one the port already asks of tiles: "is there a surface within one
        /// step-up allowance of my feet". <paramref name="porogPixels"/> is that allowance, and the
        /// caller passes <c>TileQueryConstants.PorogGrounded</c> — the same 10 px the tile query
        /// uses.</para>
        ///
        /// <para>The consequence is recorded rather than hidden: a unit can be reported grounded while
        /// up to <c>porog</c> px above the crate's top, where AS3 would only report it on the step that
        /// crossed. The caller snaps the unit down onto the returned surface, so the visible result is a
        /// landing of at most one porog rather than a unit hovering above a crate it is standing
        /// on.</para>
        ///
        /// <para><b>When the step IS known, use <see cref="TryFindPropCrossedThisStep"/>.</b> The band is
        /// a substitute for the crossing test, not an improvement on it, and it is only correct because
        /// the caller has no step to give. A caller that does have one — a motor, which is resolving the
        /// move — must use the crossing form: with a band, a unit whose feet are 8 px above a crate and
        /// which then moves 1 px would be snapped <i>up</i> onto it, so every prop within
        /// <c>porog</c> would behave like a magnet.</para>
        /// </summary>
        /// <param name="feetBoundsRoomLocalPixels">The unit's collider AABB in <b>room-local</b> pixels.
        /// Its <c>yMin</c> is the feet — the same convention as the tile probe, so there is no
        /// seat/centre/edge conversion to get wrong here.</param>
        /// <param name="porogPixels">How far above the surface still counts as standing on it.</param>
        /// <param name="support">The prop found, or null.</param>
        /// <param name="surfaceY">The support's top edge, room-local pixels.</param>
        /// <param name="carryPixels">
        /// AS3's <c>param2</c> — the displacement of the prop the unit was standing on last tick
        /// (<c>osndy</c>, <c>Unit.as:2340</c>/<c>:2422</c>). Both ends of the band move with it, which
        /// is the state form of the oracle's test: <c>Y2 + param2 &lt;= Y1</c> becomes
        /// <c>surface &lt;= feet + carry</c> and <c>Y2 + param1 + param2 &gt; Y1</c> becomes
        /// <c>surface &gt; feet - porog + carry</c>. Without it a platform that rose this tick has its
        /// top <i>above</i> the un-shifted band, so the rider is reported airborne and gravity wins.
        /// Zero is the old behaviour and is what every caller without a known support passes.
        /// </param>
        public bool TryFindGroundPropUnder(
            Rect feetBoundsRoomLocalPixels,
            float porogPixels,
            out ObjectInstance support,
            out float surfaceY,
            float carryPixels = 0f)
        {
            // Region is here for the CALL COUNT as much as the time: this is asked once per unit per
            // step by ResolveGroundState, so `calls / calls(sim.tick)` is the unit count and
            // `calls` per second says how often the state query runs. The work itself is charged to
            // phys.prop.surfaceUnder.
            using (PFE.Core.Profiling.PfeProfiler.Region("phys.prop.groundQuery",
                "physics: state query — 'what prop am I standing on'. Once per unit per step."))
            {
            return TryFindPropSurfaceUnder(
                feetBoundsRoomLocalPixels,
                feetBoundsRoomLocalPixels.yMin - porogPixels + carryPixels,
                out support,
                out surfaceY,
                carryPixels);
            }
        }

        /// <summary>
        /// AS3 <c>Unit.checkShelf</c> (<c>Unit.as:2713-2741</c>) — the prop this step's motion landed on.
        /// <b>Event form:</b> "does this step cross a prop's top edge".
        ///
        /// <para><b>This is the oracle's own test, translated.</b> The comparison is
        /// <c>Y2 + param2 &lt;= box.Y1 &amp;&amp; Y2 + param1 + param2 &gt; box.Y1</c> (<c>:2720</c>) — in
        /// the port's y-up space, "the surface was at or below where my feet started, and is at or above
        /// where they ended". See
        /// <see cref="PFE.Entities.Units.UnitCheckShelfMath.IsLandingOnSurface"/> for the translation and
        /// for the one deliberate deviation (<c>&gt;=</c> where the oracle has <c>&gt;</c>).</para>
        ///
        /// <para><b>Ordering and substepping.</b> A fast fall is a sequence of substeps, and only the
        /// substep that actually crosses lands: passing the whole step as one span would land on a crate
        /// the unit flew past, and passing only the destination would let it tunnel through. So a motor
        /// calls this once per substep, with that substep's before and after.</para>
        ///
        /// <para>The candidate filter is the unit-side one, identical to
        /// <see cref="TryFindGroundPropUnder"/> — full AABB overlap, <c>shelf</c>, not <c>levit</c>, and
        /// deliberately <b>no</b> <c>stay</c> (a unit may land on a crate that is still settling, and
        /// push it down: <c>Unit.as:2734-2737</c>). Only the vertical bound differs between the two
        /// methods, which is why they share one implementation.</para>
        /// </summary>
        /// <param name="feetBoundsBeforeRoomLocalPixels">The unit's collider AABB <b>before</b> the step,
        /// room-local pixels; <c>yMin</c> is the feet.</param>
        /// <param name="feetAfterRoomLocalY">The feet <b>after</b> the step, room-local pixels. Equal to
        /// the before value for a substep with no vertical motion, in which case a surface exactly at the
        /// feet still counts — see <c>UnitCheckShelfMath.IsLandingOnSurface</c> for why.</param>
        /// <param name="support">The prop landed on, or null.</param>
        /// <param name="surfaceY">The support's top edge, room-local pixels.</param>
        /// <param name="carryPixels">
        /// AS3's <c>param2</c> — the support's own last-tick displacement
        /// (<c>checkShelf(dy / param1, osndy / param1)</c>, <c>Unit.as:2340</c>). The motor passes this
        /// substep's share of the carry it already applied to the move. <b>Only the upper bound shifts
        /// here</b>, and that is not an inconsistency: the oracle's window is
        /// <c>(Y2 + param1 + param2, Y2 + param2]</c>, and the port's <paramref name="feetAfterRoomLocalY"/>
        /// already equals <c>feetBefore + step + carry</c> because the carry is folded into
        /// <c>moveY</c>. Shifting it again would double-count the platform's rise. Without the upper
        /// shift a rising platform's top sits above the window and the rider is left behind — which is
        /// what made a button-operated lift impossible to ride.
        /// </param>
        public bool TryFindPropCrossedThisStep(
            Rect feetBoundsBeforeRoomLocalPixels,
            float feetAfterRoomLocalY,
            out ObjectInstance support,
            out float surfaceY,
            float carryPixels = 0f)
        {
            // The one to watch: a motor calls this ONCE PER SUBSTEP, so its call count is
            // (units x substeps per step x ticks per second) — the only query here whose count is
            // multiplied by the substep count rather than by the unit count. If this region's calls
            // dwarf phys.prop.groundQuery's, the substep loop is the amplifier.
            using (PFE.Core.Profiling.PfeProfiler.Region("phys.prop.crossedQuery",
                "physics: event query — 'what prop did this substep cross'. Once per SUBSTEP, so its count is units x substeps."))
            {
            return TryFindPropSurfaceUnder(
                feetBoundsBeforeRoomLocalPixels,
                feetAfterRoomLocalY,
                out support,
                out surfaceY,
                carryPixels);
            }
        }

        /// <summary>
        /// The one loop behind <see cref="TryFindGroundPropUnder"/> and
        /// <see cref="TryFindPropCrossedThisStep"/>: a prop whose top edge is at or below
        /// <c>feetBounds.yMin</c> and at or above <paramref name="lowestAcceptedSurfaceRoomLocalY"/>,
        /// horizontally overlapping the feet.
        ///
        /// <para>The two callers differ only in that bound, and the difference is the whole point: a
        /// <i>state</i> query sets it one step-up allowance below the feet ("what am I standing on"), an
        /// <i>event</i> query sets it at the post-step feet ("what did this step cross"). Folding them
        /// into one function with the bound as a parameter keeps the filter — the part carrying the three
        /// oracle citations — in exactly one place.</para>
        ///
        /// <para><b><paramref name="carryPixels"/> is AS3's <c>param2</c>, and it moves the upper bound.</b>
        /// The oracle's test is <c>Y2 + param2 &lt;= Y1 &amp;&amp; Y2 + param1 + param2 &gt; Y1</c>
        /// (<c>Unit.as:2720</c>), where <c>param2</c> is <c>osndy</c> — the support's own displacement
        /// this tick (<c>:2014-2026</c>). Written as a window, the surface must lie in
        /// <c>(feetBefore + step + carry, feetBefore + carry]</c>. Dropping <c>carry</c> (what this
        /// function did) shifts the window down by the platform's rise, so a lift overtakes its rider
        /// instead of catching it. Each wrapper adds the carry to its own lower bound exactly where AS3
        /// does — see the two <c>carryPixels</c> parameter docs. <c>0</c> reproduces the old behaviour
        /// exactly.</para>
        /// </summary>
        bool TryFindPropSurfaceUnder(
            Rect feetBoundsRoomLocalPixels,
            float lowestAcceptedSurfaceRoomLocalY,
            out ObjectInstance support,
            out float surfaceY,
            float carryPixels = 0f)
        {
            // The shared scan behind both shelf queries. Its self time is the per-candidate cost —
            // which is now three float compares and three flag reads, because `shelf` and the pixel
            // size were resolved once in RebuildQueryCandidates. Measured before this change:
            // 1,041.8 ms of self time over 31,855 calls, ~130 ns per candidate.
            using (PFE.Core.Profiling.PfeProfiler.Region("phys.prop.surfaceUnder",
                "physics: the one scan behind groundQuery + crossedQuery — walks the flat shelf candidates; see phys.prop.candidates."))
            {
            support = null;
            surfaceY = 0f;

            // Demand-driven, so the fixtures — which Register a prop and query without ever ticking the
            // layer — see the same list the game does. See _queryCandidatesDirty.
            EnsureQueryCandidates();

            if (_shelfCandidateCount == 0)
            {
                return false;
            }

            float feetY = feetBoundsRoomLocalPixels.yMin + carryPixels;
            float myLeft = feetBoundsRoomLocalPixels.xMin;
            float myRight = feetBoundsRoomLocalPixels.xMax;

            // `_propCandidates` already applied the unit-independent half of this filter — `shelf`
            // (Unit.as:2719). Re-tested here is what a telekinesis grab or a destruction can flip
            // between the rebuild and now, plus the three comparisons that depend on the unit asking.
            //
            // The array preserves `_dynamicObjects` order (static shelves are scanned after it), so the
            // FIRST match is the same prop this loop returned before — the result is identical, not
            // merely equivalent.
            for (int i = 0; i < _propCandidateCount; i++)
            {
                ref PropCandidate entry = ref _propCandidates[i];
                if (!entry.IsShelf)
                {
                    continue;
                }

                ObjectInstance candidate = entry.Obj;
                if (candidate == null || !candidate.isActive || entry.Runtime.isDestroyed)
                {
                    continue;
                }

                if (entry.State.isHeldByTelekinesis)
                {
                    continue;
                }

                float candidateTop = entry.Top;

                // The surface has to be at or below the feet (it is a floor, not a lid)...
                if (candidateTop > feetY)
                {
                    continue;
                }

                // ...and no lower than the caller's bound — the step-up allowance for a state query, or
                // where this step's motion ended for an event query. The caller has already added the
                // support's displacement where AS3 adds it; see each wrapper for why the two differ.
                if (candidateTop < lowestAcceptedSurfaceRoomLocalY)
                {
                    continue;
                }

                // Full overlap, not centre-in-span — the unit-side rule.
                float candidateLeft = entry.XMin;
                if (myRight <= candidateLeft || myLeft >= candidateLeft + entry.SizeX)
                {
                    continue;
                }

                support = candidate;
                surfaceY = candidateTop;
                return true;
            }

            // The non-dynamic shelves last, with live geometry — their positions are written by
            // MovingPlatformSystem in LateUpdate, outside this layer's rebuild. See _staticShelfObjects.
            for (int i = 0; i < _staticShelfObjects.Count; i++)
            {
                ObjectInstance candidate = _staticShelfObjects[i];
                if (candidate == null || !candidate.isActive || candidate.IsDestroyed())
                {
                    continue;
                }

                MapObjectDynamicStateData candidateState = candidate.runtimeState?.dynamicState;
                if (candidateState == null || candidateState.isHeldByTelekinesis)
                {
                    continue;
                }

                Vector2 size = candidate.GetApproximatePixelSize();
                float candidateTop = candidate.position.y + size.y;
                if (candidateTop > feetY || candidateTop < lowestAcceptedSurfaceRoomLocalY)
                {
                    continue;
                }

                float candidateLeft = candidate.position.x - size.x * 0.5f;
                if (myRight <= candidateLeft || myLeft >= candidateLeft + size.x)
                {
                    continue;
                }

                support = candidate;
                surfaceY = candidateTop;
                return true;
            }

            return false;
            }
        }

        /// <summary>
        /// AS3 <c>Box.checkShelf</c> (<c>Box.as:1191-1203</c>) — the prop this one may land on, and the
        /// height of its top edge.
        ///
        /// <para><b>The oracle, and the one comparison that is easy to get wrong:</b></para>
        /// <code>
        /// if(!box.invis &amp;&amp; box.stay &amp;&amp; box.shelf
        ///    &amp;&amp; !(X &lt; box.X1 || X &gt; box.X2)          // MY CENTRE inside the support's span
        ///    &amp;&amp; Y2 &lt;= box.Y1 &amp;&amp; Y2 + dy &gt; box.Y1)  // my bottom crosses its top this step
        /// { this.osnova = box; return box.Y1; }
        /// </code>
        ///
        /// <para><b>Centre-in-span, not overlap.</b> This test is <i>not</i> the one
        /// <c>Unit.checkShelf</c> uses: a unit tests full AABB overlap
        /// (<c>!(X2 &lt; box.X1 || X1 &gt; box.X2)</c>, <c>Unit.as:2719</c>), a prop tests whether its
        /// <b>centre</b> is over the support. So a crate hanging half off the edge of another crate
        /// does <i>not</i> land on it — it falls — while a unit in the same position does. Sharing one
        /// overlap helper between the two would silently change which of them is true. See
        /// <see cref="TryFindGroundPropUnder"/> for the unit-side counterpart and the full list of
        /// differences.</para>
        ///
        /// <para><b>Three gates, all from the oracle.</b> <c>stay</c> means the support is at rest, so
        /// a crate still settling is not yet a floor. <c>shelf</c> is
        /// <see cref="ObjectInstance.IsShelf"/> — true by default, see that method. And the support must
        /// not be <c>levit</c>, i.e. not held by telekinesis: a crate floating in mid-air is not a
        /// platform.</para>
        ///
        /// <para><c>invis</c> is the port's <c>!isActive || IsDestroyed()</c> — AS3's <c>invis</c> is set
        /// when a prop falls out of the room's bottom (<c>Box.as:1059</c>), which is the port's
        /// destroyed/inactive state.</para>
        /// </summary>
        /// <param name="obj">The prop looking for something to land on.</param>
        /// <param name="deltaY">This substep's vertical motion, in pixels. <b>Negative is downward</b> in
        /// the port's y-up space, which is the direction that can land.</param>
        /// <param name="support">The prop found, or null.</param>
        /// <param name="surfaceY">The support's top edge in room-local pixels, which is where the falling
        /// prop's bottom belongs.</param>
        public bool TryFindSupportProp(ObjectInstance obj, float deltaY, out ObjectInstance support, out float surfaceY)
        {
            support = null;
            surfaceY = 0f;

            if (obj == null || _dynamicObjects.Count == 0)
            {
                return false;
            }

            Rect myBounds = obj.GetApproximateBounds();
            return TryFindShelfSurface(myBounds.center.x, myBounds.yMin, deltaY, obj, out support, out surfaceY);
        }

        /// <summary>
        /// The same search asked by something that is <b>not</b> an <see cref="ObjectInstance"/> — the
        /// port of AS3 <c>Loot.checkShelf</c> (<c>Loot.as:511-525</c>).
        ///
        /// <para><b>The oracle's two <c>checkShelf</c> methods are the same predicate.</b>
        /// <c>Box.checkShelf</c> (<c>Box.as:1191-1203</c>) and <c>Loot.checkShelf</c>
        /// (<c>Loot.as:511-525</c>) test <c>!invis &amp;&amp; stay &amp;&amp; shelf &amp;&amp; wall == 0</c>,
        /// the caller's <b>centre</b> inside the support's span, and the caller's bottom crossing the
        /// support's top this step. They differ only in whose geometry is the subject, so they share one
        /// implementation here rather than two copies of the y-flip translation — which is the part that
        /// was written inverted the first time.</para>
        ///
        /// <para><b>Why loot needed it at all.</b> A container's eject starts at the container's own
        /// centre, and a crate is a shelf; without this, loot would fall straight through the crate it
        /// came out of and land on the floor beneath it. AS3 stacks it on the crate.</para>
        /// </summary>
        /// <param name="centreXRoomLocal">The falling object's centre X, room-local pixels.</param>
        /// <param name="bottomRoomLocal">Its bottom edge, room-local pixels.</param>
        /// <param name="deltaY">This substep's vertical motion in pixels. <b>Negative is downward</b> in
        /// the port's y-up space, which is the only direction that can land.</param>
        /// <param name="surfaceY">The support's top edge in room-local pixels, or 0 when none.</param>
        public bool TryFindLootSupport(float centreXRoomLocal, float bottomRoomLocal, float deltaY,
                                       out float surfaceY)
        {
            return TryFindShelfSurface(centreXRoomLocal, bottomRoomLocal, deltaY, null, out _, out surfaceY);
        }

        /// <summary>
        /// The one scan behind <see cref="TryFindSupportProp"/> and <see cref="TryFindLootSupport"/>.
        /// </summary>
        private bool TryFindShelfSurface(float centreX, float bottom, float deltaY, ObjectInstance exclude,
                                         out ObjectInstance support, out float surfaceY)
        {
            // Prop-side shelf search (Box.checkShelf / Loot.checkShelf). Separate from
            // phys.prop.surfaceUnder because this one is asked BY the prop layer's own stepping loop and
            // by the loot fall, so its cost lands inside phys.objects.step rather than a state query.
            //
            // This used to call `IsShelf()` per candidate per substep — 374.7 ms of self time over 827
            // calls in the profiled run, almost all of it re-parsing the legacy attributes — which is
            // why it now walks the same pre-resolved array the unit queries do.
            using (PFE.Core.Profiling.PfeProfiler.Region("phys.prop.supportQuery",
                "physics: prop-side shelf search (Box/Loot.checkShelf) — per falling object, per substep."))
            {
            support = null;
            surfaceY = 0f;

            if (_dynamicObjects.Count == 0)
            {
                return false;
            }

            // The array is what carries the resolved `shelf` flag; without this the fixtures that
            // never tick the layer would scan an empty array.
            EnsureQueryCandidates();

            for (int i = 0; i < _propCandidateCount; i++)
            {
                ref PropCandidate entry = ref _propCandidates[i];
                if (!entry.IsShelf)
                {
                    continue;
                }

                ObjectInstance candidate = entry.Obj;
                if (candidate == null || ReferenceEquals(candidate, exclude))
                {
                    continue;
                }

                if (!candidate.isActive || entry.Runtime.isDestroyed)
                {
                    continue;
                }

                if (!entry.State.stay || entry.State.isHeldByTelekinesis)
                {
                    continue;
                }

                float candidateTop = entry.Top;
                float candidateLeft = entry.XMin;
                if (centreX < candidateLeft || centreX > candidateLeft + entry.SizeX)
                {
                    continue;
                }

                // ── The crossing test, TRANSLATED out of AS3's y-down space ─────────────────────
                //
                // AS3 is y-DOWN: `Y1 = Y - scY` is a prop's top (smaller y) and `Y2 = Y` its bottom
                // (larger y). The oracle's two comparisons are therefore
                //     Y2 <= box.Y1          -- my bottom is at or above the support's top
                //     Y2 + dy > box.Y1      -- and this step's fall takes me below it
                // with `dy` positive because falling increases y.
                //
                // In the port's y-UP space both the sign of "above" and the sign of `deltaY` flip, so
                // the same two comparisons are `>=` and `<` — NOT the literal forms above. Copying them
                // across untranslated inverts the whole test and the search then never finds anything:
                // which is exactly how this was written the first time, and what
                // `FallingProp_FindsAShelfPropBelowIt` caught.
                if (bottom < candidateTop)
                {
                    continue;
                }

                // This substep does not reach its top, so it is not a landing. (`!(Y2 + dy > box.Y1)`)
                if (bottom + deltaY >= candidateTop)
                {
                    continue;
                }

                support = candidate;
                surfaceY = candidateTop;
                return true;
            }

            // NOT the non-dynamic shelves. The oracle's `Box.checkShelf` does walk `loc.objs`
            // (`fe/loc/Box.as:1195`) and a `platform2` is a `Box` there, so a crate arguably should land
            // on a platform — but this port has never done that, and adding it here would be a gameplay
            // change hidden inside a performance patch. Recorded as a separate finding instead. The
            // unit-side query DOES include them (it always has); only this prop-side one does not.
            return false;
            }
        }

        /// <summary>
        /// AS3 <c>Box.attDrop</c> (<c>Box.as:914-940</c>) — the <b>hardest</b> prop that overlaps this
        /// rectangle and is moving fast enough to hurt whatever it touches.
        ///
        /// <para><b>This is the unit-driven inversion of the oracle's loop.</b> AS3 asks the question
        /// the other way round: the <i>box</i> iterates <c>loc.units</c> (<c>:922</c>) and hits each
        /// one it overlaps. The port asks it from the unit, because the unit is the side that already
        /// owns everything the hit needs — its own mass, <c>knocked</c>, <c>fixed</c>, its velocity
        /// and its damage entry point — whereas the prop side would need a
        /// <c>UnitInstance</c> → <c>UnitController</c> link that does not exist (<c>RoomInstance.units</c>
        /// holds data records with no back-pointer).</para>
        ///
        /// <para><b>Why "hardest" is not a behaviour change.</b> AS3 would let every overlapping prop
        /// run <c>udarBox</c> — but <c>udarBox</c> sets <c>neujaz = neujazMax</c> on the unit
        /// (<c>:4222</c>) and its own entry gate refuses a unit that is already <c>neujaz &gt; 0</c>
        /// (<c>:4213</c>), and <c>attDrop</c>'s per-target gate repeats the refusal (<c>:926</c>). So
        /// the <i>second</i> prop in the same window is refused no matter which prop got there first.
        /// Returning one is therefore equivalent in effect, and unlike AS3 it does not depend on the
        /// room's object order.</para>
        ///
        /// <para><b>The gates, in the oracle's order.</b> <c>:632</c>'s ±5 px/frame pre-filter is the
        /// caller's (<c>IsMovingFastEnoughToSweep</c>) — it gates whether the sweep runs at all, before
        /// any target is considered — and this method applies it per candidate as well, so a caller
        /// that skips it cannot get a different answer. Then <c>:918</c>'s <c>vel2 &lt; 50</c>, then
        /// <c>:926</c>'s overlap test.</para>
        ///
        /// <para><b>The faction gate (<c>fracLevit</c>) is the caller's number.</b> AS3 walks
        /// <i>units</i> inside one prop (<c>Box.as:922-939</c>) and skips any unit of the faction
        /// holding the prop (<c>:924</c>). The port walks <i>props</i> inside one unit, so the same
        /// test becomes "skip a candidate whose <c>fracLevit</c> is this unit's faction" — see
        /// <paramref name="unitFraction"/>. Without it a crate the boss threw damages the boss on the
        /// way out, which is exactly what a player sees when the Super Alicorn hurts herself with her
        /// own telekinesis.</para>
        ///
        /// <para><c>:926</c>'s <c>sost == 4</c> (dead) and <c>loc != loc</c> (other room) are still
        /// the caller's, since it knows which unit it is asking about.</para>
        /// </summary>
        /// <param name="boundsRoomLocalPixels">The unit's collider AABB in <b>room-local</b> pixels —
        /// the same space as <see cref="ObjectInstance.GetApproximateBounds"/>, so no conversion.</param>
        /// <param name="unitFraction">
        /// The asking unit's <c>fraction</c>, as AS3's integer. <c>0</c> is "no faction" and matches
        /// AS3's own hole: a neutral unit gets no immunity because the sentinel and the faction are
        /// the same number. Pass <c>0</c> to disable the gate.
        /// </param>
        /// <param name="prop">The hardest qualifying prop, or null.</param>
        /// <param name="velocitySquaredPixelsPerFrame">That prop's AS3 <c>vel2</c>, in px per frame
        /// squared. Returned rather than recomputed by the caller so the value the gate accepted is
        /// the value the damage formula uses.</param>
        /// <summary>
        /// The same query with the faction gate <b>off</b> — AS3's <c>fracLevit == 0</c> case, i.e. a
        /// prop nobody has lifted.
        /// </summary>
        /// <remarks>
        /// Kept as a real overload rather than an optional parameter so that "no faction" is an
        /// explicit, readable choice at a call site instead of a default that silently turns a gate
        /// off. The live caller is <c>UnitController.SweepPropImpacts</c>, which always passes its own
        /// faction; this form exists for the fixtures, which have no unit.
        /// </remarks>
        public bool TryFindImpactingPropFor(
            Rect boundsRoomLocalPixels,
            out ObjectInstance prop,
            out float velocitySquaredPixelsPerFrame)
        {
            return TryFindImpactingPropFor(
                boundsRoomLocalPixels, 0, out prop, out velocitySquaredPixelsPerFrame);
        }

        public bool TryFindImpactingPropFor(
            Rect boundsRoomLocalPixels,
            int unitFraction,
            out ObjectInstance prop,
            out float velocitySquaredPixelsPerFrame)
        {
            prop = null;
            velocitySquaredPixelsPerFrame = 0f;

            // The prop-impact sweep added with "boxes damage units" (Box.attDrop). Asked once per
            // unit per step by UnitController.SweepPropImpacts, and — unlike the shelf queries — it
            // is skipped entirely while the unit is contact-invulnerable, so its call count is the
            // honest measure of how often the camp's crates are actually being swept for.
            using (PFE.Core.Profiling.PfeProfiler.Region("phys.prop.impactQuery",
                "physics: prop-impact sweep (Box.attDrop) — once per unit per step. Walks only props that MOVED this tick; see phys.prop.candidates."))
            {

            // The sweep gate guarantees vel2 >= 50, so -1 can never be the winning score; it is just a
            // "nothing has qualified yet" sentinel that no real vel2 can tie.
            float hardestVelocitySquared = -1f;

            // Demand-driven, so the fixtures — which Register a prop, set its velocity and query without
            // ever ticking the layer — see the same list the game does. Both lists are ensured
            // separately: they have different triggers, and the impact one can be stale while the shelf
            // array is not. See _impactCandidatesDirty.
            EnsureQueryCandidates();
            EnsureImpactCandidates();

            // `_impactCandidates` holds only the props that MOVED this tick (see the field block), so a
            // room with nothing falling makes this loop empty — which is what turns a per-unit scan of
            // every prop into a per-unit scan of nothing.
            //
            // Everything the old loop did is still done: the flags are re-tested because a telekinesis
            // grab or a destruction can flip them between the rebuild and now, and the two velocity
            // gates are evaluated from LIVE velocity, so a crate thrown in between is judged on what it
            // is actually doing rather than on a frozen number. The list preserves `_dynamicObjects`
            // order, so ties on `hardestVelocitySquared` break exactly as they did before.
            for (int i = 0; i < _impactCandidates.Count; i++)
            {
                ImpactCandidate entry = _impactCandidates[i];
                ObjectInstance candidate = entry.Obj;
                MapObjectDynamicStateData candidateState = entry.State;

                if (candidate == null || candidateState == null ||
                    !candidate.isActive || candidate.IsDestroyed() ||
                    candidateState.isHeldByTelekinesis)
                {
                    continue;
                }

                // `Box.as:924` — `fracLevit > 0 && _loc1_.fraction == fracLevit`. A prop still in the
                // air from this side's own throw is harmless to this side. The `> 0` half is AS3's,
                // and it is what makes a neutral thrower get no immunity: 0 is both the sentinel and
                // FactionType.Neutral.
                if (unitFraction != 0 && candidateState.fracLevit == unitFraction)
                {
                    continue;
                }

                Vector2 perFrame = PropImpactMath.ToPixelsPerFrame(candidateState.velocity);

                // `Box.as:632`, then `Box.as:918`. Both, in that order — they are not interchangeable;
                // see PropImpactMath.ImpactSweepMinimumSpeedPixelsPerFrame for the one point where
                // they disagree.
                if (!PropImpactMath.IsMovingFastEnoughToSweep(perFrame))
                {
                    continue;
                }

                float vel2 = PropImpactMath.VelocitySquaredFromPerFrame(perFrame);
                if (!PropImpactMath.IsImpactHardEnough(vel2))
                {
                    continue;
                }

                // Cheapest rejection first: a prop that cannot beat the current best does not need its
                // bounds computed.
                if (vel2 <= hardestVelocitySquared)
                {
                    continue;
                }

                // The size is cached on the instance (ObjectInstance.GetApproximatePixelSize keys its
                // cache on the attribute list, the definition and the object type); only the position
                // is read fresh. This list holds only the props that are moving, so it is short.
                Rect candidateBounds = candidate.GetApproximateBoundsWithSize(
                    candidate.GetApproximatePixelSize());

                // AS3 `Box.as:926` — `X1 > X2 || X2 < X1 || Y1 > Y2 || Y2 < Y1`, an AABB separation
                // test. Any overlap at all counts; a unit half under a crate is hit.
                if (candidateBounds.xMax < boundsRoomLocalPixels.xMin ||
                    candidateBounds.xMin > boundsRoomLocalPixels.xMax ||
                    candidateBounds.yMax < boundsRoomLocalPixels.yMin ||
                    candidateBounds.yMin > boundsRoomLocalPixels.yMax)
                {
                    continue;
                }

                prop = candidate;
                hardestVelocitySquared = vel2;
                velocitySquaredPixelsPerFrame = vel2;
            }

            return prop != null;
            }
        }

        /// <summary>
        /// AS3 <c>Box.as:571-595</c> — carry a prop that is resting on another prop, and detach it when
        /// it should no longer be carried.
        ///
        /// <para><b>Why a rider follows displacement and not velocity.</b> The support's
        /// <c>cdx</c>/<c>cdy</c> is what it <i>actually</i> moved last tick. A support that was refused a
        /// move has a non-zero velocity and zero displacement, so a rider carried by velocity would
        /// slide off a crate that never moved. Following the displacement also means the rider keeps up
        /// exactly — no lag, no accumulated drift — which is what makes a tower behave like one object
        /// while it is being pushed.</para>
        ///
        /// <para><b>Four detach paths, all the oracle's.</b> The support stopped being <c>stay</c>; the
        /// support became <c>levit</c> (picked up by telekinesis); the carry move is blocked by a tile;
        /// and the rider itself became <c>levit</c>. Three of the four also clear the rider's
        /// <c>stay</c>, because a rider that has just lost its floor is no longer at rest — it is about
        /// to fall, and AS3 says so explicitly (<c>Box.as:577-588</c>).</para>
        ///
        /// <para><b>Ordering, recorded not hidden.</b> AS3 iterates the room's object list, so a rider
        /// stepped <i>after</i> its support in the same tick follows this tick's displacement, while a
        /// rider stepped <i>before</i> it follows the previous tick's. That is a property of the oracle
        /// too (its <c>loc.objs</c> loop has the same order dependence), and it is a one-frame effect,
        /// so it is not worth diverging from AS3 to fix.</para>
        ///
        /// <para><c>wall == 0</c> is not tested here, though AS3 tests it (<c>Box.as:575</c>). It is
        /// provably redundant for a tracked prop:
        /// <c>MapObjectDefinitionClassifier.ResolvePhysicalCapability</c> returns
        /// <see cref="MapObjectPhysicalCapability.Static"/> for any <c>wall &gt; 0</c> prop
        /// (<c>:552-555</c>) <i>before</i> it can return a dynamic capability, and only a dynamic prop is
        /// ever registered in this layer. So every object this method can be called for has
        /// <c>wall == 0</c>.</para>
        /// </summary>
        void FollowSupport(RoomInstance room, ObjectInstance obj, MapObjectDynamicStateData state)
        {
            if (state.isHeldByTelekinesis)
            {
                state.stay = false;
                state.osnova = null;
                return;
            }

            if (state.osnova == null || !state.stay)
            {
                return;
            }

            MapObjectDynamicStateData supportState = state.osnova.runtimeState?.dynamicState;

            if (supportState == null || !supportState.stay || supportState.isHeldByTelekinesis)
            {
                state.stay = false;
                state.osnova = null;
                return;
            }

            if (supportState.cdx == 0f && supportState.cdy == 0f)
            {
                return;
            }

            Vector2 carried = obj.position + new Vector2(supportState.cdx, supportState.cdy);

            if (HasCollision(room, obj, carried, state.isHeldByTelekinesis, state.isThrown))
            {
                state.stay = false;
                state.osnova = null;
                return;
            }

            obj.position = carried;
        }

        Vector2 ClampToRoomBounds(RoomInstance room, ObjectInstance obj, Vector2 candidatePosition)
        {
            Vector2 sizePixels = obj.GetApproximatePixelSize();
            float roomWidthPixels = room.width * WorldConstants.TILE_SIZE;
            float roomHeightPixels = room.height * WorldConstants.TILE_SIZE;

            return new Vector2(
                Mathf.Clamp(candidatePosition.x, sizePixels.x * 0.5f, roomWidthPixels - sizePixels.x * 0.5f),
                // AS3 `Box.as:1053-1056` — a normal room stops a prop's bottom on the top edge of the
                // last row, i.e. one tile above the room's bottom. This used to clamp to `0f`, one full
                // tile lower, which only showed in a room whose bottom row has a hole in it: there the
                // prop sank into the last row instead of resting on it. See
                // BottomlessRule.FloorClampY, which derives the value from the oracle's expression
                // rather than reducing it to a literal.
                Mathf.Clamp(candidatePosition.y,
                            BottomlessRule.FloorClampY(room.height, WorldConstants.TILE_SIZE),
                            roomHeightPixels - sizePixels.y));
        }
    }
}
