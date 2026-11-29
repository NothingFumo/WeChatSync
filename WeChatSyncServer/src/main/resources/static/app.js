/* WeChatSyncServer 网页端 —— 微信原生样式交互逻辑 */
'use strict';

const API = {
  token: localStorage.getItem('wcss_token') || '',

  async request(path, options = {}) {
    const headers = { ...(options.headers || {}) };
    if (this.token) headers['Authorization'] = 'Bearer ' + this.token;
    if (options.body && typeof options.body !== 'string') {
      headers['Content-Type'] = 'application/json';
      options.body = JSON.stringify(options.body);
    }
    const resp = await fetch(path, { ...options, headers });
    if (resp.status === 401) {
      localStorage.removeItem('wcss_token');
      this.token = '';
      location.hash = '#/login';
      throw new Error('未登录');
    }
    if (!resp.ok) {
      const text = await resp.text().catch(() => '');
      throw new Error(text || ('HTTP ' + resp.status));
    }
    return resp.status === 204 ? null : resp.json();
  },
  get(path) { return this.request(path); },
  post(path, body) { return this.request(path, { method: 'POST', body }); },

  authUrl(wxid, path) {
    return `${path}${path.includes('?') ? '&' : '?'}token=${encodeURIComponent(this.token)}`;
  },
};

const state = {
  wxid: null,
  sessions: [],
  currentSession: null,
  sessionCache: {},
  contacts: [],
  moments: [],
  momentBefore: null,
  tab: 'chat',
  loadingMessages: false,
  messageBefore: null,
  hasMoreMessages: true,
  revokeMode: 'marker',
  searchQuery: '',
};

const el = (tag, cls, text) => {
  const node = document.createElement(tag);
  if (cls) node.className = cls;
  if (text !== undefined) node.textContent = text;
  return node;
};

const fmtTime = (ts) => {
  if (!ts) return '';
  const d = new Date(ts * 1000);
  const now = new Date();
  const pad = (n) => String(n).padStart(2, '0');
  if (d.toDateString() === now.toDateString()) return `${pad(d.getHours())}:${pad(d.getMinutes())}`;
  if (d.getFullYear() === now.getFullYear()) return `${d.getMonth() + 1}月${d.getDate()}日`;
  return `${d.getFullYear()}/${d.getMonth() + 1}/${d.getDate()}`;
};

const fmtDay = (ts) => {
  const d = new Date(ts * 1000);
  const pad = (n) => String(n).padStart(2, '0');
  return `${d.getFullYear()}年${d.getMonth() + 1}月${d.getDate()}日 ${pad(d.getHours())}:${pad(d.getMinutes())}`;
};

const esc = (s) => String(s || '').replace(/[&<>"']/g, (c) => ({
  '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;',
}[c]));

/* ── 登录 / 设置 ─────────────────────────── */

async function renderAuth() {
  const app = document.getElementById('app');
  let status = { passwordSet: true };
  try { status = await API.get('/api/web/status'); } catch (e) { /* 未登录也无妨 */ }

  const page = el('div', 'auth-page');
  page.appendChild(el('div', 'auth-logo', '微'));
  page.appendChild(el('div', 'auth-title', '微信数据查看'));

  const card = el('div', 'auth-card');
  if (!status.passwordSet) {
    card.appendChild(el('div', 'hint',
      '首次使用:输入初始化 token 与至少 8 位管理密码。token 见服务端启动日志。'));
    const tokenInput = el('input', null); tokenInput.placeholder = '初始化 token';
    const passInput = el('input', null); passInput.type = 'password'; passInput.placeholder = '设置管理密码(≥8位)';
    const error = el('div', 'auth-error');
    const btn = el('button', 'btn-primary', '初始化');
    btn.onclick = async () => {
      try {
        await API.post('/api/web/setup', { setupToken: tokenInput.value.trim(), password: passInput.value });
        location.hash = '#/login';
      } catch (e) { error.textContent = e.message; }
    };
    card.append(tokenInput, passInput, error, btn);
  } else {
    const passInput = el('input', null); passInput.type = 'password'; passInput.placeholder = '管理密码';
    const error = el('div', 'auth-error');
    const btn = el('button', 'btn-primary', '登录');
    btn.onclick = async () => {
      try {
        const r = await API.post('/api/web/login', { password: passInput.value });
        API.token = r.token; localStorage.setItem('wcss_token', r.token);
        location.hash = '#/accounts';
      } catch (e) { error.textContent = '密码错误'; }
    };
    passInput.addEventListener('keydown', (ev) => { if (ev.key === 'Enter') btn.click(); });
    card.append(passInput, error, btn);
  }
  page.appendChild(card);
  app.replaceChildren(page);
}

