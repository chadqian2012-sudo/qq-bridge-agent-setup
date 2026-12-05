using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QqBridgeDirect;

internal enum ModelProvider { DeepSeek, OpenAI }

internal sealed record ModelOption(string Id, string WebTool, string[] Efforts, string[] Tiers)
{
    public override string ToString() => Id;
}

internal sealed record ModelProfile(string Name, Uri Endpoint, ModelOption[] Models)
{
    private static readonly string[] DeepSeekEfforts = ["none", "low", "high", "max"];
    private static readonly string[] GptSixEfforts = ["low", "medium", "high", "xhigh", "max"];
    private static readonly string[] GptSixOptionalEfforts = ["none", "low", "medium", "high", "xhigh", "max"];
    private static readonly string[] FastTiers = ["default", "fast"];
    private static readonly string[] AcceleratedTiers = ["default", "fast", "ultrafast"];
    private static readonly ModelProfile DeepSeek = new("DeepSeek", new Uri("https://api.deepseek.com/responses"),
    [
        new("deepseek-flash", "deepseek_web_search", DeepSeekEfforts, []),
        new("deepseek-v4-pro", "web_search", DeepSeekEfforts, [])
    ]);
    private static readonly ModelProfile OpenAI = new("OpenAI", new Uri("https://api.openai.com/v1/responses"),
    [
        new("gpt-5.4-mini", "web_search", ["none", "low", "medium", "high", "xhigh"], ["default"]),
        new("gpt-6-luna", "web_search", GptSixOptionalEfforts, FastTiers),
        new("gpt-6.1-terra", "web_search", GptSixOptionalEfforts, FastTiers),
        new("gpt-6.1-sol", "web_search", GptSixEfforts, AcceleratedTiers),
        new("gpt-6.2-sol", "web_search", GptSixEfforts, AcceleratedTiers),
        new("gpt-6.2-astra", "web_search", GptSixEfforts, AcceleratedTiers)
    ]);

    public static ModelProfile For(ModelProvider provider) => provider switch
    {
        ModelProvider.DeepSeek => DeepSeek,
        ModelProvider.OpenAI => OpenAI,
        _ => throw new ArgumentOutOfRangeException(nameof(provider))
    };

    public static string TierLabel(string tier) => tier switch
    {
        "default" or "standard" => "标准",
        "fast" or "priority" => "Fast",
        "ultrafast" => "UltraFast",
        _ => ""
    };
}

internal sealed class ModelSettings(
    ModelProvider provider, string model, string key, bool useSystemProxy, string effort, string tier, bool webSearch)
{
    public ModelProvider Provider { get; } = provider;
    public string Model { get; } = model;
    public string Key { get; } = key;
    public bool UseSystemProxy { get; } = useSystemProxy;
    public string Effort { get; } = effort;
    public string Tier { get; } = tier;
    public bool WebSearch { get; } = webSearch;
}

internal sealed record ModelMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] string Content);

internal sealed record ModelAnswer(
    string Text, IReadOnlyList<string> Sources, string Model, string ServiceTier, long? ReasoningTokens);

internal sealed class UserError(string message) : Exception(message);

internal sealed class ModelClient(HttpClient client)
{
    private static readonly HttpClient DirectClient = CreateClient(false);
    private static readonly HttpClient SystemProxyClient = CreateClient(true);

    public static ModelClient Create(bool useSystemProxy) => new(useSystemProxy ? SystemProxyClient : DirectClient);

