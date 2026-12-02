<#
.SYNOPSIS
    PiAgent 托盘守护进程 —— 统一启动 / 停止 / 监控 Desktop Commander 与 Pi Web。

.DESCRIPTION
    · 子进程以「无窗口」方式启动：不进任务栏、不闪黑框，输出全部写入 logs 目录。
    · 托盘右键菜单统一管理：启动 / 停止 / 重启 / 打开页面 / 查看日志 / 开机自启 / 退出。
    · 每 5 秒健康检查（进程存活 + HTTP 探活），异常退出按退避策略自动重启。
    · Job Object 保证：退出托盘时整棵进程树一起结束，绝不留孤儿进程。

.PARAMETER ConfigPath
    配置文件路径，默认与本脚本同目录的 config.json。

.PARAMETER SelfTest
    不显示托盘，仅在控制台执行一次「启动 → 探活 → 停止 → 残留校验」自检并输出报告。
#>
[CmdletBinding()]
param(
    [string]$ConfigPath,
    [switch]$SelfTest
)

$ErrorActionPreference = 'Stop'
$script:Root = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $ConfigPath) { $ConfigPath = Join-Path $script:Root 'config.json' }
$script:ConfigPath = $ConfigPath
$script:Closing = $false

# ─────────────────────────────────────────────────────────── 日志
function Write-TrayLog {
    param([string]$Message, [string]$Level = 'INFO')
    $line = '{0} [{1}] {2}' -f (Get-Date).ToString('yyyy-MM-dd HH:mm:ss'), $Level, $Message
    try { Add-Content -LiteralPath $script:LogFile -Value $line -Encoding UTF8 -ErrorAction SilentlyContinue } catch { }
    if ($SelfTest) { Write-Host $line }
}

# ─────────────────────────────────────────────────────────── Win32
if (-not ('PiAgent.Job' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

namespace PiAgent {
    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_BASIC_LIMIT_INFORMATION {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct IO_COUNTERS {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
    public static class Job {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string lpName);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr info, uint infoLength);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr hObject);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool TerminateJobObject(IntPtr hJob, uint exitCode);

        const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
        const int JobObjectExtendedLimitInformation = 9;
        const uint PROCESS_SET_QUOTA = 0x0100;
        const uint PROCESS_TERMINATE = 0x0001;

        public static IntPtr CreateKillOnClose() {
            IntPtr h = CreateJobObject(IntPtr.Zero, null);
            if (h == IntPtr.Zero) return IntPtr.Zero;
            JOBOBJECT_EXTENDED_LIMIT_INFORMATION info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            int len = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
            IntPtr p = Marshal.AllocHGlobal(len);
            try {
                Marshal.StructureToPtr(info, p, false);
                if (!SetInformationJobObject(h, JobObjectExtendedLimitInformation, p, (uint)len)) {
                    CloseHandle(h);
                    return IntPtr.Zero;
                }
            } finally {
                Marshal.FreeHGlobal(p);
            }
            return h;
        }

        public static bool Add(IntPtr hJob, int pid) {
            IntPtr hp = OpenProcess(PROCESS_SET_QUOTA | PROCESS_TERMINATE, false, pid);
            if (hp == IntPtr.Zero) return false;
            try { return AssignProcessToJobObject(hJob, hp); }
            finally { CloseHandle(hp); }
        }
    }
}
'@
}

# ─────────────────────────────────────────────────────────── 配置
function Expand-Path([string]$s) {
    if (-not $s) { return $s }
    $s = $s.Replace('%NODE%', $script:NodeExe)
    return [Environment]::ExpandEnvironmentVariables($s)
}

function Read-Config {
    $raw = [System.IO.File]::ReadAllText($script:ConfigPath, [System.Text.Encoding]::UTF8)
    return ($raw | ConvertFrom-Json)
}

$script:NodeExe = (Get-Command node.exe -ErrorAction SilentlyContinue).Source
if (-not $script:NodeExe) {
    $fallbackNode = Join-Path $env:ProgramFiles 'nodejs\node.exe'
    if (Test-Path -LiteralPath $fallbackNode) { $script:NodeExe = $fallbackNode }
    else { throw '找不到 node.exe，请确认 Node.js 已安装并在 PATH 中。' }
}

$script:Cfg = Read-Config
$script:LogDir = Expand-Path $script:Cfg.log.dir
if (-not (Test-Path -LiteralPath $script:LogDir)) { New-Item -ItemType Directory -Path $script:LogDir -Force | Out-Null }
$script:LogFile = Join-Path $script:LogDir ('tray-{0}.log' -f (Get-Date).ToString('yyyyMMdd'))
$script:TaskName = if ($script:Cfg.taskName) { $script:Cfg.taskName } else { 'PiAgentTray' }

