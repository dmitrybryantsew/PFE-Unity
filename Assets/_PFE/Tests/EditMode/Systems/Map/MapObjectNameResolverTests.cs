using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Systems.Map;
using PFE.Systems.Map.Rendering;
using PFE.Tests.Editor.Common;
using PFE.UI.PipBuck;
using UnityEngine;

namespace PFE.Tests.EditMode.Systems.Map
{
    [TestFixture]
    public class MapObjectNameResolverTests
    {
        private readonly List<Object> _created = new List<Object>();
        private static PipTextTable _english;
        private static PipTextTable _russian;

        [TearDown]
        public void TearDown()
        {
            for (int i = _created.Count - 1; i >= 0; i--)
            {
                if (_created[i] != null) Object.DestroyImmediate(_created[i]);
            }
            _created.Clear();
        }

        private static PipTextTable LoadShipped(string file)
        {
            string path = Path.Combine(
                SourceLint.ProjectRoot(),
                "Assets", "_PFE", "Data", "Resources", "Localisation", file);
            Assert.That(File.Exists(path), Is.True, "Missing localisation document: " + path);
            return PipTextTable.Parse(File.ReadAllText(path));
        }

        private static PipTextTable English => _english ?? (_english = LoadShipped("text_en.xml"));
        private static PipTextTable Russian => _russian ?? (_russian = LoadShipped("text_ru.xml"));

        private MapObjectDefinition Def(
            string id,
            string nazv = null,
            MapObjectFamily family = MapObjectFamily.GenericObject,
            string displayName = null)
        {
            MapObjectDefinition definition = ScriptableObject.CreateInstance<MapObjectDefinition>();
            _created.Add(definition);
            definition.objectId = id;
            definition.family = family;
            definition.displayName = displayName;
            if (!string.IsNullOrEmpty(nazv))
            {
                definition.legacyAttributes.Add(new MapObjectAttributeData { key = "nazv", value = nazv });
            }
            return definition;
        }

        private static ObjectInstance Place(string id, params (string key, string value)[] attributes)
        {
            var placement = new ObjectInstance { objectId = id, objectType = "box" };
            if (attributes != null)
            {
                foreach (var pair in attributes)
                {
                    placement.attributes.Add(new MapObjectAttributeData { key = pair.key, value = pair.value });
                }
            }
            return placement;
        }

        [Test]
        public void Resolve_ReadsTheObjTable_AndIgnoresTheBakedDisplayName()
        {
            PipTextTable text = English;

            Assert.That(MapObjectNameResolver.Resolve(Place("alarm"), Def("alarm", displayName: "Кнопка тревоги"), text),
                Is.EqualTo("Alarm button"));
            Assert.That(MapObjectNameResolver.Resolve(Place("ammobox"), Def("ammobox", displayName: "ammobox"), text),
                Is.EqualTo("Ammunition box"));
            Assert.That(MapObjectNameResolver.Resolve(Place("work"), Def("work", displayName: "Верстак"), text),
                Is.EqualTo("Workbench"));
            Assert.That(MapObjectNameResolver.Resolve(Place("bed"), Def("bed"), text), Is.EqualTo("Bed"));
            Assert.That(MapObjectNameResolver.Resolve(Place("term"), Def("term"), text), Is.EqualTo("Terminal"));
            Assert.That(MapObjectNameResolver.Resolve(Place("chest"), Def("chest"), text), Is.EqualTo("Chest"));
            Assert.That(MapObjectNameResolver.Resolve(Place("locker"), Def("locker"), text), Is.EqualTo("Lockers"));
            Assert.That(MapObjectNameResolver.Resolve(Place("safe"), Def("safe"), text), Is.EqualTo("Safe"));
        }

        [Test]
        public void Resolve_UsesTheNazvKey_ForKnopVariants()
        {
            PipTextTable text = English;

            foreach (string id in new[] { "knop1", "knop2", "knop3", "knop4" })
            {
                Assert.That(MapObjectNameResolver.Resolve(Place(id), Def(id, nazv: "knop", displayName: "Кнопка, нажимается"),
                    text), Is.EqualTo("Button"), id);
            }
        }

