// G-DICT-3 字典匹配性能与稳健性门禁（方案 docs/字典匹配高亮-规则与门禁.md）
//
// 断言（不依赖服务、不依赖浏览器）：
// 1. 正确性：AcMatcher 与朴素 startsWith 对拍 20 组随机字典/文本
// 2. 病态字典（x^2..x^N 后缀链）不抛异常、不因输出合并而 OOM
// 3. 相对性能：AC 在 5k 字典 / 300k 文本上至少比朴素扫描快 5 倍
// 4. 内存结构：状态表全部是 TypedArray（不发生对象图爆炸）
// 5. 归一化映射：NFKC 展开区间能映射回原始区间
//
// 用法：node scripts/check-dictionary-bench.mjs
import { pathToFileURL } from 'node:url';
import path from 'node:path';

const ROOT = path.resolve(path.dirname(new URL(import.meta.url).pathname.replace(/^\/([A-Za-z]:)/, '$1')), '..');
const MATCHING = path.join(ROOT, 'Business', 'ReferenceRAG.Business', 'wwwroot', 'app', 'services', 'reader', 'matching');

const { AcMatcher } = await import(pathToFileURL(path.join(MATCHING, 'AcMatcher.js')).href);
const { createDictionaryMatcher, TrieMatcher, SMALL_DICT_THRESHOLD } = await import(pathToFileURL(path.join(MATCHING, 'DictionaryMatcher.js')).href);
const { normalizeWithMap, mapNormalizedRange } = await import(pathToFileURL(path.join(MATCHING, 'Normalizer.js')).href);

let failures = 0;
function report(ok, name, detail) {
    if (!ok) failures++;
    console.log(`${ok ? 'PASS' : 'FAIL'}  ${name}${detail ? '  → ' + detail : ''}`);
}

function rnd(seed) {
    let s = seed >>> 0;
    return () => { s = (s * 1664525 + 1013904223) >>> 0; return s / 4294967296; };
}

const HAN = '的一是在不了有和人这中大为上个国我以要他时来用们生到作地于出就分对成会可主发年动同工也能下过子说产种面而方后多定行学法所民得经十三之进着等部度家电力里如水化高自二理起小物现实加量都两体制机当使点从业本去把性好应开它合还因由其些然前外天政四日那社义事平形相全表间样与关各重新线内数正心反你明看原又么利比或但质气第向道命此变条只没结解问意建月公无系军很情者最立代想已通并提直题党程展五果料象员革位入常文总次品式活设及管特件长求老头基资边流路级少图山统接知较将组见计别她手角期根论运农指几九区强放决西被干做必战先回则任取据处队南给色光门即保治北造百规热领七海口东导器压志世金增争济阶油思术极交受联什认六共权收证改清己美再采转更单风切打白教速花带安场身车例真务具万每目至达走积示议声报斗完类八离华名确才科张信马节话米整空元况今集温传土许步群广石记需段研界拉林律叫且究观越织装影算低持音众书布复容儿须际商非验连断深难近矿千周委素技备半办青省列习响约支般史感劳便团往酸历市克何除消构府称太准精值号率族维划选标写存候毛亲快效斯院查江型眼王按格养易置派层片始却专状育厂京识适属圆包火住调满县局照参红细引听该铁价严';
const LATIN = 'abcdefghijklmnopqrstuvwxyz';

function makeDict(n, seed, mixLatin = 0.4) {
    const r = rnd(seed);
    const set = new Set();
    while (set.size < n) {
        const len = 2 + Math.floor(r() * 4);
        let w = '';
        const latin = r() < mixLatin;
        for (let i = 0; i < len; i++) w += latin ? LATIN[Math.floor(r() * 26)] : HAN[Math.floor(r() * HAN.length)];
        set.add(w);
    }
    return [...set];
}

function makeText(n, seed = 31, mixLatin = 0.2) {
    const r = rnd(seed);
    const parts = [];
    for (let i = 0; i < n; i++) parts.push(r() < mixLatin ? LATIN[Math.floor(r() * 26)] : HAN[Math.floor(r() * HAN.length)]);
    return parts.join('');
}

