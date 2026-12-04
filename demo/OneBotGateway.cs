using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QqBridgeDirect;

internal sealed class GatewaySettings(Uri http, string httpToken, Uri ws, string wsToken, long botId, long? groupId)
{
    public Uri Http { get; } = http;
    public string HttpToken { get; } = httpToken;
    public Uri WebSocket { get; } = ws;
    public string WebSocketToken { get; } = wsToken;
    public long BotId { get; } = botId;
    public long? GroupId { get; } = groupId;

    public static Uri ParseLocalEndpoint(string value, string scheme, string label)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != scheme || !uri.IsLoopback || uri.UserInfo.Length > 0
            || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new UserError($"{label} 应为本机 {scheme} 地址，可包含端口和路径。");
        return uri;
    }
}

internal sealed class ImportedGateway(Uri http, string httpToken, Uri ws, string wsToken, long botId)
{
    public Uri Http { get; } = http;
    public string HttpToken { get; } = httpToken;
    public Uri WebSocket { get; } = ws;
    public string WebSocketToken { get; } = wsToken;
    public long BotId { get; } = botId;
}

internal sealed record GroupMessage(long Id, string Text);
internal sealed record GatewayGroup(long Id, string Name)
{
    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? Id.ToString() : $"{Name}  ({Id})";
}

internal sealed class GatewayUnavailable(string message) : UserError(message);
internal sealed class GatewayRejected(string message) : UserError(message);

