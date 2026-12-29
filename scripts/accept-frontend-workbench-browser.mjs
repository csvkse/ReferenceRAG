#!/usr/bin/env node
/**
 * ReferenceRAG 前端工作台真机浏览器自动化验收脚本（纯 Node 22 原生 CDP，零第三方依赖）
 *
 * 验收项：
 * 1. 登录 pfd71 LWT 并打开 /plugins/reference-rag/#/chat
 * 2. 捕获全量 Runtime.exceptionThrown / console.error
 * 3. 桌面端 (1440x900) 与移动端 (375x812) 视口横向溢出检测 (scrollWidth <= innerWidth + 2)
 * 4. 依次点击打开 4 大工作台抽屉：范围分析 / 多维探索 / 定时任务 / 规则中心
 * 5. 在「规则中心」内点击「试跑匹配」验证前后端真实交互，并检查抽屉在窄屏下是否超出视口宽度
 */

const CDP_HTTP = process.env.CDP_HTTP || 'http://127.0.0.1:18093';
const BASE_URL = process.env.LWT_BASE_URL || 'http://127.0.0.1:5272';
const ADMIN_PASS = process.env.WEB_ADMIN_PASSWORD || '';

class CdpClient {
  constructor(wsUrl) {
    this.ws = new WebSocket(wsUrl);
    this.id = 0;
    this.pending = new Map();
    this.events = [];
  }
  async connect() {
    await new Promise((res, rej) => {
      this.ws.addEventListener('open', res, { once: true });
      this.ws.addEventListener('error', rej, { once: true });
    });
    this.ws.addEventListener('message', (ev) => {
      const msg = JSON.parse(ev.data.toString());
      if (msg.id && this.pending.has(msg.id)) {
        const { res, rej } = this.pending.get(msg.id);
        this.pending.delete(msg.id);
        if (msg.error) rej(new Error(msg.error.message));
        else res(msg.result);
      } else if (msg.method) {
        this.events.push(msg);
      }
    });
  }
  send(method, params = {}) {
    const id = ++this.id;
    return new Promise((res, rej) => {
      this.pending.set(id, { res, rej });
      this.ws.send(JSON.stringify({ id, method, params }));
    });
  }
  async eval(expression) {
    const r = await this.send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true });
    if (r.exceptionDetails) throw new Error(r.exceptionDetails.text || 'JS eval error');
    return r.result?.value;
  }
  close() { try { this.ws.close(); } catch {} }
}

async function sleep(ms) { return new Promise(r => setTimeout(r, ms)); }