/* ── 账号列表 ─────────────────────────── */

async function renderAccounts() {
  const app = document.getElementById('app');
  const page = el('div', 'accounts-page');
  const nav = el('div', 'nav-bar', '选择账号');
  const back = el('button', 'nav-back', '‹');
  back.onclick = () => { API.token = ''; localStorage.removeItem('wcss_token'); location.hash = '#/login'; };
  nav.appendChild(back);
  const clientsBtn = el('button', 'nav-back', '客户端');
  clientsBtn.style.marginLeft = 'auto';
  clientsBtn.onclick = () => { location.hash = '#/clients'; };
  nav.appendChild(clientsBtn);
  page.appendChild(nav);

  const list = el('div', 'accounts-list');
  try {
    const accounts = await API.get('/api/web/accounts');
    if (!accounts.length) list.appendChild(el('div', 'empty-tip', '暂无已同步的账号数据'));
    for (const acc of accounts) {
      const item = el('div', 'account-item');
      const avatar = el('div', 'account-avatar', '微');
      const meta = el('div', 'account-meta');
      meta.appendChild(el('div', 'account-name', acc.wxid));
      meta.appendChild(el('div', 'account-sub',
        `${acc.sessionCount} 个会话${acc.hasKeys ? '' : ' · 未同步密钥'}`));
      item.append(avatar, meta);
      item.onclick = () => { state.wxid = acc.wxid; location.hash = `#/main/${acc.wxid}`; };
      list.appendChild(item);
    }
  } catch (e) {
    list.appendChild(el('div', 'empty-tip', e.message));
  }
  page.appendChild(list);
  app.replaceChildren(page);
}

/* ── 客户端与部署 ─────────────────────────── */

async function renderClients() {
  const app = document.getElementById('app');
  const page = el('div', 'accounts-page');
  const nav = el('div', 'nav-bar', '客户端');
  const back = el('button', 'nav-back', '‹');
  back.onclick = () => { location.hash = '#/accounts'; };
  nav.appendChild(back);
  page.appendChild(nav);

  const deploy = el('div', 'accounts-list');
  const deployBtn = el('button', 'account-item', '生成安装命令');
  deployBtn.onclick = async () => {
    try {
      const result = await API.post('/api/web/deploy/token');
      const box = el('div', 'empty-tip', result.command);
      box.style.userSelect = 'all';
      const copy = el('button', 'nav-back', '复制');
      copy.onclick = () => { if (navigator.clipboard) navigator.clipboard.writeText(result.command); };
      box.appendChild(copy);
      deploy.replaceChildren(box);
    } catch (e) {
      deploy.replaceChildren(el('div', 'empty-tip', e.message));
    }
  };
  deploy.appendChild(deployBtn);
  page.appendChild(deploy);

  const list = el('div', 'accounts-list');
  try {
    const clients = await API.get('/api/web/clients');
    if (!clients.length) list.appendChild(el('div', 'empty-tip', '暂无客户端心跳'));
    for (const c of clients) {
      const item = el('div', 'account-item');
      const meta = el('div', 'account-meta');
      meta.appendChild(el('div', 'account-name', c.machineId.slice(0, 8)));
      meta.appendChild(el('div', 'account-sub',
        `${c.version} · ${c.paused ? '已暂停' : '运行中'} · 待传 ${c.pending}${c.fatal ? ' · 故障 ' + c.fatal : ''}`));
      const actions = el('div');
      const action = (label, name) => {
        const btn = el('button', 'nav-back', label);
        btn.onclick = () => API.post(`/api/web/clients/${c.machineId}/command`, { name }).catch(() => {});
        return btn;
      };
      actions.append(action('暂停', 'pause'), action('恢复', 'resume'), action('重新部署', 'redeploy'), action('停止', 'stop'), action('卸载', 'uninstall'));
      item.append(meta, actions);
      list.appendChild(item);
    }
  } catch (e) {
    list.appendChild(el('div', 'empty-tip', e.message));
  }
  page.appendChild(list);
  app.replaceChildren(page);
}

