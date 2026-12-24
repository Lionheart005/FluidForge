using System;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>Deterministic SplitMix64 stream (no global state; identical seed + stream → identical sequence).</summary>
    public struct SealNoseRandom
    {
        private ulong _s;

        public SealNoseRandom(int seed, ulong stream = 0)
        {
            _s = unchecked((ulong)(uint)seed * 0x9E3779B97F4A7C15UL ^ (stream * 0xBF58476D1CE4E5B9UL + 0x632BE59BD9B4E019UL));
        }

        public ulong NextULong()
        {
            unchecked
            {
                ulong z = _s += 0x9E3779B97F4A7C15UL;
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                return z ^ (z >> 31);
            }
        }

        /// <summary>Uniform in [0, 1).</summary>
        public float NextFloat() => (NextULong() >> 40) * (1f / (1 << 24));

        /// <summary>Uniform in [0, 1) with double precision.</summary>
        public double NextDouble() => (NextULong() >> 11) * (1.0 / (1UL << 53));

        /// <summary>Uniform in [−1, 1).</summary>
        public float NextSigned() => 2f * NextFloat() - 1f;
    }
}
