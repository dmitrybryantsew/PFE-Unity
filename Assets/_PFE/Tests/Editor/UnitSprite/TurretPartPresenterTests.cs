using NUnit.Framework;
using PFE.Entities.Units;
using PFE.Systems.Map;
using PFE.Tests.Editor.Common;
using UnityEngine;

namespace PFE.Tests.Editor.UnitSprite
{
    /// <summary>
    /// Guards the one thing about <see cref="TurretPartPresenter"/> that is a <b>hierarchy</b> fact
    /// rather than a number: where the barrel and the lamp hang.
    ///
    /// <para><b>What is at stake.</b> The body renderer is not at the mount's origin.
    /// <see cref="UnitSpriteAnchor.ApplyTo"/> moves it by the anchor offset — 29 px right and 19 px up
    /// for <c>turret0</c> — so that the sprite's registration pixel lands on the unit origin. Parenting
    /// the gun to that renderer therefore shifts the barrel by the same offset, and the mount is drawn
    /// with its barrel floating up and to the side of the trunnion it turns about. Nothing about the
    /// rotation looks wrong, so it presents as "the turret is misplaced", which is the symptom that
    /// sent the previous pass looking at the origin table instead of the hierarchy.</para>
    ///
    /// <para><b>Why this is an EditMode test and not arithmetic.</b> <see cref="TurretParts"/> can be
    /// asserted offline because it only returns numbers; the offset being guarded here exists only in
    /// the transform tree, and a number that is right in isolation and applied to the wrong parent is
    /// exactly the defect. GameObjects can be built in the editor, so the tree can be read.</para>
    ///
    /// <para><b>It needs the bake.</b> <see cref="TurretPartPresenter.Attach"/> returns a presenter with
    /// no parts when <c>Resources/TurretParts</c> is absent, and the test reports itself as ignored
    /// rather than passing vacuously. The precondition is asserted, not assumed: if the anchor offset is
    /// zero the body art did not load, and the test would pass for a reason that has nothing to do with
    /// the hierarchy.</para>
    /// </summary>
    public class TurretPartPresenterTests
    {
        const float Tolerance = 1e-4f;

        GameObject _unit;
        GameObject _visual;

        [SetUp]
        public void SetUp()
        {
            // The same shape RoomUnitSpawner builds: a unit root that carries the facing scale, and a
            // `Visual` child holding the SpriteRenderer, the animator and this presenter.
            _unit = new GameObject("unit");
            _visual = new GameObject("Visual");
            _visual.transform.SetParent(_unit.transform, false);
        }

        [TearDown]
        public void TearDown()
        {
            if (_unit != null) Object.DestroyImmediate(_unit);
        }

        [Test]
        public void TheBarrel_HangsOffTheMountOrigin_NotOffTheBodyRenderer()
        {
            TurretPartPresenter presenter = AttachToVisual("turret0");
            if (presenter.GunPivot == null) Assert.Ignore(MissingParts);

            var body = _visual.GetComponent<SpriteRenderer>();
            Assert.That(body.transform.localPosition, Is.Not.EqualTo(Vector3.zero),
                "precondition: the anchor offsets the body renderer away from the origin. It is at zero, " +
                "so the body art did not load and this test cannot distinguish the two hierarchies.");

            // The rule, stated as the tree: the pivot is under a node that is a sibling of the body
            // renderer, so its position is measured from the unit origin and not from the anchor offset.
            Assert.That(presenter.GunPivot.parent, Is.Not.SameAs(body.transform),
                "the barrel is parented to the body renderer, so it inherits the anchor offset");
            Assert.That(presenter.GunPivot.parent.parent, Is.SameAs(_unit.transform),
                "the barrel's root must be a sibling of the body renderer, under the unit root");

            Assert.That(TurretParts.TryGetPlacements("turret0", out Vector2 gun, out _), Is.True);
            Vector3 expected = WorldCoordinates.PixelToUnity(TurretParts.LocalPixels(gun));
            Vector3 actual = presenter.GunPivot.position - _unit.transform.position;

            // `+ 0` rather than a direct compare: a Vector3 equality against a tolerance is what the
            // failure message needs to read, and Unity's Vector3 == is approximate.
            Assert.That(actual.x, Is.EqualTo(expected.x).Within(Tolerance), "barrel x, from the mount origin");
            Assert.That(actual.y, Is.EqualTo(expected.y).Within(Tolerance), "barrel y, from the mount origin");
        }

