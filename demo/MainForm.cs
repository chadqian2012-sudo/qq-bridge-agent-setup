using System.Diagnostics;

namespace QqBridgeDirect;

internal sealed class MainForm : Form
{
    private static readonly Color Paper = Color.FromArgb(240, 244, 249);
    private static readonly Color Ink = Color.FromArgb(22, 39, 61);
    private static readonly Color Muted = Color.FromArgb(79, 98, 123);
    private static readonly Color Blue = Color.FromArgb(27, 76, 183);
    private static readonly Color Green = Color.FromArgb(13, 108, 72);
    private static readonly Color Red = Color.FromArgb(162, 49, 45);

    private readonly ComboBox provider = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox model = Selection();
    private readonly ComboBox effort = Selection();
    private readonly ComboBox speed = Selection();
    private readonly CheckBox webSearch = new() { Text = "允许联网搜索", AutoSize = true, Checked = true };
    private readonly TextBox apiAddress = Input("");
    private readonly TextBox apiKey = Input("粘贴对应服务商的密钥", secret: true);
    private readonly CheckBox useProxy = new() { Text = "使用系统代理", AutoSize = true };
    private readonly TextBox httpAddress = Input("http://127.0.0.1:3000");
    private readonly TextBox wsAddress = Input("ws://127.0.0.1:3001");
    private readonly TextBox httpToken = Input("HTTP 专用令牌", secret: true);
    private readonly TextBox wsToken = Input("WebSocket 专用令牌", secret: true);
    private readonly TextBox botId = Input("SnowLuma 登录的机器人账号");
    private readonly TextBox groupId = Input("只开放这个 QQ 群");
    private readonly Button testModel = ButtonFor("测试模型", 118);
    private readonly Button loadModels = ButtonFor("获取模型", 118);
    private readonly Button testGateway = ButtonFor("测试网关", 118);
    private readonly Button import = ButtonFor("导入 OneBot 配置", 158);
    private readonly Button start = ButtonFor("开启群聊", 122, primary: true);
    private readonly Button stop = ButtonFor("停止", 80);
    private readonly Label modelState = Status("未填密钥");
    private readonly Label keyPreview = Caption("密钥仅在本次运行中使用。");
    private readonly Label speedCaption;
    private readonly Label gatewayState = Status("待验证");
    private readonly Label runningState = Title("群聊已停止", 12);
    private readonly Label replyCount = Caption("已回复 0 条");
    private readonly ListBox activity = new()
    {
        BorderStyle = BorderStyle.None,
        BackColor = Color.White,
        IntegralHeight = false,
        SelectionMode = SelectionMode.None,
        Dock = DockStyle.Fill,
        AccessibleName = "运行记录"
    };

    private readonly Control[] editable;
    private readonly string watchdogMarker = Environment.ProcessPath + ".watch";
    private CancellationTokenSource? operation;
    private bool closing;
    private int replies;

    public MainForm()
    {
        Text = "QQ 群助手 · 直连 Demo";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1010, 650);
        MinimumSize = new Size(850, 590);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Paper;
        ForeColor = Ink;
        Font = new Font("Microsoft YaHei UI", 10, FontStyle.Regular, GraphicsUnit.Point);

        provider.Items.AddRange(["DeepSeek", "OpenAI"]);
        apiAddress.ReadOnly = true;
        apiAddress.BackColor = Paper;
        apiAddress.TabStop = false;
        httpAddress.Text = "http://127.0.0.1:3000";
        wsAddress.Text = "ws://127.0.0.1:3001";
        stop.Enabled = false;
        activity.ForeColor = Ink;

