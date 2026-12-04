import assert from 'node:assert/strict';
import { EventEmitter, once } from 'node:events';
import fs from 'node:fs';
import test from 'node:test';
import { bridgeHarness } from './audit-bridge-harness.mjs';
import { REALTIME_VOICE_MODEL, renderRealtimeVoice, voiceModelFor } from '../src/realtime-voice.js';

const limits = { maxBytes: 100000, maxSeconds: 2 };
const line = '春风轻轻敲窗';
const pcm = Buffer.alloc(48000, 12); // One second of mono 24 kHz PCM16.
const delta = (data) => ({ type: 'response.output_audio.delta', delta: data.toString('base64') });
const done = (status = 'completed') => ({ type: 'response.done', response: { status } });
const failed = (code) => ({ type: 'response.done', response: { status: 'failed', status_details: { error: { code } } } });

function socketFixture(onRequest) {
  return class extends EventEmitter {
    constructor(url, options) {
      super();
      assert.equal(url, 'wss://api.openai.com/v1/realtime?model=' + REALTIME_VOICE_MODEL);
      assert.equal(options.headers.Authorization, 'Bearer fixture');
      queueMicrotask(() => this.event({ type: 'session.created' }));
    }
    event(value) { this.emit('message', Buffer.from(JSON.stringify(value))); }
    send(payload) { onRequest(JSON.parse(payload), this); }
    close() {}
    terminate() {}
  };
}

test('group routing follows the chat model and local overrides', () => {
  assert.equal(voiceModelFor('group:456', 'openai/gpt-fixture'), REALTIME_VOICE_MODEL);
  assert.equal(voiceModelFor('group:456', 'deepseek-flash', REALTIME_VOICE_MODEL), REALTIME_VOICE_MODEL);
  assert.equal(voiceModelFor('group:456', 'gpt-fixture', 'local-voice'), 'local-voice');
  assert.equal(voiceModelFor('group:456', 'deepseek-flash'), 'fanchen-C');
  assert.equal(voiceModelFor('private:123', 'gpt-fixture', REALTIME_VOICE_MODEL), 'fanchen-C');
});

test('incomplete, malformed, oversized, empty and interrupted audio rejects the whole clip', async () => {
  for (const events of [
    [delta(pcm), done('incomplete')], [delta(pcm.subarray(0, 3)), done()], [done()], [null],
    [delta(Buffer.alloc(96002)), done()], [{ type: 'response.output_audio.delta', delta: '!!!!' }],
    [delta(pcm), { type: 'error', error: { code: 'credit_balance_exhausted' } }],
  ]) {
    const Socket = socketFixture((_, ws) => events.forEach(e => ws.event(e)));
    await assert.rejects(renderRealtimeVoice(line, 'speak', 'fixture', limits, Socket), /OpenAI/);
  }
  const Socket = socketFixture((_, ws) => { ws.event(delta(pcm)); ws.emit('close'); });
  await assert.rejects(renderRealtimeVoice(line, 'speak', 'fixture', limits, Socket), /关闭/);
});

