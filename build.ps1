# Compile Immich Drive avec le compilateur C# fourni avec Windows (aucune installation nécessaire).
# .\build.ps1          produit dist\ImmichDrive.exe
# .\build.ps1 -Tests   produit aussi dist\tests\Tests.exe ; -Out <dossier> change la destination
param([switch]$Tests, [string]$Out = (Join-Path $PSScriptRoot 'dist'))
$ErrorActionPreference = 'Stop'
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$md = "$env:WINDIR\System32\WinMetadata"
$src = Join-Path $PSScriptRoot 'src'
$dist = $Out

$refs = @('System.dll', 'System.Core.dll', 'System.Net.Http.dll', 'System.Web.Extensions.dll', 'System.Security.dll', 'System.Xaml.dll',
    'System.Windows.Forms.dll', 'System.Drawing.dll', 'System.Runtime.dll', 'System.Threading.Tasks.dll', 'System.IO.dll', 'System.Xml.dll',
    'System.Runtime.InteropServices.WindowsRuntime.dll', 'WPF\PresentationFramework.dll', 'WPF\PresentationCore.dll', 'WPF\WindowsBase.dll' | ForEach-Object { "/r:$fw\$_" })
$refs += @('Windows.Storage.winmd', 'Windows.Foundation.winmd', 'Windows.Security.winmd' | ForEach-Object { "/r:$md\$_" })
$common = @('/nologo', '/noconfig', '/codepage:65001', '/platform:x64', '/optimize+', '/warn:4', '/nowarn:1701,1702', "/win32manifest:$src\app.manifest") + $refs

function Invoke-Compiler([string[]]$arguments) {
    & "$fw\csc.exe" $arguments
    if ($LASTEXITCODE -ne 0) { throw "La compilation a échoué." }
}

New-Item -ItemType Directory -Force $dist | Out-Null
$code = Get-ChildItem $src -Filter *.cs | ForEach-Object { $_.FullName }
Invoke-Compiler ($common + @('/target:winexe', "/out:$dist\ImmichDrive.exe", "/win32icon:$PSScriptRoot\assets\app.ico",
    "/resource:$src\MainWindow.xaml,MainWindow.xaml", "/resource:$PSScriptRoot\assets\app.ico,app.ico") + $code)
Write-Output "OK : $dist\ImmichDrive.exe"

if ($Tests) {
    New-Item -ItemType Directory -Force "$dist\tests" | Out-Null
    $code = $code | Where-Object { $_ -notmatch '\\(App|MainWindow|About)\.cs$' }
    Invoke-Compiler ($common + @('/target:exe', "/out:$dist\tests\Tests.exe") + $code + (Get-ChildItem "$PSScriptRoot\tests" -Filter *.cs | ForEach-Object { $_.FullName }))
    Write-Output "OK : $dist\tests\Tests.exe"
}