/* ── 主界面 ─────────────────────────── */

function mobileHeader(title, onBack) {
  const header = el('div', 'mobile-chat-header');
  const back = el('button', 'back-btn', '‹');
  back.onclick = onBack;
  header.append(back, el('div', 'chat-title', title));
  return header;
}

async function renderMain() {
  const app = document.getElementById('app');
  const page = el('div', 'main-page');
  app.replaceChildren(page);
  state.wxid = decodeURIComponent(location.hash.split('/')[2] || '');
  state.currentSession = null;
  state.sessions = [];
  state.messageBefore = null;
  state.hasMoreMessages = true;
  state.moments = [];
  state.momentBefore = null;
  state.tab = 'chat';

  // 侧栏(桌面)
  const sidebar = el('div', 'sidebar');
  const nav = el('div', 'nav-bar', '微信');
  const back = el('button', 'nav-back', '‹');
  back.onclick = () => { location.hash = '#/accounts'; };
  nav.appendChild(back);
  const sessionList = el('div', 'session-list');
  sessionList.appendChild(el('div', 'empty-tip', '加载会话…'));
  sidebar.append(nav, sessionList);
  page.appendChild(sidebar);

  // 聊天区
  const chatPage = el('div', 'chat-page');
  chatPage.id = 'chat-page';
  const chatHeader = el('div', 'nav-bar');
  const chatTitle = el('div', 'chat-title', '微信');
  chatHeader.appendChild(chatTitle);
  const toolbar = el('div', 'chat-toolbar');
  const searchInput = el('input', 'chat-search');
  searchInput.type = 'search';
  searchInput.placeholder = '搜索聊天记录，回车确认';
  searchInput.onkeydown = (e) => {
    if (e.key === 'Enter') { state.searchQuery = searchInput.value.trim(); reloadMessages(); }
    if (e.key === 'Escape') { searchInput.value = ''; state.searchQuery = ''; reloadMessages(); }
  };
  const revokeSelect = el('select', 'revoke-mode');
  for (const [value, label] of [['marker', '原样'], ['original', '原文+标记'], ['hide', '隐藏撤回']]) {
    const option = el('option', null, label);
    option.value = value;
    revokeSelect.appendChild(option);
  }
  revokeSelect.value = state.revokeMode;
  revokeSelect.onchange = () => { state.revokeMode = revokeSelect.value; reloadMessages(); };
  toolbar.append(searchInput, revokeSelect);
  const messageList = el('div', 'message-list');
  messageList.appendChild(el('div', 'empty-tip', '选择会话开始查看'));
  chatPage.append(chatHeader, toolbar, messageList);
  page.appendChild(chatPage);

  // 移动端头部(内置返回)
  const mobileChatHeader = mobileHeader('微信', () => {
    if (state.currentSession) { showSessionListMobile(); } else { location.hash = '#/accounts'; }
  });
  chatPage.insertBefore(mobileChatHeader, chatHeader);
  chatHeader.classList.add('hidden');
  mobileChatHeader.classList.add('hidden');

  // 通讯录页(移动端)
  const contactPage = el('div', 'contact-page');
  contactPage.id = 'contact-page';
  contactPage.classList.add('hidden-mobile', 'hidden');
  page.appendChild(contactPage);

  // 朋友圈页(移动端)
  const momentsPage = el('div', 'moments-page');
  momentsPage.id = 'moments-page';
  momentsPage.classList.add('hidden-mobile', 'hidden');
  page.appendChild(momentsPage);

  // 底部 tab(移动端)
  const tabBar = el('div', 'tab-bar');
  const mkTab = (id, icon, label) => {
    const b = el('button', null);
    b.id = 'tab-' + id;
    b.append(el('span', 'tab-icon', icon), el('span', null, label));
    b.onclick = () => switchTab(id);
    return b;
  };
  tabBar.append(mkTab('chat', '💬', '微信'), mkTab('contacts', '👤', '通讯录'), mkTab('moments', '📷', '发现'));
  page.appendChild(tabBar);

  await Promise.all([loadSessions(sessionList), loadContacts(), loadMoments()]);
  showMobileTab('chat');
}

