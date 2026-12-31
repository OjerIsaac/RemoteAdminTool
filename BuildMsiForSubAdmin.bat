@echo off
title RemoteAdminTool - Build Lightweight MSI Package for Sub-Admin
echo ========================================================================
echo   RemoteAdminTool - Build Lightweight MSI ^& Web Setup (~2.7 MB)
echo ========================================================================
echo.
echo Creates a turnkey Sub-Admin folder containing:
echo   - Viewer.exe                     (Open on Admin PC)
echo   - Install_Host_On_Client_PC.exe  (~2.7 MB - Double-click on Client PCs)
echo   - README_FOR_SUBADMIN.txt        (Full login ^& feature guide)
echo   - IT_MSI_Only\RemoteAdminHost.msi (~1.0 MB - Intune/GPO silent deploy)
echo.

set /p TENANT_NAME="Enter Sub-Admin / Company Name (e.g. AcmeCorp): "
set /p LICENSE_KEY="Paste Tenant License Key: "
set /p HOST_TOKEN="Paste Tenant Host Token: "
set /p ADMIN_TOKEN="Paste Tenant Admin Token (optional, for README_FOR_SUBADMIN.txt): "

if "%LICENSE_KEY%"=="" (
    echo ERROR: License Key is required.
    pause
    exit /b 1
)
if "%HOST_TOKEN%"=="" (
    echo ERROR: Host Token is required.
    pause
    exit /b 1
)

powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0BuildMsiForSubAdmin.ps1" -TenantName "%TENANT_NAME%" -LicenseKey "%LICENSE_KEY%" -HostToken "%HOST_TOKEN%" -AdminToken "%ADMIN_TOKEN%"

echo.
pause
