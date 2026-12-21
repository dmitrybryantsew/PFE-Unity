using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using PFE.Core.Rng;
using PFE.Data.Definitions;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Units;
using PFE.Entities.Weapons;
using PFE.Systems.Combat;
using PFE.Systems.Loot;
using PFE.Systems.Map;
using PFE.Systems.Security;
using PFE.Systems.Weapons;

namespace PFE.Tests.Editor.Entities.Enemies
{
    internal sealed class Block1ScriptedRng : IRngService
    {
        private readonly Queue<int> _ints;
        private readonly Queue<float> _floats;

        public Block1ScriptedRng(int[] ints = null, float[] floats = null)
        {
            _ints = new Queue<int>(ints ?? Array.Empty<int>());
            _floats = new Queue<float>(floats ?? Array.Empty<float>());
        }

        public int IntDraws { get; private set; }
        public int FloatDraws { get; private set; }

        public int Range(int minInclusive, int maxExclusive)
        {
            IntDraws++;
            return _ints.Count > 0 ? _ints.Dequeue() : minInclusive;
        }

        public float NextFloat()
        {
            FloatDraws++;
            return _floats.Count > 0 ? _floats.Dequeue() : 0f;
        }

        public uint NextUInt() => 0u;
        public int NextInt(int maxExclusive) => Range(0, maxExclusive);
        public float Range(float min, float max) => min;
        public bool Chance(float probability) => NextFloat() < probability;
        public void Shuffle<T>(IList<T> list) { }
        public IRngService GetStream(RngStream stream, int? salt = null) => this;
    }

    sealed class Block1NullProjectileFactory : IProjectileFactory
    {
        public Projectile Create(WeaponDefinition weapon, Vector3 position, Vector2 direction,
            float? penetrationOverride = null, float explRadiusMultiplier = 1f,
            Vector2? distExplTarget = null, bool fromWall = false, int lifetimeFramesOverride = 0)
            => null;

        public Projectile Create(Projectile prefab, Vector3 position, Quaternion rotation,
            float damage, float speed, Vector2 direction, float gravityScale = 0f)
            => null;

        public void Prewarm() { }
    }

    public class Block1TestArmedShooterController : ArmedShooterController
    {
        public WeaponDefinition TestWeapon;

        protected override bool TryGetWeaponDefinition(string weaponId, out WeaponDefinition definition)
        {
            if (TestWeapon != null && string.Equals(weaponId, TestWeapon.weaponId, StringComparison.Ordinal))
            {
                definition = TestWeapon;
                return true;
            }

            definition = null;
            return false;
        }
    }

    public static class Block1TestFiles
    {
        public static string FindAssetUnderProject(string relativeAssetPath)
        {
            foreach (string root in CandidateRoots())
            {
                string candidate = Path.Combine(root, "Assets", relativeAssetPath);
                if (File.Exists(candidate)) return candidate;
            }

            return null;
        }

        public static string FindAllDataAs()
        {
            foreach (string root in CandidateRoots())
            {
                string[] candidates =
                {
                    Path.Combine(root, "pfe", "scripts", "fe", "AllData.as"),
                    Path.Combine(root, "pfeToUnity", "pfe", "scripts", "fe", "AllData.as"),
                    Path.Combine(root, "..", "pfe", "scripts", "fe", "AllData.as"),
                    Path.Combine(root, "..", "pfeToUnity", "pfe", "scripts", "fe", "AllData.as"),
                };

                foreach (string candidate in candidates)
                {
                    if (File.Exists(candidate)) return Path.GetFullPath(candidate);
                }
            }

            return null;
        }