$script:Restart = [pscustomobject]@{
    Enabled = [bool]$script:Cfg.restart.enabled
    Max     = 5
    Delays  = @($script:Cfg.restart.delaysSec)
}
$script:StaggerMs = if ($script:Cfg.staggerMs) { [int]$script:Cfg.staggerMs } else { 800 }
$script:IntervalSec = if ($script:Cfg.healthIntervalSec) { [int]$script:Cfg.healthIntervalSec } else { 5 }

$script:Services = @()
$script:State = @{}
foreach ($s in $script:Cfg.services) {
    $svc = [pscustomobject]@{
        Id              = $s.id
        Name            = $s.name
        Command         = $s.command
        FallbackCommand = $s.fallbackCommand
        ProbeFile       = Expand-Path $s.probeFile
        WorkDir         = Expand-Path $s.workDir
        Autostart       = [bool]$s.autostart
        HealthUrl       = $s.healthUrl
        OpenUrl         = $s.openUrl
        ExtraLogDirs    = @($s.extraLogDirs | Where-Object { $_ } | ForEach-Object { Expand-Path $_ })
        StartupGraceSec = if ($s.startupGraceSec) { [int]$s.startupGraceSec } else { 20 }
    }
    $script:Services += $svc
    $script:State[$svc.Id] = @{
        Process       = $null
        Pid           = $null
        Status        = 'stopped'     # stopped | starting | running | unhealthy | restarting | external | failed
        StopRequested = $false
        StartedAt     = $null
        RestartAt     = $null
        RestartCount  = 0
        Health        = $null         # up | down | null
        DownCount     = 0
        HealthTask    = $null
        LastExitCode  = $null
        CommandUsed   = $null
    }
}

# ─────────────────────────────────────────────────────────── 进程管理
function Get-SvcLogPath($svc) {
    return Join-Path $script:LogDir ('{0}-{1}.log' -f $svc.Id, (Get-Date).ToString('yyyyMMdd'))
}

function Resolve-Command($svc) {
    # 全局安装可用就用直连 node（快、离线、路径稳定），否则退回 npx。
    if ($svc.ProbeFile -and (Test-Path -LiteralPath $svc.ProbeFile)) {
        return @{ Cmd = (Expand-Path $svc.Command); Mode = 'global' }
    }
    return @{ Cmd = (Expand-Path $svc.FallbackCommand); Mode = 'npx' }
}

function Remove-LogifStale([string]$path) {
    try {
        if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path).Length -gt 8MB)) {
            Remove-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
        }
    } catch { }
}

# PS 5.1 下 taskkill 的 stderr 在 $ErrorActionPreference='Stop' 时会变成终止性错误，
# 进程恰好已退出时会把整个托盘干掉 —— 统一用这个包一层。
function Kill-ProcessTree([int]$ProcessId) {
    if (-not (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)) { return }
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'SilentlyContinue'
    try { & taskkill.exe /PID $ProcessId /T /F 2>&1 | Out-Null } catch { }
    finally { $ErrorActionPreference = $prev }
}

function Test-SvcAlive($svc) {
    $st = $script:State[$svc.Id]
    if (-not $st -or -not $st.Process) { return $false }
    try { return (-not $st.Process.HasExited) } catch { return $false }
}

function Start-ServiceProc($svc) {
    $st = $script:State[$svc.Id]
    if (Test-SvcAlive $svc) { return }

    $res = Resolve-Command $svc
    $logPath = Get-SvcLogPath $svc
    Remove-LogifStale $logPath

    $workDir = $svc.WorkDir
    if (-not (Test-Path -LiteralPath $workDir)) { $workDir = $env:USERPROFILE }

    # cmd /c "..." 让 cmd 在最外层剥一次引号，重定向由 cmd 直接落到文件，
    # 托盘不需要做任何 stdout 泵送，也不会因为句柄无效而让 node 报错。
    $inner = $res.Cmd
    $cmdArgs = '/c "' + $inner + ' >> "' + $logPath + '" 2>&1"'

    Write-TrayLog ('cmd: {0} | workdir={1} | exists={2}' -f $cmdArgs, $workDir, (Test-Path -LiteralPath $workDir))

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $env:ComSpec
    $psi.Arguments = $cmdArgs
    $psi.WorkingDirectory = $workDir
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.WindowStyle = [System.Diagnostics.ProcessWindowStyle]::Hidden
    $psi.EnvironmentVariables.Remove('PI_WEB_NO_OPEN') | Out-Null
    $psi.EnvironmentVariables['PI_WEB_NO_OPEN'] = '1'

    try {
        $p = [System.Diagnostics.Process]::Start($psi)
    } catch {
        $st.Status = 'failed'
        Write-TrayLog ("启动失败: {0} -> {1}" -f $svc.Name, $_.Exception.Message) 'ERROR'
        return
    }

    $st.Process = $p
    $st.Pid = $p.Id
    $st.Status = 'starting'
    $st.StopRequested = $false
    $st.StartedAt = Get-Date
    $st.Health = $null
    $st.DownCount = 0
    $st.LastExitCode = $null
    $st.CommandUsed = $res.Cmd

    if ($script:Job -and $script:Job -ne [IntPtr]::Zero) {
        if (-not [PiAgent.Job]::Add($script:Job, $p.Id)) {
            Write-TrayLog ("Job Object 绑定失败: {0} (pid={1})，退出时将退回 taskkill 兜底" -f $svc.Name, $p.Id) 'WARN'
        }
    }

    try {
        Add-Content -LiteralPath $logPath -Encoding UTF8 -Value ("`r`n===== {0} [{1}] start ({2}) =====`r`n$ {3}" -f (Get-Date).ToString('yyyy-MM-dd HH:mm:ss'), $svc.Name, $res.Mode, $res.Cmd)
    } catch { }

    Write-TrayLog ("启动 {0} (pid={1}, mode={2})" -f $svc.Name, $p.Id, $res.Mode)
}

