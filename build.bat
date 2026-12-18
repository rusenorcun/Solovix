@echo off
setlocal enabledelayedexpansion
cd /d "%~dp0"

set NOPAUSE=0
set SELFCONTAINED=false
set NOOFFLINE=0
for %%A in (%*) do (
    if /I "%%~A"=="/nopause" set NOPAUSE=1
    if /I "%%~A"=="/selfcontained" set SELFCONTAINED=true
    if /I "%%~A"=="/nooffline" set NOOFFLINE=1
)
rem Release version (ARP DisplayVersion = winget PackageVersion): set SOLOVIX_VERSION=1.2.3 before running.
set VERPROP=
if not "%SOLOVIX_VERSION%"=="" set VERPROP=-p:Version=%SOLOVIX_VERSION%
set RUNTIME_URL=https://aka.ms/dotnet/11.0/windowsdesktop-runtime-win-x64.exe
set RUNTIME_EXE=.cache\windowsdesktop-runtime-11-win-x64.exe


echo [1/8] Checking .NET SDK...
dotnet --version
if errorlevel 1 (
    echo ERROR: .NET SDK not found. Install .NET 11 SDK.
    exit /b 1
)

echo [2/8] Running test suite...
dotnet test Solovix.sln -c Release --verbosity minimal
if errorlevel 1 (
    echo ERROR: Tests failed.
    exit /b 1
)

echo [3/8] Cleaning staging and output directories...
if exist stage rmdir /s /q stage
if exist output rmdir /s /q output
if exist src\Solovix.Setup\payload.zip del /f /q src\Solovix.Setup\payload.zip
mkdir stage\app
mkdir stage\app\bin
mkdir output\portable
mkdir output\terminal
mkdir stage\wizard

echo [4/8] Publishing Solovix.App, solovix (terminal), solovix-daemon and Solovix.Uninstall...
dotnet publish src\Solovix.App\Solovix.App.csproj -c Release -r win-x64 --self-contained %SELFCONTAINED% %VERPROP% -o stage\app
if errorlevel 1 exit /b 1
rem The SDK drops launchers of the referenced exes next to the app; the real ones live in bin\.
for %%F in (solovix.exe solovix.dll solovix.deps.json solovix.runtimeconfig.json solovix.pdb solovix-daemon.exe solovix-daemon.dll solovix-daemon.deps.json solovix-daemon.runtimeconfig.json solovix-daemon.pdb) do if exist "stage\app\%%F" del /f /q "stage\app\%%F"
if exist stage\app\bin rmdir /s /q stage\app\bin
mkdir stage\app\bin

rem The CLI and the daemon are NativeAOT (one native exe each, no .NET runtime needed). --self-contained true
rem is required: MSBuild would otherwise read this script's SELFCONTAINED variable as SelfContained=false.
dotnet publish src\Solovix.Cli\Solovix.Cli.csproj -c Release -r win-x64 --self-contained true -p:DebugType=none %VERPROP% -o stage\cli
if errorlevel 1 exit /b 1
dotnet publish src\Solovix.Daemon\Solovix.Daemon.csproj -c Release -r win-x64 --self-contained true -p:DebugType=none %VERPROP% -o stage\daemon
if errorlevel 1 exit /b 1
copy /y stage\cli\solovix.exe stage\app\bin\solovix.exe > nul
copy /y stage\daemon\solovix-daemon.exe stage\app\bin\solovix-daemon.exe > nul
copy /y assets\bin\*.* stage\app\bin\ > nul
if not exist stage\app\bin\solovix.exe (
    echo ERROR: solovix.exe was not published.
    exit /b 1
)
if not exist stage\app\bin\solovix-daemon.exe (
    echo ERROR: solovix-daemon.exe was not published.
    exit /b 1
)

dotnet publish src\Solovix.Uninstall\Solovix.Uninstall.csproj -c Release -r win-x64 --self-contained %SELFCONTAINED% -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true %VERPROP% -o stage\uninstall
if errorlevel 1 exit /b 1
copy /y stage\uninstall\Solovix.Uninstall.exe stage\app\Solovix.Uninstall.exe > nul

