# Compiles roller_demo.cs and opens the three-pane roller demo.
# Optional args (any order): camera IP, freerun
#   .\run_roller_demo.ps1 169.254.0.82
#   .\run_roller_demo.ps1 freerun
#   .\run_roller_demo.ps1 169.254.0.82 freerun

$ErrorActionPreference = "Stop"

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
if ($env:SICK_3D_STREAM_SDK -and (Test-Path $env:SICK_3D_STREAM_SDK)) {
    $sdk = $env:SICK_3D_STREAM_SDK
} else {
    $sdk = Join-Path (Split-Path -Parent $scriptDir) "3D_Stream_SDK-4.3.0.20661"
}
$managed = Join-Path $sdk "Examples\GenIStream\dotNet\Sick.GenIStreamDotNet.dll"
$interop = Join-Path $sdk "Examples\GenIStream\dotNet\GenIStreamDotNetInterop.dll"
$gentl = Join-Path $sdk "GenTL producer\x64-release\SICKGigEVisionTL.cti"
$genicam = Join-Path $sdk "GenICam\library\CPP\bin\Win64_x64"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$bin = Join-Path $scriptDir "bin"

if (!(Test-Path $managed)) {
    throw "SDK assembly not found: $managed  (set SICK_3D_STREAM_SDK or place the SDK next to this repo)"
}
if (!(Test-Path $csc)) { throw ".NET Framework compiler not found: $csc" }

New-Item -ItemType Directory -Force -Path $bin | Out-Null
Get-ChildItem $sdk -Recurse -Include *.dll,*.cti | Unblock-File -ErrorAction SilentlyContinue

Copy-Item $managed $bin -Force
Copy-Item $interop $bin -Force
Copy-Item $gentl $bin -Force
Copy-Item (Join-Path $genicam "*.dll") $bin -Force

$exe = Join-Path $bin "roller_demo.exe"
& $csc /nologo /platform:x64 /target:winexe `
    /out:$exe `
    /r:System.Windows.Forms.dll `
    /r:System.Drawing.dll `
    /r:$managed `
    (Join-Path $scriptDir "roller_demo.cs")
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if ($args.Count -gt 0) {
    Start-Process -FilePath $exe -WorkingDirectory $bin -ArgumentList @($args)
} else {
    Start-Process -FilePath $exe -WorkingDirectory $bin
}
