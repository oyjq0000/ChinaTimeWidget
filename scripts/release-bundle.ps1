# Package the verified binaries into a release zip with a MCP config sample
# and a SHA256 manifest. Runs inside CI after verify.ps1 has passed.
# ASCII only: Windows PowerShell 5.1 reads BOM-less scripts as ANSI.
param(
    [string]$ArtifactDirectory = '',
    [string]$Tag = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($ArtifactDirectory)) {
    $ArtifactDirectory = Join-Path $repoRoot 'artifacts\windows'
}
$ArtifactDirectory = [IO.Path]::GetFullPath($ArtifactDirectory)

$mainExe = Join-Path $ArtifactDirectory 'TaskbarChinaClock.exe'
$bridgeExe = Join-Path $ArtifactDirectory 'ChinaClockMcpBridge.exe'
foreach ($f in @($mainExe, $bridgeExe)) {
    if (-not (Test-Path -LiteralPath $f)) { throw ('Missing binary: ' + $f) }
}

# MCP config sample: path placeholder the user replaces with their deploy directory.
$bridgeJson = '{' + "`r`n" +
    '  "mcpServers": {' + "`r`n" +
    '    "tickumo-agenda": {' + "`r`n" +
    '      "command": "C:\\ChinaClock\\ChinaClockMcpBridge.exe",' + "`r`n" +
    '      "args": [],' + "`r`n" +
    '      "env": { "CHINA_CLOCK_DATA_DIR": "C:\\ChinaClock\\data" }' + "`r`n" +
    '    }' + "`r`n" +
    '  }' + "`r`n" +
    '}' + "`r`n"
[IO.File]::WriteAllText((Join-Path $ArtifactDirectory 'mcp-config-sample.json'), $bridgeJson,
    (New-Object System.Text.UTF8Encoding($false)))

# SHA256 manifest over everything we ship
$hashLines = @()
foreach ($f in @(Get-ChildItem -LiteralPath $ArtifactDirectory -File)) {
    $hash = (Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $hashLines += ($hash + '  ' + $f.Name)
}
[IO.File]::WriteAllLines((Join-Path $ArtifactDirectory 'SHA256SUMS.txt'), $hashLines,
    (New-Object System.Text.UTF8Encoding($false)))

# Zip bundle named after the tag so a release maps to exactly one commit build
$zipName = if ([string]::IsNullOrWhiteSpace($Tag)) { 'tickumo-windows' } else { 'tickumo-windows-' + $Tag }
$zipPath = Join-Path $ArtifactDirectory ($zipName + '.zip')
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
Compress-Archive -Path (Join-Path $ArtifactDirectory 'TaskbarChinaClock.exe'),
                         (Join-Path $ArtifactDirectory 'ChinaClockMcpBridge.exe'),
                         (Join-Path $ArtifactDirectory 'mcp-config-sample.json'),
                         (Join-Path $ArtifactDirectory 'SHA256SUMS.txt') `
    -DestinationPath $zipPath

Write-Host ('release bundle: ' + $zipPath)
Write-Host (($hashLines | Out-String).TrimEnd())
