#!/usr/bin/env node
/**
 * ide-signal.mjs —— 对接 CodeBuddy IDE 本地 bridge 的守护进程
 *
 * 为什么能对接：IDE 的扩展宿主每个实例会写
 *   ~/.codebuddy/ide-acp/<pid>.json  { socket, token, cwd, pid, updatedAt }
 * 并在这条 Windows 命名管道（或 Unix socket）上跑换行分隔的 JSON-RPC 2.0：
 *   bridge/initialize → conversation/list → conversation/attach
 *   ← conversation/messages / conversation/state（推送）
 *   → permission/respond { conversationId, requestId, optionId }
 *   → question/respond  { conversationId, requestId, answers }
 * 令牌用固定时间比较校验，protocolVersion 必须为 1。
 *
 * 本程序做三件事：
 *   1. 连上当前 IDE 实例，把会话消息、状态、待审批权限规范化成统一事件；
 *   2. 每条事件打印成 JSON 行，可选落盘 / 用 HTTP 转发（--webhook）；
 *   3. 起一个很小的本地 HTTP 控制口，供网页或脚本查询状态、点通过/拒绝、发消息。
 *
 * 用法：
 *   node ide-signal.mjs --cwd F:\github\testcode
 *   node ide-signal.mjs --cwd F:\github\testcode --webhook http://127.0.0.1:5170/api/bridge/event
 *   node ide-signal.mjs --list
 *   node ide-signal.mjs --cwd F:\github\testcode --port 5271
 */

import fs from 'node:fs';
import http from 'node:http';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';

const PROTOCOL_VERSION = 1;
const FRAME_LIMIT = 8 * 1024 * 1024;
const INIT_TIMEOUT_MS = 8000;
const REQUEST_TIMEOUT_MS = 15000;
const MAX_EVENTS = 500;

/* ------------------------------------------------------------------ */
/* 参数                                                                */
/* ------------------------------------------------------------------ */

function argument(name, fallback) {
  const index = process.argv.indexOf('--' + name);
  return index >= 0 && process.argv[index + 1] ? process.argv[index + 1] : fallback;
}

function flag(name) {
  return process.argv.includes('--' + name);
}

const wantCwd = argument('cwd', process.env.CB_IDE_CWD || '');
const wantPid = Number.parseInt(argument('pid', ''), 10);
const wantConversation = argument('conversation', '');
const outPath = argument('out', '');
const webhookUrl = argument('webhook', '');
const port = Number.parseInt(argument('port', '5271'), 10);
const listOnly = flag('list');
const quiet = flag('quiet');

/* ------------------------------------------------------------------ */
/* 实例发现：令牌就在这里                                              */
/* ------------------------------------------------------------------ */

const ideAcpRoot = path.join(os.homedir(), '.codebuddy', 'ide-acp');

function isAlive(pid) {
  if (!Number.isInteger(pid)) return false;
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
    names = fs.readdirSync(ideAcpRoot).filter((name) => name.endsWith('.json'));
  } catch {
    return [];
  }

  const found = [];

  for (const name of names) {
    const file = path.join(ideAcpRoot, name);
    let entry;
    try {
      entry = JSON.parse(fs.readFileSync(file, 'utf8'));
    } catch {
      continue;
    }

    if (typeof entry.socket !== 'string' || typeof entry.token !== 'string') continue;
    found.push({ ...entry, file, alive: isAlive(entry.pid) });
  }

  return found.sort((a, b) => (b.updatedAt ?? 0) - (a.updatedAt ?? 0));
}

function pickInstance() {
  const alive = instances().filter((item) => item.alive);

  if (wantPid) {
    const byPid = alive.find((item) => item.pid === wantPid);
    if (byPid) return byPid;
  }

  if (wantCwd) {
    const target = wantCwd.replace(/\\/g, '/').toLowerCase().replace(/\/+$/, '');
    const matched = alive.filter((item) => (item.cwd ?? '').replace(/\\/g, '/').toLowerCase().replace(/\/+$/, '') === target);
    if (matched.length) return matched[0];
  }

  return alive[0] ?? null;
}

if (listOnly || !wantCwd && !wantPid) {
  const all = instances();
  console.log(`ide-acp 实例 ${all.length} 个（按更新时间倒序）：`);
  for (const item of all) {
    console.log(`  pid ${String(item.pid ?? '').padEnd(7)} ${item.alive ? '活  ' : '退出'}  ${item.cwd ?? ''}`);
  }
  if (listOnly) process.exit(0);
  console.log('');
}

/* ------------------------------------------------------------------ */
/* 统一事件                                                            */
/* ------------------------------------------------------------------ */

