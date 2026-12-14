param(
    [string]$FanControlDir = "C:\Program Files (x86)\FanControl",
    [string]$OutFile = (Join-Path $PSScriptRoot "FanControl.MoliEc.dll")
)

$ErrorActionPreference = "Stop"

$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$netstandard = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\netstandard.dll"
$pluginsDll = Join-Path $FanControlDir "FanControl.Plugins.dll"
$source = Join-Path $PSScriptRoot "MoliEcFanControl.cs"

if (-not (Test-Path $csc)) {
    throw "csc.exe not found at $csc"
}
if (-not (Test-Path $netstandard)) {
    throw "netstandard.dll not found at $netstandard"
}
if (-not (Test-Path $pluginsDll)) {
    throw "FanControl.Plugins.dll not found at $pluginsDll. Pass -FanControlDir <path> to your FanControl installation."
}

& $csc /nologo /target:library /optimize+ /warn:4 `
    /out:$OutFile `
    /reference:$netstandard `
    /reference:$pluginsDll `
    $source

if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

$info = Get-Item $OutFile
Write-Host ("Built {0} ({1} bytes)" -f $info.FullName, $info.Length)
