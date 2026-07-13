using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Runtime.CompilerServices;

/// <summary>
/// 代理请求处理辅助方法。
/// </summary>
public static class ProxyHelpers
{
    private const string ReasoningEffortName = "reasoning_effort";
    private const string HighestReasoningEffort = "xhigh";
    private const string CopilotUserAgentProduct = "Copilot-OllamaToOpenAI";

    /// <summary>
    /// 读取原始请求体字节。
    /// </summary>
    /// <param name="request">调用方 HTTP 请求，数据类型为 <see cref="HttpRequest"/>，必填。</param>
    /// <param name="cancellationToken">取消令牌，数据类型为 <see cref="CancellationToken"/>，选填。</param>
    public static async Task<byte[]> ReadRequestBodyAsBytesAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        using var memoryStream = new MemoryStream();
        await request.Body.CopyToAsync(memoryStream, cancellationToken);
        return memoryStream.ToArray();
    }

    /// <summary>
    /// 将请求体字节解码为日志文本。
    /// </summary>
    /// <param name="rawRequestBody">原始请求体字节，数据类型为字节数组，必填。</param>
    public static string DecodeRequestBodyForLog(byte[] rawRequestBody)
    {
        return Encoding.UTF8.GetString(rawRequestBody);
    }

    /// <summary>
    /// 从原始 JSON 文本中读取 stream 标记。
    /// </summary>
    /// <param name="rawRequestBody">原始请求体文本，数据类型为字符串，必填。</param>
    public static bool TryGetStreamValue(string rawRequestBody)
    {
        if (string.IsNullOrWhiteSpace(rawRequestBody))
        {
            return false;
        }

        var json = JsonSerializer.Deserialize<JsonObject>(rawRequestBody, JsonOptions.Default);
        return json?["stream"]?.GetValue<bool?>() ?? false;
    }

    /// <summary>
    /// 从原始 JSON 文本中读取模型名称。
    /// </summary>
    /// <param name="rawRequestBody">原始请求体文本，数据类型为字符串，必填。</param>
    public static string? TryGetModelValue(string rawRequestBody)
    {
        if (string.IsNullOrWhiteSpace(rawRequestBody))
        {
            return null;
        }

        var json = JsonSerializer.Deserialize<JsonObject>(rawRequestBody, JsonOptions.Default);
        return json?["model"]?.GetValue<string>();
    }

    /// <summary>
    /// 根据模型前缀解析可用的代理候选配置。
    /// </summary>
    /// <param name="options">全局代理配置，数据类型为 <see cref="ProxyOptions"/>，必填。</param>
    /// <param name="model">请求模型名称，数据类型为字符串，选填。</param>
    public static IReadOnlyList<ProxyRouteOptions> ResolveProxyRoutes(ProxyOptions options, string? model)
    {
        var routes = options.Routes
            .Where(item => !string.IsNullOrWhiteSpace(item.ModelPrefix)
                && !string.IsNullOrWhiteSpace(model)
                && model.StartsWith(item.ModelPrefix, StringComparison.OrdinalIgnoreCase))
            .GroupBy(item => item.ModelPrefix.Length)
            .OrderByDescending(group => group.Key)
            .FirstOrDefault()?
            .Cast<ProxyRouteOptions>()
            .ToArray();

        if (routes is { Length: > 0 })
        {
            // 多个前缀同时命中时仅保留最长前缀对应节点，再按配置顺序进行失败切换。
            return routes;
        }

        // 未匹配任何模型路由时回退到默认代理配置。
        return [options];
    }

    /// <summary>
    /// 原样写入 OpenAI 兼容响应。
    /// </summary>
    /// <param name="context">当前 HTTP 上下文，数据类型为 <see cref="HttpContext"/>，必填。</param>
    /// <param name="openAiResponse">OpenAI 响应，数据类型为 <see cref="HttpResponseMessage"/>，必填。</param>
    /// <param name="logger">日志记录器，数据类型为 <see cref="ILogger"/>，必填。</param>
    /// <param name="cancellationToken">取消令牌，数据类型为 <see cref="CancellationToken"/>，选填。</param>
    public static async Task WriteOpenAIRawResponseAsync(HttpContext context, HttpResponseMessage openAiResponse, ILogger logger, CancellationToken cancellationToken)
    {
        context.Response.StatusCode = (int)openAiResponse.StatusCode;
        ForwardResponseHeaders(openAiResponse, context.Response);

        if (openAiResponse.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            await using var responseStream = await openAiResponse.Content.ReadAsStreamAsync(cancellationToken);
            using var reader = new StreamReader(responseStream, Encoding.UTF8);

            while (!reader.EndOfStream && !cancellationToken.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(cancellationToken) ?? string.Empty;
                LogText(logger, DateTime.Now.ToString()+ ":OpenAI 原始流式输出", line);
                await context.Response.WriteAsync(line, cancellationToken);
                await context.Response.WriteAsync("\n", cancellationToken);
                await context.Response.Body.FlushAsync(cancellationToken);
            }

            return;
        }

        var responseText = await openAiResponse.Content.ReadAsStringAsync(cancellationToken);
        LogText(logger, "OpenAI 原始输出", responseText);

        // 非流式响应直接写入原始文本，避免二次 JSON 序列化导致字段顺序或格式变化。
        await context.Response.WriteAsync(responseText, cancellationToken);
    }

    /// <summary>
    /// 读取请求体中的 JSON 对象。
    /// </summary>
    /// <param name="body">请求体流，数据类型为 <see cref="Stream"/>，必填，必须包含合法 JSON 对象。</param>
    public static async Task<JsonObject?> ReadJsonObjectAsync(Stream body)
    {
        return await JsonSerializer.DeserializeAsync<JsonObject>(body, JsonOptions.Default);
    }

    /// <summary>
    /// 构建 OpenAI Chat Completions 请求对象。
    /// </summary>
    /// <param name="ollamaRequest">Ollama /api/chat 请求对象，数据类型为 <see cref="JsonObject"/>，必填。</param>
    /// <param name="options">代理配置，数据类型为 <see cref="ProxyOptions"/>，必填。</param>
    public static JsonObject BuildChatCompletionRequest(JsonObject? ollamaRequest, ProxyOptions options)
    {
        var messages = ollamaRequest?["messages"]?.DeepClone() as JsonArray ?? [];
        var model = NormalizeOpenAIModelName(ollamaRequest?["model"]?.GetValue<string>() ?? options.DefaultModel);
        var stream = ollamaRequest?["stream"]?.GetValue<bool?>() ?? true;

        var openAiRequest = new JsonObject
        {
            ["model"] = model,
            ["messages"] = messages,
            ["stream"] = stream
        };

        CopyOptions(ollamaRequest, openAiRequest);
        return openAiRequest;
    }

    /// <summary>
    /// 构建 OpenAI Chat Completions 请求对象，用于兼容 Ollama /api/generate。
    /// </summary>
    /// <param name="ollamaRequest">Ollama /api/generate 请求对象，数据类型为 <see cref="JsonObject"/>，必填。</param>
    /// <param name="options">代理配置，数据类型为 <see cref="ProxyOptions"/>，必填。</param>
    public static JsonObject BuildGenerateCompletionRequest(JsonObject? ollamaRequest, ProxyOptions options)
    {
        var prompt = ollamaRequest?["prompt"]?.GetValue<string>() ?? string.Empty;
        var model = NormalizeOpenAIModelName(ollamaRequest?["model"]?.GetValue<string>() ?? options.DefaultModel);
        var stream = ollamaRequest?["stream"]?.GetValue<bool?>() ?? true;

        return new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = prompt
                }
            },
            ["stream"] = stream
        };
    }

    /// <summary>
    /// 将请求转发到 OpenAI 兼容接口，节点失败时自动切换到下一个候选节点。
    /// </summary>
    /// <param name="httpClientFactory">HTTP 客户端工厂，数据类型为 <see cref="IHttpClientFactory"/>，必填。</param>
    /// <param name="options">实际使用的后端代理候选配置，数据类型为 <see cref="IReadOnlyList{T}"/>，必填。</param>
    /// <param name="incomingRequest">调用方 HTTP 请求，数据类型为 <see cref="HttpRequest"/>，必填，用于转发必要请求头。</param>
    /// <param name="openAiRequest">OpenAI 请求对象，数据类型为 <see cref="JsonObject"/>，必填。</param>
    /// <param name="stream">是否启用流式响应，数据类型为布尔值，必填。</param>
    /// <param name="logger">日志记录器，数据类型为 <see cref="ILogger"/>，必填。</param>
    /// <param name="cancellationToken">取消令牌，数据类型为 <see cref="CancellationToken"/>，选填。</param>
    public static async Task<HttpResponseMessage> SendToOpenAIAsync(IHttpClientFactory httpClientFactory, IReadOnlyList<ProxyRouteOptions> options, HttpRequest incomingRequest, JsonObject openAiRequest, bool stream, ILogger logger, CancellationToken cancellationToken)
    {
        return await SendWithFailoverAsync(options, item => SendToOpenAINodeAsync(httpClientFactory, item, incomingRequest, openAiRequest, stream, logger, cancellationToken), logger, cancellationToken);
    }

    /// <summary>
    /// 将原始请求体和请求头尽可能无修改转发到 OpenAI 兼容接口，节点失败时自动切换到下一个候选节点。
    /// </summary>
    /// <param name="httpClientFactory">HTTP 客户端工厂，数据类型为 <see cref="IHttpClientFactory"/>，必填。</param>
    /// <param name="options">实际使用的后端代理候选配置，数据类型为 <see cref="IReadOnlyList{T}"/>，必填。</param>
    /// <param name="incomingRequest">调用方 HTTP 请求，数据类型为 <see cref="HttpRequest"/>，必填。</param>
    /// <param name="rawRequestBody">原始请求体字节，数据类型为字节数组，必填。</param>
    /// <param name="stream">是否启用流式响应，数据类型为布尔值，必填。</param>
    /// <param name="logger">日志记录器，数据类型为 <see cref="ILogger"/>，必填。</param>
    /// <param name="cancellationToken">取消令牌，数据类型为 <see cref="CancellationToken"/>，选填。</param>
    public static async Task<HttpResponseMessage> SendRawToOpenAIAsync(IHttpClientFactory httpClientFactory, IReadOnlyList<ProxyRouteOptions> options, HttpRequest incomingRequest, byte[] rawRequestBody, bool stream, ILogger logger, CancellationToken cancellationToken)
    {
        return await SendWithFailoverAsync(options, item => SendRawToOpenAINodeAsync(httpClientFactory, item, incomingRequest, rawRequestBody, stream, logger, cancellationToken), logger, cancellationToken);
    }

    /// <summary>
    /// 写入 Ollama /api/chat 非流式响应。
    /// </summary>
    /// <param name="context">当前 HTTP 上下文，数据类型为 <see cref="HttpContext"/>，必填。</param>
    /// <param name="openAiResponse">OpenAI 响应，数据类型为 <see cref="HttpResponseMessage"/>，必填。</param>
    /// <param name="ollamaRequest">Ollama 请求对象，数据类型为 <see cref="JsonObject"/>，选填。</param>
    /// <param name="logger">日志记录器，数据类型为 <see cref="ILogger"/>，必填。</param>
    /// <param name="cancellationToken">取消令牌，数据类型为 <see cref="CancellationToken"/>，选填。</param>
    public static async Task WriteChatResponseAsync(HttpContext context, HttpResponseMessage openAiResponse, JsonObject? ollamaRequest, ILogger logger, CancellationToken cancellationToken)
    {
        var openAiJson = await openAiResponse.Content.ReadFromJsonAsync<JsonObject>(JsonOptions.Default, cancellationToken);
        LogJson(logger, "OpenAI 原始输出", openAiJson);
        var content = openAiJson?["choices"]?[0]?["message"]?["content"]?.GetValue<string>() ?? string.Empty;
        var role = openAiJson?["choices"]?[0]?["message"]?["role"]?.GetValue<string>() ?? "assistant";

        var response = new JsonObject
        {
            ["model"] = ollamaRequest?["model"]?.GetValue<string>() ?? string.Empty,
            ["created_at"] = DateTimeOffset.UtcNow.ToString("O"),
            ["message"] = new JsonObject
            {
                ["role"] = role,
                ["content"] = content
            },
            ["done"] = true
        };

        LogJson(logger, "Ollama /api/chat 输出", response);
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(response.ToJsonString(JsonOptions.Default), cancellationToken);
    }

    /// <summary>
    /// 写入 Ollama /api/generate 非流式响应。
    /// </summary>
    /// <param name="context">当前 HTTP 上下文，数据类型为 <see cref="HttpContext"/>，必填。</param>
    /// <param name="openAiResponse">OpenAI 响应，数据类型为 <see cref="HttpResponseMessage"/>，必填。</param>
    /// <param name="ollamaRequest">Ollama 请求对象，数据类型为 <see cref="JsonObject"/>，选填。</param>
    /// <param name="logger">日志记录器，数据类型为 <see cref="ILogger"/>，必填。</param>
    /// <param name="cancellationToken">取消令牌，数据类型为 <see cref="CancellationToken"/>，选填。</param>
    public static async Task WriteGenerateResponseAsync(HttpContext context, HttpResponseMessage openAiResponse, JsonObject? ollamaRequest, ILogger logger, CancellationToken cancellationToken)
    {
        var openAiJson = await openAiResponse.Content.ReadFromJsonAsync<JsonObject>(JsonOptions.Default, cancellationToken);
        LogJson(logger, "OpenAI 原始输出", openAiJson);
        var content = openAiJson?["choices"]?[0]?["message"]?["content"]?.GetValue<string>() ?? string.Empty;

        var response = new JsonObject
        {
            ["model"] = ollamaRequest?["model"]?.GetValue<string>() ?? string.Empty,
            ["created_at"] = DateTimeOffset.UtcNow.ToString("O"),
            ["response"] = content,
            ["done"] = true
        };

        LogJson(logger, "Ollama /api/generate 输出", response);
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync(response.ToJsonString(JsonOptions.Default), cancellationToken);
    }

    /// <summary>
    /// 写入 Ollama /api/chat 流式响应。
    /// </summary>
    /// <param name="context">当前 HTTP 上下文，数据类型为 <see cref="HttpContext"/>，必填。</param>
    /// <param name="openAiResponse">OpenAI 响应，数据类型为 <see cref="HttpResponseMessage"/>，必填。</param>
    /// <param name="ollamaRequest">Ollama 请求对象，数据类型为 <see cref="JsonObject"/>，选填。</param>
    /// <param name="logger">日志记录器，数据类型为 <see cref="ILogger"/>，必填。</param>
    /// <param name="cancellationToken">取消令牌，数据类型为 <see cref="CancellationToken"/>，选填。</param>
    public static async Task WriteChatStreamResponseAsync(HttpContext context, HttpResponseMessage openAiResponse, JsonObject? ollamaRequest, ILogger logger, CancellationToken cancellationToken)
    {
        context.Response.ContentType = "application/x-ndjson; charset=utf-8";
        await foreach (var delta in ReadOpenAIStreamAsync(openAiResponse, logger, cancellationToken))
        {
            var response = new JsonObject
            {
                ["model"] = ollamaRequest?["model"]?.GetValue<string>() ?? string.Empty,
                ["created_at"] = DateTimeOffset.UtcNow.ToString("O"),
                ["message"] = new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = delta
                },
                ["done"] = false
            };

            LogJson(logger, "Ollama /api/chat 流式输出", response);
            await context.Response.WriteAsync(response.ToJsonString(JsonOptions.Default), cancellationToken);
            await context.Response.WriteAsync("\n", cancellationToken);
            await context.Response.Body.FlushAsync(cancellationToken);
        }

        await WriteDoneLineAsync(context, ollamaRequest, true, logger, cancellationToken);
    }

    /// <summary>
    /// 写入 Ollama /api/generate 流式响应。
    /// </summary>
    /// <param name="context">当前 HTTP 上下文，数据类型为 <see cref="HttpContext"/>，必填。</param>
    /// <param name="openAiResponse">OpenAI 响应，数据类型为 <see cref="HttpResponseMessage"/>，必填。</param>
    /// <param name="ollamaRequest">Ollama 请求对象，数据类型为 <see cref="JsonObject"/>，选填。</param>
    /// <param name="logger">日志记录器，数据类型为 <see cref="ILogger"/>，必填。</param>
    /// <param name="cancellationToken">取消令牌，数据类型为 <see cref="CancellationToken"/>，选填。</param>
    public static async Task WriteGenerateStreamResponseAsync(HttpContext context, HttpResponseMessage openAiResponse, JsonObject? ollamaRequest, ILogger logger, CancellationToken cancellationToken)
    {
        context.Response.ContentType = "application/x-ndjson; charset=utf-8";
        await foreach (var delta in ReadOpenAIStreamAsync(openAiResponse, logger, cancellationToken))
        {
            var response = new JsonObject
            {
                ["model"] = ollamaRequest?["model"]?.GetValue<string>() ?? string.Empty,
                ["created_at"] = DateTimeOffset.UtcNow.ToString("O"),
                ["response"] = delta,
                ["done"] = false
            };

            LogJson(logger, "Ollama /api/generate 流式输出", response);
            await context.Response.WriteAsync(response.ToJsonString(JsonOptions.Default), cancellationToken);
            await context.Response.WriteAsync("\n", cancellationToken);
            await context.Response.Body.FlushAsync(cancellationToken);
        }

        await WriteDoneLineAsync(context, ollamaRequest, false, logger, cancellationToken);
    }

    /// <summary>
    /// 输出 JSON 日志。
    /// </summary>
    /// <param name="logger">日志记录器，数据类型为 <see cref="ILogger"/>，必填。</param>
    /// <param name="title">日志标题，数据类型为字符串，必填，建议使用简短中文描述。</param>
    /// <param name="json">JSON 节点，数据类型为 <see cref="JsonNode"/>，选填。</param>
    public static void LogJson(ILogger logger, string title, JsonNode? json)
    {
        LogText(logger, title, json?.ToJsonString(JsonOptions.Indented) ?? "null");
    }

    /// <summary>
    /// 输出文本日志。
    /// </summary>
    /// <param name="logger">日志记录器，数据类型为 <see cref="ILogger"/>，必填。</param>
    /// <param name="title">日志标题，数据类型为字符串，必填，建议使用简短中文描述。</param>
    /// <param name="text">日志内容，数据类型为字符串，必填。</param>
    public static void LogText(ILogger logger, string title, string text)
    {
        var logContent = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] {title}:{Environment.NewLine}{text}{Environment.NewLine}";

        // 控制台仅输出摘要，避免请求和响应正文刷屏；完整内容仍写入本地日志文件。
        logger.LogInformation("{Title}成功", title);

        // 同步追加写入本地日志文件，便于排查历史请求和响应数据。
        WriteLogFile(logContent);
    }

    /// <summary>
    /// 透传 OpenAI 响应头。
    /// </summary>
    /// <param name="openAiResponse">OpenAI 响应，数据类型为 <see cref="HttpResponseMessage"/>，必填。</param>
    /// <param name="outgoingResponse">返回给调用方的 HTTP 响应，数据类型为 <see cref="HttpResponse"/>，必填。</param>
    private static void ForwardResponseHeaders(HttpResponseMessage openAiResponse, HttpResponse outgoingResponse)
    {
        foreach (var header in openAiResponse.Headers)
        {
            if (!ShouldSkipResponseHeader(header.Key))
            {
                outgoingResponse.Headers[header.Key] = header.Value.ToArray();
            }
        }

        foreach (var header in openAiResponse.Content.Headers)
        {
            if (!ShouldSkipResponseHeader(header.Key))
            {
                outgoingResponse.Headers[header.Key] = header.Value.ToArray();
            }
        }
    }

    /// <summary>
    /// 判断响应头是否应跳过转发。
    /// </summary>
    /// <param name="headerName">响应头名称，数据类型为字符串，必填。</param>
    private static bool ShouldSkipResponseHeader(string headerName)
    {
        return string.Equals(headerName, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
            || string.Equals(headerName, "Connection", StringComparison.OrdinalIgnoreCase)
            || string.Equals(headerName, "Keep-Alive", StringComparison.OrdinalIgnoreCase)
            || string.Equals(headerName, "Proxy-Authenticate", StringComparison.OrdinalIgnoreCase)
            || string.Equals(headerName, "Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
            || string.Equals(headerName, "Trailer", StringComparison.OrdinalIgnoreCase)
            || string.Equals(headerName, "Upgrade", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 规范化 OpenAI 兼容接口使用的模型名称。
    /// </summary>
    /// <param name="model">请求模型名称，数据类型为字符串，必填。</param>
    private static string NormalizeOpenAIModelName(string model)
    {
        if (model.StartsWith("GLM-", StringComparison.OrdinalIgnoreCase))
        {
            // 智谱 GLM 接口通常使用小写模型名前缀，转发前统一转换避免大小写不兼容。
            return string.Concat("glm-", model[4..]);
        }

        if (model.StartsWith("claude-", StringComparison.OrdinalIgnoreCase))
        {
            // Claude OpenAI 兼容接口通常要求小写模型名前缀，转发前统一规范化。
            return string.Concat("claude-", model[7..]);
        }

        return model;
    }

    /// <summary>
    /// 复制 Ollama options 中可直接映射到 OpenAI 的参数。
    /// </summary>
    /// <param name="ollamaRequest">Ollama 请求对象，数据类型为 <see cref="JsonObject"/>，选填。</param>
    /// <param name="openAiRequest">OpenAI 请求对象，数据类型为 <see cref="JsonObject"/>，必填。</param>
    private static void CopyOptions(JsonObject? ollamaRequest, JsonObject openAiRequest)
    {
        var options = ollamaRequest?["options"] as JsonObject;
        if (options is null)
        {
            return;
        }

        // 仅映射两边语义一致的常见参数，避免把 Ollama 私有参数错误透传给 OpenAI。
        CopyNumber(options, openAiRequest, "temperature", "temperature");
        CopyNumber(options, openAiRequest, "top_p", "top_p");
        CopyNumber(options, openAiRequest, "num_predict", "max_tokens");
    }

    /// <summary>
    /// 复制数值类型配置项。
    /// </summary>
    /// <param name="source">源 JSON 对象，数据类型为 <see cref="JsonObject"/>，必填。</param>
    /// <param name="target">目标 JSON 对象，数据类型为 <see cref="JsonObject"/>，必填。</param>
    /// <param name="sourceName">源字段名称，数据类型为字符串，必填，必须为非空字段名。</param>
    /// <param name="targetName">目标字段名称，数据类型为字符串，必填，必须为非空字段名。</param>
    private static void CopyNumber(JsonObject source, JsonObject target, string sourceName, string targetName)
    {
        if (source[sourceName] is not null)
        {
            target[targetName] = source[sourceName]!.DeepClone();
        }
    }

    /// <summary>
    /// 将原始请求体和请求头转发到单个 OpenAI 兼容节点。
    /// </summary>
    /// <param name="httpClientFactory">HTTP 客户端工厂，数据类型为 <see cref="IHttpClientFactory"/>，必填。</param>
    /// <param name="options">实际使用的后端代理配置，数据类型为 <see cref="ProxyRouteOptions"/>，必填。</param>
    /// <param name="incomingRequest">调用方 HTTP 请求，数据类型为 <see cref="HttpRequest"/>，必填。</param>
    /// <param name="rawRequestBody">原始请求体字节，数据类型为字节数组，必填。</param>
    /// <param name="stream">是否启用流式响应，数据类型为布尔值，必填。</param>
    /// <param name="logger">日志记录器，数据类型为 <see cref="ILogger"/>，必填。</param>
    /// <param name="cancellationToken">取消令牌，数据类型为 <see cref="CancellationToken"/>，选填。</param>
    private static async Task<HttpResponseMessage> SendRawToOpenAINodeAsync(IHttpClientFactory httpClientFactory, ProxyRouteOptions options, HttpRequest incomingRequest, byte[] rawRequestBody, bool stream, ILogger logger, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.TargetUrl))
        {
            throw new InvalidOperationException("Proxy:TargetUrl 不能为空。");
        }

        var client = httpClientFactory.CreateClient("OpenAI");
        var outgoingRequestBody = EnsureReasoningEffort(rawRequestBody);
        var request = new HttpRequestMessage(HttpMethod.Post, options.TargetUrl)
        {
            Content = new ByteArrayContent(outgoingRequestBody)
        };

        ForwardRequestHeaders(incomingRequest, request);
        LogOutgoingUserAgent(logger, request);
        if (!string.IsNullOrWhiteSpace(options.ApiKey))
        {
            // 配置中的 Key 优先，避免调用方传入的 Authorization 覆盖目标服务认证。
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        }

        var completionOption = stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;
        var response = await client.SendAsync(request, completionOption, cancellationToken);
        return response;
    }

    /// <summary>
    /// 将请求转发到单个 OpenAI 兼容节点。
    /// </summary>
    /// <param name="httpClientFactory">HTTP 客户端工厂，数据类型为 <see cref="IHttpClientFactory"/>，必填。</param>
    /// <param name="options">实际使用的后端代理配置，数据类型为 <see cref="ProxyRouteOptions"/>，必填。</param>
    /// <param name="incomingRequest">调用方 HTTP 请求，数据类型为 <see cref="HttpRequest"/>，必填，用于转发必要请求头。</param>
    /// <param name="openAiRequest">OpenAI 请求对象，数据类型为 <see cref="JsonObject"/>，必填。</param>
    /// <param name="stream">是否启用流式响应，数据类型为布尔值，必填。</param>
    /// <param name="logger">日志记录器，数据类型为 <see cref="ILogger"/>，必填。</param>
    /// <param name="cancellationToken">取消令牌，数据类型为 <see cref="CancellationToken"/>，选填。</param>
    private static async Task<HttpResponseMessage> SendToOpenAINodeAsync(IHttpClientFactory httpClientFactory, ProxyRouteOptions options, HttpRequest incomingRequest, JsonObject openAiRequest, bool stream, ILogger logger, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.TargetUrl))
        {
            throw new InvalidOperationException("Proxy:TargetUrl 不能为空。");
        }

        var client = httpClientFactory.CreateClient("OpenAI");
        EnsureReasoningEffort(openAiRequest);
        var requestText = openAiRequest.ToJsonString(JsonOptions.Default);
        var request = new HttpRequestMessage(HttpMethod.Post, options.TargetUrl)
        {
            Content = new StringContent(requestText, Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrWhiteSpace(options.ApiKey))
        {
            // 使用 Bearer Token 方式传递 OpenAI API Key，兼容大多数 OpenAI 风格服务。
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        }

        ForwardRequestHeaders(incomingRequest, request);
        LogOutgoingUserAgent(logger, request);

        var completionOption = stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;
        var response = await client.SendAsync(request, completionOption, cancellationToken);
        return response;
    }

    /// <summary>
    /// 确保 OpenAI 兼容请求包含最高推理强度。
    /// </summary>
    /// <param name="rawRequestBody">原始请求体字节，数据类型为字节数组，必填，必须包含合法 JSON 对象。</param>
    private static byte[] EnsureReasoningEffort(byte[] rawRequestBody)
    {
        var requestText = Encoding.UTF8.GetString(rawRequestBody);
        if (string.IsNullOrWhiteSpace(requestText))
        {
            return rawRequestBody;
        }

        var requestJson = JsonSerializer.Deserialize<JsonObject>(requestText, JsonOptions.Default);
        if (requestJson is null)
        {
            return rawRequestBody;
        }

        EnsureReasoningEffort(requestJson);
        return Encoding.UTF8.GetBytes(requestJson.ToJsonString(JsonOptions.Default));
    }

    /// <summary>
    /// 确保 OpenAI 兼容请求对象包含最高推理强度。
    /// </summary>
    /// <param name="openAiRequest">OpenAI 请求对象，数据类型为 <see cref="JsonObject"/>，必填。</param>
    private static void EnsureReasoningEffort(JsonObject openAiRequest)
    {
        if (openAiRequest[ReasoningEffortName] is not null)
        {
            return;
        }

        // 调用方未指定思考强度时，默认使用最高推理强度，已有配置不覆盖。
        openAiRequest[ReasoningEffortName] = HighestReasoningEffort;
    }

    /// <summary>
    /// 按配置顺序尝试候选节点，遇到可重试失败时自动切换到下一个节点。
    /// </summary>
    /// <param name="options">后端代理候选配置，数据类型为 <see cref="IReadOnlyList{T}"/>，必填。</param>
    /// <param name="sendAsync">单节点发送委托，数据类型为异步函数，必填。</param>
    /// <param name="logger">日志记录器，数据类型为 <see cref="ILogger"/>，必填。</param>
    /// <param name="cancellationToken">取消令牌，数据类型为 <see cref="CancellationToken"/>，选填。</param>
    private static async Task<HttpResponseMessage> SendWithFailoverAsync(IReadOnlyList<ProxyRouteOptions> options, Func<ProxyRouteOptions, Task<HttpResponseMessage>> sendAsync, ILogger logger, CancellationToken cancellationToken)
    {
        Exception? lastException = null;
        HttpResponseMessage? lastResponse = null;

        for (var index = 0; index < options.Count; index++)
        {
            var option = options[index];
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var response = await sendAsync(option);
                var failoverReason = await GetFailoverReasonAsync(response, cancellationToken);
                if (failoverReason is null)
                {
                    return response;
                }

                if (index == options.Count - 1)
                {
                    if (IsContextLengthExceededReason(failoverReason))
                    {
                        // 上游上下文超限错误统一转换为 502，避免前端误判为普通业务参数错误。
                        return await BuildBadGatewayResponseAsync(response, cancellationToken);
                    }

                    return response;
                }
                LogFailover(logger, option, options[index + 1], failoverReason);
                lastResponse?.Dispose();
                lastResponse = response;
            }
            catch (HttpRequestException ex) when (index < options.Count - 1)
            {
                // 网络类异常通常代表当前节点不可用，继续尝试后续候选节点。
                LogFailover(logger, option, options[index + 1], ex.Message);
                lastException = ex;
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested && index < options.Count - 1)
            {
                // 上游超时属于可切换场景，但调用方主动取消时不吞掉取消信号。
                LogFailover(logger, option, options[index + 1], ex.Message);
                lastException = ex;
            }
        }

        if (lastResponse is not null)
        {
            return lastResponse;
        }

        throw lastException ?? new InvalidOperationException("没有可用的代理节点。");
    }

    /// <summary>
    /// 解析上游响应是否需要失败切换，并提取原因。
    /// </summary>
    /// <param name="response">上游响应，数据类型为 <see cref="HttpResponseMessage"/>，必填。</param>
    /// <param name="cancellationToken">取消令牌，数据类型为 <see cref="CancellationToken"/>，选填。</param>
    private static async Task<string?> GetFailoverReasonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (ShouldFailover(response.StatusCode))
        {
            return $"HTTP {(int)response.StatusCode}";
        }

        if (!response.IsSuccessStatusCode && await IsContextLengthExceededResponseAsync(response, cancellationToken))
        {
            return "context_length_exceeded";
        }

        return null;
    }

    /// <summary>
    /// 判断是否为上下文超限错误。
    /// </summary>
    /// <param name="response">上游响应，数据类型为 <see cref="HttpResponseMessage"/>，必填。</param>
    /// <param name="cancellationToken">取消令牌，数据类型为 <see cref="CancellationToken"/>，选填。</param>
    private static async Task<bool> IsContextLengthExceededResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var responseText = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(responseText))
        {
            return false;
        }

        try
        {
            var json = JsonSerializer.Deserialize<JsonObject>(responseText, JsonOptions.Default);
            return IsContextLengthExceededError(json);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// 判断 JSON 错误对象是否为上下文超限错误。
    /// </summary>
    /// <param name="json">错误 JSON 对象，数据类型为 <see cref="JsonObject"/>，选填。</param>
    private static bool IsContextLengthExceededError(JsonObject? json)
    {
        return string.Equals(json?["error"]?["code"]?.GetValue<string>(), "context_length_exceeded", StringComparison.OrdinalIgnoreCase)
            || string.Equals(json?["error"]?["type"]?.GetValue<string>(), "invalid_request_error", StringComparison.OrdinalIgnoreCase)
                && (json?["error"]?["message"]?.GetValue<string>() ?? string.Empty).Contains("context window", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 判断原因是否属于上下文超限。
    /// </summary>
    /// <param name="reason">失败原因，数据类型为字符串，选填。</param>
    private static bool IsContextLengthExceededReason(string reason)
    {
        return string.Equals(reason, "context_length_exceeded", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 构建 502 响应并透传原始错误内容。
    /// </summary>
    /// <param name="response">上游响应，数据类型为 <see cref="HttpResponseMessage"/>，必填。</param>
    /// <param name="cancellationToken">取消令牌，数据类型为 <see cref="CancellationToken"/>，选填。</param>
    private static async Task<HttpResponseMessage> BuildBadGatewayResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var errorText = await response.Content.ReadAsStringAsync(cancellationToken);
        var badGatewayResponse = new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent(errorText, Encoding.UTF8, response.Content.Headers.ContentType?.MediaType ?? "application/json")
        };

        foreach (var header in response.Headers)
        {
            badGatewayResponse.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        foreach (var header in response.Content.Headers)
        {
            if (!string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                badGatewayResponse.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        return badGatewayResponse;
    }

    /// <summary>
    /// 判断响应状态码是否需要切换到下一个代理节点。
    /// </summary>
    /// <param name="statusCode">HTTP 响应状态码，数据类型为 <see cref="HttpStatusCode"/>，必填。</param>
    private static bool ShouldFailover(HttpStatusCode statusCode)
    {
        var code = (int)statusCode;
        return code >= 500
            || statusCode == HttpStatusCode.RequestTimeout
            || code == 429;
    }

    /// <summary>
    /// 输出代理节点失败切换日志。
    /// </summary>
    /// <param name="logger">日志记录器，数据类型为 <see cref="ILogger"/>，必填。</param>
    /// <param name="from">原代理节点配置，数据类型为 <see cref="ProxyRouteOptions"/>，必填。</param>
    /// <param name="to">目标代理节点配置，数据类型为 <see cref="ProxyRouteOptions"/>，必填。</param>
    /// <param name="reason">切换原因，数据类型为字符串，必填。</param>
    private static void LogFailover(ILogger logger, ProxyRouteOptions from, ProxyRouteOptions to, string reason)
    {
        logger.LogWarning("代理节点失败切换：从 {From} 切换至 {To}，原因：{Reason}", from.TargetUrl, to.TargetUrl, reason);
    }

    /// <summary>
    /// 尽可能转发调用方请求头。
    /// </summary>
    /// <param name="incomingRequest">调用方 HTTP 请求，数据类型为 <see cref="HttpRequest"/>，必填。</param>
    /// <param name="outgoingRequest">转发到 OpenAI 的 HTTP 请求，数据类型为 <see cref="HttpRequestMessage"/>，必填。</param>
    private static void ForwardRequestHeaders(HttpRequest incomingRequest, HttpRequestMessage outgoingRequest)
    {
        foreach (var header in incomingRequest.Headers)
        {
            if (ShouldSkipRequestHeader(header.Key))
            {
                continue;
            }

            // 优先按普通请求头写入，失败时再按内容头写入，尽可能保留原始调用方信息。
            if (!outgoingRequest.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
            {
                outgoingRequest.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            }
        }

        AppendCopilotUserAgent(incomingRequest, outgoingRequest);
    }

    /// <summary>
    /// 在原始 User-Agent 后追加代理标识。
    /// </summary>
    /// <param name="incomingRequest">调用方 HTTP 请求，数据类型为 <see cref="HttpRequest"/>，必填。</param>
    /// <param name="outgoingRequest">转发到 OpenAI 的 HTTP 请求，数据类型为 <see cref="HttpRequestMessage"/>，必填。</param>
    private static void AppendCopilotUserAgent(HttpRequest incomingRequest, HttpRequestMessage outgoingRequest)
    {
        var sourceUserAgent = incomingRequest.Headers.TryGetValue("User-Agent", out var userAgentValues)
            ? userAgentValues.ToString()
            : string.Empty;
        var targetUserAgent = string.IsNullOrWhiteSpace(sourceUserAgent)
            ? CopilotUserAgentProduct
            : $"{sourceUserAgent} {CopilotUserAgentProduct}";

        // 先移除已透传的 User-Agent，再写入追加后的完整 UA，确保上游收到的是原始 UA 后追加代理标识。
        outgoingRequest.Headers.Remove("User-Agent");
        outgoingRequest.Headers.TryAddWithoutValidation("User-Agent", targetUserAgent);
    }

    /// <summary>
    /// 输出最终转发到上游的 User-Agent。
    /// </summary>
    /// <param name="logger">日志记录器，数据类型为 <see cref="ILogger"/>，必填。</param>
    /// <param name="outgoingRequest">转发到 OpenAI 的 HTTP 请求，数据类型为 <see cref="HttpRequestMessage"/>，必填。</param>
    private static void LogOutgoingUserAgent(ILogger logger, HttpRequestMessage outgoingRequest)
    {
        var userAgent = outgoingRequest.Headers.TryGetValues("User-Agent", out var values)
            ? string.Join(" ", values)
            : string.Empty;

        // 输出发送前最终 UA，便于核对代理标识是否已追加到上游请求。
        LogText(logger, "OpenAI 转发 User-Agent", userAgent);
    }

    /// <summary>
    /// 判断请求头是否应跳过转发。
    /// </summary>
    /// <param name="headerName">请求头名称，数据类型为字符串，必填。</param>
    private static bool ShouldSkipRequestHeader(string headerName)
    {
        return string.Equals(headerName, "Host", StringComparison.OrdinalIgnoreCase)
            || string.Equals(headerName, "Content-Length", StringComparison.OrdinalIgnoreCase)
            || string.Equals(headerName, "Connection", StringComparison.OrdinalIgnoreCase)
            || string.Equals(headerName, "Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
            || string.Equals(headerName, "Keep-Alive", StringComparison.OrdinalIgnoreCase)
            || string.Equals(headerName, "Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
            || string.Equals(headerName, "Proxy-Authenticate", StringComparison.OrdinalIgnoreCase)
            || string.Equals(headerName, "Trailer", StringComparison.OrdinalIgnoreCase)
            || string.Equals(headerName, "Upgrade", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 读取 OpenAI SSE 流并提取文本增量。
    /// </summary>
    /// <param name="openAiResponse">OpenAI 响应，数据类型为 <see cref="HttpResponseMessage"/>，必填。</param>
    /// <param name="logger">日志记录器，数据类型为 <see cref="ILogger"/>，必填。</param>
    /// <param name="cancellationToken">取消令牌，数据类型为 <see cref="CancellationToken"/>，选填。</param>
    private static async IAsyncEnumerable<string> ReadOpenAIStreamAsync(HttpResponseMessage openAiResponse, ILogger logger, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var stream = await openAiResponse.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        while (!reader.EndOfStream && !cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data: ", StringComparison.Ordinal))
            {
                continue;
            }

            LogText(logger,DateTime.Now.ToString()+ ":OpenAI 原始流式输出", line);
            var payload = line[6..].Trim();
            if (payload == "[DONE]")
            {
                yield break;
            }

            var json = JsonSerializer.Deserialize<JsonObject>(payload, JsonOptions.Default);
            var delta = json?["choices"]?[0]?["delta"]?["content"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(delta))
            {
                yield return delta;
            }
        }
    }

    /// <summary>
    /// 写入 Ollama 流式结束行。
    /// </summary>
    /// <param name="context">当前 HTTP 上下文，数据类型为 <see cref="HttpContext"/>，必填。</param>
    /// <param name="ollamaRequest">Ollama 请求对象，数据类型为 <see cref="JsonObject"/>，选填。</param>
    /// <param name="isChat">是否为 /api/chat 响应，数据类型为布尔值，必填。</param>
    /// <param name="logger">日志记录器，数据类型为 <see cref="ILogger"/>，必填。</param>
    /// <param name="cancellationToken">取消令牌，数据类型为 <see cref="CancellationToken"/>，选填。</param>
    private static async Task WriteDoneLineAsync(HttpContext context, JsonObject? ollamaRequest, bool isChat, ILogger logger, CancellationToken cancellationToken)
    {
        var response = new JsonObject
        {
            ["model"] = ollamaRequest?["model"]?.GetValue<string>() ?? string.Empty,
            ["created_at"] = DateTimeOffset.UtcNow.ToString("O"),
            ["done"] = true
        };

        if (isChat)
        {
            response["message"] = new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = string.Empty
            };
        }
        else
        {
            response["response"] = string.Empty;
        }

        LogJson(logger, isChat ? "Ollama /api/chat 流式结束输出" : "Ollama /api/generate 流式结束输出", response);
        await context.Response.WriteAsync(response.ToJsonString(JsonOptions.Default), cancellationToken);
        await context.Response.WriteAsync("\n", cancellationToken);
    }

    /// <summary>
    /// 将日志内容写入本地文件。
    /// </summary>
    /// <param name="content">日志内容，数据类型为字符串，必填。</param>
    private static void WriteLogFile(string content)
    {
        var logDirectory = Path.Combine(AppContext.BaseDirectory, "logs");
        Directory.CreateDirectory(logDirectory);

        var logFile = Path.Combine(logDirectory, $"ollama-openai-{DateTimeOffset.Now:yyyyMMdd}.log");
        File.AppendAllText(logFile, content, Encoding.UTF8);
    }
}
