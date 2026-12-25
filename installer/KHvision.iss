; ==============================================================================
; KHvision — Script Installer Windows Standard (Inno Setup 6)
; Compilazione consigliata tramite: .\scripts\build-installer.ps1
; Compilazione diretta: ISCC.exe /DAppVersion=0.7.0-beta /DAppNumericVersion=0.7.0.0 installer\KHvision.iss
; ==============================================================================

#ifndef AppVersion
  #define AppVersion "0.7.0-beta"
#endif

#ifndef AppNumericVersion
  #define AppNumericVersion "0.7.0.0"
#endif

#ifndef PublishDir
  #define PublishDir "..\dist\publish\win-x64"
#endif

#ifndef OutputDir
  #define OutputDir "..\dist\" + AppVersion
#endif

#define AppName "KHvision"
#define AppPublisher "KHvision"
#define AppExeName "KHvision.App.exe"
#define ProjectProgId "KHvision.Project"
#define ProjectDescription "Progetto Regia KHvision"

[Setup]
; Identificatore univoco stabile dell'applicazione (consente aggiornamenti puliti in-place)
AppId={{8F6C2B51-4A1D-4E8B-9D3E-6C91B47A20F1}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
VersionInfoVersion={#AppNumericVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes

; Installazione flessibile: supporta sia "Per tutti gli utenti" (C:\Program Files\KHvision)
; sia "Solo per l'utente corrente" (%LocalAppData%\Programs\KHvision) senza diritti Admin
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog

; Solo sistemi Windows 64-bit (win-x64)
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

; Chiusura pulita dell'app durante gli aggiornamenti e icone ufficiali
CloseApplications=yes
RestartApplications=no
SetupIconFile=..\assets\branding\khvision.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName} {#AppVersion}

; Notifica a Windows Explorer l'associazione del file proprietario .khv
ChangesAssociations=yes

; Output & compressione moderna
OutputDir={#OutputDir}
OutputBaseFilename=KHvision-Setup-{#AppVersion}-win-x64
Compression=lzma2
SolidCompression=yes
WizardStyle=modern

; Nota: i dati utente (%AppData%\KHvision, %LocalAppData%\KHvision\logs,
; %LocalAppData%\KHvision\models\captions e %LocalAppData%\KHvision\cache\captions)
; non vengono MAI toccati o eliminati durante installazione, aggiornamento o disinstallazione.
; Tutti i file programma restano in sola lettura dentro {app}.

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "italian"; MessagesFile: "compiler:Languages\Italian.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
Type: files; Name: "{app}\native\ffmpeg\*.dll"
Type: filesandordirs; Name: "{app}\captions-worker"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "captions-worker\*"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#PublishDir}\captions-worker\*"; DestDir: "{app}\captions-worker"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"; IconFilename: "{app}\assets\branding\khvision.ico"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; IconFilename: "{app}\assets\branding\khvision.ico"; Tasks: desktopicon

[Registry]
; Associazione file proprietario .khv su Root: HKA (si adatta automaticamente a installazione per-utente o all-users)
Root: HKA; Subkey: "Software\Classes\.khv"; ValueType: string; ValueName: ""; ValueData: "{#ProjectProgId}"; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\.khv\OpenWithProgids"; ValueType: string; ValueName: "{#ProjectProgId}"; ValueData: ""; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\{#ProjectProgId}"; ValueType: string; ValueName: ""; ValueData: "{#ProjectDescription}"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\{#ProjectProgId}\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\assets\branding\khvision.ico,0"
Root: HKA; Subkey: "Software\Classes\{#ProjectProgId}\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#AppExeName}"" ""%1"""

[Run]
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(AppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent
