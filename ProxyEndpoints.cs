using System.Text.Json;
using System.Text.Json.Nodes;
using static ProxyHelpers;

/// <summary>
/// 代理接口映射扩展。
/// </summary>
public static class ProxyEndpoints
{
    /// <summary>
    /// 注册 Ollama 与 OpenAI 兼容代理接口。
    /// </summary>
    /// <param name="app">Web 应用实例，数据类型为 <see cref="WebApplication"/>，必填。</param>
    public static void MapProxyEndpoints(this WebApplication app)
    {
        var proxyLogger = app.Logger;

        app.MapPost("/api/chat", async (HttpContext context, IHttpClientFactory httpClientFactory, IConfiguration configuration) =>
        {
            var options = configuration.GetSection("Proxy").Get<ProxyOptions>() ?? new ProxyOptions();
            JsonObject? request;
            try
            {
                request = await ReadJsonObjectAsync(context.Request.Body);
                proxyLogger.LogInformation("Ollama /api/chat 输入成功");
            }
            catch (JsonException ex)
            {
                proxyLogger.LogWarning(ex, "Ollama /api/chat 输入失败");
                throw;
            }

            var stream = request?["stream"]?.GetValue<bool?>() ?? true;
            LogJson(proxyLogger, "Ollama /api/chat 输入", request);

            var openAiRequest = BuildChatCompletionRequest(request, options);
            var routeOptions = ResolveProxyRoutes(options, openAiRequest["model"]?.GetValue<string>());
            LogJson(proxyLogger, "OpenAI 转发输入", openAiRequest);
            var openAiResponse = await SendToOpenAIAsync(httpClientFactory, routeOptions, context.Request, openAiRequest, stream, proxyLogger, context.RequestAborted);
            if (!openAiResponse.IsSuccessStatusCode)
            {
                // 上游返回错误状态码时直接透传，避免 EnsureSuccessStatusCode 抛出未处理异常。
                await WriteOpenAIRawResponseAsync(context, openAiResponse, proxyLogger, context.RequestAborted);
                return;
            }

            if (stream)
            {
                await WriteChatStreamResponseAsync(context, openAiResponse, request, proxyLogger, context.RequestAborted);
                return;
            }

            await WriteChatResponseAsync(context, openAiResponse, request, proxyLogger, context.RequestAborted);
        });

        app.MapPost("/api/generate", async (HttpContext context, IHttpClientFactory httpClientFactory, IConfiguration configuration) =>
        {
            var options = configuration.GetSection("Proxy").Get<ProxyOptions>() ?? new ProxyOptions();
            JsonObject? request;
            try
            {
                request = await ReadJsonObjectAsync(context.Request.Body);
                proxyLogger.LogInformation("Ollama /api/generate 输入成功");
            }
            catch (JsonException ex)
            {
                proxyLogger.LogWarning(ex, "Ollama /api/generate 输入失败");
                throw;
            }

            var stream = request?["stream"]?.GetValue<bool?>() ?? true;
            LogJson(proxyLogger, "Ollama /api/generate 输入", request);

            var openAiRequest = BuildGenerateCompletionRequest(request, options);
            var routeOptions = ResolveProxyRoutes(options, openAiRequest["model"]?.GetValue<string>());
            LogJson(proxyLogger, "OpenAI 转发输入", openAiRequest);
            var openAiResponse = await SendToOpenAIAsync(httpClientFactory, routeOptions, context.Request, openAiRequest, stream, proxyLogger, context.RequestAborted);
            if (!openAiResponse.IsSuccessStatusCode)
            {
                // 上游返回错误状态码时直接透传，避免 EnsureSuccessStatusCode 抛出未处理异常。
                await WriteOpenAIRawResponseAsync(context, openAiResponse, proxyLogger, context.RequestAborted);
                return;
            }

            if (stream)
            {
                await WriteGenerateStreamResponseAsync(context, openAiResponse, request, proxyLogger, context.RequestAborted);
                return;
            }

            await WriteGenerateResponseAsync(context, openAiResponse, request, proxyLogger, context.RequestAborted);
        });

        app.MapPost("/v1/chat/completions", async (HttpContext context, IHttpClientFactory httpClientFactory, IConfiguration configuration) =>
        {
            var options = configuration.GetSection("Proxy").Get<ProxyOptions>() ?? new ProxyOptions();
            var rawRequestBody = await ReadRequestBodyAsBytesAsync(context.Request, context.RequestAborted);
            var rawRequestText = DecodeRequestBodyForLog(rawRequestBody);
            bool stream;
            string? model;
            try
            {
                stream = TryGetStreamValue(rawRequestText);
                model = TryGetModelValue(rawRequestText);
                proxyLogger.LogInformation("OpenAI /v1/chat/completions 输入成功");
            }
            catch (JsonException ex)
            {
                proxyLogger.LogWarning(ex, "OpenAI /v1/chat/completions 输入失败");
                throw;
            }

            var routeOptions = ResolveProxyRoutes(options, model);
            LogText(proxyLogger, "OpenAI /v1/chat/completions 原始输入", rawRequestText);

            var openAiResponse = await SendRawToOpenAIAsync(httpClientFactory, routeOptions, context.Request, rawRequestBody, stream, proxyLogger, context.RequestAborted);
            await WriteOpenAIRawResponseAsync(context, openAiResponse, proxyLogger, context.RequestAborted);
        });

        app.MapPost("/chat/completions", async (HttpContext context, IHttpClientFactory httpClientFactory, IConfiguration configuration) =>
        {
            var options = configuration.GetSection("Proxy").Get<ProxyOptions>() ?? new ProxyOptions();
            var rawRequestBody = await ReadRequestBodyAsBytesAsync(context.Request, context.RequestAborted);
            var rawRequestText = DecodeRequestBodyForLog(rawRequestBody);
            bool stream;
            string? model;
            try
            {
                stream = TryGetStreamValue(rawRequestText);
                model = TryGetModelValue(rawRequestText);
                proxyLogger.LogInformation("OpenAI /chat/completions 输入成功");
            }
            catch (JsonException ex)
            {
                proxyLogger.LogWarning(ex, "OpenAI /chat/completions 输入失败");
                throw;
            }

            var routeOptions = ResolveProxyRoutes(options, model);
            LogText(proxyLogger, "OpenAI /chat/completions 原始输入", rawRequestText);

            var openAiResponse = await SendRawToOpenAIAsync(httpClientFactory, routeOptions, context.Request, rawRequestBody, stream, proxyLogger, context.RequestAborted);
            await WriteOpenAIRawResponseAsync(context, openAiResponse, proxyLogger, context.RequestAborted);
        });
    }
}
