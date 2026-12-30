using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WinHotspot;

internal sealed record Success(int V, bool Ok, object Data);
internal sealed record Failure(int V, bool Ok, ErrorDetail Error);
internal sealed record ErrorDetail(string Code, string Message, int Exit,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason);
internal sealed record WaitResult(long Revision, bool Changed);
internal sealed record StopResult(string State, int ConnectionErrors, int CloseErrors);

[JsonSerializable(typeof(Success))]
[JsonSerializable(typeof(Failure))]
[JsonSerializable(typeof(ManagedClient))]
[JsonSerializable(typeof(WaitResult))]
[JsonSerializable(typeof(StopResult))]
[JsonSerializable(typeof(ManagedCapabilities))]
[JsonSerializable(typeof(ManagedStatus))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonElement))]
internal partial class WireJson : JsonSerializerContext;

internal static class CliOutput
{
    internal static readonly WireJson Json = new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false
    });

    internal static bool UseJson { get; set; }
    internal static void Reply(object data)
    {
        if (UseJson) Console.WriteLine(JsonSerializer.Serialize(new Success(1, true, data), Json.Success));
        else
        {
            var pretty = new WireJson(new JsonSerializerOptions(Json.Options) { WriteIndented = true });
            Console.WriteLine(JsonSerializer.Serialize(data, data.GetType(), pretty));
        }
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
        var exit = CommandCatalog.ExitCode(code);
        if (UseJson) Console.WriteLine(JsonSerializer.Serialize(
            new Failure(1, false, new ErrorDetail(code, message, exit, (e as HotspotException)?.Reason)), Json.Failure));
        else Console.Error.WriteLine($"{code}: {message}");
        return exit;
    }
}
