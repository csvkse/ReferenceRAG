import { useRouter } from 'vue-router';
import { kinds } from '../services/center.js';
import { defineComponent, watch, ref } from 'vue';
import { useMessage } from 'naive-ui';
import { request as fetch, usePanel } from '../services/workbenchSession.js';
import { API_URL } from '/app/config/env.js';

const SchedulesPanel = defineComponent({
    name: 'SchedulesPanel',
    props: {
        show: { type: Boolean, default: false },
        kbOptions: { type: Array, default: () => [] }
    },
    setup(props) {
        const message = useMessage();
        const loading = ref(false);
        const schedules = ref([]);

        const router = useRouter();
        const editing = ref(null);
        const custom = ref('{}');
        const offset = ref(480);
        const preview = ref([]);
        const history = ref([]);
        const selected = ref('');
        const name = ref('');
        const targetType = ref('kb_sync');
        const triggerType = ref('cron');
        const cronExpr = ref('0 3 * * *');
        const intervalMinutes = ref(60);
        const concurrencyPolicy = ref('forbid');
        const kbId = ref('');
        const filterQuery = ref('');
        const goal = ref('定时增量整理与脉络汇总');

        let version = 0;
        const reset = () => {
            version++;
            loading.value = false;
            schedules.value = []; history.value = []; selected.value = ""; preview.value = [];
        };
        const { reader, observe } = usePanel(props, reset);
        const loadSchedules = async () => {
            const current = ++version;
            loading.value = true;
            const url = `${API_URL}/schedules`;
            try {
                const data = await reader.read('list', url, async signal => (await fetch(url, { signal })).json());
                if (version !== current) return;
                schedules.value = data;
            } catch (e) {
                if (version === current && e.name !== 'AbortError') message.error('加载失败 · ' + e.message);
            } finally {
                if (version === current) loading.value = false;
            }
        };
        observe(cleanup => {
            cleanup(reset);
            loadSchedules();
        });

        const writing = ref(false);
        watch([triggerType, cronExpr, intervalMinutes, offset], () => { preview.value = []; });
        function edit(row) {
            editing.value = row;
            name.value = row.name;
            triggerType.value = row.triggerType;
            targetType.value = row.targetType;
            offset.value = row.utcOffsetMinutes;
            concurrencyPolicy.value = row.concurrencyPolicy;
            intervalMinutes.value = row.intervalSeconds / 60;
            cronExpr.value = row.cronExpr || '';
            custom.value = row.targetPayloadJson;
            const params = JSON.parse(custom.value);
            kbId.value = params.knowledgeBaseId;
            filterQuery.value = params.filterQuery || '';
            goal.value = params.goal || '';
        }
        function closeEdit() {
            editing.value = null;
            name.value = '';
            custom.value = '{}';
            preview.value = [];
        }
        async function inspect(id) {
            selected.value = id;
            history.value = [];
            const url = API_URL + '/schedules/' + id + '/runs';
            try {
                const rows = await reader.read('history', url, async signal => (await fetch(url,{signal})).json());
                if (selected.value === id) history.value = rows;
            } catch (e) { if (e.name !== 'AbortError') message.error(e.message); }
        }
        const createSchedule = async (simulate = false) => {
            if (writing.value) return;
            if (!kbId.value) return message.warning('请选择目标知识库');
            const before = version;
            writing.value = true;
            try {
                const payload = JSON.parse(custom.value);
                if (!payload || Array.isArray(payload) || typeof payload !== 'object') throw new Error('参数必须为 JSON 对象');
                payload.knowledgeBaseId = kbId.value;
                if (targetType.value === 'ai_scoped_analysis') {
                    Object.assign(payload, {filterQuery:filterQuery.value || null, goal:goal.value});
                    if (!editing.value) Object.assign(payload, {maxUnits:10,useLlm:true});
                }
                if (!['kb_sync','ai_scoped_analysis'].includes(targetType.value) && !payload.documentId)
                    throw new Error('请提供 documentId');
                const row = editing.value;
                const suffix = simulate ? '/preview' : row ? '/' + row.scheduleId : '';
                const res = await fetch(API_URL + '/schedules' + suffix, {
                    method: row && !simulate ? 'PUT' : 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({
                        name: name.value.trim() || `${targetType.value}-${Date.now().toString().slice(-4)}`,
                        enabled: row?.enabled ?? true,
                        utcOffsetMinutes: offset.value,
                        misfirePolicy: row?.misfirePolicy || 'skip',
                        maxConsecutiveFailures: row?.maxConsecutiveFailures || 5,
                        triggerType: triggerType.value,
                        cronExpr: triggerType.value === 'cron' ? cronExpr.value.trim() : null,
                        intervalSeconds: (intervalMinutes.value || 60) * 60,
                        concurrencyPolicy: concurrencyPolicy.value,
                        targetType: targetType.value,
                        targetPayloadJson: JSON.stringify(payload),
                        maxTotalTokens: row?.maxTotalTokens ?? 50000
                    })
                });
                if (!res.ok) throw new Error(`HTTP ${res.status}`);
                if (before !== version) return;
                if (simulate) { preview.value = await res.json(); return; }
                message.success(row ? '计划已更新' : '定时任务已创建');
                closeEdit();
                if (version === before) await loadSchedules();
            } catch (e) {
                message.error(`计划操作失败: ${e.message}`);
            } finally { writing.value = false; }
        };

        const actionSchedule = async (id, action) => {
            if (writing.value || !id) return;
            if (action === 'delete' && !window.confirm('确认删除此定时任务？')) return;
            if (action === 'trigger-now' && !window.confirm('立即执行将产生新的任务，确认继续？')) return;
            const before = version;
            writing.value = true;
            try {
                const method = action === 'delete' ? 'DELETE' : 'POST';
                const url = action === 'delete' ? `${API_URL}/schedules/${id}` : `${API_URL}/schedules/${id}/${action}`;
                const res = await fetch(url, { method });
                if (!res.ok) throw new Error(`HTTP ${res.status}`);
                message.success(`操作 ${action} 成功`);
                if (version === before) await loadSchedules();
            } catch (e) {
                message.error(`操作失败: ${e.message}`);
            } finally { writing.value = false; }
        };

        const fmtTime = (ms) => ms ? new Date(ms).toLocaleString() : '—';

        return {
            kinds, router, editing, custom, offset, preview, history, selected, edit, closeEdit, inspect, writing, loading, schedules, name, targetType, triggerType, cronExpr, intervalMinutes,
            concurrencyPolicy, kbId, filterQuery, goal,
            loadSchedules, createSchedule, actionSchedule, fmtTime
        };
    },
    template: `
          <n-space vertical :size="12">
            <n-card size="small" :title="editing ? '编辑定时任务' : '新建定时任务'" >
              <n-space vertical :size="8">
                <n-input v-model:value="name" placeholder="任务名称（如：每日凌晨知识库增量同步）" size="small" />
                <n-space :size="8">
                  <n-select v-model:value="targetType" :disabled="!!editing" size="small" style="width:170px" :options="kinds"/>
                  <n-select v-model:value="triggerType" size="small" style="width: 120px" :options="[
                    { label: 'Cron 表达式', value: 'cron' },
                    { label: '固定间隔', value: 'interval' }
                  ]" />
                  <n-select v-model:value="concurrencyPolicy" size="small" style="width: 130px" :options="[
                    { label: '禁止重入(Forbid)', value: 'forbid' },
                    { label: '替换排队或暂停任务', value: 'replace' },
                    { label: '允许并发(Allow)', value: 'allow' }
                  ]" />
                </n-space>
                <n-input v-if="triggerType === 'cron'" v-model:value="cronExpr" placeholder="5段 Cron，如 0 3 * * * (每天03:00)" size="small" />
                <n-input-number v-else v-model:value="intervalMinutes" :min="1" size="small" style="width: 180px">
                  <template #prefix>每</template><template #suffix>分钟</template>
                </n-input-number>
                <n-select v-model:value="kbId" :options="kbOptions" placeholder="选择目标知识库" clearable size="small" />
                <n-input v-if="targetType === 'ai_scoped_analysis'" v-model:value="filterQuery" placeholder="预筛关键词" size="small" />
                <n-input v-if="targetType === 'ai_scoped_analysis'" v-model:value="goal" placeholder="汇总目标" size="small" />
                <n-input-number v-model:value="offset" :min="-720" :max="840"><template #prefix>UTC 偏移（分钟）</template></n-input-number>
                <n-input v-if="!['ai_scoped_analysis','kb_sync'].includes(targetType)" type="textarea" v-model:value="custom" placeholder="参数 JSON，需提供 documentId"/>
                <n-space>
                  <n-button size="small" :disabled="writing" @click="createSchedule(true)">预览五次触发</n-button>
                  <n-button size="small" type="primary" :loading="writing" @click="createSchedule(false)">{{ editing ? '保存计划' : '创建并启用' }}</n-button>
                  <n-button v-if="editing" @click="closeEdit">取消编辑</n-button>
                </n-space>
                <n-text v-if="preview.length">本地时间，未含错峰偏移 · {{ preview.map(fmtTime).join(' · ') }}</n-text>
              </n-space>
            </n-card>

            <n-card size="small" title="已注册定时任务">
              <template #header-extra>
                <n-button size="tiny" secondary :loading="loading" @click="loadSchedules">刷新</n-button>
              </template>
              <n-space vertical :size="8">
                <div v-if="schedules.length === 0" style="opacity: 0.6; font-size: 12px">暂无定时任务</div>
                <div v-for="s in schedules" :key="s.scheduleId" style="padding: 8px; border-radius: 6px; background: rgba(128,128,128,0.08); font-size: 12px">
                  <div style="display: flex; justify-content: space-between; align-items: center; margin-bottom: 4px">
                    <strong>{{ s.name }}</strong>
                    <n-tag size="tiny" :type="(s.state) === 'Scheduled' ? 'success' : 'warning'">{{ s.state }}</n-tag>
                  </div>
                  <div style="opacity: 0.8; margin-bottom: 6px">
                    目标: {{ s.targetType }} · 触发: {{ (s.cronExpr) || ((s.intervalSeconds) + 's') }} · 下次: {{ fmtTime(s.nextRunUtcMs) }}
                  </div>
                  <n-space :size="6">
                    <n-button v-if="s.triggerType !== 'oneshot'" size="tiny" :disabled="writing" @click="edit(s)">编辑</n-button>
                    <n-button size="tiny" @click="inspect(s.scheduleId)">派发历史</n-button>
                    <n-button size="tiny" type="primary" secondary :disabled="writing" @click="actionSchedule(s.scheduleId, 'trigger-now')">立即执行</n-button>
                    <n-button v-if="(s.state) !== 'Paused'" size="tiny" secondary :disabled="writing" @click="actionSchedule(s.scheduleId, 'pause')">暂停</n-button>
                    <n-button v-else size="tiny" type="success" secondary :disabled="writing" @click="actionSchedule(s.scheduleId, 'resume')">恢复</n-button>
                    <n-button size="tiny" type="error" ghost :disabled="writing" @click="actionSchedule(s.scheduleId, 'delete')">删除</n-button>
                  </n-space>
                  <div v-if="selected === s.scheduleId">
                    <p v-if="!history.length">暂无派发记录</p>
                    <div v-for="item in history" :key="item.id">{{ fmtTime(item.startedAtUtcMs) }} · {{ item.outcome }}
                      <n-button v-if="item.workflowRunId" text @click="router.push({name:'Runs',query:{run:item.workflowRunId}})">查看运行</n-button>
                    </div>
                  </div>
                </div>
              </n-space>
            </n-card>
          </n-space>

    `
});

export default SchedulesPanel;
