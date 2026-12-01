import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

import { TocSyncGuard, pickMarkdownAnchorLine } from '../app/services/reader/TocSyncGuard.js';
import { pickAnchorRow } from '../app/services/reader/VirtualListAdapter.js';
import { ReaderViewportSentinel } from '../app/services/reader/ReaderViewportSentinel.js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const readerPath = path.resolve(__dirname, '../app/views/Reader.js');
const sentinelPath = path.resolve(__dirname, '../app/services/reader/ReaderViewportSentinel.js');

test('TOC-SYNC-01: TocSyncGuard locks during jump window and cancels on user interact or reset', () => {
    const guard = new TocSyncGuard({ defaultDurationMs: 600 });
    const seq = guard.beginJump(207, { now: 1000 });
    assert.equal(seq, 1);
    assert.equal(guard.getPinnedLine(), 207);
    assert.equal(guard.isLocked(1100), true, '100ms within jump must stay locked');
    assert.equal(guard.isLocked(1599), true, '599ms within jump must stay locked');
    assert.equal(guard.isLocked(1600), false, '600ms boundary expires lock');

    guard.beginJump(264, { now: 2000 });
    assert.equal(guard.isLocked(2050), true);
    guard.cancelLock();
    assert.equal(guard.isLocked(2050), false, 'user interact must cancel lock immediately');
    assert.equal(guard.getPinnedLine(), null);

    const seq3 = guard.beginJump(301, { now: 3000 });
    guard.reset();
    assert.equal(guard.isLocked(3050), false);
    assert.equal(guard.isStale(seq3), true, 'reset must invalidate prior seq');
});

test('TOC-SYNC-02: TocSyncGuard detects stale concurrent/out-of-order jumps', () => {
    const guard = new TocSyncGuard();
    const seqA = guard.beginJump(207, { now: 1000 });
    const seqB = guard.beginJump(264, { now: 1050 });
    assert.equal(guard.isStale(seqA), true);
    assert.equal(guard.isStale(seqB), false);
    assert.equal(guard.getPinnedLine(), 264);
});

test('TOC-SYNC-03: pickMarkdownAnchorLine resolves top visible data-line even when unsorted', () => {
    const nodes = [
        { line: 280, top: 300, bottom: 340 },
        { line: 120, top: -80, bottom: -10 },
        { line: 207, top: 12, bottom: 48 }
    ];
    assert.equal(pickMarkdownAnchorLine(nodes, 0), 207);
    assert.equal(pickMarkdownAnchorLine([], 0), null);
    assert.equal(pickMarkdownAnchorLine([{ line: 10, top: -50, bottom: 0 }], 0), null);
});

test('TOC-SYNC-04: pickAnchorRow sorts out-of-order virtual node pools by top ascending', () => {
    const outOfOrderRows = [
        { id: 'line-280', top: 300, bottom: 328 },
        { id: 'line-207', top: 10, bottom: 38 },
        { id: 'line-190', top: -60, bottom: -32 }
    ];
    assert.deepEqual(pickAnchorRow(outOfOrderRows, 0), { line: 207, delta: 10 });
});

test('TOC-SYNC-05: Static gate verifies jump lock, Markdown anchor, Clean-Break removal of ratio estimation, and listener cleanup', () => {
    const readerSource = fs.readFileSync(readerPath, 'utf8');
    const syncStart = readerSource.indexOf('const syncReadingProgressFromViewport =');
    assert.ok(syncStart >= 0, 'syncReadingProgressFromViewport must exist');
    const syncBlock = readerSource.slice(syncStart, syncStart + 1400);

    assert.ok(
        syncBlock.includes('tocSyncGuard.isLocked()'),
        'syncReadingProgressFromViewport must guard against programmatic jump lock'
    );
    assert.ok(
        syncBlock.includes('captureMarkdownAnchor('),
        'syncReadingProgressFromViewport must resolve Markdown anchors via captureMarkdownAnchor'
    );
    assert.ok(
        !syncBlock.includes('scrollTop || 0) / maxScroll'),
        'Clean-Break: syncReadingProgressFromViewport must not fall back to scrollTop/maxScroll linear ratio'
    );
    assert.ok(
        readerSource.includes('tocSyncGuard.cancelLock()'),
        'Reader.js must cancel jump lock on user interaction'
    );
    assert.ok(
        readerSource.includes('tocSyncGuard.reset()'),
        'Reader.js must reset tocSyncGuard on file switch / unmount'
    );

    const sentinelSource = fs.readFileSync(sentinelPath, 'utf8');
    for (const evt of ['wheel', 'touchstart', 'pointerdown']) {
        assert.ok(sentinelSource.includes(`addEventListener('${evt}'`), `Sentinel must attach ${evt}`);
        assert.ok(sentinelSource.includes(`removeEventListener('${evt}'`), `Sentinel must detach ${evt}`);
    }
});

test('TOC-SYNC-06: ReaderViewportSentinel attaches and cleans up interaction listeners', () => {
    const added = new Map();
    const fakeContainer = {
        scrollTop: 0,
        clientHeight: 500,
        scrollHeight: 2000,
        addEventListener: (evt, fn) => added.set(evt, fn),
        removeEventListener: (evt, fn) => {
            if (added.get(evt) === fn) added.delete(evt);
        }
    };
    let interacted = 0;
    const sentinel = new ReaderViewportSentinel({
        onUserInteract: () => { interacted += 1; }
    });
    sentinel.attach(fakeContainer);
    assert.ok(added.has('wheel'));
    assert.ok(added.has('touchstart'));
    assert.ok(added.has('pointerdown'));

    added.get('wheel')();
    assert.equal(interacted, 1);

    sentinel.destroy();
    assert.equal(added.size, 0, 'destroy() must remove all attached event listeners');
});
