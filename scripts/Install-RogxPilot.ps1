<#
.SYNOPSIS
    安装或初始化 ROGX Pilot / RogxPowerDaemon 3.1.1。
.DESCRIPTION
    支持多家庭 Wi-Fi SSID、位置判定模式、有线视作在家、充电上限与亮度上限引导配置，
    设置目录 ACL、写入 operator.sid、执行 preflight 预检并注册服务和登录任务。
    支持 -WhatIf 进行只读演练。已有配置仅更新显式指定的参数。第三方硬件依赖需单独准备。
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$PackageDir = (Split-Path -Parent $PSScriptRoot),
    [string]$InstallDir = 'C:\ProgramData\RogxPowerDaemon',
    [string[]]$HomeSsids = @(),
    [switch]$ConfigureWifiLater,
    [ValidateSet('wifi', 'always_home', 'always_away')]
    [string]$LocationMode = 'wifi',
    [switch]$HomeOnEthernet,
    [ValidateRange(60, 100)]
    [int]$HomeBatteryLimit = 80,
    [ValidateRange(60, 100)]
    [int]$AwayBatteryLimit = 100,
    [ValidateRange(0, 100)]
    [int]$BatteryBrightnessCap = 45,
    [string]$OperatorSid = '',
    [switch]$SkipPilotTask,
    [switch]$SkipProbeTask,
    [switch]$SkipServiceInstall
)

$ErrorActionPreference = 'Stop'
$resolvedPackage = [IO.Path]::GetFullPath($PackageDir)
$resolvedInstall = [IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
if ($resolvedInstall.Length -le 3 -or $resolvedInstall -eq [IO.Path]::GetFullPath($env:ProgramData) -or
    $resolvedInstall -eq $resolvedPackage.TrimEnd('\')) {
    throw '请使用独立的服务安装子目录。'
}
if (Test-Path -LiteralPath $resolvedInstall) {
    $directory = Get-Item -LiteralPath $resolvedInstall
    if (-not $directory.PSIsContainer -or $directory.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw '安装目标需为实际目录。'
    }
}

function Test-IsAdmin {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

if (-not $WhatIfPreference -and -not (Test-IsAdmin)) {
    throw '安装需要管理员权限。可使用 -WhatIf 进行只读演练。'
}

$daemonSrc = Join-Path $resolvedPackage 'daemon'
$probeSrc = Join-Path $resolvedPackage 'probe'
$pilotSrc = Join-Path $resolvedPackage 'Pilot'
foreach ($dir in @($daemonSrc, $probeSrc, $pilotSrc)) {
    if (-not (Test-Path -LiteralPath $dir)) {
        throw "发布包目录缺失：$dir"
    }
}

$dedup = [System.Collections.Generic.List[string]]::new()
$seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($ssid in $HomeSsids) {
    if ([string]::IsNullOrWhiteSpace($ssid) -or $ssid -ceq 'YOUR_HOME_SSID' -or $ssid -match '\p{Cc}' -or [Text.Encoding]::UTF8.GetByteCount($ssid) -gt 32) {
        throw '家庭 Wi-Fi 名称需为 1–32 个 UTF-8 字节，且不得含控制字符。'
    }
    if ($seen.Add($ssid)) { $dedup.Add($ssid) }
}
if ($dedup.Count -gt 32) { throw '家庭 Wi-Fi 数量上限为 32。' }
if ($ConfigureWifiLater -and ($dedup.Count -gt 0 -or $LocationMode -ne 'wifi')) {
    throw '先配置或稍后配置 Wi-Fi 请选择其中一种。'
}
$operatorPath = Join-Path $resolvedInstall 'PilotData\operator.sid'
if (!$PSBoundParameters.ContainsKey('OperatorSid') -and (Test-Path -LiteralPath $operatorPath)) {
    $OperatorSid = [IO.File]::ReadAllText($operatorPath).Trim()
}
if ([string]::IsNullOrWhiteSpace($OperatorSid)) {
    $OperatorSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
}
$parsedSid = [Security.Principal.SecurityIdentifier]::new($OperatorSid.Trim())
if (-not $parsedSid.IsAccountSid()) {
    throw "OperatorSid 不是有效的交互用户账户 SID：$OperatorSid"
}

$targetDaemonDir = $resolvedInstall
$targetPilotDir = Join-Path $resolvedInstall 'PilotApps\pilot'
$targetProbeDir = Join-Path $resolvedInstall 'PilotApps\probe'
$targetDataDir = Join-Path $resolvedInstall 'PilotData'

if ($PSCmdlet.ShouldProcess($resolvedInstall, '创建目录并复制发布包文件（保留已有 config.json 和 PilotData）')) {
    New-Item -ItemType Directory -Force -Path $targetDaemonDir, $targetPilotDir, $targetProbeDir, $targetDataDir | Out-Null
    & icacls $targetDaemonDir /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' "*$($parsedSid.Value):(OI)(CI)RX" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw '设置服务目录权限失败。' }
    & icacls $targetDataDir /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' "*$($parsedSid.Value):(OI)(CI)RX" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw '设置数据目录权限失败。' }
    Copy-Item -Path (Join-Path $daemonSrc '*') -Destination $targetDaemonDir -Recurse -Force
    Copy-Item -Path (Join-Path $pilotSrc '*') -Destination $targetPilotDir -Recurse -Force
    Copy-Item -Path (Join-Path $probeSrc '*') -Destination $targetProbeDir -Recurse -Force
}

$daemonExe = Join-Path $targetDaemonDir 'RogxPowerDaemon.exe'
$configPath = Join-Path $targetDaemonDir 'config.json'

if ($PSCmdlet.ShouldProcess($configPath, '初始化配置并写入位置策略（已有配置保留并按参数更新）')) {
    $fresh = -not (Test-Path -LiteralPath $configPath)
    if ($fresh) {
        & $daemonExe init-config | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "init-config 失败，退码 $LASTEXITCODE" }
    }
    $cfg = Get-Content -LiteralPath $configPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $changes = @{}
    $keys = @{ LocationMode = 'HomeLocationMode'; HomeOnEthernet = 'HomeOnEthernet'; HomeBatteryLimit = 'HomeBatteryLimit'; AwayBatteryLimit = 'AwayAcBatteryLimit'; BatteryBrightnessCap = 'BatteryBrightnessCap' }
    foreach ($key in $keys.Keys) {
        if ($PSBoundParameters.ContainsKey($key)) {
            $changes[$keys[$key]] = if ($key -eq 'HomeOnEthernet') { [bool]$HomeOnEthernet } else { $PSBoundParameters[$key] }
        }
    }
    if ($dedup.Count -gt 0) {
        $changes.HomeWifiSsid = $dedup[0]
        $changes.HomeWifiSsids = [string[]]@($dedup | Select-Object -Skip 1)
    }
    if ($ConfigureWifiLater) {
        $changes.AllowEmptyHomeWifi = $true
        $changes.HomeLocationMode = 'wifi'
    }
    if ($changes.Count -gt 0) {
        foreach ($key in $changes.Keys) { $cfg | Add-Member -NotePropertyName $key -NotePropertyValue $changes[$key] -Force }
        $tmpCfg = "$configPath.$([guid]::NewGuid()).tmp"
        try {
            $cfg | ConvertTo-Json -Depth 32 | Set-Content -LiteralPath $tmpCfg -Encoding UTF8
            [IO.File]::Replace($tmpCfg, $configPath, "$configPath.before-$([guid]::NewGuid())")
        } finally {
            if (Test-Path -LiteralPath $tmpCfg) { Remove-Item -LiteralPath $tmpCfg }
        }
    }
}

if ($PSCmdlet.ShouldProcess((Join-Path $targetDataDir 'operator.sid'), "写入操作用户 SID ($($parsedSid.Value))")) {
    & $daemonExe set-operator $parsedSid.Value | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "set-operator 失败，退码 $LASTEXITCODE" }
}

$zenDll = Join-Path $targetDaemonDir 'ZenStates-Core.dll'
if (-not (Test-Path -LiteralPath $zenDll)) {
    Write-Warning "未检测到 $zenDll。请自行放置 ZenStates-Core.dll 并确认已安装 PawnIO 后再运行服务。"
}

if ($PSCmdlet.ShouldProcess($targetDaemonDir, '运行 preflight 预检')) {
    & $daemonExe preflight $targetDaemonDir | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "preflight 未通过（退码 $LASTEXITCODE）。请补齐依赖或配置后重试，服务及登录任务注册已跳过。"
    }
}

