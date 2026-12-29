import { commandId } from '../services/center.js';
import { defineComponent, ref, computed, watch } from 'vue';
import { useMessage } from 'naive-ui';
import { request as fetch, usePanel, runs } from '../services/workbenchSession.js';
import { terminal } from '../services/workbenchRequests.js';
import { API_URL } from '/app/config/env.js';

const ScopedAnalysisPanel = defineComponent({
    name: 'ScopedAnalysisPanel',
    props: {
        show: { type: Boolean, default: false },
        kbOptions: { type: Array, default: () => [] },
        defaultKbId: { type: String, default: '' }
    },
    setup(props) {
        const message = useMessage();
        const kbId = ref(props.defaultKbId || '');
        const filterQuery = ref('');
        const goal = ref('按顺序提取核心事实与脉络');
        const pathPrefix = ref('');
        const fromChapter = ref(null);
        const toChapter = ref(null);
        const startLine = ref(null);
        const endLine = ref(null);
        const maxUnits = ref(6);
        const maxTotalTokens = ref(50000);
        const useLlm = ref(true);
        const documentId = ref('');
        const saveToAnnotations = ref(false);

        const estimating = ref(false);
        const estimateResult = ref(null);
        const running = ref(false);
        const runId = ref('');
        const runState = ref(null);
        const finalReport = ref(null);
        const recent = ref([]);
        const notice = ref('');
        const writing = ref(false);
        const observing = ref(false);
        let generation = 0;
        function reset() {
            generation++;
            runId.value = '';
            running.value = false;
            runState.value = estimateResult.value = finalReport.value = null;
            notice.value = '';
        }
        const { reader, observe } = usePanel(props, () => {
            reset();
            pendingCommand = null; documentId.value = ""; saveToAnnotations.value = false;
            recent.value = [];
            notice.value = '访问权限已变化，请重新验证权限';
        });
        watch(() => props.defaultKbId, value => { if (!running.value) kbId.value = value || ''; });
        watch(kbId, () => { documentId.value = ''; saveToAnnotations.value = false; reset(); }, { flush: 'sync' });

        async function loadHistory() {
            const url = API_URL + '/workflows?workflowType=ai_scoped_analysis&limit=20';
            try {
                const rows = await reader.read('history', url, async signal => (await fetch(url, { signal })).json());
                recent.value = rows.map(row => {
                    const id = row.runId;
                    return { value: id, label: id.slice(0, 10) + ' · ' + (row.status) };
                });
            } catch (e) {
                if (e.name !== 'AbortError') message.error('任务历史加载失败 · ' + e.message);
            }
        }
        const refresh = () => {
            if (runId.value) runs.refresh(runId.value);
            loadHistory();
        };
        observe(cleanup => {
            observing.value = true;
            loadHistory();
            window.addEventListener('online', refresh);
            cleanup(() => {
                observing.value = false;
                window.removeEventListener('online', refresh);
            });
        });
        function selectRun(id) {
            if (writing.value) return;
            reset();
            runId.value = id;
            running.value = true;
        }
        watch([observing, runId], ([active, id], _, cleanup) => {
            if (!active || !id) return;
            cleanup(runs.subscribe(id, (row, error) => {
                if (runId.value !== id || !observing.value) return;
                if (error) {
                    notice.value = '状态未知，已暂停轮询。请刷新核对任务。';
                    return;
                }
                notice.value = '';
                runState.value = row;
                running.value = !terminal(row.status);
                const report = row.finalOutputJson;
                if (report) {
                    try { finalReport.value = JSON.parse(report); }
                    catch { notice.value = '报告格式异常，请检查任务记录'; }
                }
            }));
        }, { flush: 'sync' });

        const buildPayload = () => ({
            knowledgeBaseId: kbId.value || '',
            filterQuery: filterQuery.value.trim() || null,
            goal: goal.value.trim() || '按顺序提取核心事实与脉络',
            pathPrefix: pathPrefix.value.trim() || null,
            fromChapter: fromChapter.value || null,
            toChapter: toChapter.value || null,
            startLine: startLine.value || null,
            endLine: endLine.value || null,
            maxUnits: maxUnits.value || 6,
            useLlm: useLlm.value,
            documentIds: documentId.value.trim() ? [documentId.value.trim()] : [],
            saveToAnnotations: Boolean(kbId.value && documentId.value.trim() && saveToAnnotations.value)
        });

        let pendingCommand;
        let estimateVersion = 0;
        watch([kbId, documentId, filterQuery, goal, pathPrefix, fromChapter, toChapter, startLine, endLine,
            maxUnits, maxTotalTokens, useLlm, saveToAnnotations], () => {
            pendingCommand = null;
            estimateVersion++;
            estimateResult.value = null;
        }, { flush: 'sync' });

        const runDryRun = async () => {
            const inputVersion = estimateVersion;
            if (estimating.value) return;
            const version = generation;
            estimating.value = true;
            estimateResult.value = null;
            try {
                const res = await fetch(`${API_URL}/workflows`, {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({
                        workflowType: 'ai_scoped_analysis',
                        maxTotalTokens: maxTotalTokens.value,
                        dryRun: true,
                        payload: buildPayload()
                    })
                });
                const data = await res.json();
                if (!res.ok) throw new Error(data.error || `HTTP ${res.status}`);
                if (version === generation && inputVersion === estimateVersion) estimateResult.value = data;
            } catch (e) {
                message.error(`预估失败: ${e.message}`);
            } finally {
                estimating.value = false;
            }
        };

        const startAnalysis = async () => {
            if (running.value || writing.value) return;
            if (notice.value && !window.confirm('请先核对最近任务，确认仍要提交新任务？')) return;
            if (!kbId.value && !window.confirm('未选择知识库，确认按全局范围执行？')) return;
            reset();
            const version = generation;
            writing.value = running.value = true;
            finalReport.value = null;
            runState.value = null;
            try {
                const res = await fetch(`${API_URL}/workflows`, {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({
                        workflowType: 'ai_scoped_analysis',
                        maxTotalTokens: maxTotalTokens.value,
                        commandId: pendingCommand ??= commandId(),
                        dryRun: false,
                        payload: buildPayload()
                    })
                });
                const data = await res.json();
                if (!res.ok) throw new Error(data.error || `HTTP ${res.status}`);
                if (generation !== version) return;
                const id = data.runId;
                if (!id) throw new Error('缺少任务编号');
                pendingCommand = null;
                runState.value = data;
                runId.value = id;
                if (observing.value) loadHistory();
            } catch (e) {
                if (generation !== version) return;
                running.value = false;
                notice.value = '提交结果待核实，请先刷新最近任务，避免重复提交。' + e.message;
            } finally {
                writing.value = false;
            }
        };

        const controlRun = async action => {
            const id = runId.value;
            if (!id || writing.value) return;
            writing.value = true;
            try {
                await fetch(API_URL + '/workflows/' + encodeURIComponent(id) + '/' + action, { method: 'POST' });
                if (id === runId.value) refresh();
            } catch (e) {
                message.error('请刷新核对任务状态 · ' + e.message);
            } finally {
                writing.value = false;
            }
        };

        const progressPct = computed(() => {
            const r = runState.value;
            if (!r) return 0;
            const tot = r.totalSteps ?? 0;
            const done = r.completedSteps ?? 0;
            return tot > 0 ? Math.min(100, Math.round((done / tot) * 100)) : 0;
        });

        const statusText = computed(() => runState.value?.status || '');
        const completedSteps = computed(() => runState.value?.completedSteps ?? 0);
        const totalSteps = computed(() => runState.value?.totalSteps ?? 0);
        const usedTokens = computed(() => finalReport.value?.usedTokens ?? runState.value?.usedTokens ?? 0);

        return {
            kbId, documentId, filterQuery, goal, pathPrefix, fromChapter, toChapter, startLine, endLine,
            maxUnits, maxTotalTokens, useLlm, saveToAnnotations, estimating, estimateResult, running, runId,
            runState, finalReport, progressPct, statusText, completedSteps, totalSteps, usedTokens,
            runDryRun, startAnalysis, controlRun, recent, notice, selectRun, refresh, writing,
        };
    },
    template: `
          <n-space vertical :size="12">
            <n-space align="center">
              <n-select style="width:min(245px,68vw)" :options="recent" :value="runId || null" :disabled="writing"
                placeholder="查看最近任务" @update:value="selectRun" />
              <n-button size="small" @click="refresh">刷新状态</n-button>
            </n-space>
            <n-alert v-if="notice" type="warning">{{ notice }}</n-alert>
            <n-select :disabled="writing || running" v-model:value="kbId" :options="kbOptions" placeholder="选择知识库（留空则全局）" clearable size="small" />
            <n-input v-model:value="filterQuery" placeholder="零Token预筛关键词（如主角名/模块名）" size="small" />
            <n-input v-model:value="goal" type="textarea" :autosize="{ minRows: 2, maxRows: 3 }" placeholder="分析目标" size="small" />
            <n-input v-model:value="documentId" :disabled="writing || running || !kbId" placeholder="文档 ID（写入笔记时必填）" size="small" />
            <n-input v-model:value="pathPrefix" placeholder="可选：限定目录/文件路径前缀" size="small" />
            <n-space :size="8">
              <n-input-number v-model:value="fromChapter" :min="1" placeholder="起始章" size="small" style="width: 115px" />
              <n-input-number v-model:value="toChapter" :min="1" placeholder="结束章" size="small" style="width: 115px" />
              <n-input-number v-model:value="startLine" :min="1" placeholder="起始行" size="small" style="width: 115px" />
              <n-input-number v-model:value="endLine" :min="1" placeholder="结束行" size="small" style="width: 115px" />
            </n-space>
            <n-space align="center" :size="12">
              <n-input-number v-model:value="maxUnits" :min="1" :max="50" size="small" style="width: 120px">
                <template #prefix>单元</template>
              </n-input-number>
              <n-input-number v-model:value="maxTotalTokens" :min="1000" :step="10000" size="small" style="width: 165px">
                <template #prefix>预算</template>
              </n-input-number>
              <n-switch v-model:value="useLlm" size="small">
                <template #checked>AI精炼</template>
                <template #unchecked>仅抽取</template>
              </n-switch>
              <n-switch :disabled="!kbId || !documentId.trim() || writing || running" v-model:value="saveToAnnotations" size="small">
                <template #checked>写入笔记</template>
                <template #unchecked>不写笔记</template>
              </n-switch>
            </n-space>

            <n-space :size="8">
              <n-button size="small" secondary :loading="estimating" @click="runDryRun">预估消耗 (DryRun)</n-button>
              <n-button size="small" type="primary" :loading="running" @click="startAnalysis">启动分析</n-button>
              <n-button v-if="statusText === 'Running'" size="small" type="warning" secondary @click="controlRun('pause')">暂停</n-button>
              <n-button v-if="statusText === 'Paused'" size="small" type="success" secondary @click="controlRun('resume')">续跑</n-button>
              <n-button v-if="statusText === 'Running' || statusText === 'Paused'" size="small" type="error" ghost @click="controlRun('cancel')">取消</n-button>
            </n-space>

            <n-alert v-if="estimateResult" type="info" size="small" :title="'预估结果：' + estimateResult.totalUnits + ' 个有效单元，约 ' + estimateResult.estimatedTokens + ' Tokens'">
              <div style="font-size: 12px; opacity: 0.85">预算状态：{{ estimateResult.withinBudget ? '在预算内' : '超出预算上限' }}</div>
            </n-alert>

            <n-card v-if="runState" size="small" :title="'任务进度 [' + (runId || '').slice(0, 8) + '] · ' + statusText">
              <n-space vertical :size="8">
                <n-progress type="line" :percentage="progressPct" :indicator-placement="'inside'" />
                <n-space :size="8">
                  <n-tag size="small" type="info">步骤 {{ completedSteps }} / {{ totalSteps }}</n-tag>
                  <n-tag size="small" type="success">Tokens {{ usedTokens }}</n-tag>
                  <n-tag v-if="finalReport?.llmModel" size="small">{{ finalReport.llmModel }}</n-tag>
                </n-space>
              </n-space>
            </n-card>

            <n-card v-if="finalReport?.executiveSummary" size="small" title="AI 有序综合总结">
              <div style="white-space: pre-wrap; font-size: 13px; line-height: 1.6">{{ finalReport.executiveSummary }}</div>
            </n-card>

            <n-card v-if="finalReport?.orderedTimeline?.length" size="small" :title="'有序证据时间线 (' + finalReport.orderedTimeline.length + ')'">
              <n-space vertical :size="8">
                <div v-for="(item, idx) in finalReport.orderedTimeline" :key="idx" style="padding: 8px; border-radius: 6px; background: rgba(128,128,128,0.08); font-size: 12px">
                  <div style="font-weight: 600; margin-bottom: 4px">{{ idx + 1 }}. {{ item.unitLabel }}</div>
                  <div style="opacity: 0.9">{{ item.summary }}</div>
                </div>
              </n-space>
            </n-card>
          </n-space>

    `
});

export default ScopedAnalysisPanel;
