using System.Collections;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using PFE.Character;
using PFE.Data.Definitions;
using PFE.Entities.Player;
using PFE.Entities.Player.Rig;
using PFE.Systems.Effects;
using PFE.Systems.RPG;

namespace PFE.Tests.PlayMode.Entities.Player
{
    /// <summary>
    /// The end-to-end half of the dev-console <c>alicorn</c> cheat: on a code-built player the toggle
    /// must end with WINGS ON SCREEN, not just the flag set. The chain has four links — the armour
    /// component, the RPG block, the <c>ableFly</c> field, and
    /// <see cref="PlayerCharacterVisual"/>'s per-frame poll into <c>showWings</c> — and the last one
    /// only runs when Unity ticks the frame loop, which is why this fixture is PlayMode.
    /// </summary>
    public class AlicornArmorWingsTests
    {
        private sealed class StubResolver : IEffectDefinitionResolver
        {
            private readonly IEffectTemplate _template;
            public StubResolver(IEffectTemplate template) => _template = template;
            public IEffectTemplate Resolve(string effectId) => effectId == "alicorn" ? _template : null;
        }

        [UnityTest]
        public IEnumerator CheatOn_EndsWithVisibleWings()
        {
            var alicorn = Resources.Load<EffectDefinition>("Effects/alicorn");
            Assert.NotNull(alicorn, "The shipped Effects/alicorn asset must exist.");
            var animation = Resources.Load<CharacterAnimationDefinition>("Characters/PlayerAnimationDefinition");
            Assert.NotNull(animation, "The shipped player animation definition must exist.");
            var style = Resources.Load<CharacterStyleData>("Character/CharacterStyleData");
            Assert.NotNull(style, "The shipped player style data must exist.");

            var ctx = new PlayerRigContext
            {
                AnimationDefinition = animation,
                StyleData = style,
            };
            GameObject rig = PlayerRigBuilder.Build(ctx);
            try
            {
                var player = rig.GetComponent<PlayerController>();
                Assert.NotNull(player, "The rig must carry a PlayerController.");
                var armour = player.AlicornArmor;
                Assert.NotNull(armour, "PlayerController.Awake must create the PlayerAlicornArmor.");

                // The container handover this rig has no container for: the effect resolver that feeds
                // the alicorn stat block. Same call GameLifetimeScope's injection ends in.
                player.SetEffectResolver(new StubResolver(alicorn));

                armour.SetAlicorn(true);
                Assert.IsTrue(player.IsAlicornForm, "The cheat must leave the armour ON.");

                // Two frames: one for PlayerCharacterVisual.Start to bind the stats, one for its Update
                // to poll ableFly into showWings.
                yield return null;
                yield return null;

                var stats = player.CharacterStats;
                Assert.NotNull(stats);
                Assert.AreEqual(1, stats.ableFly,
                    "The alicorn stat block must grant flight — this field IS the wings signal.");

                var assembler = rig.GetComponent<CharacterQuadAssembler>();
                Assert.NotNull(assembler);
                Assert.IsTrue(assembler.VisualContext.showWings,
                    "PlayerCharacterVisual polls ableFly every frame; wings must be marked visible " +
                    "once the armour is on.");
            }
            finally
            {
                Object.DestroyImmediate(rig);
            }
        }
    }
}