test('voice tool route sends one WAV, verifies its record, and rechecks permission after generation', async (t) => {
  const key = 'group:456';
  const generated = [];
  const files = [];
  const readbacks = [];
  let changeDuringGeneration;
  let shouldFail = false;
  let billingDenial;
  let lookups = 0;
  const Socket = socketFixture((request, ws) => {
    assert.equal(request.type, 'response.create');
    assert.equal(request.response.input[0].content[0].text, line);
    assert.deepEqual(request.response.output_modalities, ['audio']);
    assert.deepEqual(request.response.audio.output.format, { type: 'audio/pcm', rate: 24000 });
    if (billingDenial) { ws.event(billingDenial); return; }
    generated.push(request.response.instructions);
    ws.event(delta(pcm.subarray(0, 18000)));
    ws.event(delta(pcm.subarray(18000)));
    changeDuringGeneration?.();
    ws.event(shouldFail ? failed('credit_balance_exhausted') : done());
  });
  const h = await bridgeHarness({
    config: { dsh: { model: 'gpt-fixture' }, socialV2: { tools: { sendVoice: true }, voice: { enabled: true, maxPerMinute: 10, maxPerHour: 10 } } },
    globals: {
      resolveVoiceApiKey: async () => { lookups++; return 'fixture'; },
      renderRealtimeVoice: (...args) => renderRealtimeVoice(...args, Socket),
      fetch: async (url, init) => {
        const body = JSON.parse(init.body);
        let data;
        if (url.endsWith('/send_group_msg')) {
          assert.equal(body.group_id, 456);
          assert.equal(body.message.length, 1);
          assert.equal(body.message[0].type, 'record');
          const file = body.message[0].data.file;
          const wav = fs.readFileSync(file);
          assert.equal(wav.toString('ascii', 0, 4), 'RIFF');
          assert.equal(wav.toString('ascii', 8, 16), 'WAVEfmt ');
          assert.equal(wav.readUInt16LE(20), 1);
          assert.equal(wav.readUInt16LE(22), 1);
          assert.equal(wav.readUInt32LE(24), 24000);
          assert.equal(wav.readUInt16LE(34), 16);
          assert.equal(wav.readUInt32LE(40), pcm.length);
          assert.deepEqual(wav.subarray(44), pcm);
          files.push(file);
          data = { message_id: files.length };
        } else {
          assert.ok(url.endsWith('/get_msg'));
          assert.equal(body.message_id, files.length);
          readbacks.push(body.message_id);
          data = { message: [{ type: 'record', data: { duration: 1 } }] };
        }
        return { ok: true, json: async () => ({ status: 'ok', retcode: 0, data }) };
      },
    },
  });
  h.setMode('reserved2');
  const st = h.getSocialV2State(key);
  st.wakeConfig.triggers = { question: true, probability: 0 };
  const command = { type: 'text', data: { text: '唱歌' } };
  const wake = (...message) => h.evaluateWakeTriggerV2(key, st, { self_id: 42, message }, 'group', '唱歌', '唱歌', false);
  assert.equal(wake(command), 'voiceRequest');
  assert.equal(wake({ type: 'at', data: { qq: '789' } }, command), null);
  assert.equal(wake({ type: 'reply', data: { id: '123' } }, command), null);
  h.cfg.dsh.model = 'deepseek-flash';
  assert.equal(wake(command), null);
  h.cfg.socialV2.voice.ttsModel = REALTIME_VOICE_MODEL;
  assert.equal(wake(command), 'voiceRequest');
  h.cfg.socialV2.tools.sendVoice = false;
  assert.equal(wake(command), null);
  h.cfg.socialV2.tools.sendVoice = true;
  const server = h.startConsoleServer();
  t.after(async () => { await new Promise(resolve => server.close(resolve)); await h.close(); });
  if (!server.listening) await once(server, 'listening');
  const post = async (extra = {}, token = st.agentToken, asAgent = true) => {
    const response = await fetch(`http://127.0.0.1:${server.address().port}/api/socialV2/send-voice`, {
      method: 'POST',
      headers: { 'content-type': 'application/json', 'x-console-token': 'fixture-console-token',
        ...(asAgent ? { 'x-agent-call': '1', 'x-agent-token': token } : {}) },
      body: JSON.stringify({ key, token, text: line, ...extra }),
    });
    return response.json();
  };
  const spoken = await post();
  assert.equal(spoken.verified, true, spoken.error);
  const sung = await post({ performance: 'sing' });
  assert.equal(sung.verified, true, sung.error);
  assert.match(generated[0], /^Speak/);
  assert.match(generated[1], /^Sing/);
  assert.equal(sung.model, REALTIME_VOICE_MODEL);
  assert.equal(files.length, 2);
  assert.deepEqual(readbacks, [1, 2]);
  assert.ok(files.every(file => !fs.existsSync(file)));

  assert.equal((await post({ dryRun: true })).dryRun, true);
  assert.equal((await post({}, 'wrong-token')).ok, false);
  assert.equal((await post({ text: 'OPENAI_API_KEY=fixture-credential' })).ok, false);
  assert.equal((await post({ performance: 'dance' })).ok, false);
  assert.equal(lookups, 3);
  shouldFail = true;
  assert.equal((await post()).ok, false);
  shouldFail = false;
  changeDuringGeneration = () => { h.socialV2.paused = true; };
  assert.equal((await post()).ok, false);
  assert.equal((await post({}, st.agentToken, false)).ok, false);
  assert.equal(lookups, 5);
  h.socialV2.paused = false;
  changeDuringGeneration = () => { st.agentToken = 'rotated-fixture'; };
  assert.equal((await post()).ok, false);
  h.cfg.socialV2.voice.maxPerMinute = 1;
  assert.equal((await post()).ok, false);
  assert.equal(lookups, 6);
  assert.equal(files.length, 2);
  assert.equal(readbacks.length, 2);

  // Only one allowance remains. Two simultaneous calls can generate at most one more clip.
  changeDuringGeneration = undefined;
  h.cfg.socialV2.voice.maxPerMinute = 7;
  const pair = await Promise.all([post(), post()]);
  assert.equal(pair.filter(result => result.verified).length, 1);
  assert.equal(generated.length, 7);
  assert.equal(files.length, 3);

  // One local slot remains; a billing refusal before audio must leave it available after top-up.
  h.cfg.socialV2.voice.maxPerMinute = 8;
  for (const event of [
    { type: 'error', error: { code: 'credit_balance_exhausted' } },
    failed('insufficient_quota'),
  ]) {
    billingDenial = event;
    const denied = await post();
    assert.equal(denied.ok, false);
    assert.ok(denied.error.includes(event.error?.code ?? event.response.status_details.error.code), denied.error);
    assert.equal(files.length, 3);
  }
  billingDenial = undefined;
  assert.equal((await post()).verified, true);
  assert.equal((await post()).ok, false);
  assert.deepEqual(readbacks, [1, 2, 3, 4]);
});
