# Run after verify.ps1 from a clean checkout. Stages local archives only.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Push-Location $PSScriptRoot
try {
    $version = dotnet msbuild src/WinHotspot -getProperty:Version
    $root = dotnet msbuild src/WinHotspot -getProperty:NuGetPackageRoot
    $tfm = dotnet msbuild src/WinHotspot.Cli -getProperty:TargetFramework
    $output = New-Item -ItemType Directory -Force -Path artifacts/release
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
    $files | ForEach-Object { "$((Get-FileHash -LiteralPath $_.FullName).Hash)  $($_.Name)" } |
        Set-Content -Encoding ascii -LiteralPath "$output/SHA256SUMS.txt"
} finally {
    Pop-Location
}
