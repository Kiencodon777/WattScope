; WattScope – PC Energy Monitor (Inno Setup 6 Template)
; Optional template for external ISCC builds; native standalone WattScopeSetup.exe is built by scripts/package.ps1.

#define MyAppName "WattScope V2 – Giám sát điện năng PC"
#define MyAppVersion "2.0.0"
#define MyAppPublisher "WattScope"
#define MyAppExeName "WattScope.exe"
#define MySvcExeName "WattScope.BackgroundService.exe"

[Setup]
AppId={{8D6B4A3E-19E0-4B1B-9F72-9C7C47D0E100}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\WattScope
DefaultGroupName=WattScope
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=..\..\dist
OutputBaseFilename=WattScopeSetup-Inno
Compression=lzma2
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "autostart"; Description: "Start WattScope minimized with Windows"; GroupDescription: "Startup"; Flags: unchecked
Name: "winservice"; Description: "Install background monitoring Windows Service (requires Administrator)"; GroupDescription: "Background Collector"; Flags: unchecked; Check: IsAdminInstallMode

[Files]
Source: "..\..\dist\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "WattScope"; ValueData: """{app}\{#MyAppExeName}"" --minimized"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "sc.exe"; Parameters: "create WattScopeService binPath= ""\""{app}\{#MySvcExeName}\"" --service"" start= auto DisplayName= ""WattScope PC Energy Monitor Service"""; Flags: runhidden; Tasks: winservice; Check: IsAdminInstallMode
Filename: "sc.exe"; Parameters: "failure WattScopeService reset= 86400 actions= restart/5000/restart/10000/restart/30000"; Flags: runhidden; Tasks: winservice; Check: IsAdminInstallMode
Filename: "sc.exe"; Parameters: "start WattScopeService"; Flags: runhidden; Tasks: winservice; Check: IsAdminInstallMode
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "taskkill.exe"; Parameters: "/IM WattScope.exe /F"; Flags: runhidden; RunOnceId: "KillUI"
Filename: "taskkill.exe"; Parameters: "/IM WattScope.BackgroundService.exe /F"; Flags: runhidden; RunOnceId: "KillSvc"
Filename: "sc.exe"; Parameters: "stop WattScopeService"; Flags: runhidden; Check: IsAdminInstallMode; RunOnceId: "StopSvc"
Filename: "sc.exe"; Parameters: "delete WattScopeService"; Flags: runhidden; Check: IsAdminInstallMode; RunOnceId: "DelSvc"

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
  Answer: Integer;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    if IsAdminInstallMode then
      DataDir := ExpandConstant('{commonappdata}\WattScope')
    else
      DataDir := ExpandConstant('{localappdata}\WattScope');

    if DirExists(DataDir) then
    begin
      Answer := MsgBox('Do you want to delete your WattScope energy history database (wattscope.db) and settings?' #13#10 +
                       'Click YES to delete all data, or NO to keep your history for future reinstalls.',
                       mbConfirmation, MB_YESNO or MB_DEFBUTTON2);
      if Answer = IDYES then
        DelTree(DataDir, True, True, True);
    end;
  end;
end;
