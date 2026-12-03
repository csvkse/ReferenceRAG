import test from 'node:test';
import assert from 'node:assert/strict';
import { resolveFindFileLabel } from '../app/services/reader/SourcePathResolver.js';

const sources = [
    { name: 'Txt', path: '/lwt/55/f/磁盘/Content/Hentai/书籍/TXT' },
    { name: 'Temp', path: '/lwt/r7/TempFileBig/Temp/' }
];

test('G-FINDFILE-1: 基本标签还原为绝对路径（正例）', () => {
    const r = resolveFindFileLabel('[Txt] 都市/瘦楼风月.txt', sources);
    assert.ok(r, 'should resolve');
    assert.equal(r.path, '/lwt/55/f/磁盘/Content/Hentai/书籍/TXT/都市/瘦楼风月.txt');
    assert.equal(r.sourceRoot, '/lwt/55/f/磁盘/Content/Hentai/书籍/TXT');
    assert.equal(r.sourceName, 'Txt');
});

test('G-FINDFILE-2: 文件名自身含方括号不被误判为源名边界（正例）', () => {
    const r = resolveFindFileLabel('[Txt] 系列/[翠微居]《乡村风月》.txt', sources);
    assert.ok(r);
    assert.equal(r.path, '/lwt/55/f/磁盘/Content/Hentai/书籍/TXT/系列/[翠微居]《乡村风月》.txt');
});

test('G-FINDFILE-3: 源根尾斜杠归一，反斜杠 rel 归一（正例）', () => {
    const r = resolveFindFileLabel('[Temp] a\\b.md', sources);
    assert.ok(r);
    assert.equal(r.path, '/lwt/r7/TempFileBig/Temp/a/b.md');
    assert.equal(r.sourceRoot, '/lwt/r7/TempFileBig/Temp');
});

test('G-FINDFILE-4: 标签前存在空白也能解析（正例）', () => {
    const r = resolveFindFileLabel('  [Txt] 单文件.txt', sources);
    assert.ok(r);
    assert.equal(r.path, '/lwt/55/f/磁盘/Content/Hentai/书籍/TXT/单文件.txt');
});

test('G-FINDFILE-5: 非标签输入返回 null，交由调用方回退（负例）', () => {
    assert.equal(resolveFindFileLabel('都市/瘦楼风月.txt', sources), null);
    assert.equal(resolveFindFileLabel('/abs/x.txt', sources), null);
    assert.equal(resolveFindFileLabel('瘦楼风月.txt', sources), null);
    assert.equal(resolveFindFileLabel('', sources), null);
    assert.equal(resolveFindFileLabel(null, sources), null);
    assert.equal(resolveFindFileLabel(123, sources), null);
});

test('G-FINDFILE-6: 未知源 / 空相对路径 / 畸形标签返回 null（负例）', () => {
    assert.equal(resolveFindFileLabel('[NOPE] a/b.txt', sources), null);
    assert.equal(resolveFindFileLabel('[Txt]', sources), null);
    assert.equal(resolveFindFileLabel('[]', sources), null);
    assert.equal(resolveFindFileLabel('Txt] a.txt', sources), null);
});

test('G-FINDFILE-7: 阻断上跳段，防止逃出源根（负例）', () => {
    assert.equal(resolveFindFileLabel('[Txt] ../secret.txt', sources), null);
    assert.equal(resolveFindFileLabel('[Txt] a/../../b.txt', sources), null);
});

test('G-FINDFILE-8: 缺少源根或源列表为空返回 null（负例）', () => {
    assert.equal(resolveFindFileLabel('[Txt] a.txt', []), null);
    assert.equal(resolveFindFileLabel('[Txt] a.txt', [{ name: 'Txt' }]), null);
    assert.equal(resolveFindFileLabel('[Txt] a.txt', null), null);
});

test('G-FINDFILE-9: 兼容树根对象字段 rawName / sourceRoot（正例）', () => {
    const roots = [{ rawName: 'Txt', path: '/root', sourceRoot: '/root', sourceName: 'Txt' }];
    const r = resolveFindFileLabel('[Txt] x.txt', roots);
    assert.ok(r);
    assert.equal(r.path, '/root/x.txt');
});

test('G-FINDFILE-10: 同名多源以首个命中为准（契约）', () => {
    const dup = [
        { name: 'Txt', path: '/rootA' },
        { name: 'Txt', path: '/rootB' }
    ];
    assert.equal(resolveFindFileLabel('[Txt] x.txt', dup).sourceRoot, '/rootA');
});
