[CmdletBinding()]
# -Check 给已经编好的检查程序，不再编译也不跑后端检查；-Part 只跑其中一段：windows 主窗口，keys 热键和密码，flow 模拟 Codex
param([switch]$NoBuild, [switch]$BackendOnly, [string]$Check = '', [ValidateSet('all', 'windows', 'keys', 'flow')][string]$Part = 'all')

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$tag = [Guid]::NewGuid().ToString('N')
$dir = Join-Path $PSScriptRoot "out\$tag"
[void][IO.Directory]::CreateDirectory($dir)
Write-Host "测试目录：$dir"
if (!$NoBuild -and !$Check) { & (Join-Path $root 'build.ps1') }
$exe = Join-Path $root 'bin\CodexAwaySteer.exe'
if (!(Test-Path -LiteralPath $exe)) { throw '找不到托管程序' }

if ($Check) {
    $check = (Resolve-Path -LiteralPath $Check).Path
} else {
$fx = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$check = Join-Path $dir 'BackendChecks.exe'
# 与 build.ps1 使用同一组源码，覆盖 Sun、Ui、MenuWindow、MainWindow 和 TrayApp。
$inputs = (Get-ChildItem -LiteralPath (Join-Path $root 'src') -Filter '*.cs' -File).FullName
& (Join-Path $fx 'csc.exe') /nologo /platform:x64 /langversion:5 /nowarn:0108 /main:CodexAwaySteer.BackendChecks /codepage:65001 "/out:$check" `
    /r:System.Windows.Forms.dll /r:System.Runtime.Serialization.dll /r:System.Web.Extensions.dll `
    "/r:$fx\WPF\UIAutomationClient.dll" "/r:$fx\WPF\UIAutomationTypes.dll" "/r:$fx\WPF\WindowsBase.dll" `
    /r:System.Drawing.dll (Join-Path $PSScriptRoot 'BackendChecks.cs') (Join-Path $PSScriptRoot 'HotkeyChecks.cs') (Join-Path $PSScriptRoot 'ContinueChecks.cs') (Join-Path $PSScriptRoot 'QuotaChecks.cs') (Join-Path $PSScriptRoot 'CloserChecks.cs') (Join-Path $PSScriptRoot 'PresenceChecks.cs') @inputs
if ($LASTEXITCODE -ne 0) { throw '后端检查程序编译失败' }
& python -I (Join-Path $PSScriptRoot 'continue_fixture.py') (Join-Path $dir 'unit\continue')
if ($LASTEXITCODE -ne 0) { throw '自动继续合成库创建失败' }
& $check (Join-Path $dir 'unit')
if ($LASTEXITCODE -ne 0) { throw "后端检查失败：$LASTEXITCODE" }
& python -I (Join-Path $PSScriptRoot 'hook_checks.py')
if ($LASTEXITCODE -ne 0) { throw "托管联动钩子检查失败：$LASTEXITCODE" }
& python -I (Join-Path $PSScriptRoot 'presence_checks.py')
if ($LASTEXITCODE -ne 0) { throw "等待脚本检查失败：$LASTEXITCODE" }
if ($BackendOnly) { return }
}

# 不让模拟热键解开真实托管。启动热键测试、打开模拟托管和发解锁键前分别核对。
function Test-Hosting {
    $path = Join-Path $env:LOCALAPPDATA 'CodexAwaySteer\state.json'
    if (!(Test-Path -LiteralPath $path)) { return $false }
    $state = Get-Content -Raw -LiteralPath $path -Encoding UTF8 | ConvertFrom-Json
    return $state.hosting -eq $true
}
if (Test-Hosting) { Write-Host 'SKIP 正在托管，只执行后端检查'; return }
if ($Part -in 'all', 'windows') {
    & $check --windows (Join-Path $dir 'windows')
    if ($LASTEXITCODE -ne 0) { throw "真实窗口检查失败：$LASTEXITCODE" }
    if ($Part -eq 'windows') { return }
}
if ($Part -in 'all', 'keys') {
if (Test-Hosting) { Write-Host 'SKIP 正在托管，不运行热键和模拟窗口检查'; return }
& $check --keys
if ($LASTEXITCODE -ne 0) { throw "热键测试失败：$LASTEXITCODE" }
if (Test-Hosting) { Write-Host 'SKIP 正在托管，不运行密码解锁检查'; return }
& $check --pin $exe (Join-Path $dir 'pin')
if ($LASTEXITCODE -ne 0) { throw "密码解锁测试失败：$LASTEXITCODE" }
if ($Part -eq 'keys') { return }
}

$chrome = @("$env:ProgramFiles\Google\Chrome\Application\chrome.exe",
            "${env:ProgramFiles(x86)}\Google\Chrome\Application\chrome.exe",
            "$env:LOCALAPPDATA\Google\Chrome\Application\chrome.exe") |
    Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (!$chrome) { throw '没有找到本机 Chrome' }
if (![Environment]::Is64BitProcess) { throw '模拟测试需要 64 位 PowerShell' }
if (!('AwaySimWindow' -as [type])) {
    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class AwaySimWindow
{
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    struct INPUT
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public ushort vk;
        [FieldOffset(12)] public uint flags;
    }
    [DllImport("user32.dll")] static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool ShowWindowAsync(IntPtr hwnd, int command);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowText(IntPtr hwnd, StringBuilder buf, int count);
    public static string Title(IntPtr hwnd, int expectedPid)
    {
        int pid;
        GetWindowThreadProcessId(hwnd, out pid);
        if (pid != expectedPid) return "";
        var buf = new StringBuilder(512);
        GetWindowText(hwnd, buf, buf.Capacity);
        return buf.ToString();
    }
    public static bool Unlock()
    {
        ushort[] keys = { 0xa2, 0xa4, 0x4c, 0x4c, 0xa4, 0xa2 };
        var events = new INPUT[keys.Length];
        for (int i = 0; i < events.Length; ++i)
            events[i] = new INPUT { type = 1, vk = keys[i], flags = i < 3 ? 0u : 2u };
        return SendInput(6, events, Marshal.SizeOf(typeof(INPUT))) == 6;
    }
}
"@
}
function Assert-Check([bool]$ok, [string]$label) {
    if (!$ok) { throw "FAIL $label" }
    Write-Host "PASS $label"
}
function Wait-Until([scriptblock]$condition, [int]$seconds, [string]$label) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        if (& $condition) { return }
        Start-Sleep -Milliseconds 100
    } while ($clock.Elapsed.TotalSeconds -lt $seconds)
    throw "超时：$label"
}
function Start-Local([string]$file, [string]$arguments) {
    $p = [Diagnostics.ProcessStartInfo]::new($file, $arguments)
    $p.UseShellExecute = $false
    $p.WorkingDirectory = $dir
    $p.EnvironmentVariables['AWAY_SIM_TAG'] = $tag
    return [Diagnostics.Process]::Start($p)
}
$profileDir = Join-Path $dir 'chrome'
$queue = Join-Path $dir 'queue.json'
$probe = Join-Path $dir 'probe.txt'
$data = Join-Path $dir 'data'
$utf8 = [Text.UTF8Encoding]::new($false)
[IO.File]::WriteAllText($queue, '{"对话乙":1,"对话甲":2,"空队列":0}', $utf8)
$url = ([Uri]::new((Join-Path $PSScriptRoot 'mock-codex.html'))).AbsoluteUri + "#$tag"
$target = "模拟 Codex$tag"
$simArgs = "--sim `"$queue`" --data `"$data`""
$browser = $app = $inspect = $null
$hwnd = [IntPtr]::Zero
function Mock-Title { [AwaySimWindow]::Title($hwnd, $browser.Id) }
function Read-Logs {
    $logs = Join-Path $data 'logs'
    if (Test-Path -LiteralPath $logs) {
        foreach ($file in (Get-ChildItem -LiteralPath $logs -Filter '*.log' -File)) {
            [IO.File]::ReadAllLines($file.FullName, $utf8)
        }
    }
}
try {
    $chromeArgs = "--user-data-dir=`"$profileDir`" --app=`"$url`" --no-first-run --no-default-browser-check " +
                  '--disable-background-networking --disable-sync --disable-extensions --disable-background-mode ' +
                  '--force-renderer-accessibility=complete --disable-backgrounding-occluded-windows --window-position=60,60 --window-size=1050,700'
    $browser = Start-Local $chrome $chromeArgs
    Wait-Until {
        $browser.Refresh()
        !$browser.HasExited -and $browser.MainWindowTitle.Contains($target)
    } 15 '临时 Chrome 模拟窗口'
    $hwnd = $browser.MainWindowHandle
    # 启动器可能隐藏或最小化临时窗口；只还原本轮独立 Chrome 的主窗口。
    [void][AwaySimWindow]::ShowWindowAsync($hwnd, 4)
    Wait-Until { ![AwaySimWindow]::IsIconic($hwnd) } 5 '模拟窗口可见'
    $initial = Mock-Title
    Assert-Check ($initial.Contains($target) -and $initial.Contains('left=02100 sent=00000 bad=0 at=0 path=0')) '模拟页就绪'
    # 标题先于 Chrome 无障碍树可见。只允许在页面控件尚未出现时重试只读探测。
    $ready = [Diagnostics.Stopwatch]::StartNew()
    do {
        $inspect = Start-Local $exe "$simArgs --probe `"$probe`""
        if (!$inspect.WaitForExit(10000) -or $inspect.ExitCode -ne 0) { throw '模拟探测进程失败' }
        $result = [IO.File]::ReadAllText($probe, $utf8)
        if ((Mock-Title) -ne $initial -or $result -match 'MOCK_PAYLOAD|正文哨兵' -or
            (Test-Path -LiteralPath $data)) { throw '只读探测产生副作用或读取正文' }
        if (!$result.Contains('当前对话：未识别')) { break }
        Start-Sleep -Milliseconds 200
    } while ($ready.Elapsed.TotalSeconds -lt 12)
    Assert-Check ($result.Contains('当前对话：原对话')) '模拟探测执行成功'
    Assert-Check ($result.Contains('当前对话：原对话') -and $result.Contains('引导设置') -and
        $result -notmatch '(?m)^(最小化|最大化|关闭|Minimize|Maximize|Close) \[' -and
        $result -notmatch 'MOCK_PAYLOAD|正文哨兵' -and (Mock-Title) -eq $initial -and
        !(Test-Path -LiteralPath $data)) '只读探测排除窗口按钮、正文，不点击、不初始化数据目录'
    & $check $tag visible
    Assert-Check ($LASTEXITCODE -eq 0 -and (Mock-Title) -eq $initial) '可见时只读检查无误点'
    [void][AwaySimWindow]::ShowWindowAsync($hwnd, 7)
    Wait-Until { [AwaySimWindow]::IsIconic($hwnd) } 5 '初始最小化'
    & $check $tag minimized
    Assert-Check ($LASTEXITCODE -eq 0 -and [AwaySimWindow]::IsIconic($hwnd) -and
        (Mock-Title) -eq $initial) '等待批准不改变窗口和对话'
    # 只当屏保：队列里有消息也不碰窗口，不对外说「不在」
    if (Test-Hosting) { throw '检测到真实托管，停止模拟' }
    $saverData = Join-Path $dir 'saver'
    [void][IO.Directory]::CreateDirectory($saverData)
    [IO.File]::WriteAllText((Join-Path $saverData 'settings.ini'), "IdleAuto=False`r`nAutoContinue=True`r`nSaverOnly=True`r`n", $utf8)
    $app = Start-Local $exe "--sim `"$queue`" --data `"$saverData`" --lock dark --exit-after 9"
    $said = $false
    while (!$app.WaitForExit(500)) {
        $f = Join-Path $saverData 'state.json'
        try { if ((Test-Path -LiteralPath $f) -and [IO.File]::ReadAllText($f).Contains('"hosting":true')) { $said = $true } } catch { }
    }
    $saverLog = [IO.File]::ReadAllText((Get-ChildItem -LiteralPath (Join-Path $saverData 'logs') -Filter '*.log')[0].FullName, $utf8)
    Assert-Check ($app.ExitCode -eq 0 -and !$said -and (Mock-Title) -eq $initial -and [AwaySimWindow]::IsIconic($hwnd) -and
        $saverLog.Contains('只当屏保') -and $saverLog.Contains('这次屏保') -and !$saverLog.Contains('送出')) '只当屏保：9 秒内不还原窗口、不点引导、不公布托管状态'
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $app = Start-Local $exe "$simArgs --lock dark --exit-after 40"
    Wait-Until {
        if ($app.HasExited) { throw "托管过早退出，退出码 $($app.ExitCode)" }
        $state = Mock-Title
        if (!$state.Contains($target) -or $state.Contains('误点')) { throw '模拟目标丢失或发生误点' }
        $state.Contains('left=00000 sent=02100 bad=0 at=0 path=0210 order=乙1甲1甲2') -and ![AwaySimWindow]::IsIconic($hwnd)
    } 28 '送出全部消息并切回原对话'
    # 模拟队列文件没有服务端更新，首轮完成后清空，避免下一轮重复切换。
    [IO.File]::WriteAllText($queue, '{}', $utf8)
    $state = Mock-Title
    Assert-Check ($state.Contains('left=00000 sent=02100')) '1/5 对话甲 2 条、对话乙 1 条全部送出'
    Assert-Check ($state.Contains('bad=0') -and !$state.Contains('误点')) '2/5 其他按钮误点 0 次'
    Assert-Check ($state.Contains('at=0 path=0210')) '3/5 切换顺序按排队先后：原对话、乙（先排）、甲、原对话'
    Assert-Check ($state.Contains('order=乙1甲1甲2')) '同一对话里从上往下点，先排的先送（网页顺序故意倒放）'
    $before = @(Read-Logs)
    if ($app.HasExited -or !($before -match '进入暗屏托管') -or ($before -match '解锁（') -or
        $watch.Elapsed.TotalSeconds -gt 32) { throw '未确认模拟托管状态，停止发送热键' }
    if (Test-Hosting) { throw '检测到真实托管，不发送解锁键' }
    if (![AwaySimWindow]::Unlock()) { throw 'SendInput 未成功发送 6 个按键事件' }
    Assert-Check ($app.WaitForExit(6500) -and $app.ExitCode -eq 0 -and
        $watch.Elapsed.TotalSeconds -lt 40) 'Ctrl+Alt+L 在 40 秒前退出'
    Assert-Check ([AwaySimWindow]::IsIconic($hwnd) -and (Mock-Title) -eq $state) '4/5 恢复最小化且未继续点击'
    $lines = @(Read-Logs)
    Assert-Check (@($lines -match '对话甲  已送出 1 条$').Count -eq 2 -and
        @($lines -match '对话乙  已送出 1 条$').Count -eq 1 -and
        @($lines -match '已送出 1 条$').Count -eq 3 -and
        !($lines -match '正文哨兵|MOCK_PAYLOAD|出错：|失败：')) '5/5 日志 3 条发送记录、无正文'
    Assert-Check ([bool]($lines -match '解锁（按了快捷键）.*送出 3 条')) '日志确认热键解锁，非定时退出'
    if (Test-Hosting) { Write-Host 'SKIP 正在托管，跳过队尾点击检查'; return }
    [void][AwaySimWindow]::ShowWindowAsync($hwnd, 4)
    Wait-Until { ![AwaySimWindow]::IsIconic($hwnd) } 5 '还原临时模拟窗口'
    & $check --own $tag
    Assert-Check ($LASTEXITCODE -eq 0 -and (Mock-Title).Contains('left=000001 sent=021001 bad=0 at=0 path=02105050 order=乙1甲1甲2自')) '自动继续保留用户排队项、两次切回原对话、误点 0 次'
    Write-Host ("模拟通过，托管到退出 {0:F2} 秒" -f $watch.Elapsed.TotalSeconds)
} catch {
    if ($hwnd -ne [IntPtr]::Zero -and (Mock-Title).Contains($target)) { Write-Host (Mock-Title) }
    if (Test-Path -LiteralPath $probe) { Write-Host ([IO.File]::ReadAllText($probe, $utf8)) }
    Read-Logs | ForEach-Object { Write-Host $_ }
    throw
} finally {
    foreach ($process in $app, $inspect) {
        if ($process -and !$process.HasExited) {
            $process.Kill()
            [void]$process.WaitForExit(3000)
        }
    }
    if ($browser -and !$browser.HasExited) {
        [void]$browser.CloseMainWindow()
        if (!$browser.WaitForExit(4000)) { $browser.Kill() }
    }
}
