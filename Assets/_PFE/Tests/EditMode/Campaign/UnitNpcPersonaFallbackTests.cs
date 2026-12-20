using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PFE.Data.Definitions.Campaign;
using PFE.Entities.Units;
using PFE.Systems.Map;
using PFE.Systems.Trade;
using UnityEngine;

namespace PFE.Tests.EditMode.Campaign
{
    /// <summary>
    /// Pins the no-persona trader fallback: <c>UnitNPC.as:94-96</c> uses the unit id as <c>npcId</c>,
    /// <c>:146-155</c> draws the class default (<c>visualDoctor</c> / <c>visualVendor</c>), and
    /// <c>NPC.as:82-90</c> gives an XML-less trader a generated vendor and its <c>vr</c>/<c>doc</c>
    /// interaction.
    /// </summary>
    [TestFixture]
    public sealed class UnitNpcPersonaFallbackTests
    {
        private sealed class DictProvider : INpcDefinitionProvider
        {
            public readonly Dictionary<string, NpcDefinition> ById =
                new Dictionary<string, NpcDefinition>(System.StringComparer.Ordinal);

            public bool TryGetNpc(string npcId, out NpcDefinition definition)
            {
                if (string.IsNullOrEmpty(npcId)) { definition = null; return false; }
                return ById.TryGetValue(npcId, out definition);
            }
        }

        private readonly List<Object> _cleanup = new List<Object>();

        [SetUp]
        public void SetUp()
        {
            PFE.Core.SimAuthorityContext.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            for (int i = _cleanup.Count - 1; i >= 0; i--)
            {
                if (_cleanup[i] != null) Object.DestroyImmediate(_cleanup[i]);
            }
            _cleanup.Clear();
        }

        private NpcDefinition MakePersona(string npcId, string visualId, float scaleX = -0.3156f,
            float scaleY = 0.3156f)
        {
            NpcDefinition persona = ScriptableObject.CreateInstance<NpcDefinition>();
            persona.npcId = npcId;
            persona.visualId = visualId;
            persona.visualScaleX = scaleX;
            persona.visualScaleY = scaleY;
            _cleanup.Add(persona);
            return persona;
        }

        private DictProvider Provider()
        {
            return new DictProvider
            {
                ById =
                {
                    ["vendor_random"] = MakePersona("vendor_random", "Vendor"),
                    ["vendor_medic"] = MakePersona("vendor_medic", "Doctor"),
                    ["vendor_armor"] = MakePersona("vendor_armor", "VendorArmor")
                }
            };
        }

        private UnitNPCController Create(out GameObject go)
        {
            go = new GameObject("UnitNpcFallbackTest");
            _cleanup.Add(go);
            var controller = go.AddComponent<UnitNPCController>();
            controller.SetNpcProvider(Provider());
            return controller;
        }

        private static NpcActivationInput ResolveActivation(UnitNPCController controller)
        {
            MethodInfo method = typeof(UnitNPCController).GetMethod(
                "BuildActivationInput", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(method, "BuildActivationInput was renamed or removed.");

            object[] args = { null, null };
            return (NpcActivationInput)method.Invoke(controller, args);
        }

        [Test]
        public void SetPlacement_NoPersonaVendor_UsesUnitIdAndVendorDefaultArt()
        {
            UnitNPCController controller = Create(out _);
            controller.SetPlacement(new UnitInstance { unitId = "vendor" });

            Assert.AreEqual("vendor", controller.NpcId, "UnitNPC.as:94 — npcId falls back to the unit id.");
            Assert.IsNull(controller.Persona);
            Assert.IsNotNull(controller.ArtPersona);
            Assert.AreEqual("Vendor", controller.ArtPersona.visualId);
            Assert.Less(Mathf.Abs(controller.ArtPersona.VisualScale.x), 0.5f);
            Assert.Greater(Mathf.Abs(controller.ArtPersona.VisualScale.x), 0.1f);

            NpcActivationInput input = ResolveActivation(controller);
            Assert.IsTrue(input.HasVendor);
            Assert.AreEqual("vendor", input.VendorId);
            Assert.AreEqual("vr", input.NpcInter);
            Assert.AreEqual("trade", controller.ActionText);
        }

        [Test]
        public void SetPlacement_NoPersonaDoctor_UsesUnitIdAndDoctorDefaultArt()
        {
            UnitNPCController controller = Create(out _);
            controller.SetPlacement(new UnitInstance { unitId = "doctor" });

            Assert.AreEqual("doctor", controller.NpcId);
            Assert.IsNull(controller.Persona);
            Assert.IsNotNull(controller.ArtPersona);
            Assert.AreEqual("Doctor", controller.ArtPersona.visualId);
            Assert.Less(Mathf.Abs(controller.ArtPersona.VisualScale.x), 0.5f);

            NpcActivationInput input = ResolveActivation(controller);
            Assert.IsTrue(input.HasVendor);
            Assert.AreEqual("doctor", input.VendorId);
            Assert.AreEqual("doc", input.NpcInter);
            Assert.AreEqual("therapy", controller.ActionText);
        }

        [Test]
        public void SetPlacement_WithPersona_StillUsesThePersonaNotTheStandIn()
        {
            UnitNPCController controller = Create(out _);
            var placement = new UnitInstance { unitId = "npc" };
            placement.SetAttribute("npc", "vendor_armor");
            controller.SetPlacement(placement);

            Assert.AreEqual("vendor_armor", controller.NpcId);
            Assert.IsNotNull(controller.Persona);
            Assert.AreEqual("VendorArmor", controller.Persona.visualId);
            Assert.IsNull(controller.ArtPersona, "A resolved persona must not use the class default art.");
        }

        [Test]
        public void ApplyPersonaArt_SingleSpriteFallback_UsesVisualScale()
        {
            UnitNPCController controller = Create(out _);
            NpcDefinition persona = MakePersona("scaled_sprite", "ScaledSprite", -0.3156f, 0.3156f);
            // visualFrames is empty: ApplyPersonaArt takes the single-sprite fallback.
            var texture = new Texture2D(8, 8);
            _cleanup.Add(texture);
            Sprite sprite = Sprite.Create(texture, new Rect(0f, 0f, 8f, 8f), new Vector2(0.5f, 0.5f));
            _cleanup.Add(sprite);
            persona.visualSprite = sprite;
            controller.SetNpcProvider(new DictProvider { ById = { ["scaled_sprite"] = persona } });

            var placement = new UnitInstance { unitId = "npc" };
            placement.SetAttribute("npc", "scaled_sprite");
            controller.SetPlacement(placement);

            var rendererGo = new GameObject("Visual");
            _cleanup.Add(rendererGo);
            SpriteRenderer renderer = rendererGo.AddComponent<SpriteRenderer>();
            controller.SetVisualRenderer(renderer);

            Assert.AreEqual(persona.visualScaleX, renderer.transform.localScale.x, 0.0001f);
            Assert.AreEqual(persona.visualScaleY, renderer.transform.localScale.y, 0.0001f);
        }
    }
}
