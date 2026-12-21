using System;
using System.Collections.Generic;
using PFE.Data.Definitions;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Units;
using PFE.Systems.Campaign;
using PFE.Systems.Combat;
using PFE.Systems.Loot;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Physics;
using PFE.Systems.Security;
using PFE.Systems.Weapons;
using PFE.Systems.Weapons.Controllers;
using UnityEngine;

namespace PFE.Entities.Enemies.Bosses
{
    [RequireComponent(typeof(BossBrain))]
    public class BossController : EnemyController
    {
        public const string ControllerId = "UnitBoss";
        public const string ControllerAlias = "boss";

        public BossBrain BossBrain => _brain as BossBrain;

        protected override void Awake()
        {
            base.Awake();
            if (_brain == null)
            {
                _brain = GetComponent<BossBrain>();
            }
        }

        /// <summary>
        /// The HP a boss is left on when it revives into its next stage вЂ” AS3
        /// <c>UnitBossAlicorn.die():713</c>'s <c>hp = maxhp - 0.1</c>, which three of the six bosses
        /// share.
        /// </summary>
        /// <remarks>
        /// <b>A virtual rather than a literal at the call site.</b> The value is a <i>rule</i> about the
        /// shield break, so it belongs with the other rules (<c>BossAlicornRules.HpAfterShieldBreak</c>)
        /// where an offline fixture can pin it; leaving the literal inline meant the fixture and the
        /// running code could disagree and nothing would notice.
        /// </remarks>
        protected virtual float HpAfterRevive(float maxHp) => Mathf.Max(1f, maxHp - 0.1f);

        /// <summary>
        /// The boss arm of AS3 <c>Unit.visDetails()</c> (<c>Unit.as:2985-2991</c>): a boss never draws
        /// its own floating <c>hpBar</c> вЂ” it pushes <c>hp / maxhp</c> into the GUI's top-centre bar
        /// instead, once per unit frame.
        /// </summary>
        /// <remarks>
        /// <b>Why <c>TickControl</c> and not <c>StepUnit</c>.</b> A spawned boss carries a
        /// <c>TilePhysicsController</c>, so it is stepped by <c>TilePhysicsController.StepMotor</c> and
        /// never reaches <c>StepUnit</c>; <c>TickControl</c> is the seam <i>both</i> drivers call
        /// (<c>TilePhysicsController.cs:957</c> and <c>UnitController.cs:1487</c>), which is where the
        /// oracle puts <c>visDetails()</c>'s counterpart вЂ” once per frame, alongside <c>control()</c>.
        /// </remarks>
        public override void TickControl()
        {
            base.TickControl();
            ReportHealthToHud();
        }

        /// <summary>
        /// One boss's <c>hp / maxhp</c> into <see cref="BossHealthBarFeed"/>. A corpse reports
        /// <c>0</c>, which the bar reads as "hide" вЂ” the same thing the Oracle's <c>param1 &lt;= 0</c>
        /// arm does, and why a boss that dies does not need a special case here.
        /// </summary>
        private void ReportHealthToHud()
        {
            if (_unitStats == null) return;

            float maxHp = _unitStats.MaxHp.Value;
            if (maxHp <= 0f) return;

            BossHealthBarFeed.Report(_unitStats.CurrentHp.Value / maxHp);
        }

        protected override void OnDeath()
        {
            if (BossBrain != null && BossBrain.TryReviveSecondLife())
            {
                if (_unitStats != null)
                {
                    _unitStats.CurrentHp.Value = HpAfterRevive(_unitStats.MaxHp.Value);
                    _unitStats.ResetOverkill();
                }
                _brain.SetState(EnemyAIState.CombatChase);
                return;
            }

            // AS3 `die()` hides the bar only on the death that sticks (`:4308-4311`, inside the
            // `if (this.boss)` arm that the revive path never reaches). Placed before the hooks so a
            // subclass overriding OnFinalDeath cannot lose it.
            BossHealthBarFeed.Clear();

            OnFinalDeath();
            base.OnDeath();
        }

        /// <summary>
        /// A boss removed without dying вЂ” a room teardown, which is the normal path on every room
        /// change вЂ” must not leave its bar on screen. AS3 has the same hole and patches it from the
        /// other side: <c>World.ativateLoc</c> calls <c>gui.hpBarBoss()</c> on every location change
        /// (<c>World.as:1088</c>). Clearing here covers it without the port having to find the
        /// room-activation seam.
        /// </summary>
        protected override void OnDestroy()
        {
            BossHealthBarFeed.Clear();
            base.OnDestroy();
        }

        /// <summary>
        /// Runs on the death that <b>sticks</b> вЂ” after <see cref="BossBrain.TryReviveSecondLife"/>
        /// has refused, and before the base death work.
        /// </summary>
        /// <remarks>
        /// <b>Why this is not part of <c>OnDeath</c>.</b> A two-stage boss takes a lethal hit twice,
        /// and AS3 only plays the loot/dissolve on the second: <c>UnitBossAlicorn.die()</c> returns from
        /// the shield arm without ever reaching <c>super.die()</c>, which is what calls
        /// <c>dropLoot()</c> (<c>:734-737</c>). A hook at the top of <c>OnDeath</c> would fire the death
        /// burst and the boss's drop on the dome break, half a fight early.
        /// </remarks>
        protected virtual void OnFinalDeath()
        {
        }
    }

    [RequireComponent(typeof(BossRaiderBrain))]
    public class BossRaiderController : BossController
    {
        public new const string ControllerId = "UnitBossRaider";
        public new const string ControllerAlias = "bossraider";

        /// <summary>
        /// <c>tr == 1</c>'s weapon вЂ” <c>Weapon.create(this, "carbine")</c> (<c>UnitBossRaider.as:73</c>).
        ///
        /// <para><b>Not <c>assr</c>, even though the unit row declares one.</b> The row is
        /// <c>&lt;w id='flamer' f='1'/&gt;&lt;w id='assr' f='1'/&gt;</c> (<c>AllData.as:201-202</c>), but the
        /// constructor hard-codes the ids and never consults <c>&lt;w&gt;</c> at all вЂ” so the shipped
        /// <c>tr == 1</c> boss carries a <b>carbine</b> and the <c>assr</c> row is dead data. The code wins,
        /// as it does everywhere else in this port.</para>
        /// </summary>
        public const string CarbineWeaponId = "carbine";

        /// <summary><c>tr == 2</c>'s weapon вЂ” <c>Weapon.create(this, "flamer")</c> (<c>:78</c>).</summary>
        public const string FlamerWeaponId = "flamer";

        /// <summary>
        /// The weapon this boss holds, or <c>null</c> before the variant is known or the mount failed.
        /// AS3's <c>currentWeapon</c> (<c>:73-80</c>).
        /// </summary>
        public string EquippedWeaponId { get; private set; }

        /// <summary>
        /// The primary mount вЂ” AS3 <c>currentWeapon</c> as the brain sees it. <c>EnemyController</c> keeps
        /// mounts in a dictionary keyed by weapon id (<c>GetWeaponMount</c>), so this is the lookup for the
        /// one weapon <see cref="EquippedWeaponId"/> names.
        /// </summary>
        public EnemyWeaponMount WeaponMount =>
            EquippedWeaponId != null ? GetWeaponMount(EquippedWeaponId) : null;

        public int ReinforcementsSpawned { get; private set; }

        /// <summary>Latched so the global-difficulty multipliers are applied exactly once.</summary>
        bool _difficultyApplied;

        /// <summary><c>BossRaiderRules.DifficultyScale(globalDif)</c>, held for mounts built later.</summary>
        float _difficultyScale = 1f;

        /// <summary>Whether the currently equipped mount has taken its difficulty factor.</summary>
        bool _weaponDifficultyScaled;

        /// <summary>Deterministic В±20 px quake dust jitter (AS3 <c>Math.random() * 40 - 20</c>).</summary>
        int _quakeJitterIndex;

        protected override void Awake()
        {
            base.Awake();
            SubscribeQuake();
        }

        void SubscribeQuake()
        {
            if (BossBrain is BossRaiderBrain raiderBrain)
            {
                raiderBrain.QuakeRequested -= OnQuakeRequested;
                raiderBrain.QuakeRequested += OnQuakeRequested;
            }
        }

        protected override void OnDestroy()
        {
            if (BossBrain is BossRaiderBrain raiderBrain)
            {
                raiderBrain.QuakeRequested -= OnQuakeRequested;
            }

            base.OnDestroy();
        }

        /// <summary>
        /// <c>quake()</c>'s presentation half (<c>UnitBossRaider.as:563-567</c>):
        /// <c>loc.earthQuake(40)</c> becomes <see cref="PFE.Core.CameraFollow.RequestQuake"/> and
        /// <c>Emitter.emit("quake", loc, X + random*40 - 20, Y)</c> becomes a <c>quake</c> particle at
        /// the boss's feet with В±20 px horizontal jitter. No damage вЂ” the oracle's quake only shakes.
        /// </summary>
        void OnQuakeRequested(float magnitude)
        {
            PFE.Core.CameraFollow.RequestQuake(magnitude);
            Vector2 feetPixels = (Vector2)transform.position * TileQueryConstants.UnitToPixel;
            float jitter = ((_quakeJitterIndex++ * 17) % 41) - 20f;
            EmitParticle("quake", feetPixels + new Vector2(jitter, 0f));
        }

        /// <summary>
        /// The weapon id a <c>tr</c> value selects вЂ” <c>if(this.tr == 2) { вЂ¦ "flamer" } else { вЂ¦
        /// "carbine" }</c> (<c>UnitBossRaider.as:71-80</c>).
        /// </summary>
        /// <remarks>
        /// <b>A static, so the mapping can be pinned without a scene.</b> It is the exact counterpart of
        /// <see cref="BossRaiderVariants.VisualDefinitionId"/> and must stay in step with it: a variant
        /// that draws the carbine body and fires the flamer is the same class of bug as drawing the
        /// wrong body at all. <see cref="BossRaiderVariants"/> owns the body, this owns the gun, and the
        /// fixture asserts the two agree for every variant.
        /// </remarks>
        public static string WeaponIdFor(int variant) =>
            variant == 2 ? FlamerWeaponId : CarbineWeaponId;

        protected override float ResolveEnemyMazil()
            => BossBrain is BossRaiderBrain raider ? raider.Mazil : 0f;

        /// <summary>
        /// Build the mount for the variant's weapon вЂ” the constructor half of
        /// <c>UnitBossRaider</c> that the port was missing, which is why the boss had no gun.
        ///
        /// <para><b>Idempotent and late-safe.</b> <c>EquipWeapon</c> returns the existing mount for an id
        /// it has already built, so calling this from <c>OnWeaponServicesReady</c>, from
        /// <c>Initialize</c> and again from <c>OnPlacementApplied</c> (once <c>tr</c> is known) is the
        /// intended sequence: the services arrive before <c>Initialize</c>, and <c>tr</c> arrives after
        /// it.</para>
        /// </summary>
        public void EquipBossWeapon()
        {
            if (Stats == null || !HasWeaponServices) return;

            int variant = BossBrain is BossRaiderBrain raider ? raider.Variant : 1;
            string weaponId = WeaponIdFor(variant);

            if (EquippedWeaponId == weaponId) return;

            EquippedWeaponId = weaponId;
            _weaponDifficultyScaled = false;
            EquipWeapon(weaponId);

            // A placement's `tr` can select the flamer after `Initialize` already ran
            // `ApplyDifficultyScaling`, so a mount built later still takes the same factor.
            ScaleEquippedWeaponIfNeeded();
        }

        protected override void OnWeaponServicesReady() => EquipBossWeapon();

        public override void Initialize(UnitDefinition definition, UnitStats stats)
        {
            base.Initialize(definition, stats);
            SubscribeQuake();
            EquipBossWeapon();
            ApplyDifficultyScaling();
            BossBrain?.RefreshBossMaxHp();
        }

        /// <summary>
        /// <c>UnitBossRaider.setLevel()</c>'s extra difficulty boost (<c>:112-131</c>):
        /// <c>_loc3_ = 1.2 at globalDif == 3, 1.5 at globalDif == 4</c>; then
        /// <c>hp = maxhp = hp * _loc3_; dam *= _loc3_; if(currentWeapon) currentWeapon.damage *= _loc3_;</c>.
        ///
        /// <para><b>Applied once, on the instance.</b> <c>RoomUnitSpawner</c> has already applied the
        /// room's <c>enemyLevel</c> (which includes <c>Land.setLocDif</c>'s <c>+ (globalDif - 2) * 2</c>
        /// bonus via <c>LocationDifficultyPlanner</c>) and the base <c>ApplySpawnLevel</c>. This
        /// 1.2 / 1.5 is the raider boss's own <c>setLevel</c> factor on top of that вЂ” the same
        /// composition <see cref="BossEnclController.ApplyCommanderDifficulty"/> and
        /// <c>BossAlicornController.ApplyDifficultyScaling</c> document, and not a double-count of the
        /// enemy-level bonus.</para>
        /// </summary>
        void ApplyDifficultyScaling()
        {
            if (_difficultyApplied) return;
            _difficultyApplied = true;

            _difficultyScale = BossRaiderRules.DifficultyScale(GlobalDifficulty.Value);
            if (!Mathf.Approximately(_difficultyScale, 1f) && UnitStats != null)
            {
                UnitStats.MaxHp.Value *= _difficultyScale;
                UnitStats.CurrentHp.Value = UnitStats.MaxHp.Value;
                ScaleMeleeDamage(_difficultyScale);
            }

            ScaleEquippedWeaponIfNeeded();
        }

        /// <summary>
        /// Stamp <see cref="_difficultyScale"/> onto the equipped mount's
        /// <c>WeaponRuntimeState.DamageScale</c> exactly once. Kept separate from
        /// <see cref="ApplyDifficultyScaling"/> because <c>OnWeaponServicesReady</c> and the placement's
        /// <c>tr</c> can build the mount on either side of <c>Initialize</c>.
        /// </summary>
        void ScaleEquippedWeaponIfNeeded()
        {
            if (!_difficultyApplied || _weaponDifficultyScaled) return;

            EnemyWeaponMount mount = WeaponMount;
            if (mount?.Controller == null) return;

            if (!Mathf.Approximately(_difficultyScale, 1f))
            {
                mount.Controller.State.DamageScale *= _difficultyScale;
            }

            _weaponDifficultyScaled = true;
        }

        /// <summary>
        /// <c>emit()</c> (<c>UnitBossRaider.as:245-252</c>): <c>loc.createUnit("vortex", X, Y - scY/2,
        /// true)</c> with the boss's own <c>fraction</c>. Returns whether the vortex was actually built,
        /// so the brain decrements <c>kol_emit</c> only on success.
        /// </summary>
        public virtual bool SpawnVortex()
        {
            RoomInstance room = Room;
            if (room == null)
            {
                return false;
            }

            Vector2 feetPixels = WorldCoordinates.UnityToPixel(transform.position);
            Vector2 sizePixels = SpriteSizePixels;
            if (sizePixels.y <= 0f && Definition != null)
            {
                sizePixels = new Vector2(
                    Definition.Width * TileQueryConstants.UnitToPixel,
                    Definition.Height * TileQueryConstants.UnitToPixel);
            }

            Vector2 centrePixels = BossRaiderRules.VortexSpawnPixels(feetPixels, sizePixels.y);
            return SpawnVortexUnit(room, ArmedShooterStateMath.VortexUnitId, centrePixels, Faction) != null;
        }

        /// <summary>Fixture seam over <see cref="SecurityRuntime.SpawnExactUnitAt"/>.</summary>
        protected virtual UnitController SpawnVortexUnit(
            RoomInstance room, string unitId, Vector2 pixelPos, FactionType faction)
            => SecurityRuntime.SpawnExactUnitAt(room, unitId, pixelPos, faction);

        /// <summary>
        /// The definition id this boss is <b>drawn</b> with вЂ” <see cref="BossRaiderVariants"/>'s answer
        /// once the placement has been applied, <c>null</c> before.
        /// </summary>
        /// <remarks>
        /// Separate from <see cref="UnitController.Definition"/> on purpose: that is the row the unit was
        /// <i>spawned</i> from (<c>bossraider</c>), and for <c>tr == 1</c> it is the wrong body. A reader
        /// that wants "what does this boss look like" has to ask here.
        /// </remarks>
        public string VisualDefinitionId { get; private set; }

