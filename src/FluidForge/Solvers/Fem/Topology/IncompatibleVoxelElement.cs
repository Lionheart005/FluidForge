using System;
using System.Globalization;

namespace FluidForge.Solvers.Fem.Topology
{
    /// <summary>
    /// 6 × 6 linear-elastic stiffness matrices in Voigt order <c>[xx, yy, zz, yz, xz, xy]</c> with engineering shear
    /// strains, expressed in the <b>build frame</b> (build direction = local +Z, print layers = XY planes).
    /// </summary>
    public static class ElasticityMatrix
    {
        /// <summary>Isotropic Hooke matrix C(E, ν).</summary>
        public static double[,] Isotropic(double youngsModulusMPa, double poissonsRatio)
        {
            if (!double.IsFinite(youngsModulusMPa) || youngsModulusMPa <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(youngsModulusMPa), $"[CONFIG] Young's modulus must be finite and > 0 (got {youngsModulusMPa}).");
            if (!double.IsFinite(poissonsRatio) || poissonsRatio <= -1.0 || poissonsRatio >= 0.5)
                throw new ArgumentOutOfRangeException(nameof(poissonsRatio), $"[CONFIG] Isotropic Poisson's ratio must lie in (-1, 0.5) (got {poissonsRatio}).");

            double e = youngsModulusMPa, nu = poissonsRatio;
            double f = e / ((1.0 + nu) * (1.0 - 2.0 * nu));
            double g = e / (2.0 * (1.0 + nu));
            var c = new double[6, 6];
            for (int i = 0; i < 3; i++)
            {
                for (int j = 0; j < 3; j++)
                    c[i, j] = f * (i == j ? 1.0 - nu : nu);
                c[i + 3, i + 3] = g;
            }
            return c;
        }

        /// <summary>
        /// Transversely isotropic (FDM print layer) stiffness matrix: isotropic in the layer plane XY
        /// (<paramref name="inPlaneModulusMPa"/> E₁ = E₂, ν₁₂, G₁₂ = E₁ / (2(1 + ν₁₂))), build direction Z with E₃,
        /// interlayer shear G₁₃ = G₂₃ and ν₁₃ = ν₂₃ (strain in Z per unit in-plane strain: ε₃ = −ν₁₃ σ₁ / E₁).
        /// The compliance matrix is inverted exactly; thermodynamic positive-definiteness is checked first
        /// (E₁, E₃, G₁₃ &gt; 0, |ν₁₂| &lt; 1, 1 − ν₁₂ − 2 ν₁₃ ν₃₁ &gt; 0 with ν₃₁ = ν₁₃ E₃ / E₁) and again on the result (Cholesky).
        /// </summary>
        public static double[,] TransverselyIsotropic(
            double inPlaneModulusMPa,
            double buildModulusMPa,
            double inPlanePoissonsRatio,
            double outOfPlanePoissonsRatio,
            double interlayerShearModulusMPa)
        {
            double e1 = inPlaneModulusMPa, e3 = buildModulusMPa, nu12 = inPlanePoissonsRatio, nu13 = outOfPlanePoissonsRatio, g13 = interlayerShearModulusMPa;
            if (!double.IsFinite(e1) || e1 <= 0.0 || !double.IsFinite(e3) || e3 <= 0.0 || !double.IsFinite(g13) || g13 <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(inPlaneModulusMPa),
                    Invariant($"[CONFIG] Orthotropic layer material needs E_xy, E_z and G_xz finite and > 0 (got E_xy={e1}, E_z={e3}, G_xz={g13})."));
            if (!double.IsFinite(nu12) || Math.Abs(nu12) >= 1.0 || !double.IsFinite(nu13))
                throw new ArgumentOutOfRangeException(nameof(inPlanePoissonsRatio),
                    Invariant($"[CONFIG] Orthotropic layer material needs |nu_xy| < 1 and a finite nu_xz (got nu_xy={nu12}, nu_xz={nu13})."));

            double nu31 = nu13 * e3 / e1;
            double det = 1.0 - nu12 - 2.0 * nu13 * nu31;
            if (!(det > 0.0))
                throw new InvalidOperationException(
                    Invariant($"[CONFIG] Orthotropic layer material violates thermodynamic positive-definiteness: 1 - nu_xy - 2 nu_xz nu_zx = {det:G6} <= 0 ")
                    + Invariant($"(E_xy={e1:G6}, E_z={e3:G6}, nu_xy={nu12:G6}, nu_xz={nu13:G6}). Check YoungsModulusZMPa / PoissonsRatioXZ."));

            double g12 = e1 / (2.0 * (1.0 + nu12));
            var s = new double[6, 6];
            s[0, 0] = s[1, 1] = 1.0 / e1;
            s[2, 2] = 1.0 / e3;
            s[0, 1] = s[1, 0] = -nu12 / e1;
            s[0, 2] = s[2, 0] = s[1, 2] = s[2, 1] = -nu13 / e1;
            s[3, 3] = s[4, 4] = 1.0 / g13;
            s[5, 5] = 1.0 / g12;

            double[,] c = DenseLinearAlgebra.InvertSpd(s, "orthotropic compliance matrix");
            Symmetrize(c);
            if (!DenseLinearAlgebra.IsPositiveDefinite(c))
                throw new InvalidOperationException("[CONFIG] Orthotropic layer stiffness matrix is not positive definite.");
            return c;
        }

