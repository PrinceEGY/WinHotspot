using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace WinHotspot;

internal static class CapacityProbe
{
    // The WinRT publisher doesn't expose driver capacity. Keep this optional, read-only
    // diagnostic off the startup path and never consult it when admitting a connection.
    internal static int? Read()
    {
        var system = Environment.SystemDirectory;
        if (!Path.IsPathFullyQualified(system)) return null;
        using var process = new Process
        {
            StartInfo = new(Path.Combine(system, "netsh.exe"), "wlan show wirelesscapabilities")
            {
                WorkingDirectory = system,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        try
        {
            if (!process.Start()) return null;
            return ReadResultAsync(process).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException
            or UnauthorizedAccessException or OperationCanceledException or NotSupportedException)
        {
            return null;
        }
    }

    private static async Task<int?> ReadResultAsync(Process process)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var output = new char[64 * 1024];
            var read = process.StandardOutput.ReadBlockAsync(output.AsMemory(), timeout.Token).AsTask();
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            await Task.WhenAll(read, errors, process.WaitForExitAsync(timeout.Token))
                .WaitAsync(timeout.Token).ConfigureAwait(false);
            return process.ExitCode == 0 && read.Result < output.Length
                ? Parse(new string(output, 0, read.Result)) : null;
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }

    internal static int? Parse(string output)
    {
        // netsh labels are localized. Never guess from position, a port count or the
        // first of several radios when the publisher's interface is unknown.
        using var lines = new StringReader(output);
        bool foundInterface = false;
        int? maximum = null;
        while (lines.ReadLine() is { } line)
        {
            int colon = line.IndexOf(':');
            if (colon < 0) continue;
            var key = line[..colon].Trim();
            var value = line.AsSpan(colon + 1).Trim();
            if (key.Equals("Interface name", StringComparison.OrdinalIgnoreCase))
            {
                if (foundInterface || value.IsEmpty) return null;
                foundInterface = true;
            }
            else if (key.Equals("P2P Max Mobile AP Clients", StringComparison.OrdinalIgnoreCase))
            {
                if (!foundInterface || maximum.HasValue ||
                    !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int count) ||
                    count <= 0) return null;
                maximum = count;
            }
        }
        return maximum;
    }
}