        static IEnumerable<string> CandidateRoots()
        {
            var roots = new List<string>();
            string cwd = Directory.GetCurrentDirectory();
            if (!string.IsNullOrEmpty(cwd)) roots.Add(cwd);
            if (!string.IsNullOrEmpty(AppContext.BaseDirectory)) roots.Add(AppContext.BaseDirectory);

            // Walk up from both so an assembly directory inside Library/Temp also finds the project root.
            foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            {
                if (string.IsNullOrEmpty(start)) continue;
                var dir = new DirectoryInfo(start);
                for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
                {
                    if (!string.IsNullOrEmpty(dir.FullName)) roots.Add(dir.FullName);
                }
            }

            try
            {
                string dataPath = Application.dataPath;
                if (!string.IsNullOrEmpty(dataPath))
                {
                    string unityRoot = Directory.GetParent(dataPath)?.FullName;
                    if (!string.IsNullOrEmpty(unityRoot)) roots.Add(unityRoot);
                }
            }
            catch (Exception)
            {
                // Offline host: no Unity ECall.
            }

            return roots;
        }
    }

    [TestFixture]
    public class UnitFamilyInheritanceBlock1Tests
    {
        private const string SyntheticSource =
            "<unit id='raider' fraction='2' cat='2'>\n" +
            "\t<move brake='0.3' levit_max='60' damwall='25'/>\n" +
            "\t<comb skill='0.8' aqual='0.5' damage='8' levitatk='0'/>\n" +
            "\t<vis noise='600' replic='raider'/>\n" +
            "\t<param overlook='0' blood='1' pony='1' hero='raider' hbonus='1' izvrat='1'/>\n" +
            "\t<un dist='500'/>\n" +
            "</unit>\n" +
            "<unit id='raiderA' cont='raider' xp='100' cat='3' parent='raider'>\n" +
            "\t<move speed='4' brake='1'/>\n" +
            "\t<comb hp='50' skill='1.2' levitatk='1'/>\n" +
            "\t<vis blit='sprRaiderA' telecolor='0xFF9900'/>\n" +
            "\t<un dist='700' gren='1'/>\n" +
            "</unit>\n" +
            "<unit id='raiderB' cont='raider' xp='100' cat='3' parent='raider'>\n" +
            "\t<comb hp='40' damage='10'/>\n" +
            "</unit>\n" +
            "<unit id='raiderC' cont='raider' xp='100' cat='3' parent='raider'>\n" +
            "\t<param blood='2'/>\n" +
            "</unit>";

        private static void Destroy(UnitDefinition unit)
        {
            if (unit != null) UnityEngine.Object.DestroyImmediate(unit);
        }

        [Test]
        public void ParentAttributesInheritUnlessTheVariantOverridesThem()
        {
            Dictionary<string, string> nodes = UnitNodeExtractor.ExtractAllNodes(SyntheticSource);
            string own = nodes["raiderA"];
            string merged = UnitFamilyInheritance.BuildMergedContent("raiderA", "raider", own, nodes);

            UnitDefinition unit = ScriptableObject.CreateInstance<UnitDefinition>();
            try
            {
                UnitFamilyInheritance.ApplyToDefinition(unit, merged);

                Assert.AreEqual(25, unit.wallDamage, "inherited <move damwall='25'/>");
                Assert.AreEqual(1f, unit.braking, 1e-4f, "own brake='1' overrides family 0.3");
                Assert.AreEqual(1.2f, unit.skill, 1e-4f, "own skill='1.2' overrides family 0.8");
                Assert.AreEqual(1f, unit.levitAttack, 1e-4f, "own levitatk='1' overrides family 0");
                Assert.AreEqual(600, unit.noiseRun, "family <vis noise='600'/> when own declares none");
                Assert.AreEqual(700, unit.aiDistance, "own <un dist='700'/>");
                Assert.IsTrue(unit.hasGrenades, "own <un gren='1'/>");
                Assert.AreEqual(BloodType.Red, unit.bloodType, "family <param blood='1'/>");
                Assert.IsTrue(unit.hasHeroBonus, "family hbonus='1'");
                Assert.IsTrue(unit.izvrat, "family izvrat='1'");
                Assert.AreEqual("raider", unit.heroType, "family hero='raider'");
                AssertColor(new Color(1f, 0.6f, 0f, 1f), unit.teleportColor, "own 0xFF9900");

                UnitVulnerabilityData vuln = UnitVulnerabilityParser.Parse(own, "raiderA", unit.bloodType);
                Assert.AreEqual(1f, vuln.vulnerabilities.bleed, 1e-4f,
                    "inherited blood=1 keeps D_BLEED at the neutral 1");
            }
            finally
            {
                Destroy(unit);
            }
        }

