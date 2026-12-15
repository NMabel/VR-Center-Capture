@echo off
cd /d "%~dp0"
dotnet build VRCenterCapture.csproj -c Release -v q || (
  pause
  exit /b 1
)
dotnet "bin\Release\net8.0-windows10.0.19041.0\VRCenterCapture.dll" %*
