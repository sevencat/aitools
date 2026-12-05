(function () {
  'use strict';

  const $ = (selector) => document.querySelector(selector);
  const TOKEN_KEY = 'cbremote.token';

  const FG = {
    30: '#6b7280', 31: '#f87171', 32: '#4ade80', 33: '#fbbf24', 34: '#60a5fa',
    35: '#c084fc', 36: '#22d3ee', 37: '#e5e7eb',
    90: '#94a3b8', 91: '#fca5a5', 92: '#86efac', 93: '#fde68a', 94: '#93c5fd',
    95: '#d8b4fe', 96: '#67e8f9', 97: '#f8fafc'
  };

  const state = {
    token: '',
    connected: false,
    server: null,
    sessions: [],
    sessionId: null,
    events: [],
    approvals: [],
    mode: 'risky',
    filter: 'all',
    selectedId: null,
    tab: 'diff',
    feedback: {},
    drafts: {},
    es: null,
    gitEvent: null,
    lastSnapshotAt: 0,
    authProbeAt: 0
  };

  let retryTimer = 0;
  let resyncTimer = 0;
  let sessionSignature = '';

  /* ------------------------------------------------------------------ */
  /* DOM helpers                                                        */
  /* ------------------------------------------------------------------ */

  function h(tag, attrs, ...children) {
    const node = document.createElement(tag);

    if (attrs) {
      for (const [key, value] of Object.entries(attrs)) {
        if (value === null || value === undefined || value === false) continue;
        if (key === 'class') node.className = value;
        else if (key === 'text') node.textContent = value;
        else if (key === 'dataset') Object.assign(node.dataset, value);
        else if (key.startsWith('on') && typeof value === 'function') node.addEventListener(key.slice(2).toLowerCase(), value);
        else if (value === true) node.setAttribute(key, '');
        else node.setAttribute(key, String(value));
      }
    }

    for (const child of children.flat(Infinity)) {
      if (child === null || child === undefined || child === false) continue;
      node.append(child instanceof Node ? child : document.createTextNode(String(child)));
    }

    return node;
  }

  function emptyState(title, text) {
    return h('div', { class: 'empty' },
      h('div', { class: 'empty-title', text: title }),
      text ? h('p', { text }) : null);
  }

  function fmtTime(value) {
    if (!value) return '';
    const date = new Date(value);
    if (Number.isNaN(date.getTime())) return '';
    return date.toLocaleTimeString('zh-CN', { hour12: false });
  }

  function shortPath(path) {
    if (!path) return '未知工作区';
    const parts = String(path).split(/[\\/]/).filter(Boolean);
    return parts.length <= 2 ? String(path) : '…/' + parts.slice(-2).join('/');
  }

  function prettyJson(text) {
    try {
      return JSON.stringify(JSON.parse(text), null, 2);
    } catch {
      return String(text);
    }
  }

  /* ------------------------------------------------------------------ */
  /* token / connection                                                 */
  /* ------------------------------------------------------------------ */

  function initToken() {
    const url = new URL(window.location.href);
    const fromUrl = url.searchParams.get('token');

    if (fromUrl) {
      state.token = fromUrl;
      try { localStorage.setItem(TOKEN_KEY, fromUrl); } catch { /* 忽略 */ }
      url.searchParams.delete('token');
      window.history.replaceState({}, '', url.pathname + (url.search || '') + url.hash);
      return;
    }

    try { state.token = localStorage.getItem(TOKEN_KEY) || ''; } catch { state.token = ''; }
  }

  function openTokenModal(message) {
    $('#tokenModal').hidden = false;
    $('#tokenError').textContent = message || '';
    const input = $('#tokenInput');
    input.value = state.token || '';
    window.setTimeout(() => input.focus(), 40);
  }

  function setConnection(online, text) {
    state.connected = online;
    const conn = $('#conn');
    if (!conn) return;
    conn.classList.toggle('online', online);
    conn.classList.toggle('offline', !online);
    $('#connText').textContent = text || (online ? '已连接' : '未连接');
  }

  async function api(path, options) {
    const settings = Object.assign({}, options || {});
    const headers = Object.assign({}, settings.headers || {});

    if (settings.body) headers['content-type'] = 'application/json';
    if (state.token) headers['x-cb-token'] = state.token;
    settings.headers = headers;

    const response = await fetch(path, settings);

    if (response.status === 401) {
      openTokenModal('令牌无效或已更换，请重新输入');
      throw new Error('unauthorized');
    }

    if (!response.ok) {
      let message = response.statusText || ('HTTP ' + response.status);
      try {
        const body = await response.json();
        if (body && body.error) message = body.error;
      } catch { /* 忽略 */ }
      throw new Error(message);
    }

    if (response.status === 204) return null;

    const text = await response.text();
    return text ? JSON.parse(text) : null;
  }

  async function connect() {
    window.clearTimeout(retryTimer);
    if (state.es) {
      state.es.close();
      state.es = null;
    }

    setConnection(false, '连接中…');

    try {
      await loadSnapshot();
      startStream();
    } catch (error) {
      if (error && error.message === 'unauthorized') return;
      setConnection(false, '无法连接服务端');
      retryTimer = window.setTimeout(connect, 4000);
    }
  }

  async function loadSnapshot() {
    const query = state.sessionId ? '?sessionId=' + encodeURIComponent(state.sessionId) : '';
    const data = await api('/api/snapshot' + query);

    state.server = data.server || null;
    state.sessions = data.sessions || [];
    state.sessionId = data.sessionId || null;
    state.events = data.events || [];
    state.approvals = data.approvals || [];
    state.mode = (data.server && data.server.mode) || 'risky';
    state.feedback = data.feedback || {};
    state.gitEvent = null;
    state.lastSnapshotAt = Date.now();

    if (!state.selectedId || (state.selectedId !== 'git' && !findEvent(state.selectedId))) {
      state.selectedId = state.events.length ? state.events[state.events.length - 1].id : null;
      const event = selectedEvent();
      if (event) state.tab = bestTab(event);
    }

    setConnection(true, '已连接');
    renderAll();
  }

  function startStream() {
    if (state.es) state.es.close();

    const es = new EventSource('/api/stream?token=' + encodeURIComponent(state.token));
    state.es = es;

    es.addEventListener('hello', () => setConnection(true, '已连接'));

    es.addEventListener('event', (message) => {
      try { onEvent(JSON.parse(message.data)); } catch { /* 忽略 */ }
    });

    es.addEventListener('session', (message) => {
      try { onSession(JSON.parse(message.data)); } catch { /* 忽略 */ }
    });

    es.addEventListener('approval', (message) => {
      try { onApproval(JSON.parse(message.data)); } catch { /* 忽略 */ }
    });

    es.addEventListener('approval.update', (message) => {
      try { onApprovalUpdate(JSON.parse(message.data)); } catch { /* 忽略 */ }
    });

    es.addEventListener('mode', (message) => {
      try {
        const data = JSON.parse(message.data);
        state.mode = data.mode;
        renderMode();
      } catch { /* 忽略 */ }
    });

    es.onopen = () => {
      setConnection(true, '已连接');
      scheduleResync();
    };

    es.onerror = () => {
      setConnection(false, '重连中…');
      probeAuth();
    };
  }

  function scheduleResync() {
    if (Date.now() - state.lastSnapshotAt < 1500) return;
    window.clearTimeout(resyncTimer);
    resyncTimer = window.setTimeout(() => {
      loadSnapshot().catch(() => { /* SSE 会继续重连 */ });
    }, 700);
  }

  function probeAuth() {
    const now = Date.now();
    if (now - state.authProbeAt < 5000) return;
    state.authProbeAt = now;
    api('/api/snapshot').catch(() => { /* 401 已在 api 中处理 */ });
  }

  /* ------------------------------------------------------------------ */
  /* SSE handlers                                                       */
  /* ------------------------------------------------------------------ */

  function onEvent(event) {
    if (!event || event.id === undefined || event.id === null) return;

    if (!state.sessionId) {
      state.sessionId = event.sessionId;
      loadSnapshot().catch(() => { /* 忽略 */ });
      return;
    }

    if (event.sessionId !== state.sessionId) return;
    if (state.events.some((item) => item.id === event.id)) return;

    state.events.push(event);
    if (state.events.length > 600) {
      state.events.splice(0, state.events.length - 600);
    }

    if (event.type === 'remote.instruction') {
      state.feedback[event.sessionId] = 0;
      renderInstructCount();
    }

    renderFeed();
    renderHeader();
  }

  function onSession(info) {
    if (!info || !info.id) return;

    const index = state.sessions.findIndex((item) => item.id === info.id);
    if (index >= 0) state.sessions[index] = info;
    else state.sessions.push(info);

    state.sessions.sort((a, b) => new Date(b.lastSeenAt) - new Date(a.lastSeenAt));

    if (!state.sessionId) {
      state.sessionId = info.id;
      loadSnapshot().catch(() => { /* 忽略 */ });
      return;
    }

    renderSessions();
  }

  function onApproval(approval) {
    upsertApproval(approval);
    renderApprovals();
    renderHeader();
    toast('新的审批请求：' + (approval.summary || approval.toolName || ''), 'warn');
    if (document.hidden) beep();
  }

  function onApprovalUpdate(approval) {
    upsertApproval(approval);
    renderApprovals();
    renderHeader();

    if (approval.status === 'approved') {
      toast('已通过：' + (approval.summary || ''), 'ok');
    } else if (approval.status === 'denied') {
      toast('已拒绝：' + (approval.summary || ''), 'danger');
    } else if (approval.status === 'expired') {
      toast('审批超时，已回退本地确认', 'warn');
    }
  }

  function upsertApproval(approval) {
    if (!approval || !approval.id) return;
    const index = state.approvals.findIndex((item) => item.id === approval.id);
    if (index >= 0) state.approvals[index] = approval;
    else state.approvals.unshift(approval);
  }

  /* ------------------------------------------------------------------ */
  /* rendering                                                          */
  /* ------------------------------------------------------------------ */

  function renderAll() {
    renderSessions();
    renderMode();
    renderFeed();
    renderTabs();
    renderDetail();
    renderApprovals();
    renderHeader();
    renderInstructCount();
  }

  function renderSessions() {
    const select = $('#sessionSelect');
    const signature = state.sessions
      .map((session) => [session.id, session.lastSeenAt, session.status, session.cwd].join(':'))
      .join('|') + '|' + (state.sessionId || '');

    if (signature === sessionSignature && select.options.length > 0) return;
    sessionSignature = signature;

    select.replaceChildren();

    if (!state.sessions.length) {
      select.append(h('option', { value: '', text: '暂无会话' }));
      select.disabled = true;
      return;
    }

    select.disabled = false;

    for (const session of state.sessions) {
      const stateText = session.status === 'ended' ? '已结束' : '活动';
      const label = shortPath(session.cwd) + ' · ' + stateText + ' · ' + fmtTime(session.lastSeenAt);
      select.append(h('option', {
        value: session.id,
        text: label,
        selected: session.id === state.sessionId
      }));
    }
  }

  function renderMode() {
    const select = $('#modeSelect');
    if (!select) return;
    select.value = state.mode;
    if (select.value !== state.mode) select.value = 'risky';
  }

  function renderHeader() {
    const pending = pendingApprovals().length;
    $('#eventCount').textContent = String(state.events.length);

    const badge = $('#pendingCount');
    badge.textContent = String(pending);
    badge.classList.toggle('hidden', pending === 0);

    const version = $('#versionLabel');
    if (state.server) {
      version.textContent = 'v' + state.server.version + ' · ' + state.server.streamClients + ' 个看板在线';
    } else {
      version.textContent = 'remote review console';
    }

    document.title = pending > 0 ? '(' + pending + ') CB Remote Desk' : 'CB Remote Desk';
  }

  function renderFeed() {
    const feed = $('#feed');
    const stick = feed.scrollHeight - feed.scrollTop - feed.clientHeight < 90;
    const items = visibleEvents();

    feed.replaceChildren();

    if (!items.length) {
      feed.append(state.events.length
        ? emptyState('没有符合筛选的事件', '换一个筛选条件试试。')
        : emptyState('还没有活动', '确认 Hook 已安装、服务端可访问，然后让 AI 改一行代码。'));
      return;
    }

    for (const event of items) feed.append(feedItem(event));
    if (stick) feed.scrollTop = feed.scrollHeight;
  }

  function visibleEvents() {
    if (state.filter === 'all') return state.events;
    return state.events.filter((event) => (event.category || 'message') === state.filter);
  }

  function feedItem(event) {
    const category = event.category || 'message';
    const selected = event.id === state.selectedId;

    const node = h('button', {
      type: 'button',
      class: 'feed-item' + (selected ? ' selected' : ''),
      dataset: { id: String(event.id) },
      onclick: () => selectEvent(event.id)
    });

    node.append(h('span', { class: 'rail ' + category }));

    const main = h('div', { class: 'feed-main' });
    const row = h('div', { class: 'feed-row' },
      h('span', { class: 'feed-time', text: fmtTime(event.at) }),
      h('span', { class: 'feed-type ' + category, text: typeLabel(event) }));

    if (event.summary && category !== 'message') {
      row.append(h('span', { class: 'feed-summary', text: event.summary }));
    }

    main.append(row);
    main.append(h('div', { class: 'feed-title', text: event.title || event.type || '事件' }));

    if (event.filePath) main.append(h('div', { class: 'feed-path', text: event.filePath }));

    if (event.diff) {
      main.append(h('div', { class: 'feed-diffstat' },
        h('span', { class: 'plus', text: '+' + (event.additions || 0) }),
        h('span', { class: 'minus', text: '−' + (event.deletions || 0) })));
    }

    node.append(main);
    return node;
  }

  function typeLabel(event) {
    switch (event.type) {
      case 'tool.pre': return event.category === 'bash' ? '命令' : '写入前';
      case 'tool.post': return event.category === 'bash' ? '输出' : '已写入';
      case 'approval.requested': return '待审批';
      case 'approval.approved': return '通过';
      case 'approval.denied': return '拒绝';
      case 'approval.expired': return '超时';
      case 'prompt': return '用户';
      case 'stop': return '结束';
      case 'remote.instruction':
      case 'remote.instruction.queued': return '意见';
      case 'session.start': return '开始';
      case 'session.end': return '结束';
      case 'compact': return '压缩';
      case 'git': return 'Git';
      default: return event.type || '事件';
    }
  }

  function renderTabs() {
    document.querySelectorAll('#tabs .tab').forEach((tab) => {
      tab.classList.toggle('active', tab.dataset.tab === state.tab);
    });
  }

  function renderDetailMeta(event) {
    const meta = $('#detailMeta');
    meta.replaceChildren();
    if (!event) return;

    if (event.title) meta.append(h('span', { class: 'meta-item', text: event.title }));
    if (event.filePath) meta.append(h('span', { class: 'meta-item path', text: event.filePath }));
    if (event.at) meta.append(h('span', { class: 'meta-item', text: fmtTime(event.at) }));
  }

  function renderDetail() {
    const host = $('#detail');
    const event = selectedEvent();

    host.replaceChildren();
    renderDetailMeta(event);

    if (!event) {
      host.append(emptyState('还没有选中事件', '在左侧活动列表点击一条记录查看内容。'));
      return;
    }

    if (state.tab === 'diff') {
      if (event.diff) host.append(diffView(event.diff));
      else if (event.content) host.append(h('div', { class: 'prose', text: event.content }));
      else host.append(emptyState('没有变更内容', event.title || ''));
      return;
    }

    if (state.tab === 'output') {
      if (event.output) host.append(terminalView(event.output));
      else host.append(emptyState('没有终端输出', '只有命令执行类事件会带输出。'));
      return;
    }

    const raw = event.body ? prettyJson(event.body) : JSON.stringify(event, null, 2);
    host.append(h('pre', { class: 'raw', text: raw }));
  }

  function renderApprovals() {
    const host = $('#approvals');
    const pending = pendingApprovals();
    const decided = state.approvals
      .filter((approval) => approval.status !== 'pending')
      .sort((a, b) => new Date(b.createdAt) - new Date(a.createdAt))
      .slice(0, 6);

    host.replaceChildren();

    if (!pending.length && !decided.length) {
      host.append(emptyState('暂无待审批', '危险操作会在这里等待你的决定。'));
      return;
    }

    for (const approval of pending) host.append(approvalCard(approval));

    if (decided.length) {
      host.append(h('h3', { class: 'subhead', text: '最近决定' }));
      for (const approval of decided) host.append(approvalCard(approval));
    }
  }

  function approvalCard(approval) {
    const pending = approval.status === 'pending';
    const level = approval.level === 'danger' ? 'danger' : approval.level === 'sensitive' ? 'warn' : 'info';

    const card = h('article', {
      class: 'approval ' + approval.status,
      dataset: { id: approval.id }
    });

    const head = h('div', { class: 'approval-head' },
      h('span', { class: 'tag ' + level, text: approval.toolName || 'tool' }),
      h('span', { class: 'approval-time', text: fmtTime(approval.createdAt) }));

    if (pending) {
      head.append(h('span', { class: 'countdown', dataset: { expires: approval.expiresAt || '' }, text: '' }));
    } else {
      head.append(statusTag(approval));
    }

    card.append(head);
    card.append(h('div', { class: 'approval-title', text: approval.summary || '' }));

    if (approval.filePath) card.append(h('div', { class: 'approval-path', text: approval.filePath }));

    if (approval.reasons && approval.reasons.length) {
      card.append(h('div', { class: 'reasons' },
        approval.reasons.map((reason) => h('span', { class: 'reason', text: reason }))));
    }

    if (approval.detail) card.append(approvalDetail(approval));

    if (pending) {
      const reason = h('textarea', {
        rows: 2,
        placeholder: '拒绝原因会回传给 AI（可留空）',
        oninput: () => { state.drafts[approval.id] = reason.value; }
      });
      reason.value = state.drafts[approval.id] || '';

      card.append(reason);
      card.append(h('div', { class: 'approval-actions' },
        h('button', { class: 'btn danger', onclick: () => decide(approval, false, reason.value) }, '拒绝'),
        h('button', { class: 'btn primary', onclick: () => decide(approval, true, reason.value) }, '通过')));
    } else if (approval.decisionReason) {
      card.append(h('div', { class: 'decision-reason', text: approval.decisionReason }));
    }

    return card;
  }

  function approvalDetail(approval) {
    const wrap = h('div', { class: 'approval-detail' });

    if (approval.detailKind === 'diff') {
      wrap.append(diffView(approval.detail));
    } else if (approval.detailKind === 'command') {
      wrap.append(h('pre', { class: 'term', text: approval.detail }));
    } else {
      wrap.append(h('pre', { text: prettyJson(approval.detail) }));
    }

    return wrap;
  }

  function statusTag(approval) {
    if (approval.status === 'approved') return h('span', { class: 'tag ghost-approved', text: '已通过' });
    if (approval.status === 'denied') return h('span', { class: 'tag ghost-denied', text: '已拒绝' });
    return h('span', { class: 'tag', text: '已超时' });
  }

  function renderInstructCount() {
    const count = state.feedback[state.sessionId] || 0;
    $('#instructCount').textContent = count > 0 ? '已排队 ' + count + ' 条' : '';
  }

  /* ------------------------------------------------------------------ */
  /* diff / terminal rendering                                          */
  /* ------------------------------------------------------------------ */

  function diffView(text) {
    const container = h('div', { class: 'diff' });
    let oldNo = 1;
    let newNo = 1;

    for (const raw of String(text).split('\n')) {
      if (!raw.length) {
        container.append(h('div', { class: 'diff-line ctx' },
          h('span', { class: 'ln', text: '' }),
          h('span', { class: 'ln', text: '' }),
          h('span', { class: 'code', text: ' ' })));
        continue;
      }

      if (raw.startsWith('@@')) {
        const match = /-(\d+)(?:,\d+)?\s+\+(\d+)/.exec(raw);
        if (match) {
          oldNo = Number(match[1]);
          newNo = Number(match[2]);
        }
        container.append(h('div', { class: 'diff-line hunk' },
          h('span', { class: 'ln', text: '' }),
          h('span', { class: 'ln', text: '' }),
          h('span', { class: 'code', text: raw })));
        continue;
      }

      if (raw.startsWith('---') || raw.startsWith('+++')) {
        container.append(h('div', { class: 'diff-line meta' },
          h('span', { class: 'ln', text: '' }),
          h('span', { class: 'ln', text: '' }),
          h('span', { class: 'code', text: raw })));
        continue;
      }

      let cls = 'ctx';
      let code = raw;
      let oldLabel = '';
      let newLabel = '';

      if (raw.startsWith('+')) {
        cls = 'add';
        code = raw.slice(1);
        newLabel = String(newNo++);
      } else if (raw.startsWith('-')) {
        cls = 'del';
        code = raw.slice(1);
        oldLabel = String(oldNo++);
      } else if (raw.startsWith(' ')) {
        code = raw.slice(1);
        oldLabel = String(oldNo++);
        newLabel = String(newNo++);
      }

      container.append(h('div', { class: 'diff-line ' + cls },
        h('span', { class: 'ln', text: oldLabel }),
        h('span', { class: 'ln', text: newLabel }),
        h('span', { class: 'code', text: code || ' ' })));
    }

    return container;
  }

  function terminalView(text) {
    const cleaned = String(text)
      .replace(/\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)/g, '')
      .replace(/\r\n/g, '\n')
      .replace(/\r/g, '\n');

    const pre = h('pre', { class: 'term' });
    let index = 0;
    let style = {};
    const re = /\x1b\[([0-9;?]*)([A-Za-z])/g;
    let match;

    const flush = (chunk) => {
      if (!chunk) return;
      const span = h('span', { text: chunk });
      applyStyle(span, style);
      pre.append(span);
    };

    while ((match = re.exec(cleaned)) !== null) {
      if (match.index > index) flush(cleaned.slice(index, match.index));
      index = re.lastIndex;
      if (match[2] === 'm') style = nextStyle(style, match[1]);
    }

    if (index < cleaned.length) flush(cleaned.slice(index));
    if (!pre.childNodes.length) pre.textContent = '（无输出）';

    return pre;
  }

  function nextStyle(style, params) {
    const next = Object.assign({}, style);
    const codes = params.length ? params.split(';').map(Number) : [0];

    for (let i = 0; i < codes.length; i++) {
      const code = codes[i];

      if (code === 0) {
        for (const key of Object.keys(next)) delete next[key];
      } else if (code === 1) {
        next.bold = true;
      } else if (code === 2) {
        next.dim = true;
      } else if (code === 3) {
        next.italic = true;
      } else if (code === 4) {
        next.underline = true;
      } else if (code === 22) {
        delete next.bold;
        delete next.dim;
      } else if (code === 23) {
        delete next.italic;
      } else if (code === 24) {
        delete next.underline;
      } else if (code === 39) {
        delete next.color;
      } else if (code === 38 || code === 48) {
        const mode = codes[i + 1];
        if (mode === 5) i += 2;
        else if (mode === 2) i += 4;
      } else if (FG[code]) {
        next.color = FG[code];
      }
    }

    return next;
  }

  function applyStyle(span, style) {
    if (style.color) span.style.color = style.color;
    if (style.bold) span.style.fontWeight = '600';
    if (style.dim) span.style.opacity = '0.72';
    if (style.italic) span.style.fontStyle = 'italic';
    if (style.underline) span.style.textDecoration = 'underline';
  }

  /* ------------------------------------------------------------------ */
  /* actions                                                            */
  /* ------------------------------------------------------------------ */

  function findEvent(id) {
    return state.events.find((event) => event.id === id) || null;
  }

  function selectedEvent() {
    if (state.selectedId === 'git') return state.gitEvent;
    return findEvent(state.selectedId);
  }

  function bestTab(event) {
    if (!event) return 'diff';
    if (event.diff || event.content) return 'diff';
    if (event.output) return 'output';
    return 'raw';
  }

  function selectEvent(id) {
    state.selectedId = id;
    state.tab = bestTab(selectedEvent());
    renderFeed();
    renderTabs();
    renderDetail();
  }

  function pendingApprovals() {
    return state.approvals
      .filter((approval) => approval.status === 'pending')
      .sort((a, b) => new Date(a.createdAt) - new Date(b.createdAt));
  }

  async function decide(approval, approve, reason) {
    const card = document.querySelector('.approval[data-id="' + approval.id + '"]');
    if (card) card.querySelectorAll('button').forEach((button) => { button.disabled = true; });

    try {
      await api('/api/approvals/' + encodeURIComponent(approval.id) + '/decide', {
        method: 'POST',
        body: JSON.stringify({ approve: approve, reason: reason || '' })
      });

      delete state.drafts[approval.id];
      toast(approve ? '已通过，AI 可以继续执行' : '已拒绝，意见会回传给 AI', approve ? 'ok' : 'danger');
    } catch (error) {
      toast('操作失败：' + error.message, 'danger');
      if (card) card.querySelectorAll('button').forEach((button) => { button.disabled = false; });
    }
  }

  async function sendInstruction() {
    const input = $('#instructText');
    const text = input.value.trim();

    if (!text) return;
    if (!state.sessionId) {
      toast('还没有会话，先让 AI 在这个工作区里活动一次', 'warn');
      return;
    }

    try {
      const result = await api('/api/sessions/' + encodeURIComponent(state.sessionId) + '/instruct', {
        method: 'POST',
        body: JSON.stringify({ text: text })
      });

      input.value = '';
      state.feedback[state.sessionId] = result && result.queued ? result.queued : 1;
      renderInstructCount();
      toast('已排队，AI 下一次结束回复时会收到', 'ok');
    } catch (error) {
      toast('发送失败：' + error.message, 'danger');
    }
  }

  async function loadGitDiff() {
    if (!state.sessionId) {
      toast('还没有会话', 'warn');
      return;
    }

    try {
      const data = await api('/api/workspace/git-diff?sessionId=' + encodeURIComponent(state.sessionId));

      if (!data || !data.diff) {
        toast(data && data.error ? 'git：' + data.error : '工作区没有未提交的改动', 'warn');
        return;
      }

      state.gitEvent = {
        id: 'git',
        type: 'git',
        category: 'message',
        title: '工作区 Git 变更',
        diff: data.diff,
        at: new Date().toISOString(),
        filePath: data.cwd
      };
      state.selectedId = 'git';
      state.tab = 'diff';
      renderFeed();
      renderTabs();
      renderDetail();
      toast('已加载工作区未提交的改动', 'ok');
    } catch (error) {
      toast('读取 Git 变更失败：' + error.message, 'danger');
    }
  }

  async function clearBoard() {
    if (!window.confirm('清空所有会话与事件？待审批请求不会被清空。')) return;

    try {
      await api('/api/admin/clear?confirm=true', { method: 'POST' });
      state.sessions = [];
      state.sessionId = null;
      state.events = [];
      state.selectedId = null;
      state.gitEvent = null;
      await loadSnapshot();
      toast('看板已清空', 'ok');
    } catch (error) {
      toast('清空失败：' + error.message, 'danger');
    }
  }

  /* ------------------------------------------------------------------ */
  /* toasts / sound / timer                                             */
  /* ------------------------------------------------------------------ */

  function toast(message, kind) {
    const node = h('div', { class: 'toast ' + (kind || 'info'), text: message });
    $('#toasts').append(node);

    window.setTimeout(() => node.classList.add('out'), 3600);
    window.setTimeout(() => node.remove(), 4300);
  }

  let audioContext = null;

  function beep() {
    try {
      audioContext = audioContext || new (window.AudioContext || window.webkitAudioContext)();
      const oscillator = audioContext.createOscillator();
      const gain = audioContext.createGain();
      oscillator.type = 'sine';
      oscillator.frequency.value = 880;
      gain.gain.value = 0.035;
      oscillator.connect(gain).connect(audioContext.destination);
      oscillator.start();
      oscillator.stop(audioContext.currentTime + 0.14);
    } catch { /* 浏览器可能禁止自动播放 */ }
  }

  function tickCountdowns() {
    document.querySelectorAll('.countdown').forEach((node) => {
      const expires = node.dataset.expires ? new Date(node.dataset.expires).getTime() : 0;
      if (!expires) {
        node.textContent = '';
        return;
      }

      const left = Math.max(0, Math.round((expires - Date.now()) / 1000));
      node.textContent = left + 's';
      node.classList.toggle('low', left <= 20);
    });
  }

  /* ------------------------------------------------------------------ */
  /* wiring                                                             */
  /* ------------------------------------------------------------------ */

  function bindEvents() {
    $('#filters').addEventListener('click', (event) => {
      const chip = event.target.closest('.chip');
      if (!chip) return;

      state.filter = chip.dataset.filter;
      document.querySelectorAll('#filters .chip').forEach((item) => {
        item.classList.toggle('active', item === chip);
      });
      renderFeed();
    });

    $('#tabs').addEventListener('click', (event) => {
      const tab = event.target.closest('.tab');
      if (!tab) return;

      state.tab = tab.dataset.tab;
      renderTabs();
      renderDetail();
    });

    $('#sessionSelect').addEventListener('change', async (event) => {
      state.sessionId = event.target.value || null;
      state.selectedId = null;
      state.gitEvent = null;
      sessionSignature = '';
      try {
        await loadSnapshot();
      } catch (error) {
        toast('切换会话失败：' + error.message, 'danger');
      }
    });

    $('#modeSelect').addEventListener('change', async (event) => {
      const mode = event.target.value;

      try {
        const result = await api('/api/mode', {
          method: 'POST',
          body: JSON.stringify({ mode: mode })
        });
        state.mode = result.mode;
        toast('审批模式：' + modeLabel(state.mode), 'ok');
      } catch (error) {
        toast('切换模式失败：' + error.message, 'danger');
        renderMode();
      }
    });

    $('#btnGit').addEventListener('click', loadGitDiff);
    $('#btnClear').addEventListener('click', clearBoard);

    $('#btnToken').addEventListener('click', () => openTokenModal(''));
    $('#btnTokenSave').addEventListener('click', () => {
      const value = $('#tokenInput').value.trim();
      if (!value) {
        $('#tokenError').textContent = '令牌不能为空';
        return;
      }

      state.token = value;
      try { localStorage.setItem(TOKEN_KEY, value); } catch { /* 忽略 */ }
      $('#tokenModal').hidden = true;
      connect();
    });

    $('#tokenInput').addEventListener('keydown', (event) => {
      if (event.key === 'Enter') $('#btnTokenSave').click();
    });

    $('#btnInstruct').addEventListener('click', sendInstruction);

    $('#instructText').addEventListener('keydown', (event) => {
      if (event.key === 'Enter' && (event.ctrlKey || event.metaKey)) {
        event.preventDefault();
        sendInstruction();
      }
    });

    window.setInterval(tickCountdowns, 1000);
  }

  function modeLabel(mode) {
    switch (mode) {
      case 'off': return '关闭（只观察）';
      case 'risky': return '仅危险操作';
      case 'writes': return '写入 + 危险命令';
      case 'all': return '全部写入与命令';
      default: return mode;
    }
  }

  document.addEventListener('DOMContentLoaded', () => {
    initToken();
    bindEvents();
    renderAll();

    if (!state.token) {
      openTokenModal('请输入服务端启动时打印的令牌');
      return;
    }

    connect();
  });
})();
