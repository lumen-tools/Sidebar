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
; After uninstalling, Windows offers a restart (Yes / No): programs started while Sidebar's RTSS ran can still
; hold its hooks until then.
UninstallRestartComputer=yes
SetupIconFile=..\src\Sidebar\assets\Sidebar.ico
CloseApplications=no

[Files]
Source: "..\out\Sidebar\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion createallsubdirs
; The panel draws with Microsoft Edge WebView2. Windows 11 has it; elsewhere it is installed from the setup itself.
Source: "..\out\redist\MicrosoftEdgeWebView2RuntimeInstallerX64.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall; Check: not WebView2Installed
; The certificate Sidebar's programs are signed with (made for this build; its private key no longer exists). Trusted,
; Windows grants them uiAccess: the panel and the overlay above full screen games.
Source: "..\out\redist\Sidebar-signing.cer"; DestDir: "{tmp}"; Flags: deleteafterinstall
; Controller drivers (as Handheld Companion): HidHide hides the real controller from games, ViGEmBus gives them a
; virtual one. Installed only where missing; Sidebar removes them again when uninstalled only if it installed them.
Source: "..\out\redist\HidHide-Setup.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall; Check: not DriverInstalled('HidHide')
; A Windows Installer transform for HidHide 1.5.230: its setup runs HidHide's updater, which often cannot register itself
; there, shows "Failed to register in autostart" and waits for a click, silent or not; ended from outside, HidHide is
; rolled back. With it the updater runs with --silent (installing and uninstalling), and its failure does not count.
Source: "hidhide-silent.mst"; DestDir: "{tmp}"; Flags: deleteafterinstall; Check: not DriverInstalled('HidHide')
Source: "..\out\redist\ViGEmBus-Setup.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall; Check: not DriverInstalled('ViGEmBus')

; The font of the RTSS overlays (MangoHud look): Unispace Bold, CC0. Stays installed (other programs may use it).
Source: "..\out\Sidebar\engines\rtss-overlays\font\Unispace Bd.otf"; DestDir: "{autofonts}"; FontInstall: "Unispace Bold (OpenType)"; Flags: onlyifdoesntexist uninsneveruninstall fontisnttruetype

[Icons]
; Start menu entry "Open Sidebar": found by Windows search, can be pinned to Start or the taskbar. It opens the panel
; of the running Sidebar, or starts Sidebar and opens it (no UAC prompt when "Start with Windows" is on).
Name: "{autoprograms}\Open Sidebar"; Filename: "{app}\SidebarStart.exe"; Parameters: "--open"; Comment: "Opens the Sidebar panel"; IconFilename: "{app}\Sidebar.exe"

[InstallDelete]
; The Start menu entry was called "Sidebar" up to v1.0.7.
Type: files; Name: "{autoprograms}\Sidebar.lnk"

[Run]
Filename: "{tmp}\MicrosoftEdgeWebView2RuntimeInstallerX64.exe"; Parameters: "/silent /install"; StatusMsg: "Installing Microsoft Edge WebView2 Runtime..."; Flags: waituntilterminated; Check: not WebView2Installed
; --install switches on "Start with Windows" (a scheduled task, no tray icon) and opens the setup page.
Filename: "{app}\SidebarStart.exe"; Parameters: "--install"; Flags: nowait postinstall skipifsilent runascurrentuser; Description: "Start Sidebar"

[UninstallRun]
; Stops Sidebar and its engines, removes the autostart task, the data folder and the registry keys,
; and gives the Windows default audio device back.
Filename: "{app}\SidebarStart.exe"; Parameters: "--uninstall"; Flags: runhidden waituntilterminated; RunOnceId: "SidebarCleanup"

