[CmdletBinding()]
param(
    [ValidateNotNullOrEmpty()][string]$PublishDirectory = (Join-Path $PSScriptRoot '../artifacts/win-x64'),
    [ValidateNotNullOrEmpty()][string]$OutputDirectory = (Join-Path $PSScriptRoot '../artifacts/installer'),
    [string]$IsccPath
)

$ErrorActionPreference = 'Stop'
$PublishDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($PublishDirectory)
$OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (($OutputDirectory.TrimEnd('\') + '\').StartsWith($PublishDirectory.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw '安装包输出目录必须位于发布目录之外。'
}

$dependencies = Get-Content -Raw -Encoding utf8 -LiteralPath (Join-Path $PSScriptRoot 'dependencies.json') | ConvertFrom-Json
$desktopExecutable = Join-Path $PublishDirectory 'AndroidMirroring.Desktop.exe'
foreach ($file in @('AndroidMirroring.Desktop.exe', 'AndroidMirroring.Desktop.dll', 'AndroidMirroring.Media.dll',
        'coreclr.dll', 'platform-tools/adb.exe', $dependencies.scrcpy.file)) {
    if (!(Test-Path -LiteralPath (Join-Path $PublishDirectory $file) -PathType Leaf)) {
        throw "发布目录缺少 $file。请用 publish.ps1 的 -SelfContained 选项生成完整发布目录。目录：$PublishDirectory"
    }
}

if (!$IsccPath) {
    $IsccPath = Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue |
        Select-Object -First 1 -ExpandProperty Source
    # 安装在自定义目录时，Inno Setup 通常只将位置记录在卸载项中。
    if (!$IsccPath) {
        foreach ($key in @(
            'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1',
            'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1',
            'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup 6_is1'
        )) {
            $location = Get-ItemPropertyValue -LiteralPath $key -Name InstallLocation -ErrorAction SilentlyContinue
            if ($location) {
                $candidate = Join-Path $location 'ISCC.exe'
                if (Test-Path -LiteralPath $candidate -PathType Leaf) {
                    $IsccPath = $candidate
                    break
                }
            }
        }
    }
}
if (!$IsccPath -or !(Test-Path -LiteralPath $IsccPath -PathType Leaf)) {
    throw '未找到 Inno Setup 6 的 ISCC.exe，请通过 -IsccPath 指定编译器路径。'
}
$IsccPath = (Get-Item -LiteralPath $IsccPath).FullName

$version = ((Get-Item -LiteralPath $desktopExecutable).VersionInfo.ProductVersion -split '\+', 2)[0]
if ($version -notmatch '^\d+(?:\.\d+){1,3}(?:-[A-Za-z0-9][A-Za-z0-9.-]*)?$') {
    throw "无法从桌面程序读取有效的产品版本：$version"
}
$outputName = "AndroidMirroring-Setup-x64-$version"
$sourcePattern = Join-Path $PublishDirectory '*'
$languagePath = Join-Path $PSScriptRoot 'ChineseSimplified.isl'
$iconPath = Join-Path $PSScriptRoot 'android-mirroring.ico'
$scriptPath = Join-Path ([IO.Path]::GetTempPath()) "AndroidMirroring-$([Guid]::NewGuid()).iss"
$setupScript = @"
[Setup]
AppId=AndroidMirroring.Desktop.Installer
AppName=同屏控制台
AppVersion=$version
DefaultDirName={localappdata}\Programs\AndroidMirroring
DisableDirPage=no
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
AppMutex=Local\AndroidMirroring.Desktop
CloseApplications=no
ShowLanguageDialog=no
OutputDir=$OutputDirectory
OutputBaseFilename=$outputName
SetupIconFile=$iconPath
UninstallDisplayIcon={app}\android-mirroring.ico

[Languages]
Name: "zhcn"; MessagesFile: "$languagePath"

[Tasks]
Name: "desktopicon"; Description: "在桌面创建快捷方式"

[Files]
Source: "$sourcePattern"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "$iconPath"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\同屏控制台"; Filename: "{app}\AndroidMirroring.Desktop.exe"; WorkingDir: "{app}"; IconFilename: "{app}\android-mirroring.ico"
Name: "{autodesktop}\同屏控制台"; Filename: "{app}\AndroidMirroring.Desktop.exe"; WorkingDir: "{app}"; IconFilename: "{app}\android-mirroring.ico"; Tasks: desktopicon

[Run]
Filename: "{app}\AndroidMirroring.Desktop.exe"; Description: "启动同屏控制台"; WorkingDir: "{app}"; Flags: postinstall nowait skipifsilent unchecked
"@

try {
    [IO.File]::WriteAllText($scriptPath, $setupScript, [Text.UTF8Encoding]::new($true))
    & $IsccPath $scriptPath | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "安装包封装失败，ISCC 退出码 $LASTEXITCODE。"
    }
    (Get-Item -LiteralPath (Join-Path $OutputDirectory "$outputName.exe")).FullName
} finally {
    Remove-Item -LiteralPath $scriptPath -ErrorAction SilentlyContinue
}
