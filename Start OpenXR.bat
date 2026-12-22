@echo off
setlocal
dotnet "%~dp0VRMirrorTools.dll" --launch-openxr %*
if errorlevel 1 pause
