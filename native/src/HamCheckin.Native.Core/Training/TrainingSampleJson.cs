using System.Buffers;
using System.Text;
using System.Text.Json;

namespace HamCheckin.Native.Core.Training;

/// <summary>
/// 样本的 canonical JSON（契约 §2/§3）：键序手写固定，不依赖反射顺序；同一套写入器
/// 既产出 JSONL 行，也序列化库里的 parsed/final/tokens/unmatched/edits 文本列，
/// 因此「库里存的形态」与「导出的形态」不会漂移。
/// </summary>
internal static class TrainingSampleJson
{
    internal const string SampleSchema = "hamcheckin.training.sample/1";

    internal static void WriteSample(Utf8JsonWriter writer, TrainingSample sample)
    {
        writer.WriteStartObject();
        writer.WriteString("schema", SampleSchema);
        writer.WriteString("sampleId", sample.SampleId);
        writer.WriteString("createdAt", sample.CreatedAt);
        writer.WriteBoolean("confirmed", sample.Confirmed);
        writer.WriteString("confirmedAt", sample.ConfirmedAt);
        writer.WriteString("origin", TrainingEnumText.Format(sample.Origin));
        writer.WriteString("inputChannel", TrainingEnumText.Format(sample.InputChannel));
        writer.WriteString("parserVersion", sample.ParserVersion);
        writer.WriteBoolean("rawInputAvailable", sample.RawInputAvailable);
        writer.WriteString("rawInput", sample.RawInput);
        WriteStringArray(writer, "tokens", sample.Tokens);
        WriteStringArray(writer, "unmatched", sample.Unmatched);
        writer.WriteString("noteOrigin", TrainingEnumText.Format(sample.NoteOrigin));
        writer.WritePropertyName("parsed");
        WriteParsedObject(writer, sample.Parsed);
        writer.WritePropertyName("final");
        WriteFinalObject(writer, sample.Final);
        writer.WriteString("changedFields", sample.ChangedFields);
        WriteEditsArray(writer, "edits", sample.Edits);
        writer.WriteNumber("sessionId", sample.SessionId);
        if (sample.CheckinId is { } checkinId)
        {
            writer.WriteNumber("checkinId", checkinId);
        }
        else
        {
            writer.WriteNull("checkinId");
        }

        writer.WriteEndObject();
    }

    internal static void WriteParsedObject(
        Utf8JsonWriter writer,
        IReadOnlyDictionary<string, ParseField> parsed)
    {
        writer.WriteStartObject();
        foreach (var field in TrainingFieldNames.Ordered)
        {
            var parsedField = parsed.TryGetValue(field, out var found) ? found : ParseField.Empty;
            writer.WritePropertyName(field);
            writer.WriteStartObject();
            writer.WriteString("value", parsedField.Value ?? string.Empty);
            writer.WriteString("source", parsedField.Source ?? string.Empty);
            writer.WriteNumber("confidence", parsedField.Confidence);
            writer.WriteString("raw", parsedField.Raw ?? string.Empty);
            WriteStringArray(writer, "candidates", parsedField.Candidates);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();
    }

    internal static void WriteFinalObject(
        Utf8JsonWriter writer,
        IReadOnlyDictionary<string, string> final)
    {
        writer.WriteStartObject();
        foreach (var field in TrainingFieldNames.Ordered)
        {
            writer.WriteString(
                field,
                final.TryGetValue(field, out var value) ? value ?? string.Empty : string.Empty);
        }

        writer.WriteEndObject();
    }

    internal static string SerializeParsed(IReadOnlyDictionary<string, ParseField> parsed) =>
        WriteToText(writer => WriteParsedObject(writer, parsed));

    internal static string SerializeFinal(IReadOnlyDictionary<string, string> final) =>
        WriteToText(writer => WriteFinalObject(writer, final));

    internal static string SerializeStrings(IReadOnlyList<string> values) =>
        WriteToText(writer => WriteStringArray(writer, null, values));

    internal static string SerializeEdits(IReadOnlyList<TrainingFieldEdit> edits) =>
        WriteToText(writer => WriteEditsArray(writer, null, edits));

    internal static IReadOnlyDictionary<string, ParseField> DeserializeParsed(string json)
    {
        var result = new Dictionary<string, ParseField>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json))
        {
            return result;
        }

