using System.Reflection;
using System.Text.Json;
using WinHotspot;
using static CliOutput;

internal static class CommandCatalog
{
    internal static readonly string ImplementationVersion = ReadImplementationVersion();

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
        ["block"] = ["sessionId", "seconds"], ["unblock"] = ["deviceId", "policyId?"],
        ["schedule"] = ["sessionId", "graceSeconds", "blockSeconds?"],
        ["cancel"] = ["deviceId", "policyId?"], ["policy"] = ["limit"], ["stop"] = [],
        ["join"] = ["device", "address"], ["leave"] = ["device"], ["advance"] = ["seconds"]
    };

    private static readonly Dictionary<string, object> Errors = new()
    {
        ["invalid_argument"] = new { exit = 2, description = "Invalid CLI flags, missing/unknown fields, invalid value or request exceeding maxRequestBytes." },
        ["invalid_json"] = new { exit = 2, description = "Malformed JSON, invalid UTF-8, invalid Unicode surrogate, duplicate property or non-object request." },
        ["invalid_version"] = new { exit = 2, description = "Missing or unsupported protocol version (expected numeric v=1)." },
        ["unsupported"] = new { exit = 3, description = "Windows version or Wi-Fi Direct publisher API unavailable." },
        ["access_denied"] = new { exit = 3, description = "Insufficient app capabilities, Windows policy or permissions." },
        ["busy"] = new { exit = 4, description = "Session already started, another owner holds the radio, or conflicting tethering/Wi-Fi Direct interface is active." },
        ["closed"] = new { exit = 4, description = "Session has not started or is already closed." },
        ["no_unique_client"] = new { exit = 4, description = "Address is missing, changing or ambiguous." },
        ["stale_session"] = new { exit = 4, description = "Connection sessionId is no longer active." },
        ["stale_policy"] = new { exit = 4, description = "Policy expired or was replaced." },
        ["unknown_device"] = new { exit = 4, description = "DeviceId is unknown in this session." },
        ["scheduled"] = new { exit = 4, description = "Device already has a pending scheduled release; cancel it first." },
        ["publisher_failed"] = new { exit = 5, description = "Wi-Fi Direct publisher aborted, stopped unexpectedly or failed to stop." },
        ["operation_failed"] = new { exit = 5, description = "Unexpected backend failure." },
        ["timeout"] = new { exit = 5, description = "Operation timed out." },
        ["cancelled"] = new { exit = 130, description = "Operation cancelled." }
    };

    private static readonly object Schemas = new
    {
        envelope = new
        {
            request = new { v = 1, op = "string", unknownFields = false, duplicateProperties = false },
            success = new { v = 1, ok = true, data = "object" },
            error = new { v = 1, ok = false, error = new { code = "string", message = "string", exit = "integer" } }
        },
        responses = new
        {
            capabilities = new
            {
                windowsVersion = "string",
                managedPublisherApi = "boolean",
                tetheringActive = "boolean|null",
                directInterfaceActive = "boolean|null"
            },
            snapshot = new
            {
                state = "running|closed",
                limit = "integer|null",
                clientCount = "integer",
                revision = "integer",
                devices = "device[]",
                connectionErrors = "integer",
                closeErrors = "integer",
                hostAddress = "ipv4|null"
            },
            device = new
            {
                deviceId = "uuid",
                policyId = "uuid|null",
                sessionId = "uuid|null",
                address = "ipv4|null",
                graceSeconds = "integer",
                blockSeconds = "integer",
                retryCloses = "integer"
            },
            lookup = new { sessionId = "uuid" },
            stop = new { state = "closed", connectionErrors = "integer", closeErrors = "integer" }
        },
        operations = new Dictionary<string, object>
        {
            ["start"] = new { request = new { ssid = "string", passphrase = "string", limit = "integer|null (optional)" }, response = "snapshot" },
            ["status"] = new { request = new { }, response = "snapshot" },
            ["lookup"] = new { request = new { address = "ipv4" }, response = "lookup" },
            ["disconnect"] = new { request = new { sessionId = "uuid" }, response = "snapshot" },
            ["block"] = new { request = new { sessionId = "uuid", seconds = "integer" }, response = "snapshot" },
            ["unblock"] = new { request = new { deviceId = "uuid", policyId = "uuid (optional)" }, response = "snapshot" },
            ["schedule"] = new { request = new { sessionId = "uuid", graceSeconds = "integer", blockSeconds = "integer (optional)" }, response = "snapshot" },
            ["cancel"] = new { request = new { deviceId = "uuid", policyId = "uuid (optional)" }, response = "snapshot" },
            ["policy"] = new { request = new { limit = "integer|null" }, response = "snapshot" },
            ["stop"] = new { request = new { }, response = "stop" },
            ["join"] = new { request = new { device = "string", address = "ipv4" }, response = "snapshot", simulationOnly = true },
            ["leave"] = new { request = new { device = "string" }, response = "snapshot", simulationOnly = true },
            ["advance"] = new { request = new { seconds = "integer" }, response = "snapshot", simulationOnly = true }
        }
    };

    private static readonly object Constraints = new
    {
        maxRequestBytes = Session.MaxRequestBytes,
        encoding = "strict UTF-8 (optional initial BOM, LF or CRLF, rejects unpaired surrogates)",
        duplicateProperties = false,
        unknownFields = false,
        ssid = new { minUtf8Bytes = 1, maxUtf8Bytes = 32, allowControlCharacters = false, allowWhitespaceOnly = false },
        passphrase = new { minLength = 8, maxLength = 63, charset = "printable ASCII (0x20..0x7E)", secret = true },
        limit = new { min = 1, nullable = true, nullMeaning = "automatic" },
        durationSeconds = new { min = 1, max = 86400 },
        blockSeconds = new { min = 0, max = 86400, defaultValue = 0, zeroMeaning = "disconnect only" },
        address = new { format = "canonical dotted-quad IPv4 or ::ffff: followed by canonical IPv4", rejectLeadingZeros = true, rejectOctal = true },
        device = new { nonWhitespace = true, simulationOnly = true },
        ids = new { format = "uuid", deviceIdScope = "publisher-local", sessionIdScope = "active connection" }
    };

    internal static readonly object Contract = new
    {
        protocolVersion = 1,
        implementationVersion = ImplementationVersion,
        commands = Commands,
        options = new { all = new[] { "--json" }, session = new[] { "--simulate" } },
        session = new
        {
            framing = "Strict UTF-8 JSONL (optional initial BOM, 64 KiB max request), one reply per request, EOF disposes",
            maxRequestBytes = Session.MaxRequestBytes,
            required = new[] { "v=1", "op" },
            fields = Fields,
            simulationOnly = new[] { "join", "leave", "advance" },
            limit = "positive integer or null for automatic",
            seconds = "1..86400, optional blockSeconds defaults to 0"
        },
        capabilities = new
        {
            managed = "Offline Wi-Fi Direct legacy AP",
            minimumWindowsBuild = 19041,
            internetSharing = false,
            blocking = "reactive",
            physicalCapacity = "unknown",
            clientLimit = "software",
            requiresOwner = true
        },
        exits = new { success = 0, input = 2, unavailable = 3, conflict = 4, failure = 5, cancelled = 130 },
        errors = Errors,
        schemas = Schemas,
        constraints = Constraints
    };

    private static string ReadImplementationVersion() =>
        typeof(CommandCatalog).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(CommandCatalog).Assembly.GetName().Version?.ToString()
        ?? "0.0.0";

    internal static void Help()
    {
        Console.WriteLine("WinHotspot.Cli COMMAND [--json] [options]\n");
        foreach (var c in Commands) Console.WriteLine($"  {c.Key,-14}{c.Value}");
        Console.WriteLine("""

        Start one session process. Send strict UTF-8 JSON lines (max 64 KiB) through private redirected stdin.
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
