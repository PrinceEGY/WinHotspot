namespace WinHotspot;

internal interface ILink : IDisposable
{
    bool Connected { get; }
    (string? Address, string? LocalAddress) ReadEndpoints();
    void Watch(Action disconnected);
}