function showMobileTab(tab) {
  state.tab = tab;
  const chat = document.getElementById('chat-page');
  const contacts = document.getElementById('contact-page');
  const moments = document.getElementById('moments-page');
  const isMobile = window.innerWidth <= 767;
  const setTab = (id, active) => { const b = document.getElementById('tab-' + id); if (b) b.classList.toggle('active', active); };
  setTab('chat', tab === 'chat'); setTab('contacts', tab === 'contacts'); setTab('moments', tab === 'moments');

  if (isMobile) {
    chat.classList.remove('hidden-mobile');
    contacts.classList.toggle('hidden', tab !== 'contacts');
    moments.classList.toggle('hidden', tab !== 'moments');
    if (tab === 'contacts') contacts.classList.remove('hidden-mobile');
    if (tab === 'moments') moments.classList.remove('hidden-mobile');
  }
}

function switchTab(tab) {
  if (tab === 'chat') {
    showSessionListMobile();
    return;
  }
  if (state.tab === tab) return;
  state.tab = tab;
  showMobileTab(tab);
}

function showSessionListMobile() {
  state.currentSession = null;
  const chat = document.getElementById('chat-page');
  if (!chat) return;
  chat.classList.remove('hidden-mobile');
  chat.querySelector('.mobile-chat-header').classList.add('hidden');
  chat.querySelector('.nav-bar').classList.remove('hidden');
  chat.querySelector('.nav-bar').querySelector('.chat-title').textContent = '微信';
  document.getElementById('contact-page').classList.add('hidden');
  document.getElementById('moments-page').classList.add('hidden');
  chat.querySelector('.message-list').innerHTML = '';
  chat.querySelector('.message-list').appendChild(el('div', 'empty-tip', '选择会话开始查看'));
  showMobileTab('chat');
}

/* ── 会话 ─────────────────────────── */

async function loadSessions(sessionList) {
  try {
    const sessions = await API.get(`/api/web/${state.wxid}/sessions`);
    state.sessions = sessions;
    sessionList.innerHTML = '';
    if (!sessions.length) sessionList.appendChild(el('div', 'empty-tip', '暂无会话'));
    for (const s of sessions) {
      const item = el('div', 'session-item');
      item.dataset.username = s.username;
      const avatarWrap = el('div', 'session-avatar-wrap');
      const avatar = el('div', 'session-avatar', (s.displayName || '?').slice(0, 1));
      avatarWrap.appendChild(avatar);
      const info = el('div', 'session-info');
      info.appendChild(el('div', 'session-name', s.displayName || s.username));
      info.appendChild(el('div', 'session-summary', s.summary || ''));
      item.append(avatarWrap, info, el('div', 'session-time', fmtTime(s.lastTimestamp)));
      item.onclick = () => openSession(s.username);
      sessionList.appendChild(item);
    }
  } catch (e) {
    sessionList.innerHTML = '';
    sessionList.appendChild(el('div', 'empty-tip', e.message));
  }
}

function openSession(username) {
  const session = state.sessions.find((s) => s.username === username);
  if (!session) return;
  state.currentSession = session;
  state.messageBefore = null;
  state.hasMoreMessages = true;
  state.searchQuery = '';
  const searchBox = document.querySelector('.chat-search');
  if (searchBox) searchBox.value = '';

  const chat = document.getElementById('chat-page');
  chat.classList.remove('hidden-mobile');
  const mobileHeader = chat.querySelector('.mobile-chat-header');
  mobileHeader.classList.remove('hidden');
  const navBar = chat.querySelector('.nav-bar');
  navBar.classList.add('hidden');
  mobileHeader.querySelector('.chat-title').textContent = session.displayName || session.username;

  // 高亮侧栏
  document.querySelectorAll('.session-item').forEach((it) => {
    it.classList.toggle('active', it.dataset.username === username);
  });

  const list = chat.querySelector('.message-list');
  list.innerHTML = '';
  loadMoreMessages(list);
  list.addEventListener('scroll', () => {
    if (list.scrollTop < 40 && state.hasMoreMessages && !state.loadingMessages) loadMoreMessages(list);
  }, { passive: true });
}

