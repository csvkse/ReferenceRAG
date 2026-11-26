import assert from 'node:assert/strict';
import test from 'node:test';
import modal from '../app/components/FolderReconciliationModal.js';

const target = { kbId: 'kb-1', connectorId: 'folder-2', targetPath: 'E:/Notes' };
const preview = {
    isComplete: true,
    errors: [],
    indexCount: 3,
    diskCount: 2,
    matchedCount: 1,
    indexOnly: ['old.md'],
    diskOnly: ['new.md'],
    excludedByRule: ['archive.md'],
    ambiguous: [],
    includeExcluded: false,
    requiresConfirmation: true,
    planToken: 'reviewed-plan',
    modified: ['updated.md', 'retry.pdf'],
    parseFailures: ['retry.pdf']
};

async function openPreview(loadPreview, submitPlan) {
    const events = [];
    const controls = modal.setup({ target, loadPreview, submitPlan }, {
        emit: (...event) => events.push(event)
    });
    await Promise.resolve();
    return { controls, events };
}

test('preview exposes the paths for pending updates and existing parse failures', async () => {
    const { controls } = await openPreview(async () => ({ data: preview }));
    const groups = Object.fromEntries(controls.pathGroups.value.map(({ key, paths }) => [key, paths]));
    assert.deepEqual(groups.modified, ['updated.md', 'retry.pdf']);
    assert.deepEqual(groups.parseFailures, ['retry.pdf']);
});

test('loading a folder preview stays read-only until the operator confirms and submits the reviewed token', async () => {
    const requests = [];
    const { controls, events } = await openPreview(
        async (...args) => {
            requests.push(['preview', ...args]);
            return { data: preview };
        },
        async (...args) => {
            requests.push(['apply', ...args]);
            return { data: { id: 'job-3' } };
        }
    );

    await controls.applyPlan();
    assert.deepEqual(requests, [['preview', 'kb-1', 'folder-2', false]]);
    assert.equal(controls.canApply.value, false);
    controls.confirmed.value = true;
    assert.equal(controls.canApply.value, true);

    await controls.applyPlan();
    assert.deepEqual(requests[1], ['apply', 'kb-1', 'folder-2', 'reviewed-plan', true, false]);
    assert.deepEqual(events, [['submitted', 'job-3']]);
});

test('opting into excluded records invalidates the current token and requires a newly confirmed preview', async () => {
    const requests = [];
    const normalPlan = { ...preview, requiresConfirmation: false };
    let finishOptInPreview;
    const optInPreview = new Promise((resolve) => { finishOptInPreview = resolve; });
    const { controls } = await openPreview(
        async (...args) => {
            requests.push(['preview', ...args]);
            return args[2] ? optInPreview : { data: normalPlan };
        },
        async (...args) => {
            requests.push(['apply', ...args]);
            return { data: { id: 'job-3' } };
        }
    );
    assert.equal(controls.canApply.value, true);
    assert.equal(controls.cleanupCount.value, 1);

    const refreshing = controls.changeIncludeExcluded(true);
    assert.equal(controls.preview.value.planToken, null);
    await controls.applyPlan();
    assert.deepEqual(requests, [
        ['preview', 'kb-1', 'folder-2', false],
        ['preview', 'kb-1', 'folder-2', true]
    ]);

    finishOptInPreview({ data: { ...normalPlan, includeExcluded: true, planToken: 'opt-in-plan' } });
    await refreshing;
    assert.equal(controls.cleanupCount.value, 2);
    assert.equal(controls.canApply.value, false);
    controls.confirmed.value = true;
    await controls.applyPlan();
    assert.deepEqual(requests[2], ['apply', 'kb-1', 'folder-2', 'opt-in-plan', true, true]);
});

test('an incomplete scan blocks submission and a stale plan requires a fresh preview', async () => {
    let nextPreview = { ...preview, isComplete: false, errors: ['目录访问失败'], planToken: null };
    let submissions = 0;
    const { controls } = await openPreview(
        async () => ({ data: nextPreview }),
        async () => {
            submissions++;
            throw { response: { status: 409, data: { message: '对账计划已过期' } } };
        }
    );

    controls.confirmed.value = true;
    await controls.applyPlan();
    assert.equal(submissions, 0);

    nextPreview = preview;
    await controls.reloadPreview();
    assert.equal(controls.confirmed.value, false);
    controls.confirmed.value = true;
    await controls.applyPlan();
    await controls.applyPlan();
    assert.equal(submissions, 1);
    assert.match(controls.error.value, /对账计划已过期/);
    assert.equal(controls.canApply.value, false);
});
