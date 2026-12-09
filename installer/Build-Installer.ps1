param(
    [string]$Dotnet = 'dotnet',
    [string]$GameDir = 'C:\Program Files (x86)\Steam\steamapps\common\Cataclismo'
)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'

& $Dotnet build (Join-Path $project 'CataclismoMP.csproj') -c Release "-p:GameDir=$GameDir" --nologo
if ($LASTEXITCODE -ne 0) { throw 'The mod build failed.' }

$dll = Join-Path $project 'bin\Release\net6.0\CataclismoMP.dll'
$output = Join-Path $project 'bin\installer'
New-Item -Path $output -ItemType Directory -Force | Out-Null
$setup = Join-Path $output 'CataclismoMP-Setup.exe'

& $compiler /nologo /target:winexe /platform:x64 /optimize+ "/out:$setup" "/resource:$dll,CataclismoMP.dll" `
    /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll (Join-Path $PSScriptRoot 'Setup.cs')
if ($LASTEXITCODE -ne 0) { throw 'The installer build failed.' }
Get-Item -LiteralPath $setup
