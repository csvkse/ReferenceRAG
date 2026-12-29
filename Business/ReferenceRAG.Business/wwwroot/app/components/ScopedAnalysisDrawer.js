import { defineComponent, ref, computed, watch, onUnmounted } from 'vue';
import { useMessage } from 'naive-ui';
import { ragFetch as fetch } from '/core/transport/index.js';
import { API_URL } from '/app/config/env.js';

const ScopedAnalysisDrawer = defineComponent({
    name: 'ScopedAnalysisDrawer',
    props: {
        show: { type: Boolean, default: false },
        kbOptions: { type: Array, default: () => [] },
        defaultKbId: { type: String, default: '' }
    },
    emits: ['update:show'],
    setup(props, { emit }) {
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
        const saveToAnnotations = ref(true);

        const estimating = ref(false);
        const estimateResult = ref(null);
        const running = ref(false);
        const runId = ref('');
        const runState = ref(null);
        const finalReport = ref(null);
        let pollTimer = null;

        watch(() => props.defaultKbId, (v) => {
            if (v && !kbId.value) kbId.value = v;
        });

        const stopPoll = () => {
            if (pollTimer) { clearInterval(pollTimer); pollTimer = null; }
        };
        onUnmounted(stopPoll);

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
            saveToAnnotations: saveToAnnotations.value
        });

        const runDryRun = async () => {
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
                estimateResult.value = data;
            } catch (e) {
                message.error(`预估失败: ${e.message}`);
            } finally {
                estimating.value = false;
            }
        };

        const pollStatus = async () => {
            if (!runId.value) return;
            try {
                const res = await fetch(`${API_URL}/workflows/${runId.value}`);
                if (!res.ok) return;
                const data = await res.json();
                const r = data.run || data.Run || data;
                runState.value = r;
                const st = r.Status || r.status;
                if (st === 'Completed' || st === 'Failed' || st === 'Cancelled' || st === 'BudgetExceeded') {
                    stopPoll();
                    running.value = false;
                    const rawOut = r.FinalOutputJson || r.finalOutputJson;
                    if (rawOut) {
                        try { finalReport.value = JSON.parse(rawOut); } catch { finalReport.value = null; }
                    }
                }
            } catch { /* ignore transient poll error */ }
        };

        const startAnalysis = async () => {
            stopPoll();
            running.value = true;
            finalReport.value = null;
            runState.value = null;
            try {
                const res = await fetch(`${API_URL}/workflows`, {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({
                        workflowType: 'ai_scoped_analysis',
                        maxTotalTokens: maxTotalTokens.value,
                        dryRun: false,
                        payload: buildPayload()
                    })
                });
                const data = await res.json();
                if (!res.ok) throw new Error(data.error || `HTTP ${res.status}`);
                runId.value = data.RunId || data.runId;
                runState.value = data;
                pollTimer = setInterval(pollStatus, 1200);
                await pollStatus();
            } catch (e) {
                running.value = false;
                message.error(`启动分析失败: ${e.message}`);
            }
        };

        const controlRun = async (action) => {
            if (!runId.value) return;
            try {
                const res = await fetch(`${API_URL}/workflows/${runId.value}/${action}`, { method: 'POST' });
                if (res.ok) {
                    message.success(`已发送 ${action} 指令`);
                    if (action === 'resume') {
                        running.value = true;
                        stopPoll();
                        pollTimer = setInterval(pollStatus, 1200);
                    }
                    await pollStatus();
                }
            } catch (e) {
                message.error(`操作失败: ${e.message}`);
            }
        };

        const progressPct = computed(() => {
            const r = runState.value;
            if (!r) return 0;
            const tot = r.TotalSteps ?? r.totalSteps ?? 0;
            const done = r.CompletedSteps ?? r.completedSteps ?? 0;
            return tot > 0 ? Math.min(100, Math.round((done / tot) * 100)) : 0;
        });

        const statusText = computed(() => runState.value?.Status || runState.value?.status || '');
        const completedSteps = computed(() => runState.value?.CompletedSteps ?? runState.value?.completedSteps ?? 0);
        const totalSteps = computed(() => runState.value?.TotalSteps ?? runState.value?.totalSteps ?? 0);
        const usedTokens = computed(() => finalReport.value?.usedTokens ?? runState.value?.UsedTokens ?? runState.value?.usedTokens ?? 0);

        return {
            kbId, filterQuery, goal, pathPrefix, fromChapter, toChapter, startLine, endLine,
            maxUnits, maxTotalTokens, useLlm, saveToAnnotations, estimating, estimateResult, running, runId,
            runState, finalReport, progressPct, statusText, completedSteps, totalSteps, usedTokens,
            runDryRun, startAnalysis, controlRun,
            close: () => emit('update:show', false)
        };
    },
    template: `
      <n-drawer :show="show" @update:show="$emit('update:show', $event)" width="min(560px, 100vw)" placement="right">
        <n-drawer-content title="范围限定 AI 分层分析 (Map-Reduce)" closable>
          <n-space vertical :size="12">
            <n-select v-model:value="kbId" :options="kbOptions" placeholder="选择知识库（留空则全局）" clearable size="small" />
            <n-input v-model:value="filterQuery" placeholder="零Token预筛关键词（如主角名/模块名）" size="small" />
            <n-input v-model:value="goal" type="textarea" :autosize="{ minRows: 2, maxRows: 3 }" placeholder="分析目标" size="small" />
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
              <n-switch v-model:value="saveToAnnotations" size="small">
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
        </n-drawer-content>
      </n-drawer>
    `
});

export default ScopedAnalysisDrawer;