        /// <summary>
        /// Draw the body <c>tr</c> selects вЂ” the <c>vis = new visualRaiderBoss2()</c> /
        /// <c>vis = new visualRaiderBoss()</c> pair at <c>UnitBossRaider.as:54-61</c>, which the port was
        /// missing: the clip is picked by the constructor in AS3, so <c>bossraider.asset</c>'s single
        /// <c>visualClassName</c> cannot express it and every raider boss was drawn as the flamer.
        ///
        /// <para><b>Called from <c>OnPlacementApplied</c>, not <c>Initialize</c>, and the order is the
        /// whole point.</b> <c>tr</c> lives on the placement (<c>:50-53</c>), which arrives <i>after</i>
        /// <c>Initialize</c>; applying the default here would swap the spawn row's art out and back on
        /// every <c>tr == 2</c> boss. Idempotent, so a second call is free.</para>
        /// </summary>
        public void ApplyVariantVisual()
        {
            if (!(BossBrain is BossRaiderBrain raider)) return;

            int variant = raider.Variant;
            string desiredId = BossRaiderVariants.VisualDefinitionId(variant);

            if (string.Equals(VisualDefinitionId, desiredId, StringComparison.Ordinal)) return;

            // Latched before any early return: a row that is missing must not be re-resolved (and
            // re-warned) on every tick, and the caller has no way to tell "already right" from "failed".
            VisualDefinitionId = desiredId;

            // The spawn row already IS the desired body when `tr == 2`: rooms place `bossraider`, whose
            // `visualClassName` is `visualRaiderBoss2`. Nothing to swap, nothing to warn about.
            if (Definition != null && string.Equals(Definition.id, desiredId, StringComparison.Ordinal))
            {
                return;
            }

            if (!BossRaiderVariants.TryResolveVisual(variant, ResourcesUnitDefinitionProvider.Shared,
                                                    out UnitDefinition variantDefinition))
            {
                // Named, not silent: the boss keeps the row's art, which for `tr == 1` is the WRONG one,
                // and this warning is the only trace of it.
                Debug.LogWarning(
                    $"[BossRaiderController] No UnitDefinition '{desiredId}' for tr={variant} вЂ” the " +
                    $"raider boss keeps '{Definition?.id}'s body. Expected a row under " +
                    $"Resources/{ResourcesUnitDefinitionProvider.UnitsResourcesRoot}.");
                return;
            }

            UnitAnimator animator = GetComponentInChildren<UnitAnimator>(true);
            if (animator == null)
            {
                Debug.LogWarning(
                    $"[BossRaiderController] No UnitAnimator under '{name}' вЂ” '{desiredId}' cannot be " +
                    $"drawn. RoomUnitSpawner adds one to the Visual child of every unit.");
                return;
            }

            animator.Rebind(variantDefinition);
        }

        /// <summary>
        /// <c>loc.enemySpawn(true, true)</c> (<c>UnitBossRaider.as:238</c>) вЂ” one reinforcement from the
        /// room's own <c>tipSpawn</c> group, arriving pointed at the player.
        ///
        /// <para><b>Returns whether a wave actually arrived, and the brain writes <c>called</c> only on
        /// <c>true</c>.</b> AS3 increments <c>called</c> after the call without checking anything вЂ”
        /// <c>enemySpawn</c> has no return value вЂ” but it also spends a <c>kolEnSpawn</c> point on every
        /// attempt, so an attempt that finds no budget is invisible there. Here
        /// <see cref="SecurityRuntime.SpawnRoomReinforcement"/> returns "a point was spent", and a
        /// refused call must not consume one of the boss's four quarters: otherwise a room with no
        /// <c>enspawn</c> marker would burn the budget on quarter 1 and the boss would never call
        /// again.</para>
        /// </summary>
        public virtual bool SpawnReinforcementWave(int quarter)
        {
            RoomInstance room = Room;
            if (room == null) return false;

            if (!SecurityRuntime.SpawnRoomReinforcement(
                    room,
                    (Vector2)transform.position * TileQueryConstants.UnitToPixel,
                    alarmAtPlayer: true))
            {
                return false;
            }

            ReinforcementsSpawned++;
            return true;
        }

        /// <summary>
        /// <c>UnitBossRaider.dropLoot()</c> (<c>:199-227</c>): hide the held gun's sprite, then drop it as
        /// loot in <b>5вЂ“20 % condition</b>.
        ///
        /// <code>
        /// super.dropLoot();
        /// if(currentWeapon) {
        ///    if(currentWeapon.vis) currentWeapon.vis.visible = false;
        ///    id = currentWeapon.id;
        ///    if(currentWeapon.variant &gt; 0) id += "^" + currentWeapon.variant;
        ///    LootGen.lootId(loc, currentWeapon.X, currentWeapon.Y, id, 0);
        /// }
        /// </code>
        ///
        /// <para><b>Ungated, unlike the raider family.</b> <c>UnitBossRaider</c> extends <c>UnitPon</c>,
        /// which has no <c>isDropArm</c>, so the boss always drops вЂ” there is no <c>nodrop</c> attribute
        /// and no family that clears it. <c>ArmedShooterController</c>'s override therefore cannot be
        /// reused: its <c>DropsWieldedWeapon</c> guard is the raider family's, and this unit is not in
        /// that family.</para>
        ///
        /// <para><b>No <c>^N</c> variant, and that is a fact about the data.</b> The constructor's
        /// <c>if(currentWeapon.uniq) currentWeapon.updVariant(1)</c> (<c>:93-96</c>) never fires: neither
        /// <c>carbine</c> (<c>AllData.as:2690</c>) nor <c>flamer</c> (<c>:3147</c>) authors a
        /// <c>uniq</c> attribute, so <c>variant</c> stays 0 and <c>DropId</c> returns the bare id. A
        /// <c>HeldWeaponVariant</c> field here would be a number that is always 0.</para>
        ///
        /// <para><b>The three parting shots are not ported, and are unreachable in the oracle too.</b>
        /// <c>if(attackerType == 3)</c> fires three <c>currentWeapon.attack()</c> calls at random
        /// offsets (<c>:217-226</c>), but <c>attackerType</c> is declared <c>= 0</c> (<c>:30</c>) and the
        /// only assignment in the class is <c>attackerType = 0</c> in state 5's throw arm (<c>:553</c>) вЂ”
        /// the field is never set to 3 anywhere, unlike <c>UnitRaider.as:267</c> which derives it from
        /// the weapon's <c>tip</c>. So a raider leader never fires from its corpse.</para>
        /// </summary>
        protected override void DropWieldedWeapon(LootContext ctx, float centreY)
        {
            // `if(currentWeapon)` вЂ” no weapon id means no gun to hide and nothing to drop.
            if (string.IsNullOrEmpty(EquippedWeaponId)) return;

            WeaponMount?.SetHeldVisualVisible(false);        // `currentWeapon.vis.visible = false`

            // `LootGen.lootId(вЂ¦, id, 0)` вЂ” `kol = 0` is the 5вЂ“20 % condition band, not "zero items".
            LootRoller.RollPlacedItem(
                EnemyWeaponDropRules.DropId(EquippedWeaponId, 0),
                ctx,
                kol: EnemyWeaponDropRules.DroppedWeaponKol,
                nx: transform.position.x,
                ny: centreY);
        }
    }

    /// <summary>
    /// The Enclave Commander вЂ” AS3 <c>UnitBossEncl</c>. One of <b>three</b> bodies placed with
    /// <c>tr = 1/2/3</c>; everything that differs between them is decided here, from
    /// <see cref="BossEnclRules"/>.
    ///
    /// <para><b>Why the whole per-<c>tr</c> loadout lives on the controller.</b> AS3 writes it in the
    /// constructor (<c>:50-73</c>): the weapon, the armour rating, the resistance triples and the body
    /// swap. None of it is in the unit row вЂ” <c>bossencl.asset</c> carries <c>armor: 0</c>,
    /// <c>magicArmor: 0</c> and an empty <c>weapons:</c> list, because <c>AllData.as:637-647</c> authors
    /// none of those attributes. A port that read only the row gave all three commanders the same 0/0
    /// body, no gun, and the row's single vulnerability table.</para>
    /// </summary>
    [RequireComponent(typeof(BossEnclBrain))]
    public class BossEnclController : BossController
    {
        public new const string ControllerId = "UnitBossEncl";
        public new const string ControllerAlias = "bossencl";

        /// <summary>Latched so a re-applied placement cannot refill a damaged armour pool.</summary>
        bool _armourApplied;

        /// <summary>Latched so the difficulty multipliers are applied exactly once.</summary>
        bool _difficultyApplied;

        /// <summary>The <c>mlau</c> clone with tr3's four constructor tweaks, once built.</summary>
        WeaponDefinition _tunedLauncher;

        /// <summary>
        /// The weapon this commander holds, or <c>null</c> before <c>tr</c> is known or the mount failed
        /// вЂ” AS3's <c>currentWeapon</c> (<c>:50-73</c>).
        ///
        /// <para><b>Per-controller and not on <see cref="BossController"/>.</b> The raider boss has its
        /// own <c>EquippedWeaponId</c> and its own two-weapon variant table; sharing one field would
        /// mean the two bosses could overwrite each other's answer through a common base. The three
        /// commanders each hold exactly one weapon, chosen by <c>tr</c>.</para>
        /// </summary>
        public string CommanderWeaponId { get; private set; }

        BossEnclBrain EnclBrain => BossBrain as BossEnclBrain;

        int CommanderIndex => EnclBrain != null ? EnclBrain.CommanderIndex : BossEnclRules.DefaultCommander;

        /// <summary><c>isFly = true</c> (<c>:92</c>) вЂ” this unit never touches the floor, so gravity must not act on it.</summary>
        protected override bool IsFlying => true;

        public override void Initialize(UnitDefinition definition, UnitStats stats)
        {
            base.Initialize(definition, stats);
            ApplyCommanderLoadout();
        }

        protected override void OnWeaponServicesReady() => ApplyCommanderLoadout();

        /// <summary>
        /// Apply everything <c>tr</c> selects: weapon, armour, resistances, difficulty. Idempotent вЂ” it
        /// runs from <see cref="Initialize"/>, from the weapon-services handover and again from
        /// <see cref="BossEnclBrain.OnPlacementApplied"/> once the placement's <c>tr</c> is known.
        ///
        /// <para><b>Three callers is not an accident.</b> The placement can arrive before or after the
        /// weapon services, and the brain cannot know the order; AS3 has no such problem because the
        /// constructor has <c>param3</c> in hand. Each half is guarded on its own so the late caller
        /// fills in only what is still missing.</para>
        /// </summary>
        public void ApplyCommanderLoadout()
        {
            if (Stats == null || EnclBrain == null) return;

            int tr = CommanderIndex;

            EquipCommanderWeapon(tr);
            ApplyCommanderArmour(tr);
            ApplyCommanderResistances(tr);
            ApplyCommanderDifficulty(tr);
            ApplyCommanderSheet(tr);
        }

        // в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
        //  Body (UnitBossEncl.as:61, 72)
        // в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        /// <summary>
        /// Draw the sheet <c>tr</c> selects вЂ” <c>blitId = "sprEnclboss2"</c> (<c>:61</c>) and
        /// <c>blitId = "sprEnclboss3"</c> (<c>:72</c>). <c>tr1</c> authors nothing and keeps the row's
        /// own <c>sprEnclboss1</c>.
        ///
        /// <para><b>Why the port needed a seam for this at all.</b> AS3 assigns a <c>BitmapData</c> to
        /// one object's <c>blitId</c>; the port's sheet is a <c>Sprite[]</c> on the shared
        /// <c>bossencl</c> row, so writing it there would redraw all three commanders from whichever
        /// one loaded last. <see cref="UnitAnimator.SetSheetOverride"/> is the per-instance half, and
        /// <see cref="UnitDefinition.sheetVariants"/> is where the other two grids live.</para>
        ///
        /// <para><b>Idempotent, and safe to call before the animator exists.</b> This runs from
        /// <see cref="Initialize"/> (where <c>tr</c> is still the default and the row's sheet is
        /// already correct) and again from <c>OnPlacementApplied</c> once the placement has supplied
        /// <c>tr</c> вЂ” which is the call that actually swaps the body.</para>
        /// </summary>
        void ApplyCommanderSheet(int tr)
        {
            if (Definition == null) return;

            string sheetId = BossEnclRules.BlitIdFor(tr);

            UnitAnimator animator = GetComponentInChildren<UnitAnimator>(true);

            // `null` is the rule's own answer for "keep the row's sheet" вЂ” tr1, and any tr the oracle
            // leaves alone. The equality test covers the case where a future row authors one of the
            // variants as its primary sheet. Asserted rather than ignored so a re-applied placement
            // cannot strand a stale override.
            if (string.IsNullOrEmpty(sheetId) ||
                string.Equals(Definition.spriteSheetId, sheetId, StringComparison.Ordinal))
            {
                animator?.ClearSheetOverride();
                return;
            }

            if (animator == null)
            {
                // Named, not silent: the commander then draws sprEnclboss1 like its two brothers, which
                // reads as "the art is still missing" rather than "the seam is not wired".
                Debug.LogWarning(
                    $"[BossEnclController] No UnitAnimator under '{name}' вЂ” tr={tr} cannot draw " +
                    $"'{sheetId}' and keeps '{Definition.spriteSheetId}'.");
                return;
            }

            UnitSheetVariant variant = FindSheetVariant(Definition, sheetId);
            if (variant == null)
            {
                Debug.LogWarning(
                    $"[BossEnclController] '{Definition.id}' has no sheet variant '{sheetId}' for " +
                    $"tr={tr} вЂ” the commander keeps '{Definition.spriteSheetId}'. Expected the " +
                    "importer's CodeAssignedSheets pass to have filled sheetVariants.");
                return;
            }

            animator.SetSheetOverride(sheetId, variant.cells, variant.columns, variant.rows);
        }

        /// <summary>
        /// The variant grid for <paramref name="sheetId"/>, or <c>null</c> when the row does not carry
        /// it. Matched case-insensitively: the id comes from a C# constant, the stored one from
        /// <c>AllData.as</c>, and the two differ in case across the data set (<c>sprEnclboss2</c> vs
        /// <c>sprEnclBoss2</c> would otherwise silently miss).
        /// </summary>
        internal static UnitSheetVariant FindSheetVariant(UnitDefinition definition, string sheetId)
        {
            if (definition?.sheetVariants == null || string.IsNullOrEmpty(sheetId)) return null;

            for (int i = 0; i < definition.sheetVariants.Count; i++)
            {
                UnitSheetVariant variant = definition.sheetVariants[i];
                if (variant != null &&
                    string.Equals(variant.sheetId, sheetId, StringComparison.OrdinalIgnoreCase))
                {
                    return variant;
                }
            }

            return null;
        }

        // в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
        //  Weapon (UnitBossEncl.as:50-73, 76-91)
        // в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        /// <summary>
        /// <c>currentWeapon = Weapon.create(this, "lmg" | "quick" | "mlau")</c> (<c>:52</c>, <c>:58</c>,
        /// <c>:65</c>).
        ///
        /// <para><b>A <c>tr</c> outside 1..3 gets no weapon, and that is the oracle's state.</b> Three
        /// separate <c>if</c>s leave <c>currentWeapon</c> null, and the constructor's
        /// <c>if(currentWeapon)</c> guards then leave <c>weap</c> empty and <c>childObjs</c> unset вЂ” the
        /// commander flies and never fires. It cannot happen in the shipped rooms (the three placements
        /// author 1/2/3), and inventing a default would hide a bad placement instead of showing it.</para>
        /// </summary>
        void EquipCommanderWeapon(int tr)
        {
            string weaponId = BossEnclRules.WeaponIdFor(tr);
            if (string.IsNullOrEmpty(weaponId)) return;
            if (Stats == null || !HasWeaponServices) return;

            EnemyWeaponMount mount = EquipWeapon(weaponId);
            if (mount == null) return;

            CommanderWeaponId = weaponId;

            // `if(!param1.player) this.auto = true;` (`Weapon.as:337-340`) вЂ” every NPC weapon fires
            // continuously. Without this the mount takes the semi-auto debounce on every tick after the
            // first shot, and since `attack()` runs every frame of state 1 the commander would fire
            // exactly once for the whole fight. The alicorn hit the same wall; see `EquipBossWeapons`.
            mount.MarkAutomaticTrigger();
        }