function Stop-ServiceProc($svc) {
    $st = $script:State[$svc.Id]
    $st.StopRequested = $true
    $st.RestartAt = $null

    $pidToKill = $st.Pid
    if (-not $pidToKill -and $st.Process) {
        try { if (-not $st.Process.HasExited) { $pidToKill = $st.Process.Id } } catch { }
    }

    if ($pidToKill) {
        # /T 整树杀：cmd -> node -> next/node，否则端口会被残留子进程占住
        Kill-ProcessTree $pidToKill
        $deadline = (Get-Date).AddSeconds(8)
        while ((Get-Date) -lt $deadline) {
            $alive = $false
            try { $alive = -not $st.Process.HasExited } catch { $alive = $false }
            if (-not $alive) { break }
            Start-Sleep -Milliseconds 150
        }
        try { if (-not $st.Process.HasExited) { $st.Process.Kill() } } catch { }
    }

    $st.Process = $null
    $st.Pid = $null
    $st.Status = 'stopped'
    $st.Health = $null
    $st.HealthTask = $null
    $st.StartedAt = $null
    $st.DownCount = 0
    Write-TrayLog ("停止 {0}" -f $svc.Name)
}

# ─────────────────────────────────────────────────────────── 探活
function Test-Tcp([string]$h, [int]$port, [int]$timeoutMs = 700) {
    $c = New-Object System.Net.Sockets.TcpClient
    try {
        $ar = $c.BeginConnect($h, $port, $null, $null)
        if (-not $ar.AsyncWaitHandle.WaitOne($timeoutMs)) { return $false }
        $c.EndConnect($ar)
        return $true
    } catch { return $false } finally { $c.Close() }
}

function Test-SvcEndpointUsed($svc) {
    if (-not $svc.HealthUrl) { return $false }
    try {
        $u = [Uri]$svc.HealthUrl
        return (Test-Tcp $u.Host $u.Port 500)
    } catch { return $false }
}

function Update-Health($svc) {
    $st = $script:State[$svc.Id]
    if (-not $svc.HealthUrl -or -not $script:Http) { return }

    if ($st.HealthTask) {
        if (-not $st.HealthTask.IsCompleted) { return }
        $t = $st.HealthTask
        $st.HealthTask = $null
        if ($t.IsFaulted -or $t.IsCanceled) {
            $st.Health = 'down'
        } else {
            try {
                $code = [int]$t.Result.StatusCode
                $t.Result.Dispose()
                $st.Health = if ($code -ge 200 -and $code -lt 500) { 'up' } else { 'down' }
            } catch { $st.Health = 'down' }
        }
        if ($st.Health -eq 'up') {
            $st.DownCount = 0
            if ($st.StartedAt -and ((Get-Date) - $st.StartedAt).TotalSeconds -gt 90) { $st.RestartCount = 0 }
        } else {
            $st.DownCount++
        }
    } else {
        try { $st.HealthTask = $script:Http.GetAsync($svc.HealthUrl, [System.Net.Http.HttpCompletionOption]::ResponseHeadersRead) }
        catch { $st.Health = 'down'; $st.DownCount++ }
    }
}

