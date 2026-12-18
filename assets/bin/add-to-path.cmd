@echo off
rem Adds this folder to the user PATH (double-click). / Bu klasoru kullanici PATH'ine ekler.
"%~dp0solovix.exe" path add
set RC=%ERRORLEVEL%
if "%1"=="" pause
exit /b %RC%