        /// <summary>
        /// Stiffness matrix of a resolved FEM material in the build frame: <see cref="FemMaterialModel.OrthotropicFdm"/> uses the
        /// layer model (E_z, G_xz, ν_xz of the material library), every other model the isotropic matrix. Throws a <c>[CONFIG]</c>
        /// error when orthotropic properties are missing (they are never completed silently).
        /// </summary>
        public static double[,] FromMaterial(ResolvedFemMaterial material, bool? orthotropic = null)
        {
            ArgumentNullException.ThrowIfNull(material);
            bool useLayers = orthotropic ?? material.Model == FemMaterialModel.OrthotropicFdm;
            if (!useLayers)
                return Isotropic(material.YoungsModulusMPa, material.PoissonsRatio);

            if (material.YoungsModulusZMPa is not double ez || material.ShearModulusXZMPa is not double gxz || material.PoissonsRatioXZ is not double nuxz)
                throw new InvalidOperationException(
                    $"[CONFIG] Material '{material.Name}' has no complete print-layer data (YoungsModulusZMPa, ShearModulusXZMPa, PoissonsRatioXZ) for the orthotropic voxel model.");
            return TransverselyIsotropic(material.YoungsModulusMPa, ez, material.PoissonsRatio, nuxz, gxz);
        }

        private static void Symmetrize(double[,] m)
        {
            int n = m.GetLength(0);
            for (int i = 0; i < n; i++)
                for (int j = i + 1; j < n; j++)
                    m[i, j] = m[j, i] = 0.5 * (m[i, j] + m[j, i]);
        }

