@echo off
setlocal
cd /d "%~dp0"
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe

echo [1/4] Building YaytsePlayer.exe...
call build.bat
if errorlevel 1 exit /b 1

echo [2/4] Building Uninstall.exe...
"%CSC%" /nologo /target:winexe /platform:x64 /optimize+ ^
  /out:Uninstall.exe ^
  /win32icon:assets\icon.ico ^
  /win32manifest:src\app.manifest ^
  /r:System.dll ^
  /r:System.Core.dll ^
  /r:System.Windows.Forms.dll ^
  installer\Uninstall.cs
if errorlevel 1 exit /b 1

echo [3/5] Packing payload.zip and YaytsePlayer-Update.zip...
if exist installer\payload.zip del /f /q installer\payload.zip
if exist YaytsePlayer-Update.zip del /f /q YaytsePlayer-Update.zip
powershell -NoProfile -Command ^
  "Add-Type -AssemblyName System.IO.Compression.FileSystem; " ^
  "$stage = 'installer\_stage'; $upd = 'installer\_upd'; " ^
  "if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }; " ^
  "if (Test-Path $upd) { Remove-Item $upd -Recurse -Force }; " ^
  "New-Item -ItemType Directory -Force -Path $stage, ($stage + '\assets'), ($stage + '\ui\fonts'), $upd, ($upd + '\assets'), ($upd + '\ui\fonts') | Out-Null; " ^
  "Copy-Item 'YaytsePlayer.exe','Uninstall.exe','libmpv-2.dll','Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.WinForms.dll','WebView2Loader.dll' $stage; " ^
  "Copy-Item 'assets\icon.ico','assets\logo.png','assets\logo.svg','assets\icon_audio.ico','assets\logo_audio.png','assets\logo_audio.svg' ($stage + '\assets'); " ^
  "Copy-Item 'ui\ui.html' ($stage + '\ui'); " ^
  "Copy-Item 'ui\fonts\*.ttf' ($stage + '\ui\fonts'); " ^
  "Copy-Item 'YaytsePlayer.exe','Uninstall.exe','Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.WinForms.dll','WebView2Loader.dll' $upd; " ^
  "Copy-Item 'assets\icon.ico','assets\logo.png','assets\logo.svg','assets\icon_audio.ico','assets\logo_audio.png','assets\logo_audio.svg' ($upd + '\assets'); " ^
  "Copy-Item 'ui\ui.html' ($upd + '\ui'); " ^
  "Copy-Item 'ui\fonts\*.ttf' ($upd + '\ui\fonts'); " ^
  "[System.IO.Compression.ZipFile]::CreateFromDirectory($stage, 'installer\payload.zip', [System.IO.Compression.CompressionLevel]::Optimal, $false); " ^
  "[System.IO.Compression.ZipFile]::CreateFromDirectory($upd, 'YaytsePlayer-Update.zip', [System.IO.Compression.CompressionLevel]::Optimal, $false); " ^
  "Remove-Item $stage, $upd -Recurse -Force -ErrorAction SilentlyContinue"
if errorlevel 1 exit /b 1

echo [4/5] Building YaytsePlayer-Setup.exe...
"%CSC%" /nologo /target:winexe /platform:x64 /optimize+ ^
  /out:YaytsePlayer-Setup.exe ^
  /win32icon:assets\icon.ico ^
  /win32manifest:src\app.manifest ^
  /resource:installer\payload.zip,payload.zip ^
  /resource:assets\icon.ico,icon.ico ^
  /resource:assets\logo.png,logo.png ^
  /r:System.dll ^
  /r:System.Core.dll ^
  /r:System.Drawing.dll ^
  /r:System.Windows.Forms.dll ^
  /r:System.IO.Compression.dll ^
  /r:System.IO.Compression.FileSystem.dll ^
  installer\Setup.cs
if errorlevel 1 exit /b 1

echo [5/5] Creating compatibility copy YaytsePlayer-Setup-1.0.exe...
copy /y YaytsePlayer-Setup.exe YaytsePlayer-Setup-1.0.exe >nul
del /f /q installer\payload.zip
echo SUCCESS: YaytsePlayer-Setup.exe and YaytsePlayer-Update.zip built!
