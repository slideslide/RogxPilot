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

foreach ($taskName in @('RogxPower-Pilot', 'RogxPower-Activity')) {
    $existing = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
    if ($null -ne $existing -and $PSCmdlet.ShouldProcess($taskName, '停止并注销登录任务')) {
        Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false
    }
}

$daemonExe = Join-Path $resolvedInstall 'RogxPowerDaemon.exe'
if ((Test-Path -LiteralPath $daemonExe) -and $PSCmdlet.ShouldProcess('RogxPowerDaemon', '恢复奥创并卸载 Windows 服务')) {
    & $daemonExe uninstall | Out-Host
}

if ($RemoveData -and (Test-Path -LiteralPath $resolvedInstall)) {
    if ($PSCmdlet.ShouldProcess($resolvedInstall, '删除安装目录及用户配置/数据')) {
        Remove-Item -LiteralPath $resolvedInstall -Recurse -Force
    }
} else {
    Write-Host "已保留配置、学习数据与日志（目录 $resolvedInstall）。"
}
