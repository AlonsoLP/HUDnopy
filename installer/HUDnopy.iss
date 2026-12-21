; -----------------------------------------------------------------------------
; Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
; File:        installer/HUDnopy.iss
; Author:      AlonsoLP
; Copyright:   Copyright (c) 2026 AlonsoLP
; License:     GPL-3.0-only (see LICENSE file in the repository root)
; Description: Inno Setup 6 per-user Windows x64 installer script for HUDnopy.
; -----------------------------------------------------------------------------

#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif

#ifndef MyAppTag
  #define MyAppTag "v" + MyAppVersion
#endif

#ifndef PublishDir
  #define PublishDir "..\publish\win-x64"
#endif

#define DashPos Pos("-", MyAppVersion)
#if DashPos > 0
  #define MyAppBaseVersion Copy(MyAppVersion, 1, DashPos - 1)
#else
  #define MyAppBaseVersion MyAppVersion
#endif
#define MyAppVersionNumeric MyAppBaseVersion + ".0"

#define MyAppName "HUDnopy"
#define MyAppPublisher "AlonsoLP"
#define MyAppURL "https://github.com/AlonsoLP/HUDnopy"
#define MyAppExeName "HUDnopy.exe"

[Setup]
AppId={{8D6B4F39-7E12-4A4E-B7F9-2B9E44C3A108}
AppMutex=HUDnopy_8D6B4F39-7E12-4A4E-B7F9-2B9E44C3A108
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
VersionInfoVersion={#MyAppVersionNumeric}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
MinVersion=10.0.14393
; Per-user installation (%LocalAppData%\Programs\HUDnopy) avoids UAC prompts
; and ensures config.json and web-certificate.dat remain writable next to the executable.
PrivilegesRequired=lowest
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
LicenseFile=..\LICENSE
SetupIconFile=..\HUDnopy.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
OutputDir=Output
OutputBaseFilename={#MyAppName}-{#MyAppTag}-Setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "french"; MessagesFile: "compiler:Languages\French.isl"
Name: "german"; MessagesFile: "compiler:Languages\German.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "brazilianportuguese"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"

[CustomMessages]
english.RemoveUserDataPrompt=Do you also want to remove personal HUDnopy configuration, local SQLite databases, pairing TLS certificates, logs, cAPI tokens, and downloaded Piper/Whisper data?
spanish.RemoveUserDataPrompt=¿Deseas eliminar también la configuración personal de HUDnopy, las bases de datos SQLite locales, certificados TLS emparejados, registros, tokens de Frontier cAPI y los datos descargados de Piper/Whisper?
french.RemoveUserDataPrompt=Voulez-vous également supprimer la configuration personnelle HUDnopy, les bases de données SQLite locales, les certificats TLS appairés, les journaux, les jetons cAPI et les données Piper/Whisper téléchargées ?
german.RemoveUserDataPrompt=Möchten Sie auch die persönliche HUDnopy-Konfiguration, lokale SQLite-Datenbanken, gekoppelte TLS-Zertifikate, Protokolle, cAPI-Token und heruntergeladene Piper/Whisper-Daten entfernen?
russian.RemoveUserDataPrompt=Удалить также личную конфигурацию HUDnopy, локальные базы данных SQLite, сопряжённые TLS-сертификаты, журналы, токены Frontier cAPI и загруженные данные Piper/Whisper?
brazilianportuguese.RemoveUserDataPrompt=Você também deseja remover a configuração pessoal do HUDnopy, bancos de dados SQLite locais, certificados TLS pareados, logs, tokens da cAPI e os dados baixados do Piper/Whisper?

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
; Clean obsolete binaries, runtime subtrees, and Web HUD modules on upgrade while preserving config.json* and web-certificate.dat.
Type: filesandordirs; Name: "{app}\Web"
Type: filesandordirs; Name: "{app}\runtimes"
Type: files; Name: "{app}\*.dll"
Type: files; Name: "{app}\*.pdb"
Type: files; Name: "{app}\Audio\alert-sound-library.json"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[UninstallDelete]
; Keep config.json* and web-certificate.dat on default uninstall/reinstall so paired tablets remain trusted.
Type: files; Name: "{app}\*.tmp"

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  LocalDataDir: string;
  RoamingDataDir: string;
begin
  if (CurUninstallStep = usPostUninstall) and (not UninstallSilent) then
  begin
    LocalDataDir := ExpandConstant('{localappdata}\HUDnopy');
    RoamingDataDir := ExpandConstant('{userappdata}\HUDnopy');
    if MsgBox(
      ExpandConstant('{cm:RemoveUserDataPrompt}'),
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
    begin
      DeleteFile(ExpandConstant('{app}\config.json'));
      DeleteFile(ExpandConstant('{app}\config.json.bak'));
      DeleteFile(ExpandConstant('{app}\web-certificate.dat'));
      if DirExists(LocalDataDir) then
        DelTree(LocalDataDir, True, True, True);
      if DirExists(RoamingDataDir) then
        DelTree(RoamingDataDir, True, True, True);
      RemoveDir(ExpandConstant('{app}\Audio'));
      RemoveDir(ExpandConstant('{app}'));
    end;
  end;
end;
