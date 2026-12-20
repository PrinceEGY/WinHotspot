# Run after verify.ps1 from a clean checkout. Stages local archives only.
param([string]$Python = 'python')
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Push-Location $PSScriptRoot
try {
    & ./tests/check-build-inputs.ps1
    if (git status --porcelain --untracked-files=all) {
        throw 'Staging requires a clean checkout including untracked files.'
    }
    $commit = git rev-parse HEAD
    $version = dotnet msbuild src/WinHotspot -getProperty:Version
    $root = dotnet msbuild src/WinHotspot -getProperty:NuGetPackageRoot
    $tfm = dotnet msbuild src/WinHotspot.Cli -getProperty:TargetFramework
    $output = New-Item -ItemType Directory -Force -Path "artifacts/release/$version"
    if ($output.LinkType) { throw 'Release directory must not be a link.' }
    $manifest = Join-Path $output.FullName 'SHA256SUMS.txt'
    $cliVersion = (& ./artifacts/win-x64/WinHotspot.Cli.exe describe | ConvertFrom-Json).data.implementationVersion
    if ($cliVersion -cne "$version+$commit") { throw 'Stale x64 CLI. Run verify.ps1 on this commit first.' }
    if (Test-Path -LiteralPath $manifest) { Remove-Item -LiteralPath $manifest }
    $files = foreach ($ext in 'nupkg', 'snupkg') {
        Copy-Item -LiteralPath "artifacts/packages/WinHotspot.$version.$ext" -Destination $output -PassThru
    }
    foreach ($flavor in 'win-x64', 'win-x64-framework', 'win-arm64') {
        $rid = $flavor.Replace('-framework', '')
        $standalone = $flavor -eq $rid
        $publish = "artifacts/$flavor"
        if ($flavor -ne 'win-x64') {
            $extra = @(if (!$standalone) { '-p:OutputPath=bin/framework/' })
            dotnet publish src/WinHotspot.Cli -c Release -r $rid "-p:SelfContained=$standalone" -p:PublishSingleFile=true -o $publish @extra
        }
        $contents = @("$publish/WinHotspot.Cli.exe", "$publish/LICENSE", 'docs/protocol.md')
        if ($standalone) {
            # Resolve notices from the actual runtime pack selected by publish.
            $config = Get-Content -Raw "src/WinHotspot.Cli/bin/Release/$tfm/$rid/WinHotspot.Cli.runtimeconfig.json" |
                ConvertFrom-Json
            $runtime = $config.runtimeOptions.includedFrameworks | Where-Object name -eq 'Microsoft.NETCore.App'
            if (!$runtime) { throw "Missing runtime pack for $rid" }
            $pack = Join-Path $root "microsoft.netcore.app.runtime.$rid/$($runtime.version)"
            Copy-Item -LiteralPath "$pack/LICENSE.TXT" -Destination "$publish/DOTNET-LICENSE.txt"
            $contents += @("$publish/DOTNET-LICENSE.txt", "$pack/THIRD-PARTY-NOTICES.TXT")
        }
        $zip = Join-Path $output "WinHotspot.Cli-$version-$flavor.zip"
        Compress-Archive -LiteralPath $contents -DestinationPath $zip -Force
        $files += Get-Item -LiteralPath $zip
    }
    # Build the wheel from the sdist so a missing source file also fails staging.
    & $Python -m build --outdir $output.FullName
    $files += Get-Item -LiteralPath "$output/winhotspot-$version-py3-none-any.whl", "$output/winhotspot-$version.tar.gz"
    & $Python tests/check_release.py $version $commit
    $files | Sort-Object Name | ForEach-Object { "$((Get-FileHash -LiteralPath $_.FullName).Hash)  $($_.Name)" } |
        Set-Content -Encoding ascii -LiteralPath $manifest
} finally {
    Pop-Location
}