        speedCaption = Caption("响应速度");
        BuildLayout();
        editable = [provider, model, effort, speed, webSearch, apiKey, useProxy, httpAddress, wsAddress,
            httpToken, wsToken, botId, groupId, import, loadModels, testModel, testGateway, start];
        provider.SelectedIndexChanged += (_, _) => SelectProvider();
        model.SelectedIndexChanged += (_, _) => SelectModel();
        effort.SelectedIndexChanged += (_, _) => ClearModelCheck();
        speed.SelectedIndexChanged += (_, _) => ClearModelCheck();
        webSearch.CheckedChanged += (_, _) => ClearModelCheck();
        provider.SelectedIndex = 0;
        apiKey.TextChanged += (_, _) => InvalidateModels();
        useProxy.CheckedChanged += (_, _) => ClearModelCheck();
        foreach (var entry in new[] { httpAddress, wsAddress, httpToken, wsToken, botId, groupId })
            entry.TextChanged += (_, _) => Mark(gatewayState, "待验证", Muted);

        import.Click += (_, _) => ImportGateway();
        loadModels.Click += async (_, _) => await LoadModelsAsync();
        testGateway.Click += async (_, _) => await TestGatewayAsync();
        testModel.Click += async (_, _) => await TestModelAsync();
        start.Click += async (_, _) => await StartChatAsync();
        stop.Click += (_, _) => CancelOperation();
        FormClosing += HandleClosing;
        ActiveControl = provider;
        Log("群聊已关闭。可先测试模型和 SnowLuma 连接。");
        SetWatchdogMarker(false);
    }

    private void BuildLayout()
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(22, 18, 22, 16),
            ColumnCount = 1,
            RowCount = 4
        };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        Controls.Add(layout);

        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, RowCount = 2, ColumnCount = 1, Margin = new Padding(0, 0, 0, 14)
        };
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.Controls.Add(Title("QQ 群助手 · 直连 Demo", 22), 0, 0);
        header.Controls.Add(Caption("连接模型和 SnowLuma 后，仅回复指定群里 @ 助手的文字。"), 0, 1);
        layout.Controls.Add(header, 0, 0);

        var cards = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, RowCount = 1, ColumnCount = 3, Margin = Padding.Empty };
        cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        cards.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 16));
        cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        cards.Controls.Add(BuildModelCard(), 0, 0);
        cards.Controls.Add(BuildGatewayCard(), 2, 0);
        layout.Controls.Add(cards, 0, 1);

        var actions = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, RowCount = 1, Margin = new Padding(0, 10, 0, 10),
            Padding = new Padding(14, 7, 10, 7), BackColor = Color.White
        };
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        runningState.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        actions.Controls.Add(runningState, 0, 0);
        actions.Controls.Add(start, 1, 0);
        actions.Controls.Add(stop, 2, 0);
        layout.Controls.Add(actions, 0, 2);

        var history = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, BackColor = Color.White,
            Padding = new Padding(15, 8, 15, 8), Margin = Padding.Empty
        };
        history.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        history.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        history.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        history.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        history.Controls.Add(Title("运行记录", 11), 0, 0);
        replyCount.Anchor = AnchorStyles.Right;
        history.Controls.Add(replyCount, 1, 0);
        history.Controls.Add(activity, 0, 1);
        history.SetColumnSpan(activity, 2);
        layout.Controls.Add(history, 0, 3);
    }

    private Control BuildModelCard()
    {
        var card = Card(10);
        AddHeading(card, Title("模型服务", 14), modelState);
        AddField(card, 1, "服务商", provider);
        AddField(card, 2, "API 地址", apiAddress);
        AddField(card, 3, "API 密钥", apiKey);
        var picker = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1 };
        picker.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        picker.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        model.AccessibleName = "模型名称";
        model.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        model.Margin = new Padding(0, 2, 8, 2);
        picker.Controls.Add(model, 0, 0);
        picker.Controls.Add(loadModels, 1, 0);
        AddField(card, 4, "模型列表", picker);
        AddField(card, 5, "思考强度", effort);
        AddField(card, 6, speedCaption, speed);
        var switches = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = Padding.Empty };
        webSearch.Margin = new Padding(0, 4, 13, 4);
        useProxy.Margin = new Padding(0, 4, 0, 4);
        switches.Controls.Add(webSearch);
        switches.Controls.Add(useProxy);
        card.Controls.Add(switches, 0, 7);
        card.SetColumnSpan(switches, 2);
        card.Controls.Add(keyPreview, 0, 8);
        card.SetColumnSpan(keyPreview, 2);
        AddCardActions(card, Caption("测试使用固定文字"), testModel);
        return card;
    }

    private Control BuildGatewayCard()
    {
        var card = Card(8);
        AddHeading(card, Title("SnowLuma 网关", 14), import);
        AddField(card, 1, "HTTP 地址", httpAddress);
        AddField(card, 2, "HTTP 令牌", httpToken);
        AddField(card, 3, "WebSocket 地址", wsAddress);
        AddField(card, 4, "WebSocket 令牌", wsToken);
        AddField(card, 5, "机器人 QQ", botId);
        AddField(card, 6, "指定群号", groupId);
        AddCardActions(card, gatewayState, testGateway);
        return card;
    }

    private static TableLayoutPanel Card(int rows)
    {
        var card = new TableLayoutPanel
        {
            BackColor = Color.White, Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(15, 10, 15, 8),
            Margin = Padding.Empty, RowCount = rows, ColumnCount = 2
        };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var i = 0; i < card.RowCount; i++)
            card.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        return card;
    }

    private static void AddHeading(TableLayoutPanel card, Label title, Control action)
    {
        var heading = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 0, 0, 6)
        };
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        heading.Controls.Add(title, 0, 0);
        heading.Controls.Add(action, 1, 0);
        card.Controls.Add(heading, 0, 0);
        card.SetColumnSpan(heading, 2);
    }

    private static void AddField(TableLayoutPanel card, int row, string name, Control value) =>
        AddField(card, row, Caption(name), value);

    private static void AddField(TableLayoutPanel card, int row, Label label, Control value)
    {
        card.Controls.Add(label, 0, row);
        value.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        value.AccessibleName = label.Text;
        value.Margin = new Padding(8, 4, 0, 4);
        card.Controls.Add(value, 1, row);
    }

    private static void AddCardActions(TableLayoutPanel card, Control label, Button button)
    {
        var actions = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 6, 0, 0)
        };
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        label.Anchor = AnchorStyles.Left;
        actions.Controls.Add(label, 0, 0);
        actions.Controls.Add(button, 1, 0);
        card.Controls.Add(actions, 0, card.RowCount - 1);
        card.SetColumnSpan(actions, 2);
    }

    private ModelProvider ChosenProvider => provider.SelectedIndex == 1 ? ModelProvider.OpenAI : ModelProvider.DeepSeek;

    private void SelectProvider()
    {
        var profile = ModelProfile.For(ChosenProvider);
        apiAddress.Text = profile.Endpoint.AbsoluteUri;
        apiKey.Clear();
        speedCaption.Visible = speed.Visible = ChosenProvider == ModelProvider.OpenAI;
        InvalidateModels();
    }

    private void InvalidateModels()
    {
        model.Items.Clear();
        effort.Items.Clear();
        speed.Items.Clear();
        var key = apiKey.Text.Trim();
        keyPreview.Text = key.Length switch
        {
            0 => "密钥仅在本次运行中使用。",
            <= 9 => "已输入 ••••••••",
            _ => $"已输入 {key[..5]}••••••••{key[^4..]}"
        };
        UpdateModelControls();
        ClearModelCheck();
    }

    private void UpdateModelControls()
    {
        var enabled = operation is null && model.Items.Count > 0;
        model.Enabled = effort.Enabled = enabled;
        speed.Enabled = enabled && speed.Items.Count > 1;
    }

    private void SelectModel()
    {
        if (model.SelectedItem is not ModelOption option)
            return;
        effort.Items.Clear();
        effort.Items.AddRange(option.Efforts.Select(value => new SettingChoice(value, EffortLabel(value))).ToArray());
        effort.SelectedIndex = 0;
        speed.Items.Clear();
        speed.Items.AddRange(option.Tiers.Select(value => new SettingChoice(value, ModelProfile.TierLabel(value))).ToArray());
        if (speed.Items.Count > 0) speed.SelectedIndex = 0;
        UpdateModelControls();
        ClearModelCheck();
    }

    private static string EffortLabel(string value) => value switch
    {
        "none" => "关闭",
        "low" => "低",
        "medium" => "中",
        "high" => "高",
        "xhigh" => "很高",
        "max" => "最高",
        _ => value
    };

    private void ClearModelCheck() => Mark(modelState,
        apiKey.TextLength == 0 ? "未填密钥" : model.Items.Count == 0 ? "请获取模型" : "可测试", Muted);

    private ModelSettings ReadModel()
    {
        var key = RequiredToken(apiKey.Text, "模型 API 密钥");
        if (model.SelectedItem is not ModelOption selected || effort.SelectedItem is not SettingChoice thinking)
            throw new UserError("请先点击「获取模型」，再选择模型和思考强度。");
        return new(ChosenProvider, selected.Id, key, useProxy.Checked,
            thinking.Value, (speed.SelectedItem as SettingChoice)?.Value ?? "", webSearch.Checked);
    }

    private Task LoadModelsAsync() => RunOperationAsync("正在获取可用模型", async cancellation =>
    {
        var key = RequiredToken(apiKey.Text, "模型 API 密钥");
        var previous = (model.SelectedItem as ModelOption)?.Id;
        model.Items.Clear();
        effort.Items.Clear();
        speed.Items.Clear();
        Mark(modelState, "获取中", Blue);
        var results = await ModelClient.Create(useProxy.Checked).ListModelsAsync(ChosenProvider, key, cancellation);
        if (results.Length == 0)
            throw new UserError("当前密钥返回的列表中没有此 Demo 已适配的文字模型。");
        model.Items.AddRange(results);
        var index = Array.FindIndex(results, option => option.Id == previous);
        model.SelectedIndex = Math.Max(0, index);
        Log($"已取得 {results.Length} 个可用于群聊的模型。");
    }, () => Mark(modelState, "获取失败", Red));

    private GatewaySettings ReadGateway(bool needsGroup)
    {
        var http = GatewaySettings.ParseLocalEndpoint(httpAddress.Text, "http", "HTTP 地址");
        var ws = GatewaySettings.ParseLocalEndpoint(wsAddress.Text, "ws", "WebSocket 地址");
        var target = groupId.Text.Trim();
        return new(
            http, RequiredToken(httpToken.Text, "SnowLuma HTTP 令牌"),
            ws, RequiredToken(wsToken.Text, "SnowLuma WebSocket 令牌"),
            RequiredId(botId.Text, "机器人 QQ"), needsGroup || target.Length > 0 ? RequiredId(target, "指定群号") : null);
    }

    private static long RequiredId(string value, string name)
    {
        var text = value.Trim();
        if (text.Length == 0 || !text.All(char.IsAsciiDigit) || !long.TryParse(text, out var number) || number <= 0)
            throw new UserError($"请填写有效的{name}。");
        return number;
    }

    private static string RequiredToken(string value, string name)
    {
        var token = value.Trim();
        if (token.Length == 0)
            throw new UserError($"请填写{name}。");
        if (token.Any(ch => ch <= ' ' || ch >= 127))
            throw new UserError($"{name}包含空格或无效字符。");
        return token;
    }

    private void ImportGateway()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "选择 SnowLuma 的 OneBot 配置",
            Filter = "OneBot 配置 (onebot_*.json)|onebot_*.json",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;

        try
        {
            var value = OneBotGateway.Import(dialog.FileName);
            httpAddress.Text = value.Http.AbsoluteUri;
            wsAddress.Text = value.WebSocket.AbsoluteUri;
            httpToken.Text = value.HttpToken;
            wsToken.Text = value.WebSocketToken;
            botId.Text = value.BotId.ToString();
            Mark(gatewayState, "已导入", Blue);
            Log("已导入 HTTP、WebSocket 和机器人 QQ。请填写群号后测试网关。");
        }
        catch (UserError error)
        {
            Mark(gatewayState, "导入失败", Red);
            Log(error.Message);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or UriFormatException)
        {
            Mark(gatewayState, "导入失败", Red);
            Log("无法读取此 OneBot 配置，请检查文件格式和读权限。");
        }
    }

    private Task TestModelAsync() => RunOperationAsync("正在检测模型", async cancellation =>
    {
        var settings = ReadModel();
        Mark(modelState, "检测中", Blue);
        var elapsed = Stopwatch.StartNew();
        var result = await ModelClient.Create(settings.UseSystemProxy).CompleteAsync(
            settings, [new("user", "请只回复两个字：收到")], cancellation);
        Mark(modelState, "模型已响应", Green);
        var tier = ModelProfile.TierLabel(result.ServiceTier);
        var reportedModel = result.Model.Length > 0 ? result.Model : "API 未回报模型名";
        var speedResult = tier.Length > 0 ? $"，实际速度 {tier}" : "";
        var thinkingUsage = result.ReasoningTokens is long tokens ? $"，思考用量 {tokens} token" : "";
        Log($"{reportedModel} 已返回文字（请求强度 {EffortLabel(settings.Effort)}{thinkingUsage}{speedResult}，{elapsed.Elapsed.TotalSeconds:F1} 秒）。");
    }, () => Mark(modelState, apiKey.TextLength == 0 ? "未填密钥" : "检测失败", Red));

    private Task TestGatewayAsync() => RunOperationAsync("正在检测网关", async cancellation =>
    {
        var settings = ReadGateway(needsGroup: false);
        Mark(gatewayState, "检测中", Blue);
        using var socket = await new OneBotGateway(settings).OpenVerifiedAsync(cancellation);
        Mark(gatewayState, "已验证", Green);
        Log(settings.GroupId.HasValue
            ? "HTTP 和 WebSocket 均接入正确的 QQ 账号，机器人已在指定群。"
            : "HTTP 和 WebSocket 均接入正确的 QQ 账号。填写群号后可验证入群状态。");
    }, () => Mark(gatewayState, "检测失败", Red));

    private Task StartChatAsync() => RunOperationAsync("正在验证群聊连接", async cancellation =>
    {
        var modelSettings = ReadModel();
        var gatewaySettings = ReadGateway(needsGroup: true);
        Mark(gatewayState, "检测中", Blue);
        var progress = new Progress<BridgeUpdate>(update =>
        {
            if (closing || cancellation.IsCancellationRequested)
                return;

            runningState.Text = update.State;
            if (update.State == "等待网关恢复")
                Mark(gatewayState, "等待重连", Muted);
            else
                Mark(gatewayState, "已验证", Green);
            if (update.ReplySent)
            {
                Mark(modelState, "模型已响应", Green);
                replyCount.Text = $"已回复 {++replies} 条";
            }
            Log(update.Detail);
        });
        SetWatchdogMarker(true);
        try
        {
            await new GroupBridge(gatewaySettings, modelSettings, ModelClient.Create(modelSettings.UseSystemProxy))
                .RunAsync(progress, cancellation);
        }
        finally { SetWatchdogMarker(false); }
    }, () =>
    {
        if (gatewayState.Text is "检测中" or "已验证" or "等待重连")
            Mark(gatewayState, "待验证", Muted);
    });

    private async Task RunOperationAsync(string state, Func<CancellationToken, Task> run, Action markFailure)
    {
        if (operation is not null)
            return;

        using var source = new CancellationTokenSource();
        operation = source;
        foreach (var control in editable)
            control.Enabled = false;
        runningState.Text = state;
        stop.Enabled = true;
        try
        {
            await run(source.Token);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            if (modelState.Text == "检测中") ClearModelCheck();
            if (modelState.Text == "获取中") ClearModelCheck();
            if (gatewayState.Text is "检测中" or "等待重连") Mark(gatewayState, "待验证", Muted);
            Log("本次操作已停止。");
        }
        catch (UserError error)
        {
            markFailure();
            Log(error.Message);
        }
        catch (Exception)
        {
            markFailure();
            Log("本次操作遇到异常，群聊已停止。请检查连接设置后再试。");
        }
        finally
        {
            operation = null;
            stop.Enabled = false;
            runningState.Text = "群聊已停止";
            foreach (var control in editable)
                control.Enabled = true;
            UpdateModelControls();
            if (closing)
                BeginInvoke(Close);
        }
    }

    private void HandleClosing(object? sender, FormClosingEventArgs args)
    {
        if (operation is null)
            return;
        args.Cancel = true;
        closing = true;
        CancelOperation();
    }

    private void CancelOperation()
    {
        stop.Enabled = false;
        runningState.Text = "正在停止";
        SetWatchdogMarker(false);
        operation?.Cancel();
    }

    private void SetWatchdogMarker(bool active)
    {
        try
        {
            if (active)
                File.WriteAllText(watchdogMarker, "");
            else
                File.Delete(watchdogMarker);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log(active ? "当前目录无法登记看门狗保护。" : "当前目录无法清除看门狗登记。");
        }
    }

    private void Log(string message)
    {
        if (activity.Items.Count >= 120)
            activity.Items.RemoveAt(0);
        activity.Items.Add($"{DateTime.Now:HH:mm:ss}   {message}");
        var visibleRows = Math.Max(1, activity.ClientSize.Height / activity.ItemHeight);
        activity.TopIndex = Math.Max(0, activity.Items.Count - visibleRows);
    }

    private static TextBox Input(string placeholder, bool secret = false) => new()
    {
        PlaceholderText = placeholder, UseSystemPasswordChar = secret, MaxLength = secret ? 1024 : 256,
        BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(1, 2, 1, 2)
    };

    private static ComboBox Selection() => new() { DropDownStyle = ComboBoxStyle.DropDownList };

    private sealed record SettingChoice(string Value, string Label)
    {
        public override string ToString() => Label;
    }

    private static Button ButtonFor(string text, int width, bool primary = false)
    {
        var button = new Button
        {
            Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(width, 34), Padding = new Padding(11, 2, 11, 2), Anchor = AnchorStyles.Right,
            FlatStyle = FlatStyle.Flat, BackColor = primary ? Blue : Color.White,
            ForeColor = primary ? Color.White : Ink, Cursor = Cursors.Hand, Margin = new Padding(2)
        };
        button.FlatAppearance.BorderColor = primary ? Blue : Color.FromArgb(160, 177, 201);
        return button;
    }

    private static Label Caption(string text) => new()
    {
        Text = text, AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = Muted, Margin = new Padding(0, 0, 2, 0)
    };

    private static Label Title(string text, float size) => new()
    {
        Text = text, AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = Ink,
        Font = new Font("Microsoft YaHei UI", size, FontStyle.Bold, GraphicsUnit.Point), Margin = Padding.Empty
    };

    private static Label Status(string text) => new()
    {
        Text = text, AutoSize = true, Anchor = AnchorStyles.Right, ForeColor = Muted,
        Padding = new Padding(8, 4, 8, 4), BackColor = Paper
    };

    private static void Mark(Label control, string text, Color color)
    {
        control.Text = text;
        control.ForeColor = color;
    }
}
