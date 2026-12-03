[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'linux-x64')]
    [string[]]$Runtime = @('win-x64', 'linux-x64'),

    [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')]
    [string]$Version = '1.0.0',

    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../../artifacts/ai-plugins')
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '../../src/IPC.Gateway.ExcelPlugin/IPC.Gateway.ExcelPlugin.csproj'
$destination = [IO.Path]::GetFullPath($OutputDirectory)
[IO.Directory]::CreateDirectory($destination) | Out-Null

foreach ($target in $Runtime) {
    $stem = "ipc-xlsx-$Version-$target"
    $stageName = '.excel-plugin-' + [guid]::NewGuid().ToString('N')
    $stage = [IO.Path]::GetFullPath((Join-Path $destination $stageName))
    $zip = Join-Path $destination "$stem.zip"
    $pendingZip = Join-Path $destination "$stageName.zip"
    try {
        dotnet publish $project --configuration Release --runtime $target --self-contained false --output $stage
        if ($LASTEXITCODE -ne 0) {
            throw "Could not publish the Excel plugin for $target."
        }

        $executable = 'IPC.Gateway.ExcelPlugin'
        if ($target -eq 'win-x64') {
            $executable += '.exe'
        }
        $manifest = [ordered]@{
            id = 'ipc-xlsx'
            name = 'IPC Excel'
            version = $Version
            format = 'xlsx'
            mimeType = 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet'
            executable = $executable
            runtime = $target
            toolCalling = 'either'
        } | ConvertTo-Json
        [IO.File]::WriteAllText((Join-Path $stage 'plugin.json'), $manifest, [Text.UTF8Encoding]::new($false))

        Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $pendingZip
        Move-Item -LiteralPath $pendingZip -Destination $zip -Force
        $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $zip).Hash.ToLowerInvariant()
        Set-Content -LiteralPath "$zip.sha256" -Value "$hash  $stem.zip" -Encoding ascii
        Write-Output $zip
        Write-Output $hash
    }
    finally {
        if ([IO.Path]::GetDirectoryName($stage) -eq $destination -and
            [IO.Path]::GetFileName($stage) -eq $stageName -and (Test-Path -LiteralPath $stage)) {
            Remove-Item -LiteralPath $stage -Recurse -Force
        }
        if (Test-Path -LiteralPath $pendingZip) {
            Remove-Item -LiteralPath $pendingZip -Force
        }
    }
}
