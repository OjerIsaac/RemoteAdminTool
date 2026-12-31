@echo off
title RemoteAdminTool - Dev Lightweight MSI Host Build
echo Building local Dev Lightweight MSI ^& Web Setup (~2-3 MB) into dist\[today's-date]\msi_dev\...
echo.

powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0BuildMsiForSubAdmin.ps1" -DevMode

echo.
pause
