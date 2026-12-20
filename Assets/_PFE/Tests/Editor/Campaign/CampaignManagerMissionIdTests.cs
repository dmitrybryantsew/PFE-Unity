using System.Collections.Generic;
using MessagePipe;
using NUnit.Framework;
using PFE.Core.Messages;
using PFE.Data.Definitions.Campaign;
using PFE.Systems.Campaign;
using UnityEngine;

namespace PFE.Tests.Editor.Campaign
{
    /// <summary>
    /// Pins AS3 <c>Game.enterToCurLand</c> (<c>Game.as:379-383</c>): entering a non-base land sets
    /// <c>missionId</c> to that land, while a base/hub entry leaves it unchanged. <c>missionId</c> is
    /// what <c>gotoNextLevel</c> (<c>Game.as:471</c>) and a main checkpoint's teleport resolve to, so a
    /// stale value sends the player to the wrong land after any scripted <c>gotoland</c>.
    /// </summary>
    [TestFixture]
    public class CampaignManagerMissionIdTests
    {
        private sealed class RecordingPublisher<T> : IPublisher<T>
        {
            public readonly List<T> Published = new List<T>();
            public void Publish(T message) => Published.Add(message);
        }

        private CampaignCatalog _catalog;
        private readonly List<LandDefinition> _lands = new List<LandDefinition>();

        [SetUp]
        public void Setup()
        {
            _catalog = ScriptableObject.CreateInstance<CampaignCatalog>();
            _catalog.startingLandId = "rbl";
            _catalog.playerHubLandId = "rbl";
            _catalog.SetEntries(
                new List<LandDefinition>
                {
                    Land("rbl", "base"),
                    Land("surf", "story"),
                    Land("old_mission", "story"),
                    Land("new_mission", "story"),
                },
                new List<QuestDefinition>());
        }

        [TearDown]
        public void Teardown()
        {
            if (_catalog != null) Object.DestroyImmediate(_catalog);
            for (int i = 0; i < _lands.Count; i++)
            {
                if (_lands[i] != null) Object.DestroyImmediate(_lands[i]);
            }
        }

        private LandDefinition Land(string id, string tip)
        {
            LandDefinition land = ScriptableObject.CreateInstance<LandDefinition>();
            land.landId = id;
            land.tip = tip;
            _lands.Add(land);
            return land;
        }

        private CampaignManager Manager(out RecordingPublisher<LandBuildRequestMessage> builds)
        {
            var b = new RecordingPublisher<LandBuildRequestMessage>();
            builds = b;
            return new CampaignManager(
                transitionSubscriber: null,
                transitionPublisher: null,
                catalog: _catalog,
                buildPublisher: b);
        }

        [Test]
        public void GotoLand_NonBaseLand_SetsMissionId()
        {
            CampaignManager manager = Manager(out _);
            manager.TransitionToLand("rbl");
            Assert.That(manager.MissionId, Is.Null.Or.Empty, "a base land does not become the mission");

            manager.GotoLand("surf", 0, null);

            Assert.That(manager.MissionId, Is.EqualTo("surf"),
                "Game.as:379-383 — entering a non-base land sets missionId = curLand.id.");
        }

        [Test]
        public void GotoLand_BaseLand_LeavesMissionIdUnchanged()
        {
            CampaignManager manager = Manager(out _);
            manager.GotoLand("surf", 0, null);
            Assert.That(manager.MissionId, Is.EqualTo("surf"));

            manager.GotoLand("rbl", 0, null);

            Assert.That(manager.CurrentLandId.CurrentValue, Is.EqualTo("rbl"));
            Assert.That(manager.MissionId, Is.EqualTo("surf"),
                "returning to the hub must not erase the mission gotoNextLevel returns to.");
        }

        [Test]
        public void GotoLand_OverwritesStaleMissionId_SoGotoNextLevelTargetsTheNewLand()
        {
            CampaignManager manager = Manager(out RecordingPublisher<LandBuildRequestMessage> builds);
            manager.GotoLand("old_mission", 0, null);
            manager.GotoLand("new_mission", 0, null);
            builds.Published.Clear();

            manager.GotoNextLevel();

            Assert.That(builds.Published, Has.Count.EqualTo(1));
            Assert.That(builds.Published[0].LandId, Is.EqualTo("new_mission"),
                "GotoNextLevel resolves through missionId (Game.as:471), so it must follow the new land.");
        }

        [Test]
        public void GotoLand_NonBaseLand_MakesMainCheckpointTeleportResolveToThatLand()
        {
            CampaignManager manager = Manager(out RecordingPublisher<LandBuildRequestMessage> builds);
            manager.GotoLand("new_mission", 0, null);
            builds.Published.Clear();

            Assert.IsTrue(manager.TeleportToCheckpoint(main: true),
                "a main checkpoint with a non-base missionId teleports to that mission.");
            Assert.That(builds.Published, Has.Count.EqualTo(1));
            Assert.That(builds.Published[0].LandId, Is.EqualTo("new_mission"));

            manager.GotoLand("rbl", 0, null);
            builds.Published.Clear();
            Assert.IsTrue(manager.TeleportToCheckpoint(main: true));
            Assert.That(builds.Published[0].LandId, Is.EqualTo("new_mission"),
                "the hub entry preserves missionId, so the checkpoint still returns to the mission.");
        }
    }
}