        using var document = ParseObject(json, "parsed");
        foreach (var field in TrainingFieldNames.Ordered)
        {
            if (!document.RootElement.TryGetProperty(field, out var element)
                || element.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            result[field] = new ParseField(
                ReadString(element, "value"),
                ReadString(element, "source"),
                element.TryGetProperty("confidence", out var confidence)
                    && confidence.ValueKind == JsonValueKind.Number
                        ? confidence.GetDouble()
                        : 0,
                ReadString(element, "raw"),
                ReadStringArray(element, "candidates"));
        }

        return result;
    }

    internal static IReadOnlyDictionary<string, string> DeserializeFinal(string json)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json))
        {
            return result;
        }

        using var document = ParseObject(json, "final");
        foreach (var field in TrainingFieldNames.Ordered)
        {
            result[field] = ReadString(document.RootElement, field);
        }

        return result;
    }

    internal static IReadOnlyList<string> DeserializeStrings(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<string>();
        }

        using var document = ParseDocument(json, "string array");
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("训练样本文本列不是 JSON 数组。");
        }

        var values = new List<string>(document.RootElement.GetArrayLength());
        foreach (var element in document.RootElement.EnumerateArray())
        {
            values.Add(element.GetString() ?? string.Empty);
        }

        return values;
    }

    internal static IReadOnlyList<TrainingFieldEdit> DeserializeEdits(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<TrainingFieldEdit>();
        }

        using var document = ParseDocument(json, "edits");
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("训练样本 edits 列不是 JSON 数组。");
        }

        var edits = new List<TrainingFieldEdit>(document.RootElement.GetArrayLength());
        foreach (var element in document.RootElement.EnumerateArray())
        {
            edits.Add(new TrainingFieldEdit(
                ReadString(element, "field"),
                ReadString(element, "oldValue"),
                ReadString(element, "newValue"),
                TrainingEnumText.ParseEditOrigin(ReadString(element, "editOrigin")),
                ReadString(element, "oldSource"),
                ReadString(element, "newSource"),
                ReadString(element, "appliedAt")));
        }

        return edits;
    }

    private static void WriteEditsArray(
        Utf8JsonWriter writer,
        string? propertyName,
        IReadOnlyList<TrainingFieldEdit> edits)
    {
        if (propertyName is null)
        {
            writer.WriteStartArray();
        }
        else
        {
            writer.WriteStartArray(propertyName);
        }
        foreach (var edit in edits)
        {
            writer.WriteStartObject();
            writer.WriteString("field", edit.Field);
            writer.WriteString("oldValue", edit.OldValue);
            writer.WriteString("newValue", edit.NewValue);
            writer.WriteString("editOrigin", TrainingEnumText.Format(edit.EditOrigin));
            writer.WriteString("oldSource", edit.OldSource);
            writer.WriteString("newSource", edit.NewSource);
            writer.WriteString("appliedAt", edit.AppliedAt);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WriteStringArray(
        Utf8JsonWriter writer,
        string? propertyName,
        IReadOnlyList<string>? values)
    {
        if (propertyName is null)
        {
            writer.WriteStartArray();
        }
        else
        {
            writer.WriteStartArray(propertyName);
        }

        if (values is not null)
        {
            foreach (var value in values)
            {
                writer.WriteStringValue(value ?? string.Empty);
            }
        }

        writer.WriteEndArray();
    }

    private static string WriteToText(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static JsonDocument ParseObject(string json, string column) =>
        ParseDocument(json, column, requireObject: true);

    private static JsonDocument ParseDocument(string json, string column, bool requireObject = false)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"训练样本 {column} 列不是合法 JSON。", exception);
        }

        if (requireObject && document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            throw new InvalidDataException($"训练样本 {column} 列不是 JSON 对象。");
        }

        return document;
    }

    private static string ReadString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static IReadOnlyList<string> ReadStringArray(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var array)
            || array.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        var values = new List<string>(array.GetArrayLength());
        foreach (var item in array.EnumerateArray())
        {
            values.Add(item.GetString() ?? string.Empty);
        }

        return values;
    }
}
