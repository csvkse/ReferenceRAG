// G-DICT-E2E 字典高亮浏览器验收（方案 §7.3 P2/P3）
//
// 覆盖：
// 1. 真实 Chromium 中跨节点词组匹配（machine <strong>learning</strong>）
// 2. span 分段渲染保留文本完整性与实体属性
// 3. CSS Custom Highlight API 注册 / 计数 / 清除
// 4. 不支持 Highlight API 时自动降级到 mark 渲染（用 stub api 模拟）
// 5. 连续启停 100 次无注册残留（泄漏门禁）
//
// 运行：node tests/e2e-dictionary-highlight.mjs
// 依赖：playwright-core + 本机 Edge/Chromium；使用本地静态服务，不依赖后端。
import { chromium } from 'playwright-core';
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const HERE = path.dirname(fileURLToPath(import.meta.url));
const WWW = path.resolve(HERE, '..');
const MIME = { '.js': 'text/javascript', '.mjs': 'text/javascript', '.html': 'text/html', '.css': 'text/css' };

const PAGE = `<!doctype html><html><head><meta charset="utf-8"></head><body>
<div id="doc">
  <p id="p1">Tom was especially interested in machine <strong>learning</strong> model.</p>
  <p id="p2">本地知识库检索系统，支持知识库与检索。</p>
  <pre><code>machine learning</code></pre>
</div>
<script type="module">
import { HighlightController } from '/app/services/reader/matching/HighlightController.js';
import { createDictionaryMatcher } from '/app/services/reader/matching/DictionaryMatcher.js';
import { AcMatcher } from '/app/services/reader/matching/AcMatcher.js';
import { supportsHighlightApi } from '/app/services/reader/matching/HighlightRenderer.js';
import { WorkerMatcherClient } from '/app/services/reader/matching/WorkerMatcherClient.js';

window.__api = { HighlightController, createDictionaryMatcher, AcMatcher, supportsHighlightApi, WorkerMatcherClient };
window.__ready = true;
</script></body></html>`;

const server = http.createServer((req, res) => {
    const urlPath = decodeURIComponent(req.url.split('?')[0]);
    if (urlPath === '/' || urlPath === '/__test.html') {
        res.writeHead(200, { 'content-type': 'text/html; charset=utf-8' });
        res.end(PAGE);
        return;
    }
    const file = path.join(WWW, urlPath.replace(/^\/+/, ''));
    if (!file.startsWith(WWW) || !fs.existsSync(file) || fs.statSync(file).isDirectory()) {
        res.writeHead(404); res.end('not found'); return;
    }
    res.writeHead(200, { 'content-type': MIME[path.extname(file)] || 'application/octet-stream' });
    fs.createReadStream(file).pipe(res);
});

await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
const base = `http://127.0.0.1:${server.address().port}`;

const results = [];
function record(ok, name, detail) {
    results.push({ ok, name, detail });
    console.log(`${ok ? 'PASS' : 'FAIL'}  ${name}${detail ? '  → ' + detail : ''}`);
}

