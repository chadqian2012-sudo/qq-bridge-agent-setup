# QQ Bridge local deployment

Windows deployment of [QQ Bridge](https://github.com/Derpyu520/qq-bridge), its three MCP servers and local watchdog/schedule. This repository contains a modified copy of QQ Bridge; its original copyright and MIT license are retained in LICENSE. SnowLuma and DeepSeek Harness (DSH) are separate prerequisites; they are neither included nor installed by this repository.

The bridge depends on the separately distributed `@snowluma/sdk` and `@snowluma/mcp` npm packages. Their packages declare `SEE LICENSE IN LICENSE`, but the installed packages inspected here did not contain that file; `npm ci` also patches their local installed copies. They are not included in this repository. Review the third-party notes in LICENSE and the applicable upstream terms before using or distributing those dependencies.

## Before installation

For group video analysis, make FFmpeg and FFprobe available to the bridge account. Each program is located using its environment override (`FFMPEG_PATH` or `FFPROBE_PATH`), then `tools/ffmpeg/`, then PATH. Run `node tools/media-probe.mjs check` to verify both executables. The bridge returns timestamped JPEG frames and available dialogue. Without the CLI tools it tries a single cover image using the configured SnowLuma installation.

- Install Node.js 22.13 or later, npm and Git. Ensure `node.exe` and `npm.cmd` are on PATH.
- Install and configure QQ, SnowLuma and DSH yourself. Create a DSH profile and identify the installed DSH `lib/bin.js` and DSH home directory. Configure local OneBot HTTP on port 3000 and WebSocket on port 3001, each with a nonempty access token; the two tokens may differ. Configure SnowLuma's QQ account and injection according to its own documentation and license.
- Use your own bot QQ, optional owner QQ and allowed groups. This repository contains no personal account or group whitelist. With no groups given, group access remains disabled until configured.

From PowerShell in this repository (replace every placeholder locally):

```powershell
.\install.ps1 -SnowLumaDir '<SnowLuma directory>' -DshBin '<DSH directory>\lib\bin.js' `
  -DshHome '<DSH home>' -Profile web -BotQQ '<your bot QQ>' `
  -OwnerQQ '<your administrator QQ>' -GroupIds @('<your group ID>')
```

The installer installs repository dependencies, configures the DSH profile and MCP servers, creates local `config.json` and `state/install.json`, and registers two Windows scheduled tasks. It refuses to replace an existing unrelated task or configuration. To continue a previously interrupted installation with the same paths and account, add `-Resume`. The files under `state/` and `config.json` are local secrets and must remain private.

The local defaults also enable the existing group daily report, moderation reporting, group-owner moderation commands and voice tools. The daily report targets the groups supplied to the installer and can send a report at midnight. Review these settings before allowing a live group. Library playback uses the user's own permitted audio files. Some audio processing requires a separate FFmpeg installation.

With cloud voice enabled for a group, a standalone “说句话” or “唱歌” wakes the assistant when the direct-question trigger is on. The chat agent decides whether to reply with voice. If it does, `qq_send_voice` takes the words in `text` (2–40 characters) and `performance` of `speak` or `sing`. For singing, supply a short original lyric. The bridge sends those words and performance instructions to OpenAI’s `gpt-realtime-2.1-mini`, wraps the returned mono 24 kHz PCM in a WAV, and sends it through SnowLuma. A successful `get_msg` readback containing a voice record sets `verified: true`.

Leave `socialV2.voice.ttsModel` unset for automatic selection. An explicit local model such as `fanchen-C` keeps local speech synthesis. Setting it to `gpt-realtime-2.1-mini` opts groups into cloud synthesis before changing the chat model. Private chats keep local synthesis, and library clips continue to work without calling OpenAI. Local synthesis requires the separately installed local TTS tool and voice assets.

The bridge uses the OpenAI key managed by the installed DSH credential service (`OPENAI_API_KEY` or the native OpenAI API-key record). A bridge launched with `OPENAI_API_KEY` can also use it. Keep keys out of bridge configuration. Cloud requests require OpenAI API credit. The bridge reserves one group voice allowance per attempt, including a `dryRun` audio preview. If OpenAI rejects the request for lack of credit before returning audio, the bridge releases that allowance so a new request can run after a top-up. The caller receives the provider's error code when available. Partial audio is discarded. The bridge checks the active session and send permissions again before delivery.

Restart DSH after installation. Start QQ and SnowLuma according to their own instructions, then use `tools/start-and-selfcheck.ps1` to start/check the bridge and open its consoles. Use `tools/full-chain-check.ps1` for diagnosis. The provided default group policy is diving, ordinary-message recommendation probability 0.01, with the 普瑞赛斯 role. Empty private and group access lists do not grant access. Ask an agent to follow AGENTS.md when setting this up.

The scheduler pauses AI Monday–Thursday, allows Friday 16:00–22:00 and weekends or listed holidays 10:00–22:00, using China Standard Time. The included holiday list covers the published 2026 dates only; update it when subsequent years' official dates are available. It does not keep a sleeping computer awake. The watchdog and scheduler are Windows tasks; their names start with `QQDSH-`.

The installer binds the bridge to the selected `-BotQQ`. The bridge checks the logged-in QQ identity on both the OneBot WebSocket and HTTP API and fails closed if either account differs or cannot be verified. Per-account token discovery is restricted to that selected QQ, so it cannot silently switch to another local SnowLuma account.

The included `-NoTasks -SkipDshInstall` options allow an isolated fixture installation, but do not constitute a complete live setup. Testing and status checks do not send QQ messages; scripts explicitly named `send-*` or a console test-send action do send messages and require the user's authorization.

## Current verification

This initial release has been exercised in isolated directories on Windows with a separate DSH home: npm installation, real DSH plugin installation and configuration expansion, the three MCP stdio handshakes, and a paused bridge connected to a real DSH instance on isolated ports. The bridge was checked against both a simulated OneBot server and the existing logged-in SnowLuma gateway, with empty allowlists and no QQ messages sent. Scheduled-task registration was checked with temporary names and schedule boundaries were evaluated with simulated times. It has not yet been verified on a clean Windows machine with a separately installed, logged-in SnowLuma/QQ account and live model traffic. Check the full chain in your own environment before relying on unattended operation.
