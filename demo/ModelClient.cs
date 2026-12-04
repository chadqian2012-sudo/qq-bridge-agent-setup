using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QqBridgeDirect;

internal enum ModelProvider { DeepSeek, OpenAI, Compatible }
internal enum ModelProtocol { Responses, ChatCompletions }

internal sealed record ModelProfile(ModelProvider Provider, Uri Base, ModelProtocol Protocol)
{
    public string Name => Provider == ModelProvider.Compatible ? Base.Authority : Provider.ToString();

    public static ModelProfile For(ModelProvider provider, string address = "", ModelProtocol protocol = ModelProtocol.ChatCompletions)
    {
        if (provider == ModelProvider.DeepSeek)
            return new(provider, new("https://api.deepseek.com/"), ModelProtocol.Responses);
        if (provider == ModelProvider.OpenAI)
            return new(provider, new("https://api.openai.com/v1/"), ModelProtocol.Responses);
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host)
            || !(uri.Scheme == "https" || (uri.Scheme == "http" && uri.IsLoopback))
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new UserError("请填写 HTTPS 服务地址。本机服务也可使用 http://localhost 地址。");
        var path = uri.AbsoluteUri.TrimEnd('/');
        foreach (var suffix in new[] { "/chat/completions", "/responses", "/models" })
            if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                path = path[..^suffix.Length];
                break;
            }
        return new(provider, new(path + "/"), protocol);
    }

    public static string TierLabel(string tier) => tier switch
    {
        "default" or "standard" => "标准",
        "fast" or "priority" => "Fast",
        "ultrafast" => "UltraFast",
        _ => tier
    };
}

