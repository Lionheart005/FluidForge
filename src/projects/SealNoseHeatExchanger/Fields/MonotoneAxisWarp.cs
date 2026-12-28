using System;
using System.Numerics;
using FluidForge.Kernels.PicoGk.HeatExchanger;

namespace FluidForge.Projects.SealNoseHeatExchanger
{
    /// <summary>
    /// Separable, strictly monotone coordinate map <c>(X(x), Y(y), Z(z))</c> for a locally varying cell size WITHOUT the
    /// pivot drift of <c>ScaleField</c> (plan §5.4). Each axis carries a positive density <c>s(u) ∈ [0.6, 1.8]</c> given at
    /// evenly spaced knots over [bMin, bMax] (3 in x, 2 in y, 4 in z); between the knots s is linear, outside constant.
    /// The map is the exact (piecewise quadratic, C¹) integral <c>X(x) = c + ∫_c^x s(u) du</c>, anchored at the box centre c, so
    /// <c>dX/dx = s(x) ≥ 0.6 &gt; 0</c> → strictly monotone, never folds. s &gt; 1 ⇒ locally finer cells.
    /// <para>The wrapper is <b>raw</b> (a non-isometric warp): <c>XCrossManifoldField</c> normalises the result exactly once,
    /// so the separator wall keeps its exact thickness although the local cell size changes.</para>
    /// Immutable → thread-safe.
    /// </summary>
    public sealed class MonotoneAxisWarp : ITwoFluidField
    {
        public const float MinDensity = 0.6f;
        public const float MaxDensity = 1.8f;

        private readonly ITwoFluidField _inner;
        private readonly MonotoneMap1D _x, _y, _z;

        public MonotoneAxisWarp(ITwoFluidField inner, float[] scaleX, float[] scaleY, float[] scaleZ, Vector3 bMin, Vector3 bMax)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _x = new MonotoneMap1D(scaleX, bMin.X, bMax.X);
            _y = new MonotoneMap1D(scaleY, bMin.Y, bMax.Y);
            _z = new MonotoneMap1D(scaleZ, bMin.Z, bMax.Z);
        }

        public ITwoFluidField Inner => _inner;

        /// <summary>Warped coordinate (X(x), Y(y), Z(z)).</summary>
        public Vector3 Map(Vector3 p) => new(_x.Map(p.X), _y.Map(p.Y), _z.Map(p.Z));

        /// <summary>Local densities (dX/dx, dY/dy, dZ/dz).</summary>
        public Vector3 Density(Vector3 p) => new(_x.Density(p.X), _y.Density(p.Y), _z.Density(p.Z));

        public float Evaluate(Vector3 p) => _inner.Evaluate(Map(p));

        /// <summary>True if all densities are exactly 1 (identity map).</summary>
        public bool IsIdentity => _x.IsIdentity && _y.IsIdentity && _z.IsIdentity;

        /// <summary>One axis: piecewise-linear positive density, exact piecewise-quadratic integral anchored at the centre.</summary>
        public sealed class MonotoneMap1D
        {
            private readonly float[] _s, _cum;
            private readonly float _u0, _h, _centre, _cumCentre;

            public MonotoneMap1D(float[] density, float min, float max)
            {
                ArgumentNullException.ThrowIfNull(density);
                if (density.Length < 1) throw new ArgumentException("at least one density knot required", nameof(density));
                if (!(max > min)) { float c = 0.5f * (min + max); min = c - 0.5f; max = c + 0.5f; }
                _s = new float[density.Length];
                for (int i = 0; i < _s.Length; i++)
                    _s[i] = Math.Clamp(float.IsFinite(density[i]) ? density[i] : 1f, MinDensity, MaxDensity);
                _u0 = min;
                _h = _s.Length > 1 ? (max - min) / (_s.Length - 1) : (max - min);
                _cum = new float[_s.Length];
                for (int i = 1; i < _s.Length; i++) _cum[i] = _cum[i - 1] + 0.5f * (_s[i - 1] + _s[i]) * _h;
                _centre = 0.5f * (min + max);
                _cumCentre = Integral(_centre);
                IsIdentity = Array.TrueForAll(_s, v => v == 1f);
            }

            public bool IsIdentity { get; }

