/**
 * TextLayoutStrategy: 长行排版策略 (Strategy Pattern)
 *
 * 搜索结果页与文档阅读器共享同一套折行语义，避免两处样式漂移。
 * 折行本质是 CSS `white-space: pre-wrap`（CodeMirror 的
 * `EditorView.lineWrapping` 亦为此实现），无需引入任何第三方库。
 */

export const TextLayout = Object.freeze({
    WRAP: 'wrap',
    NO_WRAP: 'no-wrap'
});

/**
 * 行文本样式。折行时允许任意断点（应对无空格长串），
 * 不折行时保留 `pre` 与横向滚动。
 * @param {string} mode TextLayout.WRAP | TextLayout.NO_WRAP
 */
export function resolveLineStyle(mode = TextLayout.WRAP) {
    const wrap = mode === TextLayout.WRAP;
    return {
        flex: 1,
        minWidth: 0,
        whiteSpace: wrap ? 'pre-wrap' : 'pre',
        wordBreak: wrap ? 'break-word' : 'normal',
        overflowWrap: wrap ? 'anywhere' : 'normal',
        overflowX: wrap ? 'hidden' : 'auto'
    };
}

/** 行号装订线：折行后必须顶部对齐，否则行号会漂浮在段落中间 */
export function resolveGutterStyle() {
    return {
        flexShrink: 0,
        alignSelf: 'flex-start',
        paddingTop: '2px'
    };
}

/** 行容器：折行后按顶部对齐，避免行号与文本错位 */
export function resolveRowStyle() {
    return {
        display: 'flex',
        alignItems: 'flex-start'
    };
}

/**
 * 纯文本安全的关键词高亮分段器（不生成 HTML 字符串，彻底杜绝 XSS）。
 * @param {string} text 单行原始文本
 * @param {string} pattern 高亮关键词或正则模式
 * @param {boolean} isRegex 是否作为正则匹配
 * @returns {Array<{text: string, match: boolean}>}
 */
export function splitHighlightSegments(text, pattern = '', isRegex = false) {
    const str = text == null ? '' : String(text);
    const query = typeof pattern === 'string' ? pattern.trim() : '';
    if (!str || !query) {
        return [{ text: str, match: false }];
    }

    let regex = null;
    try {
        const source = isRegex ? query : query.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
        regex = new RegExp(source, 'gi');
    } catch {
        // 非法正则回退为字面量大小写不敏感匹配
        const escaped = query.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
        regex = new RegExp(escaped, 'gi');
    }

    const segments = [];
    let lastIndex = 0;
    let matchCount = 0;
    let m;
    while ((m = regex.exec(str)) !== null && matchCount < 64) {
        if (m[0].length === 0) {
            regex.lastIndex += 1;
            continue;
        }
        if (m.index > lastIndex) {
            segments.push({ text: str.slice(lastIndex, m.index), match: false });
        }
        segments.push({ text: m[0], match: true });
        lastIndex = m.index + m[0].length;
        matchCount += 1;
    }

    if (segments.length === 0) {
        return [{ text: str, match: false }];
    }
    if (lastIndex < str.length) {
        segments.push({ text: str.slice(lastIndex), match: false });
    }
    return segments;
}
