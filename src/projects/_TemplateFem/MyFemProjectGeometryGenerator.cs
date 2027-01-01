using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using PicoGK;

using FluidForge.Core;
using FluidForge.Kernels.PicoGk;

namespace FluidForge.Projects.MyFemProject
{
    /// <summary>
    /// Structural template geometry: a tapered cantilever bracket built in PicoGK. The root face (x = 0) is clamped
    /// (<c>fixed_support</c>), the tip face (x = Length) carries the load (<c>load_face</c>); a round lightening hole
    /// through the web trades mass against stiffness. The flat underside lies on the print bed (z = 0, build
    /// direction +Z).
    ///
    /// <para>
    /// <b>Replace <see cref="BuildSolid"/> with your own part</b> and keep the contract: a watertight solid STL under
    /// <see cref="SolidArtifactKey"/> plus named <see cref="BoundaryZoneSpec"/>s that <c>solvers/fem.json</c>
    /// references by name.
    /// </para>
    /// </summary>
    public sealed class MyFemProjectGeometryGenerator : IGeometryGenerator
    {
        /// <summary>Named solid artifact (also the primary geometry the FEM stage reads; downstream steps may reference it).</summary>
        public const string SolidArtifactKey = "geometry.solid";

        /// <summary>Boundary zone names used in <c>solvers/fem.json</c>.</summary>
        public const string FixedSupportZone = "fixed_support";
        public const string LoadFaceZone = "load_face";

        public const float DefaultLengthMm = 120.0f;

        /// <summary>Thickness of the slab that selects the surface nodes of a face zone.</summary>
        private const float FaceZoneDepthMm = 1.0f;

        private readonly float _lengthMm;

        /// <summary>Reads <c>OptimizationTargets.LengthMm</c> (defaults to 120 mm when omitted).</summary>
        public MyFemProjectGeometryGenerator(ProjectConfig? project = null)
        {
            _lengthMm = DefaultLengthMm;
            if (project?.OptimizationTargets != null &&
                project.OptimizationTargets.TryGetValue("LengthMm", out float length))
            {
                if (!float.IsFinite(length) || length <= 0f)
                {
                    throw new InvalidOperationException(
                        $"{OutputConventions.ConfigTag} MyFemProject OptimizationTargets.LengthMm must be finite and > 0 (got {length}).");
                }
                _lengthMm = length;
            }
        }

        /// <inheritdoc />
        public GeometryResult GenerateAndExport(
            int iteration,
            int variant,
            Dictionary<string, float> parameters,
            string outputDirectory,
            SimulationConfig config)
        {
            float length = _lengthMm;
            float rootHeight = length * Read(parameters, "HeightRatio");
            float width = length * Read(parameters, "WidthRatio");
            float tipHeight = rootHeight * Read(parameters, "TaperRatio");
            float holeRatio = Read(parameters, "HoleRatio");

            string stlPath = Path.Combine(outputDirectory, $"Model_Gen{iteration}_Var{variant}.stl");
            float volume;
            using (Voxels solid = BuildSolid(length, width, rootHeight, tipHeight, holeRatio))
            using (var surface = new Mesh(solid))
            {
                surface.SaveToStlFile(stlPath);
                volume = PicoGkMeshMetrics.Measure(surface).Volume;
            }
            if (!(volume > 0f))
                throw new InvalidOperationException($"[GEOMETRY] MyFemProject produced an empty solid (Gen{iteration} Var{variant}).");

            var result = new GeometryResult { StlPath = stlPath };
            result.NamedGeometries[SolidArtifactKey] = stlPath;

            // Face zones as thin boxes around the root and tip faces (Origin = box centre, SizeMm = full edge lengths).
            result.BoundaryZones.Add(new BoundaryZoneSpec(
                Name: FixedSupportZone,
                Role: BoundaryZoneRole.Mount,
                Shape: BoundaryZoneShape.Box,
                Origin: new Vector3(0f, 0f, rootHeight * 0.5f),
                SizeMm: new Vector3(FaceZoneDepthMm, width, rootHeight)));
            result.BoundaryZones.Add(new BoundaryZoneSpec(
                Name: LoadFaceZone,
                Role: BoundaryZoneRole.Load,
                Shape: BoundaryZoneShape.Box,
                Origin: new Vector3(length, 0f, tipHeight * 0.5f),
                SizeMm: new Vector3(FaceZoneDepthMm, width, tipHeight)));

            result.AddMetric("Volume", volume, MetricScaling.Volume);
            result.AddMetric("RootHeightMm", rootHeight, MetricScaling.Linear);
            result.AddMetric("TipHeightMm", tipHeight, MetricScaling.Linear);
            return result;
        }

        /// <summary>
        /// Tapered prism from x = 0 (root, height <paramref name="rootHeight"/>) to x = <paramref name="length"/>
        /// (tip, height <paramref name="tipHeight"/>), flat underside at z = 0, minus an optional round hole along Y
        /// at mid-span. <b>Replace with your own part.</b>
        /// </summary>
        private static Voxels BuildSolid(float length, float width, float rootHeight, float tipHeight, float holeRatio)
        {
            float w = width * 0.5f;
            Vector3 r0 = new(0f, -w, 0f), r1 = new(0f, w, 0f), r2 = new(0f, w, rootHeight), r3 = new(0f, -w, rootHeight);
            Vector3 t0 = new(length, -w, 0f), t1 = new(length, w, 0f), t2 = new(length, w, tipHeight), t3 = new(length, -w, tipHeight);

            // Outward-wound quads (counter-clockwise seen from outside).
            using var mesh = new Mesh();
            AddQuad(mesh, r0, r3, r2, r1); // root    (-X)
            AddQuad(mesh, t0, t1, t2, t3); // tip     (+X)
            AddQuad(mesh, r0, r1, t1, t0); // bottom  (-Z)
            AddQuad(mesh, r3, t3, t2, r2); // top     (+Z, sloped)
            AddQuad(mesh, r0, t0, t3, r3); // side    (-Y)
            AddQuad(mesh, r1, r2, t2, t1); // side    (+Y)
            var solid = new Voxels(mesh);

            float midHeight = 0.5f * (rootHeight + tipHeight);
            float holeRadius = holeRatio * 0.5f * midHeight;
            if (holeRadius > 0.5f)
            {
                var hole = new Lattice();
                var centre = new Vector3(0.5f * length, 0f, 0.5f * midHeight);
                hole.AddBeam(centre - new Vector3(0f, w + 1f, 0f), centre + new Vector3(0f, w + 1f, 0f), holeRadius, holeRadius, false);
                using var holeVoxels = new Voxels(hole);
                solid.BoolSubtract(holeVoxels);
            }
            return solid;
        }

        private static void AddQuad(Mesh mesh, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            mesh.nAddTriangle(a, b, c);
            mesh.nAddTriangle(a, c, d);
        }

        private static float Read(Dictionary<string, float> parameters, string name)
        {
            if (parameters.TryGetValue(name, out float value)) return value;

            throw new InvalidOperationException(
                $"[GEOMETRY] Missing parameter '{name}'. Add it to BaseParameters and ParameterBounds in project.json.");
        }
    }
}
