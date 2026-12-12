; SysLense-Setup.exe (Inno Setup). Built by package.ps1, which passes Version, NumericVersion, Stage and Output.
; Setup copies the files; syslense-agent.exe does the rest (stop-all, install-all, uninstall-all).

[Setup]
AppId={{6D0E1B5C-8C53-4E0B-9C55-2C0E6A7B4F11}
AppName=SysLense
AppVersion={#Version}
AppVerName=SysLense {#Version}
VersionInfoVersion={#NumericVersion}
AppPublisher=SysLense contributors
AppPublisherURL=https://github.com/panchalvimaldev/syslense
DefaultDirName={autopf}\SysLense
; Fixed: the services run as LocalSystem, so their files must be where only administrators can write.
DisableDirPage=yes
DisableProgramGroupPage=yes
UsePreviousAppDir=no
LicenseFile={#Stage}\LICENSE
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.14393
CloseApplications=no
SetupLogging=yes
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
OutputDir={#Output}
OutputBaseFilename=SysLense-Setup-{#Version}
UninstallDisplayName=SysLense

[Messages]
WelcomeLabel2=This installs [name/ver] on this server.%n%nSysLense collects performance data in the background and shows what slows the server down. It only reads: it never changes IIS, SQL Server or Windows settings, and it sends nothing to the internet.%n%nNo restart is needed.

[InstallDelete]
Type: filesandordirs; Name: "{app}\Agent"
Type: filesandordirs; Name: "{app}\App"

[Files]
Source: "{#Stage}\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion

[Icons]
; install-all writes SysLense.url, with the port the web page really uses.
Name: "{autoprograms}\SysLense"; Filename: "{app}\SysLense.url"

[Run]
Filename: "{app}\SysLense.url"; Description: "Open SysLense in the browser"; Flags: postinstall shellexec nowait skipifsilent; Check: Succeeded

[UninstallDelete]
Type: filesandordirs; Name: "{app}\Agent"
Type: filesandordirs; Name: "{app}\App"
Type: files; Name: "{app}\SysLense.url"
Type: dirifempty; Name: "{app}"

[Code]
var
  Failed: Boolean;
  KeepData: Boolean;

function Succeeded: Boolean;
begin
  Result := not Failed;
end;

{ Runs syslense-agent.exe; Text is what it printed. }
function RunAgent(Params: String; var Text: String): Boolean;
var
  Code, I: Integer;
  Output: TExecOutput;
begin
  Text := '';
  Result := ExecAndCaptureOutput(ExpandConstant('{app}\Agent\syslense-agent.exe'), Params, '', SW_HIDE, ewWaitUntilTerminated, Code, Output);
  if not Result then
    Text := SysErrorMessage(Code)
  else
  begin
    for I := 0 to GetArrayLength(Output.StdOut) - 1 do
      Text := Text + Output.StdOut[I] + #13#10;
    for I := 0 to GetArrayLength(Output.StdErr) - 1 do
      Text := Text + Output.StdErr[I] + #13#10;
    Result := Code = 0;
  end;
  Log('syslense-agent ' + Params + #13#10 + Text);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Text: String;
begin
  Result := '';
  if FileExists(ExpandConstant('{app}\Agent\syslense-agent.exe')) then
    if not RunAgent('stop-all', Text) then
      Result := 'The installed SysLense could not be stopped.' + #13#10 + Text;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Text: String;
begin
  if CurStep = ssPostInstall then
  begin
    WizardForm.StatusLabel.Caption := 'Starting the SysLense services...';
    if not RunAgent('install-all', Text) then
    begin
      Failed := True;
      SuppressibleMsgBox('The files are installed, but SysLense did not start.' + #13#10#13#10 + Text, mbError, MB_OK, IDOK);
    end;
  end;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpFinished) and Failed then
    WizardForm.FinishedLabel.Caption := 'SysLense is installed but not running. Solve the problem shown before, then run Setup again.'
  else if CurPageID = wpFinished then
    WizardForm.FinishedLabel.Caption := 'SysLense is installed and is collecting data.' + #13#10#13#10
      + 'Sign in to its page with a Windows administrator account. The browser warns about the certificate, because SysLense made it itself.' + #13#10#13#10
      + 'If this server runs SQL Server: open Settings in SysLense and follow the steps under "SQL Server".';
end;

function GetCustomSetupExitCode: Integer;
begin
  if Failed then Result := 1 else Result := 0;
end;

function InitializeUninstall: Boolean;
var
  I: Integer;
begin
  Result := True;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), '/KEEPDATA') = 0 then
      KeepData := True;
  if not UninstallSilent and not KeepData then
    case MsgBox('Delete the collected data, reports and settings too?' + #13#10#13#10
        + 'Yes: remove everything.' + #13#10 + 'No: remove the program and keep the data.', mbConfirmation, MB_YESNOCANCEL or MB_DEFBUTTON2) of
      IDNO: KeepData := True;
      IDCANCEL: Result := False;
    end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Params, Text: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    Params := 'uninstall-all --yes';
    if KeepData then
      Params := 'uninstall-all --keep-data';
    if FileExists(ExpandConstant('{app}\Agent\syslense-agent.exe')) and not RunAgent(Params, Text) then
      RaiseException('SysLense could not be removed.' + #13#10 + Text);
  end;
end;
