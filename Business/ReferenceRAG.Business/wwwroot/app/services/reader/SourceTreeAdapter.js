/**
 * 阅读器「源管理聚合目录树」适配器（Adapter Pattern）
 * 统一适配 sourcesApi.getAll() 与 fileSystemApi.browse() 为 Naive UI <n-tree> 节点模型。
 */

const IGNORED_DIRS = new Set([
    '.git', '.svn', '.hg', 'node_modules', 'bin', 'obj',
    'dist', 'build', '.vs', '.vscode', '.idea', '.codegraph', '.system_generated'
]);

export function normalizeTreePath(p) {
    if (!p) return '';
    return String(p).replace(/\\/g, '/').replace(/\/+$/, '') || '/';
}

export function adaptSourcesToTreeRoots(sources = []) {
    if (!Array.isArray(sources)) return [];
    const seenPaths = new Map();
    const roots = [];

    for (const s of sources) {
        if (!s || s.enabled === false || !s.path) continue;
        const normPath = normalizeTreePath(s.path);
        const dedupeKey = normPath.toLowerCase();
        if (seenPaths.has(dedupeKey)) {
            continue;
        }
        seenPaths.set(dedupeKey, true);

        const countHint = s.fileCount != null ? ` (${s.fileCount})` : '';
        roots.push({
            key: normPath,
            label: `${s.name || normPath}${countHint}`,
            rawName: s.name || normPath,
            path: normPath,
            sourceRoot: normPath,
            sourceName: s.name || '',
            isLeaf: false,
            isDirectory: true,
            fileCount: s.fileCount ?? null
        });
    }

    roots.sort((a, b) => a.rawName.localeCompare(b.rawName, 'zh-CN', { numeric: true }));
    return roots;
}

export function adaptBrowseEntriesToChildren(entries = [], parentNode = null) {
    if (!Array.isArray(entries)) return [];
    const parentRoot = parentNode?.sourceRoot || parentNode?.path || '';
    const parentSourceName = parentNode?.sourceName || '';

    const filtered = entries.filter(e => {
        if (!e || !e.name || !e.path) return false;
        if (e.isDirectory && IGNORED_DIRS.has(e.name.toLowerCase())) return false;
        return true;
    });

    filtered.sort((a, b) => {
        if (Boolean(a.isDirectory) !== Boolean(b.isDirectory)) {
            return a.isDirectory ? -1 : 1;
        }
        return a.name.localeCompare(b.name, 'zh-CN', { numeric: true });
    });

    return filtered.map(e => {
        const normPath = normalizeTreePath(e.path);
        return {
            key: normPath,
            label: e.name,
            path: normPath,
            sourceRoot: parentRoot,
            sourceName: parentSourceName,
            isLeaf: !e.isDirectory,
            isDirectory: Boolean(e.isDirectory),
            size: e.size ?? 0
        };
    });
}