        /// <summary>
        /// tr3's post-construction tuning of the launcher (<c>:66-69</c>):
        /// <c>speed = 12; accel = 0.6; reload = 30; damageExpl *= 0.6;</c>
        ///
        /// <para><b>A private clone, not a write to the shared row.</b> AS3 mutates the
        /// <c>Weapon</c> instance it just created, so the slowdown belongs to this one commander. The
        /// port's <c>WeaponDefinition</c> is a shared <c>ScriptableObject</c>: stamping 12 / 0.6 / 30 onto
        /// it would slow every <c>mlau</c> in the game вЂ” the same trap the raider boss documents for
        /// <c>Definition.damage</c>. <see cref="WeaponDefinition.CopyAllFields"/> is the same copy
        /// <c>WeaponVariantStats.Effective</c> already performs for tiered weapons.</para>
        /// </summary>
        protected override bool TryGetWeaponDefinition(string weaponId, out WeaponDefinition definition)
        {
            if (!base.TryGetWeaponDefinition(weaponId, out definition)) return false;
            if (definition == null) return true;

            if (CommanderIndex != 3) return true;
            if (!string.Equals(weaponId, BossEnclRules.MlauWeaponId, StringComparison.OrdinalIgnoreCase))
                return true;

            if (_tunedLauncher == null)
            {
                _tunedLauncher = ScriptableObject.CreateInstance<WeaponDefinition>();
                WeaponVariantStats.CopyAllFields(definition, _tunedLauncher);
                _tunedLauncher.name = definition.name + "_bossencl_tr3";

                _tunedLauncher.projectileSpeed = BossEnclRules.Tr3ProjectileSpeed;
                _tunedLauncher.bulletAccel = BossEnclRules.Tr3BulletAcceleration;
                _tunedLauncher.reloadTime = BossEnclRules.Tr3ReloadFrames;
                _tunedLauncher.explosionDamage *= BossEnclRules.Tr3ExplosiveDamageScale;
            }

            definition = _tunedLauncher;
            return true;
        }

        /// <summary>
        /// <c>currentWeapon.attack()</c> (<c>:308</c>) вЂ” press and release this commander's one mount.
        ///
        /// <para>Called only from the brain's <c>attack()</c>, which has already tested
        /// <c>coord.tr == tr &amp;&amp; coord.t1 &gt; 45</c>. The gate is deliberately not repeated here:
        /// two copies of a firing condition is how one of them ends up stale.</para>
        /// </summary>
        public void FireCommanderWeapon()
        {
            if (string.IsNullOrEmpty(CommanderWeaponId)) return;
            GetWeaponMount(CommanderWeaponId)?.FireOnce();
        }

        // в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
        //  Armour and resistances (UnitBossEncl.as:53, 59, 70-71)
        // в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        /// <summary>
        /// <c>armor = 20</c> (tr1), <c>marmor = 20</c> (tr2), <c>armor = marmor = 10</c> (tr3) вЂ” a
        /// <b>unit-pool</b> projection, since the oracle writes the fields directly on the unit.
        ///
        /// <para><b>The row cannot supply this.</b> <c>bossencl.asset</c> reads 0/0 for the reason the
        /// class doc gives, and <c>SeedArmourFromDefinition</c> therefore leaves the projection at
        /// <see cref="ArmourState.None"/>. Rebuilding it here is the oracle's own sequence: the
        /// constructor runs <i>after</i> the base unit's XML read.</para>
        /// </summary>
        void ApplyCommanderArmour(int tr)
        {
            if (_armourApplied || UnitStats == null) return;

            BossEnclRules.ArmourFor(tr, out int physical, out int magic);
            if (physical <= 0 && magic <= 0) return;

            ArmourState pool = UnitArmourMath.Build(
                armour: physical,
                magicArmour: magic,
                authoredArmourHp: Stats.armorHealth,
                hpAfterDifficulty: UnitStats.MaxHp.Value,
                quality: Stats.armourQuality);

            if (!pool.IsEquipped) return;

            UnitStats.EquipArmour(pool);
            _armourApplied = true;
        }

        /// <summary>
        /// The three <c>vulner[...] = 0.7</c> triples (<c>:54</c>, <c>:60</c>, <c>:71</c>), applied on top
        /// of the row's authored <c>&lt;vulner&gt;</c> table.
        ///
        /// <para><b>The baseline, not the live value.</b> <c>UnitStats.Vulnerabilities</c> is derived from
        /// <c>_vulnerabilityBaseline</c> by <c>RecalculateVulnerabilities</c>, and every later pass
        /// (an effect's <c>tip='res'</c>, a re-equip) rebuilds from that baseline. Writing the live table
        /// alone would hold until the next pass and then silently revert вЂ” so the merged table is
        /// installed as the baseline, which is what AS3 does by writing <c>vulner[...]</c> on the unit
        /// itself.</para>
        ///
        /// <para><b>Idempotent by construction:</b> it starts from the row's own table every time, so a
        /// second call re-derives the same answer instead of compounding it.</para>
        /// </summary>
        void ApplyCommanderResistances(int tr)
        {
            if (UnitStats == null) return;

            VulnerabilityData table = Stats.vulnerabilities;
            UnitStats.SetVulnerabilityBaseline(BossEnclRules.ApplyVulnerabilities(table, tr));
        }

        // в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
        //  Difficulty (UnitBossEncl.as:113-132)
        // в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        /// <summary>
        /// <c>hp = maxhp = hp * _loc3_; dam *= _loc3_; if(currentWeapon) currentWeapon.damage *= _loc3_;</c>
        /// (<c>:126-131</c>).
        ///
        /// <para><b>Not free, and it was missing.</b> The spawner has already applied the
        /// <i>constructor's</i> difficulty cut вЂ” <c>DifficultyRules.EnemyHpMultiplier</c>, which is
        /// <c>1</c> at every difficulty above 1 and only shrinks a unit on easy вЂ” and
        /// <see cref="PFE.Entities.Units.UnitController.ApplySpawnLevel"/> has applied the room's
        /// level, which is a different factor (<c>Unit.as:1605</c>). So the boss's own 1.2 / 1.5 is the
        /// only scaling it gets on Hard and Very Hard, and without this the fight is identical on all
        /// four difficulties. The alicorn's <c>ApplyDifficultyScaling</c> is the precedent, including the
        /// reason the melee and weapon halves must scale the <i>instance</i>.</para>
        ///
        /// <para><b><c>damageExpl</c> is deliberately not scaled.</b> The oracle scales
        /// <c>currentWeapon.damage</c> and stops; the tr3 launcher's explosive half is its own field and
        /// stays where the constructor put it.</para>
        /// </summary>
        void ApplyCommanderDifficulty(int tr)
        {
            if (_difficultyApplied) return;

            float scale = BossEnclRules.DifficultyScale(GlobalDifficulty.Value);
            if (Mathf.Approximately(scale, 1f))
            {
                _difficultyApplied = true;
                return;
            }

            if (UnitStats != null)
            {
                UnitStats.MaxHp.Value *= scale;
                UnitStats.CurrentHp.Value = UnitStats.MaxHp.Value;
            }

            ScaleMeleeDamage(scale);

            if (!string.IsNullOrEmpty(CommanderWeaponId))
            {
                EnemyWeaponMount mount = GetWeaponMount(CommanderWeaponId);
                if (mount?.Controller != null)
                {
                    mount.Controller.State.DamageScale *= scale;
                }
            }

            _difficultyApplied = true;
        }

        // в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ
        //  Death and loot (UnitBossEncl.as:96-100, 172-189)
        // в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        /// <summary>
        /// <c>die()</c> (<c>:96-100>): <c>super.die(3); this.coord["liv" + this.tr] = false;</c>
        ///
        /// <para><b>The flag is what makes the rotation skip the dead.</b> <c>Coord.step()</c> advances
        /// <c>tr</c> past any commander whose <c>liv</c> is false (<c>Coord.as:72</c>), so a killed
        /// commander stops being a candidate for the firing right instead of leaving the arena with a
        /// window that grants a turn to a corpse. Without this the fight would stall for 150..209 ticks
        /// every time the rotation reached a dead body.</para>
        /// </summary>
        protected override void OnFinalDeath()
        {
            BossEnclBrain brain = EnclBrain;
            if (brain != null && brain.Coord != null)
            {
                brain.Coord.SetAlive(brain.CommanderIndex, false);
            }

            base.OnFinalDeath();
        }

        /// <summary>
        /// <c>dropLoot()</c> (<c>:172-189): hide the held weapon's sprite, then drop the gun itself.
        ///
        /// <para><b>Ungated.</b> <c>UnitBossEncl</c> extends <c>UnitPon</c>, which has no
        /// <c>isDropArm</c>, so the boss always drops its weapon вЂ” the same shape as the raider boss's
        /// override, and for the same reason it cannot reuse <c>ArmedShooterController</c>'s
        /// family-gated version.</para>
        ///
        /// <para><b>No <c>^N</c> variant.</b> The constructor's <c>if(currentWeapon.uniq)
        /// currentWeapon.updVariant(1)</c> (<c>:88-91</c>) never fires here: <c>lmg</c>, <c>quick</c> and
        /// <c>mlau</c> author no <c>uniq</c> attribute, so <c>variant</c> stays 0 and the dropped id is
        /// the bare one.</para>
        /// </summary>
        protected override void DropWieldedWeapon(LootContext ctx, float centreY)
        {
            if (string.IsNullOrEmpty(CommanderWeaponId)) return;

            GetWeaponMount(CommanderWeaponId)?.SetHeldVisualVisible(false);

            LootRoller.RollPlacedItem(
                EnemyWeaponDropRules.DropId(CommanderWeaponId, 0),
                ctx,
                kol: EnemyWeaponDropRules.DroppedWeaponKol,
                nx: transform.position.x,
                ny: centreY);
        }
    }

    [RequireComponent(typeof(BossNecrBrain))]
    public class BossNecrController : BossController
    {
        public new const string ControllerId = "UnitBossNecr";
        public new const string ControllerAlias = "bossnecr";

        /// <summary>
        /// <c>areaTestTip = "en"</c> (<c>UnitBossNecr.as:82</c>) вЂ” the key that makes the eight
        /// <c>port</c> areas of <c>bossnecr1</c> treat <i>her</i> as their activator.
        /// </summary>
        /// <remarks>
        /// <para><b>This is the whole teleport mechanic.</b> The arena's four left-wall and four
        /// right-wall areas carry <c>tip="en"</c> and a destination on the opposite side; AS3's
        /// <c>Area.step()</c> scans <c>loc.units</c> for a live body whose <c>areaTestTip</c> equals the
        /// area's tip and moves it when it steps in (<c>Area.as:316-344</c>). Without this assignment the
        /// scan matches nothing вЂ” which is why the port's boss never teleported even once the areas were
        /// imported and the <c>port</c> attribute was finally read.</para>
        ///
        /// <para><b>Set in <c>Awake</c>, before the first tick.</b> The areas poll on a rising edge, so a
        /// tip assigned on the first <c>control()</c> would still be in place before she can reach a wall
        /// вЂ” but <c>Awake</c> also covers a placement that spawns <i>inside</i> one, which is how a
        /// re-entry rebuild would deliver her.</para>
        /// </remarks>
        protected override void Awake()
        {
            base.Awake();
            AreaTestTip = "en";
        }

        /// <summary>
        /// <c>currentWeapon = Weapon.create(this,"necrbullet")</c> (<c>UnitBossNecr.as:77</c>) вЂ” a
        /// constructor literal, so the unit node lists no <c>&lt;w&gt;</c> and
        /// <c>bossnecr.asset</c>'s <c>weapons:</c> is empty by design, not by an import gap.
        /// </summary>
        public const string WeaponId = "necrbullet";

        /// <summary>
        /// <c>hp = maxhp - 0.1</c> (<c>:573</c>), from the rules so the fixture and the running code
        /// cannot disagree.
        /// </summary>
        protected override float HpAfterRevive(float maxHp) => BossNecrRules.HpAfterRevive(maxHp);

        /// <summary>
        /// The boss's ranged threat. Without this the brain's state-2 beat had nothing to fire and the
        /// fight's only damage was a direct hit that ignored walls.
        /// </summary>
        protected override void OnWeaponServicesReady()
        {
            EquipWeapon(WeaponId);
        }

        /// <summary>
        /// <c>die()</c>'s phase-2 arm (<c>UnitBossNecr.as:585-595</c>): <c>for each(_loc2_ in
        /// loc.units) if(_loc2_.mother == this) _loc2_.die();</c> вЂ” her summons die with her вЂ” plus
        /// <c>dropLoot()</c>'s override (<c>:740-745</c>): <c>newPart("necrblast")</c>,
        /// <c>Snd.ps("unreal")</c>, then <c>super.dropLoot()</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>On the death that sticks, not on the revive.</b> The phase-1 arm returns before that
        /// loop (<c>:571-584</c>), so the trio is still standing when she comes back вЂ” which is the
        /// fight's second act. <see cref="BossController.OnFinalDeath"/> is exactly that boundary, and
        /// using it is why this is a controller override rather than a brain hook: the brain cannot
        /// tell a revive from a death, because <see cref="BossBrain.TryReviveSecondLife"/> is what
        /// decides.</para>
        ///
        /// <para><b>Why the sound is here and not in <c>PlayDeathSound</c>.</b> The row carries no
        /// <c>&lt;snd die&gt;</c> вЂ” <c>bossnecr.asset</c>'s <c>deathSoundId</c> is empty вЂ” because the
        /// oracle does not use that channel: it calls <c>Snd.ps("unreal")</c> straight out of
        /// <c>dropLoot</c>. The id is in <c>SoundCatalog</c>, so this is a real clip and not a silent
        /// call.</para>
        ///
        /// <para><b>The burst is at the body's centre, not her feet.</b> <c>newPart(id)</c> is
        /// <c>Emitter.emit(id, loc, X, Y - scY/2)</c> (<c>Unit.as:2961-2967</c>) вЂ” the same offset
        /// <c>BossNecrBrain.EnterBlast</c> uses for <c>necrblast3</c>.</para>
        /// </remarks>
        protected override void OnFinalDeath()
        {
            (BossBrain as BossNecrBrain)?.ResetProtect();
            (BossBrain as BossNecrBrain)?.KillSummons();

            Vector2 feet = (Vector2)transform.position * TileQueryConstants.UnitToPixel;
            float scY = SpriteSizePixels.y;
            if (scY <= 0f && Definition != null)
            {
                scY = Definition.Height * TileQueryConstants.UnitToPixel;
            }

            EmitParticle("necrblast", feet + new Vector2(0f, scY * 0.5f));

            Sound?.Play("unreal", transform.position);
        }
    }

    [RequireComponent(typeof(BossAlicornBrain))]
    public class BossAlicornController : BossController
    {
        public new const string ControllerId = "UnitBossAlicorn";
        public new const string ControllerAlias = "bossalicorn";

        /// <summary>
        /// <b>A one-shot dome, not a shield pool.</b> <c>UnitBossAlicorn</c> looks like the other
        /// shield bosses вЂ” it declares <c>shitMaxHp = 400</c> (<c>:32</c>), <c>t_shit = 300</c>
        /// (<c>:105</c>), <c>shitArmor = 15</c> (<c>:119</c>) and creates the <c>visShit3</c> dome
        /// (<c>:123-127</c>) вЂ” but <b>nothing in that class ever assigns <c>shithp</c></b>, and
        /// <c>t_shit</c> is only ever decremented (<c>:374-376</c>), never read. Every one of those four
        /// fields is vestigial: <c>Unit.damage()</c> reaches <c>shitArmor</c> only inside
        /// <c>if(shithp &gt; 0)</c>, which never holds, so the boss absorbs nothing.
        ///
        /// <para><b>Its dome is a one-shot, not a pool.</b> The clip is parked on frame 1 in the
        /// constructor (<c>gotoAndStop(1)</c>, <c>:126</c>) вЂ” so she arrives <i>with</i> the dome, not
        /// waiting for a pool to fill вЂ” and <c>die():709-712</c> is the only other place it is touched:
        /// <c>if(isShit) { isShit = false; visshit.gotoAndPlay(2); hp = maxhp - 0.1; ... }</c>. The
        /// first lethal hit shatters the dome and revives the boss.</para>
        ///
        /// <para><b>So this is <c>true</c>, and <c>HasSpellShieldOverlay</c> stays <c>false</c>.</b>
        /// The two flags answer different questions: "does this unit have a shield pool" (no вЂ” nothing
        /// to spend) and "does it draw a dome" (yes вЂ” the one-shot). Returning <c>true</c> here attaches
        /// <see cref="PFE.Entities.Units.UnitShieldOverlay"/>, whose driver
        /// <see cref="PFE.Entities.Units.ShieldDomeOneShotRules.IsOneShot"/> switches to the break
        /// timeline for exactly this kind, so the pool poll that would have hidden her dome on frame 1
        /// never runs.</para>
        /// </summary>
        public override bool UsesBossShieldOverlay => true;

        /// <summary>See <see cref="UsesBossShieldOverlay"/> вЂ” the boss alicorn has no shield pool.</summary>
        public override bool HasSpellShieldOverlay => false;

