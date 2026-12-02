@echo off
rem ????????? dotnet ?????????????/?????
rem ??: tools\dotnet.cmd build .\probe\Probe.csproj -v q --nologo
setlocal
set "ROOT=%~dp0.."
set "DOTNET_CLI_HOME=%ROOT%\.dotnet-home"
set "TMP=%ROOT%\.tmp"
set "TEMP=%ROOT%\.tmp"
set "NUGET_PACKAGES=%ROOT%\.nuget"
set "NUGET_HTTP_CACHE_PATH=%ROOT%\.nuget-http"
set "DOTNET_CLI_TELEMETRY_OPTOUT=1"
set "DOTNET_NOLOGO=1"
set "DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1"
if not exist "%DOTNET_CLI_HOME%" mkdir "%DOTNET_CLI_HOME%"
if not exist "%TMP%" mkdir "%TMP%"
if not exist "%NUGET_PACKAGES%" mkdir "%NUGET_PACKAGES%"
"%ROOT%\.dotnet\dotnet.exe" %*
