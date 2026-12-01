import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';

import { AcMatcher } from '../app/services/reader/matching/AcMatcher.js';
import {
    OverlapMode, BoundaryMode, resolveOverlaps, isWholeWord, applyMatchPolicy
} from '../app/services/reader/matching/MatchPolicy.js';
import { normalizeWithMap, mapNormalizedRange } from '../app/services/reader/matching/Normalizer.js';
import {
    TrieMatcher, createDictionaryMatcher, buildSegments, SMALL_DICT_THRESHOLD
} from '../app/services/reader/matching/DictionaryMatcher.js';
import { extractTextBlocks, mapBlockRangeToNodes } from '../app/services/reader/matching/TextBlockExtractor.js';
import { HighlightApiRenderer, MarkRenderer, supportsHighlightApi } from '../app/services/reader/matching/HighlightRenderer.js';
import { MatcherCache, normalizeDictionaryEntries } from '../app/services/reader/matching/DictionaryStore.js';
import { compileHighlightPattern, splitHighlightSegments, splitHighlightSegmentsWith } from '../app/services/reader/TextLayoutStrategy.js';

function naiveKeys(text, words) {
    const out = [];
    for (let i = 0; i < text.length; i++) {
        for (const w of words) {
            if (w && text.startsWith(w, i)) out.push(`${i}-${i + w.length}`);
        }
    }
    return out.sort();
}

function acKeys(text, words) {
    const ac = new AcMatcher(words);
    const out = [];
    ac.scan(text, (s, e) => out.push(`${s}-${e}`));
    return out.sort();
}

function rnd(seed) {
    let s = seed >>> 0;
    return () => { s = (s * 1664525 + 1013904223) >>> 0; return s / 4294967296; };
}

// ── G-DICT-DIFF：AC 与朴素结果一致 ─────────────────────────────
test('G-DICT-DIFF: AcMatcher equals naive scan across random dictionaries', () => {
    const alphabet = ['a', 'b', 'c', '的', '一', '𠀀', '😀'];
    for (let seed = 1; seed <= 40; seed++) {
        const r = rnd(seed);
        const words = new Set();
        const count = 3 + Math.floor(r() * 25);
        while (words.size < count) {
            const len = 1 + Math.floor(r() * 4);
            let w = '';
            for (let i = 0; i < len; i++) w += alphabet[Math.floor(r() * alphabet.length)];
            words.add(w);
        }
        let text = '';
        const textLen = 20 + Math.floor(r() * 120);
        for (let i = 0; i < textLen; i++) text += alphabet[Math.floor(r() * alphabet.length)];

        const list = [...words];
        assert.deepEqual(acKeys(text, list), naiveKeys(text, list), `seed ${seed}`);
    }
});

test('G-DICT-CORE: prefix / suffix / fail-link / restart cases', () => {
    const ac = new AcMatcher(['ab', 'abc', 'bc']);
    assert.deepEqual(
        ac.matchAll('abc').map(m => m.keyword),
        ['ab', 'abc', 'bc']
    );
    const ac2 = new AcMatcher(['abc', 'bcd']);
    assert.deepEqual(
        ac2.matchAll('abcd').map(m => `${m.keyword}@${m.start}-${m.end}`),
        ['abc@0-3', 'bcd@1-4']
    );
    const ac3 = new AcMatcher(['abc', 'ef']);
    assert.equal(ac3.matchAll('abcdef').length, 2);
    assert.equal(new AcMatcher(['abc']).matchAll('xyz').length, 0);
    assert.equal(new AcMatcher(['ab']).matchAll('abab').length, 2);
});

test('G-DICT-CORE: surrogate pair offsets stay in UTF-16 indices', () => {
    const ac = new AcMatcher(['😀', '𠀀好']);
    const text = 'a😀b𠀀好c';
    const hits = ac.matchAll(text);
    assert.deepEqual(hits.map(h => [h.keyword, h.start, h.end]), [['😀', 1, 3], ['𠀀好', 4, 7]]);
    assert.equal(text.slice(1, 3), '😀');
    assert.equal(text.slice(4, 7), '𠀀好');
});