        /// <summary>
        /// <c>UnitBossAlicorn.as:230,323-331,489-498</c> вЂ” this boss hovers. <c>isFly</c> is written by
        /// the brain (from the tile below its feet after every teleport) and read here, because
        /// <c>UnitController.IsFlying</c> is what the physics step consults to skip gravity.
        /// </summary>
        /// <remarks>
        /// <b>Without this override the boss falls.</b> <c>IsFlying</c> is
        /// <c>protected virtual bool IsFlying =&gt; false</c> on <c>UnitController</c>, so a brain flag
        /// nobody forwards is a flag the motor never sees: the boss would teleport into the air at one
        /// of the seven points and drop to the floor, and the <c>fly</c> row would be drawn by a unit
        /// that is standing on the ground.
        /// </remarks>
        protected override bool IsFlying => BossBrain is BossAlicornBrain alicorn && alicorn.IsFlying;

        /// <summary>
        /// <c>hp = maxhp - 0.1</c> (<c>UnitBossAlicorn.as:713</c>), read from the rules class so the
        /// fixture and the running code cannot disagree.
        /// </summary>
        protected override float HpAfterRevive(float maxHp)
            => Mathf.Max(1f, BossAlicornRules.HpAfterShieldBreak(maxHp));

        /// <summary>
        /// AS3's constructor builds all four weapons unconditionally (<c>:128-130</c>):
        /// <c>weaps = [alilight2, aliblade, alipsy2, alimray]</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>Not from the unit asset вЂ” and the asset is not wrong.</b> <c>bossalicorn.asset</c>
        /// carries a two-row <c>weapons:</c> list (<c>aliblade</c>, <c>alimray</c>), which is a faithful
        /// import of the node's two <c>&lt;w&gt;</c> children (<c>AllData.as:710-711</c>). But the
        /// <i>loadout</i> is a constructor literal (<c>:128</c>) that the rotation selects from by
        /// <c>attState</c>, so the data table describes what the unit drops, not what it fires. Reading
        /// it here would equip two of four and the <c>alilight2</c>/<c>alipsy2</c> beats would fire
        /// nothing.</para>
        ///
        /// <para><b>All four are equipped and only one fires.</b> The rotation names the active slot
        /// (<c>currentWeapon</c>) and the brain calls <c>FireOnce</c> on that mount only; the other
        /// three still step, because AS3's <c>childObjs</c> are all live and a weapon that is merely
        /// not selected has no reason to freeze.</para>
        ///
        /// <para><b>Every one of the four is an AUTOMATIC weapon, and that is the difference between a
        /// fight and a single shot.</b> <c>Weapon</c>'s constructor ends with
        /// <c>if(!param1.player) { this.auto = true; }</c> (<c>Weapon.as:337-340</c>) вЂ” an NPC's weapon
        /// never takes the semi-auto debounce at all. The port models that as
        /// <c>WeaponRuntimeState.AutomaticTrigger</c>, and without it
        /// <c>RangedWeaponController.RunAttack</c> takes the debounce branch on <b>every</b> tick after
        /// the first shot (the boss calls <c>attack()</c> every frame of its step-3 beat), so
        /// <c>t_auto</c> is refreshed to 3 and decayed to 2 forever and the weapon fires
        /// <b>exactly once for the whole fight</b>.</para>
        ///
        /// <para>That is the reported "she attacks too rarely вЂ” one bullet, one lightning". It hit
        /// <c>alilight2</c> (rapid 20), <c>aliblade</c> (10) and <c>alipsy2</c> (30); <c>alimray</c>
        /// (rapid 1) was already <c>auto</c> by the <c>rapid &lt;= 6</c> rule and so was the only one of
        /// the four that kept firing. <c>EnemyWeaponMount.Initialize</c> now applies the same
        /// <c>Weapon.as:339-342</c> rule to every non-player mount, so the call here is idempotent
        /// belt-and-braces; <c>MarkAutomaticTrigger</c> remains for the controllers that call it.</para>
        /// </remarks>
        void EquipBossWeapons()
        {
            if (Stats == null || !HasWeaponServices) return;

            for (int i = 0; i < BossAlicornBrain.WeaponIds.Length; i++)
            {
                EnemyWeaponMount mount = EquipWeapon(BossAlicornBrain.WeaponIds[i]);
                if (mount == null) continue;

                mount.MarkAutomaticTrigger();

                // `setLevel`'s weapon half. Multiplied, and marked per index, because this method runs
                // from both `Initialize` and `OnWeaponServicesReady` вЂ” a mount that arrives on the
                // second call still has to be scaled, and one that was already there must not be
                // scaled twice. See WeaponDamageScale for which two of the four are touched.
                if (mount.Controller != null && !_weaponScaled[i])
                {
                    _weaponScaled[i] = true;
                    mount.Controller.State.DamageScale *= WeaponDamageScale(i);
                }
            }
        }

        /// <summary>
        /// One flag per slot of <see cref="BossAlicornBrain.WeaponIds"/> вЂ” "this mount has already taken
        /// its <c>setLevel</c> factor". See <see cref="EquipBossWeapons"/>.
        /// </summary>
        readonly bool[] _weaponScaled = new bool[BossAlicornBrain.WeaponIds.Length];

        /// <summary>
        /// <c>setLevel()</c>'s per-weapon damage factor (<c>UnitBossAlicorn.as:141-164</c>), for the
        /// weapon in <paramref name="weaponIndex"/>'s slot of <see cref="BossAlicornBrain.WeaponIds"/>.
        /// </summary>
        /// <remarks>
        /// <para><b>Two of the four weapons scale, and the asymmetry is the oracle's.</b> The method
        /// reads:</para>
        /// <code>
        /// _loc2_ = 1 + level * 0.07;
        /// _loc3_ = 1; if(dif == 3) 1.2; if(dif == 4) 1.5;
        /// hp = maxhp = hp * _loc3_;
        /// dam *= _loc3_;
        /// if(weaps[1])         weaps[1].damage       *= _loc2_ * _loc3_;
        /// if(currentWeapon)    currentWeapon.damage  *= _loc3_;
        /// </code>
        /// <para><c>currentWeapon</c> is <c>weaps[0]</c> at construction (<c>:129</c>), so exactly
        /// <b>alilight2</b> (index 0) and <b>aliblade</b> (index 1) are scaled. <c>alipsy2</c> and
        /// <c>alimray</c> are not, and a port that scaled all four uniformly would be silently harder
        /// than the oracle on hard. <c>_loc2_</c> multiplies the blade only вЂ” and it is <c>1</c> here
        /// because the port has no NPC level (<c>BossAlicornRules.BladeLevelScale</c>'s remarks), so it
        /// is applied rather than dropped: the day a level lands, the blade is the one that follows it.
        /// </para>
        /// </remarks>
        float WeaponDamageScale(int weaponIndex)
        {
            float difficulty = BossAlicornRules.DifficultyScale(GlobalDifficulty.Value);

            switch (weaponIndex)
            {
                case 0: // alilight2 вЂ” `currentWeapon` at construction
                    return difficulty;
                case 1: // aliblade вЂ” `weaps[1]`
                    return BossAlicornRules.BladeLevelScale(NpcLevel) * difficulty;
                default: // alipsy2, alimray вЂ” untouched by `setLevel`
                    return 1f;
            }
        }

        /// <summary>
        /// AS3 <c>setLevel(param1)</c>'s level argument, for the two places that need it as a value:
        /// <see cref="WeaponDamageScale"/>'s blade arm and the shield capacity. It is
        /// <see cref="PFE.Entities.Units.UnitController.UnitLevel"/>, which <c>RoomUnitSpawner</c>
        /// pushes in <i>before</i> <c>Initialize</c> вЂ” so <c>EquipBossWeapons</c>, which runs from both
        /// <c>Initialize</c> and <c>OnWeaponServicesReady</c>, reads the real number on its first pass
        /// rather than the identity.
        /// </summary>
        int NpcLevel => UnitLevel;

        /// <summary>
        /// Bosses own their weapon-level scaling per slot вЂ” see <see cref="WeaponDamageScale"/>, whose
        /// two-of-four asymmetry is the oracle's (<c>UnitBossAlicorn.as:141-164</c>). The generic
        /// <c>tip == 0</c> rule in <see cref="PFE.Entities.Enemies.EnemyController"/> would scale every
        /// base-class weapon uniformly, which is harder than the oracle on hard and would double-apply
        /// the blade's factor. Answered here, once, for every boss.
        /// </summary>
        protected override float LevelWeaponDamageScale(WeaponDefinition def) => 1f;

        /// <summary>
        /// <c>setLevel()</c>'s body half вЂ” <c>hp = maxhp = hp * _loc3_; dam *= _loc3_;</c>
        /// (<c>:154-155</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Why this is not free.</b> <c>RoomUnitSpawner</c> has already applied AS3's
        /// <i>base</i> <c>Unit.setLevel</c> HP rule вЂ” but that rule is
        /// <c>DifficultyRules.EnemyHpMultiplier</c>, which is <c>1</c> at every difficulty above 1 and
        /// only shrinks a unit on easy. So the boss's <i>own</i> 1.2 / 1.5 was the only scaling it had,
        /// and it was never applied: on Hard and Very Hard the boss spawned on the same 4500 HP and the
        /// same 35 contact damage as on Normal. That is the "she seems weaker than intended" report, and
        /// it is a straight missing statement rather than a tuning question.</para>
        ///
        /// <para><c>BossUltraController.Initialize</c> composes the same two multipliers for the
        /// sentinel and is the precedent; the difference is that this one also scales the <i>body</i>
        /// damage, because <c>UnitBossAlicorn</c> does.</para>
        /// </remarks>
        void ApplyDifficultyScaling()
        {
            float difficulty = BossAlicornRules.DifficultyScale(GlobalDifficulty.Value);
            if (Mathf.Approximately(difficulty, 1f)) return;

            if (_unitStats != null)
            {
                _unitStats.MaxHp.Value *= difficulty;
                _unitStats.CurrentHp.Value = _unitStats.MaxHp.Value;
            }

            // `dam *= _loc3_` вЂ” the INSTANCE damage, not the definition's. `MeleeDamage` is
            // `Definition.damage * _eliteDamageMultiplier`, and `Definition` is a shared asset: writing
            // it would buff every alicorn boss in every room, for the rest of the session.
            ScaleMeleeDamage(difficulty);
        }

        protected override void OnWeaponServicesReady() => EquipBossWeapons();

        /// <summary>
        /// <c>UnitBossAlicorn.setWeaponPos</c> вЂ” the per-animation-frame bone table
        /// (<c>BlitAnim.wPosAlicornBoss</c>), which <see cref="AlicornBossHoldPoint"/> now answers.
        /// </summary>
        /// <remarks>
        /// <para><b>This is a label, not the mechanism.</b> <c>EnemyWeaponMount.ResolveHoldPoint</c>
        /// prefers an <see cref="PFE.Systems.Weapons.IWeaponHoldPointSource"/> and only falls through to
        /// <see cref="WeaponHoldRule"/> when there is none вЂ” and <c>ResolveHold</c> maps
        /// <c>WPosTable</c> to the base hold, because a rule that sees only the body cannot express a
        /// per-frame table. Naming the rule here is what keeps the <i>fallback</i> honest (it is the
        /// inherited <c>Unit.setWeaponPos</c>, the same answer the oracle's <c>catch</c> gives) and
        /// keeps the call site from claiming <c>Base</c>, which would read as "this class overrides
        /// nothing".</para>
        /// </remarks>
        protected override WeaponHoldRule ResolveHoldRule() => WeaponHoldRule.WPosTable;

        /// <summary>
        /// <see cref="AlicornBossHoldPoint"/> is added to this unit's own GameObject
        /// (<see cref="Initialize"/> below), not to a child вЂ” so the weapon mount has to be told that a
        /// self-held part is possible here. See <see cref="UnitController.HostsOwnWeaponHoldPoint"/>.
        /// </summary>
        public override bool HostsOwnWeaponHoldPoint => true;

        public override void Initialize(UnitDefinition definition, UnitStats stats)
        {
            base.Initialize(definition, stats);

            // `setLevel` runs at spawn, before the first `control()` вЂ” so the HP and the body damage
            // are scaled before anything can read them, and the weapons get theirs as each mount is
            // built (a mount that arrives later still lands on the right number).
            ApplyDifficultyScaling();
            EquipBossWeapons();

            // The animated anchor, from the constructor's `this.wPos = BlitAnim.wPosAlicornBoss`
            // (`UnitBossAlicorn.as:122`). Attached AFTER the weapons so the first mount's lazy
            // `ResolveHoldSource` finds it on its very first tick rather than falling back for a frame;
            // and idempotent, because a placed unit has `Initialize` called twice.
            AlicornBossHoldPoint.Attach(this);
        }

        /// <summary>
        /// <c>dropLoot()</c> (<c>UnitBossAlicorn.as:166-172</c>): <c>newPart("bloodblast");</c>
        /// <c>Snd.ps("bale_e"); currentWeapon.vis.visible = false; super.dropLoot();</c>.
        /// </summary>
        protected override void OnFinalDeath()
        {
            (BossBrain as BossAlicornBrain)?.LeaveInvisibility();

            Vector2 world = (Vector2)transform.position * PFE.Systems.Map.TileQuery.TileQueryConstants.UnitToPixel;
            EmitParticle("bloodblast", world);

            // `Snd.ps("bale_e")` вЂ” a positional one-shot, and the id is already in the port's catalog
            // (ExplosionVisualRules uses it for the same explosion family).
            Sound?.Play("bale_e", transform.position);

            // `currentWeapon.vis.visible = false` вЂ” the boss dies with its weapon still "held"; the
            // mount's sprite is hidden so the corpse does not carry a rifle into the floor.
            EnemyController enemy = this;
            BossAlicornBrain brain = BossBrain as BossAlicornBrain;
            if (brain != null && !string.IsNullOrEmpty(brain.CurrentWeaponId))
            {
                enemy.GetWeaponMount(brain.CurrentWeaponId)?.SetHeldVisualVisible(false);
            }

            base.OnFinalDeath();
        }
    }

    /// <summary>
    /// The Mega-Drone's controller вЂ” the <c>bossdron1</c> boss. Its behaviour is
    /// <see cref="BossDronBrain"/>; this class owns what the brain cannot: the body's flight flag, the
    /// two weapon mounts, the difficulty scaling and the death burst.
    /// </summary>
    /// <remarks>
    /// <para><b>The shield is deliberately not wired.</b> <c>UnitBossDron</c> declares
    /// <c>shitMaxHp = 500</c> and <c>shitArmor = 15</c> (<c>:21</c>, <c>:58</c>) and even has a
    /// <c>castShit()</c> (<c>:271-278</c>) вЂ” but nothing in the file calls it, so <c>shithp</c> stays at
    /// zero for the whole fight. See <see cref="BossDronRules.ShieldIsDeadCode"/>. The port therefore
    /// leaves <c>UnitStats.ShitHp</c> at its zero default instead of building a dome the original never
    /// showed.</para>
    /// </remarks>
    [RequireComponent(typeof(BossDronBrain))]
    public class BossDronController : BossController
    {
        public new const string ControllerId = "UnitBossDron";
        public new const string ControllerAlias = "bossdron";

        /// <summary>
        /// <c>UnitBossDron.as:60</c> вЂ” <c>collisionTip = 0</c>. The megadrone is a floating chassis; its
        /// contact hit does not exchange momentum. See
        /// <see cref="PFE.Entities.Units.UnitController.CollisionTip"/>.
        /// </summary>
        public override bool CollisionTip => false;

        /// <summary>
        /// <c>isFly = true</c> in the constructor (<c>:55</c>) вЂ” the megadrone never lands.
        /// </summary>
        /// <remarks>
        /// <b>Without this override the boss falls.</b> <see cref="UnitController.IsFlying"/> is
        /// <c>protected virtual bool IsFlying =&gt; false</c>, and <c>ApplyGravity</c>'s <c>isFly</c> arm
        /// is what skips gravity and applies the flyer's speed cap and brake deadzone. A boss with
        /// <c>brake = 0.3</c> and no such arm sinks to the floor and stays there вЂ” the exact bug
        /// <c>FlyerController</c> shipped with, and the one <c>BossUltraController</c> documents.
        /// </remarks>
        protected override bool IsFlying => true;

        /// <summary><c>expl()</c> (<c>:101-104</c>) вЂ” <c>newPart("metal", 22)</c>.</summary>
        public const int MetalPartsOnDeath = BossDronRules.MetalPartsOnDeath;

