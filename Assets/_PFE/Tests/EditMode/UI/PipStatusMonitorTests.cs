using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.UI.PipBuck;
using UnityEngine;
using UnityEngine.UI;

namespace PFE.Tests.EditMode.UI
{
    /// <summary>
    /// Regression tests for the PipBuck right-hand QuickInfo status monitor (<c>visPipRItem</c>,
    /// Steam symbol 1287 / Oracle 1129) and its 15 <c>trol</c> icons (Steam symbol 1285 / Oracle 1127).
    ///
    /// <para>Guards against two historical asset mismatches: importing <c>visPipInvItem.trol</c>
    /// (symbol 876, 20x19 item-type icons with a blank frame 1) instead of <c>visPipRItem.trol</c>
    /// (symbol 1285/1127, 18x20 status icons), and using FFDec's 369x25 composite of
    /// <c>visPipRItem</c> (which included 215 px of invisible <c>nazv</c> margin and a baked
    /// <c>+</c> icon) instead of its 151x25 background shape (Steam 1272).</para>
    /// </summary>
    public class PipStatusMonitorTests
    {
        private readonly List<Object> _created = new List<Object>();
        private bool _savedShowLabels;

        [SetUp]
        public void SetUp()
        {
            _savedShowLabels = PipStatusMonitorView.ShowLabels;
        }

        [TearDown]
        public void TearDown()
        {
            PipStatusMonitorView.ShowLabels = _savedShowLabels;
            foreach (Object obj in _created)
            {
                if (obj != null) Object.DestroyImmediate(obj);
            }
            _created.Clear();
        }

        [Test]
        public void Composition_MonitorIcons_AreFifteen18x20VisPipRItemTrolSprites()
        {
            PipBuckCompositionDefinition composition = Resources.Load<PipBuckCompositionDefinition>("UI/PipBuckComposition");
            Assert.That(composition, Is.Not.Null, "PipBuckComposition.asset missing from Resources/UI.");
            Assert.That(composition.monitorIcons, Is.Not.Null);
            Assert.AreEqual(PipBuckCompositionDefinition.MonitorIconCount, composition.monitorIcons.Length);

            var invTextures = new HashSet<Texture2D>();
            if (composition.inventoryRowIcons != null)
            {
                foreach (Sprite s in composition.inventoryRowIcons)
                {
                    if (s != null && s.texture != null) invTextures.Add(s.texture);
                }
            }

            for (int i = 0; i < composition.monitorIcons.Length; i++)
            {
                Sprite icon = composition.monitorIcons[i];
                Assert.That(icon, Is.Not.Null, $"monitorIcons[{i}] ({PipStatusRows.Labels[i]}) is null.");
                Assert.That(icon.texture, Is.Not.Null, $"monitorIcons[{i}] texture is null.");
                Assert.AreEqual(18, icon.texture.width,
                    $"monitorIcons[{i}] width should be 18 (visPipRItem.trol 1285/1127, not 20x19 symbol 876).");
                Assert.AreEqual(20, icon.texture.height,
                    $"monitorIcons[{i}] height should be 20 (visPipRItem.trol 1285/1127, not 20x19 symbol 876).");
                Assert.IsFalse(invTextures.Contains(icon.texture),
                    $"monitorIcons[{i}] shares texture with inventoryRowIcons (symbol 876).");
            }

            // Frame 1 (HP '+') must contain opaque green pixels (symbol 876 frame 1 was blank).
            Color32[] hpPixels = LoadMonitorIconPixels("f001.png");
            bool hasGreenCross = false;
            for (int i = 0; i < hpPixels.Length; i++)
            {
                if (hpPixels[i].a > 128 && hpPixels[i].g > 100 && hpPixels[i].r < 80)
                {
                    hasGreenCross = true;
                    break;
                }
            }
            Assert.IsTrue(hasGreenCross, "f001.png (HP) should draw the green '+' cross, not an empty frame.");

            // Frame 10 (Caps bottle cap) must contain yellow pixels (symbol 876 frame 10 was a green star).
            Color32[] capsPixels = LoadMonitorIconPixels("f010.png");
            bool hasYellowCap = false;
            for (int i = 0; i < capsPixels.Length; i++)
            {
                if (capsPixels[i].a > 128 && capsPixels[i].r > 120 && capsPixels[i].g > 120 && capsPixels[i].b < 60)
                {
                    hasYellowCap = true;
                    break;
                }
            }
            Assert.IsTrue(hasYellowCap, "f010.png (Caps) should draw the yellow bottle cap.");
        }

