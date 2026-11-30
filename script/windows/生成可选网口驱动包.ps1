[CmdletBinding()]
param(
    [string]$OutputDirectory,
    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if (!$OutputDirectory) { $OutputDirectory = Join-Path $repo 'artifacts/native-plc' }
$out = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

function New-DriverPackage([string]$Name) {
    $project = Join-Path $repo "src/$Name"
    $arguments = @('build', (Join-Path $project "$Name.csproj"), '-c', 'Release', '--nologo')
    if ($NoRestore) { $arguments += '--no-restore' }
    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $Name" }

    $release = Join-Path $project 'bin/Release/net10.0'
    $files = [ordered]@{}
    foreach ($file in @("$Name.dll", "$Name.ipc-driver.json")) {
        $files[$file] = (Get-Item -LiteralPath (Join-Path $release $file)).FullName
    }
    if ($Name -eq 'IPC.Gateway.EquipmentEventPlugins') {
        foreach ($notice in Get-ChildItem -LiteralPath (Join-Path $project 'licenses') -File) {
            $files["licenses/$($notice.Name)"] = $notice.FullName
        }
    } else {
        foreach ($file in @('bridge.cpp', 'CMakeLists.txt')) {
            $files["sdk-bridge/$file"] = (Get-Item -LiteralPath (Join-Path $project "Focas/bridge/$file")).FullName
        }
    }
    $destination = Join-Path $out "$Name.zip"
    $temporary = Join-Path $out (".$Name-" + [Guid]::NewGuid().ToString('N') + '.zip')
    try {
        $archive = [IO.Compression.ZipFile]::Open($temporary, [IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($item in $files.GetEnumerator()) {
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                    $archive, $item.Value, $item.Key, [IO.Compression.CompressionLevel]::Optimal)
            }
        } finally { $archive.Dispose() }
        if ([IO.File]::Exists($destination)) {
            [IO.File]::Replace($temporary, $destination, [System.Management.Automation.Language.NullString]::Value)
        } else {
            [IO.File]::Move($temporary, $destination)
        }
        Get-FileHash -LiteralPath $destination -Algorithm SHA256
    } finally {
        if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
    }
}

New-DriverPackage 'IPC.Gateway.NativePlcPlugins'
New-DriverPackage 'IPC.Gateway.EquipmentEventPlugins'