        /// <summary>
        /// Build both mounts вЂ” the constructor half of <c>UnitBossDron</c> (<c>:61-64</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Both guards are load-bearing.</b> <c>RoomUnitSpawner</c> hands the weapon services over
        /// <i>before</i> <c>Initialize</c>, and <c>Faction</c> derives from <c>Stats</c>, so the early call
        /// must be a no-op and <c>Initialize</c> must be the one that works; a late
        /// <c>OnWeaponServicesReady</c> covers the reverse order. <c>EquipWeapon</c> is idempotent per id,
        /// so neither order double-equips.</para>
        ///
        /// <para><b>The grenade launcher never runs dry.</b> <c>(this.thWeapon as WThrow).kolAmmo =
        /// 100000</c> (<c>UnitBossDron.as:63</c>). <c>bossdron.asset</c> carries
        /// <c>grenadeCount: 100000</c>, and the seed is repeated here so a row with a stale zero
        /// cannot silently fall back to <c>WThrow</c>'s constructor default of four вЂ” which stopped
        /// the three-shot burst after four throws and stalled <c>kolth</c> in <c>TickGrenadeBurst</c>.</para>
        /// </remarks>
        void EquipBossWeapons()
        {
            if (Stats == null || !HasWeaponServices) return;

            for (int i = 0; i < BossDronBrain.WeaponIds.Length; i++)
            {
                EnemyWeaponMount mount = EquipWeapon(BossDronBrain.WeaponIds[i]);
                if (mount?.Controller is ThrownWeaponController thrown)
                {
                    thrown.SetThrowCount(BossDronRules.GrenadeThrowAmmo);
                }
            }
        }

        protected override void OnWeaponServicesReady() => EquipBossWeapons();

        /// <summary>
        /// <c>setLevel()</c> (<c>:76-99</c>) on top of the spawner's own HP scaling.
        /// </summary>
        /// <remarks>
        /// <para><b>Three terms, two of them the oracle's.</b> <c>RoomUnitSpawner</c> has already applied
        /// <c>DifficultyRules.EnemyHpMultiplier</c> вЂ” the constructor's cut (<c>Unit.as:1130-1141</c>) вЂ”
        /// and <c>UnitController.ApplySpawnLevel</c> has applied the room's level. <c>UnitBossDron</c>
        /// then multiplies <i>that</i> by 1.2 on Hard and 1.5 on Very Hard (<c>:83-91</c>), which is the
        /// boss's own buff.</para>
        ///
        /// <para><b>The grenade launcher is the only mount that grows.</b> <c>:96-97</c> scales
        /// <c>thWeapon.damage</c> and <c>damageExpl</c> by <c>(1 + level*0.07) * difficulty</c>; the rocket
        /// launcher is never touched. Scaling both вЂ” the obvious shortcut вЂ” would make the rockets level
        /// with the room, which the oracle does not do.</para>
        /// </remarks>
        public override void Initialize(UnitDefinition definition, UnitStats stats)
        {
            base.Initialize(definition, stats);

            float difficultyMultiplier = BossDronRules.DifficultyHpMultiplier(GlobalDifficulty.Value);

            if (stats != null && !Mathf.Approximately(difficultyMultiplier, 1f))
            {
                stats.MaxHp.Value *= difficultyMultiplier;
                stats.CurrentHp.Value = stats.MaxHp.Value;
            }

            EquipBossWeapons();

            float grenadeScale = BossDronRules.GrenadeDamageScale(
                Mathf.RoundToInt(LocationDifficulty), difficultyMultiplier);
            EnemyWeaponMount grenades = GetWeaponMount(BossDronBrain.WeaponGrenade);
            if (grenades?.Controller != null && !Mathf.Approximately(grenadeScale, 1f))
            {
                // `thWeapon.damageExpl *= _loc2_ * _loc3_; thWeapon.damage *= _loc2_ * _loc3_;`
                // (:96-97) вЂ” both halves of the grenade scale together.
                grenades.Controller.State.DamageScale *= grenadeScale;
                grenades.Controller.State.ExplosionDamageScale *= grenadeScale;
            }

            // `dam *= _loc3_;` (:93) вЂ” the body's own contact damage takes the difficulty term alone.
            if (!Mathf.Approximately(difficultyMultiplier, 1f))
            {
                ScaleMeleeDamage(difficultyMultiplier);
            }
        }

        /// <summary>
        /// <c>command("off"/"on")</c> (<c>:314-325</c>) вЂ” recognised, and deliberately inert.
        /// </summary>
        /// <remarks>
        /// <b><c>controlOn</c> has no reader.</b> The oracle writes it in the command handler and never
        /// consults it anywhere in <c>UnitBossDron</c>, so an authored <c>off</c> stops nothing. The verb
        /// is still accepted вЂ” a script that sends it must not be reported as an unmatched uid вЂ” but it
        /// changes no state, because inventing a freeze here would be a behaviour the original never
        /// had. Contrast <c>ThunderHeadController</c>, whose <c>vsos</c> verb <i>is</i> read.
        /// </remarks>
        public override bool Command(string verb, string value)
        {
            string trimmed = verb != null ? verb.Trim().ToLowerInvariant() : string.Empty;
            if (trimmed == "off" || trimmed == "on")
            {
                return true;
            }

            return base.Command(verb, value);
        }

        /// <summary>
        /// The death that sticks: <c>expl()</c>'s 22 debris parts and <c>dropLoot()</c>'s burst
        /// (<c>:69-74</c>, <c>:101-104</c>).
        /// </summary>
        /// <remarks>
        /// <c>Unit.die()</c> calls <c>expl()</c> at <c>Unit.as:4366</c> and <c>dropLoot()</c> after it, so
        /// the hull comes apart and <i>then</i> the loot burst plays. The gatling-style held mounts stay
        /// attached: <c>EnemyWeaponMount.SyncFromBody</c> mirrors the body's dissolve material, tint and
        /// visibility each frame, so they dissolve with the hull and disappear with it on removal.
        ///
        /// <para><b>The burst is at the body's centre, not its feet.</b> <c>newPart(id)</c> is
        /// <c>Emitter.emit(id, loc, X, Y - scY/2)</c> (<c>Unit.as:2961-2967</c>) — the same half-body
        /// offset <c>BossNecrController</c> uses.</para>
        /// </remarks>
        protected override void OnFinalDeath()
        {
            Vector2 feet = (Vector2)transform.position * TileQueryConstants.UnitToPixel;
            float scY = SpriteSizePixels.y;
            if (scY <= 0f && Definition != null)
            {
                scY = Definition.Height * TileQueryConstants.UnitToPixel;
            }
            Vector2 worldPixels = feet + new Vector2(0f, scY * 0.5f);

            for (int i = 0; i < MetalPartsOnDeath; i++)
            {
                EmitParticle("metal", worldPixels);
            }

            EmitParticle("baleblast", worldPixels);

            // `Snd.ps("bale_e")` вЂ” the same positional one-shot the alicorn's and the sentinel's deaths
            // play, and already in the port's catalog.
            Sound?.Play("bale_e", transform.position);

            base.OnFinalDeath();
        }
    }

    /// <summary>
    /// The Ultra Sentinel's controller вЂ” the Stable 88 core boss. Its behaviour is
    /// <see cref="BossUltraBrain"/>; this class owns what the brain cannot: the body's physical
    /// properties, the shield <i>pool</i>, the loadout and the death burst.
    /// </summary>
    /// <remarks>
    /// <para><b>The shield moved onto <see cref="UnitStats"/> and the old absorption override is
    /// gone.</b> This class used to intercept <c>TakeDamage</c>/<c>ApplyDamage</c> and spend a private
    /// <c>_shieldHp</c> field on the brain. That pool was invisible to everything else: the damage
    /// resolver could not see it, so the shield's 15-point armour never applied and EMP vulnerability
    /// could not be expressed; the dome overlay could not see it, so the boss looked unshielded while
    /// it was shielded; and the HUD could not see it. It now lives in <c>UnitStats.ShitHp</c>, where
    /// <c>DamageCalculator</c> spends it and hands the post-hit value back on
    /// <c>DamageOutcome.ShieldHpAfter</c> вЂ” the same move <c>AlicornController</c> made, for the same
    /// reason. <b>Both overrides are deleted rather than emptied</b>: the base class already does the
    /// right thing once the pool is where it can be seen.</para>
    ///
    /// <para><b>What that costs.</b> <c>UnitController.TakeDamage(float)</c> вЂ” the raw path, which
    /// subtracts through <c>UnitStats.Damage</c> вЂ” does not spend a shield for <i>any</i> unit in this
    /// port. The resolver calls <c>ApplyDamage(outcome)</c> (<c>DamageSystem.cs:559</c>), so in play the
    /// shield is always spent; a future caller of the raw path would bypass it. Recorded rather than
    /// papered over with a third writer of the pool.</para>
    /// </remarks>
    [RequireComponent(typeof(BossUltraBrain))]
    public class BossUltraController : BossController
    {
        public new const string ControllerId = "UnitBossUltra";
        public new const string ControllerAlias = "bossultra";

        /// <summary>
        /// <c>expl()</c> (<c>UnitBossUltra.as:151-154</c>) вЂ” <c>newPart("metal", 22)</c>. Twenty-two
        /// debris parts, emitted once, on the death that sticks.
        /// </summary>
        public const int MetalPartsOnDeath = 22;

        /// <summary>AS3 <c>shitMaxHp</c> after <c>setLevel</c> вЂ” the capacity, not the current pool.</summary>
        float _shieldMaxHp = BossUltraRules.ShieldMaxHpBase;

        /// <summary>
        /// The shield's capacity, which the brain needs in order to refill it
        /// (<c>castShit</c>: <c>shithp = shitMaxHp</c>) and to quadruple it at half HP
        /// (<c>:441</c>: <c>shitMaxHp * 4</c>).
        /// </summary>
        /// <remarks>
        /// <b>Not a constant 500.</b> <c>setLevel()</c> scales it by <c>1 + level*0.12</c> and by the
        /// difficulty (<c>:127</c>), so a level-10 room on Very Hard gives the sentinel a 1100-point
        /// shield вЂ” and its phase-two pool is 4400, not 2000.
        /// </remarks>
        public float ShieldMaxHp => _shieldMaxHp;

        /// <summary>The live pool вЂ” AS3 <c>shithp</c>, read from <see cref="UnitStats.ShitHp"/>.</summary>
        /// <remarks>
        /// <b>Overrides <see cref="UnitController.ShieldHp"/>.</b> The base property reads the very
        /// same field, so this is the same answer; declaring it an override rather than a shadow
        /// removes CS0114 and keeps one virtual slot so a caller holding a <c>UnitController</c> still
        /// sees the boss's pool.
        /// </remarks>
        public override float ShieldHp => UnitStats != null ? UnitStats.ShitHp : 0f;

        /// <summary>Write the pool. The only setter; the brain never touches the field directly.</summary>
        public void SetShieldHp(float value)
        {
            if (UnitStats == null) return;
            UnitStats.ShitHp = Mathf.Max(0f, value);
        }

        /// <summary>
        /// <c>isFly = true</c> in the constructor (<c>UnitBossUltra.as:88</c>) вЂ” the sentinel is a
        /// floating chassis for the whole fight and never lands.
        /// </summary>
        /// <remarks>
        /// <b>Without this override the boss falls.</b> <see cref="UnitController.IsFlying"/> is
        /// <c>protected virtual bool IsFlying =&gt; false</c>, and <c>ApplyGravity</c>'s <c>isFly</c> arm
        /// is what skips gravity and applies the flyer's speed cap and brake deadzone. A boss with
        /// <c>brake = 0.3</c> and no such arm sinks to the floor of the arena and stays there вЂ” the
        /// whole reposition ladder becomes meaningless. This is the exact bug <c>FlyerController</c>
        /// shipped with.
        /// </remarks>
        protected override bool IsFlying => true;

        /// <summary>
        /// <c>UnitBossUltra.setWeaponPos</c> (<c>:240-244</c>) вЂ” <c>weaponY = vis.y - 110</c>, the
        /// tallest hold point in the roster. See <see cref="WeaponHoldRule.BossUltra"/>.
        /// </summary>
        protected override WeaponHoldRule ResolveHoldRule() => WeaponHoldRule.BossUltra;

        /// <summary>
        /// The sentinel carries a real shield pool, so the dome overlay is worth building.
        /// </summary>
        /// <remarks>
        /// <para><b>The ordinary dome, not the boss one.</b> The constructor creates
        /// <c>new visShit()</c> (<c>:78</c>) вЂ” the base clip вЂ” scaled 1.7 and offset
        /// <c>y = -70</c> (<c>:82-83</c>). <c>visShit3</c> belongs to <c>UnitBossAlicorn</c> alone, so
        /// <see cref="UnitController.UsesBossShieldOverlay"/> stays <c>false</c> and the tier stays 0.</para>
        ///
        /// <para><b>Nothing draws today, and it is not this class's fault.</b> All three clips in
        /// <c>UnitShieldOverlayDefinition.asset</c> вЂ” <c>shit</c>, <c>shit2</c> and <c>shit3</c> вЂ”
        /// carry <c>frames: []</c>, so <c>UnitShieldOverlayRules.Select</c> answers <c>null</c> for
        /// every unit in the game, the alicorn included. The flag is still correct to return: it is a
        /// statement about the unit, and the moment the importer populates the clips the dome appears
        /// with no change here.</para>
        /// </remarks>
        public override bool HasSpellShieldOverlay => true;

        /// <summary>
        /// Build the mounts for all five weapons вЂ” the constructor half of <c>UnitBossUltra</c> that
        /// the port was missing, which is why the boss fought with nothing but its body.
        /// </summary>
        /// <remarks>
        /// <para><b>All five are equipped and one fires.</b> The rotation names the active slot and the
        /// brain calls <c>FireOnce</c> on that mount only; the other four still step, because AS3's
        /// child objects are all live.</para>
        ///
        /// <para><b><c>robogatp2</c> is built hidden.</b> <c>currentWeapon2.vis.visible</c> is
        /// <c>false</c> from construction (<c>:80</c>) until the phase change flips it
        /// (<c>:443-444</c>), so the boss does not appear to carry two gatlings for the first half of
        /// the fight. Setting it here rather than in the brain means the visual is right even on the
        /// ticks before the first <c>SimTick</c>.</para>
        ///
        /// <para><b>Both guards are load-bearing.</b> <c>RoomUnitSpawner</c> hands the weapon services
        /// over <i>before</i> <c>Initialize</c>, and <c>Faction</c> derives from <c>Stats</c>, so the
        /// early call must be a no-op and <c>Initialize</c> must be the one that works; a late
        /// <c>OnWeaponServicesReady</c> covers the reverse order. <c>EquipWeapon</c> is idempotent per
        /// id, so neither order double-equips.</para>
        ///
        /// <para><b>Per-slot <c>setLevel</c> scaling (<c>:113-149</c>).</b> The five slots scale
        /// asymmetrically (see <see cref="BossUltraRules.WeaponDamageScale"/>), and <c>roboplagr</c>
        /// is a thrown weapon the generic <c>tip == 0</c> rule would skip вЂ” so this class owns the
        /// scaling instead of <see cref="PFE.Entities.Enemies.EnemyController.LevelWeaponDamageScale"/>.
        /// The factor is composed by ratio against what was last stamped, which makes a second call
        /// (the early <c>OnWeaponServicesReady</c> then <c>Initialize</c>, or a re-placed unit)
        /// idempotent even though the level may only be known on the second pass.</para>
        ///
        /// <para><b>The grenade launcher never runs dry.</b> <c>(this.thWeapon as WThrow).kolAmmo =
        /// 100000</c> (<c>UnitBossUltra.as:98</c>); <c>bossultra.asset</c> carries
        /// <c>grenadeCount: 100000</c> and the seed is repeated here so a stale zero cannot fall back
        /// to <c>WThrow</c>'s default of four and break the 120-tick state-2 barrage.</para>
        /// </remarks>
        void EquipBossWeapons()
        {
            if (Stats == null || !HasWeaponServices) return;

            int level = ScalingLevel;
            float difficultyMultiplier = BossUltraRules.DifficultyHpMultiplier(GlobalDifficulty.Value);

            for (int i = 0; i < BossUltraBrain.WeaponIds.Length; i++)
            {
                EnemyWeaponMount mount = EquipWeapon(BossUltraBrain.WeaponIds[i]);
                if (mount?.Controller == null) continue;

                if (mount.Controller is ThrownWeaponController thrown)
                {
                    thrown.SetThrowCount(BossUltraRules.GrenadeThrowAmmo);
                }

                float scale = BossUltraRules.WeaponDamageScale(i, level, difficultyMultiplier);
                float previous = _weaponScaleApplied[i] > 0f ? _weaponScaleApplied[i] : 1f;
                if (Mathf.Approximately(previous, scale)) continue;

                float delta = scale / previous;
                mount.Controller.State.DamageScale *= delta;
                if (BossUltraRules.WeaponScalesExplosion(i))
                {
                    mount.Controller.State.ExplosionDamageScale *= delta;
                }

                _weaponScaleApplied[i] = scale;
            }

            GetWeaponMount(BossUltraBrain.WeaponGatlingEnhanced)?.SetHeldVisualVisible(false);
        }

