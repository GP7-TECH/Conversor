@echo off
rem Botao publicar: sobe o conversor no GitHub e na VPS (ver infra\publicar.ps1).
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0..\infra\publicar.ps1" -Projeto conversor %*
pause
