using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using WinHotspot;
using static CliOutput;

internal static class CommandCatalog
{
    internal static readonly JsonObject Contract;
    private static readonly Dictionary<string, string[]> Fields = new();
    private static readonly HashSet<string> SimulationOnly = [];

    static CommandCatalog()
    {
        using var stream = typeof(CommandCatalog).Assembly.GetManifestResourceStream("contract.json")!;
        Contract = JsonNode.Parse(stream)!.AsObject();
        Contract["implementationVersion"] = ReadImplementationVersion();
        Contract["constraints"]!["maxRequestBytes"] = Session.MaxRequestBytes;
        Contract["constraints"]!["waitTimeoutMs"]!["max"] = Session.MaxWaitTimeoutMs;
        var session = Contract["session"]!;
        session["maxRequestBytes"] = Session.MaxRequestBytes;
        var fields = new JsonObject();
        var simulation = new JsonArray();
        foreach (var (op, schema) in Contract["schemas"]!["operations"]!.AsObject())
        {
            // Use the same field keys for validation and help. Expand optional
            // markers into the descriptive type strings used by v1 discovery.
            var request = schema!["request"]!.AsObject();
            var keys = request.Select(pair => pair.Key).ToArray();
            var types = new JsonObject();
            foreach (var (key, type) in request)
                types[key.TrimEnd('?')] = type!.GetValue<string>() + (key.EndsWith('?') ? " (optional)" : "");
            schema["request"] = types;
            Fields.Add(op, keys);
            fields[op] = new JsonArray(keys.Select(k => (JsonNode?)k).ToArray());
            if (schema["simulationOnly"]?.GetValue<bool>() == true)
            {
                SimulationOnly.Add(op);
                simulation.Add((JsonNode?)op);
            }
        }
        session["fields"] = fields;
        session["simulationOnly"] = simulation;
    }

    internal static int ExitCode(string code) => Contract["errors"]![code]?["exit"]?.GetValue<int>() ?? 5;

    private static string ReadImplementationVersion() =>
        typeof(CommandCatalog).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(CommandCatalog).Assembly.GetName().Version?.ToString()
        ?? "0.0.0";

    internal static void Help(string? operation = null)
    {
        if (operation != null)
        {
            if (!Fields.ContainsKey(operation)) throw Invalid("Unknown session operation. Run help to list operations.");
            var schema = Contract["schemas"]!["operations"]![operation]!.AsObject();
            if (UseJson) { Reply(schema); return; }
            Console.WriteLine($"{operation}  {schema["summary"]}");
            Console.WriteLine(SimulationOnly.Contains(operation)
                ? "Simulation only. Use session --simulate."
                : "Send one JSON line to the running session process.");
            Console.WriteLine($"  v = 1\n  op = \"{operation}\"");
            foreach (var field in schema["request"]!.AsObject())
                Console.WriteLine($"  {field.Key,-16}{field.Value}");
            Console.WriteLine($"Success data: {schema["response"]}. Run describe for constraints and response fields.");
            return;
        }
        if (UseJson) { Reply(Contract); return; }
        Console.WriteLine($"WinHotspot.Cli {Contract["implementationVersion"]}   JSON protocol v1");
        Console.WriteLine("Usage: WinHotspot.Cli COMMAND [--json] [options]\n");
        foreach (var c in Contract["commands"]!.AsObject()) Console.WriteLine($"  {c.Key,-14}{c.Value}");
        Console.WriteLine("""

        Start one session process. Send strict UTF-8 JSON lines (max 64 KiB) through private redirected stdin.
        Send the passphrase only in the start request. Keep stdin open while hosting.
        Send start first. Limit is a positive integer or null (auto). EOF or stop closes the publisher.
        For one operation run WinHotspot.Cli help schedule. A trailing ? means optional.

        Session operations
        """);
        foreach (var (op, fields) in Fields)
            Console.WriteLine($"  {op,-14}{string.Join(" ", fields)}{(SimulationOnly.Contains(op) ? "  [simulation only]" : "")}");
        Console.WriteLine("\nOffline example: pipe these lines to WinHotspot.Cli session --simulate");
        foreach (var request in Contract["session"]!["simulationExample"]!.AsArray())
            Console.WriteLine(request!.ToJsonString());
    }

    internal static string Validate(JsonElement request, bool simulated)
    {
        if (request.ValueKind != JsonValueKind.Object) throw new JsonException();
        if (!request.TryGetProperty("v", out var v) ||
            v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var n) || n != 1)
            throw new HotspotException("invalid_version", "Expected numeric v=1.");
        if (!request.TryGetProperty("op", out var name) || name.ValueKind != JsonValueKind.String ||
            name.GetString() is not { } op || !Fields.TryGetValue(op, out var fields))
            throw Invalid("Expected a known session operation in 'op'. Run describe for the list.");
        if (!simulated && SimulationOnly.Contains(op)) throw Invalid($"'{op}' requires session --simulate.");
        // Only interpolate catalog keys. Unknown names and values can contain secrets.
        if (request.EnumerateObject().Any(p => p.Name is not ("v" or "op") &&
            !fields.Any(field => field.TrimEnd('?') == p.Name)))
            throw Invalid($"Unexpected field for '{op}'. Run help {op} for accepted fields.");
        foreach (var key in fields)
            if (!key.EndsWith('?') && !request.TryGetProperty(key, out _))
                throw Invalid($"'{op}' requires the '{key}' field.");
        return op;
    }
}