function Update-ServiceState($svc) {
    $st = $script:State[$svc.Id]

    # 1) 进程存活
    if ($st.Process) {
        $exited = $false
        try { $exited = $st.Process.HasExited } catch { $exited = $true }
        if ($exited) {
            $code = $null
            try { $code = $st.Process.ExitCode } catch { }
            $st.LastExitCode = $code
            $st.Process = $null
            $st.Pid = $null
            $st.Health = $null
            $st.HealthTask = $null
            if ($st.StopRequested) {
                $st.Status = 'stopped'
            } else {
                $st.Status = 'failed'
                Write-TrayLog ("{0} 进程退出 (exit={1})" -f $svc.Name, $code) 'WARN'
                if ($script:Restart.Enabled -and $st.RestartCount -lt $script:Restart.Max) {
                    $idx = [Math]::Min($st.RestartCount, $script:Restart.Delays.Count - 1)
                    $delay = [int]$script:Restart.Delays[$idx]
                    $st.RestartAt = (Get-Date).AddSeconds($delay)
                    $st.Status = 'restarting'
                    Write-TrayLog ("{0} 将在 {1}s 后自动重启（第 {2} 次）" -f $svc.Name, $delay, ($st.RestartCount + 1)) 'WARN'
                    if ($script:Tray) { Show-Balloon '服务异常退出' ("{0} 已退出（代码 {1}），{2} 秒后自动重启。" -f $svc.Name, $code, $delay) 'Warning' }
                } else {
                    Write-TrayLog ("{0} 重启次数已达上限，请手动处理" -f $svc.Name) 'ERROR'
                    if ($script:Tray) { Show-Balloon '服务异常退出' ("{0} 已退出（代码 {1}），自动重启已达上限。" -f $svc.Name, $code) 'Error' }
                }
            }
        }
    }

    # 2) 计划重启
    if ($st.RestartAt -and (Get-Date) -ge $st.RestartAt -and -not $script:Closing) {
        $st.RestartAt = $null
        $st.RestartCount++
        Start-ServiceProc $svc
    }

    # 3) 健康 / 启动转正
    if ($st.Status -in @('starting', 'running', 'unhealthy')) {
        if ($svc.HealthUrl) {
            Update-Health $svc
            if ($st.Health -eq 'up') { $st.Status = 'running' }
            elseif ($st.DownCount -ge 4) {
                if ($st.Status -ne 'unhealthy') { Write-TrayLog ("{0} HTTP 探活连续失败" -f $svc.Name) 'WARN' }
                $st.Status = 'unhealthy'
            }
        } elseif ($st.StartedAt -and ((Get-Date) - $st.StartedAt).TotalSeconds -ge $svc.StartupGraceSec) {
            $st.Status = 'running'
            if (((Get-Date) - $st.StartedAt).TotalSeconds -gt 120) { $st.RestartCount = 0 }
        }
    }
}

# ─────────────────────────────────────────────────────────── 开机自启
function Get-AutoStartTask {
    try { return (Get-ScheduledTask -TaskName $script:TaskName -ErrorAction Stop) } catch { return $null }
}

function Set-AutoStart([bool]$Enable) {
    $vbs = Join-Path $script:Root 'PiAgentTray.vbs'
    if ($Enable) {
        if (-not (Test-Path -LiteralPath $vbs)) { throw "找不到启动器: $vbs" }
        $action = New-ScheduledTaskAction -Execute (Join-Path $env:WINDIR 'System32\wscript.exe') -Argument ('//B "{0}"' -f $vbs) -WorkingDirectory $script:Root
        $trigger = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME
        $trigger.Delay = 'PT30S'
        $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew
        Register-ScheduledTask -TaskName $script:TaskName -Action $action -Trigger $trigger -Settings $settings -Description 'PiAgent 托盘守护：开机自动启动 Desktop Commander 与 Pi Web' -Force | Out-Null
        Write-TrayLog '已启用开机自启（任务计划，登录后延迟 30 秒）'
    } else {
        if (Get-AutoStartTask) { Unregister-ScheduledTask -TaskName $script:TaskName -Confirm:$false }
        Write-TrayLog '已关闭开机自启'
    }
}

# ─────────────────────────────────────────────────────────── 托盘 UI
function New-StatusIcon([System.Drawing.Color]$c) {
    $bmp = New-Object System.Drawing.Bitmap 32, 32
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)
    $shadow = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(70, 0, 0, 0))
    $g.FillEllipse($shadow, 4, 4, 26, 26)
    $brush = New-Object System.Drawing.SolidBrush $c
    $g.FillEllipse($brush, 3, 3, 26, 26)
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), 2.5
    $g.DrawEllipse($pen, 3, 3, 26, 26)
    $inner = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(90, 255, 255, 255))
    $g.FillEllipse($inner, 9, 8, 9, 7)
    $g.Dispose(); $shadow.Dispose(); $brush.Dispose(); $pen.Dispose(); $inner.Dispose()
    $h = $bmp.GetHicon()
    $ico = [System.Drawing.Icon]::FromHandle($h)
    $clone = $ico.Clone()
    $bmp.Dispose()
    return $clone
}

