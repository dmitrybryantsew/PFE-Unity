using System;
using System.Collections.Generic;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Systems.Campaign;
using PFE.Systems.Combat;
using PFE.Systems.Weapons;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    public enum BeastKind
    {
        Critter = 0,    // UnitMonstrik (rat, molerat, scorp1..3, tarakan)
        Hound = 1,      // UnitHellhound (hellhound1, fast quadruped)
        Slime = 2       // UnitSlime (slime, cryoslime, pinkslime)
    }

    /// <summary>
    /// Beast enemy brain — a high-fidelity port of AS3 <c>fe/unit/UnitMonstrik.as</c>, <c>UnitHellhound.as</c>,
    /// and <c>UnitSlime.as</c>.
    ///
    /// <para><b>The slime is not a chaser, and that is the whole shape of its port.</b>
    /// <c>UnitSlime.control()</c> (<c>:168-266</c>) has three states — walk, ceiling, mine — and
    /// <b>none of them is target-driven</b>: <c>findCel()</c> is never called, so a slime has no
    /// perception at all (see <see cref="UpdateSenses"/>). Driving it through the generic
    /// Idle/Patrol/Alert/Chase machine made every slime in a room walk off its platform toward the
    /// player, because <c>HandleLedgeAhead</c> is a <i>patrol</i> hook and the chase has none. The
    /// oracle's slime turns at a lip and never leaves the surface it spawned on.</para>
    /// </summary>
    public class BeastBrain : EnemyBrain
    {
        [SerializeField] protected BeastKind _kind = BeastKind.Critter;
        [SerializeField] protected bool _isScorpion;
        [SerializeField] protected bool _isCeilingHanging;
        [SerializeField] protected bool _isMineSlime;

        protected int _aiTCh;
        protected int _jumpCooldownTicks;
        protected int _spitTimer;
        protected int _tPunch;
        protected int _familyState; // Critter: 0..3; Hound: 0..3; Slime: 0 walk / 1 ceiling / 2 mine

        // ── Slime state (AS3 `UnitSlime`) ────────────────────────────────────────────────────────────

        /// <summary>
        /// AS3 <c>tr</c> after the mine digit is stripped (<c>UnitSlime.as:32-36</c>): 0 = the acid
        /// slime, 1 = cryo, 2 = pink. Read off the definition id, because the id is what the variant
        /// resolver composed from the same <c>tr</c>.
        /// </summary>
        protected int _slimeVariant;

        /// <summary>
        /// AS3 <c>aiN</c> (<c>UnitSlime.as:19</c>, <c>:179</c>) — a free-running frame counter, not a
        /// timer: it is never reset and never compared for equality, only modulo'd (the contact sweep's
        /// <c>% 5</c> and the ceiling re-check's <c>% 5</c>). It is separate from the base brain's
        /// <c>_aiTCh</c>, which is a countdown the slime does not have.
        /// </summary>
        protected int _slimeAiN;

        /// <summary>
        /// AS3 <c>pluh</c> (<c>UnitSlime.as:9</c>, <c>:214-220</c>) — the frames until the next acid
        /// drop. Starts at 100, then reloads to 40..114.
        /// </summary>
        protected int _slimeSpitTimer = SlimeRules.FirstSpitDelayTicks;

        /// <summary>Whether the body is currently pinned (ceiling hang or mine). See <see cref="BeastController.Pinned"/>.</summary>
        protected bool _slimePinned;

        /// <summary>
        /// Which beast body this is — resolved from the unit id by
        /// <see cref="UnitArchetypeRules.BeastKindFor"/> on every definition assignment, so a pooled
        /// unit re-initialized with a new id cannot keep its previous body.
        /// </summary>
        public BeastKind Kind
        {
            get => _kind;
            set => _kind = value;
        }
        public bool IsCeilingHanging { get => _isCeilingHanging; set => _isCeilingHanging = value; }

        /// <summary>AS3 <c>UnitSlime.isMine</c> — a hidden proximity mine (<c>tr &gt;= 10</c>).</summary>
        public bool IsMineSlime => _isMineSlime;

        public int FamilyState => _familyState;

        protected override bool StopsToAttack => false;

        protected override void Awake()
        {
            base.Awake();
            ApplyDefinitionTuning();
        }

        public override void Initialize(ITileQueryService tileQuery, SimLoop simLoop)
        {
            base.Initialize(tileQuery, simLoop);
            ApplyDefinitionTuning();

            // `UnitSlime.putLoc` (`:80-102`) runs at placement, which is the last moment the tiles are
            // final. The port's equivalent is this call: the transform is already at the authored spot
            // (`RoomUnitSpawner.Spawn` positions before it builds anything) and the tile query has just
            // arrived, so the ceiling probe sees the room the player will walk into.
            ResolveSlimePlacement();
        }

        public override void OnDefinitionAssigned()
        {
            base.OnDefinitionAssigned();
            ApplyDefinitionTuning();
            ResolveSlimePlacement();
        }

        protected virtual void ApplyDefinitionTuning()
        {
            if (_controller == null || _controller.Definition == null) return;
            UnitDefinition def = _controller.Definition;

            // The kind the deleted leaf controllers used to stamp in their Awake — resolved from the
            // unit id the spawner composed, like every other class fact. See UnitArchetypeRules.
            _kind = UnitArchetypeRules.BeastKindFor(def.id);

            float spd = def.moveSpeed > 0 ? def.moveSpeed : 2f;
            float runMult = def.runMultiplier > 0 ? def.runMultiplier : 2f;

            if (_kind == BeastKind.Hound)
            {
                _patrolSpeed = spd;
                _chaseSpeed = Mathf.Max(spd * 2f, 10f); // Hound fast pursuit
                _alertSpeed = _chaseSpeed * 0.7f;
            }
            else if (_kind == BeastKind.Slime)
            {
                // A slime has one speed. `UnitSlime.as:59-62` scales `maxSpeed`/`accel` per instance
                // and sets `walkSpeed = maxSpeed`, so there is no run and no alert step to model.
                _patrolSpeed = spd;
                _chaseSpeed = spd;
                _alertSpeed = spd;

                // `tr` after the mine digit — the id the resolver composed from it. The mine bit
                // itself is a placement fact and arrives through ApplySlimePlacement.
                string id = def.id ?? string.Empty;
                _slimeVariant = id.StartsWith("cryoslime", StringComparison.Ordinal) ? 1
                    : id.StartsWith("pinkslime", StringComparison.Ordinal) ? 2
                    : 0;
            }
            else // Critter
            {
                _patrolSpeed = spd;
                _chaseSpeed = spd * runMult;
                _alertSpeed = _chaseSpeed;

                string id = def.id != null ? def.id.ToLowerInvariant() : "";

                // Assigned, not one-way set. `ApplyDefinitionTuning` re-runs on every definition change
                // (Awake, Initialize, OnDefinitionAssigned) and `_kind` is re-derived from the controller
                // two lines up, so this has to be re-derived too. As a one-way `if (...) = true` a pooled
                // object that had once been a scorpion kept the flag — and with it the `attack` animation
                // return, on a unit whose sheet authors no `attack` row, which draws nothing.
                _isScorpion = id.Contains("scorp");
            }
        }

        /// <summary>
        /// The placement's own slime facts — the mine bit (<c>tr &gt;= 10</c>) — handed over by
        /// <see cref="BeastController.ApplyPlacement"/>.
        ///
        /// <para><b>Why the placement and not the definition.</b> The same <c>pinkslime</c> asset must
        /// be able to spawn as a walking slime in one room and an invisible mine in the next, exactly
        /// as <c>UnitInstance.digger</c> lets one <c>zombie0</c> be plain in one room and buried in
        /// another. <c>UnitSlime.as:32-36</c> reads it off the constructor's <c>tr</c>, which is the
        /// placement's.</para>
        /// </summary>
        public void ApplySlimePlacement(bool isMine)
        {
            _isMineSlime = isMine;
            if (_kind != BeastKind.Slime) return;

            ResolveSlimePlacement();

            if (_isMineSlime)
            {
                // `if(isMine) { levitPoss = false; this.setVis(false); }` (`UnitSlime.as:53-57`).
                // The reveal half (`World.w.gg.lookInvis`) is not ported — see DamagerTrapModule, which
                // records the same gap for a hidden shooter — so a mine stays hidden for its life.
                // `UnitController.SetVisible`, not the animator: the oracle's `setVis` toggles the whole
                // body (and the `visualSlime` MovieClip with it), and the mine's own weapon child would
                // otherwise stay drawn on an invisible slime.
                _controller?.SetVisible(false);
                StopMovement();
            }
        }

        /// <summary>
        /// <c>UnitSlime.putLoc</c> (`:80-102`) — pick between the ceiling form and the walking form,
        /// and pin the body for the former.
        ///
        /// <para><b>The order is the oracle's and it is not symmetric.</b> The ground test comes
        /// <i>first</i>: a slime with something solid 10 px under its feet is a walker even if there is
        /// also a ceiling above it, which is every slime standing in a low corridor. Only a slime that
        /// is <b>not</b> standing and <b>is</b> under a ceiling becomes <c>aiState 1</c>.</para>
        /// </summary>
        protected void ResolveSlimePlacement()
        {
            if (_kind != BeastKind.Slime)
            {
                _isCeilingHanging = false;
                SetPinned(false);
                return;
            }

            if (_isMineSlime)
            {
                // `putLoc`'s mine arm (`:83-88`): `aiState = 2`, drawn at half height, never a walker.
                _isCeilingHanging = false;
                SetPinned(true);
                return;
            }

            _isCeilingHanging = IsHangingFromCeiling();
            SetPinned(_isCeilingHanging);
        }

        /// <summary>
        /// <c>UnitSlime.as:89-97</c> — <c>getAbsTile(X, Y + 10).phis</c> (standing) then
        /// <c>getAbsTile(X, Y - 50).phis</c> (ceiling). Both are room-local pixels; AS3's Y grows down,
        /// so "below the feet" is a subtraction here.
        /// </summary>
        protected bool IsHangingFromCeiling()
        {
            if (_tileQuery?.Room == null) return false;

            RoomInstance room = _tileQuery.Room;
            Vector2 origin = _tileQuery.OriginPixel;
            float feetX = transform.position.x * 100f - origin.x;
            float feetY = transform.position.y * 100f - origin.y;

            // `param3 + 10` — solid 10 px BELOW the feet means the slime is standing, so it walks.
            if (room.IsWallAtRoomLocalPixels(new Vector2(feetX, feetY - SlimeRules.GroundProbeBelowPixels)))
            {
                return false;
            }

            // `param3 - 50` — solid 50 px ABOVE the feet means there is a ceiling to hang from.
            return room.IsWallAtRoomLocalPixels(new Vector2(feetX, feetY + SlimeRules.CeilingProbeAbovePixels));
        }

        /// <summary>
        /// Drive <see cref="BeastController.IsFixed"/> — AS3's <c>fixed</c> flag. A pinned body takes
        /// no gravity, no collision response and no position write at all
        /// (<c>TilePhysicsController</c> gates every write on it), which is what makes a ceiling slime
        /// hang and a mine sit still instead of dropping to the floor.
        /// </summary>
        protected void SetPinned(bool pinned)
        {
            _slimePinned = pinned;
            if (_controller is BeastController beast)
            {
                beast.Pinned = pinned;
            }
        }

        public override void SimTick(int tickIndex)
        {
            _jumpCooldownTicks = UnitJumpMath.Tick(_jumpCooldownTicks);
            if (_aiTCh > 0) _aiTCh--;
            if (_spitTimer > 0) _spitTimer--;
            if (_tPunch > 0) _tPunch--;

            base.SimTick(tickIndex);

            if (_kind == BeastKind.Hound && _controller != null && _controller.IsAlive)
            {
                UpdateHoundLeap(tickIndex);
            }
        }

        /// <summary>
        /// <b>The slime has no perception, and that is the oracle rather than a shortcut.</b>
        /// <c>UnitSlime</c> never calls <c>findCel()</c> (<c>UnitSlime.as:168-266</c> has no
        /// <c>cel</c> read at all), so it can never acquire a target — which is why it cannot enter
        /// <c>Alert</c> or <c>CombatChase</c> and therefore cannot walk off its platform chasing one.
        /// Its only "detection" is the mine's <c>rasst2 &lt; explDist²</c> and the ceiling form's
        /// <c>lookInvis</c>, both of which are handled where they belong.
        /// </summary>
        protected override void UpdateSenses(int tickIndex)
        {
            if (_kind == BeastKind.Slime) return;
            base.UpdateSenses(tickIndex);
        }

        protected virtual void UpdateHoundLeap(int tickIndex)
        {
            if (!_controller.IsGrounded || _jumpCooldownTicks > 0) return;

            // Leap over obstacles if chasing target
            if (_currentState == EnemyAIState.CombatChase && _blackboard.HasLastKnownTargetPosition)
            {
                bool targetAbove = _blackboard.TargetDeltaY < -30f;
                Vector2 posPx = (Vector2)transform.position * 100f;
                int facing = _controller.FacingDirection >= 0 ? 1 : -1;

                if (targetAbove || UnitJumpMath.ShouldJump(posPx.y + 20f, _blackboard.LastKnownTargetPosition.y))
                {
                    JumpVertical(10f); // Fast hound leap
                    _jumpCooldownTicks = UnitJumpMath.CooldownTicks(UnityEngine.Random.Range(0, 50));
                }
            }
        }

        protected override void TickIdle(int tickIndex)
        {
            // A slime is never idle: `aiState` only ever holds 0 (walk), 1 (ceiling) or 2 (mine), and
            // the walk state is entered from `putLoc`, not from a timer. The base brain starts every
            // unit in Idle, so this is the one transition that has to be short-circuited — otherwise a
            // slime stands still for its first 40-90 ticks.
            if (_kind == BeastKind.Slime)
            {
                SetState(EnemyAIState.Patrol);
                return;
            }

            _familyState = 0;
            if (_aiTCh <= 0)
            {
                _aiTCh = UnityEngine.Random.Range(40, 90);
                SetState(EnemyAIState.Patrol);
                return;
            }

            if (_blackboard.HasLineOfSight && _blackboard.TargetUnit != null)
            {
                if (_kind == BeastKind.Hound)
                {
                    Budilo(400f); // Howl on aggro
                }
                SetState(EnemyAIState.CombatChase);
                return;
            }

            if (_blackboard.HasHeardNoise)
            {
                SetState(EnemyAIState.Alert);
                return;
            }

            StopMovement();
        }

        protected override void TickPatrol(int tickIndex)
        {
            if (_kind == BeastKind.Slime)
            {
                TickSlime(tickIndex);
                return;
            }

            _familyState = 1;
            if (_blackboard.HasLineOfSight && _blackboard.TargetUnit != null)
            {
                if (_kind == BeastKind.Hound)
                {
                    Budilo(400f);
                }
                SetState(EnemyAIState.CombatChase);
                return;
            }

            if (_blackboard.HasHeardNoise)
            {
                SetState(EnemyAIState.Alert);
                return;
            }

            if (_aiTCh <= 0)
            {
                _aiTCh = UnityEngine.Random.Range(40, 90);
                SetState(EnemyAIState.Idle);
                return;
            }

            HandleLedgeAhead(tickIndex);
            float dir = (_controller != null && _controller.FacingDirection < 0) ? -1f : 1f;
            MoveHorizontal(dir * _patrolSpeed);
        }

        /// <summary>
        /// <c>UnitSlime.control()</c> (`:168-266`) — the whole of a slime's life, minus the contact
        /// sweep the base tick runs for every archetype.
        ///
        /// <para><b>One counter, three states.</b> <c>aiN</c> is incremented on every call
        /// (<c>:179</c>) and only ever read modulo 5, by the ceiling re-check (<c>:209</c>) and by the
        /// contact sweep (<c>:242</c>). The state itself is chosen once, in <c>putLoc</c>, and the only
        /// transition is ceiling → walk when the tile above disappears.</para>
        /// </summary>
        protected virtual void TickSlime(int tickIndex)
        {
            ++_slimeAiN;

            if (_isMineSlime)
            {
                _familyState = 2;
                TickSlimeMine();
                return;
            }

            if (_isCeilingHanging)
            {
                _familyState = 1;
                TickSlimeCeiling();
                return;
            }

            _familyState = 0;

            // `aiState == 0` (`:193-206`): accelerate along `storona` and turn at a lip or a wall.
            // `HandleLedgeAhead` is overridden below for this kind — the patrol's quarter-body probe
            // and its 10 % crate hop are the zombie's rule, not the slime's.
            HandleLedgeAhead(tickIndex);
            MoveHorizontal(_blackboard.FacingDirection * _patrolSpeed);

            SweepSlimeContactIfDue(tickIndex);
        }

        /// <summary>
        /// <c>aiState == 1</c> (<c>:207-221</c>) — hang, re-check the ceiling, drop acid on a timer.
        ///
        /// <para><b>The spit does not need a target.</b> The oracle fires on its own <c>pluh</c>
        /// cadence at a point 100 px straight down; the droplet falls under gravity and hits whatever
        /// is under it. The port's old arm required the player to be within 250 px and 60 px laterally
        /// and then dealt instant damage at the player's position — which made a ceiling slime a turret
        /// that could not miss and left no acid on the floor.</para>
        /// </summary>
        protected virtual void TickSlimeCeiling()
        {
            // `if(aiN % 5 == 0 && loc.getAbsTile(X, Y - 50).phis == 0) { aiState = 0; fixed = false; }`
            //
            // No early return: the oracle's block falls straight through to the `pluh` countdown
            // below, so the frame that loses its ceiling can still drop one last droplet. Returning
            // here would be tidier and would differ from AS3 on exactly that frame.
            if (_slimeAiN % SlimeRules.CeilingRecheckIntervalTicks == 0 && !HasCeilingAbove())
            {
                _isCeilingHanging = false;
                SetPinned(false);
            }

            // `fixed = true` means no horizontal drive at all — the body is glued to the ceiling.
            StopMovement();

            if (--_slimeSpitTimer > 0) return;

            SpitAcid();
            _slimeSpitTimer = SlimeRules.SpitDelayBaseTicks
                + UnityEngine.Random.Range(0, SlimeRules.SpitDelayRollRange);
        }

        /// <summary>The ceiling re-check's probe — <c>getAbsTile(X, Y - 50).phis</c>.</summary>
        protected bool HasCeilingAbove()
        {
            if (_tileQuery?.Room == null) return false;

            RoomInstance room = _tileQuery.Room;
            Vector2 origin = _tileQuery.OriginPixel;
            float feetX = transform.position.x * 100f - origin.x;
            float feetY = transform.position.y * 100f - origin.y;
            return room.IsWallAtRoomLocalPixels(new Vector2(feetX, feetY + SlimeRules.CeilingProbeAbovePixels));
        }

        /// <summary>
        /// <c>:215-218</c> — <c>setCel(null, X, Y + 100); currentWeapon.attack();</c>.
        ///
        /// <para>The weapon is the definition's own (<c>slime</c> for the acid and cryo slimes,
        /// <c>pinkslime</c> for the pink one), mounted by <see cref="BeastController"/> — a real
        /// projectile with <c>grav='1'</c> and <c>tipdam='10'</c>, not a direct damage call. Firing it
        /// is <c>FireOnce</c>, which is the port's <c>currentWeapon.attack()</c>: a pulse consumed by
        /// the mount's next tick, not a held trigger.</para>
        /// </summary>
        protected virtual void SpitAcid()
        {
            EnemyWeaponMount mount = (_controller as BeastController)?.SpitMount;
            if (mount == null || !mount.IsArmed) return;

            Vector2 feetPx = (Vector2)transform.position * 100f;
            Vector2 targetPx = new Vector2(feetPx.x, feetPx.y - SlimeRules.SpitTargetBelowPixels);

            mount.SetAimTarget(targetPx * TileQueryConstants.PixelToUnit);
            mount.FireOnce();
        }

        /// <summary>
        /// <c>aiState == 2</c> (<c>:222-239</c>) — a hidden mine that detonates when the player comes
        /// within <c>explDist</c> (80 px).
        ///
        /// <para><b>The cadence is the oracle's <c>aiN % 4</c>, not a per-tick distance test.</b> The
        /// distance is squared in AS3 (<c>rasst2 &lt; explDist * explDist</c>) and re-read only every
        /// fourth frame; a per-tick test would detonate one frame earlier and, more importantly, would
        /// not be the same behaviour if the player crosses the boundary between samples.</para>
        /// </summary>
        protected virtual void TickSlimeMine()
        {
            StopMovement();

            if (_slimeAiN % 4 != 0) return;
            if (_controller == null || !_controller.IsAlive) return;

            UnitController player = FindPlayerUnit();
            if (player == null) return;

            Vector2 selfPx = (Vector2)transform.position * 100f;
            Vector2 playerPx = (Vector2)player.transform.position * 100f;
            float distanceSq = (playerPx - selfPx).sqrMagnitude;

            // `rasst2 > 0 && rasst2 < explDist * explDist` — the strict lower bound is the oracle's,
            // and it is not a no-op: a player standing exactly on the mine does not set it off.
            if (distanceSq <= 0f) return;
            if (distanceSq >= SlimeRules.MineTriggerPixels * SlimeRules.MineTriggerPixels) return;

            DetonateSlimeMine();
        }

        /// <summary>
        /// The player, or <c>null</c>. AS3 reads <c>World.w.gg</c> directly (<c>:226</c>) and also
        /// requires <c>loc == World.w.gg.loc</c>, i.e. the two are in the same room; the port's
        /// registry only holds units of the current room, so membership is that test.
        /// </summary>
        protected UnitController FindPlayerUnit()
        {
            UnitViewRegistry registry = _controller != null ? _controller.ViewRegistry : null;
            IReadOnlyList<UnitTargetView> pool = registry?.TargetViewsForTick(-1);
            if (pool == null) return null;

            for (int i = 0; i < pool.Count; i++)
            {
                if (pool[i].IsPlayer && pool[i].Unit != null && pool[i].Unit.IsAlive)
                {
                    return pool[i].Unit;
                }
            }

            return null;
        }

        /// <summary>
        /// <c>UnitSlime.activate()</c> (<c>:152-166</c>) — <c>explosion(dam * 0.8, tipDamage, 200, 20)</c>
        /// then <c>die()</c>.
        ///
        /// <para>Order and shape follow <c>TrapBrain.DetonateBomb</c>: tiles, then bodies, then the
        /// charge's own removal. The blast carries the unit's contact damage type — D_ACID for the base
        /// slime, because <c>tipDamage</c> is 10 — and is faction-agnostic at full strength, because AS3
        /// builds the blast bullet with a null weapon and its faction gate therefore short-circuits.</para>
        /// </summary>
        protected virtual void DetonateSlimeMine()
        {
            if (_controller == null) return;

            Vector3 centre = transform.position;
            float radius = SlimeRules.MineBlastRadiusPixels * TileQueryConstants.PixelToUnit;
            float damage = _controller.MeleeDamage * SlimeRules.MineBlastDamageScale;

            // `explosion(dam * 0.8, tipDamage, 200, 20)` — the type is the unit's own contact type,
            // `<comb tipdam>`, which lives on the DEFINITION (`UnitDefinition.damageType`), not on the
            // runtime stats: the importer writes it once from the XML and nothing scales it.
            DamageType type = _controller.Definition != null
                ? _controller.Definition.damageType
                : DamageType.Acid;

            ExplosionTileDamage.Apply(_tileQuery, centre, radius, SlimeRules.MineBlastTilePower,
                                      type, DecalType.None);

            var context = DamageContext.Blast(damage, type, SlimeRules.MineBlastTilePower);

            Collider2D[] hits = Physics2D.OverlapCircleAll(centre, radius);
            for (int i = 0; i < hits.Length; i++)
            {
                Collider2D hit = hits[i];
                if (hit == null || hit.isTrigger) continue;

                var damageable = hit.GetComponent<IDamageable>();
                if (damageable == null || !damageable.CanBeHit) continue;
                if (damageable is Component self && self.transform == transform) continue;

                if (_controller.DamageSystem != null)
                {
                    _controller.DamageSystem.Report(PendingDamage.Explosion(
                        context, damageable, hit.transform.position, centre, radius,
                        factionMultiplier: 1f));
                }
                else
                {
                    damageable.TakeDamage(damage);
                }
            }

            // `budilo(X, Y, 1500)` — the D_EXPL arm of `explVis`.
            Budilo(1500f);

            // `die()` (`:165`). Routed through the ordinary damage path so the room record learns the
            // mine is spent; a record that still says "alive" respawns it on every re-entry.
            _controller.TakeDamage(float.MaxValue);
        }

        /// <summary>
        /// <c>UnitSlime.as:240-265</c> — the contact sweep, run on <c>aiN % 5</c> and <b>outside</b> the
        /// state branch.
        ///
        /// <para><b>Why it is not the chase's attack.</b> The oracle's slime damages anything it
        /// overlaps while it is walking, hanging or sitting as a mine — there is no "attack state" to
        /// be in. The port only ran <c>TryContactAttack</c> from <c>TickCombatChase</c>, which a slime
        /// never enters now, so without this a slime would be harmless.</para>
        /// </summary>
        protected virtual void SweepSlimeContactIfDue(int tickIndex)
        {
            if (_slimeAiN % SlimeRules.ContactSweepIntervalTicks != 0) return;

            // `World.w.enemyAct >= 3` — the sweep is a full-activity behaviour, not a cadence one.
            if (EnemyActivity.Value < EnemyActivity.Full) return;

            RefreshTargetCandidates(tickIndex);

            for (int i = 0; i < _targetCandidates.Count; i++)
            {
                UnitController target = _targetCandidates[i];
                if (target == null || !target.IsAlive) continue;

                if (!_controller.TryContactAttack(target, 1f)) continue;

                // `if(tr == 0) addEffect("chemburn", dam / 5); if(tr == 1) addEffect("freezing")` —
                // unconditional in the oracle. The effect's own payload is what resolves the acid
                // damage and its vulnerabilities, so this is not gated on `IsSusceptibleTo` the way a
                // weapon's `dopEffect` rider is. The pink variant (`tr == 2`) has no rider at all.
                if (!SlimeRules.TryGetContactEffect(_slimeVariant, _controller.MeleeDamage,
                                                    out string effectId, out float effectValue))
                {
                    continue;
                }

                target.Effects?.AddEffect(effectId, effectValue);
            }
        }

        protected override void TickAlert(int tickIndex)
        {
            if (_kind == BeastKind.Slime)
            {
                SetState(EnemyAIState.Patrol);
                return;
            }

            _familyState = 2;
            base.TickAlert(tickIndex);
        }

        protected override void TickCombatChase(int tickIndex)
        {
            // A slime has no chase state (`UnitSlime` never calls `findCel`), so this is unreachable
            // for one — the guard is here so a future edit that promotes a slime cannot silently
            // reintroduce the ledge fall.
            if (_kind == BeastKind.Slime)
            {
                SetState(EnemyAIState.Patrol);
                return;
            }

            _familyState = 3;

            // The hunt ends on the awareness budget, not on the sighting — see
            // `EnemyBrain.ChaseBudgetExhausted`. Exiting on `TargetUnit == null` made every archetype
            // forget the player on the first obscured tick.
            if (ChaseBudgetExhausted)
            {
                SetState(EnemyAIState.Alert);
                return;
            }

            if (_blackboard.TargetUnit == null)
            {
                ChaseLastKnownPosition(tickIndex);
                return;
            }

            float dist = _blackboard.TargetDistance;
            float dx = _blackboard.TargetDeltaX;

            if (dx > 5f) ApplyFacing(1);
            else if (dx < -5f) ApplyFacing(-1);

            // Scorpion punch state
            if (_isScorpion && dist <= 80f && Mathf.Abs(_blackboard.TargetDeltaY) <= 40f && UnityEngine.Random.value < 0.2f)
            {
                _familyState = 3; // Punch
            }

            // Critter leap
            if (_kind == BeastKind.Critter && dist <= 120f && dist >= 50f && _controller.IsGrounded && _jumpCooldownTicks <= 0)
            {
                JumpVertical(5f);
                MoveHorizontal((dx >= 0 ? 1f : -1f) * _chaseSpeed * 1.3f);
                _jumpCooldownTicks = 60;
            }
            else
            {
                float dir = dx >= 0 ? 1f : -1f;
                MoveHorizontal(dir * _chaseSpeed);
            }

            if (IsTargetInAttackRange())
            {
                ExecuteAttackAction();
            }
        }

        protected override bool IsTargetInAttackRange()
        {
            if (_blackboard.TargetUnit == null) return false;
            if (_kind == BeastKind.Slime) return false;

            float dist = _blackboard.TargetDistance;
            return dist <= 100f && Mathf.Abs(_blackboard.TargetDeltaY) <= 60f;
        }

        protected override void ExecuteAttackAction()
        {
            if (_controller == null || !_controller.IsAlive) return;

            // The slime's damage is the contact sweep (`SweepSlimeContactIfDue`), not an attack state.
            if (_kind == BeastKind.Slime) return;

            if (_isScorpion && _tPunch <= 0)
            {
                _tPunch = 15; // UnitMonstrik.as:508
                // No noise. `scorppunch` / `scorp2punch` / `scorp3punch` author no `<snd noise>`,
                // so in the oracle a scorpion punch is SILENT (Weapon.noise = 0, Weapon.as:214).
                // `MakeNoise(120, true)` contradicted the data it was standing in for.
                UnitController target = _blackboard.TargetUnit;
                Vector2 aimWorld = TargetBodyCentre(target);
                if (_controller is BeastController beast && beast.TryFireScorpionPunch(aimWorld))
                    return;

                // Fallback for a unit-less test rig where no EnemyWeaponMount / weapon asset exists.
                _controller.TryContactAttack(target, 1.8f);
                return;
            }

            // Contact pressure attack
            float scale = (_isScorpion && _familyState == 3) ? 1.5f : 1f;
            _controller.TryContactAttack(_blackboard.TargetUnit, scale);
        }

        /// <summary>
        /// The target's body centre in world units — AS3's aim point for the scorpion punch. Null
        /// target falls back to the brain's own position so the aim call cannot dereference a body
        /// that is not there.
        /// </summary>
        private Vector2 TargetBodyCentre(UnitController target)
        {
            if (target == null) return transform.position;

            float height = target.Stats != null && target.Stats.Height > 0f ? target.Stats.Height : 0.7f;
            return new Vector2(target.transform.position.x, target.FeetWorldY + height * 0.5f);
        }

        /// <summary>
        /// The slime's edge reaction — <c>UnitSlime.as:180-192</c>:
        /// <c>if(stay &amp;&amp; shX1 &gt; 0.5 &amp;&amp; storona &lt; 0) turnX = 1;</c> (mirrored for
        /// <c>shX2</c>), then the wall's own <c>turnX</c> from the physics pass.
        ///
        /// <para><b>Three deliberate differences from the base patrol hook.</b></para>
        /// <list type="number">
        /// <item><description><b>Threshold 0.5, not 0.25.</b> The quarter-body gate is
        /// <c>UnitZombie.as:789</c>'s; the slime waits until more than half of its body hangs past the
        /// edge (<c>UnitSlime.as:180</c>).</description></item>
        /// <item><description><b>No crate hop.</b> The slime's arm has no
        /// <c>getAbsTile(X + storona*80, Y+10)</c> probe and no <c>jump(0.5)</c> — a slime never
        /// jumps.</description></item>
        /// <item><description><b>No idle drop.</b> The 10 % <c>aiState = 0</c> in
        /// <c>UnitRaider.as:1160</c> belongs to the raider's patrol; the slime's state is chosen by
        /// tiles, so a turn is only a turn.</description></item>
        /// </list>
        /// </summary>
        protected override void HandleLedgeAhead(int tickIndex)
        {
            if (_kind != BeastKind.Slime)
            {
                base.HandleLedgeAhead(tickIndex);
                return;
            }

            if (_controller == null || _tileQuery == null || _tileQuery.Room == null) return;
            if (!_controller.IsGrounded) return;

            int facing = _blackboard.FacingDirection;

            if (UnitOverhangMath.IsAtEdgeToward(
                    facing,
                    _controller.OverhangLeft,
                    _controller.OverhangRight,
                    UnitOverhangMath.ChaseEdgeThreshold))
            {
                ApplyFacing(-facing);
                return;
            }

            if (_motor != null)
            {
                bool wallAhead = facing < 0 ? _motor.State.WallLeft : _motor.State.WallRight;
                if (wallAhead)
                {
                    ApplyFacing(-facing);
                }
            }
        }

        /// <summary>
        /// Ports three oracle <c>animate()</c>s, because this brain serves three families —
        /// <c>UnitMonstrik.as:99-154</c> (Critter), <c>UnitHellhound.as:610-678</c> (Hound) and
        /// <c>UnitSlime</c> (Slime).
        ///
        /// <para><b>The Critter death arm is gated on <c>trup</c>, and for two of its units it is
        /// unreachable.</b> <c>UnitMonstrik.animate():102</c> opens with
        /// <c>if(trup &amp;&amp; (sost == 2 || sost == 3))</c>. <c>rat</c> and <c>tarakan</c> both author
        /// <c>&lt;param trup='0'/&gt;</c> <i>and</i> author no <c>die</c>/<c>death</c> row — the two facts
        /// corroborate each other, because a reachable arm would make AS3's
        /// <c>anims[animState].restart()</c> a TypeError on an unregistered id. So a dead rat keeps
        /// playing its live state, which is what "the corpse stops moving" looks like here. This used to
        /// return <c>"die"</c>, which asked the animator for a row the sheet does not have, and the rat
        /// drew <b>nothing</b>. <c>molerat</c> and <c>scorp1..3</c> are the same class with no
        /// <c>trup</c> attribute, so for them the arm <i>is</i> reachable and they do author both
        /// rows.</para>
        ///
        /// <para><b>The Slime has no <c>animate()</c> at all.</b> <c>UnitSlime</c> overrides neither
        /// <c>animate()</c> nor anything else that writes <c>animState</c>, so it inherits the empty
        /// <c>Unit.animate()</c> (<c>Unit.as:2936-2938</c>) and keeps the <c>"stay"</c> its constructor
        /// set (<c>:2860</c>) for its entire life, alive or dead. It is drawn from the vector class
        /// <c>visualSlime</c> and animated by <c>vis.gotoAndPlay</c>, a MovieClip call — so there is no
        /// blit row for this brain to name either way. The old <c>"die"</c> return was invented.</para>
        /// </summary>
        protected override string ResolveAnimState()
        {
            if (_controller == null) return null;

            // UnitSlime overrides no animate(), so `animState` never leaves its constructor's "stay".
            if (_kind == BeastKind.Slime)
            {
                return "stay";
            }

            if (_kind == BeastKind.Hound)
            {
                // UnitHellhound.as:611-628. This arm has NO `trup` gate (`grep -c trup
                // UnitHellhound.as` is 0), which is exactly why hellhound/hellhound1 author `die`,
                // `death` AND `fall`. The port used to stop at `die`, so the grounded `die -> fall`
                // transition — the body settling after it lands — never played.
                if (!_controller.IsAlive)
                {
                    if (!_controller.IsGrounded) return "death";
                    if (ShowingAnimState("fall")) return "fall";   // the oracle leaves a fall alone
                    return ShowingAnimState("death") ? "fall" : "die";
                }

                if (_controller.IsGrounded)
                {
                    float spd = Mathf.Abs(_motor != null ? _motor.State.Velocity.x : 0f);
                    if (spd > 1.8f) return "run";
                    if (spd > 0.3f) return "walk";
                    return "stay";
                }

                return "jump";
            }

            // ── Critter — UnitMonstrik.as:102, `trup`-gated ────────────────────────────────────────
            if (!_controller.IsAlive && HasReachableDeathAnimation)
            {
                // The oracle's `stay && animState != "death"`.
                return _controller.IsGrounded && !ShowingAnimState("death") ? "die" : "death";
            }

            // `else if(this.t_punch > 0) animState = "attack"` (UnitMonstrik.as:113). The punch takes
            // priority over the movement rows. Only the scorpions set `_tPunch` (see `_isScorpion`
            // above) and only scorp1..3 author an `attack` row (AllData.as:1150/1174/1198), so the two
            // agree — which is the pair the animation lint checks.
            if (_tPunch > 0)
            {
                return "attack";
            }

            if (_controller.IsGrounded)
            {
                float spd = Mathf.Abs(_motor != null ? _motor.State.Velocity.x : 0f);
                if (spd < 0.1f) return "stay";
                if (spd > 1.5f || _currentState == EnemyAIState.CombatChase) return "run";
                return "walk";
            }

            return "jump";
        }
    }
}
