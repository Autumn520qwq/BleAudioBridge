; 蓝牙音桥 - 简体中文安装程序脚本（Inno Setup 6.5+ / 7.x）
; 编译：ISCC.exe "安装程序\蓝牙音桥.iss"
; 语言包：同目录 ChineseSimplified.isl（官方简体中文）

#define MyAppName "蓝牙音桥"
#define MyAppVersion "1.0.0"
#define MyAppPublisher "异域楠秋"
#define MyAppExeName "蓝牙音桥.exe"
#define MyAppURL "https://space.bilibili.com/525320018"
#define ProjectRoot ".."

[Setup]
AppId={{9A0AC95B-D798-4078-B74B-2001180075A8}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
; 普通用户权限即可安装，自动落到 %LOCALAPPDATA%\Programs\蓝牙音桥（避免目录权限/完整性级别问题）
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir={#ProjectRoot}
OutputBaseFilename=蓝牙音桥-安装程序
SetupIconFile={#ProjectRoot}\Assets\setup.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
MinVersion=10.0.19041
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "ChineseSimplified"; MessagesFile: "ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加快捷方式："; Flags: unchecked

[Files]
; 完整包含自包含运行时，排除运行日志
Source: "{#ProjectRoot}\发布\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "logs\*,logs"

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "立即启动 {#MyAppName}"; Flags: nowait postinstall skipifsilent