test('G-DICT-PATHOLOGICAL: suffix chain dictionary must not explode or throw', () => {
    const words = [];
    for (let i = 2; i <= 600; i++) words.push('x'.repeat(i));
    const ac = new AcMatcher(words);
    let count = 0;
    ac.scan('x'.repeat(2000), () => { count++; });
    // 每个位置都会回溯整条 outLink 链：命中数 = 计数，不是 OOM；这里只断言能跑完且结果合理
    assert.ok(count > 600 * 1000, `expect many hits, got ${count}`);
    assert.ok(Number.isFinite(count));
});

test('G-DICT-LIMIT: sink returning false aborts the scan early', () => {
    const ac = new AcMatcher(['a']);
    let calls = 0;
    ac.scan('a'.repeat(100), () => { calls++; return calls < 5 ? undefined : false; });
    assert.equal(calls, 5);
});

// ── 策略 ───────────────────────────────────────────────────────
test('G-DICT-POLICY: resolveOverlaps covers all four documented modes', () => {
    const m = [
        { start: 0, end: 2 },
        { start: 0, end: 3 },
        { start: 1, end: 3 },
        { start: 3, end: 6 }
    ];
    assert.equal(resolveOverlaps(m, OverlapMode.ALL).length, 4);
    assert.deepEqual(resolveOverlaps(m, OverlapMode.LEFTMOST_LONGEST), [{ start: 0, end: 3 }, { start: 3, end: 6 }]);
    assert.deepEqual(
        resolveOverlaps(m, OverlapMode.LONGEST_SAME_START).map(r => `${r.start}-${r.end}`),
        ['0-3', '1-3', '3-6']
    );
    // MERGE 只合并真正相交的区间；首尾相接（0-3 / 3-6）不合并
    assert.deepEqual(resolveOverlaps(m, OverlapMode.MERGE), [{ start: 0, end: 3 }, { start: 3, end: 6 }]);
    assert.deepEqual(
        resolveOverlaps(m, OverlapMode.FIRST_WINS).map(r => `${r.start}-${r.end}`),
        ['0-3', '3-6']
    );
});

test('G-DICT-BOUNDARY: whole-word mode rejects he inside the/hello but keeps CJK', () => {
    assert.equal(isWholeWord('the hello', 1, 3), false);
    assert.equal(isWholeWord('hello', 0, 2), false);
    assert.equal(isWholeWord('a he b', 2, 4), true);
    assert.equal(isWholeWord('天气预报', 0, 2), true);
    const text = 'the he';
    const matches = [{ start: 1, end: 3 }, { start: 4, end: 6 }];
    const kept = applyMatchPolicy(text, matches, { boundary: BoundaryMode.WHOLE_WORD, overlap: OverlapMode.ALL });
    assert.deepEqual(kept, [{ start: 4, end: 6 }]);
});

test('G-DICT-BOUNDARY: policy limit truncates results after overlap resolution', () => {
    const text = 'ababab';
    const matches = [{ start: 0, end: 2 }, { start: 2, end: 4 }, { start: 4, end: 6 }];
    assert.equal(applyMatchPolicy(text, matches, { limit: 2 }).length, 2);
});

// ── 归一化 ─────────────────────────────────────────────────────
test('G-DICT-NORM: NFKC expansion keeps normalized→original offset mapping', () => {
    const source = 'ﬁle'; // U+FB01 连字，NFKC 展开为 "file"
    const n = normalizeWithMap(source, { caseFold: true });
    assert.equal(n.text, 'file');
    assert.equal(n.mapped, true);
    // 四个归一化码元都映射回原始首字符
    assert.deepEqual(mapNormalizedRange(n, 0, 4, source.length), { start: 0, end: source.length });
    // 只取连字展开的前两个码元："fi" 仍映射回原始的第一个字符
    assert.deepEqual(mapNormalizedRange(n, 0, 2, source.length), { start: 0, end: 1 });
});

test('G-DICT-NORM: full-width and case folding align dictionary with text', () => {
    const n = normalizeWithMap('ＭＡＣＨＩＮＥ', { caseFold: true });
    assert.equal(n.text, 'machine');
    assert.equal(mapNormalizedRange(n, 0, 7, 'ＭＡＣＨＩＮＥ'.length).end, 7);
});

