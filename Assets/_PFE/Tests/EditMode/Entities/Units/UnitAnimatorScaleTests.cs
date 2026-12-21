using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using UnityEngine;

namespace PFE.Tests.EditMode.Entities.Units
{
    /// <summary>
    /// Pins the transform contract between <see cref="UnitView.Configure"/> and
    /// <see cref="UnitAnimator.Initialize"/>: the animator must not reset the visual child's
    /// <c>localScale</c>, because the sprite anchor that ran just before it may have set one.
    ///
    /// <para><b>What broke.</b> A villager pony (<c>ponpon</c>) is drawn from a <c>pon</c> frame at the
    /// SWF's <c>osn</c> → <c>pon</c> scale of <b>0.5463</b>, applied by
    /// <see cref="UnitSpriteAnchor.ApplyWithFeetGap"/> inside <c>UnitView.ApplySprite</c>. The animator
    /// lives on the same GameObject as the renderer, so a <c>transform.localScale = Vector3.one</c> in
    /// <c>Initialize</c> wiped that scale back to 1.0 and the 183×180 frame drew 1.83× too large, with
    /// the feet offset (computed with the 0.5463 scale) left mis-anchored. <c>ponpon</c> declares
    /// <c>stay.length: 0</c>, so nothing redraws the cell and re-applies the scale.</para>
    ///
    /// <para><b>Why this test and not the pure-math fixture.</b> <c>VillagerLookTests</c> pins the
    /// constants and the anchor arithmetic, which is exactly why the regression got past it: the
    /// numbers were right, the transform was overwritten. This one drives the real components.</para>
    /// </summary>
    [TestFixture]
    public class UnitAnimatorScaleTests
    {
        GameObject _go;
        UnitDefinition _definition;

        [TearDown]
        public void TearDown()
        {
            if (_go != null)
            {
                Object.DestroyImmediate(_go);
            }

            if (_definition != null)
            {
                Object.DestroyImmediate(_definition);
            }
        }

        /// <summary>
        /// The anchor's scale is set before <c>Initialize</c> and must still be there afterwards.
        /// The values are <see cref="PonPonVariants.Scale"/> — the ones the villager path actually
        /// writes — so a failure here is the reported "ponies are twice as big" bug.
        /// </summary>
        [Test]
        public void Initialize_LeavesAPreSetVisualScaleAlone()
        {
            _go = new GameObject("View");
            SpriteRenderer renderer = _go.AddComponent<SpriteRenderer>();
            UnitAnimator animator = _go.AddComponent<UnitAnimator>();
            _definition = ScriptableObject.CreateInstance<UnitDefinition>();

            Vector2 scale = PonPonVariants.Scale;
            renderer.transform.localScale = new Vector3(scale.x, scale.y, 1f);

            animator.Initialize(_definition, renderer);

            Assert.AreEqual(scale.x, renderer.transform.localScale.x, 1e-5f,
                "the osn->pon scale set by the sprite anchor must survive Initialize");
            Assert.AreEqual(scale.y, renderer.transform.localScale.y, 1e-5f);
        }

        /// <summary>
        /// The animator's own scale state is still reset — that is what a recycled view needs, and it
        /// is separate from the transform. Without this the fix could be "stop resetting anything" and
        /// the pooled-view hygiene the reset was added for would be gone.
        /// </summary>
        [Test]
        public void Initialize_StillResetsTheAnimatorsOwnScaleState()
        {
            _go = new GameObject("View");
            SpriteRenderer renderer = _go.AddComponent<SpriteRenderer>();
            UnitAnimator animator = _go.AddComponent<UnitAnimator>();
            _definition = ScriptableObject.CreateInstance<UnitDefinition>();

            animator.SetVisualScale(1.5f);
            Assert.AreEqual(1.5f, animator.VisualScale.x, 1e-5f, "precondition: the mega drone's scale");

            animator.Initialize(_definition, renderer);

            Assert.AreEqual(1f, animator.VisualScale.x, 1e-5f,
                "a recycled animator must not carry the previous occupant's scale state");
            Assert.AreEqual(1f, animator.VisualScale.y, 1e-5f);
        }
    }
}