function acKeys(text, words) {
    const ac = new AcMatcher(words);
    const out = [];
    ac.scan(text, (s, e) => out.push(`${s}-${e}`));
    return out.sort();
}

function naiveKeys(text, words) {
    const out = [];
    for (let i = 0; i < text.length; i++) {
        for (const w of words) if (w && text.startsWith(w, i)) out.push(`${i}-${i + w.length}`);
    }
    return out.sort();
}

// 1. 对拍
{
    let ok = true;
    for (let seed = 1; seed <= 20; seed++) {
        const words = makeDict(10 + seed * 3, seed);
        const text = makeText(600 + seed * 40, seed + 100);
        if (JSON.stringify(acKeys(text, words)) !== JSON.stringify(naiveKeys(text, words))) { ok = false; break; }
    }
    report(ok, 'G-DICT-3.1 AC 与朴素扫描对拍（20 组随机）');
}

// 2. 病态字典（后缀链）
{
    const words = [];
    for (let i = 2; i <= 800; i++) words.push('x'.repeat(i));
    let threw = null;
    let count = 0;
    try {
        const ac = new AcMatcher(words);
        ac.scan('x'.repeat(5000), () => { count++; });
    } catch (e) { threw = e; }
    report(!threw, 'G-DICT-3.2 病态后缀链不抛异常（无输出合并）',
        threw ? threw.message : `${count} 次命中`);
}

// 3. 相对性能
{
    const words = makeDict(5000, 4242);
    const text = makeText(300_000);
    const ac = new AcMatcher(words);
    ac.scan(text, () => {}); // warmup

    const t0 = performance.now();
    let hits = 0;
    ac.scan(text, () => { hits++; });
    const acMs = performance.now() - t0;

    // 朴素基线只跑前 2 万字符：足够验证相对数量级，同时把门禁耗时控制在 1 s 内（可进 pre-commit）
    const naiveText = text.slice(0, 20_000);
    const t1 = performance.now();
    let naiveHits = 0;
    for (let i = 0; i < naiveText.length; i++) {
        for (const w of words) if (naiveText.startsWith(w, i)) naiveHits++;
    }
    const naiveMs = performance.now() - t1;
    let acHitsOnNaiveWindow = 0;
    ac.scan(naiveText, () => { acHitsOnNaiveWindow++; });

    const speedup = naiveMs / Math.max(acMs * (naiveText.length / text.length), 0.001);
    report(acHitsOnNaiveWindow === naiveHits, 'G-DICT-3.3 AC 命中数等于朴素扫描（同一窗口）', `${acHitsOnNaiveWindow} vs ${naiveHits}`);
    report(speedup >= 5, 'G-DICT-3.4 AC 相对朴素扫描 ≥ 5×（同窗口）',
        `AC ${acMs.toFixed(1)} ms / 朴素 ${naiveMs.toFixed(0)} ms = ${speedup.toFixed(1)}×`);
    report(hits > 0, 'G-DICT-3.4b 全文扫描有命中', `${hits}`);
    report(acMs <= 300, 'G-DICT-3.5 5k 字典 / 300k 字符扫描 ≤ 300 ms', `${acMs.toFixed(1)} ms`);
}

// 4. 内存结构：全部 TypedArray
{
    const ac = new AcMatcher(makeDict(5000, 7));
    const s = ac.state;
    const fields = ['firstEdge', 'edgeChar', 'edgeTarget', 'outPid', 'rootDense', 'fail', 'outLink'];
    const allTyped = fields.every(f => s[f] && ArrayBuffer.isView(s[f]));
    const rootDense = s.rootDense && s.rootDense.length === 65536;
    report(allTyped && rootDense, 'G-DICT-3.6 状态表均为 TypedArray 且根节点为 65536 稠密表');
    report(ac.size > 0 && ac.words.length === ac.size, 'G-DICT-3.7 词表与关键词数量一致');
}

