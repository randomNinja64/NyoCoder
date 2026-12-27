@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "source="
if exist "packages\Newtonsoft.Json.13.0.3.nupkg" set "source=--source packages"
dotnet build Tests\NyoCoder.Tests.csproj -c Release %source%
set "result=%errorlevel%"
popd
exit /b %result%
