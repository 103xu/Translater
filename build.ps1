param([string]$OutputDirectory = (Join-Path $PSScriptRoot 'dist'), [switch]$Smoke)

$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
[void][IO.Directory]::CreateDirectory($output)
$binary = Join-Path $output 'Translater.exe'
$names = 'Program.cs', 'Settings.cs', 'Popup.cs', 'PopupPlacement.cs', 'Capture.cs', 'DeepSeek.cs', 'Credentials.cs', 'AppFonts.cs'
$sources = $names | ForEach-Object { Join-Path $PSScriptRoot $_ }
$options = @('/nologo', '/target:winexe', '/platform:x64', '/langversion:5', '/optimize+', '/codepage:65001',
    "/out:$binary", "/win32icon:$PSScriptRoot\Translater.ico", "/win32manifest:$PSScriptRoot\app.manifest",
    "/resource:$PSScriptRoot\SettingsView.xaml,Translater.SettingsView.xaml", "/resource:$PSScriptRoot\Translater.ico,Translater.Icon")
$references = 'System.Windows.Forms.dll', 'System.Drawing.dll', 'System.Net.Http.dll', 'System.Web.Extensions.dll',
    'WPF\UIAutomationClient.dll', 'WPF\UIAutomationTypes.dll', 'WPF\WindowsBase.dll', 'WPF\PresentationCore.dll', 'WPF\PresentationFramework.dll', 'WPF\WindowsFormsIntegration.dll', 'System.Xaml.dll'
$options += $references | ForEach-Object { '/reference:' + (Join-Path $framework $_) }
& $compiler @options @sources
if ($LASTEXITCODE -ne 0) { throw 'C# compilation failed.' }
Copy-Item -Path (Join-Path $PSScriptRoot 'assets/fonts') -Destination $output -Recurse -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'install.ps1') -Destination $output -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Translater.ico') -Destination (Join-Path $output 'Huayi.ico') -Force
$readme = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'README.md'))
$guide = ($readme -split '(?m)^## 构建', 2)[0].Trim().Replace('`', '') -replace '(?m)^#{1,2} ', ''
[IO.File]::WriteAllText((Join-Path $output 'README.txt'), $guide)
Write-Output $binary
if ($Smoke) {
    $testOptions = $options | Where-Object { $_ -notmatch '^/(out|target):' }
    & $compiler @testOptions /target:exe /main:Smoke "/out:$output\Smoke.exe" @sources (Join-Path $PSScriptRoot 'tests/Smoke.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Smoke test compilation failed.' }
}
