; Wayfarer installer (Inno Setup 6). Per-user install: no administrator rights, no drivers, no shell extensions.
; Build:  dotnet publish src\Wayfarer.App -c Release -r win-x64 --self-contained -o publish
;         iscc installer\Wayfarer.iss

#define AppVersion GetEnv("WAYFARER_VERSION")
#if AppVersion == ""
  #define AppVersion "1.0.4"
#endif

[Setup]
AppId={{6F0C3C0E-7C1B-4B55-9A53-3D7B1E5A9E21}
AppName=Wayfarer
AppVersion={#AppVersion}
AppVerName=Wayfarer {#AppVersion}
AppPublisher=INNVTV
DefaultDirName={localappdata}\Programs\Wayfarer
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=lowest
OutputDir=..\artifacts
OutputBaseFilename=WayfarerSetup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\assets\wayfarer.ico
WizardImageFile=wizard.bmp
WizardSmallImageFile=wizard-small.bmp
UninstallDisplayIcon={app}\Wayfarer.exe
UninstallDisplayName=Wayfarer
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
CloseApplications=no

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; Flags: unchecked

[Files]
Source: "..\publish\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{autoprograms}\Wayfarer"; Filename: "{app}\Wayfarer.exe"
Name: "{autodesktop}\Wayfarer"; Filename: "{app}\Wayfarer.exe"; Tasks: desktopicon

[Run]
; Wayfarer adds itself to "start at sign-in" on first run (it can be switched off in the app).
Filename: "{app}\Wayfarer.exe"; Description: "Start Wayfarer"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Stops the running app, turns sync folders back into ordinary folders and removes the sign-in entry.
Filename: "{app}\Wayfarer.exe"; Parameters: "--detach-all"; RunOnceId: "WayfarerDetach"; Flags: waituntilterminated

[UninstallDelete]
; Settings, encrypted account keys and sync state. Synced folders and the Azure containers are left alone.
Type: filesandordirs; Name: "{localappdata}\Wayfarer"

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
  Exe: String;
begin
  Result := '';
  // When upgrading, ask the running copy to exit so its files can be replaced.
  Exe := ExpandConstant('{app}\Wayfarer.exe');
  if FileExists(Exe) then
  begin
    Exec(Exe, '--quit', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(2500);
  end;
end;
