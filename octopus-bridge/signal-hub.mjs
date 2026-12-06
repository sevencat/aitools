#!/usr/bin/env node
/**
 * signal-hub —— 复刻 Octopus.Agents.Signals.SignalHub 的接收端
 *
 * 校验规则与 SignalHub.Accept 一致：
 *   - 一个连接只读一个 JSON（超时 5 秒、上限 8MB + 64KB）
 *   - v 必须为 1，token 必须与本次运行生成的令牌按固定时间比较相等
 *   - agent 必须在定义文件里，channel 必须是该 agent 声明过的通道
 * 不符合的一律丢弃（对应 SignalHub 的 _dropped 计数）。
 *
 * 额外提供两点便于独立验证（Octopus 里由 App 自己承担）：
 *   --out <file>     把通过校验的信封按 JSONL 追加落盘
 *   --forward <url>  用 Octopus 的帧格式（6 字节头 + JSON）转发到远端 WebSocket：
 *                    FrameType.Notification(0x03) / FrameFlags.Droppable(0x01) / channel 0，
 *                    payload = {"method":"signal/agent","params":<信封>}（与 RemoteConnection 的 Notification 同形状）
 *
 * 用法：
 *   node signal-hub.mjs [--state ~/.octopus-signal/state.json] [--out signals.jsonl]
 *                        [--forward ws://127.0.0.1:9000/octopus/v1] [--definition ./codebuddy.agent.json]
 */

import crypto from 'node:crypto';
import fs from 'node:fs';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';

const MAX_PAYLOAD_BYTES = 8 * 1024 * 1024;
const MAX_ENVELOPE_BYTES = MAX_PAYLOAD_BYTES + 64 * 1024;
const READ_TIMEOUT_MS = 5000;
const MAX_CONNECTIONS = 32;
const VERSION = 1;

/* ------------------------------------------------------------------ */
/* 参数                                                                */
/* ------------------------------------------------------------------ */

function argument(name, fallback) {
  const index = process.argv.indexOf('--' + name);
  return index >= 0 && process.argv[index + 1] ? process.argv[index + 1] : fallback;
}

const statePath = argument('state', path.join(os.homedir(), '.octopus-signal', 'state.json'));
const outPath = argument('out', '');
const forwardUrl = argument('forward', '');
const definitionPath = argument('definition', path.join(path.dirname(new URL(import.meta.url).pathname.replace(/^\/([A-Za-z]:)/, '$1')), 'codebuddy.agent.json'));

/* ------------------------------------------------------------------ */
/* agent 定义                                                          */
/* ------------------------------------------------------------------ */

function loadChannels(file) {
  try {
    // Octopus 的 Catalog 里允许 // 注释和尾逗号（claude.json 就是这么写的），这里同样放宽。
    const text = stripJsonComments(fs.readFileSync(file, 'utf8')).replace(/,(\s*[}\]])/g, '$1');
    const definition = JSON.parse(text);
    const channels = definition?.signals?.channels;
    if (!channels || typeof channels !== 'object') return null;
    return { id: definition.id, channels: new Set(Object.keys(channels)), definition };
  } catch (error) {
    console.error(`无法读取 agent 定义 ${file}: ${error.message}`);
    return null;
  }
}

/** 去掉 // 与 /* *\/ 注释，字符串内的内容原样保留。 */
function stripJsonComments(text) {
  let result = '';
  let inString = false;
  let inLine = false;
  let inBlock = false;

  for (let i = 0; i < text.length; i++) {
    const char = text[i];
    const next = text[i + 1];

    if (inLine) {
      if (char === '\n') {
        inLine = false;
        result += char;
      }
      continue;
    }

    if (inBlock) {
      if (char === '*' && next === '/') {
        inBlock = false;
        i++;
      }
      continue;
    }

    if (inString) {
      result += char;
      if (char === '\\') {
        result += next ?? '';
        i++;
      } else if (char === '"') {
        inString = false;
      }
      continue;
    }

    if (char === '"') {
      inString = true;
      result += char;
      continue;
    }

    if (char === '/' && next === '/') {
      inLine = true;
      i++;
      continue;
    }

    if (char === '/' && next === '*') {
      inBlock = true;
      i++;
      continue;
    }

    result += char;
  }

  return result;
}

