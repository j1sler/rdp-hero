; Inno Setup script for RDP Hero.
; Build with installer\build-installer.ps1 (it publishes the app first and passes AppVersion/PublishDir).

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish"
#endif

#define AppName "RDP Hero"
#define AppExe "RdpHero.exe"

[Setup]
AppId={{8F3C6B2E-4D1A-4E7B-9C55-2A7E1F0B9D41}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=RDP Hero contributors
AppCopyright=Copyright (c) 2026 RDP Hero contributors. MIT License.
LicenseFile=..\LICENSE
DefaultDirName={autopf}\RDP Hero
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; Per-user install by default: no admin rights needed (installs to %LOCALAPPDATA%\Programs).
; Admins can still pick "install for all users" in the dialog.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir=..\artifacts\installer
OutputBaseFilename=RdpHero-Setup-{#AppVersion}
SetupIconFile=..\src\RdpHero\Assets\RdpHero.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
; Windows cannot close RDP Hero for a setup without administrator rights: since 0.3.2 it refuses access to its process.
; Setup and uninstall therefore ask to close it first. The program holds this mutex while it runs (App.RunningName).
AppMutex=RdpHero.Running

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "german"; MessagesFile: "compiler:Languages\German.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

; User data in %APPDATA%\RdpHero (connections, known_hosts, DPAPI-protected Passbolt key, logs)
; is intentionally kept on uninstall.

[Code]
function WebView2Installed: Boolean;
var
  Version: String;
begin
  Result :=
    (RegQueryStringValue(HKLM, 'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Version) and (Version <> '') and (Version <> '0.0.0.0')) or
    (RegQueryStringValue(HKLM, 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Version) and (Version <> '') and (Version <> '0.0.0.0')) or
    (RegQueryStringValue(HKCU, 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Version) and (Version <> '') and (Version <> '0.0.0.0'));
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and (not WebView2Installed) and (not WizardSilent) then
    MsgBox('The Microsoft Edge WebView2 Runtime was not found. SSH and Serial terminals need it.' + #13#10 +
           'RDP still works. Get it from https://go.microsoft.com/fwlink/p/?LinkId=2124703 or ask IT.',
           mbInformation, MB_OK);
end;
