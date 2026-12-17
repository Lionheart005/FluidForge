using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using FluidForge.Core;

namespace FluidForge.Projects.WindTower
{
    /// <summary>
    /// Pure-C# parametric generator for a watertight tapered aerodynamic hollow mast
    /// (elliptical airfoil-like cross-section tapering from root Z=0 to tip Z=MastHeightMm).
    /// Exports:
    /// <list type="bullet">
    ///   <item><c>geometry.primary</c>: closed outer aerodynamic hull for OpenFOAM External3D.</item>
    ///   <item><c>geometry.solid</c>: watertight hollow mast with wall thickness &amp; closed top cap for CalculiX FEM.</item>
    /// </list>
    /// </summary>
    public sealed class WindTowerGeometryGenerator : IGeometryGenerator
    {
        private readonly ProjectConfig _project;

        public WindTowerGeometryGenerator(ProjectConfig project)
        {
            _project = project ?? throw new ArgumentNullException(nameof(project));
        }

        public GeometryResult GenerateAndExport(
            int iteration,
            int variant,
            Dictionary<string, float> parameters,
            string outputDirectory,
            SimulationConfig config)
        {
            Directory.CreateDirectory(outputDirectory);

            float rootChord = GetParam(parameters, "RootChordMm", 60.0f);
            float thicknessRatio = Math.Clamp(GetParam(parameters, "ThicknessRatio", 0.36f), 0.15f, 0.80f);
            float tipTaper = Math.Clamp(GetParam(parameters, "TipTaperRatio", 0.65f), 0.25f, 1.0f);
            float wallThickness = Math.Max(1.0f, GetParam(parameters, "WallThicknessMm", 4.0f));
            float height = Math.Max(40.0f, GetParam(parameters, "MastHeightMm", 160.0f));

            const int angularSegments = 32;
            const int verticalSegments = 8;

            List<StlTriangle> outerHull = BuildOuterHullTriangles(
                rootChord, thicknessRatio, tipTaper, height, angularSegments, verticalSegments);
            List<StlTriangle> hollowSolid = BuildHollowMastTriangles(
                rootChord, thicknessRatio, tipTaper, wallThickness, height, angularSegments, verticalSegments);

            string primaryPath = Path.Combine(outputDirectory, $"WindTower_Outer_Gen{iteration}_Var{variant}.stl");
            string solidPath = Path.Combine(outputDirectory, $"WindTower_Solid_Gen{iteration}_Var{variant}.stl");

            StlWriter.WriteBinary(primaryPath, outerHull);
            StlWriter.WriteBinary(solidPath, hollowSolid);

            // Wind-loaded surface for the FEM load (Phase 5.1 WP8): the lateral outer hull without the caps, so the
            // drag-equivalent force is spread over the wetted outer skin only (not over the inner wall or the base).
            string windSurfacePath = Path.Combine(outputDirectory, $"WindTower_WindSurface_Gen{iteration}_Var{variant}.stl");
            var lateral = new List<StlTriangle>();
            foreach (StlTriangle t in outerHull)
            {
                Vector3 n = Vector3.Cross(t.B - t.A, t.C - t.A);
                float len = n.Length();
                if (len > 0f && MathF.Abs(n.Z / len) < 0.9f)
                    lateral.Add(t);
            }
            StlWriter.WriteBinary(windSurfacePath, lateral);

            // Analytical frontal area projected onto YZ plane (flow along +X)
            float rootWidthY = rootChord * thicknessRatio;
            float tipWidthY = rootWidthY * tipTaper;
            float frontalAreaMm2 = 0.5f * (rootWidthY + tipWidthY) * height;

            var result = new GeometryResult
            {
                Kind = GeometryKind.SurfaceStl,
                StlPath = primaryPath,
                MeshUnit = "mm"
            };
            result.NamedGeometries[OutputConventions.PrimaryGeometryArtifactKey] = primaryPath;
            result.NamedGeometries["geometry.solid"] = solidPath;

            result.AddMetric("FrontalArea", frontalAreaMm2, MetricScaling.Area);
            result.AddMetric("Chord", rootChord, MetricScaling.Linear);
            result.AddMetric("MastHeightMm", height, MetricScaling.Linear);

            // Structural boundary zones for CalculiX FEM
            result.BoundaryZones.Add(new BoundaryZoneSpec(
                Name: "tower_base",
                Role: BoundaryZoneRole.Mount,
                Shape: BoundaryZoneShape.Plane,
                Origin: Vector3.Zero,
                Axis: Vector3.UnitZ,
                LengthMm: 1.5f));

            result.BoundaryZones.Add(new BoundaryZoneSpec(
                Name: "tower_top",
                Role: BoundaryZoneRole.Load,
                Shape: BoundaryZoneShape.Plane,
                Origin: new Vector3(0f, 0f, height),
                Axis: Vector3.UnitZ,
                LengthMm: 2.0f));

            // No stress-evaluation exclusion at the base (Phase 5.1 WP8): the root section is the critical one. The
            // clamped base edge is a genuine singularity; VerificationFine detects and reports it (WP3).
            result.BoundaryZones.Add(new BoundaryZoneSpec(
                Name: "wind_surface",
                Role: BoundaryZoneRole.Load,
                Shape: BoundaryZoneShape.PatchStl,
                LengthMm: 0.05f,
                PatchStlPath: windSurfacePath));

            return result;
        }

