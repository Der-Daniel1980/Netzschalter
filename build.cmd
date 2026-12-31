@echo off
rem Baut Netzschalter.exe mit dem Compiler, der in Windows enthalten ist.
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 /warnaserror /out:Netzschalter.exe /win32icon:app.ico /win32manifest:app.manifest /r:Microsoft.CSharp.dll,System.Core.dll,System.Drawing.dll,System.Windows.Forms.dll,System.Web.Extensions.dll Version.cs App.cs Updater.cs Suche.cs Verkehr.cs Firewall.cs
