; PhoneCam – instalator dla Windows 11 (Inno Setup 6.x)
;
; Budowanie: windows\build-release.ps1 (najpierw publish aplikacji do windows\dist\app),
; albo ręcznie:  ISCC.exe /DMyAppVersion=1.0.0 windows\installer\PhoneCam.iss
;
; Instalacja per-machine (Program Files, wymaga administratora), bo źródło mediów wirtualnej
; kamery (PhoneCamVCam.dll) musi być zarejestrowane w HKLM – ładuje je usługa Frame Server.
; Autostart z Windows ustawia sama aplikacja (domyślnie wyłączony), nie instalator.

#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif
#ifndef DistDir
  #define DistDir AddBackslash(SourcePath) + "..\dist"
#endif

#define MyAppName "PhoneCam"
#define MyAppPublisher "PhoneCam"
#define MyAppExeName "PhoneCam.exe"
#define VCamDll "PhoneCamVCam.dll"
; Muteks pojedynczej instancji tworzony przez aplikację (PhoneCam.App).
#define AppMutexName "PhoneCam_SingleInstance"
; Wartość autostartu w HKCU\...\Run zapisywana przez aplikację – usuwana przy deinstalacji.
#define AutostartValueName "PhoneCam"
#define AppIconFile AddBackslash(SourcePath) + "..\src\PhoneCam.App\Assets\PhoneCam.ico"

[Setup]
AppId={{C0297048-6D0E-49CB-8F61-F88C5E043BF6}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppCopyright=PhoneCam
VersionInfoVersion={#MyAppVersion}
VersionInfoProductName={#MyAppName}
VersionInfoDescription={#MyAppName} Setup
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=admin
#if Ver >= EncodeVer(6, 3, 0)
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#else
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
#endif
; Wirtualna kamera (MFCreateVirtualCamera) istnieje dopiero w Windows 11.
MinVersion=10.0.22000
OutputDir={#DistDir}\installer
OutputBaseFilename=PhoneCam-Setup-{#MyAppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
SetupMutex=PhoneCam_Setup_Mutex
CloseApplications=yes
CloseApplicationsFilter=*.exe,*.dll
RestartApplications=no
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
ShowLanguageDialog=auto
LanguageDetectionMethod=uilanguage
; HKCU jest używane tylko do sprzątnięcia wartości autostartu przy deinstalacji.
UsedUserAreasWarning=no
#if FileExists(AppIconFile)
SetupIconFile={#AppIconFile}
#endif

[Languages]
Name: "polish"; MessagesFile: "compiler:Languages\Polish.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
polish.AppRunning=PhoneCam jest uruchomiony. Zamknąć aplikację i kontynuować instalację?
english.AppRunning=PhoneCam is running. Close it and continue with the installation?
polish.AppRunningUninstall=PhoneCam jest uruchomiony. Zamknąć aplikację i kontynuować deinstalację?
english.AppRunningUninstall=PhoneCam is running. Close it and continue with the uninstallation?
polish.AppMustClose=Zamknij PhoneCam i uruchom instalator ponownie.
english.AppMustClose=Please close PhoneCam and run Setup again.
polish.AppStillRunning=Nie udało się zamknąć PhoneCam. Zamknij aplikację ręcznie (także ikonę w zasobniku) i spróbuj ponownie.
english.AppStillRunning=PhoneCam could not be closed. Close it manually (including the tray icon) and try again.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#DistDir}\app\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
; Źródło mediów wirtualnej kamery: rejestracja COM (64-bit) przy instalacji, wyrejestrowanie przy
; deinstalacji. Jeśli Frame Server trzyma DLL, podmiana/usunięcie nastąpi po restarcie.
Source: "{#DistDir}\app\{#VCamDll}"; DestDir: "{app}"; Flags: ignoreversion regserver 64bit restartreplace uninsrestartdelete
; Pozostałe pliki z publish (jeśli są) – bez plików debugowych.
Source: "{#DistDir}\app\*"; Excludes: "{#MyAppExeName},{#VCamDll},*.pdb"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\third_party\ffmpeg\LICENSE.txt"; DestDir: "{app}\licenses"; DestName: "FFmpeg-LICENSE.txt"; Flags: ignoreversion skipifsourcedoesntexist
Source: "..\third_party\platform-tools\NOTICE.txt"; DestDir: "{app}\licenses"; DestName: "Android-platform-tools-NOTICE.txt"; Flags: ignoreversion skipifsourcedoesntexist

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
; Nic nie tworzymy – tylko usuwamy autostart (jeśli użytkownik go włączył w aplikacji).
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "{#AutostartValueName}"; Flags: uninsdeletevalue dontcreatekey

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
const
  AppMutex = '{#AppMutexName}';

function IsAppRunning(): Boolean;
begin
  Result := CheckForMutexes(AppMutex + ',Global\' + AppMutex);
end;

function WaitForAppExit(TimeoutMs: Integer): Boolean;
var
  Waited: Integer;
begin
  Waited := 0;
  while IsAppRunning() and (Waited < TimeoutMs) do
  begin
    Sleep(200);
    Waited := Waited + 200;
  end;
  Result := not IsAppRunning();
end;

{ Najpierw grzecznie (WM_CLOSE), potem siłowo. Wirtualna kamera ma czas życia "Session",
  więc znika razem z procesem aplikacji. }
function CloseRunningApp(): Boolean;
var
  ResultCode: Integer;
begin
  Result := True;
  if not IsAppRunning() then
    Exit;
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM {#MyAppExeName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  if WaitForAppExit(3000) then
    Exit;
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#MyAppExeName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Result := WaitForAppExit(5000);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if not IsAppRunning() then
    Exit;
  if (not WizardSilent()) and
     (SuppressibleMsgBox(CustomMessage('AppRunning'), mbConfirmation, MB_YESNO, IDYES) <> IDYES) then
  begin
    Result := CustomMessage('AppMustClose');
    Exit;
  end;
  if not CloseRunningApp() then
    Result := CustomMessage('AppStillRunning');
end;

function InitializeUninstall(): Boolean;
begin
  Result := True;
  if not IsAppRunning() then
    Exit;
  if (not UninstallSilent()) and
     (MsgBox(CustomMessage('AppRunningUninstall'), mbConfirmation, MB_YESNO) <> IDYES) then
  begin
    Result := False;
    Exit;
  end;
  if not CloseRunningApp() then
  begin
    if not UninstallSilent() then
      MsgBox(CustomMessage('AppStillRunning'), mbError, MB_OK);
    Result := False;
  end;
end;
