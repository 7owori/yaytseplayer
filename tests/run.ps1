$ErrorActionPreference = 'Stop'
Push-Location (Split-Path -Parent $PSScriptRoot)
$program = Join-Path $env:TEMP ('PreviewTests-' + [Guid]::NewGuid().ToString('N') + '.exe')
try {
    $framework = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319'
    $refs = @('System','System.Core','System.Windows.Forms','System.Drawing','System.Web.Extensions',
              'System.IO.Compression','System.IO.Compression.FileSystem','System.Xaml',
              'Microsoft.Web.WebView2.Core','Microsoft.Web.WebView2.WinForms') | ForEach-Object { "/r:$_.dll" }
    $refs += "/r:$framework\WPF\WindowsBase.dll", "/r:$framework\WPF\PresentationCore.dll"
    & "$framework\csc.exe" /nologo /target:exe /platform:x64 /optimize+ /main:YaytsePlayer.PreviewTests "/out:$program" @refs src\*.cs tests\PreviewTests.cs
    if ($LASTEXITCODE) { throw 'Compile failed' }
    & $program
    if ($LASTEXITCODE) { throw 'Test failed' }
} finally {
    if (Test-Path -LiteralPath $program) { Remove-Item -LiteralPath $program }
    Pop-Location
}