test('G-DICT-NORM: caseFold dictionary matches mixed-case text', () => {
    const ac = new AcMatcher(['machine'], { caseFold: true });
    const text = 'Machine';
    const n = normalizeWithMap(text, { caseFold: true });
    const hits = ac.matchAll(n.text);
    assert.equal(hits.length, 1);
    const mapped = mapNormalizedRange(n, hits[0].start, hits[0].end, text.length);
    assert.deepEqual(mapped, { start: 0, end: 7 });
});

// ── 门面与片段 ─────────────────────────────────────────────────
test('G-DICT-FACADE: small dictionary uses Trie and large uses AC, same results', () => {
    const small = createDictionaryMatcher([{ name: '机器' }, { name: '学习' }, { name: '机器学习' }]);
    assert.equal(small.matcher.id, 'trie');
    const text = '机器学习是机器的一大进步';
    const segs = buildSegments(text, small);
    assert.equal(segs.map(s => s.text).join(''), text);
    assert.ok(segs.some(s => s.kind === 'entity' && s.text === '机器学习'));

    const bigWords = Array.from({ length: SMALL_DICT_THRESHOLD }, (_, i) => `词${i}号`);
    const big = createDictionaryMatcher(bigWords.map(name => ({ name })));
    assert.equal(big.matcher.id, 'aho-corasick');
    assert.ok(big.matcher instanceof AcMatcher);
});

test('G-DICT-FACADE: TrieMatcher is leftmost-longest like AC policy', () => {
    const trie = new TrieMatcher(['machine', 'learning', 'machine learning']);
    const got = trie.matchAll('machine learning model').map(m => m.keyword);
    assert.deepEqual(got, ['machine learning']);
});

test('G-DICT-SEGMENT: keyword hits take priority over entity hits and text is preserved', () => {
    const bundle = createDictionaryMatcher([{ name: '知识库' }, { name: '检索' }]);
    const text = '本地知识库检索系统';
    const segs = buildSegments(text, bundle, [{ start: 2, end: 5, kind: 'keyword' }]);
    assert.equal(segs.map(s => s.text).join(''), text);
    assert.deepEqual(segs.map(s => s.kind), ['plain', 'keyword', 'entity', 'plain']);
    assert.equal(segs.filter(s => s.kind === 'keyword').length, 1);
});

// ── DOM 聚合 ───────────────────────────────────────────────────
function makeStubDom() {
    class StubText {
        constructor(value) { this.nodeType = 3; this.nodeValue = value; this.parentElement = null; this.parentNode = null; }
    }
    class StubEl {
        constructor(tag) {
            this.nodeType = 1; this.tagName = tag; this.childNodes = []; this.parentElement = null;
            this.className = ''; this._textContent = '';
        }
        set textContent(value) {
            this._textContent = value == null ? '' : String(value);
            this.childNodes = [];
            if (this._textContent) {
                const t = new StubText(this._textContent);
                t.parentNode = this; t.parentElement = this;
                this.childNodes.push(t);
            }
        }
        get textContent() { return this._textContent; }
        appendChild(child) {
            this.childNodes.push(child);
            if (child) { child.parentNode = this; child.parentElement = this; }
            return child;
        }
        replaceChild(next, old) {
            const idx = this.childNodes.indexOf(old);
            if (idx === -1) return old;
            const inserted = next && next.nodeType === 1 && next.tagName === 'FRAGMENT'
                ? (next.childNodes || []).slice()
                : [next];
            for (const node of inserted) { node.parentNode = this; node.parentElement = this; }
            this.childNodes.splice(idx, 1, ...inserted);
            return old;
        }
        querySelectorAll() { return []; }
    }
    return { StubText, StubEl };
}

test('G-DICT-DOM: cross-node phrase is found on one logical block', () => {
    const { StubText, StubEl } = makeStubDom();
    const p = new StubEl('P');
    p.appendChild(new StubText('machine '));
    const strong = new StubEl('STRONG');
    strong.appendChild(new StubText('learning'));
    p.appendChild(strong);
    p.appendChild(new StubText(' model'));

    const blocks = extractTextBlocks(p);
    assert.equal(blocks.length, 1);
    assert.equal(blocks[0].text, 'machine learning model');

    const ac = new AcMatcher(['machine learning']);
    const [hit] = ac.matchAll(blocks[0].text);
    assert.equal(hit.start, 0);
    assert.equal(hit.end, 16);

    const mapped = mapBlockRangeToNodes(blocks[0], hit.start, hit.end);
    assert.equal(mapped.length, 2);
    assert.deepEqual(mapped.map(m => [m.start, m.end]), [[0, 8], [0, 8]]);
});

