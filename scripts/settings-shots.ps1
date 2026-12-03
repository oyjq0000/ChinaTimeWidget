# Main-timezone "follow system" checkbox visual verification (Z3, scripts/settings-shots.ps1).
# ASCII-only source; the Chinese window title is built from char codes so this file
# stays ASCII (PowerShell 5.1 reads BOM-less scripts as ANSI).
# Each state runs in an isolated temp data dir (CHINA_CLOCK_DATA_DIR) - the real
# %APPDATA%\ChinaClock is never touched. The single-instance mutex is derived from
# the data dir, so this coexists with any deployed clock. Only processes started
# here are killed (by the Process object, never by name); finally restores the env
# var and removes the temp dirs.
# Flow: write settings.ini (MainTzFollowSystem False/True, ThemeMode=0), start the
# exe with --settings:1 (opens the settings window directly on page 1), locate the
# window via UI Automation by name, capture it with CopyFromScreen into preview\.
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class W { [DllImport("user32.dll")] public static extern bool SetProcessDPIAware(); }
'@
[W]::SetProcessDPIAware() | Out-Null
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$repo = Split-Path -Parent $PSScriptRoot
$preview = Join-Path $repo 'preview'
New-Item -ItemType Directory -Force -Path $preview | Out-Null
$exe = Join-Path $repo 'TaskbarChinaClock.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw ('exe not found: ' + $exe) }
$spawned = @()
$dirs = @()
$curPid = 0
$oldDataDir = $env:CHINA_CLOCK_DATA_DIR   # restore at exit
$fail = $null
# Settings window title: Brand.DisplayName + " . set" in Chinese
# (chars: 0x523B 0x8C46 0x20 0x00B7 0x20 0x8BBE 0x7F6E)
$winName = [string]::Join('', @([char]0x523B, [char]0x8C46, [char]0x20, [char]0x00B7, [char]0x20, [char]0x8BBE, [char]0x7F6E))

function New-DataDir([string]$ini) {
  $d = Join-Path ([IO.Path]::GetTempPath()) ('chinaclock-zshot-' + [Guid]::NewGuid().ToString('N'))
  New-Item -ItemType Directory -Force -Path $d | Out-Null
  # UTF-8 without BOM, same as the app's Settings.Save format; missing keys keep defaults
  [IO.File]::WriteAllText((Join-Path $d 'settings.ini'), $ini, (New-Object System.Text.UTF8Encoding($false)))
  $script:dirs += $d
  return $d
}

function Start-Clock([string]$dataDir) {
  $env:CHINA_CLOCK_DATA_DIR = $dataDir
  $p = Start-Process -FilePath $exe -ArgumentList '--settings:1' -PassThru
  $script:spawned = @($p)
  $script:curPid = $p.Id
}

function Stop-All {
  foreach ($proc in $script:spawned) {
    try {
      if (-not $proc.HasExited) { $proc.Kill() }
      $proc.WaitForExit(3000) | Out-Null
    } catch { }
  }
  $script:spawned = @()
  # drop the env var so no leftover process can inherit it
  Remove-Item Env:CHINA_CLOCK_DATA_DIR -ErrorAction SilentlyContinue
}

function Find-SettingsWindow {
  $root = [System.Windows.Automation.AutomationElement]::RootElement
  $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $winName)
  return $root.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)
}

function Shot-Window([string]$outName) {
  # never fake success after the process died
  foreach ($proc in $script:spawned) {
    if ($proc.HasExited) { throw ("clock process exited before " + $outName + " (exit code " + $proc.ExitCode + ")") }
  }
  $el = $null
  for ($i = 0; $i -lt 30; $i++) {
    $el = Find-SettingsWindow
    if ($null -ne $el) { break }
    Start-Sleep -Milliseconds 500
  }
  if ($null -eq $el) {
    # forensics: dump all top-level windows (pid | name) to find why it was missed
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $kids = $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
    $dump = @()
    foreach ($k in $kids) { $dump += ($k.Current.ProcessId.ToString() + " | [" + $k.Current.Name + "]") }
    [IO.File]::WriteAllLines((Join-Path $env:TEMP ('zshot-miss-' + [Guid]::NewGuid().ToString('N') + '.txt')), $dump)
    throw ("settings window not found before " + $outName)
  }
  $r = $el.Current.BoundingRectangle
  if ($r.Width -le 0 -or $r.Height -le 0) { throw ("window rect empty before " + $outName) }
  # anti-occlusion: the UIA element at the rect centre must belong to this instance's
  # process - if another window covers the moment, CopyFromScreen would capture it
  $cx = [int]($r.Left + $r.Width / 2)
  $cy = [int]($r.Top + $r.Height / 2)
  $ok = $false
  for ($i = 0; $i -lt 12; $i++) {
    $pt = New-Object System.Windows.Point($cx, $cy)
    $top = [System.Windows.Automation.AutomationElement]::FromPoint($pt)
    if ($null -ne $top -and $top.Current.ProcessId -eq $script:curPid) { $ok = $true; break }
    Start-Sleep -Milliseconds 700
    foreach ($proc in $script:spawned) {
      if ($proc.HasExited) { throw ("clock process exited before " + $outName + " (exit code " + $proc.ExitCode + ")") }
    }
  }
  if (-not $ok) { throw ("settings window covered by another window before " + $outName) }
  $bmp = New-Object System.Drawing.Bitmap([int]$r.Width, [int]$r.Height)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen([int]$r.Left, [int]$r.Top, 0, 0, (New-Object System.Drawing.Size([int]$r.Width, [int]$r.Height)))
  $out = Join-Path $preview $outName
  $bmp.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
  $g.Dispose(); $bmp.Dispose()
  if (-not (Test-Path -LiteralPath $out)) { throw ("screenshot not written: " + $outName) }
  Write-Output ("saved: preview/" + $outName)
}

try {
  # ---- unchecked: combo enabled, plain description ----
  Start-Clock (New-DataDir ("MainTzFollowSystem=False`r`nThemeMode=0`r`n"))
  Start-Sleep -Milliseconds 4000
  Shot-Window 'settings-maintz-off.png'
  Stop-All
  Start-Sleep -Milliseconds 500

  # ---- checked: combo greyed, description shows the live system zone ----
  Start-Clock (New-DataDir ("MainTzFollowSystem=True`r`nThemeMode=0`r`n"))
  Start-Sleep -Milliseconds 4000
  Shot-Window 'settings-maintz-on.png'
  Stop-All

} catch {
  $fail = $_
} finally {
  Stop-All
  if ($null -ne $oldDataDir) { $env:CHINA_CLOCK_DATA_DIR = $oldDataDir }
  else { Remove-Item Env:CHINA_CLOCK_DATA_DIR -ErrorAction SilentlyContinue }
  foreach ($d in $dirs) { try { Remove-Item -Recurse -Force $d -ErrorAction Stop } catch { } }
}
if ($null -ne $fail) { Write-Output ("FAILED: " + $fail.ToString()); exit 1 }
Write-Output 'done'
