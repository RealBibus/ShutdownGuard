@echo off
chcp 65001 >nul
echo ===========================================
echo   ShutdownGuard Installer Builder
echo ===========================================
echo.

set "SCRIPT_DIR=%~dp0"
set "PUBLISH_DIR=%SCRIPT_DIR%publish"

:: Accept WiX OSMF EULA
set "WIX_OSMF_EULA_ACCEPT=1"

echo [1/3] Publishing application...
if exist "%PUBLISH_DIR%" rmdir /S /Q "%PUBLISH_DIR%"
mkdir "%PUBLISH_DIR%"

:: ЯВНО указываем csproj в текущей папке
set "CSPROJ=%SCRIPT_DIR%ShutdownGuard.csproj"

:: Publish SINGLE FILE self-contained
dotnet publish "%CSPROJ%" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o "%PUBLISH_DIR%"
if errorlevel 1 (
    echo [ERROR] Publish failed!
    pause
    exit /b 1
)

echo.
echo [DEBUG] Files in publish folder:
dir "%PUBLISH_DIR%" /-c

echo.
echo [2/3] Copying additional files...
copy /Y "%SCRIPT_DIR%news.json" "%PUBLISH_DIR%\news.json" >nul 2>nul

echo.
echo [3/3] Building MSI installer...
cd /d "%SCRIPT_DIR%"
wix build -ext WixToolset.UI.wixext -o "ShutdownGuard_Installer.msi" -d PublishDir="%PUBLISH_DIR%" "%SCRIPT_DIR%ShutdownGuard.wxs"
if errorlevel 1 (
    echo [ERROR] MSI build failed!
    pause
    exit /b 1
)

echo.
echo Done! Installer: %SCRIPT_DIR%ShutdownGuard_Installer.msi
echo.
pause