let browser;
try {
    browser = await chromium.launch({ channel: 'msedge' }).catch(() => chromium.launch());
    const page = await browser.newPage();
    const consoleErrors = [];
    page.on('pageerror', e => consoleErrors.push(e.message));
    page.on('console', m => { if (m.type() === 'error') consoleErrors.push(m.text()); });

    await page.goto(`${base}/__test.html`);
    await page.waitForFunction(() => window.__ready === true, null, { timeout: 15000 });

    record(consoleErrors.length === 0, 'E2E-0 模块加载无脚本错误', consoleErrors.join(' | ') || 'clean');

    // 1. 跨节点词组 + mark 渲染
    const crossNode = await page.evaluate(() => {
        const { HighlightController, createDictionaryMatcher } = window.__api;
        const root = document.getElementById('p1').cloneNode(true);
        const bundle = createDictionaryMatcher([{ name: 'machine learning', type: 'TERM', meta: { color: '#18a058', bg: 'rgba(24,160,88,0.1)' } }]);
        const ctrl = new HighlightController({ document, limit: 1000 });
        const res = ctrl.run(root, { bundle, preferDom: true });
        const spans = [...root.querySelectorAll('.reader-ner-entity')];
        return {
            applied: res.applied,
            mode: ctrl.stats.mode,
            hits: ctrl.stats.hits,
            spanCount: spans.length,
            spanText: spans.map(s => s.textContent),
            entityName: spans[0]?.getAttribute('data-entity-name') || '',
            flatText: root.textContent
        };
    });
    record(crossNode.applied === true, 'E2E-1 跨节点词组匹配返回 applied', JSON.stringify(crossNode));
    record(crossNode.spanCount === 2 && crossNode.spanText.join('') === 'machine learning',
        'E2E-2 跨 <strong> 的词组被拆成两段实体标注', crossNode.spanText.join('|'));
    record(crossNode.flatText === 'Tom was especially interested in machine learning model.',
        'E2E-3 渲染后文本与原文本一致（无字符丢失）', crossNode.flatText);
    record(crossNode.entityName === 'machine learning', 'E2E-4 实体属性回填数据名', crossNode.entityName);

    // 2. code 块被排除
    const codeExcluded = await page.evaluate(() => {
        const { HighlightController, createDictionaryMatcher } = window.__api;
        const root = document.getElementById('doc').cloneNode(true);
        const bundle = createDictionaryMatcher([{ name: 'machine learning' }]);
        const ctrl = new HighlightController({ document, limit: 1000 });
        ctrl.run(root, { bundle, preferDom: true });
        const code = root.querySelector('code');
        return { codeSpans: code.querySelectorAll('.reader-ner-entity').length, codeText: code.textContent };
    });
    record(codeExcluded.codeSpans === 0 && codeExcluded.codeText === 'machine learning',
        'E2E-5 code/pre 内容不被标注（判定表 8.1）', JSON.stringify(codeExcluded));

    // 3. Highlight API 注册与清除
    const apiFlow = await page.evaluate(() => {
        const { HighlightController, createDictionaryMatcher, supportsHighlightApi } = window.__api;
        if (!supportsHighlightApi()) return { supported: false };
        const root = document.getElementById('p2').cloneNode(true);
        const bundle = createDictionaryMatcher([{ name: '知识库' }], { caseFold: true });
        const ctrl = new HighlightController({ document, limit: 1000, name: 'dict-e2e' });
        const res = ctrl.run(root, { bundle });
        const sizeAfter = ctrl.highlightApi.size;
        const registered = CSS.highlights.has('dict-e2e');
        const mode = ctrl.stats.mode;
        const hits = ctrl.stats.hits;
        ctrl.clear();
        return {
            supported: true,
            applied: res.applied,
            mode,
            hits,
            sizeAfter,
            registered,
            registeredAfterClear: CSS.highlights.has('dict-e2e')
        };
    });
    if (apiFlow.supported) {
        record(apiFlow.applied && apiFlow.mode === 'highlight-api' && apiFlow.hits === 2,
            'E2E-6 Highlight API 模式命中 2 处「知识库」', JSON.stringify(apiFlow));
        record(apiFlow.registered === true && apiFlow.sizeAfter === 2 && apiFlow.registeredAfterClear === false,
            'E2E-7 注册名可控且 clear() 后注册表为空', JSON.stringify(apiFlow));
    } else {
        record(true, 'E2E-6 Highlight API 不可用，跳过（浏览器过旧）', 'skipped');
    }

    // 4. 无 Highlight API 时降级
    const fallback = await page.evaluate(() => {
        const { HighlightController, createDictionaryMatcher } = window.__api;
        const root = document.getElementById('p2').cloneNode(true);
        const bundle = createDictionaryMatcher([{ name: '检索' }]);
        const noApi = { CSS: null, Highlight: null };
        const ctrl = new HighlightController({ document, api: noApi, limit: 1000 });
        const res = ctrl.run(root, { bundle });
        return { applied: res.applied, mode: ctrl.stats.mode, spans: root.querySelectorAll('.reader-ner-entity').length };
    });
    record(fallback.applied && fallback.mode === 'mark' && fallback.spans === 2,
        'E2E-8 无 Highlight API 时自动降级为 mark 分段', JSON.stringify(fallback));

    // 5. 泄漏：100 次启停
    const leak = await page.evaluate(() => {
        const { HighlightController, createDictionaryMatcher, supportsHighlightApi } = window.__api;
        if (!supportsHighlightApi()) return { supported: false };
        const bundle = createDictionaryMatcher([{ name: '知识库' }]);
        const ctrl = new HighlightController({ document, limit: 1000, name: 'dict-leak' });
        for (let i = 0; i < 100; i++) {
            const root = document.getElementById('p2').cloneNode(true);
            ctrl.run(root, { bundle });
            ctrl.clear();
        }
        return { supported: true, remains: CSS.highlights.has('dict-leak'), size: ctrl.highlightApi.size };
    });
    record(!leak.supported || (leak.remains === false && leak.size === 0),
        'E2E-9 100 次启停后无高亮注册残留', JSON.stringify(leak));

    // 6. 大字典性能冒烟（浏览器内 5k 词条 / 30 万字符 < 500 ms）
    const perf = await page.evaluate(() => {
        const { AcMatcher } = window.__api;
        const HAN = '的一是在不了有和人这中大为上个国我以要他时来用们生到作地于出就分对成会可主发年动同工也能下过子说产种面而方后多定行学法所民得经十三之进着等部度家电力里如水化高自二理起小物现实加量都两体制机当使点从业本去把性好应开它合还因由其些然前外天政四日那社义事平形相全表间样与关各重新线内数正心反你明看原又么利比或但质气第向道命此变条只没结解问意建月公无系军很情者最立代想已通并提直题党程展五果料象员革位入常文总次品式活设及管特件长求老头基资边流路级少图山统接知较将组见计别她手角期根论运农指几九区强放决西被干做必战先回则任取据处队南给色光门即保治北造百规热领七海口东导器压志世金增争济阶油思术极交受联什认六共权收证改清己美再采转更单风切打白教速花带安场身车例真务具万每目至达走积示议声报斗完类八离华名确才科张信马节话米整空元况今集温传土许步群广石记需段研界拉林律叫且究观越织装影算低持音众书布复容儿须际商非验连断深难近矿千周委素技备半办青省列习响约支般史感劳便团往酸历市克何除消构府称太准精值号率族维划选标写存候毛亲快效斯院查江型眼王按格养易置派层片始却专状育厂京识适属圆包火住调满县局照参红细引听该铁价严';
        let s = 7; const r = () => { s = (s * 1664525 + 1013904223) >>> 0; return s / 4294967296; };
        const words = []; const seen = new Set();
        while (seen.size < 5000) { const len = 2 + Math.floor(r() * 4); let w = ''; for (let i = 0; i < len; i++) w += HAN[Math.floor(r() * HAN.length)]; seen.add(w); }
        words.push(...seen);
        const parts = []; for (let i = 0; i < 300000; i++) parts.push(HAN[Math.floor(r() * HAN.length)]);
        const text = parts.join('');
        const buildStart = performance.now();
        const ac = new AcMatcher(words);
        const buildMs = performance.now() - buildStart;
        ac.scan(text, () => {});
        const t0 = performance.now();
        let hits = 0;
        ac.scan(text, () => { hits++; });
        return { buildMs, scanMs: performance.now() - t0, hits };
    });
    record(perf.scanMs < 500, 'E2E-10 浏览器内 5k 字典/300k 文本扫描 < 500 ms',
        `build ${perf.buildMs.toFixed(0)} ms / scan ${perf.scanMs.toFixed(0)} ms / ${perf.hits} 命中`);

    // 7. 真实模块 Worker：5k 词条构建经 postMessage 零拷贝转移回主线程
    const workerFlow = await page.evaluate(async () => {
        const { WorkerMatcherClient } = window.__api;
        const HAN = '的一是在不了有和人这中大为上个国我以要他时来用们生到作地于出就分对成会可主发年动同工也能下过子说产种面而方后多定行学法所民得经十三之进着等部度家电力里如水化高自二理起小物现实加量都两体制机当使点从业本去把性好应开它合还因由其些然前外天政四日那社义事平形相全表间样与关各重新线内数正心反你明看原又么利比或但质气第向道命此变条只没结解问意建月公无系军很情者最立代想已通并提直题党程展五果料象员革位入常文总次品式活设及管特件长求老头基资边流路级少图山统接知较将组见计别她手角期根论运农指几九区强放决西被干做必战先回则任取据处队南给色光门即保治北造百规热领七海口东导器压志世金增争济阶油思术极交受联什认六共权收证改清己美再采转更单风切打白教速花带安场身车例真务具万每目至达走积示议声报斗完类八离华名确才科张信马节话米整空元况今集温传土许步群广石记需段研界拉林律叫且究观越织装影算低持音众书布复容儿须际商非验连断深难近矿千周委素技备半办青省列习响约支般史感劳便团往酸历市克何除消构府称太准精值号率族维划选标写存候毛亲快效斯院查江型眼王按格养易置派层片始却专状育厂京识适属圆包火住调满县局照参红细引听该铁价严';
        let s = 11; const r = () => { s = (s * 1664525 + 1013904223) >>> 0; return s / 4294967296; };
        const names = []; const seen = new Set();
        while (seen.size < 5000) { const len = 2 + Math.floor(r() * 4); let w = ''; for (let i = 0; i < len; i++) w += HAN[Math.floor(r() * HAN.length)]; seen.add(w); }
        names.push(...seen);
        const client = new WorkerMatcherClient();
        const t0 = performance.now();
        const built = await client.build(names, {});
        const ms = performance.now() - t0;
        const sample = names[123];
        const hits = built.matcher.matchAll(`前缀${sample}后缀`).map(m => m.keyword);
        const error = client.lastError;
        client.terminate();
        return { viaWorker: built.viaWorker, ms, size: built.matcher.size, hits, error };
    });
    record(workerFlow.viaWorker && workerFlow.size === 5000 && workerFlow.hits.length === 1,
        'E2E-12 Worker 构建 5k 词条自动机（零拷贝转移）', JSON.stringify(workerFlow));
    record(workerFlow.ms < 3000, 'E2E-13 Worker 构建 5k 词条 < 3 s', `${workerFlow.ms.toFixed(0)} ms`);

    record(consoleErrors.length === 0, 'E2E-11 全流程无运行期错误', consoleErrors.join(' | ') || 'clean');
} catch (err) {
    record(false, 'E2E-FATAL', err?.message || String(err));
} finally {
    if (browser) await browser.close();
    server.close();
}

const failures = results.filter(r => !r.ok).length;
console.log(`\n${failures === 0 ? 'ALL PASS' : failures + ' FAILURE(S)'} (${results.length} checks)`);
process.exit(failures === 0 ? 0 : 1);
