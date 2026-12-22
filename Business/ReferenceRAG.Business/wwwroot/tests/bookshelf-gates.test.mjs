import fs from 'node:fs';
import assert from 'node:assert/strict';
import test from 'node:test';

const BOOKSHELVES_VIEW = new URL('../app/views/Bookshelves.js', import.meta.url);
const API_INDEX = new URL('../app/api/index.js', import.meta.url);
const CONTROLLER = new URL('../../../../Host/ReferenceRAG.ApiHost/Controllers/BookshelvesController.cs', import.meta.url);

const readView = () => fs.readFileSync(BOOKSHELVES_VIEW, 'utf8');
const readApi = () => fs.readFileSync(API_INDEX, 'utf8');
const readController = () => fs.readFileSync(CONTROLLER, 'utf8');

/**
 * G-FE-QUEUE-01: 批量上传队列遇 409 FileAlreadyExists 时必须通过 waitForConflictDecision
 * 挂起逐项裁决，串行 await，不得并发无等待覆写弹窗状态；支持跳过（null -> skipped）。
 */
test('G-FE-QUEUE-01 批量上传队列必须顺序 await 冲突裁决并支持跳过分支', () => {
    const src = readView();

    const waitFn = src.slice(
        src.indexOf('const waitForConflictDecision'),
        src.indexOf('const clearUploadQueue')
    );
    assert.match(waitFn, /new Promise\(\(resolve\)\s*=>/, '冲突裁决需返回可挂起的 Promise');
    assert.ok(waitFn.includes('conflictInfo.value = info'), '需记录冲突上下文');
    assert.ok(waitFn.includes('conflictResolver = resolve'), '需保存 resolver 供弹窗回调');
    assert.ok(waitFn.includes('showConflictModal.value = true'), '需打开冲突弹窗');

    const queueFn = src.slice(
        src.indexOf('const onFileInputChange'),
        src.indexOf('const resolveConflict')
    );
    assert.match(queueFn, /for\s*\(\s*let\s+i\s*=\s*0;\s*i\s*<\s*files\.length;\s*i\+\+\s*\)/, '必须使用顺序 for 循环处理队列');
    assert.match(queueFn, /await\s+performUpload\(files\[i\],\s*'prompt',\s*items\[i\]\.id\)/, '逐项顺序等待上传');
    assert.match(queueFn, /if\s*\(outcome\.status === 'conflict'\)/, '需识别冲突分支');
    assert.match(queueFn, /const policy\s*=\s*await\s+waitForConflictDecision\(outcome\.info\)/, '冲突必须 await 用户裁决');
    assert.match(queueFn, /if\s*\(policy\)\s*\{[\s\S]*?await\s+performUpload\(files\[i\],\s*policy,\s*items\[i\]\.id\)/, '裁决后按策略顺序重试');
    assert.match(queueFn, /else\s*\{[\s\S]*?qItem\.status\s*=\s*'skipped'[\s\S]*?已跳过/, '跳过分支（null）必须标记 skipped');
    assert.ok(!/Promise\.all\([^)]*performUpload/.test(queueFn), '队列不得并发上传并绕过冲突等待');

    const resolveFn = src.slice(
        src.indexOf('const resolveConflict'),
        src.indexOf('const confirmDeleteBook')
    );
    assert.ok(resolveFn.includes('showConflictModal.value = false'), '裁决后需关闭冲突弹窗');
    assert.ok(resolveFn.includes('if (fn) fn(policy)'), '裁决后需释放 Promise');
});

/**
 * G-FE-FLAG-02: 降级开关 featureEnabled=false 时，所有写操作按钮必须禁用。
 */
test('G-FE-FLAG-02 所有写操作按钮必须绑定 !featureEnabled 禁用条件', () => {
    const src = readView();
    const templateStart = src.indexOf('template: `');
    assert.ok(templateStart >= 0, '应定位到组件 template 定义');
    const template = src.slice(templateStart);
    assert.ok(src.includes('const featureEnabled = computed(() => uploadMeta.value?.enabled !== false)'), '需存在降级开关 computed');

    const buttons = template.match(/<n-button\b[\s\S]*?>/g) || [];
    const requiredActions = [
        'openCreateShelfModal',
        'openEditShelfModal(shelf)',
        'confirmDeleteShelf(shelf)',
        'triggerFileSelect',
        'confirmDeleteBook(book)',
        'runChunkBook(false)',
        'runEmbedBook',
        'runBuildBookGraph',
        'runChunkBook(true)',
        'saveBookConfig(true)',
        'saveBookConfig(false)'
    ];
    for (const action of requiredActions) {
        // 精确比较完整 @click 表达式（含参数），避免 openEditShelfModal 误匹配 openEditShelfModal(shelf)
        const exact = buttons.find(b => {
            const m = b.match(/\s@click="([^"]+)"/);
            return m && m[1].trim() === action;
        });
        assert.ok(exact, `应找到绑定 ${action} 的写操作按钮`);
        const disabledMatch = exact.match(/:disabled="([^"]+)"/);
        assert.ok(disabledMatch, `${action} 按钮必须声明 :disabled`);
        assert.ok(disabledMatch[1].includes('!featureEnabled'), `${action} 按钮禁用条件必须包含 !featureEnabled`);
    }

    // 冲突弹窗中的 resolveConflict 属于无害关闭/裁决按钮，不得被误判为写操作按钮
    const writeActions = new Set(requiredActions);
    const conflictButtons = buttons.filter(b => {
        const m = b.match(/\s@click="([^"]+)"/);
        return m && m[1].trim().startsWith('resolveConflict(');
    });
    assert.ok(conflictButtons.length > 0, '应保留冲突裁决按钮');
    for (const btn of conflictButtons) {
        const m = btn.match(/\s@click="([^"]+)"/);
        assert.ok(!writeActions.has(m[1].trim()), `resolveConflict 按钮 ${m[1]} 不应被归类为写操作按钮`);
    }

    // 反向门禁：确认 Bookshelves.js 中所有 save/delete/upload/chunk/embed/graph 动作要么已在 requiredActions 中受保护，要么是纯模态确认回调
    const modalCallbacks = new Set(['saveShelf']);
    for (const btn of buttons) {
        const m = btn.match(/\s@click="([^"]+)"/);
        if (!m) continue;
        const expr = m[1].trim();
        const isMutating = /^(save|confirmDelete|runChunk|runEmbed|runBuild|openCreate|openEdit|triggerFileSelect)\b/.test(expr);
        if (isMutating && !modalCallbacks.has(expr)) {
            assert.ok(writeActions.has(expr), `发现未纳入 G-FE-FLAG-02 降级门禁的写操作按钮: ${expr}`);
        }
    }
});

