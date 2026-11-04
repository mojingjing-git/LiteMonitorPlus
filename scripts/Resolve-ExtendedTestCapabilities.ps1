#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet(4,5)][int] $Tier,
    [switch] $Network,
    [switch] $AsJson
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$manifest = Get-Content -LiteralPath (Join-Path $root 'tests/test-tiers.json') -Raw | ConvertFrom-Json
$baseline = Get-Content -LiteralPath (Join-Path $root 'tests/test-tier-baseline.json') -Raw | ConvertFrom-Json -AsHashtable
$enabled = @('Desktop','Gpu','Hardware')
if ($Network) { $enabled += 'Network' }
$covered = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($rule in $manifest.classes) {
    $prefix = $rule.assembly + '|' + $rule.class + '.'
    foreach ($key in $baseline.Keys) {
        if (-not $key.StartsWith($prefix, [StringComparison]::Ordinal)) { continue }
        $methodName = $key.Substring($prefix.Length)
        $method = @($rule.methods | Where-Object { $_.method -ceq $methodName })
        $method = if ($method.Count) { $method[0] } else { $null }
        if ($method -and $method.harness) { continue }
        $effectiveTier = if ($method -and $null -ne $method.tier) { $method.tier } else { $rule.tier }
        if ($effectiveTier -ne $Tier) { continue }
        $caps = if ($method -and $method.PSObject.Properties.Name -contains 'capabilities' -and
                    $null -ne $method.capabilities) {
            $method.capabilities
        } else { $rule.capabilities }
        foreach ($cap in $caps) { [void]$covered.Add($cap) }
    }
}
$result = [pscustomobject]@{
    Capabilities = @($enabled | Sort-Object -Unique)
    RequiredCapabilities = @($enabled | Where-Object { $covered.Contains($_) } | Sort-Object -Unique)
}
if ($AsJson) { $result | ConvertTo-Json -Compress } else { $result }
