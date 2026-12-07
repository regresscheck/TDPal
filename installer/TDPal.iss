; TDPal installer (Inno Setup 6). Build with installer\build-installer.ps1, which builds the app first
; and passes the version from VERSION (or the release tag).
;
; - Per-machine install to Program Files; the fixed AppId makes a newer setup upgrade the installed copy in place.
; - Before files are replaced, the running TDPal is asked to exit normally ("TDPal.exe --exit"), so fans
;   the FPS cap and CPU boost are put back; Restart Manager closes it only if that did not work.
; - "Start with Windows" is a logon task with highest privileges (TDPal needs administrator rights for fan
;   control), so it starts at sign-in without a UAC prompt. The app creates and removes the task itself.
; - Uninstall runs "TDPal.exe --cleanup" (exit, remove the task, turn back on what "Disable PredatorSense" turned
;   off: Acer's two services and PredatorSense's sign-in task; reset fans, the FPS cap and CPU boost) and offers to
;   delete the settings folder.
; - Setup refuses to run on PCs other than the Acer Predator Atlas 8.

#define AppName "TDPal"
#define AppExe "TDPal.exe"
#ifndef AppVersion
  #define AppVersion GetVersionNumbersString(AddBackslash(SourcePath) + "..\bin\TDPal.exe")
#endif

[Setup]
AppId={{8ADE8740-48E4-4B8D-ADAB-A2FB658046D1}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=regresscheck
AppPublisherURL=https://github.com/regresscheck/TDPal
AppSupportURL=https://github.com/regresscheck/TDPal/issues
AppUpdatesURL=https://github.com/regresscheck/TDPal/releases
AppCopyright=Copyright (C) 2026 regresscheck
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
OutputDir=Output
OutputBaseFilename=TDPal-{#AppVersion}-setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\src\TDPal.ico
; Shown before installing: what TDPal changes on the PC.
InfoBeforeFile=before-install.txt
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExe}
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#AppName}
CloseApplications=yes
RestartApplications=no
SetupLogging=yes

[Tasks]
Name: "autostart"; Description: "Start TDPal when I sign in (no administrator prompt)"
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[Files]
Source: "..\bin\{#AppExe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion
Source: "..\README.md"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Parameters: "--startup on"; StatusMsg: "Setting up start at sign-in..."; Flags: runhidden waituntilterminated; Tasks: autostart
Filename: "{app}\{#AppExe}"; Parameters: "--startup off"; Flags: runhidden waituntilterminated; Tasks: not autostart
; Start through the logon task when there is one: it runs as the signed-in user with highest privileges.
Filename: "{sys}\schtasks.exe"; Parameters: "/Run /TN TDPal"; Description: "Start TDPal now"; Flags: postinstall nowait runhidden; Tasks: autostart
Filename: "{app}\{#AppExe}"; Description: "Start TDPal now"; Flags: postinstall nowait; Tasks: not autostart

[UninstallRun]
Filename: "{app}\{#AppExe}"; Parameters: "--cleanup"; Flags: runhidden waituntilterminated; RunOnceId: "TDPalCleanup"

[Code]
function VarText(const V: Variant): String;
begin
  Result := '';
  if not (VarIsNull(V) or VarIsEmpty(V)) then
    Result := V;
end;

{ 1 = Acer Predator Atlas 8, 0 = another PC, -1 = could not tell (setup then continues; the app checks again). }
function DeviceCheck(var Desc: String): Integer;
var
  Locator, Service, Items, Item: Variant;
  Man, Model, Family: String;
begin
  Result := -1;
  Desc := 'PC of unknown model';
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Service := Locator.ConnectServer('.', 'root\CIMV2');
    Items := Service.ExecQuery('SELECT Manufacturer, Model, SystemFamily FROM Win32_ComputerSystem');
    if Items.Count > 0 then
    begin
      Item := Items.ItemIndex(0);
      Man := VarText(Item.Manufacturer);
      Model := VarText(Item.Model);
      Family := VarText(Item.SystemFamily);
      if Trim(Man + ' ' + Model) <> '' then
        Desc := Trim(Man + ' ' + Model);
      if (Pos('ACER', Uppercase(Man)) > 0) and
         ((Pos('ATLAS 8', Uppercase(Family)) > 0) or (Pos('PA08', Uppercase(Model)) > 0)) then
        Result := 1
      else
        Result := 0;
    end;
  except
    Result := -1;
  end;
end;

function InitializeSetup(): Boolean;
var
  Desc: String;
begin
  Result := True;
  if DeviceCheck(Desc) = 0 then
  begin
    SuppressibleMsgBox('TDPal is made only for the Acer Predator Atlas 8, and this PC is a ' + Desc + '.' + #13#10#13#10 +
      'It writes to that device''s embedded controller and fan settings, so it cannot be installed here.',
      mbCriticalError, MB_OK, IDOK);
    Result := False;
  end;
end;

{ Upgrade: let the running copy exit normally before its files are replaced. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Exe: String;
  Code: Integer;
begin
  Result := '';
  Exe := ExpandConstant('{app}\{#AppExe}');
  if FileExists(Exe) then
    Exec(Exe, '--exit', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Dir: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    Dir := ExpandConstant('{localappdata}\TDPal');
    if DirExists(Dir) and
       (SuppressibleMsgBox('Also delete your TDPal settings and log?' + #13#10#13#10 + Dir,
         mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES) then
      DelTree(Dir, True, True, True);
  end;
end;
