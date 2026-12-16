using System;
using System.Collections.Generic;
using System.Numerics;

namespace FluidForge.Core
{
    /// <summary>
    /// Kind of generated geometry. Defaults to 3D surface mesh (SurfaceStl);
    /// planar contours for 2D simulations use Contour2D.
    /// </summary>
    public enum GeometryKind
    {
        SurfaceStl,
        Contour2D
    }

    /// <summary>
    /// How a geometry metric is scaled back from the kernel's working size to physical size.
    /// Declared explicitly by the project so the core never guesses from metric names.
    /// </summary>
    public enum MetricScaling
    {
        /// <summary>Dimensionless (e.g., ratios, counts) — keep unchanged.</summary>
        None,
        /// <summary>Length (mm) — multiply by 1 / ShrinkFactor.</summary>
        Linear,
        /// <summary>Area (mm²) — scale quadratically.</summary>
        Area,
        /// <summary>Volume (mm³) — scale cubically.</summary>
        Volume
    }

    /// <summary>
    /// Flexible output of geometry generation.
    /// Each project returns the metrics it needs along with how each metric scales.
    /// </summary>
    public class GeometryResult
    {
        /// <summary>
        /// Kind of geometry (3D STL or 2D contour).
        /// </summary>
        public GeometryKind Kind { get; set; } = GeometryKind.SurfaceStl;

        public string StlPath { get; set; } = "";

        /// <summary>
        /// Path to the geometry file (STL for 3D, JSON/SVG for 2D).
        /// Alias for <see cref="StlPath"/> for full backward compatibility.
        /// </summary>
        public string GeometryPath { get => StlPath; set => StlPath = value; }

        /// <summary>
        /// Optional named geometry artifacts keyed by typed artifact key (e.g., <c>geometry.solid</c>, <c>geometry.fluid</c>).
        /// </summary>
        public Dictionary<string, string> NamedGeometries { get; init; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Optional geometric boundary zone descriptors for downstream structural/FEA or topology optimization stages.
        /// </summary>
        public List<BoundaryZoneSpec> BoundaryZones { get; init; } = new();

        /// <summary>
        /// Resolves the geometry file path for a given <paramref name="artifactKey"/>.
        /// Returns <see cref="StlPath"/> when <paramref name="artifactKey"/> is null, empty, or
        /// <see cref="OutputConventions.PrimaryGeometryArtifactKey"/> (unless overridden in <see cref="NamedGeometries"/>).
        /// </summary>
        public string ResolveGeometryPath(string? artifactKey)
        {
            if (string.IsNullOrWhiteSpace(artifactKey)
                || string.Equals(artifactKey, OutputConventions.PrimaryGeometryArtifactKey, StringComparison.OrdinalIgnoreCase))
            {
                if (NamedGeometries.TryGetValue(OutputConventions.PrimaryGeometryArtifactKey, out string? primaryPath)
                    && !string.IsNullOrWhiteSpace(primaryPath))
                {
                    return primaryPath;
                }

                return StlPath;
            }

            if (NamedGeometries.TryGetValue(artifactKey, out string? namedPath)
                && !string.IsNullOrWhiteSpace(namedPath))
            {
                return namedPath;
            }

            string available = NamedGeometries.Count == 0
                ? "(none)"
                : string.Join(", ", NamedGeometries.Keys);
            throw new KeyNotFoundException(
                $"Geometry artifact '{artifactKey}' was not found in GeometryResult.NamedGeometries. Available keys: {available}.");
        }

        /// <summary>
        /// Optional named surface patch STL files (e.g., <c>inlet</c>, <c>outlet</c>, <c>wall</c>)
        /// for multi-patch internal-flow meshing.
        /// </summary>
        public Dictionary<string, string> SurfacePatches { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Optional point strictly inside the fluid volume (in geometry coordinates) used by
        /// volume meshers such as snappyHexMesh (<c>locationInMesh</c>).
        /// </summary>
        public Vector3? FluidSeedPoint { get; set; }

        /// <summary>
        /// Coordinate unit of the exported geometry files (defaults to <c>"mm"</c>).
        /// </summary>
        public string MeshUnit { get; set; } = "mm";

        /// <summary>
        /// True when one or more named surface patch STLs are attached.
        /// </summary>
        public bool HasSurfacePatches => SurfacePatches.Count > 0;

        /// <summary>
        /// Registers a named surface patch STL file path.
        /// </summary>
        public void AddSurfacePatch(string patchName, string stlPath)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(patchName);
            ArgumentException.ThrowIfNullOrWhiteSpace(stlPath);
            SurfacePatches[patchName.Trim()] = stlPath;
        }

        public Dictionary<string, float> Metrics { get; set; } = new();
        // e.g., {"Volume": 4200, "FrontalArea": 850, "SensorDistance": 120}
        // or {"Volume": 3000, "SurfaceArea": 1200, "WallThickness": 2.5}

        /// <summary>
        /// Rescaling dimension per metric. Missing entries default to
        /// <see cref="MetricScaling.None"/> (kept unchanged).
        /// </summary>
        public Dictionary<string, MetricScaling> MetricScalings { get; set; } = new();

        /// <summary>
        /// Adds a metric along with its scaling dimension — preferred API for projects.
        /// </summary>
        public void AddMetric(string name, float value, MetricScaling scaling = MetricScaling.None)
        {
            Metrics[name] = value;
            MetricScalings[name] = scaling;
        }

        /// <summary>
        /// Declared scaling dimension of a metric; returns <see cref="MetricScaling.None"/> if unspecified.
        /// </summary>
        public MetricScaling ScalingFor(string name)
            => MetricScalings.TryGetValue(name, out var scaling) ? scaling : MetricScaling.None;
    }
}
