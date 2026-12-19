namespace WinHotspot;

/// <summary>A stable error code and a message safe to display without credentials.</summary>
public sealed class HotspotException(string code, string message) : Exception(message)
{
    /// <summary>Stable machine-readable identifier, also returned as error.code by the CLI.</summary>
    public string Code { get; } = code;
}
