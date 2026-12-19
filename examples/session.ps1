# PowerShell 7. Use -Live only for an intentional radio test.
param([switch]$Live)
$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot '../artifacts/win-x64/WinHotspot.Cli.exe'
$info = [Diagnostics.ProcessStartInfo]::new($exe, $(if ($Live) { 'session' } else { 'session --simulate' }))
$info.UseShellExecute = $false
$info.RedirectStandardInput = $info.RedirectStandardOutput = $true
$info.StandardInputEncoding = $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
$process = [Diagnostics.Process]::Start($info)
function Invoke-HotspotRequest([hashtable]$Request) {
    $Request.v = 1
    $process.StandardInput.WriteLine(($Request | ConvertTo-Json -Compress))
    $process.StandardInput.Flush()
    $reply = $process.StandardOutput.ReadLine() | ConvertFrom-Json
    if (!$reply.ok) { throw $reply.error.code }
    $reply.data
}
try {
    $secret = if ($Live) { Read-Host 'AP passphrase' -MaskInput } else { 'fixture-only' }
    $null = Invoke-HotspotRequest @{op='start'; ssid='OfflineDemo'; passphrase=$secret; limit=2}
    if ($Live) { $null = Read-Host 'Connect a phone, then press Enter to list clients and stop' }
    else { $null = Invoke-HotspotRequest @{op='join'; device='A'; address='192.0.2.2'} }
    Invoke-HotspotRequest @{op='status'}
    $null = Invoke-HotspotRequest @{op='stop'}
} finally {
    $process.StandardInput.Close()
    $process.WaitForExit()
    $process.Dispose()
}
