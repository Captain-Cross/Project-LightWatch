; File: Project-LightWatch-App/scripts/LightWatch.iss
; Purpose: Inno Setup 6 script building the singular installable LightWatch-Setup.exe
;          with zero .NET prerequisite, explicit Desktop & Start Menu shortcut consent
;          checkboxes, lightwatch:// URI registration, and graceful tray upgrade handling.

#define MyAppName "Project LightWatch"
#define MyAppVersion "0.2.5-beta-2"
#define MyAppPublisher "Captain-Cross (GPL-3.0)"
#define MyAppURL "https://github.com/Captain-Cross/Project-LightWatch"
#define MyAppExeName "LightWatch.exe"
#define SourceDir "..\publish\LightWatch-Portable-v0.2.5-beta-2-win-x64"

[Setup]
AppId={{9F2D8C4E-3A17-4B9E-8C21-7D5E4A10F301}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
VersionInfoVersion=0.2.5.0
AppVerName={#MyAppName} v{#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={localappdata}\Programs\Project LightWatch
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
LicenseFile=..\LICENSE
OutputDir=..\publish
OutputBaseFilename=LightWatch-Setup-v0.2.5-beta-2-win-x64
SetupIconFile=..\src\LightWatch.App\Assets\LightWatch.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
WizardImageFile=installer_art\wizard_sidebar.bmp
WizardSmallImageFile=installer_art\wizard_small.bmp
DisableProgramGroupPage=yes
AppMutex=Local\ProjectLightWatch_SingleInstance_v1

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &Desktop shortcut"; GroupDescription: "Shortcuts:"
Name: "startmenuicon"; Description: "Create a &Start Menu shortcut"; GroupDescription: "Shortcuts:"

[Files]
Source: "{#SourceDir}\LightWatch.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\README.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\app\*"; DestDir: "{app}\app"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon
Name: "{userprograms}\{#MyAppName}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: startmenuicon
Name: "{userprograms}\{#MyAppName}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"; Tasks: startmenuicon

[Registry]
Root: HKCU; Subkey: "Software\Classes\lightwatch"; ValueType: string; ValueName: ""; ValueData: "URL:Project LightWatch Protocol"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\lightwatch"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\lightwatch\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\app\{#MyAppExeName}"",0"
Root: HKCU; Subkey: "Software\Classes\lightwatch\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\app\{#MyAppExeName}"" ""%1"""

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent

[Code]
function InitializeSetup(): Boolean;
var
  ResultCode: Integer;
begin
  // Gracefully terminate any running tray instance before overwriting files
  Exec('taskkill.exe', '/F /IM LightWatch.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Result := True;
end;