        private static string Invariant(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Modified SIMP law E(ξ)/E₀ = E_min/E₀ + e(ξ) (1 − E_min/E₀) with e(ξ) = ξ^p, and — with self-weight — the
    /// Bruyneel &amp; Duysinx (2005) linearization e(ξ) = ξ · ξ₀^(p−1) below ξ₀ (C0-continuous), which keeps the
    /// load/stiffness ratio of almost-void voxels bounded.
    /// </summary>
    public readonly record struct SimpMaterialLaw(double Penalty, double MinStiffnessRatio = SimpMaterialLaw.DefaultMinStiffnessRatio, double LinearBelow = 0.0)
    {
        /// <summary>E_min = 10⁻⁶ E₀.</summary>
        public const double DefaultMinStiffnessRatio = 1e-6;

        /// <summary>Threshold ξ₀ of the Bruyneel &amp; Duysinx law when self-weight acts.</summary>
        public const double SelfWeightLinearBelow = 0.1;

        /// <summary>SIMP law with the self-weight linearization below ξ = 0.1 when <paramref name="selfWeight"/> is set.</summary>
        public static SimpMaterialLaw Create(double penalty, bool selfWeight)
            => new(penalty, DefaultMinStiffnessRatio, selfWeight ? SelfWeightLinearBelow : 0.0);

        /// <summary>Relative stiffness E(ξ)/E₀.</summary>
        public double RelativeStiffness(double density)
        {
            double xi = Math.Clamp(density, 0.0, 1.0);
            double e = LinearBelow > 0.0 && Penalty > 1.0 && xi < LinearBelow
                ? xi * Math.Pow(LinearBelow, Penalty - 1.0)
                : Math.Pow(xi, Penalty);
            return MinStiffnessRatio + e * (1.0 - MinStiffnessRatio);
        }

        /// <summary>d(E/E₀)/dξ.</summary>
        public double RelativeStiffnessDerivative(double density)
        {
            double xi = Math.Clamp(density, 0.0, 1.0);
            double de = LinearBelow > 0.0 && Penalty > 1.0 && xi < LinearBelow
                ? Math.Pow(LinearBelow, Penalty - 1.0)
                : Penalty * Math.Pow(xi, Penalty - 1.0);
            return de * (1.0 - MinStiffnessRatio);
        }
    }

    /// <summary>
    /// 8-node cube voxel element (edge h) with 9 Wilson–Taylor incompatible bending modes N_α ∈ {1 − ξ², 1 − η², 1 − ζ²}
    /// per displacement component, statically condensed with exact 2 × 2 × 2 Gauss quadrature:
    /// K_e = K_uu − K_uα K_αα⁻¹ K_αu. All voxels are identical cubes, so the 24 × 24 matrix K₀ is computed once,
    /// symmetrized ½(K₀ + K₀ᵀ) and normalized to E₀ = 1 (K_e = (E_e / E₀) · E₀ · K₀).
    /// <para>
    /// Local node n = a + 2b + 4c sits at the corner (a, b, c) ∈ {0, 1}³ (offset a·h along x, b·h along y, c·h along z);
    /// DOF 3n + d is the displacement of node n along axis d.
    /// </para>
    /// </summary>
    public sealed class IncompatibleVoxelElement
    {
        /// <summary>Number of element DOFs.</summary>
        public const int Dofs = 24;

        private IncompatibleVoxelElement(double voxelSizeMm, double referenceModulusMPa, double[] k0, bool incompatibleModes)
        {
            VoxelSizeMm = voxelSizeMm;
            ReferenceModulusMPa = referenceModulusMPa;
            K0 = k0;
            K0Single = Array.ConvertAll(k0, v => (float)v);
            UsesIncompatibleModes = incompatibleModes;
        }

        /// <summary>Voxel edge length h in mm.</summary>
        public double VoxelSizeMm { get; }

        /// <summary>E₀ in MPa (the in-plane modulus for layer materials); K_e = E₀ · (E_e/E₀) · K₀.</summary>
        public double ReferenceModulusMPa { get; }

        /// <summary>Normalized (E₀ = 1) symmetric element matrix, row-major 24 × 24, units mm (N/mm per MPa).</summary>
        public double[] K0 { get; }

        /// <summary><see cref="K0"/> in single precision for the multigrid preconditioner.</summary>
        public float[] K0Single { get; }

        /// <summary>False only for the plain trilinear reference element (comparison tests).</summary>
        public bool UsesIncompatibleModes { get; }

        /// <summary>Element for a resolved material (orthotropic layer model when the material model is <c>OrthotropicFdm</c>).</summary>
        public static IncompatibleVoxelElement ForMaterial(double voxelSizeMm, ResolvedFemMaterial material, bool? orthotropic = null)
            => Create(voxelSizeMm, ElasticityMatrix.FromMaterial(material, orthotropic));

        /// <summary>
        /// Builds K₀ for a cube of edge <paramref name="voxelSizeMm"/> and the build-frame stiffness <paramref name="elasticity"/>.
        /// <paramref name="incompatibleModes"/> = false yields the plain 8-node element (only for comparisons; it is far too
        /// stiff in bending for walls that are a few voxels thick).
        /// </summary>
        public static IncompatibleVoxelElement Create(double voxelSizeMm, double[,] elasticity, bool incompatibleModes = true)
        {
            ArgumentNullException.ThrowIfNull(elasticity);
            if (!double.IsFinite(voxelSizeMm) || voxelSizeMm <= 0.0)
                throw new ArgumentOutOfRangeException(nameof(voxelSizeMm), $"[CONFIG] VoxelSizeMm must be finite and > 0 (got {voxelSizeMm}).");
            if (elasticity.GetLength(0) != 6 || elasticity.GetLength(1) != 6)
                throw new ArgumentException("Elasticity matrix must be 6 x 6 (Voigt order xx, yy, zz, yz, xz, xy).", nameof(elasticity));

            double e0 = ReferenceModulus(elasticity);
            var c = new double[6, 6];
            for (int i = 0; i < 6; i++)
                for (int j = 0; j < 6; j++)
                    c[i, j] = elasticity[i, j] / e0;

            double h = voxelSizeMm;
            double g = 1.0 / Math.Sqrt(3.0);
            double detJ = h * h * h / 8.0;
            double dxi = 2.0 / h; // d(natural)/d(physical)

            int nAlpha = incompatibleModes ? 9 : 0;
            int nTot = Dofs + nAlpha;
            var kFull = new double[nTot, nTot];
            var b = new double[6, nTot];
            var cb = new double[6, nTot];

            for (int gp = 0; gp < 8; gp++)
            {
                double xi = (gp & 1) == 0 ? -g : g;
                double eta = (gp & 2) == 0 ? -g : g;
                double zeta = (gp & 4) == 0 ? -g : g;
                Array.Clear(b);

                for (int n = 0; n < 8; n++)
                {
                    double sx = (n & 1) == 0 ? -1.0 : 1.0;
                    double sy = (n & 2) == 0 ? -1.0 : 1.0;
                    double sz = (n & 4) == 0 ? -1.0 : 1.0;
                    double gx = 0.125 * sx * (1.0 + sy * eta) * (1.0 + sz * zeta) * dxi;
                    double gy = 0.125 * sy * (1.0 + sx * xi) * (1.0 + sz * zeta) * dxi;
                    double gz = 0.125 * sz * (1.0 + sx * xi) * (1.0 + sy * eta) * dxi;
                    for (int d = 0; d < 3; d++)
                        AddStrainColumn(b, 3 * n + d, d, gx, gy, gz);
                }

                if (incompatibleModes)
                {
                    // Modes q = 0..2: φ_q = 1 − (natural coordinate q)², gradient only along axis q (cube, constant Jacobian).
                    double[] grad = { -2.0 * xi * dxi, -2.0 * eta * dxi, -2.0 * zeta * dxi };
                    for (int q = 0; q < 3; q++)
                    {
                        double gx = q == 0 ? grad[0] : 0.0;
                        double gy = q == 1 ? grad[1] : 0.0;
                        double gz = q == 2 ? grad[2] : 0.0;
                        for (int d = 0; d < 3; d++)
                            AddStrainColumn(b, Dofs + 3 * q + d, d, gx, gy, gz);
                    }
                }

                for (int i = 0; i < 6; i++)
                    for (int j = 0; j < nTot; j++)
                    {
                        double s = 0.0;
                        for (int k = 0; k < 6; k++) s += c[i, k] * b[k, j];
                        cb[i, j] = s;
                    }

                for (int i = 0; i < nTot; i++)
                    for (int j = 0; j < nTot; j++)
                    {
                        double s = 0.0;
                        for (int k = 0; k < 6; k++) s += b[k, i] * cb[k, j];
                        kFull[i, j] += s * detJ;
                    }
            }

            var k0 = new double[Dofs * Dofs];
            for (int i = 0; i < Dofs; i++)
                for (int j = 0; j < Dofs; j++)
                    k0[i * Dofs + j] = kFull[i, j];

            if (incompatibleModes)
            {
                // Static condensation K_uu − K_uα K_αα⁻¹ K_αu (K_αα is SPD).
                var kaa = new double[9, 9];
                for (int i = 0; i < 9; i++)
                    for (int j = 0; j < 9; j++)
                        kaa[i, j] = kFull[Dofs + i, Dofs + j];
                double[,] kaaInv = DenseLinearAlgebra.InvertSpd(kaa, "incompatible-mode matrix K_aa");
                var t = new double[Dofs, 9];
                for (int i = 0; i < Dofs; i++)
                    for (int j = 0; j < 9; j++)
                    {
                        double s = 0.0;
                        for (int k = 0; k < 9; k++) s += kFull[i, Dofs + k] * kaaInv[k, j];
                        t[i, j] = s;
                    }
                for (int i = 0; i < Dofs; i++)
                    for (int j = 0; j < Dofs; j++)
                    {
                        double s = 0.0;
                        for (int k = 0; k < 9; k++) s += t[i, k] * kFull[Dofs + k, j];
                        k0[i * Dofs + j] -= s;
                    }
            }

            for (int i = 0; i < Dofs; i++)
                for (int j = i + 1; j < Dofs; j++)
                {
                    double avg = 0.5 * (k0[i * Dofs + j] + k0[j * Dofs + i]);
                    k0[i * Dofs + j] = avg;
                    k0[j * Dofs + i] = avg;
                }

            return new IncompatibleVoxelElement(h, e0, k0, incompatibleModes);
        }

        /// <summary>E₀ used for the normalization: the in-plane Young's modulus 1 / S₁₁ of the stiffness matrix.</summary>
        private static double ReferenceModulus(double[,] c)
        {
            double[,] s = DenseLinearAlgebra.InvertSpd(c, "elasticity matrix");
            double e0 = 1.0 / s[0, 0];
            if (!double.IsFinite(e0) || e0 <= 0.0)
                throw new InvalidOperationException("[CONFIG] Elasticity matrix yields a non-positive in-plane Young's modulus.");
            return e0;
        }

        /// <summary>Adds the strain contribution of displacement component <paramref name="d"/> with gradient (gx, gy, gz) to column <paramref name="col"/>.</summary>
        private static void AddStrainColumn(double[,] b, int col, int d, double gx, double gy, double gz)
        {
            switch (d)
            {
                case 0: // u_x
                    b[0, col] += gx; b[4, col] += gz; b[5, col] += gy;
                    break;
                case 1: // u_y
                    b[1, col] += gy; b[3, col] += gz; b[5, col] += gx;
                    break;
                default: // u_z
                    b[2, col] += gz; b[3, col] += gy; b[4, col] += gx;
                    break;
            }
        }
    }

    /// <summary>Small dense SPD helpers (Cholesky) shared by the voxel element and the coarse-grid solver.</summary>
    internal static class DenseLinearAlgebra
    {
        public static double[,] InvertSpd(double[,] a, string what)
        {
            int n = a.GetLength(0);
            double[,] l = Cholesky(a, what);
            var inv = new double[n, n];
            var col = new double[n];
            for (int j = 0; j < n; j++)
            {
                Array.Clear(col);
                col[j] = 1.0;
                // L y = e_j
                for (int i = 0; i < n; i++)
                {
                    double s = col[i];
                    for (int k = 0; k < i; k++) s -= l[i, k] * col[k];
                    col[i] = s / l[i, i];
                }
                // Lᵀ x = y
                for (int i = n - 1; i >= 0; i--)
                {
                    double s = col[i];
                    for (int k = i + 1; k < n; k++) s -= l[k, i] * col[k];
                    col[i] = s / l[i, i];
                }
                for (int i = 0; i < n; i++) inv[i, j] = col[i];
            }
            return inv;
        }

        public static bool IsPositiveDefinite(double[,] a)
        {
            try
            {
                Cholesky(a, "matrix");
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private static double[,] Cholesky(double[,] a, string what)
        {
            int n = a.GetLength(0);
            var l = new double[n, n];
            for (int j = 0; j < n; j++)
            {
                double d = a[j, j];
                for (int k = 0; k < j; k++) d -= l[j, k] * l[j, k];
                if (!(d > 0.0) || !double.IsFinite(d))
                    throw new InvalidOperationException($"The {what} is not positive definite (pivot {j} = {d:G6}).");
                double ljj = Math.Sqrt(d);
                l[j, j] = ljj;
                for (int i = j + 1; i < n; i++)
                {
                    double s = a[i, j];
                    for (int k = 0; k < j; k++) s -= l[i, k] * l[j, k];
                    l[i, j] = s / ljj;
                }
            }
            return l;
        }
    }
}
