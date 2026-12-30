namespace WinHotspot;

internal interface ILink : IDisposable
{
    // Cached metadata only. Never make a native call under the controller lock.
    string? MacAddress => null;
    bool Connected { get; }
    (string? Address, string? LocalAddress) ReadEndpoints();
    void Watch(Action disconnected);
}
