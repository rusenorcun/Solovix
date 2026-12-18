@echo off
rem Removes this folder from the user PATH (double-click). / Bu klasoru kullanici PATH'inden cikarir.
"%~dp0solovix.exe" path remove
set RC=%ERRORLEVEL%
if "%1"=="" pause
exit /b %RC%
