using System.Reflection;
using NUnit.Framework;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Units;
using PFE.Entities.Weapons;
using PFE.Sim.Units;
using PFE.Systems.Combat;
using PFE.Systems.Map.Rendering;
using PFE.Systems.Weapons;
using UnityEngine;
using Object = UnityEngine.Object;

namespace PFE.Tests.Editor.Combat
{
    /// <summary>
    /// Pins the held-weapon dissolve binding: an <see cref="EnemyWeaponMount"/> must mirror its owner
    /// body's dissolve material, tint and visibility the way <see cref="TurretPartPresenter"/> mirrors
    /// the turret parts, and must keep a dropped weapon hidden.
    /// </summary>
    [TestFixture]
    public sealed class EnemyWeaponMountDissolveTests
    {
        private sealed class TestUnit : UnitController
        {
            protected override bool DropsLootOnDeath => false;
        }

        private sealed class StubProjectileFactory : IProjectileFactory
        {
            public Projectile Create(WeaponDefinition weapon, Vector3 position, Vector2 direction,
                                     float? penetrationOverride = null,
                                     float explRadiusMultiplier = 1f,
                                     Vector2? distExplTarget = null,
                                     bool fromWall = false,
                                     int lifetimeFramesOverride = 0) => null;

            public Projectile Create(Projectile prefab, Vector3 position, Quaternion rotation,
                                     float damage, float speed, Vector2 direction,
                                     float gravityScale = 0f) => null;

            public void Prewarm() { }
        }

        private GameObject _root;
        private TestUnit _unit;
        private SpriteRenderer _body;
        private UnitDefinition _unitDefinition;
        private UnitStats _stats;
        private WeaponDefinition _weaponDefinition;

        [SetUp]
        public void SetUp()
        {
            SimAuthorityContext.Reset();

            _root = new GameObject("EnemyWeaponMountTestUnit");
            _root.AddComponent<Rigidbody2D>();
            _root.AddComponent<BoxCollider2D>();

            var visual = new GameObject("Visual");
            visual.transform.SetParent(_root.transform, false);
            _body = visual.AddComponent<SpriteRenderer>();
            _body.color = Color.white;
            Material presenterMaterial = SpritePresenterMaterial.Get();
            if (presenterMaterial != null)
            {
                _body.sharedMaterial = presenterMaterial;
            }

            _unit = _root.AddComponent<TestUnit>();
            _unitDefinition = ScriptableObject.CreateInstance<UnitDefinition>();
            _unitDefinition.id = "test_mount_unit";
            _unitDefinition.width = 2f;
            _unitDefinition.height = 2f;
            _unitDefinition.bloodType = BloodType.Red;
            _unitDefinition.leavesCorpse = true;
            _stats = new UnitStats(100f, 0f);
            _unit.SetVisualRenderer(_body);
            _unit.Initialize(_unitDefinition, _stats);

            _weaponDefinition = ScriptableObject.CreateInstance<WeaponDefinition>();
            _weaponDefinition.weaponId = "test_mount_gun";
            _weaponDefinition.weaponType = WeaponType.Guns;
            _weaponDefinition.baseDamage = 10f;
            _weaponDefinition.rapid = 10f;
            _weaponDefinition.magazineSize = 30;
        }

        [TearDown]
        public void TearDown()
        {
            if (_root != null) Object.DestroyImmediate(_root);
            if (_unitDefinition != null) Object.DestroyImmediate(_unitDefinition);
            if (_weaponDefinition != null) Object.DestroyImmediate(_weaponDefinition);
            SimAuthorityContext.Reset();
        }

        private EnemyWeaponMount AttachMount(Transform parent)
        {
            var mountObject = new GameObject("WeaponMount");
            mountObject.transform.SetParent(parent, false);
            var mount = mountObject.AddComponent<EnemyWeaponMount>();
            mount.Initialize(_weaponDefinition, FactionType.Robot, new StubProjectileFactory());
            return mount;
        }

        private static SpriteRenderer HeldRenderer(EnemyWeaponMount mount)
        {
            Transform vis = mount.transform.Find("vis");
            Assert.That(vis, Is.Not.Null, "BuildHeldWeaponVisual must create the vis child");
            return vis.GetComponent<SpriteRenderer>();
        }

