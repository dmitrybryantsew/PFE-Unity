using System;

namespace PFE.Mods.RandomRooms.Core
{
    /// <summary>
    /// Deterministic PRNG using xorshift32 algorithm.
    /// Bit-for-bit identical to the AS3 / Flash RandomRooms implementation.
    /// Zero UnityEngine or System.Random dependencies.
    /// </summary>
    public class RRSeed
    {
        public uint seed { get; }
        private uint _x;

        public RRSeed(uint s)
        {
            seed = s;
            _x = (s == 0) ? 1 : s;
        }

        /// <summary>
        /// Derive a new deterministic child PRNG stream isolated by a string label.
        /// Does not advance the state of the parent stream.
        /// </summary>
        public RRSeed Fork(string label)
        {
            uint h = seed ^ 0x9E3779B9u;
            for (int i = 0; i < label.Length; i++)
            {
                h ^= (uint)label[i];
                h ^= h << 13;
                h ^= h >> 17;
                h ^= h << 5;
            }
            return new RRSeed(h);
        }

        /// <summary>
        /// Allocation-free equivalent of <c>Fork(x + "," + y).Next()</c> — bit-for-bit identical
        /// without allocating a string or child <see cref="RRSeed"/>.
        /// </summary>
        public double NextAt(int x, int y)
        {
            uint h = seed ^ 0x9E3779B9u;
            h = FeedInt(h, x);
            h = FeedChar(h, ',');
            h = FeedInt(h, y);
            uint s = (h == 0) ? 1u : h;
            s ^= s << 13;
            s ^= s >> 17;
            s ^= s << 5;
            return (double)s / 4294967296.0;
        }

        private static uint FeedChar(uint h, char c)
        {
            h ^= (uint)c;
            h ^= h << 13;
            h ^= h >> 17;
            h ^= h << 5;
            return h;
        }

        private static uint FeedInt(uint h, int v)
        {
            if (v < 0)
            {
                h = FeedChar(h, '-');
                v = -v;
            }
            if (v >= 10)
            {
                if (v >= 100)
                {
                    if (v >= 1000)
                    {
                        string s = v.ToString();
                        for (int i = 0; i < s.Length; i++) h = FeedChar(h, s[i]);
                        return h;
                    }
                    h = FeedChar(h, (char)('0' + (v / 100)));
                    h = FeedChar(h, (char)('0' + ((v / 10) % 10)));
                    return FeedChar(h, (char)('0' + (v % 10)));
                }
                h = FeedChar(h, (char)('0' + (v / 10)));
                return FeedChar(h, (char)('0' + (v % 10)));
            }
            return FeedChar(h, (char)('0' + v));
        }

        /// <summary>
        /// Next pseudo-random double in range [0, 1).
        /// </summary>
        public double Next()
        {
            _x ^= _x << 13;
            _x ^= _x >> 17;
            _x ^= _x << 5;
            return (double)_x / 4294967296.0;
        }

        /// <summary>
        /// Next pseudo-random integer in range [0, n).
        /// </summary>
        public int NextInt(int n)
        {
            if (n <= 0) return 0;
            return (int)(Next() * n);
        }

        /// <summary>
        /// Previews the next n numbers for validation. Advances internal state.
        /// </summary>
        public double[] Preview(int n)
        {
            double[] result = new double[n];
            for (int i = 0; i < n; i++)
            {
                result[i] = Next();
            }
            return result;
        }
    }
}
