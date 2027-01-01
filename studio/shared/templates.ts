/**
 * Project templates (src/projects/_Template*) as offered by "New project" (K3). The keys are the values of
 * `FluidForge --new-project <Name> --template <Key>` (src/FluidForge/Cli/NewProjectCommand.cs).
 */
export interface ProjectTemplate {
  key: string;
  folder: string;
  label: string;
  /** Production CFD preset of the template ("" = no CFD stage, e.g. the structural FEM template). */
  simulationPreset: string;
  /** WP 7.5.4: production FEM preset of a structural template. */
  femPreset?: string;
}

export const PROJECT_TEMPLATES: ProjectTemplate[] = [
  { key: "Internal3D", folder: "_TemplateInternal3D", label: "Internal flow 3D (PicoGK + ShapeKernel → OpenFOAM)", simulationPreset: "Internal3D:Turbulent:StandardFine" },
  { key: "Vascular3D", folder: "_TemplateVascular3D", label: "Vascular branched channels (Kernels.Vascular → OpenFOAM)", simulationPreset: "Internal3D:Turbulent:StandardFine" },
  { key: "3D", folder: "_Template3D", label: "External flow 3D (PicoGK → Gmsh 3D → SU2)", simulationPreset: "External3D:Turbulent:StandardFine" },
  { key: "2D", folder: "_Template2D", label: "External flow 2D (Planar2D → Gmsh 2D → SU2)", simulationPreset: "External2D:Turbulent:StandardFine" },
  { key: "Fem", folder: "_TemplateFem", label: "Structural FEM (PicoGK solid → CalculiX, no CFD)", simulationPreset: "", femPreset: "Fem:StaticLinear:StandardFine" }
];

/**
 * Suggested template per PhysicsIntent. Structural-only problems start from the FEM template; coupled problems start
 * from the template of their flow part and add the FEM stages in workflow.json (docs/modular-workflows.md).
 */
export const TEMPLATE_FOR_INTENT: Record<string, string> = {
  InternalCfd: "Internal3D",
  Vascular3D: "Vascular3D",
  External3D: "3D",
  Planar2D: "2D",
  StructuralFem: "Fem",
  CoupledCfdFem: "Internal3D",
  CfdSolidSimpFem: "Vascular3D"
};

export const templateFor = (intent: string): ProjectTemplate =>
  PROJECT_TEMPLATES.find(t => t.key === TEMPLATE_FOR_INTENT[intent]) ?? PROJECT_TEMPLATES[0];
