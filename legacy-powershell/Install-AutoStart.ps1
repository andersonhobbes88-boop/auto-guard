<#
.SYNOPSIS
    PiAgent 开机自启安装 / 卸载 / 状态查询。

.DESCRIPTION
    install   —— 注册计划任务（登录后延迟 30 秒隐藏启动托盘）+ 桌面快捷方式，并立即启动托盘
    uninstall —— 结束正在运行的托盘（连带服务）、删除计划任务与快捷方式
    status    —— 查看计划任务状态和托盘是否在运行

.PARAMETER StopExisting
    install 时顺便结束「用旧 bat 启动的」Desktop Commander / Pi Web 实例，让托盘接管。
#>
[CmdletBinding()]
param(
    [ValidateSet('install', 'uninstall', 'status')]
    [string]$Action = 'install',
    [switch]$StopExisting,
    [switch]$NoShortcut,
    [switch]$NoStart
)

$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Vbs = Join-Path $Root 'PiAgentTray.vbs'
$Ps1 = Join-Path $Root 'PiAgentTray.ps1'
$TaskName = 'PiAgentTray'
$ShortcutName = 'PiAgent 托盘.lnk'

function Write-Step([string]$msg) { Write-Host "  $msg" }
function Write-Ok([string]$msg) { Write-Host "  [OK] $msg" -ForegroundColor Green }
function Write-Warn2([string]$msg) { Write-Host "  [!] $msg" -ForegroundColor Yellow }

# PS 5.1 下 taskkill 的 stderr 在 $ErrorActionPreference='Stop' 时会变成终止性错误，
# 进程刚好已退出时会把整个脚本干掉 —— 统一用这个包一层。
function Kill-ProcessTree([int]$ProcessId) {
    if (-not (Get-Process -Id $ProcessId -ErrorAction SilentlyContinue)) { return }
    $prev = $ErrorActionPreference
    $ErrorActionPreference = 'SilentlyContinue'
    try { & taskkill.exe /PID $ProcessId /T /F 2>&1 | Out-Null } catch { }
    finally { $ErrorActionPreference = $prev }
}

function Get-TrayProcess {
    Get-CimInstance Win32_Process -Filter "Name='powershell.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -and $_.CommandLine -like '*PiAgentTray.ps1*' }
}

function Get-Task { try { Get-ScheduledTask -TaskName $TaskName -ErrorAction Stop } catch { return $null } }

