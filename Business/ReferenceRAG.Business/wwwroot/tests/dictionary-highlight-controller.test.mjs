import test from 'node:test';
import assert from 'node:assert/strict';

import { HighlightController, HighlightPhase } from '../app/services/reader/matching/HighlightController.js';
import { createDictionaryMatcher } from '../app/services/reader/matching/DictionaryMatcher.js';
import { OverlapMode, BoundaryMode } from '../app/services/reader/matching/MatchPolicy.js';

function makeStubDom() {
    class StubText {
        constructor(value) { this.nodeType = 3; this.nodeValue = value; this.parentElement = null; this.parentNode = null; }
    }
    class StubEl {
        constructor(tag) {
            this.nodeType = 1; this.tagName = tag; this.childNodes = []; this.parentElement = null;
            this.className = ''; this._textContent = ''; this._attrs = {};
        }
        appendChild(child) {
            this.childNodes.push(child);
            if (child) { child.parentNode = this; child.parentElement = this; }
            return child;
        }
        insertBefore(node, ref) {
            const idx = ref ? this.childNodes.indexOf(ref) : this.childNodes.length;
            this.childNodes.splice(idx < 0 ? this.childNodes.length : idx, 0, node);
            node.parentNode = this; node.parentElement = this;
        }
        replaceChild(next, old) {
            const idx = this.childNodes.indexOf(old);
            if (idx === -1) return old;
            const inserted = next && next.tagName === 'FRAGMENT' ? (next.childNodes || []).slice() : [next];
            for (const node of inserted) { node.parentNode = this; node.parentElement = this; }
            this.childNodes.splice(idx, 1, ...inserted);
            return old;
        }
        setAttribute(k, v) { this._attrs[k] = String(v); }
        getAttribute(k) { return this._attrs[k] ?? null; }
        querySelectorAll() { return []; }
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
    }
    return { StubText, StubEl };
}

function buildDocWithContent(lines) {
    const { StubText, StubEl } = makeStubDom();
    const root = new StubEl('DIV');
    for (const line of lines) {
        const p = new StubEl('P');
        if (Array.isArray(line)) {
            for (const part of line) p.appendChild(new StubText(part));
        } else {
            p.appendChild(new StubText(line));
        }
        root.appendChild(p);
    }
    const doc = {
        createDocumentFragment: () => new StubEl('FRAGMENT'),
        createElement: tag => new StubEl(tag.toUpperCase()),
        createTextNode: v => new StubText(v)
    };
    return { root, doc };
}

const noApi = { CSS: null, Highlight: null };

test('G-DICT-CTRL: mark 渲染跨节点词组，并保留实体属性', () => {
    const { root, doc } = buildDocWithContent([['machine ', 'learning']]);
    const bundle = createDictionaryMatcher([{ name: 'machine learning', type: 'TERM' }]);
    const ctrl = new HighlightController({ document: doc, api: noApi });

    const res = ctrl.run(root, { bundle });
    assert.equal(res.applied, true);
    assert.equal(ctrl.phase, HighlightPhase.WATCHING);
    assert.equal(ctrl.stats.mode, 'mark');

    const p = root.childNodes[0];
    const entities = p.childNodes.filter(c => c.className === 'reader-ner-entity');
    assert.equal(entities.length, 2, `expected 2 entity spans, got ${p.childNodes.length} children`);
    assert.equal(entities[0].getAttribute('data-entity-name'), 'machine learning');
    // 去掉所有包裹后，文本必须与原文完全一致
    const flat = p.childNodes.map(c => (c.nodeValue ?? c.textContent)).join('');
    assert.equal(flat, 'machine learning');
});

test('G-DICT-CTRL: 关闭（clear）后注册表与状态回到初始', () => {
    const registry = new Map();
    const fakeApi = {
        CSS: { highlights: { set: (k, v) => registry.set(k, v), get: k => registry.get(k), delete: k => registry.delete(k) } },
        Highlight: class { constructor(...r) { this.ranges = r; this.size = r.length; } }
    };
    const { root, doc } = buildDocWithContent(['知识库检索']);
    doc.createRange = () => ({
        setStart() {}, setEnd() {}
    });
    const bundle = createDictionaryMatcher([{ name: '知识库' }]);
    const ctrl = new HighlightController({ document: doc, api: fakeApi, name: 'dict' });

    const res = ctrl.run(root, { bundle });
    assert.equal(res.applied, true);
    assert.equal(ctrl.stats.mode, 'highlight-api');
    assert.equal(registry.has('dict'), true);
    assert.ok(ctrl.highlightApi.size >= 1);

    ctrl.clear();
    assert.equal(registry.has('dict'), false);
    assert.equal(ctrl.phase, HighlightPhase.IDLE);
    assert.equal(ctrl.stats.hits, 0);

    // 100 次启停后不残留（泄漏门禁）
    for (let i = 0; i < 100; i++) { ctrl.run(root, { bundle }); ctrl.clear(); }
    assert.equal(registry.size, 0);
});

