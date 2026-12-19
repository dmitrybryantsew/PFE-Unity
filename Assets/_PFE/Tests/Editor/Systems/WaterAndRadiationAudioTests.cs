using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using NUnit.Framework;
using PFE.Character.Animation;
using PFE.Systems.Audio;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Systems
{
    /// <summary>
    /// Regression guards for water and radiation sounding:
    /// <list type="number">
    ///   <item><description>Every imported WAV under <c>Assets/_PFE/Data/Resources/Sounds</c> must
    ///     have frame-aligned PCM data and must not exhibit the SWF-extractor 8-bit-as-16-bit header
    ///     corruption that turned <c>geiger1..3.wav</c> and <c>break_metal.wav</c> into full-scale
    ///     ±32640 square-wave jitter.</description></item>
    ///   <item><description><c>CharacterAudioEventHandler</c> must map player water entry/exit to
    ///     AS3's <c>fall_water1</c> / <c>fall_water2</c> (<c>Unit.as:2670-2692</c>, Littlepip
    ///     <c>massa = 1.0</c>) rather than <c>fall_item_water</c>.</description></item>
    ///   <item><description><c>PlayerRadiationTicker</c> must pace <c>SimTick</c> with
    ///     <c>RadiationMath.ShouldRunCanonicalTick</c> so Geiger clicks and exposure stay at 30 Hz
    ///     under 60/90/120 Hz simulation rates.</description></item>
    /// </list>
    /// </summary>
    [TestFixture]
    public class WaterAndRadiationAudioTests
    {
        private const string RadiationTickerPath = "Entities/Player/PlayerRadiationTicker.cs";

        private static string SoundsRoot() =>
            Path.Combine(SourceLint.ProjectRoot(), "Assets", "_PFE", "Data", "Resources", "Sounds");

        [Test]
        public void AllSoundWavs_AreValidSignedPcm_WithoutEightBitHeaderCorruption()
        {
            string soundsRoot = SoundsRoot();
            Assert.That(Directory.Exists(soundsRoot), Is.True, "Sounds root missing: " + soundsRoot);

            string[] wavs = Directory.GetFiles(soundsRoot, "*.wav", SearchOption.AllDirectories);
            Assert.That(wavs.Length, Is.GreaterThan(0), "Expected imported WAV files under " + soundsRoot);

            var corrupted = new List<string>();
            foreach (string path in wavs)
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length < 44)
                {
                    corrupted.Add($"{Path.GetFileName(path)}: truncated header ({bytes.Length} bytes)");
                    continue;
                }

                ushort fmtTag = BitConverter.ToUInt16(bytes, 20);
                ushort channels = BitConverter.ToUInt16(bytes, 22);
                ushort bitsPerSample = BitConverter.ToUInt16(bytes, 34);
                if (fmtTag != 1 || channels == 0 || bitsPerSample == 0)
                {
                    continue;
                }

                if (!TryFindDataChunk(bytes, out int dataOffset, out int dataSize))
                {
                    corrupted.Add($"{Path.GetFileName(path)}: missing data chunk");
                    continue;
                }

                int frameBytes = channels * (bitsPerSample / 8);
                if (frameBytes > 0 && (dataSize % frameBytes) != 0)
                {
                    corrupted.Add($"{Path.GetFileName(path)}: data size {dataSize} not aligned to {frameBytes}-byte frame");
                    continue;
                }

                if (bitsPerSample == 16 && dataSize >= 40)
                {
                    int sampleCount = dataSize / 2;
                    double sumSqRaw = 0.0;
                    double sumSqFlipped = 0.0;
                    for (int i = 0; i < sampleCount; i++)
                    {
                        short raw = BitConverter.ToInt16(bytes, dataOffset + i * 2);
                        short flipped = unchecked((short)((ushort)raw ^ 0x8000));
                        sumSqRaw += (double)raw * raw;
                        sumSqFlipped += (double)flipped * flipped;
                    }

                    double rawRms = Math.Sqrt(sumSqRaw / sampleCount);
                    double flippedRms = Math.Sqrt(sumSqFlipped / sampleCount);
                    if (flippedRms < rawRms * 0.5)
                    {
                        corrupted.Add(
                            $"{Path.GetFileName(path)}: sign-bit-flipped / 8-bit-as-16-bit PCM " +
                            $"(raw RMS {rawRms:F0} vs flipped RMS {flippedRms:F0})");
                    }
                }
            }

            Assert.That(corrupted, Is.Empty,
                "Found corrupted WAV assets:\n" + string.Join("\n", corrupted));
        }

        [Test]
        public void GeigerWavs_HaveTrueUncompressedEightBitOriginDurations()
        {
            string soundDir = Path.Combine(SoundsRoot(), "sound");
            AssertWavSampleCount(Path.Combine(soundDir, "geiger1.wav"), expectedSamples: 440, expectedSampleRate: 11025);
            AssertWavSampleCount(Path.Combine(soundDir, "geiger2.wav"), expectedSamples: 3123, expectedSampleRate: 11025);
            AssertWavSampleCount(Path.Combine(soundDir, "geiger3.wav"), expectedSamples: 3184, expectedSampleRate: 11025);
        }

        [Test]
        public void CharacterAudioEventHandler_MapsPlayerWaterSplashesToAs3Clips()
        {
            MethodInfo mapMethod = typeof(CharacterAudioEventHandler).GetMethod(
                "MapEventToSound",
                BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(mapMethod, Is.Not.Null, "CharacterAudioEventHandler.MapEventToSound not found");

            Assert.That(mapMethod.Invoke(null, new object[] { AnimEvent.WaterEnter }), Is.EqualTo("fall_water1"),
                "Unit.as:2676 — Littlepip (massa=1.0 > 0.4) plays fall_water1 on water entry");
            Assert.That(mapMethod.Invoke(null, new object[] { AnimEvent.WaterExit }), Is.EqualTo("fall_water2"),
                "Unit.as:2691 — Littlepip (massa=1.0 > 0.4) plays fall_water2 on water exit");
        }

        [Test]
        public void PlayerRadiationTicker_PacesSimTickToCanonicalThirtyHz()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(RadiationTickerPath),
                "public void SimTick(int tickIndex)");

            Assert.That(body, Does.Contain("Step()"), "positive control");
            Assert.That(body, Does.Contain("RadiationMath.ShouldRunCanonicalTick"),
                "SimTick must pace radiation and geiger rolls to 30 Hz when SimClock runs at 60/90/120 Hz");
        }

        private static void AssertWavSampleCount(string path, int expectedSamples, int expectedSampleRate)
        {
            Assert.That(File.Exists(path), Is.True, "Missing WAV: " + path);
            byte[] bytes = File.ReadAllBytes(path);
            uint sampleRate = BitConverter.ToUInt32(bytes, 24);
            ushort bitsPerSample = BitConverter.ToUInt16(bytes, 34);
            Assert.That(TryFindDataChunk(bytes, out _, out int dataSize), Is.True);

            Assert.That(sampleRate, Is.EqualTo(expectedSampleRate), Path.GetFileName(path));
            Assert.That(bitsPerSample, Is.EqualTo(16), Path.GetFileName(path));
            Assert.That(dataSize, Is.EqualTo(expectedSamples * 2), Path.GetFileName(path));
        }

        private static bool TryFindDataChunk(byte[] bytes, out int dataOffset, out int dataSize)
        {
            int pos = 12;
            while (pos + 8 <= bytes.Length)
            {
                bool isData = bytes[pos] == (byte)'d'
                              && bytes[pos + 1] == (byte)'a'
                              && bytes[pos + 2] == (byte)'t'
                              && bytes[pos + 3] == (byte)'a';
                int chunkSize = BitConverter.ToInt32(bytes, pos + 4);
                if (isData)
                {
                    dataOffset = pos + 8;
                    dataSize = Math.Min(chunkSize, bytes.Length - dataOffset);
                    return true;
                }

                pos += 8 + chunkSize + (chunkSize & 1);
            }

            dataOffset = 0;
            dataSize = 0;
            return false;
        }
    }
}
