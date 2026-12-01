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
export function compileHighlightPattern(pattern = '', isRegex = false) {
    const query = typeof pattern === 'string' ? pattern.trim() : '';
    if (!query) return null;
    const escape = (s) => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    try {
        return new RegExp(isRegex ? query : escape(query), 'gi');
    } catch {
        // 非法正则回退为字面量大小写不敏感匹配
        return new RegExp(escape(query), 'gi');
    }
}

export const HIGHLIGHT_MAX_MATCHES = 64;

/**
 * 使用预编译正则分段。逐行渲染时每轮查询编译一次并复用，
 * 避免每行 new RegExp（实测约 5× 耗时，见 docs/字典匹配高亮-性能实测.md）。
 */
export function splitHighlightSegmentsWith(regex, text) {
    const str = text == null ? '' : String(text);
    if (!str || !regex) {
        return [{ text: str, match: false }];
    }

    const segments = [];
    let lastIndex = 0;
    let matchCount = 0;
    let m;
    regex.lastIndex = 0;
    while ((m = regex.exec(str)) !== null && matchCount < HIGHLIGHT_MAX_MATCHES) {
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

export function splitHighlightSegments(text, pattern = '', isRegex = false) {
    return splitHighlightSegmentsWith(compileHighlightPattern(pattern, isRegex), text);
}

export const ReadingWidth = Object.freeze({
    NARROW: 'narrow', // 680px 经典阅读版心
    MEDIUM: 'medium', // 840px 标准舒适版心
    FULL: 'full'      // 100% 铺满
});

export function resolveReadingWidthStyle(widthMode = ReadingWidth.MEDIUM) {
    if (widthMode === ReadingWidth.NARROW) {
        return { maxWidth: '680px', margin: '0 auto', width: '100%' };
    }
    if (widthMode === ReadingWidth.MEDIUM) {
        return { maxWidth: '840px', margin: '0 auto', width: '100%' };
    }
    return { maxWidth: '100%', width: '100%' };
}

export const ReadingTheme = Object.freeze({
    AUTO: 'auto',
    SEPIA: 'sepia',
    GREEN: 'green',
    NIGHT: 'night'
});

export const READING_THEME_PRESETS = Object.freeze({
    [ReadingTheme.AUTO]: { label: '默认主题', background: null, color: null, gutterBg: 'rgba(128, 128, 128, 0.08)' },
    [ReadingTheme.SEPIA]: { label: '羊皮纸', background: '#f4ecd8', color: '#433422', gutterBg: 'rgba(95, 75, 50, 0.07)' },
    [ReadingTheme.GREEN]: { label: '护眼绿', background: '#cce8cf', color: '#1a3b2b', gutterBg: 'rgba(26, 59, 43, 0.07)' },
    [ReadingTheme.NIGHT]: { label: '柔和暗夜', background: '#18181c', color: '#c8c8cc', gutterBg: 'rgba(255, 255, 255, 0.05)' }
});

export function resolveReadingThemeStyle(theme = ReadingTheme.AUTO, themeVars = {}) {
    const preset = READING_THEME_PRESETS[theme] || READING_THEME_PRESETS[ReadingTheme.AUTO];
    return {
        background: preset.background || themeVars.cardColor || 'transparent',
        color: preset.color || themeVars.textColorBase || 'inherit',
        gutterBg: preset.gutterBg
    };
}

export const ReadingFont = Object.freeze({
    AUTO: 'auto',
    SANS: 'sans',
    SERIF: 'serif',
    MONO: 'mono'
});

export function resolveReadingFontFamily(fontKey = ReadingFont.AUTO, viewerMode = 'text') {
    if (fontKey === ReadingFont.SERIF) {
        return '"Source Han Serif SC", "Noto Serif SC", "Songti SC", "SimSun", Georgia, serif';
    }
    if (fontKey === ReadingFont.SANS) {
        return '-apple-system, BlinkMacSystemFont, "PingFang SC", "Microsoft YaHei", sans-serif';
    }
    if (fontKey === ReadingFont.MONO) {
        return '"Cascadia Code", Consolas, Monaco, monospace';
    }
    return viewerMode === 'code'
        ? '"Cascadia Code", Consolas, Monaco, monospace'
        : '-apple-system, BlinkMacSystemFont, "PingFang SC", "Microsoft YaHei", sans-serif';
}
