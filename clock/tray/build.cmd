@echo off
rem Builds AlchitryClockTray.exe with the C# compiler that ships with Windows
rem (.NET Framework 4). Output goes to %LOCALAPPDATA%\AlchitryClockSync.
setlocal
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set OUT=%LOCALAPPDATA%\AlchitryClockSync
if not exist "%OUT%" mkdir "%OUT%"
"%CSC%" /nologo /target:winexe /optimize+ /out:"%OUT%\AlchitryClockTray.exe" ^
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Management.dll ^
    "%~dp0AlchitryClockTray.cs"
if errorlevel 1 exit /b 1
echo Built %OUT%\AlchitryClockTray.exe