        [Test]
        public void FamilyOnlyPositionsInheritEveryListedField()
        {
            Dictionary<string, string> nodes = UnitNodeExtractor.ExtractAllNodes(SyntheticSource);
            string own = nodes["raiderB"];
            string merged = UnitFamilyInheritance.BuildMergedContent("raiderB", "raider", own, nodes);

            UnitDefinition unit = ScriptableObject.CreateInstance<UnitDefinition>();
            try
            {
                UnitFamilyInheritance.ApplyToDefinition(unit, merged);

                Assert.AreEqual(25, unit.wallDamage);
                Assert.AreEqual(0.3f, unit.braking, 1e-4f);
                Assert.AreEqual(0.8f, unit.skill, 1e-4f);
                Assert.AreEqual(0f, unit.levitAttack, 1e-4f);
                Assert.AreEqual(600, unit.noiseRun);
                Assert.AreEqual(500, unit.aiDistance);
                Assert.IsFalse(unit.hasGrenades);
                Assert.AreEqual(BloodType.Red, unit.bloodType);
                Assert.IsTrue(unit.hasHeroBonus);
                Assert.IsTrue(unit.izvrat);
                Assert.AreEqual("raider", unit.heroType);
                AssertColor(Color.white, unit.teleportColor, "no telecolor anywhere");

                UnitVulnerabilityData vuln = UnitVulnerabilityParser.Parse(own, "raiderB", unit.bloodType);
                Assert.AreEqual(1f, vuln.vulnerabilities.bleed, 1e-4f);
            }
            finally
            {
                Destroy(unit);
            }
        }

        [Test]
        public void OwnParamOverrideWinsOverTheParent()
        {
            Dictionary<string, string> nodes = UnitNodeExtractor.ExtractAllNodes(SyntheticSource);
            string own = nodes["raiderC"];
            string merged = UnitFamilyInheritance.BuildMergedContent("raiderC", "raider", own, nodes);

            UnitDefinition unit = ScriptableObject.CreateInstance<UnitDefinition>();
            try
            {
                UnitFamilyInheritance.ApplyToDefinition(unit, merged);
                Assert.AreEqual(BloodType.Green, unit.bloodType, "own blood='2' overrides parent blood='1'");
            }
            finally
            {
                Destroy(unit);
            }
        }

        [Test]
        public void LevitAttackDefaultsToOne_WhenTheCombNodeOmitsIt()
        {
            UnitDefinition unit = ScriptableObject.CreateInstance<UnitDefinition>();
            try
            {
                UnitFamilyInheritance.ApplyToDefinition(unit, "<comb damage='5'/>");
                Assert.AreEqual(1f, unit.levitAttack, 1e-4f, "AS3 Unit.as:200 default levitAttack = 1");
            }
            finally
            {
                Destroy(unit);
            }
        }

        [Test]
        public void HexColorParser_ReadsRgbAndArgb()
        {
            Assert.IsTrue(UnitFamilyInheritance.TryParseHexColor("0xFF9900", out Color rgb));
            AssertColor(new Color(1f, 0.6f, 0f, 1f), rgb, "0xFF9900");

            Assert.IsTrue(UnitFamilyInheritance.TryParseHexColor("0x80FF0000", out Color argb));
            AssertColor(new Color(1f, 0f, 0f, 128f / 255f), argb, "0xAARRGGBB");

            Assert.IsFalse(UnitFamilyInheritance.TryParseHexColor("not-a-color", out _));
        }

