#!/usr/bin/env node
/**
 * CB Remote Desk - CodeBuddy Hooks 桥接脚本
 *
 * 一个脚本处理所有 hook 事件，事件名来自 stdin 的 hook_event_name。
 * 设计原则：任何异常（服务端没启动、令牌不对、超时、网络错误）都直接放行，绝不拖住 IDE。
 *
 * 环境变量：
 *   CB_REMOTE_URL                  服务端地址，默认 http://127.0.0.1:5170，设为 off 可停用
 *   CB_REMOTE_TOKEN                访问令牌（也可放在 <cwd>/.cb-remote/token）
 *   CB_REMOTE_DISABLE=1            彻底停用
 *   CB_REMOTE_APPROVAL_TIMEOUT_MS  等待远程审批的毫秒数，默认 170000
 *   CB_REMOTE_TIMEOUT_MS           普通请求超时，默认 8000
 *   CB_REMOTE_HEALTH_TIMEOUT_MS    存活探测超时，默认 1500
 *   CB_REMOTE_DEBUG=1              追加日志到 <repo>/data/hook.log
 */

import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import { fileURLToPath } from 'node:url';

const VERSION = '1.0.0';
const HOOK_DIR = path.dirname(fileURLToPath(import.meta.url));
const DEFAULT_URL = 'http://127.0.0.1:5170';
const MAX_BODY_BYTES = 6 * 1024 * 1024;

const watchdog = setTimeout(() => process.exit(0), 215000);
if (typeof watchdog.unref === 'function') watchdog.unref();

/* ------------------------------------------------------------------ */
/* helpers                                                             */
/* ------------------------------------------------------------------ */

function log(message) {
  if (process.env.CB_REMOTE_DEBUG !== '1') return;

  try {
    const file = process.env.CB_REMOTE_LOG || path.join(HOOK_DIR, '..', 'data', 'hook.log');
    fs.mkdirSync(path.dirname(file), { recursive: true });
    fs.appendFileSync(file, `[${new Date().toISOString()}] [${process.pid}] ${message}\n`);
  } catch {
    // 日志失败不影响主流程。
  }
}

function readText(file) {
  try {
    return fs.readFileSync(file, 'utf8').trim();
  } catch {
    return '';
  }
}

function firstText(files) {
  for (const file of files) {
    const text = readText(file);
    if (text) return text;
  }

  return '';
}

function intEnv(name, fallback) {
  const value = Number.parseInt(process.env[name] || '', 10);
  return Number.isFinite(value) && value > 0 ? value : fallback;
}

function readStdin() {
  return new Promise((resolve) => {
    let data = '';
    const timer = setTimeout(() => resolve(data), 5000);

    process.stdin.setEncoding('utf8');
    process.stdin.on('data', (chunk) => { data += chunk; });
    process.stdin.on('end', () => { clearTimeout(timer); resolve(data); });
    process.stdin.on('error', () => { clearTimeout(timer); resolve(data); });
  });
}

function home(...parts) {
  return path.join(os.homedir(), ...parts);
}

/* ------------------------------------------------------------------ */
/* config                                                              */
/* ------------------------------------------------------------------ */

function resolveConfig(cwd) {
  if (process.env.CB_REMOTE_DISABLE === '1') return null;

  const rawUrl = process.env.CB_REMOTE_URL?.trim() || firstText([
    path.join(cwd, '.cb-remote', 'url'),
    path.join(HOOK_DIR, '..', 'data', 'url.txt'),
    home('.cb-remote', 'url')
  ]) || DEFAULT_URL;

  if (['off', '0', 'disable', 'disabled'].includes(rawUrl.toLowerCase())) return null;

  let base = rawUrl;
  if (!/^https?:\/\//i.test(base)) base = 'http://' + base;
  base = base.replace(/\/+$/, '');

  const token = process.env.CB_REMOTE_TOKEN?.trim() || firstText([
    path.join(cwd, '.cb-remote', 'token'),
    path.join(HOOK_DIR, '..', 'data', 'token.txt'),
    home('.cb-remote', 'token')
  ]);

  return {
    base,
    token,
    approvalMs: intEnv('CB_REMOTE_APPROVAL_TIMEOUT_MS', 170000),
    requestMs: intEnv('CB_REMOTE_TIMEOUT_MS', 8000),
    healthMs: intEnv('CB_REMOTE_HEALTH_TIMEOUT_MS', 1500)
  };
}

function buildBody(payload, cwd) {
  const body = {
    ...payload,
    cwd,
    client: {
      host: os.hostname(),
      platform: `${process.platform} ${os.release()}`,
      version: VERSION,
      app: 'codebuddy-hooks'
    }
  };

  let json = JSON.stringify(body);

  if (json.length > MAX_BODY_BYTES) {
    log(`payload too large (${json.length} chars), dropping tool_input/tool_response details`);
    body.tool_input = { _truncated: true, _reason: 'payload too large' };
    if (body.tool_response) body.tool_response = { _truncated: true };
    json = JSON.stringify(body);
  }

  return json;
}

/* ------------------------------------------------------------------ */
/* http                                                                */
/* ------------------------------------------------------------------ */

async function post(cfg, endpoint, body, timeoutMs) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);

  try {
    const headers = { 'content-type': 'application/json' };
    if (cfg.token) headers['x-cb-token'] = cfg.token;

    const response = await fetch(cfg.base + endpoint, {
      method: 'POST',
      headers,
      body,
      signal: controller.signal
    });

    if (!response.ok) {
      log(`POST ${endpoint} -> HTTP ${response.status}`);
      return null;
    }

    const text = await response.text();
    return text ? JSON.parse(text) : {};
  } catch (error) {
    log(`POST ${endpoint} failed: ${error?.message || error}`);
    return null;
  } finally {
    clearTimeout(timer);
  }
}