        [Test]
        public void Resolve_UsesTheCheckpointKey_ForAllCheckpointVariants()
        {
            PipTextTable text = English;

            foreach (string id in new[] { "checkpoint", "checkpoint1", "checkpoint2", "checkpoint3", "checkpoint4", "checkpoint5" })
            {
                ObjectInstance placement = Place(id);
                placement.objectType = "checkpoint";
                Assert.That(MapObjectNameResolver.Resolve(placement, Def(id, nazv: "checkpoint", family: MapObjectFamily.Checkpoint,
                    displayName: "КТ с замком"), text), Is.EqualTo("Checkpoint"), id);
            }
        }

        [Test]
        public void Resolve_MissingObjKeys_ReturnEmpty_NotRawIdOrRussian()
        {
            PipTextTable text = English;

            foreach (string id in new[] { "septum", "grate", "window1", "doorout" })
            {
                Assert.That(MapObjectNameResolver.Resolve(Place(id), Def(id, displayName: "Русское имя"), text),
                    Is.EqualTo(string.Empty), id);
            }
        }

        [Test]
        public void Resolve_HonoursPlacementProbAndNameOverrides()
        {
            PipTextTable text = English;

            ObjectInstance probDoor = Place("doorboss", ("prob", "bossraider1"));
            Assert.That(MapObjectNameResolver.Resolve(probDoor, Def("doorboss", displayName: "Дверь битвы"), text),
                Is.EqualTo("Boss of the factory"));

            ObjectInstance probTrial = Place("doorprob", ("prob", "buttons1"));
            Assert.That(MapObjectNameResolver.Resolve(probTrial, Def("doorprob"), text),
                Is.EqualTo("Shooting buttons"));

            ObjectInstance bossRoom = Place("doorboss", ("name", "bossroom"));
            Assert.That(MapObjectNameResolver.Resolve(bossRoom, Def("doorboss"), text),
                Is.EqualTo("Boss room"));
        }

        [Test]
        public void Resolve_ExitKeepsObjExit_EvenWithProbOverride()
        {
            PipTextTable text = English;
            ObjectInstance exit = Place("exit", ("name", "exit"), ("prob", "bossraider1"));

            Assert.That(MapObjectNameResolver.Resolve(exit, Def("exit", displayName: "Выход с уровня"), text),
                Is.EqualTo("Exit from the level"));
        }

        [Test]
        public void Resolve_FollowsTheLanguageTable()
        {
            MapObjectDefinition work = Def("work", displayName: "Верстак");
            ObjectInstance placement = Place("work");

            Assert.That(MapObjectNameResolver.Resolve(placement, work, English), Is.EqualTo("Workbench"));
            Assert.That(MapObjectNameResolver.Resolve(placement, work, Russian), Is.EqualTo("Верстак"));
        }

        [Test]
        public void PlaceProbDoor_PresentsTheMapTableName()
        {
            var room = new RoomInstance
            {
                id = "resolver_prob_fixture",
                width = 40,
                height = 20,
                borderOffset = 0,
            };
            room.InitializeTiles();
            room.spawnPoints.Add(new SpawnPoint { tileCoord = new Vector2Int(3, 4), type = SpawnType.Player });

            ObjectInstance placed = RoomPopulator.PlaceProbDoor(room, "doorprob", "buttons1");

            Assert.That(DoorPropPresenter.ResolveDisplayName(placed, English), Is.EqualTo("Shooting buttons"));
        }

        [Test]
        public void DoorAndContainerPresenters_ResolveThroughTheSameResolver()
        {
            PipTextTable text = English;

            ObjectInstance container = Place("chest");
            Assert.That(ContainerPropPresenter.ResolveDisplayName(container, text), Is.EqualTo("Chest"));

            ObjectInstance door = Place("exit", ("name", "exit"), ("prob", "bossraider1"));
            Assert.That(DoorPropPresenter.ResolveDisplayName(door, text), Is.EqualTo("Exit from the level"));

            ObjectInstance checkpoint = Place("checkpoint1");
            checkpoint.objectType = "checkpoint";
            Assert.That(DoorPropPresenter.ResolveDisplayName(checkpoint, text), Is.EqualTo("Checkpoint"));
        }

        [Test]
        public void GetNameKey_PrefersExplicitKeyThenLegacyNazvThenId()
        {
            MapObjectDefinition explicitKey = Def("knop1", nazv: "knop");
            explicitKey.nameKey = "override";
            Assert.That(explicitKey.GetNameKey(), Is.EqualTo("override"));

            Assert.That(Def("knop1", nazv: "knop").GetNameKey(), Is.EqualTo("knop"));
            Assert.That(Def("work").GetNameKey(), Is.EqualTo("work"));
        }
    }
}