function normalizePath(rawPath) {
    let p = rawPath.trim().toLowerCase();
    if (!p.startsWith('/')) p = `/${p}`;
    p = p.replace(/\/+/g, '/');
    if (p.length > 1 && p.endsWith('/')) p = p.slice(0, -1);
    // 统一参数占位符（encodeURIComponent(id) / {id} / {bookId}）为 {p}
    p = p.replace(/\$\{[^}]+\}/g, '{p}').replace(/\{[^}]+\}/g, '{p}');
    return p;
}

function extractApiBookshelves() {
    const src = readApi();
    const start = src.indexOf('export const bookshelvesApi = {');
    assert.ok(start >= 0, '应存在 bookshelvesApi 导出');
    const end = src.indexOf('\n};', start);
    const body = src.slice(start, end);
    const lines = body.split('\n');
    const methods = [];
    let current = null;
    for (const line of lines) {
        const startMatch = line.match(/^    (\w+):/);
        if (startMatch) {
            if (current) methods.push(current);
            current = { name: startMatch[1], text: line };
        } else if (current) {
            current.text += `\n${line}`;
        }
    }
    if (current) methods.push(current);
    return methods.map(m => {
        const call = m.text.match(/api\.(get|post|put|delete)\(\s*([`'])([\s\S]*?)\2/i);
        assert.ok(call, `${m.name} 必须调用 api.get/post/put/delete`);
        return {
            name: m.name,
            verb: call[1].toUpperCase(),
            path: normalizePath(call[3])
        };
    });
}

function extractControllerRoutes() {
    const src = readController();
    const baseMatch = src.match(/\[Route\("([^"]+)"\)\]/);
    assert.ok(baseMatch, '控制器需声明 [Route]');
    const base = baseMatch[1];
    const routes = [];
    const attrRe = /\[Http(Get|Post|Put|Delete)(?:\("([^"]*)"\))?\]/g;
    let m;
    while ((m = attrRe.exec(src)) !== null) {
        const verb = m[1].toUpperCase();
        const rel = m[2] || '';
        const full = rel ? `${base}/${rel}` : base;
        routes.push({ verb, path: normalizePath(full) });
    }
    return routes;
}

/**
 * G-FE-API-PARITY-03: bookshelvesApi 的每个方法与路由均需在 BookshelvesController 中存在对应端点。
 */
test('G-FE-API-PARITY-03 bookshelvesApi 与 BookshelvesController 路由契约对齐', () => {
    const apiMethods = extractApiBookshelves();
    assert.ok(apiMethods.length >= 15, '应提取到 bookshelvesApi 全部方法');
    const names = new Set(apiMethods.map(m => m.name));
    for (const required of ['getMeta', 'getTemplates', 'compareBook']) {
        assert.ok(names.has(required), `bookshelvesApi 应包含 ${required}`);
    }

    const routes = extractControllerRoutes();
    const routeKeys = new Set(routes.map(r => `${r.verb} ${r.path}`));
    const apiKeys = new Set(apiMethods.map(m => `${m.verb} /api${m.path}`));

    for (const key of apiKeys) {
        assert.ok(routeKeys.has(key), `前端 API 路由缺失后端端点: ${key}`);
    }

    // 控制器不应存在除受控导入端点外的漂移路由
    const uncovered = [...routeKeys].filter(k => !apiKeys.has(k));
    const allowedBackendOnly = ['POST /api/bookshelves/{p}/books/import'];
    assert.deepEqual(uncovered, allowedBackendOnly, '控制器路由不得出现未对齐的漂移端点');
});
