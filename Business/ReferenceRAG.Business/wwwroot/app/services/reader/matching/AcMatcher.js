/**
 * AcMatcher: 扁平 TypedArray Aho-Corasick 多模式匹配器（Strategy 实现之一）。
 *
 * 相对参考实现的差别（依据 docs/字典匹配高亮-性能实测.md 的实测）：
 * - 节点/边压平成 Int32Array/Uint16Array，100k 词条约 6 MB，而非对象图约 78 MB；
 * - 输出走 outputLink 惰性回溯，构建期不合并 outputs，避免后缀链字典 O(n²) 爆炸；
 * - 根节点使用 65536 稠密表，热路径按 charCodeAt 索引，不用 for..of / Map<string>；
 * - 结果以回调（sink）交付，避免每次扫描分配结果数组。
 *
 * 纯逻辑模块：不引用 document/window，可在 Worker 与 Node 测试中直接运行。
 */

const ROOT_DENSE_SIZE = 65536;

function buildTrie(patterns) {
    const tmpNext = [new Map()];
    const tmpOut = [-1];
    const words = [];
    for (let p = 0; p < patterns.length; p++) {
        const w = patterns[p];
        if (typeof w !== 'string' || w.length === 0) continue;
        const pid = words.length;
        words.push(w);
        let cur = 0;
        for (let i = 0; i < w.length; i++) {
            const code = w.charCodeAt(i);
            let nxt = tmpNext[cur].get(code);
            if (nxt === undefined) {
                nxt = tmpNext.length;
                tmpNext.push(new Map());
                tmpOut.push(-1);
                tmpNext[cur].set(code, nxt);
            }
            cur = nxt;
        }
        if (tmpOut[cur] === -1) tmpOut[cur] = pid;
    }

    const nodeCount = tmpNext.length;
    const firstEdge = new Int32Array(nodeCount + 1);
    let edgeTotal = 0;
    for (let i = 0; i < nodeCount; i++) {
        firstEdge[i] = edgeTotal;
        edgeTotal += tmpNext[i].size;
    }
    firstEdge[nodeCount] = edgeTotal;

    const edgeChar = new Uint16Array(edgeTotal);
    const edgeTarget = new Int32Array(edgeTotal);
    const edgeSorted = new Uint8Array(nodeCount);
    let cursor = 0;
    for (let i = 0; i < nodeCount; i++) {
        if (tmpNext[i].size === 0) continue;
        const start = cursor;
        for (const [code, target] of tmpNext[i]) {
            edgeChar[cursor] = code;
            edgeTarget[cursor] = target;
            cursor++;
        }
        if (cursor - start === 1) continue;
        edgeSorted[i] = 1;
        const pairs = [];
        for (let e = start; e < cursor; e++) pairs.push([edgeChar[e], edgeTarget[e]]);
        pairs.sort((a, b) => a[0] - b[0]);
        for (let k = 0; k < pairs.length; k++) {
            edgeChar[start + k] = pairs[k][0];
            edgeTarget[start + k] = pairs[k][1];
        }
    }

    const outPid = new Int32Array(nodeCount);
    for (let i = 0; i < nodeCount; i++) outPid[i] = tmpOut[i];

    const rootDense = new Int32Array(ROOT_DENSE_SIZE).fill(-1);
    for (let e = firstEdge[0]; e < firstEdge[1]; e++) rootDense[edgeChar[e]] = edgeTarget[e];

    const fail = new Int32Array(nodeCount);
    const outLink = new Int32Array(nodeCount).fill(-1);
    const bfs = new Int32Array(nodeCount);
    let head = 0;
    let tail = 0;
    for (let e = firstEdge[0]; e < firstEdge[1]; e++) bfs[tail++] = edgeTarget[e];

    const findChild = (node, code) => {
        let lo = firstEdge[node];
        let hi = firstEdge[node + 1] - 1;
        if (edgeSorted[node]) {
            while (lo <= hi) {
                const mid = (lo + hi) >> 1;
                const c = edgeChar[mid];
                if (c === code) return edgeTarget[mid];
                if (c < code) lo = mid + 1; else hi = mid - 1;
            }
            return -1;
        }
        for (let e = lo; e <= hi; e++) if (edgeChar[e] === code) return edgeTarget[e];
        return -1;
    };

    while (head < tail) {
        const state = bfs[head++];
        const stateFail = fail[state];
        for (let e = firstEdge[state]; e < firstEdge[state + 1]; e++) {
            const child = edgeTarget[e];
            const code = edgeChar[e];
            let f = stateFail;
            let target = -1;
            while (f !== 0) {
                target = findChild(f, code);
                if (target !== -1) break;
                f = fail[f];
            }
            if (target === -1) {
                target = findChild(0, code);
                if (target === -1 || target === child) target = 0;
            }
            fail[child] = target;
            outLink[child] = outPid[target] !== -1 ? target : outLink[target];
            bfs[tail++] = child;
        }
    }

    return { words, firstEdge, edgeChar, edgeTarget, edgeSorted, outPid, rootDense, fail, outLink, nodeCount };
}