    private static HttpClient CreateClient(bool useProxy) => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = useProxy,
        ConnectTimeout = TimeSpan.FromSeconds(8),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = 2 * 1024 * 1024
    };

    public async Task<ModelOption[]> ListModelsAsync(ModelProvider provider, string key, CancellationToken cancellation)
    {
        var profile = ModelProfile.For(provider);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(profile.Endpoint, "models"));
        using var document = await RequestAsync(profile.Name, request, key, 15, cancellation);
        if (document.RootElement.Property("data").ValueKind != JsonValueKind.Array)
            throw new UserError($"{profile.Name} 没有返回可识别的模型列表。");

        var available = document.RootElement.Array("data").ToArray();
        var compatible = new List<ModelOption>();
        foreach (var option in profile.Models)
        {
            var entry = available.FirstOrDefault(model => model.String("id") == option.Id);
            if (entry.ValueKind == JsonValueKind.Undefined
                || (DateOnly.TryParseExact(entry.String("shutdown_date"), "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var shutdown)
                    && shutdown <= DateOnly.FromDateTime(DateTime.UtcNow)))
                continue;

            var reportedEfforts = entry.Property("effort").Array("supported_levels")
                .Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()).ToArray();
            compatible.Add(reportedEfforts.Length > 0 && provider == ModelProvider.DeepSeek
                ? option with { Efforts = option.Efforts.Where(value => value == "none" || reportedEfforts.Contains(value)).ToArray() }
                : option);
        }
        return compatible.ToArray();
    }

    public async Task<ModelAnswer> CompleteAsync(
        ModelSettings settings, IReadOnlyList<ModelMessage> messages, CancellationToken cancellation)
    {
        var profile = ModelProfile.For(settings.Provider);
        var option = profile.Models.FirstOrDefault(model => model.Id == settings.Model)
            ?? throw new UserError("请选择服务商支持的模型。");
        if (!option.Efforts.Contains(settings.Effort)
            || (option.Tiers.Length > 0 && !option.Tiers.Contains(settings.Tier)))
            throw new UserError("当前模型不支持选定的思考强度或速度档位。");

        var maxTokens = settings.Effort switch
        {
            "none" => 1024,
            "low" => 4096,
            "medium" => 6144,
            "high" => 8192,
            _ => 16384
        };
        var payload = new Dictionary<string, object>
        {
            ["model"] = option.Id,
            ["input"] = messages,
            ["reasoning"] = new { effort = settings.Effort },
            ["max_output_tokens"] = maxTokens,
            ["stream"] = false
        };
        if (settings.WebSearch)
            payload["tools"] = new[] { new { type = option.WebTool } };
        if (settings.Provider == ModelProvider.OpenAI)
        {
            payload["store"] = false;
            payload["service_tier"] = settings.Tier;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, profile.Endpoint);
        request.Content = JsonContent.Create(payload);
        using var document = await RequestAsync(profile.Name, request, settings.Key,
            maxTokens > 4096 ? 150 : settings.WebSearch ? 90 : 40, cancellation);
        return ReadAnswer(document.RootElement, profile.Name);
    }

    private async Task<JsonDocument> RequestAsync(
        string provider, HttpRequestMessage request, string key, int timeoutSeconds, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new UserError("请先填写对应服务商的 API 密钥。");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            using var response = await client.SendAsync(request, deadline.Token);
            if (!response.IsSuccessStatusCode)
                throw new UserError(ExplainStatus(provider, (int)response.StatusCode));
            return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(deadline.Token));
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new UserError($"{provider} 调用超时，请检查网络后再试。");
        }
        catch (HttpRequestException)
        {
            throw new UserError($"无法连接 {provider}，请检查网络或系统代理设置。");
        }
        catch (JsonException)
        {
            throw new UserError($"{provider} 返回了无法识别的数据，请稍后重试。");
        }
    }

    private static ModelAnswer ReadAnswer(JsonElement result, string provider)
    {
        var status = result.String("status");
        if (status == "incomplete")
            throw new UserError($"{provider} 返回的回答不完整，本轮已跳过。");
        if (status != "completed")
            throw new UserError($"{provider} 没有完成文字回答。");

        var text = new List<string>();
        var sources = new List<string>();
        foreach (var message in result.Array("output").Where(item => item.String("type") == "message"))
        {
            foreach (var block in message.Array("content").Where(item => item.String("type") == "output_text"))
            {
                text.Add(block.String("text"));
                foreach (var citation in block.Array("annotations").Where(item => item.String("type") == "url_citation"))
                {
                    var url = citation.String("url");
                    if (url.Length is > 0 and <= 240 && Uri.TryCreate(url, UriKind.Absolute, out var uri)
                        && (uri.Scheme is "https" or "http") && !uri.IsLoopback && uri.UserInfo.Length == 0
                        && !sources.Contains(uri.AbsoluteUri, StringComparer.Ordinal))
                        sources.Add(uri.AbsoluteUri);
                }
            }
        }
        var reply = string.Join("\n", text).Trim();
        if (reply.Length == 0)
            throw new UserError($"{provider} 没有返回文字。");
        var reasoning = result.Property("usage").Property("output_tokens_details").Property("reasoning_tokens");
        return new(reply, sources, result.String("model"), result.String("service_tier"),
            reasoning.ValueKind == JsonValueKind.Number && reasoning.TryGetInt64(out var count) ? count : null);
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

    public static IEnumerable<JsonElement> Array(this JsonElement value, string name)
    {
        var field = value.Property(name);
        if (field.ValueKind != JsonValueKind.Array) yield break;
        foreach (var entry in field.EnumerateArray()) yield return entry;
    }

    public static long Number(this JsonElement value, string name)
    {
        var field = value.Property(name);
        if (field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var number))
            return number;
        return long.TryParse(value.String(name), out number) ? number : 0;
    }
}
