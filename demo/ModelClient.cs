using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QqBridgeDirect;

internal enum ModelProvider { DeepSeek, OpenAI }

internal sealed record ModelProfile(string Name, string DefaultModel, Uri Endpoint)
{
    public static ModelProfile For(ModelProvider provider) => provider switch
    {
        ModelProvider.DeepSeek => new("DeepSeek", "deepseek-flash", new Uri("https://api.deepseek.com/chat/completions")),
        ModelProvider.OpenAI => new("OpenAI", "gpt-5.4-mini", new Uri("https://api.openai.com/v1/chat/completions")),
        _ => throw new ArgumentOutOfRangeException(nameof(provider))
    };
}

internal sealed class ModelSettings(ModelProvider provider, string model, string key, bool useSystemProxy)
{
    public ModelProvider Provider { get; } = provider;
    public string Model { get; } = model;
    public string Key { get; } = key;
    public bool UseSystemProxy { get; } = useSystemProxy;
}

internal sealed record ModelMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] string Content);

internal sealed class UserError(string message) : Exception(message);

internal sealed class ModelClient(HttpClient client)
{
    private static readonly HttpClient DirectClient = CreateClient(false);
    private static readonly HttpClient SystemProxyClient = CreateClient(true);

    public static ModelClient Create(ModelSettings settings) =>
        new(settings.UseSystemProxy ? SystemProxyClient : DirectClient);

    private static HttpClient CreateClient(bool useProxy) => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = useProxy,
        ConnectTimeout = TimeSpan.FromSeconds(8),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = 512 * 1024
    };

    public async Task<string> CompleteAsync(
        ModelSettings settings, IReadOnlyList<ModelMessage> messages, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(settings.Key))
            throw new UserError("请先填写对应服务商的 API 密钥。");
        if (string.IsNullOrWhiteSpace(settings.Model))
            throw new UserError("请填写服务商接受的模型名称。");

        var profile = ModelProfile.For(settings.Provider);
        var payload = new Dictionary<string, object>
        {
            ["model"] = settings.Model,
            ["messages"] = messages,
            ["stream"] = false
        };
        if (settings.Provider == ModelProvider.DeepSeek)
        {
            payload["max_tokens"] = 768;
            payload["thinking"] = new { type = "disabled" };
        }
        else
        {
            payload["max_completion_tokens"] = 1536;
            payload["store"] = false;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, profile.Endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Key);
        request.Content = JsonContent.Create(payload);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            using var response = await client.SendAsync(request, deadline.Token);
            if (!response.IsSuccessStatusCode)
                throw new UserError(ExplainStatus(profile.Name, (int)response.StatusCode));

            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(deadline.Token));
            var choices = document.RootElement.Property("choices");
            if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                throw new UserError($"{profile.Name} 没有返回可用的回答。");

            var choice = choices[0];
            var reason = choice.String("finish_reason");
            if (reason == "length")
                throw new UserError($"{profile.Name} 的回答达到长度上限，这条没有发往 QQ。");
            if (reason.Length != 0 && reason != "stop")
                throw new UserError($"{profile.Name} 没有完成文字回答。");

            var reply = choice.Property("message").String("content").Trim();
            if (reply.Length == 0)
                throw new UserError($"{profile.Name} 没有返回文字。");
            return reply;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new UserError($"{profile.Name} 调用超时，请检查网络后再试。");
        }
        catch (HttpRequestException)
        {
            throw new UserError($"无法连接 {profile.Name}，请检查网络或系统代理设置。");
        }
        catch (JsonException)
        {
            throw new UserError($"{profile.Name} 返回了无法识别的数据，请稍后重试。");
        }
    }

    private static string ExplainStatus(string provider, int status) => status switch
    {
        400 or 422 => $"{provider} 拒绝了请求（{status}），请核对模型名称和接口支持情况。",
        401 => $"{provider} 未接受 API 密钥（401），请确认密钥属于所选服务商。",
        402 => $"{provider} 账户余额不足（402）。",
        403 => $"{provider} 拒绝访问（403），请检查账户和密钥权限。",
        404 => $"{provider} 找不到所选模型（404），请核对模型名称和访问权限。",
        429 => $"{provider} 达到限额（429），请检查配额或稍后再试。",
        >= 500 => $"{provider} 服务暂时不可用（{status}），请稍后再试。",
        _ => $"{provider} 返回 HTTP {status}，请检查服务商状态。"
    };
}

internal static class WireJson
{
    public static JsonElement Property(this JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;

    public static string String(this JsonElement value, string name)
    {
        var field = value.Property(name);
        return field.ValueKind == JsonValueKind.String ? field.GetString() ?? "" : "";
    }

    public static long Number(this JsonElement value, string name)
    {
        var field = value.Property(name);
        if (field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var number))
            return number;
        return long.TryParse(value.String(name), out number) ? number : 0;
    }
}