const events = [];
let state = {
  connected: false,
  instance: null,
  conversationId: null,
  subscriptionId: null,
  activity: 'unknown',
  hasInflight: false,
  pendingPermissions: [],
  pendingQuestion: null,
  revision: 0,
  lastError: null
};

function emitEvent(type, detail) {
  const event = {
    at: new Date().toISOString(),
    type,
    conversationId: state.conversationId,
    ...detail
  };

  events.push(event);
  if (events.length > MAX_EVENTS) events.splice(0, events.length - MAX_EVENTS);

  if (!quiet) console.log(JSON.stringify(event));

  if (outPath) {
    try {
      fs.appendFileSync(outPath, JSON.stringify(event) + '\n');
    } catch {
      // 落盘失败不影响主流程。
    }
  }

  if (webhookUrl) {
    postWebhook(event);
  }
}

function postWebhook(event) {
  const body = Buffer.from(JSON.stringify(event), 'utf8');
  let target;

  try {
    target = new URL(webhookUrl);
  } catch {
    return;
  }

  const request = http.request({
    hostname: target.hostname,
    port: target.port || 80,
    path: target.pathname + target.search,
    method: 'POST',
    headers: { 'content-type': 'application/json', 'content-length': body.length },
    timeout: 4000
  }, (response) => {
    response.resume(); // 丢弃回包，只为释放连接
  });

  request.on('error', () => { /* 对方没起就算了 */ });
  request.on('timeout', () => request.destroy());
  request.end(body);
}

/* ------------------------------------------------------------------ */
/* bridge 客户端                                                      */
/* ------------------------------------------------------------------ */

let socket = null;
let buffer = '';
let nextId = 1;
let instance = null;
const pending = new Map();
let reconnectTimer = 0;
let shuttingDown = false;

function write(message) {
  if (!socket || socket.destroyed) return false;
  socket.write(JSON.stringify({ jsonrpc: '2.0', ...message }) + '\n');
  return true;
}

function request(method, params, timeoutMs = REQUEST_TIMEOUT_MS) {
  const id = nextId++;

  return new Promise((resolve, reject) => {
    pending.set(id, { resolve, reject, method });

    if (!write({ id, method, params })) {
      pending.delete(id);
      reject(new Error('连接已断开'));
      return;
    }

    setTimeout(() => {
      if (pending.delete(id)) reject(new Error(`${method} 超时`));
    }, timeoutMs).unref();
  });
}

/* --- 推送处理 ------------------------------------------------------ */

function onMessages(params) {
  state.revision = params.revision ?? state.revision;

  const ops = params.ops ?? [];

  for (const op of ops) {
    const kind = op.op ?? op.type ?? '';
    const value = op.message ?? op.value ?? null;

    if (!value) {
      emitEvent('message.delta', { op: kind, raw: op });
      continue;
    }

    emitEvent('message', {
      op: kind,
      messageId: value.id,
      role: value.messageType ?? value.role,
      content: normalizeContent(value.content),
      tool: extractTool(value.content)
    });
  }

  if (params.reset) emitEvent('conversation.reset', { revision: params.revision });
  if (params.state) applyState(params.state);
}

function onState(params) {
  if (params.state) applyState(params.state);
}

function applyState(next) {
  state.activity = next.activityState ?? state.activity;
  state.hasInflight = next.hasInflight === true;
  state.pendingPermissions = Array.isArray(next.pendingPermissions) ? next.pendingPermissions : [];
  state.pendingQuestion = next.pendingQuestion ?? null;

  if (state.pendingPermissions.length) {
    for (const permission of state.pendingPermissions) {
      emitEvent('permission.requested', {
        requestId: permission.requestId,
        title: permission.title,
        options: permission.options
      });
    }
  }

  if (state.pendingQuestion) {
    emitEvent('question.requested', {
      requestId: state.pendingQuestion.requestId,
      title: state.pendingQuestion.title,
      questions: state.pendingQuestion.questions
    });
  }

  emitEvent('state', {
    activity: state.activity,
    hasInflight: state.hasInflight,
    pending: state.pendingPermissions.length,
    question: state.pendingQuestion ? 1 : 0
  });
}

function normalizeContent(content) {
  if (typeof content === 'string') return content;

  if (Array.isArray(content)) {
    return content
      .map((part) => {
        if (!part || typeof part !== 'object') return '';
        if (part.type === 'text' || part.type === 'reasoning') return part.text ?? '';
        if (part.type === 'tool-call') {
          const tool = part.tool ?? {};
          const args = tool.args ?? tool.input ?? {};
          return `[tool] ${tool.name ?? tool.title ?? 'tool'} ${JSON.stringify(args).slice(0, 400)}`;
        }
        return '';
      })
      .filter(Boolean)
      .join('\n');
  }

  return '';
}

