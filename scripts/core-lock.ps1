<#
.SYNOPSIS
    Optional read-only protection of the FluidForge core during agent sessions (Phase 6, 6C.3).

.DESCRIPTION
    Sets (lock) or clears (unlock) the Windows read-only attribute on every file tracked by git under
    src/FluidForge/, schemas/ and studio/. Build output (bin/, obj/, node_modules/, dist/) is not tracked and stays
    writable, so builds keep working. On Windows the read-only attribute protects files from being modified or
    deleted by most tools but does not stop new files from being created in those folders.

    This is hygiene, not a security boundary: anyone can unlock. The authority on core integrity is the Control
    Room's independent git check, which works whether or not this lock is used.

.EXAMPLE
    .\scripts\core-lock.ps1 lock
.EXAMPLE
    .\scripts\core-lock.ps1 status
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet('lock', 'unlock', 'status')]
    [string]$Command = 'status'
)

$ErrorActionPreference = 'Stop'
$repo = (& git -C (Join-Path $PSScriptRoot '..') rev-parse --show-toplevel).Trim()
if ($LASTEXITCODE -ne 0) { throw "Not a git repository: $PSScriptRoot\.." }
$paths = @('src/FluidForge', 'schemas', 'studio')
$files = @(& git -C $repo ls-files -- @paths) | Where-Object { $_ } | ForEach-Object { Join-Path $repo $_ }
if ($files.Count -eq 0) { throw "[CORE-LOCK] no tracked files under $($paths -join ', ')" }

switch ($Command) {
    'lock' {
        foreach ($f in $files) { if (Test-Path -LiteralPath $f) { (Get-Item -LiteralPath $f).IsReadOnly = $true } }
        Write-Host "[CORE-LOCK] locked $($files.Count) files ($($paths -join ', ')). Unlock: .\scripts\core-lock.ps1 unlock"
    }
    'unlock' {
        foreach ($f in $files) { if (Test-Path -LiteralPath $f) { (Get-Item -LiteralPath $f).IsReadOnly = $false } }
        Write-Host "[CORE-LOCK] unlocked $($files.Count) files."
    }
    'status' {
        $writable = @($files | Where-Object { (Test-Path -LiteralPath $_) -and -not (Get-Item -LiteralPath $_).IsReadOnly }).Count
        if ($writable -eq 0) { Write-Host "[CORE-LOCK] locked: 0 of $($files.Count) protected files writable." }
        else { Write-Host "[CORE-LOCK] unlocked: $writable of $($files.Count) protected files writable." }
    }
}
