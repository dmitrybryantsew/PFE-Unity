using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using VContainer;
using PFE.Entities.Weapons;
using PFE.Entities.Units;
using PFE.Systems.Combat;
using PFE.Core.Pooling;
using PFE.Data.Definitions;
using Cysharp.Threading.Tasks;
using System.Collections;

namespace PFE.Tests.PlayMode.Combat
{
    /// <summary>
    /// Integration tests for Projectile and IDamageable system.
    /// Tests that projectiles correctly detect and damage IDamageable entities.
    ///
    /// Test coverage:
    /// - Projectile collision with IDamageable entities
    /// - Damage application through IDamageable interface
    /// - Non-damageable collision handling
    /// - Multiple projectile hits
    /// </summary>
    public class ProjectileDamageableIntegrationTests
    {
        private GameObject _projectileObj;
        private Projectile _projectile;
        private GameObject _unitObj;
        private UnitController _unitController;
        private UnitStats _unitStats;
        private GameObject _nonDamageableObj;

        [SetUp]
        public void Setup()
        {
            // Create a GameObject with Projectile for testing
            _projectileObj = new GameObject("TestProjectile");
            _projectileObj.AddComponent<Rigidbody2D>();
            _projectileObj.AddComponent<BoxCollider2D>(); // Collider for collision detection
            _projectile = _projectileObj.AddComponent<Projectile>();

            // Create a GameObject with UnitController (damageable target)
            _unitObj = new GameObject("TestUnit");
            _unitObj.AddComponent<Rigidbody2D>();
            var unitCollider = _unitObj.AddComponent<BoxCollider2D>();
            unitCollider.isTrigger = false; // Solid collider

            _unitController = _unitObj.AddComponent<UnitController>();
            _unitStats = new UnitStats(100f, 50f);

            // Use reflection to set the protected _unitStats field
            var field = typeof(UnitController).GetField("_unitStats",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            field.SetValue(_unitController, _unitStats);

            // Create a non-damageable GameObject (e.g., a wall)
            _nonDamageableObj = new GameObject("TestWall");
            _nonDamageableObj.AddComponent<Rigidbody2D>();
            var wallCollider = _nonDamageableObj.AddComponent<BoxCollider2D>();
            wallCollider.isTrigger = false;
        }

        [TearDown]
        public void TearDown()
        {
            if (_projectileObj != null) Object.DestroyImmediate(_projectileObj);
            if (_unitObj != null) Object.DestroyImmediate(_unitObj);
            if (_nonDamageableObj != null) Object.DestroyImmediate(_nonDamageableObj);
        }

        // === Projectile-Unit Collision Tests ===

        [UnityTest]
        public System.Collections.IEnumerator Projectile_CanDetectIDamageableOnCollision()
        {
            // Arrange
            float damage = 25f;
            float speed = 10f;
            Vector2 direction = Vector2.right;

            _projectile.Initialize(damage, speed, direction);
            float initialHealth = _unitController.CurrentHealth;

            // Act - Simulate collision by calling OnTriggerEnter2D directly
            var collider = _unitObj.GetComponent<Collider2D>();
            _projectile.SendMessage("OnTriggerEnter2D", collider);

            yield return null;

            // Assert
            Assert.Less(_unitController.CurrentHealth, initialHealth,
                "Projectile should reduce unit's health on collision");
        }

        [UnityTest]
        public System.Collections.IEnumerator Projectile_AppliesCorrectDamageAmount()
        {
            // Arrange
            float damage = 30f;
            float speed = 10f;
            Vector2 direction = Vector2.right;
            float expectedHealth = 70f; // 100 - 30

            _projectile.Initialize(damage, speed, direction);

            // Act
            var collider = _unitObj.GetComponent<Collider2D>();
            _projectile.SendMessage("OnTriggerEnter2D", collider);

            yield return null;

            // Assert
            Assert.AreEqual(expectedHealth, _unitController.CurrentHealth, 0.01f,
                "Projectile should apply exact damage amount to unit");
        }

        [UnityTest]
        public System.Collections.IEnumerator Projectile_CanKillUnitWithLethalDamage()
        {
            // Arrange
            float damage = 150f; // Lethal damage
            float speed = 10f;
            Vector2 direction = Vector2.right;

            _projectile.Initialize(damage, speed, direction);

            // Act
            var collider = _unitObj.GetComponent<Collider2D>();
            _projectile.SendMessage("OnTriggerEnter2D", collider);

            yield return null;

            // Assert
            Assert.IsFalse(_unitController.IsAlive,
                "Projectile should be able to kill unit with lethal damage");
            Assert.AreEqual(0f, _unitController.CurrentHealth, 0.01f,
                "Unit's health should be 0 after lethal damage");
        }

        [UnityTest]
        public System.Collections.IEnumerator Projectile_DoesNotDamageDeadUnits()
        {
            // Arrange
            float damage = 25f;
            float speed = 10f;
            Vector2 direction = Vector2.right;

            // Kill the unit first
            _unitController.TakeDamage(100f);
            float healthAfterDeath = _unitController.CurrentHealth;

            _projectile.Initialize(damage, speed, direction);

            // Act
            var collider = _unitObj.GetComponent<Collider2D>();
            _projectile.SendMessage("OnTriggerEnter2D", collider);

            yield return null;

            // Assert
            Assert.AreEqual(healthAfterDeath, _unitController.CurrentHealth, 0.01f,
                "Projectile should not damage dead units");
        }

        // === Non-Damageable Collision Tests ===

        [UnityTest]
        public System.Collections.IEnumerator Projectile_CollidesWithNonDamageable_NoHealthChange()
        {
            // Arrange
            float damage = 25f;
            float speed = 10f;
            Vector2 direction = Vector2.right;
            float initialHealth = _unitController.CurrentHealth;

            _projectile.Initialize(damage, speed, direction);

            // Act - Hit a wall instead
            var collider = _nonDamageableObj.GetComponent<Collider2D>();
            _projectile.SendMessage("OnTriggerEnter2D", collider);

            yield return null;

            // Assert - Unit's health should not change
            Assert.AreEqual(initialHealth, _unitController.CurrentHealth, 0.01f,
                "Hitting non-damageable object should not affect unit's health");
        }

        [UnityTest]
        public System.Collections.IEnumerator Projectile_CollidesWithTrigger_IgnoresCollision()
        {
            // Arrange
            GameObject triggerObj = new GameObject("Trigger");
            var triggerCollider = triggerObj.AddComponent<BoxCollider2D>();
            triggerCollider.isTrigger = true; // This is a trigger

            float damage = 25f;
            float speed = 10f;
            Vector2 direction = Vector2.right;
            float initialHealth = _unitController.CurrentHealth;

            _projectile.Initialize(damage, speed, direction);

            // Act
            _projectile.SendMessage("OnTriggerEnter2D", triggerCollider);

            yield return null;

            // Assert - Should not damage (triggers are ignored)
            Assert.AreEqual(initialHealth, _unitController.CurrentHealth, 0.01f,
                "Projectile should ignore trigger colliders");

            Object.DestroyImmediate(triggerObj);
        }

        // === Multiple Projectile Tests ===

        [UnityTest]
        public System.Collections.IEnumerator MultipleProjectiles_CanDamageSameUnit()
        {
            // Arrange
            float damagePerProjectile = 20f;
            float speed = 10f;
            Vector2 direction = Vector2.right;
            float expectedHealth = 40f; // 100 - 20 - 20 - 20

            // Act - Fire 3 projectiles
            for (int i = 0; i < 3; i++)
            {
                var projObj = new GameObject($"Projectile{i}");
                projObj.AddComponent<Rigidbody2D>();
                var proj = projObj.AddComponent<Projectile>();
                proj.Initialize(damagePerProjectile, speed, direction);

                var collider = _unitObj.GetComponent<Collider2D>();
                proj.SendMessage("OnTriggerEnter2D", collider);

                Object.DestroyImmediate(projObj);
            }

            yield return null;

            // Assert
            Assert.AreEqual(expectedHealth, _unitController.CurrentHealth, 0.01f,
                "Multiple projectiles should each apply damage to the same unit");
        }

        // === Interface Independence Tests ===

        [UnityTest]
        public System.Collections.IEnumerator IDamageable_WorksWithDifferentImplementations()
        {
            // Arrange - Create a custom damageable object
            GameObject customObj = new GameObject("CustomDamageable");
            customObj.AddComponent<BoxCollider2D>(); // Add required collider
            var customDamageable = customObj.AddComponent<CustomDamageableObject>();

            float damage = 30f;
            float speed = 10f;
            Vector2 direction = Vector2.right;

            _projectile.Initialize(damage, speed, direction);

            // Act
            var collider = customObj.GetComponent<Collider2D>();
            _projectile.SendMessage("OnTriggerEnter2D", collider);

            yield return null;

            // Assert - Custom damageable should have received damage
            Assert.AreEqual(1, customDamageable.TakeDamageCallCount,
                "Projectile should work with any IDamageable implementation");
            Assert.AreEqual(damage, customDamageable.LastDamageAmount, 0.01f,
                "Projectile should pass correct damage amount");

            Object.DestroyImmediate(customObj);
        }

        // === Helper Classes ===

        /// <summary>
        /// Test helper class that implements IDamageable for testing interface independence.
        /// </summary>
        private class CustomDamageableObject : MonoBehaviour, IDamageable
        {
            public int TakeDamageCallCount { get; private set; }
            public float LastDamageAmount { get; private set; }
            private float _health = 100f;

            public void TakeDamage(float damage)
            {
                TakeDamageCallCount++;
                LastDamageAmount = damage;
                _health = Mathf.Max(0, _health - damage);
            }

            /// <summary>
            /// The resolved-outcome path. Records what it was asked to apply so tests can assert the
            /// resolver's decision reached the target unchanged.
            /// </summary>
            public bool ApplyDamage(in DamageOutcome outcome)
            {
                ApplyDamageCallCount++;
                LastHpDamage = outcome.HpDamage;
                LastArmourIntegrityDamage = outcome.ArmourIntegrityDamage;
                _health = Mathf.Max(0, _health - outcome.HpDamage);
                return outcome.ArmourBroke;
            }

            public int ApplyDamageCallCount { get; private set; }
            public float LastHpDamage { get; private set; }
            public float LastArmourIntegrityDamage { get; private set; }

            public ArmourState Armour => ArmourState.None;

            /// <summary>
            /// AS3's baseline for a unit with no <c>&lt;vulner&gt;</c> element — not the identity, because
            /// the two differ in the <c>emp</c> slot (<c>Unit.as:583-590</c>).
            /// </summary>
            public VulnerabilityData Vulnerabilities => VulnerabilityData.Neutral;

            /// <summary>No natural resistance — AS3's own default for a unit that declares no
            /// <c>skin</c>.</summary>
            public float SkinResistance => 0f;

            /// <summary>AS3's own evasion field defaults (dexter 1, dodge 0) — the baseline, not
            /// "cannot evade", which is what a zero dexterity would mean.</summary>
            public EvasionState Evasion => EvasionState.Default;

            /// <summary>AS3's field default — an ordinary movable body, not an immovable one.</summary>
            public float Knocked => 1f;

            /// <summary>AS3's field default for <c>massa</c> — already the post-<c>/50</c> value.</summary>
            public float Mass => 1f;

            /// <summary>The knockback gate is open, so a landed hit is expected to produce an impulse.</summary>
            public bool IsInvulnerable => false;

            /// <summary>AS3's <c>doop</c> field default (<c>Unit.as:436</c>) — a living target, so the
            /// stealth crit is not suppressed. Answering <c>true</c> here would silently disable it.</summary>
            public bool IsNonLiving => false;

            /// <summary>AS3 <c>this.stay</c> — grounded, so the <c>D_SPARK</c> rule does not halve.</summary>
            public bool IsGrounded => true;

            /// <summary>AS3 <c>this.inWater</c>.</summary>
            public bool IsInWater => false;

            /// <summary>AS3 <c>this.allVulnerMult</c> — the identity, AS3's field default.</summary>
            public float AllVulnerabilityMultiplier => 1f;

            /// <summary>AS3 <c>Pers.armorVulner</c>; a bare prop has no <c>Pers</c>, so 1.</summary>
            public float ArmourVulnerability => 1f;

            /// <summary>AS3 <c>this.shithp</c> — <c>0</c>, the oracle's own field default: no shield.</summary>
            public float ShieldHp => 0f;

            /// <summary>AS3 <c>this.shitArmor</c> — inert, because <see cref="ShieldHp"/> is 0.</summary>
            public float ShieldArmor => 0f;

            /// <summary>No creature family — a bare damageable has no AS3 <c>opt</c>.</summary>
            public UnitFamily Family => UnitFamily.None;

            /// <summary>The last impulse handed in, so a test can assert the resolver produced one.</summary>
            public Vector2 ApplyKnockbackImpulse { get; private set; }

            public int ApplyKnockbackCallCount { get; private set; }

            public void ApplyKnockback(Vector2 impulse)
            {
                ApplyKnockbackCallCount++;
                ApplyKnockbackImpulse = impulse;
            }

            public float CurrentHealth => _health;
            public float MaxHealth => 100f;
            public bool IsAlive => _health > 0;

            /// <summary>No corpse state on a double; see <see cref="IDamageable.CanBeHit"/>.</summary>
            public bool CanBeHit => IsAlive;
        }
    }
}