        [Test]
        public void RealAllData_ParsesRaidersAndSlaversWithFamilyInheritance()
        {
            string path = Block1TestFiles.FindAllDataAs();
            if (path == null)
            {
                Assert.Ignore("AllData.as is not present beside this project; synthetic merge tests still ran.");
            }

            Dictionary<string, string> nodes = UnitNodeExtractor.ExtractAllNodes(File.ReadAllText(path));
            Assert.IsTrue(nodes.ContainsKey("raider"));
            Assert.IsTrue(nodes.ContainsKey("raider1"));
            Assert.IsTrue(nodes.ContainsKey("raider8"));
            Assert.IsTrue(nodes.ContainsKey("slaver1"));

            UnitDefinition raider1 = ParseFromNodes(nodes, "raider1", "raider");
            try
            {
                Assert.AreEqual(600, raider1.noiseRun);
                Assert.AreEqual(BloodType.Red, raider1.bloodType);
                Assert.AreEqual(1f, UnitVulnerabilityParser.Parse(nodes["raider1"], "raider1", raider1.bloodType)
                    .vulnerabilities.bleed, 1e-4f);
                Assert.AreEqual(0.3f, raider1.braking, 1e-4f);
                Assert.AreEqual(0.8f, raider1.skill, 1e-4f);
                Assert.AreEqual(500, raider1.aiDistance);
                Assert.AreEqual(25, raider1.wallDamage);
                Assert.AreEqual(0f, raider1.levitAttack, 1e-4f);
                Assert.IsTrue(raider1.hasHeroBonus);
                Assert.IsTrue(raider1.izvrat);
                Assert.AreEqual("raider", raider1.heroType);
            }
            finally
            {
                Destroy(raider1);
            }

            UnitDefinition raider8 = ParseFromNodes(nodes, "raider8", "raider");
            try
            {
                Assert.AreEqual(0.8f, raider8.skill, 1e-4f);
                Assert.AreEqual(0.5f, raider8.armourQuality, 1e-4f);
                Assert.AreEqual(500, raider8.aiDistance);
                Assert.AreEqual(0f, raider8.levitAttack, 1e-4f, "raider8 inherits family levitatk='0'");
                AssertColor(new Color(1f, 1f, 0f, 1f), raider8.teleportColor, "raider8 0xFFFF00");
            }
            finally
            {
                Destroy(raider8);
            }

            UnitDefinition raider9 = ParseFromNodes(nodes, "raider9", "raider");
            try
            {
                Assert.AreEqual(700, raider9.aiDistance);
                Assert.IsTrue(raider9.hasGrenades);
                AssertColor(new Color(1f, 0f, 0f, 1f), raider9.teleportColor, "raider9 0xFF0000");
            }
            finally
            {
                Destroy(raider9);
            }

            UnitDefinition slaver1 = ParseFromNodes(nodes, "slaver1", "slaver");
            try
            {
                Assert.AreEqual(35, slaver1.wallDamage);
                Assert.AreEqual(600, slaver1.noiseRun);
                Assert.AreEqual(BloodType.Red, slaver1.bloodType);
                Assert.AreEqual(1f, UnitVulnerabilityParser.Parse(nodes["slaver1"], "slaver1", slaver1.bloodType)
                    .vulnerabilities.bleed, 1e-4f);
                Assert.AreEqual(1f, slaver1.braking, 1e-4f, "slaver1 authors brake='1'");
                Assert.AreEqual(0f, slaver1.levitAttack, 1e-4f);
                Assert.IsTrue(slaver1.hasHeroBonus);
                Assert.IsTrue(slaver1.izvrat);
                Assert.AreEqual("slaver", slaver1.heroType);
            }
            finally
            {
                Destroy(slaver1);
            }

            UnitDefinition slaver2 = ParseFromNodes(nodes, "slaver2", "slaver");
            try
            {
                Assert.AreEqual(0.3f, slaver2.braking, 1e-4f, "slaver2 inherits family brake 0.3");
                AssertColor(new Color(1f, 0f, 0f, 1f), slaver2.teleportColor, "slaver2 0xFF0000");
            }
            finally
            {
                Destroy(slaver2);
            }
        }

        static UnitDefinition ParseFromNodes(Dictionary<string, string> nodes, string id, string parentId)
        {
            string merged = UnitFamilyInheritance.BuildMergedContent(id, parentId, nodes[id], nodes);
            var unit = ScriptableObject.CreateInstance<UnitDefinition>();
            UnitFamilyInheritance.ApplyToDefinition(unit, merged);
            return unit;
        }

