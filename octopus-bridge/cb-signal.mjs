#!/usr/bin/env node
/**
 * cb-signal —— CodeBuddy 版的 octopus-signal
 *
 * 逐字段复刻 Octopus.SignalForwarder 的语义（Octopus-1.0.3026/src/Octopus.SignalForwarder）：
 *   - 从 stdin 读 agent 交给它的 JSON（最多 8MB，超时 2 秒）
 *   - 包成 { v, token, item, agent, channel, account, link?, ts, payload } 的字符串载荷信封
 *   - 一条连接只发一个 JSON，150ms 内发不出去就放弃，绝不拖住 agent
 *   - 同一 (item, channel, payload) 在 --min-interval 内不重发
 *   - 输出仍按 hook 期望返回（--reply），保证不改变 CodeBuddy 的权限语义
 *
 * 用法：
 *   node cb-signal.mjs hook     --agent codebuddy --channel tool-pre [--reply <text>] [--min-interval 0]
 *   node cb-signal.mjs notify   --agent codebuddy --channel stop   <payload-json>
 *   node cb-signal.mjs statusline --agent codebuddy --channel status
 *
 * 端点/令牌来源（与 Octopus 启动 agent 时注入的环境变量一致）：
 *   OCTOPUS_SIGNAL_ENDPOINT   Windows: \\.\pipe\octopus-signal-xxxx ; unix: /path/hub.sock
 *   OCTOPUS_SIGNAL_TOKEN
 *   OCTOPUS_ITEM_ID
 *   OCTOPUS_SIGNAL_ACCOUNT_VAR
 *   OCTOPUS_SIGNAL_LINK_ID
 *
 * 独立运行（没有 Octopus 启动我们）时的回退：CB_SIGNAL_STATE 指向 state.json，默认
 *   ~/.octopus-signal/state.json 。这是唯一与本家实现不同的地方，仅为了让 standalone hub 可用。
 */

import fs from 'node:fs';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';

const VERSION = 1;
const MAX_PAYLOAD_BYTES = 8 * 1024 * 1024;
const READ_TIMEOUT_MS = 2000;
const SEND_TIMEOUT_MS = 150;

const STATE_FILE = process.env.CB_SIGNAL_STATE || path.join(os.homedir(), '.octopus-signal', 'state.json');

/* ------------------------------------------------------------------ */
/* 参数解析：与 ForwarderOptions.Parse 同形状                          */
/* ------------------------------------------------------------------ */

function parseArgs(argv) {
  const mode = argv[0];
  if (!['hook', 'notify', 'statusline'].includes(mode)) return null;

  let agent = '';
  let channel = '';
  let minInterval = 0;
  let reply = null;
  let argumentPayload = null;

  for (let i = 1; i < argv.length; i++) {
    const value = i + 1 < argv.length ? argv[i + 1] : null;

    switch (argv[i]) {
      case '--agent':
        if (value === null) return null;
        agent = value;
        i++;
        break;
      case '--channel':
        if (value === null) return null;
        channel = value;
        i++;
        break;
      case '--min-interval':
        if (value === null || !/^\d+$/.test(value)) return null;
        minInterval = Number(value);
        i++;
        break;
      case '--reply':
        if (value === null) return null;
        reply = value;
        i++;
        break;
      default:
        // Codex 这类会把 JSON 追加在我们参数后面
        argumentPayload = argv[i];
        break;
    }
  }

  if (!agent || !channel) return null;
  return { mode, agent, channel, minInterval, reply, argumentPayload };
}

/* ------------------------------------------------------------------ */
/* 状态文件 / 环境                                                     */
/* ------------------------------------------------------------------ */

function readState() {
  try {
    return JSON.parse(fs.readFileSync(STATE_FILE, 'utf8'));
  } catch {
    return {};
  }
}

function resolveChannel(options, state) {
  return {
    endpoint: process.env.OCTOPUS_SIGNAL_ENDPOINT || state.endpoint || '',
    token: process.env.OCTOPUS_SIGNAL_TOKEN || state.token || '',
    item: process.env.OCTOPUS_ITEM_ID || state.item || '',
    link: process.env.OCTOPUS_SIGNAL_LINK_ID || state.link || '',
    account: accountValue()
  };
}