        /// <summary>One stamped <c>setLevel</c> factor per slot of <see cref="BossUltraBrain.WeaponIds"/>.</summary>
        readonly float[] _weaponScaleApplied = new float[BossUltraBrain.WeaponIds.Length];

        /// <summary>
        /// AS3 <c>setLevel(param1)</c>'s level argument. <c>LocationDifficulty</c> is the room's
        /// <c>enemyLevel</c>; <see cref="PFE.Entities.Units.UnitController.SpawnLevelValue"/> is the
        /// resolved spawn level pushed before <c>SetWeaponServices</c>, so the early equip pass sees
        /// it too. Bosses are never jittered (<see cref="PFE.Systems.Combat.UnitLevelRules.LevelFor"/>),
        /// so the two agree in a real room; the fallback only covers a bare fixture.
        /// </summary>
        int ScalingLevel
        {
            get
            {
                int level = Mathf.RoundToInt(LocationDifficulty);
                if (level <= 0) level = SpawnLevelValue;
                if (level <= 0) level = UnitLevel;
                return level;
            }
        }

        /// <summary>
        /// Bosses own their weapon-level scaling per slot вЂ” see <see cref="BossUltraRules.WeaponDamageScale"/>.
        /// The generic <c>tip == 0</c> rule would level-scale <c>robogatp2</c> (which the oracle does
        /// not) and skip thrown <c>roboplagr</c> (which it does). Answered here as 1 so
        /// <c>EquipWeapon</c> stamps only the elite factor and this class applies the exact slot table.
        /// </summary>
        protected override float LevelWeaponDamageScale(WeaponDefinition def) => 1f;

        protected override void OnWeaponServicesReady() => EquipBossWeapons();

        /// <summary>
        /// <c>UnitBossUltra.setNull</c> (<c>:162-179</c>) on the port's resurrection verb: AS3
        /// <c>Unit.command("activate")</c> calls <c>setNull(true)</c> (<c>Unit.as:4787-4798</c>), and
        /// this forwards the boss's own half (rocket cooldown reset, <c>aiState = aiSpok = 0</c>, and
        /// the above-half-HP <c>usil</c>/gatling-visual reset) to <see cref="BossUltraBrain.SetNull"/>.
        /// </summary>
        public override bool Command(string verb, string value)
        {
            bool handled = base.Command(verb, value);
            if (handled && !string.IsNullOrEmpty(verb) &&
                string.Equals(verb.Trim(), "activate", StringComparison.OrdinalIgnoreCase))
            {
                (BossBrain as BossUltraBrain)?.SetNull();
            }

            return handled;
        }

        /// <summary>
        /// <c>setLevel()</c> (<c>:113-149</c>) plus the constructor's constants (<c>:71-103</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Three HP scalings compose, and two of them are not the boss's.</b>
        /// <c>RoomUnitSpawner</c> has already multiplied <c>maxHp</c> by
        /// <c>DifficultyRules.EnemyHpMultiplier</c> вЂ” the <i>constructor's</i> difficulty cut
        /// (<c>Unit.as:1130-1141</c>) вЂ” before handing the <see cref="UnitStats"/> over;
        /// <see cref="PFE.Entities.Units.UnitController.ApplySpawnLevel"/> has applied the room's level
        /// (<c>Unit.as:1605</c>); and <c>UnitBossUltra.setLevel</c> then multiplies <i>that</i> by 1.2 on
        /// Hard and 1.5 on Very Hard (<c>:116-128</c>), which is the boss's own buff. Applying all three
        /// is what makes the two files agree.</para>
        ///
        /// <para><b>The body <i>does</i> take the level term.</b> This comment used to claim the
        /// opposite on the strength of "the override never calls the base method" вЂ” but
        /// <c>UnitBossUltra.as:115</c> opens with <c>super.setLevel(param1)</c>, so the sentinel's body
        /// grows by the same 11 % per level as every other unit and its shield then grows by a further
        /// 12 % (<c>shitMaxHp *= (1 + level * 0.12) * _loc3_</c>). The port reproduces the body term by
        /// inheriting <c>ApplySpawnLevel</c>, and the shield term through
        /// <see cref="BossUltraRules.ShieldMaxHp"/> below вЂ” a level-10 room gives a body 2.1Г— and a
        /// shield 2.2Г— the level-0 numbers.</para>
        ///
        /// <para><b>The pool starts at zero.</b> AS3 declares <c>shithp = 0</c> (<c>Unit.as:134</c>) and
        /// the constructor never assigns it; the first shield arrives through <c>castShit()</c> on the
        /// first reposition, which is at least <c>aiTCh = 80</c> ticks away. Handing it a full shield at
        /// spawn would absorb the player's opening shot with a shield the oracle would not have had.</para>
        ///
        /// <para><b><c>dam *= _loc3_</c> (<c>:129</c>) scales the contact attack too.</b>
        /// <c>ScaleMeleeDamage(difficultyMultiplier)</c> composes with the base level term
        /// <c>ApplySpawnLevel</c> already applied, giving baked <c>dam</c> =
        /// <c>definition.damage * (1 + 0.07 L) * difficulty</c>. The per-slot weapon factors are
        /// stamped in <see cref="EquipBossWeapons"/>.</para>
        /// </remarks>
        public override void Initialize(UnitDefinition definition, UnitStats stats)
        {
            base.Initialize(definition, stats);

            int globalDifficulty = GlobalDifficulty.Value;
            float difficultyMultiplier = BossUltraRules.DifficultyHpMultiplier(globalDifficulty);

            _shieldMaxHp = BossUltraRules.ShieldMaxHp(ScalingLevel, difficultyMultiplier);

            if (stats != null)
            {
                stats.ShitArmor = BossUltraRules.ShieldArmor;
                stats.ShitHp = 0f;

                if (!Mathf.Approximately(difficultyMultiplier, 1f))
                {
                    stats.MaxHp.Value *= difficultyMultiplier;
                    stats.CurrentHp.Value = stats.MaxHp.Value;
                }
            }

            // `dam *= _loc3_;` (:129) вЂ” the body's contact damage takes the difficulty term, on top of
            // the level factor ApplySpawnLevel already folded in (`Unit.as:1606`).
            if (!Mathf.Approximately(difficultyMultiplier, 1f))
            {
                ScaleMeleeDamage(difficultyMultiplier);
            }

            EquipBossWeapons();
        }

        /// <summary>
        /// The phase change's shield half вЂ” <c>shithp = shitMaxHp * 4</c> (<c>UnitBossUltra.as:441</c>).
        /// </summary>
        /// <remarks>
        /// <b>An assignment, not an addition.</b> A boss entering phase two with 480 points left ends
        /// up on 2000, not 2480. The <c>t_shit = 2000</c> lockout that goes with it is the brain's
        /// (<c>BossUltraBrain.EnterEnhancedPhase</c>), because it is a timer, not a pool.
        /// </remarks>
        public void EnterEnhancedPhase()
        {
            SetShieldHp(BossUltraRules.PhaseTwoShieldHp(_shieldMaxHp));
        }

        /// <summary>
        /// The death that sticks: <c>expl()</c>'s 22 debris parts and <c>dropLoot()</c>'s burst
        /// (<c>:105-111</c> and <c>:151-154</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Both hooks, in the oracle's order.</b> <c>Unit.die()</c> calls <c>expl()</c> at
        /// <c>Unit.as:4366</c> and <c>dropLoot()</c> after it, so the hull comes apart and <i>then</i>
        /// the loot burst plays.</para>
        ///
        /// <para><b>Why this is <c>OnFinalDeath</c> and not <c>OnDeath</c>.</b> This boss has no second
        /// life вЂ” <see cref="BossBrain.TryReviveSecondLife"/> is not overridden вЂ” so the two coincide
        /// today. Hooking the final one keeps the class honest if a phase were ever added, and matches
        /// <c>BossAlicornController</c>, which genuinely needs the distinction.</para>
        ///
        /// <para><b>Both gatling sprites are hidden.</b> <c>dropLoot()</c> hides
        /// <c>currentWeapon</c> only, because in AS3 the phase-two gatling was already hidden by the
        /// swap. A boss killed <i>before</i> half HP has <c>robogatp2</c> hidden too, so the two arms
        /// never both show вЂ” but hiding both explicitly is what keeps a corpse from carrying a gun into
        /// the floor whichever arm ran.</para>
        ///
        /// <para><b>The burst is at the body's centre.</b> <c>newPart(id)</c> is
        /// <c>Emitter.emit(id, loc, X, Y - scY/2)</c> (<c>Unit.as:2961-2967</c>).</para>
        /// </remarks>
        protected override void OnFinalDeath()
        {
            Vector2 feet = (Vector2)transform.position * TileQueryConstants.UnitToPixel;
            float scY = SpriteSizePixels.y;
            if (scY <= 0f && Definition != null)
            {
                scY = Definition.Height * TileQueryConstants.UnitToPixel;
            }
            Vector2 worldPixels = feet + new Vector2(0f, scY * 0.5f);

            for (int i = 0; i < MetalPartsOnDeath; i++)
            {
                EmitParticle("metal", worldPixels);
            }

            EmitParticle("baleblast", worldPixels);

            // `Snd.ps("bale_e")` вЂ” the same positional one-shot the alicorn's death plays, and already
            // in the port's catalog.
            Sound?.Play("bale_e", transform.position);

            GetWeaponMount(BossUltraBrain.WeaponGatling)?.SetHeldVisualVisible(false);
            GetWeaponMount(BossUltraBrain.WeaponGatlingEnhanced)?.SetHeldVisualVisible(false);

            base.OnFinalDeath();
        }
    }

    /// <summary>
    /// Thunder Head's controller вЂ” the scripted colossus. Its behaviour is
    /// <see cref="ThunderHeadBrain"/>; this class owns what the brain cannot: the body's flight flag, the
    /// 29-turret swarm and the reload penalty the swarm's losses inflict.
    /// </summary>
    /// <remarks>
    /// <para><b>Why the swarm lives here and not on the brain.</b> <c>UnitThunderHead.putLoc</c> creates
    /// the turrets (<c>:160-188</c>) and <c>dieTurret</c> (<c>:219-222</c>) is called <i>by</i> each
    /// turret's own <c>expl()</c> вЂ” a call from a child back into the parent. That is controller-to-
    /// controller traffic (spawning and a shared counter), not a decision, so it sits on the controller
    /// where the spawner seam already is.</para>
    /// </remarks>
    [RequireComponent(typeof(ThunderHeadBrain))]
    public class ThunderHeadController : BossController
    {
        public new const string ControllerId = "UnitThunderHead";
        public new const string ControllerAlias = "thunderhead";

        /// <summary>
        /// <c>UnitThunderHead.as:147</c> вЂ” <c>collisionTip = 0</c>. See
        /// <see cref="PFE.Entities.Units.UnitController.CollisionTip"/>.
        /// </summary>
        public override bool CollisionTip => false;

        /// <summary>
        /// <c>isFly = true</c> in the constructor (<c>:137</c>) вЂ” the colossus floats on its track and
        /// never lands. See <c>BossDronController.IsFlying</c> for why the override is load-bearing.
        /// </summary>
        protected override bool IsFlying => true;

        /// <summary>
        /// The colossus's position is <b>assigned</b> by its track, never integrated by the motor.
        /// </summary>
        /// <remarks>
        /// <para><b>Why pinned, when AS3's constructor does not set <c>fixed = true</c>.</b> In the oracle
        /// the body moves because <c>UnitThunderHead.run()</c> is <i>overridden</i> to only rewrite the
        /// collision box (<c>UnitThunderHead.as:233-239</c>) вЂ” it never applies <c>dx</c>/<c>dy</c> вЂ” and
        /// <c>setUgolPos()</c> (<c>:241-255</c>) writes <c>X</c>/<c>Y</c> outright at the end of
        /// <c>control()</c>. In the port <c>run()</c> is the motor: on every non-fixed step
        /// <c>StepMotor</c> rewrites the transform from <c>MotorData.Px/Py</c>, walks tile collision and
        /// clamps the body to the room rectangle (<c>CheckRoomBoundaryExit</c>). All three are wrong for
        /// this boss: the track radius reaches past the room edge (<c>limX/2 + radius</c>), its 6000Г—3000
        /// box overlaps the arena's border tiles at every track position, and the brain writes the
        /// position itself вЂ” through <c>_motor.TeleportTo</c>, which keeps <c>MotorData</c> truthful вЂ”
        /// one tick <i>before</i> the motor runs (<c>EnemyBrain.TickOrder = UnitMotor - 1</c>).</para>
        ///
        /// <para><b>The same two side effects the blade accepts.</b> As with
        /// <see cref="PFE.Entities.Units.ScytheController.IsFixed"/>, a spell blast takes no displacement
        /// from it вЂ” unobservable here because <c>setUgolPos</c> overwrites the position every tick
        /// anyway. Damage is untouched. Without this override the motor overwrites the track position
        /// with the stale spawn record each step: the head stays pinned while
        /// <c>ThunderHeadBrain.SyncTurrets</c> drags the 29 bound mounts around the orbit.</para>
        /// </remarks>
        public override bool IsFixed => true;

        readonly List<ThunderTurretController> _turrets = new List<ThunderTurretController>(
            ThunderHeadRules.TurretCount);

        /// <summary>
        /// <c>reloadDiv</c> (<c>:63</c>) вЂ” <c>1</c> plus 0.1 for every turret lost.
        /// </summary>
        /// <remarks>
        /// <b>It speeds the survivors up, and the name is a trap.</b> <c>UnitThunderTurret.control</c>
        /// sets <c>reloadMult = 1 / head.reloadDiv</c> (<c>:88</c>), and <c>Weapon.as:1939</c> computes
        /// <c>t_reload = round(reload * reloadMult)</c> вЂ” so losing a turret takes a 120-tick reload to
        /// 109, not to 132. Dividing by a number above 1 makes the reload <i>shorter</i>. The swarm
        /// compensates for its losses; it is not punished for them. This was implemented the other way
        /// round first (and the doc here said "slower"), so
        /// <see cref="ThunderHeadRules.TurretReloadMult"/> carries the correction and the fixture pins
        /// 109.
        /// </remarks>
        public float ReloadDiv { get; private set; } = 1f;

        /// <summary>The bound turrets, in <c>putLoc</c>'s order. Empty until the first tick builds them.</summary>
        public IReadOnlyList<ThunderTurretController> Turrets => _turrets;

        /// <summary><c>dieTurret()</c> (<c>:219-222</c>) вЂ” one more 0.1 on the reload divisor.</summary>
        public void OnTurretDied()
        {
            ReloadDiv += ThunderHeadRules.TurretReloadDivStep;
        }

        /// <summary>
        /// <c>putLoc():160-188</c> вЂ” bind the 29 turrets to this body.
        /// </summary>
        /// <remarks>
        /// <para><b>The row order is the bind.</b> <see cref="ThunderHeadRules.Turrets"/> is the oracle's
        /// call order, and row <c>i</c> is turret <c>i</c>'s offset. Shuffling the spawns would still
        /// produce 29 turrets, all in the wrong places.</para>
        ///
        /// <para><b>The turret's <c>tr</c> becomes its weapon, not its id.</b> AS3 passes the tier as the
        /// cid (<c>:206</c>) and the class builds <c>"ttweap" + tr</c> (<c>:30</c>); the port spawns the
        /// one <c>ttur</c> row and equips the tier's weapon on the controller, because the port's unit id
        /// has no per-tier variants.</para>
        /// </remarks>
        public void BuildTurretSwarm(RoomInstance room)
        {
            if (!PFE.Core.SimAuthorityContext.IsHostPeer) return;
            if (room == null || _turrets.Count > 0) return;

            for (int i = 0; i < ThunderHeadRules.TurretCount; i++)
            {
                ThunderHeadRules.TurretBind bind = ThunderHeadRules.TurretAt(i);

                UnitController spawned = FlyerSpawner.Spawn(
                    room, ThunderHeadBrain.TurretUnitId, transform.position, Faction);

                if (spawned is ThunderTurretController turret)
                {
                    turret.Configure(this, bind, UnityEngine.Random.value);
                    _turrets.Add(turret);
                }
            }
        }