internal sealed partial class OneBotGateway(GatewaySettings settings)
{
    private const int MaximumEventBytes = 512 * 1024;
    private static readonly HttpClient LocalClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(5)
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = 2 * 1024 * 1024
    };

    public static ImportedGateway Import(string file)
    {
        var match = ConfigFileName().Match(Path.GetFileName(file));
        if (!match.Success || !long.TryParse(match.Groups[1].Value, out var botId) || botId <= 0)
            throw new UserError("请选择 SnowLuma config 目录中的 onebot_机器人QQ.json。");

        using var document = JsonDocument.Parse(File.ReadAllBytes(file));
        var network = document.RootElement.Property("networks");
        var http = PickServer(network.Property("httpServers"), 3000, "HTTP");
        var ws = PickServer(network.Property("wsServers"), 3001, "WebSocket");
        return new(
            AddressFromConfig(http, "http", "HTTP"), http.String("accessToken"),
            AddressFromConfig(ws, "ws", "WebSocket"), ws.String("accessToken"), botId);
    }

    private static JsonElement PickServer(JsonElement entries, int preferredPort, string label)
    {
        if (entries.ValueKind != JsonValueKind.Array)
            throw new UserError($"OneBot 配置里没有正向 {label} 服务。");

        var servers = entries.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.Object && e.Property("enable").ValueKind != JsonValueKind.False)
            .ToArray();
        if (servers.Length == 0)
            throw new UserError($"请先在 SnowLuma 中开启正向 {label} 服务。");
        return servers.FirstOrDefault(e => e.Number("port") == preferredPort, servers[0]);
    }

    private static Uri AddressFromConfig(JsonElement server, string scheme, string label)
    {
        var host = server.String("host").Trim();
        if (host is "" or "0.0.0.0" or "*")
            host = "127.0.0.1";
        else if (host is "::" or "[::]")
            host = "::1";

        var port = server.Number("port");
        if (port is < 1 or > 65535)
            throw new UserError($"OneBot 配置中的 {label} 端口无效。");
        var builder = new UriBuilder(scheme, host, (int)port, server.String("path"));
        return GatewaySettings.ParseLocalEndpoint(builder.Uri.AbsoluteUri, scheme, label);
    }

    public async Task<ClientWebSocket> OpenVerifiedAsync(CancellationToken cancellation)
    {
        if (settings.GroupId is long target)
        {
            if (!(await ListGroupsAsync(cancellation)).Any(group => group.Id == target))
                throw new GatewayRejected("机器人不在目标群，或群号填写错误。");
        }
        else await CheckHttpIdentityAsync(cancellation);

        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + settings.WebSocketToken);
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(15);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await socket.ConnectAsync(settings.WebSocket, LocalClient, deadline.Token);
            var login = JsonSerializer.SerializeToUtf8Bytes(new { action = "get_login_info", @params = new { }, echo = "demo-login" });
            await socket.SendAsync(login.AsMemory(), WebSocketMessageType.Text, true, deadline.Token);
            while (true)
            {
                using var frame = await ReceiveAsync(socket, deadline.Token)
                    ?? throw new GatewayUnavailable("WebSocket 在确认 QQ 账号前断开。");
                if (frame.RootElement.String("echo") != "demo-login")
                    continue;

                var identity = ReadResult(frame.RootElement, "WebSocket 身份检查");
                if (identity.Number("user_id") != settings.BotId)
                    throw new GatewayRejected("WebSocket 登录账号和填写的机器人 QQ 不一致。");
                return socket;
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            socket.Dispose();
            throw new GatewayUnavailable("WebSocket 账号检查超时。请核对地址、令牌和正向 Universal 模式。");
        }
        catch (WebSocketException)
        {
            var status = (int)socket.HttpStatusCode;
            socket.Dispose();
            cancellation.ThrowIfCancellationRequested();
            if (status is 401 or 403)
                throw new GatewayRejected("SnowLuma WebSocket 鉴权失败，请核对 WebSocket 令牌。");
            if (status is 0 or 101 or 408 or 429 or >= 500)
                throw new GatewayUnavailable("暂时无法连接 SnowLuma WebSocket。");
            throw new UserError($"SnowLuma WebSocket 握手返回 {status}，请核对地址及正向 WebSocket 服务。");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async Task CheckHttpIdentityAsync(CancellationToken cancellation)
    {
        var identity = await PostAsync("get_login_info", new { }, cancellation);
        if (identity.Number("user_id") != settings.BotId)
            throw new GatewayRejected("HTTP 登录账号和填写的机器人 QQ 不一致。");
    }

    public async Task<GatewayGroup[]> ListGroupsAsync(CancellationToken cancellation)
    {
        await CheckHttpIdentityAsync(cancellation);
        var groups = await PostAsync("get_group_list", new { }, cancellation);
        if (groups.ValueKind != JsonValueKind.Array) throw new UserError("SnowLuma 未返回群列表。");
        return groups.EnumerateArray().Select(group => new GatewayGroup(group.Number("group_id"), group.String("group_name")))
            .Where(group => group.Id > 0).DistinctBy(group => group.Id).OrderBy(group => group.Name).ToArray();
    }

    public async Task SendTextAsync(long groupId, string reply, CancellationToken cancellation)
    {
        await CheckHttpIdentityAsync(cancellation);
        cancellation.ThrowIfCancellationRequested();
        var result = await PostAsync(
            "send_group_msg", new { group_id = groupId, message = reply, auto_escape = true }, cancellation);
        if (result.Number("message_id") == 0)
            throw new UserError("SnowLuma 没有返回群消息编号，发送结果未知。");
    }

    private async Task<JsonElement> PostAsync(string action, object body, CancellationToken cancellation)
    {
        var address = new Uri(settings.Http.AbsoluteUri.TrimEnd('/') + "/" + action);
        using var request = new HttpRequestMessage(HttpMethod.Post, address);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.HttpToken);
        request.Content = JsonContent.Create(body);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var response = await LocalClient.SendAsync(request, deadline.Token);
            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                throw new GatewayRejected("SnowLuma HTTP 鉴权失败，请核对 HTTP 令牌。");
            if ((int)response.StatusCode is 408 or 429 or >= 500)
                throw new GatewayUnavailable(action == "send_group_msg"
                    ? "SnowLuma 未确认发送结果。"
                    : $"SnowLuma HTTP 暂时不可用（{(int)response.StatusCode}）。");
            if (!response.IsSuccessStatusCode)
                throw new UserError($"SnowLuma HTTP 返回 {(int)response.StatusCode}，请核对 HTTP 地址和路径。");

            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(deadline.Token));
            return ReadResult(json.RootElement, action).Clone();
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new GatewayUnavailable(action == "send_group_msg"
                ? "等待 SnowLuma 发信回执超时，发送结果未知。"
                : "SnowLuma HTTP 请求超时，请检查网关和 QQ 登录。");
        }
        catch (HttpRequestException)
        {
            cancellation.ThrowIfCancellationRequested();
            throw new GatewayUnavailable(action == "send_group_msg"
                ? "SnowLuma 发信连接中断，发送结果未知。"
                : "暂时无法连接 SnowLuma HTTP，请检查地址和服务状态。");
        }
        catch (JsonException)
        {
            throw new UserError("SnowLuma HTTP 返回的数据无法识别，请核对 OneBot 地址。");
        }
    }

    private static JsonElement ReadResult(JsonElement body, string operation)
    {
        var retcode = body.Property("retcode");
        var data = body.Property("data");
        if (body.String("status") != "ok" || retcode.ValueKind != JsonValueKind.Number
            || !retcode.TryGetInt32(out var code) || code != 0 || data.ValueKind == JsonValueKind.Undefined)
            throw new UserError($"SnowLuma 拒绝了操作 {operation}，请检查 QQ 登录和网关权限。");
        return data;
    }

    public static async Task<JsonDocument?> ReceiveAsync(ClientWebSocket socket, CancellationToken cancellation)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        ValueWebSocketReceiveResult frame;
        do
        {
            frame = await socket.ReceiveAsync(chunk.AsMemory(), cancellation);
            if (frame.MessageType == WebSocketMessageType.Close)
                return null;
            if (frame.MessageType != WebSocketMessageType.Text || buffer.Length + frame.Count > MaximumEventBytes)
                throw new UserError("收到不支持的网关消息，监听已停止。");
            buffer.Write(chunk, 0, frame.Count);
        } while (!frame.EndOfMessage);

        try { return JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length)); }
        catch (JsonException) { throw new UserError("WebSocket 返回的数据不是 OneBot JSON。"); }
    }

    public static GroupMessage? ReadMention(JsonElement frame, long botId, long groupId)
    {
        if (frame.String("post_type") != "message" || frame.String("message_type") != "group"
            || frame.Number("self_id") != botId || frame.Number("group_id") != groupId)
            return null;

        var sender = frame.Number("user_id");
        var messageId = frame.Number("message_id");
        if (sender <= 0 || sender == botId || messageId == 0)
            return null;

        var content = frame.Property("message");
        var mentioned = false;
        var text = new StringBuilder();
        if (content.ValueKind == JsonValueKind.Array)
        {
            foreach (var segment in content.EnumerateArray())
            {
                var data = segment.Property("data");
                var type = segment.String("type");
                if (type == "at" && data.Number("qq") == botId)
                    mentioned = true;
                else if (type == "text")
                    text.Append(data.String("text"));
            }
        }
        else if (content.ValueKind == JsonValueKind.String)
        {
            var cq = content.GetString() ?? "";
            foreach (Match code in CqCode().Matches(cq))
            {
                if (code.Groups[1].Value == "at" && long.TryParse(code.Groups[2].Value, out var id) && id == botId)
                    mentioned = true;
            }
            text.Append(CqCode().Replace(cq, "")
                .Replace("&#91;", "[", StringComparison.Ordinal)
                .Replace("&#93;", "]", StringComparison.Ordinal)
                .Replace("&amp;", "&", StringComparison.Ordinal));
        }

        var plain = text.ToString().Trim();
        return mentioned && plain.Length > 0 ? new GroupMessage(messageId, plain) : null;
    }

    [GeneratedRegex(@"\Aonebot_([0-9]+)\.json\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConfigFileName();

    [GeneratedRegex(@"\[CQ:([a-zA-Z0-9_]+)(?:,qq=([0-9]+))?(?:,[^\]]*)?\]")]
    private static partial Regex CqCode();
}
