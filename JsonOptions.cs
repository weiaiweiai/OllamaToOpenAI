using System.Text.Json;

/// <summary>
/// JSON 序列化配置。
/// </summary>
public static class JsonOptions
{
    /// <summary>
    /// 默认 JSON 序列化选项。
    /// </summary>
    public static readonly JsonSerializerOptions Default = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = false
    };

    /// <summary>
    /// 日志专用 JSON 序列化选项。
    /// </summary>
    public static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true
    };
}
