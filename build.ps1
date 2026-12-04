# Builds NetBond.exe (tray / background, no console window) and NetBondCli.exe (console) with the C# compiler
# that ships with Windows (.NET Framework 4.x). No SDK or downloads needed.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "csc.exe not found at $csc" }
$src = Get-ChildItem (Join-Path $root 'src') -Filter *.cs | ForEach-Object { $_.FullName }
$refs = @('System.dll','System.Core.dll','System.Drawing.dll','System.Windows.Forms.dll') | ForEach-Object { "/r:$_" }
$common = @('/nologo','/optimize+','/debug-','/warn:4','/platform:anycpu') + $refs

& $csc @common '/target:winexe' "/out:$root\NetBond.exe" @src
if ($LASTEXITCODE -ne 0) { throw 'GUI build failed' }
& $csc @common '/target:exe' '/define:CONSOLE_BUILD' "/out:$root\NetBondCli.exe" @src
if ($LASTEXITCODE -ne 0) { throw 'CLI build failed' }
Write-Host "Built: $root\NetBond.exe and $root\NetBondCli.exe"
