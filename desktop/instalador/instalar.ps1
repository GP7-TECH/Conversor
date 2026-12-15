# Instala o Conversor GP7 na pasta do usuario (sem administrador) e o configura para iniciar com o
# Windows, escondido na bandeja (--segundo-plano), monitorando as pastas.
$ErrorActionPreference = 'Stop'
$destino = Join-Path $env:LOCALAPPDATA 'Programs\Conversor GP7'
$exe = Join-Path $destino 'ConversorDesktop.exe'
Get-Process ConversorDesktop -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500
if (Test-Path $destino) { Remove-Item $destino -Recurse -Force }
New-Item -ItemType Directory -Force $destino | Out-Null
Expand-Archive -Path (Join-Path $PSScriptRoot 'app.zip') -DestinationPath $destino -Force
$shell = New-Object -ComObject WScript.Shell
foreach ($pasta in @([Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('Desktop'))) {
    $atalho = $shell.CreateShortcut((Join-Path $pasta 'Conversor GP7.lnk'))
    $atalho.TargetPath = $exe
    $atalho.WorkingDirectory = $destino
    $atalho.IconLocation = "$exe,0"
    $atalho.Save()
}
Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'Conversor GP7' `
    -Value "`"$exe`" --segundo-plano"
Start-Process $exe
