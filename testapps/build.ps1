# Builds the zoo's apps (testapps/README.md) into testapps\bin\<App>\.
#   testapps\build.ps1             every app
#   testapps\build.ps1 wpf,web     some of them: win32, wpf, winui, web, drawn, tk, qt
param([string[]]$Only)

$ErrorActionPreference = 'Stop'
$Only = @($Only | ForEach-Object { $_ -split ',' } | Where-Object { $_ })
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$bin = Join-Path $here 'bin'
function Want($name) { -not $Only -or $Only -contains $name }

function Build-DotNetApp($dir, $name, $extra) {
    Write-Host "== $name"
    & dotnet build (Join-Path $here "$dir\$name.csproj") -c Release -o (Join-Path $bin $name) -v q @extra
    if ($LASTEXITCODE) { throw "$name failed" }
}

if (Want 'wpf')   { Build-DotNetApp 'wpf' 'ZooWpf' @() }
if (Want 'drawn') { Build-DotNetApp 'drawn' 'ZooDrawn' @() }
if (Want 'web')   { Build-DotNetApp 'web' 'ZooWeb' @() }
if (Want 'winui') { Build-DotNetApp 'winui' 'ZooWinUI' @('-p:Platform=x64') }

if (Want 'win32') {
    Write-Host '== ZooWin32'
    $installer = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"
    $vs = & "$installer\vswhere.exe" -latest -products * -property installationPath
    # vcvars asks vswhere too, by name
    $env:PATH = "$installer;$env:PATH"
    $out = Join-Path $bin 'ZooWin32'
    New-Item -ItemType Directory -Force $out | Out-Null
    $src = Join-Path $here 'win32\zoo_win32.cpp'
    cmd /c "`"$vs\VC\Auxiliary\Build\vcvars64.bat`" >nul && cl /nologo /O2 /EHsc /utf-8 /Fe:`"$out\ZooWin32.exe`" /Fo:`"$out\\`" `"$src`" user32.lib gdi32.lib /link /SUBSYSTEM:WINDOWS"
    if ($LASTEXITCODE) { throw 'ZooWin32 failed' }
}

# a Python app gets an exe of its own name: pythonw.exe copied into a venv's root, where pyvenv.cfg makes it that
# venv's interpreter — the robot tells it from any other Python program by the process name
function PythonApp($name, $packages) {
    Write-Host "== $name"
    $out = Join-Path $bin $name
    $base = (& python -c "import sys; print(sys.base_prefix)").Trim()
    if (-not (Test-Path (Join-Path $out 'pyvenv.cfg'))) { & python -m venv $out; if ($LASTEXITCODE) { throw "$name venv failed" } }
    if ($packages) { & (Join-Path $out 'Scripts\python.exe') -m pip install -q --disable-pip-version-check @packages; if ($LASTEXITCODE) { throw "$name pip failed" } }
    Copy-Item (Join-Path $base 'pythonw.exe') (Join-Path $out "$name.exe") -Force
    foreach ($dll in Get-ChildItem $base -Filter 'python*.dll') { Copy-Item $dll.FullName $out -Force }
    foreach ($dll in Get-ChildItem $base -Filter 'vcruntime*.dll') { Copy-Item $dll.FullName $out -Force }
}

if (Want 'tk') { PythonApp 'ZooTk' @() }
if (Want 'qt') { PythonApp 'ZooQt' @('PySide6-Essentials') }

Write-Host 'done'
