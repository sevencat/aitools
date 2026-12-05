using System.Text.Json;

namespace CbRemote.Server;

/// <summary>宽容地从工具参数里读取字段（IDE 与 CLI 的键名并不统一）。</summary>
public static class JsonHelpers
{
    public static string? Str(JsonElement? element, params string[] names)
        => element is null ? null : Str(element.Value, names);

    public static string? Str(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value))
            {
                var text = AsString(value);
                if (text is not null)
                {
                    return text;
                }
            }
        }

        foreach (var property in element.EnumerateObject())
        {
            foreach (var name in names)
            {
                if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var text = AsString(property.Value);
                if (text is not null)
                {
                    return text;
                }
            }
        }

        return null;
    }

    public static int? Int(JsonElement? element, params string[] names)
    {
        var text = Str(element, names);
        if (int.TryParse(text, out var value))
        {
            return value;
        }

        return null;
    }

    public static bool? Bool(JsonElement? element, params string[] names)
    {
        if (element is null || element.Value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var name in names)
        {
            if (!element.Value.TryGetProperty(name, out var value))
            {
                continue;
            }

            if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return value.GetBoolean();
            }

            if (value.ValueKind == JsonValueKind.String && bool.TryParse(value.GetString(), out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    public static string? Pretty(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Serialize(element.Value, JsonDefaults.Indented);
        }
        catch
        {
            return null;
        }
    }

    public static string? Truncate(string? text, int max)
    {
        if (text is null || text.Length <= max)
        {
            return text;
        }

        return text[..max] + "\n…（内容过长，已截断）";
    }

    private static string? AsString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.ToString(),
        _ => null
    };
}
