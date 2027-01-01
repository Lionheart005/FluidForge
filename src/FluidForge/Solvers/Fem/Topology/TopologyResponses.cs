using System;
using System.Collections.Generic;

namespace FluidForge.Solvers.Fem.Topology
{
    /// <summary>
    /// Material volume of the free design voxels in mm³ on the nominal design, optionally with the repulsion term of an
    /// earlier solution (WP 7.5-FEM.2 C.1 / C.8): M = Σ_e v ξ_e (1 + μ ξ_e^prev). <see cref="RealVolume"/> always reports
    /// the real material volume without repulsion, which is what alternatives are compared by.
    /// </summary>
    public sealed class MaterialVolumeResponse : ITopologyResponse
    {
        private readonly double[]? _previous;

        public MaterialVolumeResponse(double repulsionMu = 0.0, double[]? previousPrintedDensity = null, string name = "MaterialVolume")
        {
            if (!double.IsFinite(repulsionMu) || repulsionMu < 0.0)
                throw new ArgumentOutOfRangeException(nameof(repulsionMu), "[CONFIG] Repulsion μ must be finite and >= 0.");
            RepulsionMu = previousPrintedDensity != null ? repulsionMu : 0.0;
            _previous = previousPrintedDensity;
            Name = name;
        }

        public string Name { get; }

        public TopologyDesignField Field => TopologyDesignField.Nominal;

        public bool NeedsMechanics => false;

        public double RepulsionMu { get; }

        public double Evaluate(TopologyResponseContext context, Span<double> sensitivity)
        {
            ArgumentNullException.ThrowIfNull(context);
            double[] xi = context.Density.Physical;
            bool[] nd = context.Grid.ActiveNonDesign;
            if (_previous != null && _previous.Length != xi.Length)
                throw new ArgumentException("PreviousPrintedDensity length must equal the number of active voxels.");
            double v = context.VoxelVolumeMm3;
            double sum = 0.0;
            bool grad = !sensitivity.IsEmpty;
            for (int e = 0; e < xi.Length; e++)
            {
                if (nd[e]) continue;
                double w = v * (1.0 + (_previous != null ? RepulsionMu * Math.Clamp(_previous[e], 0.0, 1.0) : 0.0));
                sum += w * xi[e];
                if (grad) sensitivity[e] += w;
            }
            return sum;
        }

        /// <summary>Real material volume of the free design voxels in mm³ (no repulsion term).</summary>
        public static double RealVolume(VoxelGrid grid, ReadOnlySpan<double> physicalDensity)
        {
            double v = grid.VoxelSizeMm * grid.VoxelSizeMm * grid.VoxelSizeMm, s = 0.0;
            for (int e = 0; e < physicalDensity.Length; e++)
                if (!grid.ActiveNonDesign[e]) s += v * physicalDensity[e];
            return s;
        }
    }

    /// <summary>
    /// Compliance c_l = f_lᵀ u_l (N·mm) of one load case with the exact self-weight sensitivity (no extra solve):
    /// dc/dξ_e = −E'(ξ_e) u_eᵀ K₀ u_e + 2 u_eᵀ ∂f_e/∂ξ_e.
    /// </summary>
    public sealed class ComplianceResponse : ITopologyResponse
    {
        public ComplianceResponse(int loadCase, string name)
        {
            if (loadCase < 0) throw new ArgumentOutOfRangeException(nameof(loadCase));
            LoadCase = loadCase;
            Name = name;
        }

        public string Name { get; }

        public int LoadCase { get; }

        public TopologyDesignField Field => TopologyDesignField.Mechanics;

        public bool NeedsMechanics => true;

        public double Evaluate(TopologyResponseContext context, Span<double> sensitivity)
        {
            TopologyMechanics m = context.RequireMechanics(Name);
            double[] u = m.Results[LoadCase].Displacement;
            double[] f = m.Force[LoadCase];
            double c = 0.0;
            for (int i = 0; i < u.Length; i++) c += f[i] * u[i];
            if (!sensitivity.IsEmpty)
            {
                m.AddStiffnessTerm(u, u, -1.0, sensitivity);
                m.AddLoadTerm(LoadCase, u, 2.0, sensitivity);
            }
            return c;
        }
    }

    /// <summary>
    /// Linear displacement functional r = aᵀ u_l (mm) with the general adjoint sensitivity: K λ = −a,
    /// dr/dξ_e = λᵀ(∂K/∂ξ_e u − ∂f/∂ξ_e). <see cref="AtLoadZone"/> gives the force-weighted displacement of the loaded
    /// zone in load direction, r = f_surfᵀ u / |Σ f_surf|.
    /// </summary>
    public sealed class DisplacementResponse : ITopologyResponse
    {
        private readonly double[] _selector;
        private double[]? _lastAdjoint;