        [Test]
        public void TheLamp_IsOnTheSameOriginAsTheBarrel()
        {
            TurretPartPresenter presenter = AttachToVisual("turret1");
            if (presenter.LampPivot == null) Assert.Ignore(MissingParts);

            Assert.That(presenter.LampPivot.parent.parent, Is.SameAs(_unit.transform),
                "the lamp's root must be a sibling of the body renderer, under the unit root");

            Assert.That(TurretParts.TryGetPlacements("turret1", out _, out Vector2 lamp), Is.True);
            Vector3 expected = WorldCoordinates.PixelToUnity(TurretParts.LocalPixels(lamp));
            Vector3 actual = presenter.LampPivot.position - _unit.transform.position;

            Assert.That(actual.x, Is.EqualTo(expected.x).Within(Tolerance), "lamp x, from the mount origin");
            Assert.That(actual.y, Is.EqualTo(expected.y).Within(Tolerance), "lamp y, from the mount origin");
        }

        [Test]
        public void ANonMount_GetsNoPresenter()
        {
            var body = _visual.AddComponent<SpriteRenderer>();
            Assert.That(TurretPartPresenter.Attach(body, "zombie0", 0, "Default"), Is.Null);
            Assert.That(body.GetComponent<TurretPartPresenter>(), Is.Null,
                "a non-mount must not even get the component, or every unit pays for a LateUpdate");
        }

        [Test]
        public void HidingTheBodyRenderer_HidesTheSiblingParts_AndShowingRestoresThem()
        {
            TurretPartPresenter presenter = AttachToVisual("turret0");
            if (presenter.PartsRoot == null) Assert.Ignore(MissingParts);

            var body = _visual.GetComponent<SpriteRenderer>();
            Assert.That(presenter.PartsRoot.gameObject.activeSelf, Is.True,
                "precondition: live turret parts start active alongside the enabled body renderer");

            // Mirrors `ExterminateCorpse` -> `SetVisible(false)` (`_visualRenderer.enabled = false`)
            // and multiplayer `ApplyMirroredState` (`SetVisible(!state.IsHidden)`).
            body.enabled = false;
            presenter.SyncFromBody();
            Assert.That(presenter.PartsRoot.gameObject.activeSelf, Is.False,
                "the barrel and lamp must hide when the body renderer is disabled, or they float after death");

            body.enabled = true;
            presenter.SyncFromBody();
            Assert.That(presenter.PartsRoot.gameObject.activeSelf, Is.True,
                "re-enabling the body renderer (e.g. revive/show) must restore the turret parts");
        }

        [Test]
        public void BodyMaterialAndColor_AreMirroredToBarrelAndLamp()
        {
            TurretPartPresenter presenter = AttachToVisual("turret0");
            if (presenter.GunPivot == null || presenter.LampPivot == null) Assert.Ignore(MissingParts);

            var body = _visual.GetComponent<SpriteRenderer>();
            var gunRenderer = presenter.GunPivot.GetComponentInChildren<SpriteRenderer>(true);
            var lampRenderer = presenter.LampPivot.GetComponentInChildren<SpriteRenderer>(true);
            Assert.That(gunRenderer, Is.Not.Null);
            Assert.That(lampRenderer, Is.Not.Null);

            Shader shader = Shader.Find("Sprites/Default");
            var dissolveLikeMat = new Material(shader);
            try
            {
                var faded = new Color(0.8f, 0.4f, 0.2f, 0.35f);
                body.sharedMaterial = dissolveLikeMat;
                body.color = faded;
                presenter.SyncFromBody();

                Assert.That(gunRenderer.sharedMaterial, Is.SameAs(dissolveLikeMat),
                    "gun must share the body's dissolve material during elemental death");
                Assert.That(lampRenderer.sharedMaterial, Is.SameAs(dissolveLikeMat),
                    "lamp must share the body's dissolve material during elemental death");
                Assert.That(gunRenderer.color, Is.EqualTo(faded),
                    "gun must follow the body's alpha/tint during dissolve fallback");
                Assert.That(lampRenderer.color, Is.EqualTo(faded),
                    "lamp must follow the body's alpha/tint during dissolve fallback");
            }
            finally
            {
                Object.DestroyImmediate(dissolveLikeMat);
            }
        }