if (-not $SkipServiceInstall -and $PSCmdlet.ShouldProcess('RogxPowerDaemon', '注册并准备 Windows 服务')) {
    & $daemonExe install | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "服务安装失败，退码 $LASTEXITCODE" }
}

$accountName = $parsedSid.Translate([Security.Principal.NTAccount]).Value
if (-not $SkipProbeTask -and $PSCmdlet.ShouldProcess('RogxPower-Activity', "注册交互活动探针任务（用户 $accountName）")) {
    $probeAction = New-ScheduledTaskAction -Execute (Join-Path $targetProbeDir 'RogxPower.UserProbe.exe') -WorkingDirectory $targetProbeDir
    $probeTrigger = New-ScheduledTaskTrigger -AtLogOn -User $accountName
    $probePrincipal = New-ScheduledTaskPrincipal -UserId $accountName -LogonType Interactive -RunLevel Limited
    $probeSettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Seconds 0) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
    Register-ScheduledTask -TaskName 'RogxPower-Activity' -Action $probeAction -Trigger $probeTrigger -Principal $probePrincipal -Settings $probeSettings -Force | Out-Null
}

if (-not $SkipPilotTask -and $PSCmdlet.ShouldProcess('RogxPower-Pilot', "注册托盘客户端登录任务（用户 $accountName）")) {
    $pilotAction = New-ScheduledTaskAction -Execute (Join-Path $targetPilotDir 'Pilot.exe') -WorkingDirectory $targetPilotDir
    $pilotTrigger = New-ScheduledTaskTrigger -AtLogOn -User $accountName
    $pilotPrincipal = New-ScheduledTaskPrincipal -UserId $accountName -LogonType Interactive -RunLevel Limited
    $pilotSettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Seconds 0)
    Register-ScheduledTask -TaskName 'RogxPower-Pilot' -Action $pilotAction -Trigger $pilotTrigger -Principal $pilotPrincipal -Settings $pilotSettings -Force | Out-Null
}

if ($WhatIfPreference) {
    Write-Host "ROGX Pilot 只读演练完成（位置模式 $LocationMode，拟写入家庭 Wi-Fi $($HomeSsids.Count) 个，有线视作在家 $([bool]$HomeOnEthernet)）。"
} else {
    Write-Host "ROGX Pilot 安装流程完成。登录后右键托盘 → 家庭网络，核对生效名单。"
}
