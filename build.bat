@echo off
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:anycpu /optimize+ /codepage:65001 /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /out:ChzzkAdSkip.exe src\Program.cs
if errorlevel 1 (echo BUILD FAILED & exit /b 1)
echo BUILD OK: ChzzkAdSkip.exe
