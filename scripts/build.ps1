param(
    [string]$Dotnet = "",
    [switch]$Install,
    [switch]$SkipSelfTest
)

$ErrorActionPreference = "Stop"
$OutputEncoding = [Console]::OutputEncoding = [Text.UTF8Encoding]::new()
if ($env:PATHEXT -notmatch '(^|;)\.EXE(;|$)') { $env:PATHEXT = ".COM;.EXE;.BAT;.CMD;" + $env:PATHEXT }

function Find-DotnetSdk([string]$Explicit) {
    $candidates = @()
    if ($Explicit) { $candidates += $Explicit }
    $onPath = Get-Command dotnet.exe -ErrorAction SilentlyContinue
    if ($onPath) { $candidates += $onPath.Source }
    $candidates += @(
        "C:\Program Files\dotnet\dotnet.exe",
        (Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"),
        (Join-Path $env:LOCALAPPDATA "CodexSwitchBuild\sdk\dotnet.exe"),
        (Join-Path $env:LOCALAPPDATA "PortkeyBuild\sdk\dotnet.exe")
    )
    foreach ($candidate in ($candidates | Select-Object -Unique)) {
        if (-not $candidate -or -not (Test-Path -LiteralPath $candidate)) { continue }
        $sdks = & $candidate --list-sdks 2>$null
        if ($LASTEXITCODE -eq 0 -and ($sdks | Where-Object { $_ -match '^10\.' })) {
            return $candidate
        }
    }
    throw "未找到 Windows .NET 10 SDK (dotnet.exe)，请安装 .NET 10 SDK 或通过 -Dotnet 指定路径。"
}

$Dotnet = Find-DotnetSdk $Dotnet
$root = Split-Path -Parent $PSScriptRoot
$scratch = Join-Path $env:LOCALAPPDATA ("CodexSwitchBuild\build-" + [Guid]::NewGuid().ToString("N"))
$artifactsDir = Join-Path $root "artifacts"

New-Item -ItemType Directory -Path $scratch -Force | Out-Null
try {
    & (Join-Path $env:SystemRoot "System32\robocopy.exe") $root $scratch /E /XD .git .vs bin obj artifacts __pycache__ /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "复制源码到本地构建目录失败（退出码 $LASTEXITCODE）。" }

    Push-Location $scratch
    try {
        & $Dotnet publish "src\CodexSwitch.csproj" -c Release -r win-x64 --self-contained true `
            -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
            -p:EnableCompressionInSingleFile=true -p:DebugType=embedded -o "publish"
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败（退出码 $LASTEXITCODE）。" }

        $builtExe = Join-Path $scratch "publish\CodexSwitch.exe"
        if (-not $SkipSelfTest) {
            $resultPath = Join-Path $scratch "self-test.txt"
            $proc = Start-Process -FilePath $builtExe -ArgumentList @("--self-test", $resultPath) -Wait -PassThru
            if ($proc.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $resultPath)) {
                $detail = if (Test-Path -LiteralPath $resultPath) { Get-Content -LiteralPath $resultPath -Raw } else { "" }
                throw "自检未通过（退出码 $($proc.ExitCode)）：$detail"
            }
            Get-Content -LiteralPath $resultPath
        }

        New-Item -ItemType Directory -Path $artifactsDir -Force | Out-Null
        Copy-Item -LiteralPath $builtExe -Destination (Join-Path $artifactsDir "CodexSwitch.exe") -Force

        if ($Install) {
            & (Join-Path $PSScriptRoot "install.ps1") -Source $builtExe -SkipSelfTest
        }

        Get-Item -LiteralPath (Join-Path $artifactsDir "CodexSwitch.exe") | Select-Object FullName, Length
    }
    finally { Pop-Location }
}
finally {
    if (Test-Path -LiteralPath $scratch) {
        Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue
    }
}
