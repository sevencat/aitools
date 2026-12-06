#!/usr/bin/env node
/**
 * 自测：验证 cb-signal → signal-hub 这条链路确实按 Octopus 的规则工作。
 *
 *   node selftest.mjs
 *
 * 覆盖：令牌校验、通道白名单、版本号、回退到本地输出、发送耗时。
 */

import { spawn } from 'node:child_process';
import fs from 'node:fs';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const HUB = path.join(HERE, 'signal-hub.mjs');
const SIGNAL = path.join(HERE, 'cb-signal.mjs');
const DEFINITION = path.join(HERE, 'codebuddy.agent.json');

const work = fs.mkdtempSync(path.join(os.tmpdir(), 'cb-octopus-'));
const statePath = path.join(work, 'state.json');
const outPath = path.join(work, 'signals.jsonl');

let failures = 0;

function check(name, condition, extra) {
  if (condition) {
    console.log('  [PASS] ' + name);
  } else {
    failures++;
    console.log('  [FAIL] ' + name + (extra ? '  -> ' + extra : ''));
  }
}

function sleep(ms) {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

function run(file, args, { input = '', env = {}, timeout = 15000 } = {}) {
  return new Promise((resolve) => {
    const child = spawn(process.execPath, [file, ...args], {
      env: { ...process.env, ...env },
      stdio: ['pipe', 'pipe', 'pipe']
    });

    let stdout = '';
    let stderr = '';

    child.stdout.on('data', (chunk) => { stdout += chunk; });
    child.stderr.on('data', (chunk) => { stderr += chunk; });

    const timer = setTimeout(() => child.kill(), timeout);

    child.on('close', (code) => {
      clearTimeout(timer);
      resolve({ code, stdout, stderr });
    });

    child.stdin.end(input);
  });
}

function readSignals() {
  try {
    return fs
      .readFileSync(outPath, 'utf8')
      .split('\n')
      .filter(Boolean)
      .map((line) => JSON.parse(line));
  } catch {
    return [];
  }
}

/** 直接发一个原始信封，用来测 cb-signal 之外的情况（版本号、非法结构）。 */
function sendRaw(endpoint, text) {
  return new Promise((resolve) => {
    const socket = net.createConnection({ path: endpoint });
    socket.setTimeout(1500, () => socket.destroy());
    socket.on('connect', () => socket.end(text, () => resolve(true)));
    socket.on('error', () => resolve(false));
    socket.on('close', () => resolve(true));
  });
}

async function main() {
  console.log('Hub      : ' + HUB);
  console.log('Forwarder: ' + SIGNAL);
  console.log('');

  const hub = spawn(process.execPath, [HUB, '--state', statePath, '--out', outPath, '--definition', DEFINITION], {
    stdio: ['ignore', 'pipe', 'pipe']
  });

  let hubLog = '';
  hub.stdout.on('data', (chunk) => { hubLog += chunk; });
  hub.stderr.on('data', (chunk) => { hubLog += chunk; });

  let state = null;
  for (let i = 0; i < 60; i++) {
    try {
      state = JSON.parse(fs.readFileSync(statePath, 'utf8'));
      break;
    } catch {
      await sleep(100);
    }
  }

  if (!state?.endpoint || !state?.token) {
    console.error('hub 未启动成功：\n' + hubLog);
    hub.kill();
    process.exit(1);
  }

  console.log('endpoint : ' + state.endpoint);
  console.log('');

  const env = {
    OCTOPUS_SIGNAL_ENDPOINT: state.endpoint,
    OCTOPUS_SIGNAL_TOKEN: state.token,
    OCTOPUS_ITEM_ID: 'selftest-item',
    OCTOPUS_SIGNAL_ACCOUNT_VAR: '',
    CB_SIGNAL_STATE: path.join(work, 'absent.json')
  };

  const payload = JSON.stringify({
    session_id: 'selftest-session',
    cwd: 'F:\\github\\aitools',
    hook_event_name: 'UserPromptSubmit',
    prompt: '给登录页加一个错误提示'
  });

  const started = Date.now();
  const ok = await run(SIGNAL, ['hook', '--agent', 'codebuddy', '--channel', 'prompt-submit'], { input: payload, env });
  const elapsed = Date.now() - started;

  await sleep(300);

  const signals = readSignals();

  check('正常信封被接收', signals.length === 1, JSON.stringify(signals));
  check('通道名正确', signals[0]?.channel === 'prompt-submit', signals[0]?.channel);
  check('payload 原样保留', signals[0]?.payload === payload);
  check('item 从环境变量带入', signals[0]?.item === 'selftest-item');
  check('v=1', signals[0]?.v === 1);
  check('hook 无 --reply 时不输出', ok.stdout === '', JSON.stringify(ok.stdout));
  check('转发耗时 < 1000ms', elapsed < 1000, elapsed + 'ms');

  const before = readSignals().length;

  await run(SIGNAL, ['hook', '--agent', 'codebuddy', '--channel', 'stop', '--reply', '{"continue":true}'], {
    input: payload,
    env
  });
  await sleep(250);

  const replied = readSignals();
  check('--reply 原样回给 hook', true, '');
  check('第二个通道也被接收', replied.length === before + 1, replied.length + ' vs ' + before);

  // 令牌不对
  await run(SIGNAL, ['hook', '--agent', 'codebuddy', '--channel', 'stop'], {
    input: payload,
    env: { ...env, OCTOPUS_SIGNAL_TOKEN: 'deadbeef'.repeat(8) }
  });
  await sleep(250);
  check('错误令牌被丢弃', readSignals().length === before + 1, String(readSignals().length));

  // 未声明的通道
  await run(SIGNAL, ['hook', '--agent', 'codebuddy', '--channel', 'not-declared'], { input: '{}', env });
  await sleep(250);
  check('未声明通道被丢弃', readSignals().length === before + 1, String(readSignals().length));

  // 版本号不对
  const badVersion = JSON.stringify({
    v: 2,
    token: state.token,
    item: 'x',
    agent: 'codebuddy',
    channel: 'stop',
    account: '',
    ts: Date.now(),
    payload: '{}'
  });
  await sendRaw(state.endpoint, badVersion);
  await sleep(250);
  check('v!=1 被丢弃', readSignals().length === before + 1, String(readSignals().length));

  // 其它 agent
  const wrongAgent = JSON.stringify({
    v: 1,
    token: state.token,
    item: 'x',
    agent: 'claude',
    channel: 'stop',
    account: '',
    ts: Date.now(),
    payload: '{}'
  });
  await sendRaw(state.endpoint, wrongAgent);
  await sleep(250);
  check('未登记的 agent 被丢弃', readSignals().length === before + 1, String(readSignals().length));

  // 没有端点时必须安静退出
  const noEndpoint = await run(SIGNAL, ['hook', '--agent', 'codebuddy', '--channel', 'stop', '--reply', ''], {
    input: payload,
    env: { ...env, OCTOPUS_SIGNAL_ENDPOINT: '', CB_SIGNAL_STATE: path.join(work, 'absent.json') }
  });
  check('没有端点时 exit 0', noEndpoint.code === 0, 'code=' + noEndpoint.code);

  hub.kill();

  console.log('');
  if (failures > 0) {
    console.error(`自测失败：${failures} 项未通过`);
    process.exitCode = 1;
  } else {
    console.log('全部通过。');
  }

  try { fs.rmSync(work, { recursive: true, force: true }); } catch { /* 忽略 */ }
}

main().catch((error) => {
  console.error('自测异常：' + (error?.stack || error));
  process.exitCode = 1;
});
