/**
 * LayoutPreference: 排版偏好与阅读进度的轻量持久化 (Repository Pattern)
 *
 * 折行、行号、版心、纸张主题、字号、行距及阅读进度均持久化到 localStorage，
 * 隐私模式或禁用存储时静默回退默认值，不阻断渲染。
 */

const PREFIX = 'referencerag.layout.';
const PROGRESS_KEY = 'referencerag.reader.progress.v1';
const MAX_PROGRESS_RECORDS = 50;

export const LayoutPreferenceKey = Object.freeze({
    READER_WRAP: 'reader.wrapLines',
    FILE_SEARCH_WRAP: 'fileSearch.wrapLines',
    // 耗时链瀑布图明细的展开状态：默认折叠（只留汇总标签），用户手动展开后记住选择
    TIMING_WATERFALL_EXPANDED: 'timingWaterfall.expanded',
    READER_SHOW_LINES: 'reader.showLineNumbers',
    READER_WIDTH: 'reader.readingWidth',
    READER_THEME: 'reader.readingTheme',
    READER_FONT_FAMILY: 'reader.fontFamily',
    READER_FONT_SIZE: 'reader.fontSize',
    READER_LINE_HEIGHT: 'reader.lineHeight',
    READER_WINDOW_MAX_LINES: 'reader.windowMaxLines',
    READER_PAGINATION_MODE: 'reader.paginationMode',
    READER_NER_ENABLED: 'reader.nerEnabled',
    READER_REFLOW_MODE: 'reader.reflowMode'
});

export function readLayoutPreference(key, fallback = true) {
    try {
        const raw = globalThis.localStorage?.getItem(PREFIX + key);
        if (raw === null || raw === undefined) return fallback;
        return raw === 'true' || raw === '1';
    } catch {
        return fallback;
    }
}

export function writeLayoutPreference(key, value) {
    try {
        globalThis.localStorage?.setItem(PREFIX + key, value ? 'true' : 'false');
        return true;
    } catch {
        // 隐私模式 / 配额不足：静默忽略，不影响交互
        return false;
    }
}

export function readPreferenceValue(key, fallback) {
    try {
        const raw = globalThis.localStorage?.getItem(PREFIX + key);
        if (raw === null || raw === undefined || raw === '') return fallback;
        if (typeof fallback === 'number') {
            const num = Number(raw);
            return Number.isFinite(num) ? num : fallback;
        }
        return raw;
    } catch {
        return fallback;
    }
}

export function writePreferenceValue(key, value) {
    try {
        globalThis.localStorage?.setItem(PREFIX + key, String(value));
        return true;
    } catch {
        return false;
    }
}

export function saveReadingProgress(filePath, line) {
    if (!filePath || !line || line < 1) return false;
    try {
        const raw = globalThis.localStorage?.getItem(PROGRESS_KEY);
        const map = raw ? JSON.parse(raw) : {};
        // 删除重插以维护最近访问顺序 (LRU)
        delete map[filePath];
        map[filePath] = { line: Math.floor(line), updatedAt: Date.now() };
        const keys = Object.keys(map);
        if (keys.length > MAX_PROGRESS_RECORDS) {
            delete map[keys[0]];
        }
        globalThis.localStorage?.setItem(PROGRESS_KEY, JSON.stringify(map));
        return true;
    } catch {
        return false;
    }
}

export function getReadingProgress(filePath) {
    if (!filePath) return null;
    try {
        const raw = globalThis.localStorage?.getItem(PROGRESS_KEY);
        if (!raw) return null;
        const map = JSON.parse(raw);
        const entry = map?.[filePath];
        return entry && Number.isFinite(entry.line) && entry.line >= 1 ? entry.line : null;
    } catch {
        return null;
    }
}
