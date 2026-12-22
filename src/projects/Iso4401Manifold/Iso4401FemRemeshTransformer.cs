using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using FluidForge.Core;
using FluidForge.Core.Workflow;
using FluidForge.Solvers.Fem;

namespace FluidForge.Projects.Iso4401Manifold
{
    /// <summary>
    /// Level-2 transformer working around <c>StlSurfaceRemesher.DefaultWeldToleranceMm = 1e-5</c>:
    /// PicoGK marching-cubes STLs can contain valid edges around <c>5.7e-6 mm</c>, which welding at <c>1e-5 mm</c>
    /// collapses into artificial non-manifold edges, causing <c>GmshFemMesher</c> to skip pre-remeshing and fall back
    /// to destructive ray-parity resampling. Re-running <see cref="StlSurfaceRemesher.Remesh"/> at
    /// <c>weldToleranceMm = 1e-6</c> preserves watertight 2-manifold topology and decimates ~1M facets to a clean
    /// surface mesh suitable for Gmsh C3D10.
    /// </summary>
    public sealed class Iso4401FemRemeshTransformer : IVariantTransformer
    {
        public const string DefaultName = "Iso4401FemRemesh";
        public const string SolidArtifactKey = "geometry.solid";

        public string Name => DefaultName;

        public IReadOnlyCollection<string> RequiredInputArtifacts => new[] { SolidArtifactKey };

        public IReadOnlyCollection<string> ProducedArtifacts => new[] { SolidArtifactKey };

        public CandidateRecord Transform(CandidateRecord input, TransformContext context)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(context);

            if (!input.Artifacts.TryGetValue(SolidArtifactKey, out string? inputPath) ||
                string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
            {
                throw new InvalidOperationException(
                    $"{OutputConventions.ErrorTag} {DefaultName} requires existing '{SolidArtifactKey}' artifact for '{input.CandidateId}'.");
            }

            string candDir = Path.Combine(context.StepWorkingDirectory, Sanitize(input.CandidateId));
            Directory.CreateDirectory(candDir);
            string outputPath = Path.Combine(candDir, "solid_fem_remeshed.stl");

            SurfaceRemeshResult res = RemeshWeldSafe(inputPath, outputPath);
            if (!res.Succeeded)
            {
                throw new InvalidOperationException(
                    $"{OutputConventions.ErrorTag} {DefaultName} failed for '{input.CandidateId}': {res.FailureReason}");
            }

            Console.WriteLine(
                $"[REMESH] {DefaultName} '{input.CandidateId}': {res.OriginalFacets:N0} -> {res.RemeshedFacets:N0} facets "
                + $"(volErr={res.VolumeRelError * 100.0:F3}%, maxDev={res.MaxDeviationMm:F3} mm, watertight={res.IsWatertight}).");

            CandidateRecord output = input.Clone();
            output.Artifacts[SolidArtifactKey] = res.OutputStlPath;
            output.Metrics["Remesh_OriginalFacets"] = res.OriginalFacets;
            output.Metrics["Remesh_Facets"] = res.RemeshedFacets;
            output.Metrics["Remesh_VolumeRelErrorPct"] = (float)(res.VolumeRelError * 100.0);
            output.Metrics["Remesh_MaxDevMm"] = (float)res.MaxDeviationMm;
            return output;
        }

        /// <summary>
        /// Decimates a PicoGK solid STL using a deterministic weld-tolerance ladder:
        /// <c>1e-6 mm</c> preserves valid marching-cubes slivers (<c>~5.7e-6 mm</c>) on drilled blocks without creating
        /// false non-manifold edges, while <c>5e-4–1e-3 mm</c> closes microscopic float32 cut-plane seams emitted by
        /// <c>PicoGkSimpReconstruct</c> (verified: <c>open=0, nonman=0</c>).
        /// </summary>
        public static SurfaceRemeshResult RemeshWeldSafe(
            string inputStlPath,
            string outputStlPath,
            double targetEdgeMm = 1.25,
            double maxErrorMm = 0.25,
            double weldToleranceMm = 1e-6)
        {
            double[] ladder = { weldToleranceMm, 1e-5, 5e-5, 1e-4, 5e-4, 1e-3 };
            SurfaceRemeshResult last = null!;
            foreach (int taubin in new[] { 3, 2, 1, 0 })
            {
                foreach (double tol in ladder)
                {
                    SurfaceRemeshResult r = StlSurfaceRemesher.Remesh(
                        inputStlPath, outputStlPath, targetEdgeMm, maxErrorMm,
                        taubinIterations: taubin, maxVolumeRelError: 0.01, weldToleranceMm: tol);
                    if (r.Succeeded)
                    {
                        Console.WriteLine($"[REMESH] Succeeded with weldToleranceMm={tol:G3}, taubin={taubin}, targetEdge={targetEdgeMm:G3}.");
                        return r;
                    }
                    last = r;
                }
            }
            return last;
        }

        private static string Sanitize(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "candidate";
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
                sb.Append(Array.IndexOf(invalid, c) >= 0 || c == '/' || c == '\\' ? '_' : c);
            string cleaned = sb.ToString().Trim();
            return string.IsNullOrEmpty(cleaned) ? "candidate" : cleaned;
        }
    }
}
