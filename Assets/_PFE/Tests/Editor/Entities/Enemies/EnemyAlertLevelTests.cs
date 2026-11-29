using NUnit.Framework;
using PFE.Entities.Enemies;
using UnityEngine;

namespace PFE.Tests.Editor.Entities.Enemies
{
    /// <summary>
    /// Pins the <see cref="EnemyAlertLevelMath"/> mapping — the single decision every coarse
    /// consumer of enemy alertness shares — and the <see cref="IEnemyBrain.AlertLevel"/> surface
    /// that exposes it. The mapping is the product of documented port choices (buried = dormant
    /// calm, digging = engaged), so the table is asserted exhaustively, member by member.
    /// </summary>
    [TestFixture]
    public sealed class EnemyAlertLevelTests
    {
        [Test]
        public void CalmStates_MapToCalm()
        {
            Assert.AreEqual(EnemyAlertLevel.Calm, EnemyAlertLevelMath.FromState(EnemyAIState.Idle));
            Assert.AreEqual(EnemyAlertLevel.Calm, EnemyAlertLevelMath.FromState(EnemyAIState.Patrol));
            Assert.AreEqual(EnemyAlertLevel.Calm, EnemyAlertLevelMath.FromState(EnemyAIState.Buried));
        }

        [Test]
        public void AlertMapsToInvestigating()
        {
            Assert.AreEqual(
                EnemyAlertLevel.Investigating, EnemyAlertLevelMath.FromState(EnemyAIState.Alert));
        }

        [Test]
        public void EngagedStates_MapToEngaged()
        {
            Assert.AreEqual(
                EnemyAlertLevel.Engaged, EnemyAlertLevelMath.FromState(EnemyAIState.CombatChase));
            Assert.AreEqual(
                EnemyAlertLevel.Engaged, EnemyAlertLevelMath.FromState(EnemyAIState.Attack));
            Assert.AreEqual(
                EnemyAlertLevel.Engaged, EnemyAlertLevelMath.FromState(EnemyAIState.PrepareSuper));
            Assert.AreEqual(
                EnemyAlertLevel.Engaged, EnemyAlertLevelMath.FromState(EnemyAIState.SuperAttack));
            Assert.AreEqual(
                EnemyAlertLevel.Engaged, EnemyAlertLevelMath.FromState(EnemyAIState.Digging));
        }

        [Test]
        public void DeadMapsToDead()
        {
            Assert.AreEqual(EnemyAlertLevel.Dead, EnemyAlertLevelMath.FromState(EnemyAIState.Dead));
        }

        [Test]
        public void EveryAlertLevel_HasAtLeastOneState()
        {
            // A level no state maps to is a dead rung a reader can never observe — the enum promised
            // minimal, not partial.
            var seen = new System.Collections.Generic.HashSet<EnemyAlertLevel>();
            foreach (EnemyAIState state in System.Enum.GetValues(typeof(EnemyAIState)))
            {
                seen.Add(EnemyAlertLevelMath.FromState(state));
            }

            foreach (EnemyAlertLevel level in System.Enum.GetValues(typeof(EnemyAlertLevel)))
            {
                Assert.IsTrue(seen.Contains(level), $"no EnemyAIState maps to {level}");
            }
        }

        [Test]
        public void BrainSurfacesAlertLevel_FromItsState()
        {
            var go = new GameObject("alert_probe");
            try
            {
                ProbeBrain brain = go.AddComponent<ProbeBrain>();
                Assert.AreEqual(EnemyAlertLevel.Calm, brain.AlertLevel);

                brain.SetState(EnemyAIState.Alert);
                Assert.AreEqual(EnemyAlertLevel.Investigating, brain.AlertLevel);

                brain.SetState(EnemyAIState.CombatChase);
                Assert.AreEqual(EnemyAlertLevel.Engaged, brain.AlertLevel);

                brain.SetState(EnemyAIState.Dead);
                Assert.AreEqual(EnemyAlertLevel.Dead, brain.AlertLevel);
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        /// <summary>The bare-brain probe — the one abstract member implemented, nothing else. No
        /// controller, no motor: the mapping reads only the state field.</summary>
        private sealed class ProbeBrain : EnemyBrain
        {
            protected override void ExecuteAttackAction() { }
        }
    }
}
