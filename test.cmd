@echo off
setlocal
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
"%CSC%" /nologo /target:exe /platform:anycpu /optimize+ /codepage:65001 /warnaserror+ ^
  /main:SteamFix.SteamFixTests /out:"%~dp0SteamFixTests.exe" "%~dp0src\SteamFix.cs" "%~dp0tests\SteamFixTests.cs"
if errorlevel 1 exit /b 1
"%~dp0SteamFixTests.exe"
exit /b %errorlevel%
