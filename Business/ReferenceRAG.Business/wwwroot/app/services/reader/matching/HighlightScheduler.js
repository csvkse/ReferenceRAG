/**
 * HighlightScheduler: 调度适配器（Adapter）。
 *
 * 目标：让一次高亮不阻塞首屏。
 * - 优先处理视口内的块（IntersectionObserver 能力可用时）；不可用时按文档顺序。
 * - 剩余工作切成小片，放入 requestIdleCallback / setTimeout 继续执行。
 * - 提供 cancel() 供用状态机在切换文件/字典时终止。
 *
 * 不直接引用 window：全部能力从注入的 env 读取，便于 Node 测试。
 */

const VIEWPORT_MARGIN_PX = 400;

export class HighlightScheduler {
    /**
     * @param {Object} [options]
     * @param {any} [options.env] 提供 requestIdleCallback / setTimeout / IntersectionObserver / getBoundingClientRect
     * @param {number} [options.sliceMs] 每片预算
     * @param {number} [options.maxBlocksPerSlice] 每片最多块数
     */
    constructor({ env = globalThis, sliceMs = 6, maxBlocksPerSlice = 24 } = {}) {
        this.env = env;
        this.sliceMs = sliceMs;
        this.maxBlocksPerSlice = maxBlocksPerSlice;
        this.cancelled = false;
        this.handle = null;
    }

    static isBlockNearViewport(block, env = globalThis) {
        const el = block?.anchor;
        if (!el || typeof el.getBoundingClientRect !== 'function') return false;
        let rect;
        try { rect = el.getBoundingClientRect(); } catch { return false; }
        const viewportHeight = env?.innerHeight || (env?.document?.documentElement?.clientHeight) || 0;
        if (!viewportHeight) return false;
        return rect.bottom >= -VIEWPORT_MARGIN_PX && rect.top <= viewportHeight + VIEWPORT_MARGIN_PX;
    }

    /**
     * 拆分为"视口优先 + 其余按序"，返回 blocks 的新顺序。
     */
    static prioritize(blocks, env = globalThis) {
        if (!Array.isArray(blocks) || blocks.length === 0) return [];
        const near = [];
        const far = [];
        for (const b of blocks) {
            if (HighlightScheduler.isBlockNearViewport(b, env)) near.push(b);
            else far.push(b);
        }
        return near.length === 0 ? blocks.slice() : near.concat(far);
    }

    cancel() {
        this.cancelled = true;
        if (this.handle != null) {
            const { cancelIdleCallback, clearTimeout } = this.env || {};
            if (typeof cancelIdleCallback === 'function') { try { cancelIdleCallback(this.handle); } catch { /* ignore */ } }
            if (typeof clearTimeout === 'function') { try { clearTimeout(this.handle); } catch { /* ignore */ } }
            this.handle = null;
        }
    }

    /**
     * 分片执行 blocks。
     * @param {any[]} blocks
     * @param {(block:any)=>void} work
     * @param {{onDone?:()=>void}} [options]
     * @returns {Promise<void>}
     */
    run(blocks, work, options = {}) {
        this.cancelled = false;
        const env = this.env;
        const list = HighlightScheduler.prioritize(blocks, env);
        let index = 0;
        const now = () => (typeof env.performance?.now === 'function' ? env.performance.now() : Date.now());

        const slice = () => {
            if (this.cancelled) return;
            const start = now();
            let processed = 0;
            while (index < list.length) {
                work(list[index++]);
                processed += 1;
                if (processed >= this.maxBlocksPerSlice || now() - start >= this.sliceMs) break;
            }
            if (index < list.length) {
                this.scheduleNext(slice);
            } else {
                options.onDone?.();
            }
        };

        return new Promise((resolve) => {
            const done = options.onDone;
            options = { ...options, onDone: () => { done?.(); resolve(); } };
            this._resolve = resolve;
            if (list.length === 0) return resolve();
            this.scheduleNext(slice);
        });
    }

    scheduleNext(fn) {
        const { requestIdleCallback, setTimeout: st } = this.env || {};
        if (typeof requestIdleCallback === 'function') {
            this.handle = requestIdleCallback((deadline) => {
                this.handle = null;
                fn(deadline);
            }, { timeout: 120 });
        } else if (typeof st === 'function') {
            this.handle = st(fn, 0);
        } else {
            this.handle = null;
            fn();
        }
    }
}

/**
 * MutationObserver 适配器：动态页面增量刷新。
 * 只把"新增/删除的文本"作为重扫信号，并做防抖合并，避免每次 DOM 变动都全量重扫。
 */
export class DomMutationWatcher {
    /**
     * @param {Object} options
     * @param {any} options.MutationObserverCtor
     * @param {(records:any[])=>void} options.onChange
     * @param {number} [options.debounceMs]
     */
    constructor({ MutationObserverCtor, onChange, debounceMs = 250, env = globalThis } = {}) {
        this.Ctor = MutationObserverCtor;
        this.onChange = onChange;
        this.debounceMs = debounceMs;
        this.env = env;
        this.observer = null;
        this.timer = null;
        this.pending = [];
    }

    isSupported() {
        return typeof this.Ctor === 'function';
    }

    attach(target) {
        if (!this.isSupported() || !target) return false;
        this.detach();
        this.observer = new this.Ctor((records) => {
            for (const r of records) this.pending.push(r);
            if (this.timer != null) return;
            this.timer = this.env.setTimeout(() => {
                this.timer = null;
                if (this.pending.length === 0) return;
                const batch = this.pending;
                this.pending = [];
                this.onChange(batch);
            }, this.debounceMs);
        });
        this.observer.observe(target, { childList: true, subtree: true, characterData: true });
        return true;
    }

    detach() {
        if (this.timer != null) {
            this.env.clearTimeout?.(this.timer);
            this.timer = null;
        }
        this.pending = [];
        if (this.observer) {
            try { this.observer.disconnect(); } catch { /* ignore */ }
            this.observer = null;
        }
    }
}
