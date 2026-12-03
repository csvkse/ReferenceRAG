/**
 * 阅读器「穿透查找」标签解析器（纯函数）
 *
 * find-files 接口返回的是展示用标签 `[源名] 相对路径`（见 ManagedFileSearchEngine），
 * 不具备文件系统路径语义。阅读器 loadFile 需要的是绝对物理路径，因此必须在两者之间
 * 显式做一次「标签 → 绝对路径 + 源根」映射，避免把展示串当作路径导致的 404。
 */

import { normalizeTreePath } from './SourceTreeAdapter.js';

function sourceNameOf(source) {
    return source?.name || source?.rawName || source?.sourceName || '';
}

function sourcePathOf(source) {
    return source?.path || source?.sourceRoot || '';
}

/**
 * 将 `[源名] 相对路径` 标签还原为可请求的绝对路径。
 * @param {string} label - find-files 返回的标签，例如 `[Txt] 都市/瘦楼风月.txt`
 * @param {Array<Object>} sources - 已配置数据源（含 name/path 或 rawName/sourceRoot）
 * @returns {{ path: string, sourceRoot: string, sourceName: string } | null}
 *          解析失败返回 null，调用方应回退到原输入（绝对路径 / 裸相对路径等）。
 */
export function resolveFindFileLabel(label, sources = []) {
    if (typeof label !== 'string') return null;

    const text = label.trim();
    if (!text.startsWith('[')) return null;

    const end = text.indexOf(']');
    if (end <= 1) return null;

    const sourceName = text.slice(1, end);
    const rel = text.slice(end + 1).replace(/\\/g, '/').replace(/^[\s/]+/, '');
    if (!rel) return null;

    // 相对路径不得包含上跳段，防止构造出源根之外的路径
    if (rel.split(/[\\/]/).some(seg => seg === '..')) return null;

    const list = Array.isArray(sources) ? sources : [];
    const match = list.find(
        s => sourceNameOf(s).toLowerCase() === sourceName.toLowerCase()
    );
    if (!match) return null;

    const root = normalizeTreePath(sourcePathOf(match));
    if (!root) return null;

    const prefix = root === '/' ? '' : root;
    return {
        path: `${prefix}/${rel}`,
        sourceRoot: root,
        sourceName: sourceNameOf(match)
    };
}