function extractTool(content) {
  if (!Array.isArray(content)) return null;

  for (const part of content) {
    if (part && part.type === 'tool-call' && part.tool) {
      const tool = part.tool;
      return {
        id: tool.id ?? tool.toolCallId,
        name: tool.name,
        title: tool.title,
        status: tool.status,
        args: tool.args ?? tool.input
      };
    }
  }

  return null;
}

function onFrame(frame) {
  if (frame.id !== undefined && pending.has(frame.id)) {
    const entry = pending.get(frame.id);
    pending.delete(frame.id);

    if (frame.error) entry.reject(new Error(`${entry.method} 失败 ${frame.error.code}: ${frame.error.message}`));
    else entry.resolve(frame.result);
    return;
  }

  if (frame.method === 'conversation/messages') onMessages(frame.params ?? {});
  else if (frame.method === 'conversation/state') onState(frame.params ?? {});
  else emitEvent('bridge.frame', { method: frame.method, params: frame.params });
}

/* --- 连接 ---------------------------------------------------------- */

async function connect() {
  instance = pickInstance();

  if (!instance) {
    state.connected = false;
    state.lastError = '找不到可用的 IDE 实例';
    emitEvent('bridge.offline', { reason: state.lastError });
    scheduleReconnect();
    return;
  }

  state.instance = { pid: instance.pid, cwd: instance.cwd, socket: instance.socket };
  buffer = '';

  socket = net.createConnection({ path: instance.socket });
  socket.setEncoding('utf8');

  socket.on('data', (chunk) => {
    buffer += chunk;

    if (buffer.length > FRAME_LIMIT) {
      emitEvent('bridge.error', { reason: '帧超过 8MB，断开' });
      socket.destroy();
      return;
    }

    let index;
    while ((index = buffer.indexOf('\n')) >= 0) {
      const line = buffer.slice(0, index);
      buffer = buffer.slice(index + 1);
      if (line.trim()) {
        try {
          onFrame(JSON.parse(line));
        } catch {
          // 非 JSON 行忽略。
        }
      }
    }
  });

  socket.on('error', (error) => {
    state.lastError = error.message;
  });

  socket.on('close', () => {
    state.connected = false;
    state.subscriptionId = null;
    emitEvent('bridge.disconnected', { reason: state.lastError });
    if (!shuttingDown) scheduleReconnect();
  });

  socket.on('connect', async () => {
    try {
      const init = await request('bridge/initialize', {
        token: instance.token,
        protocolVersion: PROTOCOL_VERSION,
        client: { name: 'cb-remote-ide-signal', version: '0.1.0', kind: 'standalone' }
      }, INIT_TIMEOUT_MS);

      state.connected = true;
      state.lastError = null;
      emitEvent('bridge.connected', { protocolVersion: init?.protocolVersion, workspace: init?.workspace });

      const list = await request('conversation/list', { limit: 10 });
      const conversations = Array.isArray(list) ? list : (list?.conversations ?? []);
      const active = wantConversation
        || list?.activeConversationId
        || conversations[0]?.conversationId;

      if (!active) {
        emitEvent('conversation.none', { message: '这个实例还没有会话，先在 IDE 里发一句话' });
        return;
      }

      const snapshot = await request('conversation/attach', { conversationId: active });
      state.conversationId = active;
      state.subscriptionId = snapshot?.subscriptionId ?? null;

      emitEvent('conversation.attached', {
        conversationId: active,
        subscriptionId: state.subscriptionId,
        historyMessages: snapshot?.snapshot?.messages?.length ?? 0
      });

      if (snapshot?.snapshot?.state) applyState(snapshot.snapshot.state);

      for (const message of snapshot?.snapshot?.messages ?? []) {
        emitEvent('message', {
          op: 'snapshot',
          messageId: message.id,
          role: message.messageType ?? message.role,
          content: normalizeContent(message.content)
        });
      }
    } catch (error) {
      state.connected = false;
      state.lastError = error.message;
      emitEvent('bridge.error', { reason: error.message });
      socket.end();
    }
  });
}

function scheduleReconnect() {
  if (shuttingDown) return;
  clearTimeout(reconnectTimer);
  reconnectTimer = setTimeout(connect, 3000);
  reconnectTimer.unref?.();
}

/* ------------------------------------------------------------------ */
/* 控制口：查状态 / 点通过拒绝 / 发消息                                */
/* ------------------------------------------------------------------ */

