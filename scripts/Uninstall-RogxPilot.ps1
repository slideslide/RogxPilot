<#
.SYNOPSIS
    卸载 ROGX Pilot / RogxPowerDaemon 服务与登录任务。
.DESCRIPTION
    默认保留 config.json、PilotData 学习数据与日志。传入 -RemoveData 才会清理安装目录。
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$InstallDir = 'C:\ProgramData\RogxPowerDaemon',
    [switch]$RemoveData
)

$ErrorActionPreference = 'Stop'
$resolvedInstall = [IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
if ($resolvedInstall.Length -le 3 -or $resolvedInstall -match '^[A-Za-z]:$') {
    throw "拒绝操作根目录：$resolvedInstall"
}

$daemonExe = Join-Path $resolvedInstall 'RogxPowerDaemon.exe'
if (-not (Test-Path -LiteralPath $daemonExe -PathType Leaf) -or
    -not (Test-Path -LiteralPath (Join-Path $resolvedInstall 'RogxPowerDaemon.dll') -PathType Leaf) -or
    (Get-Item -LiteralPath $resolvedInstall).Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw '请选择实际的 RogxPowerDaemon 安装目录。'
}

$tasks = foreach ($taskName in @('RogxPower-Pilot', 'RogxPower-Activity')) {
    $existing = Get-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue
    if ($null -eq $existing) { continue }
    $apps = (Join-Path $resolvedInstall 'PilotApps') + '\'
    if ($existing.Actions.Count -ne 1 -or
        -not [IO.Path]::GetFullPath($existing.Actions[0].Execute).StartsWith($apps, [StringComparison]::OrdinalIgnoreCase)) {
        throw "登录任务 $taskName 不属于此安装目录。"
    }
    $existing
}

if (Get-Service -Name 'RogxPowerDaemon' -ErrorAction SilentlyContinue) {
    if ($PSCmdlet.ShouldProcess('RogxPowerDaemon', '恢复奥创并卸载 Windows 服务')) {
        & $daemonExe uninstall | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "卸载失败（退码 $LASTEXITCODE），已保留任务和安装目录。" }
    } elseif (-not $WhatIfPreference) { return }
}
foreach ($task in $tasks) {
    if ($PSCmdlet.ShouldProcess($task.TaskName, '停止并注销登录任务')) {
        Stop-ScheduledTask -InputObject $task
        Unregister-ScheduledTask -InputObject $task -Confirm:$false
    } elseif (-not $WhatIfPreference) { return }
}

if ($RemoveData -and (Test-Path -LiteralPath $resolvedInstall)) {
    if ($PSCmdlet.ShouldProcess($resolvedInstall, '删除安装目录及用户配置/数据')) {
        Remove-Item -LiteralPath $resolvedInstall -Recurse -Force
    }
} else {
    Write-Host "已保留配置、学习数据与日志（目录 $resolvedInstall）。"
}
