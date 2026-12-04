# QQ 群助手 1.0.1

Windows x64 单文件应用。QQ 由本机 SnowLuma 收发，模型由你选择的 API 提供。每次启动程序时，群聊处于暂停状态。

## 第一次配置

1. 双击 `QQ 群助手.exe`，在工作台选「连接模型」。选择 DeepSeek 或 OpenAI，粘贴密钥，点「查询模型」。从账号返回的下拉列表选择模型。
2. 在「试问模型」输入自己的问题。回答下方会显示耗时，以及服务商回报的模型、搜索调用和实际速度。试问只发送给模型服务商。
3. 打开「QQ 连接」。软件会尝试读取常见 SnowLuma 安装目录中的单一 OneBot 配置。也可以选择 `config/onebot_<机器人QQ>.json`。有多个配置时，请选择要登录的机器人。
4. 点「获取群列表」选群，再点「验证 QQ 连接」。已知群号也可以直接输入。验证会核对 HTTP、正向 WebSocket 和机器人的入群状态。
5. 需要接收消息时，在工作台点「开启群聊」。软件只处理一个指定群内真正 @ 助手的文字。点「暂停群聊」会断开接收、取消进行中的问答，并清除本轮群聊上下文。

点击窗口右上角的「×」，助手会留在系统托盘。已开启的群聊会继续回复，已暂停的群聊仍然暂停。要返回工作台，右键任务栏通知区域的助手图标，选择「打开窗口」。需要停止接收群消息时，在工作台点「暂停群聊」。要结束程序，在托盘菜单选择「退出程序」。

程序记住服务商、非敏感连接选项和指定群。模型密钥和网关令牌只进内存。从托盘返回窗口时，无需重新输入。退出程序后再次启动，需要重新填写模型密钥和手动录入的网关令牌。通过 OneBot 文件导入的令牌会从原文件重新读取。QQ 登录和 SnowLuma 需在本机预先配置好。

## 模型会随账号目录变化

- 搜索在已适配的模型上默认开启，由模型决定何时使用。试问显示返回的来源。思考强度和响应速度会随模型切换，支持加速的 OpenAI 型号可选 Fast 或 UltraFast，实际档位以回执为准。加速和搜索可能产生额外费用。[OpenAI 联网搜索](https://developers.openai.com/api/docs/guides/tools-web-search) · [Fast](https://developers.openai.com/api/docs/guides/fast-mode) · [UltraFast](https://developers.openai.com/api/docs/guides/ultrafast-mode)
- DeepSeek 读取目录报告的思考档位、上下文和输出上限。「查询余额」显示官方接口返回的各币种余额。[DeepSeek 模型目录](https://api-docs.deepseek.com/api/list-models/) · [联网工具](https://api-docs.deepseek.com/guides/web_tools/) · [余额接口](https://api-docs.deepseek.com/api/get-user-balance/)
- 接入其他服务时选「OpenAI 兼容服务」，填写 API 根地址，如 `http://localhost:11434/v1`。选择服务商支持的 Chat Completions 或 Responses。服务须提供 `GET /models`。本机服务可使用 HTTP 并按需留空密钥，远程服务使用 HTTPS。新出现的文字模型可以直接试问。
- 运行记录只保留在当前窗口。群聊上下文最多保留四组已确认发送的问答。重复消息会过滤，发信回执丢失后不会自动补发。网关临时断线后，重试间隔从 2 秒逐步增加到 30 秒。账号或鉴权不匹配会停止监听。

## 看门狗只恢复软件窗口

在已登记的电脑上，Windows 每分钟检查一次。只有手动开启群聊才会登记本次保护。若软件异常退出，看门狗将重新打开程序。恢复后的窗口仍在暂停状态，需要重新输入模型密钥、手动开启群聊。手动暂停或正常退出会撤销本次保护。

便携包放到固定且可写的位置后，在该目录的 PowerShell 中运行下面的命令，即可为当前 Windows 用户登记看门狗一次。已有同名任务指向另一份软件时，登记命令会保留原任务。任务名为 `QQDSH-DirectDemoWatchdog`。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\watchdog\health-watchdog.ps1 -DirectAppPath ".\QQ 群助手.exe" -RegisterDirectApp
```

## 从源码构建

在仓库根目录使用 Windows x64 和 .NET 10 SDK。

```powershell
dotnet run --project scripts/direct-validation/DirectValidation.csproj -c Release
dotnet publish ./demo/QqBridgeDirect.csproj -c Release -r win-x64 --self-contained true
```

生成的单个程序位于 `demo/bin/Release/net10.0-windows/win-x64/publish/QQBridgeDirect.exe`。便携包将它命名为 `QQ 群助手.exe`，附带的两个看门狗脚本来自仓库 `tools` 目录。