function Get-StatusText($svc) {
    $st = $script:State[$svc.Id]
    switch ($st.Status) {
        'running'    { if ($st.Health -eq 'up' -or -not $svc.HealthUrl) { return @{ Text = '运行中'; Dot = '●'; Level = 'ok' } } else { return @{ Text = '启动中…'; Dot = '◐'; Level = 'warn' } } }
        'unhealthy'  { return @{ Text = '无响应'; Dot = '●'; Level = 'warn' } }
        'starting'   { return @{ Text = '启动中…'; Dot = '◐'; Level = 'warn' } }
        'restarting' { return @{ Text = '等待重启'; Dot = '◐'; Level = 'warn' } }
        'external'   { return @{ Text = '外部实例运行中'; Dot = '●'; Level = 'info' } }
        'failed'     { return @{ Text = '异常退出'; Dot = '●'; Level = 'bad' } }
        default      { return @{ Text = '已停止'; Dot = '○'; Level = 'idle' } }
    }
}

function Get-UptimeText($svc) {
    $st = $script:State[$svc.Id]
    if (-not $st.StartedAt) { return '' }
    $d = (Get-Date) - $st.StartedAt
    if ($d.TotalHours -ge 1) { return ('{0}h{1:D2}m' -f [int]$d.TotalHours, $d.Minutes) }
    if ($d.TotalMinutes -ge 1) { return ('{0}m{1:D2}s' -f [int]$d.TotalMinutes, $d.Seconds) }
    return ('{0}s' -f [int]$d.TotalSeconds)
}

function Show-Balloon([string]$Title, [string]$Text, [string]$Kind = 'Info') {
    if (-not $script:Tray) { return }
    $icon = [System.Windows.Forms.ToolTipIcon]::Info
    if ($Kind -eq 'Warning') { $icon = [System.Windows.Forms.ToolTipIcon]::Warning }
    if ($Kind -eq 'Error') { $icon = [System.Windows.Forms.ToolTipIcon]::Error }
    try { $script:Tray.ShowBalloonTip(4000, $Title, $Text, $icon) } catch { }
}

function Invoke-MenuAction($tag) {
    $act = $tag.Action
    $svc = $script:Services | Where-Object { $_.Id -eq $tag.Id } | Select-Object -First 1

    switch ($act) {
        'start' {
            if ($svc) {
                if (Test-SvcEndpointUsed $svc) {
                    Show-Balloon '端口已被占用' ("{0} 的地址已有其他程序在监听，请先结束它。" -f $svc.Name) 'Warning'
                    return
                }
                $script:State[$svc.Id].RestartCount = 0
                Start-ServiceProc $svc
            }
        }
        'stop'   { if ($svc) { Stop-ServiceProc $svc } }
        'restart' { if ($svc) { Stop-ServiceProc $svc; Start-Sleep -Milliseconds 400; $script:State[$svc.Id].RestartCount = 0; Start-ServiceProc $svc } }
        'startall' { foreach ($s in $script:Services) { $script:State[$s.Id].RestartCount = 0; Start-ServiceProc $s; Start-Sleep -Milliseconds $script:StaggerMs } }
        'stopall'  { foreach ($s in $script:Services) { Stop-ServiceProc $s } }
        'restartall' { foreach ($s in $script:Services) { Stop-ServiceProc $s }; Start-Sleep -Milliseconds 500; foreach ($s in $script:Services) { $script:State[$s.Id].RestartCount = 0; Start-ServiceProc $s; Start-Sleep -Milliseconds $script:StaggerMs } }
        'openurl' { if ($svc -and $svc.OpenUrl) { Start-Process $svc.OpenUrl } }
        'openlogdir' { Start-Process explorer.exe -ArgumentList ('"{0}"' -f $script:LogDir) }
        'openlog' {
            if ($svc) {
                $f = Get-SvcLogPath $svc
                if (Test-Path -LiteralPath $f) { Start-Process notepad.exe -ArgumentList ('"{0}"' -f $f) }
                else { Show-Balloon '暂无日志' ("{0} 今天的日志还没有生成。" -f $svc.Name) 'Info' }
            }
        }
        'openlogdir_ex' {
            if ($svc) {
                $dirs = @($svc.ExtraLogDirs)
                if ($dirs.Count -gt 0 -and (Test-Path -LiteralPath $dirs[0])) { Start-Process explorer.exe -ArgumentList ('"{0}"' -f $dirs[0]) }
            }
        }
        'autostart' {
            $cur = [bool](Get-AutoStartTask)
            try {
                Set-AutoStart (-not $cur)
                Show-Balloon '开机自启' $(if ($cur) { '已关闭开机自启。' } else { '已启用：登录后 30 秒自动启动托盘。' }) 'Info'
            } catch {
                Show-Balloon '设置失败' $_.Exception.Message 'Error'
                Write-TrayLog ("设置开机自启失败: {0}" -f $_.Exception.Message) 'ERROR'
            }
        }
        'exit' {
            if ([System.Windows.Forms.MessageBox]::Show('确定退出 PiAgent 托盘？这会把 Desktop Commander 和 Pi Web 一起停止。', 'PiAgent', 'YesNo', 'Question') -eq 'Yes') {
                Exit-Tray
            }
        }
    }
    try { Update-TrayVisual } catch { }
}

