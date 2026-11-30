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

# MCP config sample. Default install: no env override, so bridge and the GUI both
# resolve the shared %APPDATA%\ChinaClock data directory (re-audit R08: a data-dir
# env in the sample split AI and GUI onto two separate agenda sets). Portable users
# add the env block themselves and set the SAME variable for the GUI (see README).
# Must stay valid JSON: hosts parse it as-is.
$bridgeJson = '{' + "`r`n" +
    '  "mcpServers": {' + "`r`n" +
    '    "tickumo-agenda": {' + "`r`n" +
    '      "command": "C:\\ChinaClock\\ChinaClockMcpBridge.exe",' + "`r`n" +
    '      "args": []' + "`r`n" +
    '    }' + "`r`n" +
    '  }' + "`r`n" +
    '}' + "`r`n"
[IO.File]::WriteAllText((Join-Path $ArtifactDirectory 'mcp-config-sample.json'), $bridgeJson,
    (New-Object System.Text.UTF8Encoding($false)))

# SHA256 manifest driven by the SAME explicit payload list as the zip (re-audit R10:
# hashing Get-ChildItem of the whole artifact dir listed CI logs that are not in the
# zip, and a rerun could hash the previous zip into the new manifest).
$payloadNames = @('TaskbarChinaClock.exe', 'ChinaClockMcpBridge.exe', 'mcp-config-sample.json')
$hashLines = @()
foreach ($name in $payloadNames) {
    $f = Join-Path $ArtifactDirectory $name
    if (-not (Test-Path -LiteralPath $f)) { throw ('Missing payload file: ' + $f) }
    $hash = (Get-FileHash -LiteralPath $f -Algorithm SHA256).Hash.ToLowerInvariant()
    $hashLines += ($hash + '  ' + $name)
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

# The zip's own checksum, written as a separate .sha256 file (re-audit: printing it
# to the log only means it never reaches the user; the file ships next to the zip)
$zipHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText((Join-Path $ArtifactDirectory ($zipName + '.zip.sha256')),
    ($zipHash + '  ' + $zipName + '.zip' + "`r`n"),
    (New-Object System.Text.UTF8Encoding($false)))
Write-Host ('release bundle: ' + $zipPath)
Write-Host ('zip sha256: ' + $zipHash)
Write-Host (($hashLines | Out-String).TrimEnd())
