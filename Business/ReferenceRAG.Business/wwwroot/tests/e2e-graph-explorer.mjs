import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import { resolve, sep } from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright-core';

const root = fileURLToPath(new URL('../', import.meta.url));
const index = await readFile(resolve(root, 'index.html'), 'utf8');
const importMap = index.match(/<script type="importmap">[\s\S]*?<\/script>/)[0];
const harness = `<!doctype html><html><head><meta name="viewport" content="width=device-width, initial-scale=1" />
  ${importMap}<link rel="stylesheet" href="/styles/pages.css" /></head><body><div id="app"></div>
  <script type="module">
    import { createApp, h, KeepAlive } from 'vue';
    import { createRouter, createWebHistory, RouterView } from 'vue-router';
    import * as naive from 'naive-ui';
    import GraphExplorer from '/app/components/GraphExplorer.js';
    import Reader from '/app/views/Reader.js';
    const router = createRouter({ history: createWebHistory(), routes: [
      { path: '/', component: { render: () => h(GraphExplorer, { kbId: 'books' }) } },
      { path: '/reader', name: 'Reader', component: Reader }
    ] });
    const app = createApp({ render: () => h(naive.NConfigProvider, () => h(naive.NMessageProvider, () =>
      h(RouterView, {}, { default: ({ Component }) => h(KeepAlive, () => h(Component)) }))) });
    for (const [name, component] of Object.entries(naive))
      if (/^N[A-Z]/.test(name) && component?.name) app.component(name, component);
    app.use(router);
    await router.isReady();
    app.mount('#app');
  </script></body></html>`;

