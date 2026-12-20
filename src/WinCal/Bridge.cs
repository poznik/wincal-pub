using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinCal;

/// <summary>
/// Контракт обмена между интерфейсом WebView2 и приложением.
/// Сообщения ходят как JSON: приложение шлёт через PostWebMessageAsJson,
/// вёрстка — через window.chrome.webview.postMessage.
/// </summary>
internal static class Bridge
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Сообщение из вёрстки. Разбираем только тип, остальное — по месту.</summary>
    public sealed record Incoming(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("payload")] JsonElement Payload);

    public static Incoming? Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Incoming>(json, Json);
        }
        catch (JsonException)
        {
            return null;   // мусор из вёрстки не должен ронять приложение
        }
    }

    public static string Envelope(string type, object? payload = null) =>
        JsonSerializer.Serialize(new { type, payload }, Json);
}