test('G-DICT-DOM: block-level boundaries split paragraphs so phrases do not span them', () => {
    const { StubText, StubEl } = makeStubDom();
    const root = new StubEl('DIV');
    const p1 = new StubEl('P');
    p1.appendChild(new StubText('machine'));
    const p2 = new StubEl('P');
    p2.appendChild(new StubText('learning'));
    root.appendChild(p1);
    root.appendChild(p2);
    const blocks = extractTextBlocks(root);
    assert.deepEqual(blocks.map(b => b.text), ['machine', 'learning']);
});

test('G-DICT-DOM: excluded selectors are declared and consulted', () => {
    const src = fs.readFileSync(new URL('../app/services/reader/matching/TextBlockExtractor.js', import.meta.url), 'utf8');
    assert.ok(src.includes('code') && src.includes('pre') && src.includes('.reader-ner-entity'));
});

// ── 渲染器 ─────────────────────────────────────────────────────
test('G-DICT-RENDER: HighlightApiRenderer registers and clears by name', () => {
    const registry = new Map();
    const fakeApi = {
        CSS: { highlights: { set: (k, v) => registry.set(k, v), get: k => registry.get(k), delete: k => registry.delete(k) } },
        Highlight: class { constructor(...r) { this.ranges = r; this.size = r.length; } }
    };
    assert.equal(supportsHighlightApi(fakeApi), true);
    const renderer = new HighlightApiRenderer({ name: 'dict', api: fakeApi });
    assert.equal(renderer.isSupported(), true);
    assert.equal(renderer.render([1, 2, 3]), true);
    assert.equal(renderer.size, 3);
    renderer.clear();
    assert.equal(registry.has('dict'), false);
    assert.equal(renderer.render([]), true);
});

test('G-DICT-RENDER: MarkRenderer splits a text node without innerHTML', () => {
    const { StubText, StubEl } = makeStubDom();
    const doc = {
        createDocumentFragment: () => new StubEl('FRAGMENT'),
        createElement: tag => new StubEl(tag.toUpperCase()),
        createTextNode: v => new StubText(v)
    };
    const parent = new StubEl('P');
    const textNode = new StubText('abcdef');
    parent.appendChild(textNode);

    const renderer = new MarkRenderer({ document: doc });
    assert.equal(renderer.isSupported(), true);
    const ok = renderer.applyToTextNode(textNode, [{ start: 2, end: 4, kind: 'keyword' }]);
    assert.equal(ok, true);
    const rendered = parent.childNodes.map(c => (c.nodeType === 3 ? c.nodeValue : `<${c.className}>${c.childNodes.map(x => x.nodeValue || '').join('')}`));
    assert.deepEqual(rendered, ['ab', '<reader-mark>cd', 'ef']);
});

test('G-DICT-RENDER: MarkRenderer attaches entity metadata through callback', () => {
    const { StubText, StubEl } = makeStubDom();
    const doc = {
        createDocumentFragment: () => new StubEl('FRAGMENT'),
        createElement: tag => new StubEl(tag.toUpperCase()),
        createTextNode: v => new StubText(v)
    };
    const parent = new StubEl('P');
    parent.appendChild(new StubText('知识库'));
    const renderer = new MarkRenderer({ document: doc });
    const seen = [];
    renderer.applyToTextNode(parent.childNodes[0], [{ start: 0, end: 3, kind: 'entity', entity: { name: '知识库' } }], (el, entity) => {
        seen.push(entity.name);
        el.className = 'reader-ner-entity';
    });
    assert.deepEqual(seen, ['知识库']);
    assert.equal(parent.childNodes[0].className, 'reader-ner-entity');
});

// ── 字典契约与缓存（DICT-009 / DICT-010）────────────────────
test('G-DICT-STORE: contract normalizes mixed field names and resolves conflicts by weight', () => {
    const list = normalizeDictionaryEntries([
        '纯字符串词条',
        { name: '知识库', type: 'TERM', frequency: 3 },
        { Key: '检索', Type: 'CONCEPT' },
        { key: '知识库', weight: 10, type: 'CONCEPT' }
    ]);
    const byKey = new Map(list.map(e => [e.key, e]));
    assert.equal(byKey.size, 3);
    assert.equal(byKey.get('知识库').weight, 10);
    assert.equal(byKey.get('知识库').type, 'CONCEPT');
    assert.equal(byKey.get('检索').type, 'CONCEPT');
    assert.equal(byKey.get('纯字符串词条').type, 'TERM');
    assert.ok(list.every(e => e.id && e.matchMode === 'any'));
});