            public float Density(float u)
            {
                if (_s.Length == 1) return _s[0];
                float t = (u - _u0) / _h;
                if (t <= 0f) return _s[0];
                int n = _s.Length - 1;
                if (t >= n) return _s[n];
                int i = (int)t;
                float f = t - i;
                return _s[i] + (_s[i + 1] - _s[i]) * f;
            }

            /// <summary>∫_{u0}^{u} s (exact for the piecewise-linear density, linear continuation outside).</summary>
            private float Integral(float u)
            {
                if (_s.Length == 1) return _s[0] * (u - _u0);
                float t = (u - _u0) / _h;
                if (t <= 0f) return _s[0] * (u - _u0);
                int n = _s.Length - 1;
                if (t >= n) return _cum[n] + _s[n] * (u - (_u0 + n * _h));
                int i = (int)t;
                float f = t - i;
                return _cum[i] + _h * (_s[i] * f + 0.5f * (_s[i + 1] - _s[i]) * f * f);
            }

            public float Map(float u) => IsIdentity ? u : _centre + (Integral(u) - _cumCentre);
        }
    }

    /// <summary>
    /// Smooth local hot/cold bias for the spatial freedom of round B: a 3 × 2 × 4 node lattice (x fastest) over
    /// [bMin, bMax], trilinearly interpolated (coordinates clamped), node values limited to ±1.5 mm and the result softly
    /// limited by <c>1.5·tanh(b/1.5)</c>. Added to the RAW core field (positive → more hot volume); the single normalisation in
    /// <c>XCrossManifoldField</c> keeps the wall thickness. Immutable → thread-safe.
    /// </summary>
    public sealed class LocalBiasField
    {
        public const int Nx = 3, Ny = 2, Nz = 4;
        public const float LimitMm = 1.5f;

        private readonly float[] _v;
        private readonly Vector3 _min, _inv;

        public LocalBiasField(float[] biasMm, Vector3 bMin, Vector3 bMax)
        {
            ArgumentNullException.ThrowIfNull(biasMm);
            if (biasMm.Length != Nx * Ny * Nz) throw new ArgumentException($"biasMm must have {Nx * Ny * Nz} values (3×2×4, x fastest).", nameof(biasMm));
            _v = new float[biasMm.Length];
            for (int i = 0; i < _v.Length; i++) _v[i] = Math.Clamp(float.IsFinite(biasMm[i]) ? biasMm[i] : 0f, -LimitMm, LimitMm);
            Vector3 size = Vector3.Max(bMax - bMin, new Vector3(1e-3f));
            _min = bMin;
            _inv = new Vector3(Nx - 1, Ny - 1, Nz - 1) / size;
            IsZero = Array.TrueForAll(_v, x => x == 0f);
        }

        public bool IsZero { get; }

        public float Evaluate(Vector3 p)
        {
            if (IsZero) return 0f;
            Vector3 t = (p - _min) * _inv;
            float tx = Math.Clamp(t.X, 0f, Nx - 1), ty = Math.Clamp(t.Y, 0f, Ny - 1), tz = Math.Clamp(t.Z, 0f, Nz - 1);
            int i = Math.Min((int)tx, Nx - 2), j = Math.Min((int)ty, Ny - 2), k = Math.Min((int)tz, Nz - 2);
            float fx = tx - i, fy = ty - j, fz = tz - k;
            float V(int a, int b, int c) => _v[(c * Ny + b) * Nx + a];
            float c00 = V(i, j, k) + (V(i + 1, j, k) - V(i, j, k)) * fx;
            float c10 = V(i, j + 1, k) + (V(i + 1, j + 1, k) - V(i, j + 1, k)) * fx;
            float c01 = V(i, j, k + 1) + (V(i + 1, j, k + 1) - V(i, j, k + 1)) * fx;
            float c11 = V(i, j + 1, k + 1) + (V(i + 1, j + 1, k + 1) - V(i, j + 1, k + 1)) * fx;
            float c0 = c00 + (c10 - c00) * fy, c1 = c01 + (c11 - c01) * fy;
            float b = c0 + (c1 - c0) * fz;
            return LimitMm * MathF.Tanh(b / LimitMm);
        }

        /// <summary>Raw field + local bias (stays raw → normalised once downstream).</summary>
        public ITwoFluidField Apply(ITwoFluidField field) => IsZero ? field : TwoFluidOperators.Bias(field, Evaluate);
    }
}
