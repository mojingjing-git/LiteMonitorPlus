#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$Fxc = "${env:ProgramFiles(x86)}\Windows Kits\10\bin\10.0.22621.0\x64\fxc.exe"
)

$ErrorActionPreference = 'Stop'
$shaderRoot = Join-Path (Split-Path $PSScriptRoot -Parent) 'resources/shaders'
if (-not (Test-Path -LiteralPath $Fxc -PathType Leaf)) {
    throw "Shader compiler missing: $Fxc"
}

$targets = @(
    @('FullscreenVS.hlsl', 'VSMain', 'vs_5_0', 'FullscreenVS.cso'),
    @('BackgroundPrepPS.hlsl', 'PSMain', 'ps_5_0', 'BackgroundPrepPS.cso'),
    @('KawaseDownPS.hlsl', 'PSMain', 'ps_5_0', 'KawaseDownPS.cso'),
    @('KawaseUpPS.hlsl', 'PSMain', 'ps_5_0', 'KawaseUpPS.cso'),
    @('MaterialLiquidGlassPS.hlsl', 'PSMain', 'ps_5_0', 'MaterialLiquidGlassPS.cso'),
    @('MaterialCyberHudPS.hlsl', 'PSMain', 'ps_5_0', 'MaterialCyberHudPS.cso'),
    @('MaterialVaporSynthPS.hlsl', 'PSMain', 'ps_5_0', 'MaterialVaporSynthPS.cso'),
    @('MaterialNixieBrassPS.hlsl', 'PSMain', 'ps_5_0', 'MaterialNixieBrassPS.cso'),
    @('MaterialCrtTerminalPS.hlsl', 'PSMain', 'ps_5_0', 'MaterialCrtTerminalPS.cso'),
    @('MaterialFrostedMinimalPS.hlsl', 'PSMain', 'ps_5_0', 'MaterialFrostedMinimalPS.cso'),
    @('PostCompositePS.hlsl', 'PSMain', 'ps_5_0', 'PostCompositePS.cso')
)

$compiledPaths = $targets | ForEach-Object -Parallel {
    $entry = $_
    $srcPath = Join-Path $using:shaderRoot $entry[0]
    if (-not (Test-Path -LiteralPath $srcPath -PathType Leaf)) {
        throw "Shader source missing: $srcPath"
    }
    $outPath = Join-Path $using:shaderRoot $entry[3]
    $output = & $using:Fxc /nologo /O3 /WX /T $entry[2] /E $entry[1] /I $using:shaderRoot /Fo $outPath $srcPath 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Shader compilation failed ($($entry[0])): $($output | Out-String)"
    }
    $outPath
} -ThrottleLimit 8

Write-Host "Compiled $($compiledPaths.Count) modular shaders with /WX (0 warnings, 0 errors)."
