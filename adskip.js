// 치지직 영상 후원 광고 자동 건너뛰기
// 1) OBS를 --remote-debugging-port=9222 로 실행
// 2) node adskip.js "<치지직 채팅후원/구독 알림 URL>"   (한 번 넣으면 config.json에 저장, 다음부턴 node adskip.js)
//
// 동작: OBS 브라우저 소스 중 그 링크를 찾아 연결 → 위젯 안에 유튜브 플레이어(영상 후원)가 뜨는 순간 감지
//       → 플레이어 안에 감시자를 심어 광고/건너뛰기 버튼이 나타날 때만 알림 → 실제 마우스 클릭으로 건너뛰기
//       (평소엔 이벤트만 기다리므로 주기적 검사 없음. OBS 쪽 소스를 찾을 때만 5초 간격 확인)
'use strict';
const fs = require('fs');
const path = require('path');

const PORT = Number(process.env.OBS_DEBUG_PORT || 9222);
const BASE = `http://127.0.0.1:${PORT}`;
const CONFIG = path.join(__dirname, 'config.json');
const FIND_INTERVAL_MS = 5000;
const YT_EMBED = /^https:\/\/www\.youtube(-nocookie)?\.com\/embed\//;
const SKIP_SEL = '.ytp-skip-ad-button, .ytp-ad-skip-button, .ytp-ad-skip-button-modern, button[id^="skip-button"]';
const WORLD = 'chzzk_adskip';
const BINDING = '__chzzkAdskip';

// ---------- 설정 ----------
let link = process.argv[2] || '';
if (link) fs.writeFileSync(CONFIG, JSON.stringify({ link }, null, 2));
else if (fs.existsSync(CONFIG)) link = JSON.parse(fs.readFileSync(CONFIG, 'utf8')).link || '';

const norm = (u) => (u || '').split('#')[0].replace(/\/+$/, '');
const mask = (u) => u.replace(/[A-Za-z0-9_-]{12,}/g, (m) => m.slice(0, 4) + '****');
const isWidget = (url) => (link ? norm(url).startsWith(norm(link)) : /chzzk\.naver\.com/.test(url));
const log = (...a) => console.log(new Date().toLocaleTimeString('ko-KR'), ...a);

// 유튜브 플레이어 안(격리된 영역)에 심는 감시자: DOM이 바뀔 때만 확인하고, 필요할 때만 프로그램에 알림
const WATCHER_JS = `(() => {
  if (window.__installed) return;
  window.__installed = true;
  const SEL = ${JSON.stringify(SKIP_SEL)};
  let wasAd = false, timer = null, lastSkip = 0;
  const notify = (ev) => ${BINDING}(ev);
  const check = () => {
    timer = null;
    const p = document.querySelector('#movie_player, .html5-video-player');
    const ad = !!(p && p.classList.contains('ad-showing'));
    if (ad !== wasAd) { wasAd = ad; notify(ad ? 'ad-start' : 'ad-end'); }
    const b = document.querySelector(SEL);
    if (b && b.offsetParent !== null && Date.now() - lastSkip > 1500) { lastSkip = Date.now(); notify('skip'); }
  };
  new MutationObserver(() => { if (!timer) timer = setTimeout(check, 150); })
    .observe(document.documentElement, { subtree: true, childList: true, attributes: true, attributeFilter: ['class', 'style'] });
  check();
})()`;

// ---------- CDP 연결 ----------
let ws = null;
let msgId = 0;
const pending = new Map();
const children = new Map();   // 자식 세션(별도 프로세스 iframe) → { parent, targetId }
const contexts = new Map();   // `${session}|${contextId}` → { session, frameId, attempts }
let skippedTotal = 0;

function send(method, params = {}, sessionId) {
  const id = ++msgId;
  const msg = { id, method, params };
  if (sessionId) msg.sessionId = sessionId;
  ws.send(JSON.stringify(msg));
  return new Promise((ok, fail) => {
    pending.set(id, { ok, fail });
    setTimeout(() => { if (pending.delete(id)) fail(new Error('timeout ' + method)); }, 5000);
  });
}

async function prepareSession(sessionId) {
  await send('Page.enable', {}, sessionId);
  await send('Runtime.enable', {}, sessionId);
  await send('Runtime.addBinding', { name: BINDING, executionContextName: WORLD }, sessionId);
  await send('Target.setAutoAttach', { autoAttach: true, waitForDebuggerOnStart: false, flatten: true }, sessionId)
    .catch(() => {});
  const { frameTree } = await send('Page.getFrameTree', {}, sessionId);
  (function walk(t) {
    if (YT_EMBED.test(t.frame.url)) installWatcher(sessionId, t.frame.id);
    (t.childFrames || []).forEach(walk);
  })(frameTree);
}

async function installWatcher(sessionId, frameId) {
  try {
    const { executionContextId } = await send('Page.createIsolatedWorld', { frameId, worldName: WORLD }, sessionId);
    contexts.set(`${sessionId || ''}|${executionContextId}`, { sessionId, frameId, attempts: 0 });
    await send('Runtime.evaluate', { expression: WATCHER_JS, contextId: executionContextId }, sessionId);
    log('🎬 영상 후원 플레이어 감지 → 광고 감시 시작');
  } catch (e) {
    if (process.env.DEBUG) log('감시자 설치 실패', e.message);
  }
}

