/**
 * WorkerMatcherClient: 主线程侧的 Worker 适配器（DICT-012）。
 *
 * - Worker 构建 → 零拷贝转移 TypedArray → 主线程直接 new AcMatcher({state})。
 * - Worker 不可用（Node 测试、旧浏览器、脚本被 CSP 阻止）时回退到同线程构建，
 *   调用方无需处理分支。
 * - build() 以 generation 去重：字典连续变化时只采纳最新一次结果。
 */
import { AcMatcher } from './AcMatcher.js';

export class WorkerMatcherClient {
    /**
     * @param {Object} [options]
     * @param {(url:URL)=>any} [options.spawn] 默认 new Worker(url, {type:'module'})
     * @param {URL|string} [options.workerUrl] 默认同目录 ../../../workers/dict-match.worker.js
     * @param {number} [options.timeoutMs]
     */
    constructor({ spawn, workerUrl, timeoutMs = 15000 } = {}) {
        this.spawn = spawn || defaultSpawn;
        // 本文件位于 /app/services/reader/matching/ → 四级向上回到 wwwroot，再进 /workers
        this.workerUrl = workerUrl || new URL('../../../../workers/dict-match.worker.js', import.meta.url);
        this.timeoutMs = timeoutMs;
        this.worker = null;
        this.pending = new Map();
        this.generation = 0;
        this.lastError = null;
    }

    isAvailable() {
        if (this.worker) return true;
        if (this.unavailable) return false;
        try {
            // 只探测 Worker 构造函数是否可用；真正的 spawn 延迟到 ensureWorker，
            // 避免为"探测"创建一次性 Worker（会导致重复实例与泄漏）。
            return typeof this.spawn === 'function' && (this.worker || typeof Worker === 'function' || this.spawn !== defaultSpawn);
        } catch (e) {
            this.lastError = e?.message || String(e);
            return false;
        }
    }

    ensureWorker() {
        if (this.worker) return this.worker;
        if (this.unavailable) return null;
        const worker = this.spawn(this.workerUrl);
        if (!worker) { this.unavailable = true; return null; }
        worker.onmessage = (event) => this.handleMessage(event.data || {});
        worker.onerror = (event) => this.failAll(event?.message || 'worker error');
        this.worker = worker;
        return worker;
    }

    handleMessage(msg) {
        const entry = this.pending.get(msg.requestId);
        if (!entry) return;
        this.pending.delete(msg.requestId);
        clearTimeout(entry.timer);
        if (msg.type === 'error') {
            entry.reject(new Error(msg.message || 'worker build failed'));
            return;
        }
        if (msg.type === 'built') {
            try {
                const payload = msg.payload;
                const matcher = new AcMatcher([], { state: payload.state, words: payload.words, caseFold: payload.caseFold });
                entry.resolve({ matcher, payload });
            } catch (e) {
                entry.reject(e);
            }
            return;
        }
        entry.resolve(msg);
    }

    failAll(reason) {
        for (const [, entry] of this.pending) {
            clearTimeout(entry.timer);
            entry.reject(new Error(reason));
        }
        this.pending.clear();
        this.lastError = reason;
    }

    request(message) {
        const worker = this.ensureWorker();
        if (!worker) return Promise.reject(new Error('worker unavailable'));
        return new Promise((resolve, reject) => {
            const timer = setTimeout(() => {
                this.pending.delete(message.requestId);
                reject(new Error('worker timeout'));
            }, this.timeoutMs);
            this.pending.set(message.requestId, { resolve, reject, timer });
            worker.postMessage(message);
        });
    }

    /**
     * 在 Worker 构建自动机；Worker 不可用或失败时同线程构建。
     * @param {string[]} patterns
     * @param {{caseFold?: boolean}} [options]
     * @returns {Promise<{matcher: AcMatcher, viaWorker: boolean}>}
     */
    async build(patterns, options = {}) {
        const generation = ++this.generation;
        const fallback = () => ({ matcher: new AcMatcher(patterns, { caseFold: options.caseFold === true }), viaWorker: false });

        if (!this.isAvailable()) return fallback();
        try {
            const built = await this.request({
                type: 'build',
                requestId: `build-${generation}`,
                patterns,
                caseFold: options.caseFold === true
            });
            if (generation !== this.generation) {
                // 覆盖式构建：更晚的请求已发出，丢弃本次结果
                return fallback();
            }
            return { matcher: built.matcher, viaWorker: true };
        } catch (e) {
            this.lastError = e?.message || String(e);
            return fallback();
        }
    }

    terminate() {
        this.failAll('terminated');
        try { this.worker?.terminate?.(); } catch { /* ignore */ }
        this.worker = null;
    }
}

function defaultSpawn(url) {
    if (typeof Worker !== 'function') return null;
    return new Worker(url, { type: 'module' });
}
