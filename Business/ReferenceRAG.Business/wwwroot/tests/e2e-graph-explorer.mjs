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
    import Search from '/app/views/Search.js';
    const router = createRouter({ history: createWebHistory(), routes: [
      { path: '/', component: { render: () => h(GraphExplorer, { kbId: 'books' }) } },
      { path: '/reader', name: 'Reader', component: Reader },
      { path: '/search', name: 'Search', component: Search }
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
    '/api/knowledge-bases': [{ id: 'books', name: '示例库', enabled: true }],
    '/api/knowledge-base-search/status': {
        embeddingEnabled: true, rerankEnabled: false, accessibleKnowledgeBases: [{
            id: 'books', name: '示例库', enabled: true, status: 'available', isPureLexical: false,
            embeddingSpecId: 'demo-model', documentCount: 2, chunkCount: 4, vectorizedChunkCount: 0,
            lexicalStatus: 'Ready'
        }]
    },
    '/api/graph/explorer/appearances': { items: documents, nextCursor: null },
    '/api/graph/explorer/relations': {
        items: [{ fromId: topic.nodeId, toId: neighbor.nodeId, neighbor, type: 'co_occurs', direction: 'out', weight: 2 }],
        nextCursor: null
    },
    '/api/FileSystem/document/metadata': { name: 'same.txt', sizeBytes: 24, totalLines: 1, headings: [] },
    '/api/sources': []
};
const requests = [];
const searchBodies = [];
const server = createServer(async (request, response) => {
    const url = new URL(request.url, 'http://127.0.0.1');
    if (url.pathname.startsWith('/api/')) {
        requests.push(url);
        let payload = payloads[url.pathname] ?? [];
        if (url.pathname === '/api/knowledge-base-search' && request.method === 'POST') {
            let body = '';
            for await (const chunk of request) body += chunk;
            searchBodies.push(JSON.parse(body));
            payload = {
                hits: [{ chunkId: 'demo', title: '示例检索结果', excerpt: '原文段落',
                    score: 0.0041, scoreKind: 'RRF', channels: ['lexical'] }],
                kbChannels: { books: 'lexical' }, failedKnowledgeBaseIds: [],
                indexDegraded: true, degradationReason: '示例库向量覆盖不足，已使用词法检索'
            };
            if (searchBodies.at(-1).DocumentIds) {
                const [documentId] = searchBodies.at(-1).DocumentIds;
                payload = { hits: [
                    { knowledgeBaseId: 'books', documentId, startLine: 1, endLine: 1,
                        excerpt: '旧切片的坐标已失效', channels: ['lexical'] },
                    { knowledgeBaseId: 'other', documentId, startLine: 1, endLine: 1,
                        excerpt: '跨库段落', channels: ['lexical'] }
                ] };
            }
        }
        if (url.pathname === '/api/graph/explorer/entities')
            payload = url.searchParams.has('cursor') ? { items: secondPage } : { items: firstPage, nextCursor: 'second-page' };
        const text = textById[url.searchParams.get('documentId')];
        if (url.pathname === '/api/FileSystem/document/read-text') payload = { content: text };
        if (url.pathname === '/api/FileSystem/document/read-range')
            payload = { lines: [text], content: text, startLine: 1, endLine: 1, totalLines: 1 };
        if (url.pathname === '/api/FileSystem/document/search-lines')
            payload = { success: true, lineNumbers: [1] };
        response.writeHead(200, { 'Content-Type': 'application/json' });
        response.end(JSON.stringify(payload));
        return;
    }
    if (url.pathname === '/' || url.pathname === '/reader' || url.pathname === '/search') {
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
            if (!structured && document.documentId === 'book-a') {
                await page.getByText('语义定位', { exact: true }).click();
                const input = page.getByPlaceholder('输入语义问题检索段落...');
                await input.fill(textById[document.documentId]);
                await input.press('Enter');
                await page.getByText('行号未验证', { exact: true }).waitFor();
                await page.getByText('文件内原文', { exact: true }).waitFor();
                assert.equal(await page.getByRole('button', { name: '第 1 ~ 1 行' }).count(), 1);
                assert.equal(await page.getByText('跨库段落', { exact: true }).count(), 0);
                assert.deepEqual(searchBodies.at(-1).DocumentIds, ['book-a']);
                assert.deepEqual(searchBodies.at(-1).KnowledgeBaseIds, ['books']);
            }
            await page.goBack();
            await sourceRow.getByRole('button', { name: '在阅读器中打开' }).waitFor();
            assert.equal(await page.getByRole('textbox', { name: '实体名称' }).inputValue(), '示例');
        }
        const requestStart = requests.length;
        const bodyStart = searchBodies.length;
        await page.goto(`http://127.0.0.1:${server.address().port}/search`);
        const status = page.getByRole('status').filter({ hasText: 'demo-model' });
        await status.locator('.n-tag').getByText('0 / 4 分块', { exact: true }).waitFor();
        await status.locator('.n-tag').getByText('1 库就绪', { exact: true }).waitFor();
        assert.equal(await status.locator('.n-icon svg').count(), 4);
        assert.equal(await status.evaluate(el => el.scrollWidth > el.clientWidth), false);
        await page.getByRole('textbox', { name: '搜索查询' }).or(page.getByPlaceholder('输入搜索内容... (Enter 搜索, Shift+Enter 换行)')).fill('原文段落');
        await page.getByRole('button', { name: '搜索', exact: true }).click();
        await page.getByText('示例检索结果', { exact: true }).waitFor();
        await page.getByText('0.00410', { exact: true }).waitFor();
        await page.getByText('示例库向量覆盖不足，已使用词法检索', { exact: true }).waitFor();
        const [body] = searchBodies.slice(bodyStart);
        assert.equal(body.Mode, 'auto');
        assert.equal(body.AllowDegrade, true);
        assert.equal(requests.slice(requestStart).filter(url => url.pathname === '/api/knowledge-base-search/status').length, 1);
        assert.ok(requests.slice(requestStart).every(url => url.pathname !== '/api/ai/status'));
        assert.deepEqual(errors, []);
        await page.close();
        console.log(`PASS ${width}px: graph, reader routing, scoped index status and balanced search degradation`);
    }
} finally {
    await browser?.close();
    await new Promise(resolve => server.close(resolve));
}
