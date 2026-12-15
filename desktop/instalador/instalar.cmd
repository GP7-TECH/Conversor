@echo off
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0instalar.ps1"
if errorlevel 1 (echo Falha ao instalar o Conversor GP7. & pause)
