using System.Net;
using System.Text;
using System.Text.Json;
using QqBridgeDirect;

var handler = new Fixture();
using var http = new HttpClient(handler);
var client = new ModelClient(http);
var ds = ModelProfile.For(ModelProvider.DeepSeek);
var gpt = ModelProfile.For(ModelProvider.OpenAI);
var options = await client.ListModelsAsync(ds, "fixture", default);
Check(handler.Url.ToString() == "https://api.deepseek.com/models" && options.Length == 3, "DeepSeek account directory");
var flash = options.Single(m => m.Id == "deepseek-flash");
Check(flash.Efforts.SequenceEqual(["none", "low", "high"]) && flash.DefaultEffort == "high", "server-declared effort levels");
foreach (var option in options)
{
    var answer = await Ask(ds, option, option.DefaultEffort, "", true);
    var expected = option.Id switch { "deepseek-flash" => "deepseek_web_search", "deepseek-v4-pro" => "web_search", _ => "" };
    Check(handler.Body.String("model") == option.Id && handler.Body.Array("tools").FirstOrDefault().String("type") == expected,
        "selected DeepSeek model and supported search");
    if (option == flash) Check(handler.Body.Number("max_output_tokens") == 300 && answer.SearchCalls == 1, "output ceiling and tool receipt");
}
Check((await client.BalanceAsync(ds, "fixture", default)).Contains("CNY 0.098765"), "DeepSeek account balance");

options = await client.ListModelsAsync(gpt, "fixture", default);
Check(handler.Url.Host == "api.openai.com" && handler.Url.Query == "?after=next" && options.Length == 4,
    "same-origin pagination, duplicate removal, retirement and modality filtering");
var advanced = options.Single(m => m.Id.StartsWith("gpt-6.2-sol", StringComparison.Ordinal));
foreach (var tier in advanced.Tiers)
{
    var answer = await Ask(gpt, advanced, "xhigh", tier, true);
    Check(handler.Url.AbsolutePath == "/v1/responses" && handler.Body.String("service_tier") == tier
        && handler.Body.Property("reasoning").String("effort") == "xhigh" && handler.Body.Array("tools").Single().String("type") == "web_search"
        && handler.Body.Property("store").ValueKind == JsonValueKind.False && answer.ServiceTier == (tier == "fast" ? "default" : tier)
        && answer.Sources.SequenceEqual(["https://example.org/source"]), "snapshot, selected effort, requested tier and actual tier");
}
var unknown = options.Single(m => m.Id == "future-text");
await Ask(gpt, unknown, "", "", true);
Check(handler.Body.String("model") == unknown.Id && new[] { "tools", "reasoning", "service_tier" }
    .All(k => handler.Body.Property(k).ValueKind == JsonValueKind.Undefined), "new text model works without invented settings");
var earlier = ModelOption.From(JsonSerializer.SerializeToElement(new { id = "gpt-5" }), gpt)!;
await Ask(gpt, earlier, "minimal", "default", true);
Check(!earlier.SupportsSearch("minimal") && earlier.SupportsSearch("low") && handler.Body.Property("tools").ValueKind == JsonValueKind.Undefined,
    "search follows the selected effort on earlier GPT-5 models");
var tuned = options.Single(m => m.Id.StartsWith("ft:", StringComparison.Ordinal));
var tunedAnswer = await Ask(gpt, tuned, "", "", false);
Check(handler.Url.AbsolutePath == "/v1/chat/completions" && handler.Body.Array("messages").Single().String("content") == "hello"
    && tunedAnswer.Text == "chat reply", "fine-tuned chat dispatch");
var prior = handler.Count;
try { await Ask(gpt, advanced, "invalid", "ultrafast", true); throw new Exception("unsupported effort was accepted"); }
catch (UserError) { Check(handler.Count == prior, "unsupported option is rejected before network access"); }