$script:OnMenuClick = { param($sender, $e) Invoke-MenuAction $sender.Tag }

function Update-Menu {
    $menu = $script:Menu
    $menu.Items.Clear()
    $anyRunning = $false

    foreach ($svc in $script:Services) {
        $info = Get-StatusText $svc
        $up = Get-UptimeText $svc
        $head = if ($up) { '{0} {1} — {2} ({3})' -f $info.Dot, $svc.Name, $info.Text, $up } else { '{0} {1} — {2}' -f $info.Dot, $svc.Name, $info.Text }
        $top = New-Object System.Windows.Forms.ToolStripMenuItem $head
        $top.ForeColor = switch ($info.Level) {
            'ok'   { [System.Drawing.Color]::FromArgb(0, 130, 60) }
            'warn' { [System.Drawing.Color]::FromArgb(190, 110, 0) }
            'bad'  { [System.Drawing.Color]::FromArgb(190, 30, 30) }
            'info' { [System.Drawing.Color]::FromArgb(30, 80, 170) }
            default { [System.Drawing.Color]::Gray }
        }

        $running = Test-SvcAlive $svc
        if ($running) { $anyRunning = $true }

        $mi = New-Object System.Windows.Forms.ToolStripMenuItem '启动'
        $mi.Tag = @{ Action = 'start'; Id = $svc.Id }; $mi.Enabled = -not $running; $mi.add_Click($script:OnMenuClick)
        [void]$top.DropDownItems.Add($mi)

        $mi = New-Object System.Windows.Forms.ToolStripMenuItem '停止'
        $mi.Tag = @{ Action = 'stop'; Id = $svc.Id }; $mi.Enabled = [bool]$running; $mi.add_Click($script:OnMenuClick)
        [void]$top.DropDownItems.Add($mi)

        $mi = New-Object System.Windows.Forms.ToolStripMenuItem '重启'
        $mi.Tag = @{ Action = 'restart'; Id = $svc.Id }; $mi.add_Click($script:OnMenuClick)
        [void]$top.DropDownItems.Add($mi)

        if ($svc.OpenUrl) {
            [void]$top.DropDownItems.Add((New-Object System.Windows.Forms.ToolStripSeparator))
            $mi = New-Object System.Windows.Forms.ToolStripMenuItem '打开页面'
            $mi.Tag = @{ Action = 'openurl'; Id = $svc.Id }; $mi.add_Click($script:OnMenuClick)
            [void]$top.DropDownItems.Add($mi)
        }

        [void]$top.DropDownItems.Add((New-Object System.Windows.Forms.ToolStripSeparator))
        $mi = New-Object System.Windows.Forms.ToolStripMenuItem '查看今日日志'
        $mi.Tag = @{ Action = 'openlog'; Id = $svc.Id }; $mi.add_Click($script:OnMenuClick)
        [void]$top.DropDownItems.Add($mi)

        if ($svc.ExtraLogDirs.Count -gt 0) {
            $mi = New-Object System.Windows.Forms.ToolStripMenuItem '打开程序自身日志目录'
            $mi.Tag = @{ Action = 'openlogdir_ex'; Id = $svc.Id }; $mi.add_Click($script:OnMenuClick)
            [void]$top.DropDownItems.Add($mi)
        }

        [void]$menu.Items.Add($top)
    }

    [void]$menu.Items.Add((New-Object System.Windows.Forms.ToolStripSeparator))

    $mi = New-Object System.Windows.Forms.ToolStripMenuItem '全部启动'
    $mi.Tag = @{ Action = 'startall' }; $mi.Enabled = -not (@($script:Services | Where-Object { Test-SvcAlive $_ }).Count -eq $script:Services.Count)
    $mi.add_Click($script:OnMenuClick); [void]$menu.Items.Add($mi)

    $mi = New-Object System.Windows.Forms.ToolStripMenuItem '全部停止'
    $mi.Tag = @{ Action = 'stopall' }; $mi.Enabled = $anyRunning
    $mi.add_Click($script:OnMenuClick); [void]$menu.Items.Add($mi)

    $mi = New-Object System.Windows.Forms.ToolStripMenuItem '全部重启'
    $mi.Tag = @{ Action = 'restartall' }; $mi.add_Click($script:OnMenuClick); [void]$menu.Items.Add($mi)

    [void]$menu.Items.Add((New-Object System.Windows.Forms.ToolStripSeparator))

    $mi = New-Object System.Windows.Forms.ToolStripMenuItem '打开日志目录'
    $mi.Tag = @{ Action = 'openlogdir' }; $mi.add_Click($script:OnMenuClick); [void]$menu.Items.Add($mi)

    $auto = New-Object System.Windows.Forms.ToolStripMenuItem '开机自启'
    $auto.CheckOnClick = $false
    $auto.Checked = [bool](Get-AutoStartTask)
    $auto.Tag = @{ Action = 'autostart' }; $auto.add_Click($script:OnMenuClick); [void]$menu.Items.Add($auto)

    [void]$menu.Items.Add((New-Object System.Windows.Forms.ToolStripSeparator))

    $mi = New-Object System.Windows.Forms.ToolStripMenuItem '退出（停止全部服务）'
    $mi.Tag = @{ Action = 'exit' }; $mi.add_Click($script:OnMenuClick); [void]$menu.Items.Add($mi)
}

