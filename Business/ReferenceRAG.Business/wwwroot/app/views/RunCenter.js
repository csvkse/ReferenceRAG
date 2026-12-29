import { ref, computed, watch, onActivated, onDeactivated, onUnmounted } from 'vue';
import { useRoute, useRouter } from 'vue-router';
import { useCenter, kinds, title, segment, commandId } from '../services/center.js';
import { runs } from '../services/workbenchSession.js';
import { terminal } from '../services/workbenchRequests.js';

export default {
    name: 'RunCenter',
    setup() {
        const route = useRoute();
        const router = useRouter();
        const results = route.name === 'Results';
        const rows = ref([]);
        const type = ref(null);
        const state = ref(null);
        const detail = ref(null);
        const compare = ref(null);
        let unsubscribe;
        let active = false;
        const states = computed(() => [...new Set(rows.value.map(r => r.status))].map(value => ({value,label:value})));
        const filtered = computed(() => rows.value.filter(r => (!type.value || type.value === r.workflowType)
            && (!state.value || state.value === r.status) && (!results || r.finalOutputJson)));
        function stop() { unsubscribe?.(); unsubscribe = null; }
        function clear() { stop(); rows.value = []; detail.value = compare.value = null; }
        function refresh() {
            io.read('list', '/workflows?limit=100', data => { rows.value = data; });
            const id = route.query.run;
            if (id) select(id);
        }
        const io = useCenter(refresh, clear);
        function select(id) {
            stop();
            detail.value = null;
            io.read('detail', '/workflows/' + segment(id), data => {
                detail.value = data;
                if (terminal(data.run.status) || document.hidden) return;
                unsubscribe = runs.subscribe(id, (next, error) => {
                    if (error) { io.error.value = error.message; return; }
                    if (detail.value?.run.runId !== id) return;
                    const previous = detail.value.run;
                    detail.value.run = next;
                    rows.value = rows.value.map(r => r.runId === id ? next : r);
                    if (terminal(next.status) || previous.completedSteps !== next.completedSteps) select(id);
                });
            });
        }
        function visibility() {
            if (document.hidden) stop();
            else if (active) refresh();
        }
        onActivated(() => { active = true; document.addEventListener('visibilitychange', visibility); });
        function leave() { active = false; stop(); document.removeEventListener('visibilitychange', visibility); }
        onDeactivated(leave);
        onUnmounted(leave);
        watch(() => route.query.run, id => { if (active && route.name === (results ? 'Results' : 'Runs')) { if (id) select(id); else { stop(); detail.value = null; } } });
        function open(id) { router.push({ name: results ? 'Results' : 'Runs', query: {run:id} }); }
        function act(action) {
            const run = detail.value.run;
            if (action === 'cancel' && !window.confirm('确认取消？已发出的作业仍需核对。')) return;
            stop();
            io.write('/workflows/' + segment(run.runId) + '/' + action, 'POST');
        }
        function rerun() {
            const r = detail.value.run;
            if (!window.confirm('将以原参数新建运行，可能重复生成成果或产生费用，确认继续？')) return;
            io.write('/workflows','POST',{workflowType:r.workflowType,payload:JSON.parse(r.payloadJson),
                maxTotalTokens:r.maxTotalTokens,commandId:commandId()}, data => { open(data.runId); refresh(); });
        }
        return { ...io, results, filtered, states, kinds, type, state, detail, compare, act, open, rerun, title };
    },
    template: `
      <n-space vertical style="overflow-wrap:anywhere">
        <n-space>
          <n-select clearable placeholder="全部类型" v-model:value="type" :options="kinds" style="width:170px"/>
          <n-select clearable placeholder="全部状态" v-model:value="state" :options="states" style="width:170px"/>
          <n-button @click="refresh">刷新</n-button>
        </n-space>
        <n-alert v-if="error" type="error">{{ error }}</n-alert>
        <n-card v-if="detail" :title="title(detail.run.workflowType)" size="small">
          <n-space vertical>
            <strong>{{ detail.run.status }} · {{ detail.run.runId }}</strong>
            <div>步骤 {{ detail.run.completedSteps }}/{{ detail.run.totalSteps }} · Token {{ detail.run.usedTokens }}/{{ detail.run.maxTotalTokens }}</div>
            <n-alert v-if="detail.run.errorMessage" type="warning">{{ detail.run.errorMessage }}</n-alert>
            <n-space v-if="!results">
              <n-button v-if="['Running','Queued'].includes(detail.run.status)" :disabled="busy" @click="act('pause')">暂停</n-button>
              <n-button v-if="detail.run.status === 'Paused'" :disabled="busy" @click="act('resume')">恢复</n-button>
              <n-button v-if="['Running','Queued','Paused','Pausing'].includes(detail.run.status)" :disabled="busy" @click="act('cancel')">取消</n-button>
              <n-button v-if="['Failed','PartialSuccess','BudgetExceeded'].includes(detail.run.status)" :disabled="busy" @click="rerun">按原参数重新运行</n-button>
            </n-space>
            <details v-for="step in detail.steps" :key="step.stepId">
              <summary>{{ step.unitLabel || step.stage }} · {{ step.status }} · {{ step.tokensUsed }} Token</summary>
              {{ step.errorMessage }} {{ step.outputJson }}
            </details>
            <div v-if="detail.run.finalOutputJson" style="white-space:pre-wrap">{{ detail.run.finalOutputJson }}</div>
            <n-button v-if="results" @click="compare = detail.run">固定为对照</n-button>
          </n-space>
        </n-card>
        <n-card v-if="compare" title="对照成果" size="small">{{ compare.runId }} · {{ compare.finalOutputJson }} <n-button text @click="compare=null">移除</n-button></n-card>
        <n-card title="最近 100 次运行" size="small">
          <n-empty v-if="!filtered.length" description="暂无匹配记录"/>
          <n-list><n-list-item v-for="row in filtered" :key="row.runId">
            <n-button text type="primary" @click="open(row.runId)">{{ title(row.workflowType) }} · {{ row.runId.slice(0,8) }}</n-button>
            {{ row.status }} · {{ row.completedSteps }}/{{ row.totalSteps }} · {{ row.updatedAtUtc }}
          </n-list-item></n-list>
        </n-card>
      </n-space>`
};