        static void AssertColor(Color expected, Color actual, string message)
        {
            Assert.AreEqual(expected.r, actual.r, 1e-3f, message + " r");
            Assert.AreEqual(expected.g, actual.g, 1e-3f, message + " g");
            Assert.AreEqual(expected.b, actual.b, 1e-3f, message + " b");
            Assert.AreEqual(expected.a, actual.a, 1e-3f, message + " a");
        }

        [Test]
        public void ShippedUnitAssets_MatchTheImportedFamilyValues()
        {
            const string raiderPath = "_PFE/Data/Resources/Units/";

            AssertYamlFloat(raiderPath + "raider.asset", "wallDamage", 25);
            AssertYamlFloat(raiderPath + "raider.asset", "hasHeroBonus", 1);
            AssertYamlFloat(raiderPath + "raider.asset", "izvrat", 1);
            AssertYamlFloat(raiderPath + "raider.asset", "levitAttack", 0);

            AssertYamlFloat(raiderPath + "raider1.asset", "noiseRun", 600);
            AssertYamlFloat(raiderPath + "raider1.asset", "bloodType", 1);
            AssertYamlFloat(raiderPath + "raider1.asset", "bleed", 1);
            AssertYamlFloat(raiderPath + "raider1.asset", "hasHeroBonus", 1);
            AssertYamlFloat(raiderPath + "raider1.asset", "izvrat", 1);
            AssertYamlFloat(raiderPath + "raider1.asset", "wallDamage", 25);
            AssertYamlFloat(raiderPath + "raider1.asset", "levitAttack", 0);
            AssertYamlFloat(raiderPath + "raider1.asset", "braking", 0.3f);
            AssertYamlFloat(raiderPath + "raider1.asset", "skill", 0.8f);
            AssertYamlFloat(raiderPath + "raider1.asset", "aiDistance", 500);
            AssertYamlFloat(raiderPath + "raider1.asset", "armourQuality", 0.5f);
            AssertYamlString(raiderPath + "raider1.asset", "heroType", "raider");

            AssertYamlFloat(raiderPath + "raider2.asset", "braking", 1f);
            AssertYamlColor(raiderPath + "raider2.asset", "teleportColor", 1f, 0.6f, 0f, 1f);
            AssertYamlFloat(raiderPath + "raider6.asset", "skill", 1f);
            AssertYamlFloat(raiderPath + "raider7.asset", "skill", 1.2f);
            AssertYamlFloat(raiderPath + "raider7.asset", "armourQuality", 0.75f);

            AssertYamlFloat(raiderPath + "raider8.asset", "armor", 0f);
            AssertYamlFloat(raiderPath + "raider8.asset", "magicArmor", 5f);
            AssertYamlFloat(raiderPath + "raider8.asset", "skill", 0.8f);
            AssertYamlFloat(raiderPath + "raider8.asset", "armourQuality", 0.5f);
            AssertYamlColor(raiderPath + "raider8.asset", "teleportColor", 1f, 1f, 0f, 1f);

            AssertYamlFloat(raiderPath + "raider9.asset", "aiDistance", 700f);
            AssertYamlFloat(raiderPath + "raider9.asset", "hasGrenades", 1f);
            AssertYamlColor(raiderPath + "raider9.asset", "teleportColor", 1f, 0f, 0f, 1f);

            AssertYamlFloat(raiderPath + "slaver.asset", "wallDamage", 35f);
            AssertYamlFloat(raiderPath + "slaver.asset", "hasHeroBonus", 1f);
            AssertYamlFloat(raiderPath + "slaver.asset", "izvrat", 1f);
            AssertYamlFloat(raiderPath + "slaver.asset", "levitAttack", 0f);

            AssertYamlFloat(raiderPath + "slaver1.asset", "noiseRun", 600f);
            AssertYamlFloat(raiderPath + "slaver1.asset", "bloodType", 1f);
            AssertYamlFloat(raiderPath + "slaver1.asset", "bleed", 1f);
            AssertYamlFloat(raiderPath + "slaver1.asset", "hasHeroBonus", 1f);
            AssertYamlFloat(raiderPath + "slaver1.asset", "izvrat", 1f);
            AssertYamlFloat(raiderPath + "slaver1.asset", "wallDamage", 35f);
            AssertYamlFloat(raiderPath + "slaver1.asset", "levitAttack", 0f);
            AssertYamlFloat(raiderPath + "slaver1.asset", "braking", 1f);
            AssertYamlString(raiderPath + "slaver1.asset", "heroType", "slaver");

            AssertYamlFloat(raiderPath + "slaver2.asset", "braking", 0.3f);
            AssertYamlColor(raiderPath + "slaver2.asset", "teleportColor", 1f, 0f, 0f, 1f);
            AssertYamlFloat(raiderPath + "slaver3.asset", "braking", 1f);
            AssertYamlColor(raiderPath + "slaver3.asset", "teleportColor", 1f, 0.8f, 0f, 1f);
            AssertYamlFloat(raiderPath + "slaver4.asset", "skill", 1.2f);
            AssertYamlFloat(raiderPath + "slaver4.asset", "aiDistance", 500f);
            AssertYamlColor(raiderPath + "slaver6.asset", "teleportColor", 1f, 1f / 3f, 1f, 1f);

            AssertYamlFloat(raiderPath + "bossraider.asset", "wallDamage", 25f);
            AssertYamlFloat(raiderPath + "bossraider1.asset", "wallDamage", 25f);
            AssertYamlFloat(raiderPath + "bossraider1.asset", "armourQuality", 0.25f);
            AssertYamlFloat(raiderPath + "bossraider1.asset", "isPony", 1f);

            AssertYamlFloat(raiderPath + "captive.asset", "isInvulnerable", 1f);
            AssertYamlFloat(raiderPath + "captive.asset", "isNpc", 1f);
            AssertYamlFloat(raiderPath + "captive.asset", "canActivateTraps", 0f);
        }

