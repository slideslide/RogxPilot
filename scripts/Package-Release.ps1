<#
.SYNOPSIS
    构建并打包脱敏的 ROGX Pilot win-x64 发布压缩包与 SHA256SUMS.txt。
#>
[CmdletBinding()]
param(
    [string]$Version = '3.1.2',
    [string]$OutputDir = '',
    [string]$DotnetPath = 'C:\Program Files\dotnet\dotnet.exe'
)

$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot 'artifacts\release'
}
$resolvedOut = [IO.Path]::GetFullPath($OutputDir)
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw '版本格式需为 major.minor.patch。' }
$packageName = "RogxPilot-v$Version-win-x64"
$stageDir = Join-Path $resolvedOut $packageName
$zipPath = Join-Path $resolvedOut "$packageName.zip"
$sumsPath = Join-Path $resolvedOut 'SHA256SUMS.txt'

if (Test-Path -LiteralPath $stageDir) {
    $target = Get-Item -LiteralPath $stageDir
    if ($target.Parent.FullName -ne $resolvedOut.TrimEnd('\','/') -or $target.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw '打包目录不符合预期。' }
    Remove-Item -LiteralPath $stageDir -Recurse -Force
}
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
New-Item -ItemType Directory -Force -Path $stageDir, (Join-Path $stageDir 'daemon'), (Join-Path $stageDir 'probe'), (Join-Path $stageDir 'Pilot'), (Join-Path $stageDir 'scripts'), (Join-Path $stageDir 'Pilot\design') | Out-Null

# Keep ordinary builds (including their embedded debug paths) out of release packaging.
$publishFlags = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'false', '--nologo',
    '-p:IntermediateOutputPath=obj/pack/', '-p:OutputPath=bin/pack/', '-p:DebugType=None', '-p:DebugSymbols=false')
Write-Host "Publishing RogxPowerDaemon ($Version)..."
& $DotnetPath publish (Join-Path $repoRoot 'src\RogxPowerDaemon.csproj') @publishFlags -o (Join-Path $stageDir 'daemon')
if ($LASTEXITCODE -ne 0) { throw "daemon publish failed: $LASTEXITCODE" }

Write-Host "Publishing RogxPower.UserProbe ($Version)..."
& $DotnetPath publish (Join-Path $repoRoot 'userprobe\RogxPower.UserProbe.csproj') @publishFlags -o (Join-Path $stageDir 'probe')
if ($LASTEXITCODE -ne 0) { throw "probe publish failed: $LASTEXITCODE" }

Write-Host "Publishing Pilot ($Version)..."
& $DotnetPath publish (Join-Path $repoRoot 'Pilot\Pilot.csproj') @publishFlags -o (Join-Path $stageDir 'Pilot')
if ($LASTEXITCODE -ne 0) { throw "pilot publish failed: $LASTEXITCODE" }

# Strip PDB debug symbols from distribution archive
Get-ChildItem -LiteralPath $stageDir -Recurse -File -Filter '*.pdb' | Remove-Item -Force

# Reject personal paths and embedded absolute PDB references in our binaries.
foreach ($module in 'daemon\RogxPowerDaemon', 'probe\RogxPower.UserProbe', 'Pilot\Pilot') {
    foreach ($suffix in '.dll', '.exe') {
        $bytes = [IO.File]::ReadAllBytes((Join-Path $stageDir ($module + $suffix)))
        foreach ($encoding in [Text.Encoding]::UTF8, [Text.Encoding]::Unicode) {
            $content = $encoding.GetString($bytes)
            # Native .NET apphosts carry the SDK build server's own apphost.pdb path.
            $localSymbols = $suffix -eq '.dll' -and $content -match '[a-z]:[\\/][^\x00\r\n]*?\.pdb\b'
            if ($localSymbols -or $content -match '[a-z]:[\\/]users[\\/]' -or
                $content.IndexOf($repoRoot, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
                throw "程序集含本机构建路径，请检查编译参数：$module$suffix"
            }
        }
    }
}

Copy-Item -LiteralPath (Join-Path $repoRoot 'README.md') -Destination (Join-Path $stageDir 'README.md') -Force
Copy-Item -LiteralPath (Join-Path $repoRoot 'GUIDE.md') -Destination (Join-Path $stageDir 'GUIDE.md') -Force
Copy-Item -LiteralPath (Join-Path $repoRoot 'LICENSE') -Destination (Join-Path $stageDir 'LICENSE') -Force
Copy-Item -LiteralPath (Join-Path $repoRoot 'config.example.json') -Destination (Join-Path $stageDir 'config.example.json') -Force
Copy-Item -LiteralPath (Join-Path $repoRoot 'Pilot\INTEGRATION.md') -Destination (Join-Path $stageDir 'Pilot\INTEGRATION.md') -Force
Copy-Item -LiteralPath (Join-Path $repoRoot 'Pilot\design\README.md') -Destination (Join-Path $stageDir 'Pilot\design\README.md') -Force
foreach ($image in 'hero.png', 'networks.png', 'orbit-quick.png', 'aurora.png') {
    Copy-Item -LiteralPath (Join-Path $repoRoot "Pilot\design\$image") -Destination (Join-Path $stageDir 'Pilot\design')
}
Copy-Item -Path (Join-Path $repoRoot 'scripts\Install-RogxPilot.ps1'), (Join-Path $repoRoot 'scripts\Uninstall-RogxPilot.ps1') -Destination (Join-Path $stageDir 'scripts') -Force

$forbiddenNames = @('config.json', 'state.json', 'options.json', 'operator.sid', 'ZenStates-Core.dll', 'PresentMon.exe', 'PresentMon.dll', 'PawnIO.sys', 'PawnIOLib.dll')
$forbiddenExts = @('.log', '.jsonl', '.csv', '.pdb', '.sys', '.pfx', '.pem', '.key')
$badFiles = Get-ChildItem -LiteralPath $stageDir -Recurse -File | Where-Object {
    $forbiddenNames -contains $_.Name -or $forbiddenExts -contains $_.Extension.ToLowerInvariant() -or $_.Name -like 'PawnIO*' -or $_.Name -like 'PresentMon*'
}
if ($badFiles.Count -gt 0) {
    $names = ($badFiles | ForEach-Object { $_.FullName }) -join ', '
    throw "发布包中检测到禁止分发的敏感或第三方文件：$names"
}

Compress-Archive -Path (Join-Path $stageDir '*') -DestinationPath $zipPath -CompressionLevel Optimal -Force
$zipHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
"$zipHash  $packageName.zip" | Set-Content -LiteralPath $sumsPath -Encoding ascii

Write-Host "Packaged: $zipPath"
Write-Host "SHA256:   $zipHash"
