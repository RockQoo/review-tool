// 화면 점검용: 헤드리스 Edge 를 CDP 로 조종해 클릭하고 스크린샷을 남긴다(외부 패키지 없음, Node 22+).
//   node tools/ui-check.mjs [url] [출력폴더]
import { spawn, spawnSync } from 'node:child_process';
import { mkdirSync, writeFileSync, mkdtempSync, rmSync, readdirSync, readFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const url = process.argv[2] ?? 'http://127.0.0.1:5057/';
const outDir = process.argv[3] ?? 'data/ui-check';
mkdirSync(outDir, { recursive: true });

const browsers = [
  'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe',
  'C:/Program Files/Google/Chrome/Application/chrome.exe',
];
const port = 9300 + Math.floor(Math.random() * 600);
const profile = mkdtempSync(join(tmpdir(), 'rt-ui-'));
const proc = spawn(browsers[0], [
  '--headless=new', `--remote-debugging-port=${port}`, `--user-data-dir=${profile}`,
  '--window-size=1600,1000', '--force-device-scale-factor=1', 'about:blank',
], { stdio: 'ignore' });

const sleep = ms => new Promise(r => setTimeout(r, ms));
let target;
for (let i = 0; i < 50 && !target; i++) {
  await sleep(200);
  try {
    const list = await (await fetch(`http://127.0.0.1:${port}/json`)).json();
    target = list.find(t => t.type === 'page');
  } catch { /* 아직 안 뜸 */ }
}
if (!target) throw new Error('브라우저 연결 실패');

const ws = new WebSocket(target.webSocketDebuggerUrl);
await new Promise(r => ws.addEventListener('open', r, { once: true }));
let id = 0;
const pending = new Map();
const consoleErrors = [];
ws.addEventListener('message', ev => {
  const msg = JSON.parse(ev.data);
  if (msg.id && pending.has(msg.id)) { pending.get(msg.id)(msg); pending.delete(msg.id); }
  if (msg.method === 'Runtime.exceptionThrown') consoleErrors.push(msg.params.exceptionDetails.text);
  if (msg.method === 'Runtime.consoleAPICalled' && msg.params.type === 'error')
    consoleErrors.push(msg.params.args.map(a => a.value ?? a.description).join(' '));
});
const send = (method, params = {}) => new Promise(r => { const i = ++id; pending.set(i, r); ws.send(JSON.stringify({ id: i, method, params })); });
const evaluate = async expr => (await send('Runtime.evaluate', { expression: expr, returnByValue: true, awaitPromise: true })).result?.result?.value;
const shot = async name => {
  const r = await send('Page.captureScreenshot', { format: 'png' });
  writeFileSync(join(outDir, name + '.png'), Buffer.from(r.result.data, 'base64'));
  console.log('screenshot', name);
};
const waitFor = async (expr, ms = 15000) => {
  for (let t = 0; t < ms; t += 200) { if (await evaluate(expr)) return true; await sleep(200); }
  throw new Error('대기 실패: ' + expr);
};
const click = async (selector, text) => {
  const ok = await evaluate(`(() => {
    const els = [...document.querySelectorAll(${JSON.stringify(selector)})];
    const el = ${text ? `els.find(e => e.textContent.includes(${JSON.stringify(text)}))` : 'els[0]'};
    if (!el) return false; el.click(); return true; })()`);
  if (!ok) throw new Error(`클릭 대상 없음: ${selector} ${text ?? ''}`);
  await sleep(400);
};

await send('Runtime.enable');
await send('Page.enable');
await send('Emulation.setFocusEmulationEnabled', { enabled: true });   // 헤드리스는 포커스가 없어 클립보드가 막힌다
await send('Browser.grantPermissions', { origin: new URL(url).origin, permissions: ['clipboardReadWrite', 'clipboardSanitizedWrite'] });
await send('Emulation.setDeviceMetricsOverride', { width: 1600, height: 1000, deviceScaleFactor: 1, mobile: false });
await send('Page.navigate', { url });
// 대화형 연결(SignalR)이 붙을 때까지
await waitFor(`!!document.querySelector('.entries .entry')`);
await sleep(1500);
await shot('1-home');

await click('.entries .entry', 'C2ZMove');
await waitFor(`!!document.querySelector('.tree .row')`);
await shot('2-entry-C2ZMove');

// 트리에서 Zone::Fanout 을 누르면 스택에 이어 붙는다
await click('.tree .row', 'Fanout');
await waitFor(`document.querySelectorAll('.frame').length >= 2`);
await shot('3-tree-click-Fanout');

// 코드 줄 클릭으로 한 단계 더(Fanout 안의 PushMsg)
const pushed = await evaluate(`(() => {
  const frames = [...document.querySelectorAll('.frame')];
  const last = frames[frames.length - 1];
  const line = [...last.querySelectorAll('.line.call')].find(l => l.textContent.includes('PushMsg'));
  if (!line) return false; line.click(); return true; })()`);
console.log('code line click', pushed);
await sleep(600);
const chip = await evaluate(`(() => { const c = [...document.querySelectorAll('.callees .chip')].find(c => !c.disabled && c.textContent.includes('PushMsg')); if (c) { c.click(); return true; } return false; })()`);
console.log('chip click', chip);
await sleep(600);
const frames = await evaluate(`[...document.querySelectorAll('.frame .fname')].map(e => e.textContent)`);
console.log('frames', frames);
await shot('4-code-line-click');

// 신선도 배지와 변경 영향: 마지막 칸(PushMsg)에서 "영향" → 영향받는 진입점 목록 → 하나를 누르면 그 경로가 스택으로
console.log('freshness', await evaluate(`document.querySelector('.fresh')?.textContent.trim()`));
await evaluate(`(() => { const f = [...document.querySelectorAll('.frame')].pop(); [...f.querySelectorAll('button')].find(b => b.textContent.includes('영향')).click(); })()`);
await waitFor(`!!document.querySelector('.impact')`);
console.log('impact', await evaluate(`document.querySelector('.impact .frame-head').textContent.replace(/\\s+/g, ' ').trim()`));
await shot('4b-impact');
await evaluate(`[...document.querySelectorAll('.impact-list button')].find(b => b.textContent.includes('C2ZChat'))?.click()`);
await sleep(600);
console.log('frames after impact', await evaluate(`[...document.querySelectorAll('.frame .fname')].map(e => e.textContent)`));
await evaluate(`[...document.querySelectorAll('.impact button')].find(b => b.textContent.includes('닫기')).click()`);
await sleep(300);

// 전후 비교 패널
await click('.meta button', '비교');
await waitFor(`!!document.querySelector('.compare')`);
console.log('compare', await evaluate(`document.querySelector('.compare').textContent.replace(/\\s+/g, ' ').trim().slice(0, 160)`));
await shot('4c-compare');
await click('.compare button', '닫기');

// 문맥 복사 · AI 에게 질문 (실제 전송은 UI_ASK=1 일 때만: 비용이 들고 답이 매번 다르다)
await click('.flow-tools button', '문맥 복사');
await waitFor(`!!document.querySelector('.flow-tools .flow-note')`);
console.log('copy', await evaluate(`document.querySelector('.flow-tools .flow-note').textContent.trim()`));
console.log('clipboard', await evaluate(`navigator.clipboard.readText().then(t => t.split('\\n').slice(0, 6).join(' / ')).catch(e => 'read 실패 ' + e)`));
await click('.flow-tools button', 'AI 에게 질문');
await waitFor(`!!document.querySelector('.ask')`);
console.log('ask', await evaluate(`[...document.querySelectorAll('.ask select option')].map(o => o.textContent).join(',') || document.querySelector('.ask .note')?.textContent`));
await click('.ask .preset', '설명');
await sleep(300);
await shot('4d-ask');
if (process.env.UI_ASK === '1') {
  if (process.env.UI_ASK_AI) {   // claude | codex
    await evaluate(`(() => { const s = document.querySelector('.ask select'); s.value = ${JSON.stringify(process.env.UI_ASK_AI)}; s.dispatchEvent(new Event('change', { bubbles: true })); })()`);
    await sleep(300);
  }
  await click('.ask button.primary', '보내기');
  await waitFor(`!!document.querySelector('.ask button.primary') && !!document.querySelector('.answer-text')?.textContent.trim()`, 300000);
  console.log('answer', await evaluate(`document.querySelector('.answer-text').textContent.trim().slice(0, 300)`));
  console.log('answer error', await evaluate(`document.querySelector('.answer .note')?.textContent ?? null`));
  await shot('4e-answer');
}
await click('.flow-tools button', 'AI 에게 질문');

// 노드 보기: 아이콘으로 전환 → 그래프의 Fanout 노드를 누르면 코드 스택이 진입점→Fanout 으로 바뀐다
await evaluate(`document.querySelector('.views button[title="노드 보기"]').click()`);
await waitFor(`!!document.getElementById('graph-canvas')?._cy`);
await sleep(800);
await shot('6-graph');
const tapped = await evaluate(`(() => {
  const cy = document.getElementById('graph-canvas')._cy;
  const n = cy.nodes().filter(n => n.data('label') === 'Zone::Fanout')[0];
  if (!n) return false; n.emit('tap'); return true; })()`);
console.log('graph node tap', tapped);
await sleep(800);
console.log('frames after tap', await evaluate(`[...document.querySelectorAll('.frame .fname')].map(e => e.textContent)`));
console.log('graph nodes', await evaluate(`document.getElementById('graph-canvas')._cy.nodes().length`),
  'highlighted', await evaluate(`document.getElementById('graph-canvas')._cy.$('.onpath, .current').length`));
await shot('7-graph-tap');

await evaluate(`document.querySelector('.views button[title^="노드 크게"]').click()`);
await waitFor(`document.querySelector('.panes.mode-wide') && !!document.getElementById('graph-canvas')?._cy`);
await sleep(800);
await shot('8-wide');

// 3단계 보기: 패킷 여정 → 받는 곳을 누르면 코드 스택이 열림 / 흐름 요약 / 전체 흐름도 / 클래스 다이어그램
await evaluate(`document.querySelector('.views button[title^="패킷 여정"]').click()`);
await waitFor(`!!document.querySelector('.journey h3')`);
console.log('journey chains', await evaluate(`[...document.querySelectorAll('.chain')].map(c => c.innerText.replace(/\\s+/g, ' ').trim()).slice(0, 4)`));
console.log('journey out', await evaluate(`document.querySelectorAll('.j-tree li').length`));
await shot('11-journey');
const opened = await evaluate(`(() => { const b = [...document.querySelectorAll('.chain .j-station')].find(b => !b.classList.contains('here')); if (!b) return null; b.click(); return b.innerText; })()`);
await sleep(500);
console.log('journey open', opened, '→ frames', await evaluate(`[...document.querySelectorAll('.frame .fname')].map(e => e.textContent)`));

await evaluate(`document.querySelector('.views button[title^="흐름 요약"]').click()`);
await waitFor(`!!document.querySelector('.summary')`);
console.log('summary items', await evaluate(`document.querySelectorAll('.summary-list li').length`),
  'tags', await evaluate(`[...document.querySelectorAll('.tag-chip')].map(t => t.innerText)`));
await shot('12-summary');

await evaluate(`document.querySelector('.views button[title^="전체 흐름도"]').click()`);
await waitFor(`!!document.getElementById('map-canvas')?._cy`);
await sleep(800);
console.log('map', await evaluate(`(() => { const cy = document.getElementById('map-canvas')._cy; return { nodes: cy.nodes().length, packets: cy.edges('.packet').length, on: cy.nodes('.on').length }; })()`));
await shot('13-map');
await evaluate(`(() => { const cy = document.getElementById('map-canvas')._cy; cy.nodes('.on').filter(n => !n.hasClass('process'))[0]?.emit('tap'); })()`);
await waitFor(`!!document.querySelector('.map-info')`, 5000);
await shot('13b-map-info');

await evaluate(`document.querySelector('.views button[title^="클래스 다이어그램"]').click()`);
await waitFor(`!!document.getElementById('map-canvas')?._cy && document.getElementById('map-canvas')._cy.nodes('.uml').length > 0`);
await sleep(800);
console.log('classes', await evaluate(`(() => { const cy = document.getElementById('map-canvas')._cy; return { classes: cy.nodes().length, inherit: cy.edges('.inherit').length }; })()`));
await shot('14-classes');

// 4단계: 점검 규칙 → 지적을 누르면 경로가 코드 스택으로 열리고 근거 줄이 표시됨
await evaluate(`document.querySelector('.views button[title^="점검 규칙"]').click()`);
await waitFor(`!!document.querySelector('.rule-table')`);
console.log('checks rules', await evaluate(`[...document.querySelectorAll('.rule-table tbody tr')].map(r => r.innerText.replace(/\\s+/g, ' ').trim())`));
console.log('checks findings', await evaluate(`document.querySelectorAll('.finding-list > li').length`));
await shot('15-checks');
if (await evaluate(`!!document.querySelector('.finding-row')`)) {
  await click('.finding-row');
  console.log('checks open → frames', await evaluate(`[...document.querySelectorAll('.frame .fname')].map(e => e.textContent)`),
    'flagged', await evaluate(`document.querySelectorAll('.line.flag').length`));
  await shot('15b-checks-open');
}
await evaluate(`document.querySelector('.views button[title="트리 보기"]').click()`);

// 5단계: 공유 보고서(기본은 소스 본문·절대 경로 뺌)
await click('button.icon-btn', '보고서');
await waitFor(`!!document.querySelector('.report')`);
await click('.report .compare-bar button.link', '만들기');
await waitFor(`!!document.querySelector('.report-text')`);
console.log('report', await evaluate(`(() => { const t = document.querySelector('.report-text').textContent; return { chars: t.length, head: t.split('\\n')[0], hasCodeFence: t.includes('\`\`\`\\nvoid ') }; })()`));
await shot('16-report');
await click('.report .compare-bar button.close');

// 8단계: 트레일 — 코드 스택 첫 칸에서 시작 → 같은 노드에서 이름 둘(형제) → 다시 누르면 그 자식으로 → 깊이(호출 있는 자식으로,
// 막히면 돌아가 다른 이름) → 누른 자리로 돌아가기 → 키보드 ←/→ → 접기 → 코드 스택 경로를 트레일로 → 만든 트레일 지우기.
// 후보 창이 뜨면(가상 함수·추정) 확실한 것(자기 자신·외부가 아닌 것)을 고른다. 끝에 확인 결과를 한 줄로.
{
const log = (...a) => console.log('[trail]', ...a);
const checks = {};
await evaluate(`document.querySelector('.views button[title="트리 보기"]').click()`);
await sleep(400);
// 코드 스택 첫 칸(진입점)에서 트레일 시작
await evaluate(`[...document.querySelectorAll('.frame')][0].querySelector('.frame-trail').click()`);
await waitFor(`!!document.querySelector('.trail-view .trail-node')`);
const rootId = await evaluate(`document.querySelector('.trail-tree > .trail-node').id`);
log('root', await evaluate(`document.querySelector('#${rootId} .fname').textContent`));
await shot('17-trail-start');

// 노드 본문의 호출 이름(첫 줄 = 시그니처는 빼고, 뒤가 '(' 인 이름)
const callsIn = id => `[...(document.getElementById(${JSON.stringify(id)})?.querySelectorAll(':scope > .trail-code .line:not(:first-child) .tid') ?? [])]
    .filter(t => (t.nextSibling?.textContent ?? '').trimStart().startsWith('('))`;
const kidsOf = id => `document.getElementById(${JSON.stringify(id)}).querySelectorAll(':scope > .trail-children > .trail-node').length`;
const selectedId = () => evaluate(`document.querySelector('.trail-head.selected')?.closest('.trail-node')?.id ?? null`);
// 이름을 누르고: 자식이 늘거나, 후보 창이 뜨면 첫 후보를 고르거나, 이유가 보일 때까지
const follow = async (id, skip = []) => {
  const before = await evaluate(kidsOf(id));
  const text = await evaluate(`(() => { const t = ${callsIn(id)}.find(t => !${JSON.stringify(skip)}.includes(t.textContent)
      && !t.nextSibling?.classList?.contains('trail-badge')); if (!t) return null; t.click(); return t.textContent; })()`);
  if (!text) return { text: null };
  await sleep(400);
  const sel = `#${id}`;
  await waitFor(`(${kidsOf(id)}) > ${before} || !!document.querySelector('${sel} > .trail-candidates') || !!document.querySelector('${sel} > .trail-msg')`, 240000);
  let candidates = null;
  if (await evaluate(`!!document.querySelector('${sel} > .trail-candidates')`)) {
    candidates = await evaluate(`[...document.querySelectorAll('${sel} > .trail-candidates .trail-candidate')].map(c => c.innerText.replace(/\\s+/g, ' ').trim())`);
    await shot('18-trail-candidates');
    await evaluate(`(() => { const cs = [...document.querySelectorAll('${sel} > .trail-candidates .trail-candidate')]; (cs.find(c => !c.innerText.includes('자기 자신') && !c.innerText.includes('외부')) ?? cs[0]).click(); })()`);
    await waitFor(`(${kidsOf(id)}) > ${before}`);
  }
  const msg = await evaluate(`document.querySelector('${sel} > .trail-msg')?.textContent ?? null`);
  return { text, candidates, msg, kids: await evaluate(kidsOf(id)), child: msg ? null : await selectedId() };
};

// 같은 노드에서 둘 → 형제
const a = await follow(rootId);
log('follow 1', a);
const b = await follow(rootId, [a.text]);
log('follow 2', b);
checks.siblings = (await evaluate(kidsOf(rootId))) === 2;
log('root children (형제여야 함)', await evaluate(kidsOf(rootId)),
  'badges', await evaluate(`[...document.querySelectorAll('#${rootId} > .trail-code .trail-badge')].map(b => b.textContent)`));
await shot('19-trail-siblings');

// 같은 이름을 다시 누르면 새로 만들지 않고 그 자식으로 간다
const again = await evaluate(`(() => { const t = [...document.getElementById('${rootId}').querySelectorAll(':scope > .trail-code .tid')].find(t => t.nextSibling?.classList?.contains('trail-badge')); t?.click(); return t?.textContent ?? null; })()`);
await sleep(600);
checks.reclickNoNew = (await evaluate(kidsOf(rootId))) === 2;
log('re-click', again, 'root children', await evaluate(kidsOf(rootId)), 'selected', await evaluate(`document.querySelector('.trail-head.selected .fname')?.textContent`));

// 깊이: 호출이 있는 자식으로 계속 들어간다(최대 6단계)
// 막히면 한 단계 돌아가 다른 이름을 누른다(누른 횟수 상한 40)
let chain = [rootId];
let best = [rootId];
const tried = { [rootId]: [a.text, b.text] };
const dead = new Set();
const maxDepth = Number(process.env.UI_TRAIL_DEPTH ?? 6);
for (let clicks = 0; clicks < 40 && chain.length <= maxDepth && chain.length > 0; ) {
  const cur = chain[chain.length - 1];
  let next = null;
  for (const kid of await evaluate(`[...document.getElementById('${cur}').querySelectorAll(':scope > .trail-children > .trail-node')].map(n => n.id)`)) {
    if (!chain.includes(kid) && !dead.has(kid) && (await evaluate(`${callsIn(kid)}.length`)) > 0) { next = kid; break; }
  }
  if (!next) {
    const r = await follow(cur, tried[cur] ?? []);
    clicks++;
    if (r.text) {
      (tried[cur] ??= []).push(r.text);
      log(`  depth ${chain.length} try`, r.text, r.msg ?? '', r.candidates ? `후보 ${r.candidates.length}: ${r.candidates.slice(0, 3).join(' | ')}` : '');
      continue;   // 붙었으면 위 반복이 그 자식을 고른다
    }
    dead.add(cur);
    chain = chain.slice(0, -1);
    continue;
  }
  chain = [...chain, next];
  if (chain.length > best.length) best = chain;
}
chain = best;
checks.grandchild = chain.length >= 3;
log('chain depth', chain.length - 1, await evaluate(`${JSON.stringify(chain)}.map(id => document.querySelector('#' + id + ' > .trail-head .fname')?.textContent)`));
await shot('20-trail-deep');

// 부모의 누른 자리로 돌아가기(가장 깊은 노드에서)
const deepest = chain[chain.length - 1];
if (chain.length > 1) {
  await evaluate(`document.querySelector('#${deepest} > .trail-from button').click()`);
  await sleep(800);
  log('jump back', await evaluate(`document.querySelector('#${deepest} > .trail-from').innerText.trim()`), '→ open line',
    await evaluate(`document.querySelector('#${chain[chain.length - 2]} > .trail-code .line.open')?.id ?? null`));
  checks.jumpBack = !!(await evaluate(`document.querySelector('#${chain[chain.length - 2]} > .trail-code .line.open')`));
  await shot('21-trail-jump-back');
}

// 키보드: 뿌리 머리에서 → = 첫 자식, 다시 ← = 부모
await evaluate(`document.querySelector('#${rootId} > .trail-head').focus()`);
await evaluate(`document.querySelector('#${rootId} > .trail-head').dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true }))`);
await sleep(600);
checks.keyRight = (await evaluate(`document.activeElement?.closest('.trail-node')?.id`)) !== rootId;
log('key → focus', await evaluate(`document.activeElement?.closest('.trail-node')?.querySelector('.fname')?.textContent ?? null`));
await evaluate(`document.activeElement?.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowLeft', bubbles: true }))`);
await sleep(600);
log('key ← focus', await evaluate(`document.activeElement?.closest('.trail-node')?.querySelector('.fname')?.textContent ?? null`));

// 접기
const first = chain[1] ?? await evaluate(`document.querySelector('#${rootId} > .trail-children > .trail-node')?.id`);
await evaluate(`document.querySelector('#${first} > .trail-head .twisty').click()`);
await sleep(600);
checks.collapse = await evaluate(`(() => { const n = document.getElementById('${first}'); return !n.querySelector(':scope > .trail-code'); })()`);
log('collapsed: code hidden', await evaluate(`(() => { const n = document.getElementById('${first}'); return !n.querySelector(':scope > .trail-code') && !n.querySelector(':scope > .trail-children'); })()`));
await shot('22-trail-collapsed');
await evaluate(`document.querySelector('#${first} > .trail-head .twisty').click()`);
await sleep(400);

// 코드 스택 경로를 트레일로: 트리 보기의 코드 스택(여러 칸) → 한 줄기
const stackNames = await evaluate(`[...document.querySelectorAll('.frame .fname')].map(e => e.textContent)`);
await click('.flow-tools button', '트레일로');
await waitFor(`document.querySelectorAll('.trail-node').length > 0 && document.querySelector('.trail-bar select')?.selectedOptions[0]?.textContent.includes('(' + ${stackNames.length} + ')')`);
const chainNames = await evaluate(`[...document.querySelectorAll('.trail-node > .trail-head .fname')].map(e => e.textContent)`);
checks.stackToTrail = JSON.stringify(chainNames) === JSON.stringify(stackNames);
log('stack → trail', stackNames.length, chainNames);
await shot('23-trail-from-stack');
// 시험으로 만든 트레일 둘을 지운다(대상 data 에 남기지 않음)
for (let i = 0; i < 2; i++) {
  await click('.trail-bar button.trail-delete');
  await click('.trail-bar button.trail-delete-yes');
}
checks.deleted = await evaluate(`!document.querySelector('.trail-node')`);
console.log('trail checks', Object.entries(checks).map(([k, v]) => `${k}=${v ? 'OK' : 'FAIL'}`).join(' '));
await evaluate(`document.querySelector('.views button[title="트리 보기"]').click()`);
await sleep(400);
}

// 대상 추가: 폴더 목록 → 경로 입력 → 설정 제안(저장은 하지 않고 취소)
await click('button.icon-btn', '대상 추가');
await waitFor(`!!document.querySelector('.setup .folders')`);
await shot('9-add-target-drives');
// 설정 제안을 시험할 폴더: 환경 변수, 없으면 targets/ 첫 설정의 root
const firstTarget = readdirSync('targets').find(f => f.endsWith('.json'));
const setupRoot = (process.env.UI_CHECK_TARGET_ROOT
  ?? JSON.parse(readFileSync(join('targets', firstTarget), 'utf8')).root).replaceAll('\\', '\\\\');
await evaluate(`(() => { const i = document.querySelector('.setup input.path'); i.value = '${setupRoot}';
  i.dispatchEvent(new Event('input', { bubbles: true })); })()`);
await sleep(400);
await click('.setup button.primary', '설정 만들기');
await waitFor(`!!document.querySelector('.setup .presets')`, 60000);
console.log('presets', await evaluate(`[...document.querySelectorAll('.setup .preset')].map(p => p.querySelector('b').textContent + ' ' + p.querySelector('.count').textContent + (p.querySelector('input').checked ? ' [x]' : ''))`));
await shot('10-add-target-suggest');
await click('.setup button.link', '취소');
await waitFor(`!document.querySelector('.setup')`);

await send('Emulation.setEmulatedMedia', { features: [{ name: 'prefers-color-scheme', value: 'dark' }] });
await sleep(300);
await shot('5-dark');

console.log('console errors', consoleErrors);
// Browser.close 로 정상 종료를 먼저 부탁하고, 남은 것은 이 실행의 프로필 경로로만 찾아 끈다
// (msedge.exe 는 실행기 프로세스가 곧 끝나서 PID 트리 종료로는 자식이 남는다. 사용자 Edge 는 건드리지 않는다).
try { await Promise.race([send('Browser.close'), sleep(2000)]); } catch { }
ws.close();
await sleep(800);
proc.kill();
if (process.platform === 'win32') {
  const name = profile.split(/[\\/]/).pop();
  spawnSync('powershell', ['-NoProfile', '-Command',
    `Get-CimInstance Win32_Process -Filter "Name='msedge.exe'" | Where-Object { $_.CommandLine -like '*${name}*' } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }`],
    { stdio: 'ignore' });
}
await sleep(500);
try { rmSync(profile, { recursive: true, force: true }); } catch { }
