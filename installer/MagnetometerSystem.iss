; 磁力仪数据采集与分析系统 —— Inno Setup 安装包脚本
;
; 不要直接双击编译，请通过仓库根的 build.ps1 调用：
;   .\build.ps1 -Mode Installer
; 它会传入版本号和 dotnet publish 的输出目录：
;   ISCC /DMyAppVersion=0.4.0 /DMySourceDir=<publish目录> /O<输出目录> MagnetometerSystem.iss
;
; 要求 Inno Setup 6.4 或更高（依赖内置的 ChineseSimplified.isl 与 x64compatible 架构标识）。

#ifndef MyAppVersion
  #error 缺少 /DMyAppVersion=x.y.z —— 请通过 build.ps1 调用
#endif
#ifndef MySourceDir
  #error 缺少 /DMySourceDir=<publish 输出目录> —— 请通过 build.ps1 调用
#endif

#define MyAppName "磁力仪数据采集与分析系统"
#define MyAppShortName "MagnetometerSystem"
#define MyAppPublisher "MagnetometerSystem"
#define MyAppExeName "MagnetometerSystem.App.exe"
#define MyAppUrl "https://gitee.com/yialu/MagnetometerSystem"

[Setup]
; AppId 一经确定永不修改，否则新版本会被当成另一个产品并行安装
AppId={{D2D1D0F8-8B7B-4328-BC0E-17E2102BE7D6}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} v{#MyAppVersion}
VersionInfoVersion={#MyAppVersion}
VersionInfoProductName={#MyAppName}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppUrl}
AppSupportURL={#MyAppUrl}
AppUpdatesURL={#MyAppUrl}/releases

; 装到每用户目录而非 Program Files：
;   1. 程序把运行日志写在自身目录下的 logs\，装进 Program Files 会触发 UAC 虚拟化；
;   2. 应用内自动更新拉起本安装包时无需 UAC 提权，可静默完成。
DefaultDirName={localappdata}\Programs\{#MyAppShortName}
PrivilegesRequired=lowest
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
AllowNoIcons=yes

ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

OutputDir=.
OutputBaseFilename=MagnetometerSystem-v{#MyAppVersion}-setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\src\MagnetometerSystem.App\Assets\Magnetometer.ico

UninstallDisplayName={#MyAppName}
UninstallDisplayIcon={app}\{#MyAppExeName}

; 安装前检测运行中的实例。应用侧在 App.OnStartup 创建同名 Mutex，
; 名字改动必须与 App.xaml.cs 的 SingleInstanceMutexName 保持一致。
AppMutex=MagnetometerSystem.SingleInstance
CloseApplications=yes
CloseApplicationsFilter=*.exe,*.dll

[Languages]
Name: "chinese"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#MySourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
; 不加 skipifsilent —— 应用内自动更新走 /SILENT，装完需要自动把程序拉起来
Filename: "{app}\{#MyAppExeName}"; \
    Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; \
    Flags: nowait postinstall

[UninstallDelete]
; 只处理已知日志文件。用户可能把原始报文放在任一子目录中。
Type: files; Name: "{app}\logs\app-*.log"
Type: dirifempty; Name: "{app}\logs"

[Code]
// 测量数据库默认在程序目录 {app}\data\（程序目录不可写时回退到 %LOCALAPPDATA%\MagnetometerSystem\）。
// 升级覆盖安装只替换安装包里的文件，不会动 data\。旧版本的数据库在 %LOCALAPPDATA%\MagnetometerSystem\，
// 新版首次启动复制到 data\ 后旧文件保留。卸载时才询问是否一并删除这两处数据。
// 不递归清理，也不把 raw 或 raw-catalog 移到别处。自定义目录可能有任何名称。
procedure DeleteMeasurementDatabase(Dir: String);
var
  Db: String;
begin
  Db := AddBackslash(Dir) + 'magnetometer.db';
  if FileExists(Db) and not DeleteFile(Db) then
  begin
    MsgBox('数据库仍在使用或无权删除，已保留：' + Db, mbError, MB_OK);
    Exit;
  end;
  DeleteFile(Db + '-wal');
  DeleteFile(Db + '-shm');
  DeleteFile(Db + '-journal');
  DeleteFile(Db + '.inuse');
  RemoveDir(Db + '.locks');
  RemoveDir(Dir);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  AppDataDir, LegacyDir, DirList: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    AppDataDir := ExpandConstant('{app}\data');
    LegacyDir := ExpandConstant('{localappdata}\MagnetometerSystem');
    DirList := '';
    if DirExists(AppDataDir) then
      DirList := DirList + AppDataDir + #13#10;
    if DirExists(LegacyDir) then
      DirList := DirList + LegacyDir + #13#10;
    if DirList <> '' then
    begin
      if MsgBox('是否同时删除测量数据库和其中的配置？原始报文和登记信息将保留。' + #13#10 + #13#10 +
                DirList + #13#10 +
                '选择"否"将保留数据，重新安装到同一位置后可继续使用。',
                mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        if DirExists(AppDataDir) then
          DeleteMeasurementDatabase(AppDataDir);
        if DirExists(LegacyDir) then
          DeleteMeasurementDatabase(LegacyDir);
        // 数据删掉后程序目录若已空就一并移除；保留数据时目录留着
        RemoveDir(ExpandConstant('{app}'));
      end;
    end;
  end;
end;