// 자식 세션 화면 위치를 최상위 페이지 좌표로 환산
async function offsetOf(sessionId) {
  const info = children.get(sessionId);
  if (!info) return { x: 0, y: 0 };
  const base = await offsetOf(info.parent);
  const { backendNodeId } = await send('DOM.getFrameOwner', { frameId: info.targetId }, info.parent);
  const { model } = await send('DOM.getBoxModel', { backendNodeId }, info.parent);
  return { x: base.x + model.content[0], y: base.y + model.content[1] };
}

async function skip(ctxKey) {
  const c = contexts.get(ctxKey);
  if (!c) return;
  const contextId = Number(ctxKey.split('|')[1]);
  const { result } = await send('Runtime.evaluate',
    { expression: `document.querySelector(${JSON.stringify(SKIP_SEL)})`, contextId }, c.sessionId);
  if (!result.objectId) return;
  c.attempts++;
  let how = 'js';
  if (c.attempts === 1) {
    // 1차: 실제 마우스 클릭 (유튜브가 신뢰하는 입력)
    try {
      const { model } = await send('DOM.getBoxModel', { objectId: result.objectId }, c.sessionId);
      const q = model.content;
      const off = await offsetOf(c.sessionId);
      const x = off.x + (q[0] + q[2] + q[4] + q[6]) / 4;
      const y = off.y + (q[1] + q[3] + q[5] + q[7]) / 4;
      for (const type of ['mouseMoved', 'mousePressed', 'mouseReleased']) {
        await send('Input.dispatchMouseEvent', { type, x, y, button: 'left', clickCount: 1 });
      }
      how = 'mouse';
    } catch { how = 'js'; }
  }
  if (how === 'js') {
    // 2차 이후(마우스 클릭이 안 먹혔을 때): 스크립트 클릭
    await send('Runtime.callFunctionOn',
      { objectId: result.objectId, functionDeclaration: 'function(){this.click()}' }, c.sessionId);
  }
  skippedTotal++;
  log(`⏭  광고 건너뛰기 (${how === 'mouse' ? '마우스' : '스크립트'} 클릭) - 누적 ${skippedTotal}개`);
}

function onEvent(m) {
  const sid = m.sessionId;
  const p = m.params;
  switch (m.method) {
    case 'Target.attachedToTarget':
      children.set(p.sessionId, { parent: sid, targetId: p.targetInfo.targetId });
      prepareSession(p.sessionId).catch(() => {});
      break;
    case 'Target.detachedFromTarget':
      children.delete(p.sessionId);
      for (const [k, c] of contexts) if (c.sessionId === p.sessionId) contexts.delete(k);
      break;
    case 'Page.frameNavigated':
      if (YT_EMBED.test(p.frame.url)) installWatcher(sid, p.frame.id);
      break;
    case 'Runtime.executionContextDestroyed':
      contexts.delete(`${sid || ''}|${p.executionContextId}`);
      break;
    case 'Runtime.bindingCalled': {
      if (p.name !== BINDING) break;
      const key = `${sid || ''}|${p.executionContextId}`;
      const c = contexts.get(key);
      if (p.payload === 'ad-start') { log('📺 광고 시작'); if (c) c.attempts = 0; }
      else if (p.payload === 'ad-end') { log('✅ 광고 끝'); if (c) c.attempts = 0; }
      else if (p.payload === 'skip') skip(key).catch((e) => process.env.DEBUG && log('클릭 실패', e.message));
      break;
    }
  }
}

// ---------- OBS에서 위젯 소스 찾기 ----------
async function findAndConnect() {
  let targets;
  try {
    targets = await (await fetch(`${BASE}/json/list`)).json();
  } catch {
    return false; // OBS 꺼져 있음 / 디버깅 모드 아님
  }
  const t = targets.find((x) => x.type === 'page' && x.webSocketDebuggerUrl && isWidget(x.url));
  if (!t) return false;

  ws = new WebSocket(t.webSocketDebuggerUrl);
  await new Promise((ok, fail) => { ws.onopen = ok; ws.onerror = () => fail(new Error('ws')); });
  ws.onmessage = (e) => {
    const m = JSON.parse(e.data);
    if (m.id) {
      const p = pending.get(m.id);
      if (p) { pending.delete(m.id); m.error ? p.fail(new Error(m.error.message)) : p.ok(m.result); }
    } else onEvent(m);
  };
  ws.onclose = () => {
    log('⚠  위젯 연결 끊김 (OBS 종료/소스 새로고침) - 다시 찾는 중...');
    children.clear(); contexts.clear(); ws = null;
    setTimeout(loop, FIND_INTERVAL_MS);
  };
  log('🔗 OBS 위젯 연결됨 - 영상 후원 대기 중');
  await prepareSession(undefined);
  return true;
}

let warned = false;
async function loop() {
  const ok = await findAndConnect().catch(() => false);
  if (ok) return;
  if (!warned) {
    warned = true;
    log(`OBS에서 위젯을 찾는 중... (OBS가 --remote-debugging-port=${PORT} 로 켜져 있고, 그 링크가 브라우저 소스에 있어야 함)`);
  }
  setTimeout(loop, FIND_INTERVAL_MS);
}

log(`치지직 광고 자동 건너뛰기 시작 | 링크: ${link ? mask(link) : '(미지정 - 모든 치지직 소스)'} | Ctrl+C 종료`);
loop();