async function isAlive(cfg) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), cfg.healthMs);

  try {
    const response = await fetch(cfg.base + '/api/health', {
      signal: controller.signal,
      headers: cfg.token ? { 'x-cb-token': cfg.token } : {}
    });

    return response.ok;
  } catch {
    return false;
  } finally {
    clearTimeout(timer);
  }
}

/* ------------------------------------------------------------------ */
/* event handlers                                                      */
/* ------------------------------------------------------------------ */

async function handlePre(cfg, body) {
  if (!await isAlive(cfg)) {
    log('pre: server unreachable, pass through');
    return 0;
  }

  const result = await post(cfg, '/api/hooks/pre-tool-use', body, cfg.approvalMs + 15000);
  if (!result || !result.intercepted) return 0;

  const decision = result.decision === 'deny' ? 'deny' : result.decision === 'ask' ? 'ask' : 'allow';
  const reason = result.reason || '';

  // 审批期间 IDE 会一直等，这里显式告诉用户卡在哪、去哪个页面处理。
  const panel = cfg.base.replace('0.0.0.0', 'localhost').replace('[::]', 'localhost');
  const verdict = decision === 'allow'
    ? '远程已通过'
    : decision === 'deny'
      ? '远程已拒绝'
      : '远程未及时响应，已回退为本地确认';

  const output = {
    continue: decision !== 'deny',
    systemMessage: `CB Remote Desk：${verdict}（${toolNameOf(body)}）${reason ? ' · ' + reason : ''} · ${panel}`,
    hookSpecificOutput: {
      hookEventName: 'PreToolUse',
      permissionDecision: decision,
      permissionDecisionReason: reason
    }
  };

  if (decision === 'deny') {
    output.stopReason = reason || '远程审阅者拒绝了该操作';
  }

  process.stdout.write(JSON.stringify(output) + '\n');
  return 0;
}

function toolNameOf(body) {
  try {
    return JSON.parse(body).tool_name || 'tool';
  } catch {
    return 'tool';
  }
}

async function handlePrompt(cfg, body) {
  const result = await post(cfg, '/api/hooks/prompt', body, cfg.requestMs);
  if (!result || !result.context) return 0;

  process.stdout.write(JSON.stringify({
    continue: true,
    hookSpecificOutput: {
      hookEventName: 'UserPromptSubmit',
      additionalContext: result.context
    }
  }) + '\n');

  return 0;
}

async function handleStop(cfg, body) {
  if (!await isAlive(cfg)) return 0;

  const result = await post(cfg, '/api/hooks/stop', body, cfg.requestMs);
  if (!result || result.action !== 'continue' || !result.feedback) return 0;

  process.stderr.write(result.feedback + '\n');
  return 2;
}

/* ------------------------------------------------------------------ */
/* main                                                                */
/* ------------------------------------------------------------------ */

async function main() {
  const raw = await readStdin();

  let payload;
  try {
    payload = JSON.parse(raw || '{}');
  } catch {
    log('stdin is not valid JSON');
    return 0;
  }

  const event = payload.hook_event_name || process.argv[2] || '';
  if (!event) return 0;

  const cwd = payload.cwd || process.cwd();
  const cfg = resolveConfig(cwd);
  if (!cfg) return 0;

  const body = buildBody(payload, cwd);

  switch (event) {
    case 'PreToolUse':
      return handlePre(cfg, body);

    case 'PostToolUse':
      await post(cfg, '/api/hooks/post-tool-use', body, cfg.requestMs);
      return 0;

    case 'UserPromptSubmit':
      return handlePrompt(cfg, body);

    case 'Stop':
      return handleStop(cfg, body);

    case 'SessionStart':
      await post(cfg, '/api/hooks/session-start', body, cfg.requestMs);
      return 0;

    case 'SessionEnd':
      await post(cfg, '/api/hooks/session-end', body, cfg.requestMs);
      return 0;

    case 'PreCompact':
      await post(cfg, '/api/hooks/pre-compact', body, cfg.requestMs);
      return 0;

    default:
      await post(cfg, '/api/hooks/event', body, cfg.requestMs);
      return 0;
  }
}

main()
  .then((code) => process.exit(code))
  .catch((error) => {
    log('fatal: ' + (error?.stack || error));
    process.exit(0);
  });
