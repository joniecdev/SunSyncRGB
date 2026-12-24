using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using SunSyncRGB.Shared.Ipc;
using SunSyncRGB.Shared.State;

namespace SunSyncRGB.Shared.Configuration;

public sealed class HhMmTimeOnlyJsonConverter : JsonConverter<TimeOnly>
{
    private static readonly string[] SupportedFormats =
    [
        "HH:mm",
        "H:mm",
        "HH:mm:ss",
        "H:mm:ss"
    ];

    public override TimeOnly Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException($"Expected string token for TimeOnly, got {reader.TokenType}.");
        }

        var raw = reader.GetString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new JsonException("TimeOnly value cannot be empty.");
        }

        var trimmed = raw.Trim();
        if (TimeOnly.TryParseExact(trimmed, SupportedFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ||
            TimeOnly.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
        {
            return parsed;
        }

        throw new JsonException($"Invalid time format '{raw}'. Expected 'HH:mm'.");
    }

    public override void Write(Utf8JsonWriter writer, TimeOnly value, JsonSerializerOptions options)
    {
        var format = value.Second == 0 && value.Millisecond == 0 ? "HH:mm" : "HH:mm:ss";
        writer.WriteStringValue(value.ToString(format, CultureInfo.InvariantCulture));
    }
}

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    UseStringEnumConverter = true,
    Converters = [typeof(HhMmTimeOnlyJsonConverter)])]
[JsonSerializable(typeof(AppConfig))]
[JsonSerializable(typeof(AppState))]
[JsonSerializable(typeof(IpcRequest))]
[JsonSerializable(typeof(IpcResponse))]
[JsonSerializable(typeof(StatusDto))]
public sealed partial class AppJsonContext : JsonSerializerContext;

public static class AppJson
{
    public static AppJsonContext PrettyContext { get; } = new(CreateOptions(writeIndented: true));

    public static AppJsonContext LineContext { get; } = new(CreateOptions(writeIndented: false));

    public static JsonSerializerOptions PrettyOptions => PrettyContext.Options;

    public static JsonSerializerOptions LineOptions => LineContext.Options;

    private static JsonSerializerOptions CreateOptions(bool writeIndented)
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = writeIndented,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };
        options.Converters.Add(new JsonStringEnumConverter<OperatingMode>());
        options.Converters.Add(new JsonStringEnumConverter<AmbientTier>());
        options.Converters.Add(new JsonStringEnumConverter<IpcCommandType>());
        options.Converters.Add(new HhMmTimeOnlyJsonConverter());
        return options;
    }
}