const agent = loadChannels(definitionPath);
if (!agent) process.exit(2);

/* ------------------------------------------------------------------ */
/* 端点与令牌：与 SignalHub.Start 一致                                 */
/* ------------------------------------------------------------------ */

const token = crypto.randomBytes(32).toString('hex');
const tokenBytes = Buffer.from(token, 'utf8');

let endpoint;
let cleanup = () => {};

if (process.platform === 'win32') {
  // SignalHub 在 Windows 上建随机命名的命名管道
  endpoint = '\\\\.\\pipe\\octopus-signal-' + crypto.randomBytes(16).toString('hex');
} else {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), 'octosig-'));
  fs.chmodSync(root, 0o700);
  endpoint = path.join(root, 'hub.sock');
  cleanup = () => {
    try { fs.rmSync(root, { recursive: true, force: true }); } catch { /* 忽略 */ }
  };
}

/* ------------------------------------------------------------------ */
/* 严格解析：对应 SignalEnvelopeReader.TryRead                         */
/* ------------------------------------------------------------------ */

function tryReadEnvelope(text) {
  let root;
  try {
    root = JSON.parse(text);
  } catch {
    return null;
  }

  if (root === null || typeof root !== 'object' || Array.isArray(root)) return null;

  const version = root.v;
  if (!Number.isInteger(version)) return null;

  const required = ['token', 'agent', 'channel', 'payload'];
  for (const key of required) {
    if (typeof root[key] !== 'string') return null;
  }

  const item = root.item === undefined || root.item === null ? '' : root.item;
  const account = root.account === undefined || root.account === null ? '' : root.account;
  const link = root.link === undefined || root.link === null ? null : root.link;

  if (typeof item !== 'string' || typeof account !== 'string') return null;
  if (link !== null && typeof link !== 'string') return null;

  const ts = Number.isInteger(root.ts) ? root.ts : 0;

  return {
    v: version,
    token: root.token,
    item,
    agent: root.agent,
    channel: root.channel,
    account,
    ...(link ? { link } : {}),
    ts,
    payload: root.payload
  };
}

function tokenMatches(provided) {
  const bytes = Buffer.from(provided, 'utf8');
  return bytes.length === tokenBytes.length && crypto.timingSafeEqual(bytes, tokenBytes);
}

/* ------------------------------------------------------------------ */
/* 转发到远端：Octopus 帧格式                                          */
/* ------------------------------------------------------------------ */

const FRAME_NOTIFICATION = 0x03;
const FRAME_FLAG_DROPPABLE = 0x01;

let socket = null;
let socketReady = false;
let reconnectTimer = 0;
const queue = [];

function connectForwarder() {
  if (!forwardUrl) return;

  try {
    socket = new WebSocket(forwardUrl);
  } catch {
    scheduleReconnect();
    return;
  }

  socket.binaryType = 'arraybuffer';
  socket.onopen = () => {
    socketReady = true;
    console.log(`[hub] 已连上远端 ${forwardUrl}`);
    while (queue.length) socket.send(queue.shift());
  };

  socket.onclose = () => {
    socketReady = false;
    socket = null;
    scheduleReconnect();
  };

  socket.onerror = () => {
    // close 会跟着来。
  };
}

function scheduleReconnect() {
  clearTimeout(reconnectTimer);
  reconnectTimer = setTimeout(connectForwarder, 3000);
}

function frame(envelope) {
  const body = Buffer.from(JSON.stringify({ method: 'signal/agent', params: envelope }), 'utf8');
  const header = Buffer.alloc(6);
  header[0] = FRAME_NOTIFICATION;
  header[1] = FRAME_FLAG_DROPPABLE;
  header.writeUInt32LE(0, 2);
  return Buffer.concat([header, body]);
}