function Update-TrayVisual {
    if (-not $script:Tray) { return }
    $levels = @()
    $parts = @()
    foreach ($svc in $script:Services) {
        $info = Get-StatusText $svc
        $levels += $info.Level
        $parts += ('{0}:{1}' -f (($svc.Name -replace 'Desktop Commander', 'DC') -replace 'Pi Web', 'PiWeb'), $info.Text)
    }
    if ($levels -contains 'bad' -or $levels -contains 'idle') { $ico = $script:IcoRed }
    elseif ($levels -contains 'warn') { $ico = $script:IcoYellow }
    else { $ico = $script:IcoGreen }

    if ($script:Tray.Icon -ne $ico) { $script:Tray.Icon = $ico }
    $text = 'PiAgent  ' + ($parts -join ' | ')
    if ($text.Length -gt 63) { $text = $text.Substring(0, 63) }
    $script:Tray.Text = $text
}

# ─────────────────────────────────────────────────────────── 退出
function Exit-Tray {
    if ($script:Closing) { return }
    $script:Closing = $true
    Write-TrayLog '退出托盘，停止全部服务'
    if ($script:Timer) { $script:Timer.Stop() }
    foreach ($svc in $script:Services) {
        $st = $script:State[$svc.Id]
        if ($st.Process -or $st.Pid) { Stop-ServiceProc $svc }
    }
    try { if ($script:Http) { $script:Http.Dispose() } } catch { }
    try { if ($script:Tray) { $script:Tray.Visible = $false; $script:Tray.Dispose() } } catch { }
    try { if ($script:Job -and $script:Job -ne [IntPtr]::Zero) { [void][PiAgent.Job]::CloseHandle($script:Job) } } catch { }
    try { if ($script:Mutex) { $script:Mutex.ReleaseMutex() } } catch { }
    [System.Windows.Forms.Application]::Exit()
}

# ─────────────────────────────────────────────────────────── 自检模式
if ($SelfTest) {
    Write-Host ''
    Write-Host '=== PiAgent 自检 ===' -ForegroundColor Cyan
    $script:Job = [PiAgent.Job]::CreateKillOnClose()
    Write-Host ('Job Object: {0}' -f $(if ($script:Job -eq [IntPtr]::Zero) { '失败' } else { 'OK' }))
    Add-Type -AssemblyName System.Net.Http -ErrorAction SilentlyContinue
    $script:Http = New-Object System.Net.Http.HttpClient
    $script:Http.Timeout = [TimeSpan]::FromMilliseconds(2500)

    foreach ($svc in $script:Services) { Start-ServiceProc $svc; Start-Sleep -Milliseconds $script:StaggerMs }

    $deadline = (Get-Date).AddSeconds(120)
    while ((Get-Date) -lt $deadline) {
        foreach ($svc in $script:Services) { Update-ServiceState $svc }
        $done = $true
        foreach ($svc in $script:Services) {
            $stl = $script:State[$svc.Id]
            $settled = ($stl.Status -eq 'running' -and (-not $svc.HealthUrl -or $stl.Health -eq 'up')) -or
                       ($stl.Status -in @('failed', 'stopped'))
            if (-not $settled) { $done = $false }
        }
        if ($done) { break }
        Start-Sleep -Milliseconds 500
    }

    $ok = $true
    foreach ($svc in $script:Services) {
        $st = $script:State[$svc.Id]
        $alive = $false
        try { $alive = $st.Process -and -not $st.Process.HasExited } catch { }
        $line = '{0,-22} status={1,-10} pid={2,-7} health={3,-5} alive={4}' -f $svc.Name, $st.Status, $st.Pid, $st.Health, $alive
        Write-Host $line
        if (-not $alive) { $ok = $false }
        if ($svc.HealthUrl -and $st.Health -ne 'up') { $ok = $false }
        $f = Get-SvcLogPath $svc
        if (Test-Path -LiteralPath $f) { Write-Host ('  log: {0} ({1:N0} bytes)' -f $f, (Get-Item -LiteralPath $f).Length) }
    }

    $pids = @($script:State.Values | Where-Object { $_.Pid } | ForEach-Object { $_.Pid })
    Write-Host '--- 停止全部 ---'
    foreach ($svc in $script:Services) { Stop-ServiceProc $svc }

    $leftover = @()
    foreach ($p in $pids) { if (Get-Process -Id $p -ErrorAction SilentlyContinue) { $leftover += $p } }
    if ($leftover.Count -gt 0) { Write-Host ('残留进程: {0}' -f ($leftover -join ',')) -ForegroundColor Red; $ok = $false }
    else { Write-Host '进程树已完全清理，无残留。' -ForegroundColor Green }

    try { $script:Http.Dispose() } catch { }
    try { if ($script:Job -ne [IntPtr]::Zero) { [void][PiAgent.Job]::CloseHandle($script:Job) } } catch { }
    Write-Host ''
    if ($ok) { Write-Host '自检通过 ✔' -ForegroundColor Green; exit 0 } else { Write-Host '自检失败 ✘（见上方日志）' -ForegroundColor Red; exit 1 }
}

