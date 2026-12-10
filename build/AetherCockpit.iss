#define AppVersion "0.9.0-beta.1"
#define AppFileVersion "0.9.0.1"
#ifndef PublishDir
#define PublishDir "..\dist\AetherCockpit-0.9.0-beta.1-win-x64"
#endif
#ifndef OutputDir
#define OutputDir "..\dist"
#endif
#ifndef SetupOutputBaseFilename
#define SetupOutputBaseFilename "AETHER-{#AppVersion}-Setup-win-x64"
#endif

#ifdef SetupUninstallValidation
#ifndef SetupValidation
#error SetupUninstallValidation requires the isolated SetupValidation installer.
#endif
#endif

#ifdef SetupTaskRegistrationValidation
#ifndef SetupValidation
#error SetupTaskRegistrationValidation requires the isolated SetupValidation installer.
#endif
#endif

#ifdef SetupLifecycleValidation
#ifndef SetupValidation
#error SetupLifecycleValidation requires the isolated SetupValidation installer.
#endif
#endif

#ifdef SetupHardwareAssessmentValidation
#ifndef SetupValidation
#error SetupHardwareAssessmentValidation requires the isolated SetupValidation installer.
#endif
#define HardwareAssessmentAvailable
#endif
#ifndef SetupValidation
#define HardwareAssessmentAvailable
#endif

