@echo off
setlocal
if not "%~2"=="" goto usage
if /i "%~1"=="start" goto run
if /i "%~1"=="stop" goto run
if /i "%~1"=="restart" goto run
if /i "%~1"=="check" goto run
if /i "%~1"=="setup" goto run
:usage
echo Usage: legacyai start ^| stop ^| restart ^| check ^| setup
exit /b 2
:run
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0scripts\legacyai.ps1" -Action "%~1"
exit /b %errorlevel%