async function loadMoreMessages(list) {
  if (!state.currentSession || state.loadingMessages) return;
  state.loadingMessages = true;
  const searching = !!state.searchQuery;
  const q = new URLSearchParams({ session: state.currentSession.username, limit: '50' });
  if (searching) {
    q.set('q', state.searchQuery);
    q.set('includeRevoked', state.revokeMode === 'original' ? 'true' : 'false');
  } else {
    q.set('revoke', state.revokeMode);
  }
  if (state.messageBefore) q.set('before', String(state.messageBefore));
  try {
    const page = await API.get(`/api/web/${state.wxid}/${searching ? 'search' : 'messages'}?${q}`);
    const messages = page.messages.filter((m) => !(state.revokeMode === 'hide' && m.isRevoke));
    if (!messages.length) {
      state.hasMoreMessages = false;
      if (!list.childElementCount) {
        list.appendChild(el('div', 'empty-tip', searching ? '无匹配消息' : '暂无消息'));
      }
      return;
    }
    state.messageBefore = page.nextBefore;
    const frag = document.createDocumentFragment();
    const shouldStick = list.scrollTop < 40;
    for (const m of messages) frag.appendChild(renderMessage(m));
    list.insertBefore(frag, list.firstChild);
    if (shouldStick) list.scrollTop = list.scrollHeight - list.clientHeight;
  } catch (e) { /* 静默 */ }
  finally { state.loadingMessages = false; }
}

/** 搜索词/撤回模式变化后重载当前会话列表。 */
function reloadMessages() {
  const list = document.querySelector('.message-list');
  if (!list || !state.currentSession) return;
  state.messageBefore = null;
  state.hasMoreMessages = true;
  list.innerHTML = '';
  loadMoreMessages(list);
}

function renderMessage(m) {
  const row = el('div', 'msg-row' + (m.isSend ? ' mine' : ''));
  const avatar = el('div', 'msg-avatar');
  avatar.appendChild(el('img', null)).src = `data:image/svg+xml,${encodeURIComponent(
    `<svg xmlns="http://www.w3.org/2000/svg" width="38" height="38"><rect width="38" height="38" fill="#D8D8D8"/><text x="19" y="26" font-size="16" text-anchor="middle" fill="#fff">${esc((m.sender || '?').slice(0, 1))}</text></svg>`)}`;
  const body = el('div', 'msg-body');

  if (m.isRevoke) {
    // 防撤回:原文 + 灰色"已撤回"标记
    const bubble = el('div', 'msg-revoked');
    if (m.revokeOriginal) {
      bubble.appendChild(el('div', 'revoke-original', m.revokeOriginal));
    }
    bubble.appendChild(el('div', 'revoke-tag', '已撤回'));
    body.appendChild(bubble);
  } else if (m.localType === 1) {
    body.appendChild(el('div', 'msg-bubble', m.content || ''));
  } else if (m.localType === 3 && m.imageMd5) {
    const bubble = el('div', 'msg-bubble');
    const img = el('img', 'msg-image');
    img.src = API.authUrl(state.wxid,
      `/api/web/${state.wxid}/image?session=${encodeURIComponent(state.currentSession.username)}&md5=${m.imageMd5}&t=${m.createTime}`);
    img.onclick = () => showLightbox(img.src);
    bubble.appendChild(img);
    body.appendChild(bubble);
  } else if (m.localType === 43 && m.videoMd5) {
    const bubble = el('div', 'msg-bubble');
    const video = el('video');
    video.controls = true; video.preload = 'metadata';
    video.src = API.authUrl(state.wxid,
      `/api/web/${state.wxid}/video?md5=${m.videoMd5}&t=${m.createTime}`);
    bubble.appendChild(video);
    body.appendChild(bubble);
  } else if (m.localType === 49) {
    const bubble = el('div', 'msg-bubble');
    const title = extractXmlValue(m.content, 'title');
    const des = extractXmlValue(m.content, 'des') || extractXmlValue(m.content, 'description');
    if (title) bubble.appendChild(el('div', 'msg-link-title', title));
    if (des) bubble.appendChild(el('div', 'msg-link-des', des));
    if (!title && !des) bubble.appendChild(el('div', null, '[链接]'));
    body.appendChild(bubble);
  } else if (m.localType === 10000 || m.localType === 10002) {
    body.appendChild(el('div', 'msg-sys', extractXmlValue(m.content, 'replacemsg') || m.content || ''));
  } else if (m.content && m.content.trim()) {
    body.appendChild(el('div', 'msg-bubble', m.content.slice(0, 300)));
  } else {
    body.appendChild(el('div', 'msg-bubble', '[消息]'));
  }

  if (!m.isSend && m.sender && m.sender !== state.currentSession.username) {
    body.insertBefore(el('div', 'msg-sender', m.sender), body.firstChild);
  }
  body.appendChild(el('div', 'msg-time', fmtDay(m.createTime)));
  row.append(avatar, body);
  return row;
}

