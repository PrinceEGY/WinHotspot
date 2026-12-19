using System.Text;
using WinHotspot;
using static CliOutput;
using static CommandCatalog;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.InputEncoding = new UTF8Encoding(false, true);
        Console.OutputEncoding = new UTF8Encoding(false);
        var positional = args.Where(a => a != "--json").ToArray();
        var cmd = positional.FirstOrDefault() ?? "help";
        UseJson = positional.Length != args.Length || cmd is "describe" or "session";
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            try { cancel.Cancel(); } catch (ObjectDisposedException) { }
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            if (cmd is "-h" or "--help") cmd = "help";
            bool simulate = positional is ["session", "--simulate"];
            if (args.Length - positional.Length > 1 || (positional.Length > 1 && !simulate))
                throw Invalid();

            switch (cmd)
            {
                case "help" when !UseJson: Help(); break;
                case "help" or "describe": Reply(Contract); break;
                case "capabilities": Reply(ManagedHotspot.Discover()); break;
                case "session":
                    if (!Console.IsInputRedirected) throw Invalid("Session requires redirected stdin.");
                    await new Session(simulate).Run(cancel.Token);
                    break;
                default: throw Invalid();
            }
            return 0;
        }
        catch (Exception e) { return Fail(e); }
        finally { Console.CancelKeyPress -= onCancel; }
    }
}
