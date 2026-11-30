import test from 'node:test';
import assert from 'node:assert/strict';
import {
    findHitIndexByNumber,
    findNearestHitIndexByLine,
    computeTocHitHeatmap,
    shouldAutoSyncCursor
} from '../app/services/reader/SearchNavigationEngine.js';

test('G-SEARCH-NAV-1: findHitIndexByNumber clamps out-of-range inputs cleanly', () => {
    const hits = [{ line: 10 }, { line: 20 }, { line: 30 }];
    assert.equal(findHitIndexByNumber(hits, 0), 0);
    assert.equal(findHitIndexByNumber(hits, 2), 1);
    assert.equal(findHitIndexByNumber(hits, 999), 2);
    assert.equal(findHitIndexByNumber([], 5), -1);
});

test('G-SEARCH-NAV-2: findNearestHitIndexByLine performs O(log M) binary search in both directions', () => {
    const hits = [{ line: 10 }, { line: 50 }, { line: 120 }, { line: 500 }];
    assert.equal(findNearestHitIndexByLine(hits, 1, 'forward'), 0);
    assert.equal(findNearestHitIndexByLine(hits, 50, 'forward'), 1);
    assert.equal(findNearestHitIndexByLine(hits, 51, 'forward'), 2);
    assert.equal(findNearestHitIndexByLine(hits, 999, 'forward'), 0); // wrap to first

    assert.equal(findNearestHitIndexByLine(hits, 120, 'backward'), 2);
    assert.equal(findNearestHitIndexByLine(hits, 119, 'backward'), 1);
    assert.equal(findNearestHitIndexByLine(hits, 5, 'backward'), 3); // wrap to last
});

test('G-SEARCH-NAV-3: computeTocHitHeatmap merges headings and hits in single O(M+H) pass', () => {
    const headings = [
        { title: '序言', level: 1, lineNumber: 10 },
        { title: '第一章', level: 2, lineNumber: 50 },
        { title: '第二章（空）', level: 2, lineNumber: 100 },
        { title: '第三章', level: 2, lineNumber: 200 }
    ];
    const hits = [
        { line: 3, hitCount: 1 },   // before first heading -> skipped
        { line: 15, hitCount: 2 },  // heading 0
        { line: 50, hitCount: 1 },  // heading 1 (exact boundary)
        { line: 88, hitCount: 3 },  // heading 1
        { line: 250, hitCount: 4 }  // heading 3
    ];

    const res = computeTocHitHeatmap(headings, hits);
    assert.equal(res.hitChapterCount, 3);
    assert.equal(res.totalLines, 4);
    assert.equal(res.totalOccurrences, 10);

    assert.deepEqual(res.byHeadingIndex.get(0), { hitOccurrences: 2, hitLines: 1, firstHitIndex: 1 });
    assert.deepEqual(res.byHeadingIndex.get(1), { hitOccurrences: 4, hitLines: 2, firstHitIndex: 2 });
    assert.equal(res.byHeadingIndex.has(2), false);
    assert.deepEqual(res.byHeadingIndex.get(3), { hitOccurrences: 4, hitLines: 1, firstHitIndex: 4 });
});

test('G-SEARCH-NAV-4: shouldAutoSyncCursor triggers only when active hit is outside window and far from targetLine', () => {
    assert.equal(shouldAutoSyncCursor(70, 24600, true, 24400, 24900), true);
    assert.equal(shouldAutoSyncCursor(24500, 24600, true, 24400, 24900), false);
    assert.equal(shouldAutoSyncCursor(70, 100, true, 1, 500), false);
});
