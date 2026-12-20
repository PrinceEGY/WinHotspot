# PowerShell 7.3+, .NET 10 SDK, Python 3.9+. No calls to live hotspot operations.
param([string]$Python = 'python')
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Push-Location $PSScriptRoot
try {
    if (Test-Path -LiteralPath .git) { & ./tests/check-build-inputs.ps1 }
    dotnet build -c Release -warnaserror
    dotnet test -c Release --no-build --blame-hang-timeout 60s
    dotnet pack src/WinHotspot -c Release --no-build -o artifacts/packages
    dotnet publish src/WinHotspot.Cli -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o artifacts/win-x64

    # The solution restore already downloaded the .NET and Windows reference packs.
    # Only those packs and the local feed participate in the sample restore.
    $root = dotnet msbuild src/WinHotspot -getProperty:NuGetPackageRoot
    $refs = Get-ChildItem -LiteralPath $root -Filter 'microsoft.*.ref' -Directory |
        ForEach-Object { '--source'; $_.FullName }
    $version = dotnet msbuild src/WinHotspot -getProperty:Version
    $package = Join-Path $PSScriptRoot "artifacts/packages/WinHotspot.$version.nupkg"
    # Copy only the consumer sources outside the repository so solution settings and
    # old build outputs cannot hide a dependency on the checkout.
    $temp = [IO.Directory]::CreateTempSubdirectory('WinHotspot-')
    try {
        $sample = (New-Item -ItemType Directory -Path (Join-Path $temp.FullName 'Consumer')).FullName
        $cache = Join-Path $temp.FullName 'packages'
        Copy-Item -LiteralPath examples/Consumer/Consumer.csproj, examples/Consumer/Program.cs -Destination $sample
        $feed = Join-Path $PSScriptRoot 'artifacts/packages'
        foreach ($tfm in 'net8.0-windows10.0.19041.0', 'net10.0-windows10.0.26100.0') {
            dotnet restore $sample --source $feed @refs --packages $cache "-p:ConsumerTarget=$tfm"
            dotnet run --project $sample -c Release --no-restore "-p:ConsumerTarget=$tfm"
        }
        $restored = Join-Path $cache "winhotspot/$version"
        $copy = Join-Path $restored "winhotspot.$version.nupkg"
        if ((Get-FileHash -LiteralPath $package).Hash -ne (Get-FileHash -LiteralPath $copy).Hash) {
            throw 'Sample restored a different package. Check the version in examples/Consumer.'
        }
        $docs = Get-ChildItem -LiteralPath "$restored/lib" -Filter WinHotspot.xml -Recurse
        if (!$docs) { throw 'Missing IntelliSense XML in the restored package.' }
        foreach ($file in $docs) {
            $xml = [xml](Get-Content -Raw -LiteralPath $file.FullName)
            foreach ($property in 'ManagedClient.SessionId', 'ManagedClient.DeviceId', 'ManagedClient.PolicyId', 'ManagedStatus.Limit') {
                if (!$xml.SelectSingleNode("//member[@name='P:WinHotspot.$property']/summary")) {
                    throw "Missing IntelliSense documentation for $property"
                }
            }
        }
    } finally {
        if ($temp.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
            $temp.Name.StartsWith('WinHotspot-') -and !(Get-Item -LiteralPath $temp.FullName).LinkType) {
            Remove-Item -LiteralPath $temp.FullName -Recurse -Force
        }
    }
    & $Python tests/smoke.py
    & $Python tests/test_client.py
    & $Python examples/session.py
    if (Get-Command node -ErrorAction SilentlyContinue) { node examples/session.mjs }
    # Exercise relative -Exe resolution after changing PowerShell's location.
    Push-Location examples
    try {
        & ./session.ps1 -Exe '../artifacts/win-x64/WinHotspot.Cli.exe'
    } finally {
        Pop-Location
    }
} finally {
    Pop-Location
}
