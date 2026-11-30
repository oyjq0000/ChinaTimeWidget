# 第二波交互测试：日程圆点 → 悬停日程提示 → 单击日期卡片 → 设置窗口截图
# 审查 T15/R11 重写：数据写入独立临时目录（CHINA_CLOCK_DATA_DIR），不触碰真实
# %APPDATA%；只管理本脚本自己启动的进程；种子日期相对测试当天生成；
# 退出时还原调用者的环境变量。几何按当前面板布局（逻辑 708x575：卡片区 244 +
# 月历区 464，格宽 58/行高 60，周一为首列）；单击打开日期卡片（编辑入口已收敛到
# 卡片按钮，旧"双击编辑器"语义已移除）。这是视觉探针：进程/窗口不存在即失败退出，
# 截图仅作人工比对，不自动判定 UI 正确性。
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class W {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint x, uint y, uint d, UIntPtr i);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  public struct RECT { public int L, T, R, B; }
}
'@
[W]::SetProcessDPIAware() | Out-Null
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
$dir = $PSScriptRoot
$oldDataDir = $env:CHINA_CLOCK_DATA_DIR   # 保留调用者原值，退出时还原

# ---- 独立测试数据目录（绝不写真实用户数据）----
$dataDir = Join-Path ([IO.Path]::GetTempPath()) ('chinaclock-wave2-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $dataDir | Out-Null
$env:CHINA_CLOCK_DATA_DIR = $dataDir
$spawned = @()
$fail = $null
try {

# 测试设置：浅色 + 红强调色 + 周数列 + 东京第二时钟；并预置日程（相对今天）
$tomorrow = (Get-Date).Date.AddDays(1).ToString('yyyy-MM-dd')
$nextWeek = (Get-Date).Date.AddDays(7).ToString('yyyy-MM-dd')
$cfg = Join-Path $dataDir 'settings.ini'
Set-Content -Path $cfg -Value @('ShowSeconds=True','ShowWeekday=True','ShowDateLine=True','CustomTimeFormat=','ShowSecondClock=True','SecondTzId=Tokyo Standard Time','SecondTzLabel=东京','ShowWeekNumbers=True','ThemeMode=1','Accent=#C94F4F','AutoFetchHolidays=False','HolidaysFetchedAt=') -Encoding UTF8
Set-Content -Path (Join-Path $dataDir 'agenda.txt') -Value @(
  "$tomorrow|提交周报", "$tomorrow|15:00 例会", "$nextWeek|口径评审") -Encoding UTF8

function Find-BigWindow($procId) {
  $found = [IntPtr]::Zero
  $cb = [W+EnumProc]{
    param($h, $l)
    $pid2 = 0
    [W]::GetWindowThreadProcessId($h, [ref]$pid2) | Out-Null
    if ($pid2 -eq $script:targetPid -and [W]::IsWindowVisible($h)) {
      $r = New-Object W+RECT
      [W]::GetWindowRect($h, [ref]$r) | Out-Null
      if (($r.R - $r.L) -gt 300 -and ($r.B - $r.T) -gt 400) { $script:hit = $h; return $false }
    }
    return $true
  }
  $script:targetPid = $procId; $script:hit = [IntPtr]::Zero
  [W]::EnumWindows($cb, [IntPtr]::Zero) | Out-Null
  return $script:hit
}

function Wait-Window($procId) {
  foreach ($i in 1..25) {
    if ($script:proc.HasExited) { throw "process exited before showing a window (single-instance data-dir mutex or startup crash?)" }
    $hw = Find-BigWindow $procId
    if ($hw -ne [IntPtr]::Zero) { return $hw }
    Start-Sleep -Milliseconds 200
  }
  throw 'window not found'
}

function Assert-Alive([string]$step) {
  foreach ($proc in $spawned) {
    if (-not $proc.HasExited) { return }
  }
  throw "clock process died at step: $step"
}

function Shot-Rect($r, $name) {
  $m = 8
  $scr = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
  $x = [Math]::Max(0, $r.L - $m); $y = [Math]::Max(0, $r.T - $m)
  $w2 = [Math]::Min($scr.Width - $x, ($r.R - $r.L) + $m * 2)
  $h2 = [Math]::Min($scr.Height - $y, ($r.B - $r.T) + $m * 2)
  $bmp = New-Object System.Drawing.Bitmap($w2, $h2)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen($x, $y, 0, 0, (New-Object System.Drawing.Size($w2, $h2)))
  $out = Join-Path $dir $name
  $bmp.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
  $g.Dispose(); $bmp.Dispose()
  if (-not (Test-Path -LiteralPath $out)) { throw "screenshot not written: $name" }
  Write-Output "saved: $name"
}

function Get-Rect($hw) {
  $r = New-Object W+RECT
  [W]::GetWindowRect($hw, [ref]$r) | Out-Null
  return $r
}

# 今天在月历网格里的格心（当前布局逻辑 708x575）：月历区起点 244（左侧为卡片预留），
# 格心 x = 244 + 14(pad) + 30(周数列) + 58*col + 29；行心 y = 225 + 60*row
function Get-TodayCell([datetime]$day) {
  $col = ([int][dayofweek]$day.DayOfWeek + 6) % 7          # Mon=0..Sun=6
  $first = New-Object datetime($day.Year, $day.Month, 1)
  $offset = ([int][dayofweek]$first.DayOfWeek + 6) % 7
  $row = [Math]::Floor(($offset + $day.Day - 1) / 7)
  $x = 317 + 58 * $col
  $y = 225 + 60 * $row
  return @([int]$x, [int]$y)
}

# ---- 1. 日历面板：圆点/悬停/单击卡片 ----
$p = Start-Process -FilePath (Join-Path $dir 'TaskbarChinaClock.exe') -ArgumentList '--show-panel' -PassThru
$spawned += $p
Start-Sleep -Milliseconds 600
$hw = Wait-Window $p.Id
$r = Get-Rect $hw
$w = $r.R - $r.L; $h = $r.B - $r.T
$cell = Get-TodayCell (Get-Date)
$tx = $r.L + [int][Math]::Round($cell[0] * $w / 708.0)
$ty = $r.T + [int][Math]::Round($cell[1] * $h / 575.0)

Shot-Rect $r 'ag-1-dot.png'                                    # 格底圆点
[W]::SetCursorPos($tx, $ty) | Out-Null
Start-Sleep -Milliseconds 1000
Assert-Alive 'hover'
Shot-Rect $r 'ag-2-tip.png'                                    # 悬停日程提示
[W]::mouse_event(0x02,0,0,0,[UIntPtr]::Zero); Start-Sleep -Milliseconds 60
[W]::mouse_event(0x04,0,0,0,[UIntPtr]::Zero)                   # 单击 → 日期卡片
Start-Sleep -Milliseconds 900
Assert-Alive 'card click'
$r2 = Get-Rect $hw
Shot-Rect $r2 'ag-3-card.png'                                  # 日期卡片（含日程/编辑按钮）

# ---- 2. 设置窗口 ----
try { if (-not $p.HasExited) { $p.Kill() } } catch { }
Start-Sleep -Milliseconds 400
$p2 = Start-Process -FilePath (Join-Path $dir 'TaskbarChinaClock.exe') -ArgumentList '--settings' -PassThru
$spawned += $p2
Start-Sleep -Milliseconds 1500
$hw2 = Wait-Window $p2.Id
Shot-Rect (Get-Rect $hw2) 'settings.png'

} catch {
  $fail = $_
} finally {
  # 只停本脚本启动的进程（绝不按进程名误杀用户正在运行的时钟）
  foreach ($proc in $spawned) { try { if (-not $proc.HasExited) { $proc.Kill() } } catch { } }
  if ($null -ne $oldDataDir) { $env:CHINA_CLOCK_DATA_DIR = $oldDataDir }
  else { Remove-Item Env:CHINA_CLOCK_DATA_DIR -ErrorAction SilentlyContinue }
  Start-Sleep -Milliseconds 300
  try { Remove-Item -Recurse -Force $dataDir -ErrorAction Stop } catch { }
}
if ($fail -ne $null) { Write-Output ("FAILED: " + $fail.Message); exit 1 }
Write-Output 'done'