        [Test]
        public void Composition_MonitorRowTemplate_IsClean151x25BackgroundShape()
        {
            PipBuckCompositionDefinition composition = Resources.Load<PipBuckCompositionDefinition>("UI/PipBuckComposition");
            Assert.That(composition, Is.Not.Null);
            Assert.That(composition.monitorRowTemplate, Is.Not.Null);
            Assert.AreEqual(151, composition.monitorRowTemplate.texture.width,
                "PipBuck_MonitorRow.png must be the 151x25 background shape (Steam 1272), not the 369x25 composite.");
            Assert.AreEqual(25, composition.monitorRowTemplate.texture.height);

            Assert.AreEqual(new Vector2(151f, 25f), PipBuckLayout.MonitorRowSize);
            Assert.LessOrEqual(PipBuckLayout.MonitorRowX + PipBuckLayout.MonitorRowSize.x, 161f,
                "Each row must fit inside the 161-px-wide `pr` panel.");
        }

        [Test]
        public void StatusMonitorView_BuildsAlignedRowsAndFormatsWithoutStraySpaces()
        {
            Assert.IsFalse(PipStatusMonitorView.ShowLabels,
                "ShowLabels should default to false now that authentic visPipRItem.trol icons are wired.");

            PipBuckCompositionDefinition composition = Resources.Load<PipBuckCompositionDefinition>("UI/PipBuckComposition");
            Assert.That(composition, Is.Not.Null);

            var panelGo = new GameObject("StatusPanel", typeof(RectTransform));
            _created.Add(panelGo);
            var panelRect = (RectTransform)panelGo.transform;

            var snapshot = PipStatusSnapshot.Minimal;
            snapshot.HasArmour = true;
            snapshot.ArmourHp = 100f;
            snapshot.ArmourMaxHp = 100f;
            snapshot.Caps = 42;

            var monitor = panelGo.AddComponent<PipStatusMonitorView>();
            monitor.Build(panelRect, composition, new StubStatusSource(snapshot), composition.terminalFont, null);
            monitor.Refresh();

            for (int i = 0; i < PipBuckLayout.MonitorRowCount; i++)
            {
                Transform rowTf = panelRect.Find("RItem" + i);
                Assert.That(rowTf, Is.Not.Null, $"Missing RItem{i}");
                var rowRect = (RectTransform)rowTf;
                Assert.AreEqual(new Vector2(151f, 25f), rowRect.sizeDelta);
                Assert.AreEqual(new Vector2(0f, 0.5f), rowRect.pivot);

                Transform iconTf = rowRect.Find("Icon");
                Assert.That(iconTf, Is.Not.Null, $"Missing Icon on RItem{i}");
                var iconRect = (RectTransform)iconTf;
                Assert.AreEqual(new Vector2(18f, 20f), iconRect.sizeDelta);

                Image iconImg = iconTf.GetComponent<Image>();
                Assert.AreSame(composition.monitorIcons[i], iconImg.sprite, $"Wrong icon sprite on RItem{i}");
                Assert.IsTrue(iconImg.enabled, $"Icon image should be enabled on RItem{i}");
            }

            Text hpText = panelRect.Find("RItem0/Value").GetComponent<Text>();
            Assert.AreEqual(PipBuckReadoutFormat.Value(100f, 100f), hpText.text);

            Text capsText = panelRect.Find("RItem9/Value").GetComponent<Text>();
            Assert.AreEqual(PipBuckReadoutFormat.Caps(42), capsText.text);
        }

        private Color32[] LoadMonitorIconPixels(string fileName)
        {
            string fullPath = Path.Combine(Application.dataPath, "_PFE", "Art", "UI", "Icons", "Monitor", fileName);
            Assert.IsTrue(File.Exists(fullPath), $"Expected monitor icon file at {fullPath}");
            byte[] bytes = File.ReadAllBytes(fullPath);
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            _created.Add(tex);
            Assert.IsTrue(tex.LoadImage(bytes), $"Failed to decode PNG {fullPath}");
            return tex.GetPixels32();
        }

        private sealed class StubStatusSource : IPipStatusSource
        {
            private readonly PipStatusSnapshot _snapshot;
            public StubStatusSource(PipStatusSnapshot snapshot) => _snapshot = snapshot;
            public PipStatusRow[] Snapshot() => PipStatusRows.Build(_snapshot);
        }
    }
}
