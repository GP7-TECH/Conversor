; Instalador do Conversor GP7 (Inno Setup 6). Gerado por gerar_instalador.ps1, que publica o app e chama:
;   ISCC.exe /DVersao=1.3 /DPublicado=<build\publish> /DSaida=<dist> [/DIcone=<appicon.ico>] ConversorGP7.iss
;
; Instala na pasta do usuário, sem administrador, no mesmo lugar do instalador antigo (IExpress):
; quem já tem o Conversor recebe a atualização por cima. Inicia com o Windows escondido na bandeja
; (--segundo-plano), monitorando as pastas. Os dados (preferências, login) ficam fora de {app} e sobrevivem
; à atualização e à desinstalação.
; Silencioso (atualização automática): ConversorGP7-Setup-<versão>.exe /VERYSILENT /SUPPRESSMSGBOXES

#ifndef Versao
  #error Passe a versão: /DVersao=1.3
#endif
#ifndef Publicado
  #error Passe a pasta do dotnet publish: /DPublicado=...
#endif
#ifndef Saida
  #define Saida "dist"
#endif

#define Nome "Conversor GP7"
#define Exe "ConversorDesktop.exe"

[Setup]
; Não mude o AppId: é por ele que o Windows reconhece atualização e desinstalação.
AppId={{6F1C2B7E-4D3A-4E8B-9A51-0C7D2E3F4A10}
AppName={#Nome}
AppVersion={#Versao}
AppVerName={#Nome} {#Versao}
AppPublisher=GP7 Distribuidora
VersionInfoVersion={#Versao}
VersionInfoProductName={#Nome}
DefaultDirName={localappdata}\Programs\{#Nome}
DefaultGroupName={#Nome}
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#Saida}
OutputBaseFilename=ConversorGP7-Setup-{#Versao}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\{#Exe}
UninstallDisplayName={#Nome}
; O app fica na bandeja: o [Code] abaixo o encerra antes de copiar (o Restart Manager não o vê fechar sozinho).
CloseApplications=no
#ifdef Icone
SetupIconFile={#Icone}
#endif

[Languages]
Name: "ptbr"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"

[Tasks]
Name: "atalhodesktop"; Description: "Criar atalho na Área de Trabalho"; GroupDescription: "Atalhos:"
Name: "iniciarwindows"; Description: "Iniciar com o Windows (na bandeja, monitorando as pastas)"; GroupDescription: "Inicialização:"

[InstallDelete]
; Como o instalador antigo: a pasta do app é trocada inteira, sem DLL de versão anterior sobrando.
Type: filesandordirs; Name: "{app}\*"

[Files]
Source: "{#Publicado}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\{#Nome}"; Filename: "{app}\{#Exe}"; WorkingDir: "{app}"
Name: "{userdesktop}\{#Nome}"; Filename: "{app}\{#Exe}"; WorkingDir: "{app}"; Tasks: atalhodesktop

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#Nome}"; \
    ValueData: """{app}\{#Exe}"" --segundo-plano"; Tasks: iniciarwindows; Flags: uninsdeletevalue

[Run]
; Também roda na instalação silenciosa (atualização automática): o app volta a funcionar sozinho.
Filename: "{app}\{#Exe}"; Description: "Abrir o {#Nome}"; Flags: nowait postinstall

[Code]
procedure EncerrarConversor;
var
  Codigo: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#Exe}', '', SW_HIDE, ewWaitUntilTerminated, Codigo);
  Sleep(500);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  EncerrarConversor;
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  // Desmarcada a inicialização com o Windows numa atualização: tira a entrada da instalação anterior.
  if (CurStep = ssPostInstall) and not WizardIsTaskSelected('iniciarwindows') then
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', '{#Nome}');
end;

function InitializeUninstall(): Boolean;
begin
  EncerrarConversor;
  Result := True;
end;
