# Build and verify on Windows with the inbox .NET Framework compiler.
# No deployment, live app startup, holiday fetch, or Feishu network test.
# ASCII source keeps this compatible with Windows PowerShell 5.1.
param(
    [string]$ArtifactDirectory = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($ArtifactDirectory)) {
    $ArtifactDirectory = Join-Path $repoRoot 'artifacts\windows'
}
$ArtifactDirectory = [IO.Path]::GetFullPath($ArtifactDirectory)
New-Item -ItemType Directory -Force -Path $ArtifactDirectory | Out-Null
$utf8 = New-Object System.Text.UTF8Encoding($false)
[Console]::OutputEncoding = $utf8

function Save-Report([string]$Name, [string]$Report) {
    [IO.File]::WriteAllText((Join-Path $ArtifactDirectory $Name), $Report, $utf8)
    Write-Host $Report
}

function Assert-PassingReport([string]$Label, [string]$Report, [int]$MinimumChecks) {
    $summary = [regex]::Match($Report, '(?m)^RESULT: ALL PASS \((\d+) checks\)\s*$')
    if (-not $summary.Success -or $Report -match '(?m)^\[FAIL\]') {
        throw ($Label + ' did not report ALL PASS without failures.')
    }
    if ([int]$summary.Groups[1].Value -lt $MinimumChecks) {
        throw ($Label + ' ran fewer checks than expected: ' + $summary.Groups[1].Value)
    }
}

Start-Transcript -Path (Join-Path $ArtifactDirectory 'verification.log') -Force | Out-Null
Push-Location $repoRoot
try {
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    if (-not (Test-Path -LiteralPath $csc)) {
        throw ('The .NET Framework compiler was not found: ' + $csc)
    }

    $iconPath = Join-Path $repoRoot 'TaskbarChinaClock.ico'
    $committedIconHash = if (Test-Path -LiteralPath $iconPath) { (Get-FileHash -LiteralPath $iconPath -Algorithm SHA256).Hash } else { '' }
    $iconPreviewDirectory = Join-Path $ArtifactDirectory 'icons'
    & (Join-Path $repoRoot 'make-ico.ps1') -OutputPath $iconPath -PreviewDirectory $iconPreviewDirectory
    if (-not (Test-Path -LiteralPath $iconPath)) {
        throw 'Icon generation did not produce TaskbarChinaClock.ico.'
    }
    Copy-Item -LiteralPath $iconPath -Destination $ArtifactDirectory -Force
    if ($committedIconHash -ne (Get-FileHash -LiteralPath $iconPath -Algorithm SHA256).Hash) {
        throw 'The checked-in ICO differs from the shared C# renderer. The ICO has been regenerated; commit it and rerun verification.'
    }

    $gacRoot = Join-Path $env:WINDIR 'Microsoft.NET\assembly\GAC_MSIL'
    $references = @(
        'System.dll',
        'System.Drawing.dll',
        'System.Windows.Forms.dll',
        (Join-Path $gacRoot 'UIAutomationClient\v4.0_4.0.0.0__31bf3856ad364e35\UIAutomationClient.dll'),
        (Join-Path $gacRoot 'UIAutomationTypes\v4.0_4.0.0.0__31bf3856ad364e35\UIAutomationTypes.dll'),
        (Join-Path $gacRoot 'WindowsBase\v4.0_4.0.0.0__31bf3856ad364e35\WindowsBase.dll')
    )
    $mainArgs = @('-nologo', '-target:winexe', '-win32icon:TaskbarChinaClock.ico', '-out:TaskbarChinaClock.exe')
    foreach ($reference in $references) { $mainArgs += '-r:' + $reference }
    $mainArgs += 'TaskbarChinaClock.cs'
    & $csc @mainArgs
    if ($LASTEXITCODE -ne 0) { throw ('Main application compilation failed: ' + $LASTEXITCODE) }

    & $csc -nologo -target:exe -out:ChinaClockMcpBridge.exe -r:System.dll ChinaClockMcpBridge.cs
    if ($LASTEXITCODE -ne 0) { throw ('MCP bridge compilation failed: ' + $LASTEXITCODE) }
    $mainExe = Join-Path $repoRoot 'TaskbarChinaClock.exe'
    $bridgeExe = Join-Path $repoRoot 'ChinaClockMcpBridge.exe'
    Copy-Item -LiteralPath $mainExe, $bridgeExe -Destination $ArtifactDirectory -Force

    # The GUI executable returns immediately to a shell unless explicitly waited for.
    # Remove any old report so a crash cannot reuse a previous successful result.
    $mainReportPath = Join-Path $repoRoot 'selftest-result.txt'
    if (Test-Path -LiteralPath $mainReportPath) { Remove-Item -LiteralPath $mainReportPath -Force }
    $mainTest = Start-Process -FilePath $mainExe -ArgumentList '--selftest' -Wait -PassThru
    if (-not (Test-Path -LiteralPath $mainReportPath)) { throw 'Main self-test did not write a result.' }
    $mainReport = [IO.File]::ReadAllText($mainReportPath, [Text.Encoding]::UTF8)
    Save-Report 'main-selftest.txt' $mainReport
    if ($mainTest.ExitCode -ne 0) { throw ('Main self-test exited with code ' + $mainTest.ExitCode) }
    Assert-PassingReport 'Main self-test' $mainReport 148

    # The existing bridge self-test always returns zero; its text is the verdict.
    $bridgeLines = @(& $bridgeExe --selftest)
    $bridgeExit = $LASTEXITCODE
    $bridgeReport = $bridgeLines -join [Environment]::NewLine
    Save-Report 'bridge-selftest.txt' $bridgeReport
    if ($bridgeExit -ne 0) { throw ('Bridge self-test exited with code ' + $bridgeExit) }
    Assert-PassingReport 'Bridge self-test' $bridgeReport 53

    # The protocol script owns a temporary agenda directory, never the user's data.
    # It also reports failures as text rather than setting a failing exit code.
    $protocolLines = @(& (Join-Path $repoRoot 'mcp-bridge-test.ps1'))
    $protocolReport = $protocolLines -join [Environment]::NewLine
    Save-Report 'mcp-protocol-test.txt' $protocolReport
    Assert-PassingReport 'MCP protocol test' $protocolReport 26

    Write-Host 'Windows build and all three verification suites passed.'
}
finally {
    Pop-Location
    Stop-Transcript | Out-Null
}
