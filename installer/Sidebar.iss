; Sidebar setup (Inno Setup 6). Built by the CI from the published app in out\Sidebar.

#define AppVersion GetEnv("SIDEBAR_VERSION")
#if AppVersion == ""
  #define AppVersion "0.0.0"
#endif

[Setup]
AppId={{9E3B6C2A-5F1D-4C7B-9A63-1D2E5B7F8A10}
AppName=Sidebar
AppVersion={#AppVersion}
AppVerName=Sidebar {#AppVersion}
AppPublisher=lumen-tools
AppPublisherURL=https://github.com/lumen-tools/Sidebar
AppSupportURL=https://github.com/lumen-tools/Sidebar/issues
DefaultDirName={autopf}\Sidebar
DisableProgramGroupPage=yes
DisableDirPage=auto
DisableReadyPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
OutputDir=..\out
OutputBaseFilename=Sidebar-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayName=Sidebar
UninstallDisplayIcon={app}\Sidebar.exe,0
SetupIconFile=..\src\Sidebar\assets\Sidebar.ico
CloseApplications=no

[Files]
Source: "..\out\Sidebar\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion createallsubdirs

[Icons]
; Start menu entry, so Windows search finds Sidebar. It opens the running Sidebar or starts it (no UAC prompt).
Name: "{autoprograms}\Sidebar"; Filename: "{app}\Sidebar.exe"; Comment: "Quick settings for games"; IconFilename: "{app}\Sidebar.exe"

[Run]
; --install switches on "Start with Windows" (a scheduled task, no tray icon) and opens the setup page.
Filename: "{app}\Sidebar.exe"; Parameters: "--install"; Flags: nowait postinstall skipifsilent runascurrentuser; Description: "Start Sidebar"

[UninstallRun]
; Stops Sidebar and its engines, removes the autostart task, the data folder and the registry keys,
; and gives the Windows default audio device back.
Filename: "{app}\Sidebar.exe"; Parameters: "--uninstall"; Flags: runhidden waituntilterminated; RunOnceId: "SidebarCleanup"

[Code]
const
  UninstallKey = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall';

{ An update replaces the files of a running Sidebar: stop it first. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  if FileExists(ExpandConstant('{app}\Sidebar.exe')) then
  begin
    Exec(ExpandConstant('{app}\Sidebar.exe'), '--quit', '', SW_HIDE, ewWaitUntilTerminated, Code);
    Sleep(3000);
  end;
  Result := '';
end;

{ Finds an installed program by part of its name; returns its uninstall command. }
function FindUninstaller(RootKey: Integer; NamePart: String; var Command: String): Boolean;
var
  Names: TArrayOfString;
  I: Integer;
  DisplayName: String;
begin
  Result := False;
  if not RegGetSubkeyNames(RootKey, UninstallKey, Names) then exit;
  for I := 0 to GetArrayLength(Names) - 1 do
    if RegQueryStringValue(RootKey, UninstallKey + '\' + Names[I], 'DisplayName', DisplayName) then
      if Pos(Lowercase(NamePart), Lowercase(DisplayName)) > 0 then
        if RegQueryStringValue(RootKey, UninstallKey + '\' + Names[I], 'UninstallString', Command) then
        begin
          Result := True;
          exit;
        end;
end;

function Ask(Text: String): Boolean;
begin
  Result := MsgBox(Text, mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Command: String;
  Code: Integer;
begin
  if (CurUninstallStep <> usPostUninstall) or UninstallSilent then exit;

  { Shared with other programs on this PC (for example VSH or the ASIO Bridge), so only on request. }
  if FindUninstaller(HKLM64, 'Hi-Fi Cable', Command) or FindUninstaller(HKLM32, 'Hi-Fi Cable', Command) then
    if Ask('Sidebar is removed.' + #13#10#13#10 +
           'Also uninstall VB-Audio HiFi-Cable?' + #13#10 +
           'Other programs (for example Virtual Surround Host or the ASIO Bridge) may still use it. A restart may be needed afterwards.') then
      Exec(ExpandConstant('{cmd}'), '/C "' + Command + '"', '', SW_SHOW, ewWaitUntilTerminated, Code);

  { Lossless Scaling is a purchase in the Steam library; Steam removes it, the purchase stays. }
  if RegKeyExists(HKLM64, UninstallKey + '\Steam App 993090') or RegKeyExists(HKLM32, UninstallKey + '\Steam App 993090') then
    if Ask('Also uninstall Lossless Scaling through Steam?' + #13#10 +
           'It stays in your Steam library and can be installed again at any time.') then
      ShellExec('', 'steam://uninstall/993090', '', '', SW_SHOW, ewNoWait, Code);
end;