        static string ReadAsset(string relativePath)
        {
            string path = Block1TestFiles.FindAssetUnderProject(relativePath);
            Assert.IsNotNull(path, "Cannot locate Assets/" + relativePath);
            return File.ReadAllText(path);
        }

        static string YamlValue(string assetText, string key)
        {
            Match match = Regex.Match(assetText,
                @"(?m)^[ \t]+" + Regex.Escape(key) + @":[ \t]*([^\r\n]*)\r?$");
            Assert.IsTrue(match.Success, "Asset is missing serialized field '" + key + "'");
            return match.Groups[1].Value.Trim();
        }

        static void AssertYamlFloat(string relativePath, string key, float expected)
        {
            string raw = YamlValue(ReadAsset(relativePath), key);
            Assert.IsTrue(float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float actual),
                $"{relativePath}: '{key}' is not a float: '{raw}'");
            Assert.AreEqual(expected, actual, 1e-3f, $"{relativePath}: {key}");
        }

        static void AssertYamlString(string relativePath, string key, string expected)
        {
            Assert.AreEqual(expected, YamlValue(ReadAsset(relativePath), key), $"{relativePath}: {key}");
        }

        static void AssertYamlColor(string relativePath, string key, float r, float g, float b, float a)
        {
            string raw = YamlValue(ReadAsset(relativePath), key);
            AssertColor(new Color(r, g, b, a), ParseUnityColor(raw), $"{relativePath}: {key} = {raw}");
        }

