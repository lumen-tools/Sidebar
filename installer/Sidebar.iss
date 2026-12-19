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
; The panel draws with Microsoft Edge WebView2. Windows 11 has it; elsewhere it is installed from the setup itself.
Source: "..\out\redist\MicrosoftEdgeWebView2RuntimeInstallerX64.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall; Check: not WebView2Installed

; The font of the RTSS overlays (MangoHud look): Unispace Bold, CC0. Stays installed (other programs may use it).
Source: "..\out\Sidebar\engines\rtss-overlays\font\Unispace Bd.otf"; DestDir: "{autofonts}"; FontInstall: "Unispace Bold (OpenType)"; Flags: onlyifdoesntexist uninsneveruninstall fontisnttruetype

[Icons]
; Start menu entry "Open Sidebar": found by Windows search, can be pinned to Start or the taskbar. It opens the panel
; of the running Sidebar, or starts Sidebar and opens it (no UAC prompt when "Start with Windows" is on).
Name: "{autoprograms}\Open Sidebar"; Filename: "{app}\Sidebar.exe"; Parameters: "--open"; Comment: "Opens the Sidebar panel"; IconFilename: "{app}\Sidebar.exe"

[InstallDelete]
; The Start menu entry was called "Sidebar" up to v1.0.7.
Type: files; Name: "{autoprograms}\Sidebar.lnk"

[Run]
Filename: "{tmp}\MicrosoftEdgeWebView2RuntimeInstallerX64.exe"; Parameters: "/silent /install"; StatusMsg: "Installing Microsoft Edge WebView2 Runtime..."; Flags: waituntilterminated; Check: not WebView2Installed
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

{ ---------- Offline: programs brought along in a "Programs" folder next to the setup ---------- }

{ Searches a folder and its subfolders for the first file matching Mask. }
function FindFile(Dir, Mask: String): String;
var
  Rec: TFindRec;
