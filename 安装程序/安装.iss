; 此脚本由 Inno Setup 脚本向导 生成。
; 有关创建 Inno Setup 脚本文件的详细信息，请参阅文档！
; 仅限非商业使用.

#define MyAppName "蓝牙音桥"
#define MyAppVersion "1.0.0"
#define MyAppPublisher "异域楠秋"
#define MyAppExeName "蓝牙音桥.exe"
#define DoubleAmp(Value) StringChange(Value, "&", "&&")
#define EscapeConstArgument(Value) StringChange(StringChange(StringChange(Value, "%", "%25"), ",", "%2c"), "}", "%7d")

[Setup]
; 注意：AppId 的值唯一标识此应用程序。请勿在其他应用程序的安装程序中使用相同的 AppId 值。
; （要生成新的 GUID，请在 IDE 中单击“工具”|“生成 GUID”。）
AppId={{65E904A7-7E2F-4D76-8C8C-0ED3E21D602D}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
;AppVerName={cm:NameAndVersion,{#EscapeConstArgument(MyAppName)},{#EscapeConstArgument(MyAppVersion)}}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}
; “ArchitecturesAllowed=x64compatible”指定安装程序只能在 x64 和 Windows 11 on Arm 上运行。
ArchitecturesAllowed=x64compatible
; “ArchitecturesInstallIn64BitMode=x64compatible”请求在 x64 或 Windows 11 on Arm 上以“64 位模式”进行安装。
; 这意味着安装应使用本机 64 位 Program Files 文件夹和注册表的 64 位视图。
ArchitecturesInstallIn64BitMode=x64compatible
; 取消注释下面的行以使用 64 位安装程序。
;SetupArchitecture=x64
DisableProgramGroupPage=yes
; 删除下面的行，以在管理员安装模式下运行（为所有用户安装）。
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputBaseFilename=蓝牙音桥-安装程序
SetupIconFile=D:\Deepseek harness\默认工作区\蓝牙音桥\Assets\setup.ico
SolidCompression=yes
WizardStyle=modern dynamic

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "chinesetraditional"; MessagesFile: "compiler:Languages\ChineseTraditional.isl"
Name: "french"; MessagesFile: "compiler:Languages\French.isl"
Name: "german"; MessagesFile: "compiler:Languages\German.isl"
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "D:\Deepseek harness\默认工作区\蓝牙音桥\发布\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "D:\Deepseek harness\默认工作区\蓝牙音桥\发布\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
; 注意：请勿对任何共享系统文件使用“Flags: ignoreversion”。

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#DoubleAmp(MyAppName)}}"; Flags: nowait postinstall skipifsilent

