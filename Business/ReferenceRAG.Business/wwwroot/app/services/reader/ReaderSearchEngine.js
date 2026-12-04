/**
 * ReaderSearchEngine.js: 阅读器多模态检索与标注计算引擎 (Strategy & Adapter Pattern)
 * 统一处理：
 * 1. 内存全文/正则关键字搜索 (Find Widget) 与命中行导航
 * 2. 实体类型色彩映射与 Hover 卡片 payload
 * 3. Markdown 行号锚点渲染与定位
 *
 * 字典匹配（Trie / AC）已迁移到 app/services/reader/matching/。
 */

export const EntityType = Object.freeze({
    PERSON: 'PERSON',     // 人名
    LOCATION: 'LOCATION', // 地名/地点
    ORG: 'ORG',           // 组织机构/门派
    TERM: 'TERM'          // 专业术语/概念
});

export const EntityTypeLabels = Object.freeze({
    [EntityType.PERSON]: { label: '人名', color: '#18a058', bg: 'rgba(24, 160, 88, 0.10)', tagType: 'success' },
    [EntityType.LOCATION]: { label: '地名', color: '#2080f0', bg: 'rgba(32, 128, 240, 0.10)', tagType: 'info' },
    [EntityType.ORG]: { label: '机构/门派', color: '#f0a020', bg: 'rgba(240, 160, 32, 0.10)', tagType: 'warning' },
    [EntityType.TERM]: { label: '术语/概念', color: '#8a2be2', bg: 'rgba(138, 43, 226, 0.10)', tagType: 'default' }
});

export function resolveEntityMeta(type = 'TERM') {
    const key = String(type || 'TERM').toUpperCase();
    return EntityTypeLabels[key] || EntityTypeLabels[EntityType.TERM];
}

export async function locateDocumentPassages({ query, document, searchIndex, searchLines, readRange, signal }) {
    const normalize = value => value.replace(/\s+/g, ' ').trim();
    const hits = [];
    if (document) {
        try {
            const candidates = await searchIndex({
                query, topK: 6, mode: 'auto', allowDegrade: true,
                knowledgeBaseIds: [document.kbId], documentIds: [document.documentId]
            });
            signal.throwIfAborted();
            for (const hit of candidates) {
                if (hit.knowledgeBaseId !== document.kbId || hit.documentId !== document.documentId) continue;
                const text = normalize(hit.excerpt || '');
                if (!text) continue;
                const { startLine, endLine } = hit;
                let verified = false;
                if (Number.isSafeInteger(startLine) && Number.isSafeInteger(endLine) &&
                    startLine > 0 && endLine >= startLine && endLine - startLine < 200) {
                    try {
                        const lines = await readRange(startLine, endLine);
                        verified = normalize(lines.join('\n')).includes(text);
                    } catch {
                        signal.throwIfAborted();
                    }
                }
                signal.throwIfAborted();
                const channels = hit.channels ?? [];
                const lexical = channels.includes('lexical');
                const vector = channels.includes('vector');
                hits.push({
                    text: hit.excerpt, startLine: verified ? startLine : null, endLine: verified ? endLine : null,
                    sourceLabel: lexical && vector ? '混合召回' : vector ? '向量召回' : lexical ? '词法召回' : ''
                });
            }
        } catch {
            signal.throwIfAborted();
        }
    }
    if (hits.some(hit => hit.startLine !== null)) return hits;

    try {
        const lines = await searchLines(query);
        signal.throwIfAborted();
        const exact = lines.filter(line => Number.isSafeInteger(line) && line > 0)
            .map(line => ({ startLine: line, endLine: line, text: query, sourceLabel: '文件内原文' }));
        return [...exact, ...hits].slice(0, 6);
    } catch (error) {
        signal.throwIfAborted();
        if (hits.length === 0) throw error;
        return hits;
    }
}

export class ReaderSearchEngine {
    /**
     * 在行列表集合中高效执行内存关键字/正则搜索
     * @param {Array<{line: number, text: string}>} lines
     * @param {string} query
     * @param {boolean} isRegex
     * @param {number} maxHits
     * @returns {Array<{line: number, lineIndex: number, matchText: string, charOffset: number}>}
     */
    static findKeywordMatches(lines = [], query = '', isRegex = false, maxHits = 1000) {
        const q = typeof query === 'string' ? query.trim() : '';
        if (!q || !Array.isArray(lines) || lines.length === 0) {
            return [];
        }

        let regex;
        try {
            const pattern = isRegex ? q : q.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
            regex = new RegExp(pattern, 'gi');
        } catch {
            const escaped = q.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
            regex = new RegExp(escaped, 'gi');
        }

        const hits = [];
        for (let i = 0; i < lines.length; i++) {
            const item = lines[i];
            const text = item.text || '';
            regex.lastIndex = 0;
            let m;
            while ((m = regex.exec(text)) !== null) {
                if (m[0].length === 0) {
                    regex.lastIndex += 1;
                    continue;
                }
                hits.push({
                    line: item.line,
                    lineIndex: i,
                    matchText: m[0],
                    charOffset: m.index
                });
                if (hits.length >= maxHits) {
                    return hits;
                }
            }
        }
        return hits;
    }

    /**
     * 使用 marked.lexer 逐块计算源码行号并注入 id="line-N" 与 data-line="N"，
     * 使 Markdown 渲染模式与源码行号、TOC 大纲实现精确双向锚定。
     * @param {Object} markedInstance - marked 库实例
     * @param {string} content - Markdown 原始文本
     * @returns {string} 注入行号锚点后的 HTML
     */
    static renderMarkdownWithLineAnchors(markedInstance, content = '', baseLine = 1) {
        if (!markedInstance || !content) return '';
        const normalized = String(content).replace(/\r\n/g, '\n');
        const tokens = markedInstance.lexer(normalized);
        let lineCursor = Math.max(1, Number(baseLine) || 1);
        const htmlParts = [];

        for (const token of tokens) {
            const startLine = lineCursor;
            const raw = token.raw || '';
            for (let i = 0; i < raw.length; i++) {
                if (raw.charCodeAt(i) === 10) lineCursor++;
            }
            if (token.type === 'space') continue;

            const subTokens = [token];
            subTokens.links = tokens.links || {};
            const html = markedInstance.parser(subTokens);
            if (!html) continue;

            const anchored = html.replace(
                /^<([a-z0-9]+)/i,
                (full, tag) => `<${tag} id="line-${startLine}" data-line="${startLine}"`
            );
            htmlParts.push(anchored);
        }

        return htmlParts.join('');
    }

    /**
     * 在渲染模式容器内二分查找 <= targetLine 的最近锚点元素（解决行号落在长段落内部时找不到精确 ID 的问题）。
     * @param {HTMLElement} container
     * @param {number} targetLine
     * @returns {HTMLElement|null}
     */
    static findNearestMarkdownAnchor(container, targetLine) {
        if (!container || !targetLine) return null;
        const exact = container.querySelector(`#line-${targetLine}`);
        if (exact) return exact;

        const nodes = container.querySelectorAll('[data-line]');
        if (!nodes || nodes.length === 0) return null;

        let lo = 0;
        let hi = nodes.length - 1;
        let best = nodes[0];
        while (lo <= hi) {
            const mid = (lo + hi) >> 1;
            const line = Number(nodes[mid].getAttribute('data-line') || 0);
            if (line <= targetLine) {
                best = nodes[mid];
                lo = mid + 1;
            } else {
                hi = mid - 1;
            }
        }
        return best;
    }
}