        /// <summary>
        /// <c>setLevel()</c> (<c>:257-271</c>) and the constructor's constants (<c>:134-141</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>No level term.</b> <c>UnitThunderHead.setLevel</c> never calls <c>super.setLevel</c>,
        /// so the colossus's health grows only by the difficulty multiplier вЂ” 1.1 on Hard, 1.2 on Very
        /// Hard вЂ” and not at all with the room's level. That is the opposite of the other two bosses and
        /// is the oracle's text.</para>
        ///
        /// <para><b>The drone budget is difficulty-driven too</b> (<c>:261-269</c>): 5/15 normally, 3/18 on
        /// Hard, 1/21 on Very Hard. A lower starting budget with a higher ceiling means the harder
        /// difficulties send <i>more</i> drones over the fight.</para>
        /// </remarks>
        public override void Initialize(UnitDefinition definition, UnitStats stats)
        {
            base.Initialize(definition, stats);

            int difficulty = GlobalDifficulty.Value;
            float multiplier = ThunderHeadRules.DifficultyHpMultiplier(difficulty);

            if (stats != null && !Mathf.Approximately(multiplier, 1f))
            {
                stats.MaxHp.Value *= multiplier;
                stats.CurrentHp.Value = stats.MaxHp.Value;
            }

            // `dexter = 0` (:140) is DATA, not code вЂ” `dexterity: 0` on thunderhead.asset вЂ” because the
            // port models the same field: `UnitDefinition.dexterity` reaches
            // `EvasionState.CannotEvade` (`Dexterity <= 0`), which is AS3's `this.dexter <= 0 ||` short
            // circuit at `Unit.as:4072`. It was left at the importer default of 1, i.e. the colossus
            // was dodging.
            //
            // `mat = 10` (:141) has no port equivalent and is recorded rather than invented: AS3's `mat`
            // is the bullet's IMPACT CLASS вЂ” `udarBullet` returns 1 / 10 / 12 by it (`Unit.as:4096-4104`)
            // and `mat == 10` also emits the `pole2` hit flash вЂ” not a stat. The port's hit resolution
            // is not built on that return code, so a field holding 10 would be a number nothing reads.
            //
            // The four `vulner` writes (:142-145) are split. `necro = 0.8` is representable and lives on
            // the asset; `bale`/`astro`/`friend` are not вЂ” VulnerabilityData has no slot for them, for
            // the reason its own remarks give (AS3's `<vulner>` reader cannot reach slots 15/17/18 and
            // `D_FRIEND` is out of range), and GetVulnerability answers 1 for all three. Same gap, same
            // wording, as EliteEnemyRules.VulnerabilityMultiplier, which also has to name balefire and
            // astral as unreachable rather than silently ignore them.

            if (BossBrain is ThunderHeadBrain brain)
            {
                brain.SetEmitTuning(
                    ThunderHeadRules.EmitBudgetFor(difficulty),
                    ThunderHeadRules.MaxEmitFor(difficulty));
            }
        }

        /// <summary>
        /// <c>command()</c> (<c>:441-456</c>) вЂ” <c>vsos</c> is the one verb with a reader.
        /// </summary>
        /// <remarks>
        /// <b><c>off</c>/<c>on</c> are accepted and inert.</b> <c>controlOn</c> is written by the handler
        /// and read nowhere, exactly as on the megadrone. <c>vsos</c> sets <c>vsosOn</c>, which
        /// <c>control()</c> reads every tick (<c>:290-293</c>) вЂ” that one is real, and it is the boss's
        /// scripted "the field is on now" cue.
        /// </remarks>
        public override bool Command(string verb, string value)
        {
            string trimmed = verb != null ? verb.Trim().ToLowerInvariant() : string.Empty;

            if (trimmed == "vsos")
            {
                if (BossBrain is ThunderHeadBrain brain) brain.EnableVsos();
                return true;
            }

            if (trimmed == "off" || trimmed == "on")
            {
                return true;
            }

            return base.Command(verb, value);
        }
    }

    /// <summary>
    /// One of Thunder Head's 29 bound turrets вЂ” AS3 <c>UnitThunderTurret</c>
    /// (<c>fe/unit/UnitThunderTurret.as</c>).
    /// </summary>
    /// <remarks>
    /// <para><b>Driven by the head, not by a brain of its own.</b> The oracle's turret has a
    /// <c>control()</c> (<c>:71-102</c>) that reads <c>head.isAtt</c>, <c>head.reloadDiv</c> and
    /// <c>head.sost</c>, and a <c>run()</c> (<c>:50-62</c>) that assigns its position from the head's.
    /// Both are calls <i>into</i> the head's state, so the head's brain ticks them вЂ” one loop over a
    /// list, instead of 29 <c>MonoBehaviour</c> brains each reaching back up.</para>
    ///
    /// <para><b><c>fixed = true</c> is <see cref="UnitController.IsFixed"/>, not a flyer.</b> AS3 sets
    /// <c>fixed</c> in the constructor (<c>:32</c>), not in the <c>&lt;move&gt;</c> node вЂ” the turret's
    /// authored row is a bare <c>&lt;move/&gt;</c> вЂ” which is why <c>ttur.asset</c> correctly carries
    /// <c>isFixed: 0</c> and the flag is overridden here instead. <c>UnitDefinition.isFixed</c>'s own
    /// remarks name <c>UnitThunderTurret</c> as one of the subclasses that flips it from behaviour
    /// code, and <c>UnitController.IsFixed</c> is virtual for exactly this.</para>
    ///
    /// <para><b>It is a correctness gate before it is a performance one.</b> The motor's
    /// <c>SyncUnityPosition</c> writes the transform from <c>MotorData.Px/Py</c> every non-fixed step,
    /// and <see cref="SyncToHead"/> writes the transform from the head's position. Without the gate the
    /// two fight and the motor wins вЂ” every turret would snap back to its spawn pixel one physics step
    /// after the head moved it, so all 29 would sit in a pile at the spawn point. Skipping
    /// <c>MoveWithCollision</c>, <c>CheckRoomBoundaryExit</c> and the ladder probe for 29 bodies is the
    /// side benefit.</para>
    /// </remarks>
    public class ThunderTurretController : EnemyController, PFE.Entities.Units.IReplicatedUnitExtras
    {
        public const string ControllerId = "UnitThunderTurret";
        public const string ControllerAlias = "ttur";

        byte _replicatedEvents;
        int _lastReplicatedShots;
        byte _lastMirroredEvents;
        bool _mirroredEventsInitialized;

        ThunderHeadController _head;
        Vector2 _as3Position;
        string _weaponId;
        int _tier;
        int _waitTicks;
        bool _mega;

        /// <summary><c>UnitThunderHead.as:211</c> вЂ” <c>korp.rotation = quarterTurns * 90</c>.</summary>
        int _quarterTurns;

        /// <summary>The body animator the quarter-turn rotation is applied to, if the view built one.</summary>
        UnitAnimator _animator;

        /// <summary>The body renderer, cached for the mega pole's sorting layer/order.</summary>
        SpriteRenderer _bodyRenderer;

        /// <summary>The mega-only pole indicator, created on the first <see cref="Mega"/>.</summary>
        Transform _megaPole;

        float _bodyRotationDegrees;

        /// <summary><c>mega()</c> вЂ” <c>invulner = true</c> and <c>hp *= 10</c> (<c>:44-48</c>).</summary>
        public bool IsMega => _mega;

        /// <summary>The weapon tier, 1..6 вЂ” AS3 <c>tr</c>, which builds <c>"ttweap" + tr</c>.</summary>
        public int WeaponTier => _tier;

        /// <summary><c>quarterTurns</c> from this turret's bind row вЂ” 0 upright, 2 upside-down.</summary>
        public int QuarterTurns => _quarterTurns;

        /// <summary>The z rotation written to the body visual, in Unity degrees.</summary>
        public float BodyRotationDegrees => _bodyRotationDegrees;

        /// <summary>The node the quarter-turn rotation is applied to, or null when the view has none.</summary>
        public Transform BodyVisual => _animator != null ? _animator.transform
            : (_bodyRenderer != null ? _bodyRenderer.transform : null);

        /// <summary>Whether the mega pole indicator is on screen вЂ” AS3 <c>vis.osn.pole.visible</c>.</summary>
        public bool IsMegaPoleVisible => _megaPole != null && _megaPole.gameObject.activeSelf;

        /// <summary>The turret's position in AS3 room-local pixels, written by <see cref="SyncToHead"/>.</summary>
        public Vector2 As3Position => _as3Position;

        /// <summary>Ticks left before this turret may fire вЂ” AS3 <c>t_wait</c>.</summary>
        public int WaitTicks => _waitTicks;

        /// <summary>
        /// <c>fixed = true</c> (<c>:32</c>) вЂ” the turret never falls and never drifts, and the motor
        /// never overwrites the position <see cref="SyncToHead"/> wrote.
        /// </summary>
        public override bool IsFixed => true;

        /// <summary>
        /// <c>isFly</c> is <b>not</b> authored for the turret вЂ” <c>fixed</c> is what keeps it in
        /// place вЂ” but the flyer arm is kept anyway, for one reason that <c>fixed</c> does not cover:
        /// <see cref="PFE.Entities.Enemies.Archetypes.Alicorn.AlicornTelekinesis"/> skips a
        /// <c>IsFlyingUnit</c> target, and a telekinetic that latched onto a turret the motor then
        /// refuses to move would sit holding an action on a body that cannot budge. "Ungrabbable" is
        /// the same answer <c>fixed</c> gives, so the two flags agree.
        /// </summary>
        protected override bool IsFlying => true;

        /// <summary><c>invulner = true</c> for a <c>mega()</c> turret (<c>:46</c>).</summary>
        public override bool IsInvulnerable => _mega || base.IsInvulnerable;

        /// <summary>
        /// <c>createTurret</c>'s per-turret half (<c>:204-217</c>): the tier, the flags and the opening
        /// stagger.
        /// </summary>
        /// <param name="head">The body this turret is bound to.</param>
        /// <param name="bind">Its row from <see cref="ThunderHeadRules.Turrets"/>.</param>
        /// <param name="waitRoll">One <c>Math.random()</c> for <c>t_wait = round(random*100)</c>.</param>
        public void Configure(ThunderHeadController head, ThunderHeadRules.TurretBind bind, float waitRoll)
        {
            _head = head;
            _tier = bind.Tier;
            _quarterTurns = bind.QuarterTurns;
            _weaponId = "ttweap" + bind.Tier;
            _waitTicks = ThunderHeadRules.TurretWaitTicks(waitRoll);

            // `vis.osn.korp.rotation = param4 * 90` (UnitThunderHead.as:211). AS3 writes it once,
            // in createTurret, right after the unit is built; the port's equivalent moment is this
            // one, because Configure is the only place the bind row exists.
            ApplyBodyOrientation();

            // `setLevel` (:90-100) runs before `mega()` would multiply by 10 in AS3's own order вЂ”
            // `createTurret` calls `mega()` after the unit is constructed, and `setLevel` is called by
            // the location when it places the unit. Applying the difficulty term first and the Г—10
            // second keeps a mega turret at 10 Г— (4000 Г— difficulty) instead of 10 Г— 4000 then Г— 1.5.
            ApplyDifficultyHp();

            if (bind.Mega)
            {
                Mega();
            }

            // `currentWeapon = new Weapon(this, "ttweap" + tr)` (:30). Equipped here rather than in
            // `Initialize` because the tier only exists once the head has read the row.
            EquipWeapon(_weaponId);
        }

        /// <summary>
        /// <c>setLevel</c> (<c>:90-100</c>) вЂ” Г—1.5 on Hard, Г—2 on Very Hard, nothing on Normal.
        /// </summary>
        /// <remarks>
        /// Read from <see cref="GlobalDifficulty"/> rather than threaded in from the head, because the
        /// oracle reads <c>World.w.game.globalDif</c> directly and the turret's spawn is a runtime event
        /// that has no placement to carry a level. Same reasoning as
        /// <c>ThunderHeadController.Initialize</c>.
        /// </remarks>
        void ApplyDifficultyHp()
        {
            float multiplier = ThunderHeadRules.TurretDifficultyHpMultiplier(GlobalDifficulty.Value);
            if (Mathf.Approximately(multiplier, 1f)) return;

            UnitStats stats = this.UnitStats;
            if (stats == null) return;

            stats.MaxHp.Value *= multiplier;
            stats.CurrentHp.Value = stats.MaxHp.Value;
        }

        /// <summary>
        /// Apply this row's <c>korp.rotation</c> to the body visual вЂ” <c>UnitThunderHead.as:211</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>Why the whole Visual and not a torso child.</b> The imported <c>visualTTurret</c>
        /// is one 90x90 sprite (<c>Art/Units/Visuals/visualTTurret/f001.png</c>), not the oracle's
        /// <c>osn.korp</c> sub-clip. Rotating the container that holds the body is the same transform
        /// about the same registration point, and it is the only handle the port's view has.</para>
        ///
        /// <para><b>The 12 underside turrets depend on this.</b> Half of <c>putLoc</c>'s table is
        /// authored <c>quarterTurns = 2</c>; without the write they all draw upright, which reads as
        /// "the bottom of the boss has a row of normal turrets on it".</para>
        ///
        /// <para><b>The root scale is reset here, and that is the second half of the fix.</b>
        /// <c>UnitThunderTurret</c> never writes <c>vis.scaleX</c>; the port's root flip comes from
        /// <c>UnitController.ApplyFacingToTransform</c>. A negative spawn facing would mirror the
        /// sprite, so the one moment the class knows its own art is this one.</para>
        /// </remarks>
        void ApplyBodyOrientation()
        {
            if (_bodyRenderer == null) _bodyRenderer = GetComponentInChildren<SpriteRenderer>(true);
            if (_animator == null) _animator = GetComponentInChildren<UnitAnimator>(true);

            if (transform.localScale.x < 0f)
            {
                transform.localScale = new Vector3(1f, 1f, transform.localScale.z);
            }

            _bodyRotationDegrees = ThunderHeadRules.TurretBodyRotationDegrees(_quarterTurns);
            if (_animator != null)
            {
                _animator.SetVisualRotationDegrees(_bodyRotationDegrees);
            }
        }

        /// <summary>
        /// Undo the base step's art mirror after it runs.
        /// </summary>
        /// <remarks>
        /// <b>Only the motor-less path reaches this.</b> A spawned turret normally has a
        /// <see cref="TilePhysicsController"/>, which owns its own facing and never calls
        /// <c>UnitController.ApplyFacingToTransform</c>; <see cref="SetFacing"/> keeps that motor at
        /// +1. With <c>PfeDebugSettings.UnitMotor</c> off, <c>StepUnit</c>/<c>Move</c> runs instead and
        /// writes <c>localScale.x = _facingDirection</c> every step, so the override restores the art
        /// in the same tick вЂ” before anything draws вЂ” while leaving <see cref="UnitController.FacingDirection"/>
        /// truthful for the weapon.
        /// </remarks>
        protected override void StepUnit()
        {
            base.StepUnit();

            if (transform.localScale.x < 0f)
            {
                transform.localScale = new Vector3(1f, 1f, transform.localScale.z);
            }
        }

        /// <summary>
        /// <c>storona = celDX &gt; 0 ? 1 : -1</c> (<c>UnitThunderTurret.as:80</c>) вЂ” the side is used
        /// by <c>setCel</c>'s quarter-width lead and by the weapon's rigid aim formula, but
        /// <b><c>UnitThunderTurret</c> never flips its own art</b>.
        /// </summary>
        /// <remarks>
        /// <para><b>Why this override exists.</b> The base <see cref="UnitController.SetFacing"/>
        /// writes <c>localScale.x</c>, and that mirrors the body sprite. The old <c>TickTurret</c>
        /// called it every tick, so a turret facing left had its whole 90 px disc flipped вЂ” including
        /// the underside ones whose torso the quarter-turn rotation had just been applied to.</para>
        ///
        /// <para><b>What still reads the value.</b> <c>EnemyWeaponMount</c> copies
        /// <c>OwnerFacingSign</c> from <see cref="UnitController.FacingDirection"/> every tick, and
        /// <c>RangedWeaponController</c>'s rigid arm aims with <c>atan2(dy, |dx| * storona)</c>
        /// (<c>Weapon.as:1080</c>). So the facing half has to stay truthful or the barrel points the
        /// wrong way on one side; only the <i>art</i> write is undone, and on a motored unit it is
        /// undone by holding the motor's own facing at +1.</para>
        /// </remarks>
        public override void SetFacing(int direction)
        {
            // Base first: it writes `_facingDirection` вЂ” which the weapon's rigid aim reads вЂ” and,
            // on a spawned unit, hands the side to the motor.
            base.SetFacing(direction);

            // Then undo the ART half. The oracle's turret never mirrors; the motor's step 8 rewrites
            // `localScale.x` from its own facing every frame, so the only durable answer is to keep
            // the motor at +1 while the unit's facing stays whatever the target needs.
            TilePhysicsController motor = GetComponent<TilePhysicsController>();
            if (motor != null)
            {
                motor.SetFacingDirection(1);
            }
            else if (transform.localScale.x < 0f)
            {
                transform.localScale = new Vector3(1f, 1f, transform.localScale.z);
            }
        }

