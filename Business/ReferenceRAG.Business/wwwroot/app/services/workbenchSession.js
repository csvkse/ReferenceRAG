import { ref, watch, onActivated, onDeactivated, onUnmounted } from 'vue';
import { ragFetch } from '/core/transport/index.js';
import { API_URL } from '../config/env.js';
import { createReader, createPoller, invalidateSession, onSessionReset } from './workbenchRequests.js';

export async function request(url, options = {}) {
    const headers = new Headers(options.headers);
    const key = localStorage.getItem('reference_rag_api_key');
    if (key) headers.set('X-API-Key', key);
    const response = await ragFetch(url, { ...options, headers: Object.fromEntries(headers) });
    if (response.status === 401 || response.status === 403) invalidateSession();
    if (!response.ok) throw Object.assign(new Error('HTTP ' + response.status), { status: response.status });
    return response;
}

export const runs = createPoller(async (id, signal) =>
    (await request(API_URL + '/workflows/' + encodeURIComponent(id), { signal })).json());
onSessionReset(runs.clear);

// Activation and visibility are separate: cached pages stay mounted.
export function usePanel(props, reset) {
    const active = ref(true);
    const reader = createReader();
    const visible = ref(!document.hidden);
    const update = () => { visible.value = !document.hidden; };
    document.addEventListener('visibilitychange', update);
    onActivated(() => { active.value = true; });
    onDeactivated(() => { active.value = false; });
    const off = onSessionReset(() => { reader.clear(); reset(); });
    onUnmounted(() => {
        off();
        reader.clear();
        document.removeEventListener('visibilitychange', update);
    });
    function observe(callback) {
        watch(() => active.value && visible.value && props.show, (open, _, cleanup) => {
            if (open) callback(cleanup);
            else reader.clear();
        }, { immediate: true });
    }
    return { reader, observe };
}
