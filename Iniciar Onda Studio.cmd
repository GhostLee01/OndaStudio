@echo off
rem Compila (solo lo que cambió) y abre Onda Studio en modo Release.
cd /d "%~dp0"
echo Preparando Onda Studio... (la primera vez tarda un minuto)
dotnet build src\OndaStudio.App -c Release -p:Platform=x64 -v:q -nologo
if errorlevel 1 (
  echo.
  echo No se pudo compilar. Revisa los mensajes de arriba.
  pause
  exit /b 1
)
for /f "delims=" %%i in ('dotnet msbuild src\OndaStudio.App -nologo -p:Configuration=Release -p:Platform=x64 -getProperty:TargetDir') do set "OUT=%%i"
start "" "%OUT%OndaStudio.exe"
