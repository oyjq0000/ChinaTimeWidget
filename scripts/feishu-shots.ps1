# 飞书同步弹窗八态视觉验证（U6，scripts/feishu-shots.ps1）
# 每个状态一个独立临时数据目录（CHINA_CLOCK_DATA_DIR），绝不触碰真实 %APPDATA%；
# 只管理本脚本自己启动的进程；进程死了立刻 throw 不再截图；finally 恢复环境变量并清理。
# 说明：场景 6/7 用假凭据，程序会向 open.feishu.cn 发一次鉴权请求（与 --feishu-nettest
# 冒烟相同，无害），托盘图标短暂出现、约 15 秒后可能弹一个失败气泡——这正是 U4
# "打开期间后台同步失败 → 弹窗自动切 Error 态"的证据。单实例互斥体按数据目录派生，
# 不会与用户正在运行的时钟冲突。窗口按 UI Automation 的 NameProperty（窗口名「飞书同步」）
# 查找，取 BoundingRectangle 后 CopyFromScreen 截图，存到 preview\（已被 .gitignore 忽略）。
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class W {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr a, int x, int y, int w, int hh, uint f);
}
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
$oldDataDir = $env:CHINA_CLOCK_DATA_DIR   # 保留调用者原值，退出时还原
$fail = $null
$winName = [string]::Join('', @([char]0x98DE, [char]0x4E66, [char]0x540C, [char]0x6B65))  # 飞书同步

function New-DataDir([string]$ini) {
  $d = Join-Path ([IO.Path]::GetTempPath()) ('chinaclock-fshot-' + [Guid]::NewGuid().ToString('N'))
  New-Item -ItemType Directory -Force -Path $d | Out-Null
  if ($null -ne $ini -and $ini.Length -gt 0) {
    # UTF-8 无 BOM 与程序 Settings.Save 的写盘格式一致；缺的 key 一律走默认值
    [IO.File]::WriteAllText((Join-Path $d 'settings.ini'), $ini, (New-Object System.Text.UTF8Encoding($false)))
  }
  $script:dirs += $d
  return $d
}

function Start-Clock([string]$dataDir, [string]$demoMode) {
  $env:CHINA_CLOCK_DATA_DIR = $dataDir
  # $demoMode 为空 = 普通 --feishu-demo；'more' = --feishu-demo:more（「更多」折叠区默认展开）
  $arg = if ([string]::IsNullOrEmpty($demoMode)) { '--feishu-demo' } else { '--feishu-demo:' + $demoMode }
  $p = Start-Process -FilePath $exe -ArgumentList $arg -PassThru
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
  # 环境变量清掉，避免残留进程意外继承
  Remove-Item Env:CHINA_CLOCK_DATA_DIR -ErrorAction SilentlyContinue
}

function Find-Dialog {
  $root = [System.Windows.Automation.AutomationElement]::RootElement
  $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $winName)
  return $root.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)
}

function Shot-Dialog([string]$outName) {
  # 进程死了就别再截屏假装成功
  foreach ($proc in $script:spawned) {
    if ($proc.HasExited) { throw ("clock process exited before " + $outName + " (exit code " + $proc.ExitCode + ")") }
  }
  $el = $null
  for ($i = 0; $i -lt 30; $i++) {
    $el = Find-Dialog
    if ($null -ne $el) { break }
    Start-Sleep -Milliseconds 500
  }
  if ($null -eq $el) {
    # 失败取证：列出当前全部顶层窗口（名|PID），方便定位弹窗为何找不到
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $kids = $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
    $dump = @()
    foreach ($k in $kids) { $dump += ($k.Current.ProcessId.ToString() + " | [" + $k.Current.Name + "]") }
    [IO.File]::WriteAllLines((Join-Path $env:TEMP ('fshot-miss-' + [Guid]::NewGuid().ToString('N') + '.txt')), $dump)
    throw ("feishu dialog window not found before " + $outName)
  }
  $r = $el.Current.BoundingRectangle
  if ($r.Width -le 0 -or $r.Height -le 0) { throw ("dialog rect empty before " + $outName) }
  # C6：弹窗已整体去置顶——人机共用时段里它常被用户前台窗口盖住，CopyFromScreen
  # 会截到别人的画面。截图前临时拉 TOPMOST（只动 z 序不动位置），CopyFromScreen
  # 后撤回；进程随后即被杀，无残留。SetWindowPos 失败直接报错不假装成功
  $hwnd = [IntPtr]$el.Current.NativeWindowHandle
  if ($hwnd -eq [IntPtr]::Zero) { throw ("no hwnd before " + $outName) }
  if (-not [W]::SetWindowPos($hwnd, [IntPtr](-1), 0, 0, 0, 0, 0x0003)) { throw ("SetWindowPos TOPMOST failed before " + $outName) }  # NOMOVE|NOSIZE
  Start-Sleep -Milliseconds 400
  foreach ($proc in $script:spawned) {
    if ($proc.HasExited) { throw ("clock process exited before " + $outName + " (exit code " + $proc.ExitCode + ")") }
  }
  $bmp = New-Object System.Drawing.Bitmap([int]$r.Width, [int]$r.Height)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen([int]$r.Left, [int]$r.Top, 0, 0, (New-Object System.Drawing.Size([int]$r.Width, [int]$r.Height)))
  [W]::SetWindowPos($hwnd, [IntPtr](-2), 0, 0, 0, 0, 0x0003) | Out-Null  # 撤回临时置顶：回普通层级
  $out = Join-Path $preview $outName
  $bmp.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
  $g.Dispose(); $bmp.Dispose()
  if (-not (Test-Path -LiteralPath $out)) { throw ("screenshot not written: " + $outName) }
  Write-Output ("saved: preview/" + $outName)
}