function extractXmlValue(xml, tag) {
  const m = new RegExp(`<${tag}>([\\s\\S]*?)</${tag}>`, 'i').exec(xml || '');
  return m ? m[1].trim() : null;
}

function showLightbox(src) {
  const box = el('div', 'lightbox');
  const img = el('img');
  img.src = src;
  box.appendChild(img);
  box.onclick = () => box.remove();
  document.body.appendChild(box);
}

/* ── 通讯录 ─────────────────────────── */

async function loadContacts() {
  const page = document.getElementById('contact-page');
  try {
    const contacts = await API.get(`/api/web/${state.wxid}/contacts`);
    state.contacts = contacts;
    page.innerHTML = '';
    page.appendChild(el('div', 'contact-count', `共 ${contacts.length} 位联系人`));
    for (const c of contacts) {
      const item = el('div', 'contact-item');
      const avatar = el('div', 'avatar', (c.displayName || '?').slice(0, 1));
      item.append(avatar, el('div', 'contact-name', c.displayName));
      page.appendChild(item);
    }
  } catch (e) {
    page.appendChild(el('div', 'empty-tip', e.message));
  }
}

/* ── 朋友圈 ─────────────────────────── */

async function loadMoments() {
  const page = document.getElementById('moments-page');
  try {
    const moments = await API.get(`/api/web/${state.wxid}/moments?limit=20`);
    page.innerHTML = '';
    if (!moments.length) { page.appendChild(el('div', 'empty-tip', '暂无朋友圈数据')); return; }
    for (const m of moments) page.appendChild(renderMoment(m));
    state.momentBefore = moments[moments.length - 1].tid;
    page.addEventListener('scroll', async () => {
      if (page.scrollTop + page.clientHeight > page.scrollHeight - 80 && state.momentBefore) {
        const more = await API.get(`/api/web/${state.wxid}/moments?before=${state.momentBefore}&limit=20`);
        if (!more.length) { state.momentBefore = null; return; }
        for (const m of more) page.appendChild(renderMoment(m));
        state.momentBefore = more[more.length - 1].tid;
      }
    }, { passive: true });
  } catch (e) {
    page.appendChild(el('div', 'empty-tip', e.message));
  }
}

function renderMoment(m) {
  const card = el('div', 'moment-card');
  const head = el('div', 'moment-head');
  const avatar = el('div', 'avatar', (m.userName || '?').slice(0, 1));
  const meta = el('div', null);
  meta.appendChild(el('div', 'moment-name', m.userName));
  meta.appendChild(el('div', 'moment-time', fmtTime(m.tid ? (m.tid >> 23) / 1000 : 0)));
  head.append(avatar, meta);
  card.appendChild(head);
  if (m.text) card.appendChild(el('div', 'moment-text', m.text));
  if (m.urls && m.urls.length) {
    const grid = el('div', 'moment-images');
    for (const url of m.urls.slice(0, 9)) {
      const img = el('img');
      img.src = url;
      img.onerror = () => img.remove();
      img.onclick = () => showLightbox(url);
      grid.appendChild(img);
    }
    card.appendChild(grid);
  }
  return card;
}

/* ── 路由 ─────────────────────────── */

function route() {
  const hash = location.hash || '#/login';
  if (hash.startsWith('#/setup') || hash.startsWith('#/login')) {
    renderAuth();
  } else if (hash.startsWith('#/accounts')) {
    if (!API.token) { location.hash = '#/login'; return; }
    renderAccounts();
  } else if (hash.startsWith('#/clients')) {
    if (!API.token) { location.hash = '#/login'; return; }
    renderClients();
  } else if (hash.startsWith('#/main/')) {
    if (!API.token) { location.hash = '#/login'; return; }
    renderMain();
  } else {
    location.hash = '#/login';
  }
}

window.addEventListener('hashchange', route);
window.addEventListener('resize', () => {
  if (state.tab === 'chat') showMobileTab('chat');
});
route();
