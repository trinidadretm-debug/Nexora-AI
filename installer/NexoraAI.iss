; Instalador de Nexora AI (Inno Setup 6.7+).
; No lo compiles a mano: usa installer\build-installer.ps1, que publica la app y pasa la versión del .csproj.
;
; IMPORTANTE para futuras versiones: NO cambies AppId. Con el mismo AppId, cada instalador nuevo
; actualiza la instalación existente (cierra la app, reemplaza archivos y conserva los datos del usuario).

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#define AppName "Nexora AI"
#define AppExe "NexoraAI.exe"
#define AppPublisher "Nexora"

[Setup]
AppId={{9B2F6C1E-6A1D-4C5B-9E0A-4E7C2D8F1A37}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppCopyright=© 2026 {#AppPublisher}
VersionInfoVersion={#AppVersion}.0
VersionInfoProductVersion={#AppVersion}
VersionInfoProductName={#AppName}
VersionInfoDescription=Instalador de {#AppName} {#AppVersion}

; Instalación por usuario, sin permisos de administrador (se puede elegir "para todos" en el diálogo).
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763

OutputDir=output
OutputBaseFilename=NexoraAI-Setup-{#AppVersion}-x64
SetupIconFile=..\Assets\AppIcon.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2/max
SolidCompression=yes
LZMAUseSeparateProcess=yes

; Actualizaciones: cierra Nexora si está abierta y vuelve a abrirla al terminar.
CloseApplications=yes
RestartApplications=yes
UsePreviousAppDir=yes
UsePreviousTasks=yes

; ---- Estilo: asistente moderno oscuro (Windows 11) con la identidad Solarized de la app ----
WizardStyle=modern dark windows11 includetitlebar
WizardImageFile=assets\wizard-100.png,assets\wizard-150.png,assets\wizard-200.png
WizardSmallImageFile=assets\wizard-small-100.png,assets\wizard-small-150.png,assets\wizard-small-200.png
WizardImageBackColor=#002B36
WizardBackImageFile=assets\wizard-back.png
ShowLanguageDialog=no

[Languages]
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"

[Messages]
es.WelcomeLabel1=Bienvenido a [name/ver]
es.WelcomeLabel2=Este asistente instalará [name] en tu equipo.%n%nNexora AI es un agente de ingeniería de software autónomo para Windows 11: razona, edita código, ejecuta comandos y herramientas MCP en tu PC.%n%nSi ya tienes una versión anterior, se actualizará conservando tus proyectos, hilos y ajustes.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[InstallDelete]
; Limpia los binarios de la versión anterior (los datos del usuario están en %LOCALAPPDATA%\NexoraAI, no aquí).
Type: filesandordirs; Name: "{app}\*"

[Files]
Source: "publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"; IconFilename: "{app}\{#AppExe}"; Comment: "Agente de ingeniería de software autónomo"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; IconFilename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent
