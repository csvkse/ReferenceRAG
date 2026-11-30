import test from 'node:test';
import assert from 'node:assert/strict';
import {
    normalizeTreePath,
    adaptSourcesToTreeRoots,
    adaptBrowseEntriesToChildren
} from '../app/services/reader/SourceTreeAdapter.js';

test('G-SRC-TREE-1: adaptSourcesToTreeRoots filters disabled sources and deduplicates identical physical paths', () => {
    const sources = [
        { name: 'jinyong_smoke', path: '/app/sources/smoke/', enabled: true, fileCount: 4 },
        { name: '金庸武侠测试知识库 - full', path: '/app/sources/full', enabled: true, fileCount: 28 },
        { name: '重复挂载源', path: '/app/sources/full\\', enabled: true, fileCount: 28 },
        { name: '已停用源', path: '/app/sources/disabled', enabled: false, fileCount: 10 }
    ];

    const roots = adaptSourcesToTreeRoots(sources);
    assert.equal(roots.length, 2);
    const paths = roots.map(r => r.path).sort();
    assert.deepEqual(paths, ['/app/sources/full', '/app/sources/smoke']);
    assert.equal(roots[0].isLeaf, false);
});

test('G-SRC-TREE-2: adaptBrowseEntriesToChildren sorts directories first and uses natural Chinese/numeric order', () => {
    const parent = { path: '/app/sources/full', sourceRoot: '/app/sources/full', sourceName: 'full' };
    const entries = [
        { name: '第10章.md', path: '/app/sources/full/第10章.md', isDirectory: false, size: 200 },
        { name: '.git', path: '/app/sources/full/.git', isDirectory: true, size: 0 },
        { name: '第2章.md', path: '/app/sources/full/第2章.md', isDirectory: false, size: 100 },
        { name: '三联版', path: '/app/sources/full/三联版', isDirectory: true, size: 0 }
    ];

    const children = adaptBrowseEntriesToChildren(entries, parent);
    assert.equal(children.length, 3);
    assert.equal(children[0].label, '三联版');
    assert.equal(children[0].isDirectory, true);
    assert.equal(children[1].label, '第2章.md');
    assert.equal(children[2].label, '第10章.md');
    assert.equal(children[1].sourceRoot, '/app/sources/full');
    assert.equal(children[1].sourceName, 'full');
});

test('G-SRC-TREE-3: normalizeTreePath normalizes backslashes and trailing slashes', () => {
    assert.equal(normalizeTreePath('C:\\docs\\novel\\'), 'C:/docs/novel');
    assert.equal(normalizeTreePath('/app/sources/smoke/'), '/app/sources/smoke');
});