        public DisplacementResponse(int loadCase, double[] selector, string name)
        {
            if (loadCase < 0) throw new ArgumentOutOfRangeException(nameof(loadCase));
            _selector = selector ?? throw new ArgumentNullException(nameof(selector));
            LoadCase = loadCase;
            Name = name;
        }

        public string Name { get; }

        public int LoadCase { get; }

        public TopologyDesignField Field => TopologyDesignField.Mechanics;

        public bool NeedsMechanics => true;

        /// <summary>Selection vector a (3 per node, build frame).</summary>
        public ReadOnlySpan<double> Selector => _selector;

        /// <summary>
        /// Force-weighted displacement of the loaded zone in load direction of <paramref name="loadCase"/>
        /// (surface loads only). Returns null when the load case has no surface load (pure self-weight case).
        /// </summary>
        public static DisplacementResponse? AtLoadZone(VoxelLoadCase loadCase, int loadCaseIndex, string name)
        {
            ArgumentNullException.ThrowIfNull(loadCase);
            double[] fs = loadCase.SurfaceLoad;
            double rx = 0, ry = 0, rz = 0;
            for (int n = 0; n < fs.Length / 3; n++)
            {
                if (loadCase.FixedDofs[3 * n] && loadCase.FixedDofs[3 * n + 1] && loadCase.FixedDofs[3 * n + 2]) continue;
                rx += fs[3 * n]; ry += fs[3 * n + 1]; rz += fs[3 * n + 2];
            }
            double norm = Math.Sqrt(rx * rx + ry * ry + rz * rz);
            if (!(norm > 0.0)) return null;
            var a = new double[fs.Length];
            for (int i = 0; i < fs.Length; i++) a[i] = loadCase.FixedDofs[i] ? 0.0 : fs[i] / norm;
            return new DisplacementResponse(loadCaseIndex, a, name);
        }

        public double Evaluate(TopologyResponseContext context, Span<double> sensitivity)
        {
            TopologyMechanics m = context.RequireMechanics(Name);
            double[] u = m.Results[LoadCase].Displacement;
            if (u.Length != _selector.Length) throw new InvalidOperationException($"Displacement response '{Name}': selector length mismatch.");
            double r = 0.0;
            for (int i = 0; i < u.Length; i++) r += _selector[i] * u[i];
            if (!sensitivity.IsEmpty)
            {
                var rhs = new double[_selector.Length];
                for (int i = 0; i < rhs.Length; i++) rhs[i] = -_selector[i];
                double[] lambda = m.Solve(LoadCase, rhs, _lastAdjoint);
                _lastAdjoint = lambda;
                m.AddStiffnessTerm(lambda, u, 1.0, sensitivity);
                m.AddLoadTerm(LoadCase, lambda, -1.0, sensitivity);
            }
            return r;
        }
    }

    /// <summary>
    /// Support deficit of NonDesign voxels that pass through the printability filter
    /// (<see cref="TopologyFilterOptions.SupportNonDesignOverhangs"/>): r = Σ (1 − ξ_i) / N over those voxels. Keeping it
    /// small forces the grower to support NonDesign overhangs, while the mechanics always sees NonDesign as solid.
    /// </summary>
    public sealed class NonDesignSupportResponse : ITopologyResponse
    {
        private readonly int[] _voxels;

        public NonDesignSupportResponse(TopologyFilterChain chain, string name = "NonDesignSupport")
        {
            ArgumentNullException.ThrowIfNull(chain);
            var list = new List<int>();
            for (int a = 0; a < chain.Grid.ActiveElementCount; a++)
                if (chain.IsFilteredNonDesign(a)) list.Add(a);
            _voxels = list.ToArray();
            Name = name;
        }

        public string Name { get; }

        public int Count => _voxels.Length;

        public TopologyDesignField Field => TopologyDesignField.Nominal;

        public bool NeedsMechanics => false;

        public double Evaluate(TopologyResponseContext context, Span<double> sensitivity)
        {
            if (_voxels.Length == 0) return 0.0;
            double[] xi = context.Density.Printed;
            double inv = 1.0 / _voxels.Length, s = 0.0;
            foreach (int a in _voxels)
            {
                s += (1.0 - xi[a]) * inv;
                if (!sensitivity.IsEmpty) sensitivity[a] -= inv;
            }
            return s;
        }
    }
}