# ─────────────────────────────────────────────────────────── 单实例
$script:Mutex = New-Object System.Threading.Mutex($false, 'Local\PiAgentTray.Tray')
$owned = $false
try { $owned = $script:Mutex.WaitOne(0) } catch { $owned = $false }
if (-not $owned) { exit 0 }

# ─────────────────────────────────────────────────────────── 启动
Write-TrayLog ('==== 托盘启动 (pid={0}) ====' -f $PID)

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Net.Http

$script:Job = [PiAgent.Job]::CreateKillOnClose()
if ($script:Job -eq [IntPtr]::Zero) { Write-TrayLog 'Job Object 创建失败，退出时仅靠 taskkill' 'WARN' }

$script:Http = New-Object System.Net.Http.HttpClient
$script:Http.Timeout = [TimeSpan]::FromMilliseconds(3000)

$script:IcoGreen = New-StatusIcon ([System.Drawing.Color]::FromArgb(46, 160, 67))
$script:IcoYellow = New-StatusIcon ([System.Drawing.Color]::FromArgb(230, 160, 20))
$script:IcoRed = New-StatusIcon ([System.Drawing.Color]::FromArgb(200, 50, 50))

# 先探测是否已有外部实例在跑（比如用户之前用 bat 启动的）
foreach ($svc in $script:Services) {
    if ($svc.Autostart -and (Test-SvcEndpointUsed $svc)) {
        $script:State[$svc.Id].Status = 'external'
        Write-TrayLog ("{0} 的端口已有实例在监听，判定为外部实例，跳过自动启动" -f $svc.Name) 'WARN'
    }
}

$script:Menu = New-Object System.Windows.Forms.ContextMenuStrip
$script:Menu.ShowImageMargin = $false
$script:Menu.add_Opening({ try { Update-Menu } catch { } })

$script:Tray = New-Object System.Windows.Forms.NotifyIcon
$script:Tray.Icon = $script:IcoYellow
$script:Tray.Text = 'PiAgent'
$script:Tray.ContextMenuStrip = $script:Menu
$script:Tray.Visible = $true
$script:Tray.add_MouseDoubleClick({
    $target = $script:Services | Where-Object { $_.OpenUrl } | Select-Object -First 1
    if ($target) { Start-Process $target.OpenUrl }
})

$script:TickCount = 0
$script:Timer = New-Object System.Windows.Forms.Timer
$script:Timer.Interval = $script:IntervalSec * 1000
$script:Timer.add_Tick({
    $script:TickCount++
    foreach ($svc in $script:Services) { try { Update-ServiceState $svc } catch { Write-TrayLog ("状态刷新异常: {0}" -f $_.Exception.Message) 'ERROR' } }

    # 首个 tick 之后延迟启动自启服务，让托盘图标先画出来
    if ($script:TickCount -eq 1) {
        foreach ($svc in $script:Services) {
            if ($svc.Autostart -and $script:State[$svc.Id].Status -ne 'external') {
                Start-ServiceProc $svc
                Start-Sleep -Milliseconds $script:StaggerMs
            }
        }
        Show-Balloon 'PiAgent 已在托盘运行' 'Desktop Commander / Pi Web 正在后台启动，右键图标可统一管理。' 'Info'
    }

    try { Update-TrayVisual } catch { }
})
$script:Timer.Start()

Update-TrayVisual
if ($script:TickCount -eq 0) { Start-Sleep -Milliseconds 300 }
Write-TrayLog '进入消息循环'

$ctx = New-Object System.Windows.Forms.ApplicationContext
[System.Windows.Forms.Application]::add_ThreadExit({ try { if (-not $script:Closing) { Exit-Tray } } catch { } })
[System.Windows.Forms.Application]::Run($ctx)
