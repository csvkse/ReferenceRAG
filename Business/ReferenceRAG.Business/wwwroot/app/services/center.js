import { ref, onActivated, onDeactivated, onUnmounted } from 'vue';
import { request } from './workbenchSession.js';
import { createReader, onSessionReset } from './workbenchRequests.js';
import { API_URL } from '../config/env.js';

export const kinds = [
    ['kb_sync','知识库同步'], ['ai_scoped_analysis','范围分析'], ['entity_census','实体普查'],
    ['domain_analysis','领域分析'], ['seeded_linkage','跨文档联动']
].map(([value,label]) => ({ value, label }));
export const title = type => kinds.find(k => k.value === type)?.label || type;
export const segment = encodeURIComponent;
export function commandId() {
    const bytes = crypto.getRandomValues(new Uint8Array(16));
    bytes[6] = bytes[6] & 15 | 64;
    bytes[8] = bytes[8] & 63 | 128;
    return Array.from(bytes, b => b.toString(16).padStart(2,'0')).join('').replace(/(.{8})(.{4})(.{4})(.{4})(.{12})/,'$1-$2-$3-$4-$5');
}

export function useCenter(refresh, clear) {
    const reader = createReader();
    const busy = ref(false);
    const error = ref('');
    let revision = 0;
    let active = false;
    const leave = () => { active = false; revision++; reader.clear(); };
    const off = onSessionReset(() => { leave(); clear(); error.value = '访问权限已变化，请重新登录'; });
    onActivated(() => { active = true; refresh(); });
    onDeactivated(leave);
    onUnmounted(() => { leave(); off(); });
    function fail(e) {
        if (e.name !== 'AbortError') error.value = e.status === 403 ? '无操作权限' : e.status === 409 ? '状态或版本已变化，请刷新后重试' : e.message;
    }
    async function read(slot, path, accept) {
        if (!active) return;
        const url = API_URL + path;
        const version = revision;
        error.value = '';
        try {
            const data = await reader.read(slot, url, async signal => (await request(url, { signal })).json());
            if (version === revision) accept(data);
        } catch (e) { if (version === revision) fail(e); }
    }
    async function write(path, method, body, accept = refresh) {
        if (!active || busy.value) return;
        busy.value = true;
        error.value = '';
        const version = ++revision;
        reader.clear();
        try {
            const response = await request(API_URL + path, {
                method, headers: { 'Content-Type': 'application/json' },
                body: body === undefined ? undefined : JSON.stringify(body)
            });
            const data = response.status === 204 ? null : await response.json();
            if (version === revision) await accept(data);
        } catch (e) { if (version === revision) fail(e); }
        finally { busy.value = false; }
    }
    return { busy, error, read, write, refresh };
}