async function main() {
  if (!ADMIN_PASS) throw new Error('缺少 WEB_ADMIN_PASSWORD 环境变量');

  // 1. Get JWT token
  const loginRes = await fetch(`${BASE_URL}/api/Auth/Login`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username: process.env.WEB_ADMIN_USER || 'admin', password: ADMIN_PASS })
  });
  const { token } = await loginRes.json();
  if (!token) throw new Error('登录失败，未获取 token');

  // 2. Open isolated browser tab via CDP
  const tab = await (await fetch(`${CDP_HTTP}/json/new?about:blank`, { method: 'PUT' })).json();
  const cdp = new CdpClient(tab.webSocketDebuggerUrl);
  await cdp.connect();

  const report = {
    url: `${BASE_URL}/plugins/reference-rag/chat`,
    pageErrors: [],
    consoleErrors: [],
    drawers: {},
    viewports: {},
    issuesFound: []
  };

  try {
    await cdp.send('Page.enable');
    await cdp.send('Runtime.enable');
    await cdp.send('Emulation.setDeviceMetricsOverride', { width: 1440, height: 900, deviceScaleFactor: 1, mobile: false });

    // Inject LWT auth cookie/localStorage on origin first
    await cdp.send('Page.navigate', { url: `${BASE_URL}/app/` });
    await sleep(1200);
    await cdp.eval(`(() => {
      localStorage.setItem('lwt_token', ${JSON.stringify(token)});
      localStorage.setItem('token', ${JSON.stringify(token)});
      document.cookie = 'lwt_token=' + ${JSON.stringify(token)} + '; path=/';
    })()`);

    // Navigate to ReferenceRAG Chat view
    await cdp.send('Page.navigate', { url: `${BASE_URL}/plugins/reference-rag/chat` });
    await sleep(3500);

    // Check desktop layout & buttons
    const desktopCheck = await cdp.eval(`(() => {
      const btns = Array.from(document.querySelectorAll('button')).map(b => (b.innerText || '').trim()).filter(Boolean);
      return {
        title: document.title,
        innerWidth: window.innerWidth,
        scrollWidth: document.documentElement.scrollWidth,
        overflow: document.documentElement.scrollWidth > window.innerWidth + 2,
        hasScopedBtn: btns.some(t => t.includes('范围分析')),
        hasExplorerBtn: btns.some(t => t.includes('多维探索')),
        hasSchedulesBtn: btns.some(t => t.includes('定时任务')),
        hasRulesBtn: btns.some(t => t.includes('规则中心')),
        sampleButtons: btns.slice(0, 15)
      };
    })()`);
    report.viewports.desktop1440 = desktopCheck;
    if (desktopCheck.overflow) report.issuesFound.push(`桌面端存在横向溢出: scrollWidth=${desktopCheck.scrollWidth} > innerWidth=${desktopCheck.innerWidth}`);

    // Click each of the 4 workbench drawers and verify rendering + width
    for (const label of ['范围分析', '多维探索', '定时任务', '规则中心']) {
      const clicked = await cdp.eval(`(() => {
        const b = Array.from(document.querySelectorAll('button')).find(x => (x.innerText || '').includes(${JSON.stringify(label)}));
        if (!b) return false;
        b.click();
        return true;
      })()`);
      await sleep(900);
      const drawerInfo = await cdp.eval(`(() => {
        const d = document.querySelector('.n-drawer');
        if (!d) return { opened: false };
        const rect = d.getBoundingClientRect();
        return { opened: true, width: Math.round(rect.width), textPreview: (d.innerText || '').slice(0, 100).replace(/\\s+/g, ' ') };
      })()`);
      report.drawers[label] = { clicked, ...drawerInfo };

      // Interactive check inside 规则中心
      if (label === '规则中心' && drawerInfo.opened) {
        await cdp.eval(`(() => {
          const b = Array.from(document.querySelectorAll('.n-drawer button')).find(x => (x.innerText || '').includes('试跑匹配'));
          if (b) b.click();
        })()`);
        await sleep(900);
        const testAlert = await cdp.eval(`(() => {
          const a = document.querySelector('.n-drawer .n-alert');
          return a ? a.innerText.replace(/\\s+/g, ' ').trim() : null;
        })()`);
        report.drawers[label].sandboxTestResult = testAlert;
      }

      // Close drawer
      await cdp.eval(`(() => {
        const closeBtn = document.querySelector('.n-drawer .n-base-close');
        if (closeBtn) closeBtn.click();
      })()`);
      await sleep(400);
    }

    // Mobile viewport check (375x812) + open 多维探索 drawer to detect fixed-width overflow!
    await cdp.send('Emulation.setDeviceMetricsOverride', { width: 375, height: 812, deviceScaleFactor: 2, mobile: true });
    await sleep(600);
    await cdp.eval(`(() => {
      const b = Array.from(document.querySelectorAll('button')).find(x => (x.innerText || '').includes('多维探索'));
      if (b) b.click();
    })()`);
    await sleep(700);
    const mobileCheck = await cdp.eval(`(() => {
      const d = document.querySelector('.n-drawer');
      const rect = d ? d.getBoundingClientRect() : null;
      return {
        innerWidth: window.innerWidth,
        scrollWidth: document.documentElement.scrollWidth,
        overflow: document.documentElement.scrollWidth > window.innerWidth + 2,
        drawerWidth: rect ? Math.round(rect.width) : 0,
        drawerExceedsViewport: rect ? rect.width > window.innerWidth + 2 : false
      };
    })()`);
    report.viewports.mobile375 = mobileCheck;
    if (mobileCheck.overflow) report.issuesFound.push(`移动端(375px)存在页面横向溢出: scrollWidth=${mobileCheck.scrollWidth}`);
    if (mobileCheck.drawerExceedsViewport) report.issuesFound.push(`移动端(375px)抽屉固定宽度(${mobileCheck.drawerWidth}px)超出视口(375px)，应改为响应式 width="min(620px, 100vw)"`);

    // Multi-page patrol & deep interactive E2E on desktop (1440x900) + mobile (375x812)
    await cdp.send('Emulation.setDeviceMetricsOverride', { width: 1440, height: 900, deviceScaleFactor: 1, mobile: false });
    report.pages = {};
    const allRoutes = [
      'dashboard', 'knowledge-bases', 'search', 'file-search', 'graph', 'settings',
      'sources', 'models', 'system', 'ner-curation', 'logs', 'api-help', 'apikeys'
    ];
    for (const route of allRoutes) {
      await cdp.send('Page.navigate', { url: `${BASE_URL}/plugins/reference-rag/${route}` });
      await sleep(1600);
      const pg = await cdp.eval(`(() => ({
        title: document.title,
        textLen: (document.body.innerText || '').trim().length,
        overflow: document.documentElement.scrollWidth > window.innerWidth + 2,
        scrollWidth: document.documentElement.scrollWidth,
        innerWidth: window.innerWidth,
        buttonCount: document.querySelectorAll('button').length,
        inputCount: document.querySelectorAll('input, textarea').length
      }))()`);

      // Deep interactive probes for key pages
      if (route === 'knowledge-bases') {
        pg.interactive = await cdp.eval(`(() => {
          const text = document.body.innerText || '';
          const cards = document.querySelectorAll('.n-card, tr, .kb-card').length;
          return { cards, hasKbContent: text.includes('知识库') || text.includes('文档') };
        })()`);
      } else if (route === 'file-search') {
        pg.interactive = await cdp.eval(`(() => {
          const inp = document.querySelector('input[type="text"], .n-input__input-el');
          if (!inp) return { foundInput: false };
          inp.focus();
          inp.value = '第100章';
          inp.dispatchEvent(new Event('input', { bubbles: true }));
          const btn = Array.from(document.querySelectorAll('button')).find(b => (b.innerText || '').includes('搜索'));
          if (btn) btn.click();
          return { foundInput: true, clickedSearch: !!btn };
        })()`);
        await sleep(1200);
        pg.interactive.afterSearchTextLen = await cdp.eval(`(document.body.innerText || '').trim().length`);
      } else if (route === 'graph') {
        pg.interactive = await cdp.eval(`(() => ({
          hasCanvasOrSvg: !!document.querySelector('canvas, svg'),
          controls: document.querySelectorAll('.n-select, button').length
        }))()`);
      } else if (route === 'settings') {
        pg.interactive = await cdp.eval(`(() => {
          const tabs = Array.from(document.querySelectorAll('.n-tabs-tab'));
          let switched = false;
          if (tabs.length > 1) { tabs[1].click(); switched = true; }
          return { tabCount: tabs.length, switchedSecondTab: switched };
        })()`);
        await sleep(500);
      }

      // Check mobile 375px overflow on the 4 key pages
      if (['knowledge-bases', 'file-search', 'graph', 'settings'].includes(route)) {
        await cdp.send('Emulation.setDeviceMetricsOverride', { width: 375, height: 812, deviceScaleFactor: 2, mobile: true });
        await sleep(400);
        const mob = await cdp.eval(`(() => ({
          innerWidth: window.innerWidth,
          scrollWidth: document.documentElement.scrollWidth,
          overflow: document.documentElement.scrollWidth > window.innerWidth + 2
        }))()`);
        pg.mobile375 = mob;
        if (mob.overflow) report.issuesFound.push(`页面 /${route} 移动端(375px)存在横向溢出(${mob.scrollWidth} > ${mob.innerWidth})`);
        await cdp.send('Emulation.setDeviceMetricsOverride', { width: 1440, height: 900, deviceScaleFactor: 1, mobile: false });
      }

      report.pages[route] = pg;
      if (pg.textLen < 20) report.issuesFound.push(`页面 /${route} 疑似白屏(textLen=${pg.textLen})`);
      if (pg.overflow) report.issuesFound.push(`页面 /${route} 存在桌面端横向溢出(${pg.scrollWidth} > ${pg.innerWidth})`);
    }

    // Collect runtime & console errors
    for (const ev of cdp.events) {
      if (ev.method === 'Runtime.exceptionThrown') {
        report.pageErrors.push(ev.params?.exceptionDetails?.text || 'exception');
      }
      if (ev.method === 'Runtime.consoleAPICalled' && ev.params?.type === 'error') {
        const msg = (ev.params.args || []).map(a => a.value ?? a.description ?? '').join(' ');
        report.consoleErrors.push(msg);
      }
    }
    if (report.pageErrors.length > 0) report.issuesFound.push(`存在 ${report.pageErrors.length} 个未捕获页面异常`);
    if (report.consoleErrors.length > 0) report.issuesFound.push(`存在 ${report.consoleErrors.length} 个 Console Error`);

    console.log(JSON.stringify(report, null, 2));
  } finally {
    cdp.close();
    try { await fetch(`${CDP_HTTP}/json/close/${tab.id}`); } catch {}
  }
}

main().catch(err => {
  console.error('[accept-frontend-workbench-browser] ERROR:', err.message);
  process.exit(1);
});
