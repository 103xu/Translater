param([string]$PackageDirectory = $PSScriptRoot)

$ErrorActionPreference = 'Stop'
$package = (Resolve-Path -LiteralPath $PackageDirectory).Path
$destination = Join-Path ([Environment]::GetFolderPath('UserProfile')) 'Apps\Huayi'
$exe = Join-Path $destination 'Translater.exe'
$source = Get-Item -LiteralPath (Join-Path $package 'Translater.exe')
$fonts = Get-Item -LiteralPath (Join-Path $package 'fonts')
foreach ($name in 'Ubuntu-R.ttf', 'NotoSansCJKsc-Regular.otf', 'LICENCE.txt', 'Noto-LICENSE.txt') {
    if (!(Test-Path -LiteralPath (Join-Path $fonts.FullName $name) -PathType Leaf)) { throw "Missing fonts/$name" }
}
if ($package -ne $destination) {
    if (Get-Process -Name Translater -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }) {
        throw '请先从托盘退出正在运行的划译，再安装更新。'
    }
    [void][IO.Directory]::CreateDirectory($destination)
    Copy-Item -LiteralPath $fonts.FullName -Destination $destination -Recurse -Force
    Copy-Item -LiteralPath (Join-Path $package 'README.txt') -Destination $destination -Force
    Copy-Item -LiteralPath (Join-Path $package 'Huayi.ico') -Destination $destination -Force
    $pending = Join-Path $destination 'Translater.update.tmp'
    Copy-Item -LiteralPath $source.FullName -Destination $pending -Force
    if ((Get-FileHash -LiteralPath $source.FullName).Hash -ne (Get-FileHash -LiteralPath $pending).Hash) {
        throw '程序文件校验失败。'
    }
    if (Test-Path -LiteralPath $exe) { [IO.File]::Replace($pending, $exe, [Management.Automation.Language.NullString]::Value) }
    else { [IO.File]::Move($pending, $exe) }
}
$shell = New-Object -ComObject WScript.Shell
foreach ($folder in 'DesktopDirectory', 'Programs') {
    $shortcut = $shell.CreateShortcut((Join-Path ([Environment]::GetFolderPath($folder)) '划译.lnk'))
    $shortcut.TargetPath = $exe
    $shortcut.WorkingDirectory = $destination
    $shortcut.Arguments = ''
    $shortcut.IconLocation = (Join-Path $destination 'Huayi.ico') + ',0'
    $shortcut.Description = '打开划译，启用桌面划词翻译'
    $shortcut.Save()
}
$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
if (Get-ItemProperty -LiteralPath $run -Name HuayiTranslater -ErrorAction SilentlyContinue) {
    Set-ItemProperty -LiteralPath $run -Name HuayiTranslater -Value ('"' + $exe + '" --login')
}
Write-Output $exe