        private float GetParam(Dictionary<string, float> parameters, string key, float fallback)
        {
            if (parameters != null && parameters.TryGetValue(key, out float v))
                return v;
            if (_project.BaseParameters.TryGetValue(key, out float baseVal))
                return baseVal;
            return fallback;
        }

        /// <summary>
        /// Builds a watertight closed outer elliptical tapered mast hull (for OpenFOAM External3D).
        /// </summary>
        public static List<StlTriangle> BuildOuterHullTriangles(
            float rootChord,
            float thicknessRatio,
            float tipTaper,
            float height,
            int nTheta,
            int nZ)
        {
            var tris = new List<StlTriangle>(nZ * nTheta * 2 + nTheta * 2);

            Vector3[,] rings = BuildEllipseRings(rootChord, thicknessRatio, tipTaper, 0f, height, wallOffset: 0f, nTheta, nZ);

            // Side wall (outward normal +r)
            for (int iz = 0; iz < nZ; iz++)
            {
                for (int it = 0; it < nTheta; it++)
                {
                    int itNext = (it + 1) % nTheta;
                    Vector3 p00 = rings[iz, it];
                    Vector3 p01 = rings[iz, itNext];
                    Vector3 p10 = rings[iz + 1, it];
                    Vector3 p11 = rings[iz + 1, itNext];

                    tris.Add(new StlTriangle(p00, p01, p11));
                    tris.Add(new StlTriangle(p00, p11, p10));
                }
            }

            // Bottom cap (z = 0, outward normal -Z)
            Vector3 bottomCenter = new(0f, 0f, 0f);
            for (int it = 0; it < nTheta; it++)
            {
                int itNext = (it + 1) % nTheta;
                tris.Add(new StlTriangle(bottomCenter, rings[0, itNext], rings[0, it]));
            }

            // Top cap (z = height, outward normal +Z)
            Vector3 topCenter = new(0f, 0f, height);
            for (int it = 0; it < nTheta; it++)
            {
                int itNext = (it + 1) % nTheta;
                tris.Add(new StlTriangle(topCenter, rings[nZ, it], rings[nZ, itNext]));
            }

            return tris;
        }

