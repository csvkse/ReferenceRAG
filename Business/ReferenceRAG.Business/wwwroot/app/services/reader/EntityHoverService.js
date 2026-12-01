/**
 * EntityHoverService: 文本阅读器实体悬浮摘要状态机 + LRU 缓存 + AbortController 取消器
 * - 文档加载后直接用随文下发的轻量摘要预热 LRU（高频实体 0ms 瞬开）
 * - 未入图谱的局部 NER 实体直接标记 hasGraphNode=false（跳过无效图谱查询）
 * - 快速划过多个实体时通过 generation + AbortController 取消在途请求，防止后端排队与乱序串台
 */

export const HoverState = Object.freeze({
    IDLE: 'idle',
    FETCHING: 'fetching',
    READY: 'ready',
    CANCELLED: 'cancelled',
    FALLBACK: 'fallback'
});

function isAbortError(err) {
    if (!err) return false;
    return err.name === 'AbortError' || err.name === 'CanceledError' || err.code === 'ERR_CANCELED';
}

export class EntityHoverService {
    constructor({ maxEntries = 200 } = {}) {
        this.maxEntries = maxEntries;
        this.cache = new Map();
        this.generation = 0;
        this.activeController = null;
        this.currentKbId = null;
        this.state = HoverState.IDLE;
    }

    resetForDocument(kbId = null) {
        this.cancelActive();
        this.cache.clear();
        this.currentKbId = kbId || null;
        this.state = HoverState.IDLE;
    }

    cancelActive() {
        this.generation += 1;
        if (this.activeController) {
            try { this.activeController.abort(); } catch { /* ignore */ }
            this.activeController = null;
        }
        if (this.state === HoverState.FETCHING) {
            this.state = HoverState.CANCELLED;
        }
    }

    getCached(name) {
        if (!name || !this.cache.has(name)) return null;
        const val = this.cache.get(name);
        this.cache.delete(name);
        this.cache.set(name, val);
        return val;
    }

    setCached(name, entry) {
        if (!name || !entry) return;
        if (this.cache.has(name)) {
            this.cache.delete(name);
        } else if (this.cache.size >= this.maxEntries) {
            const oldestKey = this.cache.keys().next().value;
            if (oldestKey !== undefined) this.cache.delete(oldestKey);
        }
        this.cache.set(name, entry);
    }

    mapRelatedEntities(rawList, resolveMeta) {
        if (!Array.isArray(rawList) || rawList.length === 0) return [];
        const mapped = [];
        for (const item of rawList) {
            const rName = item?.name ?? item?.Name ?? '';
            const rType = (item?.type ?? item?.Type ?? 'term').toLowerCase();
            if (!rName) continue;
            const meta = typeof resolveMeta === 'function' ? resolveMeta(rType) : { label: rType, tagType: 'default' };
            mapped.push({
                name: rName,
                type: rType,
                label: meta.label,
                tagType: meta.tagType
            });
        }
        return mapped;
    }

    /**
     * 使用 /api/graph/document-entities 下发的随文轻量摘要预热缓存。
     * @returns {Record<string, object>} 初始可立即渲染的详情字典
     */
    seedFromDocumentEntities(entities, kbId, resolveMeta) {
        this.currentKbId = kbId || this.currentKbId;
        const seeded = {};
        if (!Array.isArray(entities)) return seeded;

        for (const ent of entities) {
            const name = ent?.name;
            if (!name) continue;
            const hasGraphNode = Boolean(ent.nodeId);
            const hasPrecomputed = hasGraphNode && (
                (ent.docCount ?? 0) > 0 ||
                (ent.chapterCount ?? 0) > 0 ||
                (Array.isArray(ent.relatedEntities) && ent.relatedEntities.length > 0)
            );

            if (!hasGraphNode || hasPrecomputed) {
                const entry = {
                    loading: false,
                    loaded: true,
                    hasGraphNode,
                    nodeId: ent.nodeId || null,
                    kbId: ent.kbId || this.currentKbId || null,
                    windowHits: 0,
                    firstWindowLine: null,
                    docCount: ent.docCount ?? 0,
                    chapterCount: ent.chapterCount ?? 0,
                    relatedEntities: this.mapRelatedEntities(ent.relatedEntities, resolveMeta)
                };
                this.setCached(name, entry);
                seeded[name] = entry;
            }
        }
        return seeded;
    }

    /**
     * 请求实体悬浮详情（优先 0ms 命中 LRU；冷未命中时单飞拉取并自动取消前序在途请求）。
     */
    async requestHoverSummary(entity, { computeWindowStats, resolveMeta, fetchSummary, onStateChange }) {
        const name = entity?.name;
        if (!name) return null;

        const windowStats = typeof computeWindowStats === 'function'
            ? computeWindowStats(name)
            : { windowHits: 0, firstWindowLine: null };

        const cached = this.getCached(name);
        if (cached && cached.loaded) {
            const merged = { ...cached, ...windowStats, loading: false };
            this.setCached(name, merged);
            onStateChange?.(name, merged);
            return merged;
        }

        // 未入图谱的本地兜底 NER 实体无需发起任何图谱查询
        if (entity.hasGraphNode === false) {
            const localOnly = {
                loading: false,
                loaded: true,
                hasGraphNode: false,
                nodeId: null,
                kbId: null,
                ...windowStats,
                docCount: 0,
                chapterCount: 0,
                relatedEntities: []
            };
            this.setCached(name, localOnly);
            onStateChange?.(name, localOnly);
            return localOnly;
        }

        // 取消前序悬停在途请求，递增 generation 防止乱序回写
        this.cancelActive();
        const gen = this.generation;
        const controller = typeof AbortController !== 'undefined' ? new AbortController() : null;
        this.activeController = controller;
        this.state = HoverState.FETCHING;

        onStateChange?.(name, {
            loading: true,
            loaded: false,
            hasGraphNode: true,
            ...windowStats,
            docCount: 0,
            chapterCount: 0,
            relatedEntities: []
        });

        try {
            const res = await fetchSummary({
                nodeId: entity.nodeId || undefined,
                name,
                kbId: entity.kbId || this.currentKbId || undefined,
                signal: controller?.signal
            });

            if (gen !== this.generation || controller?.signal?.aborted) {
                return null;
            }

            const data = res?.data ?? res ?? {};
            const entry = {
                loading: false,
                loaded: true,
                hasGraphNode: Boolean(data.found ?? true),
                nodeId: data.nodeId ?? entity.nodeId ?? null,
                kbId: data.kbId ?? entity.kbId ?? this.currentKbId ?? null,
                ...windowStats,
                docCount: data.docCount ?? 0,
                chapterCount: data.chapterCount ?? 0,
                relatedEntities: this.mapRelatedEntities(data.relatedEntities, resolveMeta)
            };
            this.state = HoverState.READY;
            if (this.activeController === controller) this.activeController = null;
            this.setCached(name, entry);
            onStateChange?.(name, entry);
            return entry;
        } catch (err) {
            if (gen !== this.generation || controller?.signal?.aborted || isAbortError(err)) {
                // 被取消的请求不写入脏缓存，允许下次重新悬停时正常加载
                onStateChange?.(name, null);
                return null;
            }

            this.state = HoverState.FALLBACK;
            if (this.activeController === controller) this.activeController = null;
            const fallbackEntry = {
                loading: false,
                loaded: true,
                hasGraphNode: Boolean(entity.nodeId),
                ...windowStats,
                docCount: 0,
                chapterCount: 0,
                relatedEntities: []
            };
            onStateChange?.(name, fallbackEntry);
            return fallbackEntry;
        }
    }
}