function forward(envelope) {
  if (!forwardUrl) return;

  const message = frame(envelope);

  if (socketReady && socket && socket.readyState === 1) {
    socket.send(message);
  } else if (queue.length < 500) {
    queue.push(message);
  }
}

/* ------------------------------------------------------------------ */
/* 输出                                                                */
/* ------------------------------------------------------------------ */

function describe(envelope, bytes) {
  return {
    at: new Date().toISOString(),
    agent: envelope.agent,
    channel: envelope.channel,
    item: envelope.item,
    account: envelope.account,
    ts: envelope.ts,
    bytes,
    payloadPreview: envelope.payload.length > 200 ? envelope.payload.slice(0, 200) + '…' : envelope.payload
  };
}

function deliver(envelope, bytes) {
  console.log(JSON.stringify(describe(envelope, bytes)));

  if (outPath) {
    try {
      fs.appendFileSync(outPath, JSON.stringify(envelope) + '\n');
    } catch {
      // 落盘失败不影响接收。
    }
  }

  forward(envelope);
}

/* ------------------------------------------------------------------ */
/* 接收                                                                */
/* ------------------------------------------------------------------ */

let received = 0;
let dropped = 0;
let active = 0;

function handle(connection) {
  active++;
  if (active > MAX_CONNECTIONS) {
    dropped++;
    connection.destroy();
    active--;
    return;
  }

  const chunks = [];
  let total = 0;
  let finished = false;

  const finish = (payloadText) => {
    if (finished) return;
    finished = true;
    active--;

    const envelope = payloadText === null ? null : tryReadEnvelope(payloadText);

    if (!envelope || envelope.v !== VERSION || !tokenMatches(envelope.token)) {
      dropped++;
      connection.destroy();
      return;
    }

    if (envelope.agent !== agent.id || !agent.channels.has(envelope.channel)) {
      dropped++;
      connection.destroy();
      return;
    }

    received++;
    deliver(envelope, total);
    connection.destroy();
  };

  const timer = setTimeout(() => finish(null), READ_TIMEOUT_MS);

  connection.on('data', (chunk) => {
    total += chunk.length;
    if (total > MAX_ENVELOPE_BYTES) {
      clearTimeout(timer);
      finish(null);
      return;
    }
    chunks.push(chunk);
  });

  connection.on('end', () => {
    clearTimeout(timer);
    finish(Buffer.concat(chunks).toString('utf8'));
  });

  connection.on('error', () => {
    clearTimeout(timer);
    finish(null);
  });
}

const server = net.createServer(handle);

server.on('error', (error) => {
  console.error(`[hub] 监听失败：${error.message}`);
  process.exitCode = 1;
});

server.listen(endpoint, () => {
  fs.mkdirSync(path.dirname(statePath), { recursive: true });
  fs.writeFileSync(statePath, JSON.stringify({ endpoint, token, agent: agent.id }, null, 2));

  console.log(`[hub] agent      ${agent.id}（声明通道 ${agent.channels.size} 个：${[...agent.channels].join(', ')}）`);
  console.log(`[hub] endpoint   ${endpoint}`);
  console.log(`[hub] token      ${token.slice(0, 8)}…`);
  console.log(`[hub] state      ${statePath}`);
  if (forwardUrl) console.log(`[hub] forward    ${forwardUrl}`);
  console.log('[hub] 等待信号…');
});

function shutdown() {
  console.log(`[hub] 收到 ${received} 条，丢弃 ${dropped} 条`);
  queue.length = 0;
  try { socket?.close(); } catch { /* 忽略 */ }
  server.close(() => {
    cleanup();
    process.exit(0);
  });
  setTimeout(() => {
    cleanup();
    process.exit(0);
  }, 500).unref();
}

process.on('SIGINT', shutdown);
process.on('SIGTERM', shutdown);

connectForwarder();
