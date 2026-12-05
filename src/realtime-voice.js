import { createRequire } from 'node:module';
import { pathToFileURL } from 'node:url';
import WebSocket from 'ws';

export const REALTIME_VOICE_MODEL = 'gpt-realtime-2.1-mini';
const rate = 24000;
const headerBytes = 44;

export function voiceModelFor(key, chatModel, configured) {
  const model = String(configured ?? '').trim();
  if (key.startsWith('group:') && (model === REALTIME_VOICE_MODEL ||
      (!model && /^(?:.*[/:])?(?:gpt|chatgpt)-/i.test(chatModel)))) return REALTIME_VOICE_MODEL;
  return model && model !== REALTIME_VOICE_MODEL && /^[\w.-]+$/.test(model) ? model : 'fanchen-C';
}

// Load the same credential service as the installed harness, only when generating audio.
export async function resolveVoiceApiKey(install) {
  if (install?.dshBin) {
    let ctx;
    try {
      const req = createRequire(install.dshBin);
      const { Context } = await import(pathToFileURL(req.resolve('@deepseek-ai/cordis')));
      const { LocalCredentialProvider } = await import(pathToFileURL(req.resolve('@deepseek-ai/dsh-credentials-local')));
      ctx = new Context();
      await ctx.plugin(LocalCredentialProvider, { dshHome: install.dshHome, watch: false });
      const credentials = ctx.get('credentials');
      const ref = await credentials.resolve('OPENAI_API_KEY');
      if (ref?.value) return ref.value;
      const record = await credentials.readRecord('llm-pi-ai/openai');
      if (record?.kind === 'api-key' && (record.key || record.env?.OPENAI_API_KEY)) {
        return record.key || record.env.OPENAI_API_KEY;
      }
    } catch {
      if (!process.env.OPENAI_API_KEY) throw new Error('无法加载 DSH 的 OpenAI 凭据服务，请检查桥接安装配置和 DSH 版本');
    } finally {
      if (ctx) await ctx.fiber.dispose();
    }
  }
  if (process.env.OPENAI_API_KEY) return process.env.OPENAI_API_KEY;
  throw new Error('未配置 OpenAI 语音凭据，请在 DSH 中设置 OPENAI_API_KEY');
}

function pcmWav(chunks, size) {
  const header = Buffer.alloc(headerBytes);
  header.write('RIFF');
  header.writeUInt32LE(36 + size, 4);
  header.write('WAVEfmt ', 8);
  header.writeUInt32LE(16, 16);
  header.writeUInt16LE(1, 20); // PCM
  header.writeUInt16LE(1, 22); // mono
  header.writeUInt32LE(rate, 24);
  header.writeUInt32LE(rate * 2, 28);
  header.writeUInt16LE(2, 32);
  header.writeUInt16LE(16, 34);
  header.write('data', 36);
  header.writeUInt32LE(size, 40);
  return Buffer.concat([header, ...chunks], headerBytes + size);
}

export function renderRealtimeVoice(text, performance, apiKey, { maxBytes, maxSeconds }, Socket = WebSocket) {
  const limit = Math.min(maxBytes - headerBytes, Math.floor(Math.min(maxSeconds, 60) * rate * 2));
  if (!(limit >= 2)) throw new Error('语音文件大小或时长上限过低');
  const instructions = (performance === 'sing'
    ? 'Sing the supplied lyrics unaccompanied to a short original melody. Use distinct pitches and rhythm.'
    : 'Speak the supplied line naturally, in a conversational voice.')
    + ' Perform only the supplied words, in their original language. No preamble, commentary or additional lines.';
  return new Promise((resolve, reject) => {
    const socket = new Socket(`wss://api.openai.com/v1/realtime?model=${REALTIME_VOICE_MODEL}`, {
      headers: { Authorization: `Bearer ${apiKey}` },
      maxPayload: 4 * 1024 * 1024,
      perMessageDeflate: false,
    });
    const chunks = [];
    let size = 0;
    let requested = false;
    let settled = false;
    const timer = setTimeout(() => finish('OpenAI 语音生成超时'), 60000);
    function finish(error) {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      if (error) {
        socket.terminate();
        reject(error instanceof Error ? error : new Error(error));
      } else {
        socket.close();
        resolve(pcmWav(chunks, size));
      }
    }
    socket.on('error', (error) => {
      const status = /^Unexpected server response: (\d{3})$/.exec(error.message)?.[1];
      finish(status ? `OpenAI 语音连接失败（HTTP ${status}）` : '无法连接 OpenAI 语音服务');
    });
    socket.on('close', () => finish('OpenAI 语音连接在生成完成前关闭'));
    socket.on('message', (data) => {
      if (settled) return;
      let event;
      try { event = JSON.parse(data.toString()); } catch { finish('OpenAI 语音事件格式无效'); return; }
      if (typeof event?.type !== 'string') { finish('OpenAI 语音事件缺少类型'); return; }
      if (event.type === 'session.created' && !requested) {
        requested = true;
        socket.send(JSON.stringify({ type: 'response.create', response: {
          conversation: 'none', output_modalities: ['audio'], instructions,
          input: [{ type: 'message', role: 'user', content: [{ type: 'input_text', text }] }],
          audio: { output: { format: { type: 'audio/pcm', rate }, voice: 'marin' } },
          max_output_tokens: 1024,
        } }));
      } else if (event.type === 'response.output_audio.delta' && requested) {
        if (typeof event.delta !== 'string' || !event.delta.length || event.delta.length % 4 ||
            event.delta.length > Math.ceil((limit - size) / 3) * 4 || !/^[A-Za-z0-9+/]+={0,2}$/.test(event.delta)) {
          finish('OpenAI 语音数据无效或超过时长、大小上限'); return;
        }
        const chunk = Buffer.from(event.delta, 'base64');
        size += chunk.length;
        if (size > limit) { finish('OpenAI 语音超过时长、大小上限'); return; }
        chunks.push(chunk);
      } else if (event.type === 'error' || (event.type === 'response.done' && event.response?.status === 'failed')) {
        const reported = event.error?.code ?? event.response?.status_details?.error?.code;
        const code = typeof reported === 'string' && /^[a-z_]{1,60}$/.test(reported) ? reported : undefined;
        const failure = new Error('OpenAI 语音请求失败' + (code ? `（${code}）` : ''));
        finish(Object.assign(failure, { code, audioBytes: size }));
      } else if (event.type === 'response.done') {
        if (!requested || event.response?.status !== 'completed' || !size || size % 2) {
          finish('OpenAI 未返回完整语音'); return;
        }
        finish();
      }
    });
  });
}