echo [5/8] Packaging payload and building the setup wizard...
powershell -NoProfile -Command "Compress-Archive -Path 'stage\app\*' -DestinationPath 'src\Solovix.Setup\payload.zip' -Force"
if errorlevel 1 exit /b 1

rem The WPF wizard needs the .NET Desktop Runtime like the app; the launcher below makes sure it is there.
dotnet publish src\Solovix.Setup\Solovix.Setup.csproj -c Release -r win-x64 --self-contained %SELFCONTAINED% -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none %VERPROP% -o stage\wizard
if errorlevel 1 exit /b 1

echo [6/8] Building Solovix-Setup.exe (web) and Solovix-Setup-Offline.exe (NativeAOT launchers)...
dotnet publish src\Solovix.Bootstrapper\Solovix.Bootstrapper.csproj -c Release -r win-x64 --self-contained true -p:WizardExe="%CD%\stage\wizard\Solovix-Setup-Wizard.exe" %VERPROP% -o stage\web
if errorlevel 1 exit /b 1
copy /y stage\web\Solovix-Setup.exe output\Solovix-Setup.exe > nul

if %NOOFFLINE%==1 goto :portable
if not exist .cache mkdir .cache
if not exist "%RUNTIME_EXE%" (
    echo Downloading the .NET 11 Desktop Runtime from Microsoft for the offline package...
    curl -fL --retry 3 -o "%RUNTIME_EXE%.part" "%RUNTIME_URL%"
    if errorlevel 1 (
        echo ERROR: Could not download %RUNTIME_URL%. Build without the offline package: build.bat /nooffline
        exit /b 1
    )
    move /y "%RUNTIME_EXE%.part" "%RUNTIME_EXE%" > nul
)
rem Only a valid Authenticode signature from Microsoft goes into the package.
rem (PSModulePath inherited from PowerShell 7 makes Windows PowerShell load the wrong Security module.)
set "PSModulePath="
powershell -NoProfile -Command "$s = Get-AuthenticodeSignature '%RUNTIME_EXE%'; if ($s.Status -ne 'Valid' -or $s.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation' -or $s.SignerCertificate.Issuer -notmatch '^CN=Microsoft Code Signing PCA') { Write-Host ('ERROR: bad signature on %RUNTIME_EXE%: ' + $s.Status + ' ' + $s.SignerCertificate.Subject); exit 1 }"
if errorlevel 1 (
    del /f /q "%RUNTIME_EXE%" > nul 2>&1
    exit /b 1
)
dotnet publish src\Solovix.Bootstrapper\Solovix.Bootstrapper.csproj -c Release -r win-x64 --self-contained true -p:Offline=true -p:WizardExe="%CD%\stage\wizard\Solovix-Setup-Wizard.exe" -p:RuntimeInstaller="%CD%\%RUNTIME_EXE%" %VERPROP% -o stage\offline
if errorlevel 1 exit /b 1
copy /y stage\offline\Solovix-Setup-Offline.exe output\Solovix-Setup-Offline.exe > nul

:portable
echo [7/8] Copying portable build...
xcopy /e /i /y stage\app\* output\portable\ > nul
del /f /q src\Solovix.Setup\payload.zip > nul 2>&1

echo [8/8] Packaging the terminal edition...
mkdir stage\terminal
copy /y stage\app\bin\*.* stage\terminal\ > nul
copy /y terminal\*.* stage\terminal\ > nul
powershell -NoProfile -Command "Compress-Archive -Path 'stage\terminal\*' -DestinationPath 'output\terminal\solovix-terminal-win-x64.zip' -Force"
if errorlevel 1 exit /b 1

echo.
echo Build complete:
echo   Installer : output\Solovix-Setup.exe          (web: downloads the .NET runtime if needed)
if %NOOFFLINE%==0 echo   Offline   : output\Solovix-Setup-Offline.exe  (carries the .NET runtime)
echo   Portable  : output\portable\Solovix.App.exe
echo   Uninstall : output\portable\Solovix.Uninstall.exe
echo   Terminal  : output\terminal\solovix-terminal-win-x64.zip

if %NOPAUSE%==0 pause
exit /b 0