[Code]
const
  UninstallKey = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall';
  { Remembers which drivers this setup installed (Sidebar's own --uninstall clears its other keys first). }
  SetupKey = 'SOFTWARE\lumen-tools\Sidebar Setup';

var
  RestartNeeded, SidebarStopped: Boolean;

{ Finds an installed program by its exact display name; returns its uninstall key. }
function FindProductKey(RootKey: Integer; Name: String; var Key: String): Boolean;
var
  Names: TArrayOfString;
  I: Integer;
  DisplayName: String;
begin
  Result := False;
  if not RegGetSubkeyNames(RootKey, UninstallKey, Names) then exit;
  for I := 0 to GetArrayLength(Names) - 1 do
    if RegQueryStringValue(RootKey, UninstallKey + '\' + Names[I], 'DisplayName', DisplayName) then
      if Pos(Lowercase(Name), Lowercase(DisplayName)) = 1 then
      begin
        Key := Names[I];
        Result := True;
        exit;
      end;
end;

function DriverName(Service: String): String;
begin
  if Service = 'ViGEmBus' then Result := 'ViGEm Bus Driver' else Result := Service;
end;

{ Installed = its entry in Windows' app list. The driver's service key alone is not enough: after an uninstall it stays
  until the next restart (1.5.1 took such a leftover for an installation and skipped HidHide). }
function DriverInstalled(Service: String): Boolean;
var
  Key: String;
begin
  Result := FindProductKey(HKLM64, DriverName(Service), Key) or FindProductKey(HKLM32, DriverName(Service), Key);
end;

{ Installs a controller driver silently if it is missing and remembers that Sidebar installed it. }
procedure InstallDriver(Service, Setup, Options, Title: String);
var
  Code: Integer;
begin
  if DriverInstalled(Service) or not FileExists(Setup) then exit;
  WizardForm.StatusLabel.Caption := 'Installing ' + Title + '...';
  if Exec(Setup, '/qn /norestart' + Options, '', SW_HIDE, ewWaitUntilTerminated, Code) then
  begin
    if Code = 3010 then RestartNeeded := True;
    if DriverInstalled(Service) then
    begin
      RegWriteDWordValue(HKLM64, SetupKey, Service, 1);
      RestartNeeded := True; { the filter driver works after a restart }
    end;
  end;
end;

function InstalledBySidebar(Service: String): Boolean;
var
  Flag: Cardinal;
begin
  Result := RegQueryDWordValue(HKLM64, SetupKey, Service, Flag) and (Flag = 1);
end;

function NeedRestart(): Boolean;
begin
  Result := RestartNeeded;
end;

{ Sidebar gives back what it changed when it ends (RTSS, HWiNFO, sound), which can take several seconds: waited for, so
  its files are free and the new one does not meet the old. After 20 seconds it is ended. }
procedure WaitForSidebar;
var
  Code: Integer;
  Script: String;
begin
  Script := '$p = @(Get-Process Sidebar,SidebarStart -ErrorAction SilentlyContinue | Where-Object { $_.Path -like ''' + ExpandConstant('{app}') + '\*'' }); ' +
            'if ($p) { $p | Wait-Process -Timeout 20 -ErrorAction SilentlyContinue; $p | Where-Object { -not $_.HasExited } | Stop-Process -Force -ErrorAction SilentlyContinue }';
  if not Exec('powershell.exe', '-NoProfile -ExecutionPolicy Bypass -Command "' + Script + '"', '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Sleep(8000);
  Sleep(500);
end;

{ An update replaces the files of a running Sidebar: stop it first. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  { Versions before 1.2 have no SidebarStart.exe. }
  if FileExists(ExpandConstant('{app}\SidebarStart.exe')) then
  begin
    { --update: the controller stays hidden meanwhile, or a running Steam would take it (older versions ignore it). }
    Exec(ExpandConstant('{app}\SidebarStart.exe'), '--quit --update', '', SW_HIDE, ewWaitUntilTerminated, Code);
    SidebarStopped := True;
    WaitForSidebar;
  end
  else if FileExists(ExpandConstant('{app}\Sidebar.exe')) then
  begin
    Exec(ExpandConstant('{app}\Sidebar.exe'), '--quit', '', SW_HIDE, ewWaitUntilTerminated, Code);
    WaitForSidebar;
  end;
  Result := '';
end;

{ At the end in any case, also when cancelled: if no Sidebar runs then, the controller is shown again. }
procedure DeinitializeSetup();
var
  Code: Integer;
begin
  if SidebarStopped and FileExists(ExpandConstant('{app}\SidebarStart.exe')) then
    Exec(ExpandConstant('{app}\SidebarStart.exe'), '--release-controllers', '', SW_HIDE, ewNoWait, Code);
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

const
  CertSubject = 'CN=Sidebar local signing (lumen-tools)';

{ Replaces the trusted Sidebar certificate (an earlier version's goes) - or only removes it (uninstall). }
procedure SetSigningCertificate(Install: Boolean);
var
  Script, Cer: String;
  Code: Integer;
begin
  Cer := ExpandConstant('{tmp}\Sidebar-signing.cer');
  Script := 'Get-ChildItem Cert:\LocalMachine\Root,Cert:\LocalMachine\TrustedPublisher | Where-Object { $_.Subject -eq ''' + CertSubject + ''' } | Remove-Item -ErrorAction SilentlyContinue';
  if Install then
    Script := Script + '; Import-Certificate -FilePath ''' + Cer + ''' -CertStoreLocation Cert:\LocalMachine\Root | Out-Null' +
                       '; Import-Certificate -FilePath ''' + Cer + ''' -CertStoreLocation Cert:\LocalMachine\TrustedPublisher | Out-Null';
  Exec('powershell.exe', '-NoProfile -ExecutionPolicy Bypass -Command "' + Script + '"', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    SetSigningCertificate(True);
    InstallDriver('ViGEmBus', ExpandConstant('{tmp}\ViGEmBus-Setup.exe'), '', 'ViGEmBus (virtual controller)');
    { TRANSFORMSSECURE: Windows keeps the transform and uses it for uninstalling, too. }
    InstallDriver('HidHide', ExpandConstant('{tmp}\HidHide-Setup.exe'), ExpandConstant(' TRANSFORMS="{tmp}\hidhide-silent.mst" TRANSFORMSSECURE=1'),
      'HidHide (hides the controller from games)');
    { HidHide's setup puts a shortcut to its configuration app on the desktop: not wanted, removed again. }
    if InstalledBySidebar('HidHide') then
    begin
      DelTree(ExpandConstant('{commondesktop}\HidHide*.lnk'), False, True, False);
      DelTree(ExpandConstant('{userdesktop}\HidHide*.lnk'), False, True, False);
    end;
    InstallBroughtPrograms;
    { Missing programs: Sidebar's setup page lists them after the installation (with links), not the installer. }
  end;
end;

function Ask(Text: String): Boolean;
begin
  Result := MsgBox(Text, mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
end;

{ Runs a command line (quoted or not) hidden and waits. }
procedure RunCommand(Command: String);
var
  Exe, Params: String;
  P, Code: Integer;
begin
  Command := Trim(Command);
  if Copy(Command, 1, 1) = '"' then
  begin
    Delete(Command, 1, 1);
    P := Pos('"', Command);
    Exe := Copy(Command, 1, P - 1);
    Params := Trim(Copy(Command, P + 1, Length(Command)));
  end
  else
  begin
    P := Pos(' ', Command);
    if P = 0 then P := Length(Command) + 1;
    Exe := Copy(Command, 1, P - 1);
    Params := Trim(Copy(Command, P + 1, Length(Command)));
  end;
  Exec(Exe, Params, '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

{ Removes a driver silently, but only one this setup installed (an installation of the user's own stays). }
procedure UninstallDriver(Service, Name: String);
var
  Flag: Cardinal;
  Root: Integer;
  Key, Command: String;
  Code: Integer;
begin
  if not RegQueryDWordValue(HKLM64, SetupKey, Service, Flag) or (Flag <> 1) then exit;
  Root := HKLM64;
  if not FindProductKey(Root, Name, Key) then
  begin
    Root := HKLM32;
    if not FindProductKey(Root, Name, Key) then exit;
  end;
  { Installed by an earlier version, without hidhide-silent.mst: HidHide's updater can show a window and wait for a click
    here, too. It is ended then; for uninstalling, its result does not count. }
  if Service = 'HidHide' then
    Exec('powershell.exe', '-NoProfile -ExecutionPolicy Bypass -Command "$end = (Get-Date).AddMinutes(2); while ((Get-Date) -lt $end) { Start-Sleep 1; ' +
      'Get-CimInstance Win32_Process -Filter ''Name = \"nefarius_HidHide_Updater.exe\"'' | Where-Object { $_.CommandLine -match ''--uninstall'' -and $_.CreationDate -lt (Get-Date).AddSeconds(-6) } | ' +
      'ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue } }"', '', SW_HIDE, ewNoWait, Code);
  if (Copy(Key, 1, 1) = '{') and (Length(Key) = 38) then
    Exec('msiexec.exe', '/x ' + Key + ' /qn /norestart', '', SW_HIDE, ewWaitUntilTerminated, Code)
  else if RegQueryStringValue(Root, UninstallKey + '\' + Key, 'QuietUninstallString', Command) then
    RunCommand(Command)
  else if RegQueryStringValue(Root, UninstallKey + '\' + Key, 'UninstallString', Command) then
    RunCommand(Command + ' /qn /norestart');
end;


var
  RemovedHidHide, RemovedViGEmBus: Boolean;

{ Your settings (per-game profiles, sound, setup) stay unless you say to delete them, so a new version or a
  reinstall starts with them. Kept: Sidebar's --uninstall leaves them in its data folder (marker file). }
{ Settings stay unless the box is ticked on purpose (it starts unticked). The box is a page of the normal uninstall
  window, shown before anything is removed (the well-known way to add a page to Inno Setup's uninstaller). A silent
  uninstall keeps the settings. Kept: Sidebar's --uninstall leaves them in its data folder (marker file). }
var
  DeleteSettingsBox: TNewCheckBox;

procedure KeepSettings(Keep: Boolean);
begin
  if Keep then
  begin
    ForceDirectories(ExpandConstant('{localappdata}\Sidebar'));
    SaveStringToFile(ExpandConstant('{localappdata}\Sidebar\keep-settings'), 'keep', False);
  end
  else
    DeleteFile(ExpandConstant('{localappdata}\Sidebar\keep-settings'));
end;

function InitializeUninstall(): Boolean;
begin
  Result := True;
  KeepSettings(True);
end;

procedure InitializeUninstallProgressForm();
var
  Page: TNewNotebookPage;
  Text: TNewStaticText;
  UninstallButton: TNewButton;
  PageName, PageDescription: String;
  CancelEnabled: Boolean;
  CancelResult: Integer;
begin
  if UninstallSilent then exit;
  PageName := UninstallProgressForm.PageNameLabel.Caption;
  PageDescription := UninstallProgressForm.PageDescriptionLabel.Caption;

  Page := TNewNotebookPage.Create(UninstallProgressForm);
  Page.Notebook := UninstallProgressForm.InnerNotebook;
  Page.Parent := UninstallProgressForm.InnerNotebook;
  Page.Align := alClient;

  Text := TNewStaticText.Create(UninstallProgressForm);
  Text.Parent := Page;
  Text.Top := UninstallProgressForm.StatusLabel.Top;
  Text.Left := UninstallProgressForm.StatusLabel.Left;
  Text.Width := UninstallProgressForm.StatusLabel.Width;
  Text.AutoSize := False;
  Text.Height := ScaleY(64);
  Text.WordWrap := True;
  Text.Caption := 'Your Sidebar settings (per-game profiles, Lossless Scaling, shader, overlay, sound and the setup) are kept, ' +
                  'so a new version or a reinstall starts with them. Shader profiles in Documents\Sidebar always stay.';

  DeleteSettingsBox := TNewCheckBox.Create(UninstallProgressForm);
  DeleteSettingsBox.Parent := Page;
  DeleteSettingsBox.Top := Text.Top + Text.Height + ScaleY(8);
  DeleteSettingsBox.Left := Text.Left;
  DeleteSettingsBox.Width := Text.Width;
  DeleteSettingsBox.Height := ScaleY(20);
  DeleteSettingsBox.Caption := 'Also delete my Sidebar settings';
  DeleteSettingsBox.Checked := False;

  UninstallProgressForm.InnerNotebook.ActivePage := Page;
  UninstallProgressForm.PageNameLabel.Caption := 'Your settings';
  UninstallProgressForm.PageDescriptionLabel.Caption := 'Choose whether Sidebar''s settings are kept.';

  UninstallButton := TNewButton.Create(UninstallProgressForm);
  UninstallButton.Parent := UninstallProgressForm;
  UninstallButton.Left := UninstallProgressForm.CancelButton.Left - UninstallProgressForm.CancelButton.Width - ScaleX(10);
  UninstallButton.Top := UninstallProgressForm.CancelButton.Top;
  UninstallButton.Width := UninstallProgressForm.CancelButton.Width;
  UninstallButton.Height := UninstallProgressForm.CancelButton.Height;
  UninstallButton.Caption := 'Uninstall';
  UninstallButton.ModalResult := mrOk;
  UninstallButton.Default := True;

  CancelEnabled := UninstallProgressForm.CancelButton.Enabled;
  CancelResult := UninstallProgressForm.CancelButton.ModalResult;
  UninstallProgressForm.CancelButton.Enabled := True;
  UninstallProgressForm.CancelButton.ModalResult := mrCancel;

  if UninstallProgressForm.ShowModal = mrCancel then Abort;

  KeepSettings(not DeleteSettingsBox.Checked);

  UninstallProgressForm.CancelButton.Enabled := CancelEnabled;
  UninstallProgressForm.CancelButton.ModalResult := CancelResult;
  UninstallProgressForm.PageNameLabel.Caption := PageName;
  UninstallProgressForm.PageDescriptionLabel.Caption := PageDescription;
  UninstallProgressForm.InnerNotebook.ActivePage := UninstallProgressForm.InstallingPage;
  UninstallButton.Visible := False;
end;

{ The real controllers are visible again after the uninstall whatever happened to Sidebar itself: the file with what it had
  hidden is still there only if Sidebar could not do it, then HidHide's own tool does it. }
procedure ShowControllers;
var
  Lines: TArrayOfString;
  ListFile, Tool: String;
  I, Code: Integer;
begin
  ListFile := ExpandConstant('{localappdata}\Sidebar\controller-hidden.txt');
  Tool := ExpandConstant('{commonpf64}\Nefarius Software Solutions\HidHide\x64\HidHideCLI.exe');
  if not FileExists(ListFile) or not FileExists(Tool) then exit;
  if LoadStringsFromFile(ListFile, Lines) then
    for I := 0 to GetArrayLength(Lines) - 1 do
      if Lines[I] = 'deactivate' then
        Exec(Tool, '--cloak-off', '', SW_HIDE, ewWaitUntilTerminated, Code)
      else if (Lines[I] <> '') and (Pos('app:', Lines[I]) <> 1) then
        Exec(Tool, '--dev-unhide "' + Lines[I] + '"', '', SW_HIDE, ewWaitUntilTerminated, Code);
  DeleteFile(ListFile);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Command, List: String;
  Drivers: TArrayOfString;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    SetSigningCertificate(False);
    { Sidebar's --uninstall (run before) has already taken its entries out of HidHide. If it could not: done here. }
    ShowControllers;
    RemovedHidHide := InstalledBySidebar('HidHide');
    RemovedViGEmBus := InstalledBySidebar('ViGEmBus');
    UninstallDriver('HidHide', 'HidHide');
    UninstallDriver('ViGEmBus', 'ViGEm Bus Driver');
    RegDeleteKeyIncludingSubkeys(HKLM64, SetupKey);
  end;
  if (CurUninstallStep <> usPostUninstall) or UninstallSilent then exit;

  { The programs Sidebar used are the user's own installations: Sidebar leaves them alone and only lists the ones that are
    still installed, so they can be removed by hand if nothing else needs them. }
  List := '';
  if RegValueExists(HKLM32, 'SOFTWARE\Unwinder\RTSS', 'InstallDir') or RegValueExists(HKLM64, 'SOFTWARE\Unwinder\RTSS', 'InstallDir') then
    List := List + '  - RivaTuner Statistics Server (RTSS)' + #13#10;
  if FindUninstaller(HKLM64, 'Hi-Fi Cable', Command) or FindUninstaller(HKLM32, 'Hi-Fi Cable', Command) then
    List := List + '  - VB-Audio HiFi-Cable' + #13#10;
  if RegKeyExists(HKLM64, UninstallKey + '\Steam App 993090') or RegKeyExists(HKLM32, UninstallKey + '\Steam App 993090') then
    List := List + '  - Lossless Scaling (in Steam; it stays in your library)' + #13#10;
  if FindUninstaller(HKLM64, 'HWiNFO', Command) or FindUninstaller(HKLM32, 'HWiNFO', Command) then
    List := List + '  - HWiNFO' + #13#10;
  if DriverInstalled('HidHide') and not RemovedHidHide then
    List := List + '  - HidHide' + #13#10;
  if DriverInstalled('ViGEmBus') and not RemovedViGEmBus then
    List := List + '  - ViGEmBus' + #13#10;
  if RegKeyExists(HKLM64, UninstallKey + '\PawnIO') or RegKeyExists(HKLM32, UninstallKey + '\PawnIO') then
    List := List + '  - PawnIO' + #13#10;
  { ASIO drivers (for surround on speakers): the sound card's own or one installed for it, e.g. ASIO4ALL. }
  if RegGetSubkeyNames(HKLM64, 'SOFTWARE\ASIO', Drivers) and (GetArrayLength(Drivers) > 0) then
    List := List + '  - Your ASIO driver' + #13#10;
  if List <> '' then
    MsgBox('Sidebar is removed.' + #13#10#13#10 +
           'Sidebar used these programs, which are still installed:' + #13#10#13#10 + List + #13#10 +
           'If nothing else needs them, you can uninstall them in Windows Settings > Apps.', mbInformation, MB_OK);
end;
