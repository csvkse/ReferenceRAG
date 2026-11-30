import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const readerPath = path.resolve(__dirname, '../app/views/Reader.js');
const readerSource = fs.readFileSync(readerPath, 'utf8');

test('Gate: ReaderTier.STREAMING must resolve ViewerMode via ReaderStrategyFactory.resolveMode (no hardcoded CODE for .txt)', () => {
    const streamingBlockMatch = readerSource.match(/if\s*\(\s*tier\s*===\s*ReaderTier\.STREAMING\s*\)\s*\{[\s\S]{0,450}\}/);
    assert.ok(streamingBlockMatch, 'Could not locate ReaderTier.STREAMING block in Reader.js');
    const block = streamingBlockMatch[0];
    assert.ok(
        block.includes('ReaderStrategyFactory.resolveMode('),
        'ReaderTier.STREAMING must use ReaderStrategyFactory.resolveMode(...) so large .txt files get ViewerMode.TEXT'
    );
    assert.ok(
        !block.includes('isMarkdownFile.value && marked) ? ViewerMode.MARKDOWN : ViewerMode.CODE'),
        'ReaderTier.STREAMING must not hardcode ViewerMode.CODE for non-Markdown files'
    );
});

test('Gate: handleLoadMore must guard VirtualListAdapter against paged mode when NVirtualList is unmounted', () => {
    const loadMoreStart = readerSource.indexOf('const handleLoadMore = async');
    assert.ok(loadMoreStart >= 0, 'Could not locate handleLoadMore in Reader.js');
    const loadMoreSlice = readerSource.slice(loadMoreStart, loadMoreStart + 6000);

    assert.match(
        loadMoreSlice,
        /const\s+isPagedMode\s*=\s*paginationMode\.value\s*===\s*'paged'/,
        'handleLoadMore must check isPagedMode before invoking VirtualListAdapter'
    );
    assert.match(
        loadMoreSlice,
        /const\s+isLineBased\s*=\s*ReaderStrategyFactory\.isLineBasedMode\(viewerMode\.value\)\s*&&\s*!isPagedMode/,
        'handleLoadMore must exclude paged mode from isLineBased VirtualListAdapter calls'
    );
});
