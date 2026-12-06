#!/usr/bin/env node
/**
 * 端到端冒烟测试：真实启动 hooks/cb-hook.mjs 子进程，打到运行中的服务端。
 *
 *   node scripts/smoke.mjs --url http://127.0.0.1:5170
 *
 * 令牌默认读取 data/token.txt，也可以用 --token 或 CB_REMOTE_TOKEN 指定。
 */

import { spawn } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const ROOT = path.resolve(HERE, '..');
const HOOK = path.join(ROOT, 'hooks', 'cb-hook.mjs');

function arg(name, fallback) {
  const index = process.argv.indexOf('--' + name);
  return index >= 0 && process.argv[index + 1] ? process.argv[index + 1] : fallback;
}

function readToken() {
  const candidates = [
    path.join(os.homedir(), '.cb-remote', 'data', 'token.txt'),
    path.join(os.homedir(), '.cb-remote', 'token'),
    path.join(ROOT, 'data', 'token.txt')
  ];

  for (const file of candidates) {
    try {
      const token = fs.readFileSync(file, 'utf8').trim();
      if (token) return token;
    } catch {
      // 继续找下一个。
    }
  }

  return '';
}

const base = arg('url', process.env.CB_REMOTE_URL || 'http://127.0.0.1:5170').replace(/\/+$/, '');
const token = arg('token', process.env.CB_REMOTE_TOKEN || readToken());

if (!token) {
  console.error('找不到访问令牌：请先启动服务端（令牌在 ~/.cb-remote/data/token.txt），或使用 --token 传入。');
  process.exit(2);
}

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

async function call(method, pathname, body) {
  const headers = { 'x-cb-token': token };
  if (body !== undefined) headers['content-type'] = 'application/json';

  const response = await fetch(base + pathname, {
    method,
    headers,
    body: body === undefined ? undefined : JSON.stringify(body)
  });

  const text = await response.text();

  if (!response.ok) {
    throw new Error(`${method} ${pathname} -> ${response.status}: ${text}`);
  }

  if (!text) return null;

  try {
    return JSON.parse(text);
  } catch {
    return text;
  }
}

function runHook(payload) {
  return new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [HOOK], {
      env: {
        ...process.env,
        CB_REMOTE_URL: base,
        CB_REMOTE_TOKEN: token,
        CB_REMOTE_DEBUG: '0'
      },
      stdio: ['pipe', 'pipe', 'pipe']
    });

    let stdout = '';
    let stderr = '';

    child.stdout.on('data', (chunk) => { stdout += chunk; });
    child.stderr.on('data', (chunk) => { stderr += chunk; });

    const timer = setTimeout(() => {
      child.kill();
      reject(new Error('hook 执行超时'));
    }, 90000);

    child.on('error', (error) => {
      clearTimeout(timer);
      reject(error);
    });

    child.on('close', (code) => {
      clearTimeout(timer);
      resolve({ code, stdout, stderr });
    });

    child.stdin.end(JSON.stringify(payload));
  });
}

async function waitForApproval(sessionId, timeoutMs = 15000) {
  const deadline = Date.now() + timeoutMs;

  while (Date.now() < deadline) {
    const snapshot = await call('GET', '/api/snapshot?sessionId=' + encodeURIComponent(sessionId));
    const pending = (snapshot.approvals || []).find(
      (approval) => approval.status === 'pending' && approval.sessionId === sessionId
    );

    if (pending) return pending;
    await sleep(200);
  }

  throw new Error('没有等到待审批请求');
}

