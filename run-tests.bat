@echo off
setlocal
call "%~dp0build-tests.bat" || exit /b 1
"%~dp0Tests\bin\Release\net48\NyoCoder.Tests.exe" %*
exit /b %errorlevel%