# 各场景的公共配置段（凭据/日历任意非空即可——界面只判非空，程序不会真的建表）。
# v1.5 日历版：同步目标键为 FeishuCalId（旧键 FeishuTableApp/TableId/DocUrl 已废弃）
$stamp = Get-Date
$lastSync = $stamp.AddMinutes(-7).ToString('yyyy-MM-dd HH:mm')
$lastErrAt = $stamp.AddMinutes(-9).ToString('yyyy-MM-dd HH:mm')
$common = "FeishuAppId=cli_demo_app_for_shot`r`n" +
          "FeishuSecretEnc=ZmFrZS1zZWNyZXQ=`r`n" +
          "FeishuCalId=feishu.cn_calSHOT0000@group.calendar.feishu.cn`r`n" +
          "FeishuOpenId=ou_shotdemo0000`r`n" +
          "FeishuPollMinutes=10`r`n"

try {
  # ---- 1 未配置：无 settings.ini，主卡片 = 凭据/手机号输入 + 教程按钮 ----
  Start-Clock (New-DataDir $null)
  Start-Sleep -Milliseconds 3500
  Shot-Dialog 'feishu-unconfigured.png'
  Stop-All
  Start-Sleep -Milliseconds 500

  # ---- 2 连接未完成：有凭据缺日历（恰缺其一）----
  # 注意只写凭据两行——带上 FeishuCalId 就成了"配置齐全"的暂停态
  $iniCredOnly = "FeishuAppId=cli_demo_app_for_shot`r`n" + "FeishuSecretEnc=ZmFrZS1zZWNyZXQ=`r`n"
  Start-Clock (New-DataDir $iniCredOnly)
  Start-Sleep -Milliseconds 3500
  Shot-Dialog 'feishu-connectfailed.png'
  Stop-All
  Start-Sleep -Milliseconds 500

  # ---- 3 已暂停：配置齐全 + Enabled=false ----
  $iniPaused = $common + "FeishuEnabled=false`r`n" + "FeishuLastSync=$lastSync`r`n"
  Start-Clock (New-DataDir $iniPaused)
  Start-Sleep -Milliseconds 3500
  Shot-Dialog 'feishu-paused.png'
  Stop-All
  Start-Sleep -Milliseconds 500

  # ---- 4 失败·应用未加「机器人」：引导去后台添加，仅 [重试] ----
  $iniFm = $common + "FeishuEnabled=true`r`n" + "FeishuLastSync=$lastSync`r`n" +
    "FeishuLastError=创建日历失败：[190007] app bot_id not found`r`n" +
    "FeishuLastErrorAt=$lastErrAt`r`n" +
    "FeishuLastErrorKind=BotMissing`r`n"
  Start-Clock (New-DataDir $iniFm)
  Start-Sleep -Milliseconds 3500
  Shot-Dialog 'feishu-error-botmissing.png'
  Stop-All
  Start-Sleep -Milliseconds 500

  # ---- 5 失败·同步日历被删：主按钮 [重新连接并建日历]（需确认） ----
  $iniCm = $common + "FeishuEnabled=true`r`n" + "FeishuLastSync=$lastSync`r`n" +
    "FeishuLastError=读取日历日程失败：[191000] calendar not found`r`n" +
    "FeishuLastErrorAt=$lastErrAt`r`n" +
    "FeishuLastErrorKind=CalendarMissing`r`n"
  Start-Clock (New-DataDir $iniCm)
  Start-Sleep -Milliseconds 3500
  Shot-Dialog 'feishu-error-calendarmissing.png'
  Stop-All
  Start-Sleep -Milliseconds 500

  # ---- 6/7 同一实例：先截 Syncing（赶在 15 秒定时器之前），
  #      再等后台轮询鉴权失败（假凭据）截 Error——U4 实时刷新的证据 ----
  $iniSync = $common + "FeishuEnabled=true`r`n" + "FeishuLastSync=$lastSync`r`n"
  Start-Clock (New-DataDir $iniSync)
  Start-Sleep -Milliseconds 3000
  Shot-Dialog 'feishu-syncing.png'
  # 首个 15s 定时器触发 MaybePoll（_lastPoll=MinValue 立即到期）→ 假凭据鉴权失败 →
  # SetFatal 落盘 → 弹窗 2s 定时器自动重绘为 Error 态
  Start-Sleep -Milliseconds 23000
  Shot-Dialog 'feishu-syncing-after-fail.png'
  Stop-All
  Start-Sleep -Milliseconds 500

  # ---- 8 已连接·「更多 ▾」展开态（V2）：更换凭据两行输入 + 保存并重新连接 + 红字断开连接 ----
  #      用暂停态配置（Enabled=false），后台不会轮询，截图不受 15 秒定时器影响
  Start-Clock (New-DataDir $iniPaused) 'more'
  Start-Sleep -Milliseconds 3500
  Shot-Dialog 'feishu-syncing-more.png'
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
