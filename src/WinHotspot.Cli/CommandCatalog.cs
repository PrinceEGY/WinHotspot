using System.Text.Json;
using WinHotspot;
using static CliOutput;

internal static class CommandCatalog
{
    internal static readonly Dictionary<string, string> Commands = new()
    {
        ["help"] = "Show usage, options and session commands.",
        ["describe"] = "Print the machine-readable v1 contract without accessing hardware.",
        ["capabilities"] = "Inspect Wi-Fi Direct publisher API presence and possible conflicts without starting an AP.",
        ["session"] = "Own a managed offline AP via v1 JSON lines on redirected stdin/stdout. --simulate uses fakes."
    };
    private static readonly Dictionary<string, string[]> Fields = new()
    {
        ["start"] = ["ssid", "passphrase", "limit?"],
        ["status"] = [], ["lookup"] = ["address"], ["disconnect"] = ["sessionId"],
        ["block"] = ["sessionId", "seconds"], ["unblock"] = ["deviceId"],
        ["schedule"] = ["sessionId", "graceSeconds", "blockSeconds?"],
        ["cancel"] = ["deviceId"], ["policy"] = ["limit"], ["stop"] = [],
        ["join"] = ["device", "address"], ["leave"] = ["device"], ["advance"] = ["seconds"]
    };

    internal static readonly object Contract = new
    {
        commands = Commands,
        options = new { all = new[] { "--json" }, session = new[] { "--simulate" } },
        session = new { framing = "UTF-8 JSONL, one reply per request, EOF disposes", required = new[] { "v=1", "op" },
            fields = Fields, simulationOnly = new[] { "join", "leave", "advance" },
            limit = "positive integer or null for automatic", seconds = "1..86400, optional blockSeconds defaults to 0" },
        capabilities = new { managed = "Offline Wi-Fi Direct legacy AP", minimumWindowsBuild = 19041,
            internetSharing = false, blocking = "reactive", physicalCapacity = "unknown",
            clientLimit = "software", requiresOwner = true },
        exits = new { success = 0, input = 2, unavailable = 3, conflict = 4, failure = 5, cancelled = 130 }
    };

    internal static void Help()
    {
        Console.WriteLine("WinHotspot.Cli COMMAND [--json] [options]\n");
        foreach (var c in Commands) Console.WriteLine($"  {c.Key,-14}{c.Value}");
        Console.WriteLine("""

        Start one session process. Send UTF-8 JSON lines through private redirected stdin.
        Send the passphrase only in the start request. Keep stdin open while hosting.
        Session operations below require v=1 and op. Send start first. Limit is a positive integer or null (auto).
        Use session --simulate for offline join/leave/advance. EOF or stop closes the publisher.
        """);
        foreach (var op in Fields) Console.WriteLine($"  {op.Key,-14}{string.Join(" ", op.Value)}");
    }

    internal static string Validate(JsonElement request, bool simulated)
    {
        if (request.ValueKind != JsonValueKind.Object) throw new JsonException();
        if (!request.TryGetProperty("v", out var v) ||
            v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var n) || n != 1)
            throw new HotspotException("invalid_version", "Expected numeric v=1.");
        if (!request.TryGetProperty("op", out var name) || name.ValueKind != JsonValueKind.String ||
            name.GetString() is not { } op || !Fields.TryGetValue(op, out var fields) ||
            (!simulated && op is "join" or "leave" or "advance")) throw Invalid();
        if (request.EnumerateObject().Any(p => p.Name is not ("v" or "op") &&
            !fields.Any(field => field.TrimEnd('?') == p.Name))) throw Invalid();
        foreach (var key in fields)
            if (!key.EndsWith('?') && !request.TryGetProperty(key, out _)) throw Invalid();
        return op;
    }
}
