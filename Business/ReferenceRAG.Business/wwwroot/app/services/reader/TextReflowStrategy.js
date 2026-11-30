/**
 * TextReflowStrategy: 纯文本硬换行智能重排引擎 (StateMachine + Strategy + Adapter)
 *
 * 借鉴 Calibre Heuristic Unwrap (中位数行长分布 + 比例阈值) 与中文网文阅读器规则
 * (全角缩进、章节标题保护、终结标点与引号配对)，将机械硬换行碎行合并为流畅段落，
 * 同时通过 ReflowedLineAdapter 保留 { line, endLine } 物理行号区间映射。
 */

export const ReflowMode = Object.freeze({
    AUTO: 'auto',
    FORCE: 'force',
    OFF: 'off'
});

export const ReflowState = Object.freeze({
    DISABLED: 'disabled',
    BYPASSED: 'bypassed',
    ACTIVE: 'active'
});

const CHAPTER_HEADING_RE = /^(?:第[零一二三四五六七八九十百千万两0-9]{1,8}[章节回卷集部篇]|Chapter\s+\d+|序章|楔子|尾声|番外|引子|后记)(?:[\s:：·—\-].*)?$/i;
const INDENT_START_RE = /^(?:　{2,}|[ ]{2,}|\t+)/;
const TERMINAL_END_RE = /[。！？…\.!\?]["”’」』）\)]*$/;
const OPEN_QUOTE_START_RE = /^[“「『"']/;

function needsAsciiSpace(leftText, rightText) {
    if (!leftText || !rightText) return false;
    const leftLast = leftText.charCodeAt(leftText.length - 1);
    const rightFirst = rightText.charCodeAt(0);
    const isLeftAsciiWord = (leftLast >= 48 && leftLast <= 57) || (leftLast >= 65 && leftLast <= 90) || (leftLast >= 97 && leftLast <= 122);
    const isRightAsciiWord = (rightFirst >= 48 && rightFirst <= 57) || (rightFirst >= 65 && rightFirst <= 90) || (rightFirst >= 97 && rightFirst <= 122);
    return isLeftAsciiWord && isRightAsciiWord;
}

export function analyzeHardWrapMetrics(lines) {
    if (!Array.isArray(lines) || lines.length === 0) {
        return { nonEmptyCount: 0, medianLen: 0, p75Len: 0, isHardWrapped: false };
    }
    const lengths = [];
    let indentCount = 0;
    let nonTerminalWrappedHints = 0;
    const sampleLimit = Math.min(lines.length, 240);

    for (let i = 0; i < sampleLimit; i++) {
        const raw = lines[i]?.text ?? '';
        const trimmed = raw.trim();
        if (!trimmed) continue;
        lengths.push(trimmed.length);
        if (INDENT_START_RE.test(raw)) indentCount++;
        if (trimmed.length >= 20 && trimmed.length <= 85 && !TERMINAL_END_RE.test(trimmed) && !CHAPTER_HEADING_RE.test(trimmed)) {
            nonTerminalWrappedHints++;
        }
    }

    if (lengths.length === 0) {
        return { nonEmptyCount: 0, medianLen: 0, p75Len: 0, isHardWrapped: false };
    }

    const sorted = [...lengths].sort((a, b) => a - b);
    const medianLen = sorted[Math.floor(sorted.length / 2)];
    const p75Len = sorted[Math.floor(sorted.length * 0.75)];
    const wrappedRatio = nonTerminalWrappedHints / lengths.length;
    const indentRatio = indentCount / lengths.length;

    // 机械硬换行特征：中位数行长落在 20~90 字之间，且存在一定比例的非终结行（或首行缩进分段）
    const isHardWrapped = lengths.length >= 4 &&
        medianLen >= 20 &&
        medianLen <= 90 &&
        (wrappedRatio >= 0.2 || (p75Len <= 95 && indentRatio >= 0.08 && wrappedRatio >= 0.1));

    return {
        nonEmptyCount: lengths.length,
        medianLen,
        p75Len,
        wrappedRatio: Number(wrappedRatio.toFixed(2)),
        isHardWrapped
    };
}

export const IdentityReflowStrategy = {
    name: 'identity',
    reflow(lines) {
        if (!Array.isArray(lines) || lines.length === 0) return [];
        const out = new Array(lines.length);
        for (let i = 0; i < lines.length; i++) {
            const item = lines[i];
            out[i] = {
                line: item.line,
                endLine: item.line,
                text: item.text ?? '',
                isMerged: false,
                rawLineCount: 1
            };
        }
        return out;
    }
};

function shouldBreakParagraph(current, nextRaw, nextTrimmed, medianLen) {
    if (CHAPTER_HEADING_RE.test(nextTrimmed)) return true;
    if (INDENT_START_RE.test(nextRaw)) return true;

    const prevText = current.text;
    const prevLastLen = current.lastRawLen;
    const endsTerminal = TERMINAL_END_RE.test(prevText);
    if (!endsTerminal) return false;

    const threshold = Math.max(18, Math.round((medianLen || 40) * 0.76));
    if (prevLastLen < threshold) return true;
    if (OPEN_QUOTE_START_RE.test(nextTrimmed)) return true;
    return false;
}

export const SmartHardWrapReflowStrategy = {
    name: 'smart-hard-wrap',
    reflow(lines, metrics) {
        if (!Array.isArray(lines) || lines.length === 0) return [];
        const medianLen = metrics?.medianLen || 40;
        const result = [];
        let current = null;

        const flush = () => {
            if (!current) return;
            result.push({
                line: current.line,
                endLine: current.endLine,
                text: current.text,
                isMerged: current.rawLineCount > 1,
                rawLineCount: current.rawLineCount
            });
            current = null;
        };

        for (let i = 0; i < lines.length; i++) {
            const item = lines[i];
            const raw = item.text ?? '';
            const trimmed = raw.trim();

            if (!trimmed) {
                flush();
                result.push({
                    line: item.line,
                    endLine: item.line,
                    text: raw,
                    isMerged: false,
                    rawLineCount: 1
                });
                continue;
            }

            if (CHAPTER_HEADING_RE.test(trimmed)) {
                flush();
                result.push({
                    line: item.line,
                    endLine: item.line,
                    text: raw,
                    isMerged: false,
                    rawLineCount: 1
                });
                continue;
            }

            if (!current) {
                current = {
                    line: item.line,
                    endLine: item.line,
                    text: raw.trimEnd(),
                    lastRawLen: trimmed.length,
                    rawLineCount: 1
                };
                continue;
            }

            if (shouldBreakParagraph(current, raw, trimmed, medianLen)) {
                flush();
                current = {
                    line: item.line,
                    endLine: item.line,
                    text: raw.trimEnd(),
                    lastRawLen: trimmed.length,
                    rawLineCount: 1
                };
            } else {
                const sep = needsAsciiSpace(current.text, trimmed) ? ' ' : '';
                current.text = current.text + sep + trimmed;
                current.endLine = item.line;
                current.lastRawLen = trimmed.length;
                current.rawLineCount += 1;
            }
        }

        flush();
        return result;
    }
};

export function resolveReflowedLines(lines, { mode = ReflowMode.AUTO, viewerMode = 'text' } = {}) {
    if (!Array.isArray(lines) || lines.length === 0) {
        return { state: ReflowState.DISABLED, lines: [], metrics: null };
    }
    if (mode === ReflowMode.OFF || viewerMode !== 'text') {
        return {
            state: ReflowState.DISABLED,
            lines: IdentityReflowStrategy.reflow(lines),
            metrics: null
        };
    }

    const metrics = analyzeHardWrapMetrics(lines);
    if (mode === ReflowMode.AUTO && !metrics.isHardWrapped) {
        return {
            state: ReflowState.BYPASSED,
            lines: IdentityReflowStrategy.reflow(lines),
            metrics
        };
    }

    return {
        state: ReflowState.ACTIVE,
        lines: SmartHardWrapReflowStrategy.reflow(lines, metrics),
        metrics
    };
}

export function isLineInItemRange(item, targetLine) {
    if (!item || targetLine == null) return false;
    const start = item.line;
    const end = item.endLine ?? item.line;
    return targetLine >= start && targetLine <= end;
}

export function findReflowedLineIndex(reflowedLines, targetLine) {
    if (!Array.isArray(reflowedLines) || reflowedLines.length === 0 || targetLine == null) return -1;
    let lo = 0;
    let hi = reflowedLines.length - 1;
    while (lo <= hi) {
        const mid = (lo + hi) >> 1;
        const item = reflowedLines[mid];
        const start = item.line;
        const end = item.endLine ?? item.line;
        if (targetLine < start) {
            hi = mid - 1;
        } else if (targetLine > end) {
            lo = mid + 1;
        } else {
            return mid;
        }
    }
    return Math.min(Math.max(0, lo), reflowedLines.length - 1);
}