        [Test]
        public void DestroyingTheVisual_CleansUpTheSiblingTurretParts()
        {
            TurretPartPresenter presenter = AttachToVisual("turret0");
            if (presenter.PartsRoot == null) Assert.Ignore(MissingParts);

            Assert.That(_unit.transform.Find("turretParts"), Is.Not.Null,
                "precondition: turretParts sits under the unit root");

            Object.DestroyImmediate(_visual);
            _visual = null;

            Assert.That(_unit.transform.Find("turretParts"), Is.Null,
                "destroying the Visual child (e.g. UnitViewPool.Release) must not orphan turretParts");
        }

        [Test]
        public void Turret3_PreservesFacingMirrorOnBody_WhileKeepingBarrelUnmirrored()
        {
            _unit.transform.localScale = new Vector3(-1f, 1f, 1f);
            TurretPartPresenter presenter = AttachToVisual("turret3");
            if (presenter.GunPivot == null) Assert.Ignore(MissingParts);

            Assert.That(presenter.MirrorsBodyWithFacing, Is.True,
                "turret3 (armturret) mirrors its chassis/shield with storona (UnitTurret.as:250)");
            Assert.That(_visual.transform.localScale.x, Is.EqualTo(1f).Within(Tolerance),
                "body keeps localScale.x = +1 so parent facing (-1) mirrors the shield to face left into the room");
            Assert.That(_visual.transform.lossyScale.x, Is.EqualTo(-1f).Within(Tolerance),
                "world X scale of turret3 body must match parent facing (-1)");
            Assert.That(presenter.PartsRoot.localScale.x, Is.EqualTo(-1f).Within(Tolerance),
                "gun/lamp root still cancels the parent mirror because puha.rotation is a world aim angle");
            Assert.That(presenter.PartsRoot.lossyScale.x, Is.EqualTo(1f).Within(Tolerance));
        }

        [Test]
        public void SyncFromBody_KeepsGunAndLampSortingOrdersLockedAboveBody()
        {
            TurretPartPresenter presenter = AttachToVisual("turret0");
            if (presenter.GunPivot == null || presenter.LampPivot == null) Assert.Ignore(MissingParts);

            var body = _visual.GetComponent<SpriteRenderer>();
            var gunRenderer = presenter.GunPivot.GetComponentInChildren<SpriteRenderer>(true);
            var lampRenderer = presenter.LampPivot.GetComponentInChildren<SpriteRenderer>(true);

            body.sortingLayerName = PFE.Systems.Map.Rendering.MapSortingLayers.BackgroundPhysicalObjects;
            body.sortingOrder = 185;
            presenter.SyncFromBody();

            Assert.That(gunRenderer.sortingLayerName, Is.EqualTo(body.sortingLayerName));
            Assert.That(lampRenderer.sortingLayerName, Is.EqualTo(body.sortingLayerName));
            Assert.That(gunRenderer.sortingOrder, Is.EqualTo(186));
            Assert.That(lampRenderer.sortingOrder, Is.EqualTo(187));
        }

        const string MissingParts =
            "Resources/TurretParts is absent -- run docs/Diagnostics/scripts/bake_turret_parts.py. " +
            "The presenter is then a no-op and this test cannot check the hierarchy it exists for.";

        TurretPartPresenter AttachToVisual(string unitId)
        {
            var body = _visual.AddComponent<SpriteRenderer>();
            TurretPartPresenter presenter = TurretPartPresenter.Attach(body, unitId, 0, "Default");
            Assert.That(presenter, Is.Not.Null, $"{unitId}: Attach returned null for a mount");
            return presenter;
        }
    }

