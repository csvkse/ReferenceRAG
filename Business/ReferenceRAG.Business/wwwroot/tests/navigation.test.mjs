import test from 'node:test';
import assert from 'node:assert/strict';
import { pages, groups, routes, visiblePages, narrow } from '../app/navigation/registry.js';

test('navigation has unique, reachable destinations and seven populated groups', () => {
    assert.equal(pages.length, 29);
    for (const field of ['id','path','title']) assert.equal(new Set(pages.map(p => p[field])).size, 29);
    assert.equal(groups.length, 7);
    for (const group of groups) assert.ok(pages.some(p => p.group === group));
    assert.deepEqual(routes.map(r => [r.name,r.path,r.meta.title]), pages.map(p => [p.id,p.path,p.title]));
    assert.deepEqual(pages.filter(p => p.load).map(p => p.path), ['analysis/explore','analysis/scoped','workflows/schedules','governance/rules']);
    assert.deepEqual(visiblePages(false), []);
    assert.equal(visiblePages(true, {read:true, global:true}).length, 29);
    assert.ok(!visiblePages(true, null).some(p => p.id === 'Runs'));
    assert.ok(!visiblePages(true, {global:false}).some(p => p.id === 'Notes'));
});
test('drawer hysteresis', () => {
    let mobile = false;
    assert.deepEqual([790,767,768,799,800].map(w => mobile = narrow(w,mobile)), [false,true,true,true,false]);
});