        [Test]
        public void SyncFromBody_MirrorsBodyDissolveMaterialAndColor()
        {
            EnemyWeaponMount mount = AttachMount(_root.transform);
            SpriteRenderer held = HeldRenderer(mount);

            Assert.That(held.sharedMaterial, Is.SameAs(_body.sharedMaterial),
                "the held weapon must start on the body's shared presenter material");

            Shader shader = Shader.Find("Sprites/Default");
            Assert.That(shader, Is.Not.Null);
            var dissolveLike = new Material(shader);
            try
            {
                var faded = new Color(0.8f, 0.4f, 0.2f, 0.35f);
                _body.sharedMaterial = dissolveLike;
                _body.color = faded;
                mount.SyncFromBody();

                Assert.That(held.sharedMaterial, Is.SameAs(dissolveLike),
                    "the held weapon must share the body's dissolve material");
                Assert.That(held.color, Is.EqualTo(faded),
                    "the held weapon must follow the body's tint and fallback alpha fade");
            }
            finally
            {
                Object.DestroyImmediate(dissolveLike);
            }
        }

        [Test]
        public void SyncFromBody_HidesHeldWeapon_WhenBodyRendererIsDisabled_AndRestoresIt()
        {
            EnemyWeaponMount mount = AttachMount(_root.transform);
            SpriteRenderer held = HeldRenderer(mount);

            _body.enabled = false;
            mount.SyncFromBody();
            Assert.That(held.enabled, Is.False,
                "a disabled body renderer must hide the held weapon too");

            _body.enabled = true;
            mount.SyncFromBody();
            Assert.That(held.enabled, Is.True,
                "re-enabling the body renderer must restore the held weapon");
        }

        [Test]
        public void SyncFromBody_HidesHeldWeapon_WhenOwnerIsCorpseRemoved()
        {
            EnemyWeaponMount mount = AttachMount(_root.transform);
            SpriteRenderer held = HeldRenderer(mount);

            _unit.TakeDamage(100f, DamageType.Plasma);
            for (int i = 0; i < CorpseDamageMath.DissolveFrames && !_unit.IsCorpseRemoved; i++)
            {
                _unit.TickCorpse();
            }

            Assert.That(_unit.IsCorpseRemoved, Is.True, "precondition: dissolve finished and removed the body");
            _body.enabled = true;

            mount.SyncFromBody();

            Assert.That(held.enabled, Is.False,
                "a removed corpse must not leave the held weapon floating in the room");
        }

        [Test]
        public void SetHeldVisualVisibleFalse_KeepsDroppedWeaponHidden_EvenWhenBodyIsVisible()
        {
            EnemyWeaponMount mount = AttachMount(_root.transform);
            SpriteRenderer held = HeldRenderer(mount);

            mount.SetHeldVisualVisible(false);
            Assert.That(held.enabled, Is.False);
            Assert.That(held.gameObject.activeSelf, Is.False,
                "the dropped weapon's vis child is deactivated");

            _body.enabled = true;
            mount.SyncFromBody();
            Assert.That(held.enabled, Is.False,
                "a dropped weapon must stay hidden even while the body is still visible");
            Assert.That(held.gameObject.activeSelf, Is.False);

            mount.SetHeldVisualVisible(true);
            Assert.That(held.gameObject.activeSelf, Is.True);
            Assert.That(held.enabled, Is.True,
                "re-showing the weapon must restore it alongside the visible body");
        }

        [Test]
        public void SyncFromBody_WithoutBodyRenderer_FallsBackToRequestedVisibility()
        {
            var bareMount = new GameObject("BareWeaponMount");
            try
            {
                var mount = bareMount.AddComponent<EnemyWeaponMount>();
                mount.Initialize(_weaponDefinition, FactionType.Robot, new StubProjectileFactory());
                SpriteRenderer held = HeldRenderer(mount);

                Assert.That(held.enabled, Is.True,
                    "with no body renderer the held weapon keeps its requested visible state");

                Material presenterMaterial = SpritePresenterMaterial.Get();
                if (presenterMaterial != null)
                {
                    Assert.That(held.sharedMaterial, Is.SameAs(presenterMaterial));
                }

                mount.SetHeldVisualVisible(false);
                mount.SyncFromBody();
                Assert.That(held.enabled, Is.False,
                    "even without a body renderer, SetHeldVisualVisible(false) must hide it");
            }
            finally
            {
                Object.DestroyImmediate(bareMount);
            }
        }
    }

    /// <summary>
    /// Pins that the griffin's arm mirrors the body's shared material alongside its tint, so the limb
    /// dissolves with the body instead of staying opaque over it.
    /// </summary>
    [TestFixture]
    public sealed class GriffinArmRigDissolveTests
    {
        private GameObject _root;
        private SpriteRenderer _body;
        private GriffinArmRig _rig;
        private Texture2D _texture;
        private Sprite _armSprite;

        [SetUp]
        public void SetUp()
        {
            _root = new GameObject("GriffinArmRigTestUnit");

            var visual = new GameObject("Visual");
            visual.transform.SetParent(_root.transform, false);
            _body = visual.AddComponent<SpriteRenderer>();
            var animator = visual.AddComponent<UnitAnimator>();
            animator.Initialize(null, _body);

            var owner = _root.AddComponent<UnitController>();

            _texture = new Texture2D(8, 8);
            _armSprite = Sprite.Create(_texture, new Rect(0f, 0f, 8f, 8f), new Vector2(4f, 4f));
            _rig = GriffinArmRig.Attach(owner, _armSprite, 0);
        }

