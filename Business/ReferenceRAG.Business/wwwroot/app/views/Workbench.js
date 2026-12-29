import { defineAsyncComponent, ref, computed, watch, onActivated, onDeactivated, onUnmounted } from 'vue';
import { useRoute, useRouter } from 'vue-router';
import { resolveTool, tools } from '../navigation/registry.js';
import { request } from '../services/workbenchSession.js';
import { createReader, onSessionReset } from '../services/workbenchRequests.js';
import { API_URL } from '../config/env.js';

const panels = Object.fromEntries(tools.map(tool => [tool.id, defineAsyncComponent(tool.load)]));

export default {
    name: 'Workbench',
    setup() {
        const route = useRoute();
        const router = useRouter();
        const current = ref(route.name);
        const active = ref(true);
        const options = ref([]);
        const error = ref('');
        const busy = ref(false);
        const reader = createReader();
        const tool = computed(() => resolveTool(current.value));
        let revision = 0;
        function clear() {
            revision++;
            reader.clear();
            options.value = [];
            busy.value = false;
        }
        async function reload() {
            clear();
            error.value = '';
            if (!active.value || !tool.value || current.value === 'Rules') return;
            const version = revision;
            busy.value = true;
            try {
                const url = API_URL + '/knowledge-bases';
                const rows = await reader.read('kb', url, async signal => (await request(url, { signal })).json());
                if (version === revision) options.value = rows.map(row => ({
                    label: row.name ?? row.Name, value: row.id ?? row.Id
                }));
            } catch (e) {
                if (version === revision && e.name !== 'AbortError') error.value = '知识库加载失败 · ' + e.message;
            } finally {
                if (version === revision) busy.value = false;
            }
        }
        const off = onSessionReset(() => { clear(); error.value = '访问权限已变化，请重新验证权限'; });
        watch([active, current], () => {
            if (!active.value) clear();
            else if (!options.value.length && !busy.value) reload();
        }, { immediate: true });
        onActivated(() => { active.value = true; });
        onDeactivated(() => { active.value = false; });
        onUnmounted(() => { off(); clear(); });
        return { tools, tool, current, panels, options, error, busy, reload, router };
    },
    template: `
      <n-space vertical :size="16" style="min-width:0;overflow-wrap:anywhere">
        <n-card :title="tool.title" size="small" style="min-height:320px">
          <n-alert v-if="error" type="error">{{ error }} <n-button @click="reload">重试</n-button></n-alert>
          <n-skeleton v-else-if="busy" text :repeat="4" />
          <n-alert v-else-if="!options.length && current !== 'Rules'" type="info">
            当前没有可用知识库。<n-button @click="router.push({name:'KnowledgeBases'})">去知识库管理</n-button>
          </n-alert>
          <keep-alive v-else :max="4">
            <component :is="panels[current]" :show="true" :kb-options="options" />
          </keep-alive>
        </n-card>
      </n-space>`
};