test('G-DICT-STORE: matcher cache reuses automaton for identical dictionaries', () => {
    const cache = new MatcherCache(2);
    const entries = Array.from({ length: 3000 }, (_, i) => ({ name: `术语${i}` }));
    const first = createDictionaryMatcher(entries, { cache });
    const second = createDictionaryMatcher(entries.map(e => ({ name: e.name })), { cache });
    assert.equal(cache.misses, 1);
    assert.equal(cache.hits, 1);
    assert.equal(first.matcher, second.matcher);
    assert.equal(first.matcher.id, 'aho-corasick');

    const different = createDictionaryMatcher([...entries, { name: '新增术语' }], { cache });
    assert.equal(cache.misses, 2);
    assert.notEqual(different.matcher, first.matcher);
    assert.equal(cache.size, 2);

    // LRU 上限：第三个不同字典会淘汰最旧的
    createDictionaryMatcher(entries.slice(0, 100), { cache });
    assert.equal(cache.size, 2);
});

test('G-DICT-STORE: cache:null bypasses caching for one-off builds', () => {
    const entries = [{ name: '临时' }];
    const a = createDictionaryMatcher(entries, { cache: null });
    const b = createDictionaryMatcher(entries, { cache: null });
    assert.notEqual(a.matcher, b.matcher);
});

test('G-DICT-STORE: per-entry whole-word mode filters substrings but keeps CJK', () => {
    const bundle = createDictionaryMatcher([
        { name: 'he', matchMode: 'whole-word' },
        { name: '库', matchMode: 'any' }
    ]);
    const text = 'the he 知识库';
    const ranges = [];
    bundle.matcher.scan(text, (s, e, pid) => {
        const entry = bundle.entries[pid];
        if (entry.matchMode === 'whole-word' && !isWholeWord(text, s, e)) return;
        ranges.push(text.slice(s, e));
    });
    assert.deepEqual(ranges, ['he', '库']);
});

// ── Worker 转移（TypedArray 可 transfer，避免结构化克隆拷贝）────
test('G-DICT-WORKER: toTransferable/restore round-trip keeps identical matches', () => {
    const words = ['machine learning', '知识库', '检索', 'depth'];
    const original = new AcMatcher(words);
    const payload = original.toTransferable();
    const buffers = AcMatcher.typedArraysOf(payload);
    assert.equal(buffers.length, 8);
    assert.ok(buffers.every(b => b instanceof ArrayBuffer && b.byteLength > 0));

    const restored = new AcMatcher([], { state: payload.state, words: payload.words, caseFold: payload.caseFold });
    const text = 'machine learning 使用知识库检索 depth';
    assert.deepEqual(restored.matchAll(text).map(m => m.keyword), original.matchAll(text).map(m => m.keyword));
    assert.equal(restored.size, words.length);
});

// ── 预编译正则复用（DICT-003 邻域：逐行渲染不再 new RegExp）──
test('G-DICT-REGEX: compileHighlightPattern is reusable and matches splitHighlightSegments', () => {
    const re = compileHighlightPattern('keyword', false);
    assert.ok(re);
    const a = splitHighlightSegmentsWith(re, 'a keyword b');
    const b = splitHighlightSegmentsWith(re, 'another keyword here');
    const c = splitHighlightSegments('another keyword here', 'keyword', false);
    assert.deepEqual(b, c);
    assert.deepEqual(a.map(s => s.match), [false, true, false]);

    // 非法正则退化为字面量，且函数级兼容入口行为不变
    const bad = compileHighlightPattern('[', true);
    assert.ok(bad);
    assert.deepEqual(splitHighlightSegmentsWith(bad, 'a[b').map(s => s.text), ['a', '[', 'b']);

    // 命中上限：超过 64 次后停止，避免病态正则占满主线程
    const many = splitHighlightSegmentsWith(compileHighlightPattern('a', false), 'a'.repeat(200));
    assert.equal(many.filter(s => s.match).length, 64);
});
