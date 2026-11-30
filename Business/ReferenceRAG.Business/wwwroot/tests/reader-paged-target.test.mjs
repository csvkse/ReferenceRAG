import test from 'node:test';
import assert from 'node:assert/strict';
import { resolvePagedTargetIndex } from '../app/services/reader/pagedLayoutUtils.js';

test('G-READER-TOC-1: explicit anchorOffsetLeft overrides keepPageRatio so cross-window TOC jump lands on chapter page', () => {
    const pageIdx = resolvePagedTargetIndex({
        anchorOffsetLeft: 0,
        stride: 828,
        measuredPages: 49,
        keepPageRatio: true,
        prevRatio: 0.424,
        currentPageIndex: 10
    });
    assert.equal(pageIdx, 0);
});

test('G-READER-TOC-2: anchorOffsetLeft on page 3 computes exact column page index', () => {
    const pageIdx = resolvePagedTargetIndex({
        anchorOffsetLeft: 828 * 3 + 12,
        stride: 828,
        measuredPages: 49,
        keepPageRatio: true,
        prevRatio: 0.85,
        currentPageIndex: 40
    });
    assert.equal(pageIdx, 3);
});

test('G-READER-TOC-3: resize or font change without anchor preserves prevRatio', () => {
    const pageIdx = resolvePagedTargetIndex({
        anchorOffsetLeft: null,
        stride: 828,
        measuredPages: 51,
        keepPageRatio: true,
        prevRatio: 0.5,
        currentPageIndex: 20
    });
    assert.equal(pageIdx, 25);
});

test('G-READER-TOC-4: targetPage last jumps to final page of newly loaded window', () => {
    const pageIdx = resolvePagedTargetIndex({
        targetPage: 'last',
        measuredPages: 49,
        keepPageRatio: true,
        prevRatio: 0
    });
    assert.equal(pageIdx, 48);
});
