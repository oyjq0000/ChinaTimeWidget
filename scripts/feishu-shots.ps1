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
  # 防遮挡：取矩形中心的 UIA 元素，必须仍属于本实例进程——被其他窗口（游戏浮层/
  # 气泡等）盖住的瞬间 CopyFromScreen 会截到别人的画面，这里重试等它露出来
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
  if (-not $ok) { throw ("dialog covered by another window before " + $outName) }
  $bmp = New-Object System.Drawing.Bitmap([int]$r.Width, [int]$r.Height)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen([int]$r.Left, [int]$r.Top, 0, 0, (New-Object System.Drawing.Size([int]$r.Width, [int]$r.Height)))
  $out = Join-Path $preview $outName
  $bmp.Save($out, [System.Drawing.Imaging.ImageFormat]::Png)
  $g.Dispose(); $bmp.Dispose()
  if (-not (Test-Path -LiteralPath $out)) { throw ("screenshot not written: " + $outName) }
  Write-Output ("saved: preview/" + $outName)
}

# 各场景的公共配置段（凭据/表格任意非空即可——界面只判非空，程序不会真的建表）
$stamp = Get-Date
$lastSync = $stamp.AddMinutes(-7).ToString('yyyy-MM-dd HH:mm')
$lastErrAt = $stamp.AddMinutes(-9).ToString('yyyy-MM-dd HH:mm')
$common = "FeishuAppId=cli_demo_app_for_shot`r`n" +
          "FeishuSecretEnc=ZmFrZS1zZWNyZXQ=`r`n" +
          "FeishuTableApp=appSHOTTOKEN0000`r`n" +
          "FeishuTableId=tblSHOT0001`r`n" +
          "FeishuDocUrl=https://example.feishu.cn/docs/shot`r`n" +
          "FeishuPollMinutes=2`r`n"

try {
  # ---- 1 未配置：无 settings.ini，教程默认展开 ----
  Start-Clock (New-DataDir $null)
  Start-Sleep -Milliseconds 3500
  Shot-Dialog 'feishu-unconfigured.png'
  Stop-All
  Start-Sleep -Milliseconds 500

  # ---- 2 连接未完成：有凭据缺表格（恰缺其一），教程默认收起 ----
  # 注意只写凭据两行——带上 TableApp/TableId 就成了"配置齐全"的暂停态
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

  # ---- 4 失败·缺「解析」列：主按钮 [修复并重试] ----
  $iniFm = $common + "FeishuEnabled=true`r`n" + "FeishuLastSync=$lastSync`r`n" +
    "FeishuLastError=上传日程失败：[1254045] FieldNameNotFound`r`n" +
    "FeishuLastErrorAt=$lastErrAt`r`n" +
    "FeishuLastErrorKind=FieldMissing`r`n"
  Start-Clock (New-DataDir $iniFm)
  Start-Sleep -Milliseconds 3500
  Shot-Dialog 'feishu-error-fieldmissing.png'
  Stop-All
  Start-Sleep -Milliseconds 500

  # ---- 5 失败·「日程」列被改名：仅 [重试]，不提供任何修复 ----
  $iniCm = $common + "FeishuEnabled=true`r`n" + "FeishuLastSync=$lastSync`r`n" +
    "FeishuLastError=同步表格缺少「日程」列（可能被改名），已停止同步以防误删；请在飞书表格中恢复列名，或断开后重新连接`r`n" +
    "FeishuLastErrorAt=$lastErrAt`r`n" +
    "FeishuLastErrorKind=ColumnMissing`r`n"
  Start-Clock (New-DataDir $iniCm)
  Start-Sleep -Milliseconds 3500
  Shot-Dialog 'feishu-error-columnmissing.png'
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
