# PowerShell 7.3+, .NET 10 SDK, Python 3.9+. No calls to live hotspot operations.
param([string]$Python = 'python')
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Push-Location $PSScriptRoot
try {
    dotnet build -c Release -warnaserror
    dotnet test -c Release --no-build --blame-hang-timeout 60s
    dotnet pack src/WinHotspot -c Release --no-build -o artifacts/packages
    dotnet publish src/WinHotspot.Cli -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o artifacts/win-x64

    # Rebuild from this exact nupkg even after repacking the same prerelease version.
    $cache = Join-Path $PSScriptRoot 'artifacts/consumer'
    $packageCache = Join-Path $cache 'winhotspot'
    if (Test-Path -LiteralPath $packageCache) {
        $resolved = (Resolve-Path -LiteralPath $packageCache).Path
        if ($resolved -ne $packageCache -or (Get-Item -LiteralPath $resolved).LinkType) {
            throw 'Unexpected package cache path.'
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
    # The solution restore already downloaded the .NET and Windows reference packs.
    # Only those packs and the local feed participate in the sample restore.
    $root = dotnet msbuild src/WinHotspot -getProperty:NuGetPackageRoot
    $refs = Get-ChildItem -LiteralPath $root -Filter 'microsoft.*.ref' -Directory |
        ForEach-Object { '--source'; $_.FullName }
    $version = dotnet msbuild src/WinHotspot -getProperty:Version
    $package = Join-Path $PSScriptRoot "artifacts/packages/WinHotspot.$version.nupkg"
    dotnet restore examples/Consumer --source ./artifacts/packages @refs --packages $cache --force -p:ImportDirectoryBuildProps=false
    $restored = Join-Path $packageCache "$version/winhotspot.$version.nupkg"
    if ((Get-FileHash -LiteralPath $package).Hash -ne (Get-FileHash -LiteralPath $restored).Hash) {
        throw 'Sample restored a different package. Check the version in examples/Consumer.'
    }
    dotnet run --project examples/Consumer -c Release --no-restore -p:ImportDirectoryBuildProps=false
    $target = '-p:ConsumerTarget=net10.0-windows10.0.26100.0'
    dotnet restore examples/Consumer --source ./artifacts/packages @refs --packages $cache --force -p:ImportDirectoryBuildProps=false $target
    dotnet run --project examples/Consumer -c Release --no-restore -p:ImportDirectoryBuildProps=false $target
    & $Python tests/smoke.py
    & $Python tests/test_client.py
    & $Python examples/session.py
    if (Get-Command node -ErrorAction SilentlyContinue) { node examples/session.mjs }
    & ./examples/session.ps1
} finally {
    Pop-Location
}
