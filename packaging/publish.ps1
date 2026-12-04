[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AdbDirectory,
    [Parameter(Mandatory)][string]$ScrcpyServer,
    [Parameter(Mandatory)][string]$NativeDirectory,
    [string]$Dotnet = 'dotnet',
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../artifacts/win-x64'),
    [switch]$SelfContained,
    [ValidateNotNullOrEmpty()][string]$ElementAgentApk = (Join-Path $PSScriptRoot '../artifacts/android/AndroidMirroring.Agent-debug.apk')
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '../src/AndroidMirroring.Desktop/AndroidMirroring.Desktop.csproj'
$manifest = Get-Content -Raw -Encoding utf8 -LiteralPath (Join-Path $PSScriptRoot 'dependencies.json') | ConvertFrom-Json
$adb = Join-Path $AdbDirectory 'adb.exe'
$media = Join-Path $NativeDirectory 'AndroidMirroring.Media.dll'
foreach ($requiredFile in @($adb, $media, $ScrcpyServer)) {
    if (!(Test-Path -LiteralPath $requiredFile -PathType Leaf)) {
        throw "缺少发布依赖：$requiredFile"
    }
}
if ((Get-FileHash -LiteralPath $ScrcpyServer -Algorithm SHA256).Hash -ne $manifest.scrcpy.sha256) {
    throw 'scrcpy-server 校验失败。'
}

$destination = [IO.Path]::GetFullPath($OutputDirectory)
$agentDestination = Join-Path $destination 'AndroidMirroring.Agent-debug.apk'
$agentFile = $null
if (Test-Path -LiteralPath $ElementAgentApk -PathType Leaf) {
    $agentFile = (Get-Item -LiteralPath $ElementAgentApk).FullName
} elseif ($PSBoundParameters.ContainsKey('ElementAgentApk')) {
    throw "缺少指定的 Android 元素 APK：$ElementAgentApk"
} elseif (Test-Path -LiteralPath $agentDestination -PathType Leaf) {
    Write-Warning "未找到 Android 元素 APK 构建产物，将保留发布目录中已有的 APK：$agentDestination"
} else {
    Write-Warning "未找到 Android 元素 APK 构建产物：$ElementAgentApk。Windows 投屏仍可发布。"
}

& $Dotnet publish $project -c Release -r win-x64 -p:Platform=x64 --self-contained ($SelfContained.IsPresent.ToString().ToLowerInvariant()) -o $destination
if ($LASTEXITCODE -ne 0) { throw "桌面端发布失败，退出码 $LASTEXITCODE。" }

$adbDestination = Join-Path $destination 'platform-tools'
New-Item -ItemType Directory -Path $adbDestination -Force | Out-Null
Copy-Item -LiteralPath $adb -Destination $adbDestination
Get-ChildItem -LiteralPath $AdbDirectory -File -Filter '*.dll' | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination $adbDestination
}
Get-ChildItem -LiteralPath $NativeDirectory -File -Filter '*.dll' | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination $destination
}
foreach ($noticeName in @('NOTICE.txt','LICENSE.txt','LICENSE')) {
    $notice = Join-Path $AdbDirectory $noticeName
    if (Test-Path -LiteralPath $notice -PathType Leaf) { Copy-Item -LiteralPath $notice -Destination $adbDestination }
}
Copy-Item -LiteralPath $ScrcpyServer -Destination (Join-Path $destination $manifest.scrcpy.file)
if ($agentFile -and $agentFile -ne $agentDestination) {
    Copy-Item -LiteralPath $agentFile -Destination $agentDestination
}
Write-Output (Join-Path $destination 'AndroidMirroring.Desktop.exe')