begin
  Result := '';
  if FindFirst(AddBackslash(Dir) + Mask, Rec) then
  try
    repeat
      if (Rec.Attributes and FILE_ATTRIBUTE_DIRECTORY) = 0 then
      begin
        Result := AddBackslash(Dir) + Rec.Name;
        exit;
      end;
    until not FindNext(Rec);
  finally
    FindClose(Rec);
  end;
  if FindFirst(AddBackslash(Dir) + '*', Rec) then
  try
    repeat
      if ((Rec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0) and (Rec.Name <> '.') and (Rec.Name <> '..') then
      begin
        Result := FindFile(AddBackslash(Dir) + Rec.Name, Mask);
        if Result <> '' then exit;
      end;
    until not FindNext(Rec);
  finally
    FindClose(Rec);
  end;
end;

{ Unpacks a ZIP into a new folder in the setup's temporary folder; returns that folder. }
function Unzip(Zip, Name: String): String;
var
  Code: Integer;
begin
  Result := ExpandConstant('{tmp}\') + Name;
  ForceDirectories(Result);
  Exec('powershell.exe', '-NoProfile -ExecutionPolicy Bypass -Command "Expand-Archive -LiteralPath ''' + Zip + ''' -DestinationPath ''' + Result + ''' -Force"',
       '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

function RtssInstalled: Boolean;
begin
  Result := RegValueExists(HKLM32, 'SOFTWARE\Unwinder\RTSS', 'InstallDir') or RegValueExists(HKLM64, 'SOFTWARE\Unwinder\RTSS', 'InstallDir') or
            FileExists(ExpandConstant('{commonpf32}\RivaTuner Statistics Server\RTSS.exe')) or FileExists(ExpandConstant('{commonpf64}\RivaTuner Statistics Server\RTSS.exe'));
end;

function HiFiCableInstalled: Boolean;
var
  Command: String;
begin
  Result := FindUninstaller(HKLM64, 'Hi-Fi Cable', Command) or FindUninstaller(HKLM32, 'Hi-Fi Cable', Command);
end;

function PawnIOInstalled: Boolean;
begin
  Result := RegKeyExists(HKLM64, 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO') or
            RegKeyExists(HKLM32, 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO');
end;

function WebView2Installed: Boolean;
var
  Version: String;
begin
  Result := (RegQueryStringValue(HKLM32, 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Version) or
             RegQueryStringValue(HKCU, 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Version))
            and (Version <> '') and (Version <> '0.0.0.0');
end;

{ Installs what is in the Programs folder and not yet on this PC. Nothing is downloaded here. }
procedure InstallBroughtPrograms;
var
  Dir, F, Setup, Folder: String;
  Code: Integer;
begin
  Dir := ExpandConstant('{src}\Programs');
  if not DirExists(Dir) then exit;

  if not WebView2Installed then
  begin
    F := FindFile(Dir, 'MicrosoftEdgeWebView2RuntimeInstaller*.exe');
    if F <> '' then
    begin
      WizardForm.StatusLabel.Caption := 'Installing the WebView2 runtime...';
      Exec(F, '/silent /install', '', SW_HIDE, ewWaitUntilTerminated, Code);
    end;
  end;

  if not RtssInstalled then
  begin
    Setup := FindFile(Dir, 'RTSSSetup*.exe');
    if Setup = '' then
    begin
      F := FindFile(Dir, '*RTSSSetup*.zip');
      if F <> '' then Setup := FindFile(Unzip(F, 'rtss'), 'RTSSSetup*.exe');
    end;
    if Setup <> '' then
    begin
      WizardForm.StatusLabel.Caption := 'Installing RivaTuner Statistics Server...';
      Exec(Setup, '/S', '', SW_HIDE, ewWaitUntilTerminated, Code);
    end;
  end;

  { PawnIO: signed driver the overlay (LT MangoHud) reads the CPU temperature with. Optional: only if brought along.
    It stays installed when Sidebar is uninstalled, because other programs (FanControl, LibreHardwareMonitor) use it. }
  if not PawnIOInstalled then
  begin
    Setup := FindFile(Dir, 'PawnIO_setup*.exe');
    if Setup <> '' then
    begin
      WizardForm.StatusLabel.Caption := 'Installing the PawnIO driver (CPU temperature)...';
      Exec(Setup, '-install -silent', '', SW_HIDE, ewWaitUntilTerminated, Code);
    end;
  end;

  if not HiFiCableInstalled then
  begin
    Folder := '';
    F := FindFile(Dir, 'HiFiCableAsioBridgeSetup*.zip');
    if F <> '' then Folder := Unzip(F, 'hificable')
    else if FindFile(Dir, '*Setup*x64*.exe') <> '' then Folder := Dir;
    if Folder <> '' then
    begin
      Setup := FindFile(Folder, '*Setup*x64*.exe');
      if Setup = '' then Setup := FindFile(Folder, '*Setup*.exe');
      if Setup <> '' then
      begin
        WizardForm.StatusLabel.Caption := 'Installing VB-Audio HiFi-Cable (confirm in its window)...';
        { VB-Audio's own setup window: it installs a driver and asks for a restart. }
        Exec(Setup, '', ExtractFileDir(Setup), SW_SHOW, ewWaitUntilTerminated, Code);
      end;
    end;
  end;
end;

function LosslessScalingInstalled: Boolean;
begin
  Result := RegKeyExists(HKLM64, 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 993090') or
            RegKeyExists(HKLM32, 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 993090');
end;

{ One program that is still missing: setup offers to open where it comes from and waits until it is installed
  (or the user goes on without it; Sidebar's setup page offers it again later). }
procedure AskFor(Name, Purpose, Where, Url: String; Kind: Integer);
var
  Code: Integer;
  Found: Boolean;
begin
  if MsgBox(Name + ' is not installed. Sidebar needs it for ' + Purpose + '.' + #13#10#13#10 +
            'Open ' + Where + ' now? Setup waits until it is installed.', mbConfirmation, MB_YESNO) <> IDYES then exit;
  ShellExec('open', Url, '', '', SW_SHOW, ewNoWait, Code);
  repeat
    case Kind of
      0: Found := RtssInstalled;
      1: Found := HiFiCableInstalled;
    else
      Found := LosslessScalingInstalled;
    end;
    if Found then break;
    if MsgBox('Install ' + Name + ' now (' + Where + '). When it is done, press OK.' + #13#10#13#10 +
              'Cancel goes on without it: Sidebar''s setup page offers it again later.',
              mbInformation, MB_OKCANCEL) = IDCANCEL then break;
  until False;
end;

{ After Sidebar is installed: what is still missing is offered one by one, and setup waits for each. }
procedure AskForMissingPrograms;
begin
  if WizardSilent then exit;
  if not RtssInstalled then
    AskFor('RivaTuner Statistics Server (RTSS)', 'the FPS limit and the RTSS overlay', 'its download page at Guru3D',
           'https://www.guru3d.com/download/rtss-rivatuner-statistics-server-download/', 0);
  if not HiFiCableInstalled then
    AskFor('VB-Audio HiFi-Cable', 'surround sound', 'its download page at VB-Audio', 'https://vb-audio.com/Cable/', 1);
  if not LosslessScalingInstalled then
    AskFor('Lossless Scaling', 'Frame Gen and LS1 scaling (bought on Steam)', 'Steam', 'steam://install/993090', 2);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    InstallBroughtPrograms;
    AskForMissingPrograms;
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