    /// <summary>
    /// Pure offline arithmetic guards for turret base sorting, armoured turret (<c>turret3</c>)
    /// body mirroring, and directional shield blocking (<c>UnitTurret.as:250, 493-523</c>).
    /// </summary>
    [TestFixture]
    public sealed class TurretSortingAndShieldMathTests
    {
        [Test]
        public void ComputeUnitSortingOrder_AlwaysSitsStrictlyAboveRoomProps_AndOrdersLowerYInFront()
        {
            // Props on BackgroundPhysicalObjects have visual.sortingOrder in {0, 1} and compute
            // `visual.sortingOrder - floor(y / TILE_SIZE)` (at most 1 at row 0).
            const int maxPropSortingOrderAtRow0 = 1;
            int topOfRoomUnitOrder = PFE.Systems.Map.Rendering.RoomUnitSpawner.ComputeUnitSortingOrder(27f * WorldConstants.TILE_SIZE);
            int floorUnitOrder = PFE.Systems.Map.Rendering.RoomUnitSpawner.ComputeUnitSortingOrder(40f);

            Assert.That(topOfRoomUnitOrder, Is.GreaterThan(maxPropSortingOrderAtRow0),
                "even a ceiling/upper-row turret base must render strictly in front of every room locker/prop");
            Assert.That(floorUnitOrder, Is.GreaterThan(topOfRoomUnitOrder),
                "lower-Y units must still sort in front of higher-Y units");
        }

        [Test]
        public void MirrorsBodyWithFacing_IsTrueOnlyForTurret3()
        {
            Assert.That(TurretParts.MirrorsBodyWithFacing("turret3"), Is.True);
            Assert.That(TurretParts.MirrorsBodyWithFacing("TURRET3"), Is.True);
            Assert.That(TurretParts.MirrorsBodyWithFacing("turret0"), Is.False);
            Assert.That(TurretParts.MirrorsBodyWithFacing("turret1"), Is.False);
            Assert.That(TurretParts.MirrorsBodyWithFacing("turret2"), Is.False);
            Assert.That(TurretParts.MirrorsBodyWithFacing("turret4"), Is.False);
            Assert.That(TurretParts.MirrorsBodyWithFacing("turret5"), Is.False);
        }

        [Test]
        public void BodyLocalAnchorPixels_KeepsRegistrationPixelAtWorldOrigin_ForBothFacings()
        {
            var anchor = new Vector2(28.5f, 49.5f); // turret3: 105x97 sprite, origin (24, 98)

            foreach (float parentSign in new[] { 1f, -1f })
            {
                foreach (bool mirrorsBody in new[] { false, true })
                {
                    float bodyScaleX = TurretParts.BodyLocalScaleX(mirrorsBody, parentSign);
                    Vector2 localAnchor = TurretParts.BodyLocalAnchorPixels(anchor, mirrorsBody, parentSign);

                    // Registration pixel sits at p = -anchor.x in sprite-local space.
                    float regWorldX = parentSign * (localAnchor.x + bodyScaleX * (-anchor.x));
                    Assert.That(regWorldX, Is.EqualTo(0f).Within(1e-4f),
                        $"registration pixel must land at world x=0 (mirrorsBody={mirrorsBody}, parentSign={parentSign})");

                    float worldScaleX = parentSign * bodyScaleX;
                    float expectedWorldScaleX = mirrorsBody ? parentSign : 1f;
                    Assert.That(worldScaleX, Is.EqualTo(expectedWorldScaleX).Within(1e-4f));
                }
            }
        }