export class AcMatcher {
    /**
     * @param {readonly string[]} patterns
     * @param {{caseFold?: boolean}} [options] caseFold 为 true 时构建期对词条做小写折叠；
     *        调用方必须用同一策略归一化待匹配文本（见 Normalizer.normalizeForMatch）。
     */
    constructor(patterns = [], options = {}) {
        this.id = 'aho-corasick';
        this.caseFold = options.caseFold === true;
        if (options.state) {
            // 从 Worker 构建结果（可转移 TypedArray）恢复，跳过构建
            this.restore(options.state, options.words || []);
            return;
        }
        this.build(patterns);
    }

    /**
     * 导出可转移的构建结果（postMessage 的 transfer 列表见 typedArrays()）。
     */
    toTransferable() {
        const s = this.state;
        return {
            words: this.words,
            caseFold: this.caseFold,
            state: {
                firstEdge: s.firstEdge,
                edgeChar: s.edgeChar,
                edgeTarget: s.edgeTarget,
                edgeSorted: s.edgeSorted,
                outPid: s.outPid,
                rootDense: s.rootDense,
                fail: s.fail,
                outLink: s.outLink,
                nodeCount: s.nodeCount
            }
        };
    }

    static typedArraysOf(payload) {
        const s = payload.state;
        return [s.firstEdge.buffer, s.edgeChar.buffer, s.edgeTarget.buffer, s.edgeSorted.buffer,
            s.outPid.buffer, s.rootDense.buffer, s.fail.buffer, s.outLink.buffer];
    }

    restore(state, words) {
        this.state = state;
        this.words = words;
        this.size = words.length;
        this.maxWordLength = words.reduce((m, w) => Math.max(m, w.length), 0);
        return this;
    }

    build(patterns) {
        const seen = new Set();
        const list = [];
        for (const raw of patterns) {
            if (typeof raw !== 'string' || raw.length === 0) continue;
            const w = this.caseFold ? raw.toLowerCase() : raw;
            if (seen.has(w)) continue;
            seen.add(w);
            list.push(w);
        }
        this.state = buildTrie(list);
        this.words = this.state.words;
        this.size = this.words.length;
        this.maxWordLength = list.reduce((m, w) => Math.max(m, w.length), 0);
        return this;
    }

    /**
     * 扫描文本，按命中回调输出 [start, end, patternIndex]（左闭右开，UTF-16 下标）。
     * 回调返回 false 可提前终止扫描（用于命中上限）。
     * @param {string} text
     * @param {(start:number, end:number, patternIndex:number) => boolean|void} sink
     */
    scan(text, sink) {
        const s = this.state;
        if (!s || s.nodeCount <= 1 || !text) return;
        const { firstEdge, edgeChar, edgeTarget, edgeSorted, outPid, rootDense, fail, outLink } = s;
        const words = this.words;
        const length = text.length;

        const findChild = (node, code) => {
            let lo = firstEdge[node];
            let hi = firstEdge[node + 1] - 1;
            if (edgeSorted[node]) {
                while (lo <= hi) {
                    const mid = (lo + hi) >> 1;
                    const c = edgeChar[mid];
                    if (c === code) return edgeTarget[mid];
                    if (c < code) lo = mid + 1; else hi = mid - 1;
                }
                return -1;
            }
            for (let e = lo; e <= hi; e++) if (edgeChar[e] === code) return edgeTarget[e];
            return -1;
        };

        let state = 0;
        for (let i = 0; i < length; i++) {
            const code = text.charCodeAt(i);
            let target;
            if (state === 0) {
                target = rootDense[code];
                state = target === -1 ? 0 : target;
            } else {
                target = findChild(state, code);
                while (target === -1 && state !== 0) {
                    state = fail[state];
                    target = state === 0 ? rootDense[code] : findChild(state, code);
                }
                state = target === -1 ? 0 : target;
            }
            let out = state;
            while (out > 0) {
                const pid = outPid[out];
                if (pid !== -1) {
                    const end = i + 1;
                    const start = end - words[pid].length;
                    if (sink(start, end, pid) === false) return;
                }
                out = outLink[out];
            }
        }
    }

    /**
     * 返回匹配数组（便利方法；大批量场景请直接用 scan 以避免结果数组分配）。
     * @returns {Array<{start:number, end:number, patternIndex:number, keyword:string}>}
     */
    matchAll(text) {
        const out = [];
        this.scan(text, (start, end, patternIndex) => {
            out.push({ start, end, patternIndex, keyword: this.words[patternIndex] });
        });
        return out;
    }

    /** 前缀判断：某位置的字符是否有后继边（用于跨分片时判断边界安全）。 */
    hasContinuation(prefix) {
        if (this.state.nodeCount <= 1 || !prefix) return false;
        const { firstEdge, edgeChar, edgeTarget, edgeSorted } = this.state;
        let state = 0;
        for (let i = 0; i < prefix.length; i++) {
            const code = prefix.charCodeAt(i);
            let lo = firstEdge[state];
            let hi = firstEdge[state + 1] - 1;
            let next = -1;
            if (edgeSorted[state]) {
                while (lo <= hi) {
                    const mid = (lo + hi) >> 1;
                    const c = edgeChar[mid];
                    if (c === code) { next = edgeTarget[mid]; break; }
                    if (c < code) lo = mid + 1; else hi = mid - 1;
                }
            } else {
                for (let e = lo; e <= hi; e++) if (edgeChar[e] === code) { next = edgeTarget[e]; break; }
            }
            if (next === -1) return false;
            state = next;
        }
        return firstEdge[state] < firstEdge[state + 1];
    }
}