        /// <summary>
        /// Builds a watertight hollow tapered mast with open bottom cavity, annular base ring at Z=0,
        /// inner cavity wall up to Z=H-capThickness, and closed top cap (for CalculiX C3D10 FEM).
        /// </summary>
        public static List<StlTriangle> BuildHollowMastTriangles(
            float rootChord,
            float thicknessRatio,
            float tipTaper,
            float wallThickness,
            float height,
            int nTheta,
            int nZ)
        {
            float capThickness = Math.Clamp(Math.Max(wallThickness, 4.0f), 3.0f, height * 0.15f);
            float innerHeight = height - capThickness;

            Vector3[,] outerRings = BuildEllipseRings(rootChord, thicknessRatio, tipTaper, 0f, height, wallOffset: 0f, nTheta, nZ);
            Vector3[,] innerRings = BuildEllipseRings(rootChord, thicknessRatio, tipTaper, 0f, innerHeight, wallOffset: wallThickness, nTheta, nZ);

            var tris = new List<StlTriangle>(nZ * nTheta * 4 + nTheta * 4);

            // 1. Outer side wall (outward normal +r)
            for (int iz = 0; iz < nZ; iz++)
            {
                for (int it = 0; it < nTheta; it++)
                {
                    int itNext = (it + 1) % nTheta;
                    Vector3 p00 = outerRings[iz, it];
                    Vector3 p01 = outerRings[iz, itNext];
                    Vector3 p10 = outerRings[iz + 1, it];
                    Vector3 p11 = outerRings[iz + 1, itNext];

                    tris.Add(new StlTriangle(p00, p01, p11));
                    tris.Add(new StlTriangle(p00, p11, p10));
                }
            }

            // 2. Top outer cap (z = height, outward normal +Z)
            Vector3 topCenter = new(0f, 0f, height);
            for (int it = 0; it < nTheta; it++)
            {
                int itNext = (it + 1) % nTheta;
                tris.Add(new StlTriangle(topCenter, outerRings[nZ, it], outerRings[nZ, itNext]));
            }

            // 3. Bottom annular ring (z = 0, outward normal -Z)
            for (int it = 0; it < nTheta; it++)
            {
                int itNext = (it + 1) % nTheta;
                Vector3 o0 = outerRings[0, it];
                Vector3 o1 = outerRings[0, itNext];
                Vector3 i0 = innerRings[0, it];
                Vector3 i1 = innerRings[0, itNext];

                tris.Add(new StlTriangle(o0, i0, i1));
                tris.Add(new StlTriangle(o0, i1, o1));
            }

            // 4. Inner cavity wall (outward from solid = radially inward -r, reversed winding vs outer)
            for (int iz = 0; iz < nZ; iz++)
            {
                for (int it = 0; it < nTheta; it++)
                {
                    int itNext = (it + 1) % nTheta;
                    Vector3 p00 = innerRings[iz, it];
                    Vector3 p01 = innerRings[iz, itNext];
                    Vector3 p10 = innerRings[iz + 1, it];
                    Vector3 p11 = innerRings[iz + 1, itNext];

                    tris.Add(new StlTriangle(p00, p11, p01));
                    tris.Add(new StlTriangle(p00, p10, p11));
                }
            }

            // 5. Inner cavity ceiling (z = innerHeight, outward from solid = -Z)
            Vector3 innerTopCenter = new(0f, 0f, innerHeight);
            for (int it = 0; it < nTheta; it++)
            {
                int itNext = (it + 1) % nTheta;
                tris.Add(new StlTriangle(innerTopCenter, innerRings[nZ, itNext], innerRings[nZ, it]));
            }

            return tris;
        }

        private static Vector3[,] BuildEllipseRings(
            float rootChord,
            float thicknessRatio,
            float tipTaper,
            float zMin,
            float zMax,
            float wallOffset,
            int nTheta,
            int nZ)
        {
            var rings = new Vector3[nZ + 1, nTheta];
            float dTheta = 2.0f * MathF.PI / nTheta;

            for (int iz = 0; iz <= nZ; iz++)
            {
                float frac = (float)iz / nZ;
                float z = zMin + (zMax - zMin) * frac;
                float taper = 1.0f - (1.0f - tipTaper) * frac;

                float aOuter = 0.5f * rootChord * taper;
                float bOuter = 0.5f * rootChord * thicknessRatio * taper;

                // Keep inner semi-axes strictly positive and well-separated from outer wall
                float maxSafeOffset = MathF.Min(aOuter * 0.7f, bOuter * 0.7f);
                float effectiveOffset = MathF.Min(wallOffset, maxSafeOffset);
                float a = MathF.Max(1.5f, aOuter - effectiveOffset);
                float b = MathF.Max(1.2f, bOuter - effectiveOffset);

                for (int it = 0; it < nTheta; it++)
                {
                    float theta = it * dTheta;
                    rings[iz, it] = new Vector3(a * MathF.Cos(theta), b * MathF.Sin(theta), z);
                }
            }

            return rings;
        }
    }
}
