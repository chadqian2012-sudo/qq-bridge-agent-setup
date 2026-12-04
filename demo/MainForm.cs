using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace QqBridgeDirect;

internal partial class MainForm : Window
{
    private sealed record Choice<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly string preferencesFile;
    private readonly string marker;
    private readonly Preferences preferences;
    private readonly Forms.NotifyIcon tray;
    private readonly Forms.ContextMenuStrip trayMenu = new();
    private readonly Drawing.Icon? appIcon;
    private CancellationTokenSource? operation;
    private string gatewayFile = "";
    private bool chat, closeRequested;
    private int replies;

    public MainForm(string preferencesFile, string marker)
    {
        this.preferencesFile = preferencesFile;
        this.marker = marker;
        InitializeComponent();
        appIcon = Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        trayMenu.Items.Add("打开窗口", null, (_, _) => RestoreWindow());
        trayMenu.Items.Add("退出程序", null, (_, _) => ExitApplication());
        tray = new Forms.NotifyIcon
        {
            Icon = appIcon ?? Drawing.SystemIcons.Application,
            ContextMenuStrip = trayMenu,
            Text = "QQ 群助手 · 群聊已暂停",
            Visible = true
        };
        tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) RestoreWindow(); };
        Application.Current.SessionEnding += OnSessionEnding;
        try { preferences = Preferences.Load(preferencesFile); }
        catch (Exception e) when (FileError(e))
        {
            preferences = new();
            Note("上次的设置无法读取，已打开初始配置。");
        }
        ProviderBox.ItemsSource = new Choice<ModelProvider>[] { new(ModelProvider.DeepSeek, "DeepSeek"),
            new(ModelProvider.OpenAI, "OpenAI"), new(ModelProvider.Compatible, "OpenAI 兼容服务") };
        ProtocolBox.ItemsSource = new Choice<ModelProtocol>[] { new(ModelProtocol.ChatCompletions, "Chat Completions"), new(ModelProtocol.Responses, "Responses") };
        Select(ProviderBox, preferences.Provider);
        Select(ProtocolBox, preferences.CustomProtocol);
        BaseBox.Text = preferences.CustomBase;
        ProxyBox.IsChecked = preferences.Proxy;
        BotBox.Text = preferences.Bot;
        GroupIdBox.Text = preferences.Group;
        HttpBox.Text = preferences.Http;
        WsBox.Text = preferences.WebSocket;
        RestoreGateway();
        UpdateProvider();

        ProviderBox.SelectionChanged += (_, _) => UpdateProvider();
        BaseBox.TextChanged += (_, _) => { ApiKey.Clear(); InvalidateCatalog(); };
        ProtocolBox.SelectionChanged += (_, _) => InvalidateCatalog();
        ApiKey.PasswordChanged += (_, _) => InvalidateCatalog();
        ModelBox.SelectionChanged += (_, _) => SelectModel();
        EffortBox.SelectionChanged += (_, _) =>
        {
            var supported = SearchAvailable();
            if (SearchBox.IsEnabled != supported) SearchBox.IsChecked = supported;
            SearchBox.IsEnabled = supported;
            SettingsChanged();
        };
        TierBox.SelectionChanged += (_, _) => SettingsChanged();
        SearchBox.Click += (_, _) => SettingsChanged();
        ProxyBox.Click += (_, _) => InvalidateCatalog();
        GroupBox.SelectionChanged += (_, _) =>
        {
            if (GroupBox.SelectedItem is GatewayGroup group) GroupIdBox.Text = group.Id.ToString();
        };
        GroupIdBox.TextChanged += (_, _) =>
        {
            if (GroupBox.SelectedItem is GatewayGroup group && group.Id.ToString() != GroupIdBox.Text.Trim())
                GroupBox.SelectedIndex = -1;
            UpdateHome();
        };
        HttpBox.TextChanged += (_, _) => GatewayEdited();
        WsBox.TextChanged += (_, _) => GatewayEdited();
        HttpKey.PasswordChanged += (_, _) => GatewayEdited();
        WsKey.PasswordChanged += (_, _) => GatewayEdited();
        BotBox.TextChanged += (_, _) => { GroupIdBox.Clear(); GatewayEdited(); };
        Nav.SelectedIndex = 0;
        UpdateHome();
        var recovered = File.Exists(marker);
        SetWatch(false);
        Note(recovered ? "软件已恢复。群聊已暂停，请重新输入密钥。" : "群聊已暂停，可以先在模型服务中试问。");
    }

    private ModelProvider Provider => ((Choice<ModelProvider>)ProviderBox.SelectedItem).Value;
    private ModelProfile Profile() => ModelProfile.For(Provider, BaseBox.Text, ((Choice<ModelProtocol>)ProtocolBox.SelectedItem).Value);
    private string ConnectionId(ModelProfile profile) => profile.Provider == ModelProvider.Compatible
        ? $"{profile.Protocol}|{profile.Base.AbsoluteUri}" : profile.Provider.ToString();

    private static void Select<T>(ComboBox box, T value)
    {
        box.SelectedItem = box.Items.OfType<Choice<T>>().FirstOrDefault(c => EqualityComparer<T>.Default.Equals(c.Value, value))
            ?? box.Items.OfType<Choice<T>>().FirstOrDefault();
    }

    private void Navigate(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource != Nav) return;
        var index = Nav.SelectedIndex;
        HomePage.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        ModelPage.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        GatewayPage.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        PageTitle.Text = index switch { 1 => "模型服务", 2 => "QQ 连接", _ => "工作台" };
        PageScroll.ScrollToTop();
    }

    private void GoModel(object sender, RoutedEventArgs e) => Nav.SelectedIndex = 1;
    private void GoGateway(object sender, RoutedEventArgs e) => Nav.SelectedIndex = 2;

    private void UpdateProvider()
    {
        ApiKey.Clear();
        CustomFields.Visibility = Provider == ModelProvider.Compatible ? Visibility.Visible : Visibility.Collapsed;
        BalanceButton.Visibility = Provider == ModelProvider.DeepSeek ? Visibility.Visible : Visibility.Collapsed;
        InvalidateCatalog();
    }

    private void InvalidateCatalog()
    {
        var key = ApiKey.Password.Trim();
        KeyHint.Text = key.Length switch
        {
            0 when Provider == ModelProvider.Compatible => "仅本次使用。本机无鉴权的服务可留空。",
            0 => "密钥仅在本次运行中使用，退出后会清除。",
            <= 9 => "已输入  ••••••••",
            _ => $"已输入  {key[..5]}••••••••{key[^4..]}"
        };
        BalanceInfo.Visibility = Visibility.Collapsed;
        BalanceInfo.Text = "";
        ModelBox.ItemsSource = null;
        SelectModel();
    }

    private void SelectModel()
    {
        var option = ModelBox.SelectedItem as ModelOption;
        var saved = option == null ? null : preferences.Selection.GetValueOrDefault(ConnectionId(Profile()));
        var same = option != null && saved?.Id == option.Id;
        EffortBox.ItemsSource = Choices(option?.Efforts ?? [], EffortLabel);
        TierBox.ItemsSource = Choices(option?.Tiers ?? [], ModelProfile.TierLabel);
        Select(EffortBox, same ? saved!.Effort : option?.DefaultEffort ?? "");
        Select(TierBox, same ? saved!.Tier : "default");
        EffortBox.IsEnabled = EffortBox.Items.Count > 1;
        TierBox.IsEnabled = TierBox.Items.Count > 1;
        ModelBox.IsEnabled = TryButton.IsEnabled = option != null;
        SearchBox.IsEnabled = SearchAvailable();
        SearchBox.IsChecked = SearchBox.IsEnabled && (!same || saved!.Search);
        CapabilityInfo.Text = option == null ? "查询后，可在这里选择账号返回的文字模型。"
            : string.Join("  ·  ", new[] { option.Protocol == ModelProtocol.Responses ? "Responses" : "Chat Completions",
                option.WebTool.Length > 0 ? "支持联网搜索" : "基础文字调用，可通过试问验证",
                option.ContextWindow > 0 ? $"上下文 {option.ContextWindow:N0} token" : "" }.Where(s => s.Length > 0));
        SettingsChanged();
    }

    private static Choice<string>[] Choices(string[] values, Func<string, string> label) =>
        values.Length == 0 ? [new("", "服务商默认")] : values.Select(v => new Choice<string>(v, label(v))).ToArray();

    private bool SearchAvailable() => ModelBox.SelectedItem is ModelOption option
        && option.SupportsSearch((EffortBox.SelectedItem as Choice<string>)?.Value ?? "");

    private static string EffortLabel(string value) => value switch { "none" => "关闭", "minimal" => "最低", "low" => "低", "medium" => "中",
        "high" => "高", "xhigh" => "很高", "max" => "最高", "" => "服务商默认", _ => value };

    private void SettingsChanged()
    {
        AnswerBox.Clear();
        AnswerMeta.Text = "";
        AnswerCard.Visibility = Visibility.Collapsed;
        UpdateHome();
        if (ModelBox.SelectedItem != null && EffortBox.SelectedItem != null && TierBox.SelectedItem != null)
            RememberModel();
    }

    private void UpdateHome()
    {
        tray.Text = "QQ 群助手 · " + ChatState.Text;
        var option = ModelBox.SelectedItem as ModelOption;
        HomeModel.Text = option == null ? "等待查询可用模型" : option.Id;
        var target = GroupIdBox.Text.Trim();
        HomeGateway.Text = target.Length > 0 ? $"指定群  {target}" : BotBox.Text.Trim().Length > 0 ? "已配置机器人，等待选群" : "等待配置 SnowLuma";
        TargetInfo.Text = target.Length > 0 ? $"当前指定群  {target}" : "可从已登录机器人的群列表选择，也可直接输入群号。";
        HomeAction.Content = chat ? "暂停群聊" : option == null ? "连接模型" : target.Length == 0 || BotBox.Text.Length == 0 ? "配置 QQ" : "开启群聊";
        ReplyCount.Text = $"已确认发送 {replies} 条";
    }

    private ModelSettings ReadModel()
    {
        if (ModelBox.SelectedItem is not ModelOption option) throw new UserError("请先查询并选择模型。");
        return new(Profile(), option, ApiKey.Password.Trim(), ProxyBox.IsChecked == true,
            (EffortBox.SelectedItem as Choice<string>)?.Value ?? "", (TierBox.SelectedItem as Choice<string>)?.Value ?? "",
            SearchBox.IsChecked == true);
    }

    private void RememberModel()
    {
        if (ModelBox.SelectedItem is not ModelOption) return;
        var settings = ReadModel();
        preferences.Selection[ConnectionId(settings.Profile)] = new(settings.Option.Id, settings.Effort, settings.Tier, settings.WebSearch);
    }

    private void KeyEnter(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; FetchModels(sender, e); }
    }

    private async void FetchModels(object sender, RoutedEventArgs e) => await RunAsync("正在查询账号可用模型…", async token =>
    {
        var profile = Profile();
        RememberModel();
        var saved = preferences.Selection.GetValueOrDefault(ConnectionId(profile));
        ModelBox.ItemsSource = null;
        var models = await ModelClient.Create(ProxyBox.IsChecked == true).ListModelsAsync(profile, ApiKey.Password.Trim(), token);
        token.ThrowIfCancellationRequested();
        if (models.Length == 0) throw new UserError("账号目录中没有可选的文字模型，请检查账号权限及接口类型。");
        ModelBox.ItemsSource = models;
        var preferred = profile.Provider == ModelProvider.DeepSeek ? "deepseek-flash" : "gpt-5.4-mini";
        ModelBox.SelectedItem = models.FirstOrDefault(m => m.Id == saved?.Id)
            ?? models.FirstOrDefault(m => m.Id == preferred) ?? models[0];
        Note($"已从 {profile.Name} 获取 {models.Length} 个文字模型。");
    });

    private async void CheckBalance(object sender, RoutedEventArgs e) => await RunAsync("正在查询余额…", async token =>
    {
        var result = await ModelClient.Create(ProxyBox.IsChecked == true).BalanceAsync(Profile(), ApiKey.Password.Trim(), token);
        token.ThrowIfCancellationRequested();
        BalanceInfo.Text = result;
        BalanceInfo.Visibility = Visibility.Visible;
        Note("已取得 DeepSeek 账户余额。");
    });

    private async void TryModel(object sender, RoutedEventArgs e) => await RunAsync("模型正在回答…", async token =>
    {
        var settings = ReadModel();
        var prompt = PromptBox.Text.Trim();
        if (prompt.Length == 0) throw new UserError("请输入想试问的内容。");
        SettingsChanged();
        var elapsed = Stopwatch.StartNew();
        var result = await ModelClient.Create(settings.UseSystemProxy).CompleteAsync(settings, [new("user", prompt)], token);
        token.ThrowIfCancellationRequested();
        var detail = new List<string> { result.Model.Length > 0 ? result.Model : settings.Option.Id, $"{elapsed.Elapsed.TotalSeconds:F1} 秒" };
        if (settings.Effort.Length > 0) detail.Add($"请求思考强度 {EffortLabel(settings.Effort)}");
        if (result.ReasoningTokens is long count) detail.Add($"思考用量 {count} token");
        if (result.ServiceTier.Length > 0) detail.Add($"实际速度 {ModelProfile.TierLabel(result.ServiceTier)}");
        if (settings.WebSearch) detail.Add($"搜索调用 {result.SearchCalls} 次");
        AnswerBox.Text = result.Text + (result.Sources.Count > 0 ? "\n\n来源\n" + string.Join("\n", result.Sources) : "");
        AnswerMeta.Text = string.Join("  ·  ", detail);
        AnswerCard.Visibility = Visibility.Visible;
        Note("模型已返回试问结果。");
        AnswerCard.UpdateLayout();
        AnswerCard.BringIntoView();
    });

    private static bool FileError(Exception error) => error is IOException or UnauthorizedAccessException or JsonException
        or System.Security.SecurityException or UriFormatException or ArgumentException or NotSupportedException;

    private void RestoreGateway()
    {
        ImportInfo.Text = "选择 SnowLuma 的 onebot_*.json，可以自动填入机器人账号、地址和令牌。";
        try
        {
            var path = preferences.GatewayFile;
            if (string.IsNullOrEmpty(path) && BotBox.Text.Length == 0)
            {
                var folders = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                    .Select(d => Path.Combine(d.RootDirectory.FullName, "SnowLuma", "config"))
                    .Prepend(Path.Combine(AppContext.BaseDirectory, "SnowLuma", "config"));
                var files = folders.Distinct(StringComparer.OrdinalIgnoreCase).Where(Directory.Exists)
                    .SelectMany(d => Directory.EnumerateFiles(d, "onebot_*.json")).Take(2).ToArray();
                if (files.Length == 1) path = files[0];
                else if (files.Length > 1) ImportInfo.Text = "找到多个机器人配置，请选择这次要使用的文件。";
            }
            if (!string.IsNullOrEmpty(path)) ApplyGateway(path);
        }
        catch (Exception error) when (FileError(error) || error is UserError)
        { ImportInfo.Text = "无法导入上次或自动找到的配置，可以重新选择 OneBot 文件。"; }
    }

    private void BrowseConfig(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "SnowLuma OneBot (onebot_*.json)|onebot_*.json", Title = "选择 SnowLuma 的 OneBot 配置" };
        if (dialog.ShowDialog(this) != true) return;
        try { ApplyGateway(dialog.FileName); Note("已导入机器人连接配置。"); }
        catch (UserError error) { Note(error.Message); }
        catch (Exception error) when (FileError(error)) { Note("无法读取 OneBot 配置，请检查文件格式和读取权限。"); }
    }

    private void ApplyGateway(string path)
    {
        var data = OneBotGateway.Import(path);
        if (BotBox.Text != data.BotId.ToString()) GroupIdBox.Clear();
        HttpBox.Text = data.Http.AbsoluteUri;
        WsBox.Text = data.WebSocket.AbsoluteUri;
        (HttpKey.Password, WsKey.Password) = (data.HttpToken, data.WebSocketToken);
        BotBox.Text = data.BotId.ToString();
        gatewayFile = path;
        ImportInfo.Text = $"已导入 {Path.GetFileName(path)}。";
    }

    private void GatewayEdited()
    {
        gatewayFile = "";
        GroupBox.ItemsSource = null;
        ImportInfo.Text = "正在使用手动连接设置。令牌仅在本次运行中使用。";
        UpdateHome();
    }

    private GatewaySettings ReadGateway(bool needsGroup)
    {
        static long ReadId(string raw, string label) => raw.Trim() is { Length: > 0 } value && value.All(char.IsAsciiDigit)
            && long.TryParse(value, out var id) && id > 0 ? id : throw new UserError($"请填写有效的{label}。");
        static string Token(string raw, string label) => raw.Trim() is { Length: > 0 } value
            && value.All(ch => ch > ' ' && ch < 127) ? value : throw new UserError($"请填写有效的{label}令牌。");
        return new(GatewaySettings.ParseLocalEndpoint(HttpBox.Text, "http", "HTTP 地址"), Token(HttpKey.Password, "HTTP"),
            GatewaySettings.ParseLocalEndpoint(WsBox.Text, "ws", "WebSocket 地址"), Token(WsKey.Password, "WebSocket"),
            ReadId(BotBox.Text, "机器人 QQ"), needsGroup ? ReadId(GroupIdBox.Text, "目标群号") : null);
    }

    private async void FetchGroups(object sender, RoutedEventArgs e) => await RunAsync("正在读取机器人已加入的群…", async token =>
    {
        var gateway = new OneBotGateway(ReadGateway(false));
        var groups = await gateway.ListGroupsAsync(token);
        token.ThrowIfCancellationRequested();
        GroupBox.ItemsSource = groups;
        GroupBox.SelectedItem = groups.FirstOrDefault(g => g.Id.ToString() == GroupIdBox.Text.Trim());
        Note(groups.Length > 0 ? $"已读取 {groups.Length} 个群，请选择要使用的群。" : "当前机器人没有加入任何群。");
    });

    private async void TestGateway(object sender, RoutedEventArgs e) => await RunAsync("正在验证 QQ 连接…", async token =>
    {
        var settings = ReadGateway(GroupIdBox.Text.Trim().Length > 0);
        using var socket = await new OneBotGateway(settings).OpenVerifiedAsync(token);
        token.ThrowIfCancellationRequested();
        Note(settings.GroupId == null ? "HTTP 和 WebSocket 已确认同一机器人账号。" : "HTTP、WebSocket 以及机器人加入目标群的状态均已验证。");
    });

    private async void HomeClick(object sender, RoutedEventArgs e)
    {
        if (chat) { Stop(); return; }
        if (ModelBox.SelectedItem == null) { Nav.SelectedIndex = 1; return; }
        if (BotBox.Text.Length == 0 || GroupIdBox.Text.Trim().Length == 0) { Nav.SelectedIndex = 2; return; }
        await RunAsync("正在验证群聊连接…", async token =>
        {
            var settings = ReadModel();
            var gateway = ReadGateway(true);
            SavePreferences();
            SetWatch(true);
            var progress = new Progress<BridgeUpdate>(update =>
            {
                if (token.IsCancellationRequested || !chat) return;
                ChatState.Text = update.State;
                ChatDetail.Text = update.Detail;
                if (update.ReplySent) replies++;
                UpdateHome();
                Note(update.Detail);
            });
            await new GroupBridge(gateway, settings, ModelClient.Create(settings.UseSystemProxy)).RunAsync(progress, token);
        }, listening: true);
    }

    private async Task RunAsync(string message, Func<CancellationToken, Task> work, bool listening = false)
    {
        if (operation != null) return;
        using var current = new CancellationTokenSource();
        operation = current;
        chat = listening;
        ModelEditor.IsEnabled = GatewayEditor.IsEnabled = false;
        HomeAction.IsEnabled = listening;
        CancelButton.Content = listening ? "暂停群聊" : "取消";
        CancelButton.IsEnabled = true;
        CancelButton.Visibility = Visibility.Visible;
        if (listening) { ChatState.Text = "正在连接"; ChatDetail.Text = "正在核对机器人身份及目标群。"; }
        Feedback.Text = message;
        UpdateHome();
        try { await work(current.Token); }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { Note(listening ? "群聊已暂停。" : "操作已取消。"); }
        catch (UserError error) { Note(error.Message); }
        finally
        {
            if (listening)
            {
                current.Cancel();
                SetWatch(false);
                ChatState.Text = "群聊已暂停";
                ChatDetail.Text = "群消息接收已关闭。开启后仅回复指定群内 @ 助手的文字。";
            }
            chat = false;
            operation = null;
            CancelButton.Visibility = Visibility.Collapsed;
            HomeAction.IsEnabled = ModelEditor.IsEnabled = GatewayEditor.IsEnabled = true;
            UpdateHome();
            if (closeRequested) Close();
        }
    }

    private void CancelClick(object sender, RoutedEventArgs e) => Stop();

    private void Stop()
    {
        if (chat) SetWatch(false);
        CancelButton.IsEnabled = HomeAction.IsEnabled = false;
        operation?.Cancel();
    }

    internal void RestoreWindow()
    {
        if (closeRequested) return;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    internal void ExitApplication()
    {
        closeRequested = true;
        if (operation != null) Stop();
        else Close();
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e) => closeRequested = true;

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || closeRequested) return;
        e.Cancel = true;
        Hide();
        SavePreferences();
    }

    protected override void OnClosed(EventArgs e)
    {
        Application.Current.SessionEnding -= OnSessionEnding;
        if (operation != null) Stop();
        SavePreferences();
        tray.Dispose();
        trayMenu.Dispose();
        appIcon?.Dispose();
        base.OnClosed(e);
    }

    private void SavePreferences()
    {
        preferences.Provider = Provider;
        preferences.Proxy = ProxyBox.IsChecked == true;
        preferences.CustomProtocol = ((Choice<ModelProtocol>)ProtocolBox.SelectedItem).Value;
        try { preferences.CustomBase = ModelProfile.For(ModelProvider.Compatible, BaseBox.Text).Base.AbsoluteUri; }
        catch (UserError) { preferences.CustomBase = ""; }
        RememberModel();
        preferences.GatewayFile = gatewayFile;
        try { preferences.Http = GatewaySettings.ParseLocalEndpoint(HttpBox.Text, "http", "HTTP").AbsoluteUri; }
        catch (UserError) { preferences.Http = ""; }
        try { preferences.WebSocket = GatewaySettings.ParseLocalEndpoint(WsBox.Text, "ws", "WebSocket").AbsoluteUri; }
        catch (UserError) { preferences.WebSocket = ""; }
        preferences.Bot = BotBox.Text.All(char.IsAsciiDigit) ? BotBox.Text : "";
        preferences.Group = GroupIdBox.Text.All(char.IsAsciiDigit) ? GroupIdBox.Text : "";
        try { preferences.Save(preferencesFile); }
        catch (Exception error) when (FileError(error)) { Note("本机设置未能保存，下次打开需重新配置。"); }
    }

    private void SetWatch(bool active)
    {
        try
        {
            if (active) File.WriteAllText(marker, "");
            else File.Delete(marker);
        }
        catch (Exception error) when (FileError(error))
        { Note(active ? "该目录不可写，正在运行的群聊无法登记看门狗保护。" : "无法清除看门狗登记，请检查软件目录权限。"); }
    }

    private void Note(string message)
    {
        Feedback.Text = message;
        if (Activity.Items.Count >= 100) Activity.Items.RemoveAt(0);
        Activity.Items.Add($"{DateTime.Now:HH:mm:ss}   {message}");
        Activity.ScrollIntoView(Activity.Items[^1]);
    }
}
