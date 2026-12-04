# QQ 群助手直连 Demo

这是 Windows x64 上的独立文字群聊 Demo。SnowLuma 处理 QQ 收发，程序通过 HTTPS 调用所选服务商的官方模型接口。

## 从停止状态开始

1. 打开 EXE。选择 DeepSeek 或 OpenAI，填写对应的 API 密钥，再点「获取模型」。下拉框只列出服务商为这把密钥返回、且 Demo 已适配的文字模型。更换密钥或服务商时会清空模型列表，输入框始终遮挡密钥，只在提示中显示头 5 位和末 4 位。点「测试模型」可发送固定测试文字，运行记录会显示 API 回报的模型及可用的速度、用量信息。
2. 点「导入 OneBot 配置」，选择 SnowLuma 安装目录下的 `config/onebot_<机器人QQ>.json`。导入会读取本机 HTTP 和正向 WebSocket 地址、各自的令牌及机器人 QQ。也可以手动填写。请在 SnowLuma 里开启两项服务，WebSocket 使用 Universal 模式。
3. 填写一个群号，点「测试网关」。它会核对 HTTP 和 WebSocket 的登录身份，并验证机器人已经入群。这一步不会发 QQ 消息。
4. 在旧群助手暂停该群回复后，点「开启群聊」。在指定群里 @ 机器人并带一句文字。收到的文字和本次运行中近期已回复的问答会发到所选服务商。点「停止」即可关闭监听并清除这段临时上下文。

程序在本机内存中保留凭据、近期对话和运行记录。监听只处理指定群内真实 @ 助手的文字。模型与 QQ 发送各有超时，连接错误会显示在运行记录里。默认直连官方模型地址，需要走 Windows 代理时可勾「使用系统代理」。

## 搜索、思考和速度

- 默认勾选「允许联网搜索」。模型按问题决定是否调用官方搜索工具。可以问「联网搜索这个问题并给出来源」。群回复会带上 API 返回的来源链接。
- DeepSeek 的 Flash 和 V4 Pro 都可选，支持关闭、低、高、最高四档思考强度。两种模型使用各自适配的官方联网工具。 [DeepSeek Responses API](https://api-docs.deepseek.com/guides/responses_api/) · [DeepSeek 网页工具](https://api-docs.deepseek.com/guides/web_tools/)
- OpenAI 的思考范围随模型切换。GPT-6.1 Sol、GPT-6.2 Sol、GPT-6.2 Astra 可选标准、Fast 和 UltraFast。速度默认为标准。账号权限和费用以服务商为准，运行记录显示实际回报的速度。 [OpenAI 模型](https://developers.openai.com/api/docs/models) · [Fast](https://developers.openai.com/api/docs/guides/fast-mode) · [UltraFast](https://developers.openai.com/api/docs/guides/ultrafast-mode)

先停止群聊即可调整这些选项，再按需要重新开启。

## 断线恢复与看门狗

开启群聊后，网关临时断开会自动重连。每次重连都会重新核对机器人账号和目标群。刚才已发出的问答仍留在内存里，发信结果不明的消息不自动补发。点「停止」可随时中止重连。

Windows 计划任务可用 `tools/health-watchdog.ps1 -DirectDemoPath <EXE 路径>` 监护这个版本。群聊运行期间程序崩溃时，任务只重新打开一次程序。窗口恢复到停止状态，密钥需重新输入。手动停止时程序会清除看门狗登记，旧版计划任务可保持停用。

## 构建一个可独立运行的 EXE

使用 .NET 10 SDK，从仓库根目录执行：

```powershell
dotnet publish ./demo/QqBridgeDirect.csproj -c Release -r win-x64 --self-contained true
```

输出位于 `demo/bin/Release/net10.0-windows/win-x64/publish/QQBridgeDirect.exe`。EXE 已包含运行所需的 .NET 组件。QQ 登录和 SnowLuma 是外部运行条件。
