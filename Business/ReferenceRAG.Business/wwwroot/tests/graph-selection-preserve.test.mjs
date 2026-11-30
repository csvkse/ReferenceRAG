import test from 'node:test';
import assert from 'node:assert/strict';
import {
    reconcileGraphSelectionAfterReload,
    isNodeVisibleWithAnchorExemption
} from '../app/services/graph/GraphSelectionPolicy.js';

test('G-GRAPH-SEL-1: preserves selected node and isolate depth when node remains after type filter', () => {
    const nodes = [
        { id: 'entity:person:黄蓉', type: 'person', title: '黄蓉' },
        { id: 'entity:person:郭靖', type: 'person', title: '郭靖' }
    ];
    const res = reconcileGraphSelectionAfterReload({
        nodes,
        prevSelectedId: 'entity:person:黄蓉',
        prevFocusMode: 'isolate',
        prevFocusDepth: 1
    });
    assert.equal(res.preserved, true);
    assert.equal(res.selectedNode?.id, 'entity:person:黄蓉');
    assert.equal(res.focusMode, 'isolate');
    assert.equal(res.focusDepth, 1);
});

test('G-GRAPH-SEL-2: clears selection and exits isolate mode when selected node type is filtered out', () => {
    const nodes = [
        { id: 'entity:location:襄阳', type: 'location', title: '襄阳' }
    ];
    const res = reconcileGraphSelectionAfterReload({
        nodes,
        prevSelectedId: 'entity:person:黄蓉',
        prevFocusMode: 'isolate',
        prevFocusDepth: 2
    });
    assert.equal(res.preserved, false);
    assert.equal(res.selectedNode, null);
    assert.equal(res.focusMode, 'highlight');
    assert.equal(res.focusDepth, 1);
});

test('G-GRAPH-SEL-3: empty selection stays null and highlight(1)', () => {
    const res = reconcileGraphSelectionAfterReload({
        nodes: [{ id: 'doc1', type: 'document', title: 'doc1' }],
        prevSelectedId: null,
        prevFocusMode: 'highlight',
        prevFocusDepth: 1
    });
    assert.equal(res.preserved, false);
    assert.equal(res.selectedNode, null);
    assert.equal(res.focusMode, 'highlight');
});

test('G-GRAPH-SEL-4: isolate mode exempts pivot node when its own type is hidden (only chapters + pivot visible)', () => {
    const pivot = { id: 'entity:person:耶律洪基', type: 'person', title: '耶律洪基' };
    const otherPerson = { id: 'entity:person:段誉', type: 'person', title: '段誉' };
    const chapter = { id: 'doc#二十七', type: 'heading', title: '二十七' };
    const isoSet = new Set([pivot.id, otherPerson.id, chapter.id]);
    const hiddenTypes = new Set(['person', 'document', 'location', 'org', 'term', 'tag']);

    assert.equal(isNodeVisibleWithAnchorExemption({
        node: pivot, selectedNodeId: pivot.id, focusMode: 'isolate', isoSet, hiddenTypes
    }), true);
    assert.equal(isNodeVisibleWithAnchorExemption({
        node: otherPerson, selectedNodeId: pivot.id, focusMode: 'isolate', isoSet, hiddenTypes
    }), false);
    assert.equal(isNodeVisibleWithAnchorExemption({
        node: chapter, selectedNodeId: pivot.id, focusMode: 'isolate', isoSet, hiddenTypes
    }), true);
});

test('G-GRAPH-SEL-5: non-isolate global mode hides all nodes of hiddenTypes', () => {
    const pivot = { id: 'entity:person:耶律洪基', type: 'person', title: '耶律洪基' };
    const hiddenTypes = new Set(['person']);
    assert.equal(isNodeVisibleWithAnchorExemption({
        node: pivot, selectedNodeId: pivot.id, focusMode: 'highlight', isoSet: null, hiddenTypes
    }), false);
});