function accountValue() {
  const name = process.env.OCTOPUS_SIGNAL_ACCOUNT_VAR;
  return name ? (process.env[name] ?? '') : '';
}

/* ------------------------------------------------------------------ */
/* 读 stdin                                                            */
/* ------------------------------------------------------------------ */

function readStdin() {
  return new Promise((resolve) => {
    let done = false;
    const finish = (text) => {
      if (done) return;
      done = true;
      resolve(text);
    };

    const timer = setTimeout(() => finish(''), READ_TIMEOUT_MS);
    const chunks = [];
    let total = 0;

    process.stdin.on('data', (chunk) => {
      total += chunk.length;
      if (total > MAX_PAYLOAD_BYTES) {
        clearTimeout(timer);
        finish('');
        return;
      }
      chunks.push(chunk);
    });

    process.stdin.on('end', () => {
      clearTimeout(timer);
      finish(Buffer.concat(chunks).toString('utf8'));
    });

    process.stdin.on('error', () => {
      clearTimeout(timer);
      finish('');
    });
  });
}

/* ------------------------------------------------------------------ */
/* 发送：一条连接一个信封，超时就放弃                                  */
/* ------------------------------------------------------------------ */

function send(endpoint, envelope) {
  return new Promise((resolve) => {
    let settled = false;
    const finish = (ok) => {
      if (settled) return;
      settled = true;
      resolve(ok);
    };

    let socket;
    try {
      socket = net.createConnection({ path: endpoint });
    } catch {
      finish(false);
      return;
    }

    socket.setTimeout(SEND_TIMEOUT_MS, () => {
      socket.destroy();
      finish(false);
    });

    socket.on('connect', () => {
      socket.end(envelope, () => finish(true));
    });

    socket.on('error', () => finish(false));
    socket.on('close', () => finish(false));
  });
}

/* ------------------------------------------------------------------ */
/* 节流：同 item/channel/payload 在窗口内只发一次                       */
/* ------------------------------------------------------------------ */

const lastSent = new Map();

function shouldSend(item, channel, payload, minIntervalMs, now) {
  if (minIntervalMs <= 0) return true;

  const key = item + '\u0000' + channel;
  const previous = lastSent.get(key);

  if (previous && previous.payload === payload && now - previous.at < minIntervalMs) {
    return false;
  }

  lastSent.set(key, { payload, at: now });
  return true;
}

function pruneThrottle(now) {
  // 只在一张表里记同一条消息的时间，进程是短命的，这里只防同一进程反复调用。
  for (const [key, value] of lastSent) {
    if (now - value.at > 60_000) lastSent.delete(key);
  }
}

/* ------------------------------------------------------------------ */
/* 主流程                                                              */
/* ------------------------------------------------------------------ */

async function main() {
  const options = parseArgs(process.argv.slice(2));
  if (!options) return 0;

  const state = readState();
  const { endpoint, token, item, link, account } = resolveChannel(options, state);

  const payload = options.mode === 'notify'
    ? (options.argumentPayload ?? '')
    : await readStdin();

  const hasSomethingToSay = payload.length > 0 || options.mode === 'hook';

  if (endpoint && hasSomethingToSay) {
    const now = Date.now();
    pruneThrottle(now);

    if (shouldSend(item, options.channel, payload, options.minInterval, now)) {
      const envelope = JSON.stringify({
        v: VERSION,
        token,
        item,
        agent: options.agent,
        channel: options.channel,
        account,
        ...(link ? { link } : {}),
        ts: now,
        payload
      });

      await send(endpoint, envelope);
    }
  }

  // hook 的返回值原样吐回去；statusline 没有用户自定义命令时什么都不打印。
  if (options.mode === 'hook' && options.reply !== null) {
    process.stdout.write(options.reply);
  }

  return 0;
}

main()
  .then((code) => process.exit(code))
  .catch(() => process.exit(0));
