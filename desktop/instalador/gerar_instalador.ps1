# Gera dist\ConversorGP7-Setup-<versão>.exe: publica o app self-contained e empacota com o Inno Setup 6
# (ConversorGP7.iss). Precisa do Inno Setup: winget install --id JRSoftware.InnoSetup -e --scope user
$ErrorActionPreference = 'Stop'
$aqui = $PSScriptRoot
$proj = Join-Path $aqui '..\ConversorDesktop\ConversorDesktop.csproj'
$versao = ([xml](Get-Content $proj)).Project.PropertyGroup.ApplicationDisplayVersion | Where-Object { $_ } | Select-Object -First 1
$publish = Join-Path $aqui 'build\publish'
$dist = Join-Path $aqui 'dist'

$iscc = @(
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { $iscc = (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source }
if (-not $iscc) { throw 'Inno Setup 6 não encontrado. Instale: winget install --id JRSoftware.InnoSetup -e --scope user' }

Remove-Item (Join-Path $aqui 'build') -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $dist | Out-Null

dotnet publish $proj -c Release -f net11.0-windows10.0.19041.0 -r win-x64 --self-contained true `
    -p:WindowsAppSDKSelfContained=true -o $publish
if ($LASTEXITCODE) { throw 'dotnet publish falhou.' }

$argumentos = @("/DVersao=$versao", "/DPublicado=$publish", "/DSaida=$dist", '/Q')
$icone = Join-Path $publish 'appicon.ico'
if (Test-Path $icone) { $argumentos += "/DIcone=$icone" }
& $iscc @argumentos (Join-Path $aqui 'ConversorGP7.iss')
if ($LASTEXITCODE) { throw "O Inno Setup falhou (código $LASTEXITCODE)." }

Get-Item (Join-Path $dist "ConversorGP7-Setup-$versao.exe") | Select-Object FullName, @{n='MB'; e={[math]::Round($_.Length / 1MB, 1)}}
