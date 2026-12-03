# 官网 / README 截图：面板(浅/深) / 当日详情 / 年月选择器 / 近期日程 / 日程编辑器 / 设置窗 / 飞书同步卡 / 任务栏时钟
# 全部走 --xxx-demo 免鼠标入口；每张图一个隔离临时数据目录（CHINA_CLOCK_DATA_DIR），
# 不读不写真实 %APPDATA%\ChinaClock，只结束自己启动的进程，退出时还原环境变量并清理临时目录。
# 窗口内容用 PrintWindow 取（不怕被其他窗口遮挡），窗口圆角以外转成透明。
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class SW {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
  [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int idx);
  public struct RECT { public int L, T, R, B; }
}
'@
[SW]::SetProcessDPIAware() | Out-Null
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms

$repo = Split-Path -Parent $PSScriptRoot
$out = Join-Path $repo 'docs'
$exe = Join-Path $repo 'TaskbarChinaClock.exe'
if (-not (Test-Path -LiteralPath $exe)) { throw ('exe not found: ' + $exe) }
$spawned = New-Object System.Collections.ArrayList
$dirs = New-Object System.Collections.ArrayList
$oldDataDir = $env:CHINA_CLOCK_DATA_DIR
$utf8 = New-Object System.Text.UTF8Encoding($false)
$accent = '#FF6B28'   # 品牌亮橙做强调色（应用支持自定义强调色）

# 示例日程按主时区（北京时间）的"今天"生成，面板里才会落在"今天"格子上
$bj = [TimeZoneInfo]::FindSystemTimeZoneById('China Standard Time')
$today = [TimeZoneInfo]::ConvertTimeFromUtc([DateTime]::UtcNow, $bj).Date
function D([int]$add) { return $today.AddDays($add).ToString('yyyy-MM-dd') }
$agenda = @(
  '# 示例日程（截图用）',
  ((D 0) + '|15:00 产品评审会'),
  ((D 0) + '|20:30 健身'),
  ((D 1) + '|提交季度周报'),
  ((D 3) + ' ' + (D 5) + '|出差 · 上海'),
  ('提前 1 ' + (D 7) + '|项目上线'),
  ('每年 ' + (D 9).Substring(5) + '|妈妈生日'),
  ('倒数 ' + (D 20) + '|元旦'),
  '农历 12-08|腊八节'
)   # 每条整体加括号：PowerShell 里逗号优先级高于加号，不加会被拆成多行

function New-DataDir([string]$theme, [string]$extraIni) {
  $d = Join-Path ([IO.Path]::GetTempPath()) ('chinaclock-site-' + [Guid]::NewGuid().ToString('N'))
  New-Item -ItemType Directory -Force -Path $d | Out-Null
  $ini = "ThemeMode=$theme`r`nAccent=$accent`r`nShowWeekNumbers=true`r`n" + $extraIni
  [IO.File]::WriteAllText((Join-Path $d 'settings.ini'), $ini, $utf8)
  [IO.File]::WriteAllLines((Join-Path $d 'agenda.txt'), [string[]]$agenda, $utf8)
  [void]$dirs.Add($d)
  return $d
}

function Start-Clock([string]$dataDir, [string]$argLine) {
  $env:CHINA_CLOCK_DATA_DIR = $dataDir
  if ([string]::IsNullOrEmpty($argLine)) { $p = Start-Process -FilePath $exe -PassThru }
  else { $p = Start-Process -FilePath $exe -ArgumentList $argLine -PassThru }
  [void]$spawned.Add($p)
  return $p
}

function Stop-All {
  foreach ($p in $spawned) { try { if (-not $p.HasExited) { $p.Kill() }; $p.WaitForExit(3000) | Out-Null } catch { } }
  $spawned.Clear()
  Remove-Item Env:CHINA_CLOCK_DATA_DIR -ErrorAction SilentlyContinue
}

function Get-Wins([int]$procId) {
  $script:wins = New-Object System.Collections.ArrayList
  $cb = [SW+EnumProc]{
    param($h, $l)
    $o = [uint32]0; [SW]::GetWindowThreadProcessId($h, [ref]$o) | Out-Null
    if ($o -eq $procId -and [SW]::IsWindowVisible($h)) {
      $r = New-Object SW+RECT; [SW]::GetWindowRect($h, [ref]$r) | Out-Null
      $wd = $r.R - $r.L; $ht = $r.B - $r.T
      # ExStyle 一并记录：面板带一个独立阴影窗（WS_EX_TRANSPARENT，比主窗大 5px），
      # 取内容时必须排除，否则拍到的是透明阴影
      if ($wd -gt 0 -and $ht -gt 0) { [void]$script:wins.Add(@{ H = $h; L = $r.L; T = $r.T; R = $r.R; B = $r.B; W = $wd; Ht = $ht; Ex = [SW]::GetWindowLong($h, -20) }) }
    }
    return $true }
  [SW]::EnumWindows($cb, [IntPtr]::Zero) | Out-Null
  return @($script:wins | Sort-Object { $_.W * $_.Ht })
}