const topic = { nodeId: 'entity:person:示例人物', title: '示例人物', type: 'person' };
const neighbor = { nodeId: 'entity:term:示例术语', title: '示例术语', type: 'term' };
const documents = [
    { documentId: 'book-a', title: '同名示例', relativePath: 'a/same.txt', sourceLabel: 'Folder', readerAvailable: true },
    { documentId: 'book-b', title: '同名示例', relativePath: 'b/same.txt', sourceLabel: 'Folder', readerAvailable: true }
];
const textById = { 'book-a': '第一个来源的正文', 'book-b': '第二个来源的正文' };
const makeEntities = prefix => Array.from({ length: 25 }, (_, index) => ({
    nodeId: `${prefix}-${index}`, title: `${prefix}示例 ${index}`, type: 'term'
}));
const firstPage = makeEntities('first');
firstPage[0] = topic;
const secondPage = makeEntities('second');
const payloads = {
    '/api/graph/explorer/appearances': { items: documents, nextCursor: null },
    '/api/graph/explorer/relations': {
        items: [{ fromId: topic.nodeId, toId: neighbor.nodeId, neighbor, type: 'co_occurs', direction: 'out', weight: 2 }],
        nextCursor: null
    },
    '/api/FileSystem/document/metadata': { name: 'same.txt', sizeBytes: 24, totalLines: 1, headings: [] },
    '/api/sources': []
};
const requests = [];
const server = createServer(async (request, response) => {
    const url = new URL(request.url, 'http://127.0.0.1');
    if (url.pathname.startsWith('/api/')) {
        requests.push(url);
        let payload = payloads[url.pathname] ?? [];
        if (url.pathname === '/api/graph/explorer/entities')
            payload = url.searchParams.has('cursor') ? { items: secondPage } : { items: firstPage, nextCursor: 'second-page' };
        const text = textById[url.searchParams.get('documentId')];
        if (url.pathname === '/api/FileSystem/document/read-text') payload = { content: text };
        if (url.pathname === '/api/FileSystem/document/read-range')
            payload = { lines: [text], content: text, startLine: 1, endLine: 1, totalLines: 1 };
        response.writeHead(200, { 'Content-Type': 'application/json' });
        response.end(JSON.stringify(payload));
        return;
    }
    if (url.pathname === '/' || url.pathname === '/reader') {
        response.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
        response.end(harness);
        return;
    }
    const file = resolve(root, '.' + url.pathname);
    if (!file.startsWith(resolve(root) + sep)) {
        response.writeHead(404).end();
        return;
    }
    try {
        const content = await readFile(file);
        response.writeHead(200, { 'Content-Type': file.endsWith('.css') ? 'text/css' : 'text/javascript' });
        response.end(content);
    } catch {
        response.writeHead(404).end();
    }
});
await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
let browser;
try {
    browser = await chromium.launch({ channel: 'msedge', headless: true });
    for (const width of [1440, 390]) {
        const structured = width === 390;
        Object.assign(payloads['/api/FileSystem/document/metadata'],
            { name: structured ? 'same.pdf' : 'same.txt', requiresRange: structured });
        requests.length = 0;
        const page = await browser.newPage({ viewport: { width, height: 880 } });
        page.setDefaultTimeout(8000);
        const errors = [];
        page.on('pageerror', error => errors.push(error.message));
        page.on('console', message => {
            if (message.type() === 'error' && !message.text().startsWith('Failed to load resource'))
                errors.push(message.text());
        });
        await page.goto(`http://127.0.0.1:${server.address().port}/`);
        await page.getByRole('textbox', { name: '实体名称' }).fill('示例');
        await page.getByRole('button', { name: '查询', exact: true }).click();
        const topicButton = page.getByRole('button', { name: topic.title, exact: true });
        await topicButton.waitFor();
        const pagination = page.getByRole('button', { name: '下一页', exact: true });
        const paginationElement = await pagination.elementHandle();
        const metrics = await topicButton.evaluate(async (button, next) => {
            const table = button.closest('.n-data-table');
            const header = table.querySelector('th');
            const topBefore = header.getBoundingClientRect().top;
            for (let viewport = button.parentElement; viewport && viewport !== table; viewport = viewport.parentElement) {
                if (!/auto|scroll/.test(getComputedStyle(viewport).overflowY) || viewport.scrollHeight <= viewport.clientHeight) continue;
                viewport.scrollTop = 160;
                await new Promise(resolve => requestAnimationFrame(resolve));
                return { height: viewport.clientHeight, scrollTop: viewport.scrollTop,
                    headerShift: header.getBoundingClientRect().top - topBefore, paginationOutside: !viewport.contains(next) };
            }
            return null;
        }, paginationElement);
        assert.ok(metrics, `${width}px should scroll inside the entity table`);
        assert.ok(metrics.height <= (structured ? 400 : 510), `${width}px entity table is too tall`);
        assert.ok(metrics.scrollTop > 0);
        assert.ok(Math.abs(metrics.headerShift) < 1, 'entity table header should remain fixed');
        assert.ok(metrics.paginationOutside, 'pagination should stay outside the scrolling body');
        await pagination.click();
        const secondPageButton = page.getByRole('button', { name: secondPage[0].title, exact: true });
        await secondPageButton.waitFor();
        assert.equal(await secondPageButton.evaluate(button => {
            const table = button.closest('.n-data-table');
            for (let viewport = button.parentElement; viewport && viewport !== table; viewport = viewport.parentElement)
                if (/auto|scroll/.test(getComputedStyle(viewport).overflowY) && viewport.scrollHeight > viewport.clientHeight)
                    return viewport.scrollTop;
            return null;
        }), 0, 'the next page should start at its first row');
        await page.getByRole('button', { name: '上一页', exact: true }).click();
        await topicButton.click();
        await page.getByText('直接关系', { exact: true }).click();
        await page.getByRole('button', { name: neighbor.title, exact: true }).waitFor();
        await page.getByText('局部图', { exact: true }).click();
        await page.getByText('已展示 1 条直接关系', { exact: true }).waitFor();
        await page.getByText('出现于文档', { exact: true }).click();
        const readEndpoint = structured ? '/api/FileSystem/document/read-range' : '/api/FileSystem/document/read-text';
        for (const document of [...documents].reverse()) {
            const sourceRow = page.getByRole('row').filter({ hasText: document.relativePath });
            const requestStart = requests.length;
            await sourceRow.getByRole('button', { name: '在阅读器中打开' }).click();
            await page.getByText(textById[document.documentId], { exact: true }).first().waitFor();
            assert.equal(new URL(page.url()).searchParams.get('documentId'), document.documentId);
            const documentRequests = requests.slice(requestStart).filter(url => url.pathname.startsWith('/api/FileSystem/document/'));
            assert.ok(documentRequests.some(url => url.pathname === readEndpoint));
            assert.ok(documentRequests.every(url => url.searchParams.get('kbId') === 'books' &&
                url.searchParams.get('documentId') === document.documentId));
            await page.goBack();
            await sourceRow.getByRole('button', { name: '在阅读器中打开' }).waitFor();
            assert.equal(await page.getByRole('textbox', { name: '实体名称' }).inputValue(), '示例');
        }
        assert.deepEqual(errors, []);
        await page.close();
        console.log(`PASS ${width}px: bounded scroll, fixed header, external pagination and same-title document routing`);
    }
} finally {
    await browser?.close();
    await new Promise(resolve => server.close(resolve));
}
