/**
 * TextBlockExtractor: 把 DOM 子树中的可见文本聚合成"逻辑文本块"，并维护
 * 逻辑偏移 ↔ TextNode 的映射，用于跨节点词组匹配。
 *
 * 为什么不能把每个 TextNode 单独匹配：
 * `<p>machine <strong>learning</strong></p>` 中 "machine learning" 跨两个节点，
 * 逐节点扫描会漏掉（实测约 3–4% 命中丢失，见 docs/字典匹配高亮-性能实测.md）。
 *
 * 不触碰 document 类型：仅调用传入的 node 上的标准属性，因此可在极简
 * DOM stub 与真实浏览器中复用。
 */

const DEFAULT_SKIP_SELECTOR = 'code, pre, mark, a, .reader-ner-entity, script, style, textarea';
const BLOCK_TAGS = new Set([
    'ADDRESS', 'ARTICLE', 'ASIDE', 'BLOCKQUOTE', 'DIV', 'DL', 'FIELDSET', 'FIGCAPTION', 'FIGURE',
    'FOOTER', 'FORM', 'H1', 'H2', 'H3', 'H4', 'H5', 'H6', 'HEADER', 'HR', 'LI', 'MAIN', 'NAV',
    'OL', 'P', 'PRE', 'SECTION', 'TABLE', 'TBODY', 'TD', 'TFOOT', 'TH', 'THEAD', 'TR', 'UL'
]);

/**
 * 遍历 root 下的文本节点，按块级元素边界切分成逻辑块。
 * @param {any} root DOM 容器（需实现 querySelectorAll / childNodes / nodeType / parentElement）
 * @param {{skipSelector?: string, textNodeType?: number, elementType?: number}} [options]
 * @returns {Array<{text: string, nodes: Array<{node:any, start:number, end:number}>}>}
 */
export function extractTextBlocks(root, options = {}) {
    if (!root) return [];
    const perTextNode = options.perTextNode === true;
    const skipSelector = options.skipSelector || DEFAULT_SKIP_SELECTOR;
    const TEXT_NODE = options.textNodeType || 3;
    const ELEMENT_NODE = options.elementType || 1;

    // 1. 收集被排除的祖先（一次查询，避免每个文本节点都 closest）
    const excluded = new Set();
    if (typeof root.querySelectorAll === 'function') {
        for (const el of root.querySelectorAll(skipSelector)) excluded.add(el);
    }

    const isExcluded = (node) => {
        let cur = node.parentElement;
        while (cur && cur !== root) {
            if (excluded.has(cur)) return true;
            cur = cur.parentElement;
        }
        return false;
    };

    // 2. 按文档顺序遍历，遇到块级元素边界就收束当前块
    const blocks = [];
    let current = null;
    let pendingAnchor = null;

    const flush = () => {
        if (!current) { pendingAnchor = null; return; }
        // 去掉块首尾的纯空白，避免把"段落之间的换行"算成可匹配文本
        const text = current.text;
        const nodes = current.nodes;
        const anchor = current.anchor || pendingAnchor || root;
        pendingAnchor = null;
        current = null;
        if (!text.trim()) return;
        blocks.push({ text, nodes, anchor });
    };

    const appendText = (node) => {
        const raw = node.nodeValue;
        if (!raw) return;
        if (!current) current = { text: '', nodes: [], anchor: pendingAnchor || root };
        const start = current.text.length;
        current.text += raw;
        current.nodes.push({ node, start, end: start + raw.length });
    };

    const walk = (node) => {
        if (!node) return;
        if (node.nodeType === TEXT_NODE) {
            if (!isExcluded(node)) {
                appendText(node);
                // 逐节点模式：每个 TextNode 自成一块，保证"关闭跨节点"时行为完全等价于旧实现
                if (perTextNode) flush();
            }
            return;
        }
        if (node.nodeType !== ELEMENT_NODE) return;
        if (excluded.has(node)) return;
        const tag = (node.tagName || '').toUpperCase();
        const isBlock = BLOCK_TAGS.has(tag) || perTextNode;
        if (isBlock) {
            flush();
            pendingAnchor = node;
        }
        const children = node.childNodes || [];
        for (let i = 0; i < children.length; i++) walk(children[i]);
        if (isBlock) flush();
    };

    const children = (root.childNodes && root.childNodes.length) ? root.childNodes : [root];
    for (let i = 0; i < children.length; i++) walk(children[i]);
    flush();
    return blocks;
}

/**
 * 把逻辑块中的命中区间映射回"每个 TextNode 上的局部区间"。
 * 一个命中可以跨多个节点，因此返回多段。
 *
 * @param {{nodes: Array<{node:any,start:number,end:number}>}} block
 * @param {number} start 块内偏移（含）
 * @param {number} end 块内偏移（不含）
 * @returns {Array<{node:any, start:number, end:number}>} start/end 为节点内部的局部偏移
 */
export function mapBlockRangeToNodes(block, start, end) {
    const out = [];
    if (!block || end <= start) return out;
    for (const entry of block.nodes) {
        const overlapStart = Math.max(start, entry.start);
        const overlapEnd = Math.min(end, entry.end);
        if (overlapEnd <= overlapStart) continue;
        out.push({
            node: entry.node,
            start: overlapStart - entry.start,
            end: overlapEnd - entry.start
        });
    }
    return out;
}
