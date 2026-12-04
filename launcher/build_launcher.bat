@echo off
setlocal
cd /d "%~dp0"
dotnet build GlidepathManager.csproj -c Release -o ..\dist\launcher || exit /b 1
copy /y ..\dist\winmm.dll ..\dist\launcher\winmm.dll >nul
copy /y ..\dist\glidepath-precompile.exe ..\dist\launcher\glidepath-precompile.exe >nul
echo Built ..\dist\launcher\GlidepathManager.exe
