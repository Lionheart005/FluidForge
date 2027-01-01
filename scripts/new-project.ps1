<#
.SYNOPSIS
    Creates a new project from a template: a thin wrapper around `FluidForge --new-project`.

.DESCRIPTION
    A project is a folder under src/projects/ (the folder name IS the project name).
    The work is done by the FluidForge CLI, the single implementation used by this script,
    the Control Room's "New project" dialog and AI agents (docs/agent-playbook.md). It copies
    the template and replaces the placeholder word ("MyProject", "MyProject2D",
    "MyInternalProject" or "MyVascularProject") in file names, class names, namespaces and
    JSON file headers. On Linux / WSL call the CLI directly:

        dotnet run --project src/FluidForge -- --new-project Propeller --template 3D

    No manual registration is required: ProjectRegistry discovers the new
    IProjectDefinition at startup via reflection.

.PARAMETER Name
    The project name and folder name. Must be a valid C# identifier because it also
    becomes the class name (<Name>Project) and namespace (FluidForge.Projects.<Name>).

.PARAMETER Template
    Template to copy: '3D' (uses _Template3D, default), '2D' (uses _Template2D), 'Internal3D' (uses _TemplateInternal3D),
    'Vascular3D' (uses _TemplateVascular3D, organic branched channels via FluidForge.Kernels.Vascular),
    or 'Fem' (uses _TemplateFem, structural-only PicoGK solid -> CalculiX, no CFD).

.EXAMPLE
    .\scripts\new-project.ps1 Propeller
    Creates src/projects/Propeller/ and prints the next steps.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [string]$Name,

    [Parameter(Position = 1)]
    [ValidateSet('3D', '2D', 'Internal3D', 'Vascular3D', 'Fem')]
    [string]$Template = '3D'
)

$ErrorActionPreference = 'Stop'

$RepoRoot = Split-Path -Parent $PSScriptRoot
$AppProject = Join-Path $RepoRoot 'src\FluidForge\FluidForge.csproj'

Push-Location $RepoRoot
try {
    & dotnet run --project $AppProject -- --new-project $Name --template $Template
    if ($LASTEXITCODE -ne 0) { throw "FluidForge --new-project failed (exit code $LASTEXITCODE)." }
}
finally {
    Pop-Location
}
