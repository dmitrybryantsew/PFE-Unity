using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Systems.Map;
using PFE.Systems.Weapons;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// Controller for the whole beast family (AS3 <c>fe/unit/UnitMonstrik.as</c>,
    /// <c>UnitHellhound.as</c>, <c>UnitSlime.as</c>).
    ///
    /// <para><b>One controller, three bodies — the kind decides.</b> Every beast id routes here and
    /// <see cref="BeastBrain.Kind"/> (resolved from the unit id by
    /// <see cref="UnitArchetypeRules.BeastKindFor"/>) picks the behaviour: the hound's leap and howl,
    /// the slime's ceiling hang and momentum-free contact, the critter's punch. The slime's
    /// <c>collisionTip = 0</c> (<c>UnitSlime.as:65</c>) is answered by the id-keyed
    /// <see cref="PFE.Sim.Combat.Math.UnitCollisionImpulseMath.DisablesContactExchange"/>, not by a
    /// controller override.</para>
    ///
    /// <para><b>Three members exist only for the slime</b> — <see cref="Pinned"/>,
    /// <see cref="SpitMount"/> and the <see cref="ApplyPlacement"/> override — and each is the port of
    /// one fact the other two bodies do not have: AS3's <c>fixed</c> flag, the unit's own
    /// <c>currentWeapon</c>, and the constructor's <c>tr</c> mine digit. They live on the controller
    /// rather than on the brain because all three are state the engine reads (the tile integrator, the
    /// mount's tick) or state that arrives through the spawn seam.</para>
    /// </summary>
    [RequireComponent(typeof(BeastBrain))]
    public class BeastController : EnemyController
    {
        public const string ControllerId = "UnitMonstrik";
        public const string ControllerAlias = "monstrik";

        public new BeastBrain Brain => _brain as BeastBrain;

        /// <summary>
        /// AS3 <c>UnitSlime.fixed</c> — set by <c>putLoc</c> for the ceiling form and for a mine
        /// (<c>UnitSlime.as:85</c>, <c>:96</c>) and cleared when the ceiling above disappears
        /// (<c>:210</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>Why this is the whole fix for "ceiling slimes fall".</b> <c>fixed</c> in AS3 is not
        /// a velocity clamp: it gates gravity, the collision response and the position write itself.
        /// <see cref="PFE.Systems.Physics.TilePhysicsController"/> ports exactly that gate off
        /// <see cref="PFE.Entities.Units.UnitController.IsFixed"/>, so before this property existed the
        /// ceiling form was decided by <see cref="BeastBrain.IsCeilingHanging"/> — which the brain then
        /// only used for aim and attack gating — and the body fell to the floor on the first frame,
        /// spitting acid from ground level.</para>
        ///
        /// <para><b>Written by the brain, not by the placement.</b> The oracle's flag is recomputed
        /// from tiles (<c>getAbsTile(X, Y - 50).phis</c>), so the only thing that knows the answer is
        /// the thing that can probe — see <see cref="BeastBrain.ResolveSlimePlacement"/>.</para>
        /// </remarks>
        public bool Pinned { get; set; }

        /// <summary>
        /// <see cref="Pinned"/> OR the definition's own <c>fix</c> — a slime placed on a
        /// <c>&lt;obj fix='1'/&gt;</c> node is pinned by the placement as well, and the two must not
        /// cancel each other.
        /// </summary>
        public override bool IsFixed => Pinned || base.IsFixed;

        /// <summary>
        /// The slime's spit weapon — AS3 <c>UnitSlime</c>'s <c>currentWeapon</c>, which is
        /// <c>Weapon.create(this, param1.weap)</c> for <c>slime</c> (acid / cryo) and
        /// <c>pinkslime</c> (the pink variant).
        /// </summary>
        /// <remarks>
        /// <para><b>The weapon is the behaviour, not decoration.</b> A ceiling slime's damage is a
        /// <i>falling projectile</i> with <c>grav='1'</c> that leaves an acid decal where it lands;
        /// the old port dealt instant damage at the player's position and left no acid at all, which is
        /// why the ceiling form read as a hitscan turret instead of a trap. Nothing in the projectile
        /// is special-cased here — the row already carries the gravity, the splash and the
        /// <c>tipdam</c>.</para>
        ///
        /// <para><b>Null is a legitimate state.</b> A rig with no projectile factory (a bare test
        /// spawn) or a slime row with no <c>&lt;w&gt;</c> entry leaves this null and the brain's
        /// <c>SpitAcid</c> returns without firing — the same shape as every other archetype's
        /// "no services, no weapon".</para>
        /// </remarks>
        public EnemyWeaponMount SpitMount { get; private set; }

        /// <summary>
        /// The scorpion's <c>WPunch</c> — AS3 <c>UnitMonstrik</c> builds
        /// <c>currentWeapon = new WPunch(this, "scorppunch" | "scorp2punch" | "scorp3punch")</c>
        /// (<c>UnitMonstrik.as:45-65</c>). Null for every non-scorpion and for a rig with no weapon
        /// services or no weapon asset.
        /// </summary>
        [LocalOnly]
        public EnemyWeaponMount PunchMount { get; private set; }

        /// <summary>
        /// The AS3 weapon id a scorpion's <c>WPunch</c> is constructed with (<c>UnitMonstrik.as:49</c>,
        /// <c>:56</c>, <c>:63</c>). Pure and static so it is testable offline.
        /// </summary>
        public static string ScorpionPunchWeaponId(string unitId)
        {
            switch (unitId)
            {
                case "scorp1": return "scorppunch";
                case "scorp2": return "scorp2punch";
                case "scorp3": return "scorp3punch";
                default:       return null;
            }
        }

        protected override void Awake()
        {
            base.Awake();
            if (_brain == null)
            {
                _brain = GetComponent<BeastBrain>();
            }
        }

        /// <summary>
        /// Equip the spit weapon once the definition is known.
        ///
        /// <para><b>Order matters twice here.</b> The definition arrives in
        /// <see cref="EnemyController.Initialize"/>, and that call also runs
        /// <c>_brain.OnDefinitionAssigned()</c>, which is what resolves <see cref="BeastBrain.Kind"/> —
        /// so <c>base.Initialize</c> has to run first or the kind is still the serialized default and
        /// every beast looks like a critter. The services, conversely, normally arrive <i>before</i>
        /// Initialize (<c>RoomUnitSpawner</c>), so the guard below is what keeps a service-less rig from
        /// building an unarmed mount that <see cref="EnemyController.EquipWeapon"/>'s id idempotence
        /// would then refuse to replace.</para>
        /// </summary>
        public override void Initialize(UnitDefinition definition, UnitStats stats)
        {
            base.Initialize(definition, stats);
            EnsureSpitWeapon();
            EnsurePunchWeapon();
        }

        /// <summary>
        /// The late-services arm of <see cref="EnsureSpitWeapon"/> — a spawner built by a test, or a
        /// container that arrived after the first room, hands the factory over after
        /// <c>Initialize</c>.
        /// </summary>
        protected override void OnWeaponServicesReady()
        {
            EnsureSpitWeapon();
            EnsurePunchWeapon();
        }

        protected override void OnDeath()
        {
            if (Brain != null && Brain.IsMineSlime)
            {
                SetVisible(true);
            }

            base.OnDeath();
        }

        /// <summary>
        /// Mount the definition's first weapon as <see cref="SpitMount"/>, if this is a slime.
        /// </summary>
        /// <remarks>
        /// <para><b>Index 0, not a roll.</b> <c>UnitSlime</c> has no <c>getXmlWeapon</c> call and no
        /// difficulty ladder: it takes <c>param1.weap</c> — the row's single weapon — verbatim
        /// (<c>UnitSlime.as:66-70</c>). Every slime row authors exactly one entry at
        /// <c>chance='1'</c>, so a roll would be a lottery with one ticket.</para>
        ///
        /// <para><b>The held visual is deliberately left alone.</b> These rows carry no
        /// <c>visualOverrideId</c>, so the mount's <c>vis</c> child holds a null sprite and draws
        /// nothing. Deactivating it would be worse than useless: the mount publishes the projectile's
        /// barrel tip from that node (<c>EnemyWeaponMount.MuzzleWorldPosition</c>), so hiding the
        /// sprite would move the spawn point of every acid droplet.</para>
        /// </remarks>
        protected void EnsureSpitWeapon()
        {
            if (SpitMount != null) return;
            if (Brain == null || Brain.Kind != BeastKind.Slime) return;
            if (Stats == null || !HasWeaponServices) return;

            UnitDefinition def = Definition;
            if (def == null || def.weapons == null || def.weapons.Length == 0) return;

            string weaponId = def.weapons[0].weaponId;
            if (string.IsNullOrEmpty(weaponId)) return;

            SpitMount = EquipWeapon(weaponId);
        }

        /// <summary>
        /// Mount the scorpion's <c>WPunch</c> when this unit is <c>scorp1</c>/<c>scorp2</c>/<c>scorp3</c>.
        /// The weapon id comes from the unit id via <see cref="ScorpionPunchWeaponId"/>; a non-scorpion,
        /// a rig without weapon services, or a missing asset leaves <see cref="PunchMount"/> null and
        /// <see cref="TryFireScorpionPunch"/> returns false so the brain falls back to contact damage.
        /// </summary>
        public void EnsurePunchWeapon()
        {
            if (PunchMount != null) return;
            if (Stats == null || !HasWeaponServices) return;

            UnitDefinition def = Definition;
            if (def == null) return;

            string weaponId = ScorpionPunchWeaponId(def.id);
            if (string.IsNullOrEmpty(weaponId)) return;

            PunchMount = EquipWeapon(weaponId);
        }

        /// <summary>
        /// Fire the scorpion's <c>WPunch</c> at a world-space aim point — AS3
        /// <c>currentWeapon.attack()</c> in the <c>aiState == 3</c> punch arm
        /// (<c>UnitMonstrik.as:500-508</c>). Returns <c>false</c> when no punch mount is armed (a
        /// unit-less test rig or missing weapon asset).
        /// </summary>
        public bool TryFireScorpionPunch(Vector2 aimTargetWorld)
        {
            EnsurePunchWeapon();
            EnemyWeaponMount mount = PunchMount;
            if (mount == null || !mount.IsArmed) return false;

            mount.SetAimTarget(aimTargetWorld);
            mount.FireOnce();
            return true;
        }

        /// <summary>
        /// Read the placement's slime facts, after the base has applied facing and the rest.
        /// </summary>
        /// <remarks>
        /// <para><b>The mine bit is a placement fact, so this is the only seam that can carry it.</b>
        /// <c>UnitSlime.as:32-36</c> reads <c>tr &gt;= 10</c> from the constructor's parameter and then
        /// subtracts 10 before picking the variant — so <c>tr='12'</c> and <c>tr='2'</c> both compose to
        /// the same <c>pinkslime</c> id and the id cannot answer "is this one a mine". The value is
        /// extracted where it is already being consumed (the same <c>ResolveSpawnId</c> pass that draws
        /// from the shared spawn RNG) and carried on <see cref="UnitInstance.isMine"/>.</para>
        /// </remarks>
        public override void ApplyPlacement(UnitInstance placement)
        {
            base.ApplyPlacement(placement);

            if (Brain != null && Brain.Kind == BeastKind.Slime)
            {
                Brain.ApplySlimePlacement(placement != null && placement.isMine);
            }
        }
    }
}
