import assert from 'node:assert/strict';
import test from 'node:test';
import { bridgeHarness } from './audit-bridge-harness.mjs';

test('an aborted DSH turn does not send a QQ stop notice or count as an inactive wake', async () => {
  const h = await bridgeHarness();
  try {
    h.setMode('reserved2');
    const sessionId = await h.ensureSession('group:456');
    const state = h.getSocialV2State('group:456');
    h.appendSocialV2Message('group:456', 'member', 'first', 'first', false, false, 'm1', [], '789', []);
    await h.sendWakePromptV2('group:456', 'question');
    assert.equal(h.calls.prompts.length, 1);
    h.appendSocialV2Message('group:456', 'member', 'follow-up', 'follow-up', false, false, 'm2', [], '789', []);
    state.pendingWakeReasons = [{ reason: 'atMention', seq: state.lastUnreadSeq }];
    state.wakeConfig.noActionCount = 0;
    let processed;
    const done = new Promise((resolve) => { processed = resolve; });
    h.api.events.mux = async function* () {
      yield { payload: { type: 'session/event', sessionId, event: { type: 'turn/start', data: { turn: 1 } } } };
      h.stopIntents.mark(sessionId, 1, 'directed-wake');
      yield { payload: { type: 'session/event', sessionId, event: { type: 'turn/end', data: { turn: 1, reason: { kind: 'aborted' } } } } };
      processed();
      await new Promise(() => {});
    };
    void h.pumpMux();
    await Promise.race([done, new Promise((_, reject) => setTimeout(() => reject(new Error('event processing timeout')), 2000))]);
    assert.equal(h.calls.sent.length, 0);
    assert.equal(state.wakeConfig.noActionCount, 0);
    await new Promise((resolve) => setTimeout(resolve, 1200));
    assert.equal(h.calls.prompts.length, 2, 'pending directed wake must still be delivered');
  } finally { await h.close(); }
});

test('a newer unread message does not revive an acknowledged queued question', async () => {
  const h = await bridgeHarness();
  try {
    const key = 'group:456';
    h.setMode('reserved2');
    const sessionId = await h.ensureSession(key);
    const state = h.getSocialV2State(key);
    h.appendSocialV2Message(key, 'member', 'acknowledged question', 'acknowledged question', false, false, 'm1', [], '789', []);
    const acknowledged = state.unread.shift();
    state.lastReadThroughSeq = acknowledged.seq;
    h.appendSocialV2Message(key, 'member', 'unrelated later message', 'unrelated later message', false, false, 'm2', [], '789', []);
    state.pendingWakeReasons = [{ reason: 'question', seq: acknowledged.seq }];
    let processed;
    const done = new Promise((resolve) => { processed = resolve; });
    h.api.events.mux = async function* () {
      yield { payload: { type: 'session/event', sessionId, event: { type: 'turn/start', data: { turn: 1 } } } };
      yield { payload: { type: 'session/event', sessionId, event: { type: 'turn/end', data: { turn: 1, reason: { kind: 'completed' } } } } };
      processed();
      await new Promise(() => {});
    };
    void h.pumpMux();
    await done;
    assert.equal(state.pendingWakeTimer ?? null, null);
    assert.equal(state.pendingWakeReasons.length, 0);
    assert.equal(state.unread.length, 1);
    assert.equal(h.calls.prompts.length, 0);
  } finally { await h.close(); }
});

test('busy recovery releases an outstanding prompt and dispatches the queued mention in a fresh session', async () => {
  const h = await bridgeHarness();
  try {
    const key = 'group:456';
    h.setMode('reserved2');
    const oldSession = await h.ensureSession(key);
    const state = h.getSocialV2State(key);
    const oldToken = state.agentToken;
    const prompt = h.api.sessions.prompt;
    let rejectOld;
    let notifyOld;
    const oldStarted = new Promise(resolve => { notifyOld = resolve; });
    h.api.sessions.prompt = (params) => {
      if (params.sessionId !== oldSession) return prompt(params);
      notifyOld();
      return new Promise((_, reject) => { rejectOld = reject; });
    };
    const oldDelivery = h.deliverPrompt(key, 'outstanding fixture prompt');
    await oldStarted;
    assert.equal(h.promptQueues.get(key).running, true);
    h.appendSocialV2Message(key, 'member', 'new mention', 'new mention', false, false, 'm2', [], '789', []);
    state.pendingWakeReasons = [{ reason: 'atMention', seq: state.lastUnreadSeq }];
    h.busySinceV2.set(key, Date.now() - 6 * 60_000);

    const [report] = h.stuckBusySweepV2({ dryRun: true, onlyKey: key });
    assert.equal(report.mode, 'busy-forced');
    assert.equal(h.state.sessions[key], oldSession);
    assert.equal(state.pendingWakeReasons.length, 1);

    const [recovery] = h.stuckBusySweepV2({ onlyKey: key });
    assert.equal(recovery.wokeWith, 'atMention');
    assert.equal(h.promptQueues.has(key), false);
    assert.notEqual(state.agentToken, oldToken);
    assert.equal(state.unread.length, 1);
    assert.deepEqual(h.calls.cancelled, [oldSession]);

    await new Promise(resolve => setTimeout(resolve, 400));
    assert.notEqual(h.state.sessions[key], oldSession);
    assert.equal(h.calls.prompts.length, 1);
    assert.match(h.calls.prompts[0].content[0].text, /new mention/);
    rejectOld(new Error('old HTTP request failed late'));
    assert.equal((await oldDelivery).skipped, true);
    assert.equal(h.calls.sent.length, 0);
  } finally { await h.close(); }
});

test('an explicitly attributed user stop reaches only the fixture QQ transport', async () => {
  const h = await bridgeHarness();
  try {
    h.setMode('reserved2');
    const sessionId = await h.ensureSession('group:456');
    let processed;
    const done = new Promise((resolve) => { processed = resolve; });
    h.api.events.mux = async function* () {
      yield { payload: { type: 'session/event', sessionId, event: { type: 'turn/start', data: { turn: 2 } } } };
      h.stopIntents.mark(sessionId, 2, 'user-stop');
      yield { payload: { type: 'session/event', sessionId, event: { type: 'turn/end', data: { turn: 2, reason: { kind: 'aborted' } } } } };
      processed();
      await new Promise(() => {});
    };
    void h.pumpMux();
    await Promise.race([done, new Promise((_, reject) => setTimeout(() => reject(new Error('event processing timeout')), 2000))]);
    assert.equal(h.calls.sent.length, 1);
    assert.equal(h.calls.sent[0].text, '⏹️ 已停止');
  } finally { await h.close(); }
});