        [TearDown]
        public void TearDown()
        {
            if (_root != null) Object.DestroyImmediate(_root);
            if (_armSprite != null) Object.DestroyImmediate(_armSprite);
            if (_texture != null) Object.DestroyImmediate(_texture);
        }

        [Test]
        public void SyncBodyTint_MirrorsBodySharedMaterialAndColor()
        {
            Assert.That(_rig, Is.Not.Null, "precondition: Attach must build the arm rig");
            Transform art = _rig.transform.Find("Art");
            Assert.That(art, Is.Not.Null, "the arm rig must build its Art child");
            var armRenderer = art.GetComponent<SpriteRenderer>();
            Assert.That(armRenderer, Is.Not.Null);

            Shader shader = Shader.Find("Sprites/Default");
            Assert.That(shader, Is.Not.Null);
            var dissolveLike = new Material(shader);
            try
            {
                var faded = new Color(0.6f, 0.3f, 0.9f, 0.4f);
                _body.sharedMaterial = dissolveLike;
                _body.color = faded;

                MethodInfo sync = typeof(GriffinArmRig).GetMethod(
                    "SyncBodyTint", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.That(sync, Is.Not.Null, "GriffinArmRig.SyncBodyTint must exist");
                sync.Invoke(_rig, null);

                Assert.That(armRenderer.sharedMaterial, Is.SameAs(dissolveLike),
                    "the arm must share the body's dissolve material");
                Assert.That(armRenderer.color, Is.EqualTo(faded),
                    "the arm must follow the body's tint");
            }
            finally
            {
                Object.DestroyImmediate(dissolveLike);
            }
        }
    }

    /// <summary>
    /// Pins that a unit torn down mid-dissolve destroys its per-body <c>HideAndDontSave</c> material
    /// instead of leaking it.
    /// </summary>
    [TestFixture]
    public sealed class UnitControllerDissolveMaterialCleanupTests
    {
        private sealed class TestUnit : UnitController
        {
            protected override bool DropsLootOnDeath => false;
        }

        private static readonly FieldInfo DesintegrMaterialField = typeof(UnitController).GetField(
            "_desintegrMaterial", BindingFlags.Instance | BindingFlags.NonPublic);

        private GameObject _root;
        private TestUnit _unit;
        private SpriteRenderer _body;
        private UnitDefinition _definition;

        [SetUp]
        public void SetUp()
        {
            SimAuthorityContext.Reset();

            _root = new GameObject("DissolveCleanupTestUnit");
            _root.AddComponent<Rigidbody2D>();
            _root.AddComponent<BoxCollider2D>();

            var visual = new GameObject("Visual");
            visual.transform.SetParent(_root.transform, false);
            _body = visual.AddComponent<SpriteRenderer>();
            _body.color = Color.white;

            _unit = _root.AddComponent<TestUnit>();
            _definition = ScriptableObject.CreateInstance<UnitDefinition>();
            _definition.id = "test_dissolve_cleanup";
            _definition.bloodType = BloodType.Red;
            _definition.leavesCorpse = true;
            _unit.SetVisualRenderer(_body);
            _unit.Initialize(_definition, new UnitStats(100f, 0f));
        }

        [TearDown]
        public void TearDown()
        {
            if (_root != null) Object.DestroyImmediate(_root);
            if (_definition != null) Object.DestroyImmediate(_definition);
            SimAuthorityContext.Reset();
        }

        [Test]
        public void OnDestroy_DestroysPerBodyDissolveMaterial()
        {
            Assert.That(DesintegrMaterialField, Is.Not.Null);

            _unit.TakeDamage(100f, DamageType.Plasma);
            Assert.That(_unit.IsDissolvingCorpse, Is.True, "precondition: plasma death started a dissolve");

            var material = (Material)DesintegrMaterialField.GetValue(_unit);
            if (material == null)
            {
                // A headless host may lack the dissolve shader; inject one so the cleanup path is
                // still exercised instead of passing vacuously.
                Shader shader = Shader.Find("Sprites/Default");
                Assert.That(shader, Is.Not.Null);
                material = new Material(shader);
                DesintegrMaterialField.SetValue(_unit, material);
                _body.sharedMaterial = material;
            }

            Assert.That(material != null, Is.True, "precondition: the unit owns a dissolve material");

            Object.DestroyImmediate(_root);
            _root = null;
            _unit = null;

            Assert.That(material == null, Is.True,
                "UnitController.OnDestroy must destroy the per-body dissolve material");
        }
    }
}