function pickOption(permission, approve) {
  const wanted = approve
    ? ['allow_once', 'allow_always']
    : ['reject_once', 'reject_always'];

  for (const kind of wanted) {
    const option = (permission.options ?? []).find((item) => item.kind === kind);
    if (option) return option;
  }

  return null;
}

function findPermission(requestId) {
  if (requestId) {
    return state.pendingPermissions.find((item) => item.requestId === requestId) ?? null;
  }

  return state.pendingPermissions.length === 1 ? state.pendingPermissions[0] : null;
}

function json(response, status, payload) {
  const body = Buffer.from(JSON.stringify(payload), 'utf8');
  response.writeHead(status, {
    'content-type': 'application/json; charset=utf-8',
    'content-length': body.length,
    'cache-control': 'no-store'
  });
  response.end(body);
}

function readBody(req) {
  return new Promise((resolve) => {
    const chunks = [];
    let total = 0;

    req.on('data', (chunk) => {
      total += chunk.length;
      if (total > 1024 * 1024) {
        resolve(null);
        req.destroy();
        return;
      }
      chunks.push(chunk);
    });

    req.on('end', () => {
      const text = Buffer.concat(chunks).toString('utf8');
      if (!text) return resolve({});
      try {
        resolve(JSON.parse(text));
      } catch {
        resolve(null);
      }
    });
  });
}

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url ?? '/', 'http://localhost');

  if (req.method === 'GET' && url.pathname === '/api/state') {
    return json(res, 200, {
      ...state,
      recentEvents: events.slice(-50)
    });
  }

  if (req.method === 'GET' && url.pathname === '/api/events') {
    const limit = Number.parseInt(url.searchParams.get('limit') ?? '100', 10);
    return json(res, 200, { events: events.slice(-Math.max(1, Math.min(500, limit))) });
  }

  if (req.method === 'GET' && url.pathname === '/api/instances') {
    return json(res, 200, { instances: instances().map(({ token, ...rest }) => rest) });
  }

  if (req.method === 'GET' && url.pathname === '/api/conversations') {
    try {
      const list = await request('conversation/list', { limit: 20 });
      return json(res, 200, list ?? {});
    } catch (error) {
      return json(res, 502, { error: error.message });
    }
  }

  if (req.method === 'POST' && url.pathname === '/api/attach') {
    const body = await readBody(req);
    const conversationId = body?.conversationId;

    if (typeof conversationId !== 'string' || !conversationId) {
      return json(res, 400, { error: 'conversationId 不能为空' });
    }

    try {
      const snapshot = await request('conversation/attach', { conversationId });
      state.conversationId = conversationId;
      state.subscriptionId = snapshot?.subscriptionId ?? null;

      emitEvent('conversation.attached', {
        conversationId,
        subscriptionId: state.subscriptionId,
        historyMessages: snapshot?.snapshot?.messages?.length ?? 0
      });

      for (const message of snapshot?.snapshot?.messages ?? []) {
        emitEvent('message', {
          op: 'snapshot',
          messageId: message.id,
          role: message.messageType ?? message.role,
          content: normalizeContent(message.content)
        });
      }

      if (snapshot?.snapshot?.state) applyState(snapshot.snapshot.state);

      return json(res, 200, {
        ok: true,
        conversationId,
        messages: snapshot?.snapshot?.messages?.length ?? 0
      });
    } catch (error) {
      return json(res, 502, { error: error.message });
    }
  }

  // 每条消息的最新内容，按首次出现顺序：给不能持续订阅的客户端做快照用。
  if (req.method === 'GET' && url.pathname === '/api/transcript') {
    const byId = new Map();
    for (const event of events) {
      if (event.type !== 'message' || !event.messageId) continue;
      byId.set(event.messageId, {
        id: event.messageId,
        role: event.role ?? 'assistant',
        content: event.content ?? ''
      });
    }

    return json(res, 200, {
      conversationId: state.conversationId,
      activity: state.activity,
      messages: [...byId.values()]
    });
  }

  if (req.method === 'POST' && url.pathname === '/api/respond') {
    const body = await readBody(req);
    if (!body) return json(res, 400, { error: '请求体不是合法 JSON' });

    const permission = findPermission(body.requestId);

    if (!permission) {
      return json(res, 404, { error: '没有对应的待审批请求', pending: state.pendingPermissions });
    }

    let option = null;

    if (body.optionId) {
      option = (permission.options ?? []).find((item) => item.id === body.optionId) ?? null;
      if (!option) return json(res, 400, { error: 'optionId 不在该请求的选项里', options: permission.options });
    } else {
      option = pickOption(permission, body.approve === true);
      if (!option) return json(res, 409, { error: '该请求没有可用的通过/拒绝选项', options: permission.options });
    }

    try {
      await request('permission/respond', {
        conversationId: state.conversationId,
        requestId: permission.requestId,
        optionId: option.id
      });

      emitEvent('permission.responded', {
        requestId: permission.requestId,
        optionId: option.id,
        kind: option.kind,
        label: option.label
      });

      return json(res, 200, { ok: true, requestId: permission.requestId, optionId: option.id, kind: option.kind });
    } catch (error) {
      return json(res, 502, { error: error.message });
    }
  }

  if (req.method === 'POST' && url.pathname === '/api/question') {
    const body = await readBody(req);
    if (!body) return json(res, 400, { error: '请求体不是合法 JSON' });
    if (!state.pendingQuestion) return json(res, 404, { error: '没有待回答的问题' });

    try {
      await request('question/respond', {
        conversationId: state.conversationId,
        requestId: body.requestId ?? state.pendingQuestion.requestId,
        answers: body.answers ?? {}
      });
      emitEvent('question.responded', { requestId: body.requestId ?? state.pendingQuestion.requestId });
      return json(res, 200, { ok: true });
    } catch (error) {
      return json(res, 502, { error: error.message });
    }
  }

  if (req.method === 'POST' && url.pathname === '/api/prompt') {
    const body = await readBody(req);
    if (!body || typeof body.prompt !== 'string' || !body.prompt.trim()) {
      return json(res, 400, { error: 'prompt 不能为空' });
    }

    try {
      const result = await request('prompt/submit', {
        conversationId: state.conversationId,
        prompt: body.prompt,
        ...(body.intent === 'queue' || body.intent === 'steer' ? { intent: body.intent } : {})
      });
      emitEvent('prompt.submitted', { prompt: body.prompt.slice(0, 200) });
      return json(res, 200, { ok: true, result });
    } catch (error) {
      return json(res, 502, { error: error.message });
    }
  }

  if (req.method === 'POST' && url.pathname === '/api/cancel') {
    try {
      await request('prompt/cancel', { conversationId: state.conversationId });
      return json(res, 200, { ok: true });
    } catch (error) {
      return json(res, 502, { error: error.message });
    }
  }

  if (req.method === 'GET' && url.pathname === '/api/config') {
    try {
      const result = await request('config/get', { conversationId: state.conversationId });
      return json(res, 200, result ?? {});
    } catch (error) {
      return json(res, 502, { error: error.message });
    }
  }

  if (req.method === 'POST' && url.pathname === '/api/config') {
    const body = await readBody(req);
    if (!body || typeof body.patch !== 'object' || !body.patch) {
      return json(res, 400, { error: 'patch 不能为空' });
    }

    const patch = {};
    for (const key of ['modelId', 'mode', 'permissionMode', 'effort']) {
      if (typeof body.patch[key] === 'string' && body.patch[key]) patch[key] = body.patch[key];
    }

    try {
      await request('config/set', { conversationId: state.conversationId, patch });
      emitEvent('config.changed', { patch });
      return json(res, 200, { ok: true, patch });
    } catch (error) {
      return json(res, 502, { error: error.message });
    }
  }

  if (url.pathname === '/' || url.pathname === '/index.html') {
    const body = Buffer.from(
      '<!doctype html><meta charset="utf-8"><title>IDE Bridge</title>' +
      '<body style="font:14px system-ui;background:#0a0e13;color:#e6edf3;padding:24px">' +
      '<h3>IDE Bridge 控制口</h3>' +
      '<p>GET <code>/api/state</code> · <code>/api/events</code> · <code>/api/instances</code></p>' +
      '<p>POST <code>/api/respond</code> {requestId, approve} · <code>/api/prompt</code> {prompt}</p>' +
      '</body>',
      'utf8'
    );
    res.writeHead(200, { 'content-type': 'text/html; charset=utf-8', 'content-length': body.length });
    res.end(body);
    return;
  }

  json(res, 404, { error: 'not found' });
});

server.listen(port, '127.0.0.1', () => {
  emitEvent('control.listening', { url: `http://127.0.0.1:${port}` });
});

/* ------------------------------------------------------------------ */
/* 收尾                                                                */
/* ------------------------------------------------------------------ */

function shutdown() {
  shuttingDown = true;
  clearTimeout(reconnectTimer);
  try { socket?.end(); } catch { /* 忽略 */ }
  server.close(() => process.exit(0));
  setTimeout(() => process.exit(0), 800).unref();
}

process.on('SIGINT', shutdown);
process.on('SIGTERM', shutdown);

connect();
