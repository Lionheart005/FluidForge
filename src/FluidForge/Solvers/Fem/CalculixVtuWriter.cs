using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace FluidForge.Solvers.Fem
{
    /// <summary>
    /// Lightweight native C# VTK XML UnstructuredGrid (<c>.vtu</c>) writer supporting
    /// <c>VTK_TETRA</c> (type 10) and <c>VTK_QUADRATIC_TETRA</c> (type 24) with nodal
    /// <c>Displacement_mm</c> (vector) and <c>VonMises_MPa</c> (scalar) fields.
    /// Zero external dependencies (no <c>ccx2paraview</c>).
    /// </summary>
    public static class CalculixVtuWriter
    {
        public static void Write(
            string vtuPath,
            IReadOnlyDictionary<int, FemNode> nodes,
            IReadOnlyList<FemTetElement> elements,
            FemParseResult result)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(vtuPath);
            ArgumentNullException.ThrowIfNull(nodes);
            ArgumentNullException.ThrowIfNull(elements);
            ArgumentNullException.ThrowIfNull(result);

            List<FemNode> orderedNodes = nodes.Values.OrderBy(n => n.Id).ToList();
            var nodeIdToIndex = new Dictionary<int, int>(orderedNodes.Count);
            for (int i = 0; i < orderedNodes.Count; i++)
                nodeIdToIndex[orderedNodes[i].Id] = i;

            string? dir = Path.GetDirectoryName(vtuPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            using var sw = new StreamWriter(vtuPath, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            sw.WriteLine("<?xml version=\"1.0\"?>");
            sw.WriteLine("<VTKFile type=\"UnstructuredGrid\" version=\"0.1\" byte_order=\"LittleEndian\">");
            sw.WriteLine("  <UnstructuredGrid>");
            sw.WriteLine($"    <Piece NumberOfPoints=\"{orderedNodes.Count}\" NumberOfCells=\"{elements.Count}\">");

            // PointData: Displacement_mm (3-component vector) and VonMises_MPa (scalar)
            sw.WriteLine("      <PointData Vectors=\"Displacement_mm\" Scalars=\"VonMises_MPa\">");
            sw.WriteLine("        <DataArray type=\"Float64\" Name=\"Displacement_mm\" NumberOfComponents=\"3\" format=\"ascii\">");
            foreach (FemNode n in orderedNodes)
            {
                var u = result.DisplacementsMm.TryGetValue(n.Id, out var disp) ? disp : (0.0, 0.0, 0.0);
                sw.WriteLine(string.Format(CultureInfo.InvariantCulture, "          {0:G9} {1:G9} {2:G9}", u.Item1, u.Item2, u.Item3));
            }
            sw.WriteLine("        </DataArray>");

            sw.WriteLine("        <DataArray type=\"Float64\" Name=\"VonMises_MPa\" NumberOfComponents=\"1\" format=\"ascii\">");
            foreach (FemNode n in orderedNodes)
            {
                double vm = result.NodalVonMisesMPa.TryGetValue(n.Id, out double v) ? v : 0.0;
                sw.WriteLine(string.Format(CultureInfo.InvariantCulture, "          {0:G9}", vm));
            }
            sw.WriteLine("        </DataArray>");

            sw.WriteLine("        <DataArray type=\"Float64\" Name=\"MaxPrincipal_MPa\" NumberOfComponents=\"1\" format=\"ascii\">");
            foreach (FemNode n in orderedNodes)
            {
                double s1 = result.NodalMaxPrincipalMPa.TryGetValue(n.Id, out double v) ? v : 0.0;
                sw.WriteLine(string.Format(CultureInfo.InvariantCulture, "          {0:G9}", s1));
            }
            sw.WriteLine("        </DataArray>");

            sw.WriteLine("        <DataArray type=\"Float64\" Name=\"BuildDirStress_MPa\" NumberOfComponents=\"1\" format=\"ascii\">");
            foreach (FemNode n in orderedNodes)
            {
                double sb = result.NodalBuildDirStressMPa.TryGetValue(n.Id, out double v) ? v : 0.0;
                sw.WriteLine(string.Format(CultureInfo.InvariantCulture, "          {0:G9}", sb));
            }
            sw.WriteLine("        </DataArray>");

            // 0 = evaluated, 1 = explicit exclusion (zone / ClampExclusionRadiusMm), 2 = detected stress singularity
            sw.WriteLine("        <DataArray type=\"Int32\" Name=\"StressExcluded\" NumberOfComponents=\"1\" format=\"ascii\">");
            foreach (FemNode n in orderedNodes)
            {
                int flag = result.SingularExcludedNodes.Contains(n.Id) ? 2 : (result.ExplicitlyExcludedNodes.Contains(n.Id) ? 1 : 0);
                sw.WriteLine("          " + flag.ToString(CultureInfo.InvariantCulture));
            }
            sw.WriteLine("        </DataArray>");

            if (result.BucklingMode1DisplacementsMm.Count > 0)
            {
                sw.WriteLine("        <DataArray type=\"Float64\" Name=\"BuckleMode1_Disp_mm\" NumberOfComponents=\"3\" format=\"ascii\">");
                foreach (FemNode n in orderedNodes)
                {
                    var u = result.BucklingMode1DisplacementsMm.TryGetValue(n.Id, out var disp) ? disp : (0.0, 0.0, 0.0);
                    sw.WriteLine(string.Format(CultureInfo.InvariantCulture, "          {0:G9} {1:G9} {2:G9}", u.Item1, u.Item2, u.Item3));
                }
                sw.WriteLine("        </DataArray>");
            }

            if (result.ModalMode1DisplacementsMm.Count > 0)
            {
                sw.WriteLine("        <DataArray type=\"Float64\" Name=\"Mode1_Disp_mm\" NumberOfComponents=\"3\" format=\"ascii\">");
                foreach (FemNode n in orderedNodes)
                {
                    var u = result.ModalMode1DisplacementsMm.TryGetValue(n.Id, out var disp) ? disp : (0.0, 0.0, 0.0);
                    sw.WriteLine(string.Format(CultureInfo.InvariantCulture, "          {0:G9} {1:G9} {2:G9}", u.Item1, u.Item2, u.Item3));
                }
                sw.WriteLine("        </DataArray>");
            }
            sw.WriteLine("      </PointData>");

            // Points
            sw.WriteLine("      <Points>");
            sw.WriteLine("        <DataArray type=\"Float64\" NumberOfComponents=\"3\" format=\"ascii\">");
            foreach (FemNode n in orderedNodes)
            {
                sw.WriteLine(string.Format(CultureInfo.InvariantCulture, "          {0:G9} {1:G9} {2:G9}", n.X, n.Y, n.Z));
            }
            sw.WriteLine("        </DataArray>");
            sw.WriteLine("      </Points>");

            // Cells (CalculiX C3D10 node ordering matches VTK_QUADRATIC_TETRA (24) directly!)
            sw.WriteLine("      <Cells>");
            sw.WriteLine("        <DataArray type=\"Int32\" Name=\"connectivity\" format=\"ascii\">");
            foreach (FemTetElement el in elements)
            {
                sw.Write("          ");
                for (int k = 0; k < el.Nodes.Length; k++)
                {
                    if (k > 0) sw.Write(' ');
                    sw.Write(nodeIdToIndex[el.Nodes[k]].ToString(CultureInfo.InvariantCulture));
                }
                sw.WriteLine();
            }
            sw.WriteLine("        </DataArray>");

            sw.WriteLine("        <DataArray type=\"Int32\" Name=\"offsets\" format=\"ascii\">");
            int offset = 0;
            sw.Write("          ");
            for (int i = 0; i < elements.Count; i++)
            {
                offset += elements[i].Nodes.Length;
                if (i > 0) sw.Write(' ');
                sw.Write(offset.ToString(CultureInfo.InvariantCulture));
            }
            sw.WriteLine();
            sw.WriteLine("        </DataArray>");

            sw.WriteLine("        <DataArray type=\"UInt8\" Name=\"types\" format=\"ascii\">");
            sw.Write("          ");
            for (int i = 0; i < elements.Count; i++)
            {
                int vtkType = elements[i].Order == 1 ? 10 : 24;
                if (i > 0) sw.Write(' ');
                sw.Write(vtkType.ToString(CultureInfo.InvariantCulture));
            }
            sw.WriteLine();
            sw.WriteLine("        </DataArray>");
            sw.WriteLine("      </Cells>");

            sw.WriteLine("    </Piece>");
            sw.WriteLine("  </UnstructuredGrid>");
            sw.WriteLine("</VTKFile>");
        }
    }
}
