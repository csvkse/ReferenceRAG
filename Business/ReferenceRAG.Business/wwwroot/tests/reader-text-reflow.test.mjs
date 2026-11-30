import test from 'node:test';
import assert from 'node:assert/strict';
import {
    ReflowMode,
    ReflowState,
    resolveReflowedLines,
    findReflowedLineIndex,
    isLineInItemRange
} from '../app/services/reader/TextReflowStrategy.js';

test('Auto mode detects hard-wrapped Chinese novel lines and merges them while preserving chapter & indent breaks', () => {
    const raw = [
        { line: 1, text: '第一章：捡尸' },
        { line: 2, text: '　　陈启超看着眼前这一幕，心中震惊不已，虽然他早就听说过末世降临之后' },
        { line: 3, text: '各种诡异的事情层出不穷，但亲眼所见还是让他倒吸一口凉气。' },
        { line: 4, text: '　　徐婉轻轻叹了口气，转身回到屋里收拾行李准备离开这个是非之地。' },
        { line: 5, text: '　　可是就在他某次出门去谈生意的时候，路过一座高架桥，差点就被一辆超载' },
        { line: 6, text: '的卡车砸死。' },
        { line: 7, text: '「难道我真的做错了？」陈启超喃喃道。' }
    ];

    const res = resolveReflowedLines(raw, { mode: ReflowMode.AUTO, viewerMode: 'text' });
    assert.equal(res.state, ReflowState.ACTIVE);
    // Line 1: chapter heading
    assert.equal(res.lines[0].line, 1);
    assert.equal(res.lines[0].text, '第一章：捡尸');
    // Line 2+3 merged
    assert.equal(res.lines[1].line, 2);
    assert.equal(res.lines[1].endLine, 3);
    assert.equal(res.lines[1].isMerged, true);
    assert.ok(res.lines[1].text.includes('末世降临之后各种诡异的事情'));
    // Line 4: new indented paragraph
    assert.equal(res.lines[2].line, 4);
    // Line 5+6 merged
    assert.equal(res.lines[3].line, 5);
    assert.equal(res.lines[3].endLine, 6);
    assert.ok(res.lines[3].text.endsWith('的卡车砸死。'));
    // Line 7: dialogue after terminal short line
    assert.equal(res.lines[4].line, 7);

    // Binary search & range checks
    assert.equal(findReflowedLineIndex(res.lines, 3), 1);
    assert.equal(findReflowedLineIndex(res.lines, 6), 3);
    assert.equal(isLineInItemRange(res.lines[1], 3), true);
    assert.equal(isLineInItemRange(res.lines[1], 4), false);
});

test('Code viewerMode disables reflow regardless of mode', () => {
    const raw = [
        { line: 1, text: 'const a = 1;' },
        { line: 2, text: 'const b = 2;' },
        { line: 3, text: 'const c = 3;' },
        { line: 4, text: 'const d = 4;' }
    ];
    const res = resolveReflowedLines(raw, { mode: ReflowMode.FORCE, viewerMode: 'code' });
    assert.equal(res.state, ReflowState.DISABLED);
    assert.equal(res.lines.length, 4);
});

test('Normal long-paragraph text is bypassed in Auto mode and merged with ASCII space in Force mode', () => {
    const longPara = '这是一个本来就已经很长的自然段，没有任何机械硬换行截断，单行长度超过了九十五个字符，因此自动模式应当旁路直通，不做任何多余处理，保持原样即可。';
    const raw = [
        { line: 1, text: longPara },
        { line: 2, text: longPara },
        { line: 3, text: longPara },
        { line: 4, text: longPara }
    ];
    const autoRes = resolveReflowedLines(raw, { mode: ReflowMode.AUTO, viewerMode: 'text' });
    assert.equal(autoRes.state, ReflowState.BYPASSED);
    assert.equal(autoRes.lines.length, 4);

    const asciiRaw = [
        { line: 1, text: 'Hello world from ReferenceRAG' },
        { line: 2, text: 'and ONNX Runtime.' }
    ];
    const forceRes = resolveReflowedLines(asciiRaw, { mode: ReflowMode.FORCE, viewerMode: 'text' });
    assert.equal(forceRes.state, ReflowState.ACTIVE);
    assert.equal(forceRes.lines.length, 1);
    assert.equal(forceRes.lines[0].text, 'Hello world from ReferenceRAG and ONNX Runtime.');
});