[Setup]
#ifdef SetupValidation
#ifdef SetupUninstallValidation
AppId=AetherUninstallValidation
#else
AppId=AetherSetupValidation
#endif
UsePreviousAppDir=no
UsePreviousTasks=no
#else
AppId={{7B0C30A1-7DB4-45B7-A872-F94664465F40}
UsePreviousAppDir=yes
UsePreviousTasks=yes
#endif
AppName=AETHER System Control
AppVersion={#AppVersion}
AppVerName=AETHER System Control {#AppVersion}
AppPublisher=Olaf Weins
AppCopyright=Copyright (c) 2026 Olaf Weins
AppPublisherURL=https://github.com/oa7779/AetherCockpit
#ifdef SetupValidation
DefaultDirName={tmp}\AetherSetupValidation
#ifndef SetupUninstallValidation
Uninstallable=no
#endif
#else
DefaultDirName={autopf}\AETHER System Control
#endif
DefaultGroupName=AETHER
DisableProgramGroupPage=yes
DisableWelcomePage=no
CloseApplications=yes
RestartApplications=no
#ifdef SetupValidation
#ifdef SetupTaskRegistrationValidation
PrivilegesRequired=admin
#else
PrivilegesRequired=lowest
#endif
#else
PrivilegesRequired=admin
#endif
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
#ifdef SetupValidation
OutputBaseFilename=AetherSetupValidation
#else
OutputBaseFilename={#SetupOutputBaseFilename}
#endif
SetupIconFile=..\src\SystemCockpit\Assets\aether.ico
UninstallDisplayIcon={app}\SystemCockpit.exe
VersionInfoVersion={#AppFileVersion}
VersionInfoProductVersion={#AppFileVersion}
WizardStyle=modern dynamic
WizardBackColor=#0B0817
WizardBackColorDynamicDark=#090717
WizardImageFile=aether-installer-welcome.bmp
WizardSmallImageFile=aether-installer-small.bmp
WizardImageFileDynamicDark=aether-installer-welcome.bmp
WizardSmallImageFileDynamicDark=aether-installer-small.bmp
Compression=lzma2/ultra64
SolidCompression=yes

[Languages]
Name: "german"; MessagesFile: "compiler:Languages\German.isl"

[Tasks]
Name: "desktopicon"; Description: "Desktop-Verknüpfung erstellen"; GroupDescription: "Zusätzliche Verknüpfungen:"; Flags: unchecked
Name: "autostart"; Description: "xBar-Module und Tray bei Anmeldung starten (Aufgabe mit erhöhten Rechten für dieses Administratorkonto)"; GroupDescription: "Autostart:"
Name: "screensaver"; Description: "AETHER Mainboard-Bildschirmschoner (.scr) mitinstallieren (nicht automatisch aktivieren)"; GroupDescription: "Optional:"; Flags: unchecked
Name: "managedclient"; Description: "Optionalen Zentralverwaltungsdienst bereitstellen (Einrichtung und Freigaben danach separat)"; GroupDescription: "Optional:"; Flags: unchecked
#ifndef SetupValidation
Name: "localai"; Description: "Lokale KI nach Setup prüfen und einrichten, sofern verfügbar"; GroupDescription: "Optional:"
#endif

[Files]
Source: "aether-installer-welcome.bmp"; Flags: dontcopy noencryption
Source: "aether-installer-small.bmp"; Flags: dontcopy noencryption
#ifndef SetupValidation
Source: "{#PublishDir}\Aether\program-files-manifest.json"; DestDir: "{tmp}"; DestName: "aether-program-files-manifest.json"; Flags: dontcopy
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "Aether.scr,AetherMainboard.scr,AetherScreensaver.*,ManagedClient\*"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#PublishDir}\ManagedClient\*"; DestDir: "{app}\ManagedClient"; Tasks: managedclient; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "Manage-ClientService.ps1"; Flags: dontcopy
Source: "Invoke-AetherInstallationLifecycle.ps1"; Flags: dontcopy
Source: "{#PublishDir}\Aether.scr"; DestDir: "{app}"; Tasks: screensaver; Flags: ignoreversion
Source: "{#PublishDir}\Aether.scr"; DestDir: "{sys}"; Tasks: screensaver; Flags: ignoreversion
Source: "{#PublishDir}\AetherMainboard.scr"; DestDir: "{app}"; Tasks: screensaver; Flags: ignoreversion
Source: "{#PublishDir}\AetherScreensaver.*"; DestDir: "{app}"; Tasks: screensaver; Flags: ignoreversion
#else
#ifdef SetupHardwareAssessmentValidation
Source: "{#AssessmentPublishDir}\*"; DestDir: "{app}\AetherLocalAiSetup"; Flags: dontcopy noencryption recursesubdirs
#endif
Source: "..\tests\SetupValidation.Code.iss"; DestDir: "{app}"; DestName: "update-probe.txt"; Flags: ignoreversion
Source: "..\tests\SetupValidation.Code.iss"; DestDir: "{app}"; DestName: "screensaver-selection-probe.txt"; Tasks: screensaver; Flags: ignoreversion
#ifdef SetupStartMenuValidation
Source: "..\tests\SetupValidation.Code.iss"; DestDir: "{app}"; DestName: "SystemCockpit.exe"; Flags: ignoreversion
Source: "Repair-AetherStartMenu.ps1"; DestDir: "{app}"; Flags: ignoreversion
#endif
#ifdef SetupUninstallValidation
Source: "Uninstall-Aether.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "aether-install.id"; DestDir: "{app}"; Flags: ignoreversion
#else
Source: "Uninstall-Aether.ps1"; Flags: dontcopy
Source: "Aether-InstallationLifecycle.ps1"; Flags: dontcopy
Source: "Invoke-AetherInstallationLifecycle.ps1"; Flags: dontcopy
#ifdef SetupLifecycleValidation
Source: "{#PublishDir}\Aether\program-files-manifest.json"; DestDir: "{tmp}"; DestName: "aether-program-files-manifest.json"; Flags: dontcopy
#endif
#endif
#endif

[Icons]
#ifndef SetupValidation
Name: "{commonprograms}\AETHER\AETHER System Control"; Filename: "{app}\SystemCockpit.exe"; WorkingDir: "{app}"; IconFilename: "{app}\SystemCockpit.exe"; IconIndex: 0; AppUserModelID: "AETHER.SystemControl"
Name: "{commonprograms}\AETHER\AETHER Lokale KI einrichten"; Filename: "{app}\AetherLocalAiSetup\AetherLocalAiSetup.exe"; WorkingDir: "{app}"; IconFilename: "{app}\AetherLocalAiSetup\AetherLocalAiSetup.exe"; IconIndex: 0
Name: "{commonprograms}\AETHER\AETHER Zentralverwaltung - Clientdienst einrichten"; Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoLogo -NoProfile -ExecutionPolicy Bypass -File ""{app}\Configure-ManagedClient.ps1"""; WorkingDir: "{app}"; Tasks: managedclient
Name: "{autodesktop}\AETHER System Control"; Filename: "{app}\SystemCockpit.exe"; IconFilename: "{app}\SystemCockpit.exe"; IconIndex: 0; Tasks: desktopicon; AppUserModelID: "AETHER.SystemControl"
Name: "{commonprograms}\AETHER\AETHER Bildschirmschoner - Einstellungen"; Filename: "{app}\AetherMainboard.scr"; Parameters: "/c"; WorkingDir: "{app}"; IconFilename: "{app}\AetherMainboard.scr"; IconIndex: 0; Tasks: screensaver
Name: "{commonprograms}\AETHER\AETHER Bildschirmschoner - Datei anzeigen"; Filename: "{win}\explorer.exe"; Parameters: "/select,""{app}\AetherMainboard.scr"""; WorkingDir: "{app}"; Tasks: screensaver
#else
#ifdef SetupStartMenuValidation
Name: "{param:TestProgramsDirectory}\AETHER\AETHER System Control"; Filename: "{app}\SystemCockpit.exe"; WorkingDir: "{app}"; IconFilename: "{app}\SystemCockpit.exe"; IconIndex: 0
#endif
#endif

[Registry]
#ifndef SetupValidation
Root: HKLM64; Subkey: "Software\AetherCockpit"; ValueType: string; ValueName: "InstallPath"; ValueData: "{app}"; Tasks: screensaver; Flags: uninsdeletevalue uninsdeletekeyifempty
#endif

[Run]
#ifndef SetupValidation
Filename: "https://npcap.com/#download"; Description: "Offizielle Npcap-Downloadseite öffnen / separat installieren"; StatusMsg: "Offizielle Npcap-Downloadseite wird geöffnet ..."; Flags: postinstall shellexec skipifsilent unchecked; Check: NpcapDownloadAvailable
Filename: "{app}\AetherLocalAiSetup\AetherLocalAiSetup.exe"; Description: "Lokale KI vor dem ersten AETHER-Start prüfen und einrichten"; Flags: postinstall nowait skipifsilent runascurrentuser; Tasks: localai
Filename: "{app}\SystemCockpit.exe"; Description: "AETHER jetzt starten / EULA beim ersten Start bestätigen"; Flags: postinstall nowait skipifsilent runascurrentuser
#endif

[Code]
var
  DiagramPage, DesktopPage, CapturePage, DesignPage, UpgradePage: TInputOptionWizardPage;
  CaptureAdapter: TNewComboBox;
  AdapterNames: TStringList;
  InstalledPath, InstalledVersion, RecoveryApprovedPath, RollbackPath, RollbackId, RollbackNonce: String;
  ManagedClientWasRunning: Boolean;
  RemoveLocalAiConfiguration, RemoveLocalAiWeights, LocalAiDataRetained: Boolean;
  LifecycleCommitted: Boolean;
  LifecycleRecoveryRestored: Boolean;
  LifecycleRecoveryAlreadyRestored: Boolean;
  LifecycleValidationCompleted: Boolean;
  HardwareAssessmentDone: Boolean;
  LifecycleMutex: THandle;
  NeonProgressImage: TBitmapImage;
  NeonProgressReady: Boolean;
  NeonProgressCaptureCount: Integer;

#ifdef SetupValidation
procedure VerifySetup; forward;
#endif
procedure RunLifecycle(ActionAndParameters: String; CaptureRollbackPath: Boolean); forward;
procedure VerifyUpgradeHealth; forward;

#ifdef HardwareAssessmentAvailable
function RunHardwareAssessment: Boolean;
var
  Executable, Parameters: String;
  Code: Integer;
begin
  Result := HardwareAssessmentDone;
  if Result then Exit;
  try
    ExtractTemporaryFiles('{app}\AetherLocalAiSetup\*');
    Executable := ExpandConstant('{tmp}') + '\{app}\AetherLocalAiSetup\AetherLocalAiSetup.exe';
    if WizardSilent then Parameters := '--hardware-assessment-silent'
    else Parameters := '--hardware-assessment';
    Result := ExecAsOriginalUser(Executable, Parameters, '', SW_SHOWNORMAL, ewWaitUntilTerminated, Code);
    if not Result then
      Log('AETHER HARDWARE ASSESSMENT: helper could not be started, error=' + IntToStr(Code))
    else if Code <> 0 then begin
      Log('AETHER HARDWARE ASSESSMENT: helper did not complete, exit=' + IntToStr(Code));
      Result := False;
    end;
    HardwareAssessmentDone := Result;
    if Result then Log('AETHER HARDWARE ASSESSMENT PASS');
  except
    Log('AETHER HARDWARE ASSESSMENT: ' + GetExceptionMessage);
    Result := False;
  end;
end;
#endif

function SetForegroundWindow(hWnd: HWND): BOOL;
  external 'SetForegroundWindow@user32.dll stdcall';
function CreateMutex(lpMutexAttributes: LongWord; bInitialOwner: BOOL; lpName: String): THandle;
  external 'CreateMutexW@kernel32.dll stdcall';
function WaitForSingleObject(hHandle: THandle; dwMilliseconds: DWORD): DWORD;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function ReleaseMutex(hMutex: THandle): BOOL;
  external 'ReleaseMutex@kernel32.dll stdcall';
function CloseHandle(hObject: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';

function InitializeSetup: Boolean;
var
  WaitResult: DWORD;
  MutexName: String;
begin
#ifdef SetupValidation
  MutexName := 'Local\AETHER-Setup-Validation';
#else
  MutexName := 'Local\AETHER-Program-Lifecycle';
#endif
  LifecycleMutex := CreateMutex(0, False, MutexName);
  if LifecycleMutex = 0 then begin
    SuppressibleMsgBox('Der AETHER-Setup-Lifecycle-Mutex konnte nicht erstellt werden.', mbError, MB_OK, IDOK);
    Result := False;
    Exit;
  end;
  WaitResult := WaitForSingleObject(LifecycleMutex, 0);
  Result := (WaitResult = 0) or (WaitResult = 128);
  if not Result then begin
    CloseHandle(LifecycleMutex);
    LifecycleMutex := 0;
    if WaitResult = 258 then
      SuppressibleMsgBox('Ein anderer AETHER-Setup- oder Rollbackvorgang ist aktiv. Bitte warten und Setup erneut starten.',
        mbError, MB_OK, IDOK)
    else
      SuppressibleMsgBox('Der AETHER-Setup-Lifecycle-Mutex konnte nicht exklusiv erworben werden.', mbError, MB_OK, IDOK);
  end;
end;

function TaskName: String;
begin
#ifdef SetupTaskRegistrationValidation
  Result := ExpandConstant('{param:TestTaskName}');
  if (Copy(Result, 1, 24) <> 'AETHER Setup Regression ') or (Length(Result) <> 56) then
    RaiseException('Invalid isolated test task name.');
#else
  Result := 'AETHER Desktop';
#endif
end;

function BoolJson(Value: Boolean): String;
begin
  if Value then Result := 'true' else Result := 'false';
end;

function PreserveInstalledConfiguration: Boolean;
begin
  Result := (InstalledPath <> '') and UpgradePage.Values[0];
#ifdef SetupValidation
  if ExpandConstant('{param:TestReconfigure|0}') = '1' then Result := False;
#endif
end;

function CleanAetherRequested: Boolean;
begin
  Result := (InstalledPath <> '') and UpgradePage.Values[1];
end;

function AutostartConsentGiven: Boolean;
begin
  // Interaktiv zaehlt nur das Zustimmungs-Kontrollkaestchen. Silent kann die
  // ausdrueckliche Zustimmung nur per Kommandozeile /AutostartConsent=1 erteilen.
  Result := DesktopPage.Values[1];
  if WizardSilent and not Result then
    Result := ExpandConstant('{param:AutostartConsent|0}') = '1';
end;

procedure DetectInstallation;
var
  Key: String;
begin
  InstalledPath := '';
  InstalledVersion := '';
#ifndef SetupValidation
  Key := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7B0C30A1-7DB4-45B7-A872-F94664465F40}_is1';
  if not RegQueryStringValue(HKLM64, Key, 'Inno Setup: App Path', InstalledPath) then
    RegQueryStringValue(HKLM32, Key, 'Inno Setup: App Path', InstalledPath);
  if not RegQueryStringValue(HKLM64, Key, 'DisplayVersion', InstalledVersion) then
    RegQueryStringValue(HKLM32, Key, 'DisplayVersion', InstalledVersion);
  if (InstalledPath <> '') and
    (not FileExists(InstalledPath + '\SystemCockpit.exe') or
     not FileExists(InstalledPath + '\unins000.exe')) then begin
    Log('AETHER: obsolete installation entry without complete installed application: ' + InstalledPath);
    InstalledPath := '';
  end;
#else
  if ExpandConstant('{param:TestUpgrade|0}') = '1' then begin
    InstalledPath := ExpandConstant('{param:TestInstallDirectory}');
    if InstalledPath = '' then InstalledPath := ExpandConstant('{tmp}\AetherSetupValidation');
    InstalledVersion := '0.7.0-beta.55';
    if not ForceDirectories(InstalledPath) or
      not SaveStringToFile(InstalledPath + '\desktop-defaults.json', '{"Id":"existing-profile","Gadgets":false}', False) then
      RaiseException('Cannot create isolated previous-installation fixture.');
    if not SaveStringToFile(InstalledPath + '\update-probe.txt', 'old-version-payload', False) then
      RaiseException('Cannot create isolated previous-version file.');
  end;
#endif
end;

procedure InitializeWizard;
var
  Wmi, Rows, Row: Variant;
  Count: Integer;
begin
  SetForegroundWindow(WizardForm.Handle);
  ExtractTemporaryFile('aether-installer-welcome.bmp');
  ExtractTemporaryFile('aether-installer-small.bmp');
  WizardForm.WizardBitmapImage.Bitmap.LoadFromFile(ExpandConstant('{tmp}\aether-installer-welcome.bmp'));
  WizardForm.WizardBitmapImage2.Bitmap.LoadFromFile(ExpandConstant('{tmp}\aether-installer-welcome.bmp'));
  WizardForm.WizardSmallBitmapImage.Bitmap.LoadFromFile(ExpandConstant('{tmp}\aether-installer-small.bmp'));
  WizardForm.WelcomeLabel1.Caption := 'AETHER 0.9.0 Beta 1';
  WizardForm.WelcomeLabel1.Font.Color := $00E854D4;
  NeonProgressReady := False;
  NeonProgressCaptureCount := 0;
  try
    NeonProgressImage := TBitmapImage.Create(WizardForm);
    NeonProgressImage.Parent := WizardForm.ProgressGauge.Parent;
    NeonProgressImage.SetBounds(WizardForm.ProgressGauge.Left, WizardForm.ProgressGauge.Top,
      WizardForm.ProgressGauge.Width, WizardForm.ProgressGauge.Height);
    NeonProgressImage.Visible := False;
    NeonProgressImage.Bitmap.Width := NeonProgressImage.Width;
    NeonProgressImage.Bitmap.Height := NeonProgressImage.Height;
    NeonProgressReady := (NeonProgressImage.Width > 0) and (NeonProgressImage.Height > 0);
  except
    NeonProgressReady := False;
    Log('AETHER INSTALLER PROGRESS custom initialization failed; native gauge retained.');
  end;
  WizardForm.ProgressGauge.Visible := not NeonProgressReady;
  if (InstalledPath = '') then
    WizardForm.WelcomeLabel2.Caption :=
      'Windows System Cockpit' + #13#10#13#10 +
      'Dieses Setup installiert das AETHER-Cockpit mit Portable-Komponenten, ' +
      'optionaler zentraler Verwaltung und dem vorhandenen Local AI Setup-Assistenten.' + #13#10#13#10 +
      'Modellgewichte werden nicht mitgeliefert. AETHER bleibt ohne lokale KI vollständig nutzbar.';
  DetectInstallation;
  UpgradePage := CreateInputOptionPage(wpWelcome, 'Vorhandene AETHER-Installation',
    'Vorhandene AETHER-Installation prüfen',
    'Genau einen Weg auswählen. Unbekannte oder fremde Daten werden bei Update und sauberer Neuinstallation nicht gelöscht. ' +
    'AETHER vorher im Infobereich vollständig beenden.', True, False);
  UpgradePage.Add('AETHER aktualisieren (empfohlen: Einstellungen, Guardian-Daten, geprüfter Phi-Store und Benutzer-Ollama beibehalten)');
  UpgradePage.Add('AETHER sauber neu installieren (nur AETHER-eigene Konfiguration, Guardian-Daten und nachweislich AETHER-verwaltete Local-AI-Daten neu aufbauen; fremde Ollama-Daten bleiben erhalten)');
#ifdef SetupValidation
  UpgradePage.Values[0] := True;
  UpgradePage.Values[1] := ExpandConstant('{param:TestLifecycleMode|0}') = '1';
#else
  UpgradePage.Values[0] := True;
#endif
  if InstalledPath <> '' then begin
    WizardForm.DirEdit.Text := InstalledPath;
    UpgradePage.SubCaptionLabel.Caption := 'Update: ' + InstalledVersion + ' -> {#AppVersion}';
    UpgradePage.Caption := 'Vorhandene Installation: ' + InstalledPath;
    WizardForm.WelcomeLabel2.Caption := 'AETHER ' + InstalledVersion + ' ist installiert in:' + #13#10 +
      InstalledPath + #13#10#13#10 + 'Dieses Setup aktualisiert auf {#AppVersion}, ohne vorherige Deinstallation. ' +
      'Ihre Einstellungen, Protokolle und Aufzeichnungen bleiben erhalten.';
  end;

  DiagramPage := CreateInputOptionPage(wpSelectTasks, 'Desktop-Parameter',
    'Welche Diagramme sollen angezeigt werden?',     'Später in AETHER unter Einstellungen änderbar.', False, False);
  DiagramPage.Add('CPU'); DiagramPage.Add('RAM'); DiagramPage.Add('GPU');
  DiagramPage.Add('CPU-/GPU-/SSD-Temperaturen'); DiagramPage.Add('Netzwerk Download/Upload');
  DiagramPage.Add('Laufwerksbelegung als Torten');
  for Count := 0 to 5 do DiagramPage.Values[Count] := True;
  DesktopPage := CreateInputOptionPage(DiagramPage.ID, 'xBar-Module und Autostart',
    'xBar-Module bleiben unabhängig vom Hauptfenster aktiv.',
    'Die Aufgabe mit erhöhten Rechten startet bei der Anmeldung die xBar und das Symbol im Infobereich, nicht das Hauptfenster. ' +
    'Sie gilt für dieses Administratorkonto: ' + GetUserNameString + '. ' +
    'Zum Beenden das Symbol im Infobereich verwenden. Beim ersten manuellen Start die Endbenutzer-Lizenzvereinbarung (EULA) bestätigen.', False, False);
  DesktopPage.Add('xBar-Module aktivieren'); DesktopPage.Values[0] := True;
  DesktopPage.Add('Ich stimme der Einrichtung der Autostart-Aufgabe mit erhöhten Rechten für dieses Konto ausdrücklich zu.');
  CapturePage := CreateInputOptionPage(DesktopPage.ID, 'Optionaler Npcap-Mitschnitt',
    'Npcap wird NICHT mitgeliefert. Bei ausdrücklicher Auswahl kann Setup nach der Installation die offizielle Downloadseite öffnen; Download und Installation erfolgen durch Sie.',
    'Nur eigene/berechtigte Schnittstelle. Maximal 128 Bytes/Paket, 100 MB oder 15 Minuten, ' +
    'ein Mitschnitt je Anmeldung. Lokale Dateien für 7 Tage, Gesamtbestand ca. 500 MB begrenzt. ' +
    'Auch Paketkoepfe koennen vertrauliche Inhalte enthalten. Keine Cloud, Entschluesselung oder Blockierung.', False, False);
  CapturePage.Add('Netzwerkmitschnitt gewünscht / Npcap-Downloadseite nach Setup anbieten');
  CapturePage.Add('Automatischen Mitschnitt bei Anmeldung aktivieren');
  CapturePage.Add('Ich genehmige diesen Mitschnitt auch für zukünftige Anmeldungen bis zur Deaktivierung.');
  for Count := 0 to 2 do CapturePage.Values[Count] := False;
  DesignPage := CreateInputOptionPage(CapturePage.ID, 'AETHER-Windows-Design',
    'Drei freigegebene native 4K-Synthwave-Wallpaper bereitstellen',
    'Die Auswahl ändert das Windows-Design noch nicht. Das Wallpaper und optional der Windows-Farbmodus ' +
    'werden später im AETHER-Designmanager einzeln bestätigt. Sperrbildschirm, Mauszeiger und Windows-Systemsymbole bleiben unverändert.', True, False);
  DesignPage.Add('Nicht installieren / vorhandene Auswahl unverändert lassen');
  DesignPage.Add('AETHER-Wallpaper als vorgeschlagene Auswahl vormerken');
  DesignPage.Values[0] := True;
  CaptureAdapter := TNewComboBox.Create(WizardForm);
  CapturePage.CheckListBox.Height := ScaleY(70);
  CaptureAdapter.Parent := CapturePage.Surface;
  CaptureAdapter.Top := CapturePage.CheckListBox.Top + CapturePage.CheckListBox.Height + ScaleY(8);
  CaptureAdapter.Width := CapturePage.SurfaceWidth;
  CaptureAdapter.Style := csDropDownList;
  AdapterNames := TStringList.Create;
  try
    Wmi := CreateOleObject('WbemScripting.SWbemLocator');
    Wmi := Wmi.ConnectServer('.', 'root\CIMV2');
    Rows := Wmi.ExecQuery('SELECT GUID, NetConnectionID FROM Win32_NetworkAdapter WHERE NetEnabled=True');
    for Count := 0 to Rows.Count - 1 do begin
      Row := Rows.ItemIndex(Count);
      if not VarIsNull(Row.GUID) then begin
        AdapterNames.Add('\Device\NPF_' + String(Row.GUID));
        if VarIsNull(Row.NetConnectionID) then CaptureAdapter.Items.Add(String(Row.GUID))
        else CaptureAdapter.Items.Add(String(Row.NetConnectionID));
      end;
    end;
    if CaptureAdapter.Items.Count > 0 then CaptureAdapter.ItemIndex := 0;
  except
    Log('Netzwerkschnittstellen nicht lesbar: ' + GetExceptionMessage);
    CapturePage.SubCaptionLabel.Caption := 'Keine Schnittstellen lesbar. Mitschnitt spaeter in der App konfigurieren.';
  end;
#ifdef SetupValidation
  DesktopPage.Values[1] := ExpandConstant('{param:TestPageConsent|1}') = '1';
#endif
end;

procedure CurPageChanged(CurPageID: Integer);
var
  Summary: String;
begin
  if NeonProgressReady then begin
    NeonProgressImage.Visible := CurPageID = wpInstalling;
    if NeonProgressImage.Visible then begin
      NeonProgressImage.SetBounds(WizardForm.ProgressGauge.Left, WizardForm.ProgressGauge.Top,
      WizardForm.ProgressGauge.Width, WizardForm.ProgressGauge.Height);
      NeonProgressImage.Bitmap.Width := NeonProgressImage.Width;
      NeonProgressImage.Bitmap.Height := NeonProgressImage.Height;
#ifdef SetupValidation
      Log('AETHER INSTALLER PROGRESS visible=true left=' + IntToStr(NeonProgressImage.Left) +
        ' top=' + IntToStr(NeonProgressImage.Top) +
        ' width=' + IntToStr(NeonProgressImage.Width) +
        ' height=' + IntToStr(NeonProgressImage.Height) +
        ' nativeVisible=false statusTop=' + IntToStr(WizardForm.StatusLabel.Top));
#endif
    end;
  end
  else begin
    WizardForm.ProgressGauge.Visible := CurPageID = wpInstalling;
  end;
#ifdef SetupValidation
  if (CurPageID <> wpInstalling) then
    Log('AETHER INSTALLER PROGRESS visible=false page=' + IntToStr(CurPageID));
#endif
  if CurPageID = wpReady then begin
    Summary := 'Zielverzeichnis: ' + ExpandConstant('{app}') + #13#10 +
      'Version: {#AppVersion}' + #13#10;
    if InstalledPath <> '' then begin
      if UpgradePage.Values[0] then Summary := Summary + 'Weg: AETHER aktualisieren' + #13#10
      else Summary := Summary + 'Weg: AETHER und nachweislich AETHER-verwaltete lokale KI sauber neu installieren' + #13#10;
    end;
    Summary := Summary + 'Guardian: dauerhaft bei lokal begrenzter Selbstheilung' + #13#10 +
      'Autostart: ' + BoolJson(WizardIsTaskSelected('autostart') and AutostartConsentGiven) + #13#10 +
      'Bildschirmschoner: ' + BoolJson(WizardIsTaskSelected('screensaver')) + #13#10;
    if DesignPage.Values[0] then Summary := Summary + 'Windows-Design: keine vormerkte Auswahl' + #13#10
    else Summary := Summary + 'Windows-Design: drei native 4K-Wallpaper zur Einzelbestätigung vorgemerkt' + #13#10;
    Summary := Summary +
      'Local AI Setup: vorhandener geprüfter Bestand wird beim Update beibehalten' + #13#10 +
      'Unabhängige Ollama-Installationen und fremde Modellstores bleiben unberührt.';
    WizardForm.ReadyMemo.Text := Summary;
  end;
  if CurPageID = wpFinished then begin
    WizardForm.FinishedHeadingLabel.Caption := 'AETHER wurde installiert.';
    WizardForm.FinishedLabel.Caption :=
      'Die Installation ist abgeschlossen. AETHER kann jetzt gestartet werden.' + #13#10 +
      'Der optionale Assistent für die lokale Phi-4-Mini-Einrichtung bleibt über das Startmenü erreichbar.';
    WizardForm.FinishedHeadingLabel.Font.Color := $00E854D4;
  end;
end;

procedure CurInstallProgressChanged(CurProgress, MaxProgress: Integer);
var
  WidthValue, PixelWidth, PixelHeight, AccentHeight: Integer;
  CapturePath: String;
  DrawRect: TRect;
begin
  if not NeonProgressReady then begin
    WizardForm.ProgressGauge.Visible := True;
    Exit;
  end;
  if not NeonProgressImage.Visible then Exit;
  PixelWidth := NeonProgressImage.Width;
  PixelHeight := NeonProgressImage.Height;
  WidthValue := 0;
  if (MaxProgress > 0) then
    WidthValue := ((PixelWidth - 2) * CurProgress) div MaxProgress;
  NeonProgressImage.Bitmap.Width := PixelWidth;
  NeonProgressImage.Bitmap.Height := PixelHeight;
  NeonProgressImage.Bitmap.Canvas.Brush.Style := bsSolid;
  NeonProgressImage.Bitmap.Canvas.Brush.Color := $001B1520;
  DrawRect.Left := 0;
  DrawRect.Top := 0;
  DrawRect.Right := PixelWidth;
  DrawRect.Bottom := PixelHeight;
  NeonProgressImage.Bitmap.Canvas.FillRect(DrawRect);
  if WidthValue > 0 then begin
    NeonProgressImage.Bitmap.Canvas.Brush.Color := $00E3FF24;
    DrawRect.Left := 1;
    DrawRect.Top := 1;
    DrawRect.Right := WidthValue + 1;
    DrawRect.Bottom := PixelHeight - 1;
    NeonProgressImage.Bitmap.Canvas.FillRect(DrawRect);
    AccentHeight := ScaleY(3);
    NeonProgressImage.Bitmap.Canvas.Brush.Color := $00E854D4;
    DrawRect.Bottom := AccentHeight + 1;
    NeonProgressImage.Bitmap.Canvas.FillRect(DrawRect);
  end;
  NeonProgressImage.Bitmap.Canvas.Pen.Color := $00E3FF24;
  NeonProgressImage.Bitmap.Canvas.Brush.Style := bsClear;
  NeonProgressImage.Bitmap.Canvas.Rectangle(0, 0, PixelWidth - 1, PixelHeight - 1);
  NeonProgressImage.Invalidate;
#ifdef SetupValidation
  if (MaxProgress > 0) then begin
    Log('AETHER INSTALLER PROGRESS sample current=' + IntToStr(CurProgress) +
      ' max=' + IntToStr(MaxProgress) + ' fill=' + IntToStr(WidthValue) +
      ' track=' + IntToStr(NeonProgressImage.Width));
    CapturePath := ExpandConstant('{param:TestProgressCapture}');
    if (CapturePath <> '') and (WidthValue > 0) then begin
      if (NeonProgressCaptureCount = 0) or
        ((NeonProgressCaptureCount = 1) and
          (WidthValue > (PixelWidth div 4))) then begin
        NeonProgressCaptureCount := NeonProgressCaptureCount + 1;
        NeonProgressImage.Bitmap.SaveToFile(
          AddBackslash(CapturePath) + 'progress-' + IntToStr(NeonProgressCaptureCount) + '.bmp');
      end;
    end;
  end;
#endif
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Entry: TFindRec;
  HasFiles, CheckDirectory, Approved: Boolean;
  Code, Index: Integer;
  Output: TExecOutput;
  Directory, Parameters, DataDirectory, TestResultDirectory: String;
begin
  Result := '';
#ifdef HardwareAssessmentAvailable
  if not RunHardwareAssessment then begin
    Result := 'Die Hardwarebewertung konnte nicht abgeschlossen werden. Setup wurde vor der Installation angehalten; Details stehen im Setup-Log.';
    Exit;
  end;
#endif
  Directory := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
#ifdef SetupValidation
  CheckDirectory := ExpandConstant('{param:TestRecovery|0}') = '1';
#else
  CheckDirectory := True;
#endif
  HasFiles := False;
  if CheckDirectory and FindFirst(Directory + '\*', Entry) then begin
    try
      repeat
        if (Entry.Name <> '.') and (Entry.Name <> '..') then HasFiles := True;
      until not FindNext(Entry);
    finally
      FindClose(Entry);
    end;
  end;
  if CheckDirectory and (InstalledPath = '') and HasFiles then begin
    ExtractTemporaryFile('Uninstall-Aether.ps1');
    Parameters := '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' +
      ExpandConstant('{tmp}\Uninstall-Aether.ps1') + '" -InspectRecoveryDirectory -InstallDirectory "' + Directory + '"';
    if not ExecAndCaptureOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Parameters,
      '', SW_HIDE, ewWaitUntilTerminated, Code, Output) then begin
      Result := 'Der vorhandene Ordner konnte nicht sicher geprüft werden.';
      Exit;
    end;
    for Index := 0 to GetArrayLength(Output.StdOut) - 1 do Log(Output.StdOut[Index]);
    for Index := 0 to GetArrayLength(Output.StdErr) - 1 do Log(Output.StdErr[Index]);
    if Output.Error or (Code <> 0) then begin
      Result := 'Eine Neuinstallation braucht einen leeren, eigenen AETHER-Ordner. ' +
        'Der vorhandene Ordner wurde nicht als sicherer AETHER-Restordner erkannt (Details im Setup-Log). ' +
        'Fremde Dateien zuerst prüfen oder einen anderen leeren Ordner wählen.';
      Exit;
    end;
    if CompareText(RecoveryApprovedPath, Directory) <> 0 then begin
#ifdef SetupValidation
      Approved := ExpandConstant('{param:TestRecoveryConsent|0}') = '1';
#else
      Approved := False;
      if WizardSilent then begin
        // Silent gilt die Wiederherstellung nur mit ausdruecklichem /RecoveryConsent=1.
        Approved := ExpandConstant('{param:RecoveryConsent|0}') = '1';
        if Approved then
          Log('AETHER SILENT RECOVERY CONSENT: per Kommandozeile erteilt für ' + Directory);
      end
      else
        Approved := MsgBox('Unvollstaendige AETHER-Installation wiederherstellen?' + #13#10#13#10 +
          Directory + #13#10#13#10 +
          'AETHER-Programmdateien wurden erkannt, aber kein vollständiger Installationseintrag. ' +
          'AETHER vorher im Infobereich vollständig beenden. Dieses Setup ersetzt Programmdateien und richtet ' +
          'das Deinstallationsprogramm neu ein. Kontoeinstellungen und andere vorhandene Dateien werden jetzt nicht gelöscht. ' +
          'Ihre hier gewählte Setup-Konfiguration wird angewendet.' + #13#10#13#10 +
          'Wichtig: Bei einer späteren bestätigten Deinstallation werden der GESAMTE Zielordner und ' +
          'die AETHER-Kontodaten entfernt. Nur fortfahren, wenn dieser Ordner ausschließlich für AETHER bestimmt ist.',
          mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
#endif
      if not Approved then begin
        Result := 'Wiederherstellung nicht bestätigt. Es wurden keine Programmdateien oder Nutzerdaten geändert.';
        Exit;
      end;
      RecoveryApprovedPath := Directory;
      Log('AETHER RECOVERY CONSENT PASS: ' + Directory);
    end;
  end;
  if (InstalledPath <> '') and
    (CompareText(RemoveBackslashUnlessRoot(ExpandConstant('{app}')), RemoveBackslashUnlessRoot(InstalledPath)) <> 0) then begin
    Result := 'Ein Update muss im erkannten Installationsordner ausgeführt werden: ' + InstalledPath;
    Exit;
  end;
#ifdef SetupLifecycleValidation
  if ExpandConstant('{param:TestLifecycle|0}') = '1' then begin
    TestResultDirectory := ExpandConstant('{param:TestLifecycleResultDirectory}');
    if TestResultDirectory = '' then begin
      Result := 'Isolierte Lifecycle-Validierung braucht einen Ergebnisordner.';
      Exit;
    end;
    Directory := ExpandConstant('{param:TestInstallDirectory}');
    DataDirectory := ExpandConstant('{param:TestDataDirectory}');
    if (Directory = '') or (DataDirectory = '') then begin
      Result := 'Isolierte Lifecycle-Validierung braucht Installations- und Datenpfad.';
      Exit;
    end;
    if LifecycleValidationCompleted then Exit;
    ExtractTemporaryFile('aether-program-files-manifest.json');
    RunLifecycle('-Action RecoverIncomplete -InstallDirectory "' + Directory +
      '" -DataDirectory "' + DataDirectory + '"', False);
    RunLifecycle('-Action Backup -InstallDirectory "' + Directory +
      '" -DataDirectory "' + DataDirectory + '" -NewProgramManifestPath "' +
      ExpandConstant('{tmp}\aether-program-files-manifest.json') + '"', True);
    LifecycleValidationCompleted := True;
  end;
#endif
#ifndef SetupValidation
  if InstalledPath <> '' then begin
    try
      RunLifecycle('-Action RecoverIncomplete -InstallDirectory "' + ExpandConstant('{app}') +
        '" -DataDirectory "' + ExpandConstant('{localappdata}\AetherCockpit') + '"', False);
      if LifecycleRecoveryRestored then begin
        Result := 'Ein vorheriges AETHER-Upgrade wurde zurückgerollt. Setup bitte erneut starten, um den neuen Versuch eindeutig zu beginnen.';
        Exit;
      end;
      if PreserveInstalledConfiguration then begin
        RunLifecycle('-Action Backup -InstallDirectory "' + ExpandConstant('{app}') +
          '" -DataDirectory "' + ExpandConstant('{localappdata}\AetherCockpit') +
          '" -NewProgramManifestPath "' + ExpandConstant('{tmp}\aether-program-files-manifest.json') + '"', True);
      end else begin
        RunLifecycle('-Action CleanAether -InstallDirectory "' + ExpandConstant('{app}') +
          '" -DataDirectory "' + ExpandConstant('{localappdata}\AetherCockpit') + '"', False);
      end;
    except
      Result := 'AETHER-Installationsvertrag konnte nicht abgeschlossen werden: ' + GetExceptionMessage;
      Exit;
    end;
  end;
#endif
  if PreserveInstalledConfiguration then Exit;
  if WizardIsTaskSelected('autostart') and not AutostartConsentGiven then begin
    if WizardSilent then
      // Silent-Installation bricht nicht ab: Die Aufgabe mit erhöhten Rechten wird ohne
      // ausdrueckliche Zustimmung schlicht nicht eingerichtet.
      Log('AETHER SILENT AUTOSTART SKIPPED: keine ausdrueckliche Zustimmung (/AutostartConsent=1 fehlt); Aufgabe wird nicht eingerichtet.')
    else
      Result := 'Keine ausdrückliche Zustimmung zur Autostart-Aufgabe mit erhöhten Rechten.';
  end;
  if CapturePage.Values[1] and not CapturePage.Values[2] then
    Result := 'Keine ausdrueckliche Zustimmung zum automatischen Mitschnitt.';
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := ((PageID = UpgradePage.ID) and (InstalledPath = '')) or
    (PreserveInstalledConfiguration and ((PageID = wpSelectTasks) or (PageID = DiagramPage.ID) or
      (PageID = DesktopPage.ID) or       (PageID = CapturePage.ID) or (PageID = DesignPage.ID)));
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
#ifdef HardwareAssessmentAvailable
  if not WizardSilent and (CurPageID = wpWelcome) and not RunHardwareAssessment then begin
    MsgBox('Die Hardwarebewertung wurde nicht abgeschlossen. Es wurde nichts installiert; Details stehen im Setup-Log.', mbError, MB_OK);
    Result := False;
    Exit;
  end;
#endif
  if PreserveInstalledConfiguration then Exit;
  if not WizardSilent and (CurPageID = DesktopPage.ID) and WizardIsTaskSelected('autostart') and not DesktopPage.Values[1] then begin
    MsgBox('Die Autostart-Aufgabe benötigt Ihre ausdrückliche Zustimmung. Alternativ können Sie die Autostart-Aufgabe abwählen.', mbError, MB_OK);
    Result := False;
  end;
  if (CurPageID = CapturePage.ID) and CapturePage.Values[1] then begin
    if not CapturePage.Values[2] or not WizardIsTaskSelected('autostart') or
      (CaptureAdapter.ItemIndex < 0) or not FileExists(ExpandConstant('{sys}\Npcap\wpcap.dll')) then begin
      MsgBox('Automatischer Mitschnitt erfordert Zustimmung, Autostart, eine Schnittstelle und separat installiertes Npcap. Es wird kein Treiber installiert.', mbError, MB_OK);
      Result := False;
    end;
  end;
end;

function NpcapDownloadAvailable: Boolean;
begin
  Result := not WizardSilent and CapturePage.Values[0] and
    not FileExists(ExpandConstant('{sys}\Npcap\wpcap.dll'));
end;

procedure RunLifecycle(ActionAndParameters: String; CaptureRollbackPath: Boolean);
var
  Code, Index: Integer;
  Output: TExecOutput;
  Parameters, FailureDetail, ActionName, ResultDirectory, ResultPath: String;
  Started: Boolean;
begin
  ExtractTemporaryFile('Aether-InstallationLifecycle.ps1');
  ExtractTemporaryFile('Invoke-AetherInstallationLifecycle.ps1');
  ExtractTemporaryFile('Uninstall-Aether.ps1');
  if CaptureRollbackPath then ExtractTemporaryFile('aether-program-files-manifest.json');
  ActionName := ActionAndParameters;
  if Pos('-Action ', ActionName) = 1 then begin
    Delete(ActionName, 1, Length('-Action '));
    if Pos(' ', ActionName) > 0 then Delete(ActionName, Pos(' ', ActionName), MaxInt);
  end;
  if CompareText(ActionName, 'RecoverIncomplete') = 0 then begin
    LifecycleRecoveryRestored := False;
    LifecycleRecoveryAlreadyRestored := False;
  end;
  ResultPath := ExpandConstant('{tmp}\aether-lifecycle-result.json');
#ifdef SetupLifecycleValidation
  ResultDirectory := ExpandConstant('{param:TestLifecycleResultDirectory}');
#else
  ResultDirectory := ExpandConstant('{localappdata}\AetherCockpit-InstallationLifecycle');
#endif
  if FileExists(ResultPath) and not DeleteFile(ResultPath) then
    RaiseException('Vorheriges temporäres Lifecycle-Ergebnis konnte nicht entfernt werden.');
  Parameters := '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' +
    ExpandConstant('{tmp}\Invoke-AetherInstallationLifecycle.ps1') + '" ' + ActionAndParameters +
    ' -LifecycleScriptPath "' + ExpandConstant('{tmp}\Aether-InstallationLifecycle.ps1') +
    '" -PowerShellPath "' + ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe') +
    '" -TimeoutSeconds 300 -ResultDirectory "' + ResultDirectory +
    '" -ResultPath "' + ResultPath + '"';
  Started := ExecAndCaptureOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    Parameters, '', SW_HIDE, ewWaitUntilTerminated, Code, Output);
  for Index := 0 to GetArrayLength(Output.StdOut) - 1 do begin
    Log(Output.StdOut[Index]);
    if Pos('AETHER_PROGRAM_ROLLBACK_PATH=', Output.StdOut[Index]) = 1 then
      RollbackPath := Copy(Output.StdOut[Index], Length('AETHER_PROGRAM_ROLLBACK_PATH=') + 1, MaxInt);
    if Pos('AETHER_PROGRAM_ROLLBACK_ID=', Output.StdOut[Index]) = 1 then
      RollbackId := Copy(Output.StdOut[Index], Length('AETHER_PROGRAM_ROLLBACK_ID=') + 1, MaxInt);
    if Pos('AETHER_PROGRAM_ROLLBACK_NONCE=', Output.StdOut[Index]) = 1 then
      RollbackNonce := Copy(Output.StdOut[Index], Length('AETHER_PROGRAM_ROLLBACK_NONCE=') + 1, MaxInt);
    if Pos('AETHER INCOMPLETE UPGRADE RESTORED; RESTART SETUP', Output.StdOut[Index]) > 0 then
      LifecycleRecoveryRestored := True;
    if Pos('AETHER INCOMPLETE UPGRADE ALREADY RESTORED; RESTART SETUP', Output.StdOut[Index]) > 0 then
      LifecycleRecoveryAlreadyRestored := True;
  end;
  FailureDetail := '';
  for Index := 0 to GetArrayLength(Output.StdErr) - 1 do begin
    Log(Output.StdErr[Index]);
    if (Pos('AETHER_LIFECYCLE_FAILURE ', Output.StdErr[Index]) = 1) or
      (Pos('AETHER_LIFECYCLE_TIMEOUT ', Output.StdErr[Index]) = 1) or
      (Pos('AETHER_LIFECYCLE_START_FAILED ', Output.StdErr[Index]) = 1) or
      (Pos('AETHER_LIFECYCLE_RESULT_', Output.StdErr[Index]) = 1) then
      FailureDetail := Output.StdErr[Index];
  end;
  if not Started then
    RaiseException('AETHER-Installationsvertrag-Aktion ' + ActionName +
      ' konnte nicht gestartet werden: ' + SysErrorMessage(Code));
  if Output.Error or (Code <> 0) then begin
    if FailureDetail = '' then begin
      if Output.Error then
        FailureDetail := 'Die Prozessausgabe konnte nicht vollständig erfasst werden.'
      else
        FailureDetail := 'PowerShell-Exitcode ' + IntToStr(Code) + '.';
    end;
    RaiseException('AETHER-Installationsvertrag-Aktion ' + ActionName +
      ' fehlgeschlagen (Exitcode ' + IntToStr(Code) + '). ' + FailureDetail +
      ' Dauerhafte Diagnose: ' + ResultDirectory);
  end;
end;

procedure VerifyUpgradeHealth;
var
  ProbePath, Parameters: String;
  Code: Integer;
begin
  if (RollbackPath = '') or (RollbackId = '') or (RollbackNonce = '') then
    RaiseException('AETHER-Rollbackbezug für den Start-Healthcheck fehlt.');
  ProbePath := RollbackPath + '\startup-health.json';
  if FileExists(ProbePath) and not DeleteFile(ProbePath) then
    RaiseException('Ein vorheriges AETHER-Healthcheck-Ergebnis konnte nicht entfernt werden.');
  Parameters := '--aether-start-health-probe "' + ProbePath + '" "' + RollbackId +
    '" "' + RollbackNonce + '" "{#AppVersion}" "{#AppFileVersion}"';
  if not ExecAsOriginalUser(ExpandConstant('{app}\SystemCockpit.exe'), Parameters,
    ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, Code) then
    RaiseException('Der AETHER-Start-Healthcheck konnte nicht unter dem ursprünglichen Benutzer gestartet werden.');
  if Code <> 0 then
    RaiseException('Der AETHER-Start-Healthcheck hat einen Fehler gemeldet; der Programmdatei-Rollback wird ausgeführt.');
  RunLifecycle('-Action VerifyUpgrade -InstallDirectory "' + ExpandConstant('{app}') +
    '" -DataDirectory "' + ExpandConstant('{localappdata}\AetherCockpit') +
    '" -RollbackDirectory "' + RollbackPath + '" -StartProbeResultPath "' + ProbePath +
    '" -ExpectedProductVersion "{#AppVersion}" -ExpectedFileVersion "{#AppFileVersion}"', False);
end;

procedure RunTaskCommand(Params: String);
var
  Output: TExecOutput;
  Code, Index: Integer;
  ErrorText: String;
begin
  if not ExecAndCaptureOutput(ExpandConstant('{sys}\schtasks.exe'), Params, '', SW_HIDE,
    ewWaitUntilTerminated, Code, Output) then
    RaiseException('Windows-Aufgabenplanung konnte nicht gestartet werden: ' + SysErrorMessage(Code));
  ErrorText := '';
  for Index := 0 to GetArrayLength(Output.StdOut) - 1 do begin
    Log(Output.StdOut[Index]);
    ErrorText := ErrorText + Output.StdOut[Index] + #13#10;
  end;
  for Index := 0 to GetArrayLength(Output.StdErr) - 1 do begin
    Log(Output.StdErr[Index]);
    ErrorText := ErrorText + Output.StdErr[Index] + #13#10;
  end;
  if Output.Error or (Code <> 0) then
    RaiseException('Windows-Aufgabenplanung, Exitcode ' + IntToStr(Code) + ': ' + ErrorText);
end;

procedure RegisterDesktopTask(Definition: Variant);
var
  FileName: String;
  Xml: Variant;
begin
  FileName := ExpandConstant('{tmp}\aether-desktop-task.xml');
  Xml := CreateOleObject('Msxml2.DOMDocument.6.0');
  Xml.async := False;
  if not Xml.loadXML(Definition.XmlText) then
    RaiseException('Autostart-Aufgabendefinition ist ungueltig: ' + String(Xml.parseError.reason));
  try
    Xml.save(FileName);
#if defined(SetupValidation) && !defined(SetupTaskRegistrationValidation)
    Log('VALIDATION: TASK_XML_VALIDATION passed; no task registered.');
#else
    // XML avoids passing credential variants through Pascal Script's COM bridge.
    RunTaskCommand('/Create /TN "' + TaskName + '" /XML "' + FileName + '" /F');
#endif
  finally
    if not DeleteFile(FileName) then Log('AETHER: temporary task XML could not be removed: ' + FileName);
  end;
end;

procedure ConfigureTask(Enable: Boolean);
var
  Service, Folder, Definition, Trigger, Action, Tasks, Existing: Variant;
  User: String;
  Index: Integer;
#ifdef SetupTaskRegistrationValidation
  Registered: Variant;
  RegistrationSucceeded: Boolean;
#endif
begin
  Log('AETHER task: connecting to Task Scheduler.');
  Service := CreateOleObject('Schedule.Service');
  Service.Connect;
  Folder := Service.GetFolder('\');
  Log('AETHER task: connected.');
  if not Enable then begin
#if defined(SetupValidation) && !defined(SetupTaskRegistrationValidation)
    Log('VALIDATION: task deletion skipped; no scheduler changes.');
    Exit;
#endif
    Tasks := Folder.GetTasks(1);
    for Index := 1 to Tasks.Count do begin
      Existing := Tasks.Item(Index);
      if CompareText(String(Existing.Name), TaskName) = 0 then begin
        RunTaskCommand('/Delete /TN "' + TaskName + '" /F');
        Exit;
      end;
    end;
    Log('Keine bestehende AETHER-Autostart-Aufgabe für dieses Konto.');
    Exit;
  end;
  User := GetEnv('USERDOMAIN') + '\' + GetUserNameString;
  Log('AETHER task: building task definition.');
  Definition := Service.NewTask(0);
  Definition.RegistrationInfo.Description := 'AETHER: explizit genehmigter Desktop-/Tray-Start bei Benutzeranmeldung.';
  Definition.Principal.UserId := User;
  Definition.Principal.LogonType := 3;
  Definition.Principal.RunLevel := 1;
  Definition.Settings.Enabled := True;
  Definition.Settings.ExecutionTimeLimit := 'PT0S';
  Definition.Settings.DisallowStartIfOnBatteries := False;
  Definition.Settings.StopIfGoingOnBatteries := False;
  Definition.Settings.MultipleInstances := 2;
#ifdef SetupTaskRegistrationValidation
  Definition.Settings.Enabled := False;
#else
  Trigger := Definition.Triggers.Create(9);
  Trigger.UserId := User;
#endif
  Action := Definition.Actions.Create(0);
  Action.Path := ExpandConstant('{app}\SystemCockpit.exe');
  Action.Arguments := '--tray';
  Action.WorkingDirectory := ExpandConstant('{app}');
  Log('AETHER task: definition complete.');
#ifdef SetupValidation
#ifdef SetupTaskRegistrationValidation
  RegistrationSucceeded := False;
  try
    Log('AETHER task: registering isolated disabled task.');
    RegisterDesktopTask(Definition);
    RegistrationSucceeded := True;
    Registered := Folder.GetTask(TaskName);
    if Registered.Enabled then
      RaiseException('Isolated test task must remain disabled.');
    if Registered.Definition.Triggers.Count <> 0 then
      RaiseException('Isolated test task must not contain triggers.');
    if (Registered.Definition.Principal.LogonType <> 3) or
      (Registered.Definition.Principal.RunLevel <> 1) then
      RaiseException('Registered task must use the approved elevated interactive token.');
    if (Registered.Definition.Actions.Count <> 1) or
      (String(Registered.Definition.Actions.Item(1).Arguments) <> '--tray') then
      RaiseException('Registered task must contain only the tray startup action.');
    Log('AETHER TASK REGISTRATION PASS');
  finally
    if RegistrationSucceeded then begin
      Log('AETHER task: removing isolated task.');
      ConfigureTask(False);
      Log('AETHER TASK CLEANUP PASS');
    end;
  end;
#else
  Log('AETHER task: validating task XML without registration.');
  RegisterDesktopTask(Definition);
#endif
#else
  Log('AETHER task: registering approved logon task.');
  RegisterDesktopTask(Definition);
  Log('AETHER task: registration completed.');
#endif
end;

procedure ManageClient(Operation: String);
#ifndef SetupValidation
var
  Code, Index: Integer;
  Output: TExecOutput;
  Parameters: String;
#endif
begin
#ifndef SetupValidation
  ExtractTemporaryFile('Manage-ClientService.ps1');
  Parameters := '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' +
    ExpandConstant('{tmp}\Manage-ClientService.ps1') + '" -InstallDirectory "' +
    ExpandConstant('{app}') + '" -Operation ' + Operation;
  if not ExecAndCaptureOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    Parameters, '', SW_HIDE, ewWaitUntilTerminated, Code, Output) or Output.Error or (Code <> 0) then
    RaiseException('AETHER-Clientdienst konnte nicht kontrolliert ' + Operation + ' werden. Installation abgebrochen.');
  for Index := 0 to GetArrayLength(Output.StdOut) - 1 do begin
    Log(Output.StdOut[Index]);
    if Pos('AETHER CLIENT WAS RUNNING', Output.StdOut[Index]) > 0 then ManagedClientWasRunning := True;
  end;
#endif
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Json, Device, DesignChoice, Parameters, ScriptPath: String;
  Code, Index: Integer;
  AstRequested: Boolean;
  Output: TExecOutput;
begin
  if CurStep = ssInstall then begin
    ManageClient('Stop');
#ifndef SetupValidation
    RunLifecycle('-Action StopMaintenanceService -InstallDirectory "' + ExpandConstant('{app}') +
      '" -DataDirectory "' + ExpandConstant('{localappdata}\AetherCockpit') + '"', False);
#endif
  end;
  if CurStep <> ssPostInstall then Exit;
#ifndef SetupValidation
  if PreserveInstalledConfiguration then begin
    RunLifecycle('-Action ConfigureMaintenanceService -InstallDirectory "' + ExpandConstant('{app}') +
      '" -DataDirectory "' + ExpandConstant('{localappdata}\AetherCockpit') + '"', False);
    VerifyUpgradeHealth;
  end;
#endif
#if !defined(SetupValidation) || defined(SetupStartMenuValidation)
  ScriptPath := ExpandConstant('{app}\Repair-AetherStartMenu.ps1');
  Parameters := '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' +
    ScriptPath + '" -ProgramsDirectory "' +
#ifdef SetupStartMenuValidation
    ExpandConstant('{param:TestProgramsDirectory}') +
#else
    ExpandConstant('{commonprograms}') +
#endif
    '" -InstallDirectory "' + ExpandConstant('{app}') + '"';
  if InstalledPath <> '' then
    Parameters := Parameters + ' -PreviousInstallDirectory "' + InstalledPath + '"';
  if not ExecAndCaptureOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    Parameters, '', SW_HIDE, ewWaitUntilTerminated, Code, Output) then
    RaiseException('Die AETHER-Programmgruppe konnte nicht geprüft oder migriert werden.');
  for Index := 0 to GetArrayLength(Output.StdOut) - 1 do Log(Output.StdOut[Index]);
  for Index := 0 to GetArrayLength(Output.StdErr) - 1 do Log(Output.StdErr[Index]);
  if Output.Error or (Code <> 0) then
    RaiseException('Die AETHER-Programmgruppe konnte nicht sicher geprüft oder migriert werden.');
#endif
  if ManagedClientWasRunning then begin
    ManageClient('Start');
    ManagedClientWasRunning := False;
  end;
  AstRequested := False;
  for Index := 1 to ParamCount do
    if (CompareText(ParamStr(Index), '-AST') = 0) or
      (CompareText(ParamStr(Index), '/AST') = 0) then AstRequested := True;
  if not SaveStringToFile(ExpandConstant('{app}\ast-mode.json'),
    '{"enabled":' + BoolJson(AstRequested) + '}', False) then
    RaiseException('AST-Modus konnte nicht gespeichert werden. Es wurde kein Pairing angelegt.');
  Log('AETHER: AST capability configured; discovery does not grant trust.');
  if PreserveInstalledConfiguration then begin
    Log('AETHER: update preserves desktop profile, user settings and existing autostart task.');
#ifdef SetupValidation
    VerifySetup;
#else
    RunLifecycle('-Action CommitUpgrade -InstallDirectory "' + ExpandConstant('{app}') +
      '" -DataDirectory "' + ExpandConstant('{localappdata}\AetherCockpit') +
      '" -RollbackDirectory "' + RollbackPath + '"', False);
#endif
    LifecycleCommitted := True;
    Exit;
  end;

  Log('AETHER: preparing desktop profile.');
  Device := '';
  if CapturePage.Values[1] then begin
    Device := AdapterNames[CaptureAdapter.ItemIndex];
    StringChangeEx(Device, '\', '\\', True);
  end;
  Log('AETHER: serializing desktop profile.');
  Json := '{"Id":"' + GetDateTimeString('yyyymmddhhnnss', '-', ':') + '",' +
    '"Gadgets":' + BoolJson(DesktopPage.Values[0]) +
    ',"Cpu":' + BoolJson(DiagramPage.Values[0]) + ',"Ram":' + BoolJson(DiagramPage.Values[1]) +
    ',"Gpu":' + BoolJson(DiagramPage.Values[2]) + ',"Temperatures":' + BoolJson(DiagramPage.Values[3]) +
    ',"Network":' + BoolJson(DiagramPage.Values[4]) + ',"Drives":' + BoolJson(DiagramPage.Values[5]) +
    ',"CaptureAtLogon":' + BoolJson(CapturePage.Values[1]) + ',"CaptureDevice":"' + Device + '"}';
  Log('AETHER: writing desktop profile.');
  if not SaveStringToFile(ExpandConstant('{app}\desktop-defaults.json'), Json, False) then
    RaiseException('Desktop-Konfiguration konnte nicht gespeichert werden.');
  DesignChoice := 'none';
  if DesignPage.Values[1] then DesignChoice := 'wallpaper';
  if not SaveStringToFile(ExpandConstant('{app}\desktop-design-selection.json'),
    '{"Schema":1,"Choice":"' + DesignChoice + '","Approved4KWallpapers":3,"ApplyAutomatically":false}', False) then
    RaiseException('AETHER-Designauswahl konnte nicht protokolliert werden.');
  Log('AETHER: configuring desktop autostart.');
  try
    if WizardIsTaskSelected('autostart') and not AutostartConsentGiven then
      Log('AETHER: Autostart-Aufgabe ohne ausdrueckliche Zustimmung nicht eingerichtet.');
    ConfigureTask(WizardIsTaskSelected('autostart') and AutostartConsentGiven);
  except
    Log('AETHER task configuration failed: ' + GetExceptionMessage);
    RaiseException('Die Programmdateien wurden installiert, aber die Autostart-Aufgabe konnte nicht eingerichtet werden. ' +
      'Windows-Aufgabenplanung: ' + GetExceptionMessage);
  end;
#ifndef SetupValidation
  RunLifecycle('-Action ConfigureMaintenanceService -InstallDirectory "' + ExpandConstant('{app}') +
    '" -DataDirectory "' + ExpandConstant('{localappdata}\AetherCockpit') + '"', False);
#endif
#ifdef SetupValidation
  VerifySetup;
#endif
  LifecycleCommitted := True;
end;

procedure DeinitializeSetup;
begin
  if (RollbackPath <> '') and not LifecycleCommitted then begin
    try
      RunLifecycle('-Action Restore -InstallDirectory "' + ExpandConstant('{app}') +
        '" -DataDirectory "' + ExpandConstant('{localappdata}\AetherCockpit') +
        '" -RollbackDirectory "' + RollbackPath + '"', False);
      Log('AETHER PROGRAM AND SETTINGS ROLLBACK PASS');
    except
      Log('AETHER program and settings rollback failed after interrupted installation: ' + GetExceptionMessage);
      MsgBox('Das AETHER-Update wurde nicht abgeschlossen. Der Programmdatei- und Konfigurations-Rollback konnte nicht automatisch wiederhergestellt werden. ' +
        'Rollbackpfad: ' + RollbackPath, mbError, MB_OK);
    end;
  end;
  if ManagedClientWasRunning then begin
    try
      ManageClient('Start');
    except
      Log('AETHER client service restart failed after interrupted installation: ' + GetExceptionMessage);
      MsgBox('Der zuvor laufende AETHER-Clientdienst muss nach dem abgebrochenen Setup in der Windows-Diensteverwaltung geprüft werden.',
        mbError, MB_OK);
    end;
  end;
  if LifecycleMutex <> 0 then begin
    if not ReleaseMutex(LifecycleMutex) then
      Log('AETHER setup lifecycle mutex release failed.');
    if not CloseHandle(LifecycleMutex) then
      Log('AETHER setup lifecycle mutex handle close failed.');
    LifecycleMutex := 0;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode, Index: Integer;
  Parameters, ScriptPath: String;
  Output: TExecOutput;
begin
  if CurUninstallStep = usUninstall then begin
    try
      ConfigureTask(False);
    except
      Log('AETHER task removal failed: ' + GetExceptionMessage);
      RaiseException('Die AETHER-Autostart-Aufgabe konnte nicht entfernt werden. Windows-Aufgabenplanung: ' +
        GetExceptionMessage);
    end;
    ScriptPath := ExpandConstant('{app}\Uninstall-Aether.ps1');
    if not FileExists(ScriptPath) then
      RaiseException('AETHER-Deinstallationshilfe fehlt. Aktuelles Setup zuerst als Update installieren.');
    Parameters := '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ScriptPath +
      '" -InstallDirectory "' + ExpandConstant('{app}') + '"';
#ifdef SetupUninstallValidation
    Parameters := Parameters + ' -DataDirectory "' + ExpandConstant('{app}\..\data') +
      '" -ValidationRoot "' + ExpandConstant('{app}\..') + '"';
    Parameters := Parameters + ' -MaintenanceDirectory "' +
      ExpandConstant('{app}\..\programdata\AetherCockpit\Maintenance') + '"';
    Parameters := Parameters + ' -ProgramsDirectory "' +
      ExpandConstant('{param:TestProgramsDirectory}') + '"';
    if ExpandConstant('{param:TestLocalAiDirectory}') <> '' then
      Parameters := Parameters + ' -LocalAiDirectory "' + ExpandConstant('{param:TestLocalAiDirectory}') + '"';
    if ExpandConstant('{param:TestRemoveLocalAiConfiguration|0}') = '1' then
      Parameters := Parameters + ' -RemoveLocalAiConfiguration';
    if ExpandConstant('{param:TestRemoveLocalAiWeights|0}') = '1' then
      Parameters := Parameters + ' -RemoveLocalAiWeights';
#else
    Parameters := Parameters + ' -DataDirectory "' + ExpandConstant('{localappdata}\AetherCockpit') + '"';
    Parameters := Parameters + ' -ProgramsDirectory "' + ExpandConstant('{commonprograms}') + '"';
    if RemoveLocalAiConfiguration then Parameters := Parameters + ' -RemoveLocalAiConfiguration';
    if RemoveLocalAiWeights then Parameters := Parameters + ' -RemoveLocalAiWeights';
#endif
    if not ExecAndCaptureOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Parameters,
      '', SW_HIDE, ewWaitUntilTerminated, ResultCode, Output) then
      RaiseException('AETHER konnte die Deinstallationshilfe nicht starten.');
    LocalAiDataRetained := False;
    for Index := 0 to GetArrayLength(Output.StdOut) - 1 do begin
      Log(Output.StdOut[Index]);
      if Pos('AETHER MODEL DATA RETAINED', Output.StdOut[Index]) > 0 then
        LocalAiDataRetained := True;
    end;
    for Index := 0 to GetArrayLength(Output.StdErr) - 1 do begin
      Log(Output.StdErr[Index]);
    end;
    if Output.Error or (ResultCode <> 0) then
      RaiseException('AETHER wurde nicht vollständig deinstalliert. Technische Details stehen im AETHER-Deinstallationsprotokoll. Exitcode: ' +
        IntToStr(ResultCode) + '.');
  end;
  if (CurUninstallStep = usDone) and LocalAiDataRetained and not UninstallSilent then
    MsgBox('AETHER wurde deinstalliert.' + #13#10#13#10 +
      'Vorhandene lokale Modelldateien wurden nicht gelöscht, weil ihre Herkunft nicht eindeutig AETHER zugeordnet werden konnte. ' +
      'Vorhandene Ollama-Installationen und andere lokale Modelle wurden dadurch nicht verändert.',
      mbInformation, MB_OK);
end;

function InitializeUninstall: Boolean;
begin
  RemoveLocalAiConfiguration := False;
  RemoveLocalAiWeights := False;
  LocalAiDataRetained := False;
#ifdef SetupUninstallValidation
  RemoveLocalAiConfiguration := ExpandConstant('{param:TestRemoveLocalAiConfiguration|0}') = '1';
  RemoveLocalAiWeights := ExpandConstant('{param:TestRemoveLocalAiWeights|0}') = '1';
#endif
  Result := UninstallSilent;
  if Result then begin
    Log('AETHER SILENT UNINSTALL: Installationsordner und AETHER-Kontodaten werden entfernt; lokale KI-Konfiguration und Modellgewichte bleiben erhalten.');
  end else begin
    Result := MsgBox('AETHER vollständig entfernen?' + #13#10#13#10 +
      'Laufende AETHER-App, xBar-Module, Infobereich-Symbol und Bildschirmschoner dieser Installation werden beendet. ' +
      'Installationsordner sowie Einstellungen, Protokolle, Aufzeichnungen und Sicherungen dieses Windows-Kontos werden gelöscht. ' +
      'Ein zugehoeriger Zentralverwaltungsdienst wird entfernt; seine geschuetzten ProgramData-Kontodaten bleiben erhalten. ' +
      'AETHER-Programmdateien und AETHER-Kontodaten werden entfernt. AETHER-verwaltete lokale KI-Komponenten können Sie getrennt auswählen; unabhängige Ollama-Installationen, fremde Modellstores und portable AETHER-Versionen bleiben unberührt.',
      mbConfirmation, MB_YESNO) = IDYES;
    if Result then begin
      RemoveLocalAiConfiguration := MsgBox('Auch die AETHER-verwaltete lokale KI-Konfiguration entfernen?' + #13#10#13#10 +
        'Dabei werden ausschließlich AETHER-Modellkatalog und von AETHER verwaltete Umgebungsvariablen entfernt. ' +
        'Modellgewichte und eine Runtime bleiben zunächst erhalten; unabhängige Ollama-Konfiguration bleibt unberührt.',
        mbConfirmation, MB_YESNO) = IDYES;
      if RemoveLocalAiConfiguration then
        RemoveLocalAiWeights := MsgBox('AETHER-eigene Modellgewichte und eine eindeutig AETHER-verwaltete Runtime ebenfalls entfernen?' + #13#10#13#10 +
          'Es werden nur nachweislich AETHER-eigene Dateien und Runtime-Komponenten entfernt. ' +
          'Fremde Stores, Modelle und unabhängige Ollama-Installationen bleiben erhalten. Bei Nein bleiben Gewichte auf dem Datenträger.',
          mbConfirmation, MB_YESNO) = IDYES;
    end;
  end;
end;

#ifdef SetupValidation
#include "..\tests\SetupValidation.Code.iss"
#endif

[UninstallDelete]
#if !defined(SetupValidation) || defined(SetupUninstallValidation)
Type: files; Name: "{app}\desktop-defaults.json"
Type: filesandordirs; Name: "{app}"
#ifdef SetupStartMenuValidation
Type: dirifempty; Name: "{param:TestProgramsDirectory}\AETHER"
Type: dirifempty; Name: "{param:TestProgramsDirectory}\AETHER System Control"
#else
Type: dirifempty; Name: "{commonprograms}\AETHER"
Type: dirifempty; Name: "{commonprograms}\AETHER System Control"
#endif
#endif
