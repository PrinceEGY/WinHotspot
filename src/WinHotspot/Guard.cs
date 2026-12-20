using System.Text;

namespace WinHotspot;

internal static class Guard
{
    public static void Windows()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            throw new HotspotException("unsupported", "Requires Windows build 19041 or newer.");
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static void Ssid(string? value)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl) && StrictUtf8.GetByteCount(value) <= 32)
                return;
        }
        catch (EncoderFallbackException) { }
        throw new HotspotException("invalid_argument", "SSID must be 1–32 valid UTF-8 bytes without control characters.");
    }

    public static void Secret(string? value)
    {
        if (value is not { Length: >= 8 and <= 63 } || value.Any(c => c < ' ' || c > '~'))
            throw new HotspotException("invalid_argument", "Passphrase must be 8–63 printable ASCII characters.");
    }

    // Kernel object lifetime follows process death. No thread-affine mutex across awaits.
    public static IDisposable Acquire()
    {
        Windows();
        try
        {
            var lease = new EventWaitHandle(false, EventResetMode.ManualReset, @"Global\WinHotspot.Owner.v1", out var created);
            if (created) return lease;
            lease.Dispose();
        }
        catch (UnauthorizedAccessException)
        {
            throw new HotspotException("access_denied", "Cannot access the global publisher lease. Check the host security context.");
        }
        throw new HotspotException("busy", "The WinHotspot ownership lease is already held.");
    }
}