function Register-StartupTask {
    $action = New-ScheduledTaskAction -Execute (Join-Path $env:WINDIR 'System32\wscript.exe') -Argument ('//B "{0}"' -f $Vbs) -WorkingDirectory $Root
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME
    $trigger.Delay = 'PT30S'
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Settings $settings `
        -Description 'PiAgent 托盘守护：开机自动启动 Desktop Commander 与 Pi Web（无窗口，托盘管理）' -Force | Out-Null
}

function New-Shortcut {
    $desktop = [Environment]::GetFolderPath('Desktop')
    $lnk = Join-Path $desktop $ShortcutName
    $sh = New-Object -ComObject WScript.Shell
    $sc = $sh.CreateShortcut($lnk)
    $sc.TargetPath = (Join-Path $env:WINDIR 'System32\wscript.exe')
    $sc.Arguments = '//B "{0}"' -f $Vbs
    $sc.WorkingDirectory = $Root
    $sc.IconLocation = (Join-Path $env:WINDIR 'System32\shell32.dll') + ',220'
    $sc.Description = 'PiAgent 托盘（Desktop Commander + Pi Web）'
    $sc.Save()
    return $lnk
}

function Stop-ExistingServices {
    # 不能只按端口杀：pi-web.js 是 next 的监督进程，杀掉监听进程后它会立刻重启一个新的。
    # 这里按命令行匹配整棵树（npx -> pi-web.js -> next / npx -> desktop-commander），多轮杀到干净。
    $patterns = @('*@agegr\pi-web*', '*@agegr/pi-web*', '*pi-web@latest*',
                  '*@wonderwhy-er\desktop-commander*', '*@wonderwhy-er/desktop-commander*')

    for ($round = 1; $round -le 4; $round++) {
        $hits = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object {
            $proc = $_
            if (-not $proc.CommandLine) { return $false }
            if ($proc.Name -notin @('node.exe', 'cmd.exe', 'powershell.exe')) { return $false }
            foreach ($pat in $patterns) { if ($proc.CommandLine -like $pat) { return $true } }
            return $false
        })
        # 只杀树根（父进程不在命中集里），/T 会带走所有子进程
        $hitIds = @($hits | ForEach-Object { $_.ProcessId })
        $roots = @($hits | Where-Object { $hitIds -notcontains $_.ParentProcessId })
        if ($roots.Count -eq 0) { break }
        foreach ($p in $roots) {
            Write-Step ("结束旧实例 {0} (PID {1})" -f $p.Name, $p.ProcessId)
            Kill-ProcessTree $p.ProcessId
        }
        Start-Sleep -Milliseconds 800
    }
    Start-Sleep -Milliseconds 500
}

Write-Host ''
Write-Host '== PiAgent 托盘安装器 ==' -ForegroundColor Cyan
Write-Host ("目录: {0}" -f $Root)

switch ($Action) {

    'install' {
        if (-not (Test-Path -LiteralPath $Ps1)) { throw "缺少 $Ps1" }
        if (-not (Test-Path -LiteralPath $Vbs)) { throw "缺少 $Vbs" }
        Write-Ok '主脚本与启动器就绪'

        if ($StopExisting) { Stop-ExistingServices }

        # 已在运行就先停掉，否则新配置不生效
        foreach ($p in @(Get-TrayProcess)) {
            Write-Step ("停止正在运行的托盘 PID {0}" -f $p.ProcessId)
            Kill-ProcessTree $p.ProcessId
        }

        Register-StartupTask
        Write-Ok '已注册计划任务 PiAgentTray（登录后延迟 30 秒，隐藏窗口启动）'

        if (-not $NoShortcut) {
            $lnk = New-Shortcut
            Write-Ok ("桌面快捷方式: {0}" -f $lnk)
        }

        if (-not $NoStart) {
            Start-Process -FilePath (Join-Path $env:WINDIR 'System32\wscript.exe') -ArgumentList ('//B "{0}"' -f $Vbs)
            Start-Sleep -Seconds 3
            $proc = @(Get-TrayProcess)
            if ($proc.Count -gt 0) { Write-Ok ("托盘已启动 (PID {0})，看右下角托盘图标" -f $proc[0].ProcessId) }
            else { Write-Warn2 '托盘未检测到，请检查 logs 目录下的 tray-*.log' }
        }

        Write-Host ''
        Write-Host '完成。以后开机登录后自动运行；右键托盘图标可统一管理。' -ForegroundColor Green
    }

    'uninstall' {
        foreach ($p in @(Get-TrayProcess)) {
            Write-Step ("结束托盘 PID {0}（连带服务）" -f $p.ProcessId)
            Kill-ProcessTree $p.ProcessId
        }
        if (Get-Task) { Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false; Write-Ok '已删除计划任务' }
        else { Write-Step '计划任务不存在，跳过' }

        $lnk = Join-Path ([Environment]::GetFolderPath('Desktop')) $ShortcutName
        if (Test-Path -LiteralPath $lnk) { Remove-Item -LiteralPath $lnk -Force; Write-Ok '已删除桌面快捷方式' }

        Write-Host ''
        Write-Host '已卸载。服务不再自动启动（全局 npm 包仍保留：npm uninstall -g @agegr/pi-web @wonderwhy-er/desktop-commander）' -ForegroundColor Yellow
    }

    'status' {
        $t = Get-Task
        if ($t) {
            $i = Get-ScheduledTaskInfo -TaskName $TaskName
            Write-Ok ("计划任务: 已注册  状态={0}  上次运行={1}  下次运行={2}" -f $t.State, $i.LastRunTime, $i.NextRunTime)
        } else { Write-Warn2 '计划任务: 未注册' }

        $procs = @(Get-TrayProcess)
        if ($procs.Count -gt 0) { Write-Ok ("托盘进程: 运行中 (PID {0})" -f $procs[0].ProcessId) }
        else { Write-Warn2 '托盘进程: 未运行' }

        $conn = Get-NetTCPConnection -LocalPort 30141 -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($conn) { Write-Ok ("Pi Web: 端口 30141 监听中 (PID {0})" -f $conn.OwningProcess) } else { Write-Warn2 'Pi Web: 端口 30141 未监听' }
    }
}
