var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<ProxyOptions>(builder.Configuration.GetSection("Proxy"));
builder.Services.AddHttpClient("OpenAI", client =>
{
    // 设置默认超时时间，避免上游接口长时间无响应导致请求堆积。
    client.Timeout = TimeSpan.FromMinutes(10);
});

var app = builder.Build();
app.MapProxyEndpoints();
app.Run();
