#!/usr/bin/env node
/**
 * probe.mjs —— CodeBuddy IDE 本地 bridge 的只读探针
 *
 * IDE 的扩展宿主会在 ~/.codebuddy/ide-acp/<pid>.json 里写下每个实例的
 *   { socket: "\\\\.\\pipe\\codebuddy-cli-bridge-<uuid>", token, cwd, pid, updatedAt }
 * 这条管道上跑的是换行分隔的 JSON-RPC 2.0（术语见代码里的 TerminalBridgeServer）。
 *
 * 本探针只做三件不会改变 IDE 状态的事：
 *   bridge/initialize → conversation/list → conversation/attach
 * 之后把收到的推送原样打印。不做 prompt/submit、不做 permission/respond。
 *
 * 用法：
 *   node probe.mjs                    # 自动挑最新的一个活实例
 *   node probe.mjs --cwd F:\github\testcode
 *   node probe.mjs --pid 20288
 *   node probe.mjs --list             # 只列出所有实例，不连接
 *   node probe.mjs --seconds 20       # 观察多久（默认 15）
 */

import fs from 'node:fs';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';

const PROTOCOL_VERSION = 1;
const INIT_TIMEOUT_MS = 8000;
const FRAME_LIMIT = 8 * 1024 * 1024;

function argument(name, fallback) {
  const index = process.argv.indexOf('--' + name);
  return index >= 0 && process.argv[index + 1] ? process.argv[index + 1] : fallback;
}

const wantCwd = argument('cwd', '');
const wantPid = Number.parseInt(argument('pid', ''), 10);
const seconds = Number.parseInt(argument('seconds', '15'), 10);
const listOnly = process.argv.includes('--list');

/* ------------------------------------------------------------------ */
/* 实例发现                                                            */
/* ------------------------------------------------------------------ */

const root = path.join(os.homedir(), '.codebuddy', 'ide-acp');

function isAlive(pid) {
  try {
    process.kill(pid, 0);
    return true;
  } catch {
    return false;
  }
}

function instances() {
  let names = [];
  try {
    names = fs.readdirSync(root).filter((name) => name.endsWith('.json'));
  } catch {
    return [];
  }

  const found = [];

  for (const name of names) {
    const file = path.join(root, name);
    let entry;
    try {
      entry = JSON.parse(fs.readFileSync(file, 'utf8'));
    } catch {
      continue;
    }

    if (typeof entry.socket !== 'string' || typeof entry.token !== 'string') continue;

    found.push({
      ...entry,
      file,
      alive: Number.isInteger(entry.pid) ? isAlive(entry.pid) : false
    });
  }

  return found.sort((a, b) => (b.updatedAt ?? 0) - (a.updatedAt ?? 0));
}

function pick() {
  const all = instances();

  if (listOnly) {
    if (!all.length) {
      console.log('没有找到任何 ide-acp 实例（IDE 未运行？）');
      return null;
    }

    console.log(`共 ${all.length} 个实例（按更新时间倒序）：`);
    for (const item of all) {
      const alive = item.alive ? '活' : '已退出';
      console.log(`  pid ${String(item.pid).padEnd(7)} ${alive}  ${item.cwd ?? ''}`);
      console.log(`      ${item.socket}`);
    }
    return null;
  }

  let candidates = all.filter((item) => item.alive && item.socket);

  if (wantPid) {
    candidates = candidates.filter((item) => item.pid === wantPid);
  }

  if (wantCwd) {
    const target = wantCwd.replace(/\\/g, '/').toLowerCase();
    const filtered = candidates.filter((item) => (item.cwd ?? '').replace(/\\/g, '/').toLowerCase() === target);
    if (filtered.length) candidates = filtered;
  }

  if (!candidates.length) {
    console.error('没有可连接的实例。先运行 --list 看看：');
    console.error('  node probe.mjs --list');
    return null;
  }

  return candidates[0];
}

/* ------------------------------------------------------------------ */
/* 连接                                                                */
/* ------------------------------------------------------------------ */

const target = pick();
if (!target) process.exit(listOnly ? 0 : 2);

console.log(`实例   pid=${target.pid}  cwd=${target.cwd}`);
console.log(`管道   ${target.socket}`);
console.log(`令牌   ${target.token.slice(0, 8)}…`);
console.log('');

const socket = net.createConnection({ path: target.socket });
socket.setEncoding('utf8');

let buffer = '';
let nextId = 1;
let attached = 0;
const pending = new Map();
const conversations = [];
const startedAt = Date.now();

function write(message) {
  socket.write(JSON.stringify({ jsonrpc: '2.0', ...message }) + '\n');
}

function request(method, params) {
  const id = nextId++;
  return new Promise((resolve, reject) => {
    pending.set(id, { resolve, reject, method });
    write({ id, method, params });

    setTimeout(() => {
      if (pending.delete(id)) reject(new Error(`${method} 超时`));
    }, 8000).unref();
  });
}

function notify(method, params) {
  write({ method, params });
}

