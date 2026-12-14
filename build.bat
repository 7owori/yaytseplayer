@echo off
setlocal
cd /d "%~dp0"
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
"%CSC%" /nologo /target:winexe /platform:x64 /optimize+ ^
  /out:YaytsePlayer.exe ^
  /win32icon:assets\icon.ico ^
  /win32manifest:src\app.manifest ^
  /r:System.dll ^
  /r:System.Core.dll ^
  /r:System.Drawing.dll ^
  /r:System.Windows.Forms.dll ^
  /r:System.Web.Extensions.dll ^
  /r:System.IO.Compression.dll ^
  /r:System.IO.Compression.FileSystem.dll ^
  /r:System.Xaml.dll ^
  /r:C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF\WindowsBase.dll ^
  /r:C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF\PresentationCore.dll ^
  /r:Microsoft.Web.WebView2.Core.dll ^
  /r:Microsoft.Web.WebView2.WinForms.dll ^
  src\Program.cs src\SettingsStore.cs src\MpvEngine.cs src\AudioSpectrum.cs src\PhotoTools.cs src\DocumentPreview.cs src\UpdateManager.cs src\QuickLook.cs src\PlayerForm.cs
if errorlevel 1 exit /b 1
echo Build succeeded: YaytsePlayer.exe