internal sealed record ModelOption(string Id, ModelProtocol Protocol, string WebTool, string[] Efforts,
    string[] Tiers, long OutputLimit, long ContextWindow, string DefaultEffort)
{
    public override string ToString() => Id;
    public bool SupportsSearch(string effort) => WebTool.Length > 0 && effort != "minimal";

    public static ModelOption? From(JsonElement entry, ModelProfile profile)
    {
        var id = entry.String("id");
        if (string.IsNullOrWhiteSpace(id) || id.Length > 512 || id.Any(char.IsControl)
            || (DateOnly.TryParseExact(entry.String("shutdown_date"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var shutdown) && shutdown <= DateOnly.FromDateTime(DateTime.UtcNow)))
            return null;

        foreach (var field in new[] { "input_modalities", "output_modalities" })
            if (entry.Property(field).ValueKind == JsonValueKind.Array
                && !entry.Array(field).Any(value => value.ValueKind == JsonValueKind.String && value.GetString() == "text"))
                return null;

        var family = id.ToLowerInvariant();
        if (family.Length > 11 && family[^11] == '-' && DateOnly.TryParseExact(family[^10..], "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            family = family[..^11];
        var kind = family.StartsWith("ft:", StringComparison.Ordinal) ? family.Split(':')[1] : family;
        if (profile.Provider == ModelProvider.OpenAI && (new[] { "embedding", "moderation", "realtime", "transcribe",
            "audio", "image", "tts", "whisper", "dall-e", "sora", "computer-use", "deep-research", "search-preview" }
            .Any(kind.Contains) || family is "babbage-002" or "davinci-002" or "gpt-3.5-turbo-instruct"
            || family.EndsWith("-instruct-0914", StringComparison.Ordinal)))
            return null;
        if (profile.Provider == ModelProvider.Compatible && (kind.StartsWith("text-embedding-", StringComparison.Ordinal)
            || kind.StartsWith("whisper-", StringComparison.Ordinal) || kind.StartsWith("tts-", StringComparison.Ordinal)))
            return null;

        var protocol = profile.Protocol;
        var web = "";
        string[] efforts = [], tiers = [];
        var recommended = "";
        if (profile.Provider == ModelProvider.DeepSeek)
        {
            web = family switch { "deepseek-flash" => "deepseek_web_search", "deepseek-v4-pro" => "web_search", _ => "" };
            var meta = entry.Property("effort");
            efforts = meta.Array("supported_levels").Where(v => v.ValueKind == JsonValueKind.String)
                .Select(v => v.GetString()!).Where(v => v.Length > 0).Distinct().ToArray();
            if (web.Length > 0)
                efforts = efforts.Length == 0 ? ["none", "low", "high", "max"] : efforts.Prepend("none").Distinct().ToArray();
            recommended = meta.String("default_level");
        }
        if (profile.Provider == ModelProvider.OpenAI)
        {
            if (family is "gpt-6-astra" or "gpt-6.1-sol" or "gpt-6.2-sol" or "gpt-6.2-astra")
            {
                efforts = ["low", "medium", "high", "xhigh", "max"];
                tiers = ["default", "fast", "ultrafast"];
            }
            else if (family is "gpt-6-sol" or "gpt-6-luna" or "gpt-6.1-terra" or "gpt-5.6-sol" or "gpt-5.6")
            {
                efforts = ["none", "low", "medium", "high", "xhigh", "max"];
                tiers = ["default", "fast"];
            }
            else if (family is "gpt-5.4" or "gpt-5.4-mini" or "gpt-5.4-nano" or "gpt-5.2")
            {
                efforts = ["none", "low", "medium", "high", "xhigh"];
                tiers = ["default"];
            }
            else if (family is "gpt-5.1")
            {
                efforts = ["none", "low", "medium", "high"];
                tiers = ["default"];
            }
            else if (family is "gpt-5" or "gpt-5-mini" or "gpt-5-nano")
            {
                efforts = ["minimal", "low", "medium", "high"];
                tiers = ["default"];
                recommended = "low";
            }
            if (efforts.Length > 0 || family is "gpt-4.1" or "gpt-4.1-mini" or "gpt-4o" or "gpt-4o-mini")
                web = "web_search";
            if (family.StartsWith("ft:", StringComparison.Ordinal) || family.StartsWith("gpt-3.5-", StringComparison.Ordinal)
                || family is "gpt-4" or "gpt-4-turbo" or "gpt-4-0613" or "gpt-4-0125-preview" or "gpt-4-1106-preview")
                protocol = ModelProtocol.ChatCompletions;
        }
        return new(id, protocol, web, efforts, tiers, entry.Number("max_output_tokens"), entry.Number("context_window"),
            efforts.Contains(recommended) ? recommended : efforts.FirstOrDefault() ?? "");
    }
}

// This class contains a credential. Keep it out of record-generated ToString and preferences.
internal sealed class ModelSettings(ModelProfile profile, ModelOption option, string key, bool useSystemProxy,
    string effort, string tier, bool webSearch)
{
    public ModelProfile Profile { get; } = profile;
    public ModelOption Option { get; } = option;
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
    string Text, IReadOnlyList<string> Sources, string Model, string ServiceTier, long? ReasoningTokens, int SearchCalls = 0);

internal class UserError(string message) : Exception(message);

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

    public async Task<ModelOption[]> ListModelsAsync(ModelProfile profile, string key, CancellationToken cancellation)
    {
        var choices = new Dictionary<string, ModelOption>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var path = "models";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            while (true)
            {
                using var document = await RequestAsync(profile, path, null, key, 18, deadline.Token);
                var root = document.RootElement;
                if (root.Property("data").ValueKind != JsonValueKind.Array)
                    throw new UserError($"{profile.Name} 没有返回模型目录，请核对 API 根地址。");
                foreach (var entry in root.Array("data"))
                    if (ModelOption.From(entry, profile) is { } option) choices.TryAdd(option.Id, option);
                if (root.Property("has_more").ValueKind != JsonValueKind.True)
                    break;
                var cursor = root.String("last_id");
                if (cursor.Length == 0) cursor = root.Array("data").LastOrDefault().String("id");
                if (cursor.Length is 0 or > 512 || !cursors.Add(cursor) || cursors.Count > 50)
                    throw new UserError("服务商模型目录分页异常，请重试或检查服务地址。");
                path = "models?after=" + Uri.EscapeDataString(cursor);
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new UserError("读取模型目录超时，请检查服务地址和连接。");
        }
        return choices.Values.OrderBy(option => option.Id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public async Task<string> BalanceAsync(ModelProfile profile, string key, CancellationToken cancellation)
    {
        if (profile.Provider != ModelProvider.DeepSeek) throw new UserError("余额查询仅适用于 DeepSeek。");
        using var document = await RequestAsync(profile, "user/balance", null, key, 15, cancellation);
        var root = document.RootElement;
        var amounts = root.Array("balance_infos").Select(entry =>
        {
            var amount = entry.Property("total_balance");
            var currency = entry.String("currency");
            return currency.Length is > 0 and <= 8 && currency.All(char.IsAsciiLetter)
                && decimal.TryParse(amount.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
                ? $"{currency} {value.ToString("0.############################", CultureInfo.InvariantCulture)}" : null;
        }).Where(amount => amount != null).ToArray();
        if (amounts.Length == 0) throw new UserError("DeepSeek 未返回可识别的余额。");
        return (root.Property("is_available").ValueKind == JsonValueKind.False ? "账户暂不可用 · " : "账户余额 · ")
            + string.Join(" / ", amounts);
    }

    public async Task<ModelAnswer> CompleteAsync(
        ModelSettings settings, IReadOnlyList<ModelMessage> messages, CancellationToken cancellation)
    {
        var profile = settings.Profile;
        var option = settings.Option;
        if ((option.Efforts.Length > 0 && !option.Efforts.Contains(settings.Effort))
            || (option.Tiers.Length > 0 && !option.Tiers.Contains(settings.Tier)))
            throw new UserError("当前模型不支持选定的思考强度或速度。");
        var responses = option.Protocol == ModelProtocol.Responses;
        var maxTokens = settings.Effort switch { "none" or "minimal" => 1024, "low" => 4096, "medium" => 6144,
            "high" => 8192, "xhigh" or "max" => 16384, _ => 4096 };
        var payload = new Dictionary<string, object>
        {
            ["model"] = option.Id, [responses ? "input" : "messages"] = messages, ["stream"] = false
        };
        if (responses)
        {
            payload["max_output_tokens"] = option.OutputLimit > 0 ? Math.Min((long)maxTokens, option.OutputLimit) : maxTokens;
            if (option.Efforts.Length > 0) payload["reasoning"] = new { effort = settings.Effort };
            if (settings.WebSearch && option.SupportsSearch(settings.Effort)) payload["tools"] = new[] { new { type = option.WebTool } };
        }
        if (profile.Provider == ModelProvider.OpenAI)
        {
            payload["store"] = false;
            if (option.Tiers.Length > 0) payload["service_tier"] = settings.Tier;
        }
        using var document = await RequestAsync(profile, responses ? "responses" : "chat/completions", payload, settings.Key,
            maxTokens > 4096 ? 150 : settings.WebSearch ? 90 : 60, cancellation);
        var result = document.RootElement;
        if (responses) return ReadAnswer(result, profile.Name);
        var choice = result.Array("choices").FirstOrDefault();
        var content = choice.Property("message").Property("content");
        var answer = content.ValueKind == JsonValueKind.Array
            ? string.Join("\n", content.EnumerateArray().Where(v => v.String("type") == "text").Select(v => v.String("text"))).Trim()
            : choice.Property("message").String("content").Trim();
        if (choice.String("finish_reason") is "length" or "content_filter" || answer.Length == 0)
            throw new UserError($"{profile.Name} 没有返回完整文字。");
        return new(answer, [], result.String("model"), result.String("service_tier"), null);
    }

    private async Task<JsonDocument> RequestAsync(
        ModelProfile profile, string path, Dictionary<string, object>? payload, string key, int timeoutSeconds, CancellationToken cancellation)
    {
        var provider = profile.Name;
        if (key.Length == 0 && !(profile.Provider == ModelProvider.Compatible && profile.Base.IsLoopback))
            throw new UserError("请先填写对应服务商的 API 密钥。");
        if (key.Any(ch => ch <= ' ' || ch >= 127)) throw new UserError("API 密钥含有无效字符。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                using var request = new HttpRequestMessage(payload == null ? HttpMethod.Get : HttpMethod.Post, new Uri(profile.Base, path));
                if (payload != null) request.Content = JsonContent.Create(payload);
                if (key.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                var retryRead = payload == null && attempt == 0;
                using var response = await client.SendAsync(request, deadline.Token);
                var status = (int)response.StatusCode;
                if (retryRead && status is 408 or 429 or 502 or 503 or 504)
                {
                    var retry = response.Headers.RetryAfter;
                    var delay = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromMilliseconds(350);
                    if (delay <= TimeSpan.FromSeconds(2))
                    {
                        if (delay > TimeSpan.Zero) await Task.Delay(delay, deadline.Token);
                        continue;
                    }
                }
                if (!response.IsSuccessStatusCode) throw new UserError(ExplainStatus(provider, status));
                return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(deadline.Token));
            }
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
            reasoning.ValueKind == JsonValueKind.Number && reasoning.TryGetInt64(out var count) ? count : null,
            result.Array("output").Count(item => item.String("type") is "web_search_call" or "deepseek_web_search_call"));
    }

    private static string ExplainStatus(string provider, int status) => status switch
    {
        400 or 422 => $"{provider} 拒绝了请求（{status}），请核对模型名称和接口支持情况。",
        401 => $"{provider} 未接受 API 密钥（401），请确认密钥属于所选服务商。",
        402 => $"{provider} 账户余额不足（402）。",
        403 => $"{provider} 拒绝访问（403），请检查账户和密钥权限。",
        404 => $"{provider} 找不到所选模型（404），请核对 API 根地址、接口类型和模型权限。",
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
