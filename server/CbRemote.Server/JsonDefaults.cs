using System.Text.Json;
using System.Text.Json.Serialization;

namespace CbRemote.Server;

/// <summary>服务端内部序列化（持久化、SSE）统一使用的 JSON 选项。</summary>
public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    /// <summary>原样保留键名、带缩进的 JSON，用于在网页上展示原始事件。</summary>
    public static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true
    };
}