        [Test]
        public void ResolveArmoredTurretShieldArmor_BlocksFrontalAndBypassesRear_ForBothFacings()
        {
            // Right-wall armored turret facing LEFT (storona = -1):
            // Shot from room (left -> right, dx > 0) hits the front shield -> 25.
            Assert.That(
                PFE.Entities.Enemies.Archetypes.TurretMountMath.ResolveArmoredTurretShieldArmor(
                    facingSign: -1, hasBullet: true, isMeleeWeapon: false,
                    turretXPx: 400f, hasAttackerX: false, attackerXPx: 0f, incomingDirX: 1f),
                Is.EqualTo(25f));
            // Shot from behind (right -> left, dx < 0) bypasses shield -> 0.
            Assert.That(
                PFE.Entities.Enemies.Archetypes.TurretMountMath.ResolveArmoredTurretShieldArmor(
                    facingSign: -1, hasBullet: true, isMeleeWeapon: false,
                    turretXPx: 400f, hasAttackerX: false, attackerXPx: 0f, incomingDirX: -1f),
                Is.EqualTo(0f));

            // Left-wall armored turret facing RIGHT (storona = +1):
            // Shot from room (right -> left, dx < 0) hits the front shield -> 25.
            Assert.That(
                PFE.Entities.Enemies.Archetypes.TurretMountMath.ResolveArmoredTurretShieldArmor(
                    facingSign: 1, hasBullet: true, isMeleeWeapon: false,
                    turretXPx: 100f, hasAttackerX: false, attackerXPx: 0f, incomingDirX: -1f),
                Is.EqualTo(25f));
            // Shot from behind (left -> right, dx > 0) bypasses shield -> 0.
            Assert.That(
                PFE.Entities.Enemies.Archetypes.TurretMountMath.ResolveArmoredTurretShieldArmor(
                    facingSign: 1, hasBullet: true, isMeleeWeapon: false,
                    turretXPx: 100f, hasAttackerX: false, attackerXPx: 0f, incomingDirX: 1f),
                Is.EqualTo(0f));

            // Melee behind threshold: (turretX - attackerX) * storona > 25 bypasses shield.
            Assert.That(
                PFE.Entities.Enemies.Archetypes.TurretMountMath.ResolveArmoredTurretShieldArmor(
                    facingSign: -1, hasBullet: false, isMeleeWeapon: true,
                    turretXPx: 400f, hasAttackerX: true, attackerXPx: 430f, incomingDirX: -1f),
                Is.EqualTo(0f), "melee attacker 30px behind left-facing turret bypasses shield");
            Assert.That(
                PFE.Entities.Enemies.Archetypes.TurretMountMath.ResolveArmoredTurretShieldArmor(
                    facingSign: -1, hasBullet: false, isMeleeWeapon: true,
                    turretXPx: 400f, hasAttackerX: true, attackerXPx: 360f, incomingDirX: 1f),
                Is.EqualTo(25f), "melee attacker in front of left-facing turret hits shield");

            // Non-bullet blast (param3 == null in AS3) keeps full 25 shield armor.
            Assert.That(
                PFE.Entities.Enemies.Archetypes.TurretMountMath.ResolveArmoredTurretShieldArmor(
                    facingSign: -1, hasBullet: false, isMeleeWeapon: false,
                    turretXPx: 400f, hasAttackerX: false, attackerXPx: 0f, incomingDirX: -1f),
                Is.EqualTo(25f));
        }
    }

    /// <summary>
    /// Pure source-wiring guard for turret death visuals — runs in both Unity EditMode and the
    /// standalone offline CLI runner without needing GameObject construction.
    /// </summary>
    [TestFixture]
    public sealed class TurretDeathWiringLintTests
    {
        [Test]
        public void TurretDeathWiring_HidesWeapons_EmitsExplBurst_AndSyncsParts()
        {
            string trapSource = SourceLint.ReadStripped("Entities/Enemies/Archetypes/Trap/TrapController.cs");
            string bossSource = SourceLint.ReadStripped("Entities/Enemies/Bosses/BossController.cs");
            string presenterSource = SourceLint.ReadStripped("Entities/Units/TurretPartPresenter.cs");

            Assert.That(trapSource, Does.Contain("TurretWeaponMount?.SetHeldVisualVisible(false);"),
                "TurretController.OnDeath must hide its held weapon visual");
            Assert.That(trapSource, Does.Contain("DamagerWeaponMount?.SetHeldVisualVisible(false);"),
                "TrapController.OnDeath must hide any damager held weapon visual");
            Assert.That(trapSource, Does.Contain("if (IsCorpseRemoved)"),
                "TurretController.OnDeath must gate AS3 UnitTurret.expl() debris on non-dissolving death");
            Assert.That(trapSource, Does.Contain("TurretMetalPartsOnDeath"),
                "TurretController.OnDeath must emit the 4 AS3 UnitTurret.expl() metal debris particles");
            Assert.That(trapSource, Does.Contain("EmitParticle("),
                "TurretController.OnDeath must emit metal and miniexpl particles on non-dissolving death");
            Assert.That(trapSource, Does.Contain("parts.SyncFromBody();"),
                "TurretController.OnDeath must synchronously hide TurretPartPresenter parts on the death tick");

            Assert.That(bossSource, Does.Contain("GetWeaponMount(_weaponId)?.SetHeldVisualVisible(false);"),
                "ThunderTurretController.OnDeath must hide its visible ttweap held weapon");

            Assert.That(presenterSource, Does.Contain("SyncFromBody();"),
                "TurretPartPresenter.LateUpdate must continuously mirror body visibility and dissolve state");
        }
    }
}
