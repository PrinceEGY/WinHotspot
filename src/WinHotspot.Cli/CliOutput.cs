using System.Text;
using System.Text.Json;
using WinHotspot;

internal static class CliOutput
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false
    };

    internal static bool UseJson { get; set; }
    internal static void Reply(object data)
    {
        if (UseJson) Console.WriteLine(JsonSerializer.Serialize(new { v = 1, ok = true, data }, Json));
        else Console.WriteLine(JsonSerializer.Serialize(data, new JsonSerializerOptions(Json) { WriteIndented = true }));
    }

    internal static HotspotException Invalid(string message = "Invalid arguments. See help or describe.") =>
        new("invalid_argument", message);

    internal static int Fail(Exception e)
    {
        var (code, message) = e switch
        {
            HotspotException h => (h.Code, h.Message),
            DecoderFallbackException => ("invalid_json", "Expected valid UTF-8 JSON."),
            JsonException => ("invalid_json", "Expected a single v1 JSON object."),
            OperationCanceledException => ("cancelled", "Operation cancelled."),
            TimeoutException => ("timeout", "Operation timed out."),
            UnauthorizedAccessException => ("access_denied", "Check app capabilities, Windows policy and permissions."),
            _ => ("operation_failed", $"Operation failed (0x{e.HResult:X8}). Check capabilities and adapter state.")
        };
        var exit = code switch
        {
            "invalid_argument" or "invalid_json" or "invalid_version" => 2,
            "unsupported" or "access_denied" => 3,
            "busy" or "closed" or "stale_session" or "stale_policy" or "no_unique_client" or "unknown_device" or "scheduled" => 4,
            "cancelled" => 130, _ => 5
        };
        if (UseJson) Console.WriteLine(JsonSerializer.Serialize(new { v = 1, ok = false, error = new { code, message, exit } }, Json));
        else Console.Error.WriteLine($"{code}: {message}");
        return exit;
    }
}
