#Requires -Version 7.3
# Simulation is the default. Only -Live prompts for a real network passphrase.
param([switch]$Live, [string]$Exe = (Join-Path $PSScriptRoot '../artifacts/win-x64/WinHotspot.Cli.exe'))
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path -LiteralPath $Exe).ProviderPath
$secret = if ($Live) { Read-Host 'AP passphrase' -MaskInput } else { 'fixture-only' }
$info = [Diagnostics.ProcessStartInfo]::new($Exe, $(if ($Live) { 'session' } else { 'session --simulate' }))
$info.UseShellExecute = $false
$info.CreateNoWindow = $true
$info.RedirectStandardInput = $info.RedirectStandardOutput = $true
$info.StandardInputEncoding = $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false, $true)
$timeout = [TimeSpan]::FromSeconds(45)

function Invoke-HotspotRequest([hashtable]$Request) {
    $Request.v = 1
    $line = $Request | ConvertTo-Json -Compress
    $null = $process.StandardInput.WriteLineAsync($line).WaitAsync($timeout).GetAwaiter().GetResult()
    $null = $process.StandardInput.FlushAsync().WaitAsync($timeout).GetAwaiter().GetResult()
    $raw = $process.StandardOutput.ReadLineAsync().WaitAsync($timeout).GetAwaiter().GetResult()
    if ($null -eq $raw) { throw 'WinHotspot exited before replying.' }
    $reply = $raw | ConvertFrom-Json
    if ($reply.v -ne 1 -or $reply.ok -isnot [bool]) { throw 'Invalid WinHotspot v1 response.' }
    if (!$reply.ok) { throw $reply.error.code }
    $reply.data
}

$process = [Diagnostics.Process]::Start($info)
try {
    $null = Invoke-HotspotRequest @{op='start'; ssid='OfflineDemo'; passphrase=$secret; limit=2}
    if ($Live) { $null = Read-Host 'Connect a phone, then press Enter to count clients and stop' }
    else { $null = Invoke-HotspotRequest @{op='join'; device='A'; address='192.0.2.2'} }
    $snapshot = Invoke-HotspotRequest @{op='status'}
    if ($Live) { $snapshot | Select-Object clientCount } else { $snapshot }
    $null = Invoke-HotspotRequest @{op='stop'}
} finally {
    try {
        $process.StandardInput.BaseStream.Close()
        if (!$process.WaitForExit(15000)) {
            $process.Kill($true)
            $null = $process.WaitForExit(5000)
            throw 'WinHotspot did not exit during cleanup.'
        }
    } finally {
        $process.Dispose()
    }
}