# mode: largest = 最大窗口（面板/设置窗/飞书卡）；union = 全部大窗口合并（面板 + 当日详情卡）；
#       small = 最小的编辑器窗；overlay = 任务栏时钟覆盖窗
function Wait-Win([int]$procId, [string]$mode) {
  for ($i = 0; $i -lt 60; $i++) {
    $all = @(Get-Wins $procId | Where-Object { ($_.Ex -band 0x20) -eq 0 })   # 0x20 = WS_EX_TRANSPARENT（阴影窗）
    $pick = @()
    if ($mode -eq 'largest') { $pick = @($all | Where-Object { $_.W -ge 200 } | Select-Object -Last 1) }
    elseif ($mode -eq 'union') { $pick = @($all | Where-Object { $_.W -ge 200 -and $_.Ht -ge 100 }) }
    elseif ($mode -eq 'small') { $pick = @($all | Where-Object { $_.W -ge 220 -and $_.W -le 640 -and $_.Ht -ge 150 } | Select-Object -First 1) }
    elseif ($mode -eq 'overlay') { $pick = @($all | Where-Object { $_.W -le 200 -and $_.Ht -le 90 } | Select-Object -Last 1) }
    if ($pick.Count -gt 0) { Start-Sleep -Milliseconds 900; return $pick }
    Start-Sleep -Milliseconds 250
  }
  throw ('window not found: mode=' + $mode + ' pid=' + $procId)
}

