param(
    [string]$Source = "",
    [switch]$Rebuild,
    [switch]$Launch,
    [switch]$SkipSelfTest
)

$ErrorActionPreference = "Stop"
$OutputEncoding = [Console]::OutputEncoding = [Text.UTF8Encoding]::new()

$root = Split-Path -Parent $PSScriptRoot
if (-not $Source) { $Source = Join-Path $root "artifacts\CodexSwitch.exe" }

if ($Rebuild -or -not (Test-Path -LiteralPath $Source)) {
    & (Join-Path $PSScriptRoot "build.ps1") -Install
    if ($Launch) {
        Start-Process -FilePath (Join-Path $env:LOCALAPPDATA "Programs\CodexSwitch\CodexSwitch.exe")
    }
    return
}

$installDir = Join-Path $env:LOCALAPPDATA "Programs\CodexSwitch"
$installedExe = Join-Path $installDir "CodexSwitch.exe"

Get-Process -Name "CodexSwitch" -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 300

New-Item -ItemType Directory -Path $installDir -Force | Out-Null
Copy-Item -LiteralPath $Source -Destination $installedExe -Force

if (-not $SkipSelfTest) {
    $resultPath = Join-Path $env:TEMP ("codexswitch-install-test-" + [Guid]::NewGuid().ToString("N") + ".txt")
    try {
        $proc = Start-Process -FilePath $installedExe -ArgumentList @("--self-test", $resultPath) -Wait -PassThru
        if ($proc.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $resultPath)) {
            $detail = if (Test-Path -LiteralPath $resultPath) { Get-Content -LiteralPath $resultPath -Raw } else { "" }
            throw "安装后自检失败（退出码 $($proc.ExitCode)）：$detail"
        }
        Get-Content -LiteralPath $resultPath
    }
    finally { Remove-Item -LiteralPath $resultPath -Force -ErrorAction SilentlyContinue }
}

$shortcutDir = Join-Path ([Environment]::GetFolderPath("Programs")) "CodexSwitch"
New-Item -ItemType Directory -Path $shortcutDir -Force | Out-Null
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut((Join-Path $shortcutDir "CodexSwitch.lnk"))
$shortcut.TargetPath = $installedExe
$shortcut.WorkingDirectory = $installDir
$shortcut.IconLocation = "$installedExe,0"
$shortcut.Description = "CodexSwitch"
$shortcut.Save()

Write-Output "已安装到本机 NTFS 目录：$installedExe"
Write-Output "已创建开始菜单快捷方式：CodexSwitch"

if ($Launch) {
    Start-Process -FilePath $installedExe
}
