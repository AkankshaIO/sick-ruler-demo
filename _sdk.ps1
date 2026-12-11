# Shared SDK path resolution for run_*.ps1 scripts.
# Prefer SICK_3D_STREAM_SDK, else sibling folder next to this repo.

function Get-SickSdkRoot {
    if ($env:SICK_3D_STREAM_SDK -and (Test-Path $env:SICK_3D_STREAM_SDK)) {
        return $env:SICK_3D_STREAM_SDK
    }
    $scriptDir = Split-Path -Parent $MyInvocation.PSScriptRoot
    if (-not $scriptDir) {
        $scriptDir = Split-Path -Parent $PSScriptRoot
    }
    # When dot-sourced from a run_*.ps1, $PSScriptRoot is the repo root.
    $repoRoot = $PSScriptRoot
    $sibling = Join-Path (Split-Path -Parent $repoRoot) "3D_Stream_SDK-4.3.0.20661"
    if (Test-Path $sibling) {
        return $sibling
    }
    throw "SICK 3D Stream SDK not found. Set SICK_3D_STREAM_SDK or place 3D_Stream_SDK-4.3.0.20661 next to this repo."
}