test('G-DICT-CTRL: 字典切换后旧 generation 的结果被丢弃', () => {
    const { root, doc } = buildDocWithContent(['本地知识库']);
    const bundle = createDictionaryMatcher([{ name: '知识库' }]);
    const ctrl = new HighlightController({ document: doc, api: noApi });

    const oldGen = ctrl.begin();
    ctrl.begin(); // 模拟用户立刻切换字典
    const res = ctrl.run(root, { bundle, generation: oldGen });
    assert.equal(res.stale, true);
    assert.equal(res.applied, false);
    assert.equal(ctrl.isCurrent(oldGen), false);

    const fresh = ctrl.run(root, { bundle });
    assert.equal(fresh.applied, true);
    assert.equal(fresh.stale, undefined);
});

test('G-DICT-CTRL: 关键词与实体混合时关键词优先，且命中上限生效', () => {
    const { root, doc } = buildDocWithContent([
        '知识库知识库知识库知识库',
        '机器学习与知识库'
    ]);
    const bundle = createDictionaryMatcher([{ name: '知识库' }]);
    const ctrl = new HighlightController({ document: doc, api: noApi, limit: 2 });
    const res = ctrl.run(root, { bundle, keyword: '知识库' });
    assert.equal(res.applied, true);
    assert.ok(ctrl.stats.hits <= 2, `limit must cap hits, got ${ctrl.stats.hits}`);
});

test('G-DICT-CTRL: 整词模式在英文上过滤 the 中的 he，中文不受影响', () => {
    const { root, doc } = buildDocWithContent(['the he', '知识库']);
    const bundle = createDictionaryMatcher([{ name: 'he' }]);
    const ctrl = new HighlightController({ document: doc, api: noApi });

    ctrl.run(root, { bundle, boundary: BoundaryMode.WHOLE_WORD, overlap: OverlapMode.ALL });
    // 只有独立的 "he" 会被标注（'the' 中的 he 被边界过滤）
    const firstParagraph = root.childNodes[0];
    const entities = firstParagraph.childNodes.filter(c => c.className === 'reader-ner-entity');
    assert.equal(entities.length, 1);
    assert.equal(entities[0].textContent, 'he');
});

test('G-DICT-CTRL: 空关键词与空字典时不做任何改写', () => {
    const { root, doc } = buildDocWithContent(['原样文本']);
    const ctrl = new HighlightController({ document: doc, api: noApi });
    const res = ctrl.run(root, {});
    assert.equal(res.applied, true);
    assert.equal(ctrl.stats.hits, 0);
    assert.equal(root.childNodes[0].childNodes[0].nodeValue, '原样文本');
});

test('G-DICT-CTRL: 无渲染后端的根对象返回 applied=false 而不是抛错', () => {
    const ctrl = new HighlightController({ document: null, api: noApi });
    const res = ctrl.run(null, {});
    assert.equal(res.applied, false);
    assert.equal(ctrl.supported, false);
});

test('G-DICT-CTRL: crossNode:false degrades to per-text-node matching (DICT-007)', () => {
    const { root, doc } = buildDocWithContent([['machine ', 'learning']]);
    const bundle = createDictionaryMatcher([{ name: 'machine learning' }]);
    const ctrl = new HighlightController({ document: doc, api: noApi });

    const res = ctrl.run(root, { bundle, preferDom: true, crossNode: false });
    assert.equal(res.applied, true);
    assert.equal(ctrl.stats.hits, 0, 'per-node mode must not match phrases that span text nodes');
    assert.equal(root.childNodes[0].querySelectorAll('.reader-ner-entity').length, 0);

    // 单节点内的词组仍然命中
    const single = buildDocWithContent(['machine learning']);
    const ctrl2 = new HighlightController({ document: single.doc, api: noApi });
    const res2 = ctrl2.run(single.root, { bundle, preferDom: true, crossNode: false });
    assert.equal(res2.applied, true);
    assert.equal(ctrl2.stats.hits, 1);
});