        static Color ParseUnityColor(string raw)
        {
            Match match = Regex.Match(raw,
                @"r:\s*([-0-9.eE+]+)\s*,\s*g:\s*([-0-9.eE+]+)\s*,\s*b:\s*([-0-9.eE+]+)\s*,\s*a:\s*([-0-9.eE+]+)");
            Assert.IsTrue(match.Success, "Unparseable Unity color: " + raw);
            return new Color(
                float.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
                float.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
                float.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture),
                float.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture));
        }
    }

    [TestFixture]
    public class SlaverReinforcementBlock1Tests
    {
        [Test]
        public void SlaverResolver_ClampsTrAboveSixToSlaver1()
        {
            Assert.AreEqual("slaver1", UnitVariantResolver.ResolveSpawnId(
                "slaver", 0f, new Block1ScriptedRng(), UnitVariantResolver.NoContext, placementTr: "7"));
            Assert.AreEqual("slaver1", UnitVariantResolver.ResolveSpawnId(
                "slaver", 0f, new Block1ScriptedRng(), UnitVariantResolver.NoContext, placementTr: "99"));
            Assert.AreEqual("slaver1", UnitVariantResolver.ResolveSpawnId(
                "slaver", 0f, new Block1ScriptedRng(), UnitVariantResolver.NoContext, placementTr: "0"));
            Assert.AreEqual("slaver6", UnitVariantResolver.ResolveSpawnId(
                "slaver", 0f, new Block1ScriptedRng(), UnitVariantResolver.NoContext, placementTr: "6"));
        }

        [Test]
        public void SlaverFamilyId_ResolvesToAVariant_NotTheTemplate()
        {
            for (int n = 1; n <= 6; n++)
            {
                string resolved = UnitVariantResolver.ResolveSpawnId(
                    "slaver", 18f, new Block1ScriptedRng(ints: new[] { n }), UnitVariantResolver.NoContext);
                Assert.AreEqual("slaver" + n, resolved);
                Assert.AreNotEqual("slaver", resolved);
            }
        }

        [Test]
        public void ResolveReinforcementUnitId_SlaverFamily_ResolvesToSlaverVariants()
        {
            MethodInfo method = typeof(SecurityRuntime).GetMethod(
                "ResolveReinforcementUnitId", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(method, "ResolveReinforcementUnitId not found — has it been renamed?");

            IRngService previous = SecurityRuntime.Rng;
            try
            {
                var room = new RoomInstance
                {
                    id = "slavers_den",
                    difficulty = new RoomDifficulty { baseDifficulty = 18f },
                };

                for (int n = 1; n <= 6; n++)
                {
                    SecurityRuntime.SetRngForTests(new Block1ScriptedRng(ints: new[] { n }));
                    string resolved = (string)method.Invoke(null, new object[] { "slaver", room });
                    Assert.AreEqual("slaver" + n, resolved,
                        "a slaver den marker naming the family must spawn slaver1..6, never the bare template");
                    Assert.AreNotEqual("slaver", resolved);
                }

                var concreteRng = new Block1ScriptedRng();
                SecurityRuntime.SetRngForTests(concreteRng);
                Assert.AreEqual("slaver2", (string)method.Invoke(null, new object[] { "slaver2", room }));
                Assert.AreEqual("raider3", (string)method.Invoke(null, new object[] { "raider3", room }));
                Assert.AreEqual(0, concreteRng.IntDraws + concreteRng.FloatDraws,
                    "concrete unit ids pass through unchanged and consume no draw");
            }
            finally
            {
                SecurityRuntime.SetRngForTests(previous);
            }
        }
    }

    [TestFixture]
    public class HeroWeaponVariantBlock1Tests
    {
        [Test]
        public void HeroWeaponVariant_UpgradesTheLiveMountDefinition()
        {
            WeaponDefinition weapon = ScriptableObject.CreateInstance<WeaponDefinition>();
            weapon.weaponId = "test_herogun";
            weapon.weaponType = WeaponType.Guns;
            weapon.baseDamage = 10f;
            weapon.rapid = 10f;
            weapon.maxDurability = 150;
            weapon.magazineSize = 10;
            weapon.ammoPerShot = 1;
            weapon.reloadTime = 1f;
            weapon.variant = WeaponVariantXml.Read(
                "<char maxhp='150' damage='10'/><char maxhp='250' damage='15'/>", 1);
            weapon.uniq = 100f;

            UnitDefinition def = ScriptableObject.CreateInstance<UnitDefinition>();
            def.id = "raider1";
            def.parentId = "raider";
            def.heroType = "raider";
            def.weaponKrep = 1;
            def.isStable = true;
            def.weapons = new[] { new WeaponChance("test_herogun", 1f, 0, false) };

            var go = new GameObject("HeroArmedShooterTest");
            try
            {
                Assert.IsTrue(weapon.variant.IsPresent, "precondition: the test weapon has a tier 1");

                go.AddComponent<Rigidbody2D>();
                go.AddComponent<BoxCollider2D>();
                var controller = go.AddComponent<Block1TestArmedShooterController>();
                controller.TestWeapon = weapon;
                controller.SetWeaponServices(new Block1NullProjectileFactory());
                controller.Initialize(def, new UnitStats(200f, 15f));

                Assert.AreEqual("test_herogun", controller.EquippedWeaponId, "precondition: the only candidate rolled");
                Assert.AreEqual(0, controller.HeldWeaponVariant, "precondition: tier 0 before setHero");
                Assert.IsNotNull(controller.WeaponMount, "precondition: initial mount exists");
                Assert.AreEqual(10f, controller.WeaponMount.Definition.baseDamage, 1e-3f);
                Assert.AreEqual(150, controller.WeaponMount.Definition.maxDurability);

                var placement = new UnitInstance { unitId = "raider1" };
                placement.attributes.Add(new MapObjectAttributeData { key = "hero", value = "1" });
                controller.ApplyPlacement(placement);

                Assert.AreEqual(1, controller.HeldWeaponVariant, "hero tier 1 must roll the uniq/2 upgrade");
                Assert.IsNotNull(controller.WeaponMount, "the mount was re-equipped at the hero tier");
                Assert.AreEqual(15f, controller.WeaponMount.Definition.baseDamage, 1e-3f,
                    "the live mount carries the ^1 effective definition, matching the dropped id");
                Assert.AreEqual(250, controller.WeaponMount.Definition.maxDurability);
                Assert.AreEqual("test_herogun^1",
                    EnemyWeaponDropRules.DropId(controller.EquippedWeaponId, controller.HeldWeaponVariant));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(def);
                UnityEngine.Object.DestroyImmediate(weapon);
            }
        }
    }

    [TestFixture]
    public class WallSlamSeedingBlock1Tests
    {
        [Test]
        public void Initialize_SeedsWallDamageFromDefinition_AndScalesWithLevel()
        {
            UnitDefinition def = ScriptableObject.CreateInstance<UnitDefinition>();
            def.id = "raider1";
            def.wallDamage = 25;

            var go = new GameObject("WallSlamSeededTarget");
            try
            {
                go.AddComponent<Rigidbody2D>();
                go.AddComponent<BoxCollider2D>();
                var unit = go.AddComponent<UnitController>();
                unit.Initialize(def, new UnitStats(500f, 100f));

                Assert.AreEqual(25f, unit.WallDamage, 1e-4f, "WallDamage seeded from <move damwall='25'>");
                Assert.AreEqual(25f, unit.ConfiguredWallDamage, 1e-4f);

                unit.SetThrowState(45, unit.ConfiguredWallDamage);
                float hpBefore = unit.CurrentHealth;
                unit.ApplyThrowWallImpact(UnitController.WallSideRight, new Vector2(24f, 0f));
                Assert.AreEqual(hpBefore - 50f, unit.CurrentHealth, 0.01f,
                    "24 px/frame / 12 * 25 = 50 physical wall-slam damage");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
                UnityEngine.Object.DestroyImmediate(def);
            }

            UnitDefinition scaledDef = ScriptableObject.CreateInstance<UnitDefinition>();
            scaledDef.id = "raider2";
            scaledDef.wallDamage = 25;
            var scaledGo = new GameObject("WallSlamScaledTarget");
            try
            {
                scaledGo.AddComponent<Rigidbody2D>();
                scaledGo.AddComponent<BoxCollider2D>();
                var unit = scaledGo.AddComponent<UnitController>();
                unit.SetSpawnLevel(10);
                unit.Initialize(scaledDef, new UnitStats(500f, 100f));

                Assert.AreEqual(25f * UnitLevelRules.WallDamageScale(10), unit.WallDamage, 1e-4f);
                Assert.AreEqual(35f, unit.ConfiguredWallDamage, 1e-4f,
                    "Unit.as:1622 damWall *= 1 + level * 0.04 (level 10 -> 1.4x)");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(scaledGo);
                UnityEngine.Object.DestroyImmediate(scaledDef);
            }
        }
    }
}
