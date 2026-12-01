/**
 * HighlightRenderer: 渲染后端适配器（Adapter）。
 *
 * 两条路线：
 * - `HighlightApiRenderer`：CSS Custom Highlight API，零 DOM 改动；
 *   但 ::highlight() 仅支持 color / background-color / text-decoration / text-shadow
 *   / -webkit-text-stroke-*，没有 hover 与事件，因此只用于"纯视觉"高亮。
 * - `MarkRenderer`：<mark> / <span> 分段，兼容全部浏览器，支持 hover 与点击。
 *
 * 二者接收同样的 `Range[]`，由调用方决定用哪一个。
 */

export function supportsHighlightApi(target = globalThis) {
    return Boolean(target && target.CSS && target.CSS.highlights && typeof target.Highlight === 'function');
}

/**
 * @param {Object} options
 * @param {string} options.name 注册名（CSS.highlights key，同时也是 ::highlight(name) 的标识）
 * @param {any} options.api 提供 CSS / Highlight 构造器的对象（便于测试注入）
 */
export class HighlightApiRenderer {
    constructor({ name = 'dictionary', api = globalThis } = {}) {
        this.name = name;
        this.api = api;
        this.enabled = supportsHighlightApi(api);
    }

    isSupported() {
        return this.enabled;
    }

    /**
     * @param {any[]} ranges
     */
    render(ranges) {
        if (!this.enabled) return false;
        const { CSS, Highlight } = this.api;
        if (!ranges || ranges.length === 0) {
            CSS.highlights.delete(this.name);
            return true;
        }
        CSS.highlights.set(this.name, new Highlight(...ranges));
        return true;
    }

    clear() {
        if (!this.enabled) return false;
        this.api.CSS.highlights.delete(this.name);
        return true;
    }

    /** 便于诊断和泄漏测试 */
    get size() {
        if (!this.enabled) return 0;
        const hl = this.api.CSS.highlights.get(this.name);
        return hl ? hl.size : 0;
    }
}

/**
 * <mark> 分段渲染器：把逻辑块命中改写为分段 DOM。
 * 仅使用 createTextNode/createElement/textContent，禁止字符串拼接 HTML。
 */
export class MarkRenderer {
    /**
     * @param {Object} options
     * @param {any} options.document 提供 createDocumentFragment/createElement/createTextNode 的对象
     * @param {string} [options.markClass]
     * @param {string} [options.entityClass]
     */
    constructor({ document: doc, markClass = 'reader-mark', entityClass = 'reader-ner-entity' } = {}) {
        this.doc = doc;
        this.markClass = markClass;
        this.entityClass = entityClass;
        this.generation = 0;
    }

    isSupported() {
        return Boolean(this.doc && typeof this.doc.createDocumentFragment === 'function');
    }

    /**
     * 把一个文本节点按区间改写为片段，并替换原节点。
     * @param {any} textNode
     * @param {Array<{start:number,end:number,kind?:string,entity?:object}>} ranges 节点内部相对偏移
     * @param {(entity:object)=>void} [onEntity] 可选的实体样式/属性回调
     * @returns {boolean} 是否发生了替换
     */
    applyToTextNode(textNode, ranges, onEntity) {
        if (!this.isSupported() || !textNode || !ranges || ranges.length === 0) return false;
        const text = textNode.nodeValue || '';
        const doc = this.doc;
        const frag = doc.createDocumentFragment();
        let cursor = 0;
        for (const r of ranges) {
            const start = Math.max(cursor, Math.max(0, r.start));
            const end = Math.min(text.length, Math.max(start, r.end));
            if (end <= start) continue;
            if (start > cursor) frag.appendChild(doc.createTextNode(text.slice(cursor, start)));
            const el = doc.createElement('span');
            if (r.kind === 'entity') {
                el.className = this.entityClass;
                if (onEntity) onEntity(el, r.entity);
            } else {
                el.className = this.markClass;
            }
            el.textContent = text.slice(start, end);
            frag.appendChild(el);
            cursor = end;
        }
        if (cursor === 0) return false;
        if (cursor < text.length) frag.appendChild(doc.createTextNode(text.slice(cursor)));
        textNode.parentNode.replaceChild(frag, textNode);
        return true;
    }
}
