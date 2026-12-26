#requires -Version 7.4
# Build a clean Windows x64 archive. Never zip an existing installation.
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $project = 'src/ReaderCollector.Host/ReaderCollector.Host.csproj'
    $version = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid release version.' }
    $name = "ReaderCollector-v$version-win-x64.zip"
    $output = Join-Path $PSScriptRoot 'artifacts'
    $archive = Join-Path $output $name
    $work = Join-Path $output ([guid]::NewGuid().ToString('N'))
    $publish = Join-Path $work 'native'
    $package = Join-Path $work 'package'
    $null = New-Item -ItemType Directory -Path $package -Force

    dotnet publish $project -c Release -r win-x64 --self-contained true -o $publish `
        -p:DebugType=none -p:DebugSymbols=false -p:UseSharedCompilation=false -m:1
    if ($LASTEXITCODE -ne 0) { throw 'Native AOT publish failed.' }

    $config = Get-Content -LiteralPath (Join-Path $publish 'appsettings.json') -Raw | ConvertFrom-Json
    if ($config.Urls -ne 'http://127.0.0.1:5080' -or $config.Collector.InitialAccessKey -or
        $config.Collector.BaseDirectory -or $config.Collector.AllowedClientCidrs.Count -or
        $config.SqlServerSink.Enabled -or $config.SqlServerSink.ConnectionString) {
        throw 'Restore the public appsettings.json defaults before packaging.'
    }

    foreach ($file in 'ReaderCollector.Host.exe', 'Microsoft.Data.SqlClient.SNI.dll', 'e_sqlite3.dll', 'appsettings.json') {
        Copy-Item -LiteralPath (Join-Path $publish $file) -Destination $package
    }
    Copy-Item -LiteralPath 'THIRD-PARTY-NOTICES.txt' -Destination $package
    Copy-Item -LiteralPath 'LICENSE' -Destination $package
    $zip = Join-Path $work $name
    [IO.Compression.ZipFile]::CreateFromDirectory($package, $zip)
    $check = Join-Path $work 'check'
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $check)
    & ./tests/Smoke-PublishedHost.ps1 -PublishDirectory $check

    Copy-Item -LiteralPath $zip -Destination $archive
    $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $name" | Set-Content -LiteralPath "$archive.sha256" -Encoding utf8NoBOM
    Write-Host "Archive: $archive"
    Write-Host "SHA-256: $hash"
}
finally {
    Pop-Location
}