async function main() {
  const stamp = Date.now().toString(36);
  const sessionId = 'smoke-' + stamp;
  const workspace = path.join(ROOT, 'data', 'smoke-workspace');
  const demoFile = path.join(workspace, 'demo.txt');

  fs.mkdirSync(workspace, { recursive: true });
  fs.writeFileSync(demoFile, 'alpha\nbeta\n');

  console.log('服务端 : ' + base);
  console.log('会话   : ' + sessionId);
  console.log('');

  const health = await call('GET', '/api/health');
  check('健康检查', health && health.ok === true);

  await runHook({
    hook_event_name: 'SessionStart',
    session_id: sessionId,
    cwd: workspace,
    source: 'startup'
  });

  const writeInput = { file_path: demoFile, content: 'alpha\nbeta\ngamma\n' };

  const preWrite = await runHook({
    hook_event_name: 'PreToolUse',
    session_id: sessionId,
    cwd: workspace,
    tool_name: 'write_to_file',
    tool_input: writeInput
  });

  check('工作区内普通写入不拦截', preWrite.code === 0 && preWrite.stdout.trim() === '', preWrite.stdout.trim());

  fs.writeFileSync(demoFile, 'alpha\nbeta\ngamma\n');

  await runHook({
    hook_event_name: 'PostToolUse',
    session_id: sessionId,
    cwd: workspace,
    tool_name: 'write_to_file',
    tool_input: writeInput,
    tool_response: { success: true }
  });

  const snapshot = await call('GET', '/api/snapshot?sessionId=' + encodeURIComponent(sessionId));
  const events = snapshot.events || [];
  const preEvent = events.find((event) => event.type === 'tool.pre' && event.category === 'write');
  const postEvent = events.find((event) => event.type === 'tool.post' && event.category === 'write');

  check('写入前给出预览 diff', !!(preEvent && preEvent.diff && preEvent.diff.includes('+gamma')));
  check('写入后给出实际 diff', !!(postEvent && postEvent.diff && postEvent.diff.includes('+gamma')));
  check(
    '差异统计正确（+1 / -0）',
    !!(postEvent && postEvent.additions === 1 && postEvent.deletions === 0),
    postEvent ? JSON.stringify({ additions: postEvent.additions, deletions: postEvent.deletions }) : 'no event'
  );

  const risky = (suffix) => ({
    hook_event_name: 'PreToolUse',
    session_id: sessionId,
    cwd: workspace,
    tool_name: 'Bash',
    tool_input: { command: 'rm -rf ' + path.join(workspace, 'build') + suffix }
  });

  const approvePromise = runHook(risky(''));
  const approval1 = await waitForApproval(sessionId);
  check('危险命令进入审批', approval1.toolName === 'Bash' && approval1.level === 'danger', JSON.stringify(approval1.reasons));
  check('审批卡片带命令预览', approval1.detailKind === 'command' && approval1.detail.includes('rm -rf'));

  await call('POST', '/api/approvals/' + approval1.id + '/decide', {
    approve: true,
    reason: 'smoke 允许执行'
  });

  const approvedHook = await approvePromise;
  let allowOutput = null;
  try { allowOutput = JSON.parse(approvedHook.stdout.trim()); } catch { /* 下面断言会失败 */ }

  check(
    '通过后 hook 输出 allow',
    !!(allowOutput && allowOutput.hookSpecificOutput && allowOutput.hookSpecificOutput.permissionDecision === 'allow'),
    approvedHook.stdout.trim()
  );
  check(
    '通过意见回传给模型',
    !!(allowOutput && String(allowOutput.hookSpecificOutput.permissionDecisionReason).includes('smoke 允许执行'))
  );

  const denyPromise = runHook(risky('2'));
  const approval2 = await waitForApproval(sessionId);

  await call('POST', '/api/approvals/' + approval2.id + '/decide', {
    approve: false,
    reason: '不要删除构建目录'
  });

  const deniedHook = await denyPromise;
  let denyOutput = null;
  try { denyOutput = JSON.parse(deniedHook.stdout.trim()); } catch { /* 下面断言会失败 */ }

  check(
    '拒绝后 hook 输出 deny',
    !!(denyOutput && denyOutput.hookSpecificOutput && denyOutput.hookSpecificOutput.permissionDecision === 'deny'),
    deniedHook.stdout.trim()
  );
  check(
    '拒绝原因回传给模型',
    !!(denyOutput && String(denyOutput.hookSpecificOutput.permissionDecisionReason).includes('不要删除构建目录'))
  );

  await call('POST', '/api/sessions/' + encodeURIComponent(sessionId) + '/instruct', {
    text: '注意不要改配置'
  });

  const promptRun = await runHook({
    hook_event_name: 'UserPromptSubmit',
    session_id: sessionId,
    cwd: workspace,
    prompt: '继续'
  });

  check(
    'UserPromptSubmit 注入远程意见',
    promptRun.stdout.includes('注意不要改配置'),
    promptRun.stdout.trim()
  );

  await call('POST', '/api/sessions/' + encodeURIComponent(sessionId) + '/instruct', {
    text: '请补充单元测试'
  });

  const stopRun = await runHook({
    hook_event_name: 'Stop',
    session_id: sessionId,
    cwd: workspace,
    stop_hook_active: false
  });

  check(
    'Stop 注入远程意见并 exit 2',
    stopRun.code === 2 && stopRun.stderr.includes('请补充单元测试'),
    'code=' + stopRun.code + ' stderr=' + stopRun.stderr.trim()
  );

  const stopAgain = await runHook({
    hook_event_name: 'Stop',
    session_id: sessionId,
    cwd: workspace,
    stop_hook_active: true
  });

  check(
    'stop_hook_active 时不再注入（防死循环）',
    stopAgain.code === 0 && stopAgain.stderr.trim() === '',
    'code=' + stopAgain.code + ' stderr=' + stopAgain.stderr.trim()
  );

  const originalMode = (await call('GET', '/api/snapshot')).server.mode;
  await call('POST', '/api/mode', { mode: 'off' });

  const offHook = await runHook(risky('3'));
  check('模式 off 时直接放行', offHook.code === 0 && offHook.stdout.trim() === '', offHook.stdout.trim());

  let restoreMode = originalMode === 'off' ? 'risky' : originalMode;
  await call('POST', '/api/mode', { mode: restoreMode });

  const final = await call('GET', '/api/snapshot?sessionId=' + encodeURIComponent(sessionId));
  const decided = final.approvals || [];

  check('审批历史记录为通过', decided.some((item) => item.id === approval1.id && item.status === 'approved'));
  check('审批历史记录为拒绝', decided.some((item) => item.id === approval2.id && item.status === 'denied'));

  console.log('');

  if (failures > 0) {
    console.error(`冒烟测试失败：${failures} 项未通过`);
    process.exitCode = 1;
  } else {
    console.log('全部通过。');
  }
}

main().catch((error) => {
  console.error('冒烟测试异常：' + (error?.stack || error));
  process.exitCode = 1;
});
