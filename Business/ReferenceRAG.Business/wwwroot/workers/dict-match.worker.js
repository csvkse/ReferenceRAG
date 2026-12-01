/**
 * dict-match.worker.js: 把 AC 自动机构建放到 Worker 线程（DICT-012）。
 *
 * 协议：
 *   主线程 → Worker  { type: 'build', requestId, patterns: string[], caseFold?: boolean }
 *   Worker → 主线程  { type: 'built', requestId, payload }  + transfer 全部 TypedArray
 *   Worker → 主线程  { type: 'error', requestId, message }
 *
 * 构建完成后的自动机可零拷贝转移给主线程；也可在 Worker 内直接扫描：
 *   主线程 → Worker  { type: 'scan', requestId, text }
 *   Worker → 主线程  { type: 'scanned', requestId, hits: Array<[start, end, pid]> }
 */
import { AcMatcher } from '../app/services/reader/matching/AcMatcher.js';

let matcher = null;

self.onmessage = (event) => {
    const msg = event.data || {};
    try {
        if (msg.type === 'build') {
            const built = new AcMatcher(msg.patterns || [], { caseFold: msg.caseFold === true });
            matcher = built;
            const payload = built.toTransferable();
            self.postMessage(
                { type: 'built', requestId: msg.requestId, payload },
                AcMatcher.typedArraysOf(payload)
            );
            return;
        }
        if (msg.type === 'scan') {
            if (!matcher) throw new Error('matcher not built');
            const hits = [];
            matcher.scan(String(msg.text || ''), (start, end, pid) => { hits.push([start, end, pid]); });
            self.postMessage({ type: 'scanned', requestId: msg.requestId, hits });
            return;
        }
        if (msg.type === 'dispose') {
            matcher = null;
            self.postMessage({ type: 'disposed', requestId: msg.requestId });
            return;
        }
        throw new Error(`unknown message type: ${msg.type}`);
    } catch (err) {
        self.postMessage({ type: 'error', requestId: msg.requestId, message: err?.message || String(err) });
    }
};