        /// <summary><c>mega()</c> вЂ” ten times the health and total invulnerability.</summary>
        void Mega()
        {
            _mega = true;

            // `vis.osn.pole.visible = true;` (:44-45).
            ShowMegaPole();

            UnitStats stats = this.UnitStats;
            if (stats == null) return;

            stats.MaxHp.Value *= 10f;
            stats.CurrentHp.Value = stats.MaxHp.Value;
        }

        /// <summary>
        /// Raise the mega pole вЂ” AS3 <c>vis.osn.pole.visible = true</c> (<c>:44</c>).
        /// </summary>
        /// <remarks>
        /// <b>The imported art does not contain <c>pole</c>.</b> <c>visualTTurret</c> was exported as
        /// the single <c>f001</c> body cell; the oracle's <c>pole</c> child (a striped mast) has no
        /// sprite under <c>Art/Units/Visuals</c> and no bake of its own. Rather than leave the mega
        /// state invisible, this draws a stand-in mast generated at runtime, parented to the UNIT ROOT
        /// rather than the rotated body so it keeps pointing up exactly as the oracle's un-rotated
        /// sibling does. Tint and size are the only invented values; the visibility rule вЂ” mega only,
        /// hidden on death вЂ” is the oracle's.
        /// </remarks>
        void ShowMegaPole()
        {
            if (_megaPole != null)
            {
                _megaPole.gameObject.SetActive(true);
                SyncMegaPoleSorting();
                return;
            }

            var poleObject = new GameObject("megaPole");
            poleObject.transform.SetParent(transform, false);

            // The turret sprite is drawn at AS3's 3Г— scale (the row's `osn.scaleX = scaleY = 3`,
            // baked into the exported pixels-per-unit), so the mast must sit near the top of the
            // DRAWN height, not the 90 px collision height, or it is buried inside the disc.
            float visualHeightPixels = SpriteSizePixels.y;
            if (_bodyRenderer != null && _bodyRenderer.sprite != null)
            {
                visualHeightPixels = _bodyRenderer.sprite.bounds.size.y
                                     * TileQueryConstants.UnitToPixel;
            }

            poleObject.transform.localPosition = WorldCoordinates.PixelToUnity(
                new Vector2(0f, Mathf.Max(0f, visualHeightPixels * MegaPoleHeightFraction)));
            poleObject.transform.localScale = new Vector3(
                MegaPoleVisualScale, MegaPoleVisualScale, 1f);

            var renderer = poleObject.AddComponent<SpriteRenderer>();
            renderer.sprite = MegaPoleSprite;
            renderer.color = MegaPoleTint;

            _megaPole = poleObject.transform;
            SyncMegaPoleSorting();
        }

        /// <summary>Keep the stand-in mast on the body's sorting layer and two steps in front of it.</summary>
        void SyncMegaPoleSorting()
        {
            if (_megaPole == null) return;

            var renderer = _megaPole.GetComponent<SpriteRenderer>();
            if (renderer == null) return;

            if (_bodyRenderer != null)
            {
                renderer.sortingLayerName = _bodyRenderer.sortingLayerName;
                renderer.sortingOrder = _bodyRenderer.sortingOrder + 2;
            }
        }

        /// <summary>How far up the DRAWN body the stand-in mast starts, as a fraction of its height.</summary>
        const float MegaPoleHeightFraction = 0.85f;

        /// <summary>AS3's `osn` is scaled 3Г—, so the mast is too (`UnitThunderHead.as:15-20`).</summary>
        const float MegaPoleVisualScale = 3f;

        /// <summary>The stand-in mast's tint вЂ” a warm warning red, deliberately unlike any body art.</summary>
        static readonly Color MegaPoleTint = new Color(1f, 0.35f, 0.28f, 1f);

        static Sprite _megaPoleSprite;

        /// <summary>
        /// A generated 3x28 px striped mast, created once per session.
        /// </summary>
        /// <remarks>
        /// Same reason as the method that uses it: no exported <c>pole</c> art exists to load. A
        /// procedural sprite keeps the indicator honest вЂ” it is visibly a stand-in, not a
        /// half-remembered approximation of an asset someone might later find.
        /// </remarks>
        static Sprite MegaPoleSprite
        {
            get
            {
                if (_megaPoleSprite != null) return _megaPoleSprite;

                const int width = 3;
                const int height = 28;

                var texture = new Texture2D(width, height, TextureFormat.RGBA32, false)
                {
                    name = "ttur_mega_pole",
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp,
                    hideFlags = HideFlags.HideAndDontSave,
                };

                var pixels = new Color32[width * height];
                for (int y = 0; y < height; y++)
                {
                    Color32 band = (y / 5) % 2 == 0
                        ? new Color32(255, 236, 214, 255)
                        : new Color32(255, 96, 72, 255);
                    for (int x = 0; x < width; x++) pixels[y * width + x] = band;
                }

                texture.SetPixels32(pixels);
                texture.Apply();

                _megaPoleSprite = Sprite.Create(
                    texture, new Rect(0f, 0f, width, height), new Vector2(0.5f, 0f), 100f);
                _megaPoleSprite.name = "ttur_mega_pole";
                _megaPoleSprite.hideFlags = HideFlags.HideAndDontSave;
                return _megaPoleSprite;
            }
        }

        /// <summary>
        /// <c>run()</c> (<c>:50-62</c>) вЂ” assign the position from the head plus the bind offset.
        /// </summary>
        /// <param name="worldPosition">The pre-converted Unity position, computed by the head's brain.</param>
        /// <param name="as3Position">The same point in AS3 room-local pixels, for the arena gate.</param>
        public void SyncToHead(Vector3 worldPosition, Vector2 as3Position)
        {
            _as3Position = as3Position;
            SetVelocityPixelsPerFrame(Vector2.zero);
            transform.position = new Vector3(
                worldPosition.x, worldPosition.y, transform.position.z);
        }

        /// <summary>
        /// <c>control()</c> (<c>:71-102</c>) вЂ” the fire gate.
        /// </summary>
        /// <remarks>
        /// <para><b>Five gates, and each one is in the oracle.</b> The head must be alive
        /// (<c>head.sost &gt; 1</c>), the head must be attacking (<c>head.isAtt</c>), the turret must be
        /// 200 px inside the room, its <c>t_wait</c> stagger must have expired, and its weapon must be
        /// ready to fire again. The last one is <b>not</b> a gate this class implements: the mount's own
        /// controller owns the magazine, the <c>rapid</c> cadence and the reload, exactly as
        /// <c>Weapon.attack()</c> does, and all this class does is feed it
        /// <c>reloadMult = 1/head.reloadDiv</c> вЂ” see <see cref="RangedWeaponController.ReloadMultOverride"/>.
        /// </para>
        ///
        /// <para><b><c>head.attTur = 15</c> is not modelled.</b> The turret writes it on every shot
        /// (<c>:85</c>) and the head decrements it every tick (<c>:333</c>), and nothing anywhere reads
        /// it. A field with a writer and no reader is a decoy, not a mechanic.</para>
        /// </remarks>
        public void TickTurret(
            bool headAttacking, UnitController player, float roomWidthPixels, float roomHeightPixels,
            float dt)
        {
            if (!PFE.Core.SimAuthorityContext.IsHostPeer) return;

            // The mount is advanced here because this turret has no brain of its own, and a mount whose
            // `Tick` never runs consumes `FireOnce` and produces nothing вЂ” the shot would be set and
            // silently dropped. `EnemyBrain.TickWeapons` does exactly this line for every armed brain.
            TickWeaponMounts(dt);

            if (_head == null || player == null) return;
            if (!IsAlive || !_head.IsAlive) return;

            // `if(sost > 1 || this.head.sost > 1) return;` (:67-70). `sost > 1` is the oracle's
            // "dying or incapacitated" state, and the two halves are the port's `!IsAlive` (above) and
            // `IsStunned` (here). The stun half only became reachable when `ttur.asset` was given
            // `isMechanical: 1` вЂ” AS3 authors `robot='1'` on the row, which is what makes the turret
            // the one thing an EMP/spark hit can knock out (`UnitStatusMath.CanReceiveElectricalStun`).
            // Without this line the flag would grant immunity to nothing and the stun would tick down
            // while the turret kept firing.
            //
            // It sits BEFORE the `t_wait` decrement on purpose: AS3 returns above `--this.t_wait`, so a
            // stunned turret's opening stagger freezes rather than expiring while it is out.
            if (IsStunned) return;

            if (!headAttacking) return;
            if (!ThunderHeadRules.TurretInArena(_as3Position, roomWidthPixels, roomHeightPixels)) return;

            if (_waitTicks > 0)
            {
                _waitTicks--;
                return;
            }

            EnemyWeaponMount mount = GetWeaponMount(_weaponId);
            if (mount == null) return;

            // `setCel(World.w.gg); storona = celDX > 0 ? 1 : -1;` (:79-80). `setCel` is
            // `Unit.as:4707-4708` вЂ” the target's torso plus a quarter-width lead, NOT its transform
            // origin (which is its feet, `Unit.as:1875`: `Y2 = Y`). Aiming at the feet is the
            // reported "the turrets shoot the floor", and the same fix already lives in
            // `TurretTrapModule.Tick`.
            Vector2 target = EnemySensors.GetUnitAimWorld(player);
            SetWeaponAimPoint(target);
            SetFacing(target.x > transform.position.x ? 1 : -1);

            // `currentWeapon.reloadMult = 1 / this.head.reloadDiv;` (:88) вЂ” set every tick, inside the
            // same gate as the shot, so a reload that starts this tick already carries the head's
            // current value. `Weapon.as:1939` then computes `t_reload = round(reload * reloadMult)`,
            // which is why the survivors reload FASTER as the swarm dies (see
            // ThunderHeadRules.TurretReloadMult for the sign).
            //
            // The mount's own controller owns the magazine, the `rapid` cadence and the reload вЂ” this
            // is a multiplier into that machine, not a second timer. A cooldown here as well would
            // gate every shot twice and made `ttweap1` fire once per 120 ticks instead of a 30-round
            // belt at `rapid` 3.
            if (mount.Controller is RangedWeaponController ranged)
            {
                ranged.ReloadMultOverride = ThunderHeadRules.TurretReloadMult(_head.ReloadDiv);
            }

            mount.FireOnce();
        }

        /// <summary>
        /// <c>expl()</c> (<c>:104-108</c>) вЂ” the head's reload penalty and the debris.
        /// </summary>
        /// <remarks>
        /// <b>The call goes to the head, not to a shared static.</b> <c>reloadDiv</c> is the head's field,
        /// and a turret that outlived its head (a room teardown ordering) must not resurrect it вЂ” the
        /// <c>?.</c> is the whole guard. This is <c>OnDeath</c> and not <c>OnFinalDeath</c> because the
        /// turret is an <see cref="EnemyController"/>: a turret has no second life, so the two coincide
        /// for it and the base class it derives from only declares the first.
        /// </remarks>
        protected override void OnDeath()
        {
            if (IsReplicatedMirror || !PFE.Core.SimAuthorityContext.IsHostPeer) return;

            if (!string.IsNullOrEmpty(_weaponId))
            {
                GetWeaponMount(_weaponId)?.SetHeldVisualVisible(false);
            }

            // The mast is not part of the body renderer, so the ordinary visibility path cannot take
            // it down; `remVisual()` removes every child display object, this is that.
            if (_megaPole != null)
            {
                _megaPole.gameObject.SetActive(false);
            }

            _head?.OnTurretDied();

            // `expl()` (:102-108): `newPart("metal",4); newPart("expl");` вЂ” debris, then the blast. Both
            // at the turret's own position, which is the head's plus its bind offset.
            Vector2 worldPixels =
                (Vector2)transform.position * PFE.Systems.Map.TileQuery.TileQueryConstants.UnitToPixel;
            for (int i = 0; i < ThunderHeadRules.TurretMetalPartsOnDeath; i++)
            {
                EmitParticle("metal", worldPixels);
            }

            EmitParticle("expl", worldPixels);

            base.OnDeath();
        }

        // в”Ђв”Ђ IReplicatedUnitExtras (ROBOT-10) в”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђв”Ђ

        public void StampReplicatedExtras(ref PFE.Sim.State.SimUnitState state)
        {
            if (_mega) state.RobotAux |= PFE.Sim.State.SimUnitState.RobotAuxMega;
            state.RobotState = (byte)Mathf.Clamp(_quarterTurns, 0, 255);
            state.RobotLamp = (byte)Mathf.Clamp(_tier, 0, 255);
            state.RobotAngle = PFE.Sim.State.SimUnitState.EncodeRobotAngleDegrees(_bodyRotationDegrees);

            EnemyWeaponMount mount = string.IsNullOrEmpty(_weaponId) ? null : GetWeaponMount(_weaponId);
            int shots = mount != null ? mount.ShotsFired : 0;
            if (shots > _lastReplicatedShots)
            {
                _replicatedEvents ^= PFE.Sim.State.SimUnitState.RobotEventMuzzle;
            }
            _lastReplicatedShots = shots;
            state.RobotEvents = _replicatedEvents;
        }

        public void ApplyReplicatedExtras(in PFE.Sim.State.SimUnitState state)
        {
            if (_animator == null) _animator = GetComponentInChildren<UnitAnimator>(true);
            if (_bodyRenderer == null) _bodyRenderer = GetComponentInChildren<SpriteRenderer>(true);

            byte changed = _mirroredEventsInitialized
                ? (byte)(state.RobotEvents ^ _lastMirroredEvents)
                : (byte)0;
            _mirroredEventsInitialized = true;
            _lastMirroredEvents = state.RobotEvents;

            int quarterTurns = state.RobotState;
            _quarterTurns = quarterTurns;
            // Re-assert on every mirrored record: ApplyMirroredState writes the host facing sign into
            // localScale.x, and the Thunder turret never flips its own art (UnitThunderTurret.as:80).
            ApplyBodyOrientation();

            bool mega = (state.RobotAux & PFE.Sim.State.SimUnitState.RobotAuxMega) != 0;
            if (mega && !_mega)
            {
                _mega = true;
                ShowMegaPole();
            }
            else if (!mega && _mega)
            {
                _mega = false;
                if (_megaPole != null) _megaPole.gameObject.SetActive(false);
            }

            int tier = state.RobotLamp;
            if (tier > 0 && string.IsNullOrEmpty(_weaponId))
            {
                _tier = tier;
                _weaponId = "ttweap" + tier;
                EquipWeapon(_weaponId);
            }

            if ((changed & PFE.Sim.State.SimUnitState.RobotEventMuzzle) != 0) PlayMirroredMuzzleCue();
            if ((changed & PFE.Sim.State.SimUnitState.RobotEventHit) != 0)
            {
                Vector2 centre = (Vector2)transform.position * PFE.Systems.Map.TileQuery.TileQueryConstants.UnitToPixel
                    + new Vector2(0f, SpriteSizePixels.y * 0.5f);
                EmitParticle("iskr_bul", centre);
                Sound?.Play("hit_metal", transform.position);
            }
        }

        public void ApplyMirroredDeath()
        {
            if (!string.IsNullOrEmpty(_weaponId))
            {
                GetWeaponMount(_weaponId)?.SetHeldVisualVisible(false);
            }
            if (_megaPole != null) _megaPole.gameObject.SetActive(false);

            Vector2 worldPixels =
                (Vector2)transform.position * PFE.Systems.Map.TileQuery.TileQueryConstants.UnitToPixel;
            for (int i = 0; i < ThunderHeadRules.TurretMetalPartsOnDeath; i++)
            {
                EmitParticle("metal", worldPixels);
            }
            EmitParticle("expl", worldPixels);
        }

        void PlayMirroredMuzzleCue()
        {
            EnemyWeaponMount mount = string.IsNullOrEmpty(_weaponId) ? null : GetWeaponMount(_weaponId);
            string flare = mount != null && mount.Definition != null ? mount.Definition.muzzleFlareId : null;
            if (string.IsNullOrEmpty(flare)) return;

            Vector2 centre = (Vector2)transform.position * PFE.Systems.Map.TileQuery.TileQueryConstants.UnitToPixel
                + new Vector2(0f, SpriteSizePixels.y * 0.5f);
            EmitParticle(flare, centre);
        }
    }
}
