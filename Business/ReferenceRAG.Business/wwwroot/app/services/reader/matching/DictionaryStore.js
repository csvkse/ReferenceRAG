/**
 * DictionaryStore: 字典契约归一化 + 自动机指纹缓存（DICT-009 / DICT-010）。
 *
 * 1. 契约：外部字典（图谱实体、用户词表、导入 JSON）字段不统一，
 *    统一成 { id, key, type, weight, matchMode }；
 *    同一 key 冲突时按 weight 高者胜，同权重保留先出现者（显式规则，不依赖加载顺序）。
 * 2. 缓存：自动机构建昂贵（100k 词条约 90–130 ms），
 *    以"内容指纹"为键缓存，字典来回切换或重新挂载时直接命中。
 */

export const MatchMode = Object.freeze({
    /** 任意位置匹配（默认） */
    ANY: 'any',
    /** 需要整词边界（拉丁文字两侧不能是字母/数字/下划线） */
    WHOLE_WORD: 'whole-word'
});

function fingerprintOf(keys) {
    // FNV-1a 32 位：足够区分内容，避免把大字典拼成超长字符串。
    let hash = 0x811c9dc5;
    let length = 0;
    for (const k of keys) {
        for (let i = 0; i < k.length; i++) {
            hash ^= k.charCodeAt(i);
            hash = Math.imul(hash, 0x01000193);
        }
        hash ^= 0x1f; // 分隔符
        hash = Math.imul(hash, 0x01000193);
        length += k.length + 1;
    }
    return `${(hash >>> 0).toString(16)}-${keys.length}-${length}`;
}

/**
 * @param {Array<object|string>} input
 * @param {{defaultType?: string, wholeWordByDefault?: boolean}} [options]
 * @returns {Array<{id:string, key:string, type:string, weight:number, matchMode:string}>}
 */
export function normalizeDictionaryEntries(input, options = {}) {
    const defaultType = options.defaultType || 'TERM';
    const defaultMode = options.wholeWordByDefault ? MatchMode.WHOLE_WORD : MatchMode.ANY;
    const byKey = new Map();
    let seq = 0;

    for (const raw of input || []) {
        if (raw == null) continue;
        const isString = typeof raw === 'string';
        const key = isString ? raw : (raw.key ?? raw.name ?? raw.Key ?? raw.Name ?? '');
        if (typeof key !== 'string' || key.length === 0) continue;

        const entry = {
            id: String((isString ? '' : (raw.id ?? raw.Id ?? '')) || `dict-${seq}`),
            key,
            type: String((isString ? '' : (raw.type ?? raw.Type ?? '')) || defaultType),
            weight: Number(!isString && Number.isFinite(Number(raw.weight ?? raw.Weight ?? raw.frequency ?? raw.Frequency))
                ? Number(raw.weight ?? raw.Weight ?? raw.frequency ?? raw.Frequency)
                : 1),
            matchMode: (!isString && (raw.matchMode === MatchMode.WHOLE_WORD || raw.matchMode === MatchMode.ANY))
                ? raw.matchMode
                : defaultMode,
            source: isString ? null : raw
        };
        seq += 1;

        const existing = byKey.get(key);
        if (!existing || entry.weight > existing.weight) {
            byKey.set(key, entry);
        }
    }

    // 保持插入顺序：指纹稳定、构建 O(n)；localeCompare 排序在 10 万词条时会明显变慢
    return [...byKey.values()];
}

/**
 * 把归一化条目还原成"原始对象 + 契约字段"，供调用方按 pid 索引取实体元数据
 * （name/meta/description 等 UI 字段必须保留，否则 hover 卡片拿不到名字）。
 */
export function mergeEntryWithSource(entry) {
    if (!entry) return entry;
    const patch = {
        key: entry.key,
        type: entry.type,
        weight: entry.weight,
        matchMode: entry.matchMode
    };
    if (entry.source && typeof entry.source === 'object') {
        return Object.assign({}, entry.source, patch);
    }
    return Object.assign({ name: entry.key }, patch);
}

/**
 * 按指纹缓存构建结果。
 * @template T
 * @param {number} [maxEntries]
 */
export class MatcherCache {
    constructor(maxEntries = 4) {
        this.maxEntries = Math.max(1, maxEntries);
        this.map = new Map();
        this.hits = 0;
        this.misses = 0;
    }

    static fingerprint(keys) {
        return fingerprintOf(keys);
    }

    /**
     * @param {string} fingerprint
     * @param {() => T} factory
     * @returns {T}
     */
    getOrCreate(fingerprint, factory) {
        const hit = this.map.get(fingerprint);
        if (hit) {
            this.hits += 1;
            this.map.delete(fingerprint);
            this.map.set(fingerprint, hit); // LRU touch
            return hit;
        }
        this.misses += 1;
        const value = factory();
        this.map.set(fingerprint, value);
        while (this.map.size > this.maxEntries) {
            const oldest = this.map.keys().next().value;
            this.map.delete(oldest);
        }
        return value;
    }

    get size() {
        return this.map.size;
    }

    clear() {
        this.map.clear();
    }
}
