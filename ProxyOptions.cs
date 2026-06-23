/// <summary>
/// 后端代理配置项。
/// </summary>
public class ProxyRouteOptions
{
    /// <summary>
    /// OpenAI 兼容 Chat Completions 接口地址。
    /// </summary>
    public string TargetUrl { get; set; } = string.Empty;

    /// <summary>
    /// OpenAI API Key。
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;
}

/// <summary>
/// 代理配置项。
/// </summary>
public sealed class ProxyOptions : ProxyRouteOptions
{
    /// <summary>
    /// 请求未指定模型时使用的默认模型。
    /// </summary>
    public string DefaultModel { get; set; } = "gpt-4o-mini";

    /// <summary>
    /// 按模型前缀匹配的后端路由列表。
    /// </summary>
    public List<ModelProxyRouteOptions> Routes { get; set; } = [];
}

/// <summary>
/// 模型代理路由配置项。
/// </summary>
public sealed class ModelProxyRouteOptions : ProxyRouteOptions
{
    /// <summary>
    /// 模型前缀，路由时与请求中的 model 字段做前缀匹配。
    /// </summary>
    public string ModelPrefix { get; set; } = string.Empty;
}
