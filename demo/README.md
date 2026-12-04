# QQ 群助手直连 Demo

这是 Windows x64 上的独立文字群聊 Demo。SnowLuma 处理 QQ 收发，程序通过 HTTPS 调用所选服务商的官方模型接口。

## 从停止状态开始

1. 打开 EXE。选择 DeepSeek 或 OpenAI，确认模型名称，填写对应服务商的 API 密钥。密钥每次启动留空，切换服务商时也会清空。可点「测试模型」，它发送一句固定测试文字到模型接口。
2. 点「导入 OneBot 配置」，选择 SnowLuma 安装目录下的 `config/onebot_<机器人QQ>.json`。导入会读取本机 HTTP 和正向 WebSocket 地址、各自的令牌及机器人 QQ。也可以手动填写。请在 SnowLuma 里开启两项服务，WebSocket 使用 Universal 模式。
3. 填写一个群号，点「测试网关」。它会核对 HTTP 和 WebSocket 的登录身份，并验证机器人已经入群。这一步不会发 QQ 消息。
4. 在旧群助手暂停该群回复后，点「开启群聊」。在指定群里 @ 机器人并带一句文字。收到的文字和本次运行中近期已回复的问答会发到所选服务商。点「停止」即可关闭监听并清除这段临时上下文。

程序在本机内存中保留凭据、近期对话和运行记录。监听只处理指定群内真实 @ 助手的文字。模型与 QQ 发送各有超时，连接错误会显示在运行记录里。默认直连官方模型地址，需要走 Windows 代理时可勾「使用系统代理」。

## 构建一个可独立运行的 EXE

使用 .NET 10 SDK，从仓库根目录执行：

```powershell
dotnet publish ./demo/QqBridgeDirect.csproj -c Release -r win-x64 --self-contained true
```

输出位于 `demo/bin/Release/net10.0-windows/win-x64/publish/QQBridgeDirect.exe`。EXE 已包含运行所需的 .NET 组件。QQ 登录和 SnowLuma 是外部运行条件。