// 5. 归一化映射
{
    const src = 'ﬁle';
    const n = normalizeWithMap(src, { caseFold: true });
    const r = mapNormalizedRange(n, 0, 4, src.length);
    report(n.text === 'file' && r && r.start === 0 && r.end === src.length,
        'G-DICT-3.8 NFKC 展开后可映射回原始区间', JSON.stringify(r));
}

// 6. DICT-001 依赖边界：匹配内核不得直接依赖 DOM / 宿主 API
{
    const fs = await import('node:fs');
    const files = fs.readdirSync(MATCHING).filter(f => f.endsWith('.js'));
    const forbidden = [/document/, /window\./, /chrome\./];
    const offenders = [];
    for (const f of files) {
        const src = fs.readFileSync(path.join(MATCHING, f), 'utf8');
        // 允许注入式用法：参数名 document: doc / globalThis 作为默认注入源
        const stripped = src
            .replace(/^\s*\*.*$/gm, '')
            .replace(/\/\/.*$/gm, '')
            .replace(/document:\s*doc/g, '')
            .replace(/api = globalThis/g, '')
            .replace(/env = globalThis/g, '')
            .replace(/globalThis\.document/g, 'INJECTED_DOC')
            .replace(/document: typeof document !== 'undefined' \? document : null/g, '')
            .replace(/typeof document !== 'undefined'/g, '')
            .replace(/typeof document === 'undefined'/g, '');
        if (forbidden.some(re => re.test(stripped)) && f !== 'HighlightScheduler.js') {
            offenders.push(f);
        }
    }
    report(offenders.length === 0, 'G-DICT-3.11 匹配内核无直接 DOM/宿主依赖（DICT-001）', offenders.join(',') || `${files.length} 个模块`);
}

// 8. DICT-004 XSS 防线：匹配内核与渲染器不得拼接 innerHTML
{
    const fs = await import('node:fs');
    const files = fs.readdirSync(MATCHING).filter(f => f.endsWith('.js'));
    const offenders = [];
    for (const f of files) {
        const src = fs.readFileSync(path.join(MATCHING, f), 'utf8')
            .replace(/^\s*\*.*$/gm, '')
            .replace(/\/\/.*$/gm, '');
        if (/innerHTML\s*\+?=|innerHTML\s*\+=|insertAdjacentHTML/.test(src)) offenders.push(f);
    }
    const rendererSrc = fs.readFileSync(path.join(MATCHING, 'HighlightRenderer.js'), 'utf8');
    report(offenders.length === 0 && rendererSrc.includes('textContent'),
        'G-DICT-3.12 渲染器不使用 innerHTML，文本走 textContent（DICT-004）',
        offenders.join(',') || 'clean');
}

// 9. DICT-002/005 结构性断言：AC 无合并输出字段、控制器有 generation 守卫
{
    const fs = await import('node:fs');
    const acSrc = fs.readFileSync(path.join(MATCHING, 'AcMatcher.js'), 'utf8');
    const ctrlSrc = fs.readFileSync(path.join(MATCHING, 'HighlightController.js'), 'utf8');
    report(acSrc.includes('outLink') && !/outputs\s*:\s*\[\]/.test(acSrc),
        'G-DICT-3.13 AC 使用 OutputLink 而非节点 outputs 合并（DICT-002）');
    report(/generation/.test(ctrlSrc) && /isCurrent\(generation\)/.test(ctrlSrc),
        'G-DICT-3.14 控制器按 generation 丢弃过期结果（DICT-005）');
}

// 10. 门面选择策略
{
    const small = createDictionaryMatcher(makeDict(SMALL_DICT_THRESHOLD - 1, 9).map(name => ({ name })));
    const big = createDictionaryMatcher(makeDict(SMALL_DICT_THRESHOLD, 10).map(name => ({ name })));
    report(small.matcher instanceof TrieMatcher && small.matcher.id === 'trie', 'G-DICT-3.9 小字典选择 Trie');
    report(big.matcher instanceof AcMatcher && big.matcher.id === 'aho-corasick', 'G-DICT-3.10 大字典选择 AC');
}

console.log(`\n${failures === 0 ? 'ALL PASS' : failures + ' FAILURE(S)'}`);
process.exit(failures === 0 ? 0 : 1);