var custom = ModelProfile.For(ModelProvider.Compatible, "http://127.0.0.1:3199/v1/chat/completions");
Check(custom.Base.AbsoluteUri == "http://127.0.0.1:3199/v1/", "pasted endpoint normalizes to a base URL");
var withUserInfo = new UriBuilder("https://example.org/v1") { UserName = "sample", Password = "sample" }.Uri.AbsoluteUri;
foreach (var address in new[] { "http://example.org/v1", withUserInfo, "https://example.org/?key=sample" })
{
    try { ModelProfile.For(ModelProvider.Compatible, address); throw new Exception("invalid origin was accepted"); }
    catch (UserError) { }
}
handler.Failure = HttpStatusCode.Unauthorized;
try { await client.ListModelsAsync(gpt, "fixture", default); throw new Exception("401 was accepted"); }
catch (UserError error) { Check(error.Message.Contains("401") && !error.Message.Contains("private response"), "safe credential error"); }
handler.Failure = HttpStatusCode.ServiceUnavailable;
prior = handler.Count;
try { await client.ListModelsAsync(gpt, "fixture", default); throw new Exception("503 was accepted"); }
catch (UserError) { Check(handler.Count == prior + 2, "transient catalogue error retried exactly once"); }
prior = handler.Count;
try { await Ask(gpt, advanced, "low", "default", false); throw new Exception("failed generation accepted"); }
catch (UserError) { Check(handler.Count == prior + 1, "a generation is never automatically submitted twice"); }

Task<ModelAnswer> Ask(ModelProfile profile, ModelOption option, string effort, string tier, bool search) =>
    client.CompleteAsync(new(profile, option, "fixture", false, effort, tier, search), [new("user", "hello")], default);

static void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException(label);
    Console.WriteLine("PASS " + label);
}

sealed class Fixture : HttpMessageHandler
{
    public int Count { get; private set; }
    public Uri Url { get; private set; } = new("https://example.org/");
    public JsonElement Body { get; private set; }
    public HttpStatusCode Failure { get; set; } = HttpStatusCode.OK;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
    {
        Count++;
        Url = req.RequestUri!;
        if (req.Headers.Authorization?.Parameter != "fixture") throw new Exception("incorrect credential");
        if (Failure != HttpStatusCode.OK) return new(Failure) { Content = new StringContent("private response") };
        if (Url.AbsolutePath.EndsWith("balance", StringComparison.Ordinal))
            return Json("""{"is_available":true,"balance_infos":[{"currency":"CNY","total_balance":"0.098765"}]}""");
        if (req.Method == HttpMethod.Get)
        {
            if (Url.Host == "api.deepseek.com")
                return Json("""{"data":[{"id":"deepseek-flash","effort":{"supported_levels":["low","high"],"default_level":"high"},"max_output_tokens":300},{"id":"deepseek-v4-pro"},{"id":"new-text"},{"id":"only-image","output_modalities":["image"]}]}""");
            return Url.Query.Length == 0
                ? Json("""{"data":[{"id":"gpt-6.2-sol-2026-10-01"},{"id":"future-text"},{"id":"text-embedding-3-small"},{"id":"retired-text","shutdown_date":"2000-01-01"}],"has_more":true,"last_id":"next"}""")
                : Json("""{"data":[{"id":"future-text"},{"id":"ft:gpt-4.1-mini:fixture:image-review"},{"id":"gpt-4.1"}]}""");
        }
        using var doc = JsonDocument.Parse(await req.Content!.ReadAsByteArrayAsync(token));
        Body = doc.RootElement.Clone();
        if (Url.AbsolutePath.EndsWith("completions", StringComparison.Ordinal))
            return Json("""{"choices":[{"finish_reason":"stop","message":{"content":"chat reply"}}]}""");
        return Json(JsonSerializer.Serialize(new
        {
            status = "completed", model = Body.String("model"),
            service_tier = Body.String("service_tier") == "fast" ? "default" : Body.String("service_tier"),
            output = new object[] { new { type = "web_search_call" }, new { type = "message", content = new[] {
                new { type = "output_text", text = "reply", annotations = new[] { new { type = "url_citation", url = "https://example.org/source" } } } } } }
        }));
    }

    private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK)
    { Content = new StringContent(value, Encoding.UTF8, "application/json") };
}
