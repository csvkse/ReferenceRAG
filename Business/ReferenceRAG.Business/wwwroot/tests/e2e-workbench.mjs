// Isolated browser context: static assets from this checkout, no live user data.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { createRequire } from 'node:module';

const { chromium } = createRequire(import.meta.url)('playwright-core');
const root = fileURLToPath(new URL('../', import.meta.url));
const browser = process.env.CDP_HTTP
    ? await chromium.connectOverCDP(process.env.CDP_HTTP)
    : await chromium.launch();
const origin = 'http://workbench.invalid';
const base = '/plugins/reference-rag/';

async function verify(width, prefix, hash = false) {
    const context = await browser.newContext({ serviceWorkers: 'block', viewport: { width, height: 812 } });
    const errors = [];
    let apiReads = 0;
    try {
        const page = await context.newPage();
        page.setDefaultTimeout(8000);
        page.on('pageerror', error => errors.push(error.message));
        page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });
        await context.route('**/*', async route => {
            const url = new URL(route.request().url());
            if (url.origin !== origin || !url.pathname.startsWith(prefix)) return route.abort();
            const file = url.pathname.slice(prefix.length);
            if (file.startsWith('api/')) {
                if (file === 'api/knowledge-bases/metadata-tree') apiReads++;
                const data = {
                    'api/workflows/profile': {id:'qa',global:true,read:true,write:true},
                    'api/workflows/summary': {running:1,queued:0,attention:1,tokens:42},
                    'api/annotations': {Items:[],TotalCount:0},
                    'api/workflows': [{runId:'test01',workflowType:'kb_sync',status:'Completed',totalSteps:1,completedSteps:1,finalOutputJson:'{}'}],
                    'api/workflows/test01': {run:{runId:'test01',workflowType:'kb_sync',status:'Completed',totalSteps:1,completedSteps:1,finalOutputJson:'{}'},steps:[]},
                    'api/auth/check': { authRequired: false },
                    'api/knowledge-bases': [{ Id: 'qa', Name: 'QA' }],
                    'api/rules': { snapshotVersion: 42, items: [] },
                    'api/knowledge-bases/metadata-tree': { Roots: [{ Name: 'qa-test-tree', DocCount: 1 }] }
                };
                return route.fulfill({ json: data[file] ?? [] });
            }
            // The SignalR transport itself is covered by the integration suite.
            if (file === 'core/transport/index-events.js') {
                return route.fulfill({ contentType: 'text/javascript', body:
                    'export const createIndexConnection=()=>({on(){},onreconnected(){},async start(){},async stop(){},async invoke(){}});' });
            }
            if (hash && file === 'app/router/index.js') {
                const source = fs.readFileSync(path.join(root, file), 'utf8');
                return route.fulfill({ contentType: 'text/javascript', body: source.replace('isDesktop ?', 'true ?') });
            }
            const full = path.resolve(root, file);
            if (full.startsWith(root) && fs.existsSync(full) && fs.statSync(full).isFile()) {
                return route.fulfill({ path: full });
            }
            let html = fs.readFileSync(path.join(root, 'index.html'), 'utf8');
            if (prefix !== '/') html = html.replace('<head>', '<head><base href="' + prefix + '">');
            return route.fulfill({ contentType: 'text/html', body: html });
        });
        const text = name => page.getByText(name, { exact: true }).first();
        const click = name => page.getByRole('button', { name, exact: true }).first().click();
        const open = suffix => page.goto(origin + prefix + (hash ? "#/" : "") + suffix);
        await open('analysis/explore');
        {
            await text('扫描项目树').waitFor();
            await page.locator('.n-select').first().click();
            await text('QA').click();
            await click('扫描项目树');
            await page.getByText(/qa-test-tree/).first().waitFor();
            assert.equal(apiReads, 1);
            for (const [label, content] of [['范围分析', '启动分析'], ['定时调度', '创建并启用'], ['动态规则', '规则快照 v42']]) {
                await click('搜索菜单');
                await page.getByLabel('搜索页面').fill(label);
                await page.keyboard.press('Enter');
                await text(content).waitFor();
                assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 2), label);
            }
            await page.reload();
            await text('规则快照 v42').waitFor();
            await open('chat');
        }
        await click('规则中心');
        assert.equal(hash ? new URL(page.url()).hash : new URL(page.url()).pathname, hash ? '#/chat' : prefix + 'chat');
        await text('规则快照 v42').waitFor();
        await page.keyboard.press('Escape');
        await text('规则快照 v42').waitFor({state:'hidden'});
        await open('dashboard');
        await click('多维探索');
        await text('扫描项目树').waitFor();
        if (width === 360 || width >= 1024) {
            if (width === 360) await click('切换导航菜单');
            await page.locator('.n-layout-sider').getByText('范围分析', { exact: true }).click();
            await text('启动分析').waitFor();
            await page.goBack();
            await text('扫描项目树').waitFor();
        }
        if (width === 360 || width === 1440 && prefix === base) {
            for (const [path, label] of [['workflows/runs','最近 100 次运行'], ['analysis/results','最近 100 次运行'],
                ['workflows/definitions','保存草稿'], ['workflows/scan-policies','连接器扫描策略'],
                ['notes','查询笔记'], ['governance/presets','保存预设']]) {
                await open(path);
                await text(label).waitFor();
                if (path === 'analysis/results') {
                    await click('知识库同步 · test01');
                    await click('固定为对照');
                    await text('对照成果').waitFor();
                }
                assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 2), path);
            }
        }
        assert.deepEqual(errors, []);
        console.log('PASS', width, prefix, hash ? 'hash' : 'history');
    } finally {
        await context.close();
    }
}
try {
    await verify(1440, base);
    await verify(360, base);
    await verify(1440, '/');
    await verify(790, base);
    await verify(1024, '/', true);
} finally {
    await browser.close();
}
