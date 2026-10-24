@echo off
chcp 65001 >nul

echo ========================================
echo  ShutdownGuard C++ Plugin Builder
echo ========================================
echo.

set "VSWHERE=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe"
set "VCVARS="

if exist "%VSWHERE%" (
    for /f "usebackq tokens=*" %%i in (`"%VSWHERE%" -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do (
        set "VCVARS=%%i\VC\Auxiliary\Build\vcvars64.bat"
    )
)

if not exist "%VCVARS%" (
    echo [ERROR] Visual Studio C++ tools not found!
    echo Install "Desktop development with C++" workload.
    pause
    exit /b 1
)

call "%VCVARS%"

echo [1/2] Building C++ plugin...
cl.exe /O2 /W3 /EHsc /MD /LD /FeShutdownGuardPlugin.dll ShutdownGuardPlugin.cpp ^
    /link taskschd.lib comsuppw.lib ole32.lib oleaut32.lib

if %ERRORLEVEL% neq 0 (
    echo [ERROR] C++ plugin build failed!
    pause
    exit /b 1
)

echo [2/2] Building C# app...
dotnet build -c Release

if %ERRORLEVEL% neq 0 (
    echo [ERROR] C# build failed!
    pause
    exit /b 1
)

echo.
echo ========================================
echo  Build completed successfully!
echo  Output: bin\Release\net8.0-windows\
echo ========================================
pause