function onLine(line) {
  let frame;
  try {
    frame = JSON.parse(line);
  } catch {
    console.log('[非 JSON] ' + line.slice(0, 200));
    return;
  }

  if (frame.id !== undefined && pending.has(frame.id)) {
    const entry = pending.get(frame.id);
    pending.delete(frame.id);

    if (frame.error) entry.reject(new Error(`${entry.method} 失败 ${frame.error.code}: ${frame.error.message}`));
    else entry.resolve(frame.result);
    return;
  }

  if (frame.method === 'conversation/messages') {
    const params = frame.params ?? {};
    const ops = params.ops ?? [];
    const kinds = ops.map((op) => op.op ?? op.type ?? '?').join(',');
    console.log(`[messages] ${params.conversationId?.slice(0, 8)} rev=${params.revision} ops=${ops.length}${kinds ? ' (' + kinds + ')' : ''}${params.reset ? ' RESET' : ''}`);

    for (const op of ops) {
      const value = op.op === 'upsert' || op.op === 'add' || op.op === 'update' ? (op.message ?? op.value) : null;
      if (!value) continue;
      const role = value.messageType ?? value.role ?? '?';
      const text = typeof value.content === 'string' ? value.content : JSON.stringify(value.content);
      console.log(`           ${role}: ${String(text).replace(/\s+/g, ' ').slice(0, 220)}`);
    }
    return;
  }

  if (frame.method === 'conversation/state') {
    const state = frame.params?.state ?? {};
    const flags = [
      `activity=${state.activityState ?? '?'}`,
      `inflight=${state.hasInflight ? 'yes' : 'no'}`,
      state.pendingPermissions?.length ? `pendingPermissions=${state.pendingPermissions.length}` : '',
      state.pendingQuestion ? 'pendingQuestion=yes' : '',
      state.error ? `error=${state.error}` : ''
    ].filter(Boolean);

    console.log(`[state]    ${frame.params?.conversationId?.slice(0, 8)} ${flags.join(' ')}`);
    return;
  }

  console.log(`[${frame.method ?? 'response'}] ` + JSON.stringify(frame.params ?? frame.result ?? frame).slice(0, 400));
}

socket.on('data', (chunk) => {
  buffer += chunk;

  if (buffer.length > FRAME_LIMIT) {
    console.error('帧超限，断开。');
    socket.destroy();
    return;
  }

  let index;
  while ((index = buffer.indexOf('\n')) >= 0) {
    const line = buffer.slice(0, index);
    buffer = buffer.slice(index + 1);
    if (line.trim()) onLine(line);
  }
});

socket.on('error', (error) => {
  console.error('管道错误：' + error.message);
  process.exitCode = 1;
});

socket.on('close', () => {
  console.log('');
  console.log('连接已关闭。');
  process.exit(process.exitCode ?? 0);
});

socket.on('connect', async () => {
  const initTimer = setTimeout(() => {
    console.error(`${INIT_TIMEOUT_MS}ms 内没有完成初始化，IDE 会主动断开。`);
  }, INIT_TIMEOUT_MS);
  initTimer.unref();

  try {
    const init = await request('bridge/initialize', {
      token: target.token,
      protocolVersion: PROTOCOL_VERSION,
      client: { name: 'cb-remote-probe', version: '0.1.0', kind: 'standalone' }
    });

    clearTimeout(initTimer);
    console.log(`初始化成功：protocolVersion=${init?.protocolVersion} workspace=${init?.workspace ?? '(未知)'}`);
    console.log('');

    const list = await request('conversation/list', { limit: 10 });
    const items = Array.isArray(list) ? list : (list?.conversations ?? list?.items ?? []);

    if (process.argv.includes('--raw')) {
      console.log('原始返回：' + JSON.stringify(list).slice(0, 2000));
    }

    console.log(`会话列表：${items.length} 个`);

    for (const item of items) {
      const id = item.id ?? item.conversationId ?? item.key ?? item.conversation?.id ?? '';
      console.log(`  ${id || JSON.stringify(item).slice(0, 160)}  ${item.title ?? ''}  ${item.updatedAt ?? ''}`);
      if (id) conversations.push({ ...item, id });
    }

    if (!conversations.length) {
      console.log('（这个实例还没有会话；在 IDE 里发一句话再回来观察）');
    }

    for (const conversation of conversations.slice(0, 2)) {
      const snapshot = await request('conversation/attach', { conversationId: conversation.id });
      attached++;
      const messages = snapshot?.snapshot?.messages?.length ?? 0;
      console.log(`已 attach ${conversation.id.slice(0, 8)}：subscription=${snapshot?.subscriptionId?.slice(0, 8)} 历史消息=${messages}`);
    }

    console.log('');
    console.log(`观察 ${seconds} 秒…（现在去 IDE 里发消息 / 触发一次工具调用，看能不能收到）`);
    console.log('');
  } catch (error) {
    clearTimeout(initTimer);
    console.error('初始化失败：' + error.message);
    socket.end();
    return;
  }

  setTimeout(() => {
    for (const conversation of conversations.slice(0, attached)) {
      // detach 需要 subscriptionId，探针里留个空实现即可：断开连接会自动退订。
      void conversation;
    }

    notify('bridge/bye', {});
    socket.end();
  }, Math.max(1, seconds) * 1000).unref();
});
