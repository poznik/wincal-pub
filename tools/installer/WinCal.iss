#ifndef AppVersion
  #define AppVersion "1.9.1"
#endif

[Setup]
AppId={{79FBA670-B451-44F0-967A-F62CCCEB127C}
AppName=WinCal
AppVersion={#AppVersion}
AppPublisher=poznik
AppPublisherURL=https://github.com/poznik/wincal-pub
AppSupportURL=https://github.com/poznik/wincal-pub/issues
DefaultDirName={localappdata}\Programs\WinCal
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
OutputDir={#ArtifactsDir}
OutputBaseFilename=WinCal-{#AppVersion}-win-x64-Setup
SetupIconFile=..\..\assets\app.ico
UninstallDisplayIcon={app}\WinCal.exe
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
DisableProgramGroupPage=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Files]
; Only ship application resources. Other files in the build folder can be local.
Source: "{#PublishDir}\WinCal.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\app.ico"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\index.html"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\app.js"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\app.css"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\monitor.js"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\monitor.css"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\planner.js"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\changes.css"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\changes.js"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\diagnostics.css"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\invitations.css"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\invitations.js"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\join.css"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\join.js"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\meeting-settings.css"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\meeting-settings.js"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\monitor-join.css"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\privacy.css"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\privacy.js"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\search.css"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\search.js"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\time-search.css"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\time-search.js"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\transfer.css"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\transfer.js"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\week.css"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\week.js"; DestDir: "{app}\wwwroot"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\fonts\Inter-Variable.ttf"; DestDir: "{app}\wwwroot\fonts"; Flags: ignoreversion
Source: "{#PublishDir}\wwwroot\fonts\OFL.txt"; DestDir: "{app}\wwwroot\fonts"; Flags: ignoreversion
Source: "{#ArtifactsDir}\MicrosoftEdgeWebview2Setup.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall; Check: NeedsWebView2

[Icons]
Name: "{userprograms}\WinCal"; Filename: "{app}\WinCal.exe"; WorkingDir: "{app}"; AppUserModelID: "Poznik.WinCal"

[Registry]
Root: HKCU; Subkey: "Software\Classes\AppUserModelId\Poznik.WinCal"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueName: "WinCal"; Flags: uninsdeletevalue

[Run]
Filename: "{tmp}\MicrosoftEdgeWebview2Setup.exe"; Parameters: "/silent /install"; StatusMsg: "Installing Microsoft Edge WebView2 Runtime..."; Flags: waituntilterminated; Check: NeedsWebView2
Filename: "{app}\WinCal.exe"; Description: "WinCal"; Flags: nowait postinstall skipifsilent unchecked

[Code]
function NeedsWebView2: Boolean;
var
  Version: String;
  ClientKey: String;
begin
  ClientKey := 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';
  Result := not ((RegQueryStringValue(HKLM32, ClientKey, 'pv', Version) or
    RegQueryStringValue(HKCU, ClientKey, 'pv', Version)) and (Version <> '') and (Version <> '0.0.0.0'));
end;