function Save-Shot($wins, [string]$path) {
  $L = [int]::MaxValue; $T = [int]::MaxValue; $R = 0; $B = 0
  foreach ($w in $wins) {
    if ($w.L -lt $L) { $L = $w.L }; if ($w.T -lt $T) { $T = $w.T }
    if ($w.R -gt $R) { $R = $w.R }; if ($w.B -gt $B) { $B = $w.B }
  }
  $wd = $R - $L; $ht = $B - $T
  $key = [System.Drawing.Color]::Magenta
  $bmp = New-Object System.Drawing.Bitmap($wd, $ht)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.Clear($key)
  foreach ($w in $wins) {
    $tmp = New-Object System.Drawing.Bitmap($w.W, $w.Ht)
    $tg = [System.Drawing.Graphics]::FromImage($tmp)
    $tg.Clear($key)
    $hdc = $tg.GetHdc()
    [SW]::PrintWindow($w.H, $hdc, 2) | Out-Null   # PW_RENDERFULLCONTENT
    $tg.ReleaseHdc($hdc); $tg.Dispose()
    # PrintWindow 把窗口 Region（圆角）以外填成纯黑：左上角在圆角外，是纯黑即说明有区域外填充，
    # 逐窗先把纯黑转透明再合成——否则面板窗左侧预留区（黑）会盖住旁边的详情卡
    $c00 = $tmp.GetPixel(0, 0)
    if ($c00.A -eq 255 -and $c00.R -eq 0 -and $c00.G -eq 0 -and $c00.B -eq 0) { $tmp.MakeTransparent([System.Drawing.Color]::Black) }
    $g.DrawImageUnscaled($tmp, $w.L - $L, $w.T - $T)
    $tmp.Dispose()
  }
  $g.Dispose()
  # PrintWindow 没画出内容（整张都是键色）时退回屏幕截图（窗口均置顶）
  $blank = $true
  $sx = [Math]::Max(1, [int]($wd / 12)); $sy = [Math]::Max(1, [int]($ht / 12))
  for ($x = 2; $x -lt $wd -and $blank; $x += $sx) {
    for ($y = 2; $y -lt $ht; $y += $sy) { if ($bmp.GetPixel($x, $y) -ne $key) { $blank = $false; break } }
  }
  if ($blank) {
    $bmp.Dispose()
    $bmp = New-Object System.Drawing.Bitmap($wd, $ht)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($L, $T, 0, 0, (New-Object System.Drawing.Size($wd, $ht)))
    $g.Dispose()
    $key = $bmp.GetPixel(0, 0)
  }
  $bmp.MakeTransparent($key)
  # 裁掉四周全透明的边距（面板窗左侧预留了详情卡位置，单独拍面板时是透明的）
  $rect = New-Object System.Drawing.Rectangle(0, 0, $bmp.Width, $bmp.Height)
  $bd = $bmp.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
  $stride = $bd.Stride; $bytes = New-Object byte[] ($stride * $bmp.Height)
  [System.Runtime.InteropServices.Marshal]::Copy($bd.Scan0, $bytes, 0, $bytes.Length)
  $x0 = $bmp.Width; $y0 = $bmp.Height; $x1 = -1; $y1 = -1
  for ($y = 0; $y -lt $bmp.Height; $y++) {
    $row = $y * $stride + 3
    for ($x = 0; $x -lt $bmp.Width; $x++) {
      if ($bytes[$row + $x * 4] -ne 0) {
        if ($x -lt $x0) { $x0 = $x }; if ($x -gt $x1) { $x1 = $x }
        if ($y -lt $y0) { $y0 = $y }; if ($y -gt $y1) { $y1 = $y }
      }
    }
  }
  $bmp.UnlockBits($bd)
  if ($x1 -ge 0) {
    $crop = New-Object System.Drawing.Rectangle($x0, $y0, ($x1 - $x0 + 1), ($y1 - $y0 + 1))
    $cut = $bmp.Clone($crop, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $bmp.Dispose(); $bmp = $cut
    $wd = $bmp.Width; $ht = $bmp.Height
  }
  $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
  $bmp.Dispose()
  Write-Output ('saved: ' + (Split-Path -Leaf $path) + ' (' + $wd + 'x' + $ht + ')')
}

function Shot([string]$name, [string]$argLine, [string]$mode, [string]$theme, [string]$extraIni) {
  try {
    $p = Start-Clock (New-DataDir $theme $extraIni) $argLine
    $wins = Wait-Win $p.Id $mode
    Save-Shot $wins (Join-Path $out $name)
  } catch { Write-Output ('FAILED ' + $name + ': ' + $_.Exception.Message) }
  finally { Stop-All; Start-Sleep -Milliseconds 400 }
}

try {
  Shot 'panel-light.png'   '--show-panel'   'largest' '1' ''
  Shot 'panel-dark.png'    '--show-panel'   'largest' '2' ''
  Shot 'day-detail.png'    '--day-detail'   'union'   '1' ''
  Shot 'picker.png'        '--picker-demo'  'largest' '1' ''
  Shot 'agenda-list.png'   '--list-demo'    'largest' '1' ''
  Shot 'agenda-editor.png' '--agenda-demo'  'small'   '1' ''
  Shot 'settings.png'      '--settings:1'   'largest' '1' ''

  # 飞书同步"已连接 · 自动同步中"状态卡：假配置（无真实凭据；轮询间隔拉长，避免截图前发起同步）
  $nowText = [DateTime]::Now.ToString('yyyy-MM-dd HH:mm')
  $feishu = 'FeishuAppId=cli_demo_app_for_shot' + "`r`n" + 'FeishuSecretEnc=ZmFrZS1zZWNyZXQ=' + "`r`n" +
    'FeishuTableApp=appSHOTTOKEN0000' + "`r`n" + 'FeishuTableId=tblSHOT0001' + "`r`n" +
    'FeishuDocUrl=https://example.feishu.cn/docs/shot' + "`r`n" + 'FeishuPollMinutes=10' + "`r`n" +
    'FeishuEnabled=true' + "`r`n" + 'FeishuLastSync=' + $nowText + "`r`n"
  Shot 'feishu-sync.png'   '--feishu-demo'  'largest' '1' $feishu

  # 任务栏时钟：覆盖窗内容贴到同色任务栏条上（不含桌面上的其他托盘图标）
  try {
    $p = Start-Clock (New-DataDir '0' '') ''
    $wins = Wait-Win $p.Id 'overlay'
    Start-Sleep -Seconds 5   # 等后台实测原生钟槽位完成后的最终排版（否则拍到的是几何估算的临时宽度）
    $wins = @(Get-Wins $p.Id | Where-Object { $_.W -le 200 -and $_.Ht -le 90 } | Select-Object -Last 1)
    $tmpPath = Join-Path ([IO.Path]::GetTempPath()) ('chinaclock-site-ov-' + [Guid]::NewGuid().ToString('N') + '.png')
    Save-Shot $wins $tmpPath
    $ov = [System.Drawing.Image]::FromFile($tmpPath)
    $bg = $ov.GetPixel(0, 0)   # 覆盖窗自己的底色（应用采样自任务栏）
    $strip = New-Object System.Drawing.Bitmap(200, 48)
    $g = [System.Drawing.Graphics]::FromImage($strip)
    $g.Clear($bg)
    $g.DrawImageUnscaled($ov, 200 - $ov.Width - 12, [int]((48 - $ov.Height) / 2))
    $g.Dispose()
    $strip.Save((Join-Path $out 'clock.png'), [System.Drawing.Imaging.ImageFormat]::Png)
    $strip.Dispose(); $ov.Dispose()
    Remove-Item $tmpPath -Force -ErrorAction SilentlyContinue
    Write-Output 'saved: docs/clock.png (200x48)'
  } catch { Write-Output ('FAILED clock.png: ' + $_.Exception.Message) }
  finally { Stop-All }
} finally {
  Stop-All
  if ($null -ne $oldDataDir) { $env:CHINA_CLOCK_DATA_DIR = $oldDataDir } else { Remove-Item Env:CHINA_CLOCK_DATA_DIR -ErrorAction SilentlyContinue }
  foreach ($d in $dirs) { try { Remove-Item -Recurse -Force $d -ErrorAction Stop } catch { } }
}
Write-Output 'done